using System.Globalization;
using System.Text.RegularExpressions;

namespace OpenDevHub.Environments;

public sealed record KasmVncResolutionOption(string Value, string Label);

public sealed record KasmVncStatus(
    bool IsInstalled,
    bool IsServiceConfigured,
    bool IsRunning,
    bool IsPortListening,
    string StateLabel,
    string? Detail = null,
    string? CurrentResolution = null,
    string? InstalledVersion = null);

public sealed record KasmVncActionResult(bool Success, string Message);

/// <summary>
/// Manages KasmVNC desktop service status, configuration, lifecycle, and live resolution switching.
/// </summary>
public sealed partial class KasmVncService
{
    public const string AutoResolutionValue = "auto";
    public const string DefaultResolution = "1920x1080";

    public static IReadOnlyList<KasmVncResolutionOption> ResolutionPresets { get; } =
    [
        new(AutoResolutionValue, "Auto (Fit Window)"),
        new("1280x720", "1280 × 720 (HD)"),
        new("1366x768", "1366 × 768 (Laptop)"),
        new("1440x900", "1440 × 900 (WXGA+)"),
        new("1600x900", "1600 × 900 (HD+)"),
        new("1920x1080", "1920 × 1080 (Full HD)"),
        new("2560x1440", "2560 × 1440 (QHD)"),
        new("3840x2160", "3840 × 2160 (4K UHD)")
    ];

    private readonly IProcessRunner _runner;

    public KasmVncService(IProcessRunner runner)
    {
        _runner = runner;
    }

    public static bool TryParseResolution(string? value, out int width, out int height)
    {
        width = 0;
        height = 0;
        if (string.IsNullOrWhiteSpace(value))
            return false;

        var match = ResolutionRegex().Match(value.Trim());
        if (!match.Success)
            return false;

        if (!int.TryParse(match.Groups[1].Value, NumberStyles.None, CultureInfo.InvariantCulture, out width) ||
            !int.TryParse(match.Groups[2].Value, NumberStyles.None, CultureInfo.InvariantCulture, out height))
            return false;

        return width is >= 640 and <= 4096 && height is >= 480 and <= 2160;
    }

    public static string BuildModelineArgs(int width, int height)
    {
        // Reduced-blanking 60Hz CVT timing suitable for virtual Xvnc displays without requiring external `cvt`.
        var hSyncStart = width + 48;
        var hSyncEnd = width + 80;
        var hTotal = width + 160;
        var vSyncStart = height + 3;
        var vSyncEnd = height + 10;
        var vTotal = height + 31;
        var pixelClockMhz = hTotal * vTotal * 60.0 / 1_000_000.0;

        return string.Format(
            CultureInfo.InvariantCulture,
            "{0:F2} {1} {2} {3} {4} {5} {6} {7} {8} +hsync -vsync",
            pixelClockMhz, width, hSyncStart, hSyncEnd, hTotal, height, vSyncStart, vSyncEnd, vTotal);
    }

