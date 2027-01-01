using System.Net;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Data.Sqlite;
using OpenDevHub.Security;
using Xunit;

namespace OpenDevHub.Security.Tests;

public sealed class SecurityTests : IDisposable
{
    private readonly string _tempDir = Path.Combine(Path.GetTempPath(), $"odh-sec-test-{Guid.NewGuid():N}");

    public SecurityTests() => Directory.CreateDirectory(_tempDir);

    public void Dispose()
    {
        try { Directory.Delete(_tempDir, recursive: true); } catch { /* best-effort */ }
    }

    private string NewVaultPath() => Path.Combine(_tempDir, $"{Guid.NewGuid():N}.db");

    [Fact]
    public async Task MasterVault_StartsLockedAfterRestart_AndUnlocksWithMasterPassword()
    {
        var dbPath = NewVaultPath();

        // First boot: initialize & store a secret
        string secretId;
        using (var vault = new MasterVaultService(dbPath, pbkdf2Iterations: 10_000))
        {
            Assert.False(await vault.IsInitializedAsync());
            await vault.InitializeAsync("SuperSecretMaster!2027");
            Assert.True(vault.IsUnlocked);

            var meta = await vault.SetSecretAsync(SecretCategory.AiProvider, "anthropic", "Claude Key", "sk-ant-1234567890abcdef");
            secretId = meta.Id;
            Assert.DoesNotContain("1234567890", meta.MaskedHint);
            Assert.EndsWith("cdef", meta.MaskedHint);
        }

        // Simulated VM reboot: new MasterVaultService instance starts locked
        using (var restarted = new MasterVaultService(dbPath, pbkdf2Iterations: 10_000))
        {
            Assert.True(await restarted.IsInitializedAsync());
            Assert.False(restarted.IsUnlocked);

            await Assert.ThrowsAsync<VaultLockedException>(() => restarted.GetSecretAsync(secretId));
            Assert.False(await restarted.UnlockWithPasswordAsync("WrongPassword"));
            Assert.False(restarted.IsUnlocked);

            Assert.True(await restarted.UnlockWithPasswordAsync("SuperSecretMaster!2027"));
            Assert.True(restarted.IsUnlocked);
            Assert.Equal("sk-ant-1234567890abcdef", await restarted.GetSecretAsync(secretId));

            restarted.Lock();
            Assert.False(restarted.IsUnlocked);
            await Assert.ThrowsAsync<VaultLockedException>(() => restarted.GetSecretAsync(secretId));
        }
    }

    [Fact]
    public async Task MasterVault_ChangePassword_RewrapsDekAndPreservesSecrets()
    {
        var dbPath = NewVaultPath();
        string secretId;

        using (var vault = new MasterVaultService(dbPath, pbkdf2Iterations: 10_000))
        {
            await vault.InitializeAsync("OldPassword#1");
            var meta = await vault.SetSecretAsync(SecretCategory.GitProvider, "github", "GitHub OAuth", "gho_secret_token_9988");
            secretId = meta.Id;

            Assert.False(await vault.ChangePasswordAsync("BadOldPassword", "NewPassword#2"));
            Assert.True(await vault.ChangePasswordAsync("OldPassword#1", "NewPassword#2"));
        }

        using (var reopened = new MasterVaultService(dbPath, pbkdf2Iterations: 10_000))
        {
            Assert.False(await reopened.UnlockWithPasswordAsync("OldPassword#1"));
            Assert.True(await reopened.UnlockWithPasswordAsync("NewPassword#2"));
            Assert.Equal("gho_secret_token_9988", await reopened.GetSecretAsync(secretId));
        }
    }

