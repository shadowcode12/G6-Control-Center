using System.IO;
using G6ControlCenter.Models;
using G6ControlCenter.Security;
using G6ControlCenter.Services;
using G6ControlCenter.UI;
using G6ControlCenter.ViewModels;

namespace G6ControlCenter.Tests;

public sealed class StartupAndExitHardeningTests : IDisposable
{
    private readonly string _tempDir;

    public StartupAndExitHardeningTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), "G6ControlCenter.StartupHardening", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempDir);
    }

    [Fact]
    public async Task CpuPowerService_TracksInFlightOverride_AndShutdownWaitsThenRevertsToEcDefault()
    {
        var entered = new ManualResetEventSlim(false);
        var release = new ManualResetEventSlim(false);
        var channel = new BlockingSystemControlChannel(
            onWrite: (_, _) =>
            {
                if (!entered.IsSet)
                {
                    entered.Set();
                    release.Wait(TimeSpan.FromSeconds(5));
                }
            });

        var audit = new CapturingAuditLog();
        var service = new Clv0001CpuPowerTuningService(channel, audit, () => true);
        using var vm = new SystemControlsViewModel(
            new UnusedBatteryService(),
            new UnusedPowerModeService(),
            new UnusedDisplayService(),
            () => true,
            cpuPowerService: service);

        Assert.False(service.HasPendingOrActiveOverride);
        Assert.False(vm.HasCpuPowerOverride);

        // Start a write that blocks inside the simulated CLV0001 IOCTL.
        var applyTask = service.ApplyLimitsAsync(35, 55, 85);
        Assert.True(entered.Wait(TimeSpan.FromSeconds(2)));

        // CurrentState is still EC default, yet pending/in-flight override MUST report true.
        Assert.False(service.CurrentState.HasSessionOverride);
        Assert.True(service.HasPendingOrActiveOverride);
        Assert.True(vm.HasCpuPowerOverride);

        // Initiate shutdown auto-revert while write is in flight.
        var revertTask = vm.AutoRevertCpuPowerOnShutdownAsync();

        // New writes MUST be blocked once shutdown starts.
        var blockedWrite = await service.ApplyLimitsAsync(45, 65, 95);
        Assert.False(blockedWrite.Succeeded);

        // Release in-flight write so revert finishes cleanly.
        await Task.Delay(50);
        release.Set();

        var applyResult = await applyTask;
        var revertSucceeded = await revertTask;

        Assert.True(applyResult.Succeeded);
        Assert.True(revertSucceeded);
        Assert.False(service.CurrentState.HasSessionOverride);
        Assert.False(service.HasPendingOrActiveOverride);
        Assert.False(vm.HasCpuPowerOverride);
        Assert.Equal(2, channel.Writes.Count);
        Assert.Equal(Clv0001SystemControlPacketBuilder.SetCpuPowerLimitsSubCommand, channel.Writes[1].SubCommand);
        Assert.Equal(Clv0001CpuPowerPacketBuilder.BuildResetArguments(), channel.Writes[1].Arguments);
    }

    [Fact]
    public async Task CpuPowerService_ShutdownWaitTimesOutCleanlyWithoutDeadlockingOrOverlapping()
    {
        var entered = new ManualResetEventSlim(false);
        var release = new ManualResetEventSlim(false);
        var channel = new BlockingSystemControlChannel(
            onWrite: (_, _) =>
            {
                entered.Set();
                release.Wait(TimeSpan.FromSeconds(5));
            });

        var service = new Clv0001CpuPowerTuningService(channel, new CapturingAuditLog(), () => true, shutdownWaitTimeoutMs: 120);
        var applyTask = service.ApplyLimitsAsync(35, 55, 85);
        Assert.True(entered.Wait(TimeSpan.FromSeconds(2)));

        var revertResult = await service.AutoRevertOnShutdownAsync();
        Assert.False(revertResult.Succeeded);
        Assert.Contains("Timed out", revertResult.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Single(channel.Writes); // No overlapping EC reset write issued!

        release.Set();
        _ = await applyTask;
    }

    [Fact]
    public void StartupProfileService_ClampsTamperedValues_AndFallsBackOnOversizedOrCorruptJson()
    {
        var audit = new CapturingAuditLog();
        var path = Path.Combine(_tempDir, "startup-profile.json");

        // 1. Tampered out-of-range CPU & Fan values
        File.WriteAllText(path, """
            {
              "RestoreOnStartup": true,
              "CpuPower": { "Pl1Watts": 500, "Pl2Watts": 300, "Pl4Watts": 999 },
              "Fan": {
                "Mode": 6,
                "IncrementPercent": 999,
                "CpuCurve": { "T0": 45, "D0": 28, "T1": 60, "D1": 10, "T2": 95, "D2": 0, "T3": 100, "D3": 100 },
                "GpuCurve": { "T0": 45, "D0": 28, "T1": 60, "D1": 30, "T2": 95, "D2": 0, "T3": 100, "D3": 100 }
              }
            }
            """);
        var clamped = new StartupProfileService(path, audit).Current;
        Assert.True(clamped.RestoreOnStartup);
        Assert.NotNull(clamped.CpuPower);
        Assert.Equal(Clv0001CpuPowerPacketBuilder.MaxPl1Watts, clamped.CpuPower.Pl1Watts);
        Assert.Equal(Clv0001CpuPowerPacketBuilder.MaxPl2Watts, clamped.CpuPower.Pl2Watts);
        Assert.Equal(Clv0001CpuPowerPacketBuilder.MaxPl4Watts, clamped.CpuPower.Pl4Watts);
        Assert.NotNull(clamped.Fan);
        Assert.Equal(100, clamped.Fan.IncrementPercent);
        Assert.NotNull(clamped.Fan.CpuCurve);
        Assert.True(clamped.Fan.CpuCurve.T2 <= 90);
        Assert.True(clamped.Fan.CpuCurve.D2 >= 40);
        Assert.True(Clv0001FanControlPacketBuilder.ValidateCurve(clamped.Fan.CpuCurve, out _));
        Assert.Contains(audit.Entries, e => e.ControlType.Contains("startup-profile.json", StringComparison.Ordinal));

        // 2. Oversized file (> 256 KB)
        var oversizedPath = Path.Combine(_tempDir, "oversized.json");
        File.WriteAllText(oversizedPath, new string(' ', (int)ConfigValidator.MaxConfigFileBytes + 64));
        var oversized = new StartupProfileService(oversizedPath, audit).Current;
        Assert.False(oversized.RestoreOnStartup);
        Assert.Null(oversized.CpuPower);
        Assert.Null(oversized.Fan);

        // 3. Corrupt JSON
        var corruptPath = Path.Combine(_tempDir, "corrupt.json");
        File.WriteAllText(corruptPath, "{ invalid json !!!");
        var corrupt = new StartupProfileService(corruptPath, audit).Current;
        Assert.False(corrupt.RestoreOnStartup);
        Assert.Null(corrupt.CpuPower);
        Assert.Null(corrupt.Fan);
    }

    [Fact]
    public async Task MainViewModel_RefreshStartWithWindowsAsync_UpdatesStateWithoutInvokingSetEnabled()
    {
        using var main = new MainViewModel();
        Assert.False(main.StartWithWindows);

        var notifications = new List<string?>();
        main.PropertyChanged += (_, args) => notifications.Add(args.PropertyName);

        await main.RefreshStartWithWindowsAsync(() => true, action => { action(); return Task.CompletedTask; });
        Assert.True(main.StartWithWindows);
        Assert.Contains(nameof(MainViewModel.StartWithWindows), notifications);
        Assert.True(string.IsNullOrEmpty(main.DiagnosticActionStatus));

        await main.RefreshStartWithWindowsAsync(() => false, action => { action(); return Task.CompletedTask; });
        Assert.False(main.StartWithWindows);
        Assert.True(string.IsNullOrEmpty(main.DiagnosticActionStatus));
    }

    public void Dispose()
    {
        if (Directory.Exists(_tempDir))
            Directory.Delete(_tempDir, recursive: true);
    }

    private sealed class BlockingSystemControlChannel(Action<byte, byte[]> onWrite) : IClv0001SystemControlChannel
    {
        private readonly object _lock = new();
        public List<(byte SubCommand, byte[] Arguments)> Writes { get; } = [];
        public bool HasWriteAccess => true;

        public Clv0001IoctlResult ReadSystemCommand(byte subCommand) =>
            new(Clv0001ProviderStatus.Available, "ok", [0, 0x0F]);

        public Clv0001IoctlResult WriteSystemCommand(byte subCommand, ReadOnlySpan<byte> arguments)
        {
            var copy = arguments.ToArray();
            lock (_lock)
                Writes.Add((subCommand, copy));
            onWrite(subCommand, copy);
            return new(Clv0001ProviderStatus.Available, "ok");
        }
    }

    private sealed class CapturingAuditLog : IControlAuditLog
    {
        public List<ControlAuditEntry> Entries { get; } = [];
        public string FilePath => "memory://audit";
        public void Write(ControlAuditEntry entry) => Entries.Add(entry);
        public IReadOnlyList<string> ReadRecent(int count) => Entries.TakeLast(count).Select(FileControlAuditLog.Format).ToArray();
    }

    private sealed class UnusedBatteryService : IBatteryChargeControlService
    {
        public event EventHandler? StateChanged { add { } remove { } }
        public BatteryChargeModeState? CurrentState => null;
        public bool IsAvailable => false;
        public string StatusMessage => "unused";
        public Task<SystemControlOperationResult> ReadModeAsync(CancellationToken cancellationToken = default) => Task.FromResult(new SystemControlOperationResult(false, "unused"));
        public Task<SystemControlOperationResult> SetModeAsync(byte mode, CancellationToken cancellationToken = default) => Task.FromResult(new SystemControlOperationResult(false, "unused"));
        public Task<SystemControlOperationResult> SetFlexiChargerThresholdsAsync(byte mode, byte startPercent, byte stopPercent, CancellationToken cancellationToken = default) => Task.FromResult(new SystemControlOperationResult(false, "unused"));
    }

    private sealed class UnusedPowerModeService : IOemPowerModeService
    {
        public event EventHandler? StateChanged { add { } remove { } }
        public OemPowerModeState? CurrentState => null;
        public bool IsAvailable => false;
        public string StatusMessage => "unused";
        public Task<SystemControlOperationResult> ReadModeAsync(CancellationToken cancellationToken = default) => Task.FromResult(new SystemControlOperationResult(false, "unused"));
        public Task<SystemControlOperationResult> SetModeAsync(byte mode, CancellationToken cancellationToken = default) => Task.FromResult(new SystemControlOperationResult(false, "unused"));
    }

    private sealed class UnusedDisplayService : IDisplayRefreshService
    {
        public IReadOnlyList<uint> GetSupportedRefreshRates() => [60u, 165u];
        public uint GetCurrentRefreshRate() => 165u;
        public uint? GetAlternateRefreshRate() => 60u;
        public Task<DisplayControlResult> SwitchRefreshRateAsync(uint targetRefreshRate, CancellationToken cancellationToken = default) =>
            Task.FromResult(new DisplayControlResult(true, "ok"));
        public Task<DisplayControlResult> TogglePrimaryRefreshRateAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(new DisplayControlResult(true, "ok"));
    }
}
