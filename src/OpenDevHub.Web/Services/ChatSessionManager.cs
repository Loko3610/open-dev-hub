using System.Collections.Concurrent;
using OpenDevHub.Agents;

namespace OpenDevHub.Web.Services;

public sealed record AttachedImageRecord(string Path, string Url, string Name);

public sealed record ChatTurnRequest(
    string SessionId,
    string WorkspacePath,
    string PromptText,
    string? ExplicitAgentHandle,
    string TargetHandle,
    string TargetDisplayName,
    AgentInteractionMode InteractionMode,
    string? ModelOverride,
    string? ReasoningEffort,
    ToolApprovalPolicy PermissionOverride,
    IReadOnlyList<AgentProfile> Profiles);

public sealed record ChatSessionSnapshot(
    string SessionId,
    IReadOnlyList<AgentEvent> Timeline,
    IReadOnlyList<AgentActivityNode> RootAgents,
    bool IsRunning,
    bool IsStartingTurn,
    string WorkingStatusLabel,
    DateTimeOffset TurnStartedAt,
    ToolApprovalRequest? PendingApproval);

/// <summary>
/// Per-session live runtime state: segregated timeline, execution lifecycle, approval prompt,
/// agent activity tracker, and unsent UI draft/view state.
/// </summary>
public sealed class ChatSessionRuntime
{
    internal readonly object SyncRoot = new();
    private readonly List<AgentEvent> _timeline = [];

    public string SessionId { get; }
    public AgentActivityTracker Activity { get; } = new();

    // Execution state (mutated under SyncRoot)
    public bool HistoryLoaded { get; internal set; }
    public bool IsRunning { get; internal set; }
    public bool IsStartingTurn { get; internal set; }
    public string WorkingStatusLabel { get; internal set; } = "Agent is working…";
    public DateTimeOffset TurnStartedAt { get; internal set; }
    public ToolApprovalRequest? PendingApproval { get; internal set; }
    internal CancellationTokenSource? TurnCts { get; set; }
    internal TaskCompletionSource<bool>? ApprovalTcs { get; set; }

    // Per-session UI draft & view state (accessed on UI thread)
    public string DraftPrompt { get; set; } = "";
    public List<AttachedImageRecord> AttachedImages { get; } = [];
    public string? FocusedAgentHandle { get; set; }
    public HashSet<int> ExpandedToolGroups { get; } = [];
    public Dictionary<string, HashSet<string>> ChoiceSelections { get; } = new();
    public Dictionary<string, string> ChoiceWriteIns { get; } = new();
    public HashSet<string> AnsweredChoices { get; } = [];

    public ChatSessionRuntime(string sessionId)
    {
        SessionId = sessionId;
    }

    public ChatSessionSnapshot GetSnapshot()
    {
        lock (SyncRoot)
        {
            return new ChatSessionSnapshot(
                SessionId,
                _timeline.ToArray(),
                CloneActivityNodes(Activity.RootAgents),
                IsRunning,
                IsStartingTurn,
                WorkingStatusLabel,
                TurnStartedAt,
                PendingApproval);
        }
    }

    internal void LoadHistoryLocked(IReadOnlyList<AgentMessage> history, IEnumerable<AgentProfile> profiles)
    {
        _timeline.Clear();
        foreach (var msg in history)
            _timeline.Add(new AgentEvent(AgentEventKind.TextDelta, msg.SenderHandle, msg.Content));
        Activity.SeedProfiles(profiles);
        HistoryLoaded = true;
    }

