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
using G6ControlCenter.Services;
using G6ControlCenter.UI;

namespace G6ControlCenter.ViewModels;

public sealed class MainViewModel : ObservableObject, IDisposable
{
    private readonly SystemMetricsService _metrics = new();
    private readonly NvidiaSmiService _nvidia = new();
    private readonly CpuPerformanceClockService _cpuClock = new();
    private readonly InsydeBridgeDiscoveryService _bridgeDiscovery = new();
    private readonly Clv0001ReadOnlyTelemetryProvider _clv0001Telemetry = new();
    private readonly IControlAuditLog _controlAuditLog;
    private readonly IUserPreferencesService _preferencesService;
    private readonly WorkspaceNavigationState _workspaceNavigation = new();
    private readonly RelayCommand _navigateWorkspaceCommand;
    private readonly RelayCommand _copyDiagnosticSummaryCommand;
    private readonly RelayCommand _openLogsFolderCommand;
    public ReadOnlyStatusViewModel ReadOnlyStatus { get; } = new();
    public BatteryTelemetryViewModel BatteryTelemetry { get; } = new();
    public DiagnosticsWorkspaceViewModel Diagnostics { get; } = new();
    public OsControlViewModel OsControls { get; }
    public Clv0001FanControlViewModel FanControl { get; }
    public SparklineSeriesViewModel CpuLoadSparkline { get; } = new();
    public SparklineSeriesViewModel GpuUtilizationSparkline { get; } = new();
    public SparklineSeriesViewModel GpuTemperatureSparkline { get; } = new();
    public SparklineSeriesViewModel CpuFanRpmSparkline { get; } = new();
    public SparklineSeriesViewModel GpuFanRpmSparkline { get; } = new();
    public SparklineSeriesViewModel BatteryPowerRateSparkline { get; } = new();
    private readonly Dispatcher _dispatcher = Dispatcher.CurrentDispatcher;
    private readonly DispatcherTimer _timer;
    private CancellationTokenSource? _gpuPollingCts;
    private CancellationTokenSource? _hardwarePollingCts;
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
    private double? _hardwareCpuClockMHz;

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
    private string _cpuPowerValue = "—";
    private string _cpuFanRpmValue = "Waiting…";
    private string _cpuFanDutyValue = "N/A";
    private double _cpuFanDutyPercent;
    private string _gpuFanRpmValue = "Waiting…";
    private string _gpuFanDutyValue = "N/A";
    private double _gpuFanDutyPercent;
    private string _gpuEcTemperatureValue = "N/A";
    private string _gpuHotSpotTemperatureValue = "N/A";
    private string _gpuMemoryJunctionTemperatureValue = "N/A";
    private string _intelGpuCoreClockValue = "N/A";
    private string _intelGpu3dLoadValue = "N/A";
    private string _intelGpuDecodeLoadValue = "N/A";
    private string _intelGpuSharedMemoryValue = "N/A";
    private string _hardwareSensorStatus = "Starting hardware sensor discovery…";
    private string _cpuSensorSubtitle = "Starting hardware sensor discovery…";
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
    private bool _isCpuPackagePowerAvailable;
    private bool _isFanRpmAvailable;
    private bool _isBatteryTelemetryAvailable;
    private HardwareCapabilitySnapshot _capabilities = HardwareCapabilitySnapshot.Create();
    private string _capabilitySummary = HardwareCapabilitySnapshot.Create().Summary;
    private double? _fallbackCpuTemperatureC;
    private string _fallbackCpuTemperatureSource = "Not exposed";

    public MainViewModel()
        : this(new JsonUserPreferencesService(), new JsonFanPresetService())
    {
    }

