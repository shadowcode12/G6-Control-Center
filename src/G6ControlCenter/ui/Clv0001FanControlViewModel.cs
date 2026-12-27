using System.Collections.ObjectModel;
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
    public const string ManualPresetLabel = "None / Manual";
    public const string FactoryDefaultPresetLabel = "Factory Default (Automatic)";

    private readonly IClv0001FanControlService _service;
    private readonly IControlAuditLog _auditLog;
    private readonly IFanPresetService _presetService;
    private readonly Dispatcher _dispatcher = Dispatcher.CurrentDispatcher;
    private readonly object _queueGate = new();
    private Task? _lastQueuedOperation;
    private int _pendingOperations;
    private bool _isUnlocked;
    private bool _autoRevertOnExit = true;
    private int _isApplyingFanCommand;
    private Clv0001FanMode? _selectedMode;
    private Clv0001FanMode _lastSyncedServiceMode = Clv0001FanMode.Automatic;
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
    private FanPreset? _selectedPreset;
    private string _activePresetName = ManualPresetLabel;
    private string _newPresetName = string.Empty;
    private bool _isResettingCurves;

    public Clv0001FanControlViewModel(
        IClv0001FanControlService service,
        IControlAuditLog auditLog,
        IFanPresetService? presetService = null)
    {
        _service = service ?? throw new ArgumentNullException(nameof(service));
        _auditLog = auditLog ?? throw new ArgumentNullException(nameof(auditLog));
        _presetService = presetService ?? new JsonFanPresetService();
        _service.StateChanged += OnServiceStateChanged;

        Presets = [];
        AutomaticModeCommand = new RelayCommand(_ => { ManualChangeOccurred?.Invoke(this, EventArgs.Empty); EnqueueCommand(SetAutomaticModeAsync); }, _ => true);
        MaximumModeCommand = new RelayCommand(_ => { ManualChangeOccurred?.Invoke(this, EventArgs.Empty); EnqueueCommand(SetMaximumModeAsync); }, _ => true);
        CustomModeCommand = new RelayCommand(_ => EnqueueCommand(SelectCustomModeAsync), _ => true);
        ApplyIncrementCommand = new RelayCommand(_ => { ManualChangeOccurred?.Invoke(this, EventArgs.Empty); EnqueueCommand(ApplyIncrementAsync); }, _ => true);
        ApplyCustomCurvesCommand = new RelayCommand(_ => { ManualChangeOccurred?.Invoke(this, EventArgs.Empty); EnqueueCommand(ApplyCustomCurvesAsync); }, _ => true);
        ResetFactoryCurveCommand = new RelayCommand(_ => ResetFactoryCurves(), _ => true);
        RestoreAutomaticCommand = new RelayCommand(_ => { ManualChangeOccurred?.Invoke(this, EventArgs.Empty); EnqueueCommand(RestoreAutomaticAsync); }, _ => true);
        ApplyPresetCommand = new RelayCommand(_ => { ManualChangeOccurred?.Invoke(this, EventArgs.Empty); EnqueueCommand(ApplySelectedPresetAsync); }, _ => true);
        SaveCurrentPresetCommand = new RelayCommand(_ => EnqueueCommand(SaveCurrentPresetAsync), _ => true);
        DeletePresetCommand = new RelayCommand(_ => EnqueueCommand(DeleteSelectedPresetAsync), _ => true);
        ResetFactoryPresetsCommand = new RelayCommand(_ => EnqueueCommand(ResetFactoryPresetsAsync), _ => true);

        RefreshFactoryCurve();
        RefreshAuditEntries();
    }

    public event EventHandler? ManualChangeOccurred;

    public ObservableCollection<FanPreset> Presets { get; }

    public FanPreset? SelectedPreset
    {
        get => _selectedPreset;
        set
        {
            if (SetProperty(ref _selectedPreset, value))
            {
                OnPropertyChanged(nameof(CanApplyPreset));
                OnPropertyChanged(nameof(CanDeletePreset));
            }
        }
    }

    public string ActivePresetName
    {
        get => _activePresetName;
        private set
        {
            if (SetProperty(ref _activePresetName, value))
                OnPropertyChanged(nameof(DiagnosticStatus));
        }
    }

    public string NewPresetName
    {
        get => _newPresetName;
        set
        {
            if (SetProperty(ref _newPresetName, value))
                OnPropertyChanged(nameof(CanSavePreset));
        }
    }

    public string PresetsPath => _presetService.PresetsPath;

    public bool IsApplyingFanCommand
    {
        get => Volatile.Read(ref _isApplyingFanCommand) != 0;
        private set
        {
            var next = value ? 1 : 0;
            if (Interlocked.Exchange(ref _isApplyingFanCommand, next) != next)
            {
                OnPropertyChanged();
                NotifyState();
            }
        }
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
    public bool CanControl => IsAvailable && IsUnlocked && !IsApplyingFanCommand;
    public bool CanApplyPreset => CanControl && SelectedPreset is not null;
    public bool CanSavePreset => !IsApplyingFanCommand && !string.IsNullOrWhiteSpace(NewPresetName);
    public bool CanDeletePreset => !IsApplyingFanCommand && SelectedPreset is { IsBuiltIn: false };
    public bool CanResetFactoryPresets => !IsApplyingFanCommand;
    public string UnlockToggleLabel => IsUnlocked ? "Fans Armed · Lock" : "Unlock Fan Control";
    public bool CanRestoreAutomatic => HasSessionOverride && !IsApplyingFanCommand;
    public string DiagnosticStatus => !IsAvailable
        ? StatusMessage.Contains("Access Denied", StringComparison.OrdinalIgnoreCase)
            ? "Access Denied (Elevate)"
            : "Unavailable"
        : IsUnlocked
            ? HasActivePreset
                ? $"Armed · Mode={ModeBadge} ({ActivePresetName})"
                : $"Armed · Mode={ModeBadge}"
            : "Locked (Safe Mode)";
    private bool HasActivePreset =>
        !string.IsNullOrWhiteSpace(ActivePresetName) &&
        !string.Equals(ActivePresetName, ManualPresetLabel, StringComparison.Ordinal);
    public string StatusMessage => _statusOverride ?? _service.StatusMessage;
    public string FactoryTableSummary => _service.FactoryTableSummary;
    public string ModeBadge => _service.ModeBadge;
    public int AppliedIncrementPercent => _service.CurrentIncrementPercent;
    public string TargetIncrementLabel => $"Target: {IncrementPercent}%";
    public string AppliedIncrementLabel => $"Applied: {AppliedIncrementPercent}%";
    public bool CanApplyIncrement =>
        CanEditAutomaticIncrement && IncrementPercent != AppliedIncrementPercent && !IsApplyingFanCommand;
    public string AuditEntries { get => _auditEntries; private set => SetProperty(ref _auditEntries, value); }
    public bool CanEditAutomaticIncrement => IsAvailable && IsUnlocked && SelectedMode == Clv0001FanMode.Automatic;
    public bool IsCustomEditorVisible => IsAvailable && IsUnlocked && SelectedMode == Clv0001FanMode.Custom;
    public Visibility AutomaticIncrementVisibility =>
        CanEditAutomaticIncrement ? Visibility.Visible : Visibility.Collapsed;
    public Visibility CustomEditorVisibility =>
        IsCustomEditorVisible ? Visibility.Visible : Visibility.Collapsed;
    public bool CanApplyCustomCurve => IsCustomEditorVisible && _isCurveValid && !IsApplyingFanCommand;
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
    public ICommand ApplyPresetCommand { get; }
    public ICommand SaveCurrentPresetCommand { get; }
    public ICommand DeletePresetCommand { get; }
    public ICommand ResetFactoryPresetsCommand { get; }

    public Task WaitForPendingOperationsAsync()
    {
        lock (_queueGate)
            return _lastQueuedOperation ?? Task.CompletedTask;
    }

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

        await LoadPresetsAsync();
        RefreshAuditEntries();
        NotifyState();
    }

    public async Task LoadPresetsAsync()
    {
        try
        {
            var loaded = await _presetService.LoadAsync(_service.FactoryFanTable);
            ReplacePresets(loaded, preserveSelection: true);
            if (_presetService.LastLoadRecoveredFromCorruption)
                _statusOverride = "Preset file was invalid and has been reset to built-in defaults.";
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            _statusOverride = $"Could not load fan presets: {ex.Message}";
        }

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

    public Task EnqueueModeSwitchAsync(Clv0001FanMode mode) =>
        EnqueueOperationAsync(mode switch
        {
            Clv0001FanMode.Automatic => SetAutomaticModeAsync,
            Clv0001FanMode.Maximum => SetMaximumModeAsync,
            Clv0001FanMode.Custom => SelectCustomModeAsync,
            _ => throw new ArgumentOutOfRangeException(nameof(mode))
        });

    private async Task SetAutomaticModeAsync()
    {
        var result = await _service.SetFanModeAsync(Clv0001FanMode.Automatic);
        if (result.Succeeded)
        {
            _lastSyncedServiceMode = _service.CurrentMode;
            SelectedMode = _service.CurrentMode;
            IncrementPercent = _service.CurrentIncrementPercent;
            ActivePresetName = ManualPresetLabel;
        }
        else
        {
            _statusOverride = result.Message;
        }
    }

    private async Task SetMaximumModeAsync()
    {
        var result = await _service.SetFanModeAsync(Clv0001FanMode.Maximum);
        if (result.Succeeded)
        {
            _lastSyncedServiceMode = _service.CurrentMode;
            SelectedMode = _service.CurrentMode;
            ActivePresetName = ManualPresetLabel;
        }
        else
        {
            _statusOverride = result.Message;
        }
    }

    private Task SelectCustomModeAsync()
    {
        SelectedMode = Clv0001FanMode.Custom;
        _statusOverride = "Custom selected · review both curves, then apply to activate.";
        NotifyState();
        return Task.CompletedTask;
    }

    private async Task ApplyIncrementAsync()
    {
        var result = await _service.SetFanIncrementAsync(IncrementPercent);
        if (result.Succeeded)
            ActivePresetName = ManualPresetLabel;
        else
            _statusOverride = result.Message;
    }

    private async Task ApplyCustomCurvesAsync()
    {
        if (!_isCurveValid)
            throw new InvalidOperationException(CurveValidationMessage);

        var result = await _service.ApplyCustomCurvesAsync(_cpuCurve, _gpuCurve);
        if (result.Succeeded)
        {
            _lastSyncedServiceMode = _service.CurrentMode;
            SelectedMode = _service.CurrentMode;
            ActivePresetName = ManualPresetLabel;
        }
        else
        {
            _statusOverride = result.Message;
        }
    }

    public Task RestoreAutomaticForEmergencyResetAsync() => EnqueueOperationAsync(RestoreAutomaticAsync);

    private async Task RestoreAutomaticAsync()
    {
        var result = await _service.RestoreAutomaticAsync();
        if (result.Succeeded)
        {
            _lastSyncedServiceMode = Clv0001FanMode.Automatic;
            SelectedMode = Clv0001FanMode.Automatic;
            IncrementPercent = 0;
            RefreshFactoryCurve();
            ActivePresetName = FactoryDefaultPresetLabel;
            var table = _service.FactoryFanTable;
            _statusOverride = $"Restored EC Default: Automatic (+0%) · CPU {table.CpuFan.T0}/{table.CpuFan.T1}/{table.CpuFan.T2}/100°C · GPU {table.GpuFan.T0}/{table.GpuFan.T1}/{table.GpuFan.T2}/100°C";
        }
        else
        {
            _statusOverride = result.Message;
        }
    }

    private async Task ApplySelectedPresetAsync()
    {
        var preset = SelectedPreset;
        if (preset is null)
        {
            _statusOverride = "Select a preset before applying.";
            return;
        }

        if (!IsAvailable || !IsUnlocked)
        {
            _statusOverride = "Unlock fan control for this session before applying a preset.";
            return;
        }

        if (!_presetService.ValidatePreset(preset, _service.FactoryFanTable, out var validationError))
        {
            _statusOverride = $"Preset '{preset.Name}' rejected: {validationError}";
            return;
        }

        if (!preset.TryGetFanMode(out var targetMode))
        {
            _statusOverride = $"Preset '{preset.Name}' has an unsupported mode '{preset.Mode}'.";
            return;
        }

        ApplyCurvesToEditor(preset.CpuCurve, preset.GpuCurve);

        if (targetMode == Clv0001FanMode.Automatic)
        {
            var modeResult = await _service.SetFanModeAsync(Clv0001FanMode.Automatic);
            if (!modeResult.Succeeded)
            {
                _statusOverride = modeResult.Message;
                return;
            }

            var incResult = await _service.SetFanIncrementAsync(preset.IncrementPercent);
            if (!incResult.Succeeded)
            {
                _statusOverride = incResult.Message;
                return;
            }

            IncrementPercent = preset.IncrementPercent;
            _lastSyncedServiceMode = _service.CurrentMode;
            SelectedMode = _service.CurrentMode;
            ActivePresetName = preset.Name;
            _statusOverride = $"Applied preset '{preset.Name}' · Automatic (+{preset.IncrementPercent}%).";
        }
        else if (targetMode == Clv0001FanMode.Maximum)
        {
            var modeResult = await _service.SetFanModeAsync(Clv0001FanMode.Maximum);
            if (!modeResult.Succeeded)
            {
                _statusOverride = modeResult.Message;
                return;
            }

            _lastSyncedServiceMode = _service.CurrentMode;
            SelectedMode = _service.CurrentMode;
            ActivePresetName = preset.Name;
            _statusOverride = $"Applied preset '{preset.Name}' · Maximum.";
        }
        else
        {
            var curveResult = await _service.ApplyCustomCurvesAsync(preset.CpuCurve, preset.GpuCurve);
            if (!curveResult.Succeeded)
            {
                _statusOverride = curveResult.Message;
                return;
            }

            _lastSyncedServiceMode = _service.CurrentMode;
            SelectedMode = _service.CurrentMode;
            ActivePresetName = preset.Name;
            _statusOverride = $"Applied preset '{preset.Name}' · Custom fan curves active.";
        }
    }

    private async Task SaveCurrentPresetAsync()
    {
        var name = NewPresetName.Trim();
        if (string.IsNullOrWhiteSpace(name))
        {
            _statusOverride = "Enter a preset name before saving.";
            return;
        }

        var mode = SelectedMode ?? _service.CurrentMode;
        var saved = await _presetService.SaveCurrentAsPresetAsync(
            name,
            mode,
            IncrementPercent,
            _cpuCurve,
            _gpuCurve,
            _service.FactoryFanTable);

        ReplacePresets(_presetService.Presets, preserveSelection: false, selectId: saved.Id);
        NewPresetName = string.Empty;
        _statusOverride = $"Saved preset '{saved.Name}' to presets.json.";
    }

    private async Task DeleteSelectedPresetAsync()
    {
        var preset = SelectedPreset;
        if (preset is null)
            return;

        if (preset.IsBuiltIn)
        {
            _statusOverride = "Built-in presets cannot be deleted. Use Reset Factory to restore defaults.";
            return;
        }

        await _presetService.DeletePresetAsync(preset.Id);
        if (string.Equals(ActivePresetName, preset.Name, StringComparison.Ordinal))
            ActivePresetName = ManualPresetLabel;

        ReplacePresets(_presetService.Presets, preserveSelection: false);
        _statusOverride = $"Deleted preset '{preset.Name}'.";
    }

    private async Task ResetFactoryPresetsAsync()
    {
        await _presetService.ResetToFactoryAnchorsAsync(_service.FactoryFanTable);
        RefreshFactoryCurve();
        IncrementPercent = 0;
        ActivePresetName = FactoryDefaultPresetLabel;
        ReplacePresets(_presetService.Presets, preserveSelection: true);
        var table = _service.FactoryFanTable;
        _statusOverride = $"Restored EC Default: Automatic (+0%) · CPU {table.CpuFan.T0}/{table.CpuFan.T1}/{table.CpuFan.T2}/100°C · GPU {table.GpuFan.T0}/{table.GpuFan.T1}/{table.GpuFan.T2}/100°C";
    }

    private void EnqueueCommand(Func<Task> operation) => _ = EnqueueOperationAsync(operation);

    private Task EnqueueOperationAsync(Func<Task> operation)
    {
        Task? previous;
        lock (_queueGate)
            previous = _lastQueuedOperation;

        if (previous is null || previous.IsCompleted)
        {
            var task = RunQueuedAsync(null, operation);
            lock (_queueGate)
                _lastQueuedOperation = task;
            return task;
        }

        var chained = RunQueuedAsync(previous, operation);
        lock (_queueGate)
            _lastQueuedOperation = chained;
        return chained;
    }

    private async Task RunQueuedAsync(Task? waitFor, Func<Task> operation)
    {
        IncrementPendingOperations();
        try
        {
            if (waitFor is not null)
            {
                try { await waitFor; }
                catch { /* Continue draining FIFO queue */ }
            }

            _statusOverride = null;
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
        finally
        {
            DecrementPendingOperations();
            if (_dispatcher.CheckAccess())
            {
                RefreshAuditEntries();
                NotifyState();
            }
            else if (!_dispatcher.HasShutdownStarted && !_dispatcher.HasShutdownFinished)
            {
                _ = _dispatcher.BeginInvoke(new Action(() =>
                {
                    RefreshAuditEntries();
                    NotifyState();
                }));
            }
        }
    }

    private void IncrementPendingOperations()
    {
        if (Interlocked.Increment(ref _pendingOperations) == 1)
            SetIsApplying(true);
    }

    private void DecrementPendingOperations()
    {
        if (Interlocked.Decrement(ref _pendingOperations) == 0)
            SetIsApplying(false);
    }

    private void SetIsApplying(bool value)
    {
        Interlocked.Exchange(ref _isApplyingFanCommand, value ? 1 : 0);
        if (_dispatcher.CheckAccess())
        {
            OnPropertyChanged(nameof(IsApplyingFanCommand));
            NotifyState();
            return;
        }

        if (!_dispatcher.HasShutdownStarted && !_dispatcher.HasShutdownFinished)
        {
            _dispatcher.BeginInvoke(new Action(() =>
            {
                OnPropertyChanged(nameof(IsApplyingFanCommand));
                NotifyState();
            }));
        }
    }

    private void ReplacePresets(
        IReadOnlyList<FanPreset> presets,
        bool preserveSelection,
        string? selectId = null)
    {
        var previousId = selectId ?? (preserveSelection ? SelectedPreset?.Id : null);
        Presets.Clear();
        foreach (var preset in presets)
            Presets.Add(preset);

        SelectedPreset = previousId is not null
            ? Presets.FirstOrDefault(p => string.Equals(p.Id, previousId, StringComparison.OrdinalIgnoreCase)) ?? Presets.FirstOrDefault()
            : Presets.FirstOrDefault();
    }

    private void ResetFactoryCurves()
    {
        RefreshFactoryCurve();
        IncrementPercent = 0;
        ActivePresetName = FactoryDefaultPresetLabel;
        var table = _service.FactoryFanTable;
        _statusOverride = $"Restored EC Default: Automatic (+0%) · CPU {table.CpuFan.T0}/{table.CpuFan.T1}/{table.CpuFan.T2}/100°C · GPU {table.GpuFan.T0}/{table.GpuFan.T1}/{table.GpuFan.T2}/100°C";
        NotifyState();
    }

    private void RefreshFactoryCurve()
    {
        var table = _service.FactoryFanTable;
        var cpu = IsCurveValidForEditor(table.CpuFan) ? table.CpuFan : FanCurveProfile.Default;
        var gpu = IsCurveValidForEditor(table.GpuFan) ? table.GpuFan : FanCurveProfile.Default;
        ApplyCurvesToEditor(cpu, gpu);
    }

    private void ApplyCurvesToEditor(FanCurveProfile cpu, FanCurveProfile gpu)
    {
        _isResettingCurves = true;
        try
        {
            CpuT1 = cpu.T1;
            CpuD1 = cpu.D1;
            CpuT2 = cpu.T2;
            CpuD2 = cpu.D2;
            GpuT1 = gpu.T1;
            GpuD1 = gpu.D1;
            GpuT2 = gpu.T2;
            GpuD2 = gpu.D2;
        }
        finally
        {
            _isResettingCurves = false;
        }

        UpdateCurveState();
    }

    private void UpdateCurveState()
    {
        if (_isResettingCurves)
            return;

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
        if (_service.HasSessionOverride && _service.CurrentMode != _lastSyncedServiceMode)
        {
            _lastSyncedServiceMode = _service.CurrentMode;
            _selectedMode = _service.CurrentMode;
            OnPropertyChanged(nameof(SelectedMode));
        }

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
        OnPropertyChanged(nameof(CanApplyPreset));
        OnPropertyChanged(nameof(CanSavePreset));
        OnPropertyChanged(nameof(CanDeletePreset));
        OnPropertyChanged(nameof(CanResetFactoryPresets));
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
