using System.IO;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using G6ControlCenter.Infrastructure;
using G6ControlCenter.Models;
using G6ControlCenter.Services;

namespace G6ControlCenter.UI;

public sealed class Clv0001FanControlViewModel : ObservableObject, IDisposable
{
    private readonly IClv0001FanControlService _service;
    private readonly IControlAuditLog _auditLog;
    private readonly Dispatcher _dispatcher = Dispatcher.CurrentDispatcher;
    private bool _isUnlocked;
    private bool _autoRevertOnExit = true;
    private Clv0001FanMode? _selectedMode;
    private int _incrementPercent;
    private int _cpuT1 = FanCurveProfile.Default.T1;
    private int _cpuD1 = FanCurveProfile.Default.D1;
    private int _cpuT2 = FanCurveProfile.Default.T2;
    private int _cpuD2 = FanCurveProfile.Default.D2;
    private int _gpuT1 = FanCurveProfile.Default.T1;
    private int _gpuD1 = FanCurveProfile.Default.D1;
    private int _gpuT2 = FanCurveProfile.Default.T2;
    private int _gpuD2 = FanCurveProfile.Default.D2;
    private double? _cpuTemperatureC;
    private double? _gpuTemperatureC;
    private int _cpuDutyPercent;
    private int _gpuDutyPercent;
    private string? _statusOverride;
    private string _auditEntries = "No fan-control audit entries recorded.";
    private FanCurveProfile _cpuCurve = FanCurveProfile.Default;
    private FanCurveProfile _gpuCurve = FanCurveProfile.Default;
    private string _curveValidationMessage = string.Empty;
    private bool _isCurveValid;

    public Clv0001FanControlViewModel(
        IClv0001FanControlService service,
        IControlAuditLog auditLog)
    {
        _service = service ?? throw new ArgumentNullException(nameof(service));
        _auditLog = auditLog ?? throw new ArgumentNullException(nameof(auditLog));
        _service.StateChanged += OnServiceStateChanged;

        AutomaticModeCommand = new RelayCommand(_ => RunOperationAsync(SetAutomaticModeAsync), _ => true);
        MaximumModeCommand = new RelayCommand(_ => RunOperationAsync(SetMaximumModeAsync), _ => true);
        CustomModeCommand = new RelayCommand(_ => SelectCustomMode(), _ => true);
        ApplyIncrementCommand = new RelayCommand(_ => RunOperationAsync(ApplyIncrementAsync), _ => true);
        ApplyCustomCurvesCommand = new RelayCommand(_ => RunOperationAsync(ApplyCustomCurvesAsync), _ => true);
        ResetFactoryCurveCommand = new RelayCommand(_ => ResetFactoryCurves(), _ => true);
        RestoreAutomaticCommand = new RelayCommand(_ => RunOperationAsync(RestoreAutomaticAsync), _ => true);
        RefreshFactoryCurve();
        RefreshAuditEntries();
    }

    public bool IsUnlocked
    {
        get => _isUnlocked;
        set
        {
            if (!SetProperty(ref _isUnlocked, value))
                return;

            OnPropertyChanged(nameof(UnlockToggleLabel));
            _service.SetUnlocked(value);
            _statusOverride = null;
            NotifyState();
        }
    }

    public bool AutoRevertOnExit
    {
        get => _autoRevertOnExit;
        set
        {
            if (!SetProperty(ref _autoRevertOnExit, value))
                return;

            _service.SetAutoRevertOnExit(value);
            NotifyState();
        }
    }

    public Clv0001FanMode? SelectedMode
    {
        get => _selectedMode;
        private set
        {
            if (SetProperty(ref _selectedMode, value))
                NotifyState();
        }
    }

    public int IncrementPercent
    {
        get => _incrementPercent;
        set
        {
            if (!SetProperty(ref _incrementPercent, Math.Clamp(value, 0, 100)))
                return;

            OnPropertyChanged(nameof(TargetIncrementLabel));
            OnPropertyChanged(nameof(CanApplyIncrement));
        }
    }

