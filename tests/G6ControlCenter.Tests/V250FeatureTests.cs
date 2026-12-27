using System.ComponentModel;
using G6ControlCenter.Models;
using G6ControlCenter.Services;
using G6ControlCenter.UI;

namespace G6ControlCenter.Tests;

public sealed class V250FeatureTests
{
    private static readonly DateTimeOffset T0 = new(2026, 12, 27, 2, 0, 0, TimeSpan.Zero);

    [Fact]
    public void SmartAuto_AcLightLoadDoesNotEmitRefreshRateSwitch_OnlyAcDcTransitionsDo()
    {
        var engine = new AdaptivePerformanceEngine(new SmartAutoConfig { AutoSwitchRefreshOnPowerChange = true });

        // Initial AC sample -> Gaming
        _ = engine.Evaluate(new AdaptiveTelemetrySnapshot(true, 15, 0, false, "", T0));
        _ = engine.Evaluate(new AdaptiveTelemetrySnapshot(true, 40, 70, true, "cod.exe", T0.AddSeconds(1)));
        var gaming = engine.Evaluate(new AdaptiveTelemetrySnapshot(true, 40, 70, true, "cod.exe", T0.AddSeconds(5)));
        Assert.Equal(AdaptiveTier.Gaming, gaming.Tier);
        Assert.False(gaming.ShouldSwitchRefreshRate);

        // AC Light Load cooldown -> Study (MUST NOT switch refresh rate!)
        _ = engine.Evaluate(new AdaptiveTelemetrySnapshot(true, 5, 0, false, "", T0.AddSeconds(6)));
        var acStudy = engine.Evaluate(new AdaptiveTelemetrySnapshot(true, 5, 0, false, "", T0.AddSeconds(32)));
        Assert.True(acStudy.IsTransition);
        Assert.Equal(AdaptiveTier.Study, acStudy.Tier);
        Assert.False(acStudy.ShouldSwitchRefreshRate);
        Assert.Null(acStudy.TargetRefreshRateHz);

        // AC -> DC unplug -> switches to 60 Hz
        var dcUnplug = engine.Evaluate(new AdaptiveTelemetrySnapshot(false, 5, 0, false, "", T0.AddSeconds(33)));
        Assert.True(dcUnplug.ShouldSwitchRefreshRate);
        Assert.Equal(60u, dcUnplug.TargetRefreshRateHz);

        // DC -> AC plug-in -> restores 165 Hz
        var acPlugIn = engine.Evaluate(new AdaptiveTelemetrySnapshot(true, 5, 0, false, "", T0.AddSeconds(34)));
        Assert.True(acPlugIn.ShouldSwitchRefreshRate);
        Assert.Equal(165u, acPlugIn.TargetRefreshRateHz);
    }

    [Fact]
    public void SmartAuto_ManualOverridePausesEngineAndSetsExpectedStatus()
    {
        using var vm = new G6ControlCenter.ViewModels.MainViewModel();
        Assert.False(vm.SmartAutoEnabled);

        vm.SmartAutoEnabled = true;
        Assert.True(vm.SmartAutoEnabled);

        vm.PauseSmartAutoForManualOverride();
        Assert.False(vm.SmartAutoEnabled);
        Assert.Equal("Smart Auto paused (manual override)", vm.SmartAutoStatus);
    }

    [Fact]
    public async Task GpuTuningViewModel_ReactivelyUpdatesWhenDgpuWakesFromGated()
    {
        var isAvailable = false;
        var telemetry = new FakeTelemetryNotifier();
        var offsets = new VbiosLockedOffsetProvider();
        var backend = new FakeNvmlBackend();
        var audit = new FakeAuditLog();

        using var service = new NvmlGpuTuningService(audit, () => true, () => isAvailable, backend, offsets);
        using var vm = new GpuTuningViewModel(service, () => true, () => isAvailable);
        vm.SubscribeToTelemetry(telemetry, "IsNvidiaAvailable");

        Assert.False(vm.IsDgpuAvailable);
        Assert.Contains("dGPU Gated", vm.StatusMessage, StringComparison.Ordinal);

        // Simulate dGPU waking mid-session
        isAvailable = true;
        telemetry.RaiseChanged("IsNvidiaAvailable");
        for (var i = 0; i < 40 && !vm.IsOffsetsVbiosLocked; i++)
            await Task.Delay(25);

        Assert.True(vm.IsDgpuAvailable);
        Assert.DoesNotContain("dGPU Gated", vm.StatusMessage, StringComparison.Ordinal);
        Assert.True(vm.IsOffsetsVbiosLocked);
        Assert.False(vm.AreGpuOffsetsEditable);
        Assert.True(vm.CanApplyGpuClockCap);
    }

