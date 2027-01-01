using System.Collections.Concurrent;
using OpenDevHub.Agents;

namespace OpenDevHub.Web.Services;

/// <summary>
/// Keeps an in-memory snapshot of per-provider usage (subscription quota %, API tokens/spend,
/// or local LLM tokens) so the UI renders in 0 ms without blocking on external CLI/API checks.
/// </summary>
public sealed class ProviderUsageCache(AgentStore store)
{
    private readonly ConcurrentDictionary<string, (double PercentUsed, DateTimeOffset? ResetsAt, IReadOnlyList<QuotaBucket>? Buckets)> _quotaSnapshots =
        new(StringComparer.OrdinalIgnoreCase);

    private volatile IReadOnlyList<ProviderUsageSummary> _snapshot = [];
    private DateTimeOffset _lastLiveProbeUtc = DateTimeOffset.MinValue;

    public IReadOnlyList<ProviderUsageSummary> Current => _snapshot;

    public void SetSubscriptionQuota(
        string providerKey,
        double percentUsed,
        DateTimeOffset? resetsAt = null,
        IReadOnlyList<QuotaBucket>? buckets = null)
    {
        var clamped = Math.Clamp(percentUsed, 0, 100);
        _quotaSnapshots[providerKey.Trim().ToLowerInvariant()] = (clamped, resetsAt, buckets);
    }

    public async Task RefreshAsync(bool probeLiveQuotas = true, CancellationToken cancellationToken = default)
    {
        if (probeLiveQuotas && DateTimeOffset.UtcNow - _lastLiveProbeUtc > TimeSpan.FromSeconds(15))
        {
            _lastLiveProbeUtc = DateTimeOffset.UtcNow;
            var agyBuckets = await CliWrapperAgentDriver.FetchAgyUsageBucketsAsync(cancellationToken);
            if (agyBuckets.Count > 0)
            {
                var top = agyBuckets.MaxBy(b => b.PercentUsed)!;
                SetSubscriptionQuota("agy", top.PercentUsed, top.ResetsAt, agyBuckets);
            }
        }

        var ledger = await store.GetProviderUsageSummariesAsync(cancellationToken: cancellationToken);
        var merged = new Dictionary<string, ProviderUsageSummary>(StringComparer.OrdinalIgnoreCase);

        foreach (var item in ledger)
        {
            var mode = item.ProviderKey.Contains("ollama", StringComparison.OrdinalIgnoreCase)
                ? ProviderBillingMode.LocalFree
                : item.EstimatedCostUsd > 0
                    ? ProviderBillingMode.ApiPayAsYouGo
                    : ProviderBillingMode.SubscriptionQuota;

            merged[item.ProviderKey] = item with { BillingMode = mode };
        }

        foreach (var (provider, quota) in _quotaSnapshots)
        {
            if (merged.TryGetValue(provider, out var existing))
            {
                merged[provider] = existing with
                {
                    BillingMode = ProviderBillingMode.SubscriptionQuota,
                    QuotaPercentUsed = quota.PercentUsed,
                    QuotaResetsAt = quota.ResetsAt,
                    QuotaBuckets = quota.Buckets
                };
            }
            else
            {
                merged[provider] = new ProviderUsageSummary(
                    ProviderKey: provider,
                    InputTokens: 0,
                    OutputTokens: 0,
                    RequestCount: 0,
                    EstimatedCostUsd: 0m,
                    LastUsedAt: null,
                    BillingMode: ProviderBillingMode.SubscriptionQuota,
                    QuotaPercentUsed: quota.PercentUsed,
                    QuotaResetsAt: quota.ResetsAt,
                    QuotaBuckets: quota.Buckets);
            }
        }

        _snapshot = merged.Values.OrderByDescending(v => v.LastUsedAt ?? DateTimeOffset.MinValue).ToList();
    }
}
