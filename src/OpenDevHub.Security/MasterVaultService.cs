using System.Security.Cryptography;
using System.Text;
using Microsoft.AspNetCore.Identity;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Options;

namespace OpenDevHub.Security;

/// <summary>
/// Single-user master password authentication and in-memory unlocked AES-256-GCM secrets vault.
/// The Data Encryption Key (DEK) exists only in RAM while unlocked and is wiped on Lock() or VM reboot.
/// </summary>
public sealed class MasterVaultService : ISecretStore, IDisposable
{
    private const string SingleUserMarker = "hub-owner";
    private static readonly byte[] DekWrapAad = "opendevhub:dek:v1"u8.ToArray();

    private readonly string _dbPath;
    private readonly int _pbkdf2Iterations;
    private readonly PasswordHasher<string> _passwordHasher = new();
    private readonly Lock _keyLock = new();
    private byte[]? _dek;

    public MasterVaultService(IOptions<SecurityOptions> options)
        : this(options.Value.VaultPath, VaultCrypto.DefaultPbkdf2Iterations)
    {
    }

    public MasterVaultService(string dbPath, int pbkdf2Iterations = VaultCrypto.DefaultPbkdf2Iterations)
    {
        _dbPath = dbPath;
        _pbkdf2Iterations = pbkdf2Iterations;
        EnsureDatabase();
    }

    public bool IsUnlocked
    {
        get
        {
            lock (_keyLock)
                return _dek is not null;
        }
    }

    public async Task<bool> IsInitializedAsync(CancellationToken cancellationToken = default)
    {
        await using var conn = await OpenConnectionAsync(cancellationToken);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT COUNT(*) FROM VaultConfig WHERE Id = 1;";
        var count = Convert.ToInt64(await cmd.ExecuteScalarAsync(cancellationToken));
        return count > 0;
    }

    public async Task InitializeAsync(string masterPassword, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(masterPassword);

        if (await IsInitializedAsync(cancellationToken))
            throw new InvalidOperationException("Vault is already initialized.");

        var salt = VaultCrypto.GenerateRandomBytes(VaultCrypto.SaltBytes);
        var dek = VaultCrypto.GenerateRandomBytes(VaultCrypto.KeyBytes);
        var kek = VaultCrypto.DeriveKey(masterPassword, salt, _pbkdf2Iterations);

        try
        {
            var wrappedDek = VaultCrypto.Encrypt(kek, dek, DekWrapAad);
            var passwordHash = _passwordHasher.HashPassword(SingleUserMarker, masterPassword);
            var now = DateTimeOffset.UtcNow.ToString("O");

            await using var conn = await OpenConnectionAsync(cancellationToken);
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                INSERT INTO VaultConfig (Id, PasswordHash, KdfSalt, KdfIterations, WrappedDek, UpdatedAt)
                VALUES (1, $hash, $salt, $iters, $dek, $now);
                """;
            cmd.Parameters.AddWithValue("$hash", passwordHash);
            cmd.Parameters.AddWithValue("$salt", salt);
            cmd.Parameters.AddWithValue("$iters", _pbkdf2Iterations);
            cmd.Parameters.AddWithValue("$dek", wrappedDek);
            cmd.Parameters.AddWithValue("$now", now);
            await cmd.ExecuteNonQueryAsync(cancellationToken);

            SetUnlockedDek(dek);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(kek);
        }
    }

    public async Task<bool> UnlockWithPasswordAsync(string masterPassword, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrEmpty(masterPassword))
            return false;

        var config = await ReadConfigAsync(cancellationToken);
        if (config is null)
            return false;

        var verification = _passwordHasher.VerifyHashedPassword(SingleUserMarker, config.PasswordHash, masterPassword);
        if (verification == PasswordVerificationResult.Failed)
            return false;

        var kek = VaultCrypto.DeriveKey(masterPassword, config.KdfSalt, config.KdfIterations);
        try
        {
            var dek = VaultCrypto.Decrypt(kek, config.WrappedDek, DekWrapAad);
            SetUnlockedDek(dek);
            return true;
        }
        catch (CryptographicException)
        {
            return false;
        }
        finally
        {
            CryptographicOperations.ZeroMemory(kek);
        }
    }

    public async Task<bool> ChangePasswordAsync(
        string currentPassword,
        string newPassword,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(newPassword);

        if (!await UnlockWithPasswordAsync(currentPassword, cancellationToken))
            return false;

        var dek = CopyDekOrThrow();
        var newSalt = VaultCrypto.GenerateRandomBytes(VaultCrypto.SaltBytes);
        var newKek = VaultCrypto.DeriveKey(newPassword, newSalt, _pbkdf2Iterations);

        try
        {
            var rewrappedDek = VaultCrypto.Encrypt(newKek, dek, DekWrapAad);
            var newHash = _passwordHasher.HashPassword(SingleUserMarker, newPassword);
            var now = DateTimeOffset.UtcNow.ToString("O");

            await using var conn = await OpenConnectionAsync(cancellationToken);
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                UPDATE VaultConfig
                SET PasswordHash = $hash, KdfSalt = $salt, KdfIterations = $iters, WrappedDek = $dek, UpdatedAt = $now
                WHERE Id = 1;
                """;
            cmd.Parameters.AddWithValue("$hash", newHash);
            cmd.Parameters.AddWithValue("$salt", newSalt);
            cmd.Parameters.AddWithValue("$iters", _pbkdf2Iterations);
            cmd.Parameters.AddWithValue("$dek", rewrappedDek);
            cmd.Parameters.AddWithValue("$now", now);
            await cmd.ExecuteNonQueryAsync(cancellationToken);
            return true;
        }
        finally
        {
            CryptographicOperations.ZeroMemory(dek);
            CryptographicOperations.ZeroMemory(newKek);
        }
    }

