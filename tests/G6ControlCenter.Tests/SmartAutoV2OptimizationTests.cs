using System.Buffers.Binary;
using G6ControlCenter.Models;
using G6ControlCenter.Services;

namespace G6ControlCenter.Tests;

public sealed class SmartAutoV2OptimizationTests
{
    private static readonly DateTimeOffset T0 = new(2026, 12, 28, 1, 15, 0, TimeSpan.Zero);

    private static SmartAutoSensorSnapshot Snap(
        bool ac = true,
        bool paused = false,
        bool fansUnlocked = true,
        bool cpuUnlocked = true,
        bool gpuUnlocked = true,
        bool optUnlocked = true,
        double? cpuLoad = 10,
        double? cpuTemp = 55,
        bool cpuTempValid = true,
        double? gpuTemp = 50,
        bool gpuTempValid = true,
        double? gpuLoad = 0,
        bool gpuLoadValid = true,
        bool dgpuActive = false,
        bool dgpuAsleep = false,
        string fgProc = "",
        int fgPid = 0,
        bool fullscreenD3d = false,
        bool borderless = false,
        bool mediaAwake = false,
        bool displayOff = false,
        double idleSeconds = 0,
        bool trackedBusy = false,
        bool internalPanel = true,
        bool trackedAlive = true) =>
        new(
            IsOnAcPower: ac,
            IsManuallyPaused: paused,
            FansUnlocked: fansUnlocked,
            CpuPowerUnlocked: cpuUnlocked,
            GpuTuningUnlocked: gpuUnlocked,
            OptimizerUnlocked: optUnlocked,
            CpuLoadPercent: cpuLoad,
            CpuTempC: cpuTemp,
            IsCpuTempValid: cpuTempValid,
            GpuTempC: gpuTemp,
            IsGpuTempValid: gpuTempValid,
            Gpu3DLoadPercent: gpuLoad,
            IsGpuLoadValid: gpuLoadValid,
            IsDgpuActive: dgpuActive,
            IsDgpuAsleep: dgpuAsleep,
            ForegroundProcessName: fgProc,
            ForegroundProcessId: fgPid,
            IsFullscreenD3D: fullscreenD3d,
            IsBorderlessFullscreen: borderless,
            IsMediaOrDisplayAwake: mediaAwake,
            IsDisplayOff: displayOff,
            UserIdleSeconds: idleSeconds,
            IsTrackedProcessAliveAndBusy: trackedBusy,
            IsInternalPanelTarget: internalPanel,
            IsTrackedProcessAlive: trackedAlive);

    [Fact]
    public void UnpluggingAt84CDuringGaming_DropsPowerToStudy_KeepsHighCoolingThermalFanFloor()
    {
        var state = new SmartAutoEngineState();
        // Enter Gaming on AC with GPU at 84°C sustained for exact 6s before unplug -> boost active.
        _ = SmartAutoV2Evaluator.Evaluate(Snap(ac: true, fgProc: "cod.exe", fgPid: 4242, cpuTemp: 78, gpuTemp: 84, gpuLoad: 70, dgpuActive: true), state, T0);
        var beforeBoost = SmartAutoV2Evaluator.Evaluate(Snap(ac: true, fgProc: "cod.exe", fgPid: 4242, cpuTemp: 78, gpuTemp: 84, gpuLoad: 70, dgpuActive: true), state, T0.AddSeconds(5));
        Assert.False(state.IsGpuThermalBoostActive);
        Assert.Equal(SmartAutoFanFloor.Silent, beforeBoost.ThermalFloorFan);

        var gaming = SmartAutoV2Evaluator.Evaluate(Snap(ac: true, fgProc: "cod.exe", fgPid: 4242, cpuTemp: 78, gpuTemp: 84, gpuLoad: 70, dgpuActive: true), state, T0.AddSeconds(6));
        Assert.Equal(AdaptiveTier.Gaming, gaming.PowerTier);
        Assert.True(state.IsGpuThermalBoostActive);
        Assert.Equal(SmartAutoFanFloor.HighCooling, gaming.ThermalFloorFan);

        // Unplug charger while still 84°C -> PowerTier drops to Study immediately, boost MUST remain (>= HighCooling, never Silent!)
        var dc = SmartAutoV2Evaluator.Evaluate(Snap(ac: false, fgProc: "cod.exe", fgPid: 4242, cpuTemp: 78, gpuTemp: 84, gpuLoad: 70, dgpuActive: true), state, T0.AddSeconds(7));
        Assert.Equal(AdaptiveTier.Study, dc.PowerTier);
        Assert.Equal(SmartAutoFanFloor.Silent, dc.TierFan);
        Assert.True(state.IsGpuThermalBoostActive);
        Assert.Equal(SmartAutoFanFloor.HighCooling, dc.ThermalFloorFan);
        Assert.True(dc.EffectiveFan >= SmartAutoFanFloor.HighCooling);
        Assert.NotEqual(SmartAutoFanFloor.Silent, dc.EffectiveFan);

        // After charger debounce, boost still remains.
        var dcDebounced = SmartAutoV2Evaluator.Evaluate(Snap(ac: false, fgProc: "cod.exe", fgPid: 4242, cpuTemp: 78, gpuTemp: 84, gpuLoad: 70, dgpuActive: true), state, T0.AddSeconds(11));
        Assert.True(state.IsGpuThermalBoostActive);
        Assert.Equal(SmartAutoFanFloor.HighCooling, dcDebounced.EffectiveFan);
    }

