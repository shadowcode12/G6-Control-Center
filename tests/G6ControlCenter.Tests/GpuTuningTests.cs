using System.Buffers.Binary;
using G6ControlCenter.Services;

namespace G6ControlCenter.Tests;

public sealed class GpuTuningTests
{
    [Theory]
    [InlineData(-251, 0, 0)]
    [InlineData(201, 0, 0)]
    [InlineData(0, -501, 0)]
    [InlineData(0, 1001, 0)]
    [InlineData(0, 0, 1199)]
    [InlineData(0, 0, 2551)]
    public async Task ApplyTuning_RejectsOutOfRangeValuesBeforeCallingProviders(int core, int mem, int lockMHz)
    {
        var backend = new FakeNvmlBackend();
        var offsets = new FakeOffsetProvider();
        var audit = new FakeAuditLog();
        using var service = new NvmlGpuTuningService(audit, () => true, () => true, backend, offsets);

        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => service.ApplyTuningAsync(core, mem, lockMHz));
        Assert.Empty(backend.Calls);
        Assert.Empty(offsets.Calls);
        Assert.Empty(audit.Entries);
    }

    [Fact]
    public void NvapiBuffer_EncodesExactKilohertzDeltasAndP0Domains()
    {
        Assert.Equal(120000, NvapiGpuClockOffsetProvider.ToKilohertz(120));
        Assert.Equal(-250000, NvapiGpuClockOffsetProvider.ToKilohertz(-250));

        var buffer = NvapiGpuClockOffsetProvider.BuildSetPstates20Buffer(120, 400);
        Assert.Equal(NvapiGpuClockOffsetProvider.Pstates20BufferSize, buffer.Length);
        Assert.Equal((uint)NvapiGpuClockOffsetProvider.Pstates20Version, BinaryPrimitives.ReadUInt32LittleEndian(buffer.AsSpan(NvapiGpuClockOffsetProvider.OffsetVersion, 4)));
        Assert.Equal(1u, BinaryPrimitives.ReadUInt32LittleEndian(buffer.AsSpan(NvapiGpuClockOffsetProvider.OffsetNumPstates, 4)));
        Assert.Equal(2u, BinaryPrimitives.ReadUInt32LittleEndian(buffer.AsSpan(NvapiGpuClockOffsetProvider.OffsetNumClocks, 4)));
        Assert.Equal(NvapiGpuClockOffsetProvider.DomainIdGraphics, BinaryPrimitives.ReadUInt32LittleEndian(buffer.AsSpan(NvapiGpuClockOffsetProvider.OffsetPstate0Clock0, 4)));
        Assert.Equal(120000, BinaryPrimitives.ReadInt32LittleEndian(buffer.AsSpan(NvapiGpuClockOffsetProvider.OffsetPstate0Clock0 + 12, 4)));
        Assert.Equal(NvapiGpuClockOffsetProvider.DomainIdMemory, BinaryPrimitives.ReadUInt32LittleEndian(buffer.AsSpan(NvapiGpuClockOffsetProvider.OffsetPstate0Clock0 + NvapiGpuClockOffsetProvider.ClockEntrySize, 4)));
        Assert.Equal(400000, BinaryPrimitives.ReadInt32LittleEndian(buffer.AsSpan(NvapiGpuClockOffsetProvider.OffsetPstate0Clock0 + NvapiGpuClockOffsetProvider.ClockEntrySize + 12, 4)));

        Assert.Throws<ArgumentOutOfRangeException>(() => NvapiGpuClockOffsetProvider.BuildSetPstates20Buffer(-251, 0));
        Assert.Throws<ArgumentOutOfRangeException>(() => NvapiGpuClockOffsetProvider.BuildSetPstates20Buffer(0, 1001));
    }

    [Fact]
    public async Task CoolAndEfficient_AppliesClockCapWithoutCallingOffsetProvider()
    {
        var backend = new FakeNvmlBackend();
        var offsets = new FakeOffsetProvider();
        var audit = new FakeAuditLog();
        using var service = new NvmlGpuTuningService(audit, () => true, () => true, backend, offsets);

        var result = await service.ApplyTuningAsync(0, 0, 1800);
        Assert.True(result.Success);
        Assert.Empty(offsets.Calls);
        Assert.Equal(new[] { "Lock:1800" }, backend.Calls);
        Assert.Contains("Offsets: 0/0", result.Message, StringComparison.Ordinal);
        Assert.Contains("Cap 1800 MHz (NVML)", result.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ApplyTuning_BlocksWhileLockedAndResetsBothNvapiAndNvmlOnExit()
    {
        var unlocked = false;
        var backend = new FakeNvmlBackend();
        var offsets = new FakeOffsetProvider();
        var audit = new FakeAuditLog();
        using var service = new NvmlGpuTuningService(audit, () => unlocked, () => true, backend, offsets);

        await Assert.ThrowsAsync<InvalidOperationException>(() => service.ApplyTuningAsync(120, 400, 0));
        Assert.Empty(offsets.Calls);
        Assert.Empty(backend.Calls);

        unlocked = true;
        var apply = await service.ApplyTuningAsync(120, 400, 1800);
        Assert.True(apply.Success);
        Assert.True(service.HasSessionOverride);
        Assert.Equal(new[] { "Offsets:120/400" }, offsets.Calls);
        Assert.Equal(new[] { "Lock:1800" }, backend.Calls);

        unlocked = false;
        var revert = await service.AutoRevertOnShutdownAsync();
        Assert.True(revert.Success);
        Assert.False(service.HasSessionOverride);
        Assert.Equal(new[] { "Offsets:120/400", "Offsets:0/0" }, offsets.Calls);
        Assert.Equal(new[] { "Lock:1800", "Unlock" }, backend.Calls);
    }

    [Fact]
    public async Task ApplyTuning_NvmlNoPermissionSetsRequiresElevationWithoutCrashing()
    {
        var backend = new FakeNvmlBackend { NextLockResult = NvmlGpuTuningService.NvmlErrorNoPermission };
        var offsets = new FakeOffsetProvider();
        var audit = new FakeAuditLog();
        using var service = new NvmlGpuTuningService(audit, () => true, () => true, backend, offsets);

        var result = await service.ApplyTuningAsync(0, 0, 1800);
        Assert.False(result.Success);
        Assert.True(result.RequiresElevation);
        Assert.True(service.CurrentState.RequiresElevation);
        Assert.Contains("Relaunch as Admin", result.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ApplyTuning_DisablesWritesSafelyWhenDgpuIsGated()
    {
        var backend = new FakeNvmlBackend();
        var offsets = new FakeOffsetProvider();
        var audit = new FakeAuditLog();
        using var service = new NvmlGpuTuningService(audit, () => true, () => false, backend, offsets);

        var result = await service.ApplyTuningAsync(60, 200, 0);
        Assert.False(result.Success);
        Assert.True(result.NotSupported);
        Assert.Contains("dGPU Gated", result.Message, StringComparison.Ordinal);
        Assert.Empty(offsets.Calls);
        Assert.Empty(backend.Calls);
    }

    private sealed class FakeOffsetProvider : IGpuClockOffsetProvider
    {
        public List<string> Calls { get; } = [];

        public GpuClockOffsetResult ApplyClockOffsets(int coreOffsetMHz, int memoryOffsetMHz)
        {
            Calls.Add($"Offsets:{coreOffsetMHz}/{memoryOffsetMHz}");
            return new GpuClockOffsetResult(true, false, false, $"Core {coreOffsetMHz:+#;-#;0} MHz, Mem {memoryOffsetMHz:+#;-#;0} MHz (NVAPI)");
        }

        public void Dispose() { }
    }

    private sealed class FakeNvmlBackend : INvmlBackend
    {
        public List<string> Calls { get; } = [];
        public int NextLockResult { get; set; }

        public int EnsureInitialized(out nint deviceHandle)
        {
            deviceHandle = 1;
            return NvmlGpuTuningService.NvmlSuccess;
        }

        public int SetGpcClkVfOffset(nint device, int offsetMHz) => NvmlGpuTuningService.NvmlErrorNotSupported;
        public int SetMemClkVfOffset(nint device, int offsetMHz) => NvmlGpuTuningService.NvmlErrorNotSupported;

        public int SetGpuLockedClocks(nint device, uint minClockMHz, uint maxClockMHz)
        {
            if (NextLockResult != 0)
                return NextLockResult;
            Calls.Add($"Lock:{maxClockMHz}");
            return NvmlGpuTuningService.NvmlSuccess;
        }

        public int ResetGpuLockedClocks(nint device)
        {
            Calls.Add("Unlock");
            return NvmlGpuTuningService.NvmlSuccess;
        }

        public int GetPowerManagementLimitConstraints(nint device, out uint minLimitMw, out uint maxLimitMw)
        {
            minLimitMw = 60000;
            maxLimitMw = 75000;
            return NvmlGpuTuningService.NvmlSuccess;
        }

        public int GetPowerManagementLimit(nint device, out uint limitMw)
        {
            limitMw = 75000;
            return NvmlGpuTuningService.NvmlSuccess;
        }

        public int SetPowerManagementLimit(nint device, uint limitMw)
        {
            Calls.Add($"Power:{limitMw}");
            return NvmlGpuTuningService.NvmlSuccess;
        }

        public void Dispose() { }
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
