using System.Net;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using OpenDevHub.Security;
using Xunit;

namespace OpenDevHub.Web.Tests;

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

    private static WebApplicationFactory<Program> CreateFactory() =>
        new WebApplicationFactory<Program>().WithWebHostBuilder(b => b.UseEnvironment("Testing"));
}
