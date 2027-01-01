#!/usr/bin/env bash
# Open Dev Hub — Hands-Off Proxmox VE VM Installer
# Usage (run as root on your Proxmox VE host):
#   bash -c "$(curl -fsSL https://raw.githubusercontent.com/Loko3610/open-dev-hub/main/installer/install.sh)"

set -Eeuo pipefail

# ---------------------------------------------------------------------------
# Defaults & Overridable Environment Variables
# ---------------------------------------------------------------------------
APP_NAME="Open Dev Hub"
HUB_REPO="${HUB_REPO:-Loko3610/open-dev-hub}"
HUB_BRANCH="${HUB_BRANCH:-main}"
HUB_VERSION="${HUB_VERSION:-latest}"       # "latest" or tag like "v0.1.0"
GITHUB_TOKEN="${GITHUB_TOKEN:-}"

IMG_URL="${IMG_URL:-https://cloud-images.ubuntu.com/noble/current/noble-server-cloudimg-amd64.img}"
IMG_CACHE_DIR="/var/lib/vz/template/cache"
IMG_PATH="${IMG_PATH:-${IMG_CACHE_DIR}/ubuntu-24.04-cloudimg-amd64.img}"
REFRESH_IMAGE="${REFRESH_IMAGE:-0}"

UNATTENDED="${UNATTENDED:-0}"
VMID="${VMID:-}"
VM_NAME="${VM_NAME:-open-dev-hub}"
STORAGE="${STORAGE:-}"
SNIPPET_STORAGE="${SNIPPET_STORAGE:-}"
BRIDGE="${BRIDGE:-vmbr0}"
VLAN="${VLAN:-}"
IP_CONFIG="${IP_CONFIG:-dhcp}"             # "dhcp" or "ip=CIDR,gw=GW"
DNS_SERVER="${DNS_SERVER:-}"
CORES="${CORES:-4}"
RAM_MB="${RAM_MB:-8192}"
DISK_GB="${DISK_GB:-40}"
ONBOOT="${ONBOOT:-1}"

DEV_USER="${DEV_USER:-dev}"
DEV_PASSWORD="${DEV_PASSWORD:-}"
SSH_PUBKEY="${SSH_PUBKEY:-}"
SSH_PUBKEY_CONTENT=""

HUB_PASSWORD="${HUB_PASSWORD:-}"
PWA_PORT="${PWA_PORT:-8080}"

# Optional first-boot modules (all also installable later from the Hub UI)
INSTALL_DOCKER="${INSTALL_DOCKER:-1}"
INSTALL_KASMVNC="${INSTALL_KASMVNC:-0}"
INSTALL_DOTNET="${INSTALL_DOTNET:-0}"
INSTALL_OLLAMA="${INSTALL_OLLAMA:-0}"
INSTALL_CADDY="${INSTALL_CADDY:-0}"
CADDY_DOMAIN="${CADDY_DOMAIN:-}"

# ---------------------------------------------------------------------------
# Terminal Formatting & Helpers
# ---------------------------------------------------------------------------
YW='\033[33m'
BL='\033[36m'
RD='\033[01;31m'
GN='\033[1;92m'
DGN='\033[32m'
CL='\033[m'
BOLD='\033[1m'
BFR='\r\033[K'

CM="${GN}✓${CL}"
CROSS="${RD}✗${CL}"
WARN_ICON="${YW}!${CL}"
INFO_ICON="${BL}i${CL}"

SPINNER_PID=""
SNIPPET_FILE=""

cleanup() {
    if [[ -n "$SPINNER_PID" ]] && kill -0 "$SPINNER_PID" 2>/dev/null; then
        kill "$SPINNER_PID" 2>/dev/null || true
        wait "$SPINNER_PID" 2>/dev/null || true
    fi
}

on_error() {
    local exit_code=$?
    local line_no=$1
    cleanup
    echo -e "\n${CROSS} ${RD}Error on line ${line_no} (exit code ${exit_code}).${CL}" >&2
    exit "$exit_code"
}

trap cleanup EXIT
trap 'on_error $LINENO' ERR

is_interactive() {
    [[ "$UNATTENDED" != "1" ]] && [[ -t 0 ]] && [[ -t 1 ]] && command -v whiptail &>/dev/null
}

