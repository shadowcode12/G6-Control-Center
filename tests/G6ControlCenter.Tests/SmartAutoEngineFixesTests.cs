using G6ControlCenter.Models;
using G6ControlCenter.Services;

namespace G6ControlCenter.Tests;

public sealed class SmartAutoEngineFixesTests
{
    private static readonly DateTimeOffset T0 = new(2026, 12, 28, 0, 30, 0, TimeSpan.Zero);

    [Fact]
    public void ThermalEscalation_At82COrHigher_BoostsFansOnlyWithoutRaisingTierOrPowerLimits()
    {
        var engine = new AdaptivePerformanceEngine();
        // Baseline on AC in Study (low CPU load)
        _ = engine.Evaluate(new AdaptiveTelemetrySnapshot(true, 12, 0, false, "", T0, MaxTempC: 58));
        Assert.Equal(AdaptiveTier.Study, engine.CurrentAppliedTier);

        // Hold >= 82°C for 6 seconds -> fan-only cooling boost, tier stays Study (never raises PL1/PL2 to Editing!)
        _ = engine.Evaluate(new AdaptiveTelemetrySnapshot(true, 12, 0, false, "", T0.AddSeconds(1), MaxTempC: 84));
        var beforeDwell = engine.Evaluate(new AdaptiveTelemetrySnapshot(true, 12, 0, false, "", T0.AddSeconds(6), MaxTempC: 86));
        Assert.False(beforeDwell.BoostFanCoolingOnly);
        Assert.Equal(AdaptiveTier.Study, beforeDwell.Tier);

        var escalated = engine.Evaluate(new AdaptiveTelemetrySnapshot(true, 12, 0, false, "", T0.AddSeconds(7), MaxTempC: 86));
        Assert.True(engine.IsThermalGuardrailActive);
        Assert.True(escalated.BoostFanCoolingOnly);
        Assert.True(escalated.IsFanCoolingTransition);
        Assert.False(escalated.IsTransition);
        Assert.Equal(AdaptiveTier.Study, escalated.Tier);

        // Subsequent tick at 70°C keeps fan boost latched (must drop < 65°C for 15s)
        var heldWarm = engine.Evaluate(new AdaptiveTelemetrySnapshot(true, 12, 0, false, "", T0.AddSeconds(20), MaxTempC: 70));
        Assert.True(heldWarm.BoostFanCoolingOnly);
        Assert.False(heldWarm.IsFanCoolingTransition);
        Assert.Equal(AdaptiveTier.Study, heldWarm.Tier);

        // Brief 10s below 65°C still holds fans boosted
        _ = engine.Evaluate(new AdaptiveTelemetrySnapshot(true, 12, 0, false, "", T0.AddSeconds(21), MaxTempC: 62));
        var heldCoolShort = engine.Evaluate(new AdaptiveTelemetrySnapshot(true, 12, 0, false, "", T0.AddSeconds(31), MaxTempC: 62));
        Assert.True(heldCoolShort.BoostFanCoolingOnly);

        // Full 15s below 65°C steps fans back down cleanly
        var cooled = engine.Evaluate(new AdaptiveTelemetrySnapshot(true, 12, 0, false, "", T0.AddSeconds(36), MaxTempC: 62));
        Assert.False(engine.IsThermalGuardrailActive);
        Assert.False(cooled.BoostFanCoolingOnly);
        Assert.True(cooled.IsFanCoolingTransition);
        Assert.Equal(AdaptiveTier.Study, cooled.Tier);
    }

