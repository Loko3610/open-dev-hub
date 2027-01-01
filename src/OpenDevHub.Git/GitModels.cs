namespace OpenDevHub.Git;

public enum GitProviderKind
{
    GitHub,
    GitLab,
    Generic
}

public sealed record GitProviderUser(
    string Username,
    string? DisplayName,
    string? AvatarUrl);

public sealed record RemoteRepository(
    string Id,
    GitProviderKind Provider,
    string Owner,
    string Name,
    string FullName,
    string CloneUrl,
    string DefaultBranch,
    bool IsPrivate,
    string? Description,
    DateTimeOffset? UpdatedAt);

public sealed record PullRequestSummary(
    int Number,
    string Title,
    string State,
    string SourceBranch,
    string TargetBranch,
    string Author,
    string WebUrl,
    bool IsDraft,
    DateTimeOffset CreatedAt);

public sealed record CreatePullRequestRequest(
    string Owner,
    string RepoName,
    string Title,
    string SourceBranch,
    string TargetBranch,
    string? Body = null,
    bool Draft = false);

public interface IGitProviderClient
{
    GitProviderKind Kind { get; }

    Task<GitProviderUser> GetCurrentUserAsync(string accessToken, string? baseUrl = null, CancellationToken cancellationToken = default);

    Task<IReadOnlyList<RemoteRepository>> ListRepositoriesAsync(
        string accessToken,
        string? searchQuery = null,
        string? baseUrl = null,
        CancellationToken cancellationToken = default);

    Task<IReadOnlyList<PullRequestSummary>> ListPullRequestsAsync(
        string accessToken,
        string owner,
        string repoName,
        string state = "open",
        string? baseUrl = null,
        CancellationToken cancellationToken = default);

    Task<PullRequestSummary> CreatePullRequestAsync(
        string accessToken,
        CreatePullRequestRequest request,
        string? baseUrl = null,
        CancellationToken cancellationToken = default);
}

public sealed record GitFileStatus(string Path, string IndexStatus, string WorkTreeStatus);

public sealed record GitRepoStatus(
    string Branch,
    int Ahead,
    int Behind,
    IReadOnlyList<GitFileStatus> Files);

public sealed record WorkspaceRecord(
    string Id,
    string Owner,
    string Name,
    string LocalPath,
    GitProviderKind Provider,
    string? RemoteUrl,
    string? ProviderBaseUrl,
    IReadOnlyList<string> CompanionWorkspaceIds,
    DateTimeOffset CreatedAt,
    DateTimeOffset LastOpenedAt);

public sealed record DetectedRepoStack(
    IReadOnlyList<string> Stacks,
    IReadOnlyList<string> SuggestedModuleIds,
    IReadOnlyList<string> DockerComposeFiles,
    bool HasEnvExample,
    IReadOnlyList<string> SuggestedSetupCommands);
