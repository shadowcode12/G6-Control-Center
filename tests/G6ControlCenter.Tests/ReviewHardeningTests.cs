using System.Diagnostics;
using System.IO;
using G6ControlCenter.Models;
using G6ControlCenter.Services;
using G6ControlCenter.UI;
using G6ControlCenter.ViewModels;

namespace G6ControlCenter.Tests;

public sealed class ReviewHardeningTests : IDisposable
{
    private readonly string _tempDir;

    public ReviewHardeningTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), "G6ControlCenter.ReviewHardening", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempDir);
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_tempDir))
                Directory.Delete(_tempDir, recursive: true);
        }
        catch { }
    }

    [Fact]
    public async Task DgpuOff_BlockedByModelGate_DoesNotDisableNvpcfOrShutdownNvml()
    {
        var calls = new List<string>();
        var channel = new FakeDgpuChannel(calls) { WriteBlockReason = "Unsupported BIOS FD99" };
        var nvpcf = new FakeNvpcf(calls);
        var store = new MemoryOffStateStore();
        var audit = new MemoryAuditLog();
        var service = new Clv0001DgpuPowerControlService(
            channel, nvpcf, new StaticDgpuMonitor(DgpuPowerState.AwakeD0),
            () => calls.Add("NVML:Shutdown"), audit,
            delayAsync: (_, _) => Task.CompletedTask,
            offStateStore: store);

        var result = await service.SetDgpuEnabledAsync(false);

        Assert.False(result.Succeeded);
        Assert.Empty(calls);
        Assert.False(store.IsDisabledByApp);
        Assert.Contains(audit.Entries, e => e.Action == ControlAction.Failed && e.ResultDetail.Contains("FD99"));
    }

    [Fact]
    public async Task DgpuOff_WriteFailure_RollsBackAndReenablesNvpcf()
    {
        var calls = new List<string>();
        var channel = new FakeDgpuChannel(calls) { NextWriteStatus = Clv0001ProviderStatus.Unavailable };
        var nvpcf = new FakeNvpcf(calls);
        var store = new MemoryOffStateStore();
        var audit = new MemoryAuditLog();
        var service = new Clv0001DgpuPowerControlService(
            channel, nvpcf, new StaticDgpuMonitor(DgpuPowerState.AwakeD0),
            () => calls.Add("NVML:Shutdown"), audit,
            delayAsync: (_, _) => Task.CompletedTask,
            offStateStore: store);

        var result = await service.SetDgpuEnabledAsync(false);

        Assert.False(result.Succeeded);
        Assert.Equal(["NVML:Shutdown", "NVPCF:Disable", "Write:0x22=0x00", "NVPCF:Enable"], calls);
        Assert.False(store.IsDisabledByApp);
    }

    [Fact]
    public async Task DgpuOn_UsesRecoveryPathAfterBiosChange_WhenAppTurnedDgpuOff()
    {
        var calls = new List<string>();
        var channel = new FakeDgpuChannel(calls) { WriteBlockReason = "BIOS changed to FD13" };
        var nvpcf = new FakeNvpcf(calls);
        var store = new MemoryOffStateStore { IsDisabledByApp = true };
        var audit = new MemoryAuditLog();
        var service = new Clv0001DgpuPowerControlService(
            channel, nvpcf, new StaticDgpuMonitor(DgpuPowerState.AwakeD0),
            () => calls.Add("NVML:Shutdown"), audit,
            delayAsync: (_, _) => Task.CompletedTask,
            offStateStore: store);

        var result = await service.SetDgpuEnabledAsync(true);

        Assert.True(result.Succeeded);
        Assert.True(result.VerifiedTargetState);
        Assert.Equal(["Recovery:0x22=0x01", "PCIe:Reenumerate", "NVPCF:Enable"], calls);
        Assert.False(store.IsDisabledByApp);
        Assert.Contains(audit.Entries, e => e.ResultDetail.Contains("Recovery path", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task DgpuOff_ConfirmsWhenActiveGpuAppsExist_AndRespectsCancel()
    {
        var calls = new List<string>();
        var channel = new FakeDgpuChannel(calls);
        var nvpcf = new FakeNvpcf(calls);
        var store = new MemoryOffStateStore();
        var audit = new MemoryAuditLog();
        var promptedApps = new List<string>();

        using var vm = new MainViewModel(
            new JsonUserPreferencesService(),
            new JsonFanPresetService(auditLog: audit),
            powerOverlayService: new WindowsPowerOverlayService(setOverlayNative: _ => 0, auditLog: audit),
            dgpuDeps: new MainViewModel.DgpuPowerDependencies(
                DgpuPowerMonitor: new StaticDgpuMonitor(DgpuPowerState.HardwareGated),
                NvpcfController: nvpcf,
                IsElevated: () => true,
                AuditLog: audit,
                OffStateStore: store,
                GetActiveGpuProcesses: () => ["blender", "obs64"],
                ConfirmDgpuOff: apps => { promptedApps.AddRange(apps); return false; },
                DgpuPowerControlService: new Clv0001DgpuPowerControlService(
                    channel, nvpcf, new StaticDgpuMonitor(DgpuPowerState.HardwareGated),
                    () => calls.Add("NVML:Shutdown"), audit,
                    delayAsync: (_, _) => Task.CompletedTask,
                    offStateStore: store)));

        var ok = await vm.SetDgpuEnabledAsync(false);

        Assert.False(ok);
        Assert.Equal(["blender", "obs64"], promptedApps);
        Assert.Empty(calls);
        Assert.Contains("cancelled", vm.DgpuToggleStatus, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task NvmlGpuTuningService_QueuesPendingResetWhenAsleep_AndFlushesOnWake()
    {
        var dgpuAwake = true;
        var backend = new FakeNvmlBackend();
        using var service = new NvmlGpuTuningService(
            new MemoryAuditLog(),
            () => true,
            () => dgpuAwake,
            backend,
            new NoOpOffsetProvider());

        Assert.True((await service.ApplyTuningAsync(0, 0, 1800)).Success);
        Assert.True(service.HasSessionOverride);

        dgpuAwake = false;
        var asleepReset = await service.ResetToStockAsync();
        Assert.False(asleepReset.Success);
        Assert.True(service.HasSessionOverride);
        Assert.True(service.HasPendingHardwareReset);
        Assert.Equal(0, backend.UnlockCalls);
        Assert.Contains("queued", asleepReset.Message, StringComparison.OrdinalIgnoreCase);

        dgpuAwake = true;
        var flushed = await service.FlushPendingResetIfAwakeAsync();
        Assert.True(flushed.Success);
        Assert.False(service.HasSessionOverride);
        Assert.False(service.HasPendingHardwareReset);
        Assert.Equal(1, backend.UnlockCalls);
    }

    [Fact]
    public async Task SmartAutoApplyQueue_MergesPendingTierTransitionWithLaterFanFloorTransition()
    {
        var firstEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseFirst = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var secondApplied = new TaskCompletionSource<SmartAutoDecision>(TaskCreationOptions.RunContinuationsAsynchronously);
        var callCount = 0;

        using var queue = new SmartAutoApplyQueue(
            async (req, _) =>
            {
                var n = Interlocked.Increment(ref callCount);
                if (n == 1)
                {
                    firstEntered.TrySetResult();
                    await releaseFirst.Task;
                }
                else
                {
                    secondApplied.TrySetResult(req.Decision);
                }
            },
            () => false);

        SmartAutoApplyRequest Make(AdaptiveTier tier, bool isTier, bool isFan, bool switchHz = false, uint? hz = null) =>
            new(
                new SmartAutoDecision(
                    tier, SmartAutoV2Evaluator.GetTierFanFloor(tier), SmartAutoV2Evaluator.GetTierFanFloor(tier),
                    SmartAutoFanFloor.Silent, SmartAutoFanFloor.Silent, isTier, isFan,
                    AdaptiveTier.Entertainment, SmartAutoFanFloor.Silent, switchHz, hz,
                    true, true, true, true, false, false, tier.ToString()),
                new SmartAutoSensorSnapshot(
                    true, false, true, true, true, true,
                    20, 55, true, 50, true, 5, true, true, false,
                    "explorer", 100, false, false, false, false, 0, false, true, false, DgpuPowerState.AwakeD0),
                DateTimeOffset.UtcNow);

        queue.Enqueue(Make(AdaptiveTier.Entertainment, true, false));
        await firstEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));

        // Enqueue a tier transition, then a fan-only transition, then an Hz-only transition.
        queue.Enqueue(Make(AdaptiveTier.Study, isTier: true, isFan: false));
        queue.Enqueue(Make(AdaptiveTier.Study, isTier: false, isFan: true));
        queue.Enqueue(Make(AdaptiveTier.Study, isTier: false, isFan: false, switchHz: true, hz: 60));

        releaseFirst.TrySetResult();
        var merged = await secondApplied.Task.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Equal(AdaptiveTier.Study, merged.PowerTier);
        Assert.True(merged.IsTierTransition);
        Assert.True(merged.IsFanFloorTransition);
        Assert.True(merged.ShouldSwitchRefreshRate);
        Assert.Equal((uint)60, merged.TargetRefreshRateHz);
    }

    [Fact]
    public void Optimizer_ShouldLowerPriority_NeverRaisesIdleOrBelowNormal()
    {
        Assert.False(SystemOptimizerService.ShouldLowerPriority(ProcessPriorityClass.Idle));
        Assert.False(SystemOptimizerService.ShouldLowerPriority(ProcessPriorityClass.BelowNormal));
        Assert.True(SystemOptimizerService.ShouldLowerPriority(ProcessPriorityClass.Normal));
        Assert.True(SystemOptimizerService.ShouldLowerPriority(ProcessPriorityClass.AboveNormal));
        Assert.True(SystemOptimizerService.ShouldLowerPriority(ProcessPriorityClass.High));
    }

    [Fact]
    public async Task WindowsCpuTuningService_SavesOriginalAcDcAndRevertsOnShutdown()
    {
        var scheme = Guid.NewGuid();
        var backend = new FakeCpuTuningBackend(scheme)
        {
            AcTurbo = 2, DcTurbo = 0,
            AcEpp = 35, DcEpp = 70,
            AcMax = 99, DcMax = 80
        };
        var service = new WindowsCpuTuningService(new MemoryAuditLog(), () => true, backend);

        Assert.False(service.HasSessionOverride);
        Assert.True((await service.ApplyAsync(CpuTurboBoostMode.Disabled, 85, 75)).Succeeded);
        Assert.True(service.HasSessionOverride);
        Assert.Equal(0u, backend.AcTurbo);
        Assert.Equal(85u, backend.AcEpp);
        Assert.Equal(75u, backend.AcMax);

        var reverted = await service.AutoRevertOnShutdownAsync();
        Assert.True(reverted.Succeeded);
        Assert.False(service.HasSessionOverride);
        Assert.Equal(2u, backend.AcTurbo);
        Assert.Equal(0u, backend.DcTurbo);
        Assert.Equal(35u, backend.AcEpp);
        Assert.Equal(70u, backend.DcEpp);
        Assert.Equal(99u, backend.AcMax);
        Assert.Equal(80u, backend.DcMax);
    }

    [Fact]
    public async Task NvmlGpuTuningService_RunSerialized_EnforcesMaxQueueDepth()
    {
        var entered = new ManualResetEventSlim(false);
        var release = new ManualResetEventSlim(false);
        var backend = new FakeNvmlBackend
        {
            OnLockClocks = () => { entered.Set(); release.Wait(TimeSpan.FromSeconds(5)); }
        };
        using var service = new NvmlGpuTuningService(
            new MemoryAuditLog(), () => true, () => true, backend, new NoOpOffsetProvider());

        var tasks = new List<Task<GpuTuningResult>>();
        tasks.Add(service.ApplyTuningAsync(0, 0, 1800));
        Assert.True(entered.Wait(TimeSpan.FromSeconds(2)));

        for (var i = 0; i < NvmlGpuTuningService.MaxQueuedOperations + 10; i++)
            tasks.Add(service.ApplyTuningAsync(0, 0, 1800));

        release.Set();
        var results = await Task.WhenAll(tasks);

        Assert.Contains(results, r => !r.Success && r.Message.Contains("queue busy", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void SafeLocalFileGuard_AndDiagnosticLogReverseTail_WorkAndRotateCleanly()
    {
        var profilePath = Path.Combine(_tempDir, "startup-profile.json");
        SafeLocalFileGuard.SafeWriteAllTextAtomic(profilePath, "{\"RestoreOnStartup\":false}");
        Assert.True(SafeLocalFileGuard.TryReadSafeText(profilePath, 1024, out var text, out var err));
        Assert.Null(err);
        Assert.Contains("RestoreOnStartup", text);

        var logPath = Path.Combine(_tempDir, "tail-test.log");
        File.WriteAllLines(logPath, Enumerable.Range(1, 500).Select(i => $"line-{i:D4}"));
        var tail = DiagnosticLogService.ReadLastLinesReverse(logPath, 5);
        Assert.Equal(["line-0496", "line-0497", "line-0498", "line-0499", "line-0500"], tail);

        var audit = new FileControlAuditLog(_tempDir);
        audit.Write(new ControlAuditEntry(DateTimeOffset.UtcNow, "Test", ControlAction.Applied, "A", "B", "OK"));
        Assert.Single(audit.ReadRecent(10));
    }

    [Fact]
    public void MainViewModel_UnknownBatteryErrorState_DoesNotAssumeAcPower()
    {
        using var vm = new MainViewModel(
            new JsonUserPreferencesService(),
            new JsonFanPresetService(auditLog: new MemoryAuditLog()),
            powerOverlayService: new WindowsPowerOverlayService(setOverlayNative: _ => 0, auditLog: new MemoryAuditLog()));

        // Explicitly errored ("N/A") with no prior AC state -> conservative Battery.
        vm.BatteryTelemetry.GetType().GetProperty("PowerSource")!.SetValue(vm.BatteryTelemetry, "N/A");
        Assert.True(vm.IsOnBatteryPower());
    }

    private sealed class FakeDgpuChannel(List<string> calls) : IClv0001SystemControlChannel
    {
        public bool HasWriteAccess => true;
        public string? WriteBlockReason { get; set; }
        public Clv0001ProviderStatus NextWriteStatus { get; set; } = Clv0001ProviderStatus.Available;

        public Clv0001IoctlResult ReadSystemCommand(byte subCommand) =>
            new(Clv0001ProviderStatus.Unavailable, "unused");

        public Clv0001IoctlResult WriteSystemCommand(byte subCommand, ReadOnlySpan<byte> arguments)
        {
            calls.Add($"Write:0x{subCommand:X2}=0x{arguments[0]:X2}");
            return new Clv0001IoctlResult(NextWriteStatus, NextWriteStatus == Clv0001ProviderStatus.Available ? "OK" : "Failed");
        }

        public Clv0001IoctlResult WriteRecoveryDgpuOn()
        {
            calls.Add("Recovery:0x22=0x01");
            return new Clv0001IoctlResult(Clv0001ProviderStatus.Available, "Recovered");
        }
    }

    private sealed class FakeNvpcf(List<string> calls) : INvpcfDeviceController
    {
        public bool DisableNvpcf() { calls.Add("NVPCF:Disable"); return true; }
        public bool EnableNvpcf() { calls.Add("NVPCF:Enable"); return true; }
        public bool ReenumeratePcieBus() { calls.Add("PCIe:Reenumerate"); return true; }
    }

    private sealed class StaticDgpuMonitor(DgpuPowerState state) : IDgpuPowerStateMonitor
    {
        public void InvalidateCache() { }
        public DgpuPowerState QueryPowerState() => state;
    }

    private sealed class MemoryOffStateStore : IDgpuOffStateStore
    {
        public bool IsDisabledByApp { get; set; }
        public void SetDisabledByApp(bool disabled) => IsDisabledByApp = disabled;
    }

    private sealed class MemoryAuditLog : IControlAuditLog
    {
        public List<ControlAuditEntry> Entries { get; } = [];
        public string FilePath => "memory://audit";
        public void Write(ControlAuditEntry entry) => Entries.Add(entry);
        public IReadOnlyList<string> ReadRecent(int count) => Entries.TakeLast(count).Select(FileControlAuditLog.Format).ToArray();
    }

    private sealed class FakeNvmlBackend : INvmlBackend
    {
        public int UnlockCalls { get; private set; }
        public Action? OnLockClocks { get; set; }
        public int EnsureInitialized(out nint deviceHandle) { deviceHandle = 1; return 0; }
        public int SetGpcClkVfOffset(nint device, int offsetMHz) => 3;
        public int SetMemClkVfOffset(nint device, int offsetMHz) => 3;
        public int SetGpuLockedClocks(nint device, uint minClockMHz, uint maxClockMHz) { OnLockClocks?.Invoke(); return 0; }
        public int ResetGpuLockedClocks(nint device) { UnlockCalls++; return 0; }
        public int GetPowerManagementLimitConstraints(nint device, out uint minLimitMw, out uint maxLimitMw) { minLimitMw = 45000; maxLimitMw = 75000; return 0; }
        public int GetPowerManagementLimit(nint device, out uint limitMw) { limitMw = 75000; return 0; }
        public int SetPowerManagementLimit(nint device, uint limitMw) => 0;
        public void Dispose() { }
    }

    private sealed class NoOpOffsetProvider : IGpuClockOffsetProvider
    {
        public GpuClockOffsetResult ProbeCapabilities() => new(false, false, true, "VBIOS locked");
        public GpuClockOffsetResult ApplyClockOffsets(int coreOffsetMHz, int memoryOffsetMHz) => new(false, false, true, "VBIOS locked");
        public void Dispose() { }
    }

    private sealed class FakeCpuTuningBackend(Guid scheme) : IWindowsCpuTuningBackend
    {
        public uint AcTurbo { get; set; }
        public uint DcTurbo { get; set; }
        public uint AcEpp { get; set; }
        public uint DcEpp { get; set; }
        public uint AcMax { get; set; }
        public uint DcMax { get; set; }

        public bool TryGetActiveScheme(out Guid schemeGuid) { schemeGuid = scheme; return true; }

        public uint ReadAcValueIndex(Guid schemeGuid, Guid subGroupGuid, Guid settingGuid, out uint value)
        {
            value = settingGuid == WindowsCpuTuningService.PerfBoostModeGuid ? AcTurbo
                : settingGuid == WindowsCpuTuningService.PerfEppGuid ? AcEpp
                : AcMax;
            return 0;
        }

        public uint ReadDcValueIndex(Guid schemeGuid, Guid subGroupGuid, Guid settingGuid, out uint value)
        {
            value = settingGuid == WindowsCpuTuningService.PerfBoostModeGuid ? DcTurbo
                : settingGuid == WindowsCpuTuningService.PerfEppGuid ? DcEpp
                : DcMax;
            return 0;
        }

        public uint WriteAcValueIndex(Guid schemeGuid, Guid subGroupGuid, Guid settingGuid, uint value)
        {
            if (settingGuid == WindowsCpuTuningService.PerfBoostModeGuid) AcTurbo = value;
            else if (settingGuid == WindowsCpuTuningService.PerfEppGuid) AcEpp = value;
            else AcMax = value;
            return 0;
        }

        public uint WriteDcValueIndex(Guid schemeGuid, Guid subGroupGuid, Guid settingGuid, uint value)
        {
            if (settingGuid == WindowsCpuTuningService.PerfBoostModeGuid) DcTurbo = value;
            else if (settingGuid == WindowsCpuTuningService.PerfEppGuid) DcEpp = value;
            else DcMax = value;
            return 0;
        }

        public uint SetActiveScheme(Guid schemeGuid) => 0;
    }
}
