using G6ControlCenter.Models;
using G6ControlCenter.Services;
using G6ControlCenter.UI;
using G6ControlCenter.ViewModels;

namespace G6ControlCenter.Tests;

public sealed class GpuStatesNvmlAndCiTests
{
    private static readonly DateTimeOffset T0 = new(2026, 12, 29, 0, 0, 0, TimeSpan.Zero);

    [Fact]
    public void CfgMgr32Constants_AndHardwareGatedClassification_MatchWindowsCfgH()
    {
        Assert.Equal(0x0000000Du, CfgMgr32DgpuPowerStateMonitor.CrNoSuchDevnode);
        Assert.Equal(45u, CfgMgr32DgpuPowerStateMonitor.CmProbPhantom);
        Assert.Equal(29u, CfgMgr32DgpuPowerStateMonitor.CmProbHardwareDisabled);
        Assert.Equal(22u, CfgMgr32DgpuPowerStateMonitor.CmProbDisabled);

        // CM_PROB_PHANTOM (45), HARDWARE_DISABLED (29), DISABLED (22) -> HardwareGated
        Assert.Equal(
            DgpuPowerState.HardwareGated,
            CfgMgr32DgpuPowerStateMonitor.ClassifyDevNodeStatus(
                CfgMgr32DgpuPowerStateMonitor.CrSuccess,
                CfgMgr32DgpuPowerStateMonitor.DnHasProblem,
                CfgMgr32DgpuPowerStateMonitor.CmProbPhantom,
                hasPhantomNvidiaNode: false));
        Assert.Equal(
            DgpuPowerState.HardwareGated,
            CfgMgr32DgpuPowerStateMonitor.ClassifyDevNodeStatus(
                CfgMgr32DgpuPowerStateMonitor.CrSuccess,
                CfgMgr32DgpuPowerStateMonitor.DnHasProblem,
                CfgMgr32DgpuPowerStateMonitor.CmProbHardwareDisabled,
                hasPhantomNvidiaNode: false));
        Assert.Equal(
            DgpuPowerState.HardwareGated,
            CfgMgr32DgpuPowerStateMonitor.ClassifyDevNodeStatus(
                CfgMgr32DgpuPowerStateMonitor.CrSuccess,
                CfgMgr32DgpuPowerStateMonitor.DnHasProblem,
                CfgMgr32DgpuPowerStateMonitor.CmProbDisabled,
                hasPhantomNvidiaNode: false));

        // Healthy device (problem 0) -> Unknown (proceed to DEVPKEY_Device_PowerData)
        Assert.Equal(
            DgpuPowerState.Unknown,
            CfgMgr32DgpuPowerStateMonitor.ClassifyDevNodeStatus(
                CfgMgr32DgpuPowerStateMonitor.CrSuccess, 0, 0, hasPhantomNvidiaNode: false));

        // CR_NO_SUCH_DEVNODE with phantom NVIDIA adapter -> HardwareGated; without -> Unknown
        Assert.Equal(
            DgpuPowerState.HardwareGated,
            CfgMgr32DgpuPowerStateMonitor.ClassifyDevNodeStatus(
                CfgMgr32DgpuPowerStateMonitor.CrNoSuchDevnode, 0, 0, hasPhantomNvidiaNode: true));
        Assert.Equal(
            DgpuPowerState.Unknown,
            CfgMgr32DgpuPowerStateMonitor.ClassifyDevNodeStatus(
                CfgMgr32DgpuPowerStateMonitor.CrNoSuchDevnode, 0, 0, hasPhantomNvidiaNode: false));

        // Initial discovery with no present node and phantom node -> HardwareGated
        Assert.Equal(
            DgpuPowerState.HardwareGated,
            CfgMgr32DgpuPowerStateMonitor.ClassifyInitialDiscovery(hasPresentNvidiaNode: false, hasPhantomNvidiaNode: true));
        Assert.Equal(
            DgpuPowerState.Unknown,
            CfgMgr32DgpuPowerStateMonitor.ClassifyInitialDiscovery(hasPresentNvidiaNode: true, hasPhantomNvidiaNode: true));
        Assert.Equal(
            DgpuPowerState.Unknown,
            CfgMgr32DgpuPowerStateMonitor.ClassifyInitialDiscovery(hasPresentNvidiaNode: false, hasPhantomNvidiaNode: false));
    }

