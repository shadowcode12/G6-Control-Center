using System.IO;
using G6ControlCenter.Models;
using G6ControlCenter.Services;
using G6ControlCenter.UI;
using G6ControlCenter.ViewModels;

namespace G6ControlCenter.Tests;

public sealed class V310OptimizationTests
{
    private static readonly DateTimeOffset T0 = new(2026, 12, 27, 9, 0, 0, TimeSpan.Zero);

    [Fact]
    public void KeyboardEngine_DeltaDedupSkipsIdenticalRgbWrites()
    {
        var clock = T0;
        var channel = new CountingKeyboardChannel();
        var audit = new FakeAuditLog();
        using var engine = new KeyboardLightingEngine(channel, audit, () => true, utcNow: () => clock);

        Assert.True(engine.TrySendFrameColor(new RgbColor(0, 229, 255), allZones: false));
        Assert.Equal(1, channel.WriteCount);
        Assert.Equal(1, engine.WritesSentCount);
        Assert.Equal(0, engine.WritesSkippedCount);

        // Identical quantized RGB -> skipped completely (0 extra IOCTLs)
        clock = clock.AddMilliseconds(200);
        Assert.False(engine.TrySendFrameColor(new RgbColor(0, 229, 255), allZones: false));
        Assert.Equal(1, channel.WriteCount);
        Assert.Equal(1, engine.WritesSkippedCount);

        // Changed RGB crossing step-8 bucket (224 -> 232) after cooldown -> sent
        clock = clock.AddMilliseconds(200);
        Assert.True(engine.TrySendFrameColor(new RgbColor(0, 236, 255), allZones: false));
        Assert.Equal(2, channel.WriteCount);
        Assert.Equal(2, engine.WritesSentCount);
    }

    [Fact]
    public void KeyboardEngine_ThermalReactiveIgnoresSmallJitterAndLerpsOnTwoDegreeShift()
    {
        var clock = T0;
        var channel = new CountingKeyboardChannel();
        var audit = new FakeAuditLog();
        using var engine = new KeyboardLightingEngine(channel, audit, () => true, utcNow: () => clock);

        // Initial temperature sets anchor and writes once
        Assert.True(engine.StepThermalFrame(52.0));
        var writesAfterInit = channel.WriteCount;

        // < 2°C jitter -> completely ignored (0 writes)
        clock = clock.AddMilliseconds(200);
        Assert.False(engine.StepThermalFrame(53.0));
        clock = clock.AddMilliseconds(200);
        Assert.False(engine.StepThermalFrame(51.2));
        Assert.Equal(writesAfterInit, channel.WriteCount);

        // >= 2°C shift -> starts smooth 5-step lerp then settles idle (advancing clock past 100ms cooldown)
        clock = clock.AddMilliseconds(200);
        Assert.True(engine.StepThermalFrame(62.0)); // step 1
        clock = clock.AddMilliseconds(200);
        Assert.True(engine.StepThermalFrame(62.0)); // step 2
        clock = clock.AddMilliseconds(200);
        Assert.True(engine.StepThermalFrame(62.0)); // step 3
        clock = clock.AddMilliseconds(200);
        Assert.True(engine.StepThermalFrame(62.0)); // step 4
        clock = clock.AddMilliseconds(200);
        Assert.True(engine.StepThermalFrame(62.0)); // step 5
        clock = clock.AddMilliseconds(200);
        Assert.False(engine.StepThermalFrame(62.0)); // idle again!
    }

