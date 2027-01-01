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

        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var extraBin = $"{home}/.local/bin:{home}/.opencode/bin:{home}/.npm-global/bin";
        var existingPath = Environment.GetEnvironmentVariable("PATH") ?? "/usr/local/bin:/usr/bin:/bin";

        // Resolve executables installed under ~/.local/bin (e.g. agy) when running under systemd's minimal PATH
        var resolvedCmd = command;
        if (!Path.IsPathRooted(command))
        {
            foreach (var dir in extraBin.Split(':'))
            {
                var candidate = Path.Combine(dir, command);
                if (File.Exists(candidate))
                {
                    resolvedCmd = candidate;
                    break;
                }
            }
        }

        var psi = new ProcessStartInfo
        {
            FileName = resolvedCmd,
            WorkingDirectory = context.WorkspacePath,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true
        };
        psi.Environment["PATH"] = $"{extraBin}:{existingPath}";

        if (!string.IsNullOrWhiteSpace(context.Agent.CliArgsTemplate))
        {
            foreach (var token in context.Agent.CliArgsTemplate.Split(' ', StringSplitOptions.RemoveEmptyEntries))
                psi.ArgumentList.Add(token == "{prompt}" ? context.Prompt : token);

            if (!context.Agent.CliArgsTemplate.Contains("{prompt}", StringComparison.Ordinal))
                psi.ArgumentList.Add(context.Prompt);
        }
        else if (preset is not null)
        {
            foreach (var arg in preset.DefaultArgs)
                psi.ArgumentList.Add(arg);
            if (!string.IsNullOrEmpty(preset.PromptFlag))
                psi.ArgumentList.Add(preset.PromptFlag);
            psi.ArgumentList.Add(context.Prompt);
        }
        else
        {
            psi.ArgumentList.Add(context.Prompt);
        }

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
            if (e.Data is not null)
                channel.Writer.TryWrite(new AgentEvent(AgentEventKind.ThinkingDelta, context.Agent.Handle, e.Data + "\n"));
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
}
