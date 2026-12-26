using G6ControlCenter.Core.Config;
using G6ControlCenter.Models;
using G6ControlCenter.Services;

namespace G6ControlCenter.Tests;

public sealed class Clv0001FanControlServiceTests
{
    [Fact]
    public async Task InitializeAndLockedSessionSendNoWrites()
    {
        var channel = new FakeChannel();
        var audit = new FakeAuditLog();
        var service = new Clv0001FanControlService(channel, audit);

        Assert.False(service.IsUnlocked);
        Assert.True((await service.InitializeAsync()).Succeeded);
        Assert.True((await service.InitializeAsync()).Succeeded);
        Assert.Equal(new[] { "Read:13" }, channel.Calls);
        Assert.Equal(2, service.FactoryFanTable.FanCount);
        Assert.False(service.HasSessionOverride);

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            service.SetFanModeAsync(Clv0001FanMode.Maximum));

        Assert.Equal(new[] { "Read:13" }, channel.Calls);
        Assert.Empty(audit.Entries);
        Assert.False(OemBridgeConfiguration.OEM_BRIDGE_WRITES_ENABLED);
    }

    [Fact]
    public async Task ReadOnlyHandleReportsElevationRequiredAndCannotUnlockWrites()
    {
        var channel = new FakeChannel { HasWriteAccess = false };
        var service = new Clv0001FanControlService(channel, new FakeAuditLog());

        var result = await service.InitializeAsync();

        Assert.False(result.Succeeded);
        Assert.False(service.IsAvailable);
        Assert.Equal("Access Denied — Run Elevated", service.StatusMessage);
        service.SetUnlocked(true);
        Assert.False(service.IsUnlocked);
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            service.SetFanModeAsync(Clv0001FanMode.Maximum));
        Assert.Equal(new[] { "Read:13" }, channel.Calls);
    }

    [Fact]
    public async Task AllowedWritesAreAuditedAndShutdownRestoresAutomatic()
    {
        var channel = new FakeChannel();
        var audit = new FakeAuditLog();
        var service = new Clv0001FanControlService(channel, audit);
        await service.InitializeAsync();
        service.SetUnlocked(true);

        var maximum = await service.SetFanModeAsync(Clv0001FanMode.Maximum);
        Assert.True(maximum.Succeeded);
        Assert.True(service.HasSessionOverride);
        Assert.Equal(Clv0001FanMode.Maximum, service.CurrentMode);
        Assert.Equal("Maximum", service.ModeBadge);
        Assert.Equal(new[] { "Read:13", "Mode:Maximum", "Read:12" }, channel.Calls);
        Assert.Equal(new[] { ControlAction.Requested, ControlAction.Applied }, audit.Entries.Select(entry => entry.Action));
        Assert.NotNull(service.LastReadbackSnapshot);

        var reverted = await service.AutoRevertOnShutdownAsync();
        Assert.True(reverted.Succeeded);
        Assert.False(service.HasSessionOverride);
        Assert.Equal(Clv0001FanMode.Automatic, service.CurrentMode);
        Assert.Equal(0, service.CurrentIncrementPercent);
        Assert.Equal(
            new[] { "Read:13", "Mode:Maximum", "Read:12", "Mode:Automatic", "Increment:0", "Read:12" },
            channel.Calls);
        Assert.Contains(audit.Entries, entry =>
            entry.ControlType == "CLV0001 fan mode" && entry.Action == ControlAction.AutoReverted);
        Assert.Contains(audit.Entries, entry =>
            entry.ControlType == "CLV0001 fan increment" && entry.Action == ControlAction.AutoReverted);
        Assert.False(OemBridgeConfiguration.OEM_BRIDGE_WRITES_ENABLED);
    }

    [Fact]
    public async Task FailedWriteAttemptIsAuditedAndRemainsEligibleForAutoRevert()
    {
        var channel = new FakeChannel { NextWriteStatus = Clv0001ProviderStatus.Unavailable };
        var audit = new FakeAuditLog();
        var service = new Clv0001FanControlService(channel, audit);
        await service.InitializeAsync();
        service.SetUnlocked(true);

        var result = await service.SetFanModeAsync(Clv0001FanMode.Maximum);

        Assert.False(result.Succeeded);
        Assert.True(service.HasSessionOverride);
        Assert.Equal(
            new[] { ControlAction.Requested, ControlAction.Failed },
            audit.Entries.Select(entry => entry.Action));
        Assert.Equal(new[] { "Read:13", "Mode:Maximum" }, channel.Calls);
    }

    [Fact]
    public async Task IncrementRequiresAutomaticModeAndCustomApplyUsesValidatedCurves()
    {
        var channel = new FakeChannel();
        var service = new Clv0001FanControlService(channel, new FakeAuditLog());
        await service.InitializeAsync();
        service.SetUnlocked(true);

        Assert.False((await service.SetFanIncrementAsync(30)).Succeeded);
        Assert.Equal(new[] { "Read:13" }, channel.Calls);

        Assert.True((await service.SetFanModeAsync(Clv0001FanMode.Automatic)).Succeeded);
        Assert.Equal("Automatic", service.ModeBadge);
        Assert.True((await service.SetFanIncrementAsync(30)).Succeeded);
        Assert.Equal("Automatic (+30%)", service.ModeBadge);

        var cpu = service.FactoryFanTable.CpuFan;
        var gpu = service.FactoryFanTable.GpuFan;
        Assert.True((await service.ApplyCustomCurvesAsync(cpu, gpu)).Succeeded);
        Assert.Equal(Clv0001FanMode.Custom, service.CurrentMode);
        Assert.Equal("Custom", service.ModeBadge);
        Assert.Equal(
            new[]
            {
                "Read:13",
                "Mode:Automatic",
                "Increment:0",
                "Read:12",
                "Increment:30",
                "Read:12",
                "Curve",
                "Mode:Custom",
                "Read:12"
            },
            channel.Calls);
    }

    [Fact]
    public async Task ReapplyingAutomaticAlwaysWritesModeAndAppliedIncrementAndAuditsBoth()
    {
        var channel = new FakeChannel();
        var audit = new FakeAuditLog();
        var service = new Clv0001FanControlService(channel, audit);
        await service.InitializeAsync();
        service.SetUnlocked(true);
        Assert.True((await service.SetFanModeAsync(Clv0001FanMode.Automatic)).Succeeded);
        Assert.True((await service.SetFanIncrementAsync(25)).Succeeded);
        channel.Calls.Clear();
        audit.Entries.Clear();

        var result = await service.SetFanModeAsync(Clv0001FanMode.Automatic);

        Assert.True(result.Succeeded);
        Assert.Equal(
            new[] { "Mode:Automatic", "Increment:25", "Read:12" },
            channel.Calls);
        Assert.Equal(
            new[]
            {
                ("CLV0001 fan mode", ControlAction.Requested),
                ("CLV0001 fan mode", ControlAction.Applied),
                ("CLV0001 fan increment", ControlAction.Requested),
                ("CLV0001 fan increment", ControlAction.Applied)
            },
            audit.Entries.Select(entry => (entry.ControlType, entry.Action)));
        Assert.Equal(25, service.CurrentIncrementPercent);
        Assert.Equal("Automatic (+25%)", service.ModeBadge);
    }

    private sealed class FakeChannel : IClv0001FanControlChannel
    {
        private readonly byte[] _factoryPayload = Convert.FromHexString(
            "00000000C80000C80000C800020080062D473C8050A864FF2D473C9450A863FF");

        public List<string> Calls { get; } = [];
        public bool HasWriteAccess { get; set; } = true;
        public Clv0001ProviderStatus NextWriteStatus { get; set; } = Clv0001ProviderStatus.Available;

        public Clv0001IoctlResult ReadCommand(int commandId)
        {
            Calls.Add($"Read:{commandId}");
            return new Clv0001IoctlResult(Clv0001ProviderStatus.Available, "factory table", _factoryPayload);
        }

        public Clv0001IoctlResult SetFanMode(Clv0001FanMode mode)
        {
            Calls.Add($"Mode:{mode}");
            return WriteResult();
        }

        public Clv0001IoctlResult SetFanIncrement(int percent)
        {
            Calls.Add($"Increment:{percent}");
            return WriteResult();
        }

        public Clv0001IoctlResult ApplyCustomCurves(FanCurveProfile cpuCurve, FanCurveProfile gpuCurve)
        {
            Calls.Add("Curve");
            return WriteResult();
        }

        private Clv0001IoctlResult WriteResult() =>
            new(NextWriteStatus, NextWriteStatus == Clv0001ProviderStatus.Available ? "applied" : "write failed");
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
