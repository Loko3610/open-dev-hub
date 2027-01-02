using System.Text.Json;
using System.Text.RegularExpressions;
using OpenDevHub.Agents;

namespace OpenDevHub.Web.Services;

public sealed record PlanStepItem(string Title, string Status);

public sealed record ChatTimelineEntry(
    int StartIndex,
    AgentEvent? Event,
    IReadOnlyList<AgentEvent>? ToolGroup)
{
    public bool IsToolGroup => ToolGroup is { Count: > 0 };
}

/// <summary>
/// Groups runs of more than <see cref="DefaultCollapseThreshold"/> consecutive tool call events
/// into a single expandable/collapsible group while preserving plan step cards (updating an
/// agent's existing plan card in place within the same turn) and other events.
/// </summary>
public static partial class ChatTimelineGrouper
{
    public const int DefaultCollapseThreshold = 5;

    public static IReadOnlyList<ChatTimelineEntry> Group(
        IEnumerable<AgentEvent> events,
        int collapseThreshold = DefaultCollapseThreshold,
        IReadOnlySet<string>? runningTerminalIds = null)
    {
        var result = new List<ChatTimelineEntry>();
        var pendingTools = new List<AgentEvent>();
        var pendingStartIndex = 0;
        var activePlanIndexByAgent = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var index = 0;

        void FlushPending()
        {
            if (pendingTools.Count == 0) return;

            if (pendingTools.Count > collapseThreshold)
            {
                result.Add(new ChatTimelineEntry(pendingStartIndex, null, pendingTools.ToArray()));
            }
            else
            {
                for (var i = 0; i < pendingTools.Count; i++)
                    result.Add(new ChatTimelineEntry(pendingStartIndex + i, pendingTools[i], null));
            }
            pendingTools.Clear();
        }

        foreach (var evt in events)
        {
            if (string.Equals(evt.AgentHandle, "user", StringComparison.OrdinalIgnoreCase))
            {
                FlushPending();
                activePlanIndexByAgent.Clear();
                result.Add(new ChatTimelineEntry(index, evt, null));
            }
            else if (IsPlanStepsEvent(evt))
            {
                var agentKey = evt.AgentHandle ?? "";
                if (activePlanIndexByAgent.TryGetValue(agentKey, out var existingIdx))
                {
                    result[existingIdx] = result[existingIdx] with { Event = evt };
                }
                else
                {
                    FlushPending();
                    activePlanIndexByAgent[agentKey] = result.Count;
                    result.Add(new ChatTimelineEntry(index, evt, null));
                }
            }
            else if (IsRunningTerminalEvent(evt, runningTerminalIds))
            {
                FlushPending();
                result.Add(new ChatTimelineEntry(index, evt, null));
            }
            else if (IsCollapsibleToolEvent(evt))
            {
                if (pendingTools.Count == 0)
                    pendingStartIndex = index;
                pendingTools.Add(evt);
            }
            else
            {
                FlushPending();
                result.Add(new ChatTimelineEntry(index, evt, null));
            }
            index++;
        }

        FlushPending();
        return result;
    }

    public static bool IsRunningTerminalEvent(AgentEvent evt, IReadOnlySet<string>? runningTerminalIds) =>
        runningTerminalIds is { Count: > 0 } &&
        !string.IsNullOrWhiteSpace(evt.ToolCallId) &&
        IsTerminalEvent(evt) &&
        runningTerminalIds.Contains(evt.ToolCallId);

    public static bool IsPlanStepsEvent(AgentEvent evt) =>
        (evt.Kind == AgentEventKind.ToolCallStarted || evt.Kind == AgentEventKind.ToolCallCompleted) &&
        TryParsePlanSteps(evt.ToolName, evt.ToolInput) is { Count: > 0 };

    public static bool IsTerminalTool(string? toolName) =>
        !string.IsNullOrWhiteSpace(toolName) &&
        toolName.Trim().ToLowerInvariant() is
            "run_command" or "run_shell" or "bash" or "shell" or "exec" or "execute_command" or "terminal";

