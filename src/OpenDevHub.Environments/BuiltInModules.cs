namespace OpenDevHub.Environments;

/// <summary>
/// Built-in optional environment & toolchain recipes. Every module is opt-in and idempotent.
/// </summary>
public static class BuiltInModules
{
    public static IReadOnlyList<EnvironmentModuleDefinition> All { get; } =
    [
        new(
            Id: "docker",
            Name: "Docker Engine & Compose",
            Description: "Run per-repo backing services (Postgres, SQL Server, Redis, etc.) via Docker Compose.",
            Category: ModuleCategory.Infrastructure,
            DetectCommand: "docker --version 2>/dev/null | head -n1",
            InstallScript: """
                set -Eeuo pipefail
                sudo install -m 0755 -d /etc/apt/keyrings
                curl -fsSL https://download.docker.com/linux/ubuntu/gpg | sudo gpg --dearmor --yes -o /etc/apt/keyrings/docker.gpg
                sudo chmod a+r /etc/apt/keyrings/docker.gpg
                echo "deb [arch=$(dpkg --print-architecture) signed-by=/etc/apt/keyrings/docker.gpg] https://download.docker.com/linux/ubuntu $(. /etc/os-release && echo "$VERSION_CODENAME") stable" | sudo tee /etc/apt/sources.list.d/docker.list >/dev/null
                sudo apt-get update
                sudo DEBIAN_FRONTEND=noninteractive apt-get install -y --no-install-recommends docker-ce docker-ce-cli containerd.io docker-compose-plugin
                sudo systemctl enable --now docker
                sudo usermod -aG docker "$USER" || true
                """),

        new(
            Id: "kasmvnc",
            Name: "KasmVNC Desktop (XFCE)",
            Description: "Loopback-only XFCE desktop (127.0.0.1:8444) proxied through the Hub at /vnc/.",
            Category: ModuleCategory.DesktopMobile,
            DetectCommand: "Xvnc -version 2>&1 | grep -m1 -i 'KasmVNC' || dpkg-query -W -f='${Status} ${Version}\\n' kasmvncserver 2>/dev/null | awk '/install ok installed/{print \"KasmVNC \" $NF}'",
            InstallScript: """
                set -Eeuo pipefail
                sudo apt-get update
                sudo DEBIAN_FRONTEND=noninteractive apt-get install -y --no-install-recommends xfce4-session xfwm4 xfce4-panel xfdesktop4 xfce4-terminal dbus-x11 ssl-cert x11-xserver-utils
                if ! dpkg-query -W -f='${Status}' kasmvncserver 2>/dev/null | grep -q 'install ok installed'; then
                    codename="$(. /etc/os-release && echo "${VERSION_CODENAME:-noble}")"
                    kasm_url="$(curl -fsSL https://api.github.com/repos/kasmtech/KasmVNC/releases/latest | jq -r --arg c "$codename" '(.assets[] | select(.name | test($c + "_.*amd64\\.deb$")) | .browser_download_url), (.assets[] | select(.name | test("noble_.*amd64\\.deb$")) | .browser_download_url)' | head -n1)"
                    [[ -n "$kasm_url" ]] || { echo "Could not find KasmVNC Ubuntu .deb asset." >&2; exit 1; }
                    curl -fsSL "$kasm_url" -o /tmp/kasmvnc.deb
                    sudo DEBIAN_FRONTEND=noninteractive apt-get install -y /tmp/kasmvnc.deb
                    rm -f /tmp/kasmvnc.deb
                fi
                if [[ ! -f /etc/ssl/private/ssl-cert-snakeoil.key || ! -f /etc/ssl/certs/ssl-cert-snakeoil.pem ]]; then
                    sudo make-ssl-cert generate-default-snakeoil --force-overwrite || true
                fi
                sudo usermod -aG ssl-cert "$USER" || true
                mkdir -p "$HOME/.vnc"
                chmod 700 "$HOME/.vnc"
                cat <<'EOF' > "$HOME/.vnc/kasmvnc.yaml"
                desktop:
                  resolution:
                    width: 1920
                    height: 1080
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
                sudo systemctl restart kasmvnc.service
                for _ in $(seq 1 20); do
                    if (echo >/dev/tcp/127.0.0.1/8444) 2>/dev/null; then
                        echo "KasmVNC is listening on 127.0.0.1:8444"
                        break
                    fi
                    sleep 0.5
                done
                """),

        new(
            Id: "android",
            Name: "Android SDK, AVD & ws-scrcpy",
            Description: "Android command-line tools, emulator AVD, and loopback ws-scrcpy (127.0.0.1:8000).",
            Category: ModuleCategory.DesktopMobile,
            DetectCommand: "\"${ANDROID_HOME:-$HOME/Android/Sdk}/platform-tools/adb\" --version 2>/dev/null | head -n1",
            InstallScript: """
                set -Eeuo pipefail
                sudo apt-get update
                sudo DEBIAN_FRONTEND=noninteractive apt-get install -y --no-install-recommends openjdk-17-jdk-headless unzip
                export ANDROID_HOME="$HOME/Android/Sdk"
                mkdir -p "$ANDROID_HOME/cmdline-tools"
                if [[ ! -x "$ANDROID_HOME/cmdline-tools/latest/bin/sdkmanager" ]]; then
                    curl -fL "https://dl.google.com/android/repository/commandlinetools-linux-17093898_latest.zip" -o /tmp/cmdline-tools.zip
                    unzip -q /tmp/cmdline-tools.zip -d /tmp/cmdline-extract
                    mv /tmp/cmdline-extract/cmdline-tools "$ANDROID_HOME/cmdline-tools/latest"
                    rm -rf /tmp/cmdline-tools.zip /tmp/cmdline-extract
                fi
                yes | "$ANDROID_HOME/cmdline-tools/latest/bin/sdkmanager" --sdk_root="$ANDROID_HOME" "platform-tools" "emulator" "platforms;android-35" "build-tools;35.0.0"
                """),

        new(
            Id: "dotnet",
            Name: ".NET SDK",
            Description: "Install one or more .NET SDK channels side-by-side in ~/.dotnet for building .NET repos.",
            Category: ModuleCategory.Runtime,
            DetectCommand: "export PATH=\"$HOME/.dotnet:$PATH\"; dotnet --list-sdks 2>/dev/null | awk '{print $1}' | paste -sd ', ' -",
            InstallScript: """
                set -Eeuo pipefail
                channel="${MODULE_VERSION:-10.0}"
                curl -fsSL https://dot.net/v1/dotnet-install.sh -o /tmp/dotnet-install.sh
                bash /tmp/dotnet-install.sh --channel "$channel" --install-dir "$HOME/.dotnet"
                rm -f /tmp/dotnet-install.sh
                if ! grep -q 'DOTNET_ROOT' "$HOME/.bashrc"; then
                    printf '\nexport DOTNET_ROOT="$HOME/.dotnet"\nexport PATH="$HOME/.local/bin:$DOTNET_ROOT:$DOTNET_ROOT/tools:$PATH"\n' >> "$HOME/.bashrc"
                fi
                """,
            SupportsVersions: true,
            DefaultVersion: "10.0"),

        new(
            Id: "node",
            Name: "Node.js (fnm)",
            Description: "Fast Node Manager (fnm) with multi-version Node.js support.",
            Category: ModuleCategory.Runtime,
            DetectCommand: "export PATH=\"$HOME/.local/share/fnm:$PATH\"; fnm current 2>/dev/null || node --version 2>/dev/null",
            InstallScript: """
                set -Eeuo pipefail
                ver="${MODULE_VERSION:-lts-latest}"
                if ! command -v fnm &>/dev/null && [[ ! -x "$HOME/.local/share/fnm/fnm" ]]; then
                    curl -fsSL https://fnm.vercel.app/install | bash -s -- --skip-shell
                fi
                export PATH="$HOME/.local/share/fnm:$PATH"
                fnm install "$ver"
                fnm default "$ver"
                """,
            SupportsVersions: true,
            DefaultVersion: "22"),

        new(
            Id: "python",
            Name: "Python (uv)",
            Description: "Fast Python version & virtual environment manager (uv).",
            Category: ModuleCategory.Runtime,
            DetectCommand: "export PATH=\"$HOME/.local/bin:$PATH\"; uv --version 2>/dev/null",
            InstallScript: """
                set -Eeuo pipefail
                curl -LsSf https://astral.sh/uv/install.sh | sh
                if [[ -n "${MODULE_VERSION:-}" ]]; then
                    "$HOME/.local/bin/uv" python install "$MODULE_VERSION"
                fi
                """,
            SupportsVersions: true,
            DefaultVersion: "3.13"),

        new(
            Id: "go",
            Name: "Go",
            Description: "Go compiler toolchain installed into /usr/local/go.",
            Category: ModuleCategory.Runtime,
            DetectCommand: "export PATH=\"/usr/local/go/bin:$PATH\"; go version 2>/dev/null",
            InstallScript: """
                set -Eeuo pipefail
                ver="${MODULE_VERSION:-1.24.1}"
                curl -fsSL "https://go.dev/dl/go${ver}.linux-amd64.tar.gz" -o /tmp/go.tar.gz
                sudo rm -rf /usr/local/go
                sudo tar -C /usr/local -xzf /tmp/go.tar.gz
                rm -f /tmp/go.tar.gz
                if ! grep -q '/usr/local/go/bin' "$HOME/.bashrc"; then
                    printf '\nexport PATH="/usr/local/go/bin:$HOME/go/bin:$PATH"\n' >> "$HOME/.bashrc"
                fi
                """,
            SupportsVersions: true,
            DefaultVersion: "1.24.1"),

        new(
            Id: "rust",
            Name: "Rust (rustup)",
            Description: "Rust toolchain manager (rustup, cargo, rustc).",
            Category: ModuleCategory.Runtime,
            DetectCommand: "export PATH=\"$HOME/.cargo/bin:$PATH\"; rustc --version 2>/dev/null",
            InstallScript: """
                set -Eeuo pipefail
                curl --proto '=https' --tlsv1.2 -sSf https://sh.rustup.rs | sh -s -- -y
                """),

        new(
            Id: "ollama",
            Name: "Ollama (Local LLMs)",
            Description: "Run local LLMs on 127.0.0.1:11434 for private/offline AI agent sessions.",
            Category: ModuleCategory.AiTool,
            DetectCommand: "ollama --version 2>/dev/null | head -n1",
            InstallScript: """
                set -Eeuo pipefail
                curl -fsSL https://ollama.com/install.sh | sh
                """),

        new(
            Id: "cli-agy",
            Name: "Antigravity CLI (agy)",
            Description: "Google Antigravity coding agent CLI.",
            Category: ModuleCategory.AiTool,
            DetectCommand: "export PATH=\"$HOME/.local/bin:$PATH\"; agy --version 2>/dev/null | head -n1",
            InstallScript: """
                set -Eeuo pipefail
                curl -fsSL https://antigravity.google/cli/install.sh | bash
                """,
            AuthHint: "agy"),

        new(
            Id: "cli-claude",
            Name: "Claude Code (claude)",
            Description: "Anthropic Claude Code CLI (Pro/Max subscription or API key).",
            Category: ModuleCategory.AiTool,
            DetectCommand: "claude --version 2>/dev/null | head -n1",
            InstallScript: """
                set -Eeuo pipefail
                npm install -g @anthropic-ai/claude-code@latest
                """,
            LatestVersionCommand: "npm view @anthropic-ai/claude-code version 2>/dev/null | head -n1",
            AuthHint: "claude login"),

        new(
            Id: "cli-gemini",
            Name: "Gemini CLI (gemini)",
            Description: "Google Gemini CLI coding agent.",
            Category: ModuleCategory.AiTool,
            DetectCommand: "gemini --version 2>/dev/null | head -n1",
            InstallScript: """
                set -Eeuo pipefail
                npm install -g @google/gemini-cli@latest
                """,
            LatestVersionCommand: "npm view @google/gemini-cli version 2>/dev/null | head -n1",
            AuthHint: "gemini"),

        new(
            Id: "cli-codex",
            Name: "OpenAI Codex CLI (codex)",
            Description: "OpenAI Codex CLI coding agent (ChatGPT Plus/Pro or API key).",
            Category: ModuleCategory.AiTool,
            DetectCommand: "codex --version 2>/dev/null | head -n1",
            InstallScript: """
                set -Eeuo pipefail
                npm install -g @openai/codex@latest
                """,
            LatestVersionCommand: "npm view @openai/codex version 2>/dev/null | head -n1",
            AuthHint: "codex login"),

        new(
            Id: "cli-opencode",
            Name: "OpenCode (opencode)",
            Description: "Open-source multi-provider terminal coding agent.",
            Category: ModuleCategory.AiTool,
            DetectCommand: "export PATH=\"$HOME/.opencode/bin:$HOME/.local/bin:$PATH\"; opencode --version 2>/dev/null | head -n1",
            InstallScript: """
                set -Eeuo pipefail
                curl -fsSL https://opencode.ai/install | bash
                """,
            LatestVersionCommand: "npm view opencode-ai version 2>/dev/null | head -n1",
            AuthHint: "opencode auth login"),

        new(
            Id: "cli-aider",
            Name: "Aider (aider)",
            Description: "AI pair programming in your git repo.",
            Category: ModuleCategory.AiTool,
            DetectCommand: "export PATH=\"$HOME/.local/bin:$PATH\"; aider --version 2>/dev/null | head -n1",
            InstallScript: """
                set -Eeuo pipefail
                if command -v uv &>/dev/null || [[ -x "$HOME/.local/bin/uv" ]]; then
                    "$HOME/.local/bin/uv" tool install --upgrade aider-chat || uv tool install --upgrade aider-chat
                else
                    pip3 install --user --upgrade aider-chat
                fi
                """,
            LatestVersionCommand: "curl -fsSL https://pypi.org/pypi/aider-chat/json 2>/dev/null | jq -r '.info.version'"),

        new(
            Id: "gh",
            Name: "GitHub CLI (gh)",
            Description: "Official GitHub CLI for git push/pull auth, PRs, releases, and GitHub Actions.",
            Category: ModuleCategory.Infrastructure,
            DetectCommand: "gh --version 2>/dev/null | head -n1",
            InstallScript: """
                set -Eeuo pipefail
                sudo mkdir -p -m 755 /etc/apt/keyrings
                curl -fsSL https://cli.github.com/packages/githubcli-archive-keyring.gpg | sudo tee /etc/apt/keyrings/githubcli-archive-keyring.gpg >/dev/null
                sudo chmod go+r /etc/apt/keyrings/githubcli-archive-keyring.gpg
                echo "deb [arch=$(dpkg --print-architecture) signed-by=/etc/apt/keyrings/githubcli-archive-keyring.gpg] https://cli.github.com/packages stable main" | sudo tee /etc/apt/sources.list.d/github-cli.list >/dev/null
                sudo apt-get update
                sudo DEBIAN_FRONTEND=noninteractive apt-get install -y gh
                """,
            AuthHint: "gh auth login && gh auth setup-git"),

        new(
            Id: "glab",
            Name: "GitLab CLI (glab)",
            Description: "Official GitLab CLI for listing/cloning repos, merge requests, and CI pipelines.",
            Category: ModuleCategory.Infrastructure,
            DetectCommand: "export PATH=\"$HOME/.local/bin:$PATH\"; glab --version 2>/dev/null | head -n1",
            InstallScript: """
                set -Eeuo pipefail
                curl -fsSL https://gitlab.com/gitlab-org/cli/-/raw/main/scripts/install.sh | sudo sh
                """,
            AuthHint: "glab auth login"),

        new(
            Id: "caddy",
            Name: "Caddy HTTPS Proxy",
            Description: "Automatic HTTPS reverse proxy in front of Open Dev Hub.",
            Category: ModuleCategory.Infrastructure,
            DetectCommand: "caddy version 2>/dev/null | head -n1",
            InstallScript: """
                set -Eeuo pipefail
                sudo apt-get update
                sudo DEBIAN_FRONTEND=noninteractive apt-get install -y --no-install-recommends debian-keyring debian-archive-keyring apt-transport-https
                curl -1sLf 'https://dl.cloudsmith.io/public/caddy/stable/gpg.key' | sudo gpg --dearmor --yes -o /usr/share/keyrings/caddy-stable-archive-keyring.gpg
                curl -1sLf 'https://dl.cloudsmith.io/public/caddy/stable/debian.deb.txt' | sudo tee /etc/apt/sources.list.d/caddy-stable.list >/dev/null
                sudo apt-get update
                sudo DEBIAN_FRONTEND=noninteractive apt-get install -y caddy
                sudo systemctl enable --now caddy
                """)
    ];
}
