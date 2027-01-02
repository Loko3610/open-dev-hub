using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Data.Sqlite;

namespace OpenDevHub.Agents;

/// <summary>
/// SQLite persistence for AgentProfiles, AgentSessions, and AgentMessages.
/// </summary>
public sealed partial class AgentStore
{
    public const string DefaultSessionTitle = "New session";

    private readonly string _dbPath;

    public AgentStore(string dbPath)
    {
        _dbPath = dbPath;
        EnsureSchema();
    }

    public async Task SaveProfileAsync(AgentProfile profile, CancellationToken cancellationToken = default)
    {
        await using var conn = await OpenAsync(cancellationToken);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            INSERT INTO AgentProfiles
                (Id, Handle, Name, DriverKind, ModelOrCommand, CredentialSecretId, EndpointUrl, CliPresetId, CliArgsTemplate, SystemPrompt, ApprovalPolicy, IsCoordinator, Enabled, DefaultReasoning)
            VALUES
                ($id, $handle, $name, $driver, $model, $cred, $endpoint, $preset, $args, $sys, $approval, $coord, $enabled, $reason)
            ON CONFLICT(Id) DO UPDATE SET
                Handle = excluded.Handle,
                Name = excluded.Name,
                DriverKind = excluded.DriverKind,
                ModelOrCommand = excluded.ModelOrCommand,
                CredentialSecretId = excluded.CredentialSecretId,
                EndpointUrl = excluded.EndpointUrl,
                CliPresetId = excluded.CliPresetId,
                CliArgsTemplate = excluded.CliArgsTemplate,
                SystemPrompt = excluded.SystemPrompt,
                ApprovalPolicy = excluded.ApprovalPolicy,
                IsCoordinator = excluded.IsCoordinator,
                Enabled = excluded.Enabled,
                DefaultReasoning = excluded.DefaultReasoning;
            """;
        cmd.Parameters.AddWithValue("$id", profile.Id);
        cmd.Parameters.AddWithValue("$handle", profile.Handle.TrimStart('@').ToLowerInvariant());
        cmd.Parameters.AddWithValue("$name", profile.Name);
        cmd.Parameters.AddWithValue("$driver", profile.DriverKind.ToString());
        cmd.Parameters.AddWithValue("$model", profile.ModelOrCommand);
        cmd.Parameters.AddWithValue("$cred", (object?)profile.CredentialSecretId ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$endpoint", (object?)profile.EndpointUrl ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$preset", (object?)profile.CliPresetId ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$args", (object?)profile.CliArgsTemplate ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$sys", (object?)profile.SystemPrompt ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$approval", profile.ApprovalPolicy.ToString());
        cmd.Parameters.AddWithValue("$coord", profile.IsCoordinator ? 1 : 0);
        cmd.Parameters.AddWithValue("$enabled", profile.Enabled ? 1 : 0);
        cmd.Parameters.AddWithValue("$reason", (object?)profile.DefaultReasoning ?? DBNull.Value);
        await cmd.ExecuteNonQueryAsync(cancellationToken);
    }

    public async Task<IReadOnlyList<AgentProfile>> ListProfilesAsync(CancellationToken cancellationToken = default)
    {
        await using var conn = await OpenAsync(cancellationToken);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT Id, Handle, Name, DriverKind, ModelOrCommand, CredentialSecretId, EndpointUrl, CliPresetId, CliArgsTemplate, SystemPrompt, ApprovalPolicy, IsCoordinator, Enabled, DefaultReasoning FROM AgentProfiles ORDER BY Name;";

        var list = new List<AgentProfile>();
        await using var r = await cmd.ExecuteReaderAsync(cancellationToken);
        while (await r.ReadAsync(cancellationToken))
        {
            list.Add(new AgentProfile(
                Id: r.GetString(0),
                Handle: r.GetString(1),
                Name: r.GetString(2),
                DriverKind: Enum.Parse<AgentDriverKind>(r.GetString(3)),
                ModelOrCommand: r.GetString(4),
                CredentialSecretId: r.IsDBNull(5) ? null : r.GetString(5),
                EndpointUrl: r.IsDBNull(6) ? null : r.GetString(6),
                CliPresetId: r.IsDBNull(7) ? null : r.GetString(7),
                CliArgsTemplate: r.IsDBNull(8) ? null : r.GetString(8),
                SystemPrompt: r.IsDBNull(9) ? null : r.GetString(9),
                ApprovalPolicy: Enum.Parse<ToolApprovalPolicy>(r.GetString(10)),
                IsCoordinator: r.GetInt32(11) == 1,
                Enabled: r.GetInt32(12) == 1,
                DefaultReasoning: r.IsDBNull(13) ? null : r.GetString(13)));
        }
        return list;
    }

    public async Task<bool> DeleteProfileAsync(string id, CancellationToken cancellationToken = default)
    {
        await using var conn = await OpenAsync(cancellationToken);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = "DELETE FROM AgentProfiles WHERE Id = $id;";
        cmd.Parameters.AddWithValue("$id", id);
        return await cmd.ExecuteNonQueryAsync(cancellationToken) > 0;
    }

    public async Task<AgentSession> CreateSessionAsync(
        string workspaceId,
        string title,
        IEnumerable<string> participantHandles,
        CancellationToken cancellationToken = default)
    {
        var now = DateTimeOffset.UtcNow;
        var session = new AgentSession(
            Id: Guid.NewGuid().ToString("N"),
            WorkspaceId: workspaceId,
            Title: title,
            ParticipantHandles: participantHandles.Select(h => h.TrimStart('@').ToLowerInvariant()).Distinct().ToList(),
            ExternalSessionId: null,
            CreatedAt: now,
            UpdatedAt: now);

        await using var conn = await OpenAsync(cancellationToken);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            INSERT INTO AgentSessions (Id, WorkspaceId, Title, ParticipantsJson, ExternalSessionId, CreatedAt, UpdatedAt)
            VALUES ($id, $ws, $title, $parts, NULL, $now, $now);
            """;
        cmd.Parameters.AddWithValue("$id", session.Id);
        cmd.Parameters.AddWithValue("$ws", session.WorkspaceId);
        cmd.Parameters.AddWithValue("$title", session.Title);
        cmd.Parameters.AddWithValue("$parts", JsonSerializer.Serialize(session.ParticipantHandles));
        cmd.Parameters.AddWithValue("$now", now.ToString("O"));
        await cmd.ExecuteNonQueryAsync(cancellationToken);
        return session;
    }

