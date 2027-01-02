namespace OpenDevHub.Agents;

public sealed record CliAgentPreset(
    string Id,
    string Name,
    string Command,
    string[] DefaultArgs,
    string PromptFlag,
    string? AuthCommand = null,
    string? EnvApiKeyName = null,
    string? ModelFlag = null,
    string? ReasoningFlag = null,
    string? ResumeFlag = null);

/// <summary>
/// Built-in presets for popular coding agent CLIs plus a custom CLI template.
/// </summary>
public static class CliAgentPresets
{
    public static IReadOnlyList<CliAgentPreset> All { get; } =
    [
        new("claude", "Claude Code", "claude", ["--output-format", "text"], "-p", AuthCommand: "claude login", EnvApiKeyName: "ANTHROPIC_API_KEY", ModelFlag: "--model", ReasoningFlag: "--effort", ResumeFlag: "--resume"),
        new("gemini", "Gemini CLI", "gemini", [], "-p", AuthCommand: "gemini", EnvApiKeyName: "GEMINI_API_KEY", ModelFlag: "--model"),
        new("codex", "OpenAI Codex CLI", "codex", ["exec"], "", AuthCommand: "codex login", EnvApiKeyName: "OPENAI_API_KEY", ModelFlag: "--model"),
        new("agy", "Antigravity CLI", "agy", ["--output-format", "stream-json"], "-p", AuthCommand: "agy", ModelFlag: "--model", ResumeFlag: "--conversation"),
        new("opencode", "OpenCode", "opencode", ["run"], "", AuthCommand: "opencode auth login", ModelFlag: "--model", ResumeFlag: "--session"),
        new("aider", "Aider", "aider", ["--yes-always"], "--message", EnvApiKeyName: "OPENAI_API_KEY", ModelFlag: "--model"),
        new("custom", "Custom CLI", "", [], "")
    ];

    public static CliAgentPreset? Find(string? id) =>
        string.IsNullOrWhiteSpace(id)
            ? null
            : All.FirstOrDefault(p => p.Id.Equals(id, StringComparison.OrdinalIgnoreCase));
}
