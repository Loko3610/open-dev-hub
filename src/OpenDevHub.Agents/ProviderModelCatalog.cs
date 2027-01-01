using System.Collections.Concurrent;
using System.Text.Json;

namespace OpenDevHub.Agents;

public sealed record ProviderCapabilities(
    string ProviderKey,
    IReadOnlyList<string> Models,
    IReadOnlyList<string> ReasoningLevels,
    string DefaultModel,
    string DefaultReasoning);

/// <summary>
/// Maps each AI provider / CLI preset to its supported models and provider-specific reasoning levels,
/// with optional live-discovered model overrides (e.g. agy models, Ollama /api/tags).
/// </summary>
public static class ProviderModelCatalog
{
    public const string AgyDefaultModelLabel = "Default (agy active model)";
    public const string ClaudeDefaultModelLabel = "Default (claude active model)";

    private static readonly ConcurrentDictionary<string, IReadOnlyList<string>> DiscoveredModels =
        new(StringComparer.OrdinalIgnoreCase);

    public static void SetDiscoveredModels(string providerKey, IReadOnlyList<string> models)
    {
        var key = providerKey.Trim().ToLowerInvariant();
        var cleaned = models.Where(m => !string.IsNullOrWhiteSpace(m)).Select(m => m.Trim()).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        if (cleaned.Count == 0) return;

        if (key is "agy" or "claude")
        {
            var defaultLabel = key == "agy" ? AgyDefaultModelLabel : ClaudeDefaultModelLabel;
            if (!cleaned.Contains(defaultLabel, StringComparer.OrdinalIgnoreCase))
                cleaned.Insert(0, defaultLabel);
        }

        DiscoveredModels[key] = cleaned;
    }

    public static void ClearDiscoveredModels(string? providerKey = null)
    {
        if (string.IsNullOrWhiteSpace(providerKey))
            DiscoveredModels.Clear();
        else
            DiscoveredModels.TryRemove(providerKey.Trim().ToLowerInvariant(), out _);
    }

