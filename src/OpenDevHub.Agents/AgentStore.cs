using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace OpenDevHub.Agents;

/// <summary>
/// SQLite persistence for AgentProfiles, AgentSessions, and AgentMessages.
/// </summary>
public sealed class AgentStore
{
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
                (Id, Handle, Name, DriverKind, ModelOrCommand, CredentialSecretId, EndpointUrl, CliPresetId, CliArgsTemplate, SystemPrompt, ApprovalPolicy, IsCoordinator, Enabled)
            VALUES
                ($id, $handle, $name, $driver, $model, $cred, $endpoint, $preset, $args, $sys, $approval, $coord, $enabled)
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
                Enabled = excluded.Enabled;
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
        await cmd.ExecuteNonQueryAsync(cancellationToken);
    }

    public async Task<IReadOnlyList<AgentProfile>> ListProfilesAsync(CancellationToken cancellationToken = default)
    {
        await using var conn = await OpenAsync(cancellationToken);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT Id, Handle, Name, DriverKind, ModelOrCommand, CredentialSecretId, EndpointUrl, CliPresetId, CliArgsTemplate, SystemPrompt, ApprovalPolicy, IsCoordinator, Enabled FROM AgentProfiles ORDER BY Name;";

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
                Enabled: r.GetInt32(12) == 1));
        }
        return list;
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
                Enabled INTEGER NOT NULL DEFAULT 1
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
            """;
        cmd.ExecuteNonQuery();
    }

    private async Task<SqliteConnection> OpenAsync(CancellationToken cancellationToken)
    {
        var conn = new SqliteConnection($"Data Source={_dbPath}");
        await conn.OpenAsync(cancellationToken);
        return conn;
    }
}