    [Fact]
    public void AltTabFromActiveGame_HoldsTierWhilePidAliveAndBusy_StepsDown30sAfterBusyStops()
    {
        var state = new SmartAutoEngineState();
        // Match game in foreground
        _ = SmartAutoV2Evaluator.Evaluate(Snap(fgProc: "valorant.exe", fgPid: 9001, cpuLoad: 40, gpuLoad: 60, dgpuActive: true), state, T0);
        var inGame = SmartAutoV2Evaluator.Evaluate(Snap(fgProc: "valorant.exe", fgPid: 9001, cpuLoad: 40, gpuLoad: 60, dgpuActive: true), state, T0.AddSeconds(4));
        Assert.Equal(AdaptiveTier.Gaming, inGame.PowerTier);

        // Alt-Tab to Chrome while PID 9001 stays alive & busy -> holds Gaming indefinitely
        var heldBusy = SmartAutoV2Evaluator.Evaluate(Snap(fgProc: "chrome.exe", fgPid: 1111, cpuLoad: 12, trackedBusy: true), state, T0.AddSeconds(100));
        Assert.Equal(AdaptiveTier.Gaming, heldBusy.PowerTier);

        // PID stops being busy -> starts 30s grace timer
        var graceStart = SmartAutoV2Evaluator.Evaluate(Snap(fgProc: "chrome.exe", fgPid: 1111, cpuLoad: 10, trackedBusy: false), state, T0.AddSeconds(101));
        Assert.Equal(AdaptiveTier.Gaming, graceStart.PowerTier);
        var graceAt25 = SmartAutoV2Evaluator.Evaluate(Snap(fgProc: "chrome.exe", fgPid: 1111, cpuLoad: 10, trackedBusy: false), state, T0.AddSeconds(126));
        Assert.Equal(AdaptiveTier.Gaming, graceAt25.PowerTier);

        // After 30s grace expires, begins normal step-down cooldown and drops to Study
        _ = SmartAutoV2Evaluator.Evaluate(Snap(fgProc: "chrome.exe", fgPid: 1111, cpuLoad: 10, trackedBusy: false), state, T0.AddSeconds(132));
        Assert.Null(state.TrackedWorkloadPid);
        var steppedDown = SmartAutoV2Evaluator.Evaluate(Snap(fgProc: "chrome.exe", fgPid: 1111, cpuLoad: 10, trackedBusy: false), state, T0.AddSeconds(160));
        Assert.Equal(AdaptiveTier.Study, steppedDown.PowerTier);
    }

    [Fact]
    public void PausedForegroundGameFor6Minutes_BlocksIdleDropToStudy()
    {
        var state = new SmartAutoEngineState();
        _ = SmartAutoV2Evaluator.Evaluate(Snap(fgProc: "eldenring.exe", fgPid: 7777, cpuLoad: 5, gpuLoad: 5, dgpuActive: true), state, T0);
        var active = SmartAutoV2Evaluator.Evaluate(Snap(fgProc: "eldenring.exe", fgPid: 7777, cpuLoad: 5, gpuLoad: 5, dgpuActive: true), state, T0.AddSeconds(4));
        Assert.Equal(AdaptiveTier.Gaming, active.PowerTier);

        // 6 minutes (360s) zero input while paused game stays foreground -> MUST stay Gaming
        var paused6m = SmartAutoV2Evaluator.Evaluate(
            Snap(fgProc: "eldenring.exe", fgPid: 7777, cpuLoad: 5, gpuLoad: 5, dgpuActive: true, idleSeconds: 360),
            state,
            T0.AddSeconds(364));
        Assert.Equal(AdaptiveTier.Gaming, paused6m.PowerTier);
    }

