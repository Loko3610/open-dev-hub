using System.Text.RegularExpressions;
using Microsoft.Data.Sqlite;

namespace OpenDevHub.Git;

/// <summary>
/// Manages cloned repositories under ~/workspaces/&lt;owner&gt;/&lt;repo&gt; and companion repo links in SQLite.
/// </summary>
public sealed partial class WorkspaceRegistry
{
    private readonly string _dbPath;
    private readonly string _workspacesRoot;

    public WorkspaceRegistry(string dbPath, string workspacesRoot)
    {
        _dbPath = dbPath;
        _workspacesRoot = Path.GetFullPath(workspacesRoot);
        Directory.CreateDirectory(_workspacesRoot);
        EnsureSchema();
    }

    public string WorkspacesRoot => _workspacesRoot;

    public string ResolveRepoPath(string owner, string repoName)
    {
        if (!IsValidSegment(owner))
            throw new ArgumentException($"Invalid owner segment '{owner}'.", nameof(owner));
        if (!IsValidSegment(repoName))
            throw new ArgumentException($"Invalid repository name '{repoName}'.", nameof(repoName));

        var full = Path.GetFullPath(Path.Combine(_workspacesRoot, owner, repoName));
        if (!full.StartsWith(_workspacesRoot + Path.DirectorySeparatorChar, StringComparison.Ordinal))
            throw new InvalidOperationException("Resolved workspace path escapes the workspaces root.");

        return full;
    }

    private static bool IsValidSegment(string segment) =>
        !string.IsNullOrWhiteSpace(segment) &&
        segment is not "." and not ".." &&
        SafeSegmentRegex().IsMatch(segment);

    public async Task<WorkspaceRecord> RegisterAsync(
        string owner,
        string repoName,
        string localPath,
        GitProviderKind provider,
        string? remoteUrl = null,
        string? providerBaseUrl = null,
        CancellationToken cancellationToken = default)
    {
        var fullPath = Path.GetFullPath(localPath);
        var now = DateTimeOffset.UtcNow;
        var id = $"{owner}/{repoName}".ToLowerInvariant();

        await using var conn = await OpenAsync(cancellationToken);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            INSERT INTO Workspaces (Id, Owner, Name, LocalPath, Provider, RemoteUrl, ProviderBaseUrl, CreatedAt, LastOpenedAt)
            VALUES ($id, $owner, $name, $path, $provider, $remote, $baseUrl, $now, $now)
            ON CONFLICT(Id) DO UPDATE SET
                LocalPath = excluded.LocalPath,
                Provider = excluded.Provider,
                RemoteUrl = COALESCE(excluded.RemoteUrl, Workspaces.RemoteUrl),
                ProviderBaseUrl = COALESCE(excluded.ProviderBaseUrl, Workspaces.ProviderBaseUrl),
                LastOpenedAt = excluded.LastOpenedAt;
            """;
        cmd.Parameters.AddWithValue("$id", id);
        cmd.Parameters.AddWithValue("$owner", owner);
        cmd.Parameters.AddWithValue("$name", repoName);
        cmd.Parameters.AddWithValue("$path", fullPath);
        cmd.Parameters.AddWithValue("$provider", provider.ToString());
        cmd.Parameters.AddWithValue("$remote", (object?)remoteUrl ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$baseUrl", (object?)providerBaseUrl ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$now", now.ToString("O"));
        await cmd.ExecuteNonQueryAsync(cancellationToken);

        return (await GetByIdAsync(id, cancellationToken))!;
    }

    public async Task<IReadOnlyList<WorkspaceRecord>> ListAsync(CancellationToken cancellationToken = default)
    {
        await using var conn = await OpenAsync(cancellationToken);
        var companions = await LoadAllCompanionLinksAsync(conn, cancellationToken);

        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT Id, Owner, Name, LocalPath, Provider, RemoteUrl, ProviderBaseUrl, CreatedAt, LastOpenedAt
            FROM Workspaces
            ORDER BY LastOpenedAt DESC;
            """;

        var list = new List<WorkspaceRecord>();
        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
            list.Add(ReadWorkspace(reader, companions));

        return list;
    }

    public async Task<WorkspaceRecord?> GetByIdAsync(string id, CancellationToken cancellationToken = default)
    {
        await using var conn = await OpenAsync(cancellationToken);
        var companions = await LoadAllCompanionLinksAsync(conn, cancellationToken);

        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT Id, Owner, Name, LocalPath, Provider, RemoteUrl, ProviderBaseUrl, CreatedAt, LastOpenedAt
            FROM Workspaces WHERE Id = $id;
            """;
        cmd.Parameters.AddWithValue("$id", id.ToLowerInvariant());

        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
        return await reader.ReadAsync(cancellationToken) ? ReadWorkspace(reader, companions) : null;
    }

    public async Task LinkCompanionAsync(string workspaceId, string companionWorkspaceId, CancellationToken cancellationToken = default)
    {
        var primary = workspaceId.ToLowerInvariant();
        var companion = companionWorkspaceId.ToLowerInvariant();
        if (primary == companion)
            throw new ArgumentException("A workspace cannot link to itself as a companion.");

        await using var conn = await OpenAsync(cancellationToken);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            INSERT OR IGNORE INTO WorkspaceCompanions (WorkspaceId, CompanionWorkspaceId)
            VALUES ($primary, $companion);
            """;
        cmd.Parameters.AddWithValue("$primary", primary);
        cmd.Parameters.AddWithValue("$companion", companion);
        await cmd.ExecuteNonQueryAsync(cancellationToken);
    }

