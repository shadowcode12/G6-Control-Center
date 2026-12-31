using System.Buffers.Binary;
using G6ControlCenter.Models;

namespace G6ControlCenter.Services;

public static class Clv0001SystemControlPacketBuilder
{
    public const int SystemControlCommandId = 4;

    public const byte ReadBatteryModeSubCommand = 0x15;
    public const byte SetBatteryModeSubCommand = 0x16;
    public const byte ReadFlexiChargerSubCommand = 0x1E;
    public const byte SetFlexiChargerSubCommand = 0x1F;
    public const byte SetDgpuPowerSubCommand = 0x22;
    public const byte ReadPowerModeSubCommand = 0x36;
    public const byte SetPowerModeSubCommand = 0x37;
    public const byte SetCpuPowerLimitsSubCommand = 0x44;

    public const int MinBatteryStartPercent = 40;
    public const int MaxBatteryStopPercent = 100;
    public const int MinBatteryThresholdGap = 5;

    public static readonly IReadOnlyList<byte> DefaultSupportedStartPercents = [40, 50, 60, 70, 80, 95];
    public static readonly IReadOnlyList<byte> DefaultSupportedStopPercents = [60, 70, 80, 90, 100];

    private const int PayloadLength = 256;
    private const int PayloadOffset = 0x22;
    private static readonly Guid DsmGuid = new("93f224e4-fbdc-4bbf-add6-db71bdc0afad");

    private static readonly HashSet<byte> ReadAllowlist =
    [
        ReadBatteryModeSubCommand,
        ReadFlexiChargerSubCommand,
        ReadPowerModeSubCommand
    ];

    private static readonly HashSet<byte> WriteAllowlist =
    [
        SetBatteryModeSubCommand,
        SetFlexiChargerSubCommand,
        SetDgpuPowerSubCommand,
        SetPowerModeSubCommand,
        SetCpuPowerLimitsSubCommand
    ];

    public static bool IsAllowedReadSubCommand(byte subCommand) => ReadAllowlist.Contains(subCommand);
    public static bool IsAllowedWriteSubCommand(byte subCommand) => WriteAllowlist.Contains(subCommand);

    public static bool ValidateBatteryThresholds(int startPercent, int stopPercent, out string? error)
    {
        if (startPercent < MinBatteryStartPercent)
        {
            error = $"Start threshold must be at least {MinBatteryStartPercent}%.";
            return false;
        }

        if (stopPercent > MaxBatteryStopPercent)
        {
            error = $"Stop threshold must be at most {MaxBatteryStopPercent}%.";
            return false;
        }

        if (startPercent >= stopPercent)
        {
            error = "Start threshold must be strictly lower than Stop threshold.";
            return false;
        }

        if (startPercent > stopPercent - MinBatteryThresholdGap)
        {
            error = $"Start and Stop thresholds must have at least a {MinBatteryThresholdGap}% gap.";
            return false;
        }

        error = null;
        return true;
    }

    public static byte[] BuildReadBatteryModeInput() =>
        BuildReadSystemCommandInput(ReadBatteryModeSubCommand);

    public static byte[] BuildReadFlexiChargerInput() =>
        BuildReadSystemCommandInput(ReadFlexiChargerSubCommand);

    public static byte[] BuildReadPowerModeInput() =>
        BuildReadSystemCommandInput(ReadPowerModeSubCommand);

    public static byte[] BuildSetBatteryModeInput(byte mode)
    {
        if (mode > 3)
            throw new ArgumentOutOfRangeException(nameof(mode), "Battery charge mode byte must be between 0 and 3.");

        return BuildWriteSystemCommandInput(SetBatteryModeSubCommand, [mode]);
    }

    public static byte[] BuildSetFlexiChargerInput(byte enable, byte startPct, byte stopPct)
    {
        if (enable > 1)
            throw new ArgumentOutOfRangeException(nameof(enable), "FlexiCharger enable byte must be 0 (OFF) or 1 (ON).");

        if (!ValidateBatteryThresholds(startPct, stopPct, out var error))
            throw new ArgumentOutOfRangeException(nameof(startPct), error);

        return BuildWriteSystemCommandInput(SetFlexiChargerSubCommand, [enable, startPct, stopPct]);
    }

    public static byte[] BuildSetDgpuPowerInput(bool enabled) =>
        BuildWriteSystemCommandInput(SetDgpuPowerSubCommand, [enabled ? (byte)1 : (byte)0]);

    public static byte[] BuildSetPowerModeInput(byte mode)
    {
        if (mode > 3)
            throw new ArgumentOutOfRangeException(nameof(mode), "OEM power mode byte must be between 0 and 3.");

        return BuildWriteSystemCommandInput(SetPowerModeSubCommand, [mode]);
    }

