using System.ComponentModel;

namespace G6ControlCenter.UI;

public sealed class WorkspaceScrollResetHandler : IDisposable
{
    private readonly INotifyPropertyChanged _navigation;
    private readonly Action _resetScroll;

    public WorkspaceScrollResetHandler(INotifyPropertyChanged navigation, Action resetScroll)
    {
        ArgumentNullException.ThrowIfNull(navigation);
        ArgumentNullException.ThrowIfNull(resetScroll);
        _navigation = navigation;
        _resetScroll = resetScroll;
        _navigation.PropertyChanged += OnNavigationPropertyChanged;
    }

    private void OnNavigationPropertyChanged(object? sender, PropertyChangedEventArgs args)
    {
        if (args.PropertyName == nameof(WorkspaceNavigationState.ActiveWorkspace))
            _resetScroll();
    }

    public void Dispose() => _navigation.PropertyChanged -= OnNavigationPropertyChanged;
}
