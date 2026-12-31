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

        Assert.Equal("3.5.1", snapshot.Version);
        Assert.Equal(AppVersionInfo.Version, snapshot.Version);
        Assert.Equal("SAFE MODE · Fan Writes Locked", snapshot.SafetyModeLabel);
        Assert.False(snapshot.HardwareWritesEnabled);
        Assert.All(snapshot.Capabilities.Where(capability =>
            capability.Access != CapabilityAccess.OsNativeReversible), capability => Assert.False(capability.IsWriteEnabled));
        Assert.All(snapshot.Capabilities.Where(capability =>
            capability.Access == CapabilityAccess.OsNativeReversible), capability => Assert.True(capability.IsWriteEnabled));

        var disabled = snapshot.Capabilities.Where(c => c.Access == CapabilityAccess.Disabled).ToArray();
        Assert.NotEmpty(disabled);
        Assert.All(disabled, cap => Assert.Equal(CapabilityStatus.Blocked, cap.Status));
        Assert.Equal(snapshot.Capabilities.Count,
            snapshot.ReadOnlyCount + snapshot.ReversibleControlCount + snapshot.DisabledWriteCount + snapshot.OptInControlCount);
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
        Assert.Equal(
            CapabilityStatus.Unavailable,
            unavailable.Capabilities.Single(c => c.Id == "oem.clv0001-readonly-telemetry").Status);

        var available = HardwareCapabilitySnapshot.Create(
            isClv0001Published: true,
            isClv0001TelemetryAvailable: true,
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
        Assert.Equal(
            CapabilityStatus.Available,
            available.Capabilities.Single(c => c.Id == "oem.clv0001-readonly-telemetry").Status);
    }

    [Fact]
    public void AppVersionInfo_MatchesExpectedV330Labels()
    {
        Assert.Equal("3.5.1", AppVersionInfo.Version);
        Assert.Equal("v3.5.1", AppVersionInfo.DisplayVersion);
        Assert.Equal("v3.5.1 · G6 Control Center", AppVersionInfo.BuildLabel);
    }

    [Fact]
    public void Create_ReportsCpuTemperatureAndFanSensorsFromActiveClv0001Telemetry()
    {
        var snapshot = HardwareCapabilitySnapshot.Create(isClv0001TelemetryAvailable: true);

        var cpuTemperature = snapshot.Capabilities.Single(capability => capability.Id == "cpu.temperature");
        var fanRpm = snapshot.Capabilities.Single(capability => capability.Id == "cooling.fan-rpm");
        Assert.Equal(CapabilityStatus.Available, cpuTemperature.Status);
        Assert.Equal("CLV0001 read-only EC telemetry", cpuTemperature.Source);
        Assert.Equal(CapabilityStatus.Available, fanRpm.Status);
        Assert.Equal("CLV0001 read-only CPU/GPU fan tach", fanRpm.Source);
    }

    [Fact]
    public void Create_ReportsBatteryAndKeyboardStatusWithoutEnablingWrites()
    {
        var snapshot = HardwareCapabilitySnapshot.Create();

        Assert.Equal(
            CapabilityStatus.Unavailable,
            snapshot.Capabilities.Single(capability => capability.Id == "battery.telemetry").Status);
        Assert.Equal(
            CapabilityStatus.Unavailable,
            snapshot.Capabilities.Single(capability => capability.Id == "control.battery-threshold").Status);
        Assert.Equal(
            CapabilityAccess.OptInHardwareControl,
            snapshot.Capabilities.Single(capability => capability.Id == "control.battery-threshold").Access);
        Assert.Equal(
            CapabilityStatus.Unavailable,
            snapshot.Capabilities.Single(capability => capability.Id == "keyboard.telemetry").Status);
        Assert.Equal(
            CapabilityStatus.Unavailable,
            snapshot.Capabilities.Single(capability => capability.Id == "control.keyboard-lighting").Status);
        Assert.Equal(
            CapabilityAccess.OptInHardwareControl,
            snapshot.Capabilities.Single(capability => capability.Id == "control.keyboard-lighting").Access);
        Assert.False(snapshot.HardwareWritesEnabled);

        var batteryAvailable = HardwareCapabilitySnapshot.Create(isBatteryTelemetryAvailable: true);
        Assert.Equal(
            CapabilityStatus.Available,
            batteryAvailable.Capabilities.Single(capability => capability.Id == "battery.telemetry").Status);
    }

    [Fact]
    public void Create_DistinguishesOsControlsOptInFanControlAndBlockedOemWrites()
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
                capability.Id is "control.gpu-mode" or "control.oem-io"),
            capability =>
            {
                Assert.Equal(CapabilityAccess.Disabled, capability.Access);
                Assert.Equal(CapabilityStatus.Blocked, capability.Status);
                Assert.Equal("Blocked · Safe Mode (hardware writes disabled)", capability.AccessLabel);
            });
        Assert.All(snapshot.Capabilities.Where(capability =>
                capability.Id is "control.fan-curves" or "control.thermal-profile" or "control.battery-threshold" or
                    "control.cpu-power-limits" or "control.keyboard-lighting"),
            capability =>
            {
                Assert.Equal(CapabilityAccess.OptInHardwareControl, capability.Access);
                Assert.Equal(CapabilityStatus.Unavailable, capability.Status);
                Assert.Equal("Opt-In · CLV0001", capability.AccessLabel);
            });
        Assert.Equal("Fan Curve", snapshot.Capabilities.Single(capability => capability.Id == "control.fan-curves").Name);
        Assert.Equal("Thermal / OEM Power Mode", snapshot.Capabilities.Single(capability => capability.Id == "control.thermal-profile").Name);
        Assert.Equal("Battery Charge Limit", snapshot.Capabilities.Single(capability => capability.Id == "control.battery-threshold").Name);
        Assert.Equal("GPU Mode", snapshot.Capabilities.Single(capability => capability.Id == "control.gpu-mode").Name);
        Assert.Equal("Keyboard RGB", snapshot.Capabilities.Single(capability => capability.Id == "control.keyboard-lighting").Name);
        var nonFanWrites = snapshot.Capabilities.Single(capability => capability.Id == "control.oem-io");
        Assert.Equal("Keyboard & Non-Fan CLV0001 / EC Writes", nonFanWrites.Name);
        Assert.Equal(
            "Blocked — Safe Mode. Keyboard RGB, hotkeys, and all non-fan OEM writes remain blocked.",
            nonFanWrites.Detail);
        Assert.Contains("read-only telemetry + opt-in fan control",
            HardwareCapabilitySnapshot.Create(isClv0001Published: true).Capabilities
                .Single(capability => capability.Id == "oem.clv0001-discovery").Detail);
        Assert.False(snapshot.HardwareWritesEnabled);
        Assert.False(OemBridgeConfiguration.OEM_BRIDGE_WRITES_ENABLED);
    }

    [Fact]
    public void Create_ArmsOnlyTheAvailableFanControlCapabilityAfterExplicitUnlock()
    {
        var locked = HardwareCapabilitySnapshot.Create(isFanControlAvailable: true);
        var lockedFanControl = locked.Capabilities.Single(capability => capability.Id == "control.fan-curves");
        Assert.Equal(CapabilityStatus.Available, lockedFanControl.Status);
        Assert.False(lockedFanControl.IsWriteEnabled);
        Assert.False(locked.FanControlWritesArmed);
        Assert.False(locked.HardwareWritesEnabled);

        var unlocked = HardwareCapabilitySnapshot.Create(
            isFanControlAvailable: true,
            isFanControlUnlocked: true);
        Assert.Equal("FAN CONTROL ARMED", unlocked.SafetyModeLabel);
        Assert.True(unlocked.Capabilities.Single(capability => capability.Id == "control.fan-curves").IsWriteEnabled);
        Assert.True(unlocked.FanControlWritesArmed);
        Assert.False(unlocked.HardwareWritesEnabled);
        Assert.False(OemBridgeConfiguration.OEM_BRIDGE_WRITES_ENABLED);
    }

    [Fact]
    public void Create_ReportsFanCurveStatusForAvailabilityAndLockState()
    {
        var unavailable = HardwareCapabilitySnapshot.Create()
            .Capabilities.Single(capability => capability.Id == "control.fan-curves");
        var locked = HardwareCapabilitySnapshot.Create(isFanControlAvailable: true)
            .Capabilities.Single(capability => capability.Id == "control.fan-curves");
        var armed = HardwareCapabilitySnapshot.Create(
                isFanControlAvailable: true,
                isFanControlUnlocked: true)
            .Capabilities.Single(capability => capability.Id == "control.fan-curves");

        Assert.Equal("Unavailable", unavailable.StatusLabel);
        Assert.Equal("Opt-In · Locked", locked.StatusLabel);
        Assert.Equal("Opt-In · Armed", armed.StatusLabel);
        Assert.Equal(CapabilityStatus.Available, locked.Status);
        Assert.Equal(CapabilityStatus.Available, armed.Status);
        Assert.DoesNotContain("Blocked", locked.StatusLabel, StringComparison.Ordinal);
        Assert.DoesNotContain("Blocked", armed.StatusLabel, StringComparison.Ordinal);
    }
}