    public static ProviderCapabilities GetCapabilities(AgentDriverKind driverKind, string? cliPresetId = null)
    {
        var key = ResolveProviderKey(driverKind, cliPresetId);
        var baseline = key switch
        {
            "anthropic" => new ProviderCapabilities(
                key,
                ["claude-sonnet-4-5", "claude-opus-4-5", "claude-haiku-4-5"],
                ["Off", "Low", "Medium", "High", "Max"],
                "claude-sonnet-4-5",
                "Medium"),

            "claude" => new ProviderCapabilities(
                key,
                [ClaudeDefaultModelLabel, "sonnet", "opus", "haiku"],
                ["Off", "Low", "Medium", "High", "Max"],
                ClaudeDefaultModelLabel,
                "Medium"),

            "openai" or "codex" => new ProviderCapabilities(
                key,
                ["gpt-5", "gpt-5-mini", "o3", "o4-mini"],
                ["Minimal", "Low", "Medium", "High"],
                "gpt-5",
                "Medium"),

            "agy" => new ProviderCapabilities(
                key,
                [AgyDefaultModelLabel, "gemini-4-neon-medium", "gemini-4-neon-high", "gemini-4-carbon-medium", "gemini-helium-medium"],
                ["Low", "Medium", "High", "XHigh"],
                AgyDefaultModelLabel,
                "Medium"),

            "gemini" => new ProviderCapabilities(
                key,
                ["gemini-2.5-pro", "gemini-2.5-flash", "gemini-2.5-flash-lite"],
                ["Low", "Medium", "High"],
                "gemini-2.5-pro",
                "Medium"),

            "ollama" => new ProviderCapabilities(
                key,
                ["qwen2.5-coder:14b", "qwen3:14b", "deepseek-r1:14b", "llama3.2:latest"],
                ["Default", "Think"],
                "qwen2.5-coder:14b",
                "Default"),

            _ => new ProviderCapabilities(
                key,
                ["default"],
                ["Low", "Medium", "High"],
                "default",
                "Medium")
        };

        if (DiscoveredModels.TryGetValue(key, out var live) && live.Count > 0)
            return baseline with { Models = live, DefaultModel = live[0] };

        return baseline;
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

    /// <summary>
    /// Parses `agy models` output (either JSON or tab/space-separated `model-id  Display Name` lines).
    /// </summary>
    public static IReadOnlyList<string> ParseAgyModelsOutput(string rawOutput)
    {
        if (string.IsNullOrWhiteSpace(rawOutput)) return [];
        var trimmed = rawOutput.Trim();

        if (trimmed.StartsWith('{') || trimmed.StartsWith('['))
        {
            try
            {
                using var doc = JsonDocument.Parse(trimmed);
                var root = doc.RootElement;
                JsonElement arr = root.ValueKind == JsonValueKind.Array
                    ? root
                    : root.TryGetProperty("models", out var m) && m.ValueKind == JsonValueKind.Array
                        ? m
                        : root.TryGetProperty("data", out var d) && d.ValueKind == JsonValueKind.Array
                            ? d
                            : default;

                if (arr.ValueKind == JsonValueKind.Array)
                {
                    var ids = new List<string>();
                    foreach (var el in arr.EnumerateArray())
                    {
                        var id = el.ValueKind == JsonValueKind.String
                            ? el.GetString()
                            : el.TryGetProperty("id", out var idEl) ? idEl.GetString()
                            : el.TryGetProperty("name", out var nameEl) ? nameEl.GetString()
                            : null;
                        if (!string.IsNullOrWhiteSpace(id)) ids.Add(id.Trim());
                    }
                    return ids.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
                }
            }
            catch (JsonException) { /* fall through to line parser */ }
        }

        var result = new List<string>();
        foreach (var rawLine in trimmed.Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            var line = rawLine.Trim();
            if (line.Length == 0 || line.StartsWith("Error", StringComparison.OrdinalIgnoreCase)) continue;
            var sepIdx = line.IndexOfAny(['\t', ' ']);
            var id = sepIdx > 0 ? line[..sepIdx].Trim() : line;
            if (id.Length > 0 && !id.Contains('…'))
                result.Add(id);
        }
        return result.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
    }

    /// <summary>
    /// Parses `agy usage --json` output into descriptive per-group / per-window quota buckets (e.g. "Gemini · 5h", "Gemini · Weekly").
    /// </summary>
    public static IReadOnlyList<QuotaBucket> ParseAgyUsageBuckets(string rawJson)
    {
        if (string.IsNullOrWhiteSpace(rawJson)) return [];
        try
        {
            using var doc = JsonDocument.Parse(rawJson);
            if (!doc.RootElement.TryGetProperty("command", out var cmd) ||
                !cmd.TryGetProperty("data", out var data) ||
                !data.TryGetProperty("groups", out var groups) ||
                groups.ValueKind != JsonValueKind.Array)
                return [];

            var result = new List<QuotaBucket>();

            foreach (var group in groups.EnumerateArray())
            {
                var groupName = group.TryGetProperty("name", out var gNameEl) ? gNameEl.GetString() ?? "" : "";
                var shortGroup = groupName.Contains("Gemini", StringComparison.OrdinalIgnoreCase) ? "Gemini"
                    : groupName.Contains("Claude", StringComparison.OrdinalIgnoreCase) ? "Claude/GPT"
                    : groupName.Trim();

                if (!group.TryGetProperty("buckets", out var buckets) || buckets.ValueKind != JsonValueKind.Array)
                    continue;

                var groupBuckets = new List<(int SortOrder, QuotaBucket Bucket)>();
                foreach (var bucket in buckets.EnumerateArray())
                {
                    if (!bucket.TryGetProperty("remaining_fraction", out var remEl) || !remEl.TryGetDouble(out var rem))
                        continue;

                    var window = bucket.TryGetProperty("window", out var wEl) ? wEl.GetString() ?? "" : "";
                    var (windowLabel, sortOrder) = window.ToLowerInvariant() switch
                    {
                        "5h" => ("5h", 0),
                        "daily" or "1d" or "24h" => ("Daily", 1),
                        "weekly" or "7d" => ("Weekly", 2),
                        _ => (string.IsNullOrWhiteSpace(window) ? "Quota" : window, 3)
                    };

                    var usedPct = Math.Round(Math.Clamp((1.0 - rem) * 100.0, 0.0, 100.0), 1);
                    DateTimeOffset? resetAt = bucket.TryGetProperty("reset_time", out var rtEl) &&
                                              rtEl.ValueKind == JsonValueKind.String &&
                                              DateTimeOffset.TryParse(rtEl.GetString(), out var parsed)
                        ? parsed
                        : null;

                    var label = string.IsNullOrEmpty(shortGroup) ? windowLabel : $"{shortGroup} · {windowLabel}";
                    groupBuckets.Add((sortOrder, new QuotaBucket(label, usedPct, resetAt)));
                }

                result.AddRange(groupBuckets.OrderBy(x => x.SortOrder).Select(x => x.Bucket));
            }

            return result;
        }
        catch (JsonException)
        {
            return [];
        }
    }

    /// <summary>
    /// Rough per-1M-token USD estimate for pay-as-you-go API calls.
    /// </summary>
    public static decimal EstimateCostUsd(string providerKey, string model, long inputTokens, long outputTokens)
    {
        if (inputTokens <= 0 && outputTokens <= 0) return 0m;
        if (providerKey.Equals("ollama", StringComparison.OrdinalIgnoreCase)) return 0m;

        // shortcut: static approximate $/1M token rates; replace with provider pricing table if exact billing is needed
        var m = model.ToLowerInvariant();
        var (inPerM, outPerM) = m switch
        {
            _ when m.Contains("opus") => (15.00m, 75.00m),
            _ when m.Contains("sonnet") => (3.00m, 15.00m),
            _ when m.Contains("haiku") => (0.80m, 4.00m),
            _ when m.Contains("gpt-5-mini") || m.Contains("o4-mini") => (0.25m, 2.00m),
            _ when m.Contains("gpt-5") || m.Contains("o3") => (2.00m, 8.00m),
            _ when providerKey.Equals("anthropic", StringComparison.OrdinalIgnoreCase) => (3.00m, 15.00m),
            _ when providerKey.Equals("openai", StringComparison.OrdinalIgnoreCase) => (2.00m, 8.00m),
            _ => (0m, 0m)
        };

        return Math.Round((inputTokens / 1_000_000m) * inPerM + (outputTokens / 1_000_000m) * outPerM, 6);
    }

    /// <summary>
    /// Best-effort background refresh of live models from installed CLIs (agy, opencode),
    /// local Ollama, and any unlocked OpenAI / Anthropic API keys in the Vault.
    /// </summary>
    public static async Task RefreshAllLiveModelsAsync(
        OpenAiCompatibleAgentDriver openAiDriver,
        AnthropicAgentDriver anthropicDriver,
        OpenDevHub.Security.ISecretStore? secrets = null,
        CancellationToken cancellationToken = default)
    {
        var tasks = new List<Task>
        {
            Task.Run(async () =>
            {
                var agy = await CliWrapperAgentDriver.DiscoverAgyModelsAsync(cancellationToken);
                if (agy.Count > 0) SetDiscoveredModels("agy", agy);
            }, cancellationToken),
            Task.Run(async () =>
            {
                var oc = await CliWrapperAgentDriver.DiscoverOpenCodeModelsAsync(cancellationToken);
                if (oc.Count > 0) SetDiscoveredModels("opencode", oc);
            }, cancellationToken),
            Task.Run(async () =>
            {
                try
                {
                    var ollama = await openAiDriver.DiscoverLocalModelsAsync(cancellationToken: cancellationToken);
                    if (ollama.Count > 0) SetDiscoveredModels("ollama", ollama);
                }
                catch { /* Ollama may not be installed/running */ }
            }, cancellationToken)
        };

        if (secrets is { IsUnlocked: true })
        {
            tasks.Add(Task.Run(async () =>
            {
                try
                {
                    var aiSecrets = await secrets.ListMetadataAsync(OpenDevHub.Security.SecretCategory.AiProvider, cancellationToken);
                    var openAiMeta = aiSecrets.FirstOrDefault(s => s.ProviderKey.Equals("openai", StringComparison.OrdinalIgnoreCase));
                    if (openAiMeta is not null)
                    {
                        var key = await secrets.GetSecretAsync(openAiMeta.Id, cancellationToken);
                        if (!string.IsNullOrEmpty(key))
                        {
                            var models = await openAiDriver.DiscoverModelsAsync("https://api.openai.com/v1", key, cancellationToken);
                            if (models.Count > 0) SetDiscoveredModels("openai", models);
                        }
                    }

                    var anthropicMeta = aiSecrets.FirstOrDefault(s => s.ProviderKey.Equals("anthropic", StringComparison.OrdinalIgnoreCase));
                    if (anthropicMeta is not null)
                    {
                        var key = await secrets.GetSecretAsync(anthropicMeta.Id, cancellationToken);
                        if (!string.IsNullOrEmpty(key))
                        {
                            var models = await anthropicDriver.DiscoverModelsAsync(key, cancellationToken: cancellationToken);
                            if (models.Count > 0) SetDiscoveredModels("anthropic", models);
                        }
                    }
                }
                catch { /* best-effort API model discovery */ }
            }, cancellationToken));
        }

        await Task.WhenAll(tasks);
    }
}
