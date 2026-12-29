using System.Buffers.Binary;
using G6ControlCenter.Models;
using G6ControlCenter.Services;
using G6ControlCenter.UI;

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

        var readFlexi = Clv0001SystemControlPacketBuilder.BuildReadFlexiChargerInput();
        AssertHeader(readFlexi);
        Assert.Equal(0x1E, readFlexi[PayloadOffset]);
        Assert.True(Clv0001SystemControlPacketBuilder.IsAllowedReadInput(4, readFlexi));

        var setBattery = Clv0001SystemControlPacketBuilder.BuildSetBatteryModeInput(2);
        AssertHeader(setBattery);
        Assert.Equal(new byte[] { 0x16, 0x02 }, setBattery[PayloadOffset..(PayloadOffset + 2)]);
        Assert.True(Clv0001SystemControlPacketBuilder.IsAllowedWriteInput(4, setBattery));

        var flexiOn = Clv0001SystemControlPacketBuilder.BuildSetFlexiChargerInput(1, 70, 80);
        AssertHeader(flexiOn);
        Assert.Equal(new byte[] { 0x1F, 0x01, 70, 80 }, flexiOn[PayloadOffset..(PayloadOffset + 4)]);
        Assert.True(Clv0001SystemControlPacketBuilder.IsAllowedWriteInput(4, flexiOn));

        var flexiOff = Clv0001SystemControlPacketBuilder.BuildSetFlexiChargerInput(0, 95, 100);
        AssertHeader(flexiOff);
        Assert.Equal(new byte[] { 0x1F, 0x00, 95, 100 }, flexiOff[PayloadOffset..(PayloadOffset + 4)]);
        Assert.True(Clv0001SystemControlPacketBuilder.IsAllowedWriteInput(4, flexiOff));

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
                Clv0001SystemControlPacketBuilder.BuildSetFlexiChargerInput(1, (byte)start, (byte)stop));
        }
    }

    [Theory]
    [InlineData(0x02)]
    [InlineData(0x03)]
    [InlineData(0xFF)]
    public void FlexiChargerPacket_RejectsEnableGreaterThanOne(byte invalidEnable)
    {
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            Clv0001SystemControlPacketBuilder.BuildSetFlexiChargerInput(invalidEnable, 70, 80));
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            Clv0001SystemControlPacketBuilder.BuildWriteSystemCommandInput(
                Clv0001SystemControlPacketBuilder.SetFlexiChargerSubCommand,
                [invalidEnable, 70, 80]));

        var tampered = Clv0001SystemControlPacketBuilder.BuildSetFlexiChargerInput(1, 70, 80);
        tampered[PayloadOffset + 1] = invalidEnable;
        Assert.False(Clv0001SystemControlPacketBuilder.IsAllowedWriteInput(4, tampered));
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
    public void FlexiChargerParser_DecodesExactG6KfCaptureAndFallsBackWhenTablesEmpty()
    {
        var payload = CreateG6KfFlexiPayload(enabled: false, start: 0x5F, stop: 0x64);

        Assert.True(Clv0001SystemControlPacketBuilder.TryParseFlexiChargerResponse(payload, out var state));
        Assert.NotNull(state);
        Assert.False(state!.IsEnabled);
        Assert.Equal((byte)95, state.StartPercent);
        Assert.Equal((byte)100, state.StopPercent);
        Assert.Equal(new byte[] { 40, 50, 60, 70, 80, 95 }, state.SupportedStartPercents);
        Assert.Equal(new byte[] { 60, 70, 80, 90, 100 }, state.SupportedStopPercents);

        Assert.True(Clv0001SystemControlPacketBuilder.TryParseFlexiChargerResponse([0x01, 70, 80], out var shortState));
        Assert.NotNull(shortState);
        Assert.True(shortState!.IsEnabled);
        Assert.Equal(new byte[] { 40, 50, 60, 70, 80, 95 }, shortState.SupportedStartPercents);
        Assert.Equal(new byte[] { 60, 70, 80, 90, 100 }, shortState.SupportedStopPercents);

        Assert.False(Clv0001SystemControlPacketBuilder.TryParseFlexiChargerResponse([0x01, 70], out _));
    }

    [Fact]
    public async Task BatteryService_AllowsReadWhileLockedBlocksWritesAndAuditsWhenArmed()
    {
        var unlocked = false;
        var channel = new FakeSystemChannel
        {
            BatteryPayload = [0x03, 0x00],
            FlexiPayload = CreateG6KfFlexiPayload(enabled: false, start: 95, stop: 100)
        };
        var audit = new FakeAuditLog();
        var service = new Clv0001BatteryChargeControlService(channel, audit, () => unlocked);

        var read = await service.ReadModeAsync();
        Assert.True(read.Succeeded);
        Assert.Equal(new[] { "Read:0x1E", "Read:0x15" }, channel.Calls);
        Assert.Equal(false, service.CurrentState?.IsFlexiChargerEnabled);
        Assert.Equal(new byte[] { 40, 50, 60, 70, 80, 95 }, service.CurrentState?.SupportedStartPercents);
        Assert.Equal(new byte[] { 60, 70, 80, 90, 100 }, service.CurrentState?.SupportedStopPercents);

        await Assert.ThrowsAsync<InvalidOperationException>(() => service.SetModeAsync(0));
        await Assert.ThrowsAsync<InvalidOperationException>(() => service.SetFlexiChargerThresholdsAsync(1, 70, 80));
        Assert.Equal(new[] { "Read:0x1E", "Read:0x15" }, channel.Calls);
        Assert.Empty(audit.Entries);

        unlocked = true;
        var unsupported = await service.SetFlexiChargerThresholdsAsync(1, 75, 80);
        Assert.False(unsupported.Succeeded);
        Assert.Contains("Unsupported Start threshold 75%", unsupported.Message);
        Assert.Equal(new[] { "Read:0x1E", "Read:0x15" }, channel.Calls);

        var setFlexi = await service.SetFlexiChargerThresholdsAsync(1, 70, 80);
        Assert.True(setFlexi.Succeeded);
        Assert.Equal(
            new[] { "Read:0x1E", "Read:0x15", "Write:0x1F:01-46-50", "Read:0x1E" },
            channel.Calls);
        Assert.Equal(new[] { ControlAction.Requested, ControlAction.Applied }, audit.Entries.Select(e => e.Action));
        Assert.Equal(true, service.CurrentState?.IsFlexiChargerEnabled);
        Assert.Equal((byte)70, service.CurrentState?.StartPercent);
        Assert.Equal((byte)80, service.CurrentState?.StopPercent);

        audit.Entries.Clear();
        var disable = await service.SetModeAsync(0);
        Assert.True(disable.Succeeded);
        Assert.Equal(
            new[] { "Read:0x1E", "Read:0x15", "Write:0x1F:01-46-50", "Read:0x1E", "Write:0x1F:00-5F-64", "Read:0x1E" },
            channel.Calls);
        Assert.Equal(false, service.CurrentState?.IsFlexiChargerEnabled);
    }

    [Fact]
    public async Task BatteryService_ReportsFailureWhenEcIgnoresFlexiWrite()
    {
        var channel = new FakeSystemChannel
        {
            BatteryPayload = [0x03, 0x00],
            FlexiPayload = CreateG6KfFlexiPayload(enabled: false, start: 95, stop: 100),
            IgnoreFlexiWrites = true
        };
        var audit = new FakeAuditLog();
        var service = new Clv0001BatteryChargeControlService(channel, audit, () => true);

        Assert.True((await service.ReadModeAsync()).Succeeded);

        var result = await service.SetFlexiChargerThresholdsAsync(1, 70, 80);
        Assert.False(result.Succeeded);
        Assert.Contains("did not apply", result.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(false, service.CurrentState?.IsFlexiChargerEnabled);
        Assert.Equal((byte)95, service.CurrentState?.StartPercent);
        Assert.Equal((byte)100, service.CurrentState?.StopPercent);
        Assert.Equal(new[] { ControlAction.Requested, ControlAction.Failed }, audit.Entries.Select(e => e.Action));
    }

    [Fact]
    public async Task SystemControlsViewModel_DeskCapUses70_80AndFullUses0_95_100()
    {
        var channel = new FakeSystemChannel
        {
            BatteryPayload = [0x03, 0x00],
            FlexiPayload = CreateG6KfFlexiPayload(enabled: false, start: 95, stop: 100)
        };
        var audit = new FakeAuditLog();
        var battery = new Clv0001BatteryChargeControlService(channel, audit, () => true);
        var power = new Clv0001OemPowerModeService(channel, audit, () => true);
        var display = new Win32DisplayRefreshService(
            new FakeDisplayBackend(
                new DisplayMode(1920, 1080, 32, 60),
                [new DisplayMode(1920, 1080, 32, 60), new DisplayMode(1920, 1080, 32, 165)]),
            audit);
        using var vm = new SystemControlsViewModel(battery, power, display, () => true);

        await vm.RefreshBatteryModeAsync();
        Assert.Equal(BatteryLimitProfile.Full100, vm.SelectedBatteryProfile);
        Assert.Equal(95, vm.StartThresholdPercent);
        Assert.Equal(100, vm.StopThresholdPercent);
        Assert.Equal([40, 50, 60, 70, 80, 95], vm.SupportedStartPercents);
        Assert.Equal([60, 70, 80, 90, 100], vm.SupportedStopPercents);
        Assert.Equal("Full Capacity (100%)", vm.BatteryModeReadout);
        Assert.Equal("Full 100%", vm.BatteryCapBadge);

        vm.SelectDeskCapCommand.Execute(null);
        Assert.Equal(70, vm.StartThresholdPercent);
        Assert.Equal(80, vm.StopThresholdPercent);
        await vm.ApplyBatteryLimitAsync();
        Assert.Contains("Write:0x1F:01-46-50", channel.Calls);
        Assert.Equal(BatteryLimitProfile.DeskCap80, vm.SelectedBatteryProfile);
        Assert.Equal("80% Cap (70–80%)", vm.BatteryCapBadge);

        vm.SelectCustomFlexiCommand.Execute(null);
        vm.StartThresholdPercent = 75;
        Assert.False(vm.IsThresholdValid);
        Assert.False(vm.CanApplyBatteryLimit);

        vm.SelectFullModeCommand.Execute(null);
        await vm.ApplyBatteryLimitAsync();
        Assert.Contains("Write:0x1F:00-5F-64", channel.Calls);
        Assert.Equal(BatteryLimitProfile.Full100, vm.SelectedBatteryProfile);

        channel.Calls.Clear();
        await vm.ResetBatteryDefaultAsync();
        Assert.Contains("Write:0x1F:00-5F-64", channel.Calls);
        Assert.Equal(95, vm.StartThresholdPercent);
        Assert.Equal(100, vm.StopThresholdPercent);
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

    private static byte[] CreateG6KfFlexiPayload(bool enabled, byte start, byte stop)
    {
        var payload = new byte[256];
        payload[0] = enabled ? (byte)0x01 : (byte)0x00;
        payload[1] = start;
        payload[2] = stop;
        new byte[] { 0x28, 0x32, 0x3C, 0x46, 0x50, 0x5F }.CopyTo(payload, 0x10);
        new byte[] { 0x3C, 0x46, 0x50, 0x5A, 0x64 }.CopyTo(payload, 0x20);
        return payload;
    }

    private sealed class FakeSystemChannel : IClv0001SystemControlChannel
    {
        public bool HasWriteAccess => true;
        public bool IgnoreFlexiWrites { get; set; }
        public List<string> Calls { get; } = [];
        public byte[] BatteryPayload { get; set; } = [0x00, 0x07];
        public byte[]? FlexiPayload { get; set; }
        public byte[] PowerPayload { get; set; } = [0x00, 0x04];

        public Clv0001IoctlResult ReadSystemCommand(byte subCommand)
        {
            _ = Clv0001SystemControlPacketBuilder.BuildReadSystemCommandInput(subCommand);
            Calls.Add($"Read:0x{subCommand:X2}");
            if (subCommand == Clv0001SystemControlPacketBuilder.ReadFlexiChargerSubCommand)
            {
                return FlexiPayload is not null
                    ? new Clv0001IoctlResult(Clv0001ProviderStatus.Available, "ok", FlexiPayload)
                    : new Clv0001IoctlResult(Clv0001ProviderStatus.Unavailable, "not supported");
            }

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
            else if (subCommand == Clv0001SystemControlPacketBuilder.SetFlexiChargerSubCommand && !IgnoreFlexiWrites)
            {
                FlexiPayload ??= CreateG6KfFlexiPayload(enabled: false, start: 95, stop: 100);
                FlexiPayload[0] = arguments[0];
                FlexiPayload[1] = arguments[1];
                FlexiPayload[2] = arguments[2];
            }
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
