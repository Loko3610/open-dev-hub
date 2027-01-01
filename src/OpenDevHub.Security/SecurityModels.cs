namespace OpenDevHub.Security;

public enum SecretCategory
{
    GitProvider,
    AiProvider,
    LocalLlm,
    RepoEnv
}

public sealed record SecretMetadata(
    string Id,
    SecretCategory Category,
    string ProviderKey,
    string Label,
    string MaskedHint,
    DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt);

public sealed record SecurityOptions
{
    public string DataDirectory { get; set; } =
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".open-dev-hub");

    public string VaultFileName { get; set; } = "vault.db";

    public string CookieName { get; set; } = "opendevhub.session";

    public TimeSpan RememberMeLifetime { get; set; } = TimeSpan.FromDays(30);

    public string VaultPath => Path.Combine(DataDirectory, VaultFileName);
}

public sealed class VaultLockedException()
    : InvalidOperationException("The secrets vault is locked. Sign in with the master password to unlock it.");

public interface ISecretStore
{
    bool IsUnlocked { get; }

    Task<SecretMetadata> SetSecretAsync(
        SecretCategory category,
        string providerKey,
        string label,
        string plaintextValue,
        string? id = null,
        CancellationToken cancellationToken = default);

    Task<string?> GetSecretAsync(string id, CancellationToken cancellationToken = default);

    Task<IReadOnlyList<SecretMetadata>> ListMetadataAsync(
        SecretCategory? category = null,
        CancellationToken cancellationToken = default);

    Task<bool> DeleteSecretAsync(string id, CancellationToken cancellationToken = default);
}

public enum DeviceFlowProvider
{
    GitHub,
    GitLab
}

public sealed record DeviceFlowStartResult(
    string DeviceCode,
    string UserCode,
    string VerificationUri,
    string? VerificationUriComplete,
    int ExpiresInSeconds,
    int IntervalSeconds);

public enum DeviceFlowPollStatus
{
    Pending,
    SlowDown,
    Authorized,
    Expired,
    Denied,
    Error
}

public sealed record DeviceFlowPollResult(
    DeviceFlowPollStatus Status,
    string? AccessToken = null,
    string? RefreshToken = null,
    string? Scope = null,
    string? ErrorDescription = null);
