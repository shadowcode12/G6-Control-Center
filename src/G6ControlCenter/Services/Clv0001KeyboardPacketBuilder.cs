using System.Buffers.Binary;
using G6ControlCenter.Models;

namespace G6ControlCenter.Services;

public static class Clv0001KeyboardPacketBuilder
{
    public const int KeyboardCommandId = 0x67;
    public const int SystemWmiCommandId = 0x79;

    public const byte Zone1SubCommand = 0xF0;
    public const byte Zone2SubCommand = 0xF1;
    public const byte Zone3SubCommand = 0xF2;
    public const byte ModeSubCommand = 0xF3;
    public const byte BrightnessSubCommand = 0xF4;
    public const byte AllZonesSubCommand = 0xF6;

    public const byte SleepTimerSubCommand = 0x18;
    public const byte BootEffectSubCommand = 0x1E;

    public const uint BreathingEffectCode = 0x1002A000u;
    public const uint ColorCycleEffectCode = 0x33010000u;
    public const uint WaveEffectCode = 0xB0000000u;
    public const uint FlashEffectCode = 0xA0000000u;
    public const uint RandomEffectCode = 0x70000000u;

    public const double BlueCalibrationFactor = 0.784313725490196;

    private const int PayloadLength = 256;
    private const int PayloadOffset = 0x22;
    private static readonly Guid DsmGuid = new("93f224e4-fbdc-4bbf-add6-db71bdc0afad");

    private static readonly HashSet<uint> EffectCodeAllowlist =
    [
        BreathingEffectCode,
        ColorCycleEffectCode,
        WaveEffectCode,
        FlashEffectCode,
        RandomEffectCode
    ];

    private static readonly HashSet<byte> KeyboardSubCommandAllowlist =
    [
        Zone1SubCommand,
        Zone2SubCommand,
        Zone3SubCommand,
        ModeSubCommand,
        BrightnessSubCommand,
        AllZonesSubCommand
    ];

    private static readonly HashSet<byte> SystemWmiKeyboardSubCommandAllowlist =
    [
        SleepTimerSubCommand,
        BootEffectSubCommand
    ];

    private static readonly HashSet<byte> ValidBrightnessBytes =
    [
        (byte)KeyboardBrightnessLevel.Off,
        (byte)KeyboardBrightnessLevel.Percent25,
        (byte)KeyboardBrightnessLevel.Percent50,
        (byte)KeyboardBrightnessLevel.Percent75,
        (byte)KeyboardBrightnessLevel.Percent100
    ];

    public static bool IsAllowedKeyboardSubCommand(byte subCommand) =>
        KeyboardSubCommandAllowlist.Contains(subCommand);

    public static bool IsAllowedSystemWmiKeyboardSubCommand(byte subCommand) =>
        SystemWmiKeyboardSubCommandAllowlist.Contains(subCommand);

    public static uint PackClevoRgb(byte r, byte g, byte b)
    {
        var bCal = (byte)Math.Round(b * BlueCalibrationFactor);
        return ((uint)bCal << 16) | ((uint)r << 8) | g;
    }

    public static byte[] BuildBrightnessInput(KeyboardBrightnessLevel level)
    {
        var levelByte = (byte)level;
        if (!ValidBrightnessBytes.Contains(levelByte))
            throw new ArgumentOutOfRangeException(nameof(level), $"Brightness level 0x{levelByte:X2} is not a valid 5-step value.");

        return BuildSubCommandInput(KeyboardCommandId, BrightnessSubCommand, levelByte);
    }

    public static byte[] BuildRgbColorInput(byte zoneSubCommand, byte r, byte g, byte b)
    {
        if (zoneSubCommand is not (Zone1SubCommand or Zone2SubCommand or Zone3SubCommand or AllZonesSubCommand))
            throw new InvalidOperationException(
                $"CLV0001 cmd=0x67 zone subcommand 0x{zoneSubCommand:X2} is not in the RGB allowlist.");

        var packed = PackClevoRgb(r, g, b);
        return BuildSubCommandInput(KeyboardCommandId, zoneSubCommand, packed);
    }

    public static byte[] BuildSleepTimerInput(int seconds)
    {
        if (seconds < 0 || seconds > 0xFFFF)
            throw new ArgumentOutOfRangeException(nameof(seconds), "Keyboard sleep timer seconds must be between 0 and 65535.");

        var value = seconds == 0 ? 0u : ((uint)seconds << 8) | 0xFFu;
        return BuildSubCommandInput(SystemWmiCommandId, SleepTimerSubCommand, value);
    }

    public static bool TryGetEffectCode(KeyboardLightingEffect effect, out uint code)
    {
        switch (effect)
        {
            case KeyboardLightingEffect.Breathing:
                code = BreathingEffectCode;
                return true;
            case KeyboardLightingEffect.ColorCycle:
                code = ColorCycleEffectCode;
                return true;
            case KeyboardLightingEffect.Wave:
                code = WaveEffectCode;
                return true;
            case KeyboardLightingEffect.Flash:
                code = FlashEffectCode;
                return true;
            case KeyboardLightingEffect.Random:
                code = RandomEffectCode;
                return true;
            default:
                code = 0;
                return false;
        }
    }

