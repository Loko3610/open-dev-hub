using System.Security.Claims;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading.Channels;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using OpenDevHub.Agents;
using OpenDevHub.Git;
using OpenDevHub.Security;
using OpenDevHub.Web.Services;

namespace OpenDevHub.Web.Endpoints;

public static class MobileApiEndpoints
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        Converters = { new JsonStringEnumConverter() }
    };

    public static WebApplication MapMobileApi(this WebApplication app)
    {
        var group = app.MapGroup("/api/mobile");

        group.MapGet("/health", async (HttpContext http, MasterVaultService vault) =>
        {
            var initialized = await vault.IsInitializedAsync();
            return Results.Json(new MobileHealthResponse(
                Status: "ok",
                HostName: Environment.MachineName,
                VaultInitialized: initialized,
                VaultUnlocked: vault.IsUnlocked,
                Authenticated: http.User.Identity?.IsAuthenticated == true), JsonOptions);
        }).AllowAnonymous();

        group.MapPost("/auth/login", async (
            HttpContext http,
            MasterVaultService vault,
            MobileLoginRequest req) =>
        {
            if (string.IsNullOrWhiteSpace(req.Password))
                return Results.BadRequest(new { error = "Password is required." });

            if (!await vault.IsInitializedAsync())
            {
                await vault.InitializeAsync(req.Password);
            }
            else if (!await vault.UnlockWithPasswordAsync(req.Password))
            {
                return Results.Json(new { error = "Invalid master password." }, JsonOptions, statusCode: StatusCodes.Status401Unauthorized);
            }

            var principal = new ClaimsPrincipal(new ClaimsIdentity(
                [new Claim(ClaimTypes.Name, "owner")],
                CookieAuthenticationDefaults.AuthenticationScheme));

            await http.SignInAsync(
                CookieAuthenticationDefaults.AuthenticationScheme,
                principal,
                new AuthenticationProperties { IsPersistent = req.RememberMe });

            return Results.Json(new
            {
                ok = true,
                hostName = Environment.MachineName
            }, JsonOptions);
        }).AllowAnonymous()
          .RequireRateLimiting(SecurityServiceCollectionExtensions.LoginRateLimitPolicy)
          .DisableAntiforgery();

        group.MapPost("/auth/logout", async (HttpContext http, MasterVaultService vault) =>
        {
            vault.Lock();
            await http.SignOutAsync(CookieAuthenticationDefaults.AuthenticationScheme);
            return Results.Json(new { ok = true }, JsonOptions);
        }).RequireAuthorization()
          .DisableAntiforgery();

        group.MapGet("/bootstrap", async (
            WorkspaceRegistry workspaces,
            AgentStore agentStore,
            ChatSessionManager chatManager,
            GitOperationsService gitOps,
            ProviderUsageCache usageCache,
            CancellationToken ct) =>
        {
            var wsRecords = await workspaces.ListAsync(ct);
            var sessions = await agentStore.ListSessionsAsync(cancellationToken: ct);
            var profiles = await agentStore.ListProfilesAsync(ct);

            var wsDtos = new List<MobileWorkspaceDto>(wsRecords.Count);
            foreach (var ws in wsRecords)
            {
                string? branch = null;
                int changedCount = 0;
                try
                {
                    if (Directory.Exists(Path.Combine(ws.LocalPath, ".git")))
                    {
                        var st = await gitOps.GetStatusAsync(ws.LocalPath, ct);
                        branch = st.Branch;
                        changedCount = st.Files.Count;
                    }
                }
                catch
                {
                    // Best-effort git status
                }

                wsDtos.Add(new MobileWorkspaceDto(
                    Id: ws.Id,
                    Owner: ws.Owner,
                    Name: ws.Name,
                    LocalPath: ws.LocalPath,
                    Provider: ws.Provider.ToString(),
                    CurrentBranch: branch,
                    ChangedFilesCount: changedCount));
            }

            var sessionDtos = sessions.Select(s => new MobileSessionDto(
                Id: s.Id,
                WorkspaceId: s.WorkspaceId,
                Title: s.Title,
                ParticipantHandles: s.ParticipantHandles,
                CreatedAt: s.CreatedAt,
                UpdatedAt: s.UpdatedAt,
                IsRunning: chatManager.IsSessionRunning(s.Id),
                HasPendingApproval: chatManager.HasPendingApproval(s.Id)
            )).ToList();

            var agentDtos = profiles.Where(p => p.Enabled).Select(p =>
            {
                var caps = ProviderModelCatalog.GetCapabilities(p.DriverKind, p.CliPresetId);
                return new MobileAgentDto(
                    Id: p.Id,
                    Handle: p.Handle,
                    Name: p.Name,
                    DriverKind: p.DriverKind.ToString(),
                    ModelOrCommand: p.ModelOrCommand,
                    CliPresetId: p.CliPresetId,
                    ApprovalPolicy: p.ApprovalPolicy.ToString(),
                    IsCoordinator: p.IsCoordinator,
                    DefaultReasoning: p.DefaultReasoning ?? caps.DefaultReasoning,
                    DefaultModel: caps.DefaultModel,
                    Models: caps.Models,
                    ReasoningLevels: caps.ReasoningLevels);
            }).ToList();

            return Results.Json(new MobileBootstrapResponse(
                HostName: Environment.MachineName,
                Workspaces: wsDtos,
                Sessions: sessionDtos,
                Agents: agentDtos,
                Usage: usageCache.Current), JsonOptions);
        }).RequireAuthorization();

        group.MapPost("/sessions", async (
            MobileCreateSessionRequest req,
            AgentStore agentStore,
            WorkspaceRegistry workspaces,
            CancellationToken ct) =>
        {
            if (string.IsNullOrWhiteSpace(req.WorkspaceId))
                return Results.BadRequest(new { error = "workspaceId is required." });

            var ws = await workspaces.GetByIdAsync(req.WorkspaceId, ct);
            if (ws is null)
                return Results.NotFound(new { error = $"Workspace '{req.WorkspaceId}' not found." });

            var profiles = (await agentStore.ListProfilesAsync(ct)).Where(p => p.Enabled).ToList();
            var participants = req.ParticipantHandles is { Count: > 0 }
                ? req.ParticipantHandles
                : profiles.Select(p => p.Handle).ToList();

            var title = string.IsNullOrWhiteSpace(req.Title) ? AgentStore.DefaultSessionTitle : req.Title.Trim();
            var created = await agentStore.CreateSessionAsync(ws.Id, title, participants, ct);

            return Results.Json(new MobileSessionDto(
                Id: created.Id,
                WorkspaceId: created.WorkspaceId,
                Title: created.Title,
                ParticipantHandles: created.ParticipantHandles,
                CreatedAt: created.CreatedAt,
                UpdatedAt: created.UpdatedAt,
                IsRunning: false,
                HasPendingApproval: false), JsonOptions, statusCode: StatusCodes.Status201Created);
        }).RequireAuthorization()
          .DisableAntiforgery();

        group.MapPatch("/sessions/{sessionId}", async (
            string sessionId,
            MobileRenameSessionRequest req,
            AgentStore agentStore,
            CancellationToken ct) =>
        {
            if (string.IsNullOrWhiteSpace(req.Title))
                return Results.BadRequest(new { error = "title is required." });

            var updated = await agentStore.UpdateSessionTitleAsync(sessionId, req.Title, ct);
            return updated ? Results.Json(new { ok = true }, JsonOptions) : Results.NotFound();
        }).RequireAuthorization()
          .DisableAntiforgery();

        group.MapDelete("/sessions/{sessionId}", async (
            string sessionId,
            AgentStore agentStore,
            ChatSessionManager chatManager,
            CancellationToken ct) =>
        {
            chatManager.RemoveSession(sessionId);
            var deleted = await agentStore.DeleteSessionAsync(sessionId, ct);
            return deleted ? Results.Json(new { ok = true }, JsonOptions) : Results.NotFound();
        }).RequireAuthorization()
          .DisableAntiforgery();

        group.MapGet("/sessions/{sessionId}", async (
            string sessionId,
            AgentStore agentStore,
            ChatSessionManager chatManager,
            CancellationToken ct) =>
        {
            var session = await agentStore.GetSessionAsync(sessionId, ct);
            if (session is null)
                return Results.NotFound(new { error = "Session not found." });

            var profiles = await agentStore.ListProfilesAsync(ct);
            var runtime = await chatManager.EnsureLoadedAsync(sessionId, profiles, ct);
            var snapshot = runtime.GetSnapshot();

            return Results.Json(new MobileSessionDetailResponse(
                Session: new MobileSessionDto(
                    Id: session.Id,
                    WorkspaceId: session.WorkspaceId,
                    Title: session.Title,
                    ParticipantHandles: session.ParticipantHandles,
                    CreatedAt: session.CreatedAt,
                    UpdatedAt: session.UpdatedAt,
                    IsRunning: snapshot.IsRunning,
                    HasPendingApproval: snapshot.PendingApproval is not null),
                Snapshot: snapshot), JsonOptions);
        }).RequireAuthorization();

        group.MapGet("/sessions/{sessionId}/stream", async (
            HttpContext http,
            string sessionId,
            AgentStore agentStore,
            ChatSessionManager chatManager,
            CancellationToken ct) =>
        {
            var session = await agentStore.GetSessionAsync(sessionId, ct);
            if (session is null)
            {
                http.Response.StatusCode = StatusCodes.Status404NotFound;
                return;
            }

            var profiles = await agentStore.ListProfilesAsync(ct);
            var runtime = await chatManager.EnsureLoadedAsync(sessionId, profiles, ct);

            http.Response.Headers.ContentType = "text/event-stream";
            http.Response.Headers.CacheControl = "no-cache";
            http.Response.Headers.Connection = "keep-alive";
            http.Response.Headers["X-Accel-Buffering"] = "no";

            var signal = Channel.CreateBounded<bool>(new BoundedChannelOptions(1)
            {
                FullMode = BoundedChannelFullMode.DropOldest
            });

            void OnChanged(string changedId, bool _)
            {
                if (string.Equals(changedId, sessionId, StringComparison.Ordinal))
                    signal.Writer.TryWrite(true);
            }

            void OnLifecycle(string changedId)
            {
                if (string.Equals(changedId, sessionId, StringComparison.Ordinal))
                    signal.Writer.TryWrite(true);
            }

            chatManager.SessionChanged += OnChanged;
            chatManager.SessionLifecycleChanged += OnLifecycle;

            try
            {
                await WriteSseSnapshotAsync(http.Response, sessionId, agentStore, runtime, ct);

                while (!ct.IsCancellationRequested)
                {
                    using var pingCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    pingCts.CancelAfter(TimeSpan.FromSeconds(15));
                    try
                    {
                        var hasUpdate = await signal.Reader.WaitToReadAsync(pingCts.Token);
                        if (!hasUpdate) break;
                        while (signal.Reader.TryRead(out _)) { }
                        await WriteSseSnapshotAsync(http.Response, sessionId, agentStore, runtime, ct);
                        // Small coalesce delay so rapid token deltas batch smoothly on mobile
                        await Task.Delay(75, ct);
                    }
                    catch (OperationCanceledException) when (!ct.IsCancellationRequested)
                    {
                        await http.Response.WriteAsync(": ping\n\n", ct);
                        await http.Response.Body.FlushAsync(ct);
                    }
                }
            }
            catch (OperationCanceledException)
            {
                // Client disconnected
            }
            finally
            {
                chatManager.SessionChanged -= OnChanged;
                chatManager.SessionLifecycleChanged -= OnLifecycle;
                signal.Writer.TryComplete();
            }
        }).RequireAuthorization();

        group.MapPost("/sessions/{sessionId}/messages", async (
            string sessionId,
            MobileSendMessageRequest req,
            AgentStore agentStore,
            WorkspaceRegistry workspaces,
            ChatSessionManager chatManager,
            CancellationToken ct) =>
        {
            if (string.IsNullOrWhiteSpace(req.PromptText))
                return Results.BadRequest(new { error = "promptText is required." });

            var session = await agentStore.GetSessionAsync(sessionId, ct);
            if (session is null)
                return Results.NotFound(new { error = "Session not found." });

            var ws = await workspaces.GetByIdAsync(session.WorkspaceId, ct);
            var workspacePath = ws?.LocalPath ?? workspaces.WorkspacesRoot;

            var profiles = (await agentStore.ListProfilesAsync(ct)).Where(p => p.Enabled).ToList();
            if (profiles.Count == 0)
                return Results.BadRequest(new { error = "No enabled agents configured." });

            var explicitHandle = string.IsNullOrWhiteSpace(req.AgentHandle)
                ? null
                : req.AgentHandle.Trim().TrimStart('@').ToLowerInvariant();

            var target = (explicitHandle is not null
                    ? profiles.FirstOrDefault(p => p.Handle.Equals(explicitHandle, StringComparison.OrdinalIgnoreCase))
                    : null)
                ?? profiles.FirstOrDefault(p => p.IsCoordinator)
                ?? profiles[0];

            var mode = Enum.TryParse<AgentInteractionMode>(req.InteractionMode, true, out var parsedMode)
                ? parsedMode
                : AgentInteractionMode.Chat;

            var permission = Enum.TryParse<ToolApprovalPolicy>(req.PermissionOverride, true, out var parsedPerm)
                ? parsedPerm
                : target.ApprovalPolicy;

            await chatManager.EnsureLoadedAsync(sessionId, profiles, ct);

            var started = chatManager.StartTurn(new ChatTurnRequest(
                SessionId: sessionId,
                WorkspacePath: workspacePath,
                PromptText: req.PromptText.Trim(),
                ExplicitAgentHandle: explicitHandle,
                TargetHandle: target.Handle,
                TargetDisplayName: target.Name,
                InteractionMode: mode,
                ModelOverride: string.IsNullOrWhiteSpace(req.ModelOverride) ? null : req.ModelOverride.Trim(),
                ReasoningEffort: string.IsNullOrWhiteSpace(req.ReasoningEffort) ? target.DefaultReasoning : req.ReasoningEffort.Trim(),
                PermissionOverride: permission,
                Profiles: profiles));

            if (!started)
                return Results.Conflict(new { error = "Session is already running a turn." });

            return Results.Json(new { started = true }, JsonOptions, statusCode: StatusCodes.Status202Accepted);
        }).RequireAuthorization()
          .DisableAntiforgery();

        group.MapPost("/sessions/{sessionId}/cancel", (string sessionId, ChatSessionManager chatManager) =>
        {
            chatManager.CancelTurn(sessionId);
            return Results.Json(new { ok = true }, JsonOptions);
        }).RequireAuthorization()
          .DisableAntiforgery();

        group.MapPost("/sessions/{sessionId}/approval", (
            string sessionId,
            MobileApprovalRequest req,
            ChatSessionManager chatManager) =>
        {
            chatManager.ResolveApproval(sessionId, req.Approved);
            return Results.Json(new { ok = true }, JsonOptions);
        }).RequireAuthorization()
          .DisableAntiforgery();

        group.MapGet("/git/status", async (
            string workspaceId,
            WorkspaceRegistry workspaces,
            GitOperationsService gitOps,
            CancellationToken ct) =>
        {
            var ws = await workspaces.GetByIdAsync(workspaceId, ct);
            if (ws is null)
                return Results.NotFound(new { error = "Workspace not found." });

            var status = await gitOps.GetStatusAsync(ws.LocalPath, ct);
            var branches = await gitOps.ListBranchesAsync(ws.LocalPath, ct);
            return Results.Json(new MobileGitStatusResponse(
                Branch: status.Branch,
                Ahead: status.Ahead,
                Behind: status.Behind,
                Files: status.Files,
                Branches: branches), JsonOptions);
        }).RequireAuthorization();

        group.MapPost("/git/checkout", async (
            MobileGitCheckoutRequest req,
            WorkspaceRegistry workspaces,
            GitOperationsService gitOps,
            CancellationToken ct) =>
        {
            if (string.IsNullOrWhiteSpace(req.WorkspaceId) || string.IsNullOrWhiteSpace(req.BranchName))
                return Results.BadRequest(new { error = "workspaceId and branchName are required." });

            var ws = await workspaces.GetByIdAsync(req.WorkspaceId, ct);
            if (ws is null)
                return Results.NotFound(new { error = "Workspace not found." });

            await gitOps.CheckoutAsync(ws.LocalPath, req.BranchName.Trim(), req.CreateNew, ct);
            return Results.Json(new { ok = true, branch = req.BranchName.Trim() }, JsonOptions);
        }).RequireAuthorization()
          .DisableAntiforgery();

        group.MapGet("/git/diff", async (
            string workspaceId,
            bool staged,
            WorkspaceRegistry workspaces,
            GitOperationsService gitOps,
            CancellationToken ct) =>
        {
            var ws = await workspaces.GetByIdAsync(workspaceId, ct);
            if (ws is null)
                return Results.NotFound(new { error = "Workspace not found." });

            var diff = await gitOps.GetDiffAsync(ws.LocalPath, staged, cancellationToken: ct);
            return Results.Json(new { diff }, JsonOptions);
        }).RequireAuthorization();

        return app;
    }

    private static async Task WriteSseSnapshotAsync(
        HttpResponse response,
        string sessionId,
        AgentStore agentStore,
        ChatSessionRuntime runtime,
        CancellationToken ct)
    {
        var session = await agentStore.GetSessionAsync(sessionId, ct);
        var snapshot = runtime.GetSnapshot();
        var payload = JsonSerializer.Serialize(new MobileSessionDetailResponse(
            Session: session is null ? null : new MobileSessionDto(
                Id: session.Id,
                WorkspaceId: session.WorkspaceId,
                Title: session.Title,
                ParticipantHandles: session.ParticipantHandles,
                CreatedAt: session.CreatedAt,
                UpdatedAt: session.UpdatedAt,
                IsRunning: snapshot.IsRunning,
                HasPendingApproval: snapshot.PendingApproval is not null),
            Snapshot: snapshot), JsonOptions);

        await response.WriteAsync($"event: snapshot\ndata: {payload}\n\n", ct);
        await response.Body.FlushAsync(ct);
    }
}

