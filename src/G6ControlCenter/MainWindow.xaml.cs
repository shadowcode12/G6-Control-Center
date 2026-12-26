using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using G6ControlCenter.ViewModels;
using G6ControlCenter.UI;

namespace G6ControlCenter;

public partial class MainWindow : Window
{
    private readonly MainViewModel _viewModel = new();
    private readonly WorkspaceScrollResetHandler _scrollResetHandler;
    private bool _shutdownOperationsRunning;
    private bool _shutdownOperationsCompleted;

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

    private async void Window_Closing(object? sender, CancelEventArgs e)
    {
        if (_shutdownOperationsCompleted)
            return;

        e.Cancel = true;
        if (_shutdownOperationsRunning)
            return;

        _shutdownOperationsRunning = true;
        if (!await _viewModel.AutoRevertFanControlOnShutdownAsync())
        {
            _shutdownOperationsRunning = false;
            return;
        }

        if (!_viewModel.OsControls.RevertPendingDisplayOnShutdown())
        {
            _shutdownOperationsRunning = false;
            return;
        }

        _shutdownOperationsCompleted = true;
        Close();
    }

    private void Window_Closed(object? sender, EventArgs e)
    {
        _scrollResetHandler.Dispose();
        _viewModel.Dispose();
    }

    private void DiagnosticLogRefresh_Click(object sender, RoutedEventArgs e) => ScrollDiagnosticLogToEnd();

    private void DiagnosticLogTextBox_TextChanged(object sender, TextChangedEventArgs e) => ScrollDiagnosticLogToEnd();

    private void DiagnosticLogTextBox_IsVisibleChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (e.NewValue is true)
            ScrollDiagnosticLogToEnd();
    }

    private void ScrollDiagnosticLogToEnd() =>
        Dispatcher.BeginInvoke(DispatcherPriority.Loaded, new Action(DiagnosticLogTextBox.ScrollToEnd));
}