    public int CpuT1 { get => _cpuT1; set { if (SetProperty(ref _cpuT1, value)) UpdateCurveState(); } }
    public int CpuD1 { get => _cpuD1; set { if (SetProperty(ref _cpuD1, value)) UpdateCurveState(); } }
    public int CpuT2 { get => _cpuT2; set { if (SetProperty(ref _cpuT2, value)) UpdateCurveState(); } }
    public int CpuD2 { get => _cpuD2; set { if (SetProperty(ref _cpuD2, value)) UpdateCurveState(); } }
    public int GpuT1 { get => _gpuT1; set { if (SetProperty(ref _gpuT1, value)) UpdateCurveState(); } }
    public int GpuD1 { get => _gpuD1; set { if (SetProperty(ref _gpuD1, value)) UpdateCurveState(); } }
    public int GpuT2 { get => _gpuT2; set { if (SetProperty(ref _gpuT2, value)) UpdateCurveState(); } }
    public int GpuD2 { get => _gpuD2; set { if (SetProperty(ref _gpuD2, value)) UpdateCurveState(); } }

    public bool IsAvailable => _service.IsAvailable;
    public bool HasSessionOverride => _service.HasSessionOverride;
    public bool CanControl => IsAvailable && IsUnlocked;
    public string UnlockToggleLabel => IsUnlocked ? "Armed · Click to Lock" : "Unlock Fan Control";
    public bool CanRestoreAutomatic => HasSessionOverride;
    public string DiagnosticStatus => !IsAvailable
        ? StatusMessage.Contains("Access Denied", StringComparison.OrdinalIgnoreCase)
            ? "Access Denied (Elevate)"
            : "Unavailable"
        : IsUnlocked
            ? $"Armed · Mode={ModeBadge}"
            : "Locked (Safe Mode)";
    public string StatusMessage => _statusOverride ?? _service.StatusMessage;
    public string FactoryTableSummary => _service.FactoryTableSummary;
    public string ModeBadge => _service.ModeBadge;
    public int AppliedIncrementPercent => _service.CurrentIncrementPercent;
    public string TargetIncrementLabel => $"Target: {IncrementPercent}%";
    public string AppliedIncrementLabel => $"Applied: {AppliedIncrementPercent}%";
    public bool CanApplyIncrement =>
        CanEditAutomaticIncrement && IncrementPercent != AppliedIncrementPercent;
    public string AuditEntries { get => _auditEntries; private set => SetProperty(ref _auditEntries, value); }
    public bool CanEditAutomaticIncrement => IsAvailable && IsUnlocked && SelectedMode == Clv0001FanMode.Automatic;
    public bool IsCustomEditorVisible => IsAvailable && IsUnlocked && SelectedMode == Clv0001FanMode.Custom;
    public Visibility AutomaticIncrementVisibility =>
        CanEditAutomaticIncrement ? Visibility.Visible : Visibility.Collapsed;
    public Visibility CustomEditorVisibility =>
        IsCustomEditorVisible ? Visibility.Visible : Visibility.Collapsed;
    public bool CanApplyCustomCurve => IsCustomEditorVisible && _isCurveValid;
    public bool IsCurveValid => _isCurveValid;
    public string CurveValidationMessage => _curveValidationMessage;
    public FanCurveProfile CpuCurve => _cpuCurve;
    public FanCurveProfile GpuCurve => _gpuCurve;
    public PointCollection CpuCurvePoints => CreateCurvePoints(_cpuCurve);
    public PointCollection GpuCurvePoints => CreateCurvePoints(_gpuCurve);
    public double CpuMarkerX => MarkerX(_cpuTemperatureC);
    public double CpuMarkerY => MarkerY(_cpuDutyPercent);
    public double GpuMarkerX => MarkerX(_gpuTemperatureC);
    public double GpuMarkerY => MarkerY(_gpuDutyPercent);
    public Visibility CpuMarkerVisibility => _cpuTemperatureC.HasValue ? Visibility.Visible : Visibility.Collapsed;
    public Visibility GpuMarkerVisibility => _gpuTemperatureC.HasValue ? Visibility.Visible : Visibility.Collapsed;
    public string CpuMarkerCaption => FormatMarkerCaption(_cpuTemperatureC);
    public string GpuMarkerCaption => FormatMarkerCaption(_gpuTemperatureC);
    public string AutoRevertDescription => AutoRevertOnExit
        ? "Automatic mode + 0% increment will be restored at app exit."
        : "Auto-revert is off; an active fan override can remain after app exit.";
    public ICommand AutomaticModeCommand { get; }
    public ICommand MaximumModeCommand { get; }
    public ICommand CustomModeCommand { get; }
    public ICommand ApplyIncrementCommand { get; }
    public ICommand ApplyCustomCurvesCommand { get; }
    public ICommand ResetFactoryCurveCommand { get; }
    public ICommand RestoreAutomaticCommand { get; }

