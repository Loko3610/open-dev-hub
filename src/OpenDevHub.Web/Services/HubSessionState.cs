using OpenDevHub.Git;

namespace OpenDevHub.Web.Services;

public enum HubMainTab
{
    Chat,
    Git,
    Terminal,
    Editor,
    Desktop,
    Settings
}

public sealed class HubSessionState
{
    public WorkspaceRecord? ActiveWorkspace { get; private set; }

    public event Action? OnChanged;

    public void SetActiveWorkspace(WorkspaceRecord? workspace)
    {
        ActiveWorkspace = workspace;
        OnChanged?.Invoke();
    }

    public static HubMainTab? ResolveMainTab(string? relativePath)
    {
        var path = (relativePath ?? string.Empty).Trim();
        var qIdx = path.IndexOfAny(['?', '#']);
        if (qIdx >= 0) path = path[..qIdx];
        path = path.Trim('/').ToLowerInvariant();

        return path switch
        {
            "" => HubMainTab.Chat,
            "git" => HubMainTab.Git,
            "terminal" => HubMainTab.Terminal,
            "editor" => HubMainTab.Editor,
            "desktop" => HubMainTab.Desktop,
            "settings" => HubMainTab.Settings,
            _ => null
        };
    }
}