    internal void AppendEventLocked(AgentEvent evt)
    {
        if (evt.Kind == AgentEventKind.ToolCallCompleted &&
            _timeline.Count > 0 &&
            _timeline[^1].Kind == AgentEventKind.ToolCallStarted &&
            _timeline[^1].AgentHandle.Equals(evt.AgentHandle, StringComparison.OrdinalIgnoreCase) &&
            string.Equals(_timeline[^1].ToolName, evt.ToolName, StringComparison.OrdinalIgnoreCase))
        {
            _timeline[^1] = _timeline[^1] with { Text = evt.Text, IsError = evt.IsError };
            return;
        }

        if ((evt.Kind is AgentEventKind.TextDelta or AgentEventKind.ThinkingDelta) &&
            _timeline.Count > 0 &&
            _timeline[^1].Kind == evt.Kind &&
            _timeline[^1].AgentHandle.Equals(evt.AgentHandle, StringComparison.OrdinalIgnoreCase))
        {
            _timeline[^1] = _timeline[^1] with { Text = (_timeline[^1].Text ?? "") + (evt.Text ?? "") };
            return;
        }

        _timeline.Add(evt);
    }

    private static IReadOnlyList<AgentActivityNode> CloneActivityNodes(IReadOnlyList<AgentActivityNode> nodes)
    {
        var copy = new List<AgentActivityNode>(nodes.Count);
        foreach (var n in nodes)
            copy.Add(CloneNode(n));
        return copy;
    }

    private static AgentActivityNode CloneNode(AgentActivityNode n)
    {
        var clone = new AgentActivityNode
        {
            Handle = n.Handle,
            DisplayName = n.DisplayName,
            DriverLabel = n.DriverLabel,
            ParentHandle = n.ParentHandle,
            State = n.State,
            CurrentProcess = n.CurrentProcess
        };
        clone.RecentSteps.AddRange(n.RecentSteps);
        foreach (var sub in n.Subagents)
            clone.Subagents.Add(CloneNode(sub));
        return clone;
    }
}

/// <summary>
/// Manages segregated per-session chat runtimes so multiple chat sessions can stream concurrently
/// without leaking messages, activity, approvals, or busy state into other sessions.
/// </summary>
public sealed class ChatSessionManager
{
    private readonly AgentStore _store;
    private readonly AgentOrchestrator _orchestrator;
    private readonly ProviderUsageCache? _usageCache;
    private readonly ConcurrentDictionary<string, ChatSessionRuntime> _sessions = new(StringComparer.Ordinal);

    /// <summary>
    /// Fired when a session's timeline or live status changes: (sessionId, shouldScrollToBottom).
    /// </summary>
    public event Action<string, bool>? SessionChanged;

    /// <summary>
    /// Fired when a session starts/stops running, updates its title, changes approval state, or is removed.
    /// </summary>
    public event Action<string>? SessionLifecycleChanged;

    public ChatSessionManager(
        AgentStore store,
        AgentOrchestrator orchestrator,
        ProviderUsageCache? usageCache = null)
    {
        _store = store;
        _orchestrator = orchestrator;
        _usageCache = usageCache;
    }

    public ChatSessionRuntime GetOrCreate(string sessionId) =>
        _sessions.GetOrAdd(sessionId, id => new ChatSessionRuntime(id));

    public bool IsSessionRunning(string sessionId)
    {
        if (!_sessions.TryGetValue(sessionId, out var runtime)) return false;
        lock (runtime.SyncRoot)
            return runtime.IsRunning;
    }

    public bool HasPendingApproval(string sessionId)
    {
        if (!_sessions.TryGetValue(sessionId, out var runtime)) return false;
        lock (runtime.SyncRoot)
            return runtime.PendingApproval is not null;
    }

    public async Task<ChatSessionRuntime> EnsureLoadedAsync(
        string sessionId,
        IEnumerable<AgentProfile> profiles,
        CancellationToken cancellationToken = default)
    {
        var runtime = GetOrCreate(sessionId);
        var profileList = profiles.ToList();

        bool needsLoad;
        lock (runtime.SyncRoot)
        {
            needsLoad = !runtime.HistoryLoaded && !runtime.IsRunning;
            if (!needsLoad && !runtime.IsRunning)
                runtime.Activity.SeedProfiles(profileList);
        }

        if (needsLoad)
        {
            var history = await _store.GetMessagesAsync(sessionId, cancellationToken);
            lock (runtime.SyncRoot)
            {
                if (!runtime.HistoryLoaded && !runtime.IsRunning)
                    runtime.LoadHistoryLocked(history, profileList);
            }
        }

        return runtime;
    }

