namespace G6ControlCenter.Models;

/// <summary>
/// Single source of truth for the application version and milestone label.
/// </summary>
public static class AppVersionInfo
{
    public const string Version = "3.0.0";
    public const string Milestone = "G6 Control Center";
    public const string DisplayVersion = $"v{Version}";
    public const string BuildLabel = $"v{Version} · {Milestone}";
}

public enum CapabilityAccess
{
    ReadOnly,
    DiscoveryOnly,
    OsNativeReversible,
    OptInHardwareControl,
    Disabled
}

public enum CapabilityStatus
{
    Available,
    Conditional,
    Unavailable,
    Blocked
}

/// <summary>
/// Describes telemetry, discovery, reversible OS-native controls, and isolated opt-in fan control.
/// </summary>
public sealed record HardwareCapability(
    string Id,
    string Name,
    CapabilityAccess Access,
    CapabilityStatus Status,
    string Source,
    string Detail,
    bool IsArmed = false)
{
    public bool IsWriteEnabled =>
        (Access == CapabilityAccess.OsNativeReversible && Status == CapabilityStatus.Available) ||
        (Access == CapabilityAccess.OptInHardwareControl && Status == CapabilityStatus.Available && IsArmed);
    public string StatusLabel => Id is "control.fan-curves" or "control.battery-threshold" or "control.thermal-profile" or "control.cpu-power-limits" or "control.keyboard-lighting"
        ? Status switch
        {
            CapabilityStatus.Available when IsArmed => "Opt-In · Armed",
            CapabilityStatus.Available => "Opt-In · Locked",
            _ => "Unavailable"
        }
        : Status.ToString();
    public string AccessLabel => Access switch
    {
        CapabilityAccess.OsNativeReversible => "OS-native · reversible",
        CapabilityAccess.OptInHardwareControl => "Opt-In · CLV0001",
        CapabilityAccess.Disabled => "Blocked · Safe Mode (hardware writes disabled)",
        _ => Access.ToString()
    };
}

