using System.Buffers.Binary;
using G6ControlCenter.Models;

namespace G6ControlCenter.Services;

public static class Clv0001TelemetryPacketParser
{
    public const int ReadOnlyCommandId = 12;
    public const int FactoryFanTableCommandId = 13;
    public const int InputBufferLength = 0x420;
    public const int OutputBufferLength = 0x40C;
    public const uint IoControlCode = 0x00322400;

    private static readonly Guid DsmGuid = new("93f224e4-fbdc-4bbf-add6-db71bdc0afad");
    public static byte[] BuildReadOnlyDsmInput(int commandId)
    {
        if (commandId is not (ReadOnlyCommandId or FactoryFanTableCommandId))
            throw new InvalidOperationException($"CLV0001 command {commandId} is not in the read-only allowlist.");

        var input = new byte[InputBufferLength];
        DsmGuid.ToByteArray().CopyTo(input, 0);
        BinaryPrimitives.WriteUInt32LittleEndian(input.AsSpan(0x10, sizeof(uint)), 0);
        input[0x14] = 0x5F;
        input[0x15] = 0x44;
        input[0x16] = 0x53;
        input[0x17] = 0x4D;
        BinaryPrimitives.WriteInt32LittleEndian(input.AsSpan(0x18, sizeof(int)), commandId);
        BinaryPrimitives.WriteUInt16LittleEndian(input.AsSpan(0x1C, sizeof(ushort)), 0x0104);
        BinaryPrimitives.WriteUInt16LittleEndian(input.AsSpan(0x1E, sizeof(ushort)), 2);
        BinaryPrimitives.WriteUInt16LittleEndian(input.AsSpan(0x20, sizeof(ushort)), 0x0100);
        return input;
    }

    public static bool TryParseFactoryFanTable(
        ReadOnlySpan<byte> payload,
        out Clv0001FactoryFanTable? table)
    {
        table = null;
        if (payload.Length < 32 || payload[12] < 2)
            return false;

        var cpuFan = ParseFactoryCurve(payload, 16);
        var gpuFan = ParseFactoryCurve(payload, 24);
        if (!Clv0001FanControlPacketBuilder.ValidateCurve(cpuFan, out _) ||
            !Clv0001FanControlPacketBuilder.ValidateCurve(gpuFan, out _))
            return false;

        table = new Clv0001FactoryFanTable(
            FanCount: payload[12],
            CpuFan: cpuFan,
            GpuFan: gpuFan);
        return true;
    }

    public static bool TryExtractAcpiBufferPayload(
        ReadOnlySpan<byte> outputBuffer,
        int bytesReturned,
        out byte[] payload)
    {
        payload = [];
        if (bytesReturned < 0x0C || bytesReturned > outputBuffer.Length)
            return false;

        var argumentCount = BinaryPrimitives.ReadUInt32LittleEndian(outputBuffer.Slice(0x08, sizeof(uint)));
        if (argumentCount > (uint)((bytesReturned - 0x0C) / 4))
            return false;
        var offset = 0x0C;

        for (uint index = 0; index < argumentCount; index++)
        {
            if (offset > bytesReturned - 4)
                return false;

            var argumentType = BinaryPrimitives.ReadUInt16LittleEndian(outputBuffer.Slice(offset, sizeof(ushort)));
            var dataLength = BinaryPrimitives.ReadUInt16LittleEndian(outputBuffer.Slice(offset + 2, sizeof(ushort)));
            var dataOffset = offset + 4;
            if (dataLength > bytesReturned - dataOffset)
                return false;

            if (argumentType == 2 && dataLength >= 256)
            {
                payload = outputBuffer.Slice(dataOffset, 256).ToArray();
                return true;
            }

            var argumentLength = 4 + dataLength;
            offset = checked(offset + ((argumentLength + 3) & ~3));
        }

        return false;
    }

    public static bool TryParseTelemetryPayload(
        ReadOnlySpan<byte> payload,
        out Clv0001SensorSnapshot? snapshot)
    {
        snapshot = null;
        if (payload.Length < 23)
            return false;

        var cpuRawTach = ReadTach(payload, 2);
        var gpuRawTach = ReadTach(payload, 4);
        var fan3RawTach = ReadTach(payload, 6);
        var fan4RawTach = payload.Length >= 39 ? ReadTach(payload, 36) : (ushort)0;
        var fan4RawDuty = payload.Length >= 39 ? payload[38] : (byte)0;

        snapshot = new Clv0001SensorSnapshot(
            CpuTempC: SanitizeTemperature(payload[18]),
            GpuEcTempC: SanitizeTemperature(payload[21]),
            CpuFanRpm: ConvertTachometerToRpm(cpuRawTach),
            CpuFanDutyPercent: ConvertDutyToPercent(payload[16]),
            GpuFanRpm: ConvertTachometerToRpm(gpuRawTach),
            GpuFanDutyPercent: ConvertDutyToPercent(payload[19]),
            CpuFanRawTach: cpuRawTach,
            CpuFanRawDuty: payload[16],
            GpuFanRawTach: gpuRawTach,
            GpuFanRawDuty: payload[19],
            Fan3RawTach: fan3RawTach,
            Fan3RawDuty: payload[22],
            Fan4RawTach: fan4RawTach,
            Fan4RawDuty: fan4RawDuty,
            SampledAt: DateTimeOffset.UtcNow);
        return true;
    }

    private static ushort ReadTach(ReadOnlySpan<byte> payload, int offset) =>
        (ushort)((payload[offset] << 8) | payload[offset + 1]);

    private static int ConvertTachometerToRpm(ushort rawTach) =>
        rawTach == 0
            ? 0
            : (int)Math.Round((60.0 / (5.56521739130435E-05 * rawTach)) * 2.0);

    private static int ConvertDutyToPercent(byte rawDuty) =>
        Math.Clamp((int)Math.Round((rawDuty / 255.0) * 100.0), 0, 100);

    private static double? SanitizeTemperature(byte value) =>
        value is >= 1 and <= 125 ? value : null;

    private static FanCurveProfile ParseFactoryCurve(ReadOnlySpan<byte> payload, int offset) =>
        new(
            T0: payload[offset],
            D0: ConvertDutyToPercent(payload[offset + 1]),
            T1: payload[offset + 2],
            D1: ConvertDutyToPercent(payload[offset + 3]),
            T2: payload[offset + 4],
            D2: ConvertDutyToPercent(payload[offset + 5]),
            T3: 100,
            D3: 100);
}
