using G6ControlCenter.Models;
using G6ControlCenter.Services;

namespace G6ControlCenter.Tests;

public sealed class KeyboardLightingEngineTests
{
    [Fact]
    public void ComputeBreathingColor_FollowsSmoothCosineEnvelopeWithFloor()
    {
        var baseColor = new RgbColor(200, 100, 50);

        var trough = KeyboardLightingEngine.ComputeBreathingColor(baseColor, 0.0);
        var peak = KeyboardLightingEngine.ComputeBreathingColor(baseColor, Math.PI);

        // Floor = 8% of baseColor so backlight never completely blinks off
        Assert.Equal((byte)16, trough.R);
        Assert.Equal((byte)8, trough.G);
        Assert.Equal((byte)4, trough.B);

        // Peak = 100% of baseColor
        Assert.Equal(baseColor, peak);
    }

    [Theory]
    [InlineData(0.0, 255, 0, 0)]
    [InlineData(120.0, 0, 255, 0)]
    [InlineData(240.0, 0, 0, 255)]
    [InlineData(360.0, 255, 0, 0)]
    public void ComputeSpectrumColor_MapsPrimaryRainbowHues(double hue, byte r, byte g, byte b)
    {
        var color = KeyboardLightingEngine.ComputeSpectrumColor(hue);
        Assert.Equal(new RgbColor(r, g, b), color);
    }

    [Fact]
    public void ComputeThermalColor_MapsCoolWarmHotAndCriticalThresholds()
    {
        var cool = KeyboardLightingEngine.ComputeThermalColor(42.0);
        var warm = KeyboardLightingEngine.ComputeThermalColor(65.0);
        var hot = KeyboardLightingEngine.ComputeThermalColor(78.0);
        var critical = KeyboardLightingEngine.ComputeThermalColor(90.0);

        Assert.Equal(new RgbColor(0x00, 0xE5, 0xFF), cool);
        Assert.True(warm.G > 180 && warm.R > 80); // Emerald -> Amber blend
        Assert.True(hot.R == 255 && hot.G is >= 109 and <= 171); // Amber -> Flame Orange
        Assert.Equal(new RgbColor(0xFF, 0x17, 0x44), critical);
    }

    [Fact]
    public async Task Engine_BlocksWhileLockedStopsOnLockAndDoesNotSpamAuditPerFrame()
    {
        var unlocked = false;
        var channel = new FakeKeyboardChannel();
        var audit = new FakeAuditLog();
        using var engine = new KeyboardLightingEngine(channel, audit, () => unlocked, TimeSpan.FromMilliseconds(15));

        Assert.Throws<InvalidOperationException>(() =>
            engine.StartEffect(KeyboardEffectMode.SpectrumCycle, new RgbColor(255, 255, 255), KeyboardEffectSpeed.Fast, () => 55));
        Assert.False(engine.IsRunning);
        Assert.Empty(audit.Entries);

        unlocked = true;
        engine.StartEffect(KeyboardEffectMode.SpectrumCycle, new RgbColor(255, 255, 255), KeyboardEffectSpeed.Fast, () => 55);
        Assert.True(engine.IsRunning);

        await Task.Delay(90);
        Assert.True(channel.FrameCount >= 2);
        // Only the single mode start event should be logged — zero per-frame spam!
        Assert.Single(audit.Entries);

        // Relocking auto-stops the engine cleanly
        unlocked = false;
        await Task.Delay(60);
        Assert.False(engine.IsRunning);
        Assert.Equal(KeyboardEffectMode.Static, engine.ActiveMode);
        Assert.Equal(2, audit.Entries.Count); // Start + Stop only
    }

    [Fact]
    public void Engine_StopAndDisposeCleanUpIdempotently()
    {
        var unlocked = true;
        var channel = new FakeKeyboardChannel();
        var audit = new FakeAuditLog();
        var engine = new KeyboardLightingEngine(channel, audit, () => unlocked, TimeSpan.FromMilliseconds(20));

        engine.StartEffect(KeyboardEffectMode.ThermalReactive, new RgbColor(0, 229, 255), KeyboardEffectSpeed.Medium, () => 72);
        Assert.True(engine.IsRunning);

        engine.StopEffect();
        Assert.False(engine.IsRunning);
        Assert.Equal(KeyboardEffectMode.Static, engine.ActiveMode);

        engine.Dispose();
        engine.Dispose();
    }

    [Fact]
    public void MasterProfileResult_FormatsAppliedAndSkippedModulesClearly()
    {
        var result = new MasterProfileResult(
            MasterProfileKind.Gaming,
            ["165 Hz", "Fan 'Gaming'"],
            ["CPU Power"]);

        Assert.Equal("Gaming · Applied: 165 Hz, Fan 'Gaming' · Skipped (locked): CPU Power", result.Summary);
    }

    private sealed class FakeKeyboardChannel : IClv0001SystemControlChannel
    {
        private int _frames;
        public int FrameCount => Volatile.Read(ref _frames);
        public bool HasWriteAccess => true;
        public Clv0001IoctlResult ReadSystemCommand(byte subCommand) =>
            new(Clv0001ProviderStatus.Available, "ok", [0, 4]);
        public Clv0001IoctlResult WriteSystemCommand(byte subCommand, ReadOnlySpan<byte> arguments) =>
            new(Clv0001ProviderStatus.Available, "ok");
        public Clv0001IoctlResult WriteKeyboardInput(int commandId, byte[] dsmInput)
        {
            Interlocked.Increment(ref _frames);
            return new(Clv0001ProviderStatus.Available, "ok");
        }
    }

    private sealed class FakeAuditLog : IControlAuditLog
    {
        public List<ControlAuditEntry> Entries { get; } = [];
        public string FilePath => "memory://control-audit.log";
        public void Write(ControlAuditEntry entry) => Entries.Add(entry);
        public IReadOnlyList<string> ReadRecent(int count) =>
            Entries.TakeLast(count).Select(FileControlAuditLog.Format).ToArray();
    }
}
