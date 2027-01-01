using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;

namespace OpenDevHub.Git;

public sealed class GitHubProviderClient(HttpClient http) : IGitProviderClient
{
    public GitProviderKind Kind => GitProviderKind.GitHub;

    public async Task<GitProviderUser> GetCurrentUserAsync(
        string accessToken,
        string? baseUrl = null,
        CancellationToken cancellationToken = default)
    {
        var api = ResolveApiBase(baseUrl);
        using var doc = await SendJsonAsync(HttpMethod.Get, $"{api}/user", accessToken, cancellationToken: cancellationToken);
        var root = doc.RootElement;
        return new GitProviderUser(
            Username: root.GetProperty("login").GetString() ?? "",
            DisplayName: TryStr(root, "name"),
            AvatarUrl: TryStr(root, "avatar_url"));
    }

    public async Task<IReadOnlyList<RemoteRepository>> ListRepositoriesAsync(
        string accessToken,
        string? searchQuery = null,
        string? baseUrl = null,
        CancellationToken cancellationToken = default)
    {
        var api = ResolveApiBase(baseUrl);
        using var doc = await SendJsonAsync(
            HttpMethod.Get,
            $"{api}/user/repos?per_page=100&sort=updated&affiliation=owner,collaborator,organization_member",
            accessToken,
            cancellationToken: cancellationToken);

        var repos = new List<RemoteRepository>();
        foreach (var el in doc.RootElement.EnumerateArray())
        {
            var fullName = el.GetProperty("full_name").GetString() ?? "";
            var name = el.GetProperty("name").GetString() ?? "";
            var owner = el.GetProperty("owner").GetProperty("login").GetString() ?? "";
            var desc = TryStr(el, "description");

            if (!string.IsNullOrWhiteSpace(searchQuery) &&
                !fullName.Contains(searchQuery, StringComparison.OrdinalIgnoreCase) &&
                !(desc?.Contains(searchQuery, StringComparison.OrdinalIgnoreCase) ?? false))
            {
                continue;
            }

            repos.Add(new RemoteRepository(
                Id: el.GetProperty("id").GetRawText(),
                Provider: GitProviderKind.GitHub,
                Owner: owner,
                Name: name,
                FullName: fullName,
                CloneUrl: el.GetProperty("clone_url").GetString() ?? "",
                DefaultBranch: TryStr(el, "default_branch") ?? "main",
                IsPrivate: el.TryGetProperty("private", out var priv) && priv.GetBoolean(),
                Description: desc,
                UpdatedAt: TryDate(el, "updated_at")));
        }

        return repos;
    }

    public async Task<IReadOnlyList<PullRequestSummary>> ListPullRequestsAsync(
        string accessToken,
        string owner,
        string repoName,
        string state = "open",
        string? baseUrl = null,
        CancellationToken cancellationToken = default)
    {
        var api = ResolveApiBase(baseUrl);
        var url = $"{api}/repos/{Uri.EscapeDataString(owner)}/{Uri.EscapeDataString(repoName)}/pulls?state={Uri.EscapeDataString(state)}&per_page=50";
        using var doc = await SendJsonAsync(HttpMethod.Get, url, accessToken, cancellationToken: cancellationToken);

        return doc.RootElement.EnumerateArray().Select(ParsePr).ToList();
    }

    public async Task<PullRequestSummary> CreatePullRequestAsync(
        string accessToken,
        CreatePullRequestRequest request,
        string? baseUrl = null,
        CancellationToken cancellationToken = default)
    {
        var api = ResolveApiBase(baseUrl);
        var url = $"{api}/repos/{Uri.EscapeDataString(request.Owner)}/{Uri.EscapeDataString(request.RepoName)}/pulls";
        var payload = new
        {
            title = request.Title,
            head = request.SourceBranch,
            @base = request.TargetBranch,
            body = request.Body ?? "",
            draft = request.Draft
        };

        using var doc = await SendJsonAsync(HttpMethod.Post, url, accessToken, payload, cancellationToken);
        return ParsePr(doc.RootElement);
    }

    private async Task<JsonDocument> SendJsonAsync(
        HttpMethod method,
        string url,
        string accessToken,
        object? jsonBody = null,
        CancellationToken cancellationToken = default)
    {
        using var req = new HttpRequestMessage(method, url);
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
        req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/vnd.github+json"));
        req.Headers.Add("X-GitHub-Api-Version", "2022-11-28");
        req.Headers.UserAgent.ParseAdd("OpenDevHub/1.0");
        if (jsonBody is not null)
            req.Content = JsonContent.Create(jsonBody);

        using var resp = await http.SendAsync(req, cancellationToken);
        resp.EnsureSuccessStatusCode();
        await using var stream = await resp.Content.ReadAsStreamAsync(cancellationToken);
        return await JsonDocument.ParseAsync(stream, cancellationToken: cancellationToken);
    }

    private static PullRequestSummary ParsePr(JsonElement el) => new(
        Number: el.GetProperty("number").GetInt32(),
        Title: el.GetProperty("title").GetString() ?? "",
        State: el.GetProperty("state").GetString() ?? "open",
        SourceBranch: el.GetProperty("head").GetProperty("ref").GetString() ?? "",
        TargetBranch: el.GetProperty("base").GetProperty("ref").GetString() ?? "",
        Author: el.GetProperty("user").GetProperty("login").GetString() ?? "",
        WebUrl: el.GetProperty("html_url").GetString() ?? "",
        IsDraft: el.TryGetProperty("draft", out var d) && d.GetBoolean(),
        CreatedAt: TryDate(el, "created_at") ?? DateTimeOffset.UtcNow);

    private static string ResolveApiBase(string? baseUrl) =>
        string.IsNullOrWhiteSpace(baseUrl) ? "https://api.github.com" : $"{baseUrl.TrimEnd('/')}/api/v3";

    private static string? TryStr(JsonElement el, string prop) =>
        el.TryGetProperty(prop, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    private static DateTimeOffset? TryDate(JsonElement el, string prop) =>
        TryStr(el, prop) is { } s && DateTimeOffset.TryParse(s, out var dt) ? dt : null;
}