    public static bool IsTerminalEvent(AgentEvent evt) =>
        (evt.Kind == AgentEventKind.ToolCallStarted || evt.Kind == AgentEventKind.ToolCallCompleted) &&
        IsTerminalTool(evt.ToolName);

    public static bool IsCollapsibleToolEvent(AgentEvent evt) =>
        (evt.Kind == AgentEventKind.ToolCallStarted || evt.Kind == AgentEventKind.ToolCallCompleted) &&
        !IsPlanStepsEvent(evt);

    public static (string Title, string CommandLine) ParseTerminalCommandInfo(string? toolName, string? toolInput)
    {
        var commandLine = "";
        var summary = "";

        if (!string.IsNullOrWhiteSpace(toolInput))
        {
            try
            {
                using var doc = JsonDocument.Parse(toolInput);
                var root = doc.RootElement;
                if (root.ValueKind == JsonValueKind.Object)
                {
                    foreach (var key in new[] { "CommandLine", "command", "cmd", "script" })
                    {
                        if (root.TryGetProperty(key, out var val) && val.ValueKind == JsonValueKind.String)
                        {
                            var s = val.GetString()?.Trim() ?? "";
                            if (s.Length > 0)
                            {
                                commandLine = s;
                                break;
                            }
                        }
                    }

                    foreach (var key in new[] { "toolSummary", "summary", "description", "title" })
                    {
                        if (root.TryGetProperty(key, out var val) && val.ValueKind == JsonValueKind.String)
                        {
                            var s = val.GetString()?.Trim() ?? "";
                            if (s.Length > 0)
                            {
                                summary = s;
                                break;
                            }
                        }
                    }
                }
            }
            catch
            {
                commandLine = toolInput.Trim();
            }
        }

        if (string.IsNullOrWhiteSpace(commandLine))
            commandLine = toolName?.Trim() ?? "terminal";

        var title = !string.IsNullOrWhiteSpace(summary)
            ? summary
            : DeriveShortCommandTitle(commandLine);

        return (title, commandLine);
    }

