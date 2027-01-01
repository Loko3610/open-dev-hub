# Chunk 5: Core Hub UI, Reverse Proxy & Incremental Rework

> Read [README.md](README.md) first for locked global decisions. Integrates [Chunk 1](chunk-1-proxmox-env.md), [Chunk 2](chunk-2-credentials.md), [Chunk 3](chunk-3-git-workspaces.md), and [Chunk 4](chunk-4-agent-manager.md).

## Goal

Build the **ASP.NET Core + Blazor Interactive Server** PWA shell and carry over the core developer features from `proxmox-dev-hub` — **reworking the UI one area at a time** instead of cloning the old monolithic `app.js`/`index.html` all at once.

---

## Locked Decisions (Do Not Re-Ask)

- **Framework**: ASP.NET Core + **Blazor Interactive Server** (all C#, SignalR-based, installable PWA).
- **v1 Features to carry over**:
  1. **AI Chat & Sessions** (reworked UI, powered by Chunk 4's Agent Manager)
  2. **Web Terminal (PTY)**
  3. **Code Editor & File Browser**
  4. **Desktop (KasmVNC) & Android Emulator (`ws-scrcpy`) Reverse Proxy**
- **Incremental UI rework**: Design and build **one UI area at a time** with user review/mockups before moving to the next area.

---

## What We're Building & How It Works

### 1. App Shell & PWA Foundation
- Mobile-first + desktop-responsive Blazor layout (collapsible sidebar on desktop, bottom nav or drawer on mobile).
- PWA `manifest.json` + lightweight service worker for "Add to Home Screen" on phones/tablets.
- Top bar showing **Active Workspace** switcher (Chunk 3), **Active Agent(s)** indicator (Chunk 4), and connection status (SignalR reconnect banner).

### 2. Authenticated Reverse Proxy (YARP)
Use Microsoft's **YARP (`Yarp.ReverseProxy`)** right inside ASP.NET Core, gated by Chunk 2's Cookie Auth middleware:
- `/vnc/*` → `http://127.0.0.1:8444` (KasmVNC HTTP + WebSockets)
- `/android/*` → `http://127.0.0.1:8000` (`ws-scrcpy` HTTP + WebSockets)
- Optional dynamic dev-server preview proxy (e.g., `/preview/<port>/*` → `http://127.0.0.1:<port>`) so users can preview web apps running inside the VM without opening extra firewall ports!
- Neither KasmVNC nor `ws-scrcpy` is ever exposed directly on the network.

### 3. Feature Modules (Built One UI Area at a Time)
1. **Area A — AI Chat & Agent Manager UI**:
   - Workspace-scoped session list + multi-agent thread view.
   - Streaming markdown rendering, collapsible tool-call cards, thinking blocks, agent-to-agent handoff badges, `@agent` mention picker, inline clickable choices/approval buttons, and optional HTML mockup iframe preview.
   - Agent Manager settings panel (add/edit/test API keys, CLI wrappers, local Ollama models).
2. **Area B — Web Terminal (PTY)**:
   - Real Linux PTY backend in C# (using `forkpty`/`openpty` P/Invoke or `tmux` bridge) streamed over WebSocket/SignalR to **xterm.js** (minimal JS interop wrapper).
   - Multi-tab terminals rooted in the active workspace, persistent across browser refreshes (via `tmux` or server-held PTY sessions), mobile helper keys (`Ctrl`, `Esc`, `Tab`, arrows).
3. **Area C — Code Editor & File Browser**:
   - Tree browser scoped to the active workspace (respecting `.gitignore` toggle, quick file search).
   - **Monaco Editor** (or CodeMirror 6) via thin Blazor JS interop for syntax highlighting, diffs, and save-back to disk.
   - Integrated Git status badges and side-by-side diff view (from Chunk 3).
4. **Area D — Desktop (KasmVNC) & Android Emulator Views**:
   - Embedded fullscreen-capable frames proxied through YARP, plus start/stop/status controls for `kasmvnc.service`, `ws-scrcpy.service`, and AVDs (only shown when the corresponding Chunk 1 module is installed).
5. **Area E — Workspaces, Environments & Credentials UI**:
   - Clean settings & onboarding views for Chunk 1 (Toolchains), Chunk 2 (Credentials), and Chunk 3 (Git Accounts & Repos).

---

## Open Questions (Ask User Before Implementing)

1. **UI component library / styling**: Do you prefer a Blazor component kit like **MudBlazor**, **Radzen**, or **FluentUI Blazor**, or custom Tailwind/CSS for full visual control?
2. **Order of UI rework**: Which UI area do you want to design and build **first** (e.g., **App Shell + AI Chat**, or **Workspaces/Credentials onboarding**, or **Web Terminal**)?
3. **Code Editor engine**: Do you want to keep **Monaco Editor** (desktop-grade, heavier on mobile) or switch to **CodeMirror 6** (much lighter and friendlier on phone touchscreens)?
4. **Dev-server preview proxy**: Would you like `/preview/<port>/*` included in YARP so you can preview web apps you're building in the VM over the single `:8080` port?
5. **Visual style**: Dark-mode-first developer aesthetic (like `proxmox-dev-hub`), or light/dark theme toggle? Should we produce an HTML mockup preview before coding each UI area?

---

## Deliverables

- `src/DevHub.Web/` — Blazor Interactive Server host, PWA manifest, YARP reverse proxy config
- Minimal JS interop wrappers only where native browser widgets are required (`xterm.js` for PTY, Monaco/CodeMirror for code editing)
- Incremental UI areas delivered one at a time after user sign-off on each layout
- Integration tests for YARP auth gating (unauthenticated `/vnc/` and `/android/` requests must redirect/401)
