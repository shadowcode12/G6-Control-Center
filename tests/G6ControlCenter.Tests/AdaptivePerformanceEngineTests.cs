using System.IO;
using G6ControlCenter.Models;
using G6ControlCenter.Services;

namespace G6ControlCenter.Tests;

public sealed class AdaptivePerformanceEngineTests
{
    private static readonly DateTimeOffset T0 = new(2026, 12, 27, 1, 0, 0, TimeSpan.Zero);

    [Fact]
    public void TwoSecondGpuSpike_DoesNotEscalateTier()
    {
        var engine = new AdaptivePerformanceEngine();
        Assert.Equal(AdaptiveTier.Study, engine.CurrentAppliedTier);

        var s0 = engine.Evaluate(new AdaptiveTelemetrySnapshot(true, 15, 0, false, "", T0));
        Assert.False(s0.IsTransition);

        var spike1 = engine.Evaluate(new AdaptiveTelemetrySnapshot(true, 30, 72, true, "", T0.AddSeconds(1)));
        var spike2 = engine.Evaluate(new AdaptiveTelemetrySnapshot(true, 30, 75, true, "", T0.AddSeconds(3)));
        Assert.Equal(AdaptiveTier.Study, spike1.Tier);
        Assert.Equal(AdaptiveTier.Study, spike2.Tier);
        Assert.False(spike2.IsTransition);
    }

    [Fact]
    public void SustainedHighGpuLoad_EscalatesToGamingAfterFiveSeconds_AndRequiresCooldownToStepDown()
    {
        var engine = new AdaptivePerformanceEngine();
        _ = engine.Evaluate(new AdaptiveTelemetrySnapshot(true, 10, 0, false, "", T0));

        // Feed sustained 68% GPU ticks so EMA (alpha = 0.35) ramps smoothly past 45% (at T+3s)
        var t1 = engine.Evaluate(new AdaptiveTelemetrySnapshot(true, 40, 68, true, "", T0.AddSeconds(1)));
        Assert.False(t1.IsTransition);
        _ = engine.Evaluate(new AdaptiveTelemetrySnapshot(true, 40, 68, true, "", T0.AddSeconds(2)));
        var crossed = engine.Evaluate(new AdaptiveTelemetrySnapshot(true, 40, 68, true, "", T0.AddSeconds(3)));
        Assert.False(crossed.IsTransition);

        var after4s = engine.Evaluate(new AdaptiveTelemetrySnapshot(true, 40, 68, true, "", T0.AddSeconds(7)));
        Assert.False(after4s.IsTransition);

        var after5s = engine.Evaluate(new AdaptiveTelemetrySnapshot(true, 40, 68, true, "", T0.AddSeconds(8)));
        Assert.True(after5s.IsTransition);
        Assert.Equal(AdaptiveTier.Gaming, after5s.Tier);
        Assert.False(after5s.ShouldSwitchRefreshRate); // Never flicker refresh on load change!

        // Drop load until EMA cools below thresholds, then verify 25s cooldown
        var lowStart = T0.AddSeconds(9);
        for (var i = 0; i < 6; i++)
            _ = engine.Evaluate(new AdaptiveTelemetrySnapshot(true, 10, 0, false, "", lowStart.AddSeconds(i)));
        var hold = engine.Evaluate(new AdaptiveTelemetrySnapshot(true, 10, 0, false, "", lowStart.AddSeconds(15)));
        Assert.Equal(AdaptiveTier.Gaming, hold.Tier);
        Assert.False(hold.IsTransition);

        // 25+ seconds sustained low load -> steps down cleanly to Study
        var stepDown = engine.Evaluate(new AdaptiveTelemetrySnapshot(true, 10, 0, false, "", lowStart.AddSeconds(40)));
        Assert.True(stepDown.IsTransition);
        Assert.Equal(AdaptiveTier.Study, stepDown.Tier);
        Assert.False(stepDown.ShouldSwitchRefreshRate);
    }

