using System.ComponentModel;
using System.Diagnostics;
using System.Text.Json;
using OpenDevHub.Security;

namespace OpenDevHub.Git;

public sealed record RemoteRepoSourceStatus(
    string Id,
    string DisplayName,
    GitProviderKind Provider,
    bool IsAvailable,
    string? Detail = null);

public sealed record DiscoveredRemoteRepo(
    RemoteRepository Repository,
    string SourceId,
    string SourceLabel);

public sealed record RemoteRepoDiscoveryResult(
    IReadOnlyList<RemoteRepoSourceStatus> Sources,
    IReadOnlyList<DiscoveredRemoteRepo> Repositories,
    IReadOnlyList<string> Errors);

public interface ICliCommandRunner
{
    Task<GitCommandResult> RunAsync(
        string fileName,
        IReadOnlyList<string> args,
        CancellationToken cancellationToken = default);
}

public sealed class ProcessCliCommandRunner : ICliCommandRunner
{
    public async Task<GitCommandResult> RunAsync(
        string fileName,
        IReadOnlyList<string> args,
        CancellationToken cancellationToken = default)
    {
        var psi = new ProcessStartInfo
        {
            FileName = fileName,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true
        };

        foreach (var arg in args)
            psi.ArgumentList.Add(arg);

        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var currentPath = Environment.GetEnvironmentVariable("PATH") ?? string.Empty;
        if (!string.IsNullOrEmpty(home))
        {
            var localBin = Path.Combine(home, ".local", "bin");
            if (!currentPath.Split(Path.PathSeparator).Contains(localBin, StringComparer.Ordinal))
                psi.Environment["PATH"] = $"{localBin}{Path.PathSeparator}{currentPath}";
        }

        try
        {
            using var proc = new Process { StartInfo = psi };
            proc.Start();
            var stdoutTask = proc.StandardOutput.ReadToEndAsync(cancellationToken);
            var stderrTask = proc.StandardError.ReadToEndAsync(cancellationToken);
            await proc.WaitForExitAsync(cancellationToken);
            return new GitCommandResult(proc.ExitCode, await stdoutTask, await stderrTask);
        }
        catch (Win32Exception ex)
        {
            return new GitCommandResult(-1, string.Empty, ex.Message);
        }
        catch (FileNotFoundException ex)
        {
            return new GitCommandResult(-1, string.Empty, ex.Message);
        }
    }
}

