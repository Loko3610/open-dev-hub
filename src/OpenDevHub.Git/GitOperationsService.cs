using System.Diagnostics;
using OpenDevHub.Security;

namespace OpenDevHub.Git;

public sealed record GitCommandResult(int ExitCode, string StdOut, string StdErr)
{
    public bool Succeeded => ExitCode == 0;
}

/// <summary>
/// Safe wrapper over the git CLI using ProcessStartInfo.ArgumentList (never shell interpolation)
/// and scoped in-memory credential injection for remote operations.
/// </summary>
public sealed class GitOperationsService
{
    public async Task<GitCommandResult> CloneAsync(
        string cloneUrl,
        string destinationPath,
        string? accessToken = null,
        string? tokenUsername = "oauth2",
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(cloneUrl);
        ArgumentException.ThrowIfNullOrWhiteSpace(destinationPath);

        var parent = Path.GetDirectoryName(destinationPath);
        if (!string.IsNullOrEmpty(parent))
            Directory.CreateDirectory(parent);

        var env = string.IsNullOrEmpty(accessToken)
            ? new Dictionary<string, string> { ["GIT_TERMINAL_PROMPT"] = "0" }
            : GitCredentialInjector.CreateGitEnvironment(accessToken, tokenUsername ?? "oauth2");

        return await RunGitAsync(workingDirectory: null, ["clone", "--", cloneUrl, destinationPath], env, cancellationToken);
    }

    public async Task<GitRepoStatus> GetStatusAsync(string repoPath, CancellationToken cancellationToken = default)
    {
        var res = await RunGitAsync(repoPath, ["status", "--porcelain=v2", "--branch"], cancellationToken: cancellationToken);
        EnsureSuccess(res, "git status");

        var branch = "(detached)";
        var ahead = 0;
        var behind = 0;
        var files = new List<GitFileStatus>();

        foreach (var line in res.StdOut.Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            if (line.StartsWith("# branch.head ", StringComparison.Ordinal))
            {
                branch = line["# branch.head ".Length..].Trim();
            }
            else if (line.StartsWith("# branch.ab ", StringComparison.Ordinal))
            {
                var parts = line["# branch.ab ".Length..].Split(' ', StringSplitOptions.RemoveEmptyEntries);
                if (parts.Length >= 2)
                {
                    int.TryParse(parts[0].TrimStart('+'), out ahead);
                    int.TryParse(parts[1].TrimStart('-'), out behind);
                }
            }
            else if (line.StartsWith("1 ", StringComparison.Ordinal) || line.StartsWith("2 ", StringComparison.Ordinal))
            {
                // Porcelain v2: "1 XY sub mH mI mW hH hI path"
                var tokens = line.Split(' ', 9);
                if (tokens.Length >= 9 && tokens[1].Length >= 2)
                {
                    var xy = tokens[1];
                    var path = line.StartsWith("2 ", StringComparison.Ordinal)
                        ? tokens[8].Split('\t')[0]
                        : tokens[8];
                    files.Add(new GitFileStatus(path.Trim(), xy[0].ToString(), xy[1].ToString()));
                }
            }
            else if (line.StartsWith("? ", StringComparison.Ordinal))
            {
                files.Add(new GitFileStatus(line[2..].Trim(), "?", "?"));
            }
        }

        return new GitRepoStatus(branch, ahead, behind, files);
    }

    public async Task<string> GetDiffAsync(string repoPath, bool staged = false, string? filePath = null, CancellationToken cancellationToken = default)
    {
        var args = new List<string> { "diff" };
        if (staged) args.Add("--cached");
        if (!string.IsNullOrWhiteSpace(filePath))
        {
            args.Add("--");
            args.Add(filePath);
        }

        var res = await RunGitAsync(repoPath, args, cancellationToken: cancellationToken);
        EnsureSuccess(res, "git diff");
        return res.StdOut;
    }

    public async Task StageAsync(string repoPath, IEnumerable<string> paths, CancellationToken cancellationToken = default)
    {
        var args = new List<string> { "add", "--" };
        args.AddRange(paths);
        EnsureSuccess(await RunGitAsync(repoPath, args, cancellationToken: cancellationToken), "git add");
    }

    public async Task CommitAsync(string repoPath, string message, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(message);
        EnsureSuccess(await RunGitAsync(repoPath, ["commit", "-m", message], cancellationToken: cancellationToken), "git commit");
    }

    public async Task<IReadOnlyList<string>> ListBranchesAsync(string repoPath, CancellationToken cancellationToken = default)
    {
        var res = await RunGitAsync(repoPath, ["branch", "--format=%(refname:short)"], cancellationToken: cancellationToken);
        EnsureSuccess(res, "git branch");
        return res.StdOut.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
    }

