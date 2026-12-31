using System.Buffers.Binary;
using G6ControlCenter.Models;

namespace G6ControlCenter.Services;

public static class Clv0001FanControlPacketBuilder
{
    public const int SetFanCommandId = 121;
    public const int CustomCurveCommandId = 14;
    public const int MaximumIncrementPercent = 100;

    private const int PayloadLength = 256;
    private const int PayloadOffset = 0x22;
    private static readonly Guid DsmGuid = new("93f224e4-fbdc-4bbf-add6-db71bdc0afad");

    public static bool ValidateCurve(FanCurveProfile curve, out string? error)
    {
        ArgumentNullException.ThrowIfNull(curve);

        if (curve.T0 is < 1 or > 95 || curve.D0 is < 0 or > 100 ||
            curve.T3 != 100 || curve.D3 != 100)
        {
            error = "Factory anchors must be valid and the final point must be 100°C / 100%.";
            return false;
        }

        if (curve.T0 + 5 > curve.T1 || curve.T1 > curve.T2 - 5 || curve.T2 > 90)
        {
            error = "Curve temperatures must have at least 5°C gaps and Point 2 must be at or below 90°C.";
            return false;
        }

        if (curve.D1 < Math.Max(25, curve.D0) || curve.D1 > curve.D2 ||
            curve.D2 > 100 || curve.D2 < 40)
        {
            error = "Curve duties must rise monotonically, start at least at 25%, and reach at least 40% at Point 2.";
            return false;
        }

        error = null;
        return true;
    }

    public static byte[] BuildSetFanModeInput(Clv0001FanMode mode)
    {
        if (mode is not (Clv0001FanMode.Automatic or Clv0001FanMode.Maximum or Clv0001FanMode.Custom))
            throw new InvalidOperationException($"Fan mode {(int)mode} is not in the write allowlist.");

        var payload = new byte[PayloadLength];
        payload[0] = (byte)mode;
        payload[3] = 0x01;
        return BuildInput(SetFanCommandId, payload);
    }

    public static byte[] BuildSetFanIncrementInput(int percent)
    {
        if (percent is < 0 or > MaximumIncrementPercent)
            throw new ArgumentOutOfRangeException(nameof(percent), "Fan increment must be from 0% through 100%.");

        var payload = new byte[PayloadLength];
        payload[0] = (byte)Math.Round(255.0 * percent / 100.0);
        payload[3] = 0x0E;
        return BuildInput(SetFanCommandId, payload);
    }

    public static byte[] BuildCustomCurveInput(FanCurveProfile cpuCurve, FanCurveProfile gpuCurve)
    {
        if (!ValidateCurve(cpuCurve, out var cpuError))
            throw new InvalidOperationException($"CPU fan curve is invalid: {cpuError}");
        if (!ValidateCurve(gpuCurve, out var gpuError))
            throw new InvalidOperationException($"GPU fan curve is invalid: {gpuError}");

        var payload = new byte[PayloadLength];
        payload[2] = (byte)cpuCurve.T1;
        payload[3] = ToDutyByte(cpuCurve.D1);
        payload[4] = (byte)cpuCurve.T2;
        payload[5] = ToDutyByte(cpuCurve.D2);
        payload[6] = (byte)gpuCurve.T1;
        payload[7] = ToDutyByte(gpuCurve.D1);
        payload[8] = (byte)gpuCurve.T2;
        payload[9] = ToDutyByte(gpuCurve.D2);

        WriteSlope(payload, 14, GetSlope(cpuCurve.D0, cpuCurve.D1, cpuCurve.T0, cpuCurve.T1));
        WriteSlope(payload, 16, GetSlope(cpuCurve.D1, cpuCurve.D2, cpuCurve.T1, cpuCurve.T2));
        WriteSlope(payload, 18, GetSlope(cpuCurve.D2, 100, cpuCurve.T2, 100));
        WriteSlope(payload, 20, GetSlope(gpuCurve.D0, gpuCurve.D1, gpuCurve.T0, gpuCurve.T1));
        WriteSlope(payload, 22, GetSlope(gpuCurve.D1, gpuCurve.D2, gpuCurve.T1, gpuCurve.T2));
        WriteSlope(payload, 24, GetSlope(gpuCurve.D2, 100, gpuCurve.T2, 100));

        return BuildInput(CustomCurveCommandId, payload);
    }

