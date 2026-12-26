using System.Buffers.Binary;
using G6ControlCenter.Models;
using G6ControlCenter.Services;

namespace G6ControlCenter.Tests;

public sealed class KeyboardAndCpuPowerTests
{
    private const int PayloadOffset = 0x22;
    private static readonly Guid ExpectedDsmGuid = new("93f224e4-fbdc-4bbf-add6-db71bdc0afad");

    [Theory]
    [InlineData(KeyboardBrightnessLevel.Off, 0x00)]
    [InlineData(KeyboardBrightnessLevel.Percent25, 0x2F)]
    [InlineData(KeyboardBrightnessLevel.Percent50, 0x5F)]
    [InlineData(KeyboardBrightnessLevel.Percent75, 0x8F)]
    [InlineData(KeyboardBrightnessLevel.Percent100, 0xBF)]
    public void KeyboardBrightness_EncodesExactVerifiedBytes(KeyboardBrightnessLevel level, byte expectedByte)
    {
        var input = Clv0001KeyboardPacketBuilder.BuildBrightnessInput(level);
        AssertHeader(input, Clv0001KeyboardPacketBuilder.KeyboardCommandId);
        Assert.Equal(new byte[] { expectedByte, 0x00, 0x00, 0xF4 }, input[PayloadOffset..(PayloadOffset + 4)]);
        Assert.True(Clv0001KeyboardPacketBuilder.IsAllowedWriteInput(Clv0001KeyboardPacketBuilder.KeyboardCommandId, input));
    }

    [Theory]
    [InlineData(Clv0001KeyboardPacketBuilder.Zone1SubCommand, 0xFF, 0x80, 0xFF)]
    [InlineData(Clv0001KeyboardPacketBuilder.AllZonesSubCommand, 0x00, 0xE5, 0xFF)]
    public void KeyboardRgb_UsesExactClevoPackingFormula(byte zoneSub, byte r, byte g, byte b)
    {
        var expectedBCal = (byte)Math.Round(b * 0.784313725490196);
        var expectedPacked = ((uint)expectedBCal << 16) | ((uint)r << 8) | g;

        var input = Clv0001KeyboardPacketBuilder.BuildRgbColorInput(zoneSub, r, g, b);
        AssertHeader(input, Clv0001KeyboardPacketBuilder.KeyboardCommandId);
        Assert.Equal((byte)(expectedPacked & 0xFF), input[PayloadOffset]);
        Assert.Equal((byte)((expectedPacked >> 8) & 0xFF), input[PayloadOffset + 1]);
        Assert.Equal((byte)((expectedPacked >> 16) & 0xFF), input[PayloadOffset + 2]);
        Assert.Equal(zoneSub, input[PayloadOffset + 3]);
        Assert.True(Clv0001KeyboardPacketBuilder.IsAllowedWriteInput(Clv0001KeyboardPacketBuilder.KeyboardCommandId, input));
    }

    [Theory]
    [InlineData(0, new byte[] { 0x00, 0x00, 0x00, 0x18 })]
    [InlineData(30, new byte[] { 0xFF, 0x1E, 0x00, 0x18 })]
    [InlineData(60, new byte[] { 0xFF, 0x3C, 0x00, 0x18 })]
    [InlineData(180, new byte[] { 0xFF, 0xB4, 0x00, 0x18 })]
    [InlineData(300, new byte[] { 0xFF, 0x2C, 0x01, 0x18 })]
    public void KeyboardSleepTimer_EncodesExactBytes(int seconds, byte[] expected)
    {
        var input = Clv0001KeyboardPacketBuilder.BuildSleepTimerInput(seconds);
        AssertHeader(input, Clv0001KeyboardPacketBuilder.SystemWmiCommandId);
        Assert.Equal(expected, input[PayloadOffset..(PayloadOffset + 4)]);
        Assert.True(Clv0001KeyboardPacketBuilder.IsAllowedWriteInput(Clv0001KeyboardPacketBuilder.SystemWmiCommandId, input));
        Assert.True(Clv0001FanControlPacketBuilder.IsAllowedWriteInput(Clv0001KeyboardPacketBuilder.SystemWmiCommandId, input));
    }