    public MainViewModel(
        IUserPreferencesService preferencesService,
        IFanPresetService presetService)
    {
        _preferencesService = preferencesService ?? throw new ArgumentNullException(nameof(preferencesService));
        _minimizeToTrayOnClose = _preferencesService.Load().MinimizeToTrayOnClose;
        _controlAuditLog = new FileControlAuditLog();
        FanControl = new Clv0001FanControlViewModel(
            new Clv0001FanControlService(_clv0001Telemetry, _controlAuditLog),
            _controlAuditLog,
            presetService ?? throw new ArgumentNullException(nameof(presetService)));
        OsControls = new OsControlViewModel(auditLog: _controlAuditLog);
        FanControl.PropertyChanged += (_, args) =>
        {
            if (args.PropertyName is nameof(FanControl.IsAvailable) or nameof(FanControl.IsUnlocked))
            {
                UpdateCapabilities();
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
        };
        _navigateWorkspaceCommand = new RelayCommand(
            parameter => _workspaceNavigation.NavigateTo((Workspace)parameter!),
            parameter => parameter is Workspace workspace && Enum.IsDefined(workspace));
        _copyDiagnosticSummaryCommand = new RelayCommand(_ => CopyDiagnosticSummary(), _ => true);
        _openLogsFolderCommand = new RelayCommand(_ => OpenLogsFolder(), _ => true);
        BatteryTelemetry.ChargeRateSampled += (value, displayValue) =>
            BatteryPowerRateSparkline.Record(value, displayValue);
        BatteryTelemetry.PropertyChanged += (_, args) =>
        {
            if (args.PropertyName == nameof(BatteryTelemetryViewModel.IsAvailable))
            {
                _isBatteryTelemetryAvailable = BatteryTelemetry.IsAvailable;
                UpdateCapabilities();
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
    public string DiagnosticActionStatus { get => _diagnosticActionStatus; private set => SetProperty(ref _diagnosticActionStatus, value); }
    public string WorkspaceEyebrow => ActiveWorkspace switch
    {
        Workspace.Dashboard => "SYSTEM OVERVIEW",
        Workspace.Monitoring => "MONITORING",
        Workspace.Performance => "PERFORMANCE",
        Workspace.Battery => "BATTERY",
        Workspace.GPU => "GRAPHICS PROCESSOR",
        Workspace.Keyboard => "KEYBOARD",
        Workspace.Diagnostics => "DIAGNOSTICS",
        _ => throw new InvalidOperationException($"Unknown workspace: {ActiveWorkspace}")
    };
    public string WorkspaceTitle => ActiveWorkspace switch
    {
        Workspace.Dashboard => "Your machine, at a glance.",
        Workspace.Monitoring => "Live system monitoring",
        Workspace.Performance => "Performance capabilities",
        Workspace.Battery => "Battery status",
        Workspace.GPU => "Graphics processor telemetry",
        Workspace.Keyboard => "Keyboard capabilities",
        Workspace.Diagnostics => "Diagnostics hub",
        _ => throw new InvalidOperationException($"Unknown workspace: {ActiveWorkspace}")
    };
    public string WorkspaceSubtitle => ActiveWorkspace switch
    {
        Workspace.Dashboard => "A lightweight foundation for a laptop-first control center.",
        Workspace.Monitoring => "System and sensor telemetry stays read-only; CLV0001 fan modes require an explicit session unlock.",
        Workspace.Performance => "OS-native controls are reversible; CLV0001 fan control is opt-in and all other OEM writes remain blocked.",
        Workspace.Battery => "Read-only Windows battery telemetry; charge-threshold writes remain blocked.",
        Workspace.GPU => "Driver-reported graphics telemetry. No GPU mode changes are available.",
        Workspace.Keyboard => "Keyboard status is not exposed; lighting writes and OEM DLL loading are disabled.",
        Workspace.Diagnostics => "Provider inventory, local logs, fan-control status, and safe diagnostic utilities.",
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
    public string CpuFanRpmValue { get => _cpuFanRpmValue; private set => SetProperty(ref _cpuFanRpmValue, value); }
    public string CpuFanDutyValue { get => _cpuFanDutyValue; private set => SetProperty(ref _cpuFanDutyValue, value); }
    public double CpuFanDutyPercent { get => _cpuFanDutyPercent; private set => SetProperty(ref _cpuFanDutyPercent, value); }
    public string GpuFanRpmValue { get => _gpuFanRpmValue; private set => SetProperty(ref _gpuFanRpmValue, value); }
    public string GpuFanDutyValue { get => _gpuFanDutyValue; private set => SetProperty(ref _gpuFanDutyValue, value); }
    public double GpuFanDutyPercent { get => _gpuFanDutyPercent; private set => SetProperty(ref _gpuFanDutyPercent, value); }
    public string GpuEcTemperatureValue { get => _gpuEcTemperatureValue; private set => SetProperty(ref _gpuEcTemperatureValue, value); }
    public string GpuHotSpotTemperatureValue { get => _gpuHotSpotTemperatureValue; private set => SetProperty(ref _gpuHotSpotTemperatureValue, value); }
    public string GpuMemoryJunctionTemperatureValue { get => _gpuMemoryJunctionTemperatureValue; private set => SetProperty(ref _gpuMemoryJunctionTemperatureValue, value); }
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
    public string BuildLabel => AppVersionInfo.BuildLabel;
    public string SafetyModeLabel => _capabilities.SafetyModeLabel;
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

            _preferencesService.Save(new UserPreferences { MinimizeToTrayOnClose = value });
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
        Refresh();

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

        _hardwarePollingCts = new CancellationTokenSource();
        _ = PollHardwareSensorsAsync(_hardwarePollingCts.Token);

        _clv0001PollingCts = new CancellationTokenSource();
        _ = PollClv0001TelemetryAsync(_clv0001PollingCts.Token);
        _ = FanControl.InitializeAsync();
    }

    public void Stop()
    {
        _timer.Stop();
        _isRunning = false;
        _gpuPollingCts?.Cancel();
        _hardwarePollingCts?.Cancel();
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
            CpuLoadSparkline.Record(snapshot.CpuUsagePercent, CpuValue);
            MemoryUsage = snapshot.MemoryUsagePercent;
            MemoryValue = $"{snapshot.MemoryUsagePercent:0}%";
            MemoryDetail = $"{snapshot.MemoryUsedGiB:0.0} GB used of {snapshot.MemoryTotalGiB:0.0} GB";
            DriveUsage = snapshot.SystemDriveUsedPercent;
            DriveValue = $"{snapshot.SystemDriveUsedPercent:0}%";
            DriveDetail = $"{snapshot.SystemDriveUsedGiB:0.0} GB used of {snapshot.SystemDriveTotalGiB:0.0} GB · {snapshot.SystemDriveName}";
            UptimeValue = TelemetryFormatter.FormatUptime(snapshot.Uptime);

            if (_hardwareCpuClockMHz is double hardwareClockMHz)
            {
                CpuClockValue = $"{hardwareClockMHz:0} MHz";
                CpuClockDetail = "Hardware-reported CPU core clock sensor";
            }
            else
            {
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
            }

            LastUpdated = $"Updated {snapshot.SampledAt:HH:mm:ss}";
            Status = "Online · telemetry active";
        }
        catch (Exception ex)
        {
            CpuLoadSparkline.Record(null, "N/A");
            Status = "Telemetry error · see diagnostics";
            LastUpdated = ex.GetType().Name + ": " + ex.Message;
        }
    }

    private async Task PollGpuAsync(CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            GpuSnapshot snapshot;

            try
            {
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

            await _dispatcher.InvokeAsync(() => ApplyGpuSnapshot(snapshot));

            try
            {
                await Task.Delay(TimeSpan.FromSeconds(3), cancellationToken);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                return;
            }
        }
    }

    private async Task PollHardwareSensorsAsync(CancellationToken cancellationToken)
    {
        LibreHardwareSensorService? sensorService = null;
        try
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                HardwareSensorSnapshot snapshot;

                try
                {
                    snapshot = await Task.Run(() =>
                    {
                        sensorService ??= new LibreHardwareSensorService();
                        return sensorService.ReadSnapshot();
                    });
                }
                catch (Exception ex)
                {
                    snapshot = HardwareSensorSnapshot.Unavailable(
                        $"Hardware sensor scan failed: {ex.GetType().Name}: {ex.Message}");
                }

                if (cancellationToken.IsCancellationRequested)
                    return;

                await _dispatcher.InvokeAsync(() => ApplyHardwareSensorSnapshot(snapshot));

                await Task.Delay(TimeSpan.FromSeconds(5), cancellationToken);
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // Normal shutdown.
        }
        finally
        {
            sensorService?.Dispose();
        }
    }

    private async Task PollClv0001TelemetryAsync(CancellationToken cancellationToken)
    {
        try
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                var snapshot = await Task.Run(_clv0001Telemetry.ReadSnapshot, cancellationToken);
                if (cancellationToken.IsCancellationRequested)
                    return;

                await _dispatcher.InvokeAsync(() => ApplyClv0001TelemetrySnapshot(snapshot));
                await Task.Delay(TimeSpan.FromSeconds(1), cancellationToken);
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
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
                _isCpuTempAvailable = _fallbackCpuTemperatureC.HasValue;
                _isFanRpmAvailable = _fallbackFanReadingsAvailable;
                UpdateCapabilities();
            });
        }
    }

    private void ApplyHardwareSensorSnapshot(HardwareSensorSnapshot snapshot)
    {
        HardwareSensorStatus = string.IsNullOrWhiteSpace(snapshot.DiagnosticPath)
            ? snapshot.StatusMessage
            : $"{snapshot.StatusMessage} · report saved";
        CpuSensorSubtitle = _isClv0001TelemetryAvailable
            ? "CLV0001 read-only EC · LHM fallback"
            : HardwareSensorStatus;

        _fallbackCpuTemperatureC = snapshot.CpuTemperatureC;
        _fallbackCpuTemperatureSource = snapshot.CpuTemperatureSource;
        ApplyCpuTemperature();

        GpuHotSpotTemperatureValue = TelemetryFormatter.FormatMetric(snapshot.NvidiaHotSpotTempC, "0", "°C");
        GpuMemoryJunctionTemperatureValue = TelemetryFormatter.FormatMetric(snapshot.NvidiaMemoryJunctionTempC, "0", "°C");
        IntelGpuCoreClockValue = TelemetryFormatter.FormatMetric(snapshot.IntelGpu.CoreClockMHz, "0", " MHz");
        IntelGpu3dLoadValue = TelemetryFormatter.FormatMetric(snapshot.IntelGpu.D3d3DLoadPercent, "0", "%");
        IntelGpuDecodeLoadValue = TelemetryFormatter.FormatMetric(snapshot.IntelGpu.D3dVideoDecodeLoadPercent, "0", "%");
        IntelGpuSharedMemoryValue = TelemetryFormatter.FormatMetric(snapshot.IntelGpu.SharedMemoryUsedMB, "0", " MB");

        _hardwareCpuClockMHz = snapshot.CpuClockMHz;
        if (_hardwareCpuClockMHz is double hardwareClock)
        {
            CpuClockValue = $"{hardwareClock:0} MHz";
            CpuClockDetail = "Hardware-reported CPU core clock sensor";
        }

        CpuPowerValue = TelemetryFormatter.FormatCpuPackagePower(snapshot.CpuPackagePowerW);

        _fallbackFanReadingsAvailable = snapshot.Fans.Count > 0;
        _isCpuTempAvailable = _isClv0001TelemetryAvailable || snapshot.CpuTemperatureC.HasValue;
        _isCpuPackagePowerAvailable = TelemetryFormatter.FormatCpuPackagePower(snapshot.CpuPackagePowerW) != TelemetryFormatter.UnavailableText;
        _isFanRpmAvailable = _isClv0001TelemetryAvailable || _fallbackFanReadingsAvailable;
        UpdateCapabilities();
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
            ? "CLV0001 read-only EC · LHM fallback"
            : HardwareSensorStatus;

        ApplyCpuTemperature();
        _isCpuTempAvailable = _isClv0001TelemetryAvailable || _fallbackCpuTemperatureC.HasValue;
        ApplyFanReadings(_clv0001Snapshot);
        _isFanRpmAvailable = _isClv0001TelemetryAvailable || _fallbackFanReadingsAvailable;
        UpdateCapabilities();
    }

    private Clv0001SensorSnapshot? _clv0001Snapshot;
    private bool _fallbackFanReadingsAvailable;

    private void ApplyCpuTemperature()
    {
        var cpuTemperature = _clv0001Snapshot?.CpuTempC ?? _fallbackCpuTemperatureC;
        var source = _clv0001Snapshot?.CpuTempC is not null
            ? "CLV0001 · Read-Only"
            : _fallbackCpuTemperatureSource;
        CpuTemperatureValue = cpuTemperature is double temperature
            ? $"{temperature:0}°C"
            : "N/A";
        CpuTemperatureDetail = cpuTemperature is not null
            ? $"Source: {source}"
            : "Not reported by CLV0001 or LibreHardwareMonitor";
        OnPropertyChanged(nameof(Clv0001LiveSummary));
    }

    private void ApplyFanReadings(Clv0001SensorSnapshot? snapshot)
    {
        CpuFanRpmValue = snapshot is null ? "Unavailable" : $"{snapshot.CpuFanRpm:0} RPM";
        CpuFanDutyPercent = snapshot?.CpuFanDutyPercent ?? 0;
        CpuFanDutyValue = snapshot is null ? "Unavailable" : $"{snapshot.CpuFanDutyPercent}%";
        GpuFanRpmValue = snapshot is null ? "Unavailable" : $"{snapshot.GpuFanRpm:0} RPM";
        GpuFanDutyPercent = snapshot?.GpuFanDutyPercent ?? 0;
        GpuFanDutyValue = snapshot is null ? "Unavailable" : $"{snapshot.GpuFanDutyPercent}%";
        CpuFanRpmSparkline.Record(snapshot?.CpuFanRpm, CpuFanRpmValue);
        GpuFanRpmSparkline.Record(snapshot?.GpuFanRpm, GpuFanRpmValue);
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

    private void ApplyGpuSnapshot(GpuSnapshot snapshot)
    {
        GpuStatus = snapshot.StatusMessage;
        _isNvidiaAvailable = snapshot.IsAvailable;
        UpdateGpuEcTemperature();
        UpdateCapabilities();

        if (!snapshot.IsAvailable)
        {
            GpuName = snapshot.Name;
            GpuUsageValue = "N/A";
            GpuTemperatureValue = "N/A";
            GpuMemoryValue = "N/A";
            GpuPowerValue = "N/A";
            GpuCoreClockValue = "N/A";
            GpuMemoryClockValue = "N/A";
            GpuUsage = 0;
            GpuMemoryUsage = 0;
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

        GpuName = snapshot.Name;
        GpuUsage = snapshot.UtilizationPercent ?? 0;
        GpuUsageValue = TelemetryFormatter.FormatMetric(snapshot.UtilizationPercent, "0", "%");
        GpuTemperatureValue = TelemetryFormatter.FormatMetric(snapshot.TemperatureC, "0", "°C");
        GpuPowerValue = TelemetryFormatter.FormatMetric(snapshot.PowerWatts, "0.0", " W");
        GpuCoreClockValue = TelemetryFormatter.FormatMetric(snapshot.CoreClockMHz, "0", " MHz");
        GpuMemoryClockValue = TelemetryFormatter.FormatMetric(snapshot.MemoryClockMHz, "0", " MHz");
        GpuUsageDetail = snapshot.Name;
        GpuTemperatureDetail = "Driver-reported GPU core temperature";
        GpuUtilizationSparkline.Record(snapshot.UtilizationPercent, GpuUsageValue);
        GpuTemperatureSparkline.Record(snapshot.TemperatureC, GpuTemperatureValue);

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
            isCpuPackagePowerAvailable: _isCpuPackagePowerAvailable,
            isFanRpmAvailable: _isFanRpmAvailable,
            isBatteryTelemetryAvailable: _isBatteryTelemetryAvailable,
            isFanControlAvailable: FanControl.IsAvailable,
            isFanControlUnlocked: FanControl.IsUnlocked);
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
            Clipboard.SetText(DiagnosticSummaryFormatter.Format(summary));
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
            .Append(new DiagnosticProviderState("Battery telemetry", BatteryTelemetry.IsAvailable ? "Available" : "Unavailable"))
            .ToArray();
        var summary = new DiagnosticSummaryData(
            BuildLabel,
            IsProcessElevated(),
            $"{CpuValue} load; {CpuClockValue} clock; {CpuTemperatureValue} temperature; CPU Fan {CpuFanRpmValue} ({CpuFanDutyValue}); {FanControl.DiagnosticStatus}",
            $"{GpuName}; {GpuUsageValue}; {GpuTemperatureValue}; GPU Fan {GpuFanRpmValue} ({GpuFanDutyValue}); Hot Spot {GpuHotSpotTemperatureValue}; Memory Junction {GpuMemoryJunctionTemperatureValue}; Core/Mem clocks {GpuCoreClockValue}/{GpuMemoryClockValue}; VRAM {GpuMemoryValue}; Package Power {GpuPowerValue}; Intel UHD {IntelGpuCoreClockValue}, 3D {IntelGpu3dLoadValue}, Decode {IntelGpuDecodeLoadValue}, Shared VRAM {IntelGpuSharedMemoryValue}; GPU EC Temp {GpuEcTemperatureValue}; Factory curves {FanControl.FactoryTableSummary}",
            $"{BatteryTelemetry.ChargePercent} charge; {BatteryTelemetry.ChargeRate}",
            $"{ReadOnlyStatus.PrimaryDisplayResolution}; {ReadOnlyStatus.PrimaryDisplayRefreshRate}",
            ReadOnlyStatus.ActivePowerPlan,
            $"{OemBridgeValue} — {OemBridgeDetail}",
            providers,
            ActivePreset: FanControl.ActivePresetName,
            TrayState: TrayStateLabel,
            PresetsPath: FanControl.PresetsPath);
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
            Process.Start(new ProcessStartInfo
            {
                FileName = Diagnostics.LogsDirectory,
                UseShellExecute = true
            });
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

    public async Task<bool> AutoRevertFanControlOnShutdownAsync()
    {
        try
        {
            var result = await FanControl.AutoRevertOnShutdownAsync();
            FanControl.RefreshFromService();
            if (!result.Succeeded)
                DiagnosticActionStatus = result.Message;
            return result.Succeeded;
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

    public void Dispose()
    {
        Stop();
        ReadOnlyStatus.Dispose();
        BatteryTelemetry.Dispose();
        FanControl.Dispose();
        OsControls.Dispose();
        _gpuPollingCts?.Dispose();
        _gpuPollingCts = null;
        _hardwarePollingCts?.Dispose();
        _hardwarePollingCts = null;
        _clv0001PollingCts?.Dispose();
        _clv0001PollingCts = null;
        _clv0001Telemetry.Dispose();
        _cpuClock.Dispose();
    }
}