    [Fact]
    public void UnknownAppAt85PercentDgpuLoad_ClassifiesAsEditingNeverGaming()
    {
        var state = new SmartAutoEngineState();
        for (var i = 0; i < 6; i++)
            _ = SmartAutoV2Evaluator.Evaluate(Snap(fgProc: "customcuda.exe", fgPid: 555, cpuLoad: 20, gpuLoad: 85, dgpuActive: true), state, T0.AddSeconds(i));

        var decision = SmartAutoV2Evaluator.Evaluate(Snap(fgProc: "customcuda.exe", fgPid: 555, cpuLoad: 20, gpuLoad: 85, dgpuActive: true), state, T0.AddSeconds(15));
        Assert.Equal(AdaptiveTier.Editing, decision.PowerTier);
        Assert.NotEqual(AdaptiveTier.Gaming, decision.PowerTier);
    }

    [Fact]
    public void StaleOrMissingSensors_NeverCoercedToZero_FallsBackToFirmwareAuto()
    {
        var state = new SmartAutoEngineState();
        var decision = SmartAutoV2Evaluator.Evaluate(
            Snap(
                cpuLoad: null,
                cpuTemp: null, cpuTempValid: false,
                gpuTemp: null, gpuTempValid: false,
                gpuLoad: null, gpuLoadValid: false,
                dgpuActive: true),
            state,
            T0);

        Assert.True(decision.SensorsStale);
        Assert.Equal(SmartAutoFanFloor.FirmwareAuto, decision.EffectiveFan);
        Assert.NotEqual(SmartAutoFanFloor.Silent, decision.EffectiveFan);
        Assert.False(state.IsCpuThermalBoostActive);
        Assert.False(state.IsGpuThermalBoostActive);
    }

