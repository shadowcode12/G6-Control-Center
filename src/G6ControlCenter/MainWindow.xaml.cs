using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using G6ControlCenter.Services;
using G6ControlCenter.UI;
using G6ControlCenter.ViewModels;

namespace G6ControlCenter;

public partial class MainWindow : Window
{
    private readonly MainViewModel _viewModel = new();
    private readonly WorkspaceScrollResetHandler _scrollResetHandler;
    private readonly TrayIconService _trayIcon = new();
    private readonly WindowExitLifecycle _exitLifecycle = new();
    private bool _isClosed;
    private bool _shutdownInvoked;

    public bool IsClosingOrClosed =>
        _isClosed ||
        _exitLifecycle.IsClosing ||
        _exitLifecycle.IsExplicitExit ||
        _exitLifecycle.IsShutdownScheduled;

    public MainWindow()
    {
        InitializeComponent();
        DataContext = _viewModel;
        _scrollResetHandler = new WorkspaceScrollResetHandler(
            _viewModel,
            () => Dispatcher.BeginInvoke(
                DispatcherPriority.Loaded,
                new Action(MainContentScrollViewer.ScrollToTop)));

        _trayIcon.OpenRequested += (_, _) => DispatchIfAlive(ShowFromTray);
        _trayIcon.AutomaticModeRequested += (_, _) => DispatchIfAlive(() => _viewModel.FanControl.AutomaticModeCommand.Execute(null));
        _trayIcon.MaximumModeRequested += (_, _) => DispatchIfAlive(() => _viewModel.FanControl.MaximumModeCommand.Execute(null));
        _trayIcon.RestoreAutomaticRequested += (_, _) => DispatchIfAlive(() => _viewModel.FanControl.RestoreAutomaticCommand.Execute(null));
        _trayIcon.SmartAutoToggleRequested += (_, _) => DispatchIfAlive(() => _viewModel.SmartAutoEnabled = !_viewModel.SmartAutoEnabled);
        _trayIcon.ExitRequested += (_, _) => DispatchIfAlive(RequestFullExit);

        _viewModel.PropertyChanged += OnViewModelPropertyChanged;
        _viewModel.FanControl.PropertyChanged += OnFanControlPropertyChanged;
    }

    private void Window_Loaded(object sender, RoutedEventArgs e)
    {
        try
        {
            _trayIcon.Initialize();
            _viewModel.IsTrayAvailable = true;
            SyncTrayIcon();
        }
        catch (Exception ex)
        {
            App.LogLifecycleException("TrayIcon.Initialize", ex);
            _viewModel.IsTrayAvailable = false;
        }

        _viewModel.Start();
    }

    public void RequestFullExit()
    {
        if (_isClosed || _shutdownInvoked)
            return;

        _trayIcon.BeginTeardown();
        App.MarkShutdownInProgress();
        _ = RunExplicitExitAsync();
    }

    public void DisposeTrayIconSafely()
    {
        if (_trayIcon.IsDisposed)
            return;

        try
        {
            if (Dispatcher.CheckAccess())
            {
                _trayIcon.Dispose();
            }
            else if (!IsDispatcherShuttingDown)
            {
                Dispatcher.BeginInvoke(DispatcherPriority.Normal, new Action(() =>
                {
                    try { _trayIcon.Dispose(); }
                    catch (Exception ex) { App.LogLifecycleException("TrayIcon.Dispose", ex); }
                }));
            }
        }
        catch (Exception ex)
        {
            App.LogLifecycleException("TrayIcon.Dispose", ex);
        }
    }

    private bool IsDispatcherShuttingDown =>
        Dispatcher.HasShutdownStarted ||
        Dispatcher.HasShutdownFinished ||
        Application.Current?.Dispatcher.HasShutdownStarted == true ||
        Application.Current?.Dispatcher.HasShutdownFinished == true;

