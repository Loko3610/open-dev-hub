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

    private static JsonElement Parse(string json)
    {
        using var doc = JsonDocument.Parse(json);
        return doc.RootElement.Clone();
    }

    private sealed class DelegateDriver(Func<AgentTurnContext, IEnumerable<AgentEvent>> factory) : IAgentDriver
    {
        public bool CanHandle(AgentDriverKind kind) => true;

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
