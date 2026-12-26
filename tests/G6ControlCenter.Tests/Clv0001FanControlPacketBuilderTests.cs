using System.Buffers.Binary;
using G6ControlCenter.Models;
using G6ControlCenter.Services;

namespace G6ControlCenter.Tests;

public sealed class Clv0001FanControlPacketBuilderTests
{
    [Fact]
    public void TryParseFactoryFanTable_UsesVerifiedG6KfAnchors()
    {
        var capturePrefix = Convert.FromHexString(
            "00000000C80000C80000C800020080062D473C8050A864FF2D473C9450A863FF");
        var capture = new byte[48];
        capturePrefix.CopyTo(capture, 0);
        Assert.Equal(48, capture.Length);
        var payload = new byte[256];
        capture.CopyTo(payload, 0);

        var parsed = Clv0001TelemetryPacketParser.TryParseFactoryFanTable(payload, out var table);

        Assert.True(parsed);
        Assert.NotNull(table);
        Assert.Equal(2, table.FanCount);
        Assert.Equal(new FanCurveProfile(45, 28, 60, 50, 80, 66), table.CpuFan);
        Assert.Equal(new FanCurveProfile(45, 28, 60, 58, 80, 66), table.GpuFan);
    }

    [Theory]
    [InlineData(Clv0001FanMode.Automatic, 0)]
    [InlineData(Clv0001FanMode.Maximum, 1)]
    [InlineData(Clv0001FanMode.Custom, 6)]
    public void BuildSetFanModeInput_UsesAllowlistedModeBytes(Clv0001FanMode mode, byte modeByte)
    {
        var input = Clv0001FanControlPacketBuilder.BuildSetFanModeInput(mode);

        Assert.Equal(0x420, input.Length);
        Assert.Equal(121, BinaryPrimitives.ReadInt32LittleEndian(input.AsSpan(0x18, 4)));
        Assert.Equal(new byte[] { modeByte, 0, 0, 1 }, input.AsSpan(0x22, 4).ToArray());
        Assert.All(input.AsSpan(0x26, 256 - 4).ToArray(), value => Assert.Equal(0, value));
    }

    [Fact]
    public void BuildSetFanIncrementInput_EncodesPercentAsDutyByte()
    {
        var input = Clv0001FanControlPacketBuilder.BuildSetFanIncrementInput(50);

        Assert.Equal(121, BinaryPrimitives.ReadInt32LittleEndian(input.AsSpan(0x18, 4)));
        Assert.Equal(new byte[] { 0x80, 0, 0, 0x0E }, input.AsSpan(0x22, 4).ToArray());
    }

    [Fact]
    public void BuildCustomCurveInput_EncodesPointsAndBigEndianSlopes()
    {
        var cpu = new FanCurveProfile(45, 28, 60, 50, 80, 66);
        var gpu = new FanCurveProfile(45, 28, 60, 58, 80, 66);

        var input = Clv0001FanControlPacketBuilder.BuildCustomCurveInput(cpu, gpu);
        var payload = input.AsSpan(0x22, 256);

        Assert.Equal(14, BinaryPrimitives.ReadInt32LittleEndian(input.AsSpan(0x18, 4)));
        Assert.Equal(new byte[] { 60, 128, 80, 168, 60, 148, 80, 168 }, payload.Slice(2, 8).ToArray());
        Assert.Equal(new byte[] { 0, 0, 0, 60, 0, 33, 0, 69, 0, 82, 0, 16, 0, 69 },
            payload.Slice(12, 14).ToArray());
        Assert.All(payload[26..].ToArray(), value => Assert.Equal(0, value));
    }

    [Fact]
    public void PacketBuilders_RejectUnsupportedModesAndIncrementRanges()
    {
        Assert.Throws<InvalidOperationException>(() =>
            Clv0001FanControlPacketBuilder.BuildSetFanModeInput((Clv0001FanMode)2));
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            Clv0001FanControlPacketBuilder.BuildSetFanIncrementInput(-1));
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            Clv0001FanControlPacketBuilder.BuildSetFanIncrementInput(101));
    }

    [Theory]
    [InlineData(60, 50, 55, 66)]
    [InlineData(60, 67, 80, 66)]
    [InlineData(49, 50, 80, 66)]
    [InlineData(60, 24, 80, 66)]
    [InlineData(60, 50, 91, 66)]
    public void BuildCustomCurveInput_RejectsUnsafeCurves(int t1, int d1, int t2, int d2)
    {
        var invalid = new FanCurveProfile(45, 28, t1, d1, t2, d2);
        Assert.False(Clv0001FanControlPacketBuilder.ValidateCurve(invalid, out var error));
        Assert.False(string.IsNullOrWhiteSpace(error));
        Assert.Throws<InvalidOperationException>(() =>
            Clv0001FanControlPacketBuilder.BuildCustomCurveInput(invalid, FanCurveProfile.Default));
    }
}