    [Fact]
    public async Task MasterVault_DetectsTamperedCiphertext()
    {
        var dbPath = NewVaultPath();
        using var vault = new MasterVaultService(dbPath, pbkdf2Iterations: 10_000);
        await vault.InitializeAsync("MasterPass!99");
        var meta = await vault.SetSecretAsync(SecretCategory.RepoEnv, "app", "DB_PASS", "my-db-password");

        // Flip a byte in the stored ciphertext directly in SQLite
        await using (var conn = new SqliteConnection($"Data Source={dbPath}"))
        {
            await conn.OpenAsync();
            await using var readCmd = conn.CreateCommand();
            readCmd.CommandText = "SELECT Ciphertext FROM Secrets WHERE Id = $id;";
            readCmd.Parameters.AddWithValue("$id", meta.Id);
            var bytes = (byte[])(await readCmd.ExecuteScalarAsync())!;
            bytes[^1] ^= 0xFF;

            await using var writeCmd = conn.CreateCommand();
            writeCmd.CommandText = "UPDATE Secrets SET Ciphertext = $b WHERE Id = $id;";
            writeCmd.Parameters.AddWithValue("$b", bytes);
            writeCmd.Parameters.AddWithValue("$id", meta.Id);
            await writeCmd.ExecuteNonQueryAsync();
        }

        await Assert.ThrowsAsync<AuthenticationTagMismatchException>(() => vault.GetSecretAsync(meta.Id));
    }

    [Fact]
    public async Task DeviceFlowClient_HandlesGitHubStartAndPolling()
    {
        var responses = new Queue<string>(
        [
            """{"device_code":"dev_123","user_code":"ABCD-1234","verification_uri":"https://github.com/login/device","expires_in":900,"interval":5}""",
            """{"error":"authorization_pending","error_description":"Waiting for user"}""",
            """{"access_token":"gho_live_token","scope":"repo,read:user"}"""
        ]);

        using var http = new HttpClient(new QueueHttpHandler(responses));
        var client = new OAuthDeviceFlowClient(http);

        var start = await client.StartAsync(DeviceFlowProvider.GitHub, "Iv1.testclient");
        Assert.Equal("ABCD-1234", start.UserCode);
        Assert.Equal("https://github.com/login/device", start.VerificationUri);

        var pending = await client.PollOnceAsync(DeviceFlowProvider.GitHub, "Iv1.testclient", start.DeviceCode);
        Assert.Equal(DeviceFlowPollStatus.Pending, pending.Status);

        var authorized = await client.PollOnceAsync(DeviceFlowProvider.GitHub, "Iv1.testclient", start.DeviceCode);
        Assert.Equal(DeviceFlowPollStatus.Authorized, authorized.Status);
        Assert.Equal("gho_live_token", authorized.AccessToken);
    }

    [Fact]
    public void DeviceFlowClient_ResolvesSelfHostedGitLabEndpoints()
    {
        var (device, token) = OAuthDeviceFlowClient.ResolveEndpoints(DeviceFlowProvider.GitLab, "https://git.internal.lan/");
        Assert.Equal("https://git.internal.lan/oauth/authorize_device", device);
        Assert.Equal("https://git.internal.lan/oauth/token", token);
    }

    [Fact]
    public void GitCredentialInjector_UsesScopedEnvVarsWithoutPlaintextLeak()
    {
        var env = GitCredentialInjector.CreateGitEnvironment("tok_secret_123", "x-access-token", "https://github.com");

        Assert.Equal("0", env["GIT_TERMINAL_PROMPT"]);
        Assert.Equal("1", env["GIT_CONFIG_COUNT"]);
        Assert.Equal("http.https://github.com/.extraHeader", env["GIT_CONFIG_KEY_0"]);
        Assert.StartsWith("Authorization: Basic ", env["GIT_CONFIG_VALUE_0"]);
        Assert.DoesNotContain("tok_secret_123", env["GIT_CONFIG_VALUE_0"]);
    }

    private sealed class QueueHttpHandler(Queue<string> payloads) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(payloads.Dequeue(), Encoding.UTF8, "application/json")
            });
    }
}
