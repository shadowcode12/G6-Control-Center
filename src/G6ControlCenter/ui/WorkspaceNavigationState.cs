using G6ControlCenter.Infrastructure;

namespace G6ControlCenter.UI;

public enum Workspace
{
    Dashboard,
    Monitoring,
    Performance,
    Battery,
    GPU,
    Keyboard,
    Optimizer,
    Diagnostics,
    HelpCenter
}

public sealed class WorkspaceNavigationState : ObservableObject
{
    private Workspace _activeWorkspace = Workspace.Dashboard;

    public Workspace ActiveWorkspace
    {
        get => _activeWorkspace;
        private set => SetProperty(ref _activeWorkspace, value);
    }

    public void NavigateTo(Workspace workspace)
    {
        if (!Enum.IsDefined(workspace))
            throw new ArgumentOutOfRangeException(nameof(workspace), workspace, "Unknown workspace.");

        ActiveWorkspace = workspace;
    }
}
