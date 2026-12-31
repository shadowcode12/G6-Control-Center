using System.ComponentModel;
using System.Windows;
using System.Windows.Input;
using System.Windows.Threading;
using G6ControlCenter.Infrastructure;
using G6ControlCenter.Services;

namespace G6ControlCenter.UI;

public sealed class GpuTuningViewModel : ObservableObject, IDisposable
{
    private readonly IGpuTuningService _service;
    private readonly Func<bool> _isUnlocked;
    private readonly Func<bool> _isNvidiaAvailable;
    private readonly Dispatcher _dispatcher = Dispatcher.CurrentDispatcher;

    private int _coreOffsetMHz;
    private int _memoryOffsetMHz;
    private bool _isClockLockEnabled;
    private int _maxClockLockMHz = 1800;
    private int _powerLimitWatts;
    private bool _requiresElevation;
    private bool _isOffsetsVbiosLocked;
    private bool _wasNvidiaAvailable;
    private bool _hasProbedOffsetsOnWake;
    private INotifyPropertyChanged? _telemetrySource;
    private string? _telemetryPropertyName;
    private string _statusMessage = "RTX 4060 GPU tuning locked (stock defaults).";

    public GpuTuningViewModel(
        IGpuTuningService service,
        Func<bool> isUnlocked,
        Func<bool> isNvidiaAvailable)
    {
        _service = service ?? throw new ArgumentNullException(nameof(service));
        _isUnlocked = isUnlocked ?? throw new ArgumentNullException(nameof(isUnlocked));
        _isNvidiaAvailable = isNvidiaAvailable ?? throw new ArgumentNullException(nameof(isNvidiaAvailable));
        _wasNvidiaAvailable = _isNvidiaAvailable();
        _service.StateChanged += OnServiceStateChanged;

        ApplyPresetCommand = new RelayCommand(param =>
        {
            if (param is string preset)
                SelectPreset(preset);
        }, _ => true);
        ApplyTuningCommand = new RelayCommand(_ => _ = ApplyTuningAsync(), _ => true);
        ResetDefaultCommand = new RelayCommand(_ => _ = ResetDefaultAsync(), _ => true);
        RefreshPowerLimitCommand = new RelayCommand(_ => _ = RefreshPowerLimitAsync(), _ => true);
        SetClockCapQuickCommand = new RelayCommand(param =>
        {
            if (param is string text && int.TryParse(text, out var mhz))
                _ = ApplyClockCapQuickAsync(mhz);
            else if (param is int value)
                _ = ApplyClockCapQuickAsync(value);
        }, _ => true);
    }

    public bool IsNvidiaAvailable => _isNvidiaAvailable();
    public bool IsDgpuAvailable => IsNvidiaAvailable;
    public bool IsUnlocked => _isUnlocked();
    public bool CanTune => IsNvidiaAvailable && IsUnlocked;
    public bool CanApplyGpuClockCap => CanTune;
    public bool IsOffsetsVbiosLocked
    {
        get => _isOffsetsVbiosLocked;
        private set
        {
            if (SetProperty(ref _isOffsetsVbiosLocked, value))
            {
                OnPropertyChanged(nameof(AreGpuOffsetsEditable));
                OnPropertyChanged(nameof(VbiosLockedBadgeVisibility));
            }
        }
    }
    public bool AreGpuOffsetsEditable => CanTune && !IsOffsetsVbiosLocked;
    public Visibility VbiosLockedBadgeVisibility => IsOffsetsVbiosLocked ? Visibility.Visible : Visibility.Collapsed;
    public bool HasSessionOverride => _service.HasSessionOverride;
    public bool RequiresElevation { get => _requiresElevation; private set => SetProperty(ref _requiresElevation, value); }
    public Visibility RelaunchAdminVisibility => RequiresElevation ? Visibility.Visible : Visibility.Collapsed;

