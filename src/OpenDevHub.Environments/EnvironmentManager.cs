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
        _modules = (modules ?? BuiltInModules.All).ToDictionary(m => m.Id, StringComparer.OrdinalIgnoreCase);
    }

    public IReadOnlyList<EnvironmentModuleDefinition> GetModules() => [.. _modules.Values];

    public EnvironmentModuleDefinition? FindModule(string moduleId) =>
        _modules.TryGetValue(moduleId, out var def) ? def : null;

    public async Task<EnvironmentModuleStatus> GetStatusAsync(string moduleId, CancellationToken cancellationToken = default)
    {
        var module = RequireModule(moduleId);
        var result = await _runner.RunBashCaptureAsync(module.DetectCommand, cancellationToken: cancellationToken);
        var installed = result.ExitCode == 0 && !string.IsNullOrWhiteSpace(result.StdOut);
        return new EnvironmentModuleStatus(module, installed, installed ? result.StdOut : null);
    }

    public async Task<IReadOnlyList<EnvironmentModuleStatus>> GetAllStatusesAsync(CancellationToken cancellationToken = default)
    {
        var tasks = _modules.Values.Select(m => GetStatusAsync(m.Id, cancellationToken));
        return await Task.WhenAll(tasks);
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
}
