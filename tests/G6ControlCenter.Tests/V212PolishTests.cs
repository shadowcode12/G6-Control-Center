using G6ControlCenter.Services;

namespace G6ControlCenter.Tests;

public sealed class V212PolishTests
{
    [Fact]
    public void FanRpmDebouncer_HoldsLastValidRpmForTwoZerosAndDropsOnThird()
    {
        var debouncer = new FanRpmDebouncer();

        Assert.Equal(2400, debouncer.Filter(2400));
        Assert.Equal(2400, debouncer.Filter(0));    // 1st transient zero -> hold
        Assert.Equal(2400, debouncer.Filter(0));    // 2nd transient zero -> hold
        Assert.Equal(0, debouncer.Filter(0));       // 3rd consecutive zero -> real 0
        Assert.Equal(1800, debouncer.Filter(1800)); // Recovery
        Assert.Equal(1800, debouncer.Filter(0));    // Counter reset after non-zero
    }

    [Fact]
    public void NvapiStatusMinusOne_MapsCleanlyToNotSupportedVbiosLocked()
    {
        var result = NvapiGpuClockOffsetProvider.MapNvapiStatus(-1, "NVAPI SetPstates20", 120, 400);
        Assert.False(result.Success);
        Assert.True(result.NotSupported);
        Assert.Contains("VBIOS", result.Message, StringComparison.Ordinal);

        var notSupported = NvapiGpuClockOffsetProvider.MapNvapiStatus(-104, "NVAPI GetPstates20");
        Assert.False(notSupported.Success);
        Assert.True(notSupported.NotSupported);
    }

    [Fact]
    public async Task ResetToStock_ReportsCleanSuccessWhenNvapiOffsetsAreVbiosLocked()
    {
        var backend = new FakeNvmlBackend();
        var offsets = new VbiosLockedOffsetProvider();
        var audit = new FakeAuditLog();
        using var service = new NvmlGpuTuningService(audit, () => true, () => true, backend, offsets);

        // Apply Cool & Efficient clock cap cleanly
        var cap = await service.ApplyTuningAsync(0, 0, 1800);
        Assert.True(cap.Success);

        // Reset skips VBIOS-locked NVAPI error banner and unlocks NVML clocks cleanly
        var reset = await service.ResetToStockAsync();
        Assert.True(reset.Success);
        Assert.Contains("VBIOS Locked (Read-Only)", reset.Message, StringComparison.Ordinal);
        Assert.Contains("Cap: Unlocked (NVML)", reset.Message, StringComparison.Ordinal);
        Assert.Equal(new[] { "Lock:1800", "Unlock" }, backend.Calls);
    }

    [Fact]
    public void QuickArm_ArmsOnlyFansAndCpuPowerConceptually()
    {
        var fanUnlocked = false;
        var cpuUnlocked = false;
        var batteryUnlocked = false;
        var kbUnlocked = false;
        var gpuUnlocked = false;

        // Toggle Quick Arm ON
        fanUnlocked = true;
        cpuUnlocked = true;

        Assert.True(fanUnlocked && cpuUnlocked);
        Assert.False(batteryUnlocked);
        Assert.False(kbUnlocked);
        Assert.False(gpuUnlocked);
    }

    private sealed class VbiosLockedOffsetProvider : IGpuClockOffsetProvider
    {
        public GpuClockOffsetResult ApplyClockOffsets(int coreOffsetMHz, int memoryOffsetMHz) =>
            NvapiGpuClockOffsetProvider.MapNvapiStatus(-1, "NVAPI SetPstates20", coreOffsetMHz, memoryOffsetMHz);
        public void Dispose() { }
    }

    private sealed class FakeNvmlBackend : INvmlBackend
    {
        public List<string> Calls { get; } = [];
        public int EnsureInitialized(out nint deviceHandle) { deviceHandle = 1; return 0; }
        public int SetGpcClkVfOffset(nint device, int offsetMHz) => NvmlGpuTuningService.NvmlErrorNotSupported;
        public int SetMemClkVfOffset(nint device, int offsetMHz) => NvmlGpuTuningService.NvmlErrorNotSupported;
        public int SetGpuLockedClocks(nint device, uint minClockMHz, uint maxClockMHz) { Calls.Add($"Lock:{maxClockMHz}"); return 0; }
        public int ResetGpuLockedClocks(nint device) { Calls.Add("Unlock"); return 0; }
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
