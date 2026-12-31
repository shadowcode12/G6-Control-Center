using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Windows;
using System.Windows.Input;
using System.Windows.Threading;
using G6ControlCenter.Core.Capabilities;
using G6ControlCenter.Core.Models;
using G6ControlCenter.Infrastructure;
using G6ControlCenter.Models;
using G6ControlCenter.Security;
using G6ControlCenter.Services;
using G6ControlCenter.UI;

namespace G6ControlCenter.ViewModels;

public sealed class MainViewModel : ObservableObject, IDisposable
{
    private readonly SystemMetricsService _metrics = new();
    private readonly NvidiaSmiService _nvidia = new();
    private readonly NvmlTelemetryService _nvmlTelemetry = new();
    private readonly IgpuTelemetryService _igpuTelemetry = new();
    private readonly CpuPerformanceClockService _cpuClock = new();
    private readonly InsydeBridgeDiscoveryService _bridgeDiscovery = new();
    private readonly Clv0001ReadOnlyTelemetryProvider _clv0001Telemetry = new();
    private readonly IControlAuditLog _controlAuditLog;
    private readonly IUserPreferencesService _preferencesService;
    private readonly ISmartAutoConfigService _smartAutoConfigService;
    private readonly SmartAutoConfig _smartAutoConfig;
    private readonly AdaptivePerformanceEngine _adaptiveEngine;
    private readonly SmartAutoEngineState _smartAutoState = new();
    private readonly SemaphoreSlim _hardwareWriteGate = new(1, 1);
    private readonly SmartAutoApplyQueue _smartAutoApplyQueue;
    private readonly IDgpuPowerStateMonitor _dgpuPowerMonitor;
    private readonly IDgpuPowerControlService _dgpuPowerControlService;
    private readonly Func<bool> _isElevatedCheck;
    private readonly Func<CancellationToken, Task> _refreshGpuTelemetryOnceAsync;
    private bool _isDgpuToggling;
    private string _dgpuToggleStatus = "dGPU toggle ready";
    private bool _dgpuToggleRequiresElevation;
    private DgpuPowerState _lastDgpuPowerState = DgpuPowerState.Unknown;
    private bool _isDgpuAsleep;
    private double? _lastGpuLoadPercent;
    private double? _lastGpuTempC;
    private readonly IForegroundAppMonitor _foregroundMonitor = new Win32ForegroundAppMonitor();
    private readonly IWindowsPowerOverlayService _powerOverlayService;
    private readonly ISystemActivityMonitor _activityMonitor = new Win32SystemActivityMonitor();
    private bool _isDisplayOff;
    private bool _smartAutoEnabled;
    private bool _smartAutoNeedsInitialOverlaySync;
    private AdaptiveTier _smartAutoActiveTier = AdaptiveTier.Study;
    private string _smartAutoStatus = "Off · Click to enable adaptive switching.";
    private string _smartAutoTriggerText = "Idle · Click card to enable";
    private MasterProfileKind? _activeMasterProfile;
    private string _newGameProcess = string.Empty;
    private string _newEditingProcess = string.Empty;
    private readonly WorkspaceNavigationState _workspaceNavigation = new();
    private readonly RelayCommand _navigateWorkspaceCommand;
    private readonly RelayCommand _copyDiagnosticSummaryCommand;
    private readonly RelayCommand _openLogsFolderCommand;
    private readonly RelayCommand _applyMasterProfileCommand;
    private string _masterProfileStatus = "Choose a profile to coordinate display refresh, fan preset, and CPU power limits.";
    private double _cpuTemperaturePercent;
    private double _gpuTemperaturePercent;
    public ReadOnlyStatusViewModel ReadOnlyStatus { get; } = new();
    public BatteryTelemetryViewModel BatteryTelemetry { get; } = new();
    public DiagnosticsWorkspaceViewModel Diagnostics { get; } = new();
    public OsControlViewModel OsControls { get; }
    public Clv0001FanControlViewModel FanControl { get; }
    public SystemControlsViewModel SystemControls { get; }
    public GpuTuningViewModel GpuTuning { get; }
    public OptimizerViewModel Optimizer { get; }
    private readonly FanRpmDebouncer _cpuFanDebouncer = new();
    private readonly FanRpmDebouncer _gpuFanDebouncer = new();
    private string _cpuPowerDetail = "Not exposed in user-mode (zero Ring-0 drivers)";
    private HelpCenterViewModel? _helpCenter;
    private bool _cpuPowerUnlocked;
    private bool _batteryControlUnlocked;
    private bool _keyboardControlUnlocked;
    private bool _gpuTuningUnlocked;
    private bool _optimizerUnlocked;
    private bool _isApplyingSmartAuto;

