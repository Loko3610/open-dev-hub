using System.Text.RegularExpressions;

namespace OpenDevHub.Environments;

public sealed partial class EnvironmentManager
{
    private readonly IProcessRunner _runner;
    private readonly Dictionary<string, EnvironmentModuleDefinition> _modules;

    public EnvironmentManager(
        IProcessRunner runner,
        IEnumerable<EnvironmentModuleDefinition>? modules = null)
    {
        _runner = runner;
        // ASP.NET DI injects an empty IEnumerable<T> rather than null when unregistered; fall back to BuiltInModules.All.
        var list = modules?.ToList();
        var effective = list is { Count: > 0 } ? list : BuiltInModules.All;
        _modules = effective.ToDictionary(m => m.Id, StringComparer.OrdinalIgnoreCase);
    }

    public IReadOnlyList<EnvironmentModuleDefinition> GetModules() => [.. _modules.Values];

    public EnvironmentModuleDefinition? FindModule(string moduleId) =>
        _modules.TryGetValue(moduleId, out var def) ? def : null;

    public async Task<EnvironmentModuleStatus> GetStatusAsync(
        string moduleId,
        bool checkForUpdate = false,
        CancellationToken cancellationToken = default)
    {
        var module = RequireModule(moduleId);
        try
        {
            using var probeCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            probeCts.CancelAfter(TimeSpan.FromSeconds(5));

            var result = await _runner.RunBashCaptureAsync(module.DetectCommand, cancellationToken: probeCts.Token);
            var installed = result.ExitCode == 0 && !string.IsNullOrWhiteSpace(result.StdOut);
            var installedVer = installed ? result.StdOut : null;

            string? latestVer = null;
            var updateAvailable = false;

            if (checkForUpdate && !string.IsNullOrWhiteSpace(module.LatestVersionCommand))
            {
                using var latestCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                latestCts.CancelAfter(TimeSpan.FromSeconds(8));
                var latestRes = await _runner.RunBashCaptureAsync(module.LatestVersionCommand, cancellationToken: latestCts.Token);
                if (latestRes.ExitCode == 0 && !string.IsNullOrWhiteSpace(latestRes.StdOut))
                {
                    latestVer = latestRes.StdOut;
                    if (installedVer is not null)
                        updateAvailable = IsUpdateAvailable(installedVer, latestVer);
                }
            }

            return new EnvironmentModuleStatus(module, installed, installedVer, latestVer, updateAvailable);
        }
        catch
        {
            return new EnvironmentModuleStatus(module, IsInstalled: false, InstalledVersion: null);
        }
    }

    public async Task<IReadOnlyList<EnvironmentModuleStatus>> GetAllStatusesAsync(
        bool checkForUpdates = false,
        CancellationToken cancellationToken = default)
    {
        var tasks = _modules.Values.Select(m => GetStatusAsync(m.Id, checkForUpdates, cancellationToken));
        return await Task.WhenAll(tasks);
    }

    public async Task<IReadOnlyList<EnvironmentModuleStatus>> GetStatusesByCategoryAsync(
        ModuleCategory category,
        bool checkForUpdates = false,
        CancellationToken cancellationToken = default)
    {
        var tasks = _modules.Values
            .Where(m => m.Category == category)
            .Select(m => GetStatusAsync(m.Id, checkForUpdates, cancellationToken));
        return await Task.WhenAll(tasks);
    }

    public static bool IsUpdateAvailable(string installedOutput, string latestOutput)
    {
        var instMatch = SemVerExtractRegex().Match(installedOutput);
        var latMatch = SemVerExtractRegex().Match(latestOutput);
        if (instMatch.Success && latMatch.Success &&
            Version.TryParse(instMatch.Value, out var instVer) &&
            Version.TryParse(latMatch.Value, out var latVer))
        {
            return latVer > instVer;
        }
        return false;
    }

    public IAsyncEnumerable<ModuleRunEvent> InstallAsync(
        string moduleId,
        string? version = null,
        CancellationToken cancellationToken = default)
    {
        var module = RequireModule(moduleId);
        Dictionary<string, string>? env = null;

        if (!string.IsNullOrWhiteSpace(version))
        {
            if (!module.SupportsVersions)
                throw new InvalidOperationException($"Module '{module.Id}' does not accept a version parameter.");

            if (!SafeVersionRegex().IsMatch(version))
                throw new ArgumentException($"Invalid version string '{version}'.", nameof(version));

            env = new Dictionary<string, string> { ["MODULE_VERSION"] = version };
        }

        return _runner.StreamBashAsync(module.InstallScript, env, cancellationToken);
    }

    private EnvironmentModuleDefinition RequireModule(string moduleId) =>
        FindModule(moduleId) ?? throw new KeyNotFoundException($"Unknown environment module '{moduleId}'.");

    [GeneratedRegex(@"^[A-Za-z0-9._-]+$")]
    private static partial Regex SafeVersionRegex();

    [GeneratedRegex(@"\d+\.\d+(?:\.\d+)?")]
    private static partial Regex SemVerExtractRegex();
}
