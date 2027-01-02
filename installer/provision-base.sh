#!/usr/bin/env bash
# Open Dev Hub — Lean Base VM Provisioner
# Runs inside the Ubuntu 24.04 VM as the non-root dev user (with sudo).
# Installs only the core OS dependencies + self-contained Open Dev Hub binary,
# plus any optional first-boot modules explicitly requested by the user.

set -Eeuo pipefail

if [[ "$EUID" -eq 0 ]]; then
    echo "Run as your normal dev user (with sudo), not root." >&2
    exit 1
fi

HUB_REPO="${HUB_REPO:-Loko3610/open-dev-hub}"
HUB_VERSION="${HUB_VERSION:-latest}"
GITHUB_TOKEN="${GITHUB_TOKEN:-}"
PWA_PORT="${PWA_PORT:-8080}"

INSTALL_DOCKER="${INSTALL_DOCKER:-1}"
INSTALL_KASMVNC="${INSTALL_KASMVNC:-0}"
INSTALL_DOTNET="${INSTALL_DOTNET:-0}"
INSTALL_OLLAMA="${INSTALL_OLLAMA:-0}"
INSTALL_CADDY="${INSTALL_CADDY:-0}"
CADDY_DOMAIN="${CADDY_DOMAIN:-}"

INSTALL_DIR="/opt/open-dev-hub"
DATA_DIR="$HOME/.open-dev-hub"
WORKSPACES_DIR="$HOME/workspaces"

echo "==> 1/5 Installing core system packages..."
sudo apt-get update
sudo DEBIAN_FRONTEND=noninteractive apt-get install -y --no-install-recommends \
    qemu-guest-agent ufw ca-certificates gnupg \
    git gh curl wget unzip jq tmux build-essential libicu74
sudo apt-get clean

sudo systemctl enable --now qemu-guest-agent || true
getent group kvm >/dev/null && sudo usermod -aG kvm "$USER" || true

mkdir -p "$DATA_DIR" "$WORKSPACES_DIR" "$HOME/.local/bin"
chmod 700 "$DATA_DIR"

echo "==> 2/5 Installing Open Dev Hub self-contained linux-x64 binary..."
download_release_binary() {
    local api_url
    if [[ "$HUB_VERSION" == "latest" ]]; then
        api_url="https://api.github.com/repos/${HUB_REPO}/releases/latest"
    else
        api_url="https://api.github.com/repos/${HUB_REPO}/releases/tags/${HUB_VERSION}"
    fi

    local -a curl_auth=()
    [[ -n "$GITHUB_TOKEN" ]] && curl_auth=(-H "Authorization: Bearer ${GITHUB_TOKEN}")

    local release_json
    if ! release_json="$(curl -fsSL "${curl_auth[@]}" -H "Accept: application/vnd.github+json" "$api_url" 2>/dev/null)"; then
        echo "WARNING: No published GitHub Release found at ${api_url} yet. Skipping binary download."
        return 0
    fi

    local asset_url checksum_url
    asset_url="$(echo "$release_json" | jq -r '.assets[] | select(.name | test("linux-x64\\.tar\\.gz$")) | .browser_download_url' | head -n1)"
    checksum_url="$(echo "$release_json" | jq -r '.assets[] | select(.name == "SHA256SUMS.txt") | .browser_download_url' | head -n1)"

    if [[ -z "$asset_url" ]]; then
        echo "WARNING: Release has no linux-x64.tar.gz asset yet. Skipping binary download."
        return 0
    fi

    local tmp_dir
    tmp_dir="$(mktemp -d)"
    trap 'rm -rf "$tmp_dir"' RETURN

    local archive_name
    archive_name="$(basename "$asset_url")"
    curl -fsSL "${curl_auth[@]}" "$asset_url" -o "${tmp_dir}/${archive_name}"

    if [[ -n "$checksum_url" ]]; then
        curl -fsSL "${curl_auth[@]}" "$checksum_url" -o "${tmp_dir}/SHA256SUMS.txt"
        (cd "$tmp_dir" && grep " ${archive_name}$" SHA256SUMS.txt | sha256sum -c -)
    fi

    sudo mkdir -p "$INSTALL_DIR"
    sudo tar -xzf "${tmp_dir}/${archive_name}" -C "$INSTALL_DIR"
    sudo chown -R "${USER}:${USER}" "$INSTALL_DIR"
    sudo chmod +x "${INSTALL_DIR}/OpenDevHub.Web" 2>/dev/null || true
}

