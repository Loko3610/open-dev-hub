# Open Dev Hub

A self-hosted, open **.NET 10 (ASP.NET Core + Blazor)** developer hub for Proxmox Ubuntu VMs.
Connect any Git provider, pull repos into `~/workspaces/`, install toolchains on demand, and run multiple AI agents (CLI wrappers, direct cloud APIs, or local LLMs) behind a single port.

## Quick Start (Proxmox VE Host)

Run as `root` on your Proxmox VE host:

```bash
bash -c "$(curl -fsSL https://raw.githubusercontent.com/Loko3610/open-dev-hub/main/installer/install.sh)"
```

Unattended example:

```bash
UNATTENDED=1 VMID=910 STORAGE=local-lvm CORES=4 RAM_MB=8192 DISK_GB=40 \
  INSTALL_DOCKER=1 INSTALL_KASMVNC=0 INSTALL_DOTNET=0 INSTALL_OLLAMA=0 INSTALL_CADDY=0 \
  bash -c "$(curl -fsSL https://raw.githubusercontent.com/Loko3610/open-dev-hub/main/installer/install.sh)"
```

## Architecture & Build Chunks

Design briefs for each chunk live in [docs/design/README.md](docs/design/README.md):

1. **Chunk 1 — Proxmox Environment & Toolchain Modules** (`installer/`, `src/OpenDevHub.Environments/`)
2. **Chunk 2 — Auth, Credentials & Encrypted Vault**
3. **Chunk 3 — Git Providers & Workspaces**
4. **Chunk 4 — Open AI Agent Manager & Multi-Agent Bus**
5. **Chunk 5 — Blazor UI & YARP Reverse Proxy**
6. **Chunk 6 — Repo Bootstrap & Release Pipeline**

## Local Development

```bash
dotnet build
dotnet test
dotnet run --project src/OpenDevHub.Web
```