    public void SeedProfilesIfIdle(string sessionId, IEnumerable<AgentProfile> profiles)
    {
        if (!_sessions.TryGetValue(sessionId, out var runtime)) return;
        lock (runtime.SyncRoot)
        {
            if (!runtime.IsRunning)
                runtime.Activity.SeedProfiles(profiles);
        }
    }

    public void AppendSystemError(string sessionId, string handle, string message)
    {
        var runtime = GetOrCreate(sessionId);
        lock (runtime.SyncRoot)
        {
            runtime.AppendEventLocked(new AgentEvent(AgentEventKind.Error, handle, message, IsError: true));
        }
        NotifyChanged(sessionId, shouldScrollToBottom: true);
    }

    public bool StartTurn(ChatTurnRequest request)
    {
        var runtime = GetOrCreate(request.SessionId);
        CancellationTokenSource cts;

        lock (runtime.SyncRoot)
        {
            if (runtime.IsRunning)
                return false;

            runtime.HistoryLoaded = true;
            runtime.AppendEventLocked(new AgentEvent(AgentEventKind.TextDelta, "user", request.PromptText));
            runtime.Activity.ResetForNewTurn();
            runtime.Activity.SeedProfiles(request.Profiles);
            runtime.Activity.ApplyEvent(new AgentEvent(AgentEventKind.ThinkingDelta, request.TargetHandle, "Starting…"));

            runtime.IsStartingTurn = true;
            runtime.IsRunning = true;
            runtime.WorkingStatusLabel = $"Starting {request.TargetDisplayName}…";
            runtime.TurnStartedAt = DateTimeOffset.UtcNow;
            runtime.PendingApproval = null;
            runtime.ApprovalTcs = null;

            cts = new CancellationTokenSource();
            runtime.TurnCts = cts;
        }

        NotifyChanged(request.SessionId, shouldScrollToBottom: true);
        NotifyLifecycle(request.SessionId);

        _ = Task.Run(() => RunTurnInBackgroundAsync(runtime, request, cts));
        return true;
    }

    public void CancelTurn(string sessionId)
    {
        if (!_sessions.TryGetValue(sessionId, out var runtime)) return;
        CancellationTokenSource? cts;
        lock (runtime.SyncRoot)
            cts = runtime.TurnCts;

        try { cts?.Cancel(); } catch { /* already disposed */ }
    }

    public void ResolveApproval(string sessionId, bool approved)
    {
        if (!_sessions.TryGetValue(sessionId, out var runtime)) return;
        TaskCompletionSource<bool>? tcs;
        lock (runtime.SyncRoot)
            tcs = runtime.ApprovalTcs;

        tcs?.TrySetResult(approved);
    }

    public void RemoveSession(string sessionId)
    {
        if (_sessions.TryRemove(sessionId, out var runtime))
        {
            CancellationTokenSource? cts;
            TaskCompletionSource<bool>? tcs;
            lock (runtime.SyncRoot)
            {
                cts = runtime.TurnCts;
                tcs = runtime.ApprovalTcs;
            }
            try { tcs?.TrySetCanceled(); } catch { }
            try { cts?.Cancel(); } catch { }
            NotifyLifecycle(sessionId);
        }
    }