    public async Task InitializeAsync()
    {
        _statusOverride = null;
        try
        {
            await _service.InitializeAsync();
            RefreshFactoryCurve();
        }
        catch (IOException ex)
        {
            _statusOverride = $"Could not read the factory fan table: {ex.Message}";
        }
        catch (UnauthorizedAccessException ex)
        {
            _statusOverride = $"CLV0001 access denied: {ex.Message}";
        }
        catch (InvalidOperationException ex)
        {
            _statusOverride = $"CLV0001 fan control unavailable: {ex.Message}";
        }
        catch (System.ComponentModel.Win32Exception ex)
        {
            _statusOverride = $"CLV0001 fan control unavailable: {ex.Message}";
        }
        catch (DllNotFoundException ex)
        {
            _statusOverride = $"CLV0001 device API unavailable: {ex.Message}";
        }
        catch (EntryPointNotFoundException ex)
        {
            _statusOverride = $"CLV0001 device API unavailable: {ex.Message}";
        }

        RefreshAuditEntries();
        NotifyState();
    }

    public Task<Clv0001FanControlOperationResult> AutoRevertOnShutdownAsync() =>
        _service.AutoRevertOnShutdownAsync();

    public void RefreshFromService() => SyncServiceState();

    public void ReportStatus(string message)
    {
        _statusOverride = message;
        NotifyState();
    }

    public void UpdateLiveTemperatures(
        double? cpuTemperatureC,
        double? gpuTemperatureC,
        int cpuDutyPercent,
        int gpuDutyPercent)
    {
        _cpuTemperatureC = cpuTemperatureC;
        _gpuTemperatureC = gpuTemperatureC;
        _cpuDutyPercent = cpuDutyPercent;
        _gpuDutyPercent = gpuDutyPercent;
        OnPropertyChanged(nameof(CpuMarkerX));
        OnPropertyChanged(nameof(CpuMarkerY));
        OnPropertyChanged(nameof(GpuMarkerX));
        OnPropertyChanged(nameof(GpuMarkerY));
        OnPropertyChanged(nameof(CpuMarkerVisibility));
        OnPropertyChanged(nameof(GpuMarkerVisibility));
        OnPropertyChanged(nameof(CpuMarkerCaption));
        OnPropertyChanged(nameof(GpuMarkerCaption));
    }

    private async Task SetAutomaticModeAsync()
    {
        SelectedMode = Clv0001FanMode.Automatic;
        IncrementPercent = _service.CurrentIncrementPercent;
        await _service.SetFanModeAsync(Clv0001FanMode.Automatic);
    }

    private async Task SetMaximumModeAsync()
    {
        SelectedMode = Clv0001FanMode.Maximum;
        await _service.SetFanModeAsync(Clv0001FanMode.Maximum);
    }

