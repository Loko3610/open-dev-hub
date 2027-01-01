# Open .NET Dev Hub — Multi-Agent Design & Build Plan

This folder contains self-contained chunk briefs for building a new, open-source **.NET C# (ASP.NET Core + Blazor)** successor to `proxmox-dev-hub`.

Unlike `proxmox-dev-hub` (Python/FastAPI, Antigravity-specific, hardcoded repo/SDK setup), this new project is **repo-agnostic** and **AI-agent-agnostic**:
- Runs in a **Proxmox Ubuntu Cloud-Init VM** behind a single exposed port (`8080`, intended for WireGuard/private network or reverse proxy).
- **No repo required at install time** — users sign in to Git providers from the UI, pull repos into `~/workspaces/`, and set up local toolchains/services on demand.
- **Open AI Agent Manager** — users connect multiple AI backends (API keys, CLI wrappers, local LLMs) and can even let agents communicate/collaborate with each other.

---

## Instructions for Any Agent Picking Up a Chunk

1. **Read this `README.md` first**, then read your assigned `chunk-*.md` file in full.
2. **Respect Locked Decisions** — do not re-ask or override items marked as locked below or in your chunk.
3. **Ask the Open Questions FIRST** — every chunk lists open questions that were intentionally left unanswered. Ask the user those questions before finalizing the design or writing code.
4. **Stay within your chunk's boundary** — define clean C# interfaces at chunk boundaries so chunks integrate cleanly without tight coupling.
5. **Rework UI one area at a time** — do not try to build or redesign every screen in one shot.

---

## Locked Global Decisions

| Area | Decision |
| --- | --- |
| **Stack** | ASP.NET Core + **Blazor Interactive Server** (all C#, SignalR-based) |
| **Deployment Target** | Proxmox **Ubuntu 24.04 Cloud-Init VM** (supports Docker, KasmVNC, nested KVM/Android) |
| **User Model** | **Single-user** personal dev hub (one login, simplest security model) |
| **Hub Distribution** | **Pre-built self-contained Linux binary** from GitHub Releases (fast VM boot, no SDK required on host unless user installs it) |
| **Desktop (KasmVNC)** | **Optional checkbox** in the Proxmox `whiptail` installer (and installable later from the UI) |
| **Per-Repo Environments** | **Shared multi-version host toolchains** + **Docker Compose** for per-repo services (DBs, caches, etc.) |
| **AI Architecture** | **Agent Manager** supporting multiple models & connection methods (CLI wrappers, cloud APIs, local LLMs) including **agent-to-agent communication** |
| **v1 Feature Scope** | AI Chat & Sessions (reworked UI), Web Terminal (PTY), Code Editor & File Browser, KasmVNC Desktop & Android Emulator Proxy — **reworked one UI area at a time** |

---

## Chunks & Dependencies

```text
Chunk 6 (Repo Bootstrap & CI) ──► creates the new repo & solution skeleton
        │
        ├──► Chunk 1 (Proxmox Env & Provisioning)     [installer + base VM + toolchain modules]
        ├──► Chunk 2 (Credentials & Secrets Vault)    [auth + SQLite encrypted vault + CLI login]
        │         │
        │         ├──► Chunk 3 (Git & Workspaces)     [Git providers + clone + local env setup]
        │         └──► Chunk 4 (AI Agent Manager)     [CLI/API/local adapters + agent-to-agent bus]
        │
        └──► Chunk 5 (Core Hub UI & Proxy)            [Blazor shell + YARP + Terminal + Editor + Chat UI]
```

| Chunk | File | Status |
| --- | --- | --- |
| **Chunk 1** | [chunk-1-proxmox-env.md](chunk-1-proxmox-env.md) | Core decisions locked; minor details open |
| **Chunk 2** | [chunk-2-credentials.md](chunk-2-credentials.md) | Design drafted; open questions need user input |
| **Chunk 3** | [chunk-3-git-workspaces.md](chunk-3-git-workspaces.md) | Design drafted; open questions need user input |
| **Chunk 4** | [chunk-4-agent-manager.md](chunk-4-agent-manager.md) | Design drafted; open questions need user input |
| **Chunk 5** | [chunk-5-core-hub-ui.md](chunk-5-core-hub-ui.md) | Design drafted; open questions need user input |
| **Chunk 6** | [chunk-6-repo-bootstrap.md](chunk-6-repo-bootstrap.md) | Design drafted; open questions need user input |