    private async Task RunTurnInBackgroundAsync(ChatSessionRuntime runtime, ChatTurnRequest request, CancellationTokenSource cts)
    {
        try
        {
            var session = await _store.GetSessionAsync(request.SessionId, cts.Token);
            if (session is not null && AgentStore.IsDefaultSessionTitle(session.Title))
            {
                var derivedTitle = AgentStore.DeriveSessionTitle(request.PromptText);
                if (!string.Equals(derivedTitle, session.Title, StringComparison.Ordinal))
                {
                    await _store.UpdateSessionTitleAsync(request.SessionId, derivedTitle, cts.Token);
                    NotifyLifecycle(request.SessionId);
                }
            }

            await foreach (var evt in _orchestrator.SendUserMessageAsync(
                request.SessionId,
                request.WorkspacePath,
                request.PromptText,
                explicitAgentHandle: request.ExplicitAgentHandle,
                approvalHandler: (approvalReq, ct) => RequestApprovalAsync(runtime, approvalReq, ct),
                interactionMode: request.InteractionMode,
                modelOverride: request.ModelOverride,
                reasoningEffort: request.ReasoningEffort,
                permissionOverride: request.PermissionOverride,
                cancellationToken: cts.Token))
            {
                lock (runtime.SyncRoot)
                {
                    runtime.Activity.ApplyEvent(evt);
                    runtime.IsStartingTurn = false;
                    runtime.WorkingStatusLabel = ChatTimelineGrouper.FormatLiveActivity(evt);
                    if (evt.Kind != AgentEventKind.Completed)
                        runtime.AppendEventLocked(evt);
                }
                NotifyChanged(request.SessionId, shouldScrollToBottom: true);
            }

            if (_usageCache is not null)
            {
                try { await _usageCache.RefreshAsync(); } catch { /* best-effort */ }
            }
        }
        catch (OperationCanceledException)
        {
            lock (runtime.SyncRoot)
            {
                runtime.AppendEventLocked(new AgentEvent(AgentEventKind.Error, "system", "Stopped by user.", IsError: true));
            }
            NotifyChanged(request.SessionId, shouldScrollToBottom: true);
        }
        catch (Exception ex)
        {
            var handle = !string.IsNullOrWhiteSpace(request.ExplicitAgentHandle) ? request.ExplicitAgentHandle : "system";
            var errEvt = new AgentEvent(AgentEventKind.Error, handle, $"Agent error: {ex.Message}", IsError: true);
            lock (runtime.SyncRoot)
            {
                runtime.Activity.ApplyEvent(errEvt);
                runtime.AppendEventLocked(errEvt);
            }
            NotifyChanged(request.SessionId, shouldScrollToBottom: true);
        }
        finally
        {
            lock (runtime.SyncRoot)
            {
                runtime.IsStartingTurn = false;
                runtime.IsRunning = false;
                runtime.PendingApproval = null;
                runtime.ApprovalTcs = null;
                if (ReferenceEquals(runtime.TurnCts, cts))
                    runtime.TurnCts = null;
            }
            cts.Dispose();
            NotifyChanged(request.SessionId, shouldScrollToBottom: true);
            NotifyLifecycle(request.SessionId);
        }
    }

    private async Task<bool> RequestApprovalAsync(ChatSessionRuntime runtime, ToolApprovalRequest request, CancellationToken ct)
    {
        var tcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        lock (runtime.SyncRoot)
        {
            runtime.PendingApproval = request;
            runtime.IsStartingTurn = false;
            runtime.WorkingStatusLabel = $"Waiting for approval (@{request.AgentHandle} · {request.ToolName})…";
            runtime.Activity.MarkWaitingApproval(request);
            runtime.ApprovalTcs = tcs;
        }

        NotifyChanged(runtime.SessionId, shouldScrollToBottom: true);
        NotifyLifecycle(runtime.SessionId);

        using var reg = ct.Register(() => tcs.TrySetCanceled(ct));
        try
        {
            return await tcs.Task;
        }
        finally
        {
            lock (runtime.SyncRoot)
            {
                runtime.PendingApproval = null;
                if (ReferenceEquals(runtime.ApprovalTcs, tcs))
                    runtime.ApprovalTcs = null;
            }
            NotifyChanged(runtime.SessionId, shouldScrollToBottom: false);
            NotifyLifecycle(runtime.SessionId);
        }
    }

    private void NotifyChanged(string sessionId, bool shouldScrollToBottom) =>
        SessionChanged?.Invoke(sessionId, shouldScrollToBottom);

    private void NotifyLifecycle(string sessionId) =>
        SessionLifecycleChanged?.Invoke(sessionId);
}
