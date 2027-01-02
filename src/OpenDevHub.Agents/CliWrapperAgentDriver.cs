using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading.Channels;
using OpenDevHub.Security;

namespace OpenDevHub.Agents;

/// <summary>
/// Runs external coding CLI wrappers (claude, gemini, codex, agy, opencode, aider, or custom)
/// inside the workspace directory and streams output as normalized AgentEvents.
/// </summary>
public sealed partial class CliWrapperAgentDriver(ISecretStore? secretStore = null) : IAgentDriver
{
    public bool CanHandle(AgentDriverKind kind) => kind == AgentDriverKind.CliWrapper;

    public async IAsyncEnumerable<AgentEvent> RunTurnAsync(
        AgentTurnContext context,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        var preset = CliAgentPresets.Find(context.Agent.CliPresetId);
        var command = !string.IsNullOrWhiteSpace(preset?.Command)
            ? preset.Command
            : context.Agent.ModelOrCommand;

        if (string.IsNullOrWhiteSpace(command))
        {
            yield return new AgentEvent(AgentEventKind.Error, context.Agent.Handle, "CLI command is empty.", IsError: true);
            yield break;
        }

        var (resolvedCmd, fullPathEnv) = ResolveExecutable(command);

        var psi = new ProcessStartInfo
        {
            FileName = resolvedCmd,
            WorkingDirectory = context.WorkspacePath,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true
        };
        psi.Environment["PATH"] = fullPathEnv;

        foreach (var arg in BuildArguments(context, preset))
            psi.ArgumentList.Add(arg);

        psi.Environment["SSH_CONNECTION"] = "1";

        if (secretStore is not null &&
            !string.IsNullOrWhiteSpace(context.Agent.CredentialSecretId) &&
            !string.IsNullOrWhiteSpace(preset?.EnvApiKeyName))
        {
            var apiKey = await secretStore.GetSecretAsync(context.Agent.CredentialSecretId, cancellationToken);
            if (!string.IsNullOrEmpty(apiKey))
                psi.Environment[preset.EnvApiKeyName] = apiKey;
        }

        var peerHandles = context.AvailableAgents
            .Where(a => !a.Handle.Equals(context.Agent.Handle, StringComparison.OrdinalIgnoreCase))
            .Select(a => a.Handle)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        var isStreamJson = psi.ArgumentList.Contains("stream-json");
        var seenTools = new HashSet<string>(StringComparer.Ordinal);
        var streamedText = false;
        long totalInputTokens = 0;
        long totalOutputTokens = 0;
        string? capturedSessionId = null;

        var channel = Channel.CreateUnbounded<AgentEvent>();
        using var proc = new Process { StartInfo = psi };

        proc.OutputDataReceived += (_, e) =>
        {
            if (e.Data is null) return;

            if (isStreamJson)
            {
                var parsed = ParseStreamJsonLine(e.Data, context.Agent.Handle, seenTools, peerHandles, streamedText);
                if (parsed.EmittedText) streamedText = true;
                if (parsed.InputTokens > 0) totalInputTokens = parsed.InputTokens;
                if (parsed.OutputTokens > 0) totalOutputTokens = parsed.OutputTokens;
                var newlyCaptured = !string.IsNullOrWhiteSpace(parsed.SessionId) &&
                    !string.Equals(parsed.SessionId, capturedSessionId, StringComparison.Ordinal);
                if (newlyCaptured)
                    capturedSessionId = parsed.SessionId;
                for (var i = 0; i < parsed.Events.Count; i++)
                {
                    var ev = parsed.Events[i];
                    if (i == 0 && newlyCaptured && ev.ExternalSessionId is null)
                        ev = ev with { ExternalSessionId = capturedSessionId };
                    channel.Writer.TryWrite(ev);
                }
                return;
            }

            if (peerHandles.Count > 0 &&
                TryParseHandoffLine(e.Data, out var target, out var task) &&
                peerHandles.Contains(target))
            {
                channel.Writer.TryWrite(new AgentEvent(
                    AgentEventKind.AgentHandoff,
                    context.Agent.Handle,
                    Text: task,
                    TargetAgentHandle: target));
                return;
            }
            channel.Writer.TryWrite(new AgentEvent(AgentEventKind.TextDelta, context.Agent.Handle, e.Data + "\n"));
        };
        proc.ErrorDataReceived += (_, e) =>
        {
            if (e.Data is null) return;
            // Strip terminal spinner carriage-return frames and ANSI color sequences
            var frame = e.Data.Contains('\r')
                ? e.Data.Split('\r', StringSplitOptions.RemoveEmptyEntries).LastOrDefault() ?? ""
                : e.Data;
            var cleaned = AnsiEscapeRegex().Replace(frame, "").Trim();
            if (cleaned.Length > 0)
                channel.Writer.TryWrite(new AgentEvent(AgentEventKind.ThinkingDelta, context.Agent.Handle, cleaned + "\n"));
        };

        proc.Start();
        proc.BeginOutputReadLine();
        proc.BeginErrorReadLine();

        _ = Task.Run(async () =>
        {
            try
            {
                await proc.WaitForExitAsync(cancellationToken);
                channel.Writer.TryWrite(proc.ExitCode == 0
                    ? new AgentEvent(
                        AgentEventKind.Completed,
                        context.Agent.Handle,
                        InputTokens: totalInputTokens > 0 ? totalInputTokens : null,
                        OutputTokens: totalOutputTokens > 0 ? totalOutputTokens : null,
                        ExternalSessionId: capturedSessionId)
                    : new AgentEvent(
                        AgentEventKind.Error,
                        context.Agent.Handle,
                        $"CLI exited with code {proc.ExitCode}.",
                        IsError: true,
                        ExternalSessionId: capturedSessionId));
            }
            catch (OperationCanceledException)
            {
                try { proc.Kill(entireProcessTree: true); } catch { /* best-effort */ }
            }
            finally
            {
                channel.Writer.TryComplete();
            }
        }, CancellationToken.None);

        await foreach (var evt in channel.Reader.ReadAllAsync(cancellationToken))
            yield return evt;
    }

