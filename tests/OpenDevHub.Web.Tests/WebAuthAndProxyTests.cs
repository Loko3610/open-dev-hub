using System.Net;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using OpenDevHub.Security;
using Xunit;

namespace OpenDevHub.Web.Tests;

[Collection("WebHost")]
public sealed class WebAuthAndProxyTests : IDisposable
{
    private readonly string _tempDir = Path.Combine(Path.GetTempPath(), $"odh-web-test-{Guid.NewGuid():N}");

    public WebAuthAndProxyTests()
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

    [Theory]
    [InlineData("/vnc/")]
    [InlineData("/websockify")]
    [InlineData("/android/")]
    [InlineData("/ws/terminal?session=test")]
    [InlineData("/api/chat/uploads/test.png")]
    public async Task YarpProxyRoutes_RequireAuthentication(string route)
    {
        await using var factory = CreateFactory();
        using var client = factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });

        var resp = await client.GetAsync(route);

        Assert.Equal(HttpStatusCode.Redirect, resp.StatusCode);
        Assert.StartsWith("/login", resp.Headers.Location?.AbsolutePath, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task LoginAndLockEndpoints_UnlockAndRelockVaultWithSessionCookie()
    {
        await using var factory = CreateFactory();
        using var client = factory.CreateClient(new WebApplicationFactoryClientOptions
        {
            AllowAutoRedirect = false,
            HandleCookies = true
        });

        var loginPage = await client.GetAsync("/login");
        Assert.Equal(HttpStatusCode.OK, loginPage.StatusCode);

        var vault = factory.Services.GetRequiredService<MasterVaultService>();
        Assert.False(vault.IsUnlocked);

        using var form = new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["password"] = "IntegrationMaster!2027",
            ["rememberMe"] = "true"
        });
        var signIn = await client.PostAsync("/auth/login", form);
        Assert.Equal(HttpStatusCode.Redirect, signIn.StatusCode);
        Assert.Equal("/", signIn.Headers.Location?.OriginalString);
        Assert.True(vault.IsUnlocked);

        var lockResp = await client.PostAsync("/auth/lock", null);
        Assert.Equal(HttpStatusCode.Redirect, lockResp.StatusCode);
        Assert.False(vault.IsUnlocked);
    }

    [Fact]
    public void AgentActivityTracker_GroupsSubagentsUnderParentAndTracksCurrentProcess()
    {
        var tracker = new OpenDevHub.Web.Services.AgentActivityTracker();
        tracker.ApplyEvent(new OpenDevHub.Agents.AgentEvent(OpenDevHub.Agents.AgentEventKind.ToolCallStarted, "coder", ToolName: "write_file", ToolInput: "App.cs"));
        tracker.ApplyEvent(new OpenDevHub.Agents.AgentEvent(OpenDevHub.Agents.AgentEventKind.AgentHandoff, "coder", Text: "Audit diff", TargetAgentHandle: "reviewer"));
        tracker.ApplyEvent(new OpenDevHub.Agents.AgentEvent(OpenDevHub.Agents.AgentEventKind.ToolCallStarted, "reviewer", ToolName: "run_shell", ToolInput: "dotnet test", ParentAgentHandle: "coder"));

        var roots = tracker.RootAgents;
        var coder = Assert.Single(roots);
        Assert.Equal("coder", coder.Handle);
        var sub = Assert.Single(coder.Subagents);
        Assert.Equal("reviewer", sub.Handle);
        Assert.Equal("Running run_shell", sub.CurrentProcess);
    }

    [Fact]
    public void PtyTerminalService_SanitizesSessionNamesAgainstShellInjection()
    {
        var safe = OpenDevHub.Web.Services.PtyTerminalService.SanitizeSessionName("my-repo; rm -rf /");
        Assert.DoesNotContain(";", safe);
        Assert.DoesNotContain(" ", safe);
        Assert.DoesNotContain("/", safe);
    }

    [Fact]
    public void PtyTerminalService_CreatesBrowserShimsAndBoundedUrlSocketPath()
    {
        var shimDir = OpenDevHub.Web.Services.PtyTerminalService.EnsureBrowserShimDirectory();
        Assert.True(File.Exists(Path.Combine(shimDir, "odh-open-url")));
        Assert.True(File.Exists(Path.Combine(shimDir, "xdg-open")));
        var script = File.ReadAllText(Path.Combine(shimDir, "odh-open-url"));
        Assert.Contains("ODH_URL_SOCK", script);

        var sock = OpenDevHub.Web.Services.PtyTerminalService.BuildUrlSocketPath("odh-auth-cli-agy");
        Assert.True(sock.Length <= 96);
        Assert.EndsWith(".sock", sock);
    }

    [Fact]
    public async Task WorkspaceFileService_ListsReadsSaves_AndBlocksPathTraversal()
    {
        var ws = Path.Combine(_tempDir, "editor-ws");
        Directory.CreateDirectory(Path.Combine(ws, ".git"));
        Directory.CreateDirectory(Path.Combine(ws, "src"));
        await File.WriteAllTextAsync(Path.Combine(ws, "src", "App.cs"), "// v1");

        var svc = new OpenDevHub.Web.Services.WorkspaceFileService();
        var rootEntries = svc.ListEntries(ws);
        var src = Assert.Single(rootEntries);
        Assert.Equal("src", src.Name);
        Assert.True(src.IsDirectory);

        Assert.Equal("// v1", await svc.ReadTextAsync(ws, "src/App.cs"));
        await svc.SaveTextAsync(ws, "src/App.cs", "// v2");
        Assert.Equal("// v2", await svc.ReadTextAsync(ws, "src/App.cs"));

        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => svc.ReadTextAsync(ws, "../outside.txt"));
    }

    [Fact]
    public void ChatMessageFormatter_RendersSafeMarkdownAndParsesChoicesAndHtmlMockups()
    {
        const string sample = """
            **Bold** and `code` and <script>alert(1)</script>

            ```choices
            {"questions":[{"question":"Layout?","multi":false,"options":["Compact","Expanded"]}]}
            ```

            ```html
            <!doctype html><html><body>Hi</body></html>
            ```
            """;

        var segs = OpenDevHub.Web.Services.ChatMessageFormatter.ParseSegments(sample);
        Assert.Equal(3, segs.Count);

        Assert.Equal(OpenDevHub.Web.Services.ChatSegmentKind.Markdown, segs[0].Kind);
        Assert.Contains("<strong>Bold</strong>", segs[0].Content);
        Assert.Contains("<code class=\"odh-md-code\">code</code>", segs[0].Content);
        Assert.DoesNotContain("<script>", segs[0].Content);

        Assert.Equal(OpenDevHub.Web.Services.ChatSegmentKind.Choices, segs[1].Kind);
        var q = Assert.Single(segs[1].Questions!);
        Assert.Equal("Layout?", q.Question);
        Assert.Equal(["Compact", "Expanded"], q.Options);

        Assert.Equal(OpenDevHub.Web.Services.ChatSegmentKind.HtmlMockup, segs[2].Kind);
        Assert.Contains("<!doctype html>", segs[2].Content);
    }

    [Fact]
    public async Task ChatUploadsEndpoint_SavesAndServesImagesAfterLogin()
    {
        await using var factory = CreateFactory();
        using var client = factory.CreateClient(new WebApplicationFactoryClientOptions
        {
            AllowAutoRedirect = false,
            HandleCookies = true
        });

        using var loginForm = new FormUrlEncodedContent(new Dictionary<string, string> { ["password"] = "UploadTest!2027" });
        var signIn = await client.PostAsync("/auth/login", loginForm);
        Assert.Equal(HttpStatusCode.Redirect, signIn.StatusCode);

        using var multipart = new MultipartFormDataContent();
        var pngBytes = new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A };
        var fileContent = new ByteArrayContent(pngBytes);
        fileContent.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("image/png");
        multipart.Add(fileContent, "file", "screenshot.png");

        var uploadResp = await client.PostAsync("/api/chat/uploads", multipart);
        Assert.Equal(HttpStatusCode.OK, uploadResp.StatusCode);

        using var doc = System.Text.Json.JsonDocument.Parse(await uploadResp.Content.ReadAsStringAsync());
        var url = doc.RootElement.GetProperty("url").GetString()!;
        var savedPath = doc.RootElement.GetProperty("path").GetString()!;
        Assert.True(File.Exists(savedPath));

        var fetchResp = await client.GetAsync(url);
        Assert.Equal(HttpStatusCode.OK, fetchResp.StatusCode);
        Assert.Equal("image/png", fetchResp.Content.Headers.ContentType?.MediaType);
        Assert.Equal(pngBytes, await fetchResp.Content.ReadAsByteArrayAsync());
    }

    [Theory]
    [InlineData("", OpenDevHub.Web.Services.HubMainTab.Chat)]
    [InlineData("/", OpenDevHub.Web.Services.HubMainTab.Chat)]
    [InlineData("/?foo=bar", OpenDevHub.Web.Services.HubMainTab.Chat)]
    [InlineData("git", OpenDevHub.Web.Services.HubMainTab.Git)]
    [InlineData("/git/", OpenDevHub.Web.Services.HubMainTab.Git)]
    [InlineData("terminal", OpenDevHub.Web.Services.HubMainTab.Terminal)]
    [InlineData("terminal?tab=2#top", OpenDevHub.Web.Services.HubMainTab.Terminal)]
    [InlineData("editor", OpenDevHub.Web.Services.HubMainTab.Editor)]
    [InlineData("desktop", OpenDevHub.Web.Services.HubMainTab.Desktop)]
    [InlineData("settings", OpenDevHub.Web.Services.HubMainTab.Settings)]
    [InlineData("SETTINGS", OpenDevHub.Web.Services.HubMainTab.Settings)]
    public void HubSessionState_ResolvesMainTabRoutes(string path, OpenDevHub.Web.Services.HubMainTab expected)
    {
        Assert.Equal(expected, OpenDevHub.Web.Services.HubSessionState.ResolveMainTab(path));
    }

    [Theory]
    [InlineData("login")]
    [InlineData("unknown/page")]
    [InlineData("settings/advanced")]
    public void HubSessionState_ReturnsNullForNonMainTabRoutes(string path)
    {
        Assert.Null(OpenDevHub.Web.Services.HubSessionState.ResolveMainTab(path));
    }

    [Fact]
    public void ChatTimelineGrouper_KeepsFiveOrFewerToolCallsExpanded_AndCondensesMoreThanFive()
    {
        var fiveTools = Enumerable.Range(1, 5)
            .Select(i => new OpenDevHub.Agents.AgentEvent(
                OpenDevHub.Agents.AgentEventKind.ToolCallStarted,
                "agy",
                ToolName: "read_file",
                ToolInput: $"{{\"Path\":\"/repo/File{i}.cs\"}}"))
            .ToList();

        var ungrouped = OpenDevHub.Web.Services.ChatTimelineGrouper.Group(fiveTools);
        Assert.Equal(5, ungrouped.Count);
        Assert.All(ungrouped, e => Assert.False(e.IsToolGroup));

        var mixed = new List<OpenDevHub.Agents.AgentEvent>
        {
            new(OpenDevHub.Agents.AgentEventKind.TextDelta, "user", "Check the repo"),
            new(OpenDevHub.Agents.AgentEventKind.ToolCallStarted, "agy", ToolName: "run_command", ToolInput: "{\"CommandLine\":\"git status\"}"),
            new(OpenDevHub.Agents.AgentEventKind.ToolCallStarted, "agy", ToolName: "run_command", ToolInput: "{\"CommandLine\":\"find src\"}"),
            new(OpenDevHub.Agents.AgentEventKind.ToolCallStarted, "agy", ToolName: "read_file", ToolInput: "{\"Path\":\"Editor.razor\"}"),
            new(OpenDevHub.Agents.AgentEventKind.ToolCallStarted, "agy", ToolName: "read_file", ToolInput: "{\"Path\":\"Chat.razor\"}"),
            new(OpenDevHub.Agents.AgentEventKind.ToolCallStarted, "agy", ToolName: "read_file", ToolInput: "{\"Path\":\"obsidian.css\"}"),
            new(OpenDevHub.Agents.AgentEventKind.ToolCallStarted, "agy", ToolName: "read_file", ToolInput: "{\"Path\":\"MainLayout.razor\"}"),
            new(OpenDevHub.Agents.AgentEventKind.ToolCallStarted, "agy", ToolName: "update_steps", ToolInput: "{\"steps\":[{\"title\":\"Inspect\",\"status\":\"done\"}]}"),
            new(OpenDevHub.Agents.AgentEventKind.TextDelta, "agy", "Done inspecting.")
        };

        var grouped = OpenDevHub.Web.Services.ChatTimelineGrouper.Group(mixed);
        Assert.Equal(4, grouped.Count);
        Assert.False(grouped[0].IsToolGroup);
        Assert.True(grouped[1].IsToolGroup);
        Assert.Equal(1, grouped[1].StartIndex);
        Assert.Equal(6, grouped[1].ToolGroup!.Count);
        Assert.Equal("2 ran, 4 read", OpenDevHub.Web.Services.ChatTimelineGrouper.FormatToolGroupBreakdown(grouped[1].ToolGroup!));
        Assert.False(grouped[2].IsToolGroup); // update_steps stays a standalone plan card
        Assert.False(grouped[3].IsToolGroup);
    }

    [Fact]
    public void ChatTimelineGrouper_UpdatesPreviousPlanStepsCardInPlaceWithinTurn()
    {
        const string stepsV1 = """{"steps":[{"title":"Step 1","status":"in_progress"},{"title":"Step 2","status":"pending"}]}""";
        const string stepsV2 = """{"steps":[{"title":"Step 1","status":"done"},{"title":"Step 2","status":"in_progress"}]}""";
        const string stepsV3 = """{"steps":[{"title":"Step 1","status":"done"},{"title":"Step 2","status":"done"}]}""";
        const string otherAgentSteps = """{"steps":[{"title":"Peer step","status":"in_progress"}]}""";
        const string nextTurnSteps = """{"steps":[{"title":"Next turn","status":"in_progress"}]}""";

        var timeline = new List<OpenDevHub.Agents.AgentEvent>
        {
            new(OpenDevHub.Agents.AgentEventKind.TextDelta, "user", "First request"),
            new(OpenDevHub.Agents.AgentEventKind.ToolCallStarted, "agy", ToolName: "update_steps", ToolInput: stepsV1),
            new(OpenDevHub.Agents.AgentEventKind.ToolCallStarted, "agy", ToolName: "edit_file", ToolInput: "{\"Path\":\"A.cs\"}"),
            new(OpenDevHub.Agents.AgentEventKind.ToolCallStarted, "agy", ToolName: "edit_file", ToolInput: "{\"Path\":\"B.cs\"}"),
            new(OpenDevHub.Agents.AgentEventKind.ToolCallStarted, "agy", ToolName: "update_steps", ToolInput: stepsV2),
            new(OpenDevHub.Agents.AgentEventKind.ToolCallStarted, "agy", ToolName: "edit_file", ToolInput: "{\"Path\":\"C.cs\"}"),
            new(OpenDevHub.Agents.AgentEventKind.ToolCallStarted, "agy", ToolName: "edit_file", ToolInput: "{\"Path\":\"D.cs\"}"),
            new(OpenDevHub.Agents.AgentEventKind.ToolCallStarted, "agy", ToolName: "edit_file", ToolInput: "{\"Path\":\"E.cs\"}"),
            new(OpenDevHub.Agents.AgentEventKind.ToolCallStarted, "agy", ToolName: "edit_file", ToolInput: "{\"Path\":\"F.cs\"}"),
            new(OpenDevHub.Agents.AgentEventKind.ToolCallStarted, "agy", ToolName: "update_steps", ToolInput: stepsV3),
            new(OpenDevHub.Agents.AgentEventKind.ToolCallStarted, "opencode", ToolName: "update_steps", ToolInput: otherAgentSteps),
            new(OpenDevHub.Agents.AgentEventKind.TextDelta, "agy", "All done."),
            new(OpenDevHub.Agents.AgentEventKind.TextDelta, "user", "Second request"),
            new(OpenDevHub.Agents.AgentEventKind.ToolCallStarted, "agy", ToolName: "update_steps", ToolInput: nextTurnSteps)
        };

        var grouped = OpenDevHub.Web.Services.ChatTimelineGrouper.Group(timeline);

        // Expected entries:
        // 0: user ("First request")
        // 1: agy plan card (StartIndex=1, updated in place to stepsV3)
        // 2: tool group of 6 edits (A..F stayed contiguous across the in-place update_steps)
        // 3: opencode plan card (distinct agent handle)
        // 4: agy text ("All done.")
        // 5: user ("Second request")
        // 6: agy plan card for new turn (nextTurnSteps)
        Assert.Equal(7, grouped.Count);

        Assert.Equal(1, grouped[1].StartIndex);
        Assert.Equal(stepsV3, grouped[1].Event?.ToolInput);

        Assert.True(grouped[2].IsToolGroup);
        Assert.Equal(6, grouped[2].ToolGroup!.Count);

        Assert.Equal("opencode", grouped[3].Event?.AgentHandle);
        Assert.Equal(otherAgentSteps, grouped[3].Event?.ToolInput);

        Assert.Equal("user", grouped[5].Event?.AgentHandle);
        Assert.Equal(nextTurnSteps, grouped[6].Event?.ToolInput);
    }

    [Fact]
    public void ChatTimelineGrouper_FormatsLiveActivityAndElapsedDuration()
    {
        var readEvt = new OpenDevHub.Agents.AgentEvent(
            OpenDevHub.Agents.AgentEventKind.ToolCallStarted,
            "agy",
            ToolName: "read_file",
            ToolInput: "{\"Path\":\"/repo/Chat.razor\"}");
        Assert.Equal("@agy · Reading Chat.razor…", OpenDevHub.Web.Services.ChatTimelineGrouper.FormatLiveActivity(readEvt));

        var handoffEvt = new OpenDevHub.Agents.AgentEvent(
            OpenDevHub.Agents.AgentEventKind.AgentHandoff,
            "agy",
            Text: "Audit",
            TargetAgentHandle: "opencode");
        Assert.Equal("Handing off to @opencode…", OpenDevHub.Web.Services.ChatTimelineGrouper.FormatLiveActivity(handoffEvt));

        var textEvt = new OpenDevHub.Agents.AgentEvent(OpenDevHub.Agents.AgentEventKind.TextDelta, "agy", "Hi");
        Assert.Equal("@agy · Responding…", OpenDevHub.Web.Services.ChatTimelineGrouper.FormatLiveActivity(textEvt));

        Assert.Equal("0s", OpenDevHub.Web.Services.ChatTimelineGrouper.FormatElapsed(TimeSpan.Zero));
        Assert.Equal("7s", OpenDevHub.Web.Services.ChatTimelineGrouper.FormatElapsed(TimeSpan.FromSeconds(7)));
        Assert.Equal("2m 05s", OpenDevHub.Web.Services.ChatTimelineGrouper.FormatElapsed(TimeSpan.FromSeconds(125)));
        Assert.Equal("1h 03m", OpenDevHub.Web.Services.ChatTimelineGrouper.FormatElapsed(TimeSpan.FromMinutes(63)));
    }

    [Fact]
    public async Task ChatSessionManager_SegregatesTimelinesRunningStateAndCancellationAcrossSessions()
    {
        var store = new OpenDevHub.Agents.AgentStore(Path.Combine(_tempDir, "chat-segregation.db"));
        var profile = new OpenDevHub.Agents.AgentProfile("c1", "coder", "Coder", OpenDevHub.Agents.AgentDriverKind.OpenAiCompatible, "gpt-5");
        await store.SaveProfileAsync(profile);

        var sessionA = await store.CreateSessionAsync("general", "Session A", ["coder"]);
        var sessionB = await store.CreateSessionAsync("general", "Session B", ["coder"]);

        var gateA = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var enteredA = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var gateB = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var enteredB = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var driver = new GatedTestDriver(async (ctx, ct) =>
        {
            if (ctx.Session.Id == sessionA.Id)
            {
                enteredA.TrySetResult();
                await gateA.Task.WaitAsync(ct);
            }
            else if (ctx.Session.Id == sessionB.Id)
            {
                enteredB.TrySetResult();
                await gateB.Task.WaitAsync(ct);
            }

            return
            [
                new OpenDevHub.Agents.AgentEvent(OpenDevHub.Agents.AgentEventKind.TextDelta, "coder", $"Response for {ctx.Session.Title}"),
                new OpenDevHub.Agents.AgentEvent(OpenDevHub.Agents.AgentEventKind.Completed, "coder")
            ];
        });

        var orchestrator = new OpenDevHub.Agents.AgentOrchestrator(store, [driver]);
        var manager = new OpenDevHub.Web.Services.ChatSessionManager(store, orchestrator);

        var doneA = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var doneB = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        manager.SessionLifecycleChanged += sid =>
        {
            if (sid == sessionA.Id && !manager.IsSessionRunning(sessionA.Id)) doneA.TrySetResult();
            if (sid == sessionB.Id && !manager.IsSessionRunning(sessionB.Id)) doneB.TrySetResult();
        };

        // Start turn in Session A
        Assert.True(manager.StartTurn(new OpenDevHub.Web.Services.ChatTurnRequest(
            sessionA.Id, _tempDir, "Task A", "coder", "coder", "Coder",
            OpenDevHub.Agents.AgentInteractionMode.Chat, null, null,
            OpenDevHub.Agents.ToolApprovalPolicy.AutoApprove, [profile])));

        await enteredA.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True(manager.IsSessionRunning(sessionA.Id));
        Assert.False(manager.IsSessionRunning(sessionB.Id));

        // Switch to Session B while Session A is running: Session B is idle and usable
        var runtimeB = await manager.EnsureLoadedAsync(sessionB.Id, [profile]);
        Assert.False(runtimeB.GetSnapshot().IsRunning);
        Assert.Empty(runtimeB.GetSnapshot().Timeline);

        // Start turn in Session B concurrently
        Assert.True(manager.StartTurn(new OpenDevHub.Web.Services.ChatTurnRequest(
            sessionB.Id, _tempDir, "Task B", "coder", "coder", "Coder",
            OpenDevHub.Agents.AgentInteractionMode.Chat, null, null,
            OpenDevHub.Agents.ToolApprovalPolicy.AutoApprove, [profile])));

        await enteredB.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True(manager.IsSessionRunning(sessionA.Id));
        Assert.True(manager.IsSessionRunning(sessionB.Id));

        // Cancel Session A only: Session B must keep running and finish normally
        manager.CancelTurn(sessionA.Id);
        await doneA.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.False(manager.IsSessionRunning(sessionA.Id));
        Assert.True(manager.IsSessionRunning(sessionB.Id));

        // Release Session B and verify segregated timelines
        gateB.TrySetResult();
        await doneB.Task.WaitAsync(TimeSpan.FromSeconds(5));

        var snapA = manager.GetOrCreate(sessionA.Id).GetSnapshot();
        var snapB = manager.GetOrCreate(sessionB.Id).GetSnapshot();

        Assert.Contains(snapA.Timeline, e => e.AgentHandle == "user" && e.Text == "Task A");
        Assert.Contains(snapA.Timeline, e => e.Kind == OpenDevHub.Agents.AgentEventKind.Error && e.Text == "Stopped by user.");
        Assert.DoesNotContain(snapA.Timeline, e => e.Text?.Contains("Task B") == true || e.Text?.Contains("Session B") == true);

        Assert.Contains(snapB.Timeline, e => e.AgentHandle == "user" && e.Text == "Task B");
        Assert.Contains(snapB.Timeline, e => e.AgentHandle == "coder" && e.Text == "Response for Session B");
        Assert.DoesNotContain(snapB.Timeline, e => e.Text?.Contains("Task A") == true || e.Text?.Contains("Stopped by user.") == true);
    }

    [Fact]
    public async Task ChatSessionManager_TracksPerSessionConsoleTabs_OnlyUserOpenedAndNotClosed()
    {
        var dbPath = Path.Combine(_tempDir, "console-tabs.db");
        var store = new OpenDevHub.Agents.AgentStore(dbPath);
        var profile = new OpenDevHub.Agents.AgentProfile("a1", "agy", "Agy", OpenDevHub.Agents.AgentDriverKind.CliWrapper, "default");
        await store.SaveProfileAsync(profile);

        var sessionA = await store.CreateSessionAsync("ws-console", "Android & Dotnet Build", ["agy"]);
        var sessionB = await store.CreateSessionAsync("ws-console", "Other Session", ["agy"]);

        var driver = new GatedTestDriver((ctx, _) =>
        {
            if (ctx.Session.Id == sessionA.Id)
            {
                return Task.FromResult<IEnumerable<OpenDevHub.Agents.AgentEvent>>(
                [
                    new OpenDevHub.Agents.AgentEvent(OpenDevHub.Agents.AgentEventKind.ToolCallStarted, "agy", ToolName: "run_command", ToolInput: "{\"CommandLine\":\"dotnet build\",\"toolSummary\":\"Dotnet build\"}", ToolCallId: "step-1:run_command"),
                    new OpenDevHub.Agents.AgentEvent(OpenDevHub.Agents.AgentEventKind.ToolOutputDelta, "agy", Text: "Restoring packages...\n", ToolName: "run_command", ToolCallId: "step-1:run_command"),
                    new OpenDevHub.Agents.AgentEvent(OpenDevHub.Agents.AgentEventKind.ToolCallCompleted, "agy", Text: "Command exited with code 0.\n\nCommand output:\nBuild succeeded.", ToolName: "run_command", ToolCallId: "step-1:run_command"),
                    new OpenDevHub.Agents.AgentEvent(OpenDevHub.Agents.AgentEventKind.ToolCallStarted, "agy", ToolName: "run_command", ToolInput: "{\"CommandLine\":\"./gradlew assembleDebug\",\"toolSummary\":\"Android build\"}", ToolCallId: "step-2:run_command"),
                    new OpenDevHub.Agents.AgentEvent(OpenDevHub.Agents.AgentEventKind.ToolCallCompleted, "agy", Text: "Command exited with code 1.\n\nCommand output:\nBUILD FAILED", ToolName: "run_command", IsError: true, ToolCallId: "step-2:run_command"),
                    new OpenDevHub.Agents.AgentEvent(OpenDevHub.Agents.AgentEventKind.Completed, "agy")
                ]);
            }

            return Task.FromResult<IEnumerable<OpenDevHub.Agents.AgentEvent>>(
            [
                new OpenDevHub.Agents.AgentEvent(OpenDevHub.Agents.AgentEventKind.TextDelta, "agy", "No terminal here"),
                new OpenDevHub.Agents.AgentEvent(OpenDevHub.Agents.AgentEventKind.Completed, "agy")
            ]);
        });

        var orchestrator = new OpenDevHub.Agents.AgentOrchestrator(store, [driver]);
        var manager = new OpenDevHub.Web.Services.ChatSessionManager(store, orchestrator);

        var doneA = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        manager.SessionLifecycleChanged += sid =>
        {
            if (sid == sessionA.Id && !manager.IsSessionRunning(sessionA.Id)) doneA.TrySetResult();
        };

        Assert.True(manager.StartTurn(new OpenDevHub.Web.Services.ChatTurnRequest(
            sessionA.Id, _tempDir, "Run builds", "agy", "agy", "Agy",
            OpenDevHub.Agents.AgentInteractionMode.Chat, null, null,
            OpenDevHub.Agents.ToolApprovalPolicy.AutoApprove, [profile])));
        await doneA.Task.WaitAsync(TimeSpan.FromSeconds(5));

        var snapA = manager.GetOrCreate(sessionA.Id).GetSnapshot();
        Assert.Equal(2, snapA.Terminals.Count);
        Assert.Equal("Dotnet build", snapA.Terminals[0].Title);
        Assert.Equal(OpenDevHub.Web.Services.TerminalProcessStatus.Completed, snapA.Terminals[0].Status);
        Assert.Equal(0, snapA.Terminals[0].ExitCode);
        Assert.Equal("Android build", snapA.Terminals[1].Title);
        Assert.Equal(OpenDevHub.Web.Services.TerminalProcessStatus.Failed, snapA.Terminals[1].Status);
        Assert.Equal(1, snapA.Terminals[1].ExitCode);

        // Terminals never auto-open until clicked by the user
        Assert.Empty(snapA.OpenTerminalIds);
        Assert.Null(snapA.ActiveTerminalId);

        // User opens first terminal -> console opens with only that tab
        var term1 = snapA.Terminals[0].Id;
        var term2 = snapA.Terminals[1].Id;
        manager.OpenTerminal(sessionA.Id, term1);
        snapA = manager.GetOrCreate(sessionA.Id).GetSnapshot();
        Assert.Equal([term1], snapA.OpenTerminalIds);
        Assert.Equal(term1, snapA.ActiveTerminalId);

        // User opens second terminal -> tabbed with both, active switches to second
        manager.OpenTerminal(sessionA.Id, term2);
        snapA = manager.GetOrCreate(sessionA.Id).GetSnapshot();
        Assert.Equal([term1, term2], snapA.OpenTerminalIds);
        Assert.Equal(term2, snapA.ActiveTerminalId);

        // Switching to Session B shows no open console
        var snapB = manager.GetOrCreate(sessionB.Id).GetSnapshot();
        Assert.Empty(snapB.Terminals);
        Assert.Empty(snapB.OpenTerminalIds);
        Assert.Null(snapB.ActiveTerminalId);

        // Closing term2 leaves only term1 open; returning to Session A preserves that exact state
        manager.CloseTerminal(sessionA.Id, term2);
        snapA = manager.GetOrCreate(sessionA.Id).GetSnapshot();
        Assert.Equal([term1], snapA.OpenTerminalIds);
        Assert.Equal(term1, snapA.ActiveTerminalId);

        // Closing the last tab closes the console completely
        manager.CloseTerminal(sessionA.Id, term1);
        snapA = manager.GetOrCreate(sessionA.Id).GetSnapshot();
        Assert.Empty(snapA.OpenTerminalIds);
        Assert.Null(snapA.ActiveTerminalId);
    }

    private sealed class GatedTestDriver(
        Func<OpenDevHub.Agents.AgentTurnContext, CancellationToken, Task<IEnumerable<OpenDevHub.Agents.AgentEvent>>> factory)
        : OpenDevHub.Agents.IAgentDriver
    {
        public bool CanHandle(OpenDevHub.Agents.AgentDriverKind kind) => true;

        public async IAsyncEnumerable<OpenDevHub.Agents.AgentEvent> RunTurnAsync(
            OpenDevHub.Agents.AgentTurnContext context,
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            var events = await factory(context, cancellationToken);
            foreach (var evt in events)
                yield return evt;
        }
    }

    private static WebApplicationFactory<Program> CreateFactory() =>
        new WebApplicationFactory<Program>().WithWebHostBuilder(b => b.UseEnvironment("Testing"));
}