    public int CoreOffsetMHz { get => _coreOffsetMHz; set => SetProperty(ref _coreOffsetMHz, Math.Clamp(value, NvmlGpuTuningService.MinCoreOffsetMHz, NvmlGpuTuningService.MaxCoreOffsetMHz)); }
    public int MemoryOffsetMHz { get => _memoryOffsetMHz; set => SetProperty(ref _memoryOffsetMHz, Math.Clamp(value, NvmlGpuTuningService.MinMemoryOffsetMHz, NvmlGpuTuningService.MaxMemoryOffsetMHz)); }
    public bool IsClockLockEnabled { get => _isClockLockEnabled; set => SetProperty(ref _isClockLockEnabled, value); }
    public int MaxClockLockMHz { get => _maxClockLockMHz; set => SetProperty(ref _maxClockLockMHz, Math.Clamp(value, NvmlGpuTuningService.MinClockLockMHz, NvmlGpuTuningService.MaxClockLockMHz)); }

    public int PowerLimitWatts { get => _powerLimitWatts; set => SetProperty(ref _powerLimitWatts, value); }
    public GpuPowerLimitInfo PowerLimitInfo => _service.CurrentState.PowerLimit;
    public bool IsPowerLimitAdjustable => PowerLimitInfo.IsAdjustable && CanTune;
    public string PowerLimitSummary => PowerLimitInfo.IsSupported
        ? PowerLimitInfo.IsAdjustable
            ? $"VBIOS Range: {PowerLimitInfo.MinWatts}W–{PowerLimitInfo.MaxWatts}W (Current {PowerLimitInfo.CurrentWatts}W)"
            : $"VBIOS Power Limit: {PowerLimitInfo.CurrentWatts}W (Read-only / Locked by VBIOS)"
        : "VBIOS Power Limit: Unavailable";

    public string StatusMessage { get => _statusMessage; private set => SetProperty(ref _statusMessage, value); }
    public string DiagnosticSummary => IsNvidiaAvailable ? _service.CurrentState.Summary : "dGPU Gated (Unavailable)";

    public ICommand ApplyPresetCommand { get; }
    public ICommand ApplyTuningCommand { get; }
    public ICommand ResetDefaultCommand { get; }
    public ICommand RefreshPowerLimitCommand { get; }
    public ICommand SetClockCapQuickCommand { get; }

    public void SubscribeToTelemetry(INotifyPropertyChanged source, string propertyName)
    {
        if (_telemetrySource is not null)
            _telemetrySource.PropertyChanged -= OnTelemetryPropertyChanged;

        _telemetrySource = source ?? throw new ArgumentNullException(nameof(source));
        _telemetryPropertyName = propertyName ?? throw new ArgumentNullException(nameof(propertyName));
        _telemetrySource.PropertyChanged += OnTelemetryPropertyChanged;
        NotifyAvailabilityOrLockChanged();
    }