    private void DispatchIfAlive(Action action)
    {
        if (_isClosed || IsDispatcherShuttingDown)
            return;

        try
        {
            Dispatcher.BeginInvoke(DispatcherPriority.Normal, action);
        }
        catch (Exception ex)
        {
            App.LogLifecycleException("DispatchIfAlive", ex);
        }
    }

    private void ShowFromTray()
    {
        if (_isClosed || IsDispatcherShuttingDown)
            return;

        _exitLifecycle.TryShowFromTray(() =>
        {
            if (_isClosed || IsDispatcherShuttingDown)
                return;

            _viewModel.IsMinimizedToTray = false;
            if (!IsVisible)
                Show();
            if (WindowState == WindowState.Minimized)
                WindowState = WindowState.Normal;
            Activate();
            Topmost = true;
            Topmost = false;
            Focus();
        });
    }

    private void HideToTray()
    {
        if (_isClosed || IsDispatcherShuttingDown || !_exitLifecycle.CanHideToTray())
            return;

        _viewModel.IsMinimizedToTray = true;
        _trayIcon.Show();
        SyncTrayIcon();
        Hide();
    }

    private async Task RunExplicitExitAsync()
    {
        try
        {
            var outcome = await _exitLifecycle.RequestExplicitExitAsync(
                hasSessionOverride: _viewModel.FanControl.HasSessionOverride || _viewModel.GpuTuning.HasSessionOverride || _viewModel.Optimizer.IsGamingBoostActive,
                autoRevertOnExit: _viewModel.FanControl.AutoRevertOnExit,
                restoreAutomaticAsync: _viewModel.AutoRevertFanControlOnShutdownAsync,
                revertPendingDisplay: _viewModel.OsControls.RevertPendingDisplayOnShutdown,
                disposeTray: DisposeTrayIconSafely,
                scheduleShutdown: ScheduleApplicationShutdown);

            if (outcome == WindowCloseOutcome.ExitBlocked)
                RecoverAfterBlockedExit();
        }
        catch (Exception ex)
        {
            App.LogLifecycleException("RunExplicitExitAsync", ex);
            RecoverAfterBlockedExit();
        }
    }

    private async Task RunDeferredExitAsync()
    {
        try
        {
            var outcome = await _exitLifecycle.CompleteDeferredExitAsync(
                hasSessionOverride: _viewModel.FanControl.HasSessionOverride || _viewModel.GpuTuning.HasSessionOverride || _viewModel.Optimizer.IsGamingBoostActive,
                autoRevertOnExit: _viewModel.FanControl.AutoRevertOnExit,
                restoreAutomaticAsync: _viewModel.AutoRevertFanControlOnShutdownAsync,
                revertPendingDisplay: _viewModel.OsControls.RevertPendingDisplayOnShutdown,
                disposeTray: DisposeTrayIconSafely,
                scheduleShutdown: ScheduleApplicationShutdown);

            if (outcome == WindowCloseOutcome.ExitBlocked)
                RecoverAfterBlockedExit();
        }
        catch (Exception ex)
        {
            App.LogLifecycleException("RunDeferredExitAsync", ex);
            RecoverAfterBlockedExit();
        }
    }

    private void ScheduleApplicationShutdown()
    {
        if (_shutdownInvoked || IsDispatcherShuttingDown)
            return;

        DispatchIfAlive(() =>
        {
            if (_shutdownInvoked || IsDispatcherShuttingDown)
                return;

            _shutdownInvoked = true;
            Application.Current?.Shutdown();
        });
    }

    private void RecoverAfterBlockedExit()
    {
        _trayIcon.CancelTeardown();
        App.ClearShutdownInProgress();
        DispatchIfAlive(ShowFromTray);
    }