    [Fact]
    public void ThermalAndCooldownHysteresis_FollowExactEnterAndExitThresholds()
    {
        var state = new SmartAutoEngineState();

        // CPU >= 85°C for 6s activates HighCooling thermal floor
        _ = SmartAutoV2Evaluator.Evaluate(Snap(cpuTemp: 86, gpuTemp: 55), state, T0);
        var before6 = SmartAutoV2Evaluator.Evaluate(Snap(cpuTemp: 86, gpuTemp: 55), state, T0.AddSeconds(5));
        Assert.False(state.IsCpuThermalBoostActive);
        Assert.Equal(SmartAutoFanFloor.Silent, before6.ThermalFloorFan);

        var boosted = SmartAutoV2Evaluator.Evaluate(Snap(cpuTemp: 86, gpuTemp: 55), state, T0.AddSeconds(6));
        Assert.True(state.IsCpuThermalBoostActive);
        Assert.Equal(SmartAutoFanFloor.HighCooling, boosted.ThermalFloorFan);
        Assert.Equal(AdaptiveTier.Study, boosted.PowerTier); // Never raises PL1/PL2 due to heat!

        // 78°C stays boosted (between 75°C and 85°C)
        var stillBoosted = SmartAutoV2Evaluator.Evaluate(Snap(cpuTemp: 78, gpuTemp: 55), state, T0.AddSeconds(40));
        Assert.True(state.IsCpuThermalBoostActive);
        Assert.Equal(SmartAutoFanFloor.HighCooling, stillBoosted.ThermalFloorFan);

        // < 75°C must hold 15s before exiting
        _ = SmartAutoV2Evaluator.Evaluate(Snap(cpuTemp: 73, gpuTemp: 55), state, T0.AddSeconds(41));
        Assert.True(state.IsCpuThermalBoostActive);
        _ = SmartAutoV2Evaluator.Evaluate(Snap(cpuTemp: 73, gpuTemp: 55), state, T0.AddSeconds(55));
        Assert.True(state.IsCpuThermalBoostActive);
        var cpuReleased = SmartAutoV2Evaluator.Evaluate(Snap(cpuTemp: 73, gpuTemp: 55), state, T0.AddSeconds(56));
        Assert.False(state.IsCpuThermalBoostActive);
        Assert.Equal(SmartAutoFanFloor.Silent, cpuReleased.ThermalFloorFan);

        // GPU >= 80°C for 6s activates boost; exits only after 15s < 72°C
        _ = SmartAutoV2Evaluator.Evaluate(Snap(cpuTemp: 55, gpuTemp: 81), state, T0.AddSeconds(60));
        _ = SmartAutoV2Evaluator.Evaluate(Snap(cpuTemp: 55, gpuTemp: 81), state, T0.AddSeconds(66));
        Assert.True(state.IsGpuThermalBoostActive);
        _ = SmartAutoV2Evaluator.Evaluate(Snap(cpuTemp: 55, gpuTemp: 73), state, T0.AddSeconds(90));
        Assert.True(state.IsGpuThermalBoostActive);
        _ = SmartAutoV2Evaluator.Evaluate(Snap(cpuTemp: 55, gpuTemp: 70), state, T0.AddSeconds(91));
        Assert.True(state.IsGpuThermalBoostActive);
        _ = SmartAutoV2Evaluator.Evaluate(Snap(cpuTemp: 55, gpuTemp: 70), state, T0.AddSeconds(106));
        Assert.False(state.IsGpuThermalBoostActive);

        // Cooldown floor holds >= Balanced after stepping down from Editing at >= 72°C until < 70°C for 15s
        state.Reset();
        state.CurrentTier = AdaptiveTier.Editing;
        state.IsCooldownFloorActive = true;
        var heldCooldown = SmartAutoV2Evaluator.Evaluate(Snap(cpuLoad: 5, cpuTemp: 72, gpuTemp: 50), state, T0.AddSeconds(200));
        Assert.Equal(SmartAutoFanFloor.Balanced, heldCooldown.CooldownFloorFan);
        _ = SmartAutoV2Evaluator.Evaluate(Snap(cpuLoad: 5, cpuTemp: 68, gpuTemp: 50), state, T0.AddSeconds(201));
        Assert.True(state.IsCooldownFloorActive);
        _ = SmartAutoV2Evaluator.Evaluate(Snap(cpuLoad: 5, cpuTemp: 68, gpuTemp: 50), state, T0.AddSeconds(216));
        Assert.False(state.IsCooldownFloorActive);
    }

    [Fact]
    public void FanCurves_AreStrictlyMonotonicAcrossSilentBalancedHighCoolingGaming()
    {
        var anchor = FanCurveProfile.Default;
        var silent = SmartAutoV2Evaluator.BuildMonotonicCurveForFloor(SmartAutoFanFloor.Silent, anchor);
        var balanced = SmartAutoV2Evaluator.BuildMonotonicCurveForFloor(SmartAutoFanFloor.Balanced, anchor);
        var highCooling = SmartAutoV2Evaluator.BuildMonotonicCurveForFloor(SmartAutoFanFloor.HighCooling, anchor);
        var gaming = SmartAutoV2Evaluator.BuildMonotonicCurveForFloor(SmartAutoFanFloor.Gaming, anchor);

        Assert.True(Clv0001FanControlPacketBuilder.ValidateCurve(silent, out _));
        Assert.True(Clv0001FanControlPacketBuilder.ValidateCurve(balanced, out _));
        Assert.True(Clv0001FanControlPacketBuilder.ValidateCurve(highCooling, out _));
        Assert.True(Clv0001FanControlPacketBuilder.ValidateCurve(gaming, out _));

        Assert.True(silent.D1 < balanced.D1 && balanced.D1 < highCooling.D1 && highCooling.D1 < gaming.D1);
        Assert.True(silent.D2 < balanced.D2 && balanced.D2 < highCooling.D2 && highCooling.D2 < gaming.D2);
        Assert.True((int)SmartAutoFanFloor.Silent < (int)SmartAutoFanFloor.Balanced);
        Assert.True((int)SmartAutoFanFloor.Balanced < (int)SmartAutoFanFloor.HighCooling);
        Assert.True((int)SmartAutoFanFloor.HighCooling < (int)SmartAutoFanFloor.Gaming);
    }

