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

## Local Development

```bash
dotnet build
dotnet test
dotnet run --project src/OpenDevHub.Web
```
