# Chunk 1: Proxmox Environment, Provisioning & Toolchain Modules

> Read [README.md](README.md) first for locked global decisions.

## Goal

Replace the heavy, single-purpose provisioning in `proxmox-dev-hub` with a **fast (~1–2 min), repo-agnostic Proxmox Ubuntu VM installer** that boots directly into the .NET Blazor Hub, plus an **on-demand Environment/Toolchain Manager** inside the UI so users install only the SDKs, runtimes, and desktop/mobile tools they actually need.

---

## Locked Decisions (Do Not Re-Ask)

- **Proxmox target**: Ubuntu 24.04 LTS Cloud-Init VM (supports Docker, nested KVM/Android, KasmVNC).
- **Default VM hardware**: `4 cores / 8 GB RAM / 40 GB disk` (lighter defaults since heavy toolchains are optional).
- **Hub binary**: Pre-built **self-contained `linux-x64` executable** via GitHub Releases — bundles its own .NET runtime, so the VM does **not** need .NET installed for the Hub UI to run.
- **Optional first-boot checkboxes in `whiptail`**:
  - `Docker Engine & Compose` (checked by default)
  - `KasmVNC Desktop` (unchecked by default)
  - `.NET SDK` (unchecked by default — only for building user's own .NET repos)
  - `Ollama` (unchecked by default — local LLMs)
  - `Caddy` (unchecked by default — automatic HTTPS reverse proxy in front of `:8080`)
- **On-demand toolchain modules**: All toolchains (`.NET SDK`, `Node.js`, `Python`, `KasmVNC`, `Android SDK + AVD + ws-scrcpy`, `Ollama`, `Go`, `Rust`) are **optional** and installable/removable on demand from the Hub UI.
- **Per-repo environments**: **Shared multi-version host toolchains** on the VM + **Docker Compose** for per-repo backing services (databases, Redis, etc.). No Dev Containers in v1.
- **No repo at install time**: Remove `TARGET_GIT_URL` and all project-specific seeding/cloning from `install.sh` and first-boot provisioning.

---

## What We're Building & How It Works

### 1. Proxmox Host Installer (`install.sh`)
Runs on the Proxmox VE host (`root`) via a one-line `curl | bash` command (interactive `whiptail` wizard + `UNATTENDED=1` env overrides, modeled on `proxmox-dev-hub/install.sh`):
- Auto-detects next free VMID, disk storage, snippets storage, and host SSH public keys.
- Prompts for VM resources (cores, RAM, disk, network/VLAN/IP), dev username, Hub password (auto-generated default), and **optional checkboxes** (e.g., install KasmVNC Desktop on first boot).
- Downloads/caches Ubuntu 24.04 LTS cloud image, creates VM with QEMU Guest Agent enabled, attaches Cloud-Init `user-data` snippet, boots VM.
- Waits for QEMU Guest Agent IP, writes summary (URL, generated password, SSH command) into Proxmox VM **Notes**, and cleans up bootstrap secrets.

### 2. Fast Base VM Provisioning (`provision-base.sh`)
Executed by Cloud-Init on first boot as the `dev` user (~1–2 minutes):
- **Core packages**: `qemu-guest-agent`, `ufw`, `git`, `curl`, `wget`, `unzip`, `jq`, `tmux`, `build-essential`, `ca-certificates`.
- **Docker Engine + Compose plugin**: installed and enabled; `dev` user added to `docker` and `kvm` groups.
- **Hub binary**: downloads latest self-contained release archive from GitHub Releases into `/opt/devhub/` (or `~/.devhub/bin/`), creates `~/.devhub/` state dir (`chmod 700`) and `~/workspaces/` for cloned repos.
- **systemd service**: `devhub.service` bound to `0.0.0.0:8080` (configurable port), running as `dev`.
- **Firewall (UFW)**: default deny incoming; allow only `22/tcp` (SSH) and `8080/tcp` (Hub).
- **Optional KasmVNC**: only installed on first boot if the user checked the box in `whiptail`; binds strictly to `127.0.0.1:8444`.

### 3. On-Demand Environment & Toolchain Manager (in Blazor Hub)
A modular recipe system (`IEnvironmentModule` / manifest + idempotent bash scripts) surfaced in the Hub UI with live streaming install logs and installed-version detection:
- **Desktop & Mobile**:
  - `kasmvnc` (XFCE + KasmVNC on `127.0.0.1:8444` + `kasmvnc.service`)
  - `android` (OpenJDK + Android SDK + AVD + `ws-scrcpy` on `127.0.0.1:8000` + `ws-scrcpy.service`)
- **Language Toolchains** (multi-version capable):
  - `.NET SDK` (`dotnet-install.sh` — user can pick channels like 8.0, 9.0, 10.0)
  - `Node.js` (`fnm` or `nvm` — multiple versions)
  - `Python` (`uv` — fast Python + venv management)
  - `Go`, `Rust` (`rustup`), `Java`
- **AI Local Runtimes & CLIs** (also linked from Chunk 4):
  - `ollama` (local LLM server on `127.0.0.1:11434`)
  - CLI agents (Claude Code, Gemini CLI, Codex CLI, `agy`, etc.)
- **Self-Updater**: Hub can check GitHub Releases for a newer self-contained binary, download/verify checksum, swap binary, and trigger `systemctl restart devhub`.

---

## Open Questions (Ask User Before Implementing)

*All Chunk 1 design questions are now locked! Only the new repository name/GitHub owner (from Chunk 6) is needed to finalize the GitHub Releases URL in `install.sh`.*

---

## Deliverables

- `installer/install.sh` (Proxmox host wizard + unattended mode)
- `installer/provision-base.sh` (Cloud-Init first-boot script)
- `src/DevHub.Environments/` — `IEnvironmentModule`, module registry, version detector, streaming recipe runner, and initial idempotent install scripts
- Self-update service + CLI helper (`devhub-update`)
- Unit tests for module detection/state parsing and a dry-run/lint check (`shellcheck`) on all bash scripts