/// <summary>
/// Capability inventory separates reversible OS settings and opt-in fan control from other OEM writes.
/// </summary>
public sealed record HardwareCapabilitySnapshot(
    IReadOnlyList<HardwareCapability> Capabilities,
    string Version,
    string SafetyModeLabel)
{
    public bool HardwareWritesEnabled => false;
    public bool FanControlWritesArmed => Capabilities.Any(capability =>
        capability.Id == "control.fan-curves" && capability.IsWriteEnabled);

    public int ReadOnlyCount => Capabilities.Count(c =>
        c.Access is CapabilityAccess.ReadOnly or CapabilityAccess.DiscoveryOnly);

    public int ReversibleControlCount => Capabilities.Count(c =>
        c.Access == CapabilityAccess.OsNativeReversible);

    public int DisabledWriteCount => Capabilities.Count(c =>
        c.Access == CapabilityAccess.Disabled);
    public int OptInControlCount => Capabilities.Count(c =>
        c.Access == CapabilityAccess.OptInHardwareControl);

    public string Summary =>
        $"{ReadOnlyCount} read-only/discovery · {ReversibleControlCount} OS-native reversible · " +
        $"{OptInControlCount} opt-in fan control · {DisabledWriteCount} other hardware controls disabled";

    public static HardwareCapabilitySnapshot Create(
        bool isClv0001Published = false,
        bool isClv0001TelemetryAvailable = false,
        bool isNvidiaAvailable = false,
        bool isCpuTempAvailable = false,
        bool isCpuPackagePowerAvailable = false,
        bool isFanRpmAvailable = false,
        bool isBatteryTelemetryAvailable = false,
        bool isFanControlAvailable = false,
        bool isFanControlUnlocked = false,
        bool isCpuPowerUnlocked = false,
        bool isBatteryControlUnlocked = false,
        bool isKeyboardControlUnlocked = false)
    {
        var capabilities = new HardwareCapability[]
        {
            new(
                Id: "control.display-refresh-rate",
                Name: "Display refresh rate",
                Access: CapabilityAccess.OsNativeReversible,
                Status: CapabilityStatus.Available,
                Source: "Documented user32.dll display settings APIs",
                Detail: "OS-native · reversible; supported modes are tested before applying and unconfirmed changes revert after 15 seconds."),
            new(
                Id: "control.windows-power-plan",
                Name: "Windows power plan",
                Access: CapabilityAccess.OsNativeReversible,
                Status: CapabilityStatus.Available,
                Source: "Documented powrprof.dll power scheme APIs",
                Detail: "OS-native · reversible; active scheme changes are verified and the previous plan can be restored."),
            new(
                Id: "system.metrics",
                Name: "System metrics",
                Access: CapabilityAccess.ReadOnly,
                Status: CapabilityStatus.Available,
                Source: "Windows APIs (GetSystemTimes, GlobalMemoryStatusEx, DriveInfo)",
                Detail: "CPU load, memory, system drive usage, and uptime."),
            new(
                Id: "cpu.effective-clock",
                Name: "CPU frequency estimate",
                Access: CapabilityAccess.ReadOnly,
                Status: CapabilityStatus.Conditional,
                Source: "PDH % Processor Performance + CPUID leaf 0x16",
                Detail: "Derived effective clock estimate; not a direct per-core hardware sensor."),
            new(
                Id: "gpu.nvidia-telemetry",
                Name: "NVIDIA GPU telemetry",
                Access: CapabilityAccess.ReadOnly,
                Status: isNvidiaAvailable ? CapabilityStatus.Available : CapabilityStatus.Unavailable,
                Source: "nvidia-smi",
                Detail: isNvidiaAvailable
                    ? "Driver-reported GPU utilization, temperature, power, VRAM, and clocks."
                    : "Waiting for nvidia-smi or NVIDIA driver telemetry."),
            new(
                Id: "cpu.temperature",
                Name: "CPU temperature",
                Access: CapabilityAccess.ReadOnly,
                Status: isClv0001TelemetryAvailable || isCpuTempAvailable
                    ? CapabilityStatus.Available
                    : CapabilityStatus.Unavailable,
                Source: isClv0001TelemetryAvailable
                    ? "CLV0001 read-only EC telemetry"
                    : "LibreHardwareMonitorLib 0.9.6 fallback",
                Detail: isCpuTempAvailable
                    ? "CLV0001 EC temperature has priority; LibreHardwareMonitor CPU Package is the fallback."
                    : "Not exposed by CLV0001 or LibreHardwareMonitor; WMI TZ0__0 is excluded."),
            new(
                Id: "cpu.package-power",
                Name: "CPU package power",
                Access: CapabilityAccess.ReadOnly,
                Status: isCpuPackagePowerAvailable ? CapabilityStatus.Available : CapabilityStatus.Unavailable,
                Source: "LibreHardwareMonitorLib 0.9.6",
                Detail: isCpuPackagePowerAvailable
                    ? "Filtered package power (> 0.1 W and < 300 W)."
                    : "Zero, non-positive, invalid, or unexposed readings are shown as N/A."),
            new(
                Id: "cooling.fan-rpm",
                Name: "Fan RPM sensors",
                Access: CapabilityAccess.ReadOnly,
                Status: isClv0001TelemetryAvailable || isFanRpmAvailable
                    ? CapabilityStatus.Available
                    : CapabilityStatus.Unavailable,
                Source: isClv0001TelemetryAvailable
                    ? "CLV0001 read-only CPU/GPU fan tach"
                    : "LibreHardwareMonitorLib 0.9.6 fallback",
                Detail: isFanRpmAvailable
                    ? "Read-only CPU/GPU tachometer and duty readings, with controller-exposed fan sensors as fallback."
                    : "Not exposed by CLV0001 or the current controller interface."),
            new(
                Id: "oem.clv0001-discovery",
                Name: "CLV0001 Insyde bridge discovery",
                Access: CapabilityAccess.DiscoveryOnly,
                Status: isClv0001Published ? CapabilityStatus.Available : CapabilityStatus.Unavailable,
                Source: "Windows Configuration Manager (cfgmgr32.dll)",
                Detail: isClv0001Published
                    ? "read-only telemetry + opt-in fan control."
                    : "Device-interface path not currently detected."),
            new(
                Id: "oem.clv0001-readonly-telemetry",
                Name: "CLV0001 read-only telemetry",
                Access: CapabilityAccess.ReadOnly,
                Status: isClv0001TelemetryAvailable ? CapabilityStatus.Available : CapabilityStatus.Unavailable,
                Source: "Whitelisted IOCTL 0x00322400 · _DSM function 12",
                Detail: isClv0001TelemetryAvailable
                    ? "Live CPU temperature and CPU/GPU fan tachometer and duty readings."
                    : "Unavailable until the verified read-only CLV0001 interface responds."),
            new(
                Id: "control.fan-curves",
                Name: "Fan Curve",
                Access: CapabilityAccess.OptInHardwareControl,
                Status: isFanControlAvailable ? CapabilityStatus.Available : CapabilityStatus.Unavailable,
                Source: "CLV0001 allowlisted volatile fan commands",
                Detail: !isFanControlAvailable
                    ? "Unavailable; the CLV0001 write-capable handle is not available."
                    : isFanControlUnlocked
                        ? "Available (Opt-In · CLV0001); session unlocked. Changes are audited and auto-revert is enabled by default."
                        : "Available (Opt-In · CLV0001); locked by default. Only mode, increment, and validated fan-curve commands are allowed.",
                IsArmed: isFanControlUnlocked),
            new(
                Id: "control.thermal-profile",
                Name: "Thermal / OEM Power Mode",
                Access: CapabilityAccess.OptInHardwareControl,
                Status: isFanControlAvailable ? CapabilityStatus.Available : CapabilityStatus.Unavailable,
                Source: "CLV0001 cmd=4 · sub 0x36 / 0x37",
                Detail: !isFanControlAvailable
                    ? "Unavailable; CLV0001 write-capable handle is not available."
                    : isCpuPowerUnlocked
                        ? "Opt-In · Armed; OEM power mode writes are audited."
                        : "Opt-In · Locked; unlock CPU Power to switch OEM power modes.",
                IsArmed: isCpuPowerUnlocked),
            new(
                Id: "control.cpu-power-limits",
                Name: "CPU power limits",
                Access: CapabilityAccess.OptInHardwareControl,
                Status: isFanControlAvailable ? CapabilityStatus.Available : CapabilityStatus.Unavailable,
                Source: "CLV0001 cmd=4 · sub 0x44",
                Detail: !isFanControlAvailable
                    ? "Unavailable; CLV0001 write-capable handle is not available."
                    : isCpuPowerUnlocked
                        ? "Opt-In · Armed; PL1/PL2/PL4 wattage limits are bounded (i7-13620H envelope) and audited."
                        : "Opt-In · Locked; unlock CPU Power to tune PL1/PL2/PL4 wattage limits.",
                IsArmed: isCpuPowerUnlocked),
            new(
                Id: "control.gpu-mode",
                Name: "GPU Mode",
                Access: CapabilityAccess.Disabled,
                Status: CapabilityStatus.Blocked,
                Source: "Unvalidated OEM protocol",
                Detail: "Blocked · Safe Mode (hardware writes disabled); no MUX or driver mode writes are performed."),
            new(
                Id: "control.battery-threshold",
                Name: "Battery Charge Limit",
                Access: CapabilityAccess.OptInHardwareControl,
                Status: isFanControlAvailable ? CapabilityStatus.Available : CapabilityStatus.Unavailable,
                Source: "CLV0001 cmd=4 · sub 0x15 / 0x16 / 0x1F",
                Detail: !isFanControlAvailable
                    ? "Unavailable; CLV0001 write-capable handle is not available."
                    : isBatteryControlUnlocked
                        ? "Opt-In · Armed; FlexiCharger thresholds (40–100%, min 5% gap) are audited and persist across exit."
                        : "Opt-In · Locked; unlock Battery Control to adjust charge limits.",
                IsArmed: isBatteryControlUnlocked),
            new(
                Id: "battery.telemetry",
                Name: "Battery telemetry",
                Access: CapabilityAccess.ReadOnly,
                Status: isBatteryTelemetryAvailable ? CapabilityStatus.Available : CapabilityStatus.Unavailable,
                Source: "GetSystemPowerStatus + CallNtPowerInformation",
                Detail: isBatteryTelemetryAvailable
                    ? "Read-only battery state and capacity telemetry."
                    : "Battery is not present or Windows did not expose a battery reading."),
            new(
                Id: "keyboard.telemetry",
                Name: "Keyboard status",
                Access: CapabilityAccess.ReadOnly,
                Status: CapabilityStatus.Unavailable,
                Source: "No verified keyboard provider",
                Detail: "Keyboard lighting and device status are not currently exposed."),
            new(
                Id: "control.keyboard-lighting",
                Name: "Keyboard RGB",
                Access: CapabilityAccess.OptInHardwareControl,
                Status: isFanControlAvailable ? CapabilityStatus.Available : CapabilityStatus.Unavailable,
                Source: "CLV0001 cmd=0x67 / cmd=0x79",
                Detail: !isFanControlAvailable
                    ? "Unavailable; CLV0001 write-capable handle is not available."
                    : isKeyboardControlUnlocked
                        ? "Opt-In · Armed; brightness, RGB color, effects, sleep timer, and boot effect writes are audited."
                        : "Opt-In · Locked; unlock Keyboard Control to adjust keyboard lighting.",
                IsArmed: isKeyboardControlUnlocked),
            new(
                Id: "control.oem-io",
                Name: "Keyboard & Non-Fan CLV0001 / EC Writes",
                Access: CapabilityAccess.Disabled,
                Status: CapabilityStatus.Blocked,
                Source: "Safety boundary",
                Detail: "Blocked — Safe Mode. Keyboard RGB, hotkeys, and all non-fan OEM writes remain blocked.")
        };

        return new HardwareCapabilitySnapshot(
            Capabilities: capabilities,
            Version: AppVersionInfo.Version,
            SafetyModeLabel: isFanControlUnlocked ? "FAN CONTROL ARMED" : "SAFE MODE · Fan Writes Locked");
    }
}