    [Fact]
    public void KeyboardEngine_ZeroBrightnessSuspendsAndBatteryPausesAndResumes()
    {
        Assert.Equal(TimeSpan.FromMilliseconds(280), KeyboardLightingEngine.GetFrameIntervalForSpeed(KeyboardEffectSpeed.Slow));
        Assert.Equal(TimeSpan.FromMilliseconds(200), KeyboardLightingEngine.GetFrameIntervalForSpeed(KeyboardEffectSpeed.Medium));
        Assert.Equal(TimeSpan.FromMilliseconds(150), KeyboardLightingEngine.GetFrameIntervalForSpeed(KeyboardEffectSpeed.Fast));

        var channel = new CountingKeyboardChannel();
        var audit = new FakeAuditLog();
        using var engine = new KeyboardLightingEngine(channel, audit, () => true, TimeSpan.FromMilliseconds(200));

        engine.StartEffect(KeyboardEffectMode.SpectrumCycle, new RgbColor(255, 255, 255), KeyboardEffectSpeed.Medium, () => 50);
        Assert.False(engine.IsSuspendedForZeroBrightness);
        Assert.False(engine.IsPausedForBattery);

        // Brightness 0% suspends effect loop
        engine.SetBrightnessLevel(KeyboardBrightnessLevel.Off);
        Assert.True(engine.IsSuspendedForZeroBrightness);
        Assert.True(engine.IsPaused);

        engine.SetBrightnessLevel(KeyboardBrightnessLevel.Percent50);
        Assert.False(engine.IsSuspendedForZeroBrightness);

        // DC Battery pauses animated effect when option is enabled, AC resumes it
        engine.SetPowerState(isOnBattery: true, pauseOnBattery: true);
        Assert.True(engine.IsPausedForBattery);
        Assert.True(engine.IsPaused);

        engine.SetPowerState(isOnBattery: false, pauseOnBattery: true);
        Assert.False(engine.IsPausedForBattery);
        Assert.False(engine.IsPaused);

        engine.StopEffect();
    }

    [Fact]
    public void SmartAutoV2_EmaSmoothingIgnoresSingleCpuSpike_AndThermalGuardrailEscalates()
    {
        var engine = new AdaptivePerformanceEngine();

        // Establish low baseline (10% CPU)
        var d0 = engine.Evaluate(new AdaptiveTelemetrySnapshot(true, 10, 0, false, "", T0, MaxTempC: 55));
        Assert.Equal(AdaptiveTier.Study, d0.Tier);

        // Single 55% CPU spike -> EMA = 0.35 * 55 + 0.65 * 10 = 25.75% (hold or just borderline); test 45% spike -> 22.25% < 25%!
        var spike = engine.Evaluate(new AdaptiveTelemetrySnapshot(true, 45, 0, false, "", T0.AddSeconds(1), MaxTempC: 58));
        Assert.Equal(AdaptiveTier.Study, spike.Tier);
        Assert.True(engine.SmoothedCpuLoadPercent < 25.0);
        Assert.False(spike.IsTransition);

        // Sustained >= 82°C for 6s on AC -> boosts ONLY fan cooling without escalating tier/PL1/PL2 to Editing
        _ = engine.Evaluate(new AdaptiveTelemetrySnapshot(true, 15, 0, false, "", T0.AddSeconds(2), MaxTempC: 84));
        var after4s = engine.Evaluate(new AdaptiveTelemetrySnapshot(true, 15, 0, false, "", T0.AddSeconds(6), MaxTempC: 85));
        Assert.False(engine.IsThermalGuardrailActive);
        Assert.Equal(AdaptiveTier.Study, after4s.Tier);

        var after6s = engine.Evaluate(new AdaptiveTelemetrySnapshot(true, 15, 0, false, "", T0.AddSeconds(8), MaxTempC: 85));
        Assert.True(engine.IsThermalGuardrailActive);
        Assert.False(after6s.IsTransition);
        Assert.True(after6s.BoostFanCoolingOnly);
        Assert.True(after6s.IsFanCoolingTransition);
        Assert.Equal(AdaptiveTier.Study, after6s.Tier);
        Assert.Contains("Thermal guardrail", after6s.Reason, StringComparison.Ordinal);

        // Cooldown hysteresis: < 65°C must persist for 15s before stepping fans back down
        _ = engine.Evaluate(new AdaptiveTelemetrySnapshot(true, 10, 0, false, "", T0.AddSeconds(11), MaxTempC: 64));
        Assert.True(engine.IsThermalGuardrailActive);
        var cleared = engine.Evaluate(new AdaptiveTelemetrySnapshot(true, 10, 0, false, "", T0.AddSeconds(27), MaxTempC: 64));
        Assert.False(engine.IsThermalGuardrailActive);
        Assert.True(cleared.IsFanCoolingTransition);
        Assert.False(cleared.BoostFanCoolingOnly);
    }

