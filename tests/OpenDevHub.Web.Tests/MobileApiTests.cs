using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using OpenDevHub.Agents;
using OpenDevHub.Git;
using Xunit;

namespace OpenDevHub.Web.Tests;

[Collection("WebHost")]
public sealed class MobileApiTests : IDisposable
{
    private readonly string _tempDir = Path.Combine(Path.GetTempPath(), $"odh-mobile-test-{Guid.NewGuid():N}");

    public MobileApiTests()
    {
        Directory.CreateDirectory(_tempDir);
        Environment.SetEnvironmentVariable("OPENDEVHUB_DATA_DIR", _tempDir);
        Environment.SetEnvironmentVariable("OPENDEVHUB_WORKSPACES_DIR", Path.Combine(_tempDir, "workspaces"));
        Environment.SetEnvironmentVariable("OPENDEVHUB_INITIAL_PASSWORD", null);
    }

    public void Dispose()
    {
        Environment.SetEnvironmentVariable("OPENDEVHUB_DATA_DIR", null);
        Environment.SetEnvironmentVariable("OPENDEVHUB_WORKSPACES_DIR", null);
        try { Directory.Delete(_tempDir, recursive: true); } catch { /* best-effort */ }
    }

    [Fact]
    public async Task MobileBootstrap_Returns401WhenUnauthenticated()
    {
        await using var factory = CreateFactory();
        using var client = factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });

        var resp = await client.GetAsync("/api/mobile/bootstrap");
        Assert.Equal(HttpStatusCode.Unauthorized, resp.StatusCode);
    }

    [Fact]
    public async Task MobileHealth_Login_Bootstrap_And_SessionCrud_WorkEndToEnd()
    {
        await using var factory = CreateFactory();
        using var client = factory.CreateClient(new WebApplicationFactoryClientOptions
        {
            AllowAutoRedirect = false,
            HandleCookies = true
        });

        var health = await client.GetFromJsonAsync<JsonElement>("/api/mobile/health");
        Assert.Equal("ok", health.GetProperty("status").GetString());
        Assert.False(health.GetProperty("authenticated").GetBoolean());

        var loginResp = await client.PostAsJsonAsync("/api/mobile/auth/login", new
        {
            password = "MobileMaster!2027",
            rememberMe = true
        });
        Assert.Equal(HttpStatusCode.OK, loginResp.StatusCode);

        // Register a workspace and an agent profile
        var wsRegistry = factory.Services.GetRequiredService<WorkspaceRegistry>();
        var repoPath = Path.Combine(_tempDir, "workspaces", "acme", "mobile-app");
        Directory.CreateDirectory(repoPath);
        await wsRegistry.RegisterAsync("acme", "mobile-app", repoPath, GitProviderKind.GitHub);

        var agentStore = factory.Services.GetRequiredService<AgentStore>();
        await agentStore.SaveProfileAsync(new AgentProfile(
            Id: "agent-1",
            Handle: "agy",
            Name: "Antigravity",
            DriverKind: AgentDriverKind.CliWrapper,
            ModelOrCommand: "agy",
            CliPresetId: "agy",
            IsCoordinator: true));

        var bootstrap = await client.GetFromJsonAsync<JsonElement>("/api/mobile/bootstrap");
        Assert.Single(bootstrap.GetProperty("workspaces").EnumerateArray());
        Assert.Single(bootstrap.GetProperty("agents").EnumerateArray());

        // Create session
        var createResp = await client.PostAsJsonAsync("/api/mobile/sessions", new
        {
            workspaceId = "acme/mobile-app",
            title = "Refactor compose UI"
        });
        Assert.Equal(HttpStatusCode.Created, createResp.StatusCode);
        var created = await createResp.Content.ReadFromJsonAsync<JsonElement>();
        var sessionId = created.GetProperty("id").GetString()!;
        Assert.Equal("Refactor compose UI", created.GetProperty("title").GetString());

        // Fetch session detail
        var detail = await client.GetFromJsonAsync<JsonElement>($"/api/mobile/sessions/{sessionId}");
        Assert.Equal(sessionId, detail.GetProperty("session").GetProperty("id").GetString());
        Assert.False(detail.GetProperty("snapshot").GetProperty("isRunning").GetBoolean());

        // Delete session
        var delResp = await client.DeleteAsync($"/api/mobile/sessions/{sessionId}");
        Assert.Equal(HttpStatusCode.OK, delResp.StatusCode);

        // Logout
        var logoutResp = await client.PostAsync("/api/mobile/auth/logout", null);
        Assert.Equal(HttpStatusCode.OK, logoutResp.StatusCode);

        var afterLogout = await client.GetAsync("/api/mobile/bootstrap");
        Assert.Equal(HttpStatusCode.Unauthorized, afterLogout.StatusCode);
    }

    private static WebApplicationFactory<Program> CreateFactory() =>
        new WebApplicationFactory<Program>()
            .WithWebHostBuilder(builder => builder.UseEnvironment("Testing"));
}
