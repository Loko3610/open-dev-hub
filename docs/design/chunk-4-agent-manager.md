# Chunk 4: Open AI Agent Manager & Multi-Agent Communication

> Read [README.md](README.md) first for locked global decisions. Depends on `ISecretStore` from [Chunk 2](chunk-2-credentials.md) and active workspace context from [Chunk 3](chunk-3-git-workspaces.md).

## Goal

Design an **open, provider-agnostic AI Agent Manager** that lets the user configure multiple AI models and execution methods side-by-side — **CLI wrappers**, **direct cloud APIs**, and **local LLMs** — manage persistent sessions per workspace, and allow **agents to communicate and collaborate with each other** (e.g., architect/coder/reviewer handoffs or delegating subtasks across different models).

---

## Locked Decisions (Do Not Re-Ask)

- **Not tied to Antigravity**: Any AI agent/model can be registered and swapped without changing the Hub core.
- **Multi-method support**: Must support CLI wrappers, direct API keys, and local LLMs under one unified manager.
- **Multi-agent collaboration**: Agents must be able to communicate / pass tasks or messages to each other, not just talk 1:1 with the user.
- **Stack**: C# / ASP.NET Core (streaming via `IAsyncEnumerable<AgentEvent>` pushed to Blazor over SignalR).

---

## What We're Building & How It Works

### 1. Core Abstraction: `IAgentDriver` & `AgentProfile`
Separate **how an agent runs** (Driver) from **a user's configured instance** (Profile):

- **`AgentProfile`** (saved in SQLite, editable in UI):
  - `Id`, `Name` (e.g. `"Claude Code (Opus)"`, `"Local Qwen Coder"`, `"Gemini Reviewer"`), `DriverType`, `ModelId`, `CredentialId` (from Chunk 2), `EndpointUrl` (for local/custom), `SystemPromptOverride`, `Capabilities` (read/write/shell/MCP/can-delegate), `Enabled`.
- **`IAgentDriver`** (pluggable backend adapters):
  1. **`CliWrapperDriver`**: Spawns interactive or headless agent CLIs in the workspace directory (e.g., Claude Code, Gemini CLI, OpenAI Codex CLI, `agy`, Aider, or a user-defined custom CLI command template). Parses structured JSON/NDJSON stream output when supported, or raw streaming stdout/PTY fallback.
  2. **`DirectApiDriver`**: Direct HTTP streaming to cloud providers (Anthropic Messages API, OpenAI Responses/Chat Completions, Google Gemini API, OpenRouter — or built on `Microsoft.Extensions.AI` `IChatClient` so providers share one clean pipeline). Includes optional local tool-calling loop (read/write/search files, run shell commands with approval policy) so raw API models can act as coding agents too.
  3. **`LocalLlmDriver`**: Connects to Ollama (`127.0.0.1:11434`), LM Studio, vLLM, or any OpenAI-compatible local server (auto-discovers installed models via `/api/tags` or `/v1/models`).

### 2. Unified Event Stream (`AgentEvent`)
Every driver emits the same normalized event stream so the Blazor UI (Chunk 5) never cares which backend is running:
- `TextDelta` (streaming markdown tokens)
- `ThinkingDelta` (collapsible reasoning/thoughts)
- `ToolCallStarted` / `ToolCallCompleted` (file read/edit, command run, diff preview)
- `ApprovalRequired` (optional pause for user confirmation on destructive commands/writes)
- `AgentMessageSent` (inter-agent message/handoff)
- `UsageReport` (tokens, cost estimate, latency)
- `Completed` / `Error`

### 3. Multi-Agent Communication Bus (`IAgentOrchestrator` / `IAgentBus`)
Enables multiple configured agents (even mixing providers — e.g., a local Ollama model + Claude Code + Gemini API) to collaborate inside a workspace:
- **Shared Session / Room Model**: A conversation can have **1 agent** (standard chat) or **multiple participant agents** (e.g. `@coder`, `@reviewer`, `@architect`).
- **Two collaboration patterns**:
  1. **Direct Handoff / Mention**: User or Agent A routes a message/task to Agent B (`delegate_to_agent` tool for API/local agents, or structured handoff prompt/file for CLI wrappers). Agent B runs in the same workspace (or a git worktree branch) and posts its result back into the shared thread.
  2. **Shared Message Board / Pipeline**: Agents share a transcript/context summary stored in SQLite, with a configurable max-hops / turn-limit circuit breaker so two agents can never loop infinitely and burn API credits.
- **Safety / Guardrails**:
  - Configurable **max inter-agent turns** and **budget/stop button** (instant `CancellationToken` kill switch for all active agents).
  - Clear visual attribution in the thread showing *which* agent/model said what and which tools it ran.

### 4. Session Persistence
- Conversations, messages, tool events, and participant rosters stored in SQLite per workspace.
- For CLI wrappers that maintain their own native session IDs (like `claude --resume`, `agy`, etc.), store the native `ExternalSessionId` alongside the Hub session so resuming works seamlessly.

---

## Open Questions (Ask User Before Implementing)

1. **Tool execution for Direct API & Local LLMs**: When using a raw API key (Anthropic/OpenAI/Gemini) or local Ollama model, should the Hub provide its own built-in coding tools (read/edit files, grep, run bash) so it works as a full coding agent, or start as chat-only and rely on CLI wrappers for coding?
2. **Approval / Autonomy mode**: Should agents run shell commands & file edits automatically (YOLO/auto-approve), require click-to-approve per risky action, or be configurable per Agent Profile?
3. **Agent-to-agent interaction style**: Which collaboration style do you picture using most?
   - **Manual `@mention` / handoff** (you or an agent explicitly calls `@reviewer` or `@coder`)
   - **Automatic coordinator** (one lead agent breaks work down and delegates to specialist agents automatically)
   - **Both** (manual `@mention` first, coordinator mode on top)?
4. **Parallel edits**: If two agents work in the same repo at the same time, should the Hub isolate them using **Git worktrees** (separate working folders/branches) or serialize write turns in one workspace?
5. **CLI wrappers to ship presets for in v1**: Which CLIs do you want pre-configured out of the box (e.g., Claude Code, Gemini CLI, Codex CLI, `agy`, OpenCode, Aider, plus a "Custom CLI" template)?
6. **`Microsoft.Extensions.AI`**: Are you happy using Microsoft's official `Microsoft.Extensions.AI` abstractions for the Direct API & Local LLM drivers?

---

## Deliverables

- `src/DevHub.Agents/` — `AgentProfile`, `IAgentDriver`, `AgentEvent`, `AgentManager`, `IAgentBus` / `IAgentOrchestrator`
- Driver implementations: `CliWrapperDriver` (with preset configs), `DirectApiDriver`, `LocalLlmDriver` (with model discovery)
- SQLite session & message store (including inter-agent messages and external CLI session mapping)
- Cancellation/circuit-breaker controls (max hops, global stop)
- Unit tests for event normalization, inter-agent loop protection, and mock driver handoffs
