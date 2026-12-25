using G6ControlCenter.Infrastructure;
using G6ControlCenter.UI;

namespace G6ControlCenter.Tests;

public sealed class WorkspaceNavigationTests
{
    [Fact]
    public void NavigationCommand_ChangesWorkspaceAndRejectsUnknownParameters()
    {
        var state = new WorkspaceNavigationState();
        var command = new RelayCommand(
            parameter => state.NavigateTo((Workspace)parameter!),
            parameter => parameter is Workspace workspace && Enum.IsDefined(workspace));

        Assert.Equal(Workspace.Dashboard, state.ActiveWorkspace);
        Assert.True(command.CanExecute(Workspace.Battery));
        command.Execute(Workspace.Battery);
        Assert.Equal(Workspace.Battery, state.ActiveWorkspace);
        Assert.True(command.CanExecute(Workspace.Diagnostics));
        command.Execute(Workspace.Diagnostics);
        Assert.Equal(Workspace.Diagnostics, state.ActiveWorkspace);

        Assert.False(command.CanExecute("Battery"));
        Assert.False(command.CanExecute((Workspace)int.MaxValue));
        Assert.Throws<ArgumentOutOfRangeException>(() => state.NavigateTo((Workspace)int.MaxValue));
    }

    [Fact]
    public void NavigationState_NotifiesWhenTheActiveWorkspaceChanges()
    {
        var state = new WorkspaceNavigationState();
        var changed = false;
        state.PropertyChanged += (_, args) => changed |= args.PropertyName == nameof(state.ActiveWorkspace);

        state.NavigateTo(Workspace.GPU);

        Assert.True(changed);
        Assert.Equal(Workspace.GPU, state.ActiveWorkspace);
    }

    [Fact]
    public void ScrollResetHandler_ResetsOnlyWhenTheWorkspaceChanges()
    {
        var state = new WorkspaceNavigationState();
        var resetCount = 0;
        using var handler = new WorkspaceScrollResetHandler(state, () => resetCount++);

        state.NavigateTo(Workspace.Performance);
        state.NavigateTo(Workspace.Battery);
        state.NavigateTo(Workspace.Diagnostics);
        state.NavigateTo(Workspace.Diagnostics);
        state.NavigateTo(Workspace.Battery);

        Assert.Equal(4, resetCount);
        Assert.Equal(Workspace.Battery, state.ActiveWorkspace);
    }
}
