using G6ControlCenter.Models;
using G6ControlCenter.Core.Config;

namespace G6ControlCenter.Tests;

public sealed class HardwareCapabilityModelTests
{
    [Fact]
    public void Create_AlwaysBlocksHardwareWritesAndSeparatesOsControls()
    {
        var snapshot = HardwareCapabilitySnapshot.Create(
            isClv0001Published: true,
            isNvidiaAvailable: true,
            isCpuTempAvailable: true,
            isCpuPackagePowerAvailable: true,
            isFanRpmAvailable: true);

        Assert.Equal("0.7.0", snapshot.Version);
        Assert.Equal(AppVersionInfo.Version, snapshot.Version);
        Assert.Equal("SAFE MODE", snapshot.SafetyModeLabel);
        Assert.False(snapshot.HardwareWritesEnabled);
        Assert.All(snapshot.Capabilities.Where(capability =>
            capability.Access != CapabilityAccess.OsNativeReversible), capability => Assert.False(capability.IsWriteEnabled));
        Assert.All(snapshot.Capabilities.Where(capability =>
            capability.Access == CapabilityAccess.OsNativeReversible), capability => Assert.True(capability.IsWriteEnabled));

        var disabled = snapshot.Capabilities.Where(c => c.Access == CapabilityAccess.Disabled).ToArray();
        Assert.NotEmpty(disabled);
        Assert.All(disabled, cap => Assert.Equal(CapabilityStatus.Blocked, cap.Status));
        Assert.Equal(snapshot.Capabilities.Count,
            snapshot.ReadOnlyCount + snapshot.ReversibleControlCount + snapshot.DisabledWriteCount);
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
    public void AppVersionInfo_MatchesExpectedV070Labels()
    {
        Assert.Equal("0.7.0", AppVersionInfo.Version);
        Assert.Equal("v0.7.0", AppVersionInfo.DisplayVersion);
        Assert.Equal("v0.7.0 · OS-Native Controls & Audit Log", AppVersionInfo.BuildLabel);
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

    [Fact]
    public void Create_DistinguishesReversibleOsControlsFromBlockedOemHardwareWrites()
    {
        var snapshot = HardwareCapabilitySnapshot.Create();
        var display = snapshot.Capabilities.Single(capability => capability.Id == "control.display-refresh-rate");
        var powerPlan = snapshot.Capabilities.Single(capability => capability.Id == "control.windows-power-plan");

        Assert.Equal(CapabilityAccess.OsNativeReversible, display.Access);
        Assert.Equal(CapabilityStatus.Available, display.Status);
        Assert.Equal("OS-native · reversible", display.AccessLabel);
        Assert.Equal(CapabilityAccess.OsNativeReversible, powerPlan.Access);
        Assert.Equal(CapabilityStatus.Available, powerPlan.Status);
        Assert.True(display.IsWriteEnabled);
        Assert.True(powerPlan.IsWriteEnabled);
        Assert.All(snapshot.Capabilities.Where(capability =>
                capability.Id is "control.fan-curves" or "control.thermal-profile" or
                    "control.battery-threshold" or "control.gpu-mode" or "control.keyboard-lighting"),
            capability =>
            {
                Assert.Equal(CapabilityAccess.Disabled, capability.Access);
                Assert.Equal(CapabilityStatus.Blocked, capability.Status);
                Assert.Equal("Blocked · Safe Mode (hardware writes disabled)", capability.AccessLabel);
            });
        Assert.Equal("Fan Curve", snapshot.Capabilities.Single(capability => capability.Id == "control.fan-curves").Name);
        Assert.Equal("Thermal Profile", snapshot.Capabilities.Single(capability => capability.Id == "control.thermal-profile").Name);
        Assert.Equal("Battery Charge Limit", snapshot.Capabilities.Single(capability => capability.Id == "control.battery-threshold").Name);
        Assert.Equal("GPU Mode", snapshot.Capabilities.Single(capability => capability.Id == "control.gpu-mode").Name);
        Assert.Equal("Keyboard RGB", snapshot.Capabilities.Single(capability => capability.Id == "control.keyboard-lighting").Name);
        Assert.False(snapshot.HardwareWritesEnabled);
        Assert.False(OemBridgeConfiguration.OEM_BRIDGE_WRITES_ENABLED);
    }
}