    public static byte[] BuildReadSystemCommandInput(byte subCommand)
    {
        if (!IsAllowedReadSubCommand(subCommand))
            throw new InvalidOperationException(
                $"CLV0001 cmd=4 read subcommand 0x{subCommand:X2} is not in the read-only allowlist.");

        var payload = new byte[PayloadLength];
        payload[0] = subCommand;
        return BuildDsmInput(payload);
    }

    public static byte[] BuildWriteSystemCommandInput(byte subCommand, ReadOnlySpan<byte> arguments)
    {
        if (!IsAllowedWriteSubCommand(subCommand))
            throw new InvalidOperationException(
                $"CLV0001 cmd=4 write subcommand 0x{subCommand:X2} is not in the write allowlist.");

        var expectedArgLength = subCommand switch
        {
            SetBatteryModeSubCommand => 1,
            SetFlexiChargerSubCommand => 3,
            SetDgpuPowerSubCommand => 1,
            SetPowerModeSubCommand => 1,
            SetCpuPowerLimitsSubCommand => 12,
            _ => throw new InvalidOperationException($"Unsupported write subcommand 0x{subCommand:X2}.")
        };

        if (arguments.Length != expectedArgLength)
            throw new ArgumentException(
                $"Subcommand 0x{subCommand:X2} expects {expectedArgLength} argument byte(s), got {arguments.Length}.",
                nameof(arguments));

        if (subCommand == SetBatteryModeSubCommand && arguments[0] > 3)
            throw new ArgumentOutOfRangeException(nameof(arguments), "Battery charge mode byte must be between 0 and 3.");

        if (subCommand == SetDgpuPowerSubCommand && arguments[0] > 1)
            throw new ArgumentOutOfRangeException(nameof(arguments), "dGPU power state byte must be 0 (OFF) or 1 (ON).");

        if (subCommand == SetPowerModeSubCommand && arguments[0] > 3)
            throw new ArgumentOutOfRangeException(nameof(arguments), "OEM power mode byte must be between 0 and 3.");

        if (subCommand == SetFlexiChargerSubCommand)
        {
            if (arguments[0] > 1)
                throw new ArgumentOutOfRangeException(nameof(arguments), "FlexiCharger enable byte must be 0 (OFF) or 1 (ON).");

            if (!ValidateBatteryThresholds(arguments[1], arguments[2], out var error))
                throw new ArgumentOutOfRangeException(nameof(arguments), error);
        }

        if (subCommand == SetCpuPowerLimitsSubCommand &&
            !Clv0001CpuPowerPacketBuilder.IsValidEncodedPayload(arguments))
        {
            throw new ArgumentOutOfRangeException(
                nameof(arguments),
                "CPU power limits (PL1/PL2/PL4) must be either all zero (EC default) or within safe i7-13620H bounds.");
        }

        var payload = new byte[PayloadLength];
        payload[0] = subCommand;
        arguments.CopyTo(payload.AsSpan(1));
        return BuildDsmInput(payload);
    }

    public static bool TryParseBatteryModeResponse(
        ReadOnlySpan<byte> payload,
        out BatteryChargeModeState? state)
    {
        state = null;
        if (payload.Length < 2)
            return false;

        var currentMode = payload[0];
        var supportedMask = (byte)(payload[1] & 0x0F);
        state = new BatteryChargeModeState(
            CurrentMode: currentMode,
            SupportedModesMask: supportedMask,
            ModeName: BatteryChargeModeState.FormatModeName(currentMode));
        return true;
    }

    public static bool TryParseFlexiChargerResponse(
        ReadOnlySpan<byte> payload,
        out FlexiChargerState? state)
    {
        state = null;
        if (payload.Length < 3)
            return false;

        var isEnabled = payload[0] != 0;
        var startPercent = payload[1];
        var stopPercent = payload[2];
        var supportedStarts = ParseSupportedPercentList(payload, 0x10, 16, DefaultSupportedStartPercents);
        var supportedStops = ParseSupportedPercentList(payload, 0x20, 16, DefaultSupportedStopPercents);

        state = new FlexiChargerState(
            IsEnabled: isEnabled,
            StartPercent: startPercent,
            StopPercent: stopPercent,
            SupportedStartPercents: supportedStarts,
            SupportedStopPercents: supportedStops);
        return true;
    }

    private static IReadOnlyList<byte> ParseSupportedPercentList(
        ReadOnlySpan<byte> payload,
        int offset,
        int maxCount,
        IReadOnlyList<byte> fallback)
    {
        if (payload.Length <= offset)
            return fallback;

        var end = Math.Min(payload.Length, offset + maxCount);
        var values = new List<byte>(maxCount);
        for (var i = offset; i < end; i++)
        {
            var value = payload[i];
            if (value == 0)
                break;

            if (value <= MaxBatteryStopPercent && !values.Contains(value))
                values.Add(value);
        }

        if (values.Count == 0)
            return fallback;

        values.Sort();
        return values;
    }

