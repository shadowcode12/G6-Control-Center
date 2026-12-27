using System.ComponentModel;
using System.IO;
using System.Windows.Input;
using System.Windows.Threading;
using G6ControlCenter.Infrastructure;
using G6ControlCenter.Services;

namespace G6ControlCenter.UI;

public sealed class OsControlViewModel : ObservableObject, IDisposable
{
    private readonly DisplayControlService _display;
    private readonly PowerPlanControlService _powerPlans;
    private readonly IControlAuditLog _auditLog;
    private readonly Dispatcher _dispatcher = Dispatcher.CurrentDispatcher;
    private IReadOnlyList<uint> _displayRefreshRates = [];
    private IReadOnlyList<PowerPlan> _availablePowerPlans = [];
    private uint? _selectedDisplayRefreshRate;
    private Guid? _selectedPowerPlanId;
    private string _auditStatus = string.Empty;
    private string _recentControlActions = "No OS control actions recorded in this session.";

    public OsControlViewModel(
        IDisplayControlBackend? displayBackend = null,
        IPowerPlanControlBackend? powerPlanBackend = null,
        IControlAuditLog? auditLog = null)
    {
        _auditLog = auditLog ?? new FileControlAuditLog();
        _display = new DisplayControlService(displayBackend ?? new WindowsDisplayControlBackend(), _auditLog);
        _powerPlans = new PowerPlanControlService(powerPlanBackend ?? new WindowsPowerPlanControlBackend(), _auditLog);
        _display.StateChanged += OnControlStateChanged;
        _display.AuditEntryWritten += OnAuditEntryWritten;
        _powerPlans.StateChanged += OnControlStateChanged;

        ApplyDisplayRefreshRateCommand = new RelayCommand(_ => _ = ApplyDisplayRefreshRateAsync(), _ => true);
        KeepDisplayChangeCommand = new RelayCommand(_ => _ = KeepDisplayChangeAsync(), _ => true);
        RevertPendingDisplayCommand = new RelayCommand(_ => _ = RevertPendingDisplayAsync(), _ => true);
        RevertPreviousDisplayCommand = new RelayCommand(_ => _ = RevertPreviousDisplayAsync(), _ => true);
        SwitchPowerPlanCommand = new RelayCommand(_ => SwitchPowerPlan(), _ => true);
        RevertPreviousPowerPlanCommand = new RelayCommand(_ => RevertPreviousPowerPlan(), _ => true);

        RefreshDisplayRates();
        RefreshPowerPlans();
        RefreshRecentActions();
    }

    public IReadOnlyList<uint> DisplayRefreshRates { get => _displayRefreshRates; private set => SetProperty(ref _displayRefreshRates, value); }
    public IReadOnlyList<PowerPlan> AvailablePowerPlans { get => _availablePowerPlans; private set => SetProperty(ref _availablePowerPlans, value); }
    public bool HasDisplayRefreshRates => DisplayRefreshRates.Count > 0;
    public bool HasAvailablePowerPlans => AvailablePowerPlans.Count > 0;
    public bool CanApplyDisplayRefreshRate => HasDisplayRefreshRates && !IsDisplayChangePending;
    public bool CanChangeDisplayRefreshRate => HasDisplayRefreshRates && !IsDisplayChangePending;
    public uint? SelectedDisplayRefreshRate { get => _selectedDisplayRefreshRate; set => SetProperty(ref _selectedDisplayRefreshRate, value); }
    public Guid? SelectedPowerPlanId { get => _selectedPowerPlanId; set => SetProperty(ref _selectedPowerPlanId, value); }
    public string DisplayStatus => _display.Status;
    public string DisplayConfirmationText => _display.IsAwaitingConfirmation && _display.PendingTargetRate is uint target
        ? _display.CanKeepPendingChange
            ? $"Keep {target} Hz? Reverting in {_display.SecondsRemaining ?? 0}s..."
            : $"Audit logging failed; reverting {target} Hz in {_display.SecondsRemaining ?? 0}s..."
        : string.Empty;
    public bool IsDisplayChangePending => _display.IsAwaitingConfirmation;
    public bool CanKeepDisplayChange => _display.CanKeepPendingChange;
    public bool CanRevertToPreviousDisplay => _display.CanRevertToPrevious;
    public string PowerPlanStatus => _powerPlans.Status;
    public bool CanRevertToPreviousPowerPlan => _powerPlans.CanRevert;
    public string AuditStatus { get => _auditStatus; private set => SetProperty(ref _auditStatus, value); }
    public string RecentControlActions { get => _recentControlActions; private set => SetProperty(ref _recentControlActions, value); }
    public ICommand ApplyDisplayRefreshRateCommand { get; }
    public ICommand KeepDisplayChangeCommand { get; }
    public ICommand RevertPendingDisplayCommand { get; }
    public ICommand RevertPreviousDisplayCommand { get; }
    public ICommand SwitchPowerPlanCommand { get; }
    public ICommand RevertPreviousPowerPlanCommand { get; }

