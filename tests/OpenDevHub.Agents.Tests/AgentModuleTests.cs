using System.Net;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using OpenDevHub.Agents;
using Xunit;

namespace OpenDevHub.Agents.Tests;

public sealed class AgentModuleTests : IDisposable
{
    private readonly string _tempDir = Path.Combine(Path.GetTempPath(), $"odh-agents-test-{Guid.NewGuid():N}");

    public AgentModuleTests() => Directory.CreateDirectory(_tempDir);

    public void Dispose()
    {
        try { Directory.Delete(_tempDir, recursive: true); } catch { /* best-effort */ }
    }

    [Fact]
    public void CliPresets_IncludeAllRequestedAgentsAndCustomTemplate()
    {
        var ids = CliAgentPresets.All.Select(p => p.Id).ToHashSet();
        Assert.Contains("claude", ids);
        Assert.Contains("gemini", ids);
        Assert.Contains("codex", ids);
        Assert.Contains("agy", ids);
        Assert.Contains("opencode", ids);
        Assert.Contains("aider", ids);
        Assert.Contains("custom", ids);
    }

    [Fact]
    public async Task WorkspaceToolExecutor_EnforcesContainmentAndApprovalPolicies()
    {
        var ws = Path.Combine(_tempDir, "repo");
        Directory.CreateDirectory(ws);
        await File.WriteAllTextAsync(Path.Combine(ws, "readme.txt"), "hello world");

        var executor = new WorkspaceToolExecutor();
        var readOnlyAgent = new AgentProfile("a1", "reader", "Reader", AgentDriverKind.LocalOllama, "qwen", ApprovalPolicy: ToolApprovalPolicy.ReadOnly);
        var askAgent = new AgentProfile("a2", "coder", "Coder", AgentDriverKind.LocalOllama, "qwen", ApprovalPolicy: ToolApprovalPolicy.AskOnWriteAndShell);

        // Path traversal blocked
        var escapeRes = await executor.ExecuteAsync(ws, readOnlyAgent, "read_file", Parse("""{"path":"../secret.txt"}"""), null);
        Assert.False(escapeRes.Succeeded);
        Assert.Contains("escapes", escapeRes.Output);

        // Read allowed under ReadOnly
        var readRes = await executor.ExecuteAsync(ws, readOnlyAgent, "read_file", Parse("""{"path":"readme.txt"}"""), null);
        Assert.True(readRes.Succeeded);
        Assert.Equal("hello world", readRes.Output);

        // Write denied under ReadOnly
        var roWrite = await executor.ExecuteAsync(ws, readOnlyAgent, "write_file", Parse("""{"path":"new.txt","content":"x"}"""), null);
        Assert.False(roWrite.Succeeded);

        // AskOnWriteAndShell respects callback deny then approve
        var denied = await executor.ExecuteAsync(ws, askAgent, "write_file", Parse("""{"path":"new.txt","content":"x"}"""), (_, _) => Task.FromResult(false));
        Assert.False(denied.Succeeded);
        Assert.False(File.Exists(Path.Combine(ws, "new.txt")));

        var approved = await executor.ExecuteAsync(ws, askAgent, "write_file", Parse("""{"path":"new.txt","content":"ok"}"""), (_, _) => Task.FromResult(true));
        Assert.True(approved.Succeeded);
        Assert.Equal("ok", await File.ReadAllTextAsync(Path.Combine(ws, "new.txt")));
    }

    [Fact]
    public async Task OpenAiCompatibleDriver_ExecutesToolLoopAndDiscoversOllamaModels()
    {
        var ws = Path.Combine(_tempDir, "ws-tool");
        Directory.CreateDirectory(ws);
        await File.WriteAllTextAsync(Path.Combine(ws, "version.txt"), "1.2.3");

        const string toolCallResp = """
            {
              "choices": [{
                "message": {
                  "role": "assistant",
                  "content": null,
                  "tool_calls": [{
                    "id": "call_1",
                    "type": "function",
                    "function": { "name": "read_file", "arguments": "{\"path\":\"version.txt\"}" }
                  }]
                }
              }]
            }
            """;

        const string finalResp = """
            {
              "choices": [{
                "message": { "role": "assistant", "content": "The version is 1.2.3." }
              }]
            }
            """;

        const string ollamaTags = """{"models":[{"name":"qwen2.5-coder:14b"},{"name":"llama3.2:latest"}]}""";

        using var http = new HttpClient(new QueueHttpHandler([toolCallResp, finalResp, ollamaTags]));
        var driver = new OpenAiCompatibleAgentDriver(http, new WorkspaceToolExecutor());
        var profile = new AgentProfile("p1", "local", "Local Qwen", AgentDriverKind.LocalOllama, "qwen2.5-coder:14b");
        var session = new AgentSession("s1", "ws1", "Test", ["local"], null, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow);

        var events = new List<AgentEvent>();
        await foreach (var evt in driver.RunTurnAsync(new AgentTurnContext(session, profile, ws, "What version?", [], [profile])))
            events.Add(evt);

        Assert.Contains(events, e => e.Kind == AgentEventKind.ToolCallStarted && e.ToolName == "read_file");
        Assert.Contains(events, e => e.Kind == AgentEventKind.ToolCallCompleted && e.Text == "1.2.3");
        Assert.Contains(events, e => e.Kind == AgentEventKind.TextDelta && e.Text == "The version is 1.2.3.");
        Assert.Contains(events, e => e.Kind == AgentEventKind.Completed);

        var models = await driver.DiscoverLocalModelsAsync();
        Assert.Equal(["qwen2.5-coder:14b", "llama3.2:latest"], models);
    }