    [Fact]
    public void SmartAutoV2_MidSessionUnlockResyncsAndManualChangesPauseSmartAuto()
    {
        using var main = new MainViewModel();
        main.SmartAutoEnabled = true;
        Assert.True(main.SmartAutoEnabled);

        // Mid-session unlock of CPU Power re-syncs Smart Auto instead of staying stale
        main.CpuPowerUnlocked = true;
        Assert.Contains("Re-syncing CPU Power", main.SmartAutoTriggerText, StringComparison.Ordinal);

        // Manual Fan command pauses Smart Auto
        main.FanControl.ApplyPresetCommand.Execute(null);
        Assert.False(main.SmartAutoEnabled);
        Assert.Equal("Smart Auto paused (manual override)", main.SmartAutoStatus);

        // Re-enable and verify manual CPU Tuning command pauses Smart Auto too
        main.SmartAutoEnabled = true;
        Assert.True(main.SmartAutoEnabled);
        main.SystemControls.ApplyCpuTuningCommand.Execute(null);
        Assert.False(main.SmartAutoEnabled);
        Assert.Equal("Smart Auto paused (manual override)", main.SmartAutoStatus);
    }

    [Fact]
    public void TrayEcoThrottling_SwitchesBetween1sAnd3sCadence()
    {
        using var main = new MainViewModel();

        Assert.False(main.IsEcoBackgroundMode);
        Assert.Equal(1000, main.ActiveTelemetryIntervalMs);
        Assert.Equal("Active 1s", main.PollingModeLabel);

        main.SetWindowMinimizedToTray(true);
        Assert.True(main.IsEcoBackgroundMode);
        Assert.Equal(4000, main.ActiveTelemetryIntervalMs);
        Assert.Equal("Tray Deep-Sleep 4s", main.PollingModeLabel);

        main.SetWindowMinimizedToTray(false);
        Assert.False(main.IsEcoBackgroundMode);
        Assert.Equal(1000, main.ActiveTelemetryIntervalMs);
        Assert.Equal("Active 1s", main.PollingModeLabel);
    }

    [Fact]
    public async Task Optimizer_UpdatesLastRamCleanSummaryWithFreedMbAndProcessCount()
    {
        var tempPath = Path.Combine(Path.GetTempPath(), "G6ControlCenter.Tests", $"{Guid.NewGuid():N}-optimizer.json");
        try
        {
            var config = new JsonOptimizerConfigService(tempPath);
            using var vm = new OptimizerViewModel(new FakeOptimizerService(), () => true, config);

            var result = await vm.CleanRamAsync();
            Assert.NotNull(result);
            Assert.True(vm.HasRamCleanResult);
            Assert.Contains("Cleaned 142 MB across 38 processes", vm.LastRamCleanSummary, StringComparison.Ordinal);
        }
        finally
        {
            if (File.Exists(tempPath)) File.Delete(tempPath);
        }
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

    private sealed class FakeOptimizerService : ISystemOptimizerService
    {
        public event EventHandler? StateChanged { add { } remove { } }
        public bool IsGamingBoostActive => false;
        public int BoostedProcessCount => 0;
        public string StatusMessage => "ok";
        public string DiagnosticSummary => "Normal";
        public RamSummary GetRamSummary(bool includeProcessCount = true) => new(16384, 8192, 8192, 4096, 50, 50, 25, includeProcessCount ? 18 : 0);
        public IReadOnlyDictionary<string, double> GetRunningAppMemoryMB() => new Dictionary<string, double>();
        public Task<RamCleanResult> CleanRamAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(new RamCleanResult(true, 38, 30, 142, "Freed 142 MB across 38 processes (30 protected skipped)."));
        public Task<GamingBoostResult> ActivateGamingBoostAsync(IEnumerable<string> selectedAppProcessNames, CancellationToken cancellationToken = default) =>
            Task.FromResult(new GamingBoostResult(true, true, 0, 0, null, "Boost"));
        public Task<GamingBoostResult> RestoreNormalModeAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(new GamingBoostResult(true, false, 0, 0, null, "Normal"));
        public Task<GamingBoostResult> AutoRevertOnShutdownAsync(CancellationToken cancellationToken = default) =>
            RestoreNormalModeAsync(cancellationToken);
    }

    private sealed class FakeAuditLog : IControlAuditLog
    {
        public string FilePath => "memory://control-audit.log";
        public void Write(ControlAuditEntry entry) { }
        public IReadOnlyList<string> ReadRecent(int count) => [];
    }
}
