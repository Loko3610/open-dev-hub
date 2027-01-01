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
    bool Enabled = true);

public sealed record AgentSession(
    string Id,
    string WorkspaceId,
    string Title,
    IReadOnlyList<string> ParticipantHandles,
    string? ExternalSessionId,
    DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt);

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
    string? ParentAgentHandle = null);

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
    Func<ToolApprovalRequest, CancellationToken, Task<bool>>? ApprovalHandler = null);

public interface IAgentDriver
{
    bool CanHandle(AgentDriverKind kind);

    IAsyncEnumerable<AgentEvent> RunTurnAsync(
        AgentTurnContext context,
        CancellationToken cancellationToken = default);
}
