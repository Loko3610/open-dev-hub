using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;

namespace OpenDevHub.Git;

public sealed class GitLabProviderClient(HttpClient http) : IGitProviderClient
{
    public GitProviderKind Kind => GitProviderKind.GitLab;

    public async Task<GitProviderUser> GetCurrentUserAsync(
        string accessToken,
        string? baseUrl = null,
        CancellationToken cancellationToken = default)
    {
        var api = ResolveApiBase(baseUrl);
        using var doc = await SendJsonAsync(HttpMethod.Get, $"{api}/user", accessToken, cancellationToken: cancellationToken);
        var root = doc.RootElement;
        return new GitProviderUser(
            Username: root.GetProperty("username").GetString() ?? "",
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
        var query = string.IsNullOrWhiteSpace(searchQuery) ? "" : $"&search={Uri.EscapeDataString(searchQuery)}";
        var url = $"{api}/projects?membership=true&simple=true&per_page=100&order_by=last_activity_at{query}";
        using var doc = await SendJsonAsync(HttpMethod.Get, url, accessToken, cancellationToken: cancellationToken);

        var repos = new List<RemoteRepository>();
        foreach (var el in doc.RootElement.EnumerateArray())
        {
            var fullPath = el.GetProperty("path_with_namespace").GetString() ?? "";
            var parts = fullPath.Split('/', 2);
            var owner = parts.Length > 1 ? parts[0] : "gitlab";
            var name = el.TryGetProperty("path", out var p) ? p.GetString() ?? fullPath : fullPath;

            repos.Add(new RemoteRepository(
                Id: el.GetProperty("id").GetRawText(),
                Provider: GitProviderKind.GitLab,
                Owner: owner,
                Name: name,
                FullName: fullPath,
                CloneUrl: el.GetProperty("http_url_to_repo").GetString() ?? "",
                DefaultBranch: TryStr(el, "default_branch") ?? "main",
                IsPrivate: !string.Equals(TryStr(el, "visibility"), "public", StringComparison.OrdinalIgnoreCase),
                Description: TryStr(el, "description"),
                UpdatedAt: TryDate(el, "last_activity_at")));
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
        var projectPath = Uri.EscapeDataString($"{owner}/{repoName}");
        var glState = state.Equals("open", StringComparison.OrdinalIgnoreCase) ? "opened" : state;
        var url = $"{api}/projects/{projectPath}/merge_requests?state={Uri.EscapeDataString(glState)}&per_page=50";
        using var doc = await SendJsonAsync(HttpMethod.Get, url, accessToken, cancellationToken: cancellationToken);

        return doc.RootElement.EnumerateArray().Select(ParseMr).ToList();
    }

    public async Task<PullRequestSummary> CreatePullRequestAsync(
        string accessToken,
        CreatePullRequestRequest request,
        string? baseUrl = null,
        CancellationToken cancellationToken = default)
    {
        var api = ResolveApiBase(baseUrl);
        var projectPath = Uri.EscapeDataString($"{request.Owner}/{request.RepoName}");
        var url = $"{api}/projects/{projectPath}/merge_requests";
        var title = request.Draft && !request.Title.StartsWith("Draft:", StringComparison.OrdinalIgnoreCase)
            ? $"Draft: {request.Title}"
            : request.Title;

        var payload = new
        {
            title,
            source_branch = request.SourceBranch,
            target_branch = request.TargetBranch,
            description = request.Body ?? ""
        };

        using var doc = await SendJsonAsync(HttpMethod.Post, url, accessToken, payload, cancellationToken);
        return ParseMr(doc.RootElement);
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
        req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        req.Headers.UserAgent.ParseAdd("OpenDevHub/1.0");
        if (jsonBody is not null)
            req.Content = JsonContent.Create(jsonBody);

        using var resp = await http.SendAsync(req, cancellationToken);
        resp.EnsureSuccessStatusCode();
        await using var stream = await resp.Content.ReadAsStreamAsync(cancellationToken);
        return await JsonDocument.ParseAsync(stream, cancellationToken: cancellationToken);
    }

    private static PullRequestSummary ParseMr(JsonElement el) => new(
        Number: el.GetProperty("iid").GetInt32(),
        Title: el.GetProperty("title").GetString() ?? "",
        State: el.GetProperty("state").GetString() ?? "opened",
        SourceBranch: el.GetProperty("source_branch").GetString() ?? "",
        TargetBranch: el.GetProperty("target_branch").GetString() ?? "",
        Author: el.GetProperty("author").GetProperty("username").GetString() ?? "",
        WebUrl: el.GetProperty("web_url").GetString() ?? "",
        IsDraft: el.TryGetProperty("draft", out var d) && d.GetBoolean(),
        CreatedAt: TryDate(el, "created_at") ?? DateTimeOffset.UtcNow);

    private static string ResolveApiBase(string? baseUrl) =>
        string.IsNullOrWhiteSpace(baseUrl) ? "https://gitlab.com/api/v4" : $"{baseUrl.TrimEnd('/')}/api/v4";

    private static string? TryStr(JsonElement el, string prop) =>
        el.TryGetProperty(prop, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    private static DateTimeOffset? TryDate(JsonElement el, string prop) =>
        TryStr(el, prop) is { } s && DateTimeOffset.TryParse(s, out var dt) ? dt : null;
}
