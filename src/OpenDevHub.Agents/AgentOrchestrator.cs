using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.RegularExpressions;

namespace OpenDevHub.Agents;

/// <summary>
/// Coordinates single-agent and multi-agent turns inside a session:
/// - Serializes turns per session via SemaphoreSlim so different sessions can run concurrently
/// - Routes @mention handoffs and optional Coordinator delegation
/// - Enforces MaxInterAgentHops circuit breaker to prevent infinite agent ping-pong
/// </summary>
public sealed partial class AgentOrchestrator
{
    private readonly AgentStore _store;
    private readonly IReadOnlyList<IAgentDriver> _drivers;
    private readonly ConcurrentDictionary<string, SemaphoreSlim> _sessionLocks = new(StringComparer.Ordinal);

    public int MaxInterAgentHops { get; set; } = 6;

    public AgentOrchestrator(AgentStore store, IEnumerable<IAgentDriver> drivers)
    {
        _store = store;
        _drivers = drivers.ToList();
    }

    public async IAsyncEnumerable<AgentEvent> SendUserMessageAsync(
        string sessionId,
        string workspacePath,
        string userPrompt,
        string? explicitAgentHandle = null,
        Func<ToolApprovalRequest, CancellationToken, Task<bool>>? approvalHandler = null,
        AgentInteractionMode interactionMode = AgentInteractionMode.Chat,
        string? modelOverride = null,
        string? reasoningEffort = null,
        ToolApprovalPolicy? permissionOverride = null,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        var session = await _store.GetSessionAsync(sessionId, cancellationToken)
            ?? throw new KeyNotFoundException($"Session '{sessionId}' not found.");

        var profiles = (await _store.ListProfilesAsync(cancellationToken))
            .Where(p => p.Enabled)
            .ToList();

        var initialTarget = ResolveInitialAgent(session, profiles, userPrompt, explicitAgentHandle)
            ?? throw new InvalidOperationException("No enabled agent profile available for this session.");

        await _store.AppendMessageAsync(sessionId, "user", "user", userPrompt, initialTarget.Handle, cancellationToken);

        if (AgentStore.IsDefaultSessionTitle(session.Title))
        {
            var derivedTitle = AgentStore.DeriveSessionTitle(userPrompt);
            if (!string.Equals(derivedTitle, session.Title, StringComparison.Ordinal))
            {
                await _store.UpdateSessionTitleAsync(sessionId, derivedTitle, cancellationToken);
                session = session with { Title = derivedTitle };
            }
        }

        var sessionLock = _sessionLocks.GetOrAdd(sessionId, _ => new SemaphoreSlim(1, 1));
        await sessionLock.WaitAsync(cancellationToken);

        try
        {
            var queue = new Queue<(AgentProfile Agent, string Prompt, string? ParentHandle)>();
            queue.Enqueue((initialTarget, userPrompt, null));
            var hops = 0;

            while (queue.Count > 0)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var (currentAgent, prompt, parentHandle) = queue.Dequeue();

                var driver = _drivers.FirstOrDefault(d => d.CanHandle(currentAgent.DriverKind));
                if (driver is null)
                {
                    yield return new AgentEvent(AgentEventKind.Error, currentAgent.Handle, $"No driver registered for {currentAgent.DriverKind}.", IsError: true, ParentAgentHandle: parentHandle);
                    continue;
                }

                // Composer model/reasoning overrides apply only to the primary agent; handed-off subagents use their own profile defaults
                var turnModelOverride = parentHandle is null ? modelOverride : null;
                var turnReasoningOverride = parentHandle is null ? reasoningEffort : null;

                var effectiveAgent = ApplyTurnOverrides(currentAgent, interactionMode, turnModelOverride, permissionOverride);
                var effectiveReasoning = !string.IsNullOrWhiteSpace(turnReasoningOverride)
                    ? turnReasoningOverride
                    : currentAgent.DefaultReasoning
                      ?? ProviderModelCatalog.GetCapabilities(currentAgent.DriverKind, currentAgent.CliPresetId).DefaultReasoning;
                var history = await _store.GetMessagesAsync(sessionId, cancellationToken);
                var turnCtx = new AgentTurnContext(
                    session,
                    effectiveAgent,
                    workspacePath,
                    prompt,
                    history,
                    profiles,
                    approvalHandler,
                    interactionMode,
                    effectiveReasoning);

                var replyBuffer = new StringBuilder();
                var recordedUsage = false;
                await foreach (var rawEvt in driver.RunTurnAsync(turnCtx, cancellationToken))
                {
                    var evt = parentHandle is not null && rawEvt.ParentAgentHandle is null
                        ? rawEvt with { ParentAgentHandle = parentHandle }
                        : rawEvt;

                    yield return evt;

                    if (evt.Kind == AgentEventKind.TextDelta && evt.Text is not null)
                        replyBuffer.Append(evt.Text);

                    if (!string.IsNullOrWhiteSpace(evt.ExternalSessionId) &&
                        !string.Equals(evt.ExternalSessionId, session.GetExternalSessionId(currentAgent.Handle), StringComparison.Ordinal))
                    {
                        var updatedExtId = await _store.UpdateExternalSessionIdAsync(
                            sessionId,
                            currentAgent.Handle,
                            evt.ExternalSessionId,
                            cancellationToken);
                        if (updatedExtId is not null)
                            session = session with { ExternalSessionId = updatedExtId };
                    }

                    if (evt.Kind == AgentEventKind.Completed && !recordedUsage)
                    {
                        recordedUsage = true;
                        var providerKey = ProviderModelCatalog.ResolveProviderKey(effectiveAgent.DriverKind, effectiveAgent.CliPresetId);
                        var inTok = evt.InputTokens ?? 0;
                        var outTok = evt.OutputTokens ?? 0;
                        var cost = evt.EstimatedCostUsd ?? ProviderModelCatalog.EstimateCostUsd(providerKey, effectiveAgent.ModelOrCommand, inTok, outTok);
                        await _store.RecordUsageAsync(providerKey, effectiveAgent.ModelOrCommand, inTok, outTok, cost, cancellationToken);
                    }

                    if (evt.Kind == AgentEventKind.AgentHandoff && !string.IsNullOrWhiteSpace(evt.TargetAgentHandle))
                    {
                        if (hops >= MaxInterAgentHops)
                        {
                            yield return new AgentEvent(
                                AgentEventKind.Error,
                                currentAgent.Handle,
                                $"Stopped inter-agent handoff to @{evt.TargetAgentHandle}: reached max hops limit ({MaxInterAgentHops}).",
                                IsError: true,
                                ParentAgentHandle: parentHandle);
                            continue;
                        }

                        var targetProfile = profiles.FirstOrDefault(p =>
                            p.Handle.Equals(evt.TargetAgentHandle, StringComparison.OrdinalIgnoreCase));

                        if (targetProfile is null)
                        {
                            yield return new AgentEvent(
                                AgentEventKind.Error,
                                currentAgent.Handle,
                                $"Target agent '@{evt.TargetAgentHandle}' not found or disabled.",
                                IsError: true,
                                ParentAgentHandle: parentHandle);
                            continue;
                        }

                        hops++;
                        var handoffText = evt.Text ?? "";
                        await _store.AppendMessageAsync(sessionId, "agent", currentAgent.Handle, handoffText, targetProfile.Handle, cancellationToken);
                        queue.Enqueue((targetProfile, $"Message from @{currentAgent.Handle}: {handoffText}", currentAgent.Handle));
                    }
                }

                if (replyBuffer.Length > 0)
                {
                    await _store.AppendMessageAsync(sessionId, "agent", currentAgent.Handle, replyBuffer.ToString(), null, cancellationToken);
                }
            }
        }
        finally
        {
            sessionLock.Release();
        }
    }

    private static AgentProfile? ResolveInitialAgent(
        AgentSession session,
        IReadOnlyList<AgentProfile> profiles,
        string userPrompt,
        string? explicitHandle)
    {
        if (!string.IsNullOrWhiteSpace(explicitHandle))
        {
            var normalized = explicitHandle.TrimStart('@');
            return profiles.FirstOrDefault(p => p.Handle.Equals(normalized, StringComparison.OrdinalIgnoreCase));
        }

        var match = LeadingMentionRegex().Match(userPrompt);
        if (match.Success)
        {
            var mentioned = match.Groups[1].Value;
            var found = profiles.FirstOrDefault(p => p.Handle.Equals(mentioned, StringComparison.OrdinalIgnoreCase));
            if (found is not null) return found;
        }

        // Prefer a Coordinator in the session if one exists, otherwise first session participant, otherwise first enabled profile
        var sessionProfiles = profiles.Where(p => session.ParticipantHandles.Contains(p.Handle, StringComparer.OrdinalIgnoreCase)).ToList();
        return sessionProfiles.FirstOrDefault(p => p.IsCoordinator)
            ?? sessionProfiles.FirstOrDefault()
            ?? profiles.FirstOrDefault();
    }

    private static AgentProfile ApplyTurnOverrides(
        AgentProfile profile,
        AgentInteractionMode mode,
        string? modelOverride,
        ToolApprovalPolicy? permissionOverride)
    {
        var policy = mode == AgentInteractionMode.Plan
            ? ToolApprovalPolicy.ReadOnly
            : permissionOverride ?? profile.ApprovalPolicy;

        var canOverrideModel = profile.DriverKind != AgentDriverKind.CliWrapper
            || (!string.IsNullOrWhiteSpace(profile.CliPresetId) && !profile.CliPresetId.Equals("custom", StringComparison.OrdinalIgnoreCase));

        var model = !string.IsNullOrWhiteSpace(modelOverride) && canOverrideModel
            ? modelOverride.Trim()
            : profile.ModelOrCommand;

        var systemPrompt = mode == AgentInteractionMode.Plan
            ? $"{profile.SystemPrompt}\n[PLAN MODE] Inspect the codebase read-only and output a clear step-by-step plan. Do NOT modify files or run mutating commands.".Trim()
            : profile.SystemPrompt;

        return profile with { ModelOrCommand = model, ApprovalPolicy = policy, SystemPrompt = systemPrompt };
    }

    [GeneratedRegex(@"^\s*@([A-Za-z0-9_-]+)\b")]
    private static partial Regex LeadingMentionRegex();
}
