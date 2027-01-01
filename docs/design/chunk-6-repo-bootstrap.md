# Chunk 6: New Repo Bootstrap, Solution Layout & Release Pipeline

> Read [README.md](README.md) first for locked global decisions. This chunk sets up the clean foundation that Chunks 1–5 plug into.

## Goal

Create and initialize the new **.NET C# repository** with a clean, modular solution layout, SQLite persistence foundation, GitHub Actions CI/CD that builds **self-contained Linux binaries** on release tags, and a smooth local dev loop.

---

## Locked Decisions (Do Not Re-Ask)

- **New repo** (separate from `proxmox-dev-hub`).
- **Stack**: ASP.NET Core + Blazor Interactive Server + SQLite + YARP.
- **Distribution**: Pre-built **self-contained Linux binary** published to GitHub Releases (consumed by Chunk 1's `install.sh` and self-updater).

---

## Proposed Solution Layout

Keep the layering lean — only split projects along real domain/test boundaries:

```text
<new-repo>/
├── README.md
├── LICENSE
├── .github/workflows/
│   ├── ci.yml                 # dotnet build + dotnet test + shellcheck
│   └── release.yml            # dotnet publish --self-contained linux-x64 (+ arm64?) -> GitHub Release + SHA256SUMS
├── installer/
│   ├── install.sh             # Proxmox VE host wizard (Chunk 1)
│   └── provision-base.sh      # Cloud-Init base VM setup (Chunk 1)
├── src/
│   ├── DevHub.Web/            # ASP.NET Core + Blazor Server + YARP + Program.cs
│   ├── DevHub.Core/           # Shared models, SQLite DbContext/migrations, ISecretStore, IAgentDriver, IGitProviderClient
│   ├── DevHub.Security/       # Auth, Data Protection vault, GIT_ASKPASS helper (Chunk 2)
│   ├── DevHub.Environments/   # Toolchain modules & recipe runner (Chunk 1)
│   ├── DevHub.Git/            # Git providers, workspace manager, repo env detector (Chunk 3)
│   └── DevHub.Agents/         # Agent Manager, CLI/API/Local drivers, multi-agent bus (Chunk 4)
└── tests/
    └── DevHub.Tests/          # xUnit tests across all modules
```

### Persistence & Startup
- **SQLite** via EF Core (with automatic `Database.MigrateAsync()` on startup) or lightweight Dapper + embedded SQL migrations — stored at `~/.devhub/devhub.db` (overridable via `DEVHUB_DATA_DIR`).
- **Zero-config local dev**: `dotnet run --project src/DevHub.Web` boots immediately on `http://localhost:8080` using a local temp/user data dir so developers can work on the Hub without needing Proxmox.

### Release Pipeline (`release.yml`)
- Triggered on `v*` git tags.
- Publishes `DevHub.Web` with `-r linux-x64 --self-contained true -p:PublishSingleFile=false` (or single-file, verifying Blazor static web assets + YARP work cleanly).
- Bundles `installer/` scripts + `SHA256SUMS.txt` into the GitHub Release so `install.sh` and `devhub-update` can verify downloads.

---

## Open Questions (Ask User Before Implementing)

1. **Repository name & GitHub owner**: What should the new repo be named (e.g., `proxmox-agent-hub`, `open-dev-hub`, `devhub`), and should it be created under your GitHub account (public or private)?
2. **Target .NET version**: Should we target **.NET 10 (LTS)**, or **.NET 9**?
3. **Data access**: Prefer **EF Core + SQLite** (auto-migrations, LINQ) or **Dapper + SQLite** (leaner, smaller self-contained binary)?
4. **License**: MIT, Apache-2.0, or GPLv3?
5. **Local path**: Should the new repo be initialized locally alongside `/home/dev/proxmox-dev-hub` (e.g., `/home/dev/<repo-name>`)?

---

## Deliverables

- Initialized Git repo with `.gitignore`, `README.md`, `LICENSE`, and `.sln` / `.slnx`
- Project skeletons compiling cleanly (`dotnet build` + `dotnet test` green)
- Working `ci.yml` and `release.yml` workflows producing a verified self-contained Linux artifact
- Copy of these chunk design docs moved into `docs/design/` inside the new repo