    internal void RefreshDisplayRates()
    {
        try
        {
            DisplayRefreshRates = _display.GetSupportedRefreshRates();
            var currentRate = _display.GetCurrentRefreshRate();
            if (DisplayRefreshRates.Count == 0)
            {
                SetDisplayStatus("Windows did not report supported refresh rates for the current primary-display mode.");
                return;
            }
            if (_display.IsAwaitingConfirmation)
            {
                if (_display.PendingTargetRate is uint pendingRate)
                    SelectedDisplayRefreshRate = pendingRate;
                return;
            }
            if (SelectedDisplayRefreshRate is null || !DisplayRefreshRates.Contains(SelectedDisplayRefreshRate.Value))
                SelectedDisplayRefreshRate = DisplayRefreshRates.Contains(currentRate)
                    ? currentRate
                    : DisplayRefreshRates.FirstOrDefault() is var rate && rate > 0 ? rate : null;
        }
        catch (Win32Exception ex)
        {
            DisplayRefreshRates = [];
            SetDisplayStatus($"Could not enumerate display modes: {ex.Message}");
        }
        catch (DllNotFoundException ex)
        {
            DisplayRefreshRates = [];
            SetDisplayStatus($"Display settings API unavailable: {ex.Message}");
        }
        catch (EntryPointNotFoundException ex)
        {
            DisplayRefreshRates = [];
            SetDisplayStatus($"Display settings API unavailable: {ex.Message}");
        }
        catch (UnauthorizedAccessException ex)
        {
            DisplayRefreshRates = [];
            SetDisplayStatus($"Display settings access denied: {ex.Message}");
        }
        catch (InvalidOperationException ex)
        {
            DisplayRefreshRates = [];
            SetDisplayStatus($"Could not enumerate display modes: {ex.Message}");
        }
    }

    private async Task ApplyDisplayRefreshRateAsync()
    {
        if (SelectedDisplayRefreshRate is not uint target)
        {
            SetDisplayStatus("No supported primary-display refresh rate is available.");
            return;
        }

        try
        {
            var result = await _display.ApplyAsync(target);
            if (!result.Succeeded)
                SetDisplayStatus(result.Detail);
        }
        catch (Win32Exception ex)
        {
            SetDisplayStatus($"Display API failed: {ex.Message}");
        }
        catch (IOException ex)
        {
            SetDisplayStatus($"Control audit log failed; display mode was not changed: {ex.Message}");
        }
        catch (UnauthorizedAccessException ex)
        {
            SetDisplayStatus($"Display change or audit log access denied: {ex.Message}");
        }
        catch (DllNotFoundException ex)
        {
            SetDisplayStatus($"Display settings API unavailable: {ex.Message}");
        }
        catch (EntryPointNotFoundException ex)
        {
            SetDisplayStatus($"Display settings API unavailable: {ex.Message}");
        }
        finally
        {
            RefreshRecentActions();
            NotifyState();
        }
    }