    public static IReadOnlyList<string> BuildArguments(AgentTurnContext context, CliAgentPreset? preset)
    {
        var args = new List<string>();
        var model = context.Agent.ModelOrCommand?.Trim() ?? "";
        var reasoning = context.ReasoningEffort?.Trim() ?? "";
        var externalSessionId = context.Session.GetExternalSessionId(context.Agent.Handle);
        var hasCustomTemplate = !string.IsNullOrWhiteSpace(context.Agent.CliArgsTemplate);
        var useNativeResume = !string.IsNullOrWhiteSpace(externalSessionId)
            && (hasCustomTemplate
                ? context.Agent.CliArgsTemplate!.Contains("{session}", StringComparison.Ordinal)
                : !string.IsNullOrWhiteSpace(preset?.ResumeFlag));
        var effectivePrompt = BuildEffectivePrompt(context, hasNativeSession: useNativeResume);

        if (hasCustomTemplate)
        {
            foreach (var token in context.Agent.CliArgsTemplate!.Split(' ', StringSplitOptions.RemoveEmptyEntries))
            {
                var expanded = token switch
                {
                    "{prompt}" => effectivePrompt,
                    "{model}" => model,
                    "{reasoning}" => reasoning.ToLowerInvariant(),
                    "{session}" => externalSessionId ?? "",
                    _ => token
                };
                args.Add(expanded);
            }

            if (!context.Agent.CliArgsTemplate.Contains("{prompt}", StringComparison.Ordinal))
                args.Add(effectivePrompt);
            return args;
        }

        if (preset is not null)
        {
            args.AddRange(preset.DefaultArgs);

            if (useNativeResume)
            {
                args.Add(preset.ResumeFlag!);
                args.Add(externalSessionId!);
            }

            var hasConcreteModel = !string.IsNullOrWhiteSpace(model)
                && !model.Equals("default", StringComparison.OrdinalIgnoreCase)
                && !model.StartsWith("Default (", StringComparison.OrdinalIgnoreCase)
                && !model.Equals(preset.Command, StringComparison.OrdinalIgnoreCase);

            if (!string.IsNullOrEmpty(preset.ModelFlag) && hasConcreteModel)
            {
                var resolvedModel = preset.Id.Equals("agy", StringComparison.OrdinalIgnoreCase)
                    ? NormalizeAgyModel(model, reasoning)
                    : model;
                args.Add(preset.ModelFlag);
                args.Add(resolvedModel);
            }

            var hasConcreteReasoning = !string.IsNullOrWhiteSpace(reasoning)
                && !reasoning.Equals("default", StringComparison.OrdinalIgnoreCase)
                && !reasoning.Equals("off", StringComparison.OrdinalIgnoreCase);

            if (!string.IsNullOrEmpty(preset.ReasoningFlag) && hasConcreteReasoning)
            {
                args.Add(preset.ReasoningFlag);
                args.Add(reasoning.ToLowerInvariant());
            }

            if (preset.Id.Equals("agy", StringComparison.OrdinalIgnoreCase))
            {
                if (context.InteractionMode == AgentInteractionMode.Plan ||
                    context.Agent.ApprovalPolicy == ToolApprovalPolicy.ReadOnly)
                {
                    args.Add("--mode");
                    args.Add("plan");
                }
                else if (context.Agent.ApprovalPolicy == ToolApprovalPolicy.AutoApprove)
                {
                    args.Add("--dangerously-skip-permissions");
                }
                else
                {
                    // Avoid --mode auto which fails on Ubuntu 24.04 AppArmor userns restriction
                    args.Add("--mode");
                    args.Add("accept-edits");
                }
            }
            else if (preset.Id.Equals("claude", StringComparison.OrdinalIgnoreCase) &&
                     context.Agent.ApprovalPolicy == ToolApprovalPolicy.AutoApprove &&
                     context.InteractionMode != AgentInteractionMode.Plan)
            {
                args.Add("--dangerously-skip-permissions");
            }

            if (!string.IsNullOrEmpty(preset.PromptFlag))
                args.Add(preset.PromptFlag);

            args.Add(effectivePrompt);
            return args;
        }

        args.Add(effectivePrompt);
        return args;
    }

