using System.Buffers.Binary;
using G6ControlCenter.Core.Config;
using G6ControlCenter.Services;

namespace G6ControlCenter.Tests;

public sealed class Clv0001TelemetryPacketParserTests
{
    private const string G6KfCapturePrefix =
        "00000163018C0000B53FCC01014FED04FF374FFF353600340001";

    [Fact]
    public void TryParseTelemetryPayload_ParsesTheFull42ByteG6KfCapture()
    {
        var capturedPacket = Convert.FromHexString(G6KfCapturePrefix);
        Array.Resize(ref capturedPacket, 42);
        Assert.Equal(42, capturedPacket.Length);

        var payload = new byte[256];
        capturedPacket.CopyTo(payload, 0);

        var parsed = Clv0001TelemetryPacketParser.TryParseTelemetryPayload(payload, out var snapshot);

        Assert.True(parsed);
        Assert.NotNull(snapshot);
        Assert.Equal(79, snapshot.CpuTempC);
        Assert.Equal(6074, snapshot.CpuFanRpm);
        Assert.Equal(100, snapshot.CpuFanDutyPercent);
        Assert.Equal(54, snapshot.GpuEcTempC);
        Assert.Equal(5445, snapshot.GpuFanRpm);
        Assert.Equal(100, snapshot.GpuFanDutyPercent);
    }

    [Fact]
    public void TryParseTelemetryPayload_ZeroTachAndPartialDutyAreHandled()
    {
        var payload = new byte[256];
        payload[16] = 71;
        payload[19] = 71;

        Assert.True(Clv0001TelemetryPacketParser.TryParseTelemetryPayload(payload, out var snapshot));
        Assert.NotNull(snapshot);
        Assert.Equal(0, snapshot.CpuFanRpm);
        Assert.Equal(0, snapshot.GpuFanRpm);
        Assert.Equal(28, snapshot.CpuFanDutyPercent);
        Assert.Equal(28, snapshot.GpuFanDutyPercent);
    }

    [Fact]
    public void TryExtractAcpiBufferPayload_ExtractsOneBufferArgument()
    {
        var output = BuildOutputBuffer(argumentType: 2, dataLength: 256);

        var extracted = Clv0001TelemetryPacketParser.TryExtractAcpiBufferPayload(output, 272, out var payload);

        Assert.True(extracted);
        Assert.Equal(256, payload.Length);
        Assert.Equal(Enumerable.Range(0, 256).Select(value => (byte)value), payload);
    }

    [Theory]
    [InlineData(3, 256, 272)]
    [InlineData(2, 256, 271)]
    [InlineData(2, 255, 271)]
    public void TryExtractAcpiBufferPayload_RejectsWrongTypeAndTruncatedBuffers(
        ushort argumentType,
        ushort dataLength,
        int bytesReturned)
    {
        var output = BuildOutputBuffer(argumentType, dataLength);

        Assert.False(Clv0001TelemetryPacketParser.TryExtractAcpiBufferPayload(output, bytesReturned, out var payload));
        Assert.Empty(payload);
    }

    [Fact]
    public void BuildReadOnlyDsmInput_UsesExactReadOnlyContractAndRejectsOtherCommands()
    {
        var input = Clv0001TelemetryPacketParser.BuildReadOnlyDsmInput(12);

        Assert.Equal(0x420, input.Length);
        Assert.Equal(new Guid("93f224e4-fbdc-4bbf-add6-db71bdc0afad"), new Guid(input.AsSpan(0, 16)));
        Assert.Equal(0u, BinaryPrimitives.ReadUInt32LittleEndian(input.AsSpan(0x10, 4)));
        Assert.Equal("_DSM", System.Text.Encoding.ASCII.GetString(input, 0x14, 4));
        Assert.Equal(12, BinaryPrimitives.ReadInt32LittleEndian(input.AsSpan(0x18, 4)));
        Assert.Equal(0x0104, BinaryPrimitives.ReadUInt16LittleEndian(input.AsSpan(0x1C, 2)));
        Assert.Equal(2, BinaryPrimitives.ReadUInt16LittleEndian(input.AsSpan(0x1E, 2)));
        Assert.Equal(0x0100, BinaryPrimitives.ReadUInt16LittleEndian(input.AsSpan(0x20, 2)));
        Assert.All(input.AsSpan(0x22, 256).ToArray(), value => Assert.Equal(0, value));
        Assert.False(OemBridgeConfiguration.OEM_BRIDGE_WRITES_ENABLED);

        var factoryTableInput = Clv0001TelemetryPacketParser.BuildReadOnlyDsmInput(13);
        Assert.Equal(13, BinaryPrimitives.ReadInt32LittleEndian(factoryTableInput.AsSpan(0x18, 4)));
        Assert.All(factoryTableInput.AsSpan(0x22, 256).ToArray(), value => Assert.Equal(0, value));

        Assert.Throws<InvalidOperationException>(() => Clv0001TelemetryPacketParser.BuildReadOnlyDsmInput(14));
        Assert.Throws<InvalidOperationException>(() => Clv0001TelemetryPacketParser.BuildReadOnlyDsmInput(121));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(255)]
    public void TryParseTelemetryPayload_InvalidTemperaturesBecomeNull(byte temperature)
    {
        var payload = new byte[256];
        payload[18] = temperature;
        payload[21] = temperature;

        Assert.True(Clv0001TelemetryPacketParser.TryParseTelemetryPayload(payload, out var snapshot));
        Assert.NotNull(snapshot);
        Assert.Null(snapshot.CpuTempC);
        Assert.Null(snapshot.GpuEcTempC);
    }

    private static byte[] BuildOutputBuffer(ushort argumentType, ushort dataLength)
    {
        var output = new byte[Clv0001TelemetryPacketParser.OutputBufferLength];
        BinaryPrimitives.WriteUInt32LittleEndian(output.AsSpan(8, 4), 1);
        BinaryPrimitives.WriteUInt16LittleEndian(output.AsSpan(12, 2), argumentType);
        BinaryPrimitives.WriteUInt16LittleEndian(output.AsSpan(14, 2), dataLength);
        for (var index = 0; index < 256; index++)
            output[16 + index] = (byte)index;
        return output;
    }
}