    [Fact]
    public async Task BoundedApplyQueue_DropOldestCoalescesRapidTransitionsAndRespectsManualPause()
    {
        var firstEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseFirst = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var secondApplied = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var appliedTiers = new List<AdaptiveTier>();
        using var paused = new ManualResetEventSlim(false);
        var firstBlocked = false;

        AdaptiveTier[] SnapshotApplied()
        {
            lock (appliedTiers)
                return [.. appliedTiers];
        }

        using var queue = new SmartAutoApplyQueue(
            applyHandler: async (req, _) =>
            {
                if (!firstBlocked)
                {
                    firstBlocked = true;
                    firstEntered.TrySetResult();
                    await releaseFirst.Task;
                }

                int count;
                lock (appliedTiers)
                {
                    appliedTiers.Add(req.Decision.PowerTier);
                    count = appliedTiers.Count;
                }

                if (count >= 2)
                    secondApplied.TrySetResult();
            },
            isManuallyPaused: () => paused.IsSet);

        SmartAutoApplyRequest MakeReq(AdaptiveTier tier) =>
            new(
                new SmartAutoDecision(
                    tier, SmartAutoV2Evaluator.GetTierFanFloor(tier), SmartAutoV2Evaluator.GetTierFanFloor(tier),
                    SmartAutoFanFloor.Silent, SmartAutoFanFloor.Silent, true, false,
                    AdaptiveTier.Study, SmartAutoFanFloor.Silent, false, null,
                    true, true, true, true, false, false, tier.ToString()),
                Snap(),
                DateTimeOffset.UtcNow);

        // First occupies consumer; rapid burst overwrites buffered slot with Gaming (DropOldest drops Entertainment/Editing!)
        Assert.True(queue.Enqueue(MakeReq(AdaptiveTier.Study)));
        await firstEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True(queue.Enqueue(MakeReq(AdaptiveTier.Entertainment)));
        Assert.True(queue.Enqueue(MakeReq(AdaptiveTier.Editing)));
        Assert.True(queue.Enqueue(MakeReq(AdaptiveTier.Gaming)));

        releaseFirst.TrySetResult();
        await secondApplied.Task.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Equal([AdaptiveTier.Study, AdaptiveTier.Gaming], SnapshotApplied());

        // When manually paused, queued requests are skipped.
        paused.Set();
        Assert.True(queue.Enqueue(MakeReq(AdaptiveTier.Editing)));

        var sw = System.Diagnostics.Stopwatch.StartNew();
        while (queue.SkippedPausedCount < 1 && sw.Elapsed < TimeSpan.FromSeconds(5))
            await Task.Delay(15);

        Assert.Equal(1, queue.SkippedPausedCount);
        Assert.Equal([AdaptiveTier.Study, AdaptiveTier.Gaming], SnapshotApplied());
    }

    [Fact]
    public void DgpuPowerStateAndBorderlessStyleChecks_BehaveAsSpecified()
    {
        // CM_POWER_DATA: [0..3]=PD_Size (56), [4..7]=PD_MostRecentPowerState (1=D0, 4=D3)
        var d0 = new byte[12];
        BinaryPrimitives.WriteUInt32LittleEndian(d0.AsSpan(0, 4), 56);
        BinaryPrimitives.WriteInt32LittleEndian(d0.AsSpan(4, 4), 1);
        Assert.Equal(DgpuPowerState.AwakeD0, CfgMgr32DgpuPowerStateMonitor.ParseDevicePowerState(d0));

        var d3 = new byte[12];
        BinaryPrimitives.WriteUInt32LittleEndian(d3.AsSpan(0, 4), 56);
        BinaryPrimitives.WriteInt32LittleEndian(d3.AsSpan(4, 4), 4);
        Assert.Equal(DgpuPowerState.AsleepD3, CfgMgr32DgpuPowerStateMonitor.ParseDevicePowerState(d3));

        // Reject captioned maximized window (WS_CAPTION) and cloaked windows
        Assert.False(Win32SystemActivityMonitor.IsBorderlessFullscreenCandidate(
            0, 0, 1920, 1080, 0, 0, 1920, 1080, "Chrome_WidgetWin_1", Win32SystemActivityMonitor.WsCaption, isCloaked: false));
        Assert.False(Win32SystemActivityMonitor.IsBorderlessFullscreenCandidate(
            0, 0, 1920, 1080, 0, 0, 1920, 1080, "GameWnd", windowStyle: 0, isCloaked: true));
        Assert.True(Win32SystemActivityMonitor.IsBorderlessFullscreenCandidate(
            0, 0, 1920, 1080, 0, 0, 1920, 1080, "UnrealWindow", windowStyle: 0, isCloaked: false));

        // Internal panel detector distinguishes eDP/LVDS/Internal from HDMI
        Assert.True(InternalDisplayDetector.IsInternalOutputTechnology(0x80000000));
        Assert.True(InternalDisplayDetector.IsInternalOutputTechnology(11));
        Assert.False(InternalDisplayDetector.IsInternalOutputTechnology(5)); // HDMI
    }

