namespace G6ControlCenter.Models;

/// <summary>
/// Single source of truth for the application version and milestone label.
/// </summary>
public static class AppVersionInfo
{
    public const string Version = "0.5.1";
    public const string Milestone = "Read-only telemetry & UX polish";
    public const string DisplayVersion = $"v{Version}";
    public const string BuildLabel = $"v{Version} · {Milestone}";
}

public enum CapabilityAccess
{
    ReadOnly,
    DiscoveryOnly,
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
/// Describes a single telemetry, discovery, or hardware-control capability.
/// Write-capable features remain disabled in this build.
/// </summary>
public sealed record HardwareCapability(
    string Id,
    string Name,
    CapabilityAccess Access,
    CapabilityStatus Status,
    string Source,
    string Detail)
{
    public bool IsWriteEnabled => false;
}

/// <summary>
/// Read-only capability inventory reflecting the current safety boundary.
/// Hardware writes are unconditionally disabled until exact G6 KF protocols are validated.
/// </summary>
public sealed record HardwareCapabilitySnapshot(
    IReadOnlyList<HardwareCapability> Capabilities,
    string Version,
    string SafetyModeLabel)
{
    public bool HardwareWritesEnabled => false;

    public int ReadOnlyCount => Capabilities.Count(c =>
        c.Access is CapabilityAccess.ReadOnly or CapabilityAccess.DiscoveryOnly);

    public int DisabledWriteCount => Capabilities.Count(c =>
        c.Access == CapabilityAccess.Disabled);

    public string Summary =>
        $"{ReadOnlyCount} read-only/discovery · {DisabledWriteCount} controls disabled";

    public static HardwareCapabilitySnapshot Create(
        bool isClv0001Published = false,
        bool isNvidiaAvailable = false,
        bool isCpuTempAvailable = false,
        bool isCpuPackagePowerAvailable = false,
        bool isFanRpmAvailable = false,
        bool isBatteryTelemetryAvailable = false)
    {
        var capabilities = new HardwareCapability[]
        {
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
                Status: isCpuTempAvailable ? CapabilityStatus.Available : CapabilityStatus.Unavailable,
                Source: "LibreHardwareMonitorLib 0.9.6",
                Detail: isCpuTempAvailable
                    ? "CPU temperature exposed by current sensor provider."
                    : "Not exposed by the current sensor provider."),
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
                Status: isFanRpmAvailable ? CapabilityStatus.Available : CapabilityStatus.Unavailable,
                Source: "LibreHardwareMonitorLib 0.9.6",
                Detail: isFanRpmAvailable
                    ? "Controller-exposed fan tachometer readings."
                    : "Not exposed by the current controller interface."),
            new(
                Id: "oem.clv0001-discovery",
                Name: "CLV0001 Insyde bridge discovery",
                Access: CapabilityAccess.DiscoveryOnly,
                Status: isClv0001Published ? CapabilityStatus.Available : CapabilityStatus.Unavailable,
                Source: "Windows Configuration Manager (cfgmgr32.dll)",
                Detail: isClv0001Published
                    ? "Published device-interface path detected; no CreateFile or IOCTL calls are made."
                    : "Device-interface path not currently detected."),
            new(
                Id: "control.fan-curves",
                Name: "Fan control",
                Access: CapabilityAccess.Disabled,
                Status: CapabilityStatus.Blocked,
                Source: "Unvalidated OEM protocol",
                Detail: "Disabled until exact G6 KF command IDs, safe bounds, and rollback are verified."),
            new(
                Id: "control.cpu-power-limits",
                Name: "CPU power limits",
                Access: CapabilityAccess.Disabled,
                Status: CapabilityStatus.Blocked,
                Source: "Unvalidated OEM protocol",
                Detail: "Disabled; no MSR, EC, or firmware power-limit writes are performed."),
            new(
                Id: "control.gpu-mode",
                Name: "GPU mode switching",
                Access: CapabilityAccess.Disabled,
                Status: CapabilityStatus.Blocked,
                Source: "Unvalidated OEM protocol",
                Detail: "Disabled; no MUX or driver mode writes are performed."),
            new(
                Id: "control.battery-threshold",
                Name: "Battery charge threshold",
                Access: CapabilityAccess.Disabled,
                Status: CapabilityStatus.Blocked,
                Source: "Unvalidated OEM protocol",
                Detail: "Disabled; FlexiCharger firmware protocol is not yet verified."),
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
                Name: "Keyboard lighting",
                Access: CapabilityAccess.Disabled,
                Status: CapabilityStatus.Blocked,
                Source: "Unverified OEM protocol",
                Detail: "No keyboard lighting changes are available; OEM DLL loading and hardware writes remain disabled."),
            new(
                Id: "control.oem-io",
                Name: "CLV0001 IOCTL / WMI / EC / ACPI writes",
                Access: CapabilityAccess.Disabled,
                Status: CapabilityStatus.Blocked,
                Source: "Safety boundary",
                Detail: "Blocked: no CreateFile/IOCTL calls, no OEM DLL invocation, no WMI/EC/ACPI writes.")
        };

        return new HardwareCapabilitySnapshot(
            Capabilities: capabilities,
            Version: AppVersionInfo.Version,
            SafetyModeLabel: "SAFE MODE");
    }
}