    public async Task<AgentSession?> GetSessionAsync(string sessionId, CancellationToken cancellationToken = default)
    {
        await using var conn = await OpenAsync(cancellationToken);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT Id, WorkspaceId, Title, ParticipantsJson, ExternalSessionId, CreatedAt, UpdatedAt FROM AgentSessions WHERE Id = $id;";
        cmd.Parameters.AddWithValue("$id", sessionId);
        await using var r = await cmd.ExecuteReaderAsync(cancellationToken);
        if (!await r.ReadAsync(cancellationToken)) return null;

        var parts = JsonSerializer.Deserialize<List<string>>(r.GetString(3)) ?? [];
        return new AgentSession(
            r.GetString(0),
            r.GetString(1),
            r.GetString(2),
            parts,
            r.IsDBNull(4) ? null : r.GetString(4),
            DateTimeOffset.Parse(r.GetString(5)),
            DateTimeOffset.Parse(r.GetString(6)));
    }

    public async Task<IReadOnlyList<AgentSession>> ListSessionsAsync(
        string? workspaceId = null,
        CancellationToken cancellationToken = default)
    {
        await using var conn = await OpenAsync(cancellationToken);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = workspaceId is null
            ? "SELECT Id, WorkspaceId, Title, ParticipantsJson, ExternalSessionId, CreatedAt, UpdatedAt FROM AgentSessions ORDER BY UpdatedAt DESC;"
            : "SELECT Id, WorkspaceId, Title, ParticipantsJson, ExternalSessionId, CreatedAt, UpdatedAt FROM AgentSessions WHERE WorkspaceId = $ws ORDER BY UpdatedAt DESC;";

        if (workspaceId is not null)
            cmd.Parameters.AddWithValue("$ws", workspaceId);

        var list = new List<AgentSession>();
        await using var r = await cmd.ExecuteReaderAsync(cancellationToken);
        while (await r.ReadAsync(cancellationToken))
        {
            var parts = JsonSerializer.Deserialize<List<string>>(r.GetString(3)) ?? [];
            list.Add(new AgentSession(
                r.GetString(0),
                r.GetString(1),
                r.GetString(2),
                parts,
                r.IsDBNull(4) ? null : r.GetString(4),
                DateTimeOffset.Parse(r.GetString(5)),
                DateTimeOffset.Parse(r.GetString(6))));
        }
        return list;
    }

