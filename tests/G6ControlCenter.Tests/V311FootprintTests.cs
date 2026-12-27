using System.IO;
using G6ControlCenter.Models;
using G6ControlCenter.Services;
using G6ControlCenter.UI;
using G6ControlCenter.ViewModels;

namespace G6ControlCenter.Tests;

public sealed class V311FootprintTests
{
    [Fact]
    public void ComputeRamSummary_MatchesTaskManagerInUsePlusAvailableEqualsTotal()
    {
        // Simulate 15.7 GB total, 4.9 GB available, 5.0 GB system cache
        const ulong gb = 1024UL * 1024UL * 1024UL;
        var total = (ulong)(15.7 * gb);
        var avail = (ulong)(4.9 * gb);
        var cache = (ulong)(5.0 * gb);

        var summary = SystemOptimizerService.ComputeRamSummary(total, avail, cache, backgroundAppCount: 24);
        Assert.Equal(summary.TotalGB, summary.InUseGB + summary.AvailableGB, precision: 3);
        Assert.Equal("10.8 GB (69%)", summary.UsedLabel);
        Assert.Equal("4.9 GB (31%)", summary.AvailableLabel);
        Assert.Equal("5.0 GB (32%)", summary.SystemCacheLabel);
        Assert.Equal(24, summary.BackgroundAppCount);
    }

    [Fact]
    public void KeyboardEngine_QuantizesRgbToStep8BeforeDedup()
    {
        Assert.Equal(new RgbColor(96, 200, 248), KeyboardLightingEngine.QuantizeRgb(new RgbColor(103, 202, 255)));

        var clock = new DateTimeOffset(2026, 12, 27, 10, 0, 0, TimeSpan.Zero);
        var channel = new CountingKeyboardChannel();
        var audit = new FakeAuditLog();
        using var engine = new KeyboardLightingEngine(channel, audit, () => true, utcNow: () => clock);

        // (96, 200, 248) sent once
        Assert.True(engine.TrySendFrameColor(new RgbColor(96, 200, 248), allZones: false));
        Assert.Equal(1, channel.WriteCount);

        // (103, 207, 255) quantizes to identical (96, 200, 248) -> SKIPPED!
        clock = clock.AddMilliseconds(200);
        Assert.False(engine.TrySendFrameColor(new RgbColor(103, 207, 255), allZones: false));
        Assert.Equal(1, channel.WriteCount);
        Assert.Equal(1, engine.WritesSkippedCount);

        // (104, 200, 248) crosses step-8 bucket after cooldown -> SENT!
        clock = clock.AddMilliseconds(200);
        Assert.True(engine.TrySendFrameColor(new RgbColor(104, 200, 248), allZones: false));
        Assert.Equal(2, channel.WriteCount);
        Assert.Equal(2, engine.WritesSentCount);
    }

    [Fact]
    public void Optimizer_SkipsProcessEnumerationOnStartupWhenNotActiveWorkspace()
    {
        var tempPath = Path.Combine(Path.GetTempPath(), "G6ControlCenter.Tests", $"{Guid.NewGuid():N}-optimizer.json");
        try
        {
            var fake = new SpyOptimizerService();
            var config = new JsonOptimizerConfigService(tempPath);
            using var vm = new OptimizerViewModel(fake, () => true, config);

            // Startup uses fast GetRamSummary(includeProcessCount: false), zero GetRunningAppMemoryMB() calls
            Assert.Equal(1, fake.RamSummaryCalls);
            Assert.False(fake.LastIncludeProcessCount);
            Assert.Equal(0, fake.RunningProcessScanCalls);

            // Explicit Refresh scans processes
            vm.RefreshSummary(includeProcessScan: true);
            Assert.True(fake.LastIncludeProcessCount);
            Assert.Equal(1, fake.RunningProcessScanCalls);
        }
        finally
        {
            if (File.Exists(tempPath)) File.Delete(tempPath);
        }
    }

    [Fact]
    public void WindowFocusAndTrayThrottling_Transitions1000To2000To3000Ms()
    {
        using var main = new MainViewModel();

        // Active focused
        Assert.Equal(1000, main.ActiveTelemetryIntervalMs);
        Assert.Equal("Active 1s", main.PollingModeLabel);

        // Unfocused / background
        main.SetWindowFocused(false);
        Assert.Equal(2000, main.ActiveTelemetryIntervalMs);
        Assert.Equal("Background 2s", main.PollingModeLabel);

        // Minimized to tray (deep-sleep 4s)
        main.SetWindowMinimizedToTray(true);
        Assert.Equal(4000, main.ActiveTelemetryIntervalMs);
        Assert.Equal("Tray Deep-Sleep 4s", main.PollingModeLabel);

        // Restored & focused
        main.SetWindowMinimizedToTray(false);
        main.SetWindowFocused(true);
        Assert.Equal(1000, main.ActiveTelemetryIntervalMs);
        Assert.Equal("Active 1s", main.PollingModeLabel);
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

    private sealed class SpyOptimizerService : ISystemOptimizerService
    {
        public int RamSummaryCalls { get; private set; }
        public bool LastIncludeProcessCount { get; private set; }
        public int RunningProcessScanCalls { get; private set; }

        public event EventHandler? StateChanged { add { } remove { } }
        public bool IsGamingBoostActive => false;
        public int BoostedProcessCount => 0;
        public string StatusMessage => "ok";
        public string DiagnosticSummary => "Normal";

        public RamSummary GetRamSummary(bool includeProcessCount = true)
        {
            RamSummaryCalls++;
            LastIncludeProcessCount = includeProcessCount;
            return new RamSummary(16077, 11059, 5018, 5120, 69, 31, 32, includeProcessCount ? 18 : 0);
        }

        public IReadOnlyDictionary<string, double> GetRunningAppMemoryMB()
        {
            RunningProcessScanCalls++;
            return new Dictionary<string, double>();
        }

        public Task<RamCleanResult> CleanRamAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(new RamCleanResult(true, 10, 20, 128, "Cleaned 128 MB"));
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
