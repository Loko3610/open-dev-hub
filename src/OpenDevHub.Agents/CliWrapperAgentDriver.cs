using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Threading.Channels;
using OpenDevHub.Security;

namespace OpenDevHub.Agents;

/// <summary>
/// Runs external coding CLI wrappers (claude, gemini, codex, agy, opencode, aider, or custom)
/// inside the workspace directory and streams output as normalized AgentEvents.
/// </summary>
public sealed class CliWrapperAgentDriver(ISecretStore? secretStore = null) : IAgentDriver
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

        var channel = Channel.CreateUnbounded<AgentEvent>();
        using var proc = new Process { StartInfo = psi };

        proc.OutputDataReceived += (_, e) =>
        {
            if (e.Data is not null)
                channel.Writer.TryWrite(new AgentEvent(AgentEventKind.TextDelta, context.Agent.Handle, e.Data + "\n"));
        };
        proc.ErrorDataReceived += (_, e) =>
        {
            if (e.Data is null) return;
            // Strip terminal spinner carriage-return frames (e.g. "\r⠋ Thinking...\r   msg")
            var cleaned = e.Data.Contains('\r')
                ? e.Data.Split('\r', StringSplitOptions.RemoveEmptyEntries).LastOrDefault()?.Trim() ?? ""
                : e.Data.Trim();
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

        if (!string.IsNullOrWhiteSpace(context.Agent.CliArgsTemplate))
        {
            foreach (var token in context.Agent.CliArgsTemplate.Split(' ', StringSplitOptions.RemoveEmptyEntries))
            {
                var expanded = token switch
                {
                    "{prompt}" => context.Prompt,
                    "{model}" => model,
                    "{reasoning}" => reasoning.ToLowerInvariant(),
                    _ => token
                };
                args.Add(expanded);
            }

            if (!context.Agent.CliArgsTemplate.Contains("{prompt}", StringComparison.Ordinal))
                args.Add(context.Prompt);
            return args;
        }

        if (preset is not null)
        {
            args.AddRange(preset.DefaultArgs);

            var hasConcreteModel = !string.IsNullOrWhiteSpace(model)
                && !model.Equals("default", StringComparison.OrdinalIgnoreCase)
                && !model.Equals(ProviderModelCatalog.AgyDefaultModelLabel, StringComparison.OrdinalIgnoreCase)
                && !model.Equals(preset.Command, StringComparison.OrdinalIgnoreCase);

            if (!string.IsNullOrEmpty(preset.ModelFlag) && hasConcreteModel)
            {
                args.Add(preset.ModelFlag);
                args.Add(model);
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
                    // Headless -p mode cannot prompt interactively; use --mode auto so read/workspace tools aren't auto-denied
                    args.Add("--mode");
                    args.Add("auto");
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

            args.Add(context.Prompt);
            return args;
        }

        args.Add(context.Prompt);
        return args;
    }

    public static async Task<IReadOnlyList<string>> DiscoverAgyModelsAsync(CancellationToken cancellationToken = default)
    {
        var stdout = await RunQuickCliCommandAsync("agy", ["models"], TimeSpan.FromSeconds(8), cancellationToken);
        return stdout is null ? [] : ProviderModelCatalog.ParseAgyModelsOutput(stdout);
    }

    public static async Task<(double PercentUsed, DateTimeOffset? ResetsAt)?> FetchAgyUsageQuotaAsync(CancellationToken cancellationToken = default)
    {
        var stdout = await RunQuickCliCommandAsync("agy", ["usage", "--json"], TimeSpan.FromSeconds(8), cancellationToken);
        return stdout is null ? null : ProviderModelCatalog.ParseAgyUsageJson(stdout);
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
