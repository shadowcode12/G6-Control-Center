using G6ControlCenter.Models;

namespace G6ControlCenter.Tests;

public sealed class HardwareCapabilityModelTests
{
    [Fact]
    public void Create_AlwaysEnforcesReadOnlySafetyBoundary()
    {
        var snapshot = HardwareCapabilitySnapshot.Create(
            isClv0001Published: true,
            isNvidiaAvailable: true,
            isCpuTempAvailable: true,
            isCpuPackagePowerAvailable: true,
            isFanRpmAvailable: true);

        Assert.Equal("0.5.1", snapshot.Version);
        Assert.Equal(AppVersionInfo.Version, snapshot.Version);
        Assert.Equal("SAFE MODE", snapshot.SafetyModeLabel);
        Assert.False(snapshot.HardwareWritesEnabled);
        Assert.All(snapshot.Capabilities, cap => Assert.False(cap.IsWriteEnabled));

        var disabled = snapshot.Capabilities.Where(c => c.Access == CapabilityAccess.Disabled).ToArray();
        Assert.NotEmpty(disabled);
        Assert.All(disabled, cap => Assert.Equal(CapabilityStatus.Blocked, cap.Status));
        Assert.Equal(snapshot.Capabilities.Count, snapshot.ReadOnlyCount + snapshot.DisabledWriteCount);
    }

    [Fact]
    public void Create_ReflectsDiscoveryAndTelemetryAvailability()
    {
        var unavailable = HardwareCapabilitySnapshot.Create();
        Assert.Equal(
            CapabilityStatus.Unavailable,
            unavailable.Capabilities.Single(c => c.Id == "oem.clv0001-discovery").Status);
        Assert.Equal(
            CapabilityStatus.Unavailable,
            unavailable.Capabilities.Single(c => c.Id == "gpu.nvidia-telemetry").Status);
        Assert.Equal(
            CapabilityStatus.Unavailable,
            unavailable.Capabilities.Single(c => c.Id == "cpu.package-power").Status);

        var available = HardwareCapabilitySnapshot.Create(
            isClv0001Published: true,
            isNvidiaAvailable: true,
            isCpuPackagePowerAvailable: true);
        Assert.Equal(
            CapabilityStatus.Available,
            available.Capabilities.Single(c => c.Id == "oem.clv0001-discovery").Status);
        Assert.Equal(
            CapabilityStatus.Available,
            available.Capabilities.Single(c => c.Id == "gpu.nvidia-telemetry").Status);
        Assert.Equal(
            CapabilityStatus.Available,
            available.Capabilities.Single(c => c.Id == "cpu.package-power").Status);
    }

    [Fact]
    public void AppVersionInfo_MatchesExpectedV051Labels()
    {
        Assert.Equal("0.5.1", AppVersionInfo.Version);
        Assert.Equal("v0.5.1", AppVersionInfo.DisplayVersion);
        Assert.Equal("v0.5.1 · Read-only telemetry & UX polish", AppVersionInfo.BuildLabel);
    }

    [Fact]
    public void Create_ReportsBatteryAndKeyboardStatusWithoutEnablingWrites()
    {
        var snapshot = HardwareCapabilitySnapshot.Create();

        Assert.Equal(
            CapabilityStatus.Unavailable,
            snapshot.Capabilities.Single(capability => capability.Id == "battery.telemetry").Status);
        Assert.Equal(
            CapabilityStatus.Blocked,
            snapshot.Capabilities.Single(capability => capability.Id == "control.battery-threshold").Status);
        Assert.Equal(
            CapabilityStatus.Unavailable,
            snapshot.Capabilities.Single(capability => capability.Id == "keyboard.telemetry").Status);
        Assert.Equal(
            CapabilityStatus.Blocked,
            snapshot.Capabilities.Single(capability => capability.Id == "control.keyboard-lighting").Status);
        Assert.False(snapshot.HardwareWritesEnabled);

        var batteryAvailable = HardwareCapabilitySnapshot.Create(isBatteryTelemetryAvailable: true);
        Assert.Equal(
            CapabilityStatus.Available,
            batteryAvailable.Capabilities.Single(capability => capability.Id == "battery.telemetry").Status);
    }
}