    internal static bool IsAllowedWriteInput(int commandId, ReadOnlySpan<byte> input)
    {
        if (input.Length != Clv0001TelemetryPacketParser.InputBufferLength ||
            commandId is not (SetFanCommandId or CustomCurveCommandId) ||
            new Guid(input[..16]) != DsmGuid ||
            BinaryPrimitives.ReadUInt32LittleEndian(input.Slice(0x10, 4)) != 0 ||
            !input.Slice(0x14, 4).SequenceEqual("_DSM"u8) ||
            BinaryPrimitives.ReadInt32LittleEndian(input.Slice(0x18, 4)) != commandId ||
            BinaryPrimitives.ReadUInt16LittleEndian(input.Slice(0x1C, 2)) != 0x0104 ||
            BinaryPrimitives.ReadUInt16LittleEndian(input.Slice(0x1E, 2)) != 2 ||
            BinaryPrimitives.ReadUInt16LittleEndian(input.Slice(0x20, 2)) != PayloadLength ||
            input[(PayloadOffset + PayloadLength)..].IndexOfAnyExcept((byte)0) >= 0)
            return false;

        var payload = input.Slice(PayloadOffset, PayloadLength);
        if (commandId == SetFanCommandId)
        {
            if (payload[4..].IndexOfAnyExcept((byte)0) >= 0)
                return false;

            return payload[3] switch
            {
                0x01 => payload[1] == 0 && payload[2] == 0 && payload[0] is 0 or 1 or 6,
                0x0E => payload[1] == 0 && payload[2] == 0,
                // Retained for shared cmd=121 (0x79) keyboard sleep timer / boot effect checks (see KeyboardAndCpuPowerTests).
                0x18 => (payload[0] == 0 && payload[1] == 0 && payload[2] == 0) || payload[0] == 0xFF,
                0x1E => payload[0] is 0 or 1 && payload[1] == 0 && payload[2] == 0,
                _ => false
            };
        }

        return IsValidCustomCurvePayload(payload);
    }

    private static bool IsValidCustomCurvePayload(ReadOnlySpan<byte> payload)
    {
        if (payload[0] != 0 || payload[1] != 0 ||
            payload[10..14].IndexOfAnyExcept((byte)0) >= 0 ||
            payload[26..].IndexOfAnyExcept((byte)0) >= 0)
            return false;

        var cpuT1 = payload[2];
        var cpuD1 = FromDutyByte(payload[3]);
        var cpuT2 = payload[4];
        var cpuD2 = FromDutyByte(payload[5]);
        var gpuT1 = payload[6];
        var gpuD1 = FromDutyByte(payload[7]);
        var gpuT2 = payload[8];
        var gpuD2 = FromDutyByte(payload[9]);

        return IsValidEncodedPointPair(cpuT1, cpuD1, cpuT2, cpuD2) &&
               IsValidEncodedPointPair(gpuT1, gpuD1, gpuT2, gpuD2);
    }

    private static bool IsValidEncodedPointPair(int t1, int d1, int t2, int d2) =>
        t1 is >= 6 and <= 85 && t2 is >= 11 and <= 90 &&
        t1 <= t2 - 5 && d1 is >= 25 and <= 100 &&
        d2 is >= 40 and <= 100 && d1 <= d2;

    private static int FromDutyByte(byte value) =>
        (int)Math.Round(value / 255.0 * 100.0);

    private static byte ToDutyByte(int percent) =>
        (byte)Math.Round(percent / 100.0 * 255.0);

    private static int GetSlope(int previousDuty, int nextDuty, int previousTemperature, int nextTemperature) =>
        (int)Math.Round(((double)(nextDuty - previousDuty) /
                         (nextTemperature - previousTemperature)) * 2.55 * 16.0);

    private static void WriteSlope(Span<byte> payload, int offset, int slope) =>
        BinaryPrimitives.WriteUInt16BigEndian(payload.Slice(offset, sizeof(ushort)), checked((ushort)slope));

    private static byte[] BuildInput(int commandId, ReadOnlySpan<byte> payload)
    {
        if (commandId is not (SetFanCommandId or CustomCurveCommandId))
            throw new InvalidOperationException($"CLV0001 write command {commandId} is not in the allowlist.");
        if (payload.Length != PayloadLength)
            throw new ArgumentException("The CLV0001 fan command payload must be exactly 256 bytes.", nameof(payload));

        var input = new byte[Clv0001TelemetryPacketParser.InputBufferLength];
        DsmGuid.ToByteArray().CopyTo(input, 0);
        BinaryPrimitives.WriteUInt32LittleEndian(input.AsSpan(0x10, sizeof(uint)), 0);
        "_DSM"u8.CopyTo(input.AsSpan(0x14, 4));
        BinaryPrimitives.WriteInt32LittleEndian(input.AsSpan(0x18, sizeof(int)), commandId);
        BinaryPrimitives.WriteUInt16LittleEndian(input.AsSpan(0x1C, sizeof(ushort)), 0x0104);
        BinaryPrimitives.WriteUInt16LittleEndian(input.AsSpan(0x1E, sizeof(ushort)), 2);
        BinaryPrimitives.WriteUInt16LittleEndian(input.AsSpan(0x20, sizeof(ushort)), PayloadLength);
        payload.CopyTo(input.AsSpan(PayloadOffset, PayloadLength));
        return input;
    }
}