/// <summary>
/// Discovers remote repositories from installed &amp; authenticated Git provider CLIs (gh, glab)
/// as well as GitHub/GitLab tokens stored in the Master Vault.
/// </summary>
public sealed class RemoteRepoDiscoveryService(
    GitHubProviderClient githubClient,
    GitLabProviderClient gitlabClient,
    MasterVaultService vault,
    ICliCommandRunner cliRunner)
{
    public const string SourceGitHubCli = "gh-cli";
    public const string SourceGitHubVault = "github-vault";
    public const string SourceGitLabCli = "glab-cli";
    public const string SourceGitLabVault = "gitlab-vault";

    public async Task<RemoteRepoDiscoveryResult> DiscoverAsync(CancellationToken cancellationToken = default)
    {
        var ghCliTask = DiscoverFromGitHubCliAsync(cancellationToken);
        var ghVaultTask = DiscoverFromVaultAsync(GitProviderKind.GitHub, SourceGitHubVault, "GitHub (Vault)", "github", githubClient, cancellationToken);
        var glabCliTask = DiscoverFromGitLabCliAsync(cancellationToken);
        var glVaultTask = DiscoverFromVaultAsync(GitProviderKind.GitLab, SourceGitLabVault, "GitLab (Vault)", "gitlab", gitlabClient, cancellationToken);

        await Task.WhenAll(ghCliTask, ghVaultTask, glabCliTask, glVaultTask);

        var probeResults = new[] { ghCliTask.Result, ghVaultTask.Result, glabCliTask.Result, glVaultTask.Result };

        var sources = new List<RemoteRepoSourceStatus>();
        var errors = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var repos = new List<DiscoveredRemoteRepo>();

        foreach (var probe in probeResults)
        {
            if (probe.Status is not null)
                sources.Add(probe.Status);
            if (!string.IsNullOrWhiteSpace(probe.Error))
                errors.Add(probe.Error);

            foreach (var repo in probe.Repos)
            {
                var dedupeKey = $"{repo.Repository.Provider}:{repo.Repository.FullName}";
                if (seen.Add(dedupeKey))
                    repos.Add(repo);
            }
        }

        repos.Sort((a, b) =>
        {
            var cmp = Nullable.Compare(b.Repository.UpdatedAt, a.Repository.UpdatedAt);
            return cmp != 0 ? cmp : string.Compare(a.Repository.FullName, b.Repository.FullName, StringComparison.OrdinalIgnoreCase);
        });

        return new RemoteRepoDiscoveryResult(sources, repos, errors);
    }

    /// <summary>
    /// Resolves an access token for cloning a repository from either the Vault or an authenticated CLI (e.g. gh).
    /// </summary>
    public async Task<string?> ResolveCloneTokenAsync(
        GitProviderKind provider,
        string? sourceId = null,
        CancellationToken cancellationToken = default)
    {
        if (sourceId == SourceGitHubCli)
        {
            var cliToken = await TryGetGhTokenAsync(cancellationToken);
            if (!string.IsNullOrWhiteSpace(cliToken))
                return cliToken;
        }

        if (vault.IsUnlocked && provider is GitProviderKind.GitHub or GitProviderKind.GitLab)
        {
            var key = provider == GitProviderKind.GitLab ? "gitlab" : "github";
            var gitSecrets = await vault.ListMetadataAsync(SecretCategory.GitProvider, cancellationToken);
            var match = gitSecrets.FirstOrDefault(s => s.ProviderKey.Equals(key, StringComparison.OrdinalIgnoreCase));
            if (match is not null)
            {
                var token = await vault.GetSecretAsync(match.Id, cancellationToken);
                if (!string.IsNullOrWhiteSpace(token))
                    return token;
            }
        }

        if (provider == GitProviderKind.GitHub)
        {
            var cliToken = await TryGetGhTokenAsync(cancellationToken);
            if (!string.IsNullOrWhiteSpace(cliToken))
                return cliToken;
        }

        return null;
    }

    private async Task<SourceProbeResult> DiscoverFromGitHubCliAsync(CancellationToken cancellationToken)
    {
        var tokenRes = await cliRunner.RunAsync("gh", ["auth", "token"], cancellationToken);
        if (tokenRes.ExitCode == -1)
        {
            return new SourceProbeResult(
                new RemoteRepoSourceStatus(SourceGitHubCli, "GitHub CLI (gh)", GitProviderKind.GitHub, false, "Not installed"),
                [],
                null);
        }

        var token = tokenRes.Succeeded ? tokenRes.StdOut.Trim() : string.Empty;
        if (!string.IsNullOrWhiteSpace(token))
        {
            try
            {
                var list = await githubClient.ListRepositoriesAsync(token, cancellationToken: cancellationToken);
                var wrapped = list.Select(r => new DiscoveredRemoteRepo(r, SourceGitHubCli, "gh CLI")).ToList();
                return new SourceProbeResult(
                    new RemoteRepoSourceStatus(SourceGitHubCli, "GitHub CLI (gh)", GitProviderKind.GitHub, true, $"{wrapped.Count} repo(s)"),
                    wrapped,
                    null);
            }
            catch
            {
                // Fall back to `gh repo list` (e.g. GitHub Enterprise host where api.github.com does not apply)
                var cliList = await TryListWithGhCliAsync(cancellationToken);
                if (cliList is not null)
                {
                    return new SourceProbeResult(
                        new RemoteRepoSourceStatus(SourceGitHubCli, "GitHub CLI (gh)", GitProviderKind.GitHub, true, $"{cliList.Count} repo(s)"),
                        cliList,
                        null);
                }
            }
        }

        // Check whether gh is authenticated via another mechanism or just not signed in
        var fallbackList = await TryListWithGhCliAsync(cancellationToken);
        if (fallbackList is not null)
        {
            return new SourceProbeResult(
                new RemoteRepoSourceStatus(SourceGitHubCli, "GitHub CLI (gh)", GitProviderKind.GitHub, true, $"{fallbackList.Count} repo(s)"),
                fallbackList,
                null);
        }

        return new SourceProbeResult(
            new RemoteRepoSourceStatus(SourceGitHubCli, "GitHub CLI (gh)", GitProviderKind.GitHub, false, "Installed, not signed in (run gh auth login)"),
            [],
            null);
    }

    private async Task<List<DiscoveredRemoteRepo>?> TryListWithGhCliAsync(CancellationToken cancellationToken)
    {
        var res = await cliRunner.RunAsync(
            "gh",
            ["repo", "list", "--limit", "100", "--json", "name,owner,nameWithOwner,url,defaultBranchRef,isPrivate,description,updatedAt"],
            cancellationToken);

        if (!res.Succeeded || string.IsNullOrWhiteSpace(res.StdOut))
            return null;

        try
        {
            using var doc = JsonDocument.Parse(res.StdOut);
            if (doc.RootElement.ValueKind != JsonValueKind.Array)
                return null;

            var repos = new List<DiscoveredRemoteRepo>();
            foreach (var el in doc.RootElement.EnumerateArray())
            {
                var name = TryStr(el, "name") ?? string.Empty;
                var fullName = TryStr(el, "nameWithOwner") ?? string.Empty;
                var owner = el.TryGetProperty("owner", out var ownerEl) && ownerEl.ValueKind == JsonValueKind.Object
                    ? TryStr(ownerEl, "login") ?? string.Empty
                    : string.Empty;

                if (string.IsNullOrWhiteSpace(owner) && fullName.Contains('/'))
                    owner = fullName.Split('/', 2)[0];
                if (string.IsNullOrWhiteSpace(name) || string.IsNullOrWhiteSpace(owner))
                    continue;

                var url = TryStr(el, "url") ?? $"https://github.com/{owner}/{name}";
                var cloneUrl = url.EndsWith(".git", StringComparison.OrdinalIgnoreCase) ? url : $"{url.TrimEnd('/')}.git";
                var defaultBranch = el.TryGetProperty("defaultBranchRef", out var branchEl) && branchEl.ValueKind == JsonValueKind.Object
                    ? TryStr(branchEl, "name") ?? "main"
                    : "main";
                var isPrivate = el.TryGetProperty("isPrivate", out var privEl) && privEl.ValueKind == JsonValueKind.True;

                repos.Add(new DiscoveredRemoteRepo(
                    new RemoteRepository(
                        Id: fullName,
                        Provider: GitProviderKind.GitHub,
                        Owner: owner,
                        Name: name,
                        FullName: string.IsNullOrWhiteSpace(fullName) ? $"{owner}/{name}" : fullName,
                        CloneUrl: cloneUrl,
                        DefaultBranch: defaultBranch,
                        IsPrivate: isPrivate,
                        Description: TryStr(el, "description"),
                        UpdatedAt: TryDate(el, "updatedAt")),
                    SourceGitHubCli,
                    "gh CLI"));
            }

            return repos;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private async Task<SourceProbeResult> DiscoverFromGitLabCliAsync(CancellationToken cancellationToken)
    {
        var apiRes = await cliRunner.RunAsync(
            "glab",
            ["api", "projects?membership=true&simple=true&per_page=100&order_by=last_activity_at"],
            cancellationToken);

        if (apiRes.ExitCode == -1)
        {
            return new SourceProbeResult(
                new RemoteRepoSourceStatus(SourceGitLabCli, "GitLab CLI (glab)", GitProviderKind.GitLab, false, "Not installed"),
                [],
                null);
        }

        if (!apiRes.Succeeded || string.IsNullOrWhiteSpace(apiRes.StdOut))
        {
            return new SourceProbeResult(
                new RemoteRepoSourceStatus(SourceGitLabCli, "GitLab CLI (glab)", GitProviderKind.GitLab, false, "Installed, not signed in (run glab auth login)"),
                [],
                null);
        }

        try
        {
            using var doc = JsonDocument.Parse(apiRes.StdOut);
            if (doc.RootElement.ValueKind != JsonValueKind.Array)
            {
                return new SourceProbeResult(
                    new RemoteRepoSourceStatus(SourceGitLabCli, "GitLab CLI (glab)", GitProviderKind.GitLab, false, "Unexpected response from glab"),
                    [],
                    null);
            }

            var repos = new List<DiscoveredRemoteRepo>();
            foreach (var el in doc.RootElement.EnumerateArray())
            {
                var fullPath = TryStr(el, "path_with_namespace") ?? string.Empty;
                var parts = fullPath.Split('/', 2);
                var owner = parts.Length > 1 ? parts[0] : "gitlab";
                var name = TryStr(el, "path") ?? (parts.Length > 1 ? parts[^1] : fullPath);
                var cloneUrl = TryStr(el, "http_url_to_repo") ?? string.Empty;
                if (string.IsNullOrWhiteSpace(owner) || string.IsNullOrWhiteSpace(name) || string.IsNullOrWhiteSpace(cloneUrl))
                    continue;

                var id = el.TryGetProperty("id", out var idEl) ? idEl.GetRawText() : fullPath;
                repos.Add(new DiscoveredRemoteRepo(
                    new RemoteRepository(
                        Id: id,
                        Provider: GitProviderKind.GitLab,
                        Owner: owner,
                        Name: name,
                        FullName: string.IsNullOrWhiteSpace(fullPath) ? $"{owner}/{name}" : fullPath,
                        CloneUrl: cloneUrl,
                        DefaultBranch: TryStr(el, "default_branch") ?? "main",
                        IsPrivate: !string.Equals(TryStr(el, "visibility"), "public", StringComparison.OrdinalIgnoreCase),
                        Description: TryStr(el, "description"),
                        UpdatedAt: TryDate(el, "last_activity_at")),
                    SourceGitLabCli,
                    "glab CLI"));
            }

            return new SourceProbeResult(
                new RemoteRepoSourceStatus(SourceGitLabCli, "GitLab CLI (glab)", GitProviderKind.GitLab, true, $"{repos.Count} repo(s)"),
                repos,
                null);
        }
        catch (JsonException ex)
        {
            return new SourceProbeResult(
                new RemoteRepoSourceStatus(SourceGitLabCli, "GitLab CLI (glab)", GitProviderKind.GitLab, false, "Failed to parse glab output"),
                [],
                $"GitLab CLI: {ex.Message}");
        }
    }

    private async Task<SourceProbeResult> DiscoverFromVaultAsync(
        GitProviderKind provider,
        string sourceId,
        string displayName,
        string providerKey,
        IGitProviderClient client,
        CancellationToken cancellationToken)
    {
        if (!vault.IsUnlocked)
            return new SourceProbeResult(null, [], null);

        var gitSecrets = await vault.ListMetadataAsync(SecretCategory.GitProvider, cancellationToken);
        var match = gitSecrets.FirstOrDefault(s => s.ProviderKey.Equals(providerKey, StringComparison.OrdinalIgnoreCase));
        if (match is null)
            return new SourceProbeResult(null, [], null);

        try
        {
            var token = await vault.GetSecretAsync(match.Id, cancellationToken);
            if (string.IsNullOrWhiteSpace(token))
                return new SourceProbeResult(null, [], null);

            var list = await client.ListRepositoriesAsync(token, cancellationToken: cancellationToken);
            var label = provider == GitProviderKind.GitHub ? "GitHub Vault" : "GitLab Vault";
            var wrapped = list.Select(r => new DiscoveredRemoteRepo(r, sourceId, label)).ToList();
            return new SourceProbeResult(
                new RemoteRepoSourceStatus(sourceId, displayName, provider, true, $"{wrapped.Count} repo(s)"),
                wrapped,
                null);
        }
        catch (Exception ex)
        {
            return new SourceProbeResult(
                new RemoteRepoSourceStatus(sourceId, displayName, provider, false, "Token error"),
                [],
                $"{displayName}: {ex.Message}");
        }
    }

    private async Task<string?> TryGetGhTokenAsync(CancellationToken cancellationToken)
    {
        var res = await cliRunner.RunAsync("gh", ["auth", "token"], cancellationToken);
        return res.Succeeded && !string.IsNullOrWhiteSpace(res.StdOut) ? res.StdOut.Trim() : null;
    }

    private static string? TryStr(JsonElement el, string prop) =>
        el.TryGetProperty(prop, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    private static DateTimeOffset? TryDate(JsonElement el, string prop) =>
        TryStr(el, prop) is { } s && DateTimeOffset.TryParse(s, out var dt) ? dt : null;

    private sealed record SourceProbeResult(
        RemoteRepoSourceStatus? Status,
        IReadOnlyList<DiscoveredRemoteRepo> Repos,
        string? Error);
}