public sealed record MobileHealthResponse(
    string Status,
    string HostName,
    bool VaultInitialized,
    bool VaultUnlocked,
    bool Authenticated);

public sealed record MobileLoginRequest(string Password, bool RememberMe = true);

public sealed record MobileWorkspaceDto(
    string Id,
    string Owner,
    string Name,
    string LocalPath,
    string Provider,
    string? CurrentBranch,
    int ChangedFilesCount);

public sealed record MobileSessionDto(
    string Id,
    string WorkspaceId,
    string Title,
    IReadOnlyList<string> ParticipantHandles,
    DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt,
    bool IsRunning,
    bool HasPendingApproval);

public sealed record MobileAgentDto(
    string Id,
    string Handle,
    string Name,
    string DriverKind,
    string ModelOrCommand,
    string? CliPresetId,
    string ApprovalPolicy,
    bool IsCoordinator,
    string DefaultReasoning,
    string DefaultModel,
    IReadOnlyList<string> Models,
    IReadOnlyList<string> ReasoningLevels);

public sealed record MobileBootstrapResponse(
    string HostName,
    IReadOnlyList<MobileWorkspaceDto> Workspaces,
    IReadOnlyList<MobileSessionDto> Sessions,
    IReadOnlyList<MobileAgentDto> Agents,
    IReadOnlyList<ProviderUsageSummary> Usage);

public sealed record MobileCreateSessionRequest(
    string WorkspaceId,
    string? Title = null,
    IReadOnlyList<string>? ParticipantHandles = null);

public sealed record MobileRenameSessionRequest(string Title);

public sealed record MobileSessionDetailResponse(
    MobileSessionDto? Session,
    ChatSessionSnapshot Snapshot);

public sealed record MobileSendMessageRequest(
    string PromptText,
    string? AgentHandle = null,
    string? InteractionMode = null,
    string? ModelOverride = null,
    string? ReasoningEffort = null,
    string? PermissionOverride = null);

public sealed record MobileApprovalRequest(bool Approved);

public sealed record MobileGitStatusResponse(
    string Branch,
    int Ahead,
    int Behind,
    IReadOnlyList<GitFileStatus> Files,
    IReadOnlyList<string> Branches);

public sealed record MobileGitCheckoutRequest(
    string WorkspaceId,
    string BranchName,
    bool CreateNew = false);