download_release_binary

echo "==> 3/5 Configuring open-dev-hub systemd service & updater..."
sudo tee /etc/systemd/system/open-dev-hub.service >/dev/null <<EOF
[Unit]
Description=Open Dev Hub (.NET Blazor)
After=network-online.target
Wants=network-online.target

[Service]
Type=simple
User=${USER}
WorkingDirectory=${INSTALL_DIR}
EnvironmentFile=-/etc/open-dev-hub.env
ExecStart=${INSTALL_DIR}/OpenDevHub.Web
Restart=on-failure
RestartSec=3

[Install]
WantedBy=multi-user.target
EOF

cat <<'EOF' > "$HOME/.local/bin/open-dev-hub-update"
#!/usr/bin/env bash
set -Eeuo pipefail
source /etc/open-dev-hub.env 2>/dev/null || true
HUB_REPO="${OPENDEVHUB_REPO:-Loko3610/open-dev-hub}"
INSTALL_DIR="/opt/open-dev-hub"
echo "==> Checking latest release for ${HUB_REPO}..."
release_json="$(curl -fsSL -H "Accept: application/vnd.github+json" "https://api.github.com/repos/${HUB_REPO}/releases/latest")"
asset_url="$(echo "$release_json" | jq -r '.assets[] | select(.name | test("linux-x64\\.tar\\.gz$")) | .browser_download_url' | head -n1)"
checksum_url="$(echo "$release_json" | jq -r '.assets[] | select(.name == "SHA256SUMS.txt") | .browser_download_url' | head -n1)"
[[ -n "$asset_url" ]] || { echo "No linux-x64.tar.gz asset in latest release." >&2; exit 1; }
tmp_dir="$(mktemp -d)"
trap 'rm -rf "$tmp_dir"' EXIT
archive_name="$(basename "$asset_url")"
curl -fsSL "$asset_url" -o "${tmp_dir}/${archive_name}"
if [[ -n "$checksum_url" ]]; then
    curl -fsSL "$checksum_url" -o "${tmp_dir}/SHA256SUMS.txt"
    (cd "$tmp_dir" && grep " ${archive_name}$" SHA256SUMS.txt | sha256sum -c -)
fi
sudo systemctl stop open-dev-hub.service || true
sudo tar -xzf "${tmp_dir}/${archive_name}" -C "$INSTALL_DIR"
sudo chown -R "${USER}:${USER}" "$INSTALL_DIR"
sudo chmod +x "${INSTALL_DIR}/OpenDevHub.Web"
sudo systemctl start open-dev-hub.service
echo "==> Open Dev Hub updated and restarted."
EOF
chmod +x "$HOME/.local/bin/open-dev-hub-update"

sudo systemctl daemon-reload
if [[ -x "${INSTALL_DIR}/OpenDevHub.Web" ]]; then
    sudo systemctl enable --now open-dev-hub.service
else
    sudo systemctl enable open-dev-hub.service
fi

echo "==> 4/5 Installing selected optional first-boot modules..."
if [[ "$INSTALL_DOCKER" == "1" ]] && ! command -v docker &>/dev/null; then
    echo "  -> Installing Docker Engine & Compose..."
    sudo install -m 0755 -d /etc/apt/keyrings
    curl -fsSL https://download.docker.com/linux/ubuntu/gpg | sudo gpg --dearmor --yes -o /etc/apt/keyrings/docker.gpg
    sudo chmod a+r /etc/apt/keyrings/docker.gpg
    echo "deb [arch=$(dpkg --print-architecture) signed-by=/etc/apt/keyrings/docker.gpg] https://download.docker.com/linux/ubuntu $(. /etc/os-release && echo "$VERSION_CODENAME") stable" \
        | sudo tee /etc/apt/sources.list.d/docker.list >/dev/null
    sudo apt-get update
    sudo DEBIAN_FRONTEND=noninteractive apt-get install -y --no-install-recommends \
        docker-ce docker-ce-cli containerd.io docker-compose-plugin
    sudo apt-get clean
    sudo systemctl enable --now docker
    sudo usermod -aG docker "$USER" || true
fi