    [Fact]
    public void BorderlessFullscreen_RoutesByDgpuLoadThreshold20Percent()
    {
        // Borderless fullscreen with active dGPU >= 20% -> Gaming
        var gameEngine = new AdaptivePerformanceEngine();
        _ = gameEngine.Evaluate(new AdaptiveTelemetrySnapshot(true, 30, 35, IsDgpuActive: true, "", T0, IsBorderlessFullscreen: true));
        var gameDecision = gameEngine.Evaluate(new AdaptiveTelemetrySnapshot(true, 30, 35, IsDgpuActive: true, "", T0.AddSeconds(4), IsBorderlessFullscreen: true));
        Assert.True(gameDecision.IsTransition);
        Assert.Equal(AdaptiveTier.Gaming, gameDecision.Tier);
        Assert.Contains("Borderless fullscreen game", gameDecision.Reason, StringComparison.Ordinal);

        // Borderless fullscreen with low dGPU < 20% (e.g. browser/video on iGPU or idle dGPU) -> Entertainment
        var videoEngine = new AdaptivePerformanceEngine();
        _ = videoEngine.Evaluate(new AdaptiveTelemetrySnapshot(true, 15, 10, IsDgpuActive: true, "", T0, IsBorderlessFullscreen: true));
        var videoDecision = videoEngine.Evaluate(new AdaptiveTelemetrySnapshot(true, 15, 10, IsDgpuActive: true, "", T0.AddSeconds(7), IsBorderlessFullscreen: true));
        Assert.True(videoDecision.IsTransition);
        Assert.Equal(AdaptiveTier.Entertainment, videoDecision.Tier);
        Assert.Contains("Borderless fullscreen video", videoDecision.Reason, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(0, 0, 1920, 1080, 0, 0, 1920, 1080, "UnrealWindow", true)]
    [InlineData(0, 0, 1920, 1040, 0, 0, 1920, 1080, "Chrome_WidgetWin_1", false)]
    [InlineData(0, 0, 1920, 1080, 0, 0, 1920, 1080, "Progman", false)]
    [InlineData(0, 0, 1920, 1080, 0, 0, 1920, 1080, "WorkerW", false)]
    [InlineData(0, 0, 1920, 1080, 0, 0, 1920, 1080, "Shell_TrayWnd", false)]
    [InlineData(0, 0, 1920, 1080, 0, 0, 0, 0, "GameClass", false)]
    public void Win32SystemActivityMonitor_IsWindowCoveringMonitor_IgnoresShellAndPartialWindows(
        int wl, int wt, int wr, int wb,
        int ml, int mt, int mr, int mb,
        string className,
        bool expected)
    {
        Assert.Equal(expected, Win32SystemActivityMonitor.IsWindowCoveringMonitor(wl, wt, wr, wb, ml, mt, mr, mb, className));
    }

    [Fact]
    public void IdleEcoDrop_BlockedDuringMediaOrDisplayAwake_AllowedOnceInactive()
    {
        Assert.True(Win32SystemActivityMonitor.HasDisplayRequiredFlag(Win32SystemActivityMonitor.EsDisplayRequired));
        Assert.True(Win32SystemActivityMonitor.HasDisplayRequiredFlag(0x80000000u | Win32SystemActivityMonitor.EsDisplayRequired));
        Assert.False(Win32SystemActivityMonitor.HasDisplayRequiredFlag(0x80000001u));

        var engine = new AdaptivePerformanceEngine();
        // Enter Entertainment first
        _ = engine.Evaluate(new AdaptiveTelemetrySnapshot(true, 40, 0, false, "", T0));
        var ent = engine.Evaluate(new AdaptiveTelemetrySnapshot(true, 40, 0, false, "", T0.AddSeconds(7)));
        Assert.Equal(AdaptiveTier.Entertainment, ent.Tier);

        // Cool CPU load to 8% with 350s idle, but active video/display-awake -> MUST hold Entertainment!
        for (var i = 0; i < 8; i++)
            _ = engine.Evaluate(new AdaptiveTelemetrySnapshot(true, 8, 0, false, "", T0.AddSeconds(8 + i), UserIdleSeconds: 350, IsMediaOrDisplayAwake: true));

        var held = engine.Evaluate(new AdaptiveTelemetrySnapshot(true, 8, 0, false, "", T0.AddSeconds(45), UserIdleSeconds: 360, IsMediaOrDisplayAwake: true));
        Assert.Equal(AdaptiveTier.Entertainment, held.Tier);
        Assert.False(held.IsTransition);
        Assert.False(held.ShouldSwitchRefreshRate);
        Assert.Contains("Media / display-awake", held.Reason, StringComparison.Ordinal);

        // Media stops -> idle drop to Study is immediately allowed
        var dropped = engine.Evaluate(new AdaptiveTelemetrySnapshot(true, 8, 0, false, "", T0.AddSeconds(46), UserIdleSeconds: 361, IsMediaOrDisplayAwake: false));
        Assert.Equal(AdaptiveTier.Study, dropped.Tier);
        Assert.True(dropped.IsTransition);
        Assert.False(dropped.ShouldSwitchRefreshRate);
        Assert.Contains("Idle 5m+", dropped.Reason, StringComparison.Ordinal);
    }

    [Fact]
    public void TierTransitionLog_FormatsTimestampTiersReasonTempsLoadsAndPowerSource()
    {
        var log = AdaptivePerformanceEngine.FormatTierTransitionLog(
            T0,
            AdaptiveTier.Study,
            AdaptiveTier.Gaming,
            "Borderless fullscreen game (dGPU 52%)",
            cpuTempC: 71.4,
            gpuTempC: 64.2,
            cpuLoadPercent: 48,
            gpuLoadPercent: 52,
            isOnAcPower: true);

        Assert.Contains("2026-12-28T00:30:00", log, StringComparison.Ordinal);
        Assert.Contains("Study -> Gaming", log, StringComparison.Ordinal);
        Assert.Contains("Borderless fullscreen game (dGPU 52%)", log, StringComparison.Ordinal);
        Assert.Contains("CPU Temp: 71.4°C", log, StringComparison.Ordinal);
        Assert.Contains("GPU Temp: 64.2°C", log, StringComparison.Ordinal);
        Assert.Contains("CPU Load: 48%", log, StringComparison.Ordinal);
        Assert.Contains("GPU Load: 52%", log, StringComparison.Ordinal);
        Assert.Contains("Power: AC", log, StringComparison.Ordinal);
    }

    [Fact]
    public void WindowsPowerOverlay_VerifiesReturnCodeAndReadBack_LogsSingleNonSpammyWarningOnFailure()
    {
        var audit = new CapturingAuditLog();
        var plan = new FakePowerPlanBackend(WindowsPowerOverlayService.BalancedSchemeGuid);

        // 1. Non-zero return code logs only once across repeated calls
        var failing = new WindowsPowerOverlayService(plan, _ => 5u, () => null, audit);
        Assert.False(failing.ApplyOverlayForTier(AdaptiveTier.Gaming, isOnBattery: false));
        Assert.False(failing.ApplyOverlayForTier(AdaptiveTier.Study, isOnBattery: false));
        Assert.Single(audit.Entries);
        Assert.Contains("0x00000005", audit.Entries[0].ResultDetail, StringComparison.Ordinal);

        // 2. Mismatched read-back logs only once
        var audit2 = new CapturingAuditLog();
        var mismatch = new WindowsPowerOverlayService(
            plan,
            _ => 0u,
            () => WindowsPowerOverlayService.BalancedOverlayGuid,
            audit2);
        Assert.False(mismatch.ApplyOverlayForTier(AdaptiveTier.Gaming, isOnBattery: false));
        Assert.False(mismatch.ApplyOverlayForTier(AdaptiveTier.Study, isOnBattery: false));
        Assert.Single(audit2.Entries);
        Assert.Contains("mismatch", audit2.Entries[0].ResultDetail, StringComparison.OrdinalIgnoreCase);

        // 3. Matching read-back succeeds cleanly
        var audit3 = new CapturingAuditLog();
        var ok = new WindowsPowerOverlayService(
            plan,
            _ => 0u,
            () => WindowsPowerOverlayService.BestPerformanceGuid,
            audit3);
        Assert.True(ok.ApplyOverlayForTier(AdaptiveTier.Gaming, isOnBattery: false));
        Assert.Equal(WindowsPowerOverlayService.BestPerformanceGuid, ok.VerifiedOverlay);
        Assert.Empty(audit3.Entries);
    }

    private sealed class CapturingAuditLog : IControlAuditLog
    {
        public List<ControlAuditEntry> Entries { get; } = [];
        public string FilePath => "memory://audit";
        public void Write(ControlAuditEntry entry) => Entries.Add(entry);
        public IReadOnlyList<string> ReadRecent(int count) => Entries.TakeLast(count).Select(FileControlAuditLog.Format).ToArray();
    }

    private sealed class FakePowerPlanBackend(Guid initial) : IPowerPlanControlBackend
    {
        private Guid _active = initial;
        public IReadOnlyList<PowerPlan> EnumeratePowerPlans() => [new PowerPlan(WindowsPowerOverlayService.BalancedSchemeGuid, "Balanced")];
        public Guid GetActivePowerPlan() => _active;
        public void SetActivePowerPlan(Guid planId) => _active = planId;
    }
}
