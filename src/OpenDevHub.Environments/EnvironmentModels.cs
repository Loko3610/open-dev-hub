namespace OpenDevHub.Environments;

public enum ModuleCategory
{
    Infrastructure,
    DesktopMobile,
    Runtime,
    AiTool
}

public sealed record EnvironmentModuleDefinition(
    string Id,
    string Name,
    string Description,
    ModuleCategory Category,
    string DetectCommand,
    string InstallScript,
    string? UninstallScript = null,
    bool SupportsVersions = false,
    string? DefaultVersion = null);

public sealed record EnvironmentModuleStatus(
    EnvironmentModuleDefinition Module,
    bool IsInstalled,
    string? InstalledVersion);

public sealed record ModuleRunEvent(
    DateTimeOffset Timestamp,
    string Line,
    bool IsError = false,
    int? ExitCode = null);

public sealed record ReleaseUpdateInfo(
    string CurrentVersion,
    string LatestVersion,
    bool UpdateAvailable,
    string? AssetDownloadUrl,
    string? ChecksumDownloadUrl,
    string? ReleaseNotesUrl);