    [Fact]
    public async Task AgentOrchestrator_RoutesHandoffsAndStopsInfinitePingPong()
    {
        var dbPath = Path.Combine(_tempDir, "agents.db");
        var store = new AgentStore(dbPath);

        var coder = new AgentProfile("c1", "coder", "Coder", AgentDriverKind.OpenAiCompatible, "gpt-5", IsCoordinator: true);
        var reviewer = new AgentProfile("r1", "reviewer", "Reviewer", AgentDriverKind.LocalOllama, "qwen");
        await store.SaveProfileAsync(coder);
        await store.SaveProfileAsync(reviewer);

        var session = await store.CreateSessionAsync("ws1", "Multi-Agent Review", ["coder", "reviewer"]);

        // Fake driver where coder always hands off to reviewer and reviewer always hands off back to coder
        var pingPongDriver = new DelegateDriver(ctx =>
        {
            var next = ctx.Agent.Handle == "coder" ? "reviewer" : "coder";
            return
            [
                new AgentEvent(AgentEventKind.TextDelta, ctx.Agent.Handle, $"Reply from {ctx.Agent.Handle}"),
                new AgentEvent(AgentEventKind.AgentHandoff, ctx.Agent.Handle, Text: "Please check this", TargetAgentHandle: next),
                new AgentEvent(AgentEventKind.Completed, ctx.Agent.Handle)
            ];
        });

        var orchestrator = new AgentOrchestrator(store, [pingPongDriver]) { MaxInterAgentHops = 2 };

        var events = new List<AgentEvent>();
        await foreach (var evt in orchestrator.SendUserMessageAsync(session.Id, _tempDir, "Build and review feature"))
            events.Add(evt);

        Assert.Contains(events, e => e.AgentHandle == "coder" && e.Kind == AgentEventKind.AgentHandoff && e.TargetAgentHandle == "reviewer");
        Assert.Contains(events, e => e.AgentHandle == "reviewer" && e.ParentAgentHandle == "coder" && e.Kind == AgentEventKind.AgentHandoff && e.TargetAgentHandle == "coder");
        Assert.Contains(events, e => e.Kind == AgentEventKind.Error && e.Text!.Contains("max hops limit (2)"));

        var savedMessages = await store.GetMessagesAsync(session.Id);
        Assert.True(savedMessages.Count >= 4);
    }

    [Fact]
    public async Task AgentOrchestrator_PlanMode_ForcesReadOnlyPolicy()
    {
        var dbPath = Path.Combine(_tempDir, "plan-mode.db");
        var store = new AgentStore(dbPath);
        await store.SaveProfileAsync(new AgentProfile("c1", "coder", "Coder", AgentDriverKind.OpenAiCompatible, "gpt-5", ApprovalPolicy: ToolApprovalPolicy.AutoApprove));
        var session = await store.CreateSessionAsync("ws1", "Plan Test", ["coder"]);

        ToolApprovalPolicy? observedPolicy = null;
        string? observedSystemPrompt = null;
        var inspectorDriver = new DelegateDriver(ctx =>
        {
            observedPolicy = ctx.Agent.ApprovalPolicy;
            observedSystemPrompt = ctx.Agent.SystemPrompt;
            return [new AgentEvent(AgentEventKind.Completed, ctx.Agent.Handle)];
        });

        var orchestrator = new AgentOrchestrator(store, [inspectorDriver]);
        await foreach (var _ in orchestrator.SendUserMessageAsync(session.Id, _tempDir, "Plan auth refactor", interactionMode: AgentInteractionMode.Plan)) { }

        Assert.Equal(ToolApprovalPolicy.ReadOnly, observedPolicy);
        Assert.Contains("[PLAN MODE]", observedSystemPrompt);

        Assert.True(await store.DeleteProfileAsync("c1"));
        Assert.Empty(await store.ListProfilesAsync());
    }

    [Fact]
    public async Task AgentStore_GroupsSessionsByGeneralAndProject_AndAggregatesProviderUsage()
    {
        var dbPath = Path.Combine(_tempDir, "usage-sessions.db");
        var store = new AgentStore(dbPath);

        await store.CreateSessionAsync("general", "Quick scratch question", ["coder"]);
        await store.CreateSessionAsync("loko3610/open-dev-hub", "Refactor auth", ["coder", "reviewer"]);
        await store.CreateSessionAsync("loko3610/open-dev-hub", "Add PTY", ["coder"]);

        var allSessions = await store.ListSessionsAsync();
        Assert.Equal(3, allSessions.Count);
        Assert.Single(await store.ListSessionsAsync("general"));
        Assert.Equal(2, (await store.ListSessionsAsync("loko3610/open-dev-hub")).Count);

        await store.RecordUsageAsync("anthropic", "claude-sonnet-4-5", 1200, 400, 0.012m);
        await store.RecordUsageAsync("anthropic", "claude-sonnet-4-5", 800, 200, 0.008m);
        await store.RecordUsageAsync("ollama", "qwen2.5-coder:14b", 3000, 900, 0m);

        var summaries = await store.GetProviderUsageSummariesAsync();
        Assert.Equal(2, summaries.Count);

        var anthropic = summaries.Single(s => s.ProviderKey == "anthropic");
        Assert.Equal(2000, anthropic.InputTokens);
        Assert.Equal(600, anthropic.OutputTokens);
        Assert.Equal(2, anthropic.RequestCount);
        Assert.Equal(0.020m, anthropic.EstimatedCostUsd);
    }