    [Fact]
    public void SmartAutoV2Evaluator_TreatsHardwareGatedAsValidAsleep_NoStaleFallback()
    {
        var state = new SmartAutoEngineState { IsGpuThermalBoostActive = true };
        var snapshot = new SmartAutoSensorSnapshot(
            IsOnAcPower: true,
            IsManuallyPaused: false,
            FansUnlocked: true,
            CpuPowerUnlocked: true,
            GpuTuningUnlocked: true,
            OptimizerUnlocked: true,
            CpuLoadPercent: 10,
            CpuTempC: 55,
            IsCpuTempValid: true,
            GpuTempC: null,
            IsGpuTempValid: false,
            Gpu3DLoadPercent: null,
            IsGpuLoadValid: false,
            IsDgpuActive: false,
            IsDgpuAsleep: false, // Even if caller didn't set IsDgpuAsleep, DgpuPowerState.HardwareGated must suffice!
            ForegroundProcessName: "",
            ForegroundProcessId: 0,
            IsFullscreenD3D: false,
            IsBorderlessFullscreen: false,
            IsMediaOrDisplayAwake: false,
            IsDisplayOff: false,
            UserIdleSeconds: 0,
            DgpuPowerState: DgpuPowerState.HardwareGated);

        var decision = SmartAutoV2Evaluator.Evaluate(snapshot, state, T0);
        Assert.False(decision.SensorsStale);
        Assert.False(state.IsGpuThermalBoostActive);
        Assert.Equal(SmartAutoFanFloor.Silent, decision.ThermalFloorFan);
        Assert.Equal(SmartAutoFanFloor.Silent, decision.EffectiveFan);
        Assert.NotEqual(SmartAutoFanFloor.FirmwareAuto, decision.EffectiveFan);
    }

