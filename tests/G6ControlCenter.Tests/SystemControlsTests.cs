using System.Buffers.Binary;
using G6ControlCenter.Models;
using G6ControlCenter.Services;

namespace G6ControlCenter.Tests;

public sealed class SystemControlsTests
{
    private const int PayloadOffset = 0x22;
    private static readonly Guid ExpectedDsmGuid = new("93f224e4-fbdc-4bbf-add6-db71bdc0afad");

    [Fact]
    public void PacketBuilders_EncodeVerifiedCmd4PayloadsAndPassAllowlistChecks()
    {
        var readBattery = Clv0001SystemControlPacketBuilder.BuildReadBatteryModeInput();
        AssertHeader(readBattery);
        Assert.Equal(0x15, readBattery[PayloadOffset]);
        Assert.True(Clv0001SystemControlPacketBuilder.IsAllowedReadInput(4, readBattery));

        var setBattery = Clv0001SystemControlPacketBuilder.BuildSetBatteryModeInput(2);
        AssertHeader(setBattery);
        Assert.Equal(new byte[] { 0x16, 0x02 }, setBattery[PayloadOffset..(PayloadOffset + 2)]);
        Assert.True(Clv0001SystemControlPacketBuilder.IsAllowedWriteInput(4, setBattery));

        var flexi = Clv0001SystemControlPacketBuilder.BuildSetFlexiChargerInput(2, 75, 80);
        AssertHeader(flexi);
        Assert.Equal(new byte[] { 0x1F, 0x02, 75, 80 }, flexi[PayloadOffset..(PayloadOffset + 4)]);
        Assert.True(Clv0001SystemControlPacketBuilder.IsAllowedWriteInput(4, flexi));

        var readPower = Clv0001SystemControlPacketBuilder.BuildReadPowerModeInput();
        AssertHeader(readPower);
        Assert.Equal(0x36, readPower[PayloadOffset]);
        Assert.True(Clv0001SystemControlPacketBuilder.IsAllowedReadInput(4, readPower));

        var setPower = Clv0001SystemControlPacketBuilder.BuildSetPowerModeInput(3);
        AssertHeader(setPower);
        Assert.Equal(new byte[] { 0x37, 0x03 }, setPower[PayloadOffset..(PayloadOffset + 2)]);
        Assert.True(Clv0001SystemControlPacketBuilder.IsAllowedWriteInput(4, setPower));
    }

    [Theory]
    [InlineData(0x00)]
    [InlineData(0x14)]
    [InlineData(0x16)]
    [InlineData(0x1F)]
    [InlineData(0x37)]
    [InlineData(0xFF)]
    public void ReadSubCommandAllowlist_RejectsUnapprovedSubCommands(byte subCommand)
    {
        Assert.Throws<InvalidOperationException>(() =>
            Clv0001SystemControlPacketBuilder.BuildReadSystemCommandInput(subCommand));
    }

    [Theory]
    [InlineData(0x00)]
    [InlineData(0x15)]
    [InlineData(0x17)]
    [InlineData(0x1E)]
    [InlineData(0x36)]
    [InlineData(0x38)]
    [InlineData(0xFF)]
    public void WriteSubCommandAllowlist_RejectsUnapprovedSubCommands(byte subCommand)
    {
        Assert.Throws<InvalidOperationException>(() =>
            Clv0001SystemControlPacketBuilder.BuildWriteSystemCommandInput(subCommand, [0x01]));
    }

    [Theory]
    [InlineData(39, 80)]
    [InlineData(0, 50)]
    [InlineData(80, 80)]
    [InlineData(85, 80)]
    [InlineData(76, 80)]
    [InlineData(75, 101)]
    public void BatteryThresholdValidation_RejectsUnsafeRanges(int start, int stop)
    {
        Assert.False(Clv0001SystemControlPacketBuilder.ValidateBatteryThresholds(start, stop, out var error));
        Assert.False(string.IsNullOrWhiteSpace(error));

        if (start is >= 0 and <= 255 && stop is >= 0 and <= 255)
        {
            Assert.Throws<ArgumentOutOfRangeException>(() =>
                Clv0001SystemControlPacketBuilder.BuildSetFlexiChargerInput(2, (byte)start, (byte)stop));
        }
    }

    [Theory]
    [InlineData(40, 45)]
    [InlineData(75, 80)]
    [InlineData(95, 100)]
    [InlineData(40, 100)]
    public void BatteryThresholdValidation_AcceptsValidRanges(int start, int stop)
    {
        Assert.True(Clv0001SystemControlPacketBuilder.ValidateBatteryThresholds(start, stop, out var error));
        Assert.Null(error);
    }