    private void OnTelemetryPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (string.Equals(e.PropertyName, _telemetryPropertyName, StringComparison.Ordinal))
            NotifyAvailabilityOrLockChanged();
    }

    public void NotifyAvailabilityOrLockChanged()
    {
        var available = IsNvidiaAvailable;
        var wokeFromGated = !_wasNvidiaAvailable && available;
        _wasNvidiaAvailable = available;

        if (!available)
        {
            _hasProbedOffsetsOnWake = false;
            StatusMessage = "dGPU Gated — Wake RTX 4060 to enable GPU tuning.";
        }
        else if (wokeFromGated || !_hasProbedOffsetsOnWake)
        {
            _hasProbedOffsetsOnWake = true;
            if (StatusMessage.Contains("dGPU Gated", StringComparison.OrdinalIgnoreCase) ||
                StatusMessage.Contains("probing", StringComparison.OrdinalIgnoreCase))
            {
                StatusMessage = IsUnlocked
                    ? "RTX 4060 online — ready for GPU tuning."
                    : "RTX 4060 online — unlock GPU Tuning to apply changes.";
            }
            _ = ProbeOffsetsOnWakeAsync();
        }

        OnPropertyChanged(nameof(IsNvidiaAvailable));
        OnPropertyChanged(nameof(IsDgpuAvailable));
        OnPropertyChanged(nameof(IsUnlocked));
        OnPropertyChanged(nameof(CanTune));
        OnPropertyChanged(nameof(CanApplyGpuClockCap));
        OnPropertyChanged(nameof(AreGpuOffsetsEditable));
        OnPropertyChanged(nameof(IsPowerLimitAdjustable));
        OnPropertyChanged(nameof(PowerLimitSummary));
        OnPropertyChanged(nameof(DiagnosticSummary));
    }

    public async Task ProbeOffsetsOnWakeAsync()
    {
        if (!IsNvidiaAvailable)
            return;

        try
        {
            if (_service.HasPendingHardwareReset)
            {
                var flushed = await _service.FlushPendingResetIfAwakeAsync();
                if (!flushed.Success && _service.HasPendingHardwareReset)
                {
                    StatusMessage = flushed.Message;
                    NotifyState();
                    return;
                }
            }

            var probe = await _service.ProbeOffsetSupportAsync();
            if (!IsNvidiaAvailable)
                return;

            if (probe.NotSupported)
            {
                IsOffsetsVbiosLocked = true;
                StatusMessage = "RTX 4060 online · Offsets VBIOS Locked (Read-Only) · NVML Clock Cap enabled.";
            }
            else if (probe.Success)
            {
                IsOffsetsVbiosLocked = false;
                if (StatusMessage.Contains("dGPU Gated", StringComparison.OrdinalIgnoreCase) ||
                    StatusMessage.Contains("probing", StringComparison.OrdinalIgnoreCase))
                {
                    StatusMessage = IsUnlocked
                        ? "RTX 4060 online — ready for GPU tuning."
                        : "RTX 4060 online — unlock GPU Tuning to apply changes.";
                }
            }
        }
        catch
        {
            // Keep UI responsive on probe errors
        }

        NotifyState();
    }

    public async Task RefreshPowerLimitAsync()
    {
        var result = await _service.RefreshPowerLimitAsync();
        StatusMessage = result.Message;
        RequiresElevation = result.RequiresElevation;
        if (_service.CurrentState.PowerLimit.IsSupported)
            PowerLimitWatts = _service.CurrentState.PowerLimit.CurrentWatts;
        NotifyState();
    }

    public void SelectPreset(string preset)
    {
        switch (preset)
        {
            case "Stock":
                CoreOffsetMHz = 0;
                MemoryOffsetMHz = 0;
                IsClockLockEnabled = false;
                StatusMessage = "Preset selected: Stock Default (0 / 0 MHz, Unlocked).";
                break;
            case "Efficient":
                CoreOffsetMHz = 0;
                MemoryOffsetMHz = 0;
                MaxClockLockMHz = 1800;
                IsClockLockEnabled = true;
                StatusMessage = "Preset selected: Cool & Efficient (0 / 0 MHz, 1800 MHz cap).";
                break;
            case "GamingOC":
                CoreOffsetMHz = 120;
                MemoryOffsetMHz = 400;
                IsClockLockEnabled = false;
                StatusMessage = IsOffsetsVbiosLocked
                    ? "Preset selected: Gaming OC (offsets VBIOS locked on this GPU; clock cap unlocked)."
                    : "Preset selected: Gaming OC (+120 / +400 MHz, Unlocked).";
                break;
            default:
                return;
        }

        OnPropertyChanged(nameof(CoreOffsetMHz));
        OnPropertyChanged(nameof(MemoryOffsetMHz));
        OnPropertyChanged(nameof(IsClockLockEnabled));
        OnPropertyChanged(nameof(MaxClockLockMHz));
        NotifyState();
    }

    public async Task ApplyTuningAsync()
    {
        if (!IsNvidiaAvailable)
        {
            StatusMessage = "dGPU Gated — Wake RTX 4060 to enable GPU tuning.";
            return;
        }

        if (!IsUnlocked)
        {
            StatusMessage = "Unlock GPU Tuning before applying clock or power changes.";
            return;
        }

        try
        {
            var lockMHz = IsClockLockEnabled ? MaxClockLockMHz : 0;
            int? powerW = PowerLimitInfo.IsAdjustable ? PowerLimitWatts : null;
            var result = await _service.ApplyTuningAsync(CoreOffsetMHz, MemoryOffsetMHz, lockMHz, powerW);
            RequiresElevation = result.RequiresElevation;
            if (result.NotSupported && IsNvidiaAvailable && result.Message.Contains("VBIOS", StringComparison.OrdinalIgnoreCase))
                IsOffsetsVbiosLocked = true;
            StatusMessage = result.Message;
        }
        catch (Exception ex) when (ex is InvalidOperationException or ArgumentOutOfRangeException)
        {
            StatusMessage = ex.Message;
        }

        NotifyState();
    }

    public async Task ApplyClockCapQuickAsync(int maxClockMHz)
    {
        IsClockLockEnabled = maxClockMHz > 0;
        if (maxClockMHz > 0)
            MaxClockLockMHz = maxClockMHz;

        if (!IsNvidiaAvailable)
        {
            StatusMessage = "dGPU Gated — Wake RTX 4060 to enable GPU tuning.";
            NotifyState();
            return;
        }

        if (!IsUnlocked)
        {
            StatusMessage = "Unlock GPU Tuning before applying a clock cap.";
            NotifyState();
            return;
        }

        var coreToApply = IsOffsetsVbiosLocked ? 0 : CoreOffsetMHz;
        var memToApply = IsOffsetsVbiosLocked ? 0 : MemoryOffsetMHz;
        var result = await _service.ApplyTuningAsync(coreToApply, memToApply, maxClockMHz, null);
        RequiresElevation = result.RequiresElevation;
        StatusMessage = result.Message;
        NotifyState();
    }

    public async Task ResetDefaultAsync()
    {
        CoreOffsetMHz = 0;
        MemoryOffsetMHz = 0;
        IsClockLockEnabled = false;
        if (PowerLimitInfo.IsSupported && PowerLimitInfo.DefaultWatts > 0)
            PowerLimitWatts = PowerLimitInfo.DefaultWatts;

        if (!IsNvidiaAvailable)
        {
            StatusMessage = "dGPU Gated — UI reset to Stock Default (0 / 0 MHz, Unlocked).";
            NotifyState();
            return;
        }

        if (!IsUnlocked)
        {
            StatusMessage = "UI reset to Stock Default (0 / 0 MHz, Unlocked). Unlock GPU Tuning to apply to hardware.";
            NotifyState();
            return;
        }

        try
        {
            var result = await _service.ResetToStockAsync();
            RequiresElevation = result.RequiresElevation;
            StatusMessage = result.Message;
        }
        catch (Exception ex) when (ex is InvalidOperationException or ArgumentOutOfRangeException)
        {
            StatusMessage = ex.Message;
        }

        NotifyState();
    }

    public async Task<bool> AutoRevertOnShutdownAsync()
    {
        var result = await _service.AutoRevertOnShutdownAsync();
        StatusMessage = result.Message;
        NotifyState();
        return result.Success;
    }

    private void OnServiceStateChanged(object? sender, EventArgs e)
    {
        if (_dispatcher.CheckAccess())
        {
            NotifyState();
            return;
        }

        if (!_dispatcher.HasShutdownStarted && !_dispatcher.HasShutdownFinished)
            _dispatcher.BeginInvoke(new Action(NotifyState));
    }

    private void NotifyState()
    {
        OnPropertyChanged(nameof(HasSessionOverride));
        OnPropertyChanged(nameof(RelaunchAdminVisibility));
        OnPropertyChanged(nameof(VbiosLockedBadgeVisibility));
        OnPropertyChanged(nameof(AreGpuOffsetsEditable));
        OnPropertyChanged(nameof(CanApplyGpuClockCap));
        OnPropertyChanged(nameof(PowerLimitInfo));
        OnPropertyChanged(nameof(IsPowerLimitAdjustable));
        OnPropertyChanged(nameof(PowerLimitSummary));
        OnPropertyChanged(nameof(DiagnosticSummary));
    }

    public void Dispose()
    {
        if (_telemetrySource is not null)
            _telemetrySource.PropertyChanged -= OnTelemetryPropertyChanged;
        _service.StateChanged -= OnServiceStateChanged;
        _service.Dispose();
    }
}