    private const int MaxHistoryMessages = 20;
    private const int MaxHistoryChars = 12_000;
    private const int MaxSingleMessageChars = 2_000;

    public static string BuildEffectivePrompt(AgentTurnContext context, bool hasNativeSession = false)
    {
        var peers = context.AvailableAgents
            .Where(a => !a.Handle.Equals(context.Agent.Handle, StringComparison.OrdinalIgnoreCase))
            .Select(a => $"@{a.Handle} ({a.Name})")
            .ToList();

        var historyBlock = BuildHistoryBlock(context, hasNativeSession);

        if (peers.Count == 0 && string.IsNullOrEmpty(historyBlock))
            return context.Prompt;

        var sections = new List<string>(3);
        if (peers.Count > 0)
        {
            sections.Add($"""
                [Multi-Agent Team] You are @{context.Agent.Handle}. Peer agents available: {string.Join(", ", peers)}.
                If you want a peer agent to handle a subtask, put a standalone line: HANDOFF @<handle>: <task>
                """);
        }

        if (!string.IsNullOrEmpty(historyBlock))
            sections.Add(historyBlock);

        sections.Add(context.Prompt);
        return string.Join("\n\n", sections);
    }

    private static string BuildHistoryBlock(AgentTurnContext context, bool hasNativeSession)
    {
        var history = context.History;
        if (history.Count == 0)
            return "";

        // AgentOrchestrator persists the current turn before invoking the driver; exclude that trailing duplicate
        var endExclusive = history.Count;
        var last = history[endExclusive - 1];
        if (string.Equals(last.Content, context.Prompt, StringComparison.Ordinal) &&
            last.SenderRole.Equals("user", StringComparison.OrdinalIgnoreCase))
        {
            endExclusive--;
        }
        else if (last.SenderRole.Equals("agent", StringComparison.OrdinalIgnoreCase) &&
                 string.Equals(context.Prompt, $"Message from @{last.SenderHandle}: {last.Content}", StringComparison.Ordinal))
        {
            endExclusive--;
        }

        if (endExclusive <= 0)
            return "";

        int startIndex;
        string header;
        string footer;
        if (hasNativeSession)
        {
            // Native session already holds everything up to this agent's last reply; only relay missed turns from other participants
            var lastOwnIdx = -1;
            for (var i = endExclusive - 1; i >= 0; i--)
            {
                if (history[i].SenderRole.Equals("agent", StringComparison.OrdinalIgnoreCase) &&
                    history[i].SenderHandle.Equals(context.Agent.Handle, StringComparison.OrdinalIgnoreCase))
                {
                    lastOwnIdx = i;
                    break;
                }
            }

            if (lastOwnIdx < 0 || lastOwnIdx >= endExclusive - 1)
                return "";

            startIndex = Math.Max(lastOwnIdx + 1, endExclusive - MaxHistoryMessages);
            header = "[Recent Conversation Updates]";
            footer = "[End Recent Conversation Updates]";
        }
        else
        {
            startIndex = Math.Max(0, endExclusive - MaxHistoryMessages);
            header = "[Conversation History]";
            footer = "[End Conversation History]";
        }

        var entries = new List<string>();
        var totalChars = 0;
        for (var i = endExclusive - 1; i >= startIndex; i--)
        {
            var msg = history[i];
            var speaker = msg.SenderRole.Equals("user", StringComparison.OrdinalIgnoreCase)
                ? "User"
                : $"@{msg.SenderHandle}";
            var body = FormatHistoryMessageContent(msg.Content);
            if (body.Length == 0) continue;

            var entry = $"{speaker}: {body}";
            if (entries.Count > 0 && totalChars + entry.Length > MaxHistoryChars)
                break;

            entries.Add(entry);
            totalChars += entry.Length;
        }

        if (entries.Count == 0)
            return "";

        entries.Reverse();
        var sb = new StringBuilder();
        sb.AppendLine(header);
        foreach (var entry in entries)
            sb.AppendLine(entry);
        sb.Append(footer);
        return sb.ToString();
    }

