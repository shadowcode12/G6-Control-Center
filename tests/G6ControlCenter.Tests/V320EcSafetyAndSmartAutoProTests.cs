using G6ControlCenter.Models;
using G6ControlCenter.Services;

namespace G6ControlCenter.Tests;

public sealed class V320EcSafetyAndSmartAutoProTests
{
    private static readonly DateTimeOffset T0 = new(2026, 12, 27, 10, 0, 0, TimeSpan.Zero);

    [Fact]
    public void KeyboardEngine_Enforces100MsMinimumCooldownBetweenWrites()
    {
        var clock = T0;
        var channel = new CountingKeyboardChannel();
        using var engine = new KeyboardLightingEngine(channel, new FakeAuditLog(), () => true, utcNow: () => clock);

        Assert.True(engine.TrySendFrameColor(new RgbColor(0, 0, 240), allZones: false));
        Assert.Equal(1, channel.WriteCount);

        // 50ms later (< 100ms cooldown) -> skipped even though RGB changed
        clock = clock.AddMilliseconds(50);
        Assert.False(engine.TrySendFrameColor(new RgbColor(240, 0, 0), allZones: false));
        Assert.Equal(1, channel.WriteCount);
        Assert.Equal(1, engine.WritesSkippedCount);

        // 100ms after first write -> allowed!
        clock = clock.AddMilliseconds(50);
        Assert.True(engine.TrySendFrameColor(new RgbColor(240, 0, 0), allZones: false));
        Assert.Equal(2, channel.WriteCount);
    }

    [Fact]
    public void KeyboardEngine_DropsAnimationFrameWhenEcBusSemaphoreIsBusy()
    {
        var clock = T0;
        using var ecLock = new SemaphoreSlim(1, 1);
        ecLock.Wait(); // Simulate Fan/Battery/Thermal IOCTL occupying EC bus

        var channel = new CountingKeyboardChannel();
        using var engine = new KeyboardLightingEngine(channel, new FakeAuditLog(), () => true, ecBusLock: ecLock, utcNow: () => clock);

        Assert.False(engine.TrySendFrameColor(new RgbColor(0, 240, 240), allZones: false));
        Assert.Equal(0, channel.WriteCount);
        Assert.Equal(1, engine.FramesDroppedEcBusy);

        ecLock.Release();
        clock = clock.AddMilliseconds(150);
        Assert.True(engine.TrySendFrameColor(new RgbColor(0, 240, 240), allZones: false));
        Assert.Equal(1, channel.WriteCount);
    }

    [Fact]
    public void KeyboardEngine_DisplayOffSuspendsWritesAndDisplayOnResumes()
    {
        var clock = T0;
        var channel = new CountingKeyboardChannel();
        using var engine = new KeyboardLightingEngine(channel, new FakeAuditLog(), () => true, utcNow: () => clock);

        engine.SetDisplayOn(false);
        Assert.True(engine.IsDisplayOffSuspended);
        Assert.True(engine.IsPaused);
        Assert.False(engine.TrySendFrameColor(new RgbColor(240, 120, 0), allZones: false));
        Assert.Equal(0, channel.WriteCount);
        Assert.Equal(1, engine.WritesSkippedCount);

        engine.SetDisplayOn(true);
        Assert.False(engine.IsDisplayOffSuspended);
        clock = clock.AddMilliseconds(150);
        Assert.True(engine.TrySendFrameColor(new RgbColor(240, 120, 0), allZones: false));
        Assert.Equal(1, channel.WriteCount);
    }

    [Fact]
    public void SmartAutoPro_FullscreenVideoOnIgpuRoutesToEntertainment_FullscreenGameTriggersGaming()
    {
        var igpuEngine = new AdaptivePerformanceEngine();
        _ = igpuEngine.Evaluate(new AdaptiveTelemetrySnapshot(true, 15, 0, IsDgpuActive: false, "", T0, IsFullscreenD3D: true));
        var videoDecision = igpuEngine.Evaluate(new AdaptiveTelemetrySnapshot(true, 15, 0, IsDgpuActive: false, "", T0.AddSeconds(7), IsFullscreenD3D: true));
        Assert.Equal(AdaptiveTier.Entertainment, videoDecision.Tier);

        var dgpuEngine = new AdaptivePerformanceEngine();
        _ = dgpuEngine.Evaluate(new AdaptiveTelemetrySnapshot(true, 35, 40, IsDgpuActive: true, "", T0, IsFullscreenD3D: true));
        var gameDecision = dgpuEngine.Evaluate(new AdaptiveTelemetrySnapshot(true, 35, 40, IsDgpuActive: true, "", T0.AddSeconds(4), IsFullscreenD3D: true));
        Assert.Equal(AdaptiveTier.Gaming, gameDecision.Tier);
        Assert.Contains("Fullscreen D3D game", gameDecision.Reason, StringComparison.Ordinal);
    }

