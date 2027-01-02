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

public enum TerminalProcessStatus
{
    Running,
    Completed,
    Failed
}

public sealed record SessionTerminalProcess(
    string Id,
    string AgentHandle,
    string ToolName,
    string Title,
    string CommandLine,
    string Output,
    TerminalProcessStatus Status,
    int? ExitCode,
    DateTimeOffset StartedAt,
    DateTimeOffset? CompletedAt);

public sealed record ChatSessionSnapshot(
    string SessionId,
    IReadOnlyList<AgentEvent> Timeline,
    IReadOnlyList<AgentActivityNode> RootAgents,
    bool IsRunning,
    bool IsStartingTurn,
    string WorkingStatusLabel,
    DateTimeOffset TurnStartedAt,
    ToolApprovalRequest? PendingApproval,
    IReadOnlyList<SessionTerminalProcess> Terminals,
    IReadOnlyList<string> OpenTerminalIds,
    string? ActiveTerminalId);

/// <summary>
/// Per-session live runtime state: segregated timeline, execution lifecycle, approval prompt,
/// agent activity tracker, per-session console tabs, and unsent UI draft/view state.
/// </summary>
public sealed class ChatSessionRuntime
{
    internal readonly object SyncRoot = new();
    private readonly List<AgentEvent> _timeline = [];
    private readonly List<SessionTerminalProcess> _terminals = [];
    private readonly List<string> _openTerminalIds = [];
    private string? _activeTerminalId;
    private int _turnSequence;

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
                PendingApproval,
                _terminals.ToArray(),
                _openTerminalIds.ToArray(),
                _activeTerminalId);
        }
    }

    internal void BeginNewTurnLocked()
    {
        _turnSequence++;
    }

    internal bool OpenTerminalLocked(string terminalId)
    {
        if (string.IsNullOrWhiteSpace(terminalId) || !_terminals.Any(t => t.Id == terminalId))
            return false;

        if (!_openTerminalIds.Contains(terminalId, StringComparer.Ordinal))
            _openTerminalIds.Add(terminalId);

        _activeTerminalId = terminalId;
        return true;
    }

    internal bool SelectTerminalLocked(string terminalId)
    {
        if (string.IsNullOrWhiteSpace(terminalId) || !_openTerminalIds.Contains(terminalId, StringComparer.Ordinal))
            return false;

        _activeTerminalId = terminalId;
        return true;
    }

    internal bool CloseTerminalLocked(string terminalId)
    {
        var idx = _openTerminalIds.FindIndex(id => string.Equals(id, terminalId, StringComparison.Ordinal));
        if (idx < 0) return false;

        _openTerminalIds.RemoveAt(idx);
        if (string.Equals(_activeTerminalId, terminalId, StringComparison.Ordinal))
        {
            _activeTerminalId = _openTerminalIds.Count == 0
                ? null
                : _openTerminalIds[Math.Min(idx, _openTerminalIds.Count - 1)];
        }
        return true;
    }

    internal bool CloseAllTerminalsLocked()
    {
        if (_openTerminalIds.Count == 0 && _activeTerminalId is null)
            return false;

        _openTerminalIds.Clear();
        _activeTerminalId = null;
        return true;
    }

    internal void FinalizeRunningTerminalsLocked(bool failed)
    {
        var now = DateTimeOffset.UtcNow;
        for (var i = 0; i < _terminals.Count; i++)
        {
            var term = _terminals[i];
            if (term.Status == TerminalProcessStatus.Running)
            {
                _terminals[i] = term with
                {
                    Status = failed ? TerminalProcessStatus.Failed : TerminalProcessStatus.Completed,
                    ExitCode = term.ExitCode ?? (failed ? -1 : 0),
                    CompletedAt = now
                };
            }
        }
    }

    private string ResolveTurnTerminalId(AgentEvent evt)
    {
        var raw = !string.IsNullOrWhiteSpace(evt.ToolCallId)
            ? evt.ToolCallId
            : $"{evt.ToolName}:{evt.ToolInput}";
        return $"t{_turnSequence}:{evt.AgentHandle}:{raw}";
    }

    private int FindTerminalIndexLocked(AgentEvent evt)
    {
        var candidateId = ResolveTurnTerminalId(evt);
        for (var i = _terminals.Count - 1; i >= 0; i--)
        {
            if (string.Equals(_terminals[i].Id, candidateId, StringComparison.Ordinal))
                return i;
        }

        // Fallback to most recent running terminal for the same agent + tool
        for (var i = _terminals.Count - 1; i >= 0; i--)
        {
            if (_terminals[i].Status == TerminalProcessStatus.Running &&
                _terminals[i].AgentHandle.Equals(evt.AgentHandle, StringComparison.OrdinalIgnoreCase) &&
                string.Equals(_terminals[i].ToolName, evt.ToolName, StringComparison.OrdinalIgnoreCase))
            {
                return i;
            }
        }

        return -1;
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
        if (evt.Kind == AgentEventKind.ToolOutputDelta)
        {
            if (ChatTimelineGrouper.IsTerminalTool(evt.ToolName))
            {
                var termIdx = FindTerminalIndexLocked(evt);
                if (termIdx >= 0 && !string.IsNullOrEmpty(evt.Text))
                {
                    var term = _terminals[termIdx];
                    _terminals[termIdx] = term with { Output = term.Output + evt.Text };
                }
            }
            return;
        }

        if (evt.Kind == AgentEventKind.ToolCallStarted && ChatTimelineGrouper.IsTerminalTool(evt.ToolName))
        {
            var resolvedId = ResolveTurnTerminalId(evt);
            if (_terminals.Any(t => string.Equals(t.Id, resolvedId, StringComparison.Ordinal)))
                resolvedId = $"{resolvedId}:{_terminals.Count}";

            var (title, commandLine) = ChatTimelineGrouper.ParseTerminalCommandInfo(evt.ToolName, evt.ToolInput);
            _terminals.Add(new SessionTerminalProcess(
                Id: resolvedId,
                AgentHandle: evt.AgentHandle,
                ToolName: evt.ToolName ?? "run_command",
                Title: title,
                CommandLine: commandLine,
                Output: "",
                Status: TerminalProcessStatus.Running,
                ExitCode: null,
                StartedAt: DateTimeOffset.UtcNow,
                CompletedAt: null));

            _timeline.Add(evt with { ToolCallId = resolvedId });
            return;
        }

        if (evt.Kind == AgentEventKind.ToolCallCompleted)
        {
            string? matchedTerminalId = null;
            if (ChatTimelineGrouper.IsTerminalTool(evt.ToolName))
            {
                var termIdx = FindTerminalIndexLocked(evt);
                if (termIdx >= 0)
                {
                    var term = _terminals[termIdx];
                    matchedTerminalId = term.Id;
                    var exitCode = ChatTimelineGrouper.TryParseExitCode(evt.Text) ?? (evt.IsError ? 1 : 0);
                    var nextOutput = !string.IsNullOrEmpty(evt.Text) ? evt.Text : term.Output;
                    _terminals[termIdx] = term with
                    {
                        Output = nextOutput,
                        Status = evt.IsError ? TerminalProcessStatus.Failed : TerminalProcessStatus.Completed,
                        ExitCode = exitCode,
                        CompletedAt = DateTimeOffset.UtcNow
                    };
                }
            }

            // Update the matching ToolCallStarted entry in place (searching backwards for parallel calls)
            for (var i = _timeline.Count - 1; i >= 0; i--)
            {
                var candidate = _timeline[i];
                if (candidate.Kind != AgentEventKind.ToolCallStarted) continue;

                var idMatches = !string.IsNullOrEmpty(matchedTerminalId) &&
                    string.Equals(candidate.ToolCallId, matchedTerminalId, StringComparison.Ordinal);
                var rawIdMatches = !string.IsNullOrEmpty(evt.ToolCallId) &&
                    string.Equals(candidate.ToolCallId, evt.ToolCallId, StringComparison.Ordinal);
                var fallbackMatches = i == _timeline.Count - 1 &&
                    candidate.AgentHandle.Equals(evt.AgentHandle, StringComparison.OrdinalIgnoreCase) &&
                    string.Equals(candidate.ToolName, evt.ToolName, StringComparison.OrdinalIgnoreCase);

                if (idMatches || rawIdMatches || fallbackMatches)
                {
                    _timeline[i] = candidate with
                    {
                        Kind = AgentEventKind.ToolCallCompleted,
                        Text = evt.Text ?? candidate.Text,
                        IsError = evt.IsError
                    };
                    return;
                }
            }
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
            runtime.BeginNewTurnLocked();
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

    public void OpenTerminal(string sessionId, string terminalId)
    {
        if (!_sessions.TryGetValue(sessionId, out var runtime)) return;
        bool changed;
        lock (runtime.SyncRoot)
            changed = runtime.OpenTerminalLocked(terminalId);
        if (changed)
            NotifyChanged(sessionId, shouldScrollToBottom: false);
    }

    public void SelectTerminal(string sessionId, string terminalId)
    {
        if (!_sessions.TryGetValue(sessionId, out var runtime)) return;
        bool changed;
        lock (runtime.SyncRoot)
            changed = runtime.SelectTerminalLocked(terminalId);
        if (changed)
            NotifyChanged(sessionId, shouldScrollToBottom: false);
    }

    public void CloseTerminal(string sessionId, string terminalId)
    {
        if (!_sessions.TryGetValue(sessionId, out var runtime)) return;
        bool changed;
        lock (runtime.SyncRoot)
            changed = runtime.CloseTerminalLocked(terminalId);
        if (changed)
            NotifyChanged(sessionId, shouldScrollToBottom: false);
    }

    public void CloseAllTerminals(string sessionId)
    {
        if (!_sessions.TryGetValue(sessionId, out var runtime)) return;
        bool changed;
        lock (runtime.SyncRoot)
            changed = runtime.CloseAllTerminalsLocked();
        if (changed)
            NotifyChanged(sessionId, shouldScrollToBottom: false);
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
                NotifyChanged(request.SessionId, shouldScrollToBottom: evt.Kind != AgentEventKind.ToolOutputDelta);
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
                runtime.FinalizeRunningTerminalsLocked(failed: true);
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
                runtime.FinalizeRunningTerminalsLocked(failed: true);
                runtime.Activity.ApplyEvent(errEvt);
                runtime.AppendEventLocked(errEvt);
            }
            NotifyChanged(request.SessionId, shouldScrollToBottom: true);
        }
        finally
        {
            lock (runtime.SyncRoot)
            {
                runtime.FinalizeRunningTerminalsLocked(failed: false);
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