    [Fact]
    public void CliWrapperAgentDriver_BuildArguments_PassesModelReasoningAndPlanMode()
    {
        var session = new AgentSession("s1", "ws1", "Test", ["agy"], null, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow);
        var agyPreset = CliAgentPresets.Find("agy")!;

        var agyProfile = new AgentProfile("a1", "agy", "Agy", AgentDriverKind.CliWrapper, "gemini-4-neon-medium", CliPresetId: "agy");
        var agyCtx = new AgentTurnContext(session, agyProfile, _tempDir, "Refactor auth", [], [agyProfile], InteractionMode: AgentInteractionMode.Plan, ReasoningEffort: "XHigh");
        var agyArgs = CliWrapperAgentDriver.BuildArguments(agyCtx, agyPreset);
        Assert.Equal(["--output-format", "stream-json", "--model", "gemini-4-neon-xhigh", "--mode", "plan", "-p", "Refactor auth"], agyArgs);

        // Legacy display name "Gemini Neon" maps to real agy model ID without --effort
        var legacyProfile = agyProfile with { ModelOrCommand = "Gemini Neon" };
        var legacyArgs = CliWrapperAgentDriver.BuildArguments(agyCtx with { Agent = legacyProfile, InteractionMode = AgentInteractionMode.Chat, ReasoningEffort = "Medium" }, agyPreset);
        Assert.Equal(["--output-format", "stream-json", "--model", "gemini-4-neon-medium", "--mode", "accept-edits", "-p", "Refactor auth"], legacyArgs);

        // Default placeholder model with AskOnWriteAndShell passes --mode accept-edits
        var defaultProfile = agyProfile with { ModelOrCommand = ProviderModelCatalog.AgyDefaultModelLabel };
        var defaultArgs = CliWrapperAgentDriver.BuildArguments(agyCtx with { Agent = defaultProfile, InteractionMode = AgentInteractionMode.Chat, ReasoningEffort = "Off" }, agyPreset);
        Assert.Equal(["--output-format", "stream-json", "--mode", "accept-edits", "-p", "Refactor auth"], defaultArgs);

        // AutoApprove passes --dangerously-skip-permissions for agy
        var fullAccessProfile = defaultProfile with { ApprovalPolicy = ToolApprovalPolicy.AutoApprove };
        var fullArgs = CliWrapperAgentDriver.BuildArguments(agyCtx with { Agent = fullAccessProfile, InteractionMode = AgentInteractionMode.Chat, ReasoningEffort = "Off" }, agyPreset);
        Assert.Equal(["--output-format", "stream-json", "--dangerously-skip-permissions", "-p", "Refactor auth"], fullArgs);

        // Custom template expands {model}, {reasoning}, and {prompt}
        var customProfile = agyProfile with { CliArgsTemplate = "--run {model} --lvl {reasoning} --msg {prompt}" };
        var customArgs = CliWrapperAgentDriver.BuildArguments(agyCtx with { Agent = customProfile }, agyPreset);
        Assert.Equal(["--run", "gemini-4-neon-medium", "--lvl", "xhigh", "--msg", "Refactor auth"], customArgs);
    }

    [Fact]
    public void ProviderModelCatalog_ParsesAgyModelsAndUsageJson_AndAppliesDiscoveredOverrides()
    {
        const string tabModels = "gemini-4-neon-high\tGemini Neon (High)\nclaude-opus-5-5-medium\tClaude Opus 5.5 (Medium)\n";
        Assert.Equal(["gemini-4-neon-high", "claude-opus-5-5-medium"], ProviderModelCatalog.ParseAgyModelsOutput(tabModels));

        const string jsonModels = """{"models":[{"id":"gemini-4-neon-medium"},{"id":"gemini-helium-low"}]}""";
        Assert.Equal(["gemini-4-neon-medium", "gemini-helium-low"], ProviderModelCatalog.ParseAgyModelsOutput(jsonModels));

        try
        {
            ProviderModelCatalog.SetDiscoveredModels("agy", ["gemini-4-neon-high", "claude-opus-5-5-medium"]);
            var caps = ProviderModelCatalog.GetCapabilities(AgentDriverKind.CliWrapper, "agy");
            Assert.Equal([ProviderModelCatalog.AgyDefaultModelLabel, "gemini-4-neon-high", "claude-opus-5-5-medium"], caps.Models);
        }
        finally
        {
            ProviderModelCatalog.ClearDiscoveredModels("agy");
        }

        const string usageJson = """
            {
              "command": {
                "name": "usage",
                "data": {
                  "groups": [
                    {
                      "name": "Gemini Models",
                      "buckets": [
                        { "id": "gemini-weekly", "window": "weekly", "remaining_fraction": 0.58, "reset_time": "2027-01-02T21:51:24Z" },
                        { "id": "gemini-5h", "window": "5h", "remaining_fraction": 0.73, "reset_time": "2027-01-02T02:15:28Z" }
                      ]
                    }
                  ]
                }
              }
            }
            """;

        var buckets = ProviderModelCatalog.ParseAgyUsageBuckets(usageJson);
        Assert.Equal(2, buckets.Count);
        Assert.Equal("Gemini · 5h", buckets[0].Label);
        Assert.Equal(27.0, buckets[0].PercentUsed);
        Assert.Equal("Gemini · Weekly", buckets[1].Label);
        Assert.Equal(42.0, buckets[1].PercentUsed);
        Assert.Equal(DateTimeOffset.Parse("2027-01-02T21:51:24Z"), buckets[1].ResetsAt);
    }