    public void Lock()
    {
        lock (_keyLock)
        {
            if (_dek is not null)
            {
                CryptographicOperations.ZeroMemory(_dek);
                _dek = null;
            }
        }
    }

    public async Task<SecretMetadata> SetSecretAsync(
        SecretCategory category,
        string providerKey,
        string label,
        string plaintextValue,
        string? id = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(providerKey);
        ArgumentException.ThrowIfNullOrWhiteSpace(label);
        ArgumentException.ThrowIfNullOrEmpty(plaintextValue);

        var secretId = string.IsNullOrWhiteSpace(id) ? Guid.NewGuid().ToString("N") : id.Trim();
        var dek = CopyDekOrThrow();

        try
        {
            var aad = Encoding.UTF8.GetBytes($"secret:{secretId}");
            var ciphertext = VaultCrypto.Encrypt(dek, Encoding.UTF8.GetBytes(plaintextValue), aad);
            var masked = VaultCrypto.MaskSecret(plaintextValue);
            var now = DateTimeOffset.UtcNow;

            await using var conn = await OpenConnectionAsync(cancellationToken);
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                INSERT INTO Secrets (Id, Category, ProviderKey, Label, Ciphertext, MaskedHint, CreatedAt, UpdatedAt)
                VALUES ($id, $cat, $provider, $label, $cipher, $mask, $now, $now)
                ON CONFLICT(Id) DO UPDATE SET
                    Category = excluded.Category,
                    ProviderKey = excluded.ProviderKey,
                    Label = excluded.Label,
                    Ciphertext = excluded.Ciphertext,
                    MaskedHint = excluded.MaskedHint,
                    UpdatedAt = excluded.UpdatedAt;
                """;
            cmd.Parameters.AddWithValue("$id", secretId);
            cmd.Parameters.AddWithValue("$cat", category.ToString());
            cmd.Parameters.AddWithValue("$provider", providerKey.Trim());
            cmd.Parameters.AddWithValue("$label", label.Trim());
            cmd.Parameters.AddWithValue("$cipher", ciphertext);
            cmd.Parameters.AddWithValue("$mask", masked);
            cmd.Parameters.AddWithValue("$now", now.ToString("O"));
            await cmd.ExecuteNonQueryAsync(cancellationToken);

            return new SecretMetadata(secretId, category, providerKey.Trim(), label.Trim(), masked, now, now);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(dek);
        }
    }

    public async Task<string?> GetSecretAsync(string id, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(id);
        var dek = CopyDekOrThrow();

        try
        {
            await using var conn = await OpenConnectionAsync(cancellationToken);
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = "SELECT Ciphertext FROM Secrets WHERE Id = $id;";
            cmd.Parameters.AddWithValue("$id", id);

            var raw = await cmd.ExecuteScalarAsync(cancellationToken) as byte[];
            if (raw is null)
                return null;

            var aad = Encoding.UTF8.GetBytes($"secret:{id}");
            var plaintext = VaultCrypto.Decrypt(dek, raw, aad);
            try
            {
                return Encoding.UTF8.GetString(plaintext);
            }
            finally
            {
                CryptographicOperations.ZeroMemory(plaintext);
            }
        }
        finally
        {
            CryptographicOperations.ZeroMemory(dek);
        }
    }

    public async Task<IReadOnlyList<SecretMetadata>> ListMetadataAsync(
        SecretCategory? category = null,
        CancellationToken cancellationToken = default)
    {
        await using var conn = await OpenConnectionAsync(cancellationToken);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = category is null
            ? "SELECT Id, Category, ProviderKey, Label, MaskedHint, CreatedAt, UpdatedAt FROM Secrets ORDER BY UpdatedAt DESC;"
            : "SELECT Id, Category, ProviderKey, Label, MaskedHint, CreatedAt, UpdatedAt FROM Secrets WHERE Category = $cat ORDER BY UpdatedAt DESC;";

        if (category is not null)
            cmd.Parameters.AddWithValue("$cat", category.Value.ToString());

        var results = new List<SecretMetadata>();
        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            results.Add(new SecretMetadata(
                Id: reader.GetString(0),
                Category: Enum.Parse<SecretCategory>(reader.GetString(1)),
                ProviderKey: reader.GetString(2),
                Label: reader.GetString(3),
                MaskedHint: reader.GetString(4),
                CreatedAt: DateTimeOffset.Parse(reader.GetString(5)),
                UpdatedAt: DateTimeOffset.Parse(reader.GetString(6))));
        }

        return results;
    }

    public async Task<bool> DeleteSecretAsync(string id, CancellationToken cancellationToken = default)
    {
        await using var conn = await OpenConnectionAsync(cancellationToken);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = "DELETE FROM Secrets WHERE Id = $id;";
        cmd.Parameters.AddWithValue("$id", id);
        return await cmd.ExecuteNonQueryAsync(cancellationToken) > 0;
    }

    public void Dispose() => Lock();

    private void SetUnlockedDek(byte[] dek)
    {
        lock (_keyLock)
        {
            if (_dek is not null)
                CryptographicOperations.ZeroMemory(_dek);
            _dek = dek;
        }
    }

    private byte[] CopyDekOrThrow()
    {
        lock (_keyLock)
        {
            if (_dek is null)
                throw new VaultLockedException();
            return _dek.ToArray();
        }
    }

    private void EnsureDatabase()
    {
        var dir = Path.GetDirectoryName(_dbPath);
        if (!string.IsNullOrEmpty(dir))
        {
            Directory.CreateDirectory(dir);
            TryRestrictPermissions(dir, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }

        using var conn = new SqliteConnection($"Data Source={_dbPath}");
        conn.Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            CREATE TABLE IF NOT EXISTS VaultConfig (
                Id INTEGER PRIMARY KEY CHECK (Id = 1),
                PasswordHash TEXT NOT NULL,
                KdfSalt BLOB NOT NULL,
                KdfIterations INTEGER NOT NULL,
                WrappedDek BLOB NOT NULL,
                UpdatedAt TEXT NOT NULL
            );

            CREATE TABLE IF NOT EXISTS Secrets (
                Id TEXT PRIMARY KEY,
                Category TEXT NOT NULL,
                ProviderKey TEXT NOT NULL,
                Label TEXT NOT NULL,
                Ciphertext BLOB NOT NULL,
                MaskedHint TEXT NOT NULL,
                CreatedAt TEXT NOT NULL,
                UpdatedAt TEXT NOT NULL
            );
            """;
        cmd.ExecuteNonQuery();

        TryRestrictPermissions(_dbPath, UnixFileMode.UserRead | UnixFileMode.UserWrite);
    }

    private async Task<SqliteConnection> OpenConnectionAsync(CancellationToken cancellationToken)
    {
        var conn = new SqliteConnection($"Data Source={_dbPath}");
        await conn.OpenAsync(cancellationToken);
        return conn;
    }

    private async Task<VaultConfigRow?> ReadConfigAsync(CancellationToken cancellationToken)
    {
        await using var conn = await OpenConnectionAsync(cancellationToken);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT PasswordHash, KdfSalt, KdfIterations, WrappedDek FROM VaultConfig WHERE Id = 1;";
        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken))
            return null;

        return new VaultConfigRow(
            reader.GetString(0),
            (byte[])reader[1],
            reader.GetInt32(2),
            (byte[])reader[3]);
    }

    private static void TryRestrictPermissions(string path, UnixFileMode mode)
    {
        if (OperatingSystem.IsLinux() || OperatingSystem.IsMacOS())
        {
            try { File.SetUnixFileMode(path, mode); } catch { /* best-effort on filesystems without POSIX perms */ }
        }
    }

    private sealed record VaultConfigRow(string PasswordHash, byte[] KdfSalt, int KdfIterations, byte[] WrappedDek);
}
