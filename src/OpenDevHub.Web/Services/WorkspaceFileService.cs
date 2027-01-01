using System.Text;
using OpenDevHub.Agents;

namespace OpenDevHub.Web.Services;

public sealed record WorkspaceEntry(string RelativePath, string Name, bool IsDirectory);

/// <summary>
/// Workspace-scoped file browser and read/save service for the Monaco Code Editor.
/// </summary>
public sealed class WorkspaceFileService
{
    private static readonly HashSet<string> DefaultIgnoredDirs = new(StringComparer.OrdinalIgnoreCase)
    {
        ".git", "bin", "obj", "node_modules", ".vs", ".idea"
    };

    public IReadOnlyList<WorkspaceEntry> ListEntries(string workspaceRoot, string relativeDir = "", bool showIgnored = false)
    {
        var fullDir = WorkspaceToolExecutor.ResolveSafePath(workspaceRoot, relativeDir);
        if (!Directory.Exists(fullDir))
            return [];

        var entries = new List<WorkspaceEntry>();
        foreach (var dir in Directory.EnumerateDirectories(fullDir).OrderBy(Path.GetFileName, StringComparer.OrdinalIgnoreCase))
        {
            var name = Path.GetFileName(dir);
            if (!showIgnored && DefaultIgnoredDirs.Contains(name)) continue;
            entries.Add(new WorkspaceEntry(Path.GetRelativePath(workspaceRoot, dir).Replace('\\', '/'), name, IsDirectory: true));
        }

        foreach (var file in Directory.EnumerateFiles(fullDir).OrderBy(Path.GetFileName, StringComparer.OrdinalIgnoreCase))
        {
            var name = Path.GetFileName(file);
            entries.Add(new WorkspaceEntry(Path.GetRelativePath(workspaceRoot, file).Replace('\\', '/'), name, IsDirectory: false));
        }

        return entries;
    }

    public async Task<string> ReadTextAsync(string workspaceRoot, string relativePath, CancellationToken ct = default)
    {
        var full = WorkspaceToolExecutor.ResolveSafePath(workspaceRoot, relativePath);
        if (!File.Exists(full))
            throw new FileNotFoundException($"File not found: {relativePath}");
        return await File.ReadAllTextAsync(full, Encoding.UTF8, ct);
    }

    public async Task SaveTextAsync(string workspaceRoot, string relativePath, string content, CancellationToken ct = default)
    {
        var full = WorkspaceToolExecutor.ResolveSafePath(workspaceRoot, relativePath);
        var parent = Path.GetDirectoryName(full);
        if (!string.IsNullOrEmpty(parent))
            Directory.CreateDirectory(parent);
        await File.WriteAllTextAsync(full, content, Encoding.UTF8, ct);
    }
}