    [Fact]
    public void PowerLineTransitions_SwitchRefreshRateOnlyOnAcDcChange()
    {
        var engine = new AdaptivePerformanceEngine(new SmartAutoConfig { AutoSwitchRefreshOnPowerChange = true });

        var initialAc = engine.Evaluate(new AdaptiveTelemetrySnapshot(true, 10, 0, false, "", T0));
        Assert.False(initialAc.ShouldSwitchRefreshRate);

        var unplugged = engine.Evaluate(new AdaptiveTelemetrySnapshot(false, 80, 60, true, "cod.exe", T0.AddSeconds(1)));
        Assert.Equal(AdaptiveTier.Study, unplugged.Tier);
        Assert.True(unplugged.ShouldSwitchRefreshRate);
        Assert.Equal(60u, unplugged.TargetRefreshRateHz);

        var stillDc = engine.Evaluate(new AdaptiveTelemetrySnapshot(false, 15, 0, false, "", T0.AddSeconds(2)));
        Assert.False(stillDc.ShouldSwitchRefreshRate);

        var pluggedIn = engine.Evaluate(new AdaptiveTelemetrySnapshot(true, 15, 0, false, "", T0.AddSeconds(3)));
        Assert.True(pluggedIn.ShouldSwitchRefreshRate);
        Assert.Equal(165u, pluggedIn.TargetRefreshRateHz);
    }

    [Theory]
    [InlineData("COD.EXE", AdaptiveTier.Gaming)]
    [InlineData("valorant", AdaptiveTier.Gaming)]
    [InlineData("Blender.exe", AdaptiveTier.Editing)]
    [InlineData("devenv", AdaptiveTier.Editing)]
    public void ForegroundProcess_MatchesCaseInsensitivelyWithOrWithoutExe(string processName, AdaptiveTier expectedTier)
    {
        var engine = new AdaptivePerformanceEngine();
        _ = engine.Evaluate(new AdaptiveTelemetrySnapshot(true, 10, 0, false, "", T0));
        _ = engine.Evaluate(new AdaptiveTelemetrySnapshot(true, 10, 0, false, processName, T0.AddSeconds(1)));

        var after3s = engine.Evaluate(new AdaptiveTelemetrySnapshot(true, 10, 0, false, processName, T0.AddSeconds(4)));
        Assert.True(after3s.IsTransition);
        Assert.Equal(expectedTier, after3s.Tier);
    }

    [Fact]
    public void CustomAppRules_RoundTripJsonConfigAndMatchCustomProcess()
    {
        var tempPath = Path.Combine(Path.GetTempPath(), "G6ControlCenter.Tests", $"{Guid.NewGuid():N}-smart-auto.json");
        try
        {
            var service = new JsonSmartAutoConfigService(tempPath);
            var cfg = new SmartAutoConfig
            {
                AutoSwitchRefreshOnPowerChange = false,
                GamingGpuCapMHz = 1800,
                CustomGameProcesses = ["mygame.exe"],
                CustomEditingProcesses = ["myeditor"]
            };
            service.Save(cfg);

            var loaded = service.Load();
            Assert.False(loaded.AutoSwitchRefreshOnPowerChange);
            Assert.Contains("mygame.exe", loaded.CustomGameProcesses);

            var engine = new AdaptivePerformanceEngine(loaded);
            _ = engine.Evaluate(new AdaptiveTelemetrySnapshot(true, 5, 0, false, "MyGame", T0));
            var after3s = engine.Evaluate(new AdaptiveTelemetrySnapshot(true, 5, 0, false, "MyGame", T0.AddSeconds(4)));
            Assert.True(after3s.IsTransition);
            Assert.Equal(AdaptiveTier.Gaming, after3s.Tier);
        }
        finally
        {
            if (File.Exists(tempPath)) File.Delete(tempPath);
        }
    }
}
