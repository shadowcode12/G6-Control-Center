using G6ControlCenter.Services;
using G6ControlCenter.UI;

namespace G6ControlCenter.Tests;

public sealed class V220PolishTests
{
    [Fact]
    public void RollingHistoryBuffer_FixedScaleKeepsSmallFanJitterFlat()
    {
        var buffer = new RollingHistoryBuffer(60);
        buffer.Add(2390);
        buffer.Add(2405);
        buffer.Add(2420);

        var points = buffer.GetNormalizedPoints(width: 360, height: 52, fixedMin: 0, fixedMax: 6500);
        Assert.Equal(3, points.Count);

        var minY = points.Min(p => p.Y);
        var maxY = points.Max(p => p.Y);
        // 30 RPM swing out of 6500 RPM should be < 0.5 px on a 52 px graph
        Assert.True(maxY - minY < 1.0, $"Expected nearly flat line, got deltaY={maxY - minY:F2}");
    }

    [Fact]
    public async Task GpuTuningViewModel_DisablesOffsetsWhenVbiosLockedButKeepsClockCapEnabled()
    {
        var backend = new FakeNvmlBackend();
        var offsets = new VbiosLockedOffsetProvider();
        var audit = new FakeAuditLog();
        using var service = new NvmlGpuTuningService(audit, () => true, () => true, backend, offsets);
        using var vm = new GpuTuningViewModel(service, () => true, () => true);

        Assert.True(vm.AreGpuOffsetsEditable);
        Assert.True(vm.CanApplyGpuClockCap);

        // Attempt an offset write -> NVAPI reports VBIOS-locked (-1)
        vm.CoreOffsetMHz = 120;
        await vm.ApplyTuningAsync();

        Assert.True(vm.IsOffsetsVbiosLocked);
        Assert.False(vm.AreGpuOffsetsEditable);
        Assert.True(vm.CanApplyGpuClockCap);

        // Quick clock cap still works cleanly without failing on VBIOS-locked offsets
        await vm.ApplyClockCapQuickAsync(1800);
        Assert.Contains("Lock:1800", backend.Calls);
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