    [Fact]
    public void GpuAsleepIsValid_NoGpuThermalFloor_NoStaleFallback_AndPartialStaleRule()
    {
        // 1. GPU Asleep with valid CPU at 55°C -> NOT stale, no GPU thermal floor, normal Silent fan floor.
        var state = new SmartAutoEngineState { IsGpuThermalBoostActive = true };
        var asleepDecision = SmartAutoV2Evaluator.Evaluate(
            Snap(cpuTemp: 55, cpuTempValid: true, gpuTemp: null, gpuTempValid: false, dgpuActive: false, dgpuAsleep: true),
            state,
            T0);
        Assert.False(asleepDecision.SensorsStale);
        Assert.False(state.IsGpuThermalBoostActive);
        Assert.Equal(SmartAutoFanFloor.Silent, asleepDecision.ThermalFloorFan);
        Assert.Equal(SmartAutoFanFloor.Silent, asleepDecision.EffectiveFan);

        // 2. GPU awake & stale + valid CPU at 55°C (no boost required) -> EC Auto (FirmwareAuto).
        var awakeStaleNoBoost = SmartAutoV2Evaluator.Evaluate(
            Snap(cpuTemp: 55, cpuTempValid: true, gpuTemp: null, gpuTempValid: false, dgpuActive: true, dgpuAsleep: false),
            new SmartAutoEngineState(),
            T0);
        Assert.True(awakeStaleNoBoost.SensorsStale);
        Assert.Equal(SmartAutoFanFloor.FirmwareAuto, awakeStaleNoBoost.EffectiveFan);

        // 3. GPU awake & stale + valid CPU boosted (86°C for 6s) -> KEEP the boost!
        var partialBoostState = new SmartAutoEngineState();
        _ = SmartAutoV2Evaluator.Evaluate(
            Snap(cpuTemp: 86, cpuTempValid: true, gpuTemp: null, gpuTempValid: false, dgpuActive: true, dgpuAsleep: false),
            partialBoostState,
            T0);
        var keepBoost = SmartAutoV2Evaluator.Evaluate(
            Snap(cpuTemp: 86, cpuTempValid: true, gpuTemp: null, gpuTempValid: false, dgpuActive: true, dgpuAsleep: false),
            partialBoostState,
            T0.AddSeconds(6));
        Assert.True(keepBoost.SensorsStale);
        Assert.Equal(SmartAutoFanFloor.HighCooling, keepBoost.EffectiveFan);

        // 4. FirmwareAuto is excluded from Max() ordering.
        Assert.Equal(SmartAutoFanFloor.Silent, SmartAutoV2Evaluator.MaxFanFloor(SmartAutoFanFloor.FirmwareAuto, SmartAutoFanFloor.Silent));
        Assert.Equal(SmartAutoFanFloor.Balanced, SmartAutoV2Evaluator.MaxFanFloor(SmartAutoFanFloor.FirmwareAuto, SmartAutoFanFloor.Balanced));
    }