    private async Task KeepDisplayChangeAsync()
    {
        try
        {
            var result = await _display.KeepAsync();
            if (!result.Succeeded)
                SetDisplayStatus(result.Detail);
        }
        catch (IOException ex)
        {
            SetDisplayStatus($"Could not confirm display change because audit logging failed: {ex.Message}");
        }
        catch (UnauthorizedAccessException ex)
        {
            SetDisplayStatus($"Could not confirm display change because audit logging was denied: {ex.Message}");
        }
        finally
        {
            RefreshRecentActions();
            NotifyState();
        }
    }

    private async Task RevertPendingDisplayAsync()
    {
        try
        {
            var result = await _display.RevertPendingAsync();
            if (!result.Succeeded)
                SetDisplayStatus(result.Detail);
        }
        catch (Win32Exception ex)
        {
            SetDisplayStatus($"Display revert failed: {ex.Message}");
        }
        catch (IOException ex)
        {
            SetDisplayStatus($"Display revert or audit log failed: {ex.Message}");
        }
        catch (UnauthorizedAccessException ex)
        {
            SetDisplayStatus($"Display revert or audit log access denied: {ex.Message}");
        }
        catch (InvalidOperationException ex)
        {
            SetDisplayStatus($"Display revert failed: {ex.Message}");
        }
        finally
        {
            RefreshRecentActions();
            NotifyState();
        }
    }

    private async Task RevertPreviousDisplayAsync()
    {
        try
        {
            var result = await _display.RevertToPreviousAsync();
            if (!result.Succeeded)
                SetDisplayStatus(result.Detail);
        }
        catch (Win32Exception ex)
        {
            SetDisplayStatus($"Display revert failed: {ex.Message}");
        }
        catch (IOException ex)
        {
            SetDisplayStatus($"Display revert or audit log failed: {ex.Message}");
        }
        catch (UnauthorizedAccessException ex)
        {
            SetDisplayStatus($"Display revert or audit log access denied: {ex.Message}");
        }
        catch (InvalidOperationException ex)
        {
            SetDisplayStatus($"Display revert failed: {ex.Message}");
        }
        finally
        {
            RefreshRecentActions();
            NotifyState();
        }
    }

    private void SwitchPowerPlan()
    {
        try
        {
            if (SelectedPowerPlanId is not Guid selectedPlan)
            {
                SetPowerPlanStatus("No available Windows power plan is selected.");
                return;
            }

            var result = _powerPlans.SwitchTo(selectedPlan);
            if (!result.Succeeded)
                SetPowerPlanStatus(result.Detail);
        }
        catch (IOException ex)
        {
            SetPowerPlanStatus($"Power-plan control or audit log failed: {ex.Message}");
        }
        catch (UnauthorizedAccessException ex)
        {
            SetPowerPlanStatus($"Power-plan control or audit log access denied: {ex.Message}");
        }
        catch (InvalidOperationException ex)
        {
            SetPowerPlanStatus($"Could not change Windows power plan: {ex.Message}");
        }
        finally
        {
            RefreshPowerPlans();
            RefreshRecentActions();
        }
    }

    private void RevertPreviousPowerPlan()
    {
        try
        {
            var result = _powerPlans.RevertToPrevious();
            if (!result.Succeeded)
                SetPowerPlanStatus(result.Detail);
        }
        catch (IOException ex)
        {
            SetPowerPlanStatus($"Power-plan revert or audit log failed: {ex.Message}");
        }
        catch (UnauthorizedAccessException ex)
        {
            SetPowerPlanStatus($"Power-plan revert or audit log access denied: {ex.Message}");
        }
        catch (InvalidOperationException ex)
        {
            SetPowerPlanStatus($"Could not restore Windows power plan: {ex.Message}");
        }
        finally
        {
            RefreshPowerPlans();
            RefreshRecentActions();
        }
    }

    public bool RevertPendingDisplayOnShutdown()
    {
        if (!_display.IsAwaitingConfirmation)
            return true;

        try
        {
            var result = _display.RevertPendingAsync(automatic: true).GetAwaiter().GetResult();
            RefreshRecentActions();
            NotifyState();
            return result.Succeeded || !_display.IsAwaitingConfirmation;
        }
        catch (Exception ex) when (ex is Win32Exception or IOException or UnauthorizedAccessException or DllNotFoundException or EntryPointNotFoundException or InvalidOperationException)
        {
            var displayWasRestored = !_display.IsAwaitingConfirmation;
            SetDisplayStatus(displayWasRestored
                ? $"Display was restored before closing, but the audit log could not be written: {ex.Message}"
                : $"Could not safely close while a display change is unconfirmed: {ex.Message}");
            return displayWasRestored;
        }
    }

