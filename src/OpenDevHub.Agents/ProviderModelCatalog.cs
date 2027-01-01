namespace OpenDevHub.Agents;

public sealed record ProviderCapabilities(
    string ProviderKey,
    IReadOnlyList<string> Models,
    IReadOnlyList<string> ReasoningLevels,
    string DefaultModel,
    string DefaultReasoning);

/// <summary>
/// Maps each AI provider / CLI preset to its supported models and provider-specific reasoning levels.
/// </summary>
public static class ProviderModelCatalog
{
    public static ProviderCapabilities GetCapabilities(AgentDriverKind driverKind, string? cliPresetId = null)
    {
        var key = ResolveProviderKey(driverKind, cliPresetId);
        return key switch
        {
            "anthropic" or "claude" => new(
                key,
                ["claude-sonnet-4-5", "claude-opus-4-5", "claude-haiku-4-5"],
                ["Off", "Low", "Medium", "High", "Max"],
                "claude-sonnet-4-5",
                "Medium"),

            "openai" or "codex" => new(
                key,
                ["gpt-5", "gpt-5-mini", "o3", "o4-mini"],
                ["Minimal", "Low", "Medium", "High"],
                "gpt-5",
                "Medium"),

            "agy" => new(
                key,
                ["Default (agy active model)", "Gemini Neon", "Gemini Carbon", "Gemini Helium", "Gemini Hydrogen", "Orchestrator (Neon)"],
                ["Low", "Medium", "High", "XHigh"],
                "Default (agy active model)",
                "Medium"),

            "gemini" => new(
                key,
                ["gemini-2.5-pro", "gemini-2.5-flash", "gemini-2.5-flash-lite"],
                ["Low", "Medium", "High"],
                "gemini-2.5-pro",
                "Medium"),

            "ollama" => new(
                key,
                ["qwen2.5-coder:14b", "qwen3:14b", "deepseek-r1:14b", "llama3.2:latest"],
                ["Default", "Think"],
                "qwen2.5-coder:14b",
                "Default"),

            _ => new(
                key,
                ["default"],
                ["Low", "Medium", "High"],
                "default",
                "Medium")
        };
    }

    public static string ResolveProviderKey(AgentDriverKind driverKind, string? cliPresetId = null) =>
        driverKind switch
        {
            AgentDriverKind.Anthropic => "anthropic",
            AgentDriverKind.OpenAiCompatible => "openai",
            AgentDriverKind.LocalOllama => "ollama",
            AgentDriverKind.CliWrapper => string.IsNullOrWhiteSpace(cliPresetId) ? "custom" : cliPresetId.Trim().ToLowerInvariant(),
            _ => "custom"
        };
}
