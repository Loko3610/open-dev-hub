using System.Diagnostics;
using System.Text;
using System.Text.Json;

namespace OpenDevHub.Agents;

public sealed record ToolExecutionResult(bool Succeeded, string Output);

/// <summary>
/// Built-in workspace coding tools for Direct API and Local LLM agents.
/// Enforces workspace root containment and per-profile ToolApprovalPolicy.
/// </summary>
public sealed class WorkspaceToolExecutor
{
    private const int MaxFileBytes = 256 * 1024;
    private const int MaxSearchMatches = 100;

    public static readonly object[] OpenAiToolSchemas =
    [
        ToolSchema("read_file", "Read a UTF-8 text file relative to the workspace root.", new { path = Prop("Relative file path") }, ["path"]),
        ToolSchema("write_file", "Create or overwrite a UTF-8 text file relative to the workspace root.", new { path = Prop("Relative file path"), content = Prop("Full file content") }, ["path", "content"]),
        ToolSchema("list_files", "List files in a directory relative to the workspace root.", new { path = Prop("Relative directory path (empty for root)") }, []),
        ToolSchema("search_files", "Search for a text substring across workspace files.", new { query = Prop("Case-insensitive text to find") }, ["query"]),
        ToolSchema("run_shell", "Run a bash command inside the workspace directory.", new { command = Prop("Shell command to execute") }, ["command"]),
        ToolSchema("delegate_to_agent", "Hand off a message or subtask to another configured agent by handle (without @).", new { target_handle = Prop("Target agent handle, e.g. reviewer"), message = Prop("Task or question for the target agent") }, ["target_handle", "message"])
    ];

    public static readonly object[] AnthropicToolSchemas =
    [
        AnthropicToolSchema("read_file", "Read a UTF-8 text file relative to the workspace root.", new { path = Prop("Relative file path") }, ["path"]),
        AnthropicToolSchema("write_file", "Create or overwrite a UTF-8 text file relative to the workspace root.", new { path = Prop("Relative file path"), content = Prop("Full file content") }, ["path", "content"]),
        AnthropicToolSchema("list_files", "List files in a directory relative to the workspace root.", new { path = Prop("Relative directory path (empty for root)") }, []),
        AnthropicToolSchema("search_files", "Search for a text substring across workspace files.", new { query = Prop("Case-insensitive text to find") }, ["query"]),
        AnthropicToolSchema("run_shell", "Run a bash command inside the workspace directory.", new { command = Prop("Shell command to execute") }, ["command"]),
        AnthropicToolSchema("delegate_to_agent", "Hand off a message or subtask to another configured agent by handle (without @).", new { target_handle = Prop("Target agent handle, e.g. reviewer"), message = Prop("Task or question for the target agent") }, ["target_handle", "message"])
    ];

    public async Task<ToolExecutionResult> ExecuteAsync(
        string workspacePath,
        AgentProfile agent,
        string toolName,
        JsonElement arguments,
        Func<ToolApprovalRequest, CancellationToken, Task<bool>>? approvalHandler,
        CancellationToken cancellationToken = default,
        Action<string>? onOutputDelta = null)
    {
        var root = Path.GetFullPath(workspacePath);

        try
        {
            return toolName switch
            {
                "read_file" => await ReadFileAsync(root, GetRequiredString(arguments, "path"), cancellationToken),
                "list_files" => ListFiles(root, TryGetString(arguments, "path") ?? ""),
                "search_files" => SearchFiles(root, GetRequiredString(arguments, "query")),
                "write_file" => await WriteFileAsync(root, agent, GetRequiredString(arguments, "path"), GetRequiredString(arguments, "content"), approvalHandler, cancellationToken),
                "run_shell" => await RunShellAsync(root, agent, GetRequiredString(arguments, "command"), approvalHandler, onOutputDelta, cancellationToken),
                _ => new ToolExecutionResult(false, $"Unknown tool '{toolName}'.")
            };
        }
        catch (Exception ex)
        {
            return new ToolExecutionResult(false, ex.Message);
        }
    }

