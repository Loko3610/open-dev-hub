using System.Net.Http.Json;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Threading.Channels;
using OpenDevHub.Security;

namespace OpenDevHub.Agents;

/// <summary>
/// Direct Anthropic Messages API driver with built-in workspace coding tools and agent handoffs.
/// </summary>
public sealed class AnthropicAgentDriver(
    HttpClient http,
    WorkspaceToolExecutor toolExecutor,
    ISecretStore? secretStore = null) : IAgentDriver
{
    private const int MaxToolIterations = 12;

    public bool CanHandle(AgentDriverKind kind) => kind == AgentDriverKind.Anthropic;

    public async IAsyncEnumerable<AgentEvent> RunTurnAsync(
        AgentTurnContext context,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        var endpoint = string.IsNullOrWhiteSpace(context.Agent.EndpointUrl)
            ? "https://api.anthropic.com/v1/messages"
            : $"{context.Agent.EndpointUrl.TrimEnd('/')}/v1/messages";

        var apiKey = secretStore is not null && !string.IsNullOrWhiteSpace(context.Agent.CredentialSecretId)
            ? await secretStore.GetSecretAsync(context.Agent.CredentialSecretId, cancellationToken)
            : null;

        if (string.IsNullOrEmpty(apiKey))
        {
            yield return new AgentEvent(AgentEventKind.Error, context.Agent.Handle, "Anthropic API key is missing or vault is locked.", IsError: true);
            yield break;
        }

        var peerList = string.Join(", ", context.AvailableAgents
            .Where(a => !a.Handle.Equals(context.Agent.Handle, StringComparison.OrdinalIgnoreCase))
            .Select(a => $"@{a.Handle} ({a.Name})"));
        var systemPrompt = context.Agent.SystemPrompt ?? "You are a helpful software engineering agent working inside a local repository.";
        if (!string.IsNullOrEmpty(peerList))
            systemPrompt += $"\nYou can collaborate with other configured agents using the delegate_to_agent tool: {peerList}.";

        var messages = new List<object>();
        foreach (var m in context.History)
            messages.Add(new { role = m.SenderRole == "user" ? "user" : "assistant", content = m.Content });
        messages.Add(new { role = "user", content = context.Prompt });

        long totalInputTokens = 0;
        long totalOutputTokens = 0;

        for (var step = 0; step < MaxToolIterations; step++)
        {
            using var req = new HttpRequestMessage(HttpMethod.Post, endpoint);
            req.Headers.Add("x-api-key", apiKey);
            req.Headers.Add("anthropic-version", "2023-06-01");
            req.Content = JsonContent.Create(new
            {
                model = context.Agent.ModelOrCommand,
                max_tokens = 4096,
                system = systemPrompt,
                messages,
                tools = WorkspaceToolExecutor.AnthropicToolSchemas
            });

            using var resp = await http.SendAsync(req, cancellationToken);
            if (!resp.IsSuccessStatusCode)
            {
                var err = await resp.Content.ReadAsStringAsync(cancellationToken);
                yield return new AgentEvent(AgentEventKind.Error, context.Agent.Handle, $"Anthropic HTTP {(int)resp.StatusCode}: {err}", IsError: true);
                yield break;
            }

            await using var stream = await resp.Content.ReadAsStreamAsync(cancellationToken);
            using var doc = await JsonDocument.ParseAsync(stream, cancellationToken: cancellationToken);

            if (doc.RootElement.TryGetProperty("usage", out var usageEl) && usageEl.ValueKind == JsonValueKind.Object)
            {
                if (usageEl.TryGetProperty("input_tokens", out var inTok) && inTok.TryGetInt64(out var i))
                    totalInputTokens += i;
                if (usageEl.TryGetProperty("output_tokens", out var outTok) && outTok.TryGetInt64(out var o))
                    totalOutputTokens += o;
            }

            var contentBlocks = doc.RootElement.GetProperty("content");

            var toolResults = new List<object>();
            foreach (var block in contentBlocks.EnumerateArray())
            {
                var type = block.GetProperty("type").GetString();
                if (type == "text")
                {
                    yield return new AgentEvent(AgentEventKind.TextDelta, context.Agent.Handle, block.GetProperty("text").GetString());
                }
                else if (type == "tool_use")
                {
                    var id = block.GetProperty("id").GetString() ?? "";
                    var toolName = block.GetProperty("name").GetString() ?? "";
                    var input = block.GetProperty("input");

                    if (toolName == "delegate_to_agent")
                    {
                        var target = input.GetProperty("target_handle").GetString()?.TrimStart('@').ToLowerInvariant() ?? "";
                        var handoffMsg = input.GetProperty("message").GetString() ?? "";
                        yield return new AgentEvent(AgentEventKind.AgentHandoff, context.Agent.Handle, Text: handoffMsg, TargetAgentHandle: target);
                        toolResults.Add(new { type = "tool_result", tool_use_id = id, content = $"Handoff queued for @{target}." });
                    }
                    else
                    {
                        var callId = string.IsNullOrWhiteSpace(id) ? Guid.NewGuid().ToString("N") : id;
                        var rawInput = input.GetRawText();
                        yield return new AgentEvent(AgentEventKind.ToolCallStarted, context.Agent.Handle, ToolName: toolName, ToolInput: rawInput, ToolCallId: callId);

                        var deltaChannel = Channel.CreateUnbounded<string>();
                        var execTask = Task.Run(async () =>
                        {
                            try
                            {
                                return await toolExecutor.ExecuteAsync(
                                    context.WorkspacePath,
                                    context.Agent,
                                    toolName,
                                    input,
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
                                ToolInput: rawInput,
                                ToolCallId: callId);
                        }

                        var res = await execTask;
                        yield return new AgentEvent(AgentEventKind.ToolCallCompleted, context.Agent.Handle, Text: res.Output, ToolName: toolName, ToolInput: rawInput, IsError: !res.Succeeded, ToolCallId: callId);
                        toolResults.Add(new { type = "tool_result", tool_use_id = id, content = res.Output, is_error = !res.Succeeded });
                    }
                }
            }

            if (toolResults.Count == 0)
            {
                var cost = ProviderModelCatalog.EstimateCostUsd("anthropic", context.Agent.ModelOrCommand, totalInputTokens, totalOutputTokens);
                yield return new AgentEvent(
                    AgentEventKind.Completed,
                    context.Agent.Handle,
                    InputTokens: totalInputTokens,
                    OutputTokens: totalOutputTokens,
                    EstimatedCostUsd: cost);
                yield break;
            }

            messages.Add(new { role = "assistant", content = JsonSerializer.Deserialize<object>(contentBlocks.GetRawText())! });
            messages.Add(new { role = "user", content = toolResults });
        }

        yield return new AgentEvent(AgentEventKind.Error, context.Agent.Handle, "Reached maximum tool-call iterations.", IsError: true);
    }

    public async Task<IReadOnlyList<string>> DiscoverModelsAsync(
        string apiKey,
        string? endpointBaseUrl = null,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(apiKey)) return [];
        var url = string.IsNullOrWhiteSpace(endpointBaseUrl)
            ? "https://api.anthropic.com/v1/models"
            : $"{endpointBaseUrl.TrimEnd('/')}/v1/models";

        using var req = new HttpRequestMessage(HttpMethod.Get, url);
        req.Headers.Add("x-api-key", apiKey);
        req.Headers.Add("anthropic-version", "2023-06-01");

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
            .ToList();
    }
}
