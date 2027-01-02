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

    public static string BuildUrlSocketPath(string safeSession)
    {
        var user = SafeSessionRegex().Replace(Environment.UserName ?? "user", "-");
        var name = $"odh-url-{user}-{safeSession}.sock";
        var full = Path.Combine(Path.GetTempPath(), name);
        // Unix domain socket paths are limited to ~104-108 bytes on Linux
        if (full.Length > 96)
        {
            var hash = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes(name)))[..16].ToLowerInvariant();
            full = Path.Combine(Path.GetTempPath(), $"odh-url-{hash}.sock");
        }
        return full;
    }

    private const string BrowserShimScript = """
        #!/bin/sh
        for arg in "$@"; do
          case "$arg" in
            http://*|https://*)
              if [ -n "$ODH_URL_SOCK" ] && [ -S "$ODH_URL_SOCK" ]; then
                python3 -c 'import socket,sys; s=socket.socket(socket.AF_UNIX,socket.SOCK_DGRAM); s.sendto(sys.argv[2].encode("utf-8"), sys.argv[1])' "$ODH_URL_SOCK" "$arg" 2>/dev/null && exit 0
              fi
              ;;
          esac
        done
        if [ -x /usr/bin/xdg-open ]; then
          exec /usr/bin/xdg-open "$@"
        fi
        exit 0
        """;

    public static string EnsureBrowserShimDirectory()
    {
        var user = SafeSessionRegex().Replace(Environment.UserName ?? "user", "-");
        var dir = Path.Combine(Path.GetTempPath(), $"odh-pty-bin-{user}");
        Directory.CreateDirectory(dir);

        var script = BrowserShimScript.Replace("\r\n", "\n") + "\n";
        foreach (var name in new[] { "odh-open-url", "xdg-open" })
        {
            var path = Path.Combine(dir, name);
            if (!File.Exists(path) || File.ReadAllText(path) != script)
            {
                File.WriteAllText(path, script, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
                if (!OperatingSystem.IsWindows())
                {
                    File.SetUnixFileMode(path,
                        UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute |
                        UnixFileMode.GroupRead | UnixFileMode.GroupExecute |
                        UnixFileMode.OtherRead | UnixFileMode.OtherExecute);
                }
            }
        }

        return dir;
    }

    private const string PythonPtyBridge = """
        import base64, fcntl, json, os, pty, select, signal, socket, struct, sys, termios
        cols, rows = int(sys.argv[1]), int(sys.argv[2])
        cmd = sys.argv[3:]
        url_sock_path = os.environ.get('ODH_URL_SOCK', '')
        url_sock = None
        if url_sock_path:
            try:
                if os.path.exists(url_sock_path):
                    os.unlink(url_sock_path)
                url_sock = socket.socket(socket.AF_UNIX, socket.SOCK_DGRAM)
                url_sock.bind(url_sock_path)
                url_sock.setblocking(False)
            except OSError:
                url_sock = None
        pid, fd = pty.fork()
        if pid == 0:
            os.execvp(cmd[0], cmd)
        def set_size(c, r):
            try:
                fcntl.ioctl(fd, termios.TIOCSWINSZ, struct.pack('HHHH', max(2, r), max(10, c), 0, 0))
                os.kill(pid, signal.SIGWINCH)
            except OSError:
                pass
        set_size(cols, rows)
        in_fd = sys.stdin.fileno()
        out_fd = sys.stdout.fileno()
        buf = b''
        watch = [fd, in_fd] + ([url_sock] if url_sock is not None else [])
        try:
            while True:
                rlist, _, _ = select.select(watch, [], [])
                if fd in rlist:
                    try:
                        data = os.read(fd, 4096)
                    except OSError:
                        break
                    if not data:
                        break
                    os.write(out_fd, data)
                if url_sock is not None and url_sock in rlist:
                    try:
                        raw_url = url_sock.recv(8192).decode('utf-8', 'ignore').strip()
                        if raw_url.startswith(('http://', 'https://')):
                            b64_url = base64.b64encode(raw_url.encode('utf-8')).decode('ascii')
                            os.write(out_fd, f'\x1b]1337;OdhOpenUrl={b64_url}\x07'.encode('ascii'))
                    except OSError:
                        pass
                if in_fd in rlist:
                    chunk = os.read(in_fd, 4096)
                    if not chunk:
                        break
                    buf += chunk
                    while b'\n' in buf:
                        line, buf = buf.split(b'\n', 1)
                        if not line:
                            continue
                        try:
                            msg = json.loads(line)
                            if 'i' in msg:
                                os.write(fd, base64.b64decode(msg['i']))
                            elif 'r' in msg:
                                set_size(int(msg['r'][0]), int(msg['r'][1]))
                        except Exception:
                            pass
        finally:
            if url_sock is not None:
                try:
                    url_sock.close()
                except OSError:
                    pass
                try:
                    if url_sock_path and os.path.exists(url_sock_path):
                        os.unlink(url_sock_path)
                except OSError:
                    pass
        """;

    public async Task HandleWebSocketAsync(
        WebSocket socket,
        string workingDirectory,
        string sessionName,
        CancellationToken cancellationToken,
        int initialCols = 120,
        int initialRows = 32)
    {
        var safeSession = SanitizeSessionName(sessionName);
        var cols = Math.Clamp(initialCols, 20, 400);
        var rows = Math.Clamp(initialRows, 5, 150);
        var cwd = Directory.Exists(workingDirectory)
            ? workingDirectory
            : Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);

        var hasTmux = File.Exists("/usr/bin/tmux") || File.Exists("/bin/tmux");
        var hasPython = File.Exists("/usr/bin/python3") || File.Exists("/bin/python3");

        var psi = new ProcessStartInfo
        {
            WorkingDirectory = cwd,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true
        };
        psi.Environment["TERM"] = "xterm-256color";
        psi.Environment["COLORTERM"] = "truecolor";

        var urlSockPath = BuildUrlSocketPath(safeSession);
        string? shimDir = null;
        try
        {
            shimDir = EnsureBrowserShimDirectory();
            var shimPath = Path.Combine(shimDir, "odh-open-url");
            psi.Environment["BROWSER"] = shimPath;
            psi.Environment["ODH_URL_SOCK"] = urlSockPath;
            var currentPath = Environment.GetEnvironmentVariable("PATH") ?? "/usr/local/bin:/usr/bin:/bin";
            psi.Environment["PATH"] = $"{shimDir}{Path.PathSeparator}{currentPath}";
        }
        catch
        {
            // Best-effort browser shim setup; terminal still works without it
        }

        if (hasPython)
        {
            psi.FileName = File.Exists("/usr/bin/python3") ? "/usr/bin/python3" : "/bin/python3";
            psi.ArgumentList.Add("-u");
            psi.ArgumentList.Add("-c");
            psi.ArgumentList.Add(PythonPtyBridge);
            psi.ArgumentList.Add(cols.ToString());
            psi.ArgumentList.Add(rows.ToString());
            if (hasTmux)
            {
                // Persist session via tmux while hiding tmux's green bottom bar so tiled web panes stay clean
                psi.ArgumentList.Add("tmux");
                psi.ArgumentList.Add("new-session");
                psi.ArgumentList.Add("-A");
                psi.ArgumentList.Add("-s");
                psi.ArgumentList.Add(safeSession);
                psi.ArgumentList.Add(";");
                psi.ArgumentList.Add("set-option");
                psi.ArgumentList.Add("-g");
                psi.ArgumentList.Add("status");
                psi.ArgumentList.Add("off");
                psi.ArgumentList.Add(";");
                psi.ArgumentList.Add("set-option");
                psi.ArgumentList.Add("-g");
                psi.ArgumentList.Add("mouse");
                psi.ArgumentList.Add("on");
                if (shimDir is not null)
                {
                    psi.ArgumentList.Add(";");
                    psi.ArgumentList.Add("set-environment");
                    psi.ArgumentList.Add("-t");
                    psi.ArgumentList.Add(safeSession);
                    psi.ArgumentList.Add("ODH_URL_SOCK");
                    psi.ArgumentList.Add(urlSockPath);
                    psi.ArgumentList.Add(";");
                    psi.ArgumentList.Add("set-environment");
                    psi.ArgumentList.Add("-t");
                    psi.ArgumentList.Add(safeSession);
                    psi.ArgumentList.Add("BROWSER");
                    psi.ArgumentList.Add(Path.Combine(shimDir, "odh-open-url"));
                }
            }
            else
            {
                psi.ArgumentList.Add("/bin/bash");
                psi.ArgumentList.Add("-l");
            }
        }
        else
        {
            var shellCmd = hasTmux ? $"tmux new-session -A -s {safeSession}" : "/bin/bash -l";
            psi.FileName = "/usr/bin/script";
            psi.ArgumentList.Add("-q");
            psi.ArgumentList.Add("-f");
            psi.ArgumentList.Add("-c");
            psi.ArgumentList.Add(shellCmd);
            psi.ArgumentList.Add("/dev/null");
        }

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
                    if (res.Count <= 0) continue;

                    if (hasPython)
                    {
                        // Binary frames carry resize commands ("cols,rows"); text frames carry raw terminal input
                        if (res.MessageType == WebSocketMessageType.Binary)
                        {
                            var parts = Encoding.UTF8.GetString(buf, 0, res.Count).Split(',');
                            if (parts.Length == 2 &&
                                int.TryParse(parts[0], out var newCols) &&
                                int.TryParse(parts[1], out var newRows))
                            {
                                var line = Encoding.UTF8.GetBytes($"{{\"r\":[{Math.Clamp(newCols, 20, 400)},{Math.Clamp(newRows, 5, 150)}]}}\n");
                                await proc.StandardInput.BaseStream.WriteAsync(line, ct);
                                await proc.StandardInput.BaseStream.FlushAsync(ct);
                            }
                        }
                        else
                        {
                            var b64 = Convert.ToBase64String(buf, 0, res.Count);
                            var line = Encoding.UTF8.GetBytes($"{{\"i\":\"{b64}\"}}\n");
                            await proc.StandardInput.BaseStream.WriteAsync(line, ct);
                            await proc.StandardInput.BaseStream.FlushAsync(ct);
                        }
                    }
                    else if (res.MessageType == WebSocketMessageType.Text)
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