    public static string ResolveSafePath(string workspaceRoot, string relativePath)
    {
        var normalizedRoot = Path.GetFullPath(workspaceRoot);
        var combined = string.IsNullOrWhiteSpace(relativePath)
            ? normalizedRoot
            : Path.GetFullPath(Path.Combine(normalizedRoot, relativePath));

        var rootWithSep = normalizedRoot.EndsWith(Path.DirectorySeparatorChar)
            ? normalizedRoot
            : normalizedRoot + Path.DirectorySeparatorChar;

        if (!combined.Equals(normalizedRoot, StringComparison.Ordinal) &&
            !combined.StartsWith(rootWithSep, StringComparison.Ordinal))
        {
            throw new UnauthorizedAccessException($"Path '{relativePath}' escapes the workspace root.");
        }

        return combined;
    }

    private static async Task<ToolExecutionResult> ReadFileAsync(string root, string relPath, CancellationToken ct)
    {
        var full = ResolveSafePath(root, relPath);
        if (!File.Exists(full))
            return new ToolExecutionResult(false, $"File not found: {relPath}");

        var info = new FileInfo(full);
        if (info.Length > MaxFileBytes)
            return new ToolExecutionResult(false, $"File '{relPath}' exceeds {MaxFileBytes / 1024} KB limit.");

        return new ToolExecutionResult(true, await File.ReadAllTextAsync(full, ct));
    }

    private static ToolExecutionResult ListFiles(string root, string relPath)
    {
        var dir = ResolveSafePath(root, relPath);
        if (!Directory.Exists(dir))
            return new ToolExecutionResult(false, $"Directory not found: {relPath}");

        var entries = Directory.EnumerateFileSystemEntries(dir)
            .Select(p => Path.GetRelativePath(root, p) + (Directory.Exists(p) ? "/" : ""))
            .Where(p => !p.StartsWith(".git/", StringComparison.Ordinal))
            .OrderBy(p => p, StringComparer.OrdinalIgnoreCase)
            .Take(200);

        return new ToolExecutionResult(true, string.Join('\n', entries));
    }