    public async Task<bool> DeleteSessionAsync(string sessionId, CancellationToken cancellationToken = default)
    {
        await using var conn = await OpenAsync(cancellationToken);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            PRAGMA foreign_keys = ON;
            DELETE FROM AgentMessages WHERE SessionId = $id;
            DELETE FROM AgentSessions WHERE Id = $id;
            SELECT changes();
            """;
        cmd.Parameters.AddWithValue("$id", sessionId);
        var deleted = Convert.ToInt32(await cmd.ExecuteScalarAsync(cancellationToken));
        return deleted > 0;
    }

    public async Task<bool> UpdateSessionTitleAsync(
        string sessionId,
        string title,
        CancellationToken cancellationToken = default)
    {
        var normalized = DeriveSessionTitle(title);
        await using var conn = await OpenAsync(cancellationToken);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = "UPDATE AgentSessions SET Title = $title WHERE Id = $id;";
        cmd.Parameters.AddWithValue("$id", sessionId);
        cmd.Parameters.AddWithValue("$title", normalized);
        return await cmd.ExecuteNonQueryAsync(cancellationToken) > 0;
    }

    public async Task<string?> UpdateExternalSessionIdAsync(
        string sessionId,
        string agentHandle,
        string externalSessionId,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(agentHandle) || string.IsNullOrWhiteSpace(externalSessionId))
            return null;

        await using var conn = await OpenAsync(cancellationToken);
        string? existingRaw = null;
        await using (var getCmd = conn.CreateCommand())
        {
            getCmd.CommandText = "SELECT ExternalSessionId FROM AgentSessions WHERE Id = $id;";
            getCmd.Parameters.AddWithValue("$id", sessionId);
            var scalar = await getCmd.ExecuteScalarAsync(cancellationToken);
            if (scalar is null)
                return null;
            existingRaw = scalar is DBNull ? null : Convert.ToString(scalar);
        }

        var merged = AgentSession.MergeExternalSessionId(existingRaw, agentHandle, externalSessionId);

        await using var updateCmd = conn.CreateCommand();
        updateCmd.CommandText = "UPDATE AgentSessions SET ExternalSessionId = $ext WHERE Id = $id;";
        updateCmd.Parameters.AddWithValue("$id", sessionId);
        updateCmd.Parameters.AddWithValue("$ext", merged);
        await updateCmd.ExecuteNonQueryAsync(cancellationToken);
        return merged;
    }

    public static bool IsDefaultSessionTitle(string? title)
    {
        if (string.IsNullOrWhiteSpace(title)) return true;
        var trimmed = title.Trim();
        if (trimmed.Equals(DefaultSessionTitle, StringComparison.OrdinalIgnoreCase) ||
            trimmed.Equals("(New session)", StringComparison.OrdinalIgnoreCase) ||
            trimmed.Equals("New conversation", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }
        return LegacyTimestampTitleRegex().IsMatch(trimmed);
    }

    public static string DeriveSessionTitle(string? messageText, int maxLength = 60)
    {
        if (string.IsNullOrWhiteSpace(messageText))
            return DefaultSessionTitle;

        var text = messageText;
        const string attachMarker = "[Attached images - inspect using read_file]:";
        var markerIdx = text.IndexOf(attachMarker, StringComparison.Ordinal);
        if (markerIdx >= 0)
            text = text[..markerIdx];

        // Collapse whitespace and newlines to a single clean line
        text = WhitespaceCollapseRegex().Replace(text, " ").Trim();

        // Strip leading markdown heading markers (e.g. "# ", "## ")
        text = text.TrimStart('#', ' ');

        // Strip a leading @agent mention when followed by actual task text
        var strippedMention = LeadingMentionStripRegex().Replace(text, "");
        if (!string.IsNullOrWhiteSpace(strippedMention))
            text = strippedMention.Trim();

        if (string.IsNullOrWhiteSpace(text))
            return markerIdx >= 0 ? "Image prompt" : DefaultSessionTitle;

        if (text.Length <= maxLength)
            return text;

        var cutoff = text.LastIndexOf(' ', Math.Min(maxLength - 1, text.Length - 1));
        if (cutoff < maxLength / 2)
            cutoff = maxLength - 1;

        return text[..cutoff].TrimEnd(' ', ',', ';', ':', '-', '.') + "…";
    }

    public async Task RecordUsageAsync(
        string providerKey,
        string model,
        long inputTokens,
        long outputTokens,
        decimal estimatedCostUsd = 0m,
        CancellationToken cancellationToken = default)
    {
        await using var conn = await OpenAsync(cancellationToken);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            INSERT INTO UsageLogs (Id, ProviderKey, Model, InputTokens, OutputTokens, EstimatedCostUsd, CreatedAt)
            VALUES ($id, $provider, $model, $inTok, $outTok, $cost, $now);
            """;
        cmd.Parameters.AddWithValue("$id", Guid.NewGuid().ToString("N"));
        cmd.Parameters.AddWithValue("$provider", providerKey.Trim().ToLowerInvariant());
        cmd.Parameters.AddWithValue("$model", model);
        cmd.Parameters.AddWithValue("$inTok", inputTokens);
        cmd.Parameters.AddWithValue("$outTok", outputTokens);
        cmd.Parameters.AddWithValue("$cost", (double)estimatedCostUsd);
        cmd.Parameters.AddWithValue("$now", DateTimeOffset.UtcNow.ToString("O"));
        await cmd.ExecuteNonQueryAsync(cancellationToken);
    }