    private static string FormatHistoryMessageContent(string content)
    {
        var trimmed = content.Trim();
        if (trimmed.Length <= MaxSingleMessageChars)
            return trimmed;

        // Preserve any attached image paths block at the end when truncating long messages
        const string attachMarker = "[Attached images - inspect using read_file]:";
        var markerIdx = trimmed.IndexOf(attachMarker, StringComparison.Ordinal);
        if (markerIdx >= 0)
        {
            var attachBlock = trimmed[markerIdx..];
            var remainingBudget = Math.Max(200, MaxSingleMessageChars - attachBlock.Length - 20);
            var prefix = trimmed[..Math.Min(markerIdx, remainingBudget)].TrimEnd();
            return $"{prefix}… [truncated]\n{attachBlock}";
        }

        return trimmed[..(MaxSingleMessageChars - 14)].TrimEnd() + "… [truncated]";
    }

    public sealed record StreamJsonParseResult(
        IReadOnlyList<AgentEvent> Events,
        bool EmittedText,
        long InputTokens,
        long OutputTokens,
        string? SessionId = null);

    public static StreamJsonParseResult ParseStreamJsonLine(
        string rawLine,
        string agentHandle,
        ISet<string> seenTools,
        IReadOnlySet<string> peerHandles,
        bool alreadyStreamedText = false)
    {
        var line = rawLine.Trim();
        if (line.Length == 0)
            return new([], false, 0, 0);

        if (!line.StartsWith('{'))
            return new([new AgentEvent(AgentEventKind.TextDelta, agentHandle, rawLine + "\n")], true, 0, 0);

        try
        {
            using var doc = JsonDocument.Parse(line);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
                return new([], false, 0, 0);

            var events = new List<AgentEvent>();
            var emittedText = false;
            long inTok = 0, outTok = 0;

            var evtType = GetStringProp(root, "event") ?? GetStringProp(root, "type") ?? "";
            var step = root.TryGetProperty("step_update", out var su) && su.ValueKind == JsonValueKind.Object ? su
                : root.TryGetProperty("step", out var st) && st.ValueKind == JsonValueKind.Object ? st
                : root;
            var resObj = root.TryGetProperty("result", out var ro) && ro.ValueKind == JsonValueKind.Object ? ro : root;
            var stepType = GetStringProp(step, "step_type") ?? "";
            var sessionId = GetStringProp(root, "conversation_id")
                ?? GetStringProp(root, "conversationId")
                ?? GetStringProp(root, "session_id")
                ?? GetStringProp(root, "sessionId")
                ?? GetStringProp(root, "sessionID")
                ?? GetStringProp(step, "conversation_id")
                ?? GetStringProp(step, "conversationId")
                ?? GetStringProp(step, "session_id")
                ?? GetStringProp(resObj, "conversation_id")
                ?? GetStringProp(resObj, "conversationId")
                ?? GetStringProp(resObj, "session_id");

            // Streaming text delta (skip echoed user_input)
            if (!stepType.Equals("user_input", StringComparison.OrdinalIgnoreCase))
            {
                var delta = GetStringProp(step, "text_delta") ?? GetStringProp(root, "text_delta");
                if (!string.IsNullOrEmpty(delta))
                {
                    EmitTextOrHandoffs(delta, agentHandle, peerHandles, events);
                    emittedText = true;
                }
            }

            // Thinking / reasoning text
            var thought = GetStringProp(step, "thought")
                ?? GetStringProp(step, "thinking")
                ?? GetStringProp(step, "thought_delta")
                ?? GetStringProp(root, "thought");
            if (!string.IsNullOrWhiteSpace(thought))
                events.Add(new AgentEvent(AgentEventKind.ThinkingDelta, agentHandle, thought));

            // Tool call info (start, incremental output, completion)
            if ((step.TryGetProperty("tool_info", out var toolInfo) || root.TryGetProperty("tool_info", out toolInfo)) &&
                toolInfo.ValueKind == JsonValueKind.Object)
            {
                var toolName = GetStringProp(toolInfo, "name") ?? GetStringProp(step, "tool_name");
                if (!string.IsNullOrWhiteSpace(toolName))
                {
                    var rawParams = GetRawProp(toolInfo, "parameters")
                        ?? GetRawProp(toolInfo, "args")
                        ?? GetRawProp(toolInfo, "arguments")
                        ?? GetRawProp(toolInfo, "input")
                        ?? GetRawProp(step, "parameters")
                        ?? "";
                    var stepIndexToken = GetScalarProp(step, "step_index")
                        ?? GetScalarProp(root, "step_index")
                        ?? GetStringProp(toolInfo, "id")
                        ?? GetStringProp(toolInfo, "call_id")
                        ?? GetStringProp(step, "call_id")
                        ?? "";
                    var key = string.IsNullOrEmpty(stepIndexToken)
                        ? $"{toolName}:{rawParams}"
                        : $"{stepIndexToken}:{toolName}:{rawParams}";
                    var callId = string.IsNullOrEmpty(stepIndexToken)
                        ? $"{toolName}:{rawParams}"
                        : $"step-{stepIndexToken}:{toolName}";

                    if (seenTools.Add(key))
                    {
                        events.Add(new AgentEvent(
                            AgentEventKind.ToolCallStarted,
                            agentHandle,
                            ToolName: toolName,
                            ToolInput: rawParams,
                            ToolCallId: callId));
                    }

                    var outputDelta = GetStringProp(toolInfo, "output_delta")
                        ?? GetStringProp(toolInfo, "stdout_delta")
                        ?? GetStringProp(step, "output_delta");
                    if (!string.IsNullOrEmpty(outputDelta))
                    {
                        events.Add(new AgentEvent(
                            AgentEventKind.ToolOutputDelta,
                            agentHandle,
                            Text: outputDelta,
                            ToolName: toolName,
                            ToolInput: rawParams,
                            ToolCallId: callId));
                    }

                    var state = GetStringProp(step, "state") ?? GetStringProp(step, "status") ?? "";
                    var isTerminalState = state.Equals("DONE", StringComparison.OrdinalIgnoreCase)
                        || state.Equals("ERROR", StringComparison.OrdinalIgnoreCase)
                        || state.Equals("FAILED", StringComparison.OrdinalIgnoreCase)
                        || state.Equals("CANCELED", StringComparison.OrdinalIgnoreCase)
                        || state.Equals("CANCELLED", StringComparison.OrdinalIgnoreCase);

                    var outputText = GetStringProp(toolInfo, "output")
                        ?? GetStringProp(toolInfo, "result")
                        ?? GetStringProp(toolInfo, "error")
                        ?? GetStringProp(step, "output");

                    if ((isTerminalState || outputText is not null) && seenTools.Add($"done:{key}"))
                    {
                        var isToolError = state.Equals("ERROR", StringComparison.OrdinalIgnoreCase)
                            || state.Equals("FAILED", StringComparison.OrdinalIgnoreCase)
                            || (toolInfo.TryGetProperty("is_error", out var errFlag) && errFlag.ValueKind == JsonValueKind.True)
                            || IsNonZeroExitOutput(outputText);

                        events.Add(new AgentEvent(
                            AgentEventKind.ToolCallCompleted,
                            agentHandle,
                            Text: outputText,
                            ToolName: toolName,
                            ToolInput: rawParams,
                            IsError: isToolError,
                            ToolCallId: callId));
                    }
                }
            }

            // Terminal result event (captures usage + fallback response/error)
            if (evtType.Equals("result", StringComparison.OrdinalIgnoreCase))
            {
                if ((resObj.TryGetProperty("usage", out var usage) || root.TryGetProperty("usage", out usage)) &&
                    usage.ValueKind == JsonValueKind.Object)
                {
                    if (usage.TryGetProperty("input_tokens", out var iEl) && iEl.TryGetInt64(out var i)) inTok = i;
                    if (usage.TryGetProperty("output_tokens", out var oEl) && oEl.TryGetInt64(out var o)) outTok = o;
                }

                var err = GetStringProp(resObj, "error") ?? GetStringProp(root, "error");
                if (!string.IsNullOrWhiteSpace(err))
                {
                    events.Add(new AgentEvent(AgentEventKind.Error, agentHandle, err, IsError: true));
                }
                else if (!alreadyStreamedText && !emittedText)
                {
                    var finalText = GetStringProp(resObj, "response")
                        ?? GetStringProp(resObj, "text")
                        ?? GetStringProp(root, "response")
                        ?? GetStringProp(root, "text");
                    if (!string.IsNullOrEmpty(finalText))
                    {
                        EmitTextOrHandoffs(finalText, agentHandle, peerHandles, events);
                        emittedText = true;
                    }
                }
            }
            else if (!alreadyStreamedText && !emittedText &&
                     !stepType.Equals("user_input", StringComparison.OrdinalIgnoreCase) &&
                     string.Equals(GetStringProp(step, "state") ?? GetStringProp(step, "status"), "DONE", StringComparison.OrdinalIgnoreCase))
            {
                var doneText = GetStringProp(step, "text") ?? GetStringProp(step, "response");
                if (string.IsNullOrEmpty(doneText) &&
                    step.TryGetProperty("agent_response", out var ar) &&
                    ar.ValueKind == JsonValueKind.Object)
                    doneText = GetStringProp(ar, "text");

                if (!string.IsNullOrEmpty(doneText))
                {
                    EmitTextOrHandoffs(doneText, agentHandle, peerHandles, events);
                    emittedText = true;
                }
            }

            return new(events, emittedText, inTok, outTok, sessionId);
        }
        catch (JsonException)
        {
            return new([new AgentEvent(AgentEventKind.TextDelta, agentHandle, rawLine + "\n")], true, 0, 0);
        }
    }