    [Fact]
    public void DcNvmlPolicy_TotalCpuBusyThreshold_AndDeferredFullscreenGame60Hz()
    {
        // DC NVML gate: only poll on DC when matched Gaming process is running.
        Assert.True(G6ControlCenter.ViewModels.MainViewModel.ShouldPollNvmlOnBattery(isOnBattery: false, isMatchedGameRunning: false));
        Assert.False(G6ControlCenter.ViewModels.MainViewModel.ShouldPollNvmlOnBattery(isOnBattery: true, isMatchedGameRunning: false));
        Assert.True(G6ControlCenter.ViewModels.MainViewModel.ShouldPollNvmlOnBattery(isOnBattery: true, isMatchedGameRunning: true));

        // Busy threshold: >= 10% of total CPU (cpuDelta / (wallDelta * cores))
        Assert.True(Win32ForegroundAppMonitor.IsTotalCpuBusy(cpuDeltaMs: 1600, wallDeltaMs: 1000, processorCount: 16));
        Assert.False(Win32ForegroundAppMonitor.IsTotalCpuBusy(cpuDeltaMs: 1200, wallDeltaMs: 1000, processorCount: 16));

        // Alt-Tab busy on AC via dGPU >= 20% holds tier while PID is alive; dead PID starts 30s grace.
        var busyState = new SmartAutoEngineState();
        _ = SmartAutoV2Evaluator.Evaluate(Snap(fgProc: "cod.exe", fgPid: 8000, gpuLoad: 55, dgpuActive: true), busyState, T0);
        _ = SmartAutoV2Evaluator.Evaluate(Snap(fgProc: "cod.exe", fgPid: 8000, gpuLoad: 55, dgpuActive: true), busyState, T0.AddSeconds(4));
        Assert.Equal(AdaptiveTier.Gaming, busyState.CurrentTier);

        var heldByGpu = SmartAutoV2Evaluator.Evaluate(
            Snap(fgProc: "chrome.exe", fgPid: 1000, cpuLoad: 8, gpuLoad: 30, dgpuActive: true, trackedBusy: false, trackedAlive: true),
            busyState,
            T0.AddSeconds(40));
        Assert.Equal(AdaptiveTier.Gaming, heldByGpu.PowerTier);
        Assert.Null(busyState.TrackedWorkloadIdleSinceUtc);

        _ = SmartAutoV2Evaluator.Evaluate(
            Snap(fgProc: "chrome.exe", fgPid: 1000, cpuLoad: 8, gpuLoad: 30, dgpuActive: true, trackedBusy: false, trackedAlive: false),
            busyState,
            T0.AddSeconds(41));
        Assert.NotNull(busyState.TrackedWorkloadIdleSinceUtc);

        // Unplug during fullscreen game defers 60 Hz until fullscreen ends or game exits.
        var hzState = new SmartAutoEngineState();
        _ = SmartAutoV2Evaluator.Evaluate(Snap(ac: true, fgProc: "cod.exe", fgPid: 500, fullscreenD3d: true, gpuLoad: 60, dgpuActive: true), hzState, T0);
        _ = SmartAutoV2Evaluator.Evaluate(Snap(ac: true, fgProc: "cod.exe", fgPid: 500, fullscreenD3d: true, gpuLoad: 60, dgpuActive: true), hzState, T0.AddSeconds(4));
        // Unplug + debounce (3s >= 2.5s) while fullscreen game is active -> deferred!
        _ = SmartAutoV2Evaluator.Evaluate(Snap(ac: false, fgProc: "cod.exe", fgPid: 500, fullscreenD3d: true, gpuLoad: 60, dgpuActive: true), hzState, T0.AddSeconds(5));
        var deferred = SmartAutoV2Evaluator.Evaluate(Snap(ac: false, fgProc: "cod.exe", fgPid: 500, fullscreenD3d: true, gpuLoad: 60, dgpuActive: true), hzState, T0.AddSeconds(8));
        Assert.False(deferred.ShouldSwitchRefreshRate);
        Assert.True(hzState.IsRefresh60DeferredForFullscreenGame);

        // Game loses fullscreen / exits on DC -> deferred 60 Hz fires immediately!
        var released = SmartAutoV2Evaluator.Evaluate(Snap(ac: false, fgProc: "explorer.exe", fgPid: 1200, fullscreenD3d: false, gpuLoad: 0, dgpuActive: false), hzState, T0.AddSeconds(9));
        Assert.True(released.ShouldSwitchRefreshRate);
        Assert.Equal(60u, released.TargetRefreshRateHz);
        Assert.False(hzState.IsRefresh60DeferredForFullscreenGame);

        // If AC returns before leaving fullscreen game, deferral cancels with zero Hz flicker.
        _ = SmartAutoV2Evaluator.Evaluate(Snap(ac: true, fgProc: "cod.exe", fgPid: 500, fullscreenD3d: true, gpuLoad: 60, dgpuActive: true), hzState, T0.AddSeconds(10));
        _ = SmartAutoV2Evaluator.Evaluate(Snap(ac: true, fgProc: "cod.exe", fgPid: 500, fullscreenD3d: true, gpuLoad: 60, dgpuActive: true), hzState, T0.AddSeconds(13));
        _ = SmartAutoV2Evaluator.Evaluate(Snap(ac: false, fgProc: "cod.exe", fgPid: 500, fullscreenD3d: true, gpuLoad: 60, dgpuActive: true), hzState, T0.AddSeconds(14));
        _ = SmartAutoV2Evaluator.Evaluate(Snap(ac: false, fgProc: "cod.exe", fgPid: 500, fullscreenD3d: true, gpuLoad: 60, dgpuActive: true), hzState, T0.AddSeconds(17));
        Assert.True(hzState.IsRefresh60DeferredForFullscreenGame);
        var replugged = SmartAutoV2Evaluator.Evaluate(Snap(ac: true, fgProc: "cod.exe", fgPid: 500, fullscreenD3d: true, gpuLoad: 60, dgpuActive: true), hzState, T0.AddSeconds(18));
        Assert.False(replugged.ShouldSwitchRefreshRate);
        Assert.False(hzState.IsRefresh60DeferredForFullscreenGame);
    }

