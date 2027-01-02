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
using OpenDevHub.Web.Endpoints;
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
builder.Services.AddSingleton<KasmVncService>();
builder.Services.AddHttpClient<SelfUpdateService>();

// Chunk 2: Security & Master Vault
builder.Services.AddOpenDevHubSecurity(opts => opts.DataDirectory = dataDir);

// Chunk 3: Git & Workspaces
builder.Services.AddHttpClient<GitHubProviderClient>();
builder.Services.AddHttpClient<GitLabProviderClient>();
builder.Services.AddSingleton<ICliCommandRunner, ProcessCliCommandRunner>();
builder.Services.AddTransient<RemoteRepoDiscoveryService>();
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
builder.Services.AddSingleton<ChatSessionManager>();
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
    var cols = int.TryParse(ctx.Request.Query["cols"].FirstOrDefault(), out var c) ? c : 120;
    var rows = int.TryParse(ctx.Request.Query["rows"].FirstOrDefault(), out var r) ? r : 32;
    var list = await workspaces.ListAsync(ctx.RequestAborted);
    var cwd = list.FirstOrDefault()?.LocalPath ?? workspaces.WorkspacesRoot;

    using var ws = await ctx.WebSockets.AcceptWebSocketAsync();
    await pty.HandleWebSocketAsync(ws, cwd, session, ctx.RequestAborted, cols, rows);
}).RequireAuthorization();

var uploadsDir = Path.Combine(dataDir, "uploads");
Directory.CreateDirectory(uploadsDir);

app.MapPost("/api/chat/uploads", async (HttpRequest req, CancellationToken ct) =>
{
    if (!req.HasFormContentType)
        return Results.BadRequest(new { error = "Expected multipart/form-data." });

    var form = await req.ReadFormAsync(ct);
    var file = form.Files.FirstOrDefault();
    if (file is null || file.Length == 0)
        return Results.BadRequest(new { error = "No image uploaded." });
    if (file.Length > 15 * 1024 * 1024)
        return Results.BadRequest(new { error = "Image exceeds 15 MB limit." });

    var ext = Path.GetExtension(file.FileName)?.ToLowerInvariant();
    if (string.IsNullOrEmpty(ext))
    {
        ext = file.ContentType?.ToLowerInvariant() switch
        {
            "image/jpeg" => ".jpg",
            "image/webp" => ".webp",
            "image/gif" => ".gif",
            _ => ".png"
        };
    }

    if (ext is not (".png" or ".jpg" or ".jpeg" or ".webp" or ".gif"))
        return Results.BadRequest(new { error = "Unsupported image format." });

    var safeName = $"{Guid.NewGuid():N}{ext}";
    var fullPath = Path.Combine(uploadsDir, safeName);
    await using (var fs = File.Create(fullPath))
        await file.CopyToAsync(fs, ct);

    return Results.Ok(new
    {
        path = fullPath,
        url = $"/api/chat/uploads/{safeName}",
        name = string.IsNullOrWhiteSpace(file.FileName) ? safeName : Path.GetFileName(file.FileName)
    });
}).RequireAuthorization()
  .DisableAntiforgery();

app.MapGet("/api/chat/uploads/{fileName}", (string fileName) =>
{
    var clean = Path.GetFileName(fileName);
    if (string.IsNullOrWhiteSpace(clean) || clean != fileName)
        return Results.BadRequest();

    var fullPath = Path.Combine(uploadsDir, clean);
    if (!File.Exists(fullPath))
        return Results.NotFound();

    var contentType = Path.GetExtension(clean).ToLowerInvariant() switch
    {
        ".jpg" or ".jpeg" => "image/jpeg",
        ".webp" => "image/webp",
        ".gif" => "image/gif",
        _ => "image/png"
    };
    return Results.File(fullPath, contentType);
}).RequireAuthorization();

app.MapMobileApi();

app.MapReverseProxy();

app.MapRazorComponents<App>()
    .AddInteractiveServerRenderMode();

app.Run();

public partial class Program;
