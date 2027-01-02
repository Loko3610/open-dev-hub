using System.Diagnostics;
using System.Net;
using System.Text;
using OpenDevHub.Git;
using OpenDevHub.Security;
using Xunit;

namespace OpenDevHub.Git.Tests;

public sealed class GitModuleTests : IDisposable
{
    private readonly string _tempDir = Path.Combine(Path.GetTempPath(), $"odh-git-test-{Guid.NewGuid():N}");

    public GitModuleTests() => Directory.CreateDirectory(_tempDir);

    public void Dispose()
    {
        try { Directory.Delete(_tempDir, recursive: true); } catch { /* best-effort */ }
    }

    [Fact]
    public async Task GitHubClient_ListsReposAndCreatesPullRequest()
    {
        const string reposJson = """
            [
              {
                "id": 101,
                "name": "open-dev-hub",
                "full_name": "Loko3610/open-dev-hub",
                "owner": { "login": "Loko3610" },
                "clone_url": "https://github.com/Loko3610/open-dev-hub.git",
                "default_branch": "main",
                "private": false,
                "description": "Open .NET Dev Hub"
              },
              {
                "id": 102,
                "name": "other-repo",
                "full_name": "Loko3610/other-repo",
                "owner": { "login": "Loko3610" },
                "clone_url": "https://github.com/Loko3610/other-repo.git",
                "default_branch": "main",
                "private": true,
                "description": "Unrelated"
              }
            ]
            """;

        const string prJson = """
            {
              "number": 7,
              "title": "Add Chunk 3",
              "state": "open",
              "draft": false,
              "html_url": "https://github.com/Loko3610/open-dev-hub/pull/7",
              "head": { "ref": "feat/chunk-3" },
              "base": { "ref": "main" },
              "user": { "login": "Loko3610" },
              "created_at": "2027-01-01T12:00:00Z"
            }
            """;

        using var http = new HttpClient(new QueueHttpHandler([reposJson, prJson]));
        var client = new GitHubProviderClient(http);

        var repos = await client.ListRepositoriesAsync("gho_tok", searchQuery: "dev-hub");
        Assert.Single(repos);
        Assert.Equal("Loko3610/open-dev-hub", repos[0].FullName);

        var pr = await client.CreatePullRequestAsync("gho_tok",
            new CreatePullRequestRequest("Loko3610", "open-dev-hub", "Add Chunk 3", "feat/chunk-3", "main"));
        Assert.Equal(7, pr.Number);
        Assert.Equal("feat/chunk-3", pr.SourceBranch);
    }

    [Fact]
    public async Task GitLabClient_SupportsSelfHostedBaseUrlAndDraftMergeRequests()
    {
        const string mrJson = """
            {
              "iid": 12,
              "title": "Draft: Wire GitLab",
              "state": "opened",
              "draft": true,
              "web_url": "https://git.internal.lan/team/api/-/merge_requests/12",
              "source_branch": "feat/gl",
              "target_branch": "main",
              "author": { "username": "dev" },
              "created_at": "2027-01-01T12:00:00Z"
            }
            """;

        var handler = new QueueHttpHandler([mrJson]);
        using var http = new HttpClient(handler);
        var client = new GitLabProviderClient(http);

        var mr = await client.CreatePullRequestAsync(
            "glpat_tok",
            new CreatePullRequestRequest("team", "api", "Wire GitLab", "feat/gl", "main", Draft: true),
            baseUrl: "https://git.internal.lan");

        Assert.Equal(12, mr.Number);
        Assert.True(mr.IsDraft);
        Assert.StartsWith("https://git.internal.lan/api/v4/projects/team%2Fapi/merge_requests", handler.LastRequestUrl);
    }

    [Fact]
    public async Task GitOperations_StatusStageCommitBranchAndDiff_WorkOnRealRepo()
    {
        var repoDir = Path.Combine(_tempDir, "sample-repo");
        Directory.CreateDirectory(repoDir);
        RunProcess("git", ["init", "-b", "main"], repoDir);
        RunProcess("git", ["config", "user.name", "Test"], repoDir);
        RunProcess("git", ["config", "user.email", "test@example.com"], repoDir);

        var file = Path.Combine(repoDir, "hello.txt");
        await File.WriteAllTextAsync(file, "v1\n");

        var ops = new GitOperationsService();
        var statusBefore = await ops.GetStatusAsync(repoDir);
        Assert.Single(statusBefore.Files);
        Assert.Equal("?", statusBefore.Files[0].WorkTreeStatus);

        await ops.StageAsync(repoDir, ["hello.txt"]);
        await ops.CommitAsync(repoDir, "initial");

        await ops.CheckoutAsync(repoDir, "feat/test", createNew: true);
        var branches = await ops.ListBranchesAsync(repoDir);
        Assert.Contains("main", branches);
        Assert.Contains("feat/test", branches);

        await File.WriteAllTextAsync(file, "v2\n");
        var diff = await ops.GetDiffAsync(repoDir);
        Assert.Contains("-v1", diff);
        Assert.Contains("+v2", diff);
    }

