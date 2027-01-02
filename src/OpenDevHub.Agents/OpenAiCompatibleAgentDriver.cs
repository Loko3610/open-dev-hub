using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Threading.Channels;
using OpenDevHub.Security;

namespace OpenDevHub.Agents;

/// <summary>
/// Driver for OpenAI, OpenRouter, Ollama (/v1/chat/completions), LM Studio, and any OpenAI-compatible endpoint.
/// Includes the built-in workspace coding tool loop + delegate_to_agent handoffs.
/// </summary>
public sealed class OpenAiCompatibleAgentDriver(
    HttpClient http,
    WorkspaceToolExecutor toolExecutor,
    ISecretStore? secretStore = null) : IAgentDriver
{
    private const int MaxToolIterations = 12;

    public bool CanHandle(AgentDriverKind kind) =>
        kind is AgentDriverKind.OpenAiCompatible or AgentDriverKind.LocalOllama;

    public async IAsyncEnumerable<AgentEvent> RunTurnAsync(
        AgentTurnContext context,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        var baseUrl = ResolveBaseUrl(context.Agent);
        string? apiKey = null;
        if (secretStore is not null && !string.IsNullOrWhiteSpace(context.Agent.CredentialSecretId))
            apiKey = await secretStore.GetSecretAsync(context.Agent.CredentialSecretId, cancellationToken);

        var messages = BuildInitialMessages(context);
        long totalInputTokens = 0;
        long totalOutputTokens = 0;

        for (var step = 0; step < MaxToolIterations; step++)
        {
            using var req = new HttpRequestMessage(HttpMethod.Post, $"{baseUrl}/chat/completions");
            if (!string.IsNullOrEmpty(apiKey))
                req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", apiKey);

            req.Content = JsonContent.Create(new
            {
                model = context.Agent.ModelOrCommand,
                messages,
                tools = WorkspaceToolExecutor.OpenAiToolSchemas
            });

            using var resp = await http.SendAsync(req, cancellationToken);
            if (!resp.IsSuccessStatusCode)
            {
                var body = await resp.Content.ReadAsStringAsync(cancellationToken);
                yield return new AgentEvent(AgentEventKind.Error, context.Agent.Handle, $"LLM HTTP {(int)resp.StatusCode}: {body}", IsError: true);
                yield break;
            }

            await using var stream = await resp.Content.ReadAsStreamAsync(cancellationToken);
            using var doc = await JsonDocument.ParseAsync(stream, cancellationToken: cancellationToken);

            if (doc.RootElement.TryGetProperty("usage", out var usageEl) && usageEl.ValueKind == JsonValueKind.Object)
            {
                if (usageEl.TryGetProperty("prompt_tokens", out var pTok) && pTok.TryGetInt64(out var p))
                    totalInputTokens += p;
                if (usageEl.TryGetProperty("completion_tokens", out var cTok) && cTok.TryGetInt64(out var c))
                    totalOutputTokens += c;
            }

            var msgEl = doc.RootElement.GetProperty("choices")[0].GetProperty("message");

            var textContent = msgEl.TryGetProperty("content", out var cEl) && cEl.ValueKind == JsonValueKind.String
                ? cEl.GetString()
                : null;

            if (!string.IsNullOrEmpty(textContent))
                yield return new AgentEvent(AgentEventKind.TextDelta, context.Agent.Handle, textContent);

            if (!msgEl.TryGetProperty("tool_calls", out var toolCalls) ||
                toolCalls.ValueKind != JsonValueKind.Array ||
                toolCalls.GetArrayLength() == 0)
            {
                var providerKey = ProviderModelCatalog.ResolveProviderKey(context.Agent.DriverKind, context.Agent.CliPresetId);
                var cost = ProviderModelCatalog.EstimateCostUsd(providerKey, context.Agent.ModelOrCommand, totalInputTokens, totalOutputTokens);
                yield return new AgentEvent(
                    AgentEventKind.Completed,
                    context.Agent.Handle,
                    InputTokens: totalInputTokens,
                    OutputTokens: totalOutputTokens,
                    EstimatedCostUsd: cost);
                yield break;
            }

            // Record assistant tool-call message verbatim for next turn
            messages.Add(JsonSerializer.Deserialize<object>(msgEl.GetRawText())!);

            foreach (var call in toolCalls.EnumerateArray())
            {
                var callId = call.GetProperty("id").GetString() ?? Guid.NewGuid().ToString("N");
                var fn = call.GetProperty("function");
                var toolName = fn.GetProperty("name").GetString() ?? "";
                var rawArgs = fn.GetProperty("arguments").GetString() ?? "{}";

                using var argsDoc = JsonDocument.Parse(string.IsNullOrWhiteSpace(rawArgs) ? "{}" : rawArgs);
                var argsRoot = argsDoc.RootElement;

                if (toolName == "delegate_to_agent")
                {
                    var target = argsRoot.GetProperty("target_handle").GetString()?.TrimStart('@').ToLowerInvariant() ?? "";
                    var handoffMsg = argsRoot.GetProperty("message").GetString() ?? "";
                    yield return new AgentEvent(AgentEventKind.AgentHandoff, context.Agent.Handle, Text: handoffMsg, TargetAgentHandle: target);

                    messages.Add(new { role = "tool", tool_call_id = callId, content = $"Handoff queued for @{target}." });
                    continue;
                }

                yield return new AgentEvent(AgentEventKind.ToolCallStarted, context.Agent.Handle, ToolName: toolName, ToolInput: rawArgs, ToolCallId: callId);

                var deltaChannel = Channel.CreateUnbounded<string>();
                var execTask = Task.Run(async () =>
                {
                    try
                    {
                        return await toolExecutor.ExecuteAsync(
                            context.WorkspacePath,
                            context.Agent,
                            toolName,
                            argsRoot,
                            context.ApprovalHandler,
                            cancellationToken,
                            onOutputDelta: chunk => deltaChannel.Writer.TryWrite(chunk));
                    }
                    finally
                    {
                        deltaChannel.Writer.TryComplete();
                    }
                }, cancellationToken);

                await foreach (var chunk in deltaChannel.Reader.ReadAllAsync(cancellationToken))
                {
                    yield return new AgentEvent(
                        AgentEventKind.ToolOutputDelta,
                        context.Agent.Handle,
                        Text: chunk,
                        ToolName: toolName,
                        ToolInput: rawArgs,
                        ToolCallId: callId);
                }

                var result = await execTask;
                yield return new AgentEvent(AgentEventKind.ToolCallCompleted, context.Agent.Handle, Text: result.Output, ToolName: toolName, ToolInput: rawArgs, IsError: !result.Succeeded, ToolCallId: callId);

                messages.Add(new { role = "tool", tool_call_id = callId, content = result.Output });
            }
        }

        yield return new AgentEvent(AgentEventKind.Error, context.Agent.Handle, "Reached maximum tool-call iterations.", IsError: true);
    }

    public async Task<IReadOnlyList<string>> DiscoverLocalModelsAsync(
        string endpointBaseUrl = "http://127.0.0.1:11434",
        CancellationToken cancellationToken = default)
    {
        var clean = endpointBaseUrl.TrimEnd('/');
        // Try Ollama /api/tags first, fall back to OpenAI /v1/models
        using var resp = await http.GetAsync($"{clean}/api/tags", cancellationToken);
        if (resp.IsSuccessStatusCode)
        {
            await using var s = await resp.Content.ReadAsStreamAsync(cancellationToken);
            using var doc = await JsonDocument.ParseAsync(s, cancellationToken: cancellationToken);
            if (doc.RootElement.TryGetProperty("models", out var models))
                return models.EnumerateArray().Select(m => m.GetProperty("name").GetString() ?? "").Where(n => n.Length > 0).ToList();
        }

        using var v1Resp = await http.GetAsync($"{clean}/v1/models", cancellationToken);
        v1Resp.EnsureSuccessStatusCode();
        await using var v1Stream = await v1Resp.Content.ReadAsStreamAsync(cancellationToken);
        using var v1Doc = await JsonDocument.ParseAsync(v1Stream, cancellationToken: cancellationToken);
        return v1Doc.RootElement.GetProperty("data").EnumerateArray()
            .Select(m => m.GetProperty("id").GetString() ?? "")
            .Where(n => n.Length > 0)
            .ToList();
    }

    public async Task<IReadOnlyList<string>> DiscoverModelsAsync(
        string endpointBaseUrl,
        string? apiKey = null,
        CancellationToken cancellationToken = default)
    {
        var clean = endpointBaseUrl.TrimEnd('/');
        var url = clean.EndsWith("/v1", StringComparison.OrdinalIgnoreCase) ? $"{clean}/models" : $"{clean}/v1/models";
        using var req = new HttpRequestMessage(HttpMethod.Get, url);
        if (!string.IsNullOrEmpty(apiKey))
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", apiKey);

        using var resp = await http.SendAsync(req, cancellationToken);
        if (!resp.IsSuccessStatusCode) return [];

        await using var stream = await resp.Content.ReadAsStreamAsync(cancellationToken);
        using var doc = await JsonDocument.ParseAsync(stream, cancellationToken: cancellationToken);
        if (!doc.RootElement.TryGetProperty("data", out var data) || data.ValueKind != JsonValueKind.Array)
            return [];

        return data.EnumerateArray()
            .Select(m => m.TryGetProperty("id", out var idEl) ? idEl.GetString() ?? "" : "")
            .Where(id => id.Length > 0)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(id => id, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    private static List<object> BuildInitialMessages(AgentTurnContext context)
    {
        var list = new List<object>();
        var peerList = string.Join(", ", context.AvailableAgents.Where(a => a.Handle != context.Agent.Handle).Select(a => $"@{a.Handle} ({a.Name})"));
        var sys = context.Agent.SystemPrompt ?? "You are a helpful software engineering agent working inside a local repository.";
        if (!string.IsNullOrEmpty(peerList))
            sys += $"\nYou can collaborate with other configured agents using the delegate_to_agent tool: {peerList}.";

        list.Add(new { role = "system", content = sys });

        foreach (var msg in context.History)
        {
            var role = msg.SenderRole == "user" ? "user" : "assistant";
            var content = msg.SenderRole == "user" ? msg.Content : $"[@{msg.SenderHandle}]: {msg.Content}";
            list.Add(new { role, content });
        }

        list.Add(new { role = "user", content = context.Prompt });
        return list;
    }

    private static string ResolveBaseUrl(AgentProfile agent)
    {
        if (!string.IsNullOrWhiteSpace(agent.EndpointUrl))
            return agent.EndpointUrl.TrimEnd('/');
        return agent.DriverKind == AgentDriverKind.LocalOllama
            ? "http://127.0.0.1:11434/v1"
            : "https://api.openai.com/v1";
    }
}