    public async Task<IReadOnlyList<ProviderUsageSummary>> GetProviderUsageSummariesAsync(
        DateTimeOffset? since = null,
        CancellationToken cancellationToken = default)
    {
        await using var conn = await OpenAsync(cancellationToken);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = since is null
            ? """
              SELECT ProviderKey, SUM(InputTokens), SUM(OutputTokens), COUNT(*), SUM(EstimatedCostUsd), MAX(CreatedAt)
              FROM UsageLogs
              GROUP BY ProviderKey
              ORDER BY MAX(CreatedAt) DESC;
              """
            : """
              SELECT ProviderKey, SUM(InputTokens), SUM(OutputTokens), COUNT(*), SUM(EstimatedCostUsd), MAX(CreatedAt)
              FROM UsageLogs
              WHERE CreatedAt >= $since
              GROUP BY ProviderKey
              ORDER BY MAX(CreatedAt) DESC;
              """;

        if (since is not null)
            cmd.Parameters.AddWithValue("$since", since.Value.ToString("O"));

        var list = new List<ProviderUsageSummary>();
        await using var r = await cmd.ExecuteReaderAsync(cancellationToken);
        while (await r.ReadAsync(cancellationToken))
        {
            list.Add(new ProviderUsageSummary(
                ProviderKey: r.GetString(0),
                InputTokens: r.GetInt64(1),
                OutputTokens: r.GetInt64(2),
                RequestCount: r.GetInt32(3),
                EstimatedCostUsd: Convert.ToDecimal(r.GetDouble(4)),
                LastUsedAt: r.IsDBNull(5) ? null : DateTimeOffset.Parse(r.GetString(5))));
        }
        return list;
    }