    [Fact]
    public async Task WorkspaceRegistry_GroupsByOwner_LinksCompanions_AndRejectsTraversal()
    {
        var wsRoot = Path.Combine(_tempDir, "workspaces");
        var dbPath = Path.Combine(_tempDir, "workspaces.db");
        var registry = new WorkspaceRegistry(dbPath, wsRoot);

        var resolved = registry.ResolveRepoPath("Loko3610", "open-dev-hub");
        Assert.Equal(Path.Combine(wsRoot, "Loko3610", "open-dev-hub"), resolved);

        Assert.Throws<ArgumentException>(() => registry.ResolveRepoPath("..", "escape"));
        Assert.Throws<ArgumentException>(() => registry.ResolveRepoPath("owner", "a/b"));

        var web = await registry.RegisterAsync("Loko3610", "client", Path.Combine(wsRoot, "Loko3610", "client"), GitProviderKind.GitHub);
        var api = await registry.RegisterAsync("Loko3610", "api", Path.Combine(wsRoot, "Loko3610", "api"), GitProviderKind.GitHub);

        await registry.LinkCompanionAsync(web.Id, api.Id);
        var reloaded = await registry.GetByIdAsync(web.Id);
        Assert.NotNull(reloaded);
        Assert.Contains(api.Id, reloaded!.CompanionWorkspaceIds);

        await registry.UnlinkCompanionAsync(web.Id, api.Id);
        var unlinked = await registry.GetByIdAsync(web.Id);
        Assert.Empty(unlinked!.CompanionWorkspaceIds);
    }

    [Fact]
    public void RepoEnvironmentDetector_DetectsStacksComposeAndEnvExample()
    {
        var repo = Path.Combine(_tempDir, "fullstack");
        Directory.CreateDirectory(repo);
        File.WriteAllText(Path.Combine(repo, "App.slnx"), "<Solution/>");
        File.WriteAllText(Path.Combine(repo, "package.json"), "{}");
        File.WriteAllText(Path.Combine(repo, "pnpm-lock.yaml"), "");
        File.WriteAllText(Path.Combine(repo, "docker-compose.yml"), "services: {}");
        File.WriteAllText(Path.Combine(repo, ".env.example"), "PORT=8080\n");

        var detected = RepoEnvironmentDetector.Inspect(repo);

        Assert.Contains(".NET", detected.Stacks);
        Assert.Contains("Node.js", detected.Stacks);
        Assert.Contains("dotnet", detected.SuggestedModuleIds);
        Assert.Contains("node", detected.SuggestedModuleIds);
        Assert.Contains("docker", detected.SuggestedModuleIds);
        Assert.Contains("docker-compose.yml", detected.DockerComposeFiles);
        Assert.Contains("pnpm install", detected.SuggestedSetupCommands);
        Assert.True(detected.HasEnvExample);
    }

    [Fact]
    public void GitOperationsService_ParsesHttpsAndSshRemoteOwnerRepo()
    {
        Assert.True(GitOperationsService.TryParseRemoteOwnerRepo("https://github.com/Loko3610/open-dev-hub.git", out var o1, out var r1));
        Assert.Equal("Loko3610", o1);
        Assert.Equal("open-dev-hub", r1);

        Assert.True(GitOperationsService.TryParseRemoteOwnerRepo("git@github.com:Loko3610/open-dev-hub.git", out var o2, out var r2));
        Assert.Equal("Loko3610", o2);
        Assert.Equal("open-dev-hub", r2);

        Assert.True(GitOperationsService.TryParseRemoteOwnerRepo("https://gitlab.com/org/sub/service", out var o3, out var r3));
        Assert.Equal("org/sub", o3);
        Assert.Equal("service", r3);

        Assert.False(GitOperationsService.TryParseRemoteOwnerRepo("not-a-remote", out _, out _));
    }