    private static ToolExecutionResult SearchFiles(string root, string query)
    {
        var matches = new List<string>();
        foreach (var file in Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories))
        {
            var rel = Path.GetRelativePath(root, file);
            if (rel.StartsWith(".git" + Path.DirectorySeparatorChar, StringComparison.Ordinal) ||
                rel.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}", StringComparison.Ordinal) ||
                rel.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}", StringComparison.Ordinal) ||
                rel.Contains($"{Path.DirectorySeparatorChar}node_modules{Path.DirectorySeparatorChar}", StringComparison.Ordinal))
                continue;

            if (new FileInfo(file).Length > MaxFileBytes) continue;

            var lineNo = 0;
            foreach (var line in File.ReadLines(file))
            {
                lineNo++;
                if (line.Contains(query, StringComparison.OrdinalIgnoreCase))
                {
                    matches.Add($"{rel}:{lineNo}: {line.Trim()}");
                    if (matches.Count >= MaxSearchMatches)
                        return new ToolExecutionResult(true, string.Join('\n', matches));
                }
            }
        }

        return new ToolExecutionResult(true, matches.Count == 0 ? "(no matches)" : string.Join('\n', matches));
    }

    private static async Task<ToolExecutionResult> WriteFileAsync(
        string root,
        AgentProfile agent,
        string relPath,
        string content,
        Func<ToolApprovalRequest, CancellationToken, Task<bool>>? approvalHandler,
        CancellationToken ct)
    {
        var full = ResolveSafePath(root, relPath);
        if (!await CheckMutationAllowedAsync(agent, "write_file", $"Write {relPath} ({content.Length} chars)", approvalHandler, ct))
            return new ToolExecutionResult(false, "Denied by approval policy.");

        var parent = Path.GetDirectoryName(full);
        if (!string.IsNullOrEmpty(parent))
            Directory.CreateDirectory(parent);

        await File.WriteAllTextAsync(full, content, Encoding.UTF8, ct);
        return new ToolExecutionResult(true, $"Wrote {relPath} ({content.Length} chars).");
    }

    private static async Task<ToolExecutionResult> RunShellAsync(
        string root,
        AgentProfile agent,
        string command,
        Func<ToolApprovalRequest, CancellationToken, Task<bool>>? approvalHandler,
        Action<string>? onOutputDelta,
        CancellationToken ct)
    {
        if (!await CheckMutationAllowedAsync(agent, "run_shell", command, approvalHandler, ct))
            return new ToolExecutionResult(false, "Denied by approval policy.");

        var psi = new ProcessStartInfo
        {
            FileName = "/usr/bin/env",
            WorkingDirectory = root,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true
        };
        psi.ArgumentList.Add("bash");
        psi.ArgumentList.Add("-c");
        psi.ArgumentList.Add(command);

        using var proc = new Process { StartInfo = psi };
        var outputLock = new object();
        var stdout = new StringBuilder();
        var stderr = new StringBuilder();

        proc.OutputDataReceived += (_, e) =>
        {
            if (e.Data is null) return;
            lock (outputLock) stdout.AppendLine(e.Data);
            onOutputDelta?.Invoke(e.Data + "\n");
        };
        proc.ErrorDataReceived += (_, e) =>
        {
            if (e.Data is null) return;
            lock (outputLock) stderr.AppendLine(e.Data);
            onOutputDelta?.Invoke(e.Data + "\n");
        };

        proc.Start();
        proc.BeginOutputReadLine();
        proc.BeginErrorReadLine();
        try
        {
            await proc.WaitForExitAsync(ct);
        }
        catch (OperationCanceledException)
        {
            try { proc.Kill(entireProcessTree: true); } catch { /* best-effort */ }
            throw;
        }

        // Flush async line readers before returning
        proc.WaitForExit();

        var output = new StringBuilder();
        lock (outputLock)
        {
            var outText = stdout.ToString().TrimEnd();
            var errText = stderr.ToString().TrimEnd();
            if (!string.IsNullOrEmpty(outText)) output.AppendLine(outText);
            if (!string.IsNullOrEmpty(errText)) output.AppendLine(errText);
        }
        return new ToolExecutionResult(proc.ExitCode == 0, $"exit={proc.ExitCode}\n{output}".Trim());
    }

    private static async Task<bool> CheckMutationAllowedAsync(
        AgentProfile agent,
        string toolName,
        string summary,
        Func<ToolApprovalRequest, CancellationToken, Task<bool>>? approvalHandler,
        CancellationToken ct)
    {
        return agent.ApprovalPolicy switch
        {
            ToolApprovalPolicy.AutoApprove => true,
            ToolApprovalPolicy.ReadOnly => false,
            ToolApprovalPolicy.AskOnWriteAndShell => approvalHandler is not null &&
                await approvalHandler(new ToolApprovalRequest(agent.Handle, toolName, summary), ct),
            _ => false
        };
    }

    private static string GetRequiredString(JsonElement el, string name) =>
        el.TryGetProperty(name, out var prop) && prop.ValueKind == JsonValueKind.String
            ? prop.GetString()!
            : throw new ArgumentException($"Missing required string argument '{name}'.");

    private static string? TryGetString(JsonElement el, string name) =>
        el.TryGetProperty(name, out var prop) && prop.ValueKind == JsonValueKind.String ? prop.GetString() : null;

    private static object Prop(string desc) => new { type = "string", description = desc };

    private static object ToolSchema(string name, string description, object properties, string[] required) => new
    {
        type = "function",
        function = new
        {
            name,
            description,
            parameters = new { type = "object", properties, required }
        }
    };

    private static object AnthropicToolSchema(string name, string description, object properties, string[] required) => new
    {
        name,
        description,
        input_schema = new { type = "object", properties, required }
    };
}