    public bool FanControlUnlocked
    {
        get => FanControl.IsUnlocked;
        set
        {
            if (FanControl.IsUnlocked == value)
                return;
            FanControl.IsUnlocked = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(HardwareControlUnlocked));
            OnPropertyChanged(nameof(SafetyModeLabel));
            OnPropertyChanged(nameof(NeedsSmartAutoArm));
            if (value)
                ReapplySmartAutoOnUnlock("Fans");
        }
    }

    public bool CpuPowerUnlocked
    {
        get => _cpuPowerUnlocked;
        set
        {
            if (!SetProperty(ref _cpuPowerUnlocked, value))
                return;
            OnPropertyChanged(nameof(CpuPowerUnlockToggleLabel));
            SystemControls.NotifyLockStateChanged();
            UpdateCapabilities();
            OnPropertyChanged(nameof(SafetyModeLabel));
            OnPropertyChanged(nameof(NeedsSmartAutoArm));
            if (value)
                ReapplySmartAutoOnUnlock("CPU Power");
        }
    }

    public bool BatteryControlUnlocked
    {
        get => _batteryControlUnlocked;
        set
        {
            if (!SetProperty(ref _batteryControlUnlocked, value))
                return;
            OnPropertyChanged(nameof(BatteryUnlockToggleLabel));
            SystemControls.NotifyLockStateChanged();
            UpdateCapabilities();
            OnPropertyChanged(nameof(SafetyModeLabel));
        }
    }

    public bool KeyboardControlUnlocked
    {
        get => _keyboardControlUnlocked;
        set
        {
            if (!SetProperty(ref _keyboardControlUnlocked, value))
                return;
            OnPropertyChanged(nameof(KeyboardUnlockToggleLabel));
            SystemControls.NotifyLockStateChanged();
            UpdateCapabilities();
            OnPropertyChanged(nameof(SafetyModeLabel));
        }
    }

    public string CpuPowerUnlockToggleLabel => CpuPowerUnlocked ? "CPU Power Armed · Lock" : "Unlock CPU Power";
    public string BatteryUnlockToggleLabel => BatteryControlUnlocked ? "Battery Armed · Lock" : "Unlock Battery Control";
    public string KeyboardUnlockToggleLabel => KeyboardControlUnlocked ? "Keyboard Armed · Lock" : "Unlock Keyboard Control";
    public bool GpuTuningUnlocked
    {
        get => _gpuTuningUnlocked;
        set
        {
            if (!SetProperty(ref _gpuTuningUnlocked, value))
                return;
            OnPropertyChanged(nameof(GpuUnlockToggleLabel));
            GpuTuning.NotifyAvailabilityOrLockChanged();
            UpdateCapabilities();
            OnPropertyChanged(nameof(SafetyModeLabel));
            if (value)
                ReapplySmartAutoOnUnlock("GPU");
        }
    }
    public string GpuUnlockToggleLabel => GpuTuningUnlocked ? "GPU Armed · Lock" : "Unlock GPU Tuning";

    public bool OptimizerUnlocked
    {
        get => _optimizerUnlocked;
        set
        {
            if (!SetProperty(ref _optimizerUnlocked, value))
                return;
            OnPropertyChanged(nameof(OptimizerUnlockToggleLabel));
            OnPropertyChanged(nameof(QuickArmFansAndCpu));
            OnPropertyChanged(nameof(QuickArmLabel));
            Optimizer.NotifyLockStateChanged();
            UpdateCapabilities();
            OnPropertyChanged(nameof(SafetyModeLabel));
            if (value)
                ReapplySmartAutoOnUnlock("Optimizer");
        }
    }
    public string OptimizerUnlockToggleLabel => OptimizerUnlocked ? "Optimizer Armed · Lock" : "Unlock Optimizer";

    public bool QuickArmFansAndCpu
    {
        get => FanControl.IsUnlocked && CpuPowerUnlocked && OptimizerUnlocked;
        set
        {
            FanControlUnlocked = value;
            CpuPowerUnlocked = value;
            OptimizerUnlocked = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(QuickArmLabel));
        }
    }
    public string QuickArmLabel => QuickArmFansAndCpu ? "Fans + CPU + Optimizer Armed" : "Quick Arm (Fans + CPU + Optimizer)";

    public bool HardwareControlUnlocked
    {
        get => FanControl.IsUnlocked || CpuPowerUnlocked || BatteryControlUnlocked || KeyboardControlUnlocked || GpuTuningUnlocked || OptimizerUnlocked;
        set
        {
            FanControlUnlocked = value;
            CpuPowerUnlocked = value;
            BatteryControlUnlocked = value;
            KeyboardControlUnlocked = value;
            GpuTuningUnlocked = value;
            OptimizerUnlocked = value;
        }
    }
    public SparklineSeriesViewModel CpuLoadSparkline { get; } = new();
    public SparklineSeriesViewModel CpuTemperatureSparkline { get; } = new(60, fixedMin: 30, fixedMax: 100);
    public SparklineSeriesViewModel GpuUtilizationSparkline { get; } = new();
    public SparklineSeriesViewModel GpuTemperatureSparkline { get; } = new();
    public SparklineSeriesViewModel CpuFanRpmSparkline { get; } = new(60, fixedMin: 0, fixedMax: 6500);
    public SparklineSeriesViewModel GpuFanRpmSparkline { get; } = new(60, fixedMin: 0, fixedMax: 6500);
    public SparklineSeriesViewModel BatteryPowerRateSparkline { get; } = new();
    private readonly Dispatcher _dispatcher = Dispatcher.CurrentDispatcher;
    private readonly DispatcherTimer _timer;
    private CancellationTokenSource? _gpuPollingCts;
    private CancellationTokenSource? _clv0001PollingCts;
    private bool _isRunning;
    private string _status = "Ready · monitoring";
    private string _diagnosticActionStatus = string.Empty;
    private string _lastUpdated = "Waiting for first sample…";
    private string _cpuValue = "—";
    private string _memoryValue = "—";
    private string _memoryDetail = "—";
    private string _driveValue = "—";
    private string _driveDetail = "—";
    private string _uptimeValue = "—";
    private double _cpuUsage;
    private double _memoryUsage;
    private double _driveUsage;

    private string _gpuName = "Detecting NVIDIA GPU…";
    private string _gpuStatus = "Waiting for NVIDIA driver telemetry…";
    private string _gpuUsageValue = "—";
    private string _gpuTemperatureValue = "—";
    private string _gpuMemoryValue = "—";
    private string _gpuPowerValue = "—";
    private string _gpuUsageDetail = "GPU utilization";
    private string _gpuTemperatureDetail = "Driver-reported GPU core temperature";
    private string _gpuMemoryDetail = "Dedicated video memory";
    private string _gpuPowerDetail = "Driver-reported board power";
    private string _gpuCoreClockValue = "N/A";
    private string _gpuMemoryClockValue = "N/A";
    private double _gpuUsage;
    private double _gpuMemoryUsage;

    private string _cpuTemperatureValue = "Detecting…";
    private string _cpuTemperatureDetail = "Hardware sensor scan";
    private string _cpuClockValue = "Sampling…";
    private string _cpuClockDetail = "Windows Processor Performance counter";
    private string _cpuPowerValue = "N/A";
    private string _cpuFanRpmValue = "Waiting…";
    private string _cpuFanDutyValue = "N/A";
    private double _cpuFanDutyPercent;
    private string _gpuFanRpmValue = "Waiting…";
    private string _gpuFanDutyValue = "N/A";
    private double _gpuFanDutyPercent;
    private string _gpuEcTemperatureValue = "N/A";
    private string _gpuHotSpotTemperatureValue = "N/A";
    private string _gpuMemoryJunctionTemperatureValue = "N/A";
    private string _intelGpuStatusValue = "N/A";
    private string _intelGpuCoreClockValue = "N/A";
    private string _intelGpu3dLoadValue = "N/A";
    private string _intelGpuDecodeLoadValue = "N/A";
    private string _intelGpuSharedMemoryValue = "N/A";
    private string _hardwareSensorStatus = "CLV0001 read-only EC telemetry (zero Ring-0 drivers)";
    private string _cpuSensorSubtitle = "CLV0001 read-only EC telemetry";
    private string _clv0001TelemetryStatus = "Unavailable";
    private string _clv0001TelemetryDetail = "Waiting for the whitelisted telemetry response.";
    private string _oemBridgeValue = "Checking…";
    private string _oemBridgeDetail = "CLV0001 Insyde device interface";
    private bool _minimizeToTrayOnClose = true;
    private bool _isMinimizedToTray;
    private bool _trayAvailable;
    private bool _isClv0001Published;
    private bool _isClv0001TelemetryAvailable;
    private bool _isNvidiaAvailable;
    private bool _isCpuTempAvailable;
    private bool _isFanRpmAvailable;
    private bool _isBatteryTelemetryAvailable;
    private HardwareCapabilitySnapshot _capabilities = HardwareCapabilitySnapshot.Create();
    private string _capabilitySummary = HardwareCapabilitySnapshot.Create().Summary;

    // 4-state GPU UI status (never shows "Sleeping (D3)" or "0W" for AwakePausedOnBattery)
    private GpuUiState _gpuUiState = GpuUiState.Active;

    private readonly StartupProfileService _startupProfile;
    private readonly IClv0001FanControlService _fanService;
    private readonly ICpuPowerTuningService _cpuPowerService;
    private readonly IWindowsCpuTuningService _cpuTuningService;
    private readonly IOemPowerModeService _oemPowerModeService;
    private readonly IGpuTuningService _gpuTuningService;
    private readonly Func<IReadOnlyList<string>> _getActiveGpuProcesses;
    private readonly Func<TimeSpan, CancellationToken, Task> _dgpuDelayAsync;
    private readonly AutoRefreshRateCoordinator _autoRefreshRateCoordinator = new();
    private readonly ISystemPowerStatusReader _powerStatusReader = new WindowsSystemPowerStatusReader();
    private int _isAutoRefreshSwitching;
    private int _dgpuToggleInFlight;
    private bool? _lastKnownIsOnAc;

    public Func<IReadOnlyList<string>, bool>? ConfirmDgpuOff { get; set; }
    private bool _startWithWindows;
    private int _startWithWindowsTouched;

    public bool StartWithWindows
    {
        get => _startWithWindows;
        set
        {
            if (value == _startWithWindows)
                return;
            Interlocked.Exchange(ref _startWithWindowsTouched, 1);
            if (WindowsStartupRegistration.SetEnabled(value))
                _startWithWindows = value;
            else
                DiagnosticActionStatus = "Could not change Windows startup. Run as Administrator from a folder inside Program Files.";
            OnPropertyChanged();
        }
    }

    internal async Task RefreshStartWithWindowsAsync(
        Func<bool>? queryEnabled = null,
        Func<Action, Task>? dispatch = null)
    {
        var query = queryEnabled ?? WindowsStartupRegistration.IsEnabled;
        bool enabled;
        try
        {
            enabled = await Task.Run(query).ConfigureAwait(false);
        }
        catch
        {
            return;
        }

        if (Volatile.Read(ref _startWithWindowsTouched) != 0)
            return;

        if (_dispatcher.HasShutdownStarted || _dispatcher.HasShutdownFinished)
            return;

        void Apply()
        {
            if (Volatile.Read(ref _startWithWindowsTouched) != 0)
                return;

            // Update backing field directly so refreshing never invokes WindowsStartupRegistration.SetEnabled.
            if (_startWithWindows == enabled)
                return;

            _startWithWindows = enabled;
            OnPropertyChanged(nameof(StartWithWindows));
        }

        if (dispatch is not null)
            await dispatch(Apply).ConfigureAwait(false);
        else
            await _dispatcher.InvokeAsync(Apply).Task.ConfigureAwait(false);
    }

    public bool RestoreSettingsOnStartup
    {
        get => _startupProfile.Current.RestoreOnStartup;
        set
        {
            _startupProfile.SetRestoreOnStartup(value);
            OnPropertyChanged();
        }
    }

    private async Task InitializeFanAndRestoreAsync()
    {
        var saved = _startupProfile.Current;
        await FanControl.InitializeAsync();
        await RestoreStartupProfileAsync(saved, isColdStart: true);
    }

    public Task RestoreAfterResumeAsync() => RestoreStartupProfileAsync(_startupProfile.Current, isColdStart: false);

    /// <summary>Re-applies saved user selections after cold boot, restart, or sleep.</summary>
    internal async Task RestoreStartupProfileAsync(StartupProfile saved, bool isColdStart = false)
    {
        _startupProfile.Restoring = true;
        try
        {
            // 1. Always re-apply persistent dGPU OFF unconditionally (even when RestoreOnStartup was saved as false
            // by an older version like v3.4.0). BIOS POST powers RTX 4060 back ON on every restart/cold boot.
            var shouldDisableDgpu = saved.DgpuDisabled || _dgpuPowerControlService.IsDisabledByApp;
            if (shouldDisableDgpu && _isElevatedCheck())
            {
                SmartAutoEnabled = false;
                if (_dgpuPowerMonitor.QueryPowerState() != DgpuPowerState.HardwareGated)
                {
                    if (isColdStart)
                        await _dgpuDelayAsync(TimeSpan.FromMilliseconds(1500), CancellationToken.None);

                    await _hardwareWriteGate.WaitAsync();
                    try
                    {
                        var dgpuResult = await _dgpuPowerControlService.SetDgpuEnabledAsync(false);
                        // Cold boot CLV0001 / NVPCF can take ~5-8s to become ready; retry up to 2 more times if not blocked by model gate.
                        var modelGateBlocked = !string.IsNullOrWhiteSpace(((IClv0001SystemControlChannel)_clv0001Telemetry).WriteBlockReason);
                        for (var attempt = 1; attempt <= 2 && !dgpuResult.Succeeded && !modelGateBlocked; attempt++)
                        {
                            await _dgpuDelayAsync(TimeSpan.FromMilliseconds(2500), CancellationToken.None);
                            dgpuResult = await _dgpuPowerControlService.SetDgpuEnabledAsync(false);
                        }

                        if (dgpuResult.VerifiedTargetState || dgpuResult.ObservedPowerState == DgpuPowerState.HardwareGated)
                            ApplyDgpuHardwareGatedSnapshot();
                        else if (dgpuResult.ObservedPowerState == DgpuPowerState.AsleepD3)
                            ApplyDgpuAsleepSnapshot();

                        DgpuToggleStatus = dgpuResult.Message;
                        NotifyDgpuToggleStateChanged();
                        _controlAuditLog.Write(new ControlAuditEntry(
                            DateTimeOffset.UtcNow,
                            "Startup Restore · dGPU OFF",
                            dgpuResult.Succeeded ? ControlAction.Applied : ControlAction.Failed,
                            "Boot/Resume (ON)",
                            "OFF",
                            dgpuResult.Message));
                    }
                    finally
                    {
                        _hardwareWriteGate.Release();
                    }
                }
                else
                {
                    ApplyDgpuHardwareGatedSnapshot();
                    DgpuToggleStatus = Clv0001DgpuPowerControlService.StatusOffVerified;
                    NotifyDgpuToggleStateChanged();
                }
            }

            if (!saved.RestoreOnStartup)
                return;

            // Smart Auto manages fans/CPU/GPU/OEM mode itself, so skip those when Smart Auto is active.
            if (SmartAutoEnabled)
                return;

            // 2. Restore Fan, CPU Power Limits, and OEM Power Mode when CLV0001 is available.
            if (_fanService.IsAvailable)
            {
                if (saved.Fan is { } fan)
                {
                    FanControlUnlocked = true;
                    if (fan.Mode == Clv0001FanMode.Custom)
                    {
                        if (fan.CpuCurve is not null && fan.GpuCurve is not null)
                            await _fanService.ApplyCustomCurvesAsync(fan.CpuCurve, fan.GpuCurve);
                    }
                    else
                    {
                        var result = await _fanService.SetFanModeAsync(fan.Mode);
                        if (result.Succeeded && fan.Mode == Clv0001FanMode.Automatic)
                            await _fanService.SetFanIncrementAsync(fan.IncrementPercent);
                    }
                    FanControl.RefreshFromService();
                }

                if (saved.CpuPower is { } cpu)
                {
                    CpuPowerUnlocked = true;
                    await _cpuPowerService.ApplyLimitsAsync(cpu.Pl1Watts, cpu.Pl2Watts, cpu.Pl4Watts);
                    SystemControls.CpuPl1Watts = cpu.Pl1Watts;
                    SystemControls.CpuPl2Watts = cpu.Pl2Watts;
                    SystemControls.CpuPl4Watts = cpu.Pl4Watts;
                }

                if (saved.OemPowerModeIndex is byte oemMode && _isElevatedCheck())
                {
                    CpuPowerUnlocked = true;
                    _ = await _oemPowerModeService.SetModeAsync(oemMode);
                }
            }

            // 3. Restore Windows CPU tuning (Turbo / EPP / Max Processor State).
            if (saved.CpuTuning is { } cpuTune)
            {
                CpuPowerUnlocked = true;
                _ = await _cpuTuningService.ApplyAsync(cpuTune.TurboBoostMode, cpuTune.Epp, cpuTune.MaxProcessorStatePercent);
                SystemControls.CpuTurboBoostMode = cpuTune.TurboBoostMode;
                SystemControls.CpuEpp = cpuTune.Epp;
                SystemControls.CpuMaxProcessorStatePercent = cpuTune.MaxProcessorStatePercent;
            }

            // 4. Restore GPU tuning only when the user did NOT disable the dGPU and it is online.
            if (!saved.DgpuDisabled && saved.GpuTuning is { } gpu && _isNvidiaAvailable)
            {
                GpuTuningUnlocked = true;
                _ = await _gpuTuningService.ApplyTuningAsync(
                    gpu.CoreOffsetMHz,
                    gpu.MemoryOffsetMHz,
                    gpu.MaxClockLockMHz,
                    gpu.PowerLimitWatts);
            }
        }
        catch (Exception ex) when (ex is InvalidOperationException or ArgumentException or System.IO.IOException or UnauthorizedAccessException)
        {
            DiagnosticActionStatus = $"Could not restore saved settings: {ex.Message}";
        }
        finally
        {
            _startupProfile.Restoring = false;
        }
    }

    public MainViewModel()
        : this(new JsonUserPreferencesService(), new JsonFanPresetService(auditLog: new FileControlAuditLog()))
    {
    }

    public MainViewModel(
        IUserPreferencesService preferencesService,
        IFanPresetService presetService)
        : this(preferencesService, presetService, powerOverlayService: null)
    {
    }

    internal sealed record DgpuPowerDependencies(
        IDgpuPowerStateMonitor? DgpuPowerMonitor = null,
        IDgpuPowerControlService? DgpuPowerControlService = null,
        INvpcfDeviceController? NvpcfController = null,
        Func<bool>? IsElevated = null,
        Action? ShutdownNvml = null,
        Func<bool>? ProbeLiveNvml = null,
        Func<CancellationToken, Task>? RefreshGpuTelemetryAsync = null,
        Func<TimeSpan, CancellationToken, Task>? DelayAsync = null,
        IControlAuditLog? AuditLog = null,
        IDgpuOffStateStore? OffStateStore = null,
        Func<IReadOnlyList<string>>? GetActiveGpuProcesses = null,
        Func<IReadOnlyList<string>, bool>? ConfirmDgpuOff = null,
        string? StartupProfilePath = null);

    internal MainViewModel(
        IUserPreferencesService preferencesService,
        IFanPresetService presetService,
        IWindowsPowerOverlayService? powerOverlayService,
        DgpuPowerDependencies? dgpuDeps = null)
    {
        _preferencesService = preferencesService ?? throw new ArgumentNullException(nameof(preferencesService));
        _controlAuditLog = dgpuDeps?.AuditLog ?? new FileControlAuditLog();
        _dgpuPowerMonitor = dgpuDeps?.DgpuPowerMonitor ?? new CfgMgr32DgpuPowerStateMonitor();
        _isElevatedCheck = dgpuDeps?.IsElevated ?? IsProcessElevated;
        _refreshGpuTelemetryOnceAsync = dgpuDeps?.RefreshGpuTelemetryAsync ?? RefreshGpuTelemetryOnceAsync;
        _getActiveGpuProcesses = dgpuDeps?.GetActiveGpuProcesses ?? _nvmlTelemetry.GetActiveProcessNames;
        _dgpuDelayAsync = dgpuDeps?.DelayAsync ?? Task.Delay;
        ConfirmDgpuOff = dgpuDeps?.ConfirmDgpuOff;
        _dgpuPowerControlService = dgpuDeps?.DgpuPowerControlService ?? new Clv0001DgpuPowerControlService(
            _clv0001Telemetry,
            dgpuDeps?.NvpcfController ?? new CfgMgr32NvpcfDeviceController(),
            _dgpuPowerMonitor,
            dgpuDeps?.ShutdownNvml ?? _nvmlTelemetry.Shutdown,
            _controlAuditLog,
            dgpuDeps?.ProbeLiveNvml ?? (() => _nvmlTelemetry.TryRead(out var snap, out _) && snap.IsAvailable),
            dgpuDeps?.DelayAsync,
            dgpuDeps?.OffStateStore);
        _startupProfile = new StartupProfileService(path: dgpuDeps?.StartupProfilePath, auditLog: _controlAuditLog);
        _powerOverlayService = powerOverlayService ?? new WindowsPowerOverlayService(auditLog: _controlAuditLog);
        _smartAutoConfigService = new JsonSmartAutoConfigService(auditLog: _controlAuditLog);
        _smartAutoConfig = _smartAutoConfigService.Load();
        _adaptiveEngine = new AdaptivePerformanceEngine(_smartAutoConfig);
        _smartAutoApplyQueue = new SmartAutoApplyQueue(
            ApplySmartAutoRequestAsync,
            () => !SmartAutoEnabled,
            _hardwareWriteGate);
        var loadedPrefs = _preferencesService.Load();
        _minimizeToTrayOnClose = loadedPrefs.MinimizeToTrayOnClose;
        _pauseKeyboardEffectsOnBattery = loadedPrefs.PauseKeyboardEffectsOnBattery;
        _fanService = new Clv0001FanControlService(_clv0001Telemetry, _controlAuditLog);
        _cpuPowerService = new Clv0001CpuPowerTuningService(_clv0001Telemetry, _controlAuditLog, () => CpuPowerUnlocked);
        _cpuTuningService = new WindowsCpuTuningService(_controlAuditLog, () => CpuPowerUnlocked);
        _oemPowerModeService = new Clv0001OemPowerModeService(_clv0001Telemetry, _controlAuditLog, () => CpuPowerUnlocked);
        _gpuTuningService = new NvmlGpuTuningService(_controlAuditLog, () => GpuTuningUnlocked, () => _isNvidiaAvailable);
        _fanService.StateChanged += (_, _) => _startupProfile.TrackFan(_fanService);
        _cpuPowerService.StateChanged += (_, _) => _startupProfile.TrackCpuPower(_cpuPowerService.CurrentState);
        _cpuTuningService.StateChanged += (_, _) => _startupProfile.TrackCpuTuning(_cpuTuningService.CurrentState);
        _gpuTuningService.StateChanged += (_, _) => _startupProfile.TrackGpuTuning(_gpuTuningService.CurrentState);
        // Query WindowsStartupRegistration asynchronously in Start() to avoid blocking window launch on schtasks.exe.
        _startWithWindows = false;
        FanControl = new Clv0001FanControlViewModel(
            _fanService,
            _controlAuditLog,
            presetService ?? throw new ArgumentNullException(nameof(presetService)));
        SystemControls = new SystemControlsViewModel(
            new Clv0001BatteryChargeControlService(_clv0001Telemetry, _controlAuditLog, () => BatteryControlUnlocked),
            _oemPowerModeService,
            new Win32DisplayRefreshService(auditLog: _controlAuditLog),
            () => CpuPowerUnlocked,
            new Clv0001KeyboardLightingService(_clv0001Telemetry, _controlAuditLog, () => KeyboardControlUnlocked),
            _cpuPowerService,
            isBatteryUnlocked: () => BatteryControlUnlocked,
            isKeyboardUnlocked: () => KeyboardControlUnlocked,
            lightingEngine: new KeyboardLightingEngine(_clv0001Telemetry, _controlAuditLog, () => KeyboardControlUnlocked),
            thermalTempProvider: GetMaxThermalTemperatureC,
            cpuTuningService: _cpuTuningService)
        {
            PauseKeyboardEffectsOnBattery = _pauseKeyboardEffectsOnBattery
        };
        SystemControls.OemPowerModeApplied += (_, modeIndex) => _startupProfile.TrackOemPowerMode(modeIndex);
        GpuTuning = new GpuTuningViewModel(
            _gpuTuningService,
            () => GpuTuningUnlocked,
            () => _isNvidiaAvailable);
        GpuTuning.SubscribeToTelemetry(this, nameof(IsNvidiaAvailable));
        Optimizer = new OptimizerViewModel(
            new SystemOptimizerService(
                _controlAuditLog,
                () => OptimizerUnlocked,
                new WindowsPowerPlanControlBackend(),
                getForegroundPid: () => _foregroundMonitor.GetActiveProcessId(),
                isGameProcess: name => SmartAutoV2Evaluator.IsGameProcess(AdaptivePerformanceEngine.NormalizeProcessName(name), _smartAutoConfig),
                getTrackedGamingPid: () => _smartAutoState.TrackedWorkloadTier == AdaptiveTier.Gaming ? _smartAutoState.TrackedWorkloadPid : null),
            () => OptimizerUnlocked);
        OsControls = new OsControlViewModel(auditLog: _controlAuditLog);
        FanControl.ManualChangeOccurred += (_, _) =>
        {
            if (!_isApplyingSmartAuto)
                PauseSmartAutoForManualOverride();
        };
        SystemControls.ManualChangeOccurred += (_, _) =>
        {
            if (!_isApplyingSmartAuto)
                PauseSmartAutoForManualOverride();
        };
        SystemControls.PropertyChanged += (_, args) =>
        {
            if (args.PropertyName is
                nameof(SystemControlsViewModel.ActiveKeyboardEffectMode) or
                nameof(SystemControlsViewModel.SelectedKeyboardEffectSpeed) or
                nameof(SystemControlsViewModel.SelectedColorName) or
                nameof(SystemControlsViewModel.KeyboardHexPreview) or
                nameof(SystemControlsViewModel.KeyboardQuickSummary))
            {
                OnPropertyChanged(nameof(KeyboardQuickChip));
                OnPropertyChanged(nameof(KeyboardQuickSummary));
                OnPropertyChanged(nameof(KeyboardQuickDotHex));
                OnPropertyChanged(nameof(KeyboardDedupSummary));
            }
        };
        ArmFansAndCpuCommand = new RelayCommand(_ =>
        {
            FanControlUnlocked = true;
            CpuPowerUnlocked = true;
            OnPropertyChanged(nameof(NeedsSmartAutoArm));
        }, _ => true);
        FanControl.PropertyChanged += (_, args) =>
        {
            if (args.PropertyName is nameof(FanControl.IsAvailable) or nameof(FanControl.IsUnlocked))
            {
                SystemControls.NotifyLockStateChanged();
                OnPropertyChanged(nameof(FanControlUnlocked));
                OnPropertyChanged(nameof(HardwareControlUnlocked));
                UpdateCapabilities();
                OnPropertyChanged(nameof(SafetyModeLabel));
                OnPropertyChanged(nameof(DiagnosticProviderInventory));
            }
        };
        ReadOnlyStatus.PropertyChanged += (_, args) =>
        {
            if (args.PropertyName == nameof(ReadOnlyStatus.Providers))
                OnPropertyChanged(nameof(DiagnosticProviderInventory));
        };

        _workspaceNavigation.PropertyChanged += (_, _) =>
        {
            OnPropertyChanged(nameof(ActiveWorkspace));
            OnPropertyChanged(nameof(WorkspaceEyebrow));
            OnPropertyChanged(nameof(WorkspaceTitle));
            OnPropertyChanged(nameof(WorkspaceSubtitle));
            if (ActiveWorkspace == Workspace.Diagnostics)
                Diagnostics.RefreshDriverInventory();
            else if (ActiveWorkspace == Workspace.HelpCenter)
                _helpCenter?.RefreshSecurityStatus();
            else if (ActiveWorkspace == Workspace.Performance)
                OsControls.SyncSelectedPowerPlanToActive();
            else if (ActiveWorkspace == Workspace.Monitoring)
                FlushMonitoringSparklines();
            else if (ActiveWorkspace == Workspace.Optimizer)
                RefreshOptimizerIfDue(force: true);
        };
        _navigateWorkspaceCommand = new RelayCommand(
            parameter => _workspaceNavigation.NavigateTo((Workspace)parameter!),
            parameter => parameter is Workspace workspace && Enum.IsDefined(workspace));
        _copyDiagnosticSummaryCommand = new RelayCommand(_ => CopyDiagnosticSummary(), _ => true);
        _openLogsFolderCommand = new RelayCommand(_ => OpenLogsFolder(), _ => true);
        _applyMasterProfileCommand = new RelayCommand(param =>
        {
            if (param is MasterProfileKind kind)
                _ = ApplyMasterProfileAsync(kind, isManualOverride: true);
            else if (param is string text && Enum.TryParse<MasterProfileKind>(text, ignoreCase: true, out var parsed))
                _ = ApplyMasterProfileAsync(parsed, isManualOverride: true);
        }, _ => true);
        AddGameProcessCommand = new RelayCommand(_ => AddCustomGameProcess(), _ => true);
        RemoveGameProcessCommand = new RelayCommand(p => { if (p is string s) RemoveCustomGameProcess(s); }, _ => true);
        AddEditingProcessCommand = new RelayCommand(_ => AddCustomEditingProcess(), _ => true);
        RemoveEditingProcessCommand = new RelayCommand(p => { if (p is string s) RemoveCustomEditingProcess(s); }, _ => true);
        ToggleSmartAutoCommand = new RelayCommand(_ => SmartAutoEnabled = !SmartAutoEnabled, _ => true);
        TurnDgpuOnCommand = new RelayCommand(_ => _ = SetDgpuEnabledAsync(true), _ => CanToggleDgpu);
        TurnDgpuOffCommand = new RelayCommand(_ => _ = SetDgpuEnabledAsync(false), _ => CanToggleDgpu);
        BatteryTelemetry.ChargeRateSampled += (value, displayValue) =>
            BatteryPowerRateSparkline.Record(value, displayValue);
        BatteryTelemetry.PropertyChanged += (_, args) =>
        {
            if (args.PropertyName == nameof(BatteryTelemetryViewModel.IsAvailable))
            {
                _isBatteryTelemetryAvailable = BatteryTelemetry.IsAvailable;
                UpdateCapabilities();
            }
            else if (args.PropertyName == nameof(BatteryTelemetryViewModel.PowerSource))
            {
                _ = TryUpdateKnownAcPowerState();
                SystemControls.NotifyBatteryPowerState(IsOnBatteryPower());
            }
        };
        FanControl.PropertyChanged += (_, args) =>
        {
            if (args.PropertyName is nameof(FanControl.ModeBadge) or nameof(FanControl.StatusMessage) or nameof(FanControl.ActivePresetName))
            {
                OnPropertyChanged(nameof(SafetyModeLabel));
                OnPropertyChanged(nameof(DiagnosticProviderInventory));
            }
        };

        _timer = new DispatcherTimer(DispatcherPriority.Background)
        {
            Interval = TimeSpan.FromSeconds(1)
        };
        _timer.Tick += (_, _) => Refresh();
    }

    public string Status
    {
        get => _status;
        private set
        {
            if (SetProperty(ref _status, value))
                OnPropertyChanged(nameof(FooterStatus));
        }
    }
    public string LastUpdated
    {
        get => _lastUpdated;
        private set
        {
            if (SetProperty(ref _lastUpdated, value))
                OnPropertyChanged(nameof(FooterStatus));
        }
    }
    public string FooterStatus => $"{Status}  ·  {LastUpdated}";
    public Workspace ActiveWorkspace => _workspaceNavigation.ActiveWorkspace;
    public ICommand NavigateWorkspaceCommand => _navigateWorkspaceCommand;
    public ICommand CopyDiagnosticSummaryCommand => _copyDiagnosticSummaryCommand;
    public ICommand OpenLogsFolderCommand => _openLogsFolderCommand;
    public ICommand ApplyMasterProfileCommand => _applyMasterProfileCommand;
    public ICommand AddGameProcessCommand { get; }
    public ICommand RemoveGameProcessCommand { get; }
    public ICommand AddEditingProcessCommand { get; }
    public ICommand RemoveEditingProcessCommand { get; }
    public ICommand ToggleSmartAutoCommand { get; }
    public ICommand TurnDgpuOnCommand { get; }
    public ICommand TurnDgpuOffCommand { get; }
    public ICommand ArmFansAndCpuCommand { get; }
    public bool NeedsSmartAutoArm => SmartAutoEnabled && (!FanControl.IsUnlocked || !CpuPowerUnlocked);
    public bool IsEcoBackgroundMode { get => _isEcoBackgroundMode; private set => SetProperty(ref _isEcoBackgroundMode, value); }
    public bool IsWindowFocused { get => _isWindowFocused; private set => SetProperty(ref _isWindowFocused, value); }
    public int ActiveTelemetryIntervalMs => IsEcoBackgroundMode
        ? (IsTrayThermalWakeActive ? 2000 : 4000)
        : IsWindowFocused ? 1000 : 2000;
    public string PollingModeLabel => IsEcoBackgroundMode
        ? (IsTrayThermalWakeActive ? "Tray Thermal 2s" : "Tray Deep-Sleep 4s")
        : IsWindowFocused ? "Active 1s" : "Background 2s";
    public string KeyboardDedupSummary => SystemControls.KeyboardDedupSummary;
    public string EcBusHealthSummary => SystemControls.EcBusHealthSummary;
    private bool IsTrayThermalWakeActive =>
        (GetMaxThermalTemperatureC() >= 75.0) ||
        (SmartAutoEnabled && SmartAutoActiveTier == AdaptiveTier.Gaming);
    private bool _isEcoBackgroundMode;
    private bool _isWindowFocused = true;
    private bool _pauseKeyboardEffectsOnBattery;
    private long _lastOptimizerPollTickMs = long.MinValue;
    private bool _startupTrimDone;

    public bool PauseKeyboardEffectsOnBattery
    {
        get => _pauseKeyboardEffectsOnBattery;
        set
        {
            if (!SetProperty(ref _pauseKeyboardEffectsOnBattery, value))
                return;
            SystemControls.PauseKeyboardEffectsOnBattery = value;
            _preferencesService.Save(new UserPreferences
            {
                MinimizeToTrayOnClose = _minimizeToTrayOnClose,
                PauseKeyboardEffectsOnBattery = value
            });
        }
    }

    public void SetWindowFocused(bool focused)
    {
        if (!SetProperty(ref _isWindowFocused, focused))
            return;
        _timer.Interval = TimeSpan.FromMilliseconds(ActiveTelemetryIntervalMs);
        OnPropertyChanged(nameof(ActiveTelemetryIntervalMs));
        OnPropertyChanged(nameof(PollingModeLabel));
        if (focused && ActiveWorkspace == Workspace.Monitoring)
            FlushMonitoringSparklines();
        else if (focused && ActiveWorkspace == Workspace.Optimizer)
            RefreshOptimizerIfDue(force: true);
    }

    public void SetWindowMinimizedToTray(bool minimized)
    {
        IsMinimizedToTray = minimized;
        IsEcoBackgroundMode = minimized;
        _timer.Interval = TimeSpan.FromMilliseconds(ActiveTelemetryIntervalMs);
        SystemControls.SetKeyboardUiMinimized(minimized);
        OnPropertyChanged(nameof(ActiveTelemetryIntervalMs));
        OnPropertyChanged(nameof(PollingModeLabel));
        if (minimized)
        {
            GC.Collect(2, GCCollectionMode.Optimized, blocking: false);
            SystemOptimizerService.TrimOwnWorkingSetQuietly();
        }
        else if (ActiveWorkspace == Workspace.Monitoring)
            FlushMonitoringSparklines();
        else if (ActiveWorkspace == Workspace.Optimizer)
            RefreshOptimizerIfDue(force: true);
    }

    public void SetDisplayOn(bool isDisplayOn)
    {
        _isDisplayOff = !isDisplayOn;
        SystemControls.SetDisplayOn(isDisplayOn);
        OnPropertyChanged(nameof(EcBusHealthSummary));
        OnPropertyChanged(nameof(KeyboardDedupSummary));
    }

    private bool ShouldRebuildMonitoringVisuals =>
        !IsEcoBackgroundMode && IsWindowFocused && ActiveWorkspace == Workspace.Monitoring;

    private void FlushMonitoringSparklines()
    {
        CpuLoadSparkline.FlushPoints();
        CpuTemperatureSparkline.FlushPoints();
        GpuUtilizationSparkline.FlushPoints();
        GpuTemperatureSparkline.FlushPoints();
        CpuFanRpmSparkline.FlushPoints();
        GpuFanRpmSparkline.FlushPoints();
        BatteryPowerRateSparkline.FlushPoints();
    }

    private void RefreshOptimizerIfDue(bool force)
    {
        if (ActiveWorkspace != Workspace.Optimizer || IsEcoBackgroundMode)
            return;
        var nowTick = Environment.TickCount64;
        if (!force && _lastOptimizerPollTickMs != long.MinValue && nowTick - _lastOptimizerPollTickMs < 2500)
            return;
        _lastOptimizerPollTickMs = nowTick;
        _ = Optimizer.RefreshSummaryAsync(includeProcessScan: true);
    }
    public bool SmartAutoEnabled
    {
        get => _smartAutoEnabled;
        set
        {
            if (!SetProperty(ref _smartAutoEnabled, value))
                return;
            if (value)
            {
                _activeMasterProfile = null;
                _smartAutoNeedsInitialOverlaySync = true;
                SmartAutoTriggerText = "Monitoring AC, load & apps…";
                SmartAutoStatus = $"Active: {_smartAutoActiveTier} · Monitoring AC/load/apps…";
            }
            else
            {
                _smartAutoNeedsInitialOverlaySync = false;
                SmartAutoTriggerText = "Adaptive mode off";
                SmartAutoStatus = "Off · Click to enable adaptive switching.";
            }
            NotifySmartAutoAndProfileState();
        }
    }
    public bool IsSmartAutoActive => SmartAutoEnabled;
    public string SmartAutoAccentState => SmartAutoEnabled ? "Active" : "Off";
    public string SmartAutoBadgeText => SmartAutoEnabled ? "ON" : "OFF";
    public string SmartAutoTierBadge => $"Auto → {SmartAutoActiveTier}";
    public string SmartAutoTriggerText { get => _smartAutoTriggerText; private set => SetProperty(ref _smartAutoTriggerText, value); }
    public string SmartAutoToggleLabel => SmartAutoEnabled ? "Smart Auto: ON" : "Smart Auto: OFF";
    public MasterProfileKind? ActiveMasterProfile
    {
        get => _activeMasterProfile;
        private set
        {
            if (SetProperty(ref _activeMasterProfile, value))
                NotifySmartAutoAndProfileState();
        }
    }
    public bool IsStudyActive => !SmartAutoEnabled && _activeMasterProfile == MasterProfileKind.Study;
    public bool IsEntertainmentActive => !SmartAutoEnabled && _activeMasterProfile == MasterProfileKind.Entertainment;
    public bool IsEditingActive => !SmartAutoEnabled && _activeMasterProfile == MasterProfileKind.Editing;
    public bool IsGamingActive => !SmartAutoEnabled && _activeMasterProfile == MasterProfileKind.Gaming;
    public GpuUiState GpuUiState => _gpuUiState;
    public DgpuPowerState LastDgpuPowerState => _lastDgpuPowerState;
    public bool IsDgpuOnlineUi => _gpuUiState == GpuUiState.Active;
    public bool IsDgpuSleepingOrGated => _gpuUiState is GpuUiState.AsleepD3 or GpuUiState.HardwareGated;
    public bool IsDgpuPausedOnBattery => _gpuUiState == GpuUiState.AwakePausedOnBattery;
    /// <summary>True only when the dGPU is genuinely in D3 sleep or PCIe hardware-gated (never when AwakePausedOnBattery).</summary>
    public bool IsDgpuGated => IsDgpuSleepingOrGated;

    public static GpuUiState ResolveGpuUiState(
        bool isOnBattery,
        bool matchedGameRunning,
        bool isNvidiaAvailable,
        DgpuPowerState dgpuPowerState)
    {
        if (dgpuPowerState == DgpuPowerState.HardwareGated)
            return GpuUiState.HardwareGated;

        if (dgpuPowerState == DgpuPowerState.AsleepD3 && (!isOnBattery || !matchedGameRunning))
            return GpuUiState.AsleepD3;

        if (isOnBattery && !matchedGameRunning)
            return GpuUiState.AwakePausedOnBattery;

        return isNvidiaAvailable ? GpuUiState.Active : GpuUiState.Active;
    }

    public string DgpuPowerStatusLabel =>
        _gpuUiState switch
        {
            GpuUiState.Active => "RTX 4060 Online",
            GpuUiState.AwakePausedOnBattery => "Awake · NVML paused on DC",
            GpuUiState.AsleepD3 => "RTX 4060 Sleeping (D3)",
            GpuUiState.HardwareGated => "Hardware Gated (iGPU-Only · 0W)",
            _ => "RTX 4060 Status Unknown"
        };

    public string DgpuPowerDetailedLabel =>
        _gpuUiState switch
        {
            GpuUiState.Active => _isNvidiaAvailable ? $"Online · {_gpuName}" : "Online (no driver telemetry)",
            GpuUiState.AwakePausedOnBattery => "Awake · NVML paused on DC (not in D3 sleep)",
            GpuUiState.AsleepD3 => "RTX 4060 in PCI D3 sleep state (0W)",
            GpuUiState.HardwareGated => "Hardware Gated (iGPU-Only · 0W)",
            _ => "RTX 4060 Status Unknown"
        };

    public string DgpuPowerValue =>
        _gpuUiState switch
        {
            GpuUiState.Active when _isNvidiaAvailable => _gpuPowerValue,
            GpuUiState.AwakePausedOnBattery => "Paused (DC)",
            GpuUiState.AsleepD3 => "0 W (D3 sleep)",
            GpuUiState.HardwareGated => "0 W (hardware gated)",
            _ => "N/A"
        };

    public string GpuDashboardChipText =>
        _gpuUiState switch
        {
            GpuUiState.AwakePausedOnBattery => "Awake · NVML paused on DC",
            GpuUiState.AsleepD3 => "iGPU Mode · D3 Sleep",
            GpuUiState.HardwareGated => "Hardware Gated · 0W",
            _ => string.Empty
        };

    public string GpuSleepBadgeText =>
        _gpuUiState switch
        {
            GpuUiState.AsleepD3 => "RTX 4060 sleeping (0W)",
            GpuUiState.HardwareGated => "Hardware Gated (iGPU-Only · 0W)",
            _ => string.Empty
        };

    public string GpuSleepBannerTitle =>
        _gpuUiState switch
        {
            GpuUiState.AsleepD3 => "RTX 4060 Sleeping (D3 · Zero Power Draw)",
            GpuUiState.HardwareGated => "Hardware Gated (iGPU-Only · 0W)",
            _ => string.Empty
        };

    public string GpuSleepBannerSubtitle =>
        _gpuUiState switch
        {
            GpuUiState.AsleepD3 => "PCI D3 sleep detected via cfgmgr32. NVML polling stays paused until the RTX 4060 wakes.",
            GpuUiState.HardwareGated => "dGPU is powered off / hardware-gated (0W). Telemetry resumes automatically when turned back ON.",
            _ => string.Empty
        };

    private void NotifyGpuUiStateChanged()
    {
        OnPropertyChanged(nameof(GpuUiState));
        OnPropertyChanged(nameof(LastDgpuPowerState));
        OnPropertyChanged(nameof(IsDgpuOnlineUi));
        OnPropertyChanged(nameof(IsDgpuSleepingOrGated));
        OnPropertyChanged(nameof(IsDgpuPausedOnBattery));
        OnPropertyChanged(nameof(IsDgpuGated));
        OnPropertyChanged(nameof(DgpuPowerStatusLabel));
        OnPropertyChanged(nameof(DgpuPowerDetailedLabel));
        OnPropertyChanged(nameof(DgpuPowerValue));
        OnPropertyChanged(nameof(GpuDashboardChipText));
        OnPropertyChanged(nameof(GpuSleepBadgeText));
        OnPropertyChanged(nameof(GpuSleepBannerTitle));
        OnPropertyChanged(nameof(GpuSleepBannerSubtitle));
        NotifyDgpuToggleStateChanged();
    }

    public bool IsDgpuPowerOffActive =>
        _gpuUiState == GpuUiState.HardwareGated ||
        _lastDgpuPowerState == DgpuPowerState.HardwareGated;
    public bool IsDgpuPowerOnActive => !IsDgpuPowerOffActive;
    public bool IsDgpuToggling
    {
        get => _isDgpuToggling;
        private set
        {
            if (SetProperty(ref _isDgpuToggling, value))
                OnPropertyChanged(nameof(CanToggleDgpu));
        }
    }
    public bool CanToggleDgpu => !_isDgpuToggling;
    public string DgpuToggleStatus { get => _dgpuToggleStatus; private set => SetProperty(ref _dgpuToggleStatus, value); }
    public bool DgpuToggleRequiresElevation
    {
        get => _dgpuToggleRequiresElevation;
        private set
        {
            if (SetProperty(ref _dgpuToggleRequiresElevation, value))
                OnPropertyChanged(nameof(DgpuToggleAdminHintVisibility));
        }
    }
    public Visibility DgpuToggleAdminHintVisibility => DgpuToggleRequiresElevation ? Visibility.Visible : Visibility.Collapsed;

    private void NotifyDgpuToggleStateChanged()
    {
        OnPropertyChanged(nameof(IsDgpuPowerOffActive));
        OnPropertyChanged(nameof(IsDgpuPowerOnActive));
        OnPropertyChanged(nameof(CanToggleDgpu));
    }

    private async Task RefreshGpuTelemetryOnceAsync(CancellationToken cancellationToken)
    {
        var dState = _dgpuPowerMonitor.QueryPowerState();
        if (dState == DgpuPowerState.HardwareGated)
        {
            ApplyDgpuHardwareGatedSnapshot();
            return;
        }

        if (dState == DgpuPowerState.AsleepD3)
        {
            ApplyDgpuAsleepSnapshot();
            return;
        }

        if (!_nvmlTelemetry.TryRead(out var snapshot, out var shouldFallbackToSmi) && shouldFallbackToSmi)
            snapshot = await _nvidia.ReadAsync(cancellationToken);

        ApplyGpuSnapshot(snapshot, dState);
    }

    public async Task<bool> SetDgpuEnabledAsync(bool enabled, CancellationToken cancellationToken = default)
    {
        var targetLabel = enabled ? "dGPU ON" : "dGPU OFF";
        var previousLabel = IsDgpuPowerOffActive ? "dGPU OFF" : "dGPU ON";

        // Elevation only: frictionless 1-click toggle decoupled from HDMI and session unlock locks.
        if (!_isElevatedCheck())
        {
            DgpuToggleRequiresElevation = true;
            DgpuToggleStatus = "Administrator privileges required to toggle dGPU. Use Relaunch as Admin.";
            _controlAuditLog.Write(new ControlAuditEntry(
                DateTimeOffset.UtcNow, "dGPU Toggle", ControlAction.Failed, previousLabel, targetLabel, DgpuToggleStatus));
            return false;
        }

        // Guard against programmatic re-entrancy (UI buttons disable via CanToggleDgpu).
        if (Interlocked.CompareExchange(ref _dgpuToggleInFlight, 1, 0) != 0)
            return false;

        DgpuToggleRequiresElevation = false;
        IsDgpuToggling = true;

        var gateAcquired = false;
        try
        {
            await _hardwareWriteGate.WaitAsync(cancellationToken);
            gateAcquired = true;

            if (!enabled)
            {
                // Warn/confirm only if other apps are actively using the RTX 4060 (stays instant 1-click when idle).
                var activeGpuApps = _getActiveGpuProcesses();
                if (activeGpuApps.Count > 0 && ConfirmDgpuOff is { } confirm && !confirm(activeGpuApps))
                {
                    DgpuToggleStatus = $"dGPU OFF cancelled — active apps: {string.Join(", ", activeGpuApps)}";
                    _controlAuditLog.Write(new ControlAuditEntry(
                        DateTimeOffset.UtcNow, "dGPU Toggle", ControlAction.Failed, previousLabel, targetLabel, DgpuToggleStatus));
                    return false;
                }

                // Pause Smart Auto so it never fights the user's explicit dGPU OFF choice.
                PauseSmartAutoForManualOverride();
                DgpuToggleStatus = Clv0001DgpuPowerControlService.StatusTurningOff;

                var result = await _dgpuPowerControlService.SetDgpuEnabledAsync(false, cancellationToken);
                if (result.Succeeded)
                    _startupProfile.TrackDgpuDisabled(true);
                if (result.VerifiedTargetState || result.ObservedPowerState == DgpuPowerState.HardwareGated)
                    ApplyDgpuHardwareGatedSnapshot();
                else if (result.ObservedPowerState == DgpuPowerState.AsleepD3)
                    ApplyDgpuAsleepSnapshot();

                DgpuToggleStatus = result.Message;
                NotifyDgpuToggleStateChanged();
                return result.Succeeded;
            }
            else
            {
                DgpuToggleStatus = Clv0001DgpuPowerControlService.StatusTurningOn;

                var result = await _dgpuPowerControlService.SetDgpuEnabledAsync(true, cancellationToken);
                if (result.Succeeded)
                {
                    _startupProfile.TrackDgpuDisabled(false);
                    await _refreshGpuTelemetryOnceAsync(cancellationToken);
                }

                // Never leave status stuck on "waiting for RTX 4060..." if live NVML telemetry is already flowing.
                DgpuToggleStatus = !result.VerifiedTargetState && _isNvidiaAvailable
                    ? Clv0001DgpuPowerControlService.StatusOnVerified
                    : result.Message;
                NotifyDgpuToggleStateChanged();
                return result.Succeeded;
            }
        }
        finally
        {
            if (gateAcquired)
                _hardwareWriteGate.Release();
            IsDgpuToggling = false;
            Interlocked.Exchange(ref _dgpuToggleInFlight, 0);
        }
    }

    public string ActiveCpuModeChip => $"{SystemControls.CpuTurboBoostLabel} · {SystemControls.CpuPowerDiagnosticSummary}";
    public string KeyboardQuickSummary => SystemControls.KeyboardQuickSummary;
    public string KeyboardQuickChip => KeyboardQuickSummary;
    public string KeyboardQuickDotHex => SystemControls.ActiveKeyboardEffectMode switch
    {
        KeyboardEffectMode.SpectrumCycle => "#06B6D4",
        KeyboardEffectMode.ThermalReactive => "#F59E0B",
        _ => SystemControls.KeyboardHexPreview
    };
    public AdaptiveTier SmartAutoActiveTier
    {
        get => _smartAutoActiveTier;
        private set
        {
            if (SetProperty(ref _smartAutoActiveTier, value))
                OnPropertyChanged(nameof(SmartAutoTierBadge));
        }
    }
    public string SmartAutoStatus { get => _smartAutoStatus; private set => SetProperty(ref _smartAutoStatus, value); }

    private void NotifySmartAutoAndProfileState()
    {
        OnPropertyChanged(nameof(IsSmartAutoActive));
        OnPropertyChanged(nameof(SmartAutoAccentState));
        OnPropertyChanged(nameof(SmartAutoBadgeText));
        OnPropertyChanged(nameof(SmartAutoTierBadge));
        OnPropertyChanged(nameof(SmartAutoToggleLabel));
        OnPropertyChanged(nameof(IsStudyActive));
        OnPropertyChanged(nameof(IsEntertainmentActive));
        OnPropertyChanged(nameof(IsEditingActive));
        OnPropertyChanged(nameof(IsGamingActive));
        OnPropertyChanged(nameof(NeedsSmartAutoArm));
    }

    public string SmartAutoConfigPath => _smartAutoConfigService.ConfigPath;
    public bool AutoSwitchRefreshOnPowerChange
    {
        get => _smartAutoConfig.AutoSwitchRefreshOnPowerChange;
        set
        {
            if (_smartAutoConfig.AutoSwitchRefreshOnPowerChange == value)
                return;
            _smartAutoConfig.AutoSwitchRefreshOnPowerChange = value;
            _adaptiveEngine.UpdateConfig(_smartAutoConfig);
            _smartAutoConfigService.Save(_smartAutoConfig);
            _autoRefreshRateCoordinator.Reset();
            OnPropertyChanged();
            if (value)
                EvaluateStandaloneAutoRefreshRate();
        }
    }
    public string NewGameProcess { get => _newGameProcess; set => SetProperty(ref _newGameProcess, value); }
    public string NewEditingProcess { get => _newEditingProcess; set => SetProperty(ref _newEditingProcess, value); }
    public IReadOnlyList<string> CustomGameProcesses => _smartAutoConfig.CustomGameProcesses.ToArray();
    public IReadOnlyList<string> CustomEditingProcesses => _smartAutoConfig.CustomEditingProcesses.ToArray();
    public string MasterProfileStatus { get => _masterProfileStatus; private set => SetProperty(ref _masterProfileStatus, value); }
    public double CpuTemperaturePercent { get => _cpuTemperaturePercent; private set => SetProperty(ref _cpuTemperaturePercent, value); }
    public double GpuTemperaturePercent { get => _gpuTemperaturePercent; private set => SetProperty(ref _gpuTemperaturePercent, value); }
    public string DiagnosticActionStatus { get => _diagnosticActionStatus; private set => SetProperty(ref _diagnosticActionStatus, value); }
    public HelpCenterViewModel HelpCenter => _helpCenter ??= new HelpCenterViewModel(
        EmergencyResetAllHardwareAsync,
        () => DiagnosticSummaryFormatter.Format(BuildDiagnosticSummary()));

    public string WorkspaceEyebrow => ActiveWorkspace switch
    {
        Workspace.Dashboard => "SYSTEM OVERVIEW",
        Workspace.Monitoring => "MONITORING",
        Workspace.Performance => "PERFORMANCE",
        Workspace.Battery => "BATTERY",
        Workspace.GPU => "GRAPHICS PROCESSOR",
        Workspace.Keyboard => "KEYBOARD",
        Workspace.Optimizer => "SYSTEM OPTIMIZER",
        Workspace.Diagnostics => "DIAGNOSTICS",
        Workspace.HelpCenter => "OFFLINE HELP & SAFETY",
        _ => throw new InvalidOperationException($"Unknown workspace: {ActiveWorkspace}")
    };
    public string WorkspaceTitle => ActiveWorkspace switch
    {
        Workspace.Dashboard => "Your machine, at a glance.",
        Workspace.Monitoring => "Live system monitoring",
        Workspace.Performance => "Performance & CPU tuning",
        Workspace.Battery => "Battery Overview & Charge Control",
        Workspace.GPU => "Graphics processor telemetry",
        Workspace.Keyboard => "Keyboard capabilities",
        Workspace.Optimizer => "System & Gaming Optimizer",
        Workspace.Diagnostics => "Diagnostics hub",
        Workspace.HelpCenter => "Offline Help Center",
        _ => throw new InvalidOperationException($"Unknown workspace: {ActiveWorkspace}")
    };
    public string WorkspaceSubtitle => ActiveWorkspace switch
    {
        Workspace.Dashboard => "Action-first controls, 4 smart profiles, and live thermal telemetry.",
        Workspace.Monitoring => "System and sensor telemetry stays read-only; CLV0001 fan modes require an explicit session unlock.",
        Workspace.Performance => "CPU Turbo Boost / EPP / Max State (powrprof), PL1/PL2/PL4 limits (0x44), and display refresh switching.",
        Workspace.Battery => "Windows battery telemetry and opt-in CLV0001 charge limits (0x15/0x16/0x1F).",
        Workspace.GPU => "Driver-reported graphics telemetry and RTX 4060 NVML clock cap tuning.",
        Workspace.Keyboard => "Opt-in CLV0001 keyboard brightness (0x67/0xF4), RGB color (0x67/0xF0–0xF6), sleep timer, and boot effect.",
        Workspace.Optimizer => "Safe RAM cleaner and reversible Gaming Boost with critical Windows process protection.",
        Workspace.Diagnostics => "Provider inventory, local logs, fan-control status, and safe diagnostic utilities.",
        Workspace.HelpCenter => "Security transparency, emergency hardware reset, offline FAQ, glossary, and sanitized support report.",
        _ => throw new InvalidOperationException($"Unknown workspace: {ActiveWorkspace}")
    };
    public IReadOnlyList<HardwareCapability> PerformanceCapabilities => Capabilities.Capabilities
        .Where(capability => capability.Id is
            "system.metrics" or "cpu.effective-clock" or "gpu.nvidia-telemetry" or
            "cpu.temperature" or "cpu.package-power" or "cooling.fan-rpm" or "oem.clv0001-readonly-telemetry")
        .ToArray();
    public IReadOnlyList<ProviderCapability> DiagnosticProviderInventory => ReadOnlyStatus.Providers
        .Where(provider => provider.Id != "clv0001-fan-control")
        .Append(new ProviderCapability(
            "clv0001-fan-control",
            "CLV0001 Fan Control",
            FanControl.IsAvailable ? ProviderAvailability.Available : ProviderAvailability.Unavailable,
            FanControl.DiagnosticStatus))
        .ToArray();
    public IReadOnlyList<HardwareCapability> OemHardwareControls => Capabilities.Capabilities
        .Where(capability => capability.Id is
            "control.fan-curves" or "control.thermal-profile" or "control.battery-threshold" or
            "control.gpu-mode" or "control.keyboard-lighting")
        .ToArray();
    public IReadOnlyList<HardwareCapability> BatteryCapabilities => Capabilities.Capabilities
        .Where(capability => capability.Id is "battery.telemetry" or "control.battery-threshold")
        .ToArray();
    public IReadOnlyList<HardwareCapability> KeyboardCapabilities => Capabilities.Capabilities
        .Where(capability => capability.Id is "keyboard.telemetry" or "control.keyboard-lighting" or "control.oem-io")
        .ToArray();
    public string CpuValue { get => _cpuValue; private set => SetProperty(ref _cpuValue, value); }
    public string MemoryValue { get => _memoryValue; private set => SetProperty(ref _memoryValue, value); }
    public string MemoryDetail { get => _memoryDetail; private set => SetProperty(ref _memoryDetail, value); }
    public string DriveValue { get => _driveValue; private set => SetProperty(ref _driveValue, value); }
    public string DriveDetail { get => _driveDetail; private set => SetProperty(ref _driveDetail, value); }
    public string UptimeValue { get => _uptimeValue; private set => SetProperty(ref _uptimeValue, value); }
    public double CpuUsage { get => _cpuUsage; private set => SetProperty(ref _cpuUsage, value); }
    public double MemoryUsage { get => _memoryUsage; private set => SetProperty(ref _memoryUsage, value); }
    public double DriveUsage { get => _driveUsage; private set => SetProperty(ref _driveUsage, value); }

    public string GpuName { get => _gpuName; private set => SetProperty(ref _gpuName, value); }
    public string GpuStatus { get => _gpuStatus; private set => SetProperty(ref _gpuStatus, value); }
    public string GpuUsageValue { get => _gpuUsageValue; private set => SetProperty(ref _gpuUsageValue, value); }
    public string GpuTemperatureValue { get => _gpuTemperatureValue; private set => SetProperty(ref _gpuTemperatureValue, value); }
    public string GpuMemoryValue { get => _gpuMemoryValue; private set => SetProperty(ref _gpuMemoryValue, value); }
    public string GpuPowerValue { get => _gpuPowerValue; private set => SetProperty(ref _gpuPowerValue, value); }
    public string GpuUsageDetail { get => _gpuUsageDetail; private set => SetProperty(ref _gpuUsageDetail, value); }
    public string GpuTemperatureDetail { get => _gpuTemperatureDetail; private set => SetProperty(ref _gpuTemperatureDetail, value); }
    public string GpuMemoryDetail { get => _gpuMemoryDetail; private set => SetProperty(ref _gpuMemoryDetail, value); }
    public string GpuPowerDetail { get => _gpuPowerDetail; private set => SetProperty(ref _gpuPowerDetail, value); }
    public string GpuCoreClockValue { get => _gpuCoreClockValue; private set => SetProperty(ref _gpuCoreClockValue, value); }
    public string GpuMemoryClockValue { get => _gpuMemoryClockValue; private set => SetProperty(ref _gpuMemoryClockValue, value); }
    public double GpuUsage { get => _gpuUsage; private set => SetProperty(ref _gpuUsage, value); }
    public double GpuMemoryUsage { get => _gpuMemoryUsage; private set => SetProperty(ref _gpuMemoryUsage, value); }

    public string CpuTemperatureValue { get => _cpuTemperatureValue; private set => SetProperty(ref _cpuTemperatureValue, value); }
    public string CpuTemperatureDetail { get => _cpuTemperatureDetail; private set => SetProperty(ref _cpuTemperatureDetail, value); }
    public string CpuClockValue { get => _cpuClockValue; private set => SetProperty(ref _cpuClockValue, value); }
    public string CpuClockDetail { get => _cpuClockDetail; private set => SetProperty(ref _cpuClockDetail, value); }
    public string CpuPowerValue { get => _cpuPowerValue; private set => SetProperty(ref _cpuPowerValue, value); }
    public string CpuPowerDetail { get => _cpuPowerDetail; private set => SetProperty(ref _cpuPowerDetail, value); }
    public string CpuFanRpmValue { get => _cpuFanRpmValue; private set => SetProperty(ref _cpuFanRpmValue, value); }
    public string CpuFanDutyValue { get => _cpuFanDutyValue; private set => SetProperty(ref _cpuFanDutyValue, value); }
    public double CpuFanDutyPercent { get => _cpuFanDutyPercent; private set => SetProperty(ref _cpuFanDutyPercent, value); }
    public string GpuFanRpmValue { get => _gpuFanRpmValue; private set => SetProperty(ref _gpuFanRpmValue, value); }
    public string GpuFanDutyValue { get => _gpuFanDutyValue; private set => SetProperty(ref _gpuFanDutyValue, value); }
    public double GpuFanDutyPercent { get => _gpuFanDutyPercent; private set => SetProperty(ref _gpuFanDutyPercent, value); }
    public string GpuEcTemperatureValue { get => _gpuEcTemperatureValue; private set => SetProperty(ref _gpuEcTemperatureValue, value); }
    public string GpuHotSpotTemperatureValue { get => _gpuHotSpotTemperatureValue; private set => SetProperty(ref _gpuHotSpotTemperatureValue, value); }
    public string GpuMemoryJunctionTemperatureValue { get => _gpuMemoryJunctionTemperatureValue; private set => SetProperty(ref _gpuMemoryJunctionTemperatureValue, value); }
    public string IntelGpuStatusValue { get => _intelGpuStatusValue; private set => SetProperty(ref _intelGpuStatusValue, value); }
    public string IntelGpuCoreClockValue { get => _intelGpuCoreClockValue; private set => SetProperty(ref _intelGpuCoreClockValue, value); }
    public string IntelGpu3dLoadValue { get => _intelGpu3dLoadValue; private set => SetProperty(ref _intelGpu3dLoadValue, value); }
    public string IntelGpuDecodeLoadValue { get => _intelGpuDecodeLoadValue; private set => SetProperty(ref _intelGpuDecodeLoadValue, value); }
    public string IntelGpuSharedMemoryValue { get => _intelGpuSharedMemoryValue; private set => SetProperty(ref _intelGpuSharedMemoryValue, value); }
    public string Clv0001TelemetryStatus { get => _clv0001TelemetryStatus; private set => SetProperty(ref _clv0001TelemetryStatus, value); }
    public string Clv0001TelemetryDetail { get => _clv0001TelemetryDetail; private set => SetProperty(ref _clv0001TelemetryDetail, value); }
    public string HardwareSensorStatus { get => _hardwareSensorStatus; private set => SetProperty(ref _hardwareSensorStatus, value); }
    public string CpuSensorSubtitle { get => _cpuSensorSubtitle; private set => SetProperty(ref _cpuSensorSubtitle, value); }
    public string Clv0001LiveSummary => DiagnosticSummaryFormatter.FormatClv0001LiveSummary(
        CpuTemperatureValue,
        GpuEcTemperatureValue,
        CpuFanRpmValue,
        CpuFanDutyValue,
        GpuFanRpmValue,
        GpuFanDutyValue);
    public bool IsNvidiaAvailable => _isNvidiaAvailable;
    public string BuildLabel => AppVersionInfo.BuildLabel;
    public string SafetyModeLabel
    {
        get
        {
            var armed = new List<string>();
            if (FanControl.IsUnlocked) armed.Add("Fans");
            if (CpuPowerUnlocked) armed.Add("CPU Power");
            if (BatteryControlUnlocked) armed.Add("Battery");
            if (KeyboardControlUnlocked) armed.Add("Keyboard");
            if (GpuTuningUnlocked) armed.Add("GPU");
            if (OptimizerUnlocked) armed.Add("Optimizer");
            return armed.Count == 0
                ? "SAFE MODE · All Locked"
                : $"ARMED · {string.Join(", ", armed)}";
        }
    }
    public string CapabilitySummary { get => _capabilitySummary; private set => SetProperty(ref _capabilitySummary, value); }
    public HardwareCapabilitySnapshot Capabilities { get => _capabilities; private set => SetProperty(ref _capabilities, value); }
    public string OemBridgeValue { get => _oemBridgeValue; private set => SetProperty(ref _oemBridgeValue, value); }
    public string OemBridgeDetail { get => _oemBridgeDetail; private set => SetProperty(ref _oemBridgeDetail, value); }
    public bool MinimizeToTrayOnClose
    {
        get => _minimizeToTrayOnClose;
        set
        {
            if (!SetProperty(ref _minimizeToTrayOnClose, value))
                return;

            _preferencesService.Save(new UserPreferences
            {
                MinimizeToTrayOnClose = value,
                PauseKeyboardEffectsOnBattery = _pauseKeyboardEffectsOnBattery
            });
            OnPropertyChanged(nameof(TrayStateLabel));
        }
    }
    public bool IsMinimizedToTray
    {
        get => _isMinimizedToTray;
        set
        {
            if (SetProperty(ref _isMinimizedToTray, value))
                OnPropertyChanged(nameof(TrayStateLabel));
        }
    }
    public bool IsTrayAvailable
    {
        get => _trayAvailable;
        set
        {
            if (SetProperty(ref _trayAvailable, value))
                OnPropertyChanged(nameof(TrayStateLabel));
        }
    }
    public string TrayStateLabel => !_trayAvailable
        ? "Unavailable"
        : _isMinimizedToTray
            ? "Minimized to tray"
            : _minimizeToTrayOnClose
                ? "Active (visible · close to tray on)"
                : "Active (visible · close to tray off)";

    public void Start()
    {
        if (_isRunning) return;

        _isRunning = true;
        if (SmartAutoEnabled)
            _smartAutoNeedsInitialOverlaySync = true;
        Refresh();
        _ = RefreshStartWithWindowsAsync();

        var bridge = _bridgeDiscovery.Read();
        _isClv0001Published = bridge.IsPublished;
        OemBridgeValue = bridge.IsPublished ? "Detected" : "Not detected";
        OemBridgeDetail = bridge.Detail;
        UpdateCapabilities();
        _timer.Start();
        ReadOnlyStatus.Start();
        BatteryTelemetry.Start();

        _gpuPollingCts = new CancellationTokenSource();
        _ = PollGpuAsync(_gpuPollingCts.Token);

        _clv0001PollingCts = new CancellationTokenSource();
        _ = PollClv0001TelemetryAsync(_clv0001PollingCts.Token);
        _ = InitializeFanAndRestoreAsync();
        _ = SystemControls.InitializeAsync();
    }

    public void Stop()
    {
        _timer.Stop();
        _isRunning = false;
        _gpuPollingCts?.Cancel();
        _clv0001PollingCts?.Cancel();
    }

    private void Refresh()
    {
        try
        {
            SystemSnapshot snapshot = _metrics.ReadSnapshot();
            CpuUsage = snapshot.CpuUsagePercent ?? 0;
            CpuValue = snapshot.CpuUsagePercent is double cpuUsage
                ? $"{cpuUsage:0}%"
                : "N/A";
            if (!IsEcoBackgroundMode)
                CpuLoadSparkline.Record(snapshot.CpuUsagePercent, CpuValue, rebuildPoints: ShouldRebuildMonitoringVisuals);
            MemoryUsage = snapshot.MemoryUsagePercent;
            MemoryValue = $"{snapshot.MemoryUsagePercent:0}%";
            MemoryDetail = $"{snapshot.MemoryUsedGiB:0.0} GB used of {snapshot.MemoryTotalGiB:0.0} GB";
            DriveUsage = snapshot.SystemDriveUsedPercent;
            DriveValue = $"{snapshot.SystemDriveUsedPercent:0}%";
            DriveDetail = $"{snapshot.SystemDriveUsedGiB:0.0} GB used of {snapshot.SystemDriveTotalGiB:0.0} GB · {snapshot.SystemDriveName}";
            UptimeValue = TelemetryFormatter.FormatUptime(snapshot.Uptime);

            if (_cpuClock.BaseClockMHz is not null)
            {
                var effectiveClockMHz = _cpuClock.TryReadEffectiveClockMHz();
                CpuClockValue = effectiveClockMHz is double clockMHz
                    ? $"{clockMHz:0} MHz"
                    : "N/A";
                CpuClockDetail = _cpuClock.StatusMessage;
            }
            else
            {
                var estimate = CpuFrequencyEstimator.Estimate(
                    cpuidBaseClockMHz: null,
                    wmiMaximumClockSpeedMHz: ReadOnlyStatus.CpuMaximumClockSpeedMHz,
                    processorPerformancePercent: ReadOnlyStatus.ProcessorPerformancePercent);
                CpuClockValue = estimate.EffectiveClockMHz is double clockMHz
                    ? $"{clockMHz:0} MHz"
                    : "N/A";
                CpuClockDetail = estimate.Detail;
            }

            LastUpdated = $"Updated {snapshot.SampledAt:HH:mm:ss}";
            Status = "Online · telemetry active";

            EvaluateStandaloneAutoRefreshRate();
            if (SmartAutoEnabled)
                EvaluateSmartAuto(snapshot.CpuUsagePercent);
            RefreshOptimizerIfDue(force: false);

            if (!_startupTrimDone)
            {
                _startupTrimDone = true;
                SystemOptimizerService.TrimOwnWorkingSetQuietly();
            }
        }
        catch (Exception ex)
        {
            CpuLoadSparkline.Record(null, "N/A");
            Status = "Telemetry error · see diagnostics";
            LastUpdated = ex.GetType().Name + ": " + ex.Message;
        }
    }

    private bool? ReadLiveAcPowerStatus()
    {
        try
        {
            return _powerStatusReader.Read().AcLineStatus switch
            {
                1 => true,
                0 => false,
                _ => null
            };
        }
        catch (System.ComponentModel.Win32Exception)
        {
            return TryUpdateKnownAcPowerState();
        }
    }

    private void EvaluateStandaloneAutoRefreshRate()
    {
        var enabled = _smartAutoConfig.AutoSwitchRefreshOnPowerChange;
        if (!enabled)
        {
            _autoRefreshRateCoordinator.Reset();
            return;
        }

        if (Volatile.Read(ref _isAutoRefreshSwitching) != 0)
            return;

        var isOnAc = ReadLiveAcPowerStatus();
        if (isOnAc.HasValue)
            _lastKnownIsOnAc = isOnAc.Value;

        if (!_autoRefreshRateCoordinator.NeedsDisplayCheck(enabled, isOnAc))
            return;

        var nowUtc = DateTimeOffset.UtcNow;
        var isInternalPanel = InternalDisplayDetector.IsPrimaryInternalPanel();
        if (!isInternalPanel)
            return;

        // Refresh live display mode only when a transition/initial sync actually needs to be evaluated.
        SystemControls.RefreshDisplayRates();
        var currentHz = SystemControls.CurrentRefreshRate;
        var fgProc = AdaptivePerformanceEngine.NormalizeProcessName(_foregroundMonitor.GetActiveProcessName());
        var isFullscreen = _activityMonitor.IsFullscreenD3DActive() || _activityMonitor.IsBorderlessFullscreenActive();
        var isFullscreenGame = isFullscreen &&
                               ((!string.IsNullOrEmpty(fgProc) && SmartAutoV2Evaluator.IsGameProcess(fgProc, _smartAutoConfig)) ||
                                _smartAutoState.CurrentTier == AdaptiveTier.Gaming ||
                                _smartAutoState.TrackedWorkloadTier == AdaptiveTier.Gaming);

        var targetHz = _autoRefreshRateCoordinator.EvaluateTargetRefreshRate(
            enabled,
            isOnAc,
            isInternalPanel,
            currentHz,
            isFullscreenGame,
            nowUtc);

        if (targetHz is uint hz)
            _ = ApplyAutoRefreshRateAsync(hz, isOnAc == true, nowUtc);
    }

    private async Task ApplyAutoRefreshRateAsync(uint targetHz, bool isOnAc, DateTimeOffset requestedAtUtc)
    {
        if (Interlocked.CompareExchange(ref _isAutoRefreshSwitching, 1, 0) != 0)
            return;

        try
        {
            if (!_smartAutoConfig.AutoSwitchRefreshOnPowerChange || !InternalDisplayDetector.IsPrimaryInternalPanel())
                return;

            await SystemControls.SwitchRefreshRateAsync(targetHz);
            if (SystemControls.CurrentRefreshRate == targetHz)
            {
                MasterProfileStatus = isOnAc
                    ? $"Auto display: {targetHz} Hz (AC power)"
                    : $"Auto display: {targetHz} Hz (Battery)";
            }
            else
            {
                _autoRefreshRateCoordinator.MarkSwitchFailed(requestedAtUtc);
            }
        }
        catch
        {
            _autoRefreshRateCoordinator.MarkSwitchFailed(requestedAtUtc);
        }
        finally
        {
            Volatile.Write(ref _isAutoRefreshSwitching, 0);
        }
    }

    private bool? TryUpdateKnownAcPowerState()
    {
        var ps = BatteryTelemetry.PowerSource;
        if (string.IsNullOrWhiteSpace(ps))
            return _lastKnownIsOnAc;

        if (ps.Contains("Battery", StringComparison.OrdinalIgnoreCase) ||
            ps.Contains("Offline", StringComparison.OrdinalIgnoreCase))
        {
            _lastKnownIsOnAc = false;
            return false;
        }

        if (ps.Contains("AC", StringComparison.OrdinalIgnoreCase) ||
            ps.Contains("Online", StringComparison.OrdinalIgnoreCase) ||
            ps.Contains("Plugged", StringComparison.OrdinalIgnoreCase))
        {
            _lastKnownIsOnAc = true;
            return true;
        }

        // Unknown / errored ("N/A"): preserve last known AC/DC state rather than flipping to AC.
        return _lastKnownIsOnAc;
    }

    internal bool IsOnBatteryPower()
    {
        var ps = BatteryTelemetry.PowerSource;
        var knownAc = TryUpdateKnownAcPowerState();
        if (knownAc.HasValue)
            return !knownAc.Value;

        // If battery telemetry explicitly errored ("N/A") with no prior known AC state, fail conservatively to battery.
        return string.Equals(ps, "N/A", StringComparison.OrdinalIgnoreCase);
    }

    private async Task PollGpuAsync(CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            GpuSnapshot snapshot;
            var isOnBattery = IsOnBatteryPower();
            var dState = DgpuPowerState.Unknown;

            try
            {
                // Always check cfgmgr32 power state on BOTH AC and DC so polling never wakes a sleeping/gated RTX 4060.
                dState = _dgpuPowerMonitor.QueryPowerState();
                var igpuSnapshot = _igpuTelemetry.ReadSnapshot(isDgpuHardwareGated: dState == DgpuPowerState.HardwareGated);
                await _dispatcher.InvokeAsync(() => ApplyIgpuSnapshot(igpuSnapshot));

                var matchedGameRunning = isOnBattery && IsMatchedGamingProcessRunning();

                if (dState == DgpuPowerState.HardwareGated)
                {
                    _nvmlTelemetry.Shutdown();
                    await _dispatcher.InvokeAsync(ApplyDgpuHardwareGatedSnapshot);
                    await Task.Delay(TimeSpan.FromSeconds(isOnBattery ? 3 : 2), cancellationToken);
                    continue;
                }

                if (dState == DgpuPowerState.AsleepD3 && (!isOnBattery || !matchedGameRunning))
                {
                    _nvmlTelemetry.Shutdown();
                    await _dispatcher.InvokeAsync(ApplyDgpuAsleepSnapshot);
                    await Task.Delay(TimeSpan.FromSeconds(isOnBattery ? 3 : 2), cancellationToken);
                    continue;
                }

                if (isOnBattery && !matchedGameRunning)
                {
                    // On DC, never call NVML/nvidia-smi unless a matched Gaming process is running.
                    _nvmlTelemetry.Shutdown();
                    await _dispatcher.InvokeAsync(() => ApplyDgpuNvmlPausedOnBatterySnapshot(dState));
                    await Task.Delay(TimeSpan.FromSeconds(3), cancellationToken);
                    continue;
                }

                if (!_nvmlTelemetry.TryRead(out snapshot, out var shouldFallbackToSmi) && shouldFallbackToSmi)
                    snapshot = await _nvidia.ReadAsync(cancellationToken);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex)
            {
                snapshot = GpuSnapshot.Unavailable($"GPU telemetry error: {ex.Message}");
            }

            if (cancellationToken.IsCancellationRequested)
                return;

            await _dispatcher.InvokeAsync(() => ApplyGpuSnapshot(snapshot, dState));

            try
            {
                // Gentle 2s cadence on AC (instead of aggressive 1s child process spawning), 3s on DC.
                await Task.Delay(TimeSpan.FromSeconds(isOnBattery ? 3 : 2), cancellationToken);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                return;
            }
        }
    }

    private async Task PollClv0001TelemetryAsync(CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            try
            {
                var snapshot = await Task.Run(_clv0001Telemetry.ReadSnapshot, cancellationToken);
                if (cancellationToken.IsCancellationRequested)
                    return;

                await _dispatcher.InvokeAsync(() => ApplyClv0001TelemetrySnapshot(snapshot));
                await Task.Delay(TimeSpan.FromMilliseconds(ActiveTelemetryIntervalMs), cancellationToken);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                return;
            }
            catch (ObjectDisposedException)
            {
                return;
            }
            catch (Exception ex)
            {
                await _dispatcher.InvokeAsync(() =>
                {
                    Clv0001TelemetryStatus = "Unavailable";
                    Clv0001TelemetryDetail = $"{ex.GetType().Name}: {ex.Message}";
                    _isClv0001TelemetryAvailable = false;
                    ReadOnlyStatus.SetClv0001TelemetryState(
                        G6ControlCenter.Core.Capabilities.ProviderAvailability.Unavailable,
                        Clv0001TelemetryDetail);
                    _clv0001Snapshot = null;
                    ApplyFanReadings(null);
                    ApplyCpuTemperature();
                    CpuSensorSubtitle = HardwareSensorStatus;
                    _isCpuTempAvailable = false;
                    _isFanRpmAvailable = false;
                    UpdateCapabilities();
                });

                // Keep polling: one bad read (for example right after sleep) must not end telemetry.
                try { await Task.Delay(TimeSpan.FromSeconds(5), cancellationToken); }
                catch (OperationCanceledException) { return; }
            }
        }
    }

    private void ApplyClv0001TelemetrySnapshot(Clv0001TelemetryProviderSnapshot snapshot)
    {
        Clv0001TelemetryStatus = snapshot.Status switch
        {
            Clv0001ProviderStatus.Available => "Available · CPU/GPU Fans & Temp",
            Clv0001ProviderStatus.AccessDenied => "Access Denied (Elevate)",
            _ => "Unavailable"
        };
        Clv0001TelemetryDetail = snapshot.Status == Clv0001ProviderStatus.Available
            ? "Polling command 12 through the read-only CLV0001 provider."
            : snapshot.StatusMessage;
        var availability = snapshot.Status == Clv0001ProviderStatus.Available
            ? G6ControlCenter.Core.Capabilities.ProviderAvailability.Available
            : G6ControlCenter.Core.Capabilities.ProviderAvailability.Unavailable;
        ReadOnlyStatus.SetClv0001TelemetryState(availability, snapshot.StatusMessage);
        _isClv0001TelemetryAvailable = snapshot.Status == Clv0001ProviderStatus.Available;
        _clv0001Snapshot = _isClv0001TelemetryAvailable ? snapshot.Sensors : null;
        CpuSensorSubtitle = _isClv0001TelemetryAvailable
            ? "CLV0001 read-only EC telemetry"
            : HardwareSensorStatus;

        ApplyCpuTemperature();
        _isCpuTempAvailable = _isClv0001TelemetryAvailable;
        ApplyFanReadings(_clv0001Snapshot);
        _isFanRpmAvailable = _isClv0001TelemetryAvailable;
        UpdateCapabilities();
    }

    private Clv0001SensorSnapshot? _clv0001Snapshot;

    private void ApplyCpuTemperature()
    {
        var cpuTemperature = _clv0001Snapshot?.CpuTempC;
        CpuTemperatureValue = cpuTemperature is double temperature
            ? $"{temperature:0}°C"
            : "N/A";
        CpuTemperaturePercent = cpuTemperature is double t ? Math.Clamp(t, 0, 100) : 0;
        if (!IsEcoBackgroundMode)
            CpuTemperatureSparkline.Record(cpuTemperature, CpuTemperatureValue, rebuildPoints: ShouldRebuildMonitoringVisuals);
        CpuTemperatureDetail = cpuTemperature is not null
            ? "Source: CLV0001 · Read-Only"
            : "Not reported by CLV0001";
        OnPropertyChanged(nameof(Clv0001LiveSummary));
    }

    private double? GetMaxThermalTemperatureC()
    {
        var cpu = _clv0001Snapshot?.CpuTempC;
        var gpu = _isNvidiaAvailable ? _clv0001Snapshot?.GpuEcTempC : null;
        if (cpu.HasValue && gpu.HasValue)
            return Math.Max(cpu.Value, gpu.Value);
        return cpu ?? gpu;
    }

    public void PauseSmartAutoForManualOverride()
    {
        if (!SmartAutoEnabled)
            return;

        _smartAutoEnabled = false;
        SmartAutoTriggerText = "Paused · Manual Override";
        SmartAutoStatus = "Smart Auto paused (manual override)";
        NotifySmartAutoAndProfileState();
    }

    public async Task<MasterProfileResult> ApplyMasterProfileAsync(
        MasterProfileKind profile,
        bool isManualOverride = false,
        bool includeRefreshRate = true,
        string? overrideFanPresetName = null,
        bool callerHoldsWriteGate = false,
        bool skipFanControl = false)
    {
        if (isManualOverride)
        {
            PauseSmartAutoForManualOverride();
            ActiveMasterProfile = profile;
        }

        if (!callerHoldsWriteGate)
            await _hardwareWriteGate.WaitAsync();
        try
        {
            return await ApplyMasterProfileCoreAsync(profile, includeRefreshRate, overrideFanPresetName, skipFanControl);
        }
        finally
        {
            if (!callerHoldsWriteGate)
                _hardwareWriteGate.Release();
        }
    }

    private async Task<MasterProfileResult> ApplyMasterProfileCoreAsync(
        MasterProfileKind profile,
        bool includeRefreshRate,
        string? overrideFanPresetName,
        bool skipFanControl)
    {

        var applied = new List<string>();
        var skipped = new List<string>();

        var (targetHz, fanPresetName, pl1, pl2, pl4, turboMode, epp, targetGpuCapMHz, cleanRam, enableBoost) = profile switch
        {
            MasterProfileKind.Study => (60u, "Silent Study", 25, 35, 55, CpuTurboBoostMode.Disabled, 85, (int?)null, false, false),
            MasterProfileKind.Entertainment => (60u, "Balanced", 35, 55, 75, CpuTurboBoostMode.EfficientEnabled, 60, (int?)null, false, false),
            MasterProfileKind.Editing => (165u, "Balanced", 55, 95, 115, CpuTurboBoostMode.Aggressive, 15, (int?)0, true, false),
            MasterProfileKind.Gaming => (165u, "Gaming", 55, 95, 115, CpuTurboBoostMode.Aggressive, 0, (int?)_smartAutoConfig.GamingGpuCapMHz, true, true),
            _ => (165u, "Balanced", 45, 65, 95, CpuTurboBoostMode.Aggressive, 50, (int?)null, false, false)
        };
        if (!string.IsNullOrWhiteSpace(overrideFanPresetName))
            fanPresetName = overrideFanPresetName;

        // 1. Display refresh rate (only when requested; Smart Auto load transitions pass includeRefreshRate: false)
        if (includeRefreshRate)
        {
            if (SystemControls.SupportedRefreshRates.Contains(targetHz))
            {
                await SystemControls.SwitchRefreshRateAsync(targetHz);
                applied.Add($"{targetHz} Hz");
            }
            else
            {
                skipped.Add($"{targetHz} Hz (unsupported)");
            }
        }

        // 2. Fan preset (if Fans unlocked and caller didn't already apply the fan floor)
        if (!skipFanControl)
        {
            if (FanControl.IsUnlocked && FanControl.IsAvailable)
            {
                var preset = FanControl.Presets.FirstOrDefault(p =>
                    string.Equals(p.Name, fanPresetName, StringComparison.OrdinalIgnoreCase));
                if (preset is not null)
                {
                    FanControl.SelectedPreset = preset;
                    var prevApplying = _isApplyingSmartAuto;
                    _isApplyingSmartAuto = true;
                    try
                    {
                        FanControl.ApplyPresetCommand.Execute(null);
                    }
                    finally
                    {
                        _isApplyingSmartAuto = prevApplying;
                    }
                    await FanControl.WaitForPendingOperationsAsync();
                    applied.Add($"Fan '{preset.Name}'");
                }
            }
            else
            {
                skipped.Add("Fans");
            }
        }

        // 3. CPU power limits & Windows Turbo/EPP tuning (if CPU Power unlocked)
        if (CpuPowerUnlocked)
        {
            SystemControls.CpuPl1Watts = pl1;
            SystemControls.CpuPl2Watts = pl2;
            SystemControls.CpuPl4Watts = pl4;
            await SystemControls.ApplyCpuPowerLimitsAsync();
            SystemControls.CpuTurboBoostMode = turboMode;
            SystemControls.CpuEpp = epp;
            SystemControls.CpuMaxProcessorStatePercent = 100;
            await SystemControls.ApplyCpuTuningAsync();
            applied.Add($"CPU {pl1}/{pl2}W · {CpuTuningState.FormatTurboMode(turboMode)} · EPP {epp}");
        }
        else
        {
            skipped.Add("CPU Power");
        }

        // 4. GPU Clock Cap (for Editing / Gaming when GPU unlocked & online)
        if (targetGpuCapMHz.HasValue)
        {
            if (GpuTuningUnlocked && IsNvidiaAvailable)
            {
                await GpuTuning.ApplyClockCapQuickAsync(targetGpuCapMHz.Value);
                applied.Add(targetGpuCapMHz.Value == 0 ? "GPU Unlocked" : $"GPU {targetGpuCapMHz.Value} MHz Cap");
            }
            else
            {
                skipped.Add("GPU");
            }
        }

        // 5. System Optimizer: RAM Clean & Gaming Boost (if Optimizer unlocked)
        if (cleanRam || enableBoost)
        {
            if (OptimizerUnlocked)
            {
                if (cleanRam)
                {
                    var ramResult = await Optimizer.CleanRamAsync();
                    if (ramResult is not null)
                        applied.Add($"RAM Clean ({ramResult.FreedMB:0} MB)");
                }

                if (enableBoost)
                {
                    await Optimizer.EnableGamingBoostAsync();
                    applied.Add("Gaming Boost");
                }
                else if (Optimizer.IsGamingBoostActive)
                {
                    await Optimizer.RestoreNormalModeAsync();
                    applied.Add("Normal Mode");
                }
            }
            else
            {
                skipped.Add("Optimizer");
            }
        }
        else if (OptimizerUnlocked && Optimizer.IsGamingBoostActive)
        {
            await Optimizer.RestoreNormalModeAsync();
            applied.Add("Normal Mode");
        }

        OsControls.SyncSelectedPowerPlanToActive();

        var result = new MasterProfileResult(profile, applied, skipped);
        MasterProfileStatus = result.Summary;
        return result;
    }

    private void ReapplySmartAutoOnUnlock(string moduleName)
    {
        if (!SmartAutoEnabled || _isApplyingSmartAuto)
            return;

        var mappedProfile = SmartAutoActiveTier switch
        {
            AdaptiveTier.Study => MasterProfileKind.Study,
            AdaptiveTier.Entertainment => MasterProfileKind.Entertainment,
            AdaptiveTier.Editing => MasterProfileKind.Editing,
            AdaptiveTier.Gaming => MasterProfileKind.Gaming,
            _ => MasterProfileKind.Entertainment
        };
        SmartAutoTriggerText = $"Re-syncing {moduleName} ({SmartAutoActiveTier})";
        var effectiveFloor = _smartAutoState.EffectiveFanFloor;
        var skipFans = effectiveFloor == SmartAutoFanFloor.FirmwareAuto;
        var fanOverride = skipFans ? null : GetFanPresetNameForFloor(effectiveFloor);
        _ = ApplyMasterProfileAsync(
            mappedProfile,
            isManualOverride: false,
            includeRefreshRate: false,
            overrideFanPresetName: fanOverride,
            skipFanControl: skipFans);
    }

    private async Task ApplyFanPresetOnlyAsync(string fanPresetName)
    {
        if (!FanControl.IsUnlocked || !FanControl.IsAvailable)
            return;

        var preset = FanControl.Presets.FirstOrDefault(p =>
            string.Equals(p.Name, fanPresetName, StringComparison.OrdinalIgnoreCase));
        if (preset is null)
            return;

        FanControl.SelectedPreset = preset;
        var prevApplying = _isApplyingSmartAuto;
        _isApplyingSmartAuto = true;
        try
        {
            FanControl.ApplyPresetCommand.Execute(null);
        }
        finally
        {
            _isApplyingSmartAuto = prevApplying;
        }

        await FanControl.WaitForPendingOperationsAsync();
    }

    private static string GetFanPresetNameForFloor(SmartAutoFanFloor floor) => floor switch
    {
        SmartAutoFanFloor.FirmwareAuto => "Factory Default (Automatic)",
        SmartAutoFanFloor.Silent => "Silent Study",
        SmartAutoFanFloor.Balanced => "Balanced",
        SmartAutoFanFloor.HighCooling => "Gaming",
        SmartAutoFanFloor.Gaming => "Gaming",
        _ => "Balanced"
    };

    private static string GetFanPresetNameForTier(AdaptiveTier tier) => tier switch
    {
        AdaptiveTier.Study => "Silent Study",
        AdaptiveTier.Entertainment => "Balanced",
        AdaptiveTier.Editing => "Balanced",
        AdaptiveTier.Gaming => "Gaming",
        _ => "Balanced"
    };

    internal async Task ApplySmartAutoRequestAsync(SmartAutoApplyRequest request, CancellationToken cancellationToken)
    {
        var decision = request.Decision;
        await _dispatcher.InvokeAsync(async () =>
        {
            if (cancellationToken.IsCancellationRequested || !SmartAutoEnabled)
                return;

            // 1. Display overlay (non-blocking best effort)
            _ = _powerOverlayService.ApplyOverlayForTier(decision.PowerTier, isOnBattery: !request.Snapshot.IsOnAcPower);
            if (decision.IsTierTransition)
                OsControls.SyncSelectedPowerPlanToActive();

            // 2. Internal panel AC/DC refresh switching is handled unconditionally by AutoRefreshRateCoordinator
            // so the Dashboard checkbox works even when Smart Auto is paused or off.

            // 3. Re-verify ManualPause + FansUnlocked immediately before applying fan floor
            if (!SmartAutoEnabled) return;
            var handledFanControl = false;
            if ((decision.IsTierTransition || decision.IsFanFloorTransition) && FanControl.IsUnlocked && FanControl.IsAvailable)
            {
                handledFanControl = true;
                if (decision.EffectiveFan == SmartAutoFanFloor.FirmwareAuto)
                    await FanControl.RestoreAutomaticForEmergencyResetAsync();
                else
                    await ApplyFanPresetOnlyAsync(GetFanPresetNameForFloor(decision.EffectiveFan));
            }

            // 4. Re-verify ManualPause + remaining section locks immediately before applying tier profile
            if (!SmartAutoEnabled || !decision.IsTierTransition)
                return;

            var mappedProfile = decision.PowerTier switch
            {
                AdaptiveTier.Study => MasterProfileKind.Study,
                AdaptiveTier.Entertainment => MasterProfileKind.Entertainment,
                AdaptiveTier.Editing => MasterProfileKind.Editing,
                AdaptiveTier.Gaming => MasterProfileKind.Gaming,
                _ => MasterProfileKind.Entertainment
            };

            // Skip fan writes in Step 4 whenever Step 3 already handled the fan floor (or sensors are stale -> FirmwareAuto).
            var skipFans = handledFanControl || decision.EffectiveFan == SmartAutoFanFloor.FirmwareAuto;
            var fanOverride = decision.EffectiveFan == SmartAutoFanFloor.FirmwareAuto
                ? null
                : GetFanPresetNameForFloor(decision.EffectiveFan);
            await ApplyMasterProfileAsync(
                mappedProfile,
                isManualOverride: false,
                includeRefreshRate: false,
                overrideFanPresetName: fanOverride,
                callerHoldsWriteGate: true,
                skipFanControl: skipFans);
        }).Task.Unwrap();
    }

    internal bool IsMatchedGamingProcessRunning()
    {
        var fgProc = AdaptivePerformanceEngine.NormalizeProcessName(_foregroundMonitor.GetActiveProcessName());
        if (!string.IsNullOrEmpty(fgProc) && SmartAutoV2Evaluator.IsGameProcess(fgProc, _smartAutoConfig))
            return true;

        return _smartAutoState.TrackedWorkloadTier == AdaptiveTier.Gaming &&
               _smartAutoState.TrackedWorkloadPid is int pid &&
               _foregroundMonitor.IsProcessAlive(pid);
    }

    public static bool ShouldPollNvmlOnBattery(bool isOnBattery, bool isMatchedGameRunning) =>
        !isOnBattery || isMatchedGameRunning;

    public const double MinValidGpuEcFallbackTempC = 20.0;

    /// <summary>
    /// Filters Clevo's 20°C placeholder EC GPU temperature reading (and invalid/zero values)
    /// when NVML is unavailable or paused on battery.
    /// </summary>
    public static double? FilterGpuEcTempFallback(double? gpuEcTempC) =>
        gpuEcTempC is double t && double.IsFinite(t) && t > MinValidGpuEcFallbackTempC
            ? t
            : null;

    internal void SetClv0001SnapshotForTest(Clv0001SensorSnapshot? snapshot) => _clv0001Snapshot = snapshot;

    internal double? LastEvaluatedGpuFallbackTempC { get; private set; }
    internal bool LastEvaluatedGpuTempValid { get; private set; }

    internal void EvaluateSmartAuto(double? cpuLoadPercent)
    {
        var isOnAc = !IsOnBatteryPower();
        var proc = _foregroundMonitor.GetActiveProcessName();
        var fgPid = _foregroundMonitor.GetActiveProcessId();
        var trackedPid = _smartAutoState.TrackedWorkloadPid ?? 0;
        var trackedAlive = trackedPid > 0 && (trackedPid == fgPid || _foregroundMonitor.IsProcessAlive(trackedPid));
        var trackedBusy = trackedAlive && trackedPid != fgPid && _foregroundMonitor.IsProcessAliveAndBusy(trackedPid);
        var isFullscreenD3d = _activityMonitor.IsFullscreenD3DActive();
        var isBorderlessFullscreen = !isFullscreenD3d && _activityMonitor.IsBorderlessFullscreenActive();
        var isMediaOrDisplayAwake = _activityMonitor.IsDisplayAwakeRequested();
        var idleSeconds = _activityMonitor.GetUserIdleSeconds();
        var isInternalPanel = InternalDisplayDetector.IsPrimaryInternalPanel();
        var cpuTemp = _clv0001Snapshot?.CpuTempC;
        var isDgpuOffOrGated = _isDgpuAsleep || _lastDgpuPowerState is DgpuPowerState.AsleepD3 or DgpuPowerState.HardwareGated;
        // If dGPU is awake but NVML is not polled, use existing CLV0001 GPU temp reading if > 20°C; else stale.
        var fallbackEcTemp = FilterGpuEcTempFallback(_clv0001Snapshot?.GpuEcTempC);
        double? gpuTemp = isDgpuOffOrGated
            ? null
            : (_lastGpuTempC ?? fallbackEcTemp);
        var isGpuTempValid = !isDgpuOffOrGated && gpuTemp is double gt && double.IsFinite(gt) && gt > 0;
        LastEvaluatedGpuFallbackTempC = gpuTemp;
        LastEvaluatedGpuTempValid = isGpuTempValid;
        var isDgpuAwake = !isDgpuOffOrGated && (_isNvidiaAvailable || _lastDgpuPowerState == DgpuPowerState.AwakeD0);
        var nowUtc = DateTimeOffset.UtcNow;

        var snapshot = new SmartAutoSensorSnapshot(
            IsOnAcPower: isOnAc,
            IsManuallyPaused: !SmartAutoEnabled,
            FansUnlocked: FanControl.IsUnlocked,
            CpuPowerUnlocked: CpuPowerUnlocked,
            GpuTuningUnlocked: GpuTuningUnlocked,
            OptimizerUnlocked: OptimizerUnlocked,
            CpuLoadPercent: cpuLoadPercent,
            CpuTempC: cpuTemp,
            IsCpuTempValid: cpuTemp is double ct && double.IsFinite(ct) && ct > 0,
            GpuTempC: gpuTemp,
            IsGpuTempValid: isGpuTempValid,
            Gpu3DLoadPercent: _lastGpuLoadPercent,
            IsGpuLoadValid: _isNvidiaAvailable && !isDgpuOffOrGated && _lastGpuLoadPercent.HasValue,
            IsDgpuActive: isDgpuAwake,
            IsDgpuAsleep: isDgpuOffOrGated,
            ForegroundProcessName: proc,
            ForegroundProcessId: fgPid,
            IsFullscreenD3D: isFullscreenD3d,
            IsBorderlessFullscreen: isBorderlessFullscreen,
            IsMediaOrDisplayAwake: isMediaOrDisplayAwake,
            IsDisplayOff: _isDisplayOff,
            UserIdleSeconds: idleSeconds,
            IsTrackedProcessAliveAndBusy: trackedBusy,
            IsInternalPanelTarget: isInternalPanel,
            IsTrackedProcessAlive: trackedAlive,
            DgpuPowerState: _lastDgpuPowerState);

        var decision = SmartAutoV2Evaluator.Evaluate(snapshot, _smartAutoState, nowUtc, _smartAutoConfig);

        // Immediately sync Windows power plan (e.g. High/Ultimate Performance -> Balanced) + overlay
        // on startup / Smart Auto enable instead of waiting for a later tier transition.
        if (SmartAutoEnabled && _smartAutoNeedsInitialOverlaySync)
        {
            _smartAutoNeedsInitialOverlaySync = false;
            _ = _powerOverlayService.ApplyOverlayForTier(decision.PowerTier, isOnBattery: !isOnAc);
            OsControls.SyncSelectedPowerPlanToActive();
        }

        SmartAutoActiveTier = decision.PowerTier;
        if (decision.IsTierTransition || decision.IsFanFloorTransition)
        {
            var fromTier = decision.PreviousTier ?? decision.PowerTier;
            var structuredLog = AdaptivePerformanceEngine.FormatTierTransitionLog(
                nowUtc,
                fromTier,
                decision.PowerTier,
                $"{decision.Reason} | FanFloor: {decision.PreviousFan} -> {decision.EffectiveFan}",
                cpuTemp,
                gpuTemp,
                cpuLoadPercent ?? double.NaN,
                _lastGpuLoadPercent ?? double.NaN,
                isOnAc);
            _controlAuditLog.Write(new ControlAuditEntry(
                nowUtc,
                decision.IsTierTransition ? "Smart Auto" : "Smart Auto Fan Floor",
                ControlAction.Applied,
                $"{fromTier}/{decision.PreviousFan}",
                $"{decision.PowerTier}/{decision.EffectiveFan}",
                structuredLog));
        }

        if (decision.IsTierTransition || decision.IsFanFloorTransition || decision.ShouldSwitchRefreshRate)
            _smartAutoApplyQueue.Enqueue(new SmartAutoApplyRequest(decision, snapshot, nowUtc));

        SmartAutoTriggerText = decision.Reason;
        SmartAutoStatus = $"Active: {decision.PowerTier} · Fan: {decision.EffectiveFan} · {decision.Reason}";
    }

    private void AddCustomGameProcess()
    {
        var normalized = AdaptivePerformanceEngine.NormalizeProcessName(NewGameProcess);
        if (string.IsNullOrEmpty(normalized))
            return;
        if (!_smartAutoConfig.CustomGameProcesses.Contains(normalized, StringComparer.OrdinalIgnoreCase))
        {
            _smartAutoConfig.CustomGameProcesses.Add(normalized);
            _smartAutoConfigService.Save(_smartAutoConfig);
            _adaptiveEngine.UpdateConfig(_smartAutoConfig);
            OnPropertyChanged(nameof(CustomGameProcesses));
        }
        NewGameProcess = string.Empty;
    }

    private void RemoveCustomGameProcess(string name)
    {
        if (_smartAutoConfig.CustomGameProcesses.Remove(name))
        {
            _smartAutoConfigService.Save(_smartAutoConfig);
            _adaptiveEngine.UpdateConfig(_smartAutoConfig);
            OnPropertyChanged(nameof(CustomGameProcesses));
        }
    }

    private void AddCustomEditingProcess()
    {
        var normalized = AdaptivePerformanceEngine.NormalizeProcessName(NewEditingProcess);
        if (string.IsNullOrEmpty(normalized))
            return;
        if (!_smartAutoConfig.CustomEditingProcesses.Contains(normalized, StringComparer.OrdinalIgnoreCase))
        {
            _smartAutoConfig.CustomEditingProcesses.Add(normalized);
            _smartAutoConfigService.Save(_smartAutoConfig);
            _adaptiveEngine.UpdateConfig(_smartAutoConfig);
            OnPropertyChanged(nameof(CustomEditingProcesses));
        }
        NewEditingProcess = string.Empty;
    }

    private void RemoveCustomEditingProcess(string name)
    {
        if (_smartAutoConfig.CustomEditingProcesses.Remove(name))
        {
            _smartAutoConfigService.Save(_smartAutoConfig);
            _adaptiveEngine.UpdateConfig(_smartAutoConfig);
            OnPropertyChanged(nameof(CustomEditingProcesses));
        }
    }

    private void ApplyFanReadings(Clv0001SensorSnapshot? snapshot)
    {
        CpuFanRpmValue = snapshot is null ? "Unavailable" : $"{snapshot.CpuFanRpm:0} RPM";
        CpuFanDutyPercent = snapshot?.CpuFanDutyPercent ?? 0;
        CpuFanDutyValue = snapshot is null ? "Unavailable" : $"{snapshot.CpuFanDutyPercent}%";
        GpuFanRpmValue = snapshot is null ? "Unavailable" : $"{snapshot.GpuFanRpm:0} RPM";
        GpuFanDutyPercent = snapshot?.GpuFanDutyPercent ?? 0;
        GpuFanDutyValue = snapshot is null ? "Unavailable" : $"{snapshot.GpuFanDutyPercent}%";
        var cpuSparklineRpm = _cpuFanDebouncer.Filter(snapshot?.CpuFanRpm);
        var gpuSparklineRpm = _gpuFanDebouncer.Filter(snapshot?.GpuFanRpm);
        if (!IsEcoBackgroundMode)
        {
            var rebuild = ShouldRebuildMonitoringVisuals;
            CpuFanRpmSparkline.Record(cpuSparklineRpm, cpuSparklineRpm is double cr ? $"{cr:0} RPM" : "Unavailable", rebuildPoints: rebuild);
            GpuFanRpmSparkline.Record(gpuSparklineRpm, gpuSparklineRpm is double gr ? $"{gr:0} RPM" : "Unavailable", rebuildPoints: rebuild);
        }
        GpuEcTemperatureValue = TelemetryFormatter.FormatGpuEcTemperature(
            snapshot?.GpuEcTempC,
            _isNvidiaAvailable);
        FanControl.UpdateLiveTemperatures(
            snapshot?.CpuTempC,
            snapshot?.GpuEcTempC,
            snapshot?.CpuFanDutyPercent ?? 0,
            snapshot?.GpuFanDutyPercent ?? 0);
        OnPropertyChanged(nameof(Clv0001LiveSummary));
    }

    private void UpdateGpuEcTemperature()
    {
        GpuEcTemperatureValue = TelemetryFormatter.FormatGpuEcTemperature(
            _clv0001Snapshot?.GpuEcTempC,
            _isNvidiaAvailable);
        OnPropertyChanged(nameof(Clv0001LiveSummary));
    }

    internal void ApplyDgpuNvmlPausedOnBatterySnapshot(DgpuPowerState dState)
    {
        _lastDgpuPowerState = dState;
        _isDgpuAsleep = false;
        _gpuUiState = GpuUiState.AwakePausedOnBattery;
        _lastGpuLoadPercent = null;
        _lastGpuTempC = null;

        var prevAvailable = _isNvidiaAvailable;
        _isNvidiaAvailable = false;
        if (prevAvailable != _isNvidiaAvailable)
            OnPropertyChanged(nameof(IsNvidiaAvailable));

        var validEcTemp = FilterGpuEcTempFallback(_clv0001Snapshot?.GpuEcTempC);
        GpuStatus = "Awake · NVML paused on DC (no matched Gaming process)";
        GpuName = "NVIDIA RTX 4060 (Awake · NVML paused on DC)";
        GpuUsageValue = "Paused";
        GpuTemperatureValue = validEcTemp is double ec ? $"{ec:0}°C" : "N/A";
        GpuMemoryValue = "Paused";
        GpuPowerValue = "Paused";
        GpuCoreClockValue = "Paused";
        GpuMemoryClockValue = "Paused";
        GpuUsage = 0;
        GpuMemoryUsage = 0;
        GpuTemperaturePercent = validEcTemp is double ect ? Math.Clamp(ect, 0, 100) : 0;
        GpuUsageDetail = "Awake · NVML skipped on DC until a matched Gaming process runs";
        GpuTemperatureDetail = validEcTemp is not null
            ? "CLV0001 EC GPU temperature fallback"
            : "Warming up / awaiting valid EC temp or Gaming process";
        NotifyGpuUiStateChanged();
        GpuTuning.NotifyAvailabilityOrLockChanged();
        UpdateGpuEcTemperature();
        UpdateCapabilities();
    }

    internal void ApplyDgpuAsleepSnapshot()
    {
        _lastDgpuPowerState = DgpuPowerState.AsleepD3;
        _isDgpuAsleep = true;
        _gpuUiState = GpuUiState.AsleepD3;
        _lastGpuLoadPercent = null;
        _lastGpuTempC = null;

        var prevAvailable = _isNvidiaAvailable;
        _isNvidiaAvailable = false;
        if (prevAvailable != _isNvidiaAvailable)
            OnPropertyChanged(nameof(IsNvidiaAvailable));

        GpuStatus = "RTX 4060 Sleeping (D3) · polling paused";
        GpuName = "NVIDIA RTX 4060 (Sleeping · D3)";
        GpuUsageValue = "Asleep";
        GpuTemperatureValue = "Asleep";
        GpuMemoryValue = "Asleep";
        GpuPowerValue = "0 W";
        GpuCoreClockValue = "Asleep";
        GpuMemoryClockValue = "Asleep";
        GpuUsage = 0;
        GpuMemoryUsage = 0;
        GpuTemperaturePercent = 0;
        GpuUsageDetail = "dGPU in PCI D3 sleep state (cfgmgr32)";
        GpuTemperatureDetail = "NVML polling paused to keep RTX 4060 asleep";
        NotifyGpuUiStateChanged();
        GpuTuning.NotifyAvailabilityOrLockChanged();
        UpdateGpuEcTemperature();
        UpdateCapabilities();
    }

    internal void ApplyIgpuSnapshot(IgpuSnapshot snapshot)
    {
        IntelGpuStatusValue = snapshot.Status;
        IntelGpu3dLoadValue = TelemetryFormatter.FormatMetric(snapshot.Engine3dPercent, "0", "%");
        IntelGpuDecodeLoadValue = TelemetryFormatter.FormatMetric(snapshot.VideoDecodePercent, "0", "%");
        IntelGpuSharedMemoryValue = IgpuTelemetryService.FormatSharedMemory(snapshot.SharedMemoryUsedGiB, snapshot.SharedMemoryTotalGiB);
    }

    internal void ApplyDgpuHardwareGatedSnapshot()
    {
        _lastDgpuPowerState = DgpuPowerState.HardwareGated;
        _isDgpuAsleep = true;
        _gpuUiState = GpuUiState.HardwareGated;
        _lastGpuLoadPercent = null;
        _lastGpuTempC = null;

        var prevAvailable = _isNvidiaAvailable;
        _isNvidiaAvailable = false;
        if (prevAvailable != _isNvidiaAvailable)
            OnPropertyChanged(nameof(IsNvidiaAvailable));

        GpuStatus = "Hardware Gated (iGPU-Only · 0W)";
        GpuName = "NVIDIA RTX 4060 (Hardware Gated)";
        GpuUsageValue = "Gated";
        GpuTemperatureValue = "Gated";
        GpuMemoryValue = "Gated";
        GpuPowerValue = "0 W";
        GpuCoreClockValue = "Gated";
        GpuMemoryClockValue = "Gated";
        GpuUsage = 0;
        GpuMemoryUsage = 0;
        GpuTemperaturePercent = 0;
        GpuUsageDetail = "NVIDIA display node phantom / hardware-gated (dGPU OFF)";
        GpuTemperatureDetail = "iGPU-only mode · zero dGPU power draw";
        IntelGpuStatusValue = IgpuTelemetryService.ResolveStatusLabel(isAvailable: true, isDgpuHardwareGated: true);
        NotifyGpuUiStateChanged();
        GpuTuning.NotifyAvailabilityOrLockChanged();
        UpdateGpuEcTemperature();
        UpdateCapabilities();
    }

    internal void ApplyGpuSnapshot(GpuSnapshot snapshot, DgpuPowerState dState = DgpuPowerState.Unknown)
    {
        var effectiveState = snapshot.IsAvailable && dState == DgpuPowerState.HardwareGated
            ? DgpuPowerState.AwakeD0
            : dState;
        _lastDgpuPowerState = effectiveState;
        _isDgpuAsleep = effectiveState is DgpuPowerState.AsleepD3 or DgpuPowerState.HardwareGated;
        _gpuUiState = snapshot.IsAvailable
            ? GpuUiState.Active
            : effectiveState switch
            {
                DgpuPowerState.HardwareGated => GpuUiState.HardwareGated,
                DgpuPowerState.AsleepD3 => GpuUiState.AsleepD3,
                _ => GpuUiState.Active
            };
        GpuStatus = snapshot.StatusMessage;
        var prevAvailable = _isNvidiaAvailable;
        _isNvidiaAvailable = snapshot.IsAvailable;
        if (prevAvailable != _isNvidiaAvailable)
            OnPropertyChanged(nameof(IsNvidiaAvailable));
        if (snapshot.IsAvailable &&
            string.Equals(DgpuToggleStatus, Clv0001DgpuPowerControlService.StatusOnPending, StringComparison.Ordinal))
        {
            DgpuToggleStatus = Clv0001DgpuPowerControlService.StatusOnVerified;
        }
        if (snapshot.IsAvailable && IntelGpuStatusValue == "Primary (iGPU-Only)")
            IntelGpuStatusValue = "Active";
        NotifyGpuUiStateChanged();
        GpuTuning.NotifyAvailabilityOrLockChanged();
        UpdateGpuEcTemperature();
        UpdateCapabilities();

        if (!snapshot.IsAvailable)
        {
            _lastGpuLoadPercent = null;
            _lastGpuTempC = null;
            GpuName = snapshot.Name;
            GpuUsageValue = "N/A";
            GpuTemperatureValue = "N/A";
            GpuMemoryValue = "N/A";
            GpuPowerValue = "N/A";
            GpuCoreClockValue = "N/A";
            GpuMemoryClockValue = "N/A";
            GpuUsage = 0;
            GpuMemoryUsage = 0;
            GpuTemperaturePercent = 0;
            GpuUsageDetail = "NVIDIA driver telemetry is unavailable";
            GpuTemperatureDetail = "No temperature reading received";
            GpuMemoryDetail = "No dedicated VRAM reading received";
            GpuPowerDetail = "No power reading received";
            GpuHotSpotTemperatureValue = "N/A";
            GpuMemoryJunctionTemperatureValue = "N/A";
            GpuUtilizationSparkline.Record(null, "N/A");
            GpuTemperatureSparkline.Record(null, "N/A");
            return;
        }

        _lastGpuLoadPercent = snapshot.UtilizationPercent;
        _lastGpuTempC = snapshot.TemperatureC;
        GpuName = snapshot.Name;
        GpuUsage = snapshot.UtilizationPercent ?? 0;
        GpuUsageValue = TelemetryFormatter.FormatMetric(snapshot.UtilizationPercent, "0", "%");
        GpuTemperatureValue = TelemetryFormatter.FormatMetric(snapshot.TemperatureC, "0", "°C");
        GpuTemperaturePercent = snapshot.TemperatureC is double gt ? Math.Clamp(gt, 0, 100) : 0;
        GpuPowerValue = TelemetryFormatter.FormatMetric(snapshot.PowerWatts, "0.0", " W");
        GpuCoreClockValue = TelemetryFormatter.FormatMetric(snapshot.CoreClockMHz, "0", " MHz");
        GpuMemoryClockValue = TelemetryFormatter.FormatMetric(snapshot.MemoryClockMHz, "0", " MHz");
        GpuUsageDetail = snapshot.Name;
        GpuTemperatureDetail = "Driver-reported GPU core temperature";
        if (!IsEcoBackgroundMode)
        {
            var rebuild = ShouldRebuildMonitoringVisuals;
            GpuUtilizationSparkline.Record(snapshot.UtilizationPercent, GpuUsageValue, rebuildPoints: rebuild);
            GpuTemperatureSparkline.Record(snapshot.TemperatureC, GpuTemperatureValue, rebuildPoints: rebuild);
        }

        if (snapshot.MemoryUsedMiB is double usedMiB &&
            snapshot.MemoryTotalMiB is double totalMiB &&
            totalMiB > 0)
        {
            GpuMemoryUsage = Math.Clamp(usedMiB * 100 / totalMiB, 0, 100);
            GpuMemoryValue = $"{usedMiB / 1024:0.0} / {totalMiB / 1024:0.0} GiB";
            GpuMemoryDetail = $"{GpuMemoryUsage:0}% of dedicated VRAM in use";
        }
        else
        {
            GpuMemoryUsage = 0;
            GpuMemoryValue = "N/A";
            GpuMemoryDetail = "Dedicated VRAM usage not reported";
        }

        var clocks = $"Core {TelemetryFormatter.FormatMetric(snapshot.GraphicsClockMHz, "0", " MHz")} · Memory {TelemetryFormatter.FormatMetric(snapshot.MemoryClockMHz, "0", " MHz")}";
        GpuPowerDetail = $"{clocks} · Driver {snapshot.DriverVersion}";
        if (snapshot.HotSpotTempC is double hotSpot)
            GpuHotSpotTemperatureValue = $"{hotSpot:0}°C";
        if (snapshot.MemoryJunctionTempC is double memoryJunction)
            GpuMemoryJunctionTemperatureValue = $"{memoryJunction:0}°C";
    }

    private void UpdateCapabilities()
    {
        Capabilities = HardwareCapabilitySnapshot.Create(
            isClv0001Published: _isClv0001Published,
            isClv0001TelemetryAvailable: _isClv0001TelemetryAvailable,
            isNvidiaAvailable: _isNvidiaAvailable,
            isCpuTempAvailable: _isCpuTempAvailable,
            isCpuPackagePowerAvailable: false,
            isFanRpmAvailable: _isFanRpmAvailable,
            isBatteryTelemetryAvailable: _isBatteryTelemetryAvailable,
            isFanControlAvailable: FanControl.IsAvailable,
            isFanControlUnlocked: FanControl.IsUnlocked,
            isCpuPowerUnlocked: CpuPowerUnlocked,
            isBatteryControlUnlocked: BatteryControlUnlocked,
            isKeyboardControlUnlocked: KeyboardControlUnlocked);
        CapabilitySummary = Capabilities.Summary;
        OnPropertyChanged(nameof(SafetyModeLabel));
        OnPropertyChanged(nameof(PerformanceCapabilities));
        OnPropertyChanged(nameof(OemHardwareControls));
        OnPropertyChanged(nameof(BatteryCapabilities));
        OnPropertyChanged(nameof(KeyboardCapabilities));
    }

    private void CopyDiagnosticSummary()
    {
        var summary = BuildDiagnosticSummary();
        try
        {
            Clipboard.SetText(LogSanitizer.SanitizeForPublicSupport(DiagnosticSummaryFormatter.Format(summary)));
            DiagnosticActionStatus = "Diagnostic summary copied to clipboard.";
        }
        catch (ExternalException ex)
        {
            DiagnosticActionStatus = $"Could not copy diagnostic summary: {ex.Message}";
        }
        catch (InvalidOperationException ex)
        {
            DiagnosticActionStatus = $"Could not copy diagnostic summary: {ex.Message}";
        }
    }

    private DiagnosticSummaryData BuildDiagnosticSummary()
    {
        var providers = ReadOnlyStatus.Providers
            .Select(provider => new DiagnosticProviderState(provider.Name, provider.Availability.ToString()))
            .Append(new DiagnosticProviderState("NVIDIA telemetry", _isNvidiaAvailable ? "Available" : "Unavailable"))
            .Append(new DiagnosticProviderState("Hardware sensors", _hardwareSensorStatus))
            .Append(new DiagnosticProviderState(
                "CLV0001 Read-Only Telemetry",
                Clv0001TelemetryStatus))
            .Append(new DiagnosticProviderState("CLV0001 Fan Control", FanControl.DiagnosticStatus))
            .Append(new DiagnosticProviderState("Battery Charge Mode (0x15)", SystemControls.BatteryModeReadout))
            .Append(new DiagnosticProviderState("OEM Power Mode (0x36)", SystemControls.CurrentOemPowerModeLabel))
            .Append(new DiagnosticProviderState("CPU Power Limits (0x44)", SystemControls.CpuPowerDiagnosticSummary))
            .Append(new DiagnosticProviderState("CPU Tuning (powrprof)", SystemControls.CpuTuningDiagnosticSummary))
            .Append(new DiagnosticProviderState("Keyboard Lighting (0x67/0x79)", SystemControls.KeyboardDiagnosticSummary))
            .Append(new DiagnosticProviderState("GPU Tuning (NVML)", GpuTuning.DiagnosticSummary))
            .Append(new DiagnosticProviderState("System Optimizer", Optimizer.DiagnosticSummary))
            .Append(new DiagnosticProviderState("Display Refresh Rates", SystemControls.SupportedRefreshRatesSummary))
            .Append(new DiagnosticProviderState("Battery telemetry", BatteryTelemetry.IsAvailable ? "Available" : "Unavailable"))
            .ToArray();
        var summary = new DiagnosticSummaryData(
            BuildLabel,
            IsProcessElevated(),
            $"{CpuValue} load; {CpuClockValue} clock; {CpuTemperatureValue} temperature; CPU Fan {CpuFanRpmValue} ({CpuFanDutyValue}); {FanControl.DiagnosticStatus}; OEM Power Mode {SystemControls.CurrentOemPowerModeLabel}; CPU Limits {SystemControls.CpuPowerDiagnosticSummary}",
            $"{GpuName}; {GpuUsageValue}; {GpuTemperatureValue}; GPU Fan {GpuFanRpmValue} ({GpuFanDutyValue}); Hot Spot {GpuHotSpotTemperatureValue}; Memory Junction {GpuMemoryJunctionTemperatureValue}; Core/Mem clocks {GpuCoreClockValue}/{GpuMemoryClockValue}; VRAM {GpuMemoryValue}; Package Power {GpuPowerValue}; Intel UHD {IntelGpuCoreClockValue}, 3D {IntelGpu3dLoadValue}, Decode {IntelGpuDecodeLoadValue}, Shared VRAM {IntelGpuSharedMemoryValue}; GPU EC Temp {GpuEcTemperatureValue}; Factory curves {FanControl.FactoryTableSummary}",
            $"{BatteryTelemetry.ChargePercent} charge; {BatteryTelemetry.ChargeRate}; Charge Mode {SystemControls.BatteryModeReadout}",
            $"{ReadOnlyStatus.PrimaryDisplayResolution}; {ReadOnlyStatus.PrimaryDisplayRefreshRate}; Supported [{SystemControls.SupportedRefreshRatesSummary}]",
            ReadOnlyStatus.ActivePowerPlan,
            $"{OemBridgeValue} — {OemBridgeDetail}",
            providers,
            ActivePreset: FanControl.ActivePresetName,
            TrayState: TrayStateLabel,
            PresetsPath: FanControl.PresetsPath,
            KeyboardStatus: SystemControls.KeyboardDiagnosticSummary,
            CpuPowerLimits: SystemControls.CpuPowerDiagnosticSummary,
            GpuTuningStatus: GpuTuning.DiagnosticSummary,
            SmartAutoStatus: SmartAutoStatus,
            SmartAutoConfigPath: SmartAutoConfigPath,
            CpuTuningStatus: SystemControls.CpuTuningDiagnosticSummary,
            OptimizerStatus: Optimizer.DiagnosticSummary);
        return DiagnosticSummaryFormatter.BuildDiagnosticSummary(summary);
    }

    private void OpenLogsFolder()
    {
        if (!Directory.Exists(Diagnostics.LogsDirectory))
        {
            DiagnosticActionStatus = "Logs folder does not exist yet.";
            return;
        }

        try
        {
            var fullDir = Path.GetFullPath(Diagnostics.LogsDirectory);
            if (SafeLocalFileGuard.HasReparsePoint(fullDir))
            {
                DiagnosticActionStatus = "Refusing to open logs folder because it contains a reparse point / symlink.";
                return;
            }

            var explorerPath = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "explorer.exe");
            var psi = new ProcessStartInfo(explorerPath)
            {
                UseShellExecute = false
            };
            psi.ArgumentList.Add(fullDir);
            Process.Start(psi);
            DiagnosticActionStatus = "Opened logs folder.";
        }
        catch (System.ComponentModel.Win32Exception ex)
        {
            DiagnosticActionStatus = $"Could not open logs folder: {ex.Message}";
        }
        catch (InvalidOperationException ex)
        {
            DiagnosticActionStatus = $"Could not open logs folder: {ex.Message}";
        }
    }

    private static bool IsProcessElevated()
    {
        using var identity = WindowsIdentity.GetCurrent();
        return new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator);
    }

    /// <summary>True when any volatile session override must be reverted before the app exits.
    /// Persistent dGPU OFF is intentionally NOT reverted on shutdown/restart so it is remembered across cold boots.</summary>
    public bool HasSessionOverride =>
        FanControl.HasSessionOverride ||
        GpuTuning.HasSessionOverride ||
        Optimizer.IsGamingBoostActive ||
        SystemControls.HasCpuPowerOverride ||
        SystemControls.HasCpuTuningOverride;

    public async Task<bool> AutoRevertFanControlOnShutdownAsync()
    {
        _startupProfile.Suspended = true;
        _smartAutoEnabled = false;

        var budget = TimeSpan.FromMilliseconds(Clv0001CpuPowerTuningService.DefaultShutdownWaitTimeoutMs);
        var sw = System.Diagnostics.Stopwatch.StartNew();

        // 1. Stop Smart Auto queue and wait for consumer within the shared 1500 ms bound.
        // Keep UI synchronization context so RevertOverridesAsync and DiagnosticActionStatus resume safely on UI thread.
        var queueStopped = await _smartAutoApplyQueue.StopAndWaitAsync(budget);
        if (!queueStopped)
        {
            DiagnosticActionStatus = "Timed out waiting for Smart Auto apply queue during shutdown.";
            _startupProfile.Suspended = false;
            return false;
        }

        // 2. Acquire the shared write gate using the remaining 1500 ms budget, then revert.
        var remaining = budget - sw.Elapsed;
        if (remaining <= TimeSpan.Zero)
        {
            DiagnosticActionStatus = "Shutdown revert budget exhausted before acquiring hardware write gate.";
            _startupProfile.Suspended = false;
            return false;
        }

        var acquired = await _hardwareWriteGate.WaitAsync(remaining);
        if (!acquired)
        {
            DiagnosticActionStatus = "Timed out acquiring hardware write gate during shutdown.";
            _startupProfile.Suspended = false;
            return false;
        }

        bool reverted;
        try
        {
            reverted = await RevertOverridesAsync();
        }
        finally
        {
            _hardwareWriteGate.Release();
        }

        if (!reverted)
            _startupProfile.Suspended = false;
        return reverted;
    }

    private async Task<bool> RevertOverridesAsync()
    {
        try
        {
            if (GpuTuning.HasSessionOverride)
                _ = await GpuTuning.AutoRevertOnShutdownAsync();
            if (Optimizer.IsGamingBoostActive)
                _ = await Optimizer.AutoRevertOnShutdownAsync();

            var result = await FanControl.AutoRevertOnShutdownAsync();
            FanControl.RefreshFromService();
            if (!result.Succeeded)
                DiagnosticActionStatus = result.Message;

            // Runs after the fans so a CPU power failure cannot skip the fan revert.
            var cpuPowerReverted = await SystemControls.AutoRevertCpuPowerOnShutdownAsync();
            if (!cpuPowerReverted)
                DiagnosticActionStatus = SystemControls.CpuPowerStatus;

            var cpuTuningReverted = true;
            if (SystemControls.HasCpuTuningOverride)
            {
                cpuTuningReverted = await SystemControls.AutoRevertCpuPowerTuningOnShutdownAsync();
                if (!cpuTuningReverted)
                    DiagnosticActionStatus = SystemControls.CpuTuningStatus;
            }

            return result.Succeeded && cpuPowerReverted && cpuTuningReverted;
        }
        catch (IOException ex)
        {
            var message = $"Fan auto-revert failed; app close was blocked: {ex.Message}";
            DiagnosticActionStatus = message;
            FanControl.ReportStatus(message);
            return false;
        }
        catch (UnauthorizedAccessException ex)
        {
            var message = $"Fan auto-revert access denied; app close was blocked: {ex.Message}";
            DiagnosticActionStatus = message;
            FanControl.ReportStatus(message);
            return false;
        }
        catch (InvalidOperationException ex)
        {
            var message = $"Fan auto-revert failed; app close was blocked: {ex.Message}";
            DiagnosticActionStatus = message;
            FanControl.ReportStatus(message);
            return false;
        }
    }

    /// <summary>
    /// Thread-pool-safe revert for Windows WM_ENDSESSION / SessionEnding (never marshals onto the UI dispatcher).
    /// </summary>
    internal async Task RevertOverridesForSessionEndingAsync(TimeSpan timeout)
    {
        _startupProfile.Suspended = true;
        _smartAutoEnabled = false;
        using var cts = new CancellationTokenSource(timeout);
        try
        {
            _ = await _smartAutoApplyQueue.StopAndWaitAsync(timeout).ConfigureAwait(false);
            if (GpuTuning.HasSessionOverride)
                _ = await GpuTuning.AutoRevertOnShutdownAsync().ConfigureAwait(false);
            if (Optimizer.IsGamingBoostActive)
                _ = await Optimizer.AutoRevertOnShutdownAsync().ConfigureAwait(false);
            _ = await _fanService.AutoRevertOnShutdownAsync().ConfigureAwait(false);
            _ = await _cpuPowerService.AutoRevertOnShutdownAsync().ConfigureAwait(false);
            if (_cpuTuningService.HasSessionOverride)
                _ = await _cpuTuningService.AutoRevertOnShutdownAsync().ConfigureAwait(false);
        }
        catch
        {
            // Bounded best-effort revert during OS session end.
        }
    }

    public async Task<string> EmergencyResetAllHardwareAsync()
    {
        SmartAutoEnabled = false;
        ActiveMasterProfile = null;
        var notes = new List<string>();

        try
        {
            if (FanControl.IsAvailable)
            {
                FanControlUnlocked = true;
                await FanControl.RestoreAutomaticForEmergencyResetAsync();
                notes.Add("Fans -> EC Default");
            }
            else
            {
                notes.Add("Fans skipped (CLV0001 unavailable)");
            }

            CpuPowerUnlocked = true;
            try
            {
                new WindowsPowerPlanControlBackend().SetActivePowerPlan(WindowsPowerOverlayService.BalancedSchemeGuid);
                OsControls.SyncSelectedPowerPlanToActive();
            }
            catch
            {
                // Best-effort switch to Balanced scheme.
            }
            await SystemControls.ResetCpuTuningDefaultAsync();
            notes.Add("CPU -> EC Default + Balanced / Aggressive / EPP 50 / Max 100%");

            GpuTuningUnlocked = true;
            await GpuTuning.ResetDefaultAsync();
            notes.Add("GPU -> Unlocked Clocks");

            BatteryControlUnlocked = true;
            await SystemControls.ResetBatteryDefaultAsync();
            notes.Add("Battery -> Full 100%");

            KeyboardControlUnlocked = true;
            await SystemControls.ResetKeyboardDefaultAsync();
            notes.Add("Keyboard -> Static Pure White 50%");

            OptimizerUnlocked = true;
            await Optimizer.RestoreNormalModeAsync();
            notes.Add("Optimizer -> Normal Mode");

            if (_isElevatedCheck())
            {
                if (_dgpuPowerControlService.IsDisabledByApp || GpuUiState == GpuUiState.HardwareGated)
                {
                    var dgpuOn = await SetDgpuEnabledAsync(true);
                    if (dgpuOn)
                        _dgpuPowerControlService.ClearOffStateMarker();
                    notes.Add(dgpuOn ? "dGPU -> ON" : "dGPU ON failed (check audit log)");
                }
                else if (_dgpuPowerMonitor.QueryPowerState() is DgpuPowerState.AwakeD0 or DgpuPowerState.AsleepD3)
                {
                    _dgpuPowerControlService.ClearOffStateMarker();
                }
            }
            else if (_dgpuPowerControlService.IsDisabledByApp)
            {
                notes.Add("dGPU ON skipped (requires Administrator privileges — re-run elevated to turn RTX 4060 back ON)");
            }

            _startupProfile.ClearAllSavedOverrides();
        }
        finally
        {
            FanControlUnlocked = false;
            CpuPowerUnlocked = false;
            BatteryControlUnlocked = false;
            KeyboardControlUnlocked = false;
            GpuTuningUnlocked = false;
            OptimizerUnlocked = false;
        }

        _controlAuditLog.Write(new ControlAuditEntry(
            DateTimeOffset.UtcNow,
            "Emergency Factory Reset",
            ControlAction.Reverted,
            "Session state",
            "Safe defaults + SAFE MODE (All Locked)",
            string.Join(" · ", notes)));

        return "Emergency Reset complete (All 6 sections re-locked): " + string.Join(" · ", notes);
    }

    public void Dispose()
    {
        Stop();
        ReadOnlyStatus.Dispose();
        BatteryTelemetry.Dispose();
        FanControl.Dispose();
        SystemControls.Dispose();
        GpuTuning.Dispose();
        Optimizer.Dispose();
        OsControls.Dispose();
        _gpuPollingCts?.Dispose();
        _gpuPollingCts = null;
        _clv0001PollingCts?.Dispose();
        _clv0001PollingCts = null;
        _clv0001Telemetry.Dispose();
        _nvmlTelemetry.Dispose();
        _igpuTelemetry.Dispose();
        _smartAutoApplyQueue.Dispose();
        _hardwareWriteGate.Dispose();
        _foregroundMonitor.Dispose();
        _cpuClock.Dispose();
    }
}