    [Fact]
    public void SmartAutoPro_ExternalHdmiAwakeDgpuAtLowLoad_DoesNotTriggerGaming()
    {
        var engine = new AdaptivePerformanceEngine();
        _ = engine.Evaluate(new AdaptiveTelemetrySnapshot(true, 10, 5, IsDgpuActive: true, "", T0));
        var after10s = engine.Evaluate(new AdaptiveTelemetrySnapshot(true, 10, 5, IsDgpuActive: true, "", T0.AddSeconds(10)));
        Assert.Equal(AdaptiveTier.Study, after10s.Tier);
        Assert.False(after10s.IsTransition);
    }

    [Fact]
    public void SmartAutoPro_UserIdleFiveMinutesLowLoad_DropsToStudyEco()
    {
        var engine = new AdaptivePerformanceEngine();
        // Enter Entertainment first
        _ = engine.Evaluate(new AdaptiveTelemetrySnapshot(true, 40, 0, false, "", T0));
        var ent = engine.Evaluate(new AdaptiveTelemetrySnapshot(true, 40, 0, false, "", T0.AddSeconds(7)));
        Assert.Equal(AdaptiveTier.Entertainment, ent.Tier);

        // User idle >= 5 minutes (300s) with low load -> immediate drop to Study / Eco (before 25s normal cooldown)
        _ = engine.Evaluate(new AdaptiveTelemetrySnapshot(true, 8, 0, false, "", T0.AddSeconds(8)));
        for (var i = 0; i < 6; i++)
            _ = engine.Evaluate(new AdaptiveTelemetrySnapshot(true, 8, 0, false, "", T0.AddSeconds(9 + i)));

        var idleEco = engine.Evaluate(new AdaptiveTelemetrySnapshot(true, 8, 0, false, "", T0.AddSeconds(16), UserIdleSeconds: 305));
        Assert.Equal(AdaptiveTier.Study, idleEco.Tier);
        Assert.True(idleEco.IsTransition);
        Assert.Contains("Idle 5m+", idleEco.Reason, StringComparison.Ordinal);
    }

    [Fact]
    public void WindowsPowerOverlay_MapsTiersToExactThreadDirectorGuids()
    {
        Assert.Equal(WindowsPowerOverlayService.BestPowerEfficiencyGuid, WindowsPowerOverlayService.GetOverlayGuidForTier(AdaptiveTier.Study, isOnBattery: false));
        Assert.Equal(WindowsPowerOverlayService.BestPowerEfficiencyGuid, WindowsPowerOverlayService.GetOverlayGuidForTier(AdaptiveTier.Gaming, isOnBattery: true));
        Assert.Equal(WindowsPowerOverlayService.BalancedOverlayGuid, WindowsPowerOverlayService.GetOverlayGuidForTier(AdaptiveTier.Entertainment, isOnBattery: false));
        Assert.Equal(WindowsPowerOverlayService.BestPerformanceGuid, WindowsPowerOverlayService.GetOverlayGuidForTier(AdaptiveTier.Editing, isOnBattery: false));
        Assert.Equal(WindowsPowerOverlayService.BestPerformanceGuid, WindowsPowerOverlayService.GetOverlayGuidForTier(AdaptiveTier.Gaming, isOnBattery: false));
    }

    private sealed class CountingKeyboardChannel : IClv0001SystemControlChannel
    {
        private int _writes;
        public int WriteCount => Volatile.Read(ref _writes);
        public bool HasWriteAccess => true;
        public Clv0001IoctlResult ReadSystemCommand(byte subCommand) =>
            new(Clv0001ProviderStatus.Available, "ok", [0, 4]);
        public Clv0001IoctlResult WriteSystemCommand(byte subCommand, ReadOnlySpan<byte> arguments) =>
            new(Clv0001ProviderStatus.Available, "ok");
        public Clv0001IoctlResult WriteKeyboardInput(int commandId, byte[] dsmInput)
        {
            Interlocked.Increment(ref _writes);
            return new(Clv0001ProviderStatus.Available, "ok");
        }
    }

    private sealed class FakeAuditLog : IControlAuditLog
    {
        public string FilePath => "memory://control-audit.log";
        public void Write(ControlAuditEntry entry) { }
        public IReadOnlyList<string> ReadRecent(int count) => [];
    }
}
