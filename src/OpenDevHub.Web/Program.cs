using System.Security.Claims;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Mvc;
using MudBlazor.Services;
using OpenDevHub.Agents;
using OpenDevHub.Environments;
using OpenDevHub.Git;
using OpenDevHub.Security;
using OpenDevHub.Web.Components;
using OpenDevHub.Web.Services;

var builder = WebApplication.CreateBuilder(args);

var dataDir = Environment.GetEnvironmentVariable("OPENDEVHUB_DATA_DIR")
    ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".open-dev-hub");
var workspacesDir = Environment.GetEnvironmentVariable("OPENDEVHUB_WORKSPACES_DIR")
    ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "workspaces");
var bindHost = Environment.GetEnvironmentVariable("OPENDEVHUB_BIND_HOST") ?? "0.0.0.0";
var port = Environment.GetEnvironmentVariable("OPENDEVHUB_PORT") ?? "8080";

if (!builder.Environment.IsEnvironment("Testing"))
{
    builder.WebHost.UseUrls($"http://{bindHost}:{port}");
}

builder.Services.AddRazorComponents()
    .AddInteractiveServerComponents();

builder.Services.AddMudServices();

// Chunk 1: Environments
builder.Services.AddSingleton<IProcessRunner, BashProcessRunner>();
builder.Services.AddSingleton<EnvironmentManager>();
builder.Services.AddHttpClient<SelfUpdateService>();

// Chunk 2: Security & Master Vault
builder.Services.AddOpenDevHubSecurity(opts => opts.DataDirectory = dataDir);

// Chunk 3: Git & Workspaces
builder.Services.AddHttpClient<GitHubProviderClient>();
builder.Services.AddHttpClient<GitLabProviderClient>();
builder.Services.AddSingleton<GitOperationsService>();
builder.Services.AddSingleton(_ => new WorkspaceRegistry(Path.Combine(dataDir, "workspaces.db"), workspacesDir));

// Chunk 4: Open AI Agent Manager
builder.Services.AddSingleton(_ => new AgentStore(Path.Combine(dataDir, "agents.db")));
builder.Services.AddSingleton<WorkspaceToolExecutor>();
builder.Services.AddSingleton<IAgentDriver, CliWrapperAgentDriver>();
builder.Services.AddHttpClient<OpenAiCompatibleAgentDriver>();
builder.Services.AddSingleton<IAgentDriver>(sp => sp.GetRequiredService<OpenAiCompatibleAgentDriver>());
builder.Services.AddHttpClient<AnthropicAgentDriver>();
builder.Services.AddSingleton<IAgentDriver>(sp => sp.GetRequiredService<AnthropicAgentDriver>());
builder.Services.AddSingleton<AgentOrchestrator>();

// App UI state & PTY terminal
builder.Services.AddScoped<HubSessionState>();
builder.Services.AddSingleton<PtyTerminalService>();
builder.Services.AddSingleton<ProviderUsageCache>();
builder.Services.AddSingleton<WorkspaceFileService>();

// Chunk 5: Authenticated YARP Reverse Proxy (/vnc/* and /android/* only)
builder.Services.AddReverseProxy()
    .LoadFromConfig(builder.Configuration.GetSection("ReverseProxy"));

var app = builder.Build();

// Initialize vault from installer-provided initial password on first boot (if set)
var initialPw = Environment.GetEnvironmentVariable("OPENDEVHUB_INITIAL_PASSWORD");
if (!string.IsNullOrWhiteSpace(initialPw))
{
    var vault = app.Services.GetRequiredService<MasterVaultService>();
    if (!await vault.IsInitializedAsync())
    {
        await vault.InitializeAsync(initialPw);
        // Lock immediately after first-boot seeding so UI still requires master password sign-in
        vault.Lock();
    }
}

if (!app.Environment.IsDevelopment())
{
    app.UseExceptionHandler("/Error", createScopeForErrors: true);
}

app.UseStaticFiles();
app.UseWebSockets();
app.UseRateLimiter();
app.UseAuthentication();
app.UseAuthorization();
app.UseAntiforgery();

// Cookie sign-in + master vault unlock endpoint (rate-limited)
app.MapPost("/auth/login", async (
    HttpContext http,
    MasterVaultService vault,
    [FromForm] string password,
    [FromForm] bool rememberMe = false) =>
{
    if (string.IsNullOrWhiteSpace(password))
        return Results.Redirect("/login?error=missing");

    if (!await vault.IsInitializedAsync())
    {
        await vault.InitializeAsync(password);
    }
    else if (!await vault.UnlockWithPasswordAsync(password))
    {
        return Results.Redirect("/login?error=invalid");
    }

    var principal = new ClaimsPrincipal(new ClaimsIdentity(
        [new Claim(ClaimTypes.Name, "owner")],
        CookieAuthenticationDefaults.AuthenticationScheme));

    await http.SignInAsync(
        CookieAuthenticationDefaults.AuthenticationScheme,
        principal,
        new AuthenticationProperties { IsPersistent = rememberMe });

    return Results.Redirect("/");
}).RequireRateLimiting(SecurityServiceCollectionExtensions.LoginRateLimitPolicy)
  .DisableAntiforgery();

app.MapPost("/auth/lock", async (HttpContext http, MasterVaultService vault) =>
{
    vault.Lock();
    await http.SignOutAsync(CookieAuthenticationDefaults.AuthenticationScheme);
    return Results.Redirect("/login");
}).RequireAuthorization()
  .DisableAntiforgery();

app.Map("/ws/terminal", async (HttpContext ctx, PtyTerminalService pty, WorkspaceRegistry workspaces) =>
{
    if (!ctx.WebSockets.IsWebSocketRequest)
    {
        ctx.Response.StatusCode = StatusCodes.Status400BadRequest;
        return;
    }

    var session = ctx.Request.Query["session"].FirstOrDefault() ?? "odh-main";
    var list = await workspaces.ListAsync(ctx.RequestAborted);
    var cwd = list.FirstOrDefault()?.LocalPath ?? workspaces.WorkspacesRoot;

    using var ws = await ctx.WebSockets.AcceptWebSocketAsync();
    await pty.HandleWebSocketAsync(ws, cwd, session, ctx.RequestAborted);
}).RequireAuthorization();

app.MapReverseProxy();

app.MapRazorComponents<App>()
    .AddInteractiveServerRenderMode();

app.Run();

public partial class Program;
