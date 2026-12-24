using System.Windows;
using System.Windows.Threading;
using G6ControlCenter.ViewModels;
using G6ControlCenter.UI;

namespace G6ControlCenter;

public partial class MainWindow : Window
{
    private readonly MainViewModel _viewModel = new();
    private readonly WorkspaceScrollResetHandler _scrollResetHandler;

    public MainWindow()
    {
        InitializeComponent();
        DataContext = _viewModel;
        _scrollResetHandler = new WorkspaceScrollResetHandler(
            _viewModel,
            () => Dispatcher.BeginInvoke(
                DispatcherPriority.Loaded,
                new Action(MainContentScrollViewer.ScrollToTop)));
    }

    private void Window_Loaded(object sender, RoutedEventArgs e) => _viewModel.Start();

    private void Window_Closed(object? sender, EventArgs e)
    {
        _scrollResetHandler.Dispose();
        _viewModel.Dispose();
    }
}