    private static void EmitTextOrHandoffs(
        string text,
        string agentHandle,
        IReadOnlySet<string> peerHandles,
        List<AgentEvent> events)
    {
        if (peerHandles.Count == 0 || !text.Contains("HANDOFF", StringComparison.OrdinalIgnoreCase))
        {
            events.Add(new AgentEvent(AgentEventKind.TextDelta, agentHandle, text));
            return;
        }

        foreach (var line in text.Split('\n'))
        {
            if (TryParseHandoffLine(line, out var target, out var task) && peerHandles.Contains(target))
                events.Add(new AgentEvent(AgentEventKind.AgentHandoff, agentHandle, Text: task, TargetAgentHandle: target));
            else
                events.Add(new AgentEvent(AgentEventKind.TextDelta, agentHandle, line + "\n"));
        }
    }

    private static string? GetStringProp(JsonElement obj, string name) =>
        obj.TryGetProperty(name, out var el) && el.ValueKind == JsonValueKind.String ? el.GetString() : null;

    private static string? GetScalarProp(JsonElement obj, string name) =>
        obj.TryGetProperty(name, out var el)
            ? el.ValueKind switch
            {
                JsonValueKind.String => el.GetString(),
                JsonValueKind.Number => el.GetRawText(),
                _ => null
            }
            : null;