    public static string BuildConfigureScript(int width = 1920, int height = 1080) => $$"""
        set -Eeuo pipefail
        if [[ ! -f /etc/ssl/private/ssl-cert-snakeoil.key || ! -f /etc/ssl/certs/ssl-cert-snakeoil.pem ]]; then
            sudo make-ssl-cert generate-default-snakeoil --force-overwrite || true
        fi
        sudo usermod -aG ssl-cert "$USER" || true
        mkdir -p "$HOME/.vnc"
        chmod 700 "$HOME/.vnc"
        cat <<'EOF' > "$HOME/.vnc/kasmvnc.yaml"
        desktop:
          resolution:
            width: {{width}}
            height: {{height}}
          allow_resize: true
        network:
          interface: 127.0.0.1
          websocket_port: 8444
          ssl:
            pem_certificate: /etc/ssl/certs/ssl-cert-snakeoil.pem
            pem_key: /etc/ssl/private/ssl-cert-snakeoil.key
            require_ssl: true
        command_line:
          prompt: false
        EOF
        cat <<'EOF' > "$HOME/.vnc/xstartup"
        #!/usr/bin/env bash
        unset SESSION_MANAGER
        unset DBUS_SESSION_BUS_ADDRESS
        exec startxfce4
        EOF
        chmod +x "$HOME/.vnc/xstartup"
        touch "$HOME/.vnc/.de-was-selected"
        if [[ ! -s "$HOME/.kasmpasswd" ]]; then
            vnc_pass="$(openssl rand -base64 24 | tr -dc 'A-Za-z0-9' | cut -c1-16)"
            vncpasswd_bin="$(command -v kasmvncpasswd || command -v vncpasswd || true)"
            if [[ -n "$vncpasswd_bin" ]]; then
                printf '%s\n%s\n' "$vnc_pass" "$vnc_pass" | "$vncpasswd_bin" -u "$USER" -w >/dev/null
            fi
        fi
        vncserver_bin="$(command -v vncserver || command -v kasmvncserver || echo /usr/bin/vncserver)"
        cat <<EOF | sudo tee /etc/systemd/system/kasmvnc.service >/dev/null
        [Unit]
        Description=KasmVNC Desktop (loopback-only for Open Dev Hub)
        After=network.target

        [Service]
        Type=forking
        User=${USER}
        SupplementaryGroups=ssl-cert
        WorkingDirectory=${HOME}
        Environment="HOME=${HOME}"
        Environment="USER=${USER}"
        ExecStartPre=-${vncserver_bin} -kill :1
        ExecStart=${vncserver_bin} :1 -interface 127.0.0.1 -websocketPort 8444 -select-de manual -DisableBasicAuth
        ExecStop=${vncserver_bin} -kill :1
        Restart=on-failure
        RestartSec=5

        [Install]
        WantedBy=multi-user.target
        EOF
        sudo systemctl daemon-reload
        sudo systemctl enable kasmvnc.service
        """;