    [Fact]
    public void FourGpuUiStates_AwakePausedOnBatteryNeverShowsSleepingOrZeroWatt()
    {
        Assert.Equal(GpuUiState.HardwareGated, MainViewModel.ResolveGpuUiState(isOnBattery: true, matchedGameRunning: false, isNvidiaAvailable: false, DgpuPowerState.HardwareGated));
        Assert.Equal(GpuUiState.HardwareGated, MainViewModel.ResolveGpuUiState(isOnBattery: false, matchedGameRunning: false, isNvidiaAvailable: false, DgpuPowerState.HardwareGated));
        Assert.Equal(GpuUiState.AsleepD3, MainViewModel.ResolveGpuUiState(isOnBattery: true, matchedGameRunning: false, isNvidiaAvailable: false, DgpuPowerState.AsleepD3));
        Assert.Equal(GpuUiState.AsleepD3, MainViewModel.ResolveGpuUiState(isOnBattery: false, matchedGameRunning: false, isNvidiaAvailable: false, DgpuPowerState.AsleepD3));
        Assert.Equal(GpuUiState.AwakePausedOnBattery, MainViewModel.ResolveGpuUiState(isOnBattery: true, matchedGameRunning: false, isNvidiaAvailable: false, DgpuPowerState.AwakeD0));
        Assert.Equal(GpuUiState.AwakePausedOnBattery, MainViewModel.ResolveGpuUiState(isOnBattery: true, matchedGameRunning: false, isNvidiaAvailable: false, DgpuPowerState.Unknown));
        Assert.Equal(GpuUiState.Active, MainViewModel.ResolveGpuUiState(isOnBattery: false, matchedGameRunning: false, isNvidiaAvailable: true, DgpuPowerState.AwakeD0));

        using var vm = new MainViewModel();

        // AwakePausedOnBattery: MUST NOT set sleeping/gated or 0W UI state!
        vm.ApplyDgpuNvmlPausedOnBatterySnapshot(DgpuPowerState.AwakeD0);
        Assert.Equal(GpuUiState.AwakePausedOnBattery, vm.GpuUiState);
        Assert.True(vm.IsDgpuPausedOnBattery);
        Assert.False(vm.IsDgpuSleepingOrGated);
        Assert.False(vm.IsDgpuGated);
        Assert.False(vm.IsDgpuOnlineUi);
        Assert.Equal("Awake · NVML paused on DC", vm.DgpuPowerStatusLabel);
        Assert.DoesNotContain("Sleeping", vm.DgpuPowerStatusLabel, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("0 W", vm.DgpuPowerValue, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("Zero Power", vm.GpuSleepBannerTitle, StringComparison.OrdinalIgnoreCase);
        Assert.Empty(vm.GpuSleepBannerTitle);

        // AsleepD3: distinct from AwakePausedOnBattery and HardwareGated
        vm.ApplyDgpuAsleepSnapshot();
        Assert.Equal(GpuUiState.AsleepD3, vm.GpuUiState);
        Assert.True(vm.IsDgpuSleepingOrGated);
        Assert.False(vm.IsDgpuPausedOnBattery);
        Assert.Equal("RTX 4060 Sleeping (D3)", vm.DgpuPowerStatusLabel);
        Assert.Contains("Sleeping", vm.GpuSleepBannerTitle, StringComparison.Ordinal);

        // HardwareGated: distinct from AsleepD3 and AwakePausedOnBattery
        vm.ApplyDgpuHardwareGatedSnapshot();
        Assert.Equal(GpuUiState.HardwareGated, vm.GpuUiState);
        Assert.True(vm.IsDgpuSleepingOrGated);
        Assert.False(vm.IsDgpuPausedOnBattery);
        Assert.Equal("Hardware Gated (iGPU-Only · 0W)", vm.DgpuPowerStatusLabel);
        Assert.Equal("Hardware Gated (iGPU-Only · 0W)", vm.GpuSleepBannerTitle);
    }

    [Fact]
    public async Task GpuTuningViewModel_PresetSwitching_WorksCleanlyEvenWhenVbiosLocked_WithZeroEfficientOffsets()
    {
        var backend = new FakeNvmlBackend();
        var offsets = new VbiosLockedOffsetProvider();
        var audit = new FakeAuditLog();
        using var service = new NvmlGpuTuningService(audit, () => true, () => true, backend, offsets);
        using var vm = new GpuTuningViewModel(service, () => true, () => true);

        // Force VBIOS locked state
        vm.CoreOffsetMHz = 120;
        await vm.ApplyTuningAsync();
        Assert.True(vm.IsOffsetsVbiosLocked);

        // Gaming OC
        vm.ApplyPresetCommand.Execute("GamingOC");
        Assert.Equal(120, vm.CoreOffsetMHz);
        Assert.Equal(400, vm.MemoryOffsetMHz);
        Assert.False(vm.IsClockLockEnabled);
        Assert.Contains("Gaming OC", vm.StatusMessage, StringComparison.Ordinal);

        // Cool & Efficient MUST keep 0 / 0 offsets and enable 1800 MHz clock cap
        vm.ApplyPresetCommand.Execute("Efficient");
        Assert.Equal(0, vm.CoreOffsetMHz);
        Assert.Equal(0, vm.MemoryOffsetMHz);
        Assert.True(vm.IsClockLockEnabled);
        Assert.Equal(1800, vm.MaxClockLockMHz);
        Assert.Contains("Cool & Efficient", vm.StatusMessage, StringComparison.Ordinal);

        // Stock Default resets offsets & disables cap WITHOUT clamping MaxClockLockMHz to 1200
        vm.ApplyPresetCommand.Execute("Stock");
        Assert.Equal(0, vm.CoreOffsetMHz);
        Assert.Equal(0, vm.MemoryOffsetMHz);
        Assert.False(vm.IsClockLockEnabled);
        Assert.Equal(1800, vm.MaxClockLockMHz);
        Assert.Contains("Stock Default", vm.StatusMessage, StringComparison.Ordinal);
    }

    [Fact]
    public void InitialSmartAutoTick_RecoversHighPerformanceToBalancedImmediatelyWithoutTierTransition()
    {
        var highPerfGuid = new Guid("8c5e7fda-e8bf-4a96-9a85-a6e23a8c635c");
        var powerBackend = new FakePowerPlanBackend(highPerfGuid);
        var overlayCalls = new List<Guid>();
        var overlayService = new WindowsPowerOverlayService(
            powerPlanBackend: powerBackend,
            setOverlayNative: g => { overlayCalls.Add(g); return 0; });

        using var vm = new MainViewModel(
            new JsonUserPreferencesService(),
            new JsonFanPresetService(auditLog: new FakeAuditLog()),
            overlayService);

        vm.SmartAutoEnabled = true;
        // First Smart Auto evaluation stays in Study (no tier transition), yet MUST recover High performance -> Balanced immediately!
        vm.EvaluateSmartAuto(cpuLoadPercent: 5.0);

        Assert.True(overlayService.DidSwitchToBalanced);
        Assert.Equal(WindowsPowerOverlayService.BalancedSchemeGuid, powerBackend.ActivePlan);
        Assert.Single(overlayCalls);
        Assert.Null(overlayService.LastErrorMessage);
    }

    [Fact]
    public void NvmlTelemetryService_MissingTrustedDll_CleanlyRequestsSmiFallback()
    {
        using var service = new NvmlTelemetryService(() => null);
        var ok = service.TryRead(out var snapshot, out var shouldFallbackToSmi);
        Assert.False(ok);
        Assert.True(shouldFallbackToSmi);
        Assert.False(snapshot.IsAvailable);
        Assert.False(service.IsInitialized);
    }

    [Fact]
    public void NvmlTelemetryService_FilterPowerUsageMw_Enforces75WSpecCeilingAndIdleClockGuard()
    {
        // Bogus 590 W spike during P0<->P8 transition MUST be rejected with or without TGP limit.
        Assert.Null(NvmlTelemetryService.FilterPowerUsageMw(590_000, powerLimitMw: 75_000, coreClockMHz: 210, memClockMHz: 405, utilizationPercent: 0));
        Assert.Null(NvmlTelemetryService.FilterPowerUsageMw(590_000, powerLimitMw: null, coreClockMHz: 2010, memClockMHz: 8001, utilizationPercent: 95));

        // 115 W exceeds hard 110 W ceiling even if power limit is unavailable or higher.
        Assert.Null(NvmlTelemetryService.FilterPowerUsageMw(115_000, powerLimitMw: null, coreClockMHz: 2010, memClockMHz: 8001, utilizationPercent: 99));
        Assert.Null(NvmlTelemetryService.FilterPowerUsageMw(115_000, powerLimitMw: 100_000, coreClockMHz: 2010, memClockMHz: 8001, utilizationPercent: 99));

        // 75 W TGP * 1.35 = 101.25 W ceiling -> 105 W rejected, 72 W accepted.
        Assert.Null(NvmlTelemetryService.FilterPowerUsageMw(105_000, powerLimitMw: 75_000, coreClockMHz: 2010, memClockMHz: 8001, utilizationPercent: 95));
        Assert.Equal(72.0, NvmlTelemetryService.FilterPowerUsageMw(72_000, powerLimitMw: 75_000, coreClockMHz: 2010, memClockMHz: 8001, utilizationPercent: 95));

        // Bogus 53.5 W idle spike at 210 MHz / 0% MUST be rejected.
        Assert.Null(NvmlTelemetryService.FilterPowerUsageMw(53_500, powerLimitMw: 75_000, coreClockMHz: 210, memClockMHz: 405, utilizationPercent: 0));
        Assert.Null(NvmlTelemetryService.FilterPowerUsageMw(35_000, powerLimitMw: 75_000, coreClockMHz: 300, memClockMHz: null, utilizationPercent: 2));

        // Normal 12 W idle and 0 mW checks.
        Assert.Equal(12.0, NvmlTelemetryService.FilterPowerUsageMw(12_000, powerLimitMw: 75_000, coreClockMHz: 210, memClockMHz: 405, utilizationPercent: 0));
        Assert.Null(NvmlTelemetryService.FilterPowerUsageMw(0, powerLimitMw: 75_000, coreClockMHz: 210, memClockMHz: 405, utilizationPercent: 0));
    }

    [Fact]
    public void ClevoPlaceholder20CEcGpuTemp_IsRejectedWhile41CIsAccepted()
    {
        Assert.Null(MainViewModel.FilterGpuEcTempFallback(20.0));
        Assert.Null(MainViewModel.FilterGpuEcTempFallback(19.0));
        Assert.Null(MainViewModel.FilterGpuEcTempFallback(0.0));
        Assert.Null(MainViewModel.FilterGpuEcTempFallback(null));
        Assert.Equal(41.0, MainViewModel.FilterGpuEcTempFallback(41.0));

        using var vm = new MainViewModel();
        var placeholderSnapshot = new Clv0001SensorSnapshot(52, 20, 2100, 35, 2200, 35, 0, 0, 0, 0, 0, 0, 0, 0, T0);
        vm.SetClv0001SnapshotForTest(placeholderSnapshot);
        vm.ApplyDgpuNvmlPausedOnBatterySnapshot(DgpuPowerState.AwakeD0);
        Assert.Equal("N/A", vm.GpuTemperatureValue);
        Assert.Equal(0, vm.GpuTemperaturePercent);
        vm.EvaluateSmartAuto(cpuLoadPercent: 10);
        Assert.Null(vm.LastEvaluatedGpuFallbackTempC);
        Assert.False(vm.LastEvaluatedGpuTempValid);

        var validSnapshot = placeholderSnapshot with { GpuEcTempC = 41 };
        vm.SetClv0001SnapshotForTest(validSnapshot);
        vm.ApplyDgpuNvmlPausedOnBatterySnapshot(DgpuPowerState.AwakeD0);
        Assert.Equal("41°C", vm.GpuTemperatureValue);
        Assert.Equal(41, vm.GpuTemperaturePercent);
        vm.EvaluateSmartAuto(cpuLoadPercent: 10);
        Assert.Equal(41.0, vm.LastEvaluatedGpuFallbackTempC);
        Assert.True(vm.LastEvaluatedGpuTempValid);
    }

    [Fact]
    public void DeviceQuickControlsViewModel_MasterVolumeWritesAndSkipsOverwriteMidDrag()
    {
        var fake = new FakeQuickControlsService { VolumePercent = 40 };
        using var vm = new DeviceQuickControlsViewModel(fake);
        vm.RefreshOnDemand();
        Assert.True(vm.IsAudioSupported);
        Assert.Equal(40, vm.MasterVolume);
        Assert.Empty(fake.WrittenVolumes);

        // User drags slider to 72 -> writes to Windows master volume.
        vm.IsDraggingVolume = true;
        vm.MasterVolume = 72;
        Assert.Equal([72], fake.WrittenVolumes);

        // OS still reports 40 during mid-drag refresh -> slider MUST NOT snap back!
        fake.VolumePercent = 40;
        vm.RefreshOnDemand();
        Assert.Equal(72, vm.MasterVolume);

        // After drag completes, refresh syncs normally and further moves still write.
        vm.IsDraggingVolume = false;
        fake.VolumePercent = 66;
        vm.RefreshOnDemand();
        Assert.Equal(66, vm.MasterVolume);
        vm.MasterVolume = 28;
        Assert.Equal([72, 28], fake.WrittenVolumes);
    }

    [Fact]
    public async Task OptimizerViewModel_GamingBoostTransitionsUpdateActiveBadgeButtonsAndStatus()
    {
        var service = new FakeOptimizerService();
        using var vm = new OptimizerViewModel(service, () => true, new InMemoryOptimizerConfigService());

        Assert.False(vm.IsGamingBoostActive);
        Assert.True(vm.CanEnableGamingBoost);
        Assert.False(vm.CanRestoreNormal);
        Assert.Equal("Normal Mode", vm.GamingBoostBadgeText);
        Assert.Equal("Enable Gaming Boost", vm.EnableGamingBoostButtonLabel);

        var enabled = await vm.EnableGamingBoostAsync();
        Assert.NotNull(enabled);
        Assert.True(vm.IsGamingBoostActive);
        Assert.False(vm.CanEnableGamingBoost);
        Assert.True(vm.CanRestoreNormal);
        Assert.Equal("Gaming Boost: ACTIVE", vm.GamingBoostBadgeText);
        Assert.Equal("Gaming Boost Active", vm.EnableGamingBoostButtonLabel);
        Assert.Contains("Gaming Boost enabled", vm.StatusMessage, StringComparison.Ordinal);

        var restored = await vm.RestoreNormalModeAsync();
        Assert.NotNull(restored);
        Assert.False(vm.IsGamingBoostActive);
        Assert.True(vm.CanEnableGamingBoost);
        Assert.False(vm.CanRestoreNormal);
        Assert.Equal("Normal Mode", vm.GamingBoostBadgeText);
        Assert.Equal("Enable Gaming Boost", vm.EnableGamingBoostButtonLabel);
        Assert.Contains("Normal Mode restored", vm.StatusMessage, StringComparison.Ordinal);
    }

    private sealed class FakeQuickControlsService : IDeviceQuickControlsService
    {
        public int VolumePercent { get; set; } = 50;
        public bool IsMuted { get; set; }
        public List<int> WrittenVolumes { get; } = [];
        public bool IsWinKeyLocked { get; private set; }
        public int? GetScreenBrightness() => 70;
        public bool SetScreenBrightness(int percent) => true;
        public (int VolumePercent, bool IsMuted)? GetMasterAudio() => (VolumePercent, IsMuted);
        public bool SetMasterVolume(int percent) { WrittenVolumes.Add(percent); return true; }
        public bool SetMasterMute(bool muted) { IsMuted = muted; return true; }
        public bool SetWinKeyLock(bool locked) { IsWinKeyLocked = locked; return true; }
        public void OpenNightLightSettings() { }
        public void Dispose() { }
    }

    private sealed class FakeOptimizerService : ISystemOptimizerService
    {
        public event EventHandler? StateChanged;
        public bool IsGamingBoostActive { get; private set; }
        public int BoostedProcessCount { get; private set; }
        public string StatusMessage { get; private set; } = "Ready";
        public string DiagnosticSummary => IsGamingBoostActive ? "Gaming Boost Active" : "Normal Mode";
        public RamSummary GetRamSummary(bool includeProcessCount = true) => new(16384, 8192, 8192, 2048, 50, 50, 12.5, 4);
        public Task<RamCleanResult> CleanRamAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(new RamCleanResult(true, 4, 12, 320, "Cleaned 320 MB across 4 processes."));
        public Task<GamingBoostResult> ActivateGamingBoostAsync(IEnumerable<string> selectedAppProcessNames, CancellationToken cancellationToken = default)
        {
            IsGamingBoostActive = true;
            BoostedProcessCount = 2;
            StatusMessage = "Gaming Boost enabled (2 apps lowered, High Performance active).";
            StateChanged?.Invoke(this, EventArgs.Empty);
            return Task.FromResult(new GamingBoostResult(true, true, 2, 0, "High Performance", StatusMessage));
        }
        public Task<GamingBoostResult> RestoreNormalModeAsync(CancellationToken cancellationToken = default)
        {
            IsGamingBoostActive = false;
            BoostedProcessCount = 0;
            StatusMessage = "Normal Mode restored (2 apps restored, Balanced active).";
            StateChanged?.Invoke(this, EventArgs.Empty);
            return Task.FromResult(new GamingBoostResult(true, false, 0, 2, "Balanced", StatusMessage));
        }
        public Task<GamingBoostResult> AutoRevertOnShutdownAsync(CancellationToken cancellationToken = default) => RestoreNormalModeAsync(cancellationToken);
    }

    private sealed class InMemoryOptimizerConfigService : IOptimizerConfigService
    {
        private OptimizerConfig _config = new();
        public string ConfigPath => "memory://optimizer.json";
        public OptimizerConfig Load() => _config;
        public void Save(OptimizerConfig config) => _config = config;
    }

    private sealed class FakePowerPlanBackend : IPowerPlanControlBackend
    {
        public Guid ActivePlan { get; private set; }
        public FakePowerPlanBackend(Guid initial) => ActivePlan = initial;
        public IReadOnlyList<PowerPlan> EnumeratePowerPlans() =>
            [new PowerPlan(WindowsPowerOverlayService.BalancedSchemeGuid, "Balanced")];
        public Guid GetActivePowerPlan() => ActivePlan;
        public void SetActivePowerPlan(Guid planId) => ActivePlan = planId;
    }

    private sealed class VbiosLockedOffsetProvider : IGpuClockOffsetProvider
    {
        public GpuClockOffsetResult ApplyClockOffsets(int coreOffsetMHz, int memoryOffsetMHz) =>
            NvapiGpuClockOffsetProvider.MapNvapiStatus(-1, "NVAPI SetPstates20", coreOffsetMHz, memoryOffsetMHz);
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

    private sealed class FakeAuditLog : IControlAuditLog
    {
        public string FilePath => "memory://control-audit.log";
        public void Write(ControlAuditEntry entry) { }
        public IReadOnlyList<string> ReadRecent(int count) => [];
    }
}