    private static string DeriveShortCommandTitle(string commandLine)
    {
        var firstLine = commandLine
            .Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries)
            .FirstOrDefault()?.Trim() ?? commandLine.Trim();
        if (firstLine.Length <= 34)
            return firstLine;
        return firstLine[..31] + "…";
    }

    public static int? TryParseExitCode(string? output)
    {
        if (string.IsNullOrWhiteSpace(output)) return null;
        var match = ExitCodeRegex().Match(output);
        return match.Success && int.TryParse(match.Groups[1].Value, out var code) ? code : null;
    }

    [GeneratedRegex(@"(?:Command exited with code|exit=)\s*(-?\d+)", RegexOptions.IgnoreCase)]
    private static partial Regex ExitCodeRegex();

    public static IReadOnlyList<PlanStepItem>? TryParsePlanSteps(string? toolName, string? toolInput)
    {
        if (!string.Equals(toolName, "update_steps", StringComparison.OrdinalIgnoreCase) || string.IsNullOrWhiteSpace(toolInput))
            return null;
        try
        {
            using var doc = JsonDocument.Parse(toolInput);
            if (!doc.RootElement.TryGetProperty("steps", out var arr) || arr.ValueKind != JsonValueKind.Array)
                return null;
            var list = new List<PlanStepItem>();
            foreach (var el in arr.EnumerateArray())
            {
                var title = el.TryGetProperty("title", out var t) ? t.GetString() : null;
                var status = el.TryGetProperty("status", out var s) ? s.GetString() : "pending";
                if (!string.IsNullOrWhiteSpace(title))
                    list.Add(new PlanStepItem(title, status ?? "pending"));
            }
            return list;
        }
        catch
        {
            return null;
        }
    }

    public static (string Verb, string Target) FormatToolSummary(string? toolName, string? toolInput)
    {
        var name = toolName?.Trim() ?? "tool";
        var verb = name.ToLowerInvariant() switch
        {
            "read_file" or "view_file" => "Read",
            "edit_file" or "replace_file_content" or "multi_replace_file_content" => "Edited",
            "write_file" or "write_to_file" => "Created",
            "run_command" or "run_shell" => "Ran",
            "list_files" or "list_dir" => "Listed",
            "search_files" or "grep_search" or "find_by_name" => "Searched",
            "search_web" => "Searched web",
            _ => name.Replace('_', ' ')
        };

        var target = "";
        if (!string.IsNullOrWhiteSpace(toolInput))
        {
            try
            {
                using var doc = JsonDocument.Parse(toolInput);
                var root = doc.RootElement;
                if (root.ValueKind == JsonValueKind.Object)
                {
                    foreach (var key in new[] { "toolSummary", "Path", "path", "CommandLine", "command", "query", "TargetFile", "DirectoryPath" })
                    {
                        if (root.TryGetProperty(key, out var val) && val.ValueKind == JsonValueKind.String)
                        {
                            var s = val.GetString() ?? "";
                            if (key is "Path" or "path" or "TargetFile")
                                s = Path.GetFileName(s);
                            target = s.Length > 72 ? s[..69] + "…" : s;
                            break;
                        }
                    }
                }
            }
            catch
            {
                target = toolInput.Length > 72 ? toolInput[..69] + "…" : toolInput;
            }
        }

        return (verb, target);
    }

    public static string FormatToolGroupBreakdown(IReadOnlyList<AgentEvent> items)
    {
        if (items.Count == 0) return "";

        var counts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var order = new List<string>();
        foreach (var item in items)
        {
            var (verb, _) = FormatToolSummary(item.ToolName, item.ToolInput);
            var key = verb.ToLowerInvariant();
            if (!counts.ContainsKey(key))
            {
                counts[key] = 0;
                order.Add(key);
            }
            counts[key]++;
        }

        return string.Join(", ", order.Select(k => $"{counts[k]} {k}"));
    }

    public static string FormatLiveActivity(AgentEvent evt)
    {
        var handle = string.IsNullOrWhiteSpace(evt.AgentHandle) ? "agent" : evt.AgentHandle;
        return evt.Kind switch
        {
            AgentEventKind.ToolCallStarted => FormatLiveToolActivity(handle, evt.ToolName, evt.ToolInput),
            AgentEventKind.ToolOutputDelta => FormatLiveToolActivity(handle, evt.ToolName, evt.ToolInput),
            AgentEventKind.ToolCallCompleted => $"@{handle} · Thinking…",
            AgentEventKind.ThinkingDelta => $"@{handle} · Thinking…",
            AgentEventKind.AgentHandoff when !string.IsNullOrWhiteSpace(evt.TargetAgentHandle) =>
                $"Handing off to @{evt.TargetAgentHandle}…",
            AgentEventKind.TextDelta => $"@{handle} · Responding…",
            _ => $"@{handle} · Working…"
        };
    }

    private static string FormatLiveToolActivity(string handle, string? toolName, string? toolInput)
    {
        var name = toolName?.Trim() ?? "tool";
        var action = name.ToLowerInvariant() switch
        {
            "read_file" or "view_file" => "Reading",
            "edit_file" or "replace_file_content" or "multi_replace_file_content" => "Editing",
            "write_file" or "write_to_file" => "Writing",
            "run_command" or "run_shell" => "Running",
            "list_files" or "list_dir" => "Listing",
            "search_files" or "grep_search" or "find_by_name" => "Searching",
            "search_web" => "Searching web",
            "update_steps" => "Updating plan",
            _ => $"Running {name.Replace('_', ' ')}"
        };

        var (_, target) = FormatToolSummary(toolName, toolInput);
        return string.IsNullOrWhiteSpace(target)
            ? $"@{handle} · {action}…"
            : $"@{handle} · {action} {target}…";
    }

    public static string FormatElapsed(TimeSpan elapsed)
    {
        if (elapsed <= TimeSpan.Zero) return "0s";
        if (elapsed.TotalSeconds < 60) return $"{(int)elapsed.TotalSeconds}s";
        if (elapsed.TotalHours < 1) return $"{(int)elapsed.TotalMinutes}m {elapsed.Seconds:D2}s";
        return $"{(int)elapsed.TotalHours}h {elapsed.Minutes:D2}m";
    }
}