    public void SyncSelectedPowerPlanToActive()
    {
        _powerPlans.Refresh();
        AvailablePowerPlans = _powerPlans.Plans;
        OnPropertyChanged(nameof(HasAvailablePowerPlans));
        OnPropertyChanged(nameof(HasDisplayRefreshRates));
        if (_powerPlans.ActivePlanId is Guid active &&
            AvailablePowerPlans.Any(plan => plan.Id == active))
        {
            SelectedPowerPlanId = active;
            return;
        }

        SelectedPowerPlanId = AvailablePowerPlans.FirstOrDefault()?.Id;
    }

    internal void RefreshPowerPlans()
    {
        _powerPlans.Refresh();
        AvailablePowerPlans = _powerPlans.Plans;
        OnPropertyChanged(nameof(HasAvailablePowerPlans));
        OnPropertyChanged(nameof(HasDisplayRefreshRates));
        if (SelectedPowerPlanId is Guid selected &&
            AvailablePowerPlans.Any(plan => plan.Id == selected))
            return;

        SelectedPowerPlanId = _powerPlans.ActivePlanId is Guid active &&
                              AvailablePowerPlans.Any(plan => plan.Id == active)
            ? active
            : AvailablePowerPlans.FirstOrDefault()?.Id;
    }

    private void RefreshRecentActions()
    {
        try
        {
            var recent = _auditLog.ReadRecent(4);
            RecentControlActions = recent.Count == 0
                ? "No OS control actions recorded in this session."
                : string.Join(Environment.NewLine, recent.Reverse());
            AuditStatus = string.Empty;
        }
        catch (IOException ex)
        {
            AuditStatus = $"Could not read control audit log: {ex.Message}";
        }
        catch (UnauthorizedAccessException ex)
        {
            AuditStatus = $"Control audit log access denied: {ex.Message}";
        }
    }

    private void OnControlStateChanged(object? sender, EventArgs e)
    {
        if (_dispatcher.CheckAccess())
            NotifyState();
        else if (!_dispatcher.HasShutdownStarted && !_dispatcher.HasShutdownFinished)
            _dispatcher.BeginInvoke(new Action(NotifyState));
    }

    private void OnAuditEntryWritten(object? sender, EventArgs e)
    {
        if (_dispatcher.CheckAccess())
            RefreshRecentActions();
        else if (!_dispatcher.HasShutdownStarted && !_dispatcher.HasShutdownFinished)
            _dispatcher.BeginInvoke(new Action(RefreshRecentActions));
    }

    private void NotifyState()
    {
        OnPropertyChanged(nameof(DisplayStatus));
        OnPropertyChanged(nameof(DisplayConfirmationText));
        OnPropertyChanged(nameof(IsDisplayChangePending));
        OnPropertyChanged(nameof(CanKeepDisplayChange));
        OnPropertyChanged(nameof(CanRevertToPreviousDisplay));
        OnPropertyChanged(nameof(PowerPlanStatus));
        OnPropertyChanged(nameof(CanRevertToPreviousPowerPlan));
        OnPropertyChanged(nameof(HasDisplayRefreshRates));
        OnPropertyChanged(nameof(HasAvailablePowerPlans));
        OnPropertyChanged(nameof(CanApplyDisplayRefreshRate));
        OnPropertyChanged(nameof(CanChangeDisplayRefreshRate));
    }

    private void SetDisplayStatus(string status)
    {
        _display.ReportStatus(status);
        NotifyState();
    }

    private void SetPowerPlanStatus(string status)
    {
        _powerPlans.ReportStatus(status);
        NotifyState();
    }

    public void Dispose() => _display.Dispose();
}