    public async Task<KasmVncStatus> GetStatusAsync(CancellationToken cancellationToken = default)
    {
        const string probeScript = """
            ver="$(Xvnc -version 2>&1 | grep -m1 -i 'KasmVNC' || dpkg-query -W -f='${Status} ${Version}\n' kasmvncserver 2>/dev/null | awk '/install ok installed/{print "KasmVNC " $NF}' || true)"
            if [[ -n "$ver" ]]; then
                echo "INSTALLED=1"
                echo "VERSION=$ver"
            else
                echo "INSTALLED=0"
            fi
            if [[ -f /etc/systemd/system/kasmvnc.service ]]; then
                echo "CONFIGURED=1"
                svc_state="$(systemctl is-active kasmvnc.service 2>/dev/null || true)"
                echo "SERVICE_STATE=${svc_state:-inactive}"
            else
                echo "CONFIGURED=0"
                echo "SERVICE_STATE=missing"
            fi
            if (echo >/dev/tcp/127.0.0.1/8444) 2>/dev/null; then
                echo "PORT_OPEN=1"
            else
                echo "PORT_OPEN=0"
            fi
            res="$(DISPLAY=:1 xrandr --current 2>/dev/null | awk '/\*/{print $1; exit}' || true)"
            if [[ -z "$res" && -f "$HOME/.vnc/kasmvnc.yaml" ]]; then
                w="$(awk '/width:/{print $2; exit}' "$HOME/.vnc/kasmvnc.yaml" 2>/dev/null || true)"
                h="$(awk '/height:/{print $2; exit}' "$HOME/.vnc/kasmvnc.yaml" 2>/dev/null || true)"
                if [[ "$w" =~ ^[0-9]+$ && "$h" =~ ^[0-9]+$ ]]; then
                    res="${w}x${h}"
                fi
            fi
            echo "RESOLUTION=$res"
            """;

        try
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            cts.CancelAfter(TimeSpan.FromSeconds(5));

            var result = await _runner.RunBashCaptureAsync(probeScript, cancellationToken: cts.Token);
            return ParseProbeOutput(result.StdOut);
        }
        catch (Exception ex)
        {
            return new KasmVncStatus(
                IsInstalled: false,
                IsServiceConfigured: false,
                IsRunning: false,
                IsPortListening: false,
                StateLabel: "Error",
                Detail: ex.Message);
        }
    }

    public static KasmVncStatus ParseProbeOutput(string? stdout)
    {
        var values = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (!string.IsNullOrWhiteSpace(stdout))
        {
            foreach (var raw in stdout.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                var idx = raw.IndexOf('=');
                if (idx <= 0) continue;
                values[raw[..idx]] = raw[(idx + 1)..].Trim();
            }
        }

        var installed = values.GetValueOrDefault("INSTALLED") == "1";
        var configured = values.GetValueOrDefault("CONFIGURED") == "1";
        var serviceState = values.GetValueOrDefault("SERVICE_STATE", "inactive");
        var portOpen = values.GetValueOrDefault("PORT_OPEN") == "1";
        var resolution = values.GetValueOrDefault("RESOLUTION");
        var version = values.GetValueOrDefault("VERSION");

        if (string.IsNullOrWhiteSpace(resolution)) resolution = null;
        if (string.IsNullOrWhiteSpace(version)) version = null;

        if (!installed)
        {
            return new KasmVncStatus(
                IsInstalled: false,
                IsServiceConfigured: configured,
                IsRunning: false,
                IsPortListening: false,
                StateLabel: "Not Installed",
                Detail: "Install KasmVNC from Settings → Environments.",
                CurrentResolution: resolution,
                InstalledVersion: null);
        }

        var isRunning = string.Equals(serviceState, "active", StringComparison.OrdinalIgnoreCase) || portOpen;

        if (isRunning && portOpen)
        {
            return new KasmVncStatus(
                IsInstalled: true,
                IsServiceConfigured: configured,
                IsRunning: true,
                IsPortListening: true,
                StateLabel: "Running",
                Detail: resolution is not null ? $"127.0.0.1:8444 · {resolution}" : "127.0.0.1:8444 · :1",
                CurrentResolution: resolution,
                InstalledVersion: version);
        }

        if (string.Equals(serviceState, "activating", StringComparison.OrdinalIgnoreCase) ||
            (isRunning && !portOpen))
        {
            return new KasmVncStatus(
                IsInstalled: true,
                IsServiceConfigured: configured,
                IsRunning: true,
                IsPortListening: false,
                StateLabel: "Starting",
                Detail: "Waiting for 127.0.0.1:8444 to accept connections…",
                CurrentResolution: resolution,
                InstalledVersion: version);
        }

        if (!configured)
        {
            return new KasmVncStatus(
                IsInstalled: true,
                IsServiceConfigured: false,
                IsRunning: false,
                IsPortListening: false,
                StateLabel: "Not Configured",
                Detail: "KasmVNC is installed, but kasmvnc.service is not configured yet.",
                CurrentResolution: resolution,
                InstalledVersion: version);
        }

        if (string.Equals(serviceState, "failed", StringComparison.OrdinalIgnoreCase))
        {
            return new KasmVncStatus(
                IsInstalled: true,
                IsServiceConfigured: true,
                IsRunning: false,
                IsPortListening: false,
                StateLabel: "Failed",
                Detail: "kasmvnc.service failed to start. Click Restart to reconfigure and retry.",
                CurrentResolution: resolution,
                InstalledVersion: version);
        }

        return new KasmVncStatus(
            IsInstalled: true,
            IsServiceConfigured: true,
            IsRunning: false,
            IsPortListening: false,
            StateLabel: "Stopped",
            Detail: "kasmvnc.service is stopped.",
            CurrentResolution: resolution,
            InstalledVersion: version);
    }

    public Task<KasmVncActionResult> StartAsync(CancellationToken cancellationToken = default) =>
        StartOrRestartAsync(restart: false, cancellationToken);

    public Task<KasmVncActionResult> RestartAsync(CancellationToken cancellationToken = default) =>
        StartOrRestartAsync(restart: true, cancellationToken);

    public async Task<KasmVncActionResult> StopAsync(CancellationToken cancellationToken = default)
    {
        const string script = """
            set -Eeuo pipefail
            if [[ -f /etc/systemd/system/kasmvnc.service ]]; then
                sudo systemctl stop kasmvnc.service
            fi
            """;

        var result = await _runner.RunBashCaptureAsync(script, cancellationToken: cancellationToken);
        return result.ExitCode == 0
            ? new KasmVncActionResult(true, "KasmVNC stopped.")
            : new KasmVncActionResult(false, string.IsNullOrWhiteSpace(result.StdErr) ? "Failed to stop KasmVNC." : result.StdErr);
    }

    public async Task<KasmVncActionResult> SetResolutionAsync(string resolution, CancellationToken cancellationToken = default)
    {
        if (string.Equals(resolution?.Trim(), AutoResolutionValue, StringComparison.OrdinalIgnoreCase))
        {
            return new KasmVncActionResult(true, "Resolution set to Auto (Fit Window).");
        }

        if (!TryParseResolution(resolution, out var width, out var height))
        {
            throw new ArgumentException($"Invalid resolution '{resolution}'. Expected WxH (e.g. 1920x1080) or 'auto'.", nameof(resolution));
        }

        var modeName = $"{width}x{height}";
        var modeline = BuildModelineArgs(width, height);

        var script = $$"""
            set -Eeuo pipefail
            mkdir -p "$HOME/.vnc"
            chmod 700 "$HOME/.vnc"
            cat <<'EOF' > "$HOME/.vnc/kasmvnc.yaml"
            desktop:
              resolution:
                width: {{width}}
                height: {{height}}
              allow_resize: true
            network:
              interface: 127.0.0.1
              websocket_port: 8444
              ssl:
                pem_certificate: /etc/ssl/certs/ssl-cert-snakeoil.pem
                pem_key: /etc/ssl/private/ssl-cert-snakeoil.key
                require_ssl: true
            command_line:
              prompt: false
            EOF

            if DISPLAY=:1 xrandr --current >/dev/null 2>&1; then
                out="$(DISPLAY=:1 xrandr --current | awk '/ connected/{print $1; exit}')"
                if [[ -n "$out" ]]; then
                    if ! DISPLAY=:1 xrandr --output "$out" --mode "{{modeName}}" 2>/dev/null; then
                        DISPLAY=:1 xrandr --newmode "{{modeName}}" {{modeline}} 2>/dev/null || true
                        DISPLAY=:1 xrandr --addmode "$out" "{{modeName}}" 2>/dev/null || true
                        DISPLAY=:1 xrandr --output "$out" --mode "{{modeName}}" 2>/dev/null || DISPLAY=:1 xrandr --fb "{{modeName}}"
                    fi
                else
                    DISPLAY=:1 xrandr --fb "{{modeName}}"
                fi
            fi
            """;

        var result = await _runner.RunBashCaptureAsync(script, cancellationToken: cancellationToken);
        return result.ExitCode == 0
            ? new KasmVncActionResult(true, $"Resolution set to {width} × {height}.")
            : new KasmVncActionResult(false, string.IsNullOrWhiteSpace(result.StdErr) ? $"Failed to set resolution to {modeName}." : result.StdErr);
    }

    private async Task<KasmVncActionResult> StartOrRestartAsync(bool restart, CancellationToken cancellationToken)
    {
        var action = restart ? "restart" : "start";
        var configureScript = BuildConfigureScript();
        var script = $$"""
            set -Eeuo pipefail
            if [[ ! -f /etc/systemd/system/kasmvnc.service || ! -f "$HOME/.vnc/xstartup" || ! -s "$HOME/.kasmpasswd" ]]; then
            {{configureScript}}
            fi
            sudo systemctl {{action}} kasmvnc.service
            for _ in $(seq 1 20); do
                if (echo >/dev/tcp/127.0.0.1/8444) 2>/dev/null; then
                    exit 0
                fi
                sleep 0.5
            done
            echo "kasmvnc.service started, but 127.0.0.1:8444 did not respond within 10s." >&2
            systemctl status kasmvnc.service --no-pager -n 15 >&2 || true
            exit 1
            """;

        var result = await _runner.RunBashCaptureAsync(script, cancellationToken: cancellationToken);
        return result.ExitCode == 0
            ? new KasmVncActionResult(true, restart ? "KasmVNC restarted." : "KasmVNC started.")
            : new KasmVncActionResult(false, string.IsNullOrWhiteSpace(result.StdErr) ? $"Failed to {action} KasmVNC." : result.StdErr);
    }

    [GeneratedRegex(@"^(\d{3,4})x(\d{3,4})$", RegexOptions.IgnoreCase)]
    private static partial Regex ResolutionRegex();
}