start_spinner() {
    local msg="$1"
    if [[ -t 1 ]]; then
        (
            local frames=('⠋' '⠙' '⠹' '⠸' '⠼' '⠴' '⠦' '⠧' '⠇' '⠏')
            local i=0
            while true; do
                printf "\r ${BL}%s${CL} %s" "${frames[$i]}" "$msg"
                i=$(( (i + 1) % ${#frames[@]} ))
                sleep 0.1
            done
        ) &
        SPINNER_PID=$!
    else
        echo -e " ${INFO_ICON} ${msg}"
    fi
}

stop_spinner() {
    if [[ -n "$SPINNER_PID" ]] && kill -0 "$SPINNER_PID" 2>/dev/null; then
        kill "$SPINNER_PID" 2>/dev/null || true
        wait "$SPINNER_PID" 2>/dev/null || true
        SPINNER_PID=""
    fi
    if [[ -t 1 ]]; then
        printf "%b" "$BFR"
    fi
}

msg_info()  { stop_spinner; start_spinner "$1"; }
msg_ok()    { stop_spinner; echo -e " ${CM} ${GN}$1${CL}"; }
msg_warn()  { stop_spinner; echo -e " ${WARN_ICON} ${YW}$1${CL}"; }
msg_error() { stop_spinner; echo -e " ${CROSS} ${RD}$1${CL}" >&2; }

header_info() {
    if [[ -t 1 ]]; then clear; fi
    cat <<"EOF"
   ____                    ____                __  __      __
  / __ \____  ___  ____   / __ \___ _   __    / / / /_  __/ /_
 / / / / __ \/ _ \/ __ \ / / / / _ \ | / /   / /_/ / / / / __ \
/ /_/ / /_/ /  __/ / / // /_/ /  __/ |/ /   / __  / /_/ / /_/ /
\____/ .___/\___/_/ /_//_____/\___/|___/   /_/ /_/\__,_/_.___/
    /_/
EOF
    echo -e " ${BL}${BOLD}Hands-Off Proxmox VE VM Installer${CL}"
    echo -e " ${DGN}Self-Contained .NET Blazor Hub • Any Git Repo • Any AI Agent${CL}\n"
}

gen_secret() {
    local len="${1:-20}"
    openssl rand -base64 48 | tr -dc 'A-Za-z0-9' | cut -c1-"$len"
}

# ---------------------------------------------------------------------------
# Preflight Checks
# ---------------------------------------------------------------------------
preflight_checks() {
    if [[ "$EUID" -ne 0 ]]; then
        msg_error "This script must be run as root on your Proxmox VE host."
        exit 1
    fi

    for cmd in qm pvesm pvesh curl openssl base64; do
        if ! command -v "$cmd" &>/dev/null; then
            msg_error "Required command '$cmd' not found. Run this on a Proxmox VE host."
            exit 1
        fi
    done

    if ! pveversion &>/dev/null; then
        msg_error "Proxmox VE environment not detected."
        exit 1
    fi

    if grep -qE '^[Y1]$' /sys/module/kvm_intel/parameters/nested 2>/dev/null || \
       grep -qE '^[Y1]$' /sys/module/kvm_amd/parameters/nested 2>/dev/null; then
        msg_ok "Nested KVM virtualization is enabled on host"
    else
        msg_warn "Nested KVM is not enabled (only needed if you install the Android Emulator module later)."
    fi
}

# ---------------------------------------------------------------------------
# Auto-Discovery Helpers
# ---------------------------------------------------------------------------
detect_next_vmid() {
    pvesh get /cluster/nextid 2>/dev/null || echo 900
}

detect_ssh_pubkey() {
    if [[ -n "$SSH_PUBKEY" ]]; then
        if [[ -f "$SSH_PUBKEY" ]]; then
            head -n1 "$SSH_PUBKEY"
            return
        elif [[ "$SSH_PUBKEY" == ssh-* || "$SSH_PUBKEY" == ecdsa-* ]]; then
            echo "$SSH_PUBKEY"
            return
        fi
    fi

    local candidate
    for candidate in /root/.ssh/id_ed25519.pub /root/.ssh/id_rsa.pub /root/.ssh/id_ecdsa.pub; do
        if [[ -f "$candidate" ]]; then
            head -n1 "$candidate"
            return
        fi
    done

    if [[ -f /root/.ssh/authorized_keys ]]; then
        grep -m1 -E '^(ssh-|ecdsa-)' /root/.ssh/authorized_keys || true
    fi
}

select_storage() {
    if [[ -n "$STORAGE" ]]; then
        if ! pvesm status -content images 2>/dev/null | awk 'NR>1 && $3=="active" {print $1}' | grep -qx "$STORAGE"; then
            msg_error "Storage '$STORAGE' is not active or does not support VM disk images."
            exit 1
        fi
        return
    fi

    local -a storages=() local_items=() net_items=()
    local name stype status total used avail pct
    while read -r name stype status total used avail pct; do
        [[ "$status" == "active" ]] || continue
        storages+=("$name")
        local avail_gb
        avail_gb="$(awk -v kb="$avail" 'BEGIN { printf "%.1f GB free", kb/1048576 }')"
        if [[ "$stype" == "cifs" || "$stype" == "nfs" ]]; then
            net_items+=("$name" "${stype} (${avail_gb}) [network]")
        elif [[ "$name" == "local-lvm" ]]; then
            local_items=("$name" "${stype} (${avail_gb}) [recommended]" "${local_items[@]}")
        else
            local_items+=("$name" "${stype} (${avail_gb})")
        fi
    done < <(pvesm status -content images 2>/dev/null | awk 'NR>1')

    local -a menu_items=("${local_items[@]}" "${net_items[@]}")

    if [[ ${#storages[@]} -eq 0 ]]; then
        msg_error "No active storage pools supporting VM disk images ('images') were found."
        exit 1
    elif [[ ${#storages[@]} -eq 1 ]]; then
        STORAGE="${storages[0]}"
        msg_ok "Using storage pool: ${STORAGE}"
    elif is_interactive; then
        STORAGE="$(whiptail --backtitle "$APP_NAME" --title "VM Disk Storage" \
            --menu "Select the storage pool for the VM disk image:" 16 74 8 \
            "${menu_items[@]}" 3>&1 1>&2 2>&3)" || { msg_warn "Cancelled by user."; exit 0; }
    else
        if printf '%s\n' "${storages[@]}" | grep -qx "local-lvm"; then
            STORAGE="local-lvm"
        else
            STORAGE="${menu_items[0]}"
        fi
    fi
}

ensure_snippet_storage() {
    if [[ -n "$SNIPPET_STORAGE" ]]; then
        if ! pvesm status -content snippets 2>/dev/null | awk 'NR>1 && $3=="active" {print $1}' | grep -qx "$SNIPPET_STORAGE"; then
            msg_error "Snippet storage '$SNIPPET_STORAGE' is not active or does not support snippets."
            exit 1
        fi
        return
    fi

    local existing
    existing="$(pvesm status -content snippets 2>/dev/null | awk 'NR>1 && $3=="active" {print $1; exit}' || true)"
    if [[ -n "$existing" ]]; then
        SNIPPET_STORAGE="$existing"
        msg_ok "Using cloud-init snippets storage: ${SNIPPET_STORAGE}"
        return
    fi

    if pvesm status 2>/dev/null | awk 'NR>1 && $3=="active" {print $1}' | grep -qx "local"; then
        msg_info "Enabling 'snippets' content type on 'local' storage for cloud-init"
        local current_content
        current_content="$(awk '
            /^dir: local$/ { in_local=1; next }
            /^[a-z]+:/ { in_local=0 }
            in_local && /^\s*content / { print $2; exit }
        ' /etc/pve/storage.cfg 2>/dev/null || true)"

        if [[ -n "$current_content" ]]; then
            pvesm set local --content "${current_content},snippets" >/dev/null
        else
            pvesm set local --content "backup,iso,vztmpl,snippets" >/dev/null
        fi
        SNIPPET_STORAGE="local"
        msg_ok "Enabled cloud-init snippets on 'local' storage"
    else
        msg_error "No active storage supports 'snippets', and 'local' storage was not found."
        exit 1
    fi
}

# ---------------------------------------------------------------------------
# Interactive Whiptail Configuration
# ---------------------------------------------------------------------------
select_optional_modules() {
    local docker_state="OFF" kasm_state="OFF" dotnet_state="OFF" ollama_state="OFF" caddy_state="OFF"
    [[ "$INSTALL_DOCKER" == "1" ]] && docker_state="ON"
    [[ "$INSTALL_KASMVNC" == "1" ]] && kasm_state="ON"
    [[ "$INSTALL_DOTNET" == "1" ]] && dotnet_state="ON"
    [[ "$INSTALL_OLLAMA" == "1" ]] && ollama_state="ON"
    [[ "$INSTALL_CADDY" == "1" ]] && caddy_state="ON"

    local selected
    selected="$(whiptail --backtitle "$APP_NAME" --title "Optional First-Boot Modules" \
        --checklist "Select optional modules to install on first boot (all are also installable later from the UI):" 16 78 5 \
        "docker"  "Docker Engine & Compose (for repo databases/services)" "$docker_state" \
        "kasmvnc" "KasmVNC XFCE Desktop (loopback-only, proxied at /vnc/)" "$kasm_state" \
        "dotnet"  ".NET 10 SDK (only needed for building your own .NET repos)" "$dotnet_state" \
        "ollama"  "Ollama local LLM server (127.0.0.1:11434)" "$ollama_state" \
        "caddy"   "Caddy HTTPS reverse proxy in front of the Hub" "$caddy_state" \
        3>&1 1>&2 2>&3)" || { msg_warn "Cancelled by user."; exit 0; }

    INSTALL_DOCKER=0; INSTALL_KASMVNC=0; INSTALL_DOTNET=0; INSTALL_OLLAMA=0; INSTALL_CADDY=0
    [[ "$selected" == *'"docker"'* ]]  && INSTALL_DOCKER=1
    [[ "$selected" == *'"kasmvnc"'* ]] && INSTALL_KASMVNC=1
    [[ "$selected" == *'"dotnet"'* ]]  && INSTALL_DOTNET=1
    [[ "$selected" == *'"ollama"'* ]]  && INSTALL_OLLAMA=1
    [[ "$selected" == *'"caddy"'* ]]   && INSTALL_CADDY=1

    if [[ "$INSTALL_CADDY" == "1" ]]; then
        CADDY_DOMAIN="$(whiptail --backtitle "$APP_NAME" --title "Caddy HTTPS Domain (Optional)" \
            --inputbox "Enter domain for automatic Let's Encrypt HTTPS, or leave blank for Caddy self-signed internal TLS:" 11 72 "$CADDY_DOMAIN" \
            3>&1 1>&2 2>&3)" || exit 0
    fi
}

configure_interactive() {
    if ! whiptail --backtitle "$APP_NAME" --title "$APP_NAME" \
        --yesno "Create a lean Ubuntu 24.04 Open Dev Hub VM.\n\nNo Git repo is required during setup — connect Git providers, AI agents, and toolchains from the web UI after boot.\n\nProceed?" 13 70; then
        msg_warn "Cancelled by user."
        exit 0
    fi

    local mode
    mode="$(whiptail --backtitle "$APP_NAME" --title "Setup Mode" \
        --radiolist "Choose configuration mode (Space to select, Enter to confirm):" 13 72 2 \
        "default"  "Default Settings (4 cores, 8 GB RAM, 40 GB disk, DHCP)" ON \
        "advanced" "Advanced Settings (customize CPU, RAM, disk, IP, passwords)" OFF \
        3>&1 1>&2 2>&3)" || { msg_warn "Cancelled by user."; exit 0; }

    select_storage
    select_optional_modules

    if [[ "$mode" == "advanced" ]]; then
        VMID="$(whiptail --backtitle "$APP_NAME" --title "VM ID" \
            --inputbox "Enter VM ID:" 10 56 "$VMID" 3>&1 1>&2 2>&3)" || exit 0
        VM_NAME="$(whiptail --backtitle "$APP_NAME" --title "Hostname" \
            --inputbox "Enter VM hostname:" 10 56 "$VM_NAME" 3>&1 1>&2 2>&3)" || exit 0
        CORES="$(whiptail --backtitle "$APP_NAME" --title "CPU Cores" \
            --inputbox "Allocate CPU cores (default: 4):" 10 56 "$CORES" 3>&1 1>&2 2>&3)" || exit 0
        RAM_MB="$(whiptail --backtitle "$APP_NAME" --title "Memory (MiB)" \
            --inputbox "Allocate RAM in MiB (default: 8192):" 10 56 "$RAM_MB" 3>&1 1>&2 2>&3)" || exit 0
        DISK_GB="$(whiptail --backtitle "$APP_NAME" --title "Disk Size (GB)" \
            --inputbox "Disk size in GB (default: 40):" 10 56 "$DISK_GB" 3>&1 1>&2 2>&3)" || exit 0
        BRIDGE="$(whiptail --backtitle "$APP_NAME" --title "Network Bridge" \
            --inputbox "Proxmox network bridge:" 10 56 "$BRIDGE" 3>&1 1>&2 2>&3)" || exit 0
        VLAN="$(whiptail --backtitle "$APP_NAME" --title "VLAN Tag (Optional)" \
            --inputbox "VLAN tag (leave blank for none):" 10 56 "$VLAN" 3>&1 1>&2 2>&3)" || exit 0

        local net_mode
        net_mode="$(whiptail --backtitle "$APP_NAME" --title "Network Configuration" \
            --radiolist "Select IP configuration:" 12 60 2 \
            "dhcp"   "DHCP (automatic)" ON \
            "static" "Static IPv4 address" OFF \
            3>&1 1>&2 2>&3)" || exit 0

        if [[ "$net_mode" == "static" ]]; then
            local static_cidr static_gw
            static_cidr="$(whiptail --backtitle "$APP_NAME" --title "Static IPv4 (CIDR)" \
                --inputbox "Enter static IPv4 with CIDR (e.g. 192.168.1.50/24):" 10 64 "" 3>&1 1>&2 2>&3)" || exit 0
            static_gw="$(whiptail --backtitle "$APP_NAME" --title "Gateway IPv4" \
                --inputbox "Enter default gateway IPv4 (e.g. 192.168.1.1):" 10 64 "" 3>&1 1>&2 2>&3)" || exit 0
            DNS_SERVER="$(whiptail --backtitle "$APP_NAME" --title "DNS Server (Optional)" \
                --inputbox "Enter DNS server IP (leave blank for host default):" 10 64 "" 3>&1 1>&2 2>&3)" || exit 0
            IP_CONFIG="ip=${static_cidr},gw=${static_gw}"
        else
            IP_CONFIG="dhcp"
        fi

        DEV_USER="$(whiptail --backtitle "$APP_NAME" --title "Linux Dev User" \
            --inputbox "Username to create inside the VM:" 10 56 "$DEV_USER" 3>&1 1>&2 2>&3)" || exit 0
        DEV_PASSWORD="$(whiptail --backtitle "$APP_NAME" --title "Dev User Password" \
            --inputbox "Password for '${DEV_USER}' (SSH & sudo):" 10 60 "$DEV_PASSWORD" 3>&1 1>&2 2>&3)" || exit 0
        SSH_PUBKEY_CONTENT="$(whiptail --backtitle "$APP_NAME" --title "SSH Public Key (Optional)" \
            --inputbox "SSH public key for '${DEV_USER}' (leave blank for password auth only):" 11 72 "$SSH_PUBKEY_CONTENT" 3>&1 1>&2 2>&3)" || exit 0
        HUB_PASSWORD="$(whiptail --backtitle "$APP_NAME" --title "Hub Login Password" \
            --inputbox "Initial password for the Open Dev Hub web UI:" 10 64 "$HUB_PASSWORD" 3>&1 1>&2 2>&3)" || exit 0
        PWA_PORT="$(whiptail --backtitle "$APP_NAME" --title "Hub HTTP Port" \
            --inputbox "HTTP port for Open Dev Hub:" 10 56 "$PWA_PORT" 3>&1 1>&2 2>&3)" || exit 0

        if whiptail --backtitle "$APP_NAME" --title "Start on Boot" \
            --yesno "Start VM ${VMID} automatically when Proxmox boots?" 9 56; then
            ONBOOT=1
        else
            ONBOOT=0
        fi
    fi

    local modules_summary=""
    [[ "$INSTALL_DOCKER" == "1" ]]  && modules_summary+="Docker, "
    [[ "$INSTALL_KASMVNC" == "1" ]] && modules_summary+="KasmVNC, "
    [[ "$INSTALL_DOTNET" == "1" ]]  && modules_summary+=".NET SDK, "
    [[ "$INSTALL_OLLAMA" == "1" ]]  && modules_summary+="Ollama, "
    [[ "$INSTALL_CADDY" == "1" ]]   && modules_summary+="Caddy HTTPS, "
    modules_summary="${modules_summary%, }"
    [[ -z "$modules_summary" ]] && modules_summary="None (base Hub only)"

    if ! whiptail --backtitle "$APP_NAME" --title "Confirm VM Creation" \
        --yesno "Ready to create ${APP_NAME}:\n\n  VM ID:       ${VMID}\n  Hostname:    ${VM_NAME}\n  Storage:     ${STORAGE}\n  CPU / RAM:   ${CORES} cores / ${RAM_MB} MiB\n  Disk:        ${DISK_GB} GB\n  Network:     ${BRIDGE} (${IP_CONFIG})${VLAN:+ VLAN ${VLAN}}\n  Dev User:    ${DEV_USER}\n  Hub Port:    ${PWA_PORT}\n  Modules:     ${modules_summary}\n  Start Boot:  $([[ "$ONBOOT" == "1" ]] && echo Yes || echo No)\n\nCreate and provision VM now?" 21 74; then
        msg_warn "Cancelled by user."
        exit 0
    fi
}

# ---------------------------------------------------------------------------
# Cloud-Init User-Data Builder
# ---------------------------------------------------------------------------
emit_env_file() {
    cat <<EOF
# Managed by Open Dev Hub installer
OPENDEVHUB_INITIAL_PASSWORD="${HUB_PASSWORD}"
OPENDEVHUB_PORT="${PWA_PORT}"
OPENDEVHUB_BIND_HOST="$([[ "$INSTALL_CADDY" == "1" ]] && echo "127.0.0.1" || echo "0.0.0.0")"
OPENDEVHUB_DATA_DIR="/home/${DEV_USER}/.open-dev-hub"
OPENDEVHUB_WORKSPACES_DIR="/home/${DEV_USER}/workspaces"
OPENDEVHUB_REPO="${HUB_REPO}"
EOF
}

emit_bootstrap_script() {
    cat <<EOF
#!/usr/bin/env bash
set -Eeuo pipefail

LOG_FILE="/var/log/open-dev-hub-provision.log"
exec > >(tee -a "\$LOG_FILE") 2>&1

echo "============================================================"
echo "Open Dev Hub — First-Boot Provisioning Started: \$(date -Is)"
echo "============================================================"

DEV_USER="${DEV_USER}"
HUB_REPO="${HUB_REPO}"
HUB_BRANCH="${HUB_BRANCH}"
HUB_VERSION="${HUB_VERSION}"
GITHUB_TOKEN="${GITHUB_TOKEN}"

systemctl enable --now qemu-guest-agent || true

chown "\${DEV_USER}:\${DEV_USER}" /etc/open-dev-hub.env
chmod 600 /etc/open-dev-hub.env

PROVISION_SCRIPT="/tmp/open-dev-hub-provision-base.sh"
if [[ -n "\$GITHUB_TOKEN" ]]; then
    curl -fsSL \
        -H "Authorization: Bearer \${GITHUB_TOKEN}" \
        -H "Accept: application/vnd.github.raw+json" \
        "https://api.github.com/repos/\${HUB_REPO}/contents/installer/provision-base.sh?ref=\${HUB_BRANCH}" \
        -o "\$PROVISION_SCRIPT"
else
    curl -fsSL "https://raw.githubusercontent.com/\${HUB_REPO}/\${HUB_BRANCH}/installer/provision-base.sh" \
        -o "\$PROVISION_SCRIPT"
fi
chmod 755 "\$PROVISION_SCRIPT"

if sudo -u "\$DEV_USER" -H env \
    NONINTERACTIVE=1 \
    HUB_REPO="\${HUB_REPO}" \
    HUB_VERSION="\${HUB_VERSION}" \
    GITHUB_TOKEN="\${GITHUB_TOKEN}" \
    PWA_PORT="${PWA_PORT}" \
    INSTALL_DOCKER="${INSTALL_DOCKER}" \
    INSTALL_KASMVNC="${INSTALL_KASMVNC}" \
    INSTALL_DOTNET="${INSTALL_DOTNET}" \
    INSTALL_OLLAMA="${INSTALL_OLLAMA}" \
    INSTALL_CADDY="${INSTALL_CADDY}" \
    CADDY_DOMAIN="${CADDY_DOMAIN}" \
    bash "\$PROVISION_SCRIPT"; then
    date -Is > /var/lib/open-dev-hub-provisioned
    rm -f "\$PROVISION_SCRIPT" /usr/local/sbin/open-dev-hub-bootstrap.sh
    echo "============================================================"
    echo "Open Dev Hub — Provisioning Complete: \$(date -Is)"
    echo "============================================================"
else
    date -Is > /var/lib/open-dev-hub-provision-failed
    echo "============================================================"
    echo "Open Dev Hub — Provisioning FAILED: \$(date -Is)"
    echo "============================================================"
    exit 1
fi
EOF
}

generate_cloud_init() {
    local snippet_name="open-dev-hub-${VMID}.yaml"
    SNIPPET_FILE="$(pvesm path "${SNIPPET_STORAGE}:snippets/${snippet_name}")"
    mkdir -p "$(dirname "$SNIPPET_FILE")"

    local dev_pw_hash env_b64 bootstrap_b64
    dev_pw_hash="$(openssl passwd -6 "$DEV_PASSWORD")"
    env_b64="$(emit_env_file | base64 -w 0)"
    bootstrap_b64="$(emit_bootstrap_script | base64 -w 0)"

    {
        cat <<EOF
#cloud-config
hostname: ${VM_NAME}
fqdn: ${VM_NAME}
manage_etc_hosts: true
ssh_pwauth: true
package_update: true
package_upgrade: false

packages:
  - qemu-guest-agent
  - git
  - curl
  - ca-certificates

users:
  - name: ${DEV_USER}
    gecos: Open Dev Hub User
    groups: [sudo, adm, dialout]
    shell: /bin/bash
    sudo: ALL=(ALL) NOPASSWD:ALL
    lock_passwd: false
    passwd: "${dev_pw_hash}"
EOF
        if [[ -n "$SSH_PUBKEY_CONTENT" ]]; then
            echo "    ssh_authorized_keys:"
            echo "      - \"${SSH_PUBKEY_CONTENT}\""
        fi

        cat <<EOF

write_files:
  - path: /etc/open-dev-hub.env
    owner: root:root
    permissions: '0600'
    encoding: b64
    content: ${env_b64}

  - path: /usr/local/sbin/open-dev-hub-bootstrap.sh
    owner: root:root
    permissions: '0700'
    encoding: b64
    content: ${bootstrap_b64}

runcmd:
  - [systemctl, enable, --now, qemu-guest-agent]
  - [/usr/local/sbin/open-dev-hub-bootstrap.sh]
EOF
    } > "$SNIPPET_FILE"

    chmod 600 "$SNIPPET_FILE"
    msg_ok "Generated cloud-init snippet: ${SNIPPET_STORAGE}:snippets/${snippet_name}"
}

# ---------------------------------------------------------------------------
# VM Creation & Boot
# ---------------------------------------------------------------------------
download_cloud_image() {
    mkdir -p "$IMG_CACHE_DIR"
    if [[ "$REFRESH_IMAGE" == "1" || ! -s "$IMG_PATH" ]]; then
        msg_info "Downloading Ubuntu 24.04 LTS cloud image"
        curl -fsSL "$IMG_URL" -o "${IMG_PATH}.tmp"
        mv -f "${IMG_PATH}.tmp" "$IMG_PATH"
        msg_ok "Downloaded Ubuntu 24.04 LTS cloud image"
    else
        msg_ok "Using cached Ubuntu 24.04 cloud image (${IMG_PATH})"
    fi
}

create_vm() {
    if qm status "$VMID" &>/dev/null; then
        msg_error "VMID ${VMID} already exists."
        exit 1
    fi

    local net0="virtio,bridge=${BRIDGE}"
    [[ -n "$VLAN" ]] && net0="${net0},tag=${VLAN}"

    msg_info "Creating Proxmox VM ${VMID} (${VM_NAME})"
    qm create "$VMID" \
        --name "$VM_NAME" \
        --machine q35 \
        --cpu host \
        --cores "$CORES" \
        --memory "$RAM_MB" \
        --net0 "$net0" \
        --scsihw virtio-scsi-pci \
        --vga virtio \
        --serial0 socket \
        --agent enabled=1 \
        --onboot "$ONBOOT" \
        --ostype l26 >/dev/null
    msg_ok "Created VM ${VMID} (${VM_NAME})"

    msg_info "Importing Ubuntu 24.04 disk into '${STORAGE}' and resizing to ${DISK_GB}G"
    qm set "$VMID" --scsi0 "${STORAGE}:0,import-from=${IMG_PATH},discard=on,ssd=1" >/dev/null
    qm disk resize "$VMID" scsi0 "${DISK_GB}G" >/dev/null
    msg_ok "Imported and resized VM disk (${DISK_GB}G on ${STORAGE})"

    local snippet_name="open-dev-hub-${VMID}.yaml"
    local ipconfig_arg="$IP_CONFIG"
    [[ "$ipconfig_arg" == "dhcp" ]] && ipconfig_arg="ip=dhcp"

    msg_info "Attaching cloud-init drive and hands-off provisioning config"
    qm set "$VMID" \
        --ide2 "${STORAGE}:cloudinit" \
        --boot order=scsi0 \
        --ipconfig0 "$ipconfig_arg" \
        --cicustom "user=${SNIPPET_STORAGE}:snippets/${snippet_name}" >/dev/null

    if [[ -n "$DNS_SERVER" ]]; then
        qm set "$VMID" --nameserver "$DNS_SERVER" >/dev/null
    fi
    msg_ok "Attached cloud-init configuration"

    msg_info "Starting VM ${VMID}"
    qm start "$VMID" >/dev/null
    msg_ok "Started VM ${VMID}"
}

DETECTED_VM_IP=""

wait_for_vm_ip() {
    local timeout=180
    local elapsed=0
    local ip=""
    DETECTED_VM_IP=""

    msg_info "Waiting for VM ${VMID} to report IP via QEMU Guest Agent (up to ${timeout}s)"
    while (( elapsed < timeout )); do
        local raw
        if raw="$(qm guest cmd "$VMID" network-get-interfaces 2>/dev/null)"; then
            ip="$(echo "$raw" | grep -oE '"ip-address"\s*:\s*"([0-9]{1,3}\.){3}[0-9]{1,3}"' \
                | cut -d'"' -f4 \
                | grep -v '^127\.' \
                | grep -v '^169\.254\.' \
                | sed -n '1p' || true)"
            if [[ -n "$ip" ]]; then
                DETECTED_VM_IP="$ip"
                msg_ok "VM ${VMID} is online at ${ip}"
                return 0
            fi
        fi
        sleep 3
        elapsed=$((elapsed + 3))
    done

    msg_warn "Timed out waiting for QEMU Guest Agent IP (VM is still booting/provisioning)."
}

set_vm_notes() {
    local vm_ip="$1"
    local url_display
    if [[ "$INSTALL_CADDY" == "1" ]]; then
        url_display="https://${CADDY_DOMAIN:-${vm_ip:-<VM-IP>}}"
    else
        url_display="http://${vm_ip:-<VM-IP>}:${PWA_PORT}"
    fi

    local notes
    notes="$(cat <<EOF
## Open Dev Hub

- **Hub URL:** \`${url_display}\`
- **Dev User:** \`${DEV_USER}\`
- **Provisioning Log:** \`/var/log/open-dev-hub-provision.log\`
- **Update Command (inside VM):** \`open-dev-hub-update\`
- **Source:** https://github.com/${HUB_REPO}
EOF
)"
    qm set "$VMID" --description "$notes" >/dev/null 2>&1 || true
}

# ---------------------------------------------------------------------------
# Main
# ---------------------------------------------------------------------------
main() {
    header_info
    preflight_checks

    VMID="${VMID:-$(detect_next_vmid)}"
    DEV_PASSWORD="${DEV_PASSWORD:-$(gen_secret 16)}"
    HUB_PASSWORD="${HUB_PASSWORD:-$(gen_secret 20)}"
    SSH_PUBKEY_CONTENT="$(detect_ssh_pubkey)"

    if is_interactive; then
        configure_interactive
    else
        select_storage
    fi

    for pair in "VMID:${VMID}" "CORES:${CORES}" "RAM_MB:${RAM_MB}" "DISK_GB:${DISK_GB}" "PWA_PORT:${PWA_PORT}"; do
        local key="${pair%%:*}"
        local val="${pair#*:}"
        if ! [[ "$val" =~ ^[0-9]+$ ]]; then
            msg_error "${key} must be a positive integer (got '${val}')."
            exit 1
        fi
    done

    ensure_snippet_storage
    download_cloud_image
    generate_cloud_init
    create_vm

    wait_for_vm_ip
    local vm_ip="$DETECTED_VM_IP"
    set_vm_notes "$vm_ip"

    local display_ip="${vm_ip:-<VM-IP>}"
    local hub_url
    if [[ "$INSTALL_CADDY" == "1" ]]; then
        hub_url="https://${CADDY_DOMAIN:-$display_ip}"
    else
        hub_url="http://${display_ip}:${PWA_PORT}"
    fi

    echo ""
    echo -e "${GN}====================================================================${CL}"
    echo -e " ${CM} ${BOLD}${APP_NAME} VM Created & Provisioning Started!${CL}"
    echo -e "${GN}====================================================================${CL}"
    echo -e "  VM ID / Name:   ${VMID} (${VM_NAME})"
    echo -e "  Hub URL:        ${BL}${hub_url}${CL}"
    echo -e "  Hub Password:   ${YW}${HUB_PASSWORD}${CL}"
    echo -e "  SSH Login:      ssh ${DEV_USER}@${display_ip}  (password: ${DEV_PASSWORD})"
    echo -e "  Watch Progress: qm guest exec ${VMID} -- tail -n 40 /var/log/open-dev-hub-provision.log"
    echo -e "${GN}====================================================================${CL}\n"
}

main "$@"