    private void OnViewModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is
            nameof(MainViewModel.CpuTemperatureValue) or
            nameof(MainViewModel.GpuEcTemperatureValue) or
            nameof(MainViewModel.CpuFanRpmValue) or
            nameof(MainViewModel.GpuFanRpmValue) or
            nameof(MainViewModel.SmartAutoEnabled) or
            nameof(MainViewModel.SmartAutoActiveTier))
        {
            SyncTrayIcon();
        }
    }

    private void OnFanControlPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is
            nameof(Clv0001FanControlViewModel.IsUnlocked) or
            nameof(Clv0001FanControlViewModel.CanControl) or
            nameof(Clv0001FanControlViewModel.CanRestoreAutomatic) or
            nameof(Clv0001FanControlViewModel.SelectedMode))
        {
            SyncTrayIcon();
        }
    }

    private void SyncTrayIcon()
    {
        if (_trayIcon.IsDisposed || _trayIcon.IsTearingDown || !_viewModel.IsTrayAvailable)
            return;

        _trayIcon.UpdateTooltip(
            _viewModel.CpuTemperatureValue,
            _viewModel.GpuEcTemperatureValue,
            _viewModel.CpuFanRpmValue,
            _viewModel.GpuFanRpmValue,
            _viewModel.FanControl.IsUnlocked,
            _viewModel.SmartAutoEnabled ? _viewModel.SmartAutoActiveTier.ToString() : null);

        _trayIcon.UpdateMenuState(
            _viewModel.FanControl.CanControl,
            _viewModel.FanControl.CanRestoreAutomatic,
            _viewModel.FanControl.SelectedMode,
            _viewModel.SmartAutoEnabled);
    }

    private void Window_Closing(object? sender, CancelEventArgs e)
    {
        var outcome = _exitLifecycle.DecideClosing(
            minimizeToTrayOnClose: _viewModel.MinimizeToTrayOnClose && _viewModel.IsTrayAvailable,
            hasSessionOverride: _viewModel.FanControl.HasSessionOverride || _viewModel.GpuTuning.HasSessionOverride || _viewModel.Optimizer.IsGamingBoostActive,
            autoRevertOnExit: _viewModel.FanControl.AutoRevertOnExit,
            revertPendingDisplay: _viewModel.OsControls.RevertPendingDisplayOnShutdown,
            out var shouldCancelEvent,
            out var shouldDisposeTrayImmediately);

        if (shouldCancelEvent)
            e.Cancel = true;

        switch (outcome)
        {
            case WindowCloseOutcome.HiddenToTray:
                DispatchIfAlive(HideToTray);
                break;

            case WindowCloseOutcome.RevertScheduled:
                _trayIcon.BeginTeardown();
                App.MarkShutdownInProgress();
                _ = RunDeferredExitAsync();
                break;

            case WindowCloseOutcome.ExitAllowed:
                App.MarkShutdownInProgress();
                if (shouldDisposeTrayImmediately)
                    DisposeTrayIconSafely();
                break;

            case WindowCloseOutcome.ExitBlocked:
                DispatchIfAlive(ShowFromTray);
                break;

            case WindowCloseOutcome.IgnoredAlreadyClosing:
                break;
        }
    }

    private void Window_Closed(object? sender, EventArgs e)
    {
        _isClosed = true;
        App.MarkShutdownInProgress();
        _viewModel.PropertyChanged -= OnViewModelPropertyChanged;
        _viewModel.FanControl.PropertyChanged -= OnFanControlPropertyChanged;
        DisposeTrayIconSafely();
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

    private void ScrollDiagnosticLogToEnd()
    {
        if (!_isClosed && !IsDispatcherShuttingDown)
            Dispatcher.BeginInvoke(DispatcherPriority.Loaded, new Action(DiagnosticLogTextBox.ScrollToEnd));
    }

    private void RelaunchAsAdmin_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            var exePath = Environment.ProcessPath;
            if (string.IsNullOrWhiteSpace(exePath))
                return;

            var psi = new System.Diagnostics.ProcessStartInfo
            {
                FileName = exePath,
                Verb = "runas",
                UseShellExecute = true
            };
            DisposeTrayIconSafely();
            System.Diagnostics.Process.Start(psi);
            RequestFullExit();
        }
        catch (Exception ex)
        {
            App.LogLifecycleException("RelaunchAsAdmin", ex);
        }
    }
}