    private static bool IsNonZeroExitOutput(string? output)
    {
        if (string.IsNullOrWhiteSpace(output)) return false;
        var match = ExitCodeRegex().Match(output);
        return match.Success && int.TryParse(match.Groups[1].Value, out var code) && code != 0;
    }

    private static string? GetRawProp(JsonElement obj, string name) =>
        obj.TryGetProperty(name, out var el)
            ? (el.ValueKind == JsonValueKind.String ? el.GetString() : el.GetRawText())
            : null;

    public static bool TryParseHandoffLine(string line, out string targetHandle, out string task)
    {
        var match = HandoffLineRegex().Match(line);
        if (match.Success)
        {
            targetHandle = match.Groups[1].Value.Trim().ToLowerInvariant();
            task = match.Groups[2].Value.Trim();
            return targetHandle.Length > 0 && task.Length > 0;
        }
        targetHandle = "";
        task = "";
        return false;
    }

    [GeneratedRegex(@"^\s*HANDOFF\s+@?([A-Za-z0-9_-]+)\s*:\s*(.+)$", RegexOptions.IgnoreCase)]
    private static partial Regex HandoffLineRegex();

    [GeneratedRegex(@"\x1B\[[0-9;?]*[A-Za-z]")]
    private static partial Regex AnsiEscapeRegex();