    [Fact]
    public async Task WindowsCpuTuningService_ClampsValidatesGuardsAndResets()
    {
        Assert.Equal(0, WindowsCpuTuningService.ClampEpp(-15));
        Assert.Equal(100, WindowsCpuTuningService.ClampEpp(150));
        Assert.Equal(50, WindowsCpuTuningService.ClampMaxProcessorState(20));
        Assert.Equal(100, WindowsCpuTuningService.ClampMaxProcessorState(120));

        var unlocked = false;
        var backend = new FakeCpuTuningBackend();
        var audit = new FakeAuditLog();
        var service = new WindowsCpuTuningService(audit, () => unlocked, backend);

        // Blocked while locked
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            service.ApplyAsync(CpuTurboBoostMode.Disabled, 85, 100));

        unlocked = true;
        // Out of range rejected
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() =>
            service.ApplyAsync(CpuTurboBoostMode.Disabled, 101, 100));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() =>
            service.ApplyAsync(CpuTurboBoostMode.Disabled, 50, 49));

        // Valid Study apply
        var applied = await service.ApplyAsync(CpuTurboBoostMode.Disabled, 85, 95);
        Assert.True(applied.Succeeded);
        Assert.Equal(CpuTurboBoostMode.Disabled, service.CurrentState.TurboBoostMode);
        Assert.Equal(85, service.CurrentState.Epp);
        Assert.Equal(95, service.CurrentState.MaxProcessorStatePercent);
        Assert.True(backend.ActiveSchemeAppliedCount >= 1);

        // Reset restores Aggressive / EPP 50 / Max 100%
        var reset = await service.ResetToDefaultAsync();
        Assert.True(reset.Succeeded);
        Assert.Equal(CpuTurboBoostMode.Aggressive, service.CurrentState.TurboBoostMode);
        Assert.Equal(50, service.CurrentState.Epp);
        Assert.Equal(100, service.CurrentState.MaxProcessorStatePercent);
    }

    [Theory]
    [InlineData("explorer")]
    [InlineData("explorer.exe")]
    [InlineData("dwm")]
    [InlineData("CSRSS.EXE")]
    [InlineData("svchost")]
    [InlineData("lsass")]
    [InlineData("wininit")]
    [InlineData("services")]
    [InlineData("smss")]
    [InlineData("System")]
    [InlineData("G6ControlCenter")]
    [InlineData("G6ControlCenter.exe")]
    [InlineData("audiodg")]
    [InlineData("NVDisplay.Container")]
    [InlineData("RtkAudUService64")]
    public void SystemOptimizer_StrictlyProtectsCriticalProcesses(string processName)
    {
        Assert.True(SystemOptimizerService.IsProtectedProcess(processName));
    }

    [Theory]
    [InlineData("chrome")]
    [InlineData("msedge.exe")]
    [InlineData("discord")]
    [InlineData("onedrive")]
    [InlineData("spotify.exe")]
    public void SystemOptimizer_AllowsNonEssentialUserApps(string processName)
    {
        Assert.False(SystemOptimizerService.IsProtectedProcess(processName));
    }

    [Fact]
    public async Task SystemOptimizer_EnforcesOptimizerLockGuard()
    {
        var audit = new FakeAuditLog();
        var service = new SystemOptimizerService(audit, () => false);

        await Assert.ThrowsAsync<InvalidOperationException>(() => service.CleanRamAsync());
        await Assert.ThrowsAsync<InvalidOperationException>(() => service.ActivateGamingBoostAsync(["chrome"]));
        await Assert.ThrowsAsync<InvalidOperationException>(() => service.RestoreNormalModeAsync());
    }

    [Theory]
    [InlineData(MasterProfileKind.Study, "Study")]
    [InlineData(MasterProfileKind.Entertainment, "Entertainment")]
    [InlineData(MasterProfileKind.Editing, "Editing")]
    [InlineData(MasterProfileKind.Gaming, "Gaming")]
    public void FourMasterProfiles_FormatSummariesCleanly(MasterProfileKind kind, string expectedName)
    {
        var result = new MasterProfileResult(kind, ["Applied Item"], ["Locked Item"]);
        Assert.StartsWith(expectedName, result.Summary, StringComparison.Ordinal);
        Assert.Contains("Applied: Applied Item", result.Summary, StringComparison.Ordinal);
        Assert.Contains("Skipped (locked): Locked Item", result.Summary, StringComparison.Ordinal);
    }

    [Fact]
    public void WorkspaceNavigation_IncludesOptimizerBeforeDiagnostics()
    {
        var nav = new WorkspaceNavigationState();
        nav.NavigateTo(Workspace.Optimizer);
        Assert.Equal(Workspace.Optimizer, nav.ActiveWorkspace);
        nav.NavigateTo(Workspace.Diagnostics);
        Assert.Equal(Workspace.Diagnostics, nav.ActiveWorkspace);
        Assert.Equal(6, (int)Workspace.Optimizer);
        Assert.Equal(7, (int)Workspace.Diagnostics);
    }

    private sealed class FakeTelemetryNotifier : INotifyPropertyChanged
    {
        public event PropertyChangedEventHandler? PropertyChanged;
        public void RaiseChanged(string propertyName) =>
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
    }

    private sealed class VbiosLockedOffsetProvider : IGpuClockOffsetProvider
    {
        public GpuClockOffsetResult ApplyClockOffsets(int coreOffsetMHz, int memoryOffsetMHz) =>
            NvapiGpuClockOffsetProvider.MapNvapiStatus(-1, "NVAPI SetPstates20", coreOffsetMHz, memoryOffsetMHz);
        public GpuClockOffsetResult ProbeCapabilities() =>
            NvapiGpuClockOffsetProvider.MapNvapiStatus(-1, "NVAPI GetPstates20");
        public void Dispose() { }
    }

    private sealed class FakeNvmlBackend : INvmlBackend
    {
        public int EnsureInitialized(out nint deviceHandle) { deviceHandle = 1; return 0; }
        public int SetGpcClkVfOffset(nint device, int offsetMHz) => NvmlGpuTuningService.NvmlErrorNotSupported;
        public int SetMemClkVfOffset(nint device, int offsetMHz) => NvmlGpuTuningService.NvmlErrorNotSupported;
        public int SetGpuLockedClocks(nint device, uint minClockMHz, uint maxClockMHz) => 0;
        public int ResetGpuLockedClocks(nint device) => 0;
        public int GetPowerManagementLimitConstraints(nint device, out uint minLimitMw, out uint maxLimitMw) { minLimitMw = 60000; maxLimitMw = 75000; return 0; }
        public int GetPowerManagementLimit(nint device, out uint limitMw) { limitMw = 75000; return 0; }
        public int SetPowerManagementLimit(nint device, uint limitMw) => 0;
        public void Dispose() { }
    }

    private sealed class FakeCpuTuningBackend : IWindowsCpuTuningBackend
    {
        public int ActiveSchemeAppliedCount { get; private set; }
        private readonly Dictionary<(Guid, Guid), uint> _ac = [];
        private readonly Dictionary<(Guid, Guid), uint> _dc = [];
        public bool TryGetActiveScheme(out Guid schemeGuid) { schemeGuid = Guid.NewGuid(); return true; }
        public uint ReadAcValueIndex(Guid schemeGuid, Guid subGroupGuid, Guid settingGuid, out uint value)
        {
            value = _ac.TryGetValue((subGroupGuid, settingGuid), out var v) ? v : 0;
            return 0;
        }
        public uint WriteAcValueIndex(Guid schemeGuid, Guid subGroupGuid, Guid settingGuid, uint value)
        {
            _ac[(subGroupGuid, settingGuid)] = value;
            return 0;
        }
        public uint WriteDcValueIndex(Guid schemeGuid, Guid subGroupGuid, Guid settingGuid, uint value)
        {
            _dc[(subGroupGuid, settingGuid)] = value;
            return 0;
        }
        public uint SetActiveScheme(Guid schemeGuid) { ActiveSchemeAppliedCount++; return 0; }
    }

    private sealed class FakeAuditLog : IControlAuditLog
    {
        public string FilePath => "memory://control-audit.log";
        public void Write(ControlAuditEntry entry) { }
        public IReadOnlyList<string> ReadRecent(int count) => [];
    }
}