    private void SelectCustomMode()
    {
        SelectedMode = Clv0001FanMode.Custom;
        _statusOverride = "Custom selected · review both curves, then apply to activate.";
        NotifyState();
    }

    private async Task ApplyIncrementAsync() =>
        await _service.SetFanIncrementAsync(IncrementPercent);

    private async Task ApplyCustomCurvesAsync()
    {
        if (!CanApplyCustomCurve)
            throw new InvalidOperationException(CurveValidationMessage);

        await _service.ApplyCustomCurvesAsync(_cpuCurve, _gpuCurve);
    }

    private async Task RestoreAutomaticAsync()
    {
        var result = await _service.RestoreAutomaticAsync();
        if (result.Succeeded)
        {
            SelectedMode = Clv0001FanMode.Automatic;
            IncrementPercent = 0;
        }
    }

    private async void RunOperationAsync(Func<Task> operation)
    {
        _statusOverride = null;
        try
        {
            await operation();
        }
        catch (IOException ex)
        {
            _statusOverride = $"Fan-control audit or I/O failed: {ex.Message}";
        }
        catch (UnauthorizedAccessException ex)
        {
            _statusOverride = $"Fan-control access denied: {ex.Message}";
        }
        catch (InvalidOperationException ex)
        {
            _statusOverride = ex.Message;
        }
        catch (ArgumentOutOfRangeException ex)
        {
            _statusOverride = ex.Message;
        }
        catch (OperationCanceledException ex)
        {
            _statusOverride = $"Fan-control operation canceled: {ex.Message}";
        }

        RefreshAuditEntries();
        NotifyState();
    }

    private void ResetFactoryCurves()
    {
        RefreshFactoryCurve();
        _statusOverride = "Curve editor reset to the cmd 13 factory anchors.";
        NotifyState();
    }

    private void RefreshFactoryCurve()
    {
        var table = _service.FactoryFanTable;
        var cpu = IsCurveValidForEditor(table.CpuFan) ? table.CpuFan : FanCurveProfile.Default;
        var gpu = IsCurveValidForEditor(table.GpuFan) ? table.GpuFan : FanCurveProfile.Default;
        CpuT1 = cpu.T1;
        CpuD1 = cpu.D1;
        CpuT2 = cpu.T2;
        CpuD2 = cpu.D2;
        GpuT1 = gpu.T1;
        GpuD1 = gpu.D1;
        GpuT2 = gpu.T2;
        GpuD2 = gpu.D2;
        UpdateCurveState();
    }

    private void UpdateCurveState()
    {
        var table = _service.FactoryFanTable;
        _cpuCurve = new FanCurveProfile(table.CpuFan.T0, table.CpuFan.D0, CpuT1, CpuD1, CpuT2, CpuD2);
        _gpuCurve = new FanCurveProfile(table.GpuFan.T0, table.GpuFan.D0, GpuT1, GpuD1, GpuT2, GpuD2);
        var cpuValid = Clv0001FanControlPacketBuilder.ValidateCurve(_cpuCurve, out var cpuError);
        var gpuValid = Clv0001FanControlPacketBuilder.ValidateCurve(_gpuCurve, out var gpuError);
        _isCurveValid = cpuValid && gpuValid;
        _curveValidationMessage = _isCurveValid
            ? "Both curves are monotonic and satisfy the minimum thermal/duty safety margins."
            : string.Join(" ", new[] { cpuError, gpuError }.Where(error => !string.IsNullOrWhiteSpace(error)));
        OnPropertyChanged(nameof(CpuCurve));
        OnPropertyChanged(nameof(GpuCurve));
        OnPropertyChanged(nameof(CpuCurvePoints));
        OnPropertyChanged(nameof(GpuCurvePoints));
        OnPropertyChanged(nameof(IsCurveValid));
        OnPropertyChanged(nameof(CurveValidationMessage));
        OnPropertyChanged(nameof(CanApplyCustomCurve));
    }

