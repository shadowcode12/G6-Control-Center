using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Windows;
using System.Windows.Input;
using System.Windows.Threading;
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
    private readonly WorkspaceNavigationState _workspaceNavigation = new();
    private readonly RelayCommand _navigateWorkspaceCommand;
    private readonly RelayCommand _copyDiagnosticSummaryCommand;
    private readonly RelayCommand _openLogsFolderCommand;
    public ReadOnlyStatusViewModel ReadOnlyStatus { get; } = new();
    public BatteryTelemetryViewModel BatteryTelemetry { get; } = new();
    public DiagnosticsWorkspaceViewModel Diagnostics { get; } = new();
    public OsControlViewModel OsControls { get; } = new();
    public SparklineSeriesViewModel CpuLoadSparkline { get; } = new();
    public SparklineSeriesViewModel GpuUtilizationSparkline { get; } = new();
    public SparklineSeriesViewModel GpuTemperatureSparkline { get; } = new();
    public SparklineSeriesViewModel BatteryPowerRateSparkline { get; } = new();
    private readonly Dispatcher _dispatcher = Dispatcher.CurrentDispatcher;
    private readonly DispatcherTimer _timer;
    private CancellationTokenSource? _gpuPollingCts;
    private CancellationTokenSource? _hardwarePollingCts;
    private bool _isRunning;
    private string _status = "Ready · read-only monitoring";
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
    private double _gpuUsage;
    private double _gpuMemoryUsage;

    private string _cpuTemperatureValue = "Detecting…";
    private string _cpuTemperatureDetail = "Hardware sensor scan";
    private string _cpuClockValue = "Sampling…";
    private string _cpuClockDetail = "Windows Processor Performance counter";
    private string _cpuPowerValue = "—";
    private string _fanSpeedValue = "Detecting…";
    private string _fanSpeedDetail = "Fan RPM is shown only when the controller exposes it.";
    private string _hardwareSensorStatus = "Starting hardware sensor discovery…";
    private string _oemBridgeValue = "Checking…";
    private string _oemBridgeDetail = "CLV0001 Insyde device interface";
    private bool _isClv0001Published;
    private bool _isNvidiaAvailable;
    private bool _isCpuTempAvailable;
    private bool _isCpuPackagePowerAvailable;
    private bool _isFanRpmAvailable;
    private bool _isBatteryTelemetryAvailable;
    private HardwareCapabilitySnapshot _capabilities = HardwareCapabilitySnapshot.Create();
    private string _capabilitySummary = HardwareCapabilitySnapshot.Create().Summary;

    public MainViewModel()
    {
        _workspaceNavigation.PropertyChanged += (_, _) =>
        {
            OnPropertyChanged(nameof(ActiveWorkspace));
            OnPropertyChanged(nameof(WorkspaceEyebrow));
            OnPropertyChanged(nameof(WorkspaceTitle));
            OnPropertyChanged(nameof(WorkspaceSubtitle));
            if (ActiveWorkspace == Workspace.Diagnostics)
                Diagnostics.Refresh();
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
        Workspace.Monitoring => "Read-only system and sensor readings; unavailable sources stay clearly marked.",
        Workspace.Performance => "Documented OS-native controls are reversible; OEM hardware writes remain blocked in Safe Mode.",
        Workspace.Battery => "Read-only Windows battery telemetry; charge-threshold writes remain blocked.",
        Workspace.GPU => "Driver-reported graphics telemetry. No GPU mode changes are available.",
        Workspace.Keyboard => "Keyboard status is not exposed; lighting writes and OEM DLL loading are disabled.",
        Workspace.Diagnostics => "Read-only provider inventory, local logs, and safe diagnostic utilities.",
        _ => throw new InvalidOperationException($"Unknown workspace: {ActiveWorkspace}")
    };
    public IReadOnlyList<HardwareCapability> PerformanceCapabilities => Capabilities.Capabilities
        .Where(capability => capability.Id is
            "system.metrics" or "cpu.effective-clock" or "gpu.nvidia-telemetry" or
            "cpu.temperature" or "cpu.package-power" or "cooling.fan-rpm" or
            "control.display-refresh-rate" or "control.windows-power-plan" or
            "control.fan-curves" or "control.thermal-profile" or
            "control.cpu-power-limits" or "control.gpu-mode")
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
    public double GpuUsage { get => _gpuUsage; private set => SetProperty(ref _gpuUsage, value); }
    public double GpuMemoryUsage { get => _gpuMemoryUsage; private set => SetProperty(ref _gpuMemoryUsage, value); }

    public string CpuTemperatureValue { get => _cpuTemperatureValue; private set => SetProperty(ref _cpuTemperatureValue, value); }
    public string CpuTemperatureDetail { get => _cpuTemperatureDetail; private set => SetProperty(ref _cpuTemperatureDetail, value); }
    public string CpuClockValue { get => _cpuClockValue; private set => SetProperty(ref _cpuClockValue, value); }
    public string CpuClockDetail { get => _cpuClockDetail; private set => SetProperty(ref _cpuClockDetail, value); }
    public string CpuPowerValue { get => _cpuPowerValue; private set => SetProperty(ref _cpuPowerValue, value); }
    public string FanSpeedValue { get => _fanSpeedValue; private set => SetProperty(ref _fanSpeedValue, value); }
    public string FanSpeedDetail { get => _fanSpeedDetail; private set => SetProperty(ref _fanSpeedDetail, value); }
    public string HardwareSensorStatus { get => _hardwareSensorStatus; private set => SetProperty(ref _hardwareSensorStatus, value); }
    public string BuildLabel => AppVersionInfo.BuildLabel;
    public string SafetyModeLabel => _capabilities.SafetyModeLabel;
    public string CapabilitySummary { get => _capabilitySummary; private set => SetProperty(ref _capabilitySummary, value); }
    public HardwareCapabilitySnapshot Capabilities { get => _capabilities; private set => SetProperty(ref _capabilities, value); }
    public string OemBridgeValue { get => _oemBridgeValue; private set => SetProperty(ref _oemBridgeValue, value); }
    public string OemBridgeDetail { get => _oemBridgeDetail; private set => SetProperty(ref _oemBridgeDetail, value); }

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
    }

    public void Stop()
    {
        _timer.Stop();
        _isRunning = false;
        _gpuPollingCts?.Cancel();
        _hardwarePollingCts?.Cancel();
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
            Status = "Online · read-only monitoring";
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

    private void ApplyHardwareSensorSnapshot(HardwareSensorSnapshot snapshot)
    {
        HardwareSensorStatus = string.IsNullOrWhiteSpace(snapshot.DiagnosticPath)
            ? snapshot.StatusMessage
            : $"{snapshot.StatusMessage} · report saved";

        CpuTemperatureValue = snapshot.CpuTemperatureC is double temperature
            ? $"{temperature:0}°C"
            : "N/A";
        CpuTemperatureDetail = snapshot.CpuTemperatureC is not null
            ? $"Source: {snapshot.CpuTemperatureSource}"
            : "Not reported by the current sensor interface";

        _hardwareCpuClockMHz = snapshot.CpuClockMHz;
        if (_hardwareCpuClockMHz is double hardwareClock)
        {
            CpuClockValue = $"{hardwareClock:0} MHz";
            CpuClockDetail = "Hardware-reported CPU core clock sensor";
        }

        CpuPowerValue = TelemetryFormatter.FormatCpuPackagePower(snapshot.CpuPackagePowerW);

        _isCpuTempAvailable = snapshot.CpuTemperatureC.HasValue;
        _isCpuPackagePowerAvailable = TelemetryFormatter.FormatCpuPackagePower(snapshot.CpuPackagePowerW) != TelemetryFormatter.UnavailableText;
        _isFanRpmAvailable = snapshot.Fans.Count > 0;
        UpdateCapabilities();

        if (snapshot.Fans.Count == 0)
        {
            FanSpeedValue = "Not exposed";
            FanSpeedDetail = string.IsNullOrWhiteSpace(snapshot.DiagnosticPath)
                ? "No fan RPM sensors reported by the current controller interface."
                : "No fan RPM sensors reported. See hardware-sensors.log for detected devices and sensors.";
        }
        else
        {
            FanSpeedValue = string.Join(
                Environment.NewLine,
                snapshot.Fans.Take(3).Select(fan => $"{fan.SensorName}: {fan.Rpm:0} RPM"));

            FanSpeedDetail = string.Join(
                " · ",
                snapshot.Fans.Take(3).Select(fan => fan.HardwareName).Distinct());
        }
    }

    private void ApplyGpuSnapshot(GpuSnapshot snapshot)
    {
        GpuStatus = snapshot.StatusMessage;
        _isNvidiaAvailable = snapshot.IsAvailable;
        UpdateCapabilities();

        if (!snapshot.IsAvailable)
        {
            GpuName = snapshot.Name;
            GpuUsageValue = "N/A";
            GpuTemperatureValue = "N/A";
            GpuMemoryValue = "N/A";
            GpuPowerValue = "N/A";
            GpuUsage = 0;
            GpuMemoryUsage = 0;
            GpuUsageDetail = "NVIDIA driver telemetry is unavailable";
            GpuTemperatureDetail = "No temperature reading received";
            GpuMemoryDetail = "No dedicated VRAM reading received";
            GpuPowerDetail = "No power reading received";
            GpuUtilizationSparkline.Record(null, "N/A");
            GpuTemperatureSparkline.Record(null, "N/A");
            return;
        }

        GpuName = snapshot.Name;
        GpuUsage = snapshot.UtilizationPercent ?? 0;
        GpuUsageValue = TelemetryFormatter.FormatMetric(snapshot.UtilizationPercent, "0", "%");
        GpuTemperatureValue = TelemetryFormatter.FormatMetric(snapshot.TemperatureC, "0", "°C");
        GpuPowerValue = TelemetryFormatter.FormatMetric(snapshot.PowerWatts, "0.0", " W");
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
    }

    private void UpdateCapabilities()
    {
        Capabilities = HardwareCapabilitySnapshot.Create(
            isClv0001Published: _isClv0001Published,
            isNvidiaAvailable: _isNvidiaAvailable,
            isCpuTempAvailable: _isCpuTempAvailable,
            isCpuPackagePowerAvailable: _isCpuPackagePowerAvailable,
            isFanRpmAvailable: _isFanRpmAvailable,
            isBatteryTelemetryAvailable: _isBatteryTelemetryAvailable);
        CapabilitySummary = Capabilities.Summary;
        OnPropertyChanged(nameof(PerformanceCapabilities));
        OnPropertyChanged(nameof(OemHardwareControls));
        OnPropertyChanged(nameof(BatteryCapabilities));
        OnPropertyChanged(nameof(KeyboardCapabilities));
    }

    private void CopyDiagnosticSummary()
    {
        var providers = ReadOnlyStatus.Providers
            .Select(provider => new DiagnosticProviderState(provider.Name, provider.Availability.ToString()))
            .Append(new DiagnosticProviderState("NVIDIA telemetry", _isNvidiaAvailable ? "Available" : "Unavailable"))
            .Append(new DiagnosticProviderState("Hardware sensors", _hardwareSensorStatus))
            .Append(new DiagnosticProviderState("Battery telemetry", BatteryTelemetry.IsAvailable ? "Available" : "Unavailable"))
            .ToArray();
        var summary = new DiagnosticSummaryData(
            BuildLabel,
            IsProcessElevated(),
            $"{CpuValue} load; {CpuClockValue} clock; {CpuTemperatureValue} temperature",
            $"{GpuName}; {GpuUsageValue}; {GpuTemperatureValue}",
            $"{BatteryTelemetry.ChargePercent} charge; {BatteryTelemetry.ChargeRate}",
            $"{ReadOnlyStatus.PrimaryDisplayResolution}; {ReadOnlyStatus.PrimaryDisplayRefreshRate}",
            ReadOnlyStatus.ActivePowerPlan,
            $"{OemBridgeValue} — {OemBridgeDetail}",
            providers);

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

    public void Dispose()
    {
        Stop();
        ReadOnlyStatus.Dispose();
        BatteryTelemetry.Dispose();
        OsControls.Dispose();
        _gpuPollingCts?.Dispose();
        _gpuPollingCts = null;
        _hardwarePollingCts?.Dispose();
        _hardwarePollingCts = null;
        _cpuClock.Dispose();
    }
}