    [Fact]
    public void ResponseParsers_DecodeBatteryAndPowerModePayloads()
    {
        Assert.True(Clv0001SystemControlPacketBuilder.TryParseBatteryModeResponse([0x02, 0x07], out var battery));
        Assert.NotNull(battery);
        Assert.Equal(2, battery!.CurrentMode);
        Assert.Equal(0x07, battery.SupportedModesMask);
        Assert.True(battery.SupportsMode(0));
        Assert.True(battery.SupportsMode(1));
        Assert.True(battery.SupportsMode(2));
        Assert.False(battery.SupportsMode(3));
        Assert.False(Clv0001SystemControlPacketBuilder.TryParseBatteryModeResponse([0x01], out _));

        Assert.True(Clv0001SystemControlPacketBuilder.TryParsePowerModeResponse([0x03, 0x04], out var power));
        Assert.NotNull(power);
        Assert.Equal(3, power!.CurrentModeIndex);
        Assert.Equal(4, power.ModeCount);
        Assert.Equal("Performance", power.CurrentModeName);
        Assert.Equal(4, power.SupportedModes.Count);

        Assert.True(Clv0001SystemControlPacketBuilder.TryParsePowerModeResponse([0x03, 0x03], out var maxEncoded));
        Assert.NotNull(maxEncoded);
        Assert.Equal(4, maxEncoded!.SupportedModes.Count);
        Assert.False(Clv0001SystemControlPacketBuilder.TryParsePowerModeResponse([0x00, 0x00], out _));
    }

    [Fact]
    public async Task BatteryService_AllowsReadWhileLockedBlocksWritesAndAuditsWhenArmed()
    {
        var unlocked = false;
        var channel = new FakeSystemChannel { BatteryPayload = [0x00, 0x07] };
        var audit = new FakeAuditLog();
        var service = new Clv0001BatteryChargeControlService(channel, audit, () => unlocked);

        var read = await service.ReadModeAsync();
        Assert.True(read.Succeeded);
        Assert.Equal(new[] { "Read:0x15" }, channel.Calls);

        await Assert.ThrowsAsync<InvalidOperationException>(() => service.SetModeAsync(2));
        await Assert.ThrowsAsync<InvalidOperationException>(() => service.SetFlexiChargerThresholdsAsync(2, 75, 80));
        Assert.Equal(new[] { "Read:0x15" }, channel.Calls);
        Assert.Empty(audit.Entries);

        unlocked = true;
        var setFlexi = await service.SetFlexiChargerThresholdsAsync(2, 75, 80);
        Assert.True(setFlexi.Succeeded);
        Assert.Equal(new[] { "Read:0x15", "Write:0x1F:02-4B-50", "Read:0x15" }, channel.Calls);
        Assert.Equal(new[] { ControlAction.Requested, ControlAction.Applied }, audit.Entries.Select(e => e.Action));
        Assert.Equal((byte)75, service.CurrentState?.StartPercent);
        Assert.Equal((byte)80, service.CurrentState?.StopPercent);
    }

    [Fact]
    public async Task PowerModeService_AllowsReadWhileLockedBlocksWritesValidatesIndexAndAudits()
    {
        var unlocked = false;
        var channel = new FakeSystemChannel { PowerPayload = [0x02, 0x04] };
        var audit = new FakeAuditLog();
        var service = new Clv0001OemPowerModeService(channel, audit, () => unlocked);

        var read = await service.ReadModeAsync();
        Assert.True(read.Succeeded);
        Assert.Equal("Entertainment", service.CurrentState?.CurrentModeName);

        await Assert.ThrowsAsync<InvalidOperationException>(() => service.SetModeAsync(3));
        Assert.Empty(audit.Entries);

        unlocked = true;
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => service.SetModeAsync(9));