if [[ "$INSTALL_DOTNET" == "1" ]]; then
    echo "  -> Installing .NET 10 SDK..."
    curl -fsSL https://dot.net/v1/dotnet-install.sh -o /tmp/dotnet-install.sh
    bash /tmp/dotnet-install.sh --channel 10.0 --install-dir "$HOME/.dotnet"
    rm -f /tmp/dotnet-install.sh
    if ! grep -q 'DOTNET_ROOT' "$HOME/.bashrc"; then
        printf '\nexport DOTNET_ROOT="$HOME/.dotnet"\nexport PATH="$HOME/.local/bin:$DOTNET_ROOT:$DOTNET_ROOT/tools:$PATH"\n' >> "$HOME/.bashrc"
    fi
fi

if [[ "$INSTALL_OLLAMA" == "1" ]] && ! command -v ollama &>/dev/null; then
    echo "  -> Installing Ollama..."
    curl -fsSL https://ollama.com/install.sh | sh
fi

if [[ "$INSTALL_KASMVNC" == "1" ]]; then
    echo "  -> Installing XFCE + KasmVNC (loopback 127.0.0.1:8444)..."
    sudo apt-get update
    sudo DEBIAN_FRONTEND=noninteractive apt-get install -y --no-install-recommends \
        xfce4-session xfwm4 xfce4-panel xfdesktop4 xfce4-terminal dbus-x11 ssl-cert x11-xserver-utils
    if ! dpkg-query -W -f='${Status}' kasmvncserver 2>/dev/null | grep -q 'install ok installed'; then
        kasm_deb="/tmp/kasmvnc.deb"
        codename="$(. /etc/os-release && echo "${VERSION_CODENAME:-noble}")"
        kasm_url="$(curl -fsSL https://api.github.com/repos/kasmtech/KasmVNC/releases/latest \
            | jq -r --arg c "$codename" '(.assets[] | select(.name | test($c + "_.*amd64\\.deb$")) | .browser_download_url), (.assets[] | select(.name | test("noble_.*amd64\\.deb$")) | .browser_download_url)' | head -n1)"
        if [[ -n "$kasm_url" ]]; then
            curl -fsSL "$kasm_url" -o "$kasm_deb"
            sudo DEBIAN_FRONTEND=noninteractive apt-get install -y "$kasm_deb"
            rm -f "$kasm_deb"
        fi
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
            echo "  -> KasmVNC is listening on 127.0.0.1:8444"
            break
        fi
        sleep 0.5
    done
    sudo apt-get clean
fi

if [[ "$INSTALL_CADDY" == "1" ]]; then
    echo "  -> Installing Caddy HTTPS reverse proxy..."
    sudo apt-get update
    sudo DEBIAN_FRONTEND=noninteractive apt-get install -y --no-install-recommends debian-keyring debian-archive-keyring apt-transport-https
    curl -1sLf 'https://dl.cloudsmith.io/public/caddy/stable/gpg.key' | sudo gpg --dearmor --yes -o /usr/share/keyrings/caddy-stable-archive-keyring.gpg
    curl -1sLf 'https://dl.cloudsmith.io/public/caddy/stable/debian.deb.txt' | sudo tee /etc/apt/sources.list.d/caddy-stable.list >/dev/null
    sudo apt-get update
    sudo DEBIAN_FRONTEND=noninteractive apt-get install -y caddy
    sudo apt-get clean

    if [[ -n "$CADDY_DOMAIN" ]]; then
        sudo tee /etc/caddy/Caddyfile >/dev/null <<EOF
${CADDY_DOMAIN} {
    reverse_proxy 127.0.0.1:${PWA_PORT}
}
EOF
    else
        sudo tee /etc/caddy/Caddyfile >/dev/null <<EOF
:443 {
    tls internal
    reverse_proxy 127.0.0.1:${PWA_PORT}
}
EOF
    fi
    sudo systemctl enable --now caddy
fi

echo "==> 5/5 Locking down UFW firewall..."
sudo ufw default deny incoming
sudo ufw default allow outgoing
sudo ufw allow 22/tcp comment "SSH"
if [[ "$INSTALL_CADDY" == "1" ]]; then
    sudo ufw allow 80/tcp comment "Caddy HTTP"
    sudo ufw allow 443/tcp comment "Caddy HTTPS"
else
    sudo ufw allow "${PWA_PORT}/tcp" comment "Open Dev Hub"
fi
sudo ufw --force enable

echo "Open Dev Hub base provisioning finished."
