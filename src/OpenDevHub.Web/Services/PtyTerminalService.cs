using System.Diagnostics;
using System.Net.WebSockets;
using System.Text;
using System.Text.RegularExpressions;

namespace OpenDevHub.Web.Services;

/// <summary>
/// Bridges an authenticated WebSocket to a real Linux PTY (via util-linux `script` + optional `tmux`
/// persistence) rooted in the active workspace directory.
/// </summary>
public sealed partial class PtyTerminalService
{
    public static string SanitizeSessionName(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
            return "odh-main";
        var cleaned = SafeSessionRegex().Replace(raw.Trim(), "-");
        return string.IsNullOrEmpty(cleaned) ? "odh-main" : cleaned[..Math.Min(40, cleaned.Length)];
    }

    public async Task HandleWebSocketAsync(
        WebSocket socket,
        string workingDirectory,
        string sessionName,
        CancellationToken cancellationToken)
    {
        var safeSession = SanitizeSessionName(sessionName);
        var cwd = Directory.Exists(workingDirectory)
            ? workingDirectory
            : Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);

        // Use tmux when installed so terminal tabs survive browser reloads; fall back to plain bash
        var hasTmux = File.Exists("/usr/bin/tmux") || File.Exists("/bin/tmux");
        var shellCmd = hasTmux
            ? $"tmux new-session -A -s {safeSession}"
            : "/bin/bash -l";

        var psi = new ProcessStartInfo
        {
            FileName = "/usr/bin/script",
            WorkingDirectory = cwd,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true
        };
        psi.ArgumentList.Add("-q");
        psi.ArgumentList.Add("-f");
        psi.ArgumentList.Add("-c");
        psi.ArgumentList.Add(shellCmd);
        psi.ArgumentList.Add("/dev/null");
        psi.Environment["TERM"] = "xterm-256color";

        using var proc = new Process { StartInfo = psi };
        proc.Start();

        using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var ct = linkedCts.Token;

        var pumpOut = Task.Run(async () =>
        {
            var buf = new byte[4096];
            try
            {
                while (!ct.IsCancellationRequested)
                {
                    var read = await proc.StandardOutput.BaseStream.ReadAsync(buf, ct);
                    if (read <= 0) break;
                    if (socket.State != WebSocketState.Open) break;
                    await socket.SendAsync(buf.AsMemory(0, read), WebSocketMessageType.Text, true, ct);
                }
            }
            catch (OperationCanceledException) { }
            finally { linkedCts.Cancel(); }
        }, CancellationToken.None);

        var pumpIn = Task.Run(async () =>
        {
            var buf = new byte[4096];
            try
            {
                while (!ct.IsCancellationRequested && socket.State == WebSocketState.Open)
                {
                    var res = await socket.ReceiveAsync(buf, ct);
                    if (res.MessageType == WebSocketMessageType.Close) break;
                    if (res.Count > 0)
                    {
                        await proc.StandardInput.BaseStream.WriteAsync(buf.AsMemory(0, res.Count), ct);
                        await proc.StandardInput.BaseStream.FlushAsync(ct);
                    }
                }
            }
            catch (OperationCanceledException) { }
            finally { linkedCts.Cancel(); }
        }, CancellationToken.None);

        await Task.WhenAny(pumpOut, pumpIn);
        linkedCts.Cancel();

        try { if (!proc.HasExited) proc.Kill(entireProcessTree: true); } catch { /* best-effort */ }
        if (socket.State == WebSocketState.Open)
        {
            try { await socket.CloseAsync(WebSocketCloseStatus.NormalClosure, "Terminal closed", CancellationToken.None); }
            catch { /* best-effort */ }
        }
    }

    [GeneratedRegex(@"[^A-Za-z0-9_-]+")]
    private static partial Regex SafeSessionRegex();
}