    [GeneratedRegex(@"(?:Command exited with code|exit=)\s*(-?\d+)", RegexOptions.IgnoreCase)]
    private static partial Regex ExitCodeRegex();

    public static async Task<IReadOnlyList<string>> DiscoverAgyModelsAsync(CancellationToken cancellationToken = default)
    {
        var stdout = await RunQuickCliCommandAsync("agy", ["models"], TimeSpan.FromSeconds(8), cancellationToken);
        return stdout is null ? [] : ProviderModelCatalog.ParseAgyModelsOutput(stdout);
    }

    public static async Task<IReadOnlyList<string>> DiscoverOpenCodeModelsAsync(CancellationToken cancellationToken = default)
    {
        var stdout = await RunQuickCliCommandAsync("opencode", ["models"], TimeSpan.FromSeconds(8), cancellationToken);
        return stdout is null ? [] : ProviderModelCatalog.ParseAgyModelsOutput(stdout);
    }

    public static async Task<IReadOnlyList<QuotaBucket>> FetchAgyUsageBucketsAsync(CancellationToken cancellationToken = default)
    {
        var stdout = await RunQuickCliCommandAsync("agy", ["usage", "--json"], TimeSpan.FromSeconds(8), cancellationToken);
        return stdout is null ? [] : ProviderModelCatalog.ParseAgyUsageBuckets(stdout);
    }