    private void RefreshAuditEntries()
    {
        try
        {
            var entries = _auditLog.ReadRecent(6);
            AuditEntries = entries.Count == 0
                ? "No fan-control audit entries recorded."
                : string.Join(Environment.NewLine, entries.Reverse());
        }
        catch (IOException ex)
        {
            AuditEntries = $"Could not read control-audit.log: {ex.Message}";
        }
        catch (UnauthorizedAccessException ex)
        {
            AuditEntries = $"Access denied reading control-audit.log: {ex.Message}";
        }
    }

    private void OnServiceStateChanged(object? sender, EventArgs e)
    {
        if (_dispatcher.CheckAccess())
        {
            SyncServiceState();
            return;
        }

        if (!_dispatcher.HasShutdownStarted && !_dispatcher.HasShutdownFinished)
            _dispatcher.BeginInvoke(new Action(SyncServiceState));
    }

    private void SyncServiceState()
    {
        _isUnlocked = _service.IsUnlocked;
        _autoRevertOnExit = _service.AutoRevertOnExit;
        _statusOverride = null;
        OnPropertyChanged(nameof(IsUnlocked));
        OnPropertyChanged(nameof(UnlockToggleLabel));
        OnPropertyChanged(nameof(AutoRevertOnExit));
        RefreshAuditEntries();
        NotifyState();
    }

    private void NotifyState()
    {
        OnPropertyChanged(nameof(IsAvailable));
        OnPropertyChanged(nameof(HasSessionOverride));
        OnPropertyChanged(nameof(CanControl));
        OnPropertyChanged(nameof(UnlockToggleLabel));
        OnPropertyChanged(nameof(CanRestoreAutomatic));
        OnPropertyChanged(nameof(StatusMessage));
        OnPropertyChanged(nameof(DiagnosticStatus));
        OnPropertyChanged(nameof(FactoryTableSummary));
        OnPropertyChanged(nameof(ModeBadge));
        OnPropertyChanged(nameof(AppliedIncrementPercent));
        OnPropertyChanged(nameof(AppliedIncrementLabel));
        OnPropertyChanged(nameof(TargetIncrementLabel));
        OnPropertyChanged(nameof(CanApplyIncrement));
        OnPropertyChanged(nameof(CanEditAutomaticIncrement));
        OnPropertyChanged(nameof(IsCustomEditorVisible));
        OnPropertyChanged(nameof(AutomaticIncrementVisibility));
        OnPropertyChanged(nameof(CustomEditorVisibility));
        OnPropertyChanged(nameof(CanApplyCustomCurve));
        OnPropertyChanged(nameof(AutoRevertDescription));
    }

    private static bool IsCurveValidForEditor(FanCurveProfile curve) =>
        Clv0001FanControlPacketBuilder.ValidateCurve(curve, out _);

    private static PointCollection CreateCurvePoints(FanCurveProfile curve) =>
    [
        ToPoint(curve.T0, curve.D0),
        ToPoint(curve.T1, curve.D1),
        ToPoint(curve.T2, curve.D2),
        ToPoint(curve.T3, curve.D3)
    ];

    private static Point ToPoint(int temperature, int duty) =>
        new(Math.Clamp(temperature, 0, 100) * 2.4, 100 - Math.Clamp(duty, 0, 100));

    private static double MarkerX(double? temperatureC) =>
        Math.Clamp(temperatureC ?? 0, 0, 100) * 2.4;

    private double MarkerY(int dutyPercent) =>
        100 - Math.Clamp(dutyPercent, 0, 100);

    private static string FormatMarkerCaption(double? temperatureC) =>
        temperatureC is double value ? $"Now: {value:0}°C" : "Now: N/A";

    public void Dispose() => _service.StateChanged -= OnServiceStateChanged;
}
