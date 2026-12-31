using G6ControlCenter.Models;
using G6ControlCenter.Services;
using G6ControlCenter.ViewModels;

namespace G6ControlCenter.Tests;

public sealed class StartupProfileTests
{
    [Fact]
    public void KeepsCpuPowerAcrossExitRevertAndClearsItOnUserReset()
    {
        var path = Path.Combine(Path.GetTempPath(), $"g6-{Guid.NewGuid():N}.json");
        try
        {
            var profile = new StartupProfileService(path);
            profile.TrackCpuPower(new CpuPowerLimitsState(35, 50, 70, IsEcDefault: false, HasSessionOverride: true));

            profile.Suspended = true;
            profile.TrackCpuPower(CpuPowerLimitsState.EcDefault);
            Assert.Equal(new SavedCpuPowerSettings(35, 50, 70), new StartupProfileService(path).Current.CpuPower);

            profile.Suspended = false;
            profile.TrackCpuPower(CpuPowerLimitsState.EcDefault);
            Assert.Null(new StartupProfileService(path).Current.CpuPower);
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public void RestoringDoesNotOverwriteSavedValuesButStillAllowsClearing()
    {
        var path = Path.Combine(Path.GetTempPath(), $"g6-{Guid.NewGuid():N}.json");
        try
        {
            new StartupProfileService(path).TrackCpuPower(new CpuPowerLimitsState(35, 50, 70, false, true));
            var profile = new StartupProfileService(path) { Restoring = true };

            profile.TrackCpuPower(new CpuPowerLimitsState(20, 30, 40, false, true));
            Assert.Equal(new SavedCpuPowerSettings(35, 50, 70), profile.Current.CpuPower);

            profile.Restoring = false;
            profile.TrackCpuPower(CpuPowerLimitsState.EcDefault);
            Assert.Null(profile.Current.CpuPower);
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public void StartupTaskIsOnlyAllowedFromProgramFiles()
    {
        var root = Path.Combine(Path.GetTempPath(), "Program Files");

        Assert.True(WindowsStartupRegistration.IsInProtectedFolder(Path.Combine(root, "G6", "app.exe"), root));
        Assert.False(WindowsStartupRegistration.IsInProtectedFolder(Path.Combine(root + " Evil", "app.exe"), root));
        Assert.False(WindowsStartupRegistration.IsInProtectedFolder(Path.Combine(root, "..", "app.exe"), root));
    }

    [Fact]
    public void StartupTaskRunsElevatedOnBatteryInTheTray()
    {
        var xml = WindowsStartupRegistration.BuildTaskXml(@"C:\A & B\app.exe", @"PC\me");

        Assert.Contains("<RunLevel>HighestAvailable</RunLevel>", xml);
        Assert.Contains("<DisallowStartIfOnBatteries>false</DisallowStartIfOnBatteries>", xml);
        Assert.Contains(@"C:\A &amp; B\app.exe", xml);
        Assert.Contains("--tray", xml);
    }

    [Fact]
    public void FreshProfileDefaultsRestoreOnStartupTrue_AndPersistsAllSelectionsWithClamping()
    {
        var path = Path.Combine(Path.GetTempPath(), $"g6-{Guid.NewGuid():N}.json");
        try
        {
            var fresh = new StartupProfileService(path);
            Assert.True(fresh.Current.RestoreOnStartup);

            fresh.TrackDgpuDisabled(true);
            fresh.TrackOemPowerMode(1);
            fresh.TrackCpuTuning(new CpuTuningState(CpuTurboBoostMode.Disabled, 85, 75, IsSupported: true, HasSessionOverride: true));
            fresh.TrackGpuTuning(new GpuTuningState(0, 0, 1800, new GpuPowerLimitInfo(false, false, 0, 0, 0, 0), HasSessionOverride: true, RequiresElevation: false));

            // Exit revert sets Suspended = true so saved choices survive restart/cold boot.
            fresh.Suspended = true;
            fresh.TrackDgpuDisabled(false);
            fresh.TrackCpuTuning(CpuTuningState.Default);
            fresh.TrackGpuTuning(new GpuTuningState(0, 0, 0, new GpuPowerLimitInfo(false, false, 0, 0, 0, 0), HasSessionOverride: false, RequiresElevation: false));

            var reloaded = new StartupProfileService(path).Current;
            Assert.True(reloaded.RestoreOnStartup);
            Assert.True(reloaded.DgpuDisabled);
            Assert.Equal((byte)1, reloaded.OemPowerModeIndex);
            Assert.Equal(new SavedCpuTuningSettings(CpuTurboBoostMode.Disabled, 85, 75), reloaded.CpuTuning);
            Assert.Equal(new SavedGpuTuningSettings(0, 0, 1800, null), reloaded.GpuTuning);

            // Tampered out-of-range values are clamped safely on load.
            File.WriteAllText(path, """
                {
                  "RestoreOnStartup": true,
                  "DgpuDisabled": true,
                  "OemPowerModeIndex": 9,
                  "CpuTuning": { "TurboBoostMode": 99, "Epp": 250, "MaxProcessorStatePercent": 10 },
                  "GpuTuning": { "CoreOffsetMHz": 9999, "MemoryOffsetMHz": -9999, "MaxClockLockMHz": 100 }
                }
                """);
            var clamped = new StartupProfileService(path).Current;
            Assert.True(clamped.DgpuDisabled);
            Assert.Null(clamped.OemPowerModeIndex);
            Assert.Equal(WindowsCpuTuningService.DefaultTurboBoostMode, clamped.CpuTuning!.TurboBoostMode);
            Assert.Equal(100, clamped.CpuTuning.Epp);
            Assert.Equal(50, clamped.CpuTuning.MaxProcessorStatePercent);
            Assert.Equal(NvmlGpuTuningService.MaxCoreOffsetMHz, clamped.GpuTuning!.CoreOffsetMHz);
            Assert.Equal(NvmlGpuTuningService.MinMemoryOffsetMHz, clamped.GpuTuning.MemoryOffsetMHz);
            Assert.Equal(NvmlGpuTuningService.MinClockLockMHz, clamped.GpuTuning.MaxClockLockMHz);

            // ClearAllSavedOverrides removes entries while preserving RestoreOnStartup.
            var cleared = new StartupProfileService(path);
            cleared.ClearAllSavedOverrides();
            Assert.True(cleared.Current.RestoreOnStartup);
            Assert.False(cleared.Current.DgpuDisabled);
            Assert.Null(cleared.Current.OemPowerModeIndex);
            Assert.Null(cleared.Current.CpuTuning);
            Assert.Null(cleared.Current.GpuTuning);
        }
        finally
        {
            if (File.Exists(path)) File.Delete(path);
        }
    }

    [Fact]
    public async Task RestoreStartupProfile_ReappliesDgpuOffOnColdBootAndSurvivesShutdownRevert()
    {
        var path = Path.Combine(Path.GetTempPath(), $"g6-{Guid.NewGuid():N}.json");
        var calls = new List<string>();
        try
        {
            var store = new MemoryOffStateStore();
            var audit = new MemoryAuditLog();
            var channel = new FakeDgpuChannel(calls);
            var nvpcf = new FakeNvpcf(calls);
            var confirmCalled = false;

            using var vm = new MainViewModel(
                new JsonUserPreferencesService(),
                new JsonFanPresetService(auditLog: audit),
                powerOverlayService: new WindowsPowerOverlayService(setOverlayNative: _ => 0, auditLog: audit),
                dgpuDeps: new MainViewModel.DgpuPowerDependencies(
                    DgpuPowerMonitor: new StaticDgpuMonitor(DgpuPowerState.AwakeD0),
                    NvpcfController: nvpcf,
                    IsElevated: () => true,
                    AuditLog: audit,
                    OffStateStore: store,
                    DelayAsync: (_, _) => Task.CompletedTask,
                    GetActiveGpuProcesses: () => ["blender"],
                    ConfirmDgpuOff: _ => { confirmCalled = true; return false; },
                    StartupProfilePath: path,
                    DgpuPowerControlService: new Clv0001DgpuPowerControlService(
                        channel, nvpcf, new StaticDgpuMonitor(DgpuPowerState.HardwareGated),
                        () => calls.Add("NVML:Shutdown"), audit,
                        delayAsync: (_, _) => Task.CompletedTask,
                        offStateStore: store)));

            // Simulate user previously selected dGPU OFF before restart/cold boot,
            // including upgraded v3.4.0 profile where RestoreOnStartup was saved as false!
            var saved = new StartupProfile(RestoreOnStartup: false, DgpuDisabled: true);
            await vm.RestoreStartupProfileAsync(saved, isColdStart: true);

            Assert.False(confirmCalled); // Startup restore must never block on a modal dialog.
            Assert.Contains("Write:0x22=0x00", calls);
            Assert.True(vm.IsDgpuPowerOffActive);
            Assert.True(store.IsDisabledByApp);
            Assert.Contains(audit.Entries, e => e.ControlType == "Startup Restore · dGPU OFF" && e.Action == ControlAction.Applied);

            // Shutdown/restart revert MUST NOT turn dGPU back ON.
            calls.Clear();
            await vm.RevertOverridesForSessionEndingAsync(TimeSpan.FromMilliseconds(500));
            Assert.DoesNotContain("Write:0x22=0x01", calls);
            Assert.True(store.IsDisabledByApp);
        }
        finally
        {
            if (File.Exists(path)) File.Delete(path);
        }
    }

    private sealed class FakeDgpuChannel(List<string> calls) : IClv0001SystemControlChannel
    {
        public bool HasWriteAccess => true;
        public Clv0001IoctlResult ReadSystemCommand(byte subCommand) => new(Clv0001ProviderStatus.Unavailable, "unused");
        public Clv0001IoctlResult WriteSystemCommand(byte subCommand, ReadOnlySpan<byte> arguments)
        {
            calls.Add($"Write:0x{subCommand:X2}=0x{arguments[0]:X2}");
            return new Clv0001IoctlResult(Clv0001ProviderStatus.Available, "OK");
        }
    }

    private sealed class FakeNvpcf(List<string> calls) : INvpcfDeviceController
    {
        public bool DisableNvpcf() { calls.Add("NVPCF:Disable"); return true; }
        public bool EnableNvpcf() { calls.Add("NVPCF:Enable"); return true; }
        public bool ReenumeratePcieBus() { calls.Add("PCIe:Reenumerate"); return true; }
    }

    private sealed class StaticDgpuMonitor(DgpuPowerState state) : IDgpuPowerStateMonitor
    {
        public void InvalidateCache() { }
        public DgpuPowerState QueryPowerState() => state;
    }

    private sealed class MemoryOffStateStore : IDgpuOffStateStore
    {
        public bool IsDisabledByApp { get; set; }
        public void SetDisabledByApp(bool disabled) => IsDisabledByApp = disabled;
    }

    private sealed class MemoryAuditLog : IControlAuditLog
    {
        public List<ControlAuditEntry> Entries { get; } = [];
        public string FilePath => "memory://audit";
        public void Write(ControlAuditEntry entry) => Entries.Add(entry);
        public IReadOnlyList<string> ReadRecent(int count) => [];
    }
}
