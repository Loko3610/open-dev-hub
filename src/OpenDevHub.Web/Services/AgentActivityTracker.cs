using OpenDevHub.Agents;

namespace OpenDevHub.Web.Services;

public enum AgentRunState
{
    Idle,
    Working,
    WaitingApproval,
    Completed,
    Error
}

public sealed class AgentActivityNode
{
    public required string Handle { get; init; }
    public string DisplayName { get; set; } = "";
    public string DriverLabel { get; set; } = "";
    public string? ParentHandle { get; set; }
    public AgentRunState State { get; set; } = AgentRunState.Idle;
    public string CurrentProcess { get; set; } = "Idle";
    public List<string> RecentSteps { get; } = [];
    public List<AgentActivityNode> Subagents { get; } = [];
}

/// <summary>
/// Tracks live status, current process, and nested subagents/handoffs categorized by each agent
/// for the right-side Activity Panel in the AI Chat tab.
/// </summary>
public sealed class AgentActivityTracker
{
    private readonly Dictionary<string, AgentActivityNode> _nodes = new(StringComparer.OrdinalIgnoreCase);

    public IReadOnlyList<AgentActivityNode> RootAgents =>
        _nodes.Values.Where(n => n.ParentHandle is null).ToList();

    public void SeedProfiles(IEnumerable<AgentProfile> profiles)
    {
        foreach (var p in profiles)
        {
            var node = GetOrCreate(p.Handle);
            node.DisplayName = p.Name;
            node.DriverLabel = p.DriverKind.ToString();
        }
    }

    public void ResetForNewTurn()
    {
        foreach (var n in _nodes.Values)
        {
            n.State = AgentRunState.Idle;
            n.CurrentProcess = "Idle";
            n.RecentSteps.Clear();
            n.Subagents.Clear();
            n.ParentHandle = null;
        }
    }

    public void MarkWaitingApproval(ToolApprovalRequest request)
    {
        var node = GetOrCreate(request.AgentHandle);
        node.State = AgentRunState.WaitingApproval;
        node.CurrentProcess = $"Waiting approval: {request.ToolName} ({request.Summary})";
        AddStep(node, node.CurrentProcess);
    }

    public void ApplyEvent(AgentEvent evt)
    {
        if (evt.AgentHandle is "user" or "system") return;

        var node = GetOrCreate(evt.AgentHandle);
        if (!string.IsNullOrWhiteSpace(evt.ParentAgentHandle) &&
            !evt.ParentAgentHandle.Equals(node.Handle, StringComparison.OrdinalIgnoreCase))
        {
            AttachSubagent(evt.ParentAgentHandle, node);
        }

        switch (evt.Kind)
        {
            case AgentEventKind.ThinkingDelta:
                node.State = AgentRunState.Working;
                node.CurrentProcess = "Thinking…";
                break;

            case AgentEventKind.TextDelta:
                node.State = AgentRunState.Working;
                node.CurrentProcess = "Writing response…";
                break;

            case AgentEventKind.ToolCallStarted:
                node.State = AgentRunState.Working;
                node.CurrentProcess = $"Running {evt.ToolName}";
                AddStep(node, $"▶ {evt.ToolName}: {Truncate(evt.ToolInput, 60)}");
                break;

            case AgentEventKind.ToolCallCompleted:
                node.State = AgentRunState.Working;
                node.CurrentProcess = $"Finished {evt.ToolName}";
                AddStep(node, $"{(evt.IsError ? "✗" : "✓")} {evt.ToolName}");
                break;

            case AgentEventKind.AgentHandoff when !string.IsNullOrWhiteSpace(evt.TargetAgentHandle):
                node.State = AgentRunState.Working;
                node.CurrentProcess = $"Delegated to @{evt.TargetAgentHandle}";
                AddStep(node, $"↪ Handed off to @{evt.TargetAgentHandle}");
                var child = GetOrCreate(evt.TargetAgentHandle);
                AttachSubagent(node.Handle, child);
                child.State = AgentRunState.Working;
                child.CurrentProcess = $"Queued: {Truncate(evt.Text, 50)}";
                break;

            case AgentEventKind.Completed:
                node.State = AgentRunState.Completed;
                node.CurrentProcess = "Done";
                break;

            case AgentEventKind.Error:
                node.State = AgentRunState.Error;
                node.CurrentProcess = Truncate(evt.Text, 70);
                AddStep(node, $"✗ {Truncate(evt.Text, 70)}");
                break;
        }
    }

    private AgentActivityNode GetOrCreate(string handle)
    {
        var key = handle.TrimStart('@').ToLowerInvariant();
        if (!_nodes.TryGetValue(key, out var node))
        {
            node = new AgentActivityNode { Handle = key, DisplayName = key };
            _nodes[key] = node;
        }
        return node;
    }

    private void AttachSubagent(string parentHandle, AgentActivityNode child)
    {
        var parent = GetOrCreate(parentHandle);
        if (parent.Handle.Equals(child.Handle, StringComparison.OrdinalIgnoreCase)) return;

        // Avoid cycles if subagent hands back to its own ancestor
        if (IsAncestor(child, parent.Handle)) return;

        child.ParentHandle = parent.Handle;
        if (!parent.Subagents.Any(s => s.Handle.Equals(child.Handle, StringComparison.OrdinalIgnoreCase)))
            parent.Subagents.Add(child);
    }

    private static bool IsAncestor(AgentActivityNode potentialAncestor, string handle) =>
        potentialAncestor.Subagents.Any(s =>
            s.Handle.Equals(handle, StringComparison.OrdinalIgnoreCase) || IsAncestor(s, handle));

    private static void AddStep(AgentActivityNode node, string text)
    {
        node.RecentSteps.Add(text);
        if (node.RecentSteps.Count > 8)
            node.RecentSteps.RemoveAt(0);
    }

    private static string Truncate(string? value, int max)
    {
        if (string.IsNullOrWhiteSpace(value)) return "";
        var clean = value.Replace('\n', ' ').Trim();
        return clean.Length <= max ? clean : clean[..max] + "…";
    }
}