    public async Task UnlinkCompanionAsync(string workspaceId, string companionWorkspaceId, CancellationToken cancellationToken = default)
    {
        await using var conn = await OpenAsync(cancellationToken);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = "DELETE FROM WorkspaceCompanions WHERE WorkspaceId = $primary AND CompanionWorkspaceId = $companion;";
        cmd.Parameters.AddWithValue("$primary", workspaceId.ToLowerInvariant());
        cmd.Parameters.AddWithValue("$companion", companionWorkspaceId.ToLowerInvariant());
        await cmd.ExecuteNonQueryAsync(cancellationToken);
    }

    /// <summary>
    /// Scans ~/workspaces/&lt;owner&gt;/&lt;repo&gt; for any manually cloned git repositories and registers them.
    /// </summary>
    public async Task<int> DiscoverLocalReposAsync(GitOperationsService gitOps, CancellationToken cancellationToken = default)
    {
        var discovered = 0;
        if (!Directory.Exists(_workspacesRoot))
            return 0;

        foreach (var ownerDir in Directory.EnumerateDirectories(_workspacesRoot))
        {
            var owner = Path.GetFileName(ownerDir);
            if (!SafeSegmentRegex().IsMatch(owner)) continue;

            foreach (var repoDir in Directory.EnumerateDirectories(ownerDir))
            {
                if (!Directory.Exists(Path.Combine(repoDir, ".git"))) continue;
                var repoName = Path.GetFileName(repoDir);
                if (!SafeSegmentRegex().IsMatch(repoName)) continue;

                var remoteUrl = await gitOps.TryGetOriginUrlAsync(repoDir, cancellationToken);
                var provider = DetectProviderFromUrl(remoteUrl);
                await RegisterAsync(owner, repoName, repoDir, provider, remoteUrl, cancellationToken: cancellationToken);
                discovered++;
            }
        }

        return discovered;
    }

    private static GitProviderKind DetectProviderFromUrl(string? url)
    {
        if (string.IsNullOrWhiteSpace(url)) return GitProviderKind.Generic;
        if (url.Contains("github.com", StringComparison.OrdinalIgnoreCase)) return GitProviderKind.GitHub;
        if (url.Contains("gitlab", StringComparison.OrdinalIgnoreCase)) return GitProviderKind.GitLab;
        return GitProviderKind.Generic;
    }

    private static WorkspaceRecord ReadWorkspace(SqliteDataReader reader, Dictionary<string, List<string>> companions)
    {
        var id = reader.GetString(0);
        return new WorkspaceRecord(
            Id: id,
            Owner: reader.GetString(1),
            Name: reader.GetString(2),
            LocalPath: reader.GetString(3),
            Provider: Enum.Parse<GitProviderKind>(reader.GetString(4)),
            RemoteUrl: reader.IsDBNull(5) ? null : reader.GetString(5),
            ProviderBaseUrl: reader.IsDBNull(6) ? null : reader.GetString(6),
            CompanionWorkspaceIds: companions.TryGetValue(id, out var list) ? list : [],
            CreatedAt: DateTimeOffset.Parse(reader.GetString(7)),
            LastOpenedAt: DateTimeOffset.Parse(reader.GetString(8)));
    }

    private static async Task<Dictionary<string, List<string>>> LoadAllCompanionLinksAsync(
        SqliteConnection conn,
        CancellationToken cancellationToken)
    {
        var map = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT WorkspaceId, CompanionWorkspaceId FROM WorkspaceCompanions;";
        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            var primary = reader.GetString(0);
            var companion = reader.GetString(1);
            if (!map.TryGetValue(primary, out var list))
                map[primary] = list = [];
            list.Add(companion);
        }
        return map;
    }

    private void EnsureSchema()
    {
        var dir = Path.GetDirectoryName(_dbPath);
        if (!string.IsNullOrEmpty(dir))
            Directory.CreateDirectory(dir);

        using var conn = new SqliteConnection($"Data Source={_dbPath}");
        conn.Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            PRAGMA foreign_keys = ON;
            CREATE TABLE IF NOT EXISTS Workspaces (
                Id TEXT PRIMARY KEY,
                Owner TEXT NOT NULL,
                Name TEXT NOT NULL,
                LocalPath TEXT NOT NULL,
                Provider TEXT NOT NULL,
                RemoteUrl TEXT NULL,
                ProviderBaseUrl TEXT NULL,
                CreatedAt TEXT NOT NULL,
                LastOpenedAt TEXT NOT NULL
            );

            CREATE TABLE IF NOT EXISTS WorkspaceCompanions (
                WorkspaceId TEXT NOT NULL,
                CompanionWorkspaceId TEXT NOT NULL,
                PRIMARY KEY (WorkspaceId, CompanionWorkspaceId),
                FOREIGN KEY (WorkspaceId) REFERENCES Workspaces(Id) ON DELETE CASCADE,
                FOREIGN KEY (CompanionWorkspaceId) REFERENCES Workspaces(Id) ON DELETE CASCADE
            );
            """;
        cmd.ExecuteNonQuery();
    }

    private async Task<SqliteConnection> OpenAsync(CancellationToken cancellationToken)
    {
        var conn = new SqliteConnection($"Data Source={_dbPath}");
        await conn.OpenAsync(cancellationToken);
        return conn;
    }

    [GeneratedRegex(@"^[A-Za-z0-9._-]+$")]
    private static partial Regex SafeSegmentRegex();
}