    public static bool TryParsePowerModeResponse(
        ReadOnlySpan<byte> payload,
        out OemPowerModeState? state)
    {
        state = null;
        if (payload.Length < 2)
            return false;

        var currentMode = payload[0];
        var reportedBound = payload[1];
        if (reportedBound == 0)
            return false;

        var modeCount = currentMode >= reportedBound
            ? checked((byte)(reportedBound + 1))
            : reportedBound;

        var modes = new List<OemPowerModeOption>(modeCount);
        for (byte i = 0; i < modeCount; i++)
            modes.Add(new OemPowerModeOption(i, OemPowerModeState.FormatModeName(i)));

        state = new OemPowerModeState(
            CurrentModeIndex: currentMode,
            ModeCount: reportedBound,
            CurrentModeName: OemPowerModeState.FormatModeName(currentMode),
            SupportedModes: modes);
        return true;
    }

    public static bool IsAllowedReadInput(int commandId, ReadOnlySpan<byte> input)
    {
        if (!HasValidDsmHeader(commandId, input))
            return false;

        var payload = input.Slice(PayloadOffset, PayloadLength);
        return IsAllowedReadSubCommand(payload[0]) &&
               payload[1..].IndexOfAnyExcept((byte)0) < 0;
    }

    public static bool IsAllowedWriteInput(int commandId, ReadOnlySpan<byte> input)
    {
        if (!HasValidDsmHeader(commandId, input))
            return false;

        var payload = input.Slice(PayloadOffset, PayloadLength);
        var subCommand = payload[0];
        return subCommand switch
        {
            SetBatteryModeSubCommand =>
                payload[1] <= 3 &&
                payload[2..].IndexOfAnyExcept((byte)0) < 0,
            SetFlexiChargerSubCommand =>
                payload[1] <= 1 &&
                ValidateBatteryThresholds(payload[2], payload[3], out _) &&
                payload[4..].IndexOfAnyExcept((byte)0) < 0,
            SetDgpuPowerSubCommand =>
                payload[1] <= 1 &&
                payload[2..].IndexOfAnyExcept((byte)0) < 0,
            SetPowerModeSubCommand =>
                payload[1] <= 3 &&
                payload[2..].IndexOfAnyExcept((byte)0) < 0,
            SetCpuPowerLimitsSubCommand =>
                Clv0001CpuPowerPacketBuilder.IsValidEncodedPayload(payload.Slice(1, 12)) &&
                payload[13..].IndexOfAnyExcept((byte)0) < 0,
            _ => false
        };
    }

    private static bool HasValidDsmHeader(int commandId, ReadOnlySpan<byte> input) =>
        input.Length == Clv0001TelemetryPacketParser.InputBufferLength &&
        commandId == SystemControlCommandId &&
        new Guid(input[..16]) == DsmGuid &&
        BinaryPrimitives.ReadUInt32LittleEndian(input.Slice(0x10, 4)) == 0 &&
        input.Slice(0x14, 4).SequenceEqual("_DSM"u8) &&
        BinaryPrimitives.ReadInt32LittleEndian(input.Slice(0x18, 4)) == SystemControlCommandId &&
        BinaryPrimitives.ReadUInt16LittleEndian(input.Slice(0x1C, 2)) == 0x0104 &&
        BinaryPrimitives.ReadUInt16LittleEndian(input.Slice(0x1E, 2)) == 2 &&
        BinaryPrimitives.ReadUInt16LittleEndian(input.Slice(0x20, 2)) == PayloadLength &&
        input[(PayloadOffset + PayloadLength)..].IndexOfAnyExcept((byte)0) < 0;

    private static byte[] BuildDsmInput(ReadOnlySpan<byte> payload)
    {
        if (payload.Length != PayloadLength)
            throw new ArgumentException("CLV0001 cmd=4 payload must be exactly 256 bytes.", nameof(payload));

        var input = new byte[Clv0001TelemetryPacketParser.InputBufferLength];
        DsmGuid.ToByteArray().CopyTo(input, 0);
        BinaryPrimitives.WriteUInt32LittleEndian(input.AsSpan(0x10, sizeof(uint)), 0);
        "_DSM"u8.CopyTo(input.AsSpan(0x14, 4));
        BinaryPrimitives.WriteInt32LittleEndian(input.AsSpan(0x18, sizeof(int)), SystemControlCommandId);
        BinaryPrimitives.WriteUInt16LittleEndian(input.AsSpan(0x1C, sizeof(ushort)), 0x0104);
        BinaryPrimitives.WriteUInt16LittleEndian(input.AsSpan(0x1E, sizeof(ushort)), 2);
        BinaryPrimitives.WriteUInt16LittleEndian(input.AsSpan(0x20, sizeof(ushort)), PayloadLength);
        payload.CopyTo(input.AsSpan(PayloadOffset, PayloadLength));
        return input;
    }
}