    private static string NormalizeAgyModel(string model, string reasoning)
    {
        var effort = reasoning.Trim().ToLowerInvariant() switch
        {
            "low" or "medium" or "high" or "xhigh" => reasoning.Trim().ToLowerInvariant(),
            _ => "medium"
        };

        // Map legacy display names saved in older profiles to real agy model IDs
        var normalized = model.Trim() switch
        {
            "Gemini Neon" => $"gemini-4-neon-{effort}",
            "Gemini Carbon" => $"gemini-4-carbon-{(effort == "xhigh" ? "high" : effort)}",
            "Gemini Helium" => $"gemini-helium-{effort}",
            "Gemini Hydrogen" => $"gemini-4-hydrogen-{effort}",
            "Orchestrator (Neon)" => "gemini-pro-orchestrator-neon",
            "Orchestrator (Carbon)" => "gemini-pro-orchestrator",
            _ => model.Trim()
        };

        // If the model ID already encodes an effort suffix (e.g. gemini-4-neon-medium), align it with the selected reasoning level
        string[] suffixes = ["-xhigh", "-high", "-medium", "-low"];
        foreach (var suffix in suffixes)
        {
            if (normalized.EndsWith(suffix, StringComparison.OrdinalIgnoreCase) &&
                !string.IsNullOrWhiteSpace(reasoning) &&
                !reasoning.Equals("default", StringComparison.OrdinalIgnoreCase) &&
                !reasoning.Equals("off", StringComparison.OrdinalIgnoreCase))
            {
                var baseId = normalized[..^suffix.Length];
                var targetEffort = effort == "xhigh" && (baseId.Contains("carbon", StringComparison.OrdinalIgnoreCase) || baseId.Contains("claude", StringComparison.OrdinalIgnoreCase))
                    ? "high"
                    : effort;
                return $"{baseId}-{targetEffort}";
            }
        }

        return normalized;
    }

    private static (string ResolvedCommand, string FullPathEnv) ResolveExecutable(string command)
    {
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var extraBin = $"{home}/.local/bin:{home}/.opencode/bin:{home}/.npm-global/bin";
        var existingPath = Environment.GetEnvironmentVariable("PATH") ?? "/usr/local/bin:/usr/bin:/bin";
        var fullPath = $"{extraBin}:{existingPath}";

        if (Path.IsPathRooted(command))
            return (command, fullPath);

        // Resolve executables installed under ~/.local/bin (e.g. agy) when running under systemd's minimal PATH
        foreach (var dir in extraBin.Split(':'))
        {
            var candidate = Path.Combine(dir, command);
            if (File.Exists(candidate))
                return (candidate, fullPath);
        }

        return (command, fullPath);
    }

    private static async Task<string?> RunQuickCliCommandAsync(
        string command,
        string[] arguments,
        TimeSpan timeout,
        CancellationToken cancellationToken)
    {
        try
        {
            var (resolvedCmd, fullPath) = ResolveExecutable(command);
            var psi = new ProcessStartInfo
            {
                FileName = resolvedCmd,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true
            };
            psi.Environment["PATH"] = fullPath;
            foreach (var arg in arguments)
                psi.ArgumentList.Add(arg);

            using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            cts.CancelAfter(timeout);

            using var proc = Process.Start(psi);
            if (proc is null) return null;

            var stdoutTask = proc.StandardOutput.ReadToEndAsync(cts.Token);
            await proc.WaitForExitAsync(cts.Token);
            return proc.ExitCode == 0 ? await stdoutTask : null;
        }
        catch
        {
            return null;
        }
    }
}
