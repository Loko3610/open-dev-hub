using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Threading.Channels;

namespace OpenDevHub.Environments;

public sealed record ProcessCaptureResult(int ExitCode, string StdOut, string StdErr);

public interface IProcessRunner
{
    Task<ProcessCaptureResult> RunBashCaptureAsync(
        string script,
        IReadOnlyDictionary<string, string>? environment = null,
        CancellationToken cancellationToken = default);

    IAsyncEnumerable<ModuleRunEvent> StreamBashAsync(
        string script,
        IReadOnlyDictionary<string, string>? environment = null,
        CancellationToken cancellationToken = default);
}

public sealed class BashProcessRunner : IProcessRunner
{
    public async Task<ProcessCaptureResult> RunBashCaptureAsync(
        string script,
        IReadOnlyDictionary<string, string>? environment = null,
        CancellationToken cancellationToken = default)
    {
        using var process = CreateBashProcess(script, environment);
        process.Start();

        try
        {
            var stdoutTask = process.StandardOutput.ReadToEndAsync(cancellationToken);
            var stderrTask = process.StandardError.ReadToEndAsync(cancellationToken);
            await process.WaitForExitAsync(cancellationToken);

            return new ProcessCaptureResult(
                process.ExitCode,
                (await stdoutTask).Trim(),
                (await stderrTask).Trim());
        }
        catch (OperationCanceledException)
        {
            try { process.Kill(entireProcessTree: true); } catch { /* best-effort */ }
            throw;
        }
    }

    public async IAsyncEnumerable<ModuleRunEvent> StreamBashAsync(
        string script,
        IReadOnlyDictionary<string, string>? environment = null,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        using var process = CreateBashProcess(script, environment);
        var channel = Channel.CreateUnbounded<ModuleRunEvent>();

        process.OutputDataReceived += (_, e) =>
        {
            if (e.Data is not null)
                channel.Writer.TryWrite(new ModuleRunEvent(DateTimeOffset.UtcNow, e.Data, IsError: false));
        };
        process.ErrorDataReceived += (_, e) =>
        {
            if (e.Data is not null)
                channel.Writer.TryWrite(new ModuleRunEvent(DateTimeOffset.UtcNow, e.Data, IsError: true));
        };

        process.Start();
        process.BeginOutputReadLine();
        process.BeginErrorReadLine();

        _ = Task.Run(async () =>
        {
            try
            {
                await process.WaitForExitAsync(cancellationToken);
                channel.Writer.TryWrite(new ModuleRunEvent(
                    DateTimeOffset.UtcNow,
                    $"Process exited with code {process.ExitCode}.",
                    IsError: process.ExitCode != 0,
                    ExitCode: process.ExitCode));
            }
            catch (OperationCanceledException)
            {
                try { process.Kill(entireProcessTree: true); } catch { /* best-effort */ }
            }
            finally
            {
                channel.Writer.TryComplete();
            }
        }, CancellationToken.None);

        await foreach (var evt in channel.Reader.ReadAllAsync(cancellationToken))
        {
            yield return evt;
        }
    }

    private static Process CreateBashProcess(string script, IReadOnlyDictionary<string, string>? environment)
    {
        var psi = new ProcessStartInfo
        {
            FileName = "/usr/bin/env",
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true
        };
        psi.ArgumentList.Add("bash");
        psi.ArgumentList.Add("-c");
        psi.ArgumentList.Add(script);

        if (environment is not null)
        {
            foreach (var (key, value) in environment)
                psi.Environment[key] = value;
        }

        return new Process { StartInfo = psi };
    }
}