    [Fact]
    public async Task RemoteRepoDiscovery_DiscoversFromGhAndGlabClisAndDeduplicates()
    {
        const string ghApiJson = """
            [
              {
                "id": 101,
                "name": "open-dev-hub",
                "full_name": "Loko3610/open-dev-hub",
                "owner": { "login": "Loko3610" },
                "clone_url": "https://github.com/Loko3610/open-dev-hub.git",
                "default_branch": "main",
                "private": false,
                "description": "Hub repo",
                "updated_at": "2027-01-02T10:00:00Z"
              }
            ]
            """;

        const string glabApiJson = """
            [
              {
                "id": 55,
                "path": "backend-api",
                "path_with_namespace": "team/backend-api",
                "http_url_to_repo": "https://gitlab.com/team/backend-api.git",
                "default_branch": "main",
                "visibility": "private",
                "description": "Internal API",
                "last_activity_at": "2027-01-02T12:00:00Z"
              }
            ]
            """;

        var vault = new MasterVaultService(Path.Combine(_tempDir, "vault.db"));
        await vault.InitializeAsync("master-pass-123");
        await vault.SetSecretAsync(SecretCategory.GitProvider, "github", "GitHub PAT", "ghp_vault");

        using var ghHttp = new HttpClient(new QueueHttpHandler([ghApiJson, ghApiJson]));
        using var glHttp = new HttpClient(new QueueHttpHandler([]));
        var cli = new FakeCliCommandRunner(new Dictionary<string, GitCommandResult>
        {
            ["gh auth token"] = new(0, "gho_cli_token\n", ""),
            ["glab api projects?membership=true&simple=true&per_page=100&order_by=last_activity_at"] = new(0, glabApiJson, "")
        });

        var svc = new RemoteRepoDiscoveryService(
            new GitHubProviderClient(ghHttp),
            new GitLabProviderClient(glHttp),
            vault,
            cli);

        var result = await svc.DiscoverAsync();

        Assert.Empty(result.Errors);
        // Deduplicated: Loko3610/open-dev-hub appears once despite being in both gh CLI and Vault
        Assert.Equal(2, result.Repositories.Count);
        // Sorted by UpdatedAt descending: GitLab repo (12:00) before GitHub repo (10:00)
        Assert.Equal("team/backend-api", result.Repositories[0].Repository.FullName);
        Assert.Equal(RemoteRepoDiscoveryService.SourceGitLabCli, result.Repositories[0].SourceId);
        Assert.Equal("Loko3610/open-dev-hub", result.Repositories[1].Repository.FullName);
        Assert.Equal(RemoteRepoDiscoveryService.SourceGitHubCli, result.Repositories[1].SourceId);

        var cliToken = await svc.ResolveCloneTokenAsync(GitProviderKind.GitHub, RemoteRepoDiscoveryService.SourceGitHubCli);
        Assert.Equal("gho_cli_token", cliToken);
    }

    [Fact]
    public async Task RemoteRepoDiscovery_FallsBackToGhRepoListWhenAuthTokenMissing()
    {
        const string ghRepoListJson = """
            [
              {
                "name": "cli-only-repo",
                "owner": { "login": "devuser" },
                "nameWithOwner": "devuser/cli-only-repo",
                "url": "https://github.com/devuser/cli-only-repo",
                "defaultBranchRef": { "name": "main" },
                "isPrivate": true,
                "description": "Listed via gh repo list",
                "updatedAt": "2027-01-01T08:00:00Z"
              }
            ]
            """;

        var vault = new MasterVaultService(Path.Combine(_tempDir, "vault2.db"));
        using var ghHttp = new HttpClient(new QueueHttpHandler([]));
        using var glHttp = new HttpClient(new QueueHttpHandler([]));
        var cli = new FakeCliCommandRunner(new Dictionary<string, GitCommandResult>
        {
            ["gh auth token"] = new(1, "", "not supported"),
            ["gh repo list --limit 100 --json name,owner,nameWithOwner,url,defaultBranchRef,isPrivate,description,updatedAt"] = new(0, ghRepoListJson, ""),
            ["glab api projects?membership=true&simple=true&per_page=100&order_by=last_activity_at"] = new(-1, "", "not found")
        });

        var svc = new RemoteRepoDiscoveryService(
            new GitHubProviderClient(ghHttp),
            new GitLabProviderClient(glHttp),
            vault,
            cli);

        var result = await svc.DiscoverAsync();

        Assert.Single(result.Repositories);
        Assert.Equal("devuser/cli-only-repo", result.Repositories[0].Repository.FullName);
        Assert.Equal("https://github.com/devuser/cli-only-repo.git", result.Repositories[0].Repository.CloneUrl);
        Assert.True(result.Repositories[0].Repository.IsPrivate);
        Assert.Contains(result.Sources, s => s.Id == RemoteRepoDiscoveryService.SourceGitHubCli && s.IsAvailable);
        Assert.Contains(result.Sources, s => s.Id == RemoteRepoDiscoveryService.SourceGitLabCli && !s.IsAvailable);
    }

    private sealed class FakeCliCommandRunner(IReadOnlyDictionary<string, GitCommandResult> responses) : ICliCommandRunner
    {
        public Task<GitCommandResult> RunAsync(string fileName, IReadOnlyList<string> args, CancellationToken cancellationToken = default)
        {
            var key = $"{fileName} {string.Join(' ', args)}";
            return Task.FromResult(responses.TryGetValue(key, out var res)
                ? res
                : new GitCommandResult(-1, "", $"No stub for '{key}'"));
        }
    }

    private static void RunProcess(string file, string[] args, string cwd)
    {
        var psi = new ProcessStartInfo { FileName = file, WorkingDirectory = cwd, UseShellExecute = false };
        foreach (var a in args) psi.ArgumentList.Add(a);
        using var p = Process.Start(psi)!;
        p.WaitForExit();
        Assert.Equal(0, p.ExitCode);
    }

    private sealed class QueueHttpHandler(IEnumerable<string> payloads) : HttpMessageHandler
    {
        private readonly Queue<string> _queue = new(payloads);
        public string? LastRequestUrl { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            LastRequestUrl = request.RequestUri?.ToString();
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(_queue.Dequeue(), Encoding.UTF8, "application/json")
            });
        }
    }
}