    public async Task<AgentMessage> AppendMessageAsync(
        string sessionId,
        string senderRole,
        string senderHandle,
        string content,
        string? targetHandle = null,
        CancellationToken cancellationToken = default)
    {
        var now = DateTimeOffset.UtcNow;
        var msg = new AgentMessage(Guid.NewGuid().ToString("N"), sessionId, senderRole, senderHandle, content, targetHandle, now);

        await using var conn = await OpenAsync(cancellationToken);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            INSERT INTO AgentMessages (Id, SessionId, SenderRole, SenderHandle, Content, TargetHandle, CreatedAt)
            VALUES ($id, $sid, $role, $sender, $content, $target, $now);
            UPDATE AgentSessions SET UpdatedAt = $now WHERE Id = $sid;
            """;
        cmd.Parameters.AddWithValue("$id", msg.Id);
        cmd.Parameters.AddWithValue("$sid", msg.SessionId);
        cmd.Parameters.AddWithValue("$role", msg.SenderRole);
        cmd.Parameters.AddWithValue("$sender", msg.SenderHandle);
        cmd.Parameters.AddWithValue("$content", msg.Content);
        cmd.Parameters.AddWithValue("$target", (object?)msg.TargetHandle ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$now", now.ToString("O"));
        await cmd.ExecuteNonQueryAsync(cancellationToken);
        return msg;
    }

    public async Task<IReadOnlyList<AgentMessage>> GetMessagesAsync(string sessionId, CancellationToken cancellationToken = default)
    {
        await using var conn = await OpenAsync(cancellationToken);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT Id, SessionId, SenderRole, SenderHandle, Content, TargetHandle, CreatedAt FROM AgentMessages WHERE SessionId = $sid ORDER BY rowid ASC;";
        cmd.Parameters.AddWithValue("$sid", sessionId);

        var list = new List<AgentMessage>();
        await using var r = await cmd.ExecuteReaderAsync(cancellationToken);
        while (await r.ReadAsync(cancellationToken))
        {
            list.Add(new AgentMessage(
                r.GetString(0),
                r.GetString(1),
                r.GetString(2),
                r.GetString(3),
                r.GetString(4),
                r.IsDBNull(5) ? null : r.GetString(5),
                DateTimeOffset.Parse(r.GetString(6))));
        }
        return list;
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
            PRAGMA journal_mode = WAL;
            PRAGMA busy_timeout = 5000;
            PRAGMA foreign_keys = ON;
            CREATE TABLE IF NOT EXISTS AgentProfiles (
                Id TEXT PRIMARY KEY,
                Handle TEXT NOT NULL UNIQUE,
                Name TEXT NOT NULL,
                DriverKind TEXT NOT NULL,
                ModelOrCommand TEXT NOT NULL,
                CredentialSecretId TEXT NULL,
                EndpointUrl TEXT NULL,
                CliPresetId TEXT NULL,
                CliArgsTemplate TEXT NULL,
                SystemPrompt TEXT NULL,
                ApprovalPolicy TEXT NOT NULL,
                IsCoordinator INTEGER NOT NULL DEFAULT 0,
                Enabled INTEGER NOT NULL DEFAULT 1,
                DefaultReasoning TEXT NULL
            );

            CREATE TABLE IF NOT EXISTS AgentSessions (
                Id TEXT PRIMARY KEY,
                WorkspaceId TEXT NOT NULL,
                Title TEXT NOT NULL,
                ParticipantsJson TEXT NOT NULL,
                ExternalSessionId TEXT NULL,
                CreatedAt TEXT NOT NULL,
                UpdatedAt TEXT NOT NULL
            );

            CREATE TABLE IF NOT EXISTS AgentMessages (
                Id TEXT PRIMARY KEY,
                SessionId TEXT NOT NULL,
                SenderRole TEXT NOT NULL,
                SenderHandle TEXT NOT NULL,
                Content TEXT NOT NULL,
                TargetHandle TEXT NULL,
                CreatedAt TEXT NOT NULL,
                FOREIGN KEY (SessionId) REFERENCES AgentSessions(Id) ON DELETE CASCADE
            );

            CREATE TABLE IF NOT EXISTS UsageLogs (
                Id TEXT PRIMARY KEY,
                ProviderKey TEXT NOT NULL,
                Model TEXT NOT NULL,
                InputTokens INTEGER NOT NULL,
                OutputTokens INTEGER NOT NULL,
                EstimatedCostUsd REAL NOT NULL DEFAULT 0,
                CreatedAt TEXT NOT NULL
            );
            CREATE INDEX IF NOT EXISTS IX_UsageLogs_Provider_Created ON UsageLogs (ProviderKey, CreatedAt);
            """;
        cmd.ExecuteNonQuery();
        BackfillDefaultSessionTitles(conn);
    }

    private static void BackfillDefaultSessionTitles(SqliteConnection conn)
    {
        var candidates = new List<(string Id, string Title)>();
        using (var selectCmd = conn.CreateCommand())
        {
            selectCmd.CommandText = "SELECT Id, Title FROM AgentSessions;";
            using var reader = selectCmd.ExecuteReader();
            while (reader.Read())
            {
                var id = reader.GetString(0);
                var title = reader.GetString(1);
                if (IsDefaultSessionTitle(title))
                    candidates.Add((id, title));
            }
        }

        foreach (var (id, _) in candidates)
        {
            using var msgCmd = conn.CreateCommand();
            msgCmd.CommandText = "SELECT Content FROM AgentMessages WHERE SessionId = $sid AND SenderRole = 'user' ORDER BY rowid ASC LIMIT 1;";
            msgCmd.Parameters.AddWithValue("$sid", id);
            var firstUserMsg = msgCmd.ExecuteScalar() as string;
            if (string.IsNullOrWhiteSpace(firstUserMsg)) continue;

            var derived = DeriveSessionTitle(firstUserMsg);
            using var updateCmd = conn.CreateCommand();
            updateCmd.CommandText = "UPDATE AgentSessions SET Title = $title WHERE Id = $id;";
            updateCmd.Parameters.AddWithValue("$title", derived);
            updateCmd.Parameters.AddWithValue("$id", id);
            updateCmd.ExecuteNonQuery();
        }
    }

    [GeneratedRegex(@"^Session [A-Z][a-z]{2} \d{1,2} \d{2}:\d{2}$")]
    private static partial Regex LegacyTimestampTitleRegex();

    [GeneratedRegex(@"\s+")]
    private static partial Regex WhitespaceCollapseRegex();

    [GeneratedRegex(@"^@[A-Za-z0-9_-]+\s+")]
    private static partial Regex LeadingMentionStripRegex();

    private async Task<SqliteConnection> OpenAsync(CancellationToken cancellationToken)
    {
        var conn = new SqliteConnection($"Data Source={_dbPath};Default Timeout=5");
        await conn.OpenAsync(cancellationToken);
        return conn;
    }
}