    public async Task CheckoutAsync(string repoPath, string branchName, bool createNew = false, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(branchName);
        var args = createNew ? new[] { "checkout", "-b", branchName } : new[] { "checkout", branchName };
        EnsureSuccess(await RunGitAsync(repoPath, args, cancellationToken: cancellationToken), "git checkout");
    }

    public async Task<GitCommandResult> PullAsync(string repoPath, string? accessToken = null, string? tokenUsername = "oauth2", CancellationToken cancellationToken = default)
    {
        var env = BuildAuthEnv(accessToken, tokenUsername);
        return await RunGitAsync(repoPath, ["pull", "--ff-only"], env, cancellationToken);
    }

    public async Task<GitCommandResult> PushAsync(string repoPath, string? branchName = null, string? accessToken = null, string? tokenUsername = "oauth2", CancellationToken cancellationToken = default)
    {
        var env = BuildAuthEnv(accessToken, tokenUsername);
        var args = string.IsNullOrWhiteSpace(branchName)
            ? new[] { "push" }
            : new[] { "push", "-u", "origin", branchName };
        return await RunGitAsync(repoPath, args, env, cancellationToken);
    }

    public async Task<string?> TryGetOriginUrlAsync(string repoPath, CancellationToken cancellationToken = default)
    {
        var res = await RunGitAsync(repoPath, ["remote", "get-url", "origin"], cancellationToken: cancellationToken);
        return res.Succeeded && !string.IsNullOrWhiteSpace(res.StdOut) ? res.StdOut.Trim() : null;
    }

    /// <summary>
    /// Extracts the real remote owner and repository name from HTTPS or SSH git remote URLs.
    /// </summary>
    public static bool TryParseRemoteOwnerRepo(string? remoteUrl, out string owner, out string repo)
    {
        owner = "";
        repo = "";
        if (string.IsNullOrWhiteSpace(remoteUrl)) return false;

        var trimmed = remoteUrl.Trim();
        string path;
        if (Uri.TryCreate(trimmed, UriKind.Absolute, out var uri) && !string.IsNullOrEmpty(uri.AbsolutePath))
        {
            path = uri.AbsolutePath.Trim('/');
        }
        else if (trimmed.Contains(':') && trimmed.Contains('@'))
        {
            // SCP-style SSH URL: git@github.com:Owner/Repo.git
            path = trimmed[(trimmed.IndexOf(':') + 1)..].Trim('/');
        }
        else
        {
            return false;
        }

        if (path.EndsWith(".git", StringComparison.OrdinalIgnoreCase))
            path = path[..^4];

        var parts = path.Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length < 2) return false;

        repo = parts[^1];
        owner = string.Join('/', parts[..^1]);
        return owner.Length > 0 && repo.Length > 0;
    }

    private static Dictionary<string, string> BuildAuthEnv(string? accessToken, string? tokenUsername) =>
        string.IsNullOrEmpty(accessToken)
            ? new Dictionary<string, string> { ["GIT_TERMINAL_PROMPT"] = "0" }
            : GitCredentialInjector.CreateGitEnvironment(accessToken, tokenUsername ?? "oauth2");

    private static async Task<GitCommandResult> RunGitAsync(
        string? workingDirectory,
        IEnumerable<string> args,
        IReadOnlyDictionary<string, string>? environment = null,
        CancellationToken cancellationToken = default)
    {
        var psi = new ProcessStartInfo
        {
            FileName = "git",
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true
        };
        if (!string.IsNullOrEmpty(workingDirectory))
            psi.WorkingDirectory = workingDirectory;

        foreach (var arg in args)
            psi.ArgumentList.Add(arg);

        psi.Environment["GIT_TERMINAL_PROMPT"] = "0";
        if (environment is not null)
        {
            foreach (var (k, v) in environment)
                psi.Environment[k] = v;
        }

        using var proc = new Process { StartInfo = psi };
        proc.Start();
        var stdoutTask = proc.StandardOutput.ReadToEndAsync(cancellationToken);
        var stderrTask = proc.StandardError.ReadToEndAsync(cancellationToken);
        await proc.WaitForExitAsync(cancellationToken);

        return new GitCommandResult(proc.ExitCode, await stdoutTask, await stderrTask);
    }

    private static void EnsureSuccess(GitCommandResult res, string operation)
    {
        if (!res.Succeeded)
            throw new InvalidOperationException($"{operation} failed (exit {res.ExitCode}): {res.StdErr.Trim()}");
    }
}