    [Theory]
    [InlineData(false, 0x00)]
    [InlineData(true, 0x01)]
    public void KeyboardBootEffect_EncodesExactBytes(bool enabled, byte expected)
    {
        var input = Clv0001KeyboardPacketBuilder.BuildBootEffectInput(enabled);
        AssertHeader(input, Clv0001KeyboardPacketBuilder.SystemWmiCommandId);
        Assert.Equal(new byte[] { expected, 0x00, 0x00, 0x1E }, input[PayloadOffset..(PayloadOffset + 4)]);
        Assert.True(Clv0001KeyboardPacketBuilder.IsAllowedWriteInput(Clv0001KeyboardPacketBuilder.SystemWmiCommandId, input));
        Assert.True(Clv0001FanControlPacketBuilder.IsAllowedWriteInput(Clv0001KeyboardPacketBuilder.SystemWmiCommandId, input));
    }

    [Theory]
    [InlineData(0x67, 0x01)]
    [InlineData(0x67, 0xF5)]
    [InlineData(0x67, 0xFF)]
    [InlineData(0x79, 0x17)]
    [InlineData(0x79, 0x1F)]
    [InlineData(0x04, 0xF0)]
    public void KeyboardAllowlist_RejectsUnapprovedCommandsAndSubCommands(int commandId, byte subCommand)
    {
        Assert.Throws<InvalidOperationException>(() =>
            Clv0001KeyboardPacketBuilder.BuildSubCommandInput(commandId, subCommand, 0));
    }

    [Fact]
    public void CpuPowerLimits_EncodesMilliwattsAndResetPayload()
    {
        var input = Clv0001CpuPowerPacketBuilder.BuildSetPowerLimitsInput(45, 65, 95);
        AssertHeader(input, 4);
        Assert.Equal(0x44, input[PayloadOffset]);
        Assert.Equal(45000u, BinaryPrimitives.ReadUInt32LittleEndian(input.AsSpan(PayloadOffset + 1, 4)));
        Assert.Equal(65000u, BinaryPrimitives.ReadUInt32LittleEndian(input.AsSpan(PayloadOffset + 5, 4)));
        Assert.Equal(95000u, BinaryPrimitives.ReadUInt32LittleEndian(input.AsSpan(PayloadOffset + 9, 4)));
        Assert.True(Clv0001SystemControlPacketBuilder.IsAllowedWriteInput(4, input));

        var reset = Clv0001CpuPowerPacketBuilder.BuildResetToEcDefaultInput();
        AssertHeader(reset, 4);
        Assert.Equal(0x44, reset[PayloadOffset]);
        Assert.All(reset[(PayloadOffset + 1)..(PayloadOffset + 13)], b => Assert.Equal(0, b));
        Assert.True(Clv0001SystemControlPacketBuilder.IsAllowedWriteInput(4, reset));
    }

