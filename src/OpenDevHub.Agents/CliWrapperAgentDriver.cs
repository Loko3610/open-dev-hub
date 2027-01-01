using System.Diagnostics;
using System.Runtime.CompilerServices;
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

        var channel = Channel.CreateUnbounded<AgentEvent>();
        using var proc = new Process { StartInfo = psi };

        proc.OutputDataReceived += (_, e) =>
        {
            if (e.Data is null) return;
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
                    ? new AgentEvent(AgentEventKind.Completed, context.Agent.Handle)
                    : new AgentEvent(AgentEventKind.Error, context.Agent.Handle, $"CLI exited with code {proc.ExitCode}.", IsError: true));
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
        var effectivePrompt = BuildEffectivePrompt(context);

        if (!string.IsNullOrWhiteSpace(context.Agent.CliArgsTemplate))
        {
            foreach (var token in context.Agent.CliArgsTemplate.Split(' ', StringSplitOptions.RemoveEmptyEntries))
            {
                var expanded = token switch
                {
                    "{prompt}" => effectivePrompt,
                    "{model}" => model,
                    "{reasoning}" => reasoning.ToLowerInvariant(),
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

    public static string BuildEffectivePrompt(AgentTurnContext context)
    {
        var peers = context.AvailableAgents
            .Where(a => !a.Handle.Equals(context.Agent.Handle, StringComparison.OrdinalIgnoreCase))
            .Select(a => $"@{a.Handle} ({a.Name})")
            .ToList();

        if (peers.Count == 0)
            return context.Prompt;

        return $"""
            [Multi-Agent Team] You are @{context.Agent.Handle}. Peer agents available: {string.Join(", ", peers)}.
            If you want a peer agent to handle a subtask, put a standalone line: HANDOFF @<handle>: <task>

            {context.Prompt}
            """;
    }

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
