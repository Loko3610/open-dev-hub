# Chunk 3: Git Providers, Repo Management & Local Env Setup

> Read [README.md](README.md) first for locked global decisions. Depends on `ISecretStore` from [Chunk 2](chunk-2-credentials.md) and toolchain recipes from [Chunk 1](chunk-1-proxmox-env.md).

## Goal

Let users connect one or more Git accounts directly in the UI, browse and clone any repository into `~/workspaces/`, switch active workspaces effortlessly, manage branches/diffs/commits, and **set up each repo's local dev environment** (toolchains, dependencies, Docker Compose services, `.env` secrets) from the UI — with zero setup required during Proxmox VM creation.

---

## Locked Decisions (Do Not Re-Ask)

- **No repo configured during Proxmox install**: All repo connections happen in the Hub UI after first login.
- **Git providers in v1**: **GitHub** (REST API v3) and **GitLab** (GitLab.com + self-hosted GitLab URLs), plus cloning any generic Git URL.
- **Account model**: **One account per provider** for v1.
- **Pull Requests / Merge Requests**: **Included in v1** (view open PRs/MRs and create new ones from the Hub).
- **Workspace folder layout**: Grouped by owner at `~/workspaces/<owner>/<repo>` (prevents name collisions across orgs; sanitized against path traversal).
- **Companion repos**: Workspaces support **linking companion repos** (e.g., frontend + backend repos worked on together).
- **Secrets**: Credentials come from Chunk 2's `ISecretStore` and are injected in-memory via `GitCredentialInjector` (never persisted in `.git/config`).

---

## What We're Building & How It Works

### 1. Git Provider Abstraction (`IGitProviderClient`)
A clean provider interface so the Hub isn't locked to GitHub:
- **Providers**:
  - `GitHubProvider` (REST API v3 — personal + org repos, private/public, branches, PRs)
  - `GitLabProvider` (GitLab.com + self-hosted GitLab base URL)
  - `GiteaProvider` (Gitea / Forgejo self-hosted)
  - `GenericGitProvider` (clone any HTTPS or SSH URL directly without an API integration)
- **Capabilities**:
  - Test connection & display authenticated username/avatar.
  - Search/list remote repositories (with pagination and filter).
  - Clone into `~/workspaces/<repo-name>` with live progress streaming.

### 2. Workspace Registry & Switcher (`IWorkspaceService`)
- Tracks all local repos in `~/workspaces/` (including repos cloned manually via SSH/terminal — auto-discovered on scan).
- Stores per-workspace metadata in SQLite:
  - Active/pinned status, linked Git provider account, detected tech stack(s), custom build/run/test commands, linked Docker Compose file(s), and per-repo secret references.
- **Active Workspace Context**: Selecting a workspace updates the active context for AI Chat (Chunk 4), File Browser/Editor, Terminal, and Git Diff views (Chunk 5). Users can also work across multiple workspaces cleanly.

### 3. Git Operations Service (`IGitOperationsService`)
Wraps the `git` CLI cleanly (using `System.Diagnostics.Process` with safe argument lists — never shell string interpolation):
- Status (staged, unstaged, untracked), unified diffs, stage/unstage files or hunks, commit, push, pull/fetch.
- Branch list, checkout, create branch, stash/pop, recent commit log.
- All remote ops (`clone`, `fetch`, `pull`, `push`) inject auth via Chunk 2's credential helper.

### 4. Local Repo Environment Setup (`IRepoEnvironmentDetector`)
When a repo is cloned or opened, inspect the repo root and surface a **Repo Setup** panel:
- **Auto-detection**:
  - `.NET`: `*.sln`, `*.slnx`, `*.csproj`, `global.json` → checks required .NET SDK version, offers `dotnet restore` / `dotnet build` / install missing SDK via Chunk 1.
  - `Node.js`: `package.json`, `.nvmrc` → checks Node version, detects `npm`/`pnpm`/`yarn`/`bun`, offers install.
  - `Python`: `pyproject.toml`, `requirements.txt` → offers `uv sync` / venv setup.
  - `Docker Compose`: `docker-compose.yml` / `compose.yml` → lists services, offers Start/Stop/Logs controls right in the UI.
  - `Env templates`: `.env.example` → prompts user to populate missing values into Chunk 2's per-repo secrets store and write `.env`.
  - Custom setup scripts: `Makefile`, `justfile`, or user-defined setup commands saved per workspace.

---

## Open Questions (Ask User Before Implementing)

*All Chunk 3 design questions are locked!*

---

## Deliverables

- `src/DevHub.Git/` — `IGitProviderClient` implementations, `IGitOperationsService`, `IWorkspaceService`, `IRepoEnvironmentDetector`
- Docker Compose status/start/stop/logs runner scoped to a workspace
- Blazor UI components: Git Account Connections, Remote Repo Browser & Clone modal, Workspace Switcher, Repo Setup & Services panel
- Unit tests for stack auto-detection, safe `git` argument escaping, and workspace discovery
