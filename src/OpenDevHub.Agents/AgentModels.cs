namespace OpenDevHub.Agents;

public enum AgentDriverKind
{
    CliWrapper,
    OpenAiCompatible,
    Anthropic,
    LocalOllama
}

public enum ToolApprovalPolicy
{
    AutoApprove,
    AskOnWriteAndShell,
    ReadOnly
}

public enum AgentInteractionMode
{
    Chat,
    Plan
}

public enum ReasoningEffort
{
    Low,
    Medium,
    High
}

public sealed record AgentProfile(
    string Id,
    string Handle,
    string Name,
    AgentDriverKind DriverKind,
    string ModelOrCommand,
    string? CredentialSecretId = null,
    string? EndpointUrl = null,
    string? CliPresetId = null,
    string? CliArgsTemplate = null,
    string? SystemPrompt = null,
    ToolApprovalPolicy ApprovalPolicy = ToolApprovalPolicy.AskOnWriteAndShell,
    bool IsCoordinator = false,
    bool Enabled = true,
    string? DefaultReasoning = null);

public sealed record AgentSession(
    string Id,
    string WorkspaceId,
    string Title,
    IReadOnlyList<string> ParticipantHandles,
    string? ExternalSessionId,
    DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt);

public enum ProviderBillingMode
{
    SubscriptionQuota,
    ApiPayAsYouGo,
    LocalFree
}

public sealed record QuotaBucket(
    string Label,
    double PercentUsed,
    DateTimeOffset? ResetsAt = null);

public sealed record ProviderUsageSummary(
    string ProviderKey,
    long InputTokens,
    long OutputTokens,
    int RequestCount,
    decimal EstimatedCostUsd,
    DateTimeOffset? LastUsedAt,
    ProviderBillingMode BillingMode = ProviderBillingMode.ApiPayAsYouGo,
    double? QuotaPercentUsed = null,
    DateTimeOffset? QuotaResetsAt = null,
    IReadOnlyList<QuotaBucket>? QuotaBuckets = null);

public sealed record AgentMessage(
    string Id,
    string SessionId,
    string SenderRole,
    string SenderHandle,
    string Content,
    string? TargetHandle,
    DateTimeOffset CreatedAt);

public enum AgentEventKind
{
    TextDelta,
    ThinkingDelta,
    ToolCallStarted,
    ToolCallCompleted,
    ApprovalRequired,
    AgentHandoff,
    Completed,
    Error
}

public sealed record AgentEvent(
    AgentEventKind Kind,
    string AgentHandle,
    string? Text = null,
    string? ToolName = null,
    string? ToolInput = null,
    string? TargetAgentHandle = null,
    bool IsError = false,
    string? ParentAgentHandle = null,
    long? InputTokens = null,
    long? OutputTokens = null,
    decimal? EstimatedCostUsd = null);

public sealed record ToolApprovalRequest(
    string AgentHandle,
    string ToolName,
    string Summary);

public sealed record AgentTurnContext(
    AgentSession Session,
    AgentProfile Agent,
    string WorkspacePath,
    string Prompt,
    IReadOnlyList<AgentMessage> History,
    IReadOnlyList<AgentProfile> AvailableAgents,
    Func<ToolApprovalRequest, CancellationToken, Task<bool>>? ApprovalHandler = null,
    AgentInteractionMode InteractionMode = AgentInteractionMode.Chat,
    string ReasoningEffort = "Medium");

public interface IAgentDriver
{
    bool CanHandle(AgentDriverKind kind);

    IAsyncEnumerable<AgentEvent> RunTurnAsync(
        AgentTurnContext context,
        CancellationToken cancellationToken = default);
}