    [Fact]
    public async Task BoundedApplyQueue_SharesSemaphoreSlim_AndStopAndWaitHonorsTimeout()
    {
        using var sharedGate = new SemaphoreSlim(1, 1);
        await sharedGate.WaitAsync(); // Simulate manual write / exit revert holding the shared lock.

        var applied = 0;
        using var queue = new SmartAutoApplyQueue(
            applyHandler: (_, _) => { Interlocked.Increment(ref applied); return Task.CompletedTask; },
            isManuallyPaused: () => false,
            sharedWriteGate: sharedGate);

        Assert.True(queue.Enqueue(new SmartAutoApplyRequest(
            new SmartAutoDecision(AdaptiveTier.Gaming, SmartAutoFanFloor.Gaming, SmartAutoFanFloor.Gaming,
                SmartAutoFanFloor.Silent, SmartAutoFanFloor.Silent, true, false,
                AdaptiveTier.Study, SmartAutoFanFloor.Silent, false, null,
                true, true, true, true, false, false, "test"),
            Snap(),
            DateTimeOffset.UtcNow)));

        await Task.Delay(60);
        Assert.Equal(0, applied); // Blocked cleanly behind the shared SemaphoreSlim!

        sharedGate.Release();
        await Task.Delay(80);
        Assert.Equal(1, applied);

        Assert.True(await queue.StopAndWaitAsync(TimeSpan.FromMilliseconds(500)));
        Assert.False(queue.Enqueue(new SmartAutoApplyRequest(
            new SmartAutoDecision(AdaptiveTier.Study, SmartAutoFanFloor.Silent, SmartAutoFanFloor.Silent,
                SmartAutoFanFloor.Silent, SmartAutoFanFloor.Silent, true, false,
                AdaptiveTier.Gaming, SmartAutoFanFloor.Gaming, false, null,
                true, true, true, true, false, false, "after-stop"),
            Snap(),
            DateTimeOffset.UtcNow)));
    }

    [Fact]
    public async Task StaleSensorTierTransition_KeepsFirmwareAutoAndSkipsTierFanPreset()
    {
        var state = new SmartAutoEngineState { CurrentTier = AdaptiveTier.Gaming };
        var decision = SmartAutoV2Evaluator.Evaluate(
            Snap(ac: false, cpuTemp: null, cpuTempValid: false, gpuTemp: null, gpuTempValid: false, dgpuActive: true, dgpuAsleep: false),
            state,
            T0);

        Assert.True(decision.IsTierTransition);
        Assert.Equal(AdaptiveTier.Study, decision.PowerTier);
        Assert.True(decision.SensorsStale);
        Assert.Equal(SmartAutoFanFloor.FirmwareAuto, decision.EffectiveFan);

        // Verify ApplyMasterProfileAsync(..., skipFanControl: true) skips applying the tier's fan preset.
        using var main = new G6ControlCenter.ViewModels.MainViewModel();
        var originalPreset = main.FanControl.SelectedPreset;
        var result = await main.ApplyMasterProfileAsync(
            MasterProfileKind.Study,
            isManualOverride: false,
            includeRefreshRate: false,
            skipFanControl: true);

        Assert.DoesNotContain(result.Applied, a => a.StartsWith("Fan '", StringComparison.Ordinal));
        Assert.DoesNotContain("Fans", result.Skipped);
        Assert.Equal(originalPreset, main.FanControl.SelectedPreset);
    }
}