    [Fact]
    public async Task AgentOrchestrator_RecordsUsageFromApiResponses_AndAppliesCliPresetModelOverride()
    {
        var dbPath = Path.Combine(_tempDir, "usage-auto.db");
        var store = new AgentStore(dbPath);

        var openAiProfile = new AgentProfile("o1", "gpt", "GPT", AgentDriverKind.OpenAiCompatible, "gpt-5");
        var agyProfile = new AgentProfile("a1", "agy", "Agy", AgentDriverKind.CliWrapper, ProviderModelCatalog.AgyDefaultModelLabel, CliPresetId: "agy");
        await store.SaveProfileAsync(openAiProfile);
        await store.SaveProfileAsync(agyProfile);

        var session = await store.CreateSessionAsync("ws1", "Usage Test", ["gpt", "agy"]);

        const string openAiResp = """
            {
              "choices": [{ "message": { "role": "assistant", "content": "Done." } }],
              "usage": { "prompt_tokens": 1000, "completion_tokens": 500 }
            }
            """;

        using var http = new HttpClient(new QueueHttpHandler([openAiResp]));
        var openAiDriver = new OpenAiCompatibleAgentDriver(http, new WorkspaceToolExecutor());

        string? observedCliModel = null;
        var cliSpy = new DelegateDriver(ctx =>
        {
            observedCliModel = ctx.Agent.ModelOrCommand;
            return [new AgentEvent(AgentEventKind.Completed, ctx.Agent.Handle)];
        }, AgentDriverKind.CliWrapper);

        var orchestrator = new AgentOrchestrator(store, [openAiDriver, cliSpy]);

        await foreach (var _ in orchestrator.SendUserMessageAsync(session.Id, _tempDir, "hi", explicitAgentHandle: "gpt")) { }
        await foreach (var _ in orchestrator.SendUserMessageAsync(session.Id, _tempDir, "hi", explicitAgentHandle: "agy", modelOverride: "gemini-4-neon-high")) { }

        Assert.Equal("gemini-4-neon-high", observedCliModel);

        var summaries = await store.GetProviderUsageSummariesAsync();
        var openai = summaries.Single(s => s.ProviderKey == "openai");
        Assert.Equal(1000, openai.InputTokens);
        Assert.Equal(500, openai.OutputTokens);
        Assert.Equal(1, openai.RequestCount);
        Assert.True(openai.EstimatedCostUsd > 0m);

        var agy = summaries.Single(s => s.ProviderKey == "agy");
        Assert.Equal(1, agy.RequestCount);
    }

    [Fact]
    public async Task Drivers_DiscoverOpenAiAndAnthropicModels_AndClaudeDefaultSkipsModelFlag()
    {
        const string openAiModelsJson = """{"data":[{"id":"gpt-5"},{"id":"o4-mini"}]}""";
        const string anthropicModelsJson = """{"data":[{"id":"claude-sonnet-4-5-20250929"},{"id":"claude-opus-4-5"}]}""";

        using var openAiHttp = new HttpClient(new QueueHttpHandler([openAiModelsJson]));
        var openAi = new OpenAiCompatibleAgentDriver(openAiHttp, new WorkspaceToolExecutor());
        Assert.Equal(["gpt-5", "o4-mini"], await openAi.DiscoverModelsAsync("https://api.openai.com/v1", "sk-test"));

        using var anthropicHttp = new HttpClient(new QueueHttpHandler([anthropicModelsJson]));
        var anthropic = new AnthropicAgentDriver(anthropicHttp, new WorkspaceToolExecutor());
        Assert.Equal(["claude-sonnet-4-5-20250929", "claude-opus-4-5"], await anthropic.DiscoverModelsAsync("sk-ant-test"));

        var claudePreset = CliAgentPresets.Find("claude")!;
        var session = new AgentSession("s1", "ws1", "Test", ["claude"], null, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow);
        var claudeProfile = new AgentProfile("c1", "claude", "Claude", AgentDriverKind.CliWrapper, ProviderModelCatalog.ClaudeDefaultModelLabel, CliPresetId: "claude");
        var claudeArgs = CliWrapperAgentDriver.BuildArguments(
            new AgentTurnContext(session, claudeProfile, _tempDir, "Hello", [], [claudeProfile], ReasoningEffort: "High"),
            claudePreset);
        Assert.Equal(["--output-format", "text", "--effort", "high", "-p", "Hello"], claudeArgs);
    }

    [Fact]
    public void CliWrapperAgentDriver_InjectsPeerRosterAndParsesHandoffLines()
    {
        var agy = new AgentProfile("a1", "agy", "Antigravity", AgentDriverKind.CliWrapper, "gemini-4-neon-medium", CliPresetId: "agy", IsCoordinator: true);
        var claude = new AgentProfile("c1", "claude", "Claude Code", AgentDriverKind.CliWrapper, ProviderModelCatalog.ClaudeDefaultModelLabel, CliPresetId: "claude");
        var session = new AgentSession("s1", "ws1", "Team", ["agy", "claude"], null, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow);

        // Single agent: prompt untouched
        var soloPrompt = CliWrapperAgentDriver.BuildEffectivePrompt(new AgentTurnContext(session, agy, _tempDir, "Build feature", [], [agy]));
        Assert.Equal("Build feature", soloPrompt);

        // Multi-agent: peer roster & HANDOFF protocol injected
        var teamPrompt = CliWrapperAgentDriver.BuildEffectivePrompt(new AgentTurnContext(session, agy, _tempDir, "Build feature", [], [agy, claude]));
        Assert.Contains("@claude (Claude Code)", teamPrompt);
        Assert.Contains("HANDOFF @<handle>:", teamPrompt);

        Assert.True(CliWrapperAgentDriver.TryParseHandoffLine("HANDOFF @claude: Review the auth diff", out var target, out var task));
        Assert.Equal("claude", target);
        Assert.Equal("Review the auth diff", task);
        Assert.False(CliWrapperAgentDriver.TryParseHandoffLine("Regular output line", out _, out _));
    }

