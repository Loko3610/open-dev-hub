using OpenDevHub.Git;

namespace OpenDevHub.Web.Services;

public sealed class HubSessionState
{
    public WorkspaceRecord? ActiveWorkspace { get; private set; }

    public event Action? OnChanged;

    public void SetActiveWorkspace(WorkspaceRecord? workspace)
    {
        ActiveWorkspace = workspace;
        OnChanged?.Invoke();
    }
}