    [Theory]
    [InlineData(14, 35, 55)]
    [InlineData(66, 75, 95)]
    [InlineData(45, 40, 95)]
    [InlineData(45, 116, 120)]
    [InlineData(45, 95, 90)]
    [InlineData(45, 95, 136)]
    public void CpuPowerLimits_RejectsOutOfBoundsCombinations(int pl1, int pl2, int pl4)
    {
        Assert.False(Clv0001CpuPowerPacketBuilder.ValidatePowerLimits(pl1, pl2, pl4, out var error));
        Assert.False(string.IsNullOrWhiteSpace(error));
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            Clv0001CpuPowerPacketBuilder.BuildSetPowerLimitsInput(pl1, pl2, pl4));
    }

    [Fact]
    public async Task KeyboardAndCpuPowerServices_BlockWhileLockedAndAuditWhenArmed()
    {
        var unlocked = false;
        var channel = new FakeSystemChannel();
        var audit = new FakeAuditLog();
        var keyboard = new Clv0001KeyboardLightingService(channel, audit, () => unlocked);
        var cpu = new Clv0001CpuPowerTuningService(channel, audit, () => unlocked);

        await Assert.ThrowsAsync<InvalidOperationException>(() => keyboard.SetBrightnessAsync(KeyboardBrightnessLevel.Percent50));
        await Assert.ThrowsAsync<InvalidOperationException>(() => keyboard.SetRgbColorAsync(0, 229, 255));
        await Assert.ThrowsAsync<InvalidOperationException>(() => keyboard.SetSleepTimerAsync(60));
        await Assert.ThrowsAsync<InvalidOperationException>(() => keyboard.SetBootEffectAsync(false));
        await Assert.ThrowsAsync<InvalidOperationException>(() => cpu.ApplyLimitsAsync(25, 35, 55));
        await Assert.ThrowsAsync<InvalidOperationException>(() => cpu.ResetToEcDefaultAsync());
        Assert.Empty(channel.Calls);
        Assert.Empty(audit.Entries);

        unlocked = true;
        Assert.True((await keyboard.SetBrightnessAsync(KeyboardBrightnessLevel.Percent75)).Succeeded);
        Assert.True((await keyboard.SetRgbColorAsync(0x00, 0xE5, 0xFF, allZones: true)).Succeeded);
        Assert.True((await keyboard.SetSleepTimerAsync(30)).Succeeded);
        Assert.True((await keyboard.SetBootEffectAsync(true)).Succeeded);
        Assert.True((await cpu.ApplyLimitsAsync(25, 35, 55)).Succeeded);
        Assert.True((await cpu.AutoRevertOnShutdownAsync()).Succeeded);

        Assert.Equal(
            new[]
            {
                "KB:0x67:0xF4",
                "KB:0x67:0xF0",
                "KB:0x67:0xF6",
                "KB:0x79:0x18",
                "KB:0x79:0x1E",
                "SYS:0x44",
                "SYS:0x44"
            },
            channel.Calls);
        Assert.Equal(14, audit.Entries.Count);
        Assert.True(cpu.CurrentState.IsEcDefault);
    }

    [Theory]
    [InlineData(KeyboardLightingEffect.Breathing, 0x1002A000u)]
    [InlineData(KeyboardLightingEffect.ColorCycle, 0x33010000u)]
    [InlineData(KeyboardLightingEffect.Wave, 0xB0000000u)]
    [InlineData(KeyboardLightingEffect.Flash, 0xA0000000u)]
    [InlineData(KeyboardLightingEffect.Random, 0x70000000u)]
    public void KeyboardEffects_EncodeExactLittleEndianUInt32Payloads(KeyboardLightingEffect effect, uint expectedCode)
    {
        var input = Clv0001KeyboardPacketBuilder.BuildEffectInput(effect);
        AssertHeader(input, Clv0001KeyboardPacketBuilder.KeyboardCommandId);
        Assert.Equal(expectedCode, BinaryPrimitives.ReadUInt32LittleEndian(input.AsSpan(PayloadOffset, 4)));
        Assert.True(Clv0001KeyboardPacketBuilder.IsAllowedWriteInput(Clv0001KeyboardPacketBuilder.KeyboardCommandId, input));
    }

    [Fact]
    public void DefaultSwatches_ContainExactly20ValidUniqueShades()
    {
        var swatches = G6ControlCenter.UI.SystemControlsViewModel.BuildDefaultSwatches();
        Assert.Equal(20, swatches.Count);
        Assert.Equal(20, swatches.Select(s => s.Name).Distinct(StringComparer.Ordinal).Count());
        Assert.Equal("Pure White", swatches[0].Name);
        Assert.Equal("#FFFFFF", swatches[0].Hex);
        Assert.True(swatches[0].IsSelected);
        Assert.Equal("Mint", swatches[19].Name);
        Assert.Equal("#64FFDA", swatches[19].Hex);
    }

    [Fact]
    public async Task PerSectionLocks_IsolateBatteryFromFansCpuPowerAndKeyboard()
    {
        var batteryUnlocked = false;
        var cpuUnlocked = false;
        var keyboardUnlocked = false;
        var channel = new FakeSystemChannel();
        var audit = new FakeAuditLog();

        var battery = new Clv0001BatteryChargeControlService(channel, audit, () => batteryUnlocked);
        var power = new Clv0001OemPowerModeService(channel, audit, () => cpuUnlocked);
        var cpu = new Clv0001CpuPowerTuningService(channel, audit, () => cpuUnlocked);
        var keyboard = new Clv0001KeyboardLightingService(channel, audit, () => keyboardUnlocked);

        batteryUnlocked = true;
        Assert.True((await battery.SetModeAsync(0)).Succeeded);
        await Assert.ThrowsAsync<InvalidOperationException>(() => power.SetModeAsync(1));
        await Assert.ThrowsAsync<InvalidOperationException>(() => cpu.ApplyLimitsAsync(25, 35, 55));
        await Assert.ThrowsAsync<InvalidOperationException>(() => keyboard.SetEffectAsync(KeyboardLightingEffect.Breathing));
    }

    [Fact]
    public async Task KeyboardService_EffectAndResetToDefaultWorkAndAudit()
    {
        var channel = new FakeSystemChannel();
        var audit = new FakeAuditLog();
        var keyboard = new Clv0001KeyboardLightingService(channel, audit, () => true);

        Assert.True((await keyboard.SetEffectAsync(KeyboardLightingEffect.ColorCycle)).Succeeded);
        Assert.Equal(KeyboardLightingEffect.ColorCycle, keyboard.CurrentState.Effect);

        Assert.True((await keyboard.ResetToDefaultAsync()).Succeeded);
        Assert.Equal(KeyboardLightingEffect.Static, keyboard.CurrentState.Effect);
        Assert.Equal("Pure White", keyboard.CurrentState.ColorName);
        Assert.Equal("#FFFFFF", keyboard.CurrentState.HexColor);
        Assert.Equal(KeyboardBrightnessLevel.Percent50, keyboard.CurrentState.Brightness);
        Assert.Equal(0, keyboard.CurrentState.SleepTimerSeconds);
    }

    [Fact]
    public async Task CpuPowerService_ResetDisplaysBaselineFirmwareManagedMessage()
    {
        var channel = new FakeSystemChannel();
        var audit = new FakeAuditLog();
        var cpu = new Clv0001CpuPowerTuningService(channel, audit, () => true);

        Assert.True((await cpu.ApplyLimitsAsync(55, 95, 115)).Succeeded);
        Assert.False(cpu.CurrentState.IsEcDefault);

        var reset = await cpu.ResetToEcDefaultAsync();
        Assert.True(reset.Succeeded);
        Assert.True(cpu.CurrentState.IsEcDefault);
        Assert.Contains("45W / 65W / 95W baseline", reset.Message, StringComparison.Ordinal);
    }

    private static void AssertHeader(byte[] input, int expectedCommandId)
    {
        Assert.Equal(Clv0001TelemetryPacketParser.InputBufferLength, input.Length);
        Assert.Equal(ExpectedDsmGuid, new Guid(input[..16]));
        Assert.Equal(0u, BinaryPrimitives.ReadUInt32LittleEndian(input.AsSpan(0x10, 4)));
        Assert.True(input.AsSpan(0x14, 4).SequenceEqual("_DSM"u8));
        Assert.Equal(expectedCommandId, BinaryPrimitives.ReadInt32LittleEndian(input.AsSpan(0x18, 4)));
        Assert.Equal((ushort)0x0104, BinaryPrimitives.ReadUInt16LittleEndian(input.AsSpan(0x1C, 2)));
        Assert.Equal((ushort)2, BinaryPrimitives.ReadUInt16LittleEndian(input.AsSpan(0x1E, 2)));
        Assert.Equal((ushort)256, BinaryPrimitives.ReadUInt16LittleEndian(input.AsSpan(0x20, 2)));
    }

    private sealed class FakeSystemChannel : IClv0001SystemControlChannel
    {
        public bool HasWriteAccess => true;
        public List<string> Calls { get; } = [];

        public Clv0001IoctlResult ReadSystemCommand(byte subCommand) =>
            new(Clv0001ProviderStatus.Available, "ok", [0, 4]);

        public Clv0001IoctlResult WriteSystemCommand(byte subCommand, ReadOnlySpan<byte> arguments)
        {
            _ = Clv0001SystemControlPacketBuilder.BuildWriteSystemCommandInput(subCommand, arguments);
            Calls.Add($"SYS:0x{subCommand:X2}");
            return new Clv0001IoctlResult(Clv0001ProviderStatus.Available, "applied");
        }

        public Clv0001IoctlResult WriteKeyboardInput(int commandId, byte[] dsmInput)
        {
            Assert.True(Clv0001KeyboardPacketBuilder.IsAllowedWriteInput(commandId, dsmInput));
            var sub = dsmInput[PayloadOffset + 3];
            Calls.Add($"KB:0x{commandId:X2}:0x{sub:X2}");
            return new Clv0001IoctlResult(Clv0001ProviderStatus.Available, "applied");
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