        var set = await service.SetModeAsync(3);
        Assert.True(set.Succeeded);
        Assert.Equal(new[] { "Read:0x36", "Write:0x37:03", "Read:0x36" }, channel.Calls);
        Assert.Equal(new[] { ControlAction.Requested, ControlAction.Applied }, audit.Entries.Select(e => e.Action));
    }

    [Fact]
    public async Task DisplayRefreshService_Toggles60And165AuditsAndRevertsOnApplyError()
    {
        var backend = new FakeDisplayBackend(
            new DisplayMode(1920, 1080, 32, 60),
            [
                new DisplayMode(1920, 1080, 32, 60),
                new DisplayMode(1920, 1080, 32, 165)
            ]);
        var audit = new FakeAuditLog();
        var service = new Win32DisplayRefreshService(backend, audit);

        Assert.Equal([60u, 165u], service.GetSupportedRefreshRates());
        Assert.Equal(165u, service.GetAlternateRefreshRate());

        var toggle = await service.TogglePrimaryRefreshRateAsync();
        Assert.True(toggle.Succeeded);
        Assert.Equal(165u, backend.CurrentMode.RefreshRate);
        Assert.Equal(60u, service.GetAlternateRefreshRate());
        Assert.Equal(new[] { ControlAction.Requested, ControlAction.Applied }, audit.Entries.Select(e => e.Action));

        audit.Entries.Clear();
        backend.NextApplyResult = -1;
        var failed = await service.SwitchRefreshRateAsync(60);
        Assert.False(failed.Succeeded);
        Assert.Equal(165u, backend.CurrentMode.RefreshRate);
        Assert.Equal(new[] { ControlAction.Requested, ControlAction.Failed }, audit.Entries.Select(e => e.Action));
    }

    private static void AssertHeader(byte[] input)
    {
        Assert.Equal(Clv0001TelemetryPacketParser.InputBufferLength, input.Length);
        Assert.Equal(ExpectedDsmGuid, new Guid(input[..16]));
        Assert.Equal(0u, BinaryPrimitives.ReadUInt32LittleEndian(input.AsSpan(0x10, 4)));
        Assert.True(input.AsSpan(0x14, 4).SequenceEqual("_DSM"u8));
        Assert.Equal(4, BinaryPrimitives.ReadInt32LittleEndian(input.AsSpan(0x18, 4)));
        Assert.Equal((ushort)0x0104, BinaryPrimitives.ReadUInt16LittleEndian(input.AsSpan(0x1C, 2)));
        Assert.Equal((ushort)2, BinaryPrimitives.ReadUInt16LittleEndian(input.AsSpan(0x1E, 2)));
        Assert.Equal((ushort)256, BinaryPrimitives.ReadUInt16LittleEndian(input.AsSpan(0x20, 2)));
    }

    private sealed class FakeSystemChannel : IClv0001SystemControlChannel
    {
        public bool HasWriteAccess => true;
        public List<string> Calls { get; } = [];
        public byte[] BatteryPayload { get; set; } = [0x00, 0x07];
        public byte[] PowerPayload { get; set; } = [0x00, 0x04];

        public Clv0001IoctlResult ReadSystemCommand(byte subCommand)
        {
            _ = Clv0001SystemControlPacketBuilder.BuildReadSystemCommandInput(subCommand);
            Calls.Add($"Read:0x{subCommand:X2}");
            var payload = subCommand == Clv0001SystemControlPacketBuilder.ReadBatteryModeSubCommand
                ? BatteryPayload
                : PowerPayload;
            return new Clv0001IoctlResult(Clv0001ProviderStatus.Available, "ok", payload);
        }

        public Clv0001IoctlResult WriteSystemCommand(byte subCommand, ReadOnlySpan<byte> arguments)
        {
            _ = Clv0001SystemControlPacketBuilder.BuildWriteSystemCommandInput(subCommand, arguments);
            Calls.Add($"Write:0x{subCommand:X2}:{BitConverter.ToString(arguments.ToArray())}");
            if (subCommand == Clv0001SystemControlPacketBuilder.SetBatteryModeSubCommand)
                BatteryPayload = [arguments[0], BatteryPayload[1]];
            else if (subCommand == Clv0001SystemControlPacketBuilder.SetFlexiChargerSubCommand)
                BatteryPayload = [arguments[0], BatteryPayload[1]];
            else if (subCommand == Clv0001SystemControlPacketBuilder.SetPowerModeSubCommand)
                PowerPayload = [arguments[0], PowerPayload[1]];
            return new Clv0001IoctlResult(Clv0001ProviderStatus.Available, "applied");
        }
    }

    private sealed class FakeDisplayBackend(DisplayMode initial, IReadOnlyList<DisplayMode> modes) : IDisplayControlBackend
    {
        public DisplayMode CurrentMode { get; private set; } = initial;
        public int NextApplyResult { get; set; }

        public DisplayMode GetCurrentMode() => CurrentMode;
        public IReadOnlyList<DisplayMode> EnumerateModes() => modes;
        public int TestRefreshRate(uint refreshRate) => 0;

        public int ApplyRefreshRate(uint refreshRate)
        {
            if (NextApplyResult != 0)
            {
                var code = NextApplyResult;
                NextApplyResult = 0;
                return code;
            }

            CurrentMode = CurrentMode with { RefreshRate = refreshRate };
            return 0;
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