    public static byte[] BuildEffectInput(KeyboardLightingEffect effect)
    {
        if (!TryGetEffectCode(effect, out var code))
            throw new InvalidOperationException($"Keyboard lighting effect '{effect}' does not have a verified WMI UInt32 code.");

        return BuildRawUInt32Input(KeyboardCommandId, code);
    }

    public static byte[] BuildRawUInt32Input(int commandId, uint value)
    {
        if (commandId != KeyboardCommandId || !EffectCodeAllowlist.Contains(value))
            throw new InvalidOperationException(
                $"CLV0001 cmd=0x{commandId:X2} UInt32 payload 0x{value:X8} is not in the effect allowlist.");

        var payload = new byte[PayloadLength];
        BinaryPrimitives.WriteUInt32LittleEndian(payload.AsSpan(0, 4), value);
        return BuildDsmInput(commandId, payload);
    }

    public static byte[] BuildBootEffectInput(bool enabled) =>
        BuildSubCommandInput(SystemWmiCommandId, BootEffectSubCommand, enabled ? 1u : 0u);

    public static byte[] BuildSubCommandInput(int commandId, byte subCommand, uint value)
    {
        var allowed = commandId switch
        {
            KeyboardCommandId => IsAllowedKeyboardSubCommand(subCommand),
            SystemWmiCommandId => IsAllowedSystemWmiKeyboardSubCommand(subCommand),
            _ => false
        };

        if (!allowed)
            throw new InvalidOperationException(
                $"CLV0001 cmd=0x{commandId:X2} subcommand 0x{subCommand:X2} is not in the keyboard allowlist.");

        var payload = new byte[PayloadLength];
        payload[0] = (byte)(value & 0xFF);
        payload[1] = (byte)((value >> 8) & 0xFF);
        payload[2] = (byte)((value >> 16) & 0xFF);
        payload[3] = subCommand;
        return BuildDsmInput(commandId, payload);
    }

    public static bool IsAllowedWriteInput(int commandId, ReadOnlySpan<byte> input)
    {
        if (!HasValidDsmHeader(commandId, input))
            return false;

        var payload = input.Slice(PayloadOffset, PayloadLength);
        if (payload[4..].IndexOfAnyExcept((byte)0) >= 0)
            return false;

        var subCommand = payload[3];
        if (commandId == KeyboardCommandId)
        {
            var rawUInt32 = BinaryPrimitives.ReadUInt32LittleEndian(payload.Slice(0, 4));
            if (EffectCodeAllowlist.Contains(rawUInt32))
                return true;

            if (!IsAllowedKeyboardSubCommand(subCommand))
                return false;

            if (subCommand == BrightnessSubCommand)
                return ValidBrightnessBytes.Contains(payload[0]) && payload[1] == 0 && payload[2] == 0;

            return true;
        }

        if (commandId == SystemWmiCommandId)
        {
            return subCommand switch
            {
                SleepTimerSubCommand =>
                    (payload[0] == 0 && payload[1] == 0 && payload[2] == 0) ||
                    payload[0] == 0xFF,
                BootEffectSubCommand =>
                    payload[0] is 0 or 1 && payload[1] == 0 && payload[2] == 0,
                _ => false
            };
        }

        return false;
    }

    private static bool HasValidDsmHeader(int commandId, ReadOnlySpan<byte> input) =>
        input.Length == Clv0001TelemetryPacketParser.InputBufferLength &&
        commandId is KeyboardCommandId or SystemWmiCommandId &&
        new Guid(input[..16]) == DsmGuid &&
        BinaryPrimitives.ReadUInt32LittleEndian(input.Slice(0x10, 4)) == 0 &&
        input.Slice(0x14, 4).SequenceEqual("_DSM"u8) &&
        BinaryPrimitives.ReadInt32LittleEndian(input.Slice(0x18, 4)) == commandId &&
        BinaryPrimitives.ReadUInt16LittleEndian(input.Slice(0x1C, 2)) == 0x0104 &&
        BinaryPrimitives.ReadUInt16LittleEndian(input.Slice(0x1E, 2)) == 2 &&
        BinaryPrimitives.ReadUInt16LittleEndian(input.Slice(0x20, 2)) == PayloadLength &&
        input[(PayloadOffset + PayloadLength)..].IndexOfAnyExcept((byte)0) < 0;

    private static byte[] BuildDsmInput(int commandId, ReadOnlySpan<byte> payload)
    {
        if (payload.Length != PayloadLength)
            throw new ArgumentException("CLV0001 keyboard payload must be exactly 256 bytes.", nameof(payload));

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