    [Fact]
    public async Task AgentOrchestrator_SubagentUsesOwnProfileModelInsteadOfPrimaryOverride()
    {
        var dbPath = Path.Combine(_tempDir, "subagent-model.db");
        var store = new AgentStore(dbPath);

        var agy = new AgentProfile("a1", "agy", "Agy", AgentDriverKind.CliWrapper, "gemini-4-neon-medium", CliPresetId: "agy", IsCoordinator: true);
        var opencode = new AgentProfile("o1", "opencode", "OpenCode", AgentDriverKind.CliWrapper, "default", CliPresetId: "opencode", DefaultReasoning: "Low");
        await store.SaveProfileAsync(agy);
        await store.SaveProfileAsync(opencode);

        var session = await store.CreateSessionAsync("ws1", "Handoff Model Test", ["agy", "opencode"]);

        var observedModels = new Dictionary<string, string>();
        var driver = new DelegateDriver(ctx =>
        {
            observedModels[ctx.Agent.Handle] = ctx.Agent.ModelOrCommand;
            if (ctx.Agent.Handle == "agy")
                return [new AgentEvent(AgentEventKind.AgentHandoff, "agy", Text: "Review auth", TargetAgentHandle: "opencode"), new AgentEvent(AgentEventKind.Completed, "agy")];
            return [new AgentEvent(AgentEventKind.TextDelta, "opencode", "Looks good"), new AgentEvent(AgentEventKind.Completed, "opencode")];
        });

        var orchestrator = new AgentOrchestrator(store, [driver]);
        await foreach (var _ in orchestrator.SendUserMessageAsync(session.Id, _tempDir, "Delegate review", modelOverride: "gemini-4-neon-high", reasoningEffort: "XHigh")) { }

        Assert.Equal("gemini-4-neon-high", observedModels["agy"]);
        Assert.Equal("default", observedModels["opencode"]);
    }

    [Fact]
    public void CliWrapperAgentDriver_ParsesAgyStreamJsonToolCallsTextAndUsage()
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var peers = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "opencode" };

        const string toolLine = """{"event":"step_update","step_update":{"tool_info":{"name":"read_file","parameters":{"Path":"/repo/Program.cs"}}}}""";
        var r1 = CliWrapperAgentDriver.ParseStreamJsonLine(toolLine, "agy", seen, peers);
        var toolEvt = Assert.Single(r1.Events);
        Assert.Equal(AgentEventKind.ToolCallStarted, toolEvt.Kind);
        Assert.Equal("read_file", toolEvt.ToolName);
        Assert.Contains("Program.cs", toolEvt.ToolInput);

        // Duplicate tool_info is deduplicated
        var r1Dup = CliWrapperAgentDriver.ParseStreamJsonLine(toolLine, "agy", seen, peers);
        Assert.Empty(r1Dup.Events);

        const string deltaLine = """{"event":"step_update","step_update":{"text_delta":"Checked.\nHANDOFF @opencode: Audit Program.cs"}}""";
        var r2 = CliWrapperAgentDriver.ParseStreamJsonLine(deltaLine, "agy", seen, peers);
        Assert.True(r2.EmittedText);
        Assert.Contains(r2.Events, e => e.Kind == AgentEventKind.AgentHandoff && e.TargetAgentHandle == "opencode");

        const string resultLine = """{"event":"result","usage":{"input_tokens":1500,"output_tokens":320}}""";
        var r3 = CliWrapperAgentDriver.ParseStreamJsonLine(resultLine, "agy", seen, peers, alreadyStreamedText: true);
        Assert.Equal(1500, r3.InputTokens);
        Assert.Equal(320, r3.OutputTokens);
    }

    [Fact]
    public async Task AgentStore_DeleteSession_RemovesSessionAndMessages()
    {
        var dbPath = Path.Combine(_tempDir, "delete-session.db");
        var store = new AgentStore(dbPath);

        var s1 = await store.CreateSessionAsync("general", "First chat", ["coder"]);
        var s2 = await store.CreateSessionAsync("general", "Second chat", ["coder"]);
        await store.AppendMessageAsync(s1.Id, "user", "user", "Hello");
        await store.AppendMessageAsync(s1.Id, "agent", "coder", "Hi!");

        Assert.True(await store.DeleteSessionAsync(s1.Id));
        Assert.False(await store.DeleteSessionAsync(s1.Id));

        Assert.Null(await store.GetSessionAsync(s1.Id));
        Assert.Empty(await store.GetMessagesAsync(s1.Id));
        var remaining = await store.ListSessionsAsync();
        Assert.Single(remaining);
        Assert.Equal(s2.Id, remaining[0].Id);
    }

    [Fact]
    public async Task AgentStore_DerivesAndAutoUpdatesSessionTitlesFromChatDescription()
    {
        Assert.True(AgentStore.IsDefaultSessionTitle("New session"));
        Assert.True(AgentStore.IsDefaultSessionTitle("Session Jan 2 10:54"));
        Assert.False(AgentStore.IsDefaultSessionTitle("Fix KasmVNC detection"));

        Assert.Equal("Fix KasmVNC detection", AgentStore.DeriveSessionTitle("  @agy   Fix\n  KasmVNC   detection "));
        Assert.Equal("Image prompt", AgentStore.DeriveSessionTitle("[Attached images - inspect using read_file]:\n- /tmp/a.png"));
        Assert.EndsWith("…", AgentStore.DeriveSessionTitle(new string('a', 100), maxLength: 30));

        var dbPath = Path.Combine(_tempDir, "auto-title.db");
        var store = new AgentStore(dbPath);
        await store.SaveProfileAsync(new AgentProfile("c1", "coder", "Coder", AgentDriverKind.OpenAiCompatible, "gpt-5"));

        var session = await store.CreateSessionAsync("ws1", AgentStore.DefaultSessionTitle, ["coder"]);
        var driver = new DelegateDriver(ctx => [new AgentEvent(AgentEventKind.Completed, ctx.Agent.Handle)]);
        var orchestrator = new AgentOrchestrator(store, [driver]);

        await foreach (var _ in orchestrator.SendUserMessageAsync(session.Id, _tempDir, "Add delete button with confirmation to sessions")) { }

        var updated = await store.GetSessionAsync(session.Id);
        Assert.NotNull(updated);
        Assert.Equal("Add delete button with confirmation to sessions", updated!.Title);

        // Legacy timestamp sessions with messages are backfilled when store re-opens
        var legacy = await store.CreateSessionAsync("ws1", "Session Jan 2 10:54", ["coder"]);
        await store.AppendMessageAsync(legacy.Id, "user", "user", "Refactor sidebar layout");

        var reopened = new AgentStore(dbPath);
        var backfilled = await reopened.GetSessionAsync(legacy.Id);
        Assert.Equal("Refactor sidebar layout", backfilled!.Title);
    }

    [Fact]
    public async Task AgentOrchestrator_RunsDifferentSessionsConcurrentlyInSameWorkspace()
    {
        var dbPath = Path.Combine(_tempDir, "concurrent-sessions.db");
        var store = new AgentStore(dbPath);
        await store.SaveProfileAsync(new AgentProfile("c1", "coder", "Coder", AgentDriverKind.OpenAiCompatible, "gpt-5"));

        var s1 = await store.CreateSessionAsync("general", "Session 1", ["coder"]);
        var s2 = await store.CreateSessionAsync("general", "Session 2", ["coder"]);

        var bothEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseBoth = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var enteredCount = 0;

        var barrierDriver = new AsyncDelegateDriver(async (ctx, ct) =>
        {
            if (Interlocked.Increment(ref enteredCount) == 2)
                bothEntered.TrySetResult();

            await releaseBoth.Task.WaitAsync(ct);
            return
            [
                new AgentEvent(AgentEventKind.TextDelta, ctx.Agent.Handle, $"Reply for {ctx.Session.Id}: {ctx.Prompt}"),
                new AgentEvent(AgentEventKind.Completed, ctx.Agent.Handle)
            ];
        });

        var orchestrator = new AgentOrchestrator(store, [barrierDriver]);

        var t1 = CollectAsync(orchestrator.SendUserMessageAsync(s1.Id, _tempDir, "Hello from S1"));
        var t2 = CollectAsync(orchestrator.SendUserMessageAsync(s2.Id, _tempDir, "Hello from S2"));

        // Both sessions must enter the driver concurrently on the same workspacePath without blocking each other
        await bothEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        releaseBoth.TrySetResult();

        var evts1 = await t1;
        var evts2 = await t2;

        Assert.Contains(evts1, e => e.Text == $"Reply for {s1.Id}: Hello from S1");
        Assert.DoesNotContain(evts1, e => e.Text?.Contains("S2") == true);

        Assert.Contains(evts2, e => e.Text == $"Reply for {s2.Id}: Hello from S2");
        Assert.DoesNotContain(evts2, e => e.Text?.Contains("S1") == true);

        var msgs1 = await store.GetMessagesAsync(s1.Id);
        var msgs2 = await store.GetMessagesAsync(s2.Id);
        Assert.Equal(2, msgs1.Count);
        Assert.Equal(2, msgs2.Count);
        Assert.All(msgs1, m => Assert.Equal(s1.Id, m.SessionId));
        Assert.All(msgs2, m => Assert.Equal(s2.Id, m.SessionId));
    }

    [Fact]
    public void CliWrapperAgentDriver_CapturesSessionIdAndPassesResumeFlagAndHistoryFallback()
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var peers = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        // 1. ParseStreamJsonLine extracts conversation_id from init and step_update events
        const string initLine = """{"event":"init","conversation_id":"conv-agy-123","init":{"cwd":"/repo"}}""";
        var rInit = CliWrapperAgentDriver.ParseStreamJsonLine(initLine, "agy", seen, peers);
        Assert.Equal("conv-agy-123", rInit.SessionId);

        const string stepLine = """{"event":"step_update","step_update":{"conversation_id":"conv-agy-123","step_type":"user_input","state":"DONE"}}""";
        var rStep = CliWrapperAgentDriver.ParseStreamJsonLine(stepLine, "agy", seen, peers);
        Assert.Equal("conv-agy-123", rStep.SessionId);

        // 2. BuildArguments passes --conversation <id> for agy when ExternalSessionId has an entry for agy
        var agyPreset = CliAgentPresets.Find("agy")!;
        var opencodePreset = CliAgentPresets.Find("opencode")!;
        var agyProfile = new AgentProfile("a1", "agy", "Agy", AgentDriverKind.CliWrapper, ProviderModelCatalog.AgyDefaultModelLabel, CliPresetId: "agy");
        var opencodeProfile = new AgentProfile("o1", "opencode", "OpenCode", AgentDriverKind.CliWrapper, "default", CliPresetId: "opencode");

        var now = DateTimeOffset.UtcNow;
        var priorHistory = new List<AgentMessage>
        {
            new("m1", "s1", "user", "user", "Inspect screenshot\n\n[Attached images - inspect using read_file]:\n- /tmp/bug.png", "agy", now),
            new("m2", "s1", "agent", "agy", "Found the root cause. Want me to fix it?", null, now.AddSeconds(1)),
            new("m3", "s1", "user", "user", "yes please", "agy", now.AddSeconds(2))
        };

        var sessionWithAgyId = new AgentSession(
            "s1", "ws1", "Bug fix", ["agy", "opencode"],
            AgentSession.MergeExternalSessionId(null, "agy", "conv-agy-123"),
            now, now);

        // Resuming agy: passes --conversation conv-agy-123 and does NOT re-inject redundant history since agy was last speaker
        var agyCtx = new AgentTurnContext(sessionWithAgyId, agyProfile, _tempDir, "yes please", priorHistory, [agyProfile]);
        var agyArgs = CliWrapperAgentDriver.BuildArguments(agyCtx, agyPreset);
        Assert.Equal(["--output-format", "stream-json", "--conversation", "conv-agy-123", "--mode", "accept-edits", "-p", "yes please"], agyArgs);

        // Switching to opencode (no native session ID yet): omits --session and injects compact [Conversation History] including image path
        var opencodeCtx = new AgentTurnContext(sessionWithAgyId, opencodeProfile, _tempDir, "yes please", priorHistory, [opencodeProfile]);
        var opencodeArgs = CliWrapperAgentDriver.BuildArguments(opencodeCtx, opencodePreset);
        Assert.DoesNotContain("--session", opencodeArgs);
        var opencodePrompt = opencodeArgs[^1];
        Assert.Contains("[Conversation History]", opencodePrompt);
        Assert.Contains("/tmp/bug.png", opencodePrompt);
        Assert.Contains("@agy: Found the root cause. Want me to fix it?", opencodePrompt);
        Assert.EndsWith("yes please", opencodePrompt);
        // Trailing duplicate of the current user prompt is not repeated inside history
        Assert.DoesNotContain("User: yes please", opencodePrompt);

        // When another agent spoke after agy, resuming agy relays only the missed turns
        var interAgentHistory = new List<AgentMessage>(priorHistory)
        {
            new("m4", "s1", "agent", "opencode", "I checked the tests too.", null, now.AddSeconds(3)),
            new("m5", "s1", "user", "user", "Go ahead @agy", "agy", now.AddSeconds(4))
        };
        var agyResumeAfterOther = CliWrapperAgentDriver.BuildEffectivePrompt(
            new AgentTurnContext(sessionWithAgyId, agyProfile, _tempDir, "Go ahead @agy", interAgentHistory, [agyProfile]),
            hasNativeSession: true);
        Assert.Contains("[Recent Conversation Updates]", agyResumeAfterOther);
        Assert.Contains("@opencode: I checked the tests too.", agyResumeAfterOther);
        Assert.DoesNotContain("Found the root cause", agyResumeAfterOther);
    }

    [Fact]
    public async Task AgentOrchestrator_PersistsPerAgentExternalSessionIdsAcrossTurns()
    {
        var dbPath = Path.Combine(_tempDir, "ext-session.db");
        var store = new AgentStore(dbPath);

        var agy = new AgentProfile("a1", "agy", "Agy", AgentDriverKind.CliWrapper, "default", CliPresetId: "agy");
        var opencode = new AgentProfile("o1", "opencode", "OpenCode", AgentDriverKind.CliWrapper, "default", CliPresetId: "opencode");
        await store.SaveProfileAsync(agy);
        await store.SaveProfileAsync(opencode);

        var session = await store.CreateSessionAsync("ws1", "Session Resume Test", ["agy", "opencode"]);

        var observedExtIds = new List<string?>();
        var driver = new DelegateDriver(ctx =>
        {
            observedExtIds.Add(ctx.Session.GetExternalSessionId(ctx.Agent.Handle));
            var emittedId = ctx.Agent.Handle == "agy" ? "conv-agy-001" : "ses-oc-002";
            return
            [
                new AgentEvent(AgentEventKind.TextDelta, ctx.Agent.Handle, $"Ack from {ctx.Agent.Handle}"),
                new AgentEvent(AgentEventKind.Completed, ctx.Agent.Handle, ExternalSessionId: emittedId)
            ];
        }, AgentDriverKind.CliWrapper);

        var orchestrator = new AgentOrchestrator(store, [driver]);

        // Turn 1 (agy): no prior external session ID -> emits conv-agy-001
        await CollectAsync(orchestrator.SendUserMessageAsync(session.Id, _tempDir, "First turn", explicitAgentHandle: "agy"));
        // Turn 2 (opencode): no prior external session ID for opencode -> emits ses-oc-002 without clobbering agy's ID
        await CollectAsync(orchestrator.SendUserMessageAsync(session.Id, _tempDir, "Second turn", explicitAgentHandle: "opencode"));
        // Turn 3 (agy): receives conv-agy-001 from store
        await CollectAsync(orchestrator.SendUserMessageAsync(session.Id, _tempDir, "Third turn", explicitAgentHandle: "agy"));

        Assert.Equal([null, null, "conv-agy-001"], observedExtIds);

        var reloaded = await store.GetSessionAsync(session.Id);
        Assert.NotNull(reloaded);
        Assert.Equal("conv-agy-001", reloaded!.GetExternalSessionId("agy"));
        Assert.Equal("ses-oc-002", reloaded.GetExternalSessionId("opencode"));
    }

    [Fact]
    public void CliWrapperAgentDriver_ParsesTerminalToolStartDeltaAndCompletion()
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var peers = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        const string startLine = """{"event":"step_update","step_update":{"step_index":2,"state":"ACTIVE","step_type":"tool","tool_name":"run_command","tool_info":{"name":"run_command","parameters":{"CommandLine":"dotnet build"}}}}""";
        var rStart = CliWrapperAgentDriver.ParseStreamJsonLine(startLine, "agy", seen, peers);
        var startEvt = Assert.Single(rStart.Events);
        Assert.Equal(AgentEventKind.ToolCallStarted, startEvt.Kind);
        Assert.Equal("run_command", startEvt.ToolName);
        Assert.Equal("step-2:run_command", startEvt.ToolCallId);

        const string deltaLine = """{"event":"step_update","step_update":{"step_index":2,"state":"ACTIVE","step_type":"tool","tool_name":"run_command","tool_info":{"name":"run_command","parameters":{"CommandLine":"dotnet build"},"output_delta":"Building...\n"}}}""";
        var rDelta = CliWrapperAgentDriver.ParseStreamJsonLine(deltaLine, "agy", seen, peers);
        var deltaEvt = Assert.Single(rDelta.Events);
        Assert.Equal(AgentEventKind.ToolOutputDelta, deltaEvt.Kind);
        Assert.Equal("Building...\n", deltaEvt.Text);
        Assert.Equal("step-2:run_command", deltaEvt.ToolCallId);

        const string doneLine = """{"event":"step_update","step_update":{"step_index":2,"state":"DONE","step_type":"tool","tool_name":"run_command","tool_info":{"name":"run_command","parameters":{"CommandLine":"dotnet build"},"output":"Command exited with code 0.\n\nCommand output:\nBuild succeeded."}}}""";
        var rDone = CliWrapperAgentDriver.ParseStreamJsonLine(doneLine, "agy", seen, peers);
        var doneEvt = Assert.Single(rDone.Events);
        Assert.Equal(AgentEventKind.ToolCallCompleted, doneEvt.Kind);
        Assert.False(doneEvt.IsError);
        Assert.Contains("Build succeeded.", doneEvt.Text);
        Assert.Equal("step-2:run_command", doneEvt.ToolCallId);

        const string failLine = """{"event":"step_update","step_update":{"step_index":3,"state":"DONE","step_type":"tool","tool_name":"run_command","tool_info":{"name":"run_command","parameters":{"CommandLine":"./gradlew assembleDebug"},"output":"Command exited with code 1.\n\nCommand output:\nFAILURE: Build failed"}}}""";
        var rFail = CliWrapperAgentDriver.ParseStreamJsonLine(failLine, "agy", seen, peers);
        Assert.Contains(rFail.Events, e => e.Kind == AgentEventKind.ToolCallCompleted && e.IsError && e.ToolCallId == "step-3:run_command");
    }

    private static async Task<List<AgentEvent>> CollectAsync(IAsyncEnumerable<AgentEvent> stream)
    {
        var list = new List<AgentEvent>();
        await foreach (var evt in stream)
            list.Add(evt);
        return list;
    }

    private static JsonElement Parse(string json)
    {
        using var doc = JsonDocument.Parse(json);
        return doc.RootElement.Clone();
    }

    private sealed class AsyncDelegateDriver(
        Func<AgentTurnContext, CancellationToken, Task<IEnumerable<AgentEvent>>> factory,
        AgentDriverKind? handledKind = null) : IAgentDriver
    {
        public bool CanHandle(AgentDriverKind kind) => handledKind is null || handledKind == kind;

        public async IAsyncEnumerable<AgentEvent> RunTurnAsync(
            AgentTurnContext context,
            [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            var events = await factory(context, cancellationToken);
            foreach (var evt in events)
                yield return evt;
        }
    }

    private sealed class DelegateDriver(
        Func<AgentTurnContext, IEnumerable<AgentEvent>> factory,
        AgentDriverKind? handledKind = null) : IAgentDriver
    {
        public bool CanHandle(AgentDriverKind kind) => handledKind is null || handledKind == kind;

        public async IAsyncEnumerable<AgentEvent> RunTurnAsync(
            AgentTurnContext context,
            [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            await Task.Yield();
            foreach (var evt in factory(context))
                yield return evt;
        }
    }

    private sealed class QueueHttpHandler(IEnumerable<string> payloads) : HttpMessageHandler
    {
        private readonly Queue<string> _queue = new(payloads);

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(_queue.Dequeue(), Encoding.UTF8, "application/json")
            });
    }
}
