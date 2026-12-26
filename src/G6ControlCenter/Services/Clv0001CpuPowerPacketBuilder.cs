using System.Buffers.Binary;

namespace G6ControlCenter.Services;

public static class Clv0001CpuPowerPacketBuilder
{
    public const int SystemControlCommandId = Clv0001SystemControlPacketBuilder.SystemControlCommandId;
    public const byte SetCpuPowerLimitsSubCommand = Clv0001SystemControlPacketBuilder.SetCpuPowerLimitsSubCommand;

    public const int MinPl1Watts = 15;
    public const int MaxPl1Watts = 65;
    public const int MaxPl2Watts = 115;
    public const int MaxPl4Watts = 135;

    public static bool ValidatePowerLimits(int pl1Watts, int pl2Watts, int pl4Watts, out string? error)
    {
        if (pl1Watts < MinPl1Watts || pl1Watts > MaxPl1Watts)
        {
            error = $"PL1 (sustained) must be between {MinPl1Watts}W and {MaxPl1Watts}W.";
            return false;
        }

        if (pl2Watts < pl1Watts || pl2Watts > MaxPl2Watts)
        {
            error = $"PL2 (short burst) must be between PL1 ({pl1Watts}W) and {MaxPl2Watts}W.";
            return false;
        }

        if (pl4Watts < pl2Watts || pl4Watts > MaxPl4Watts)
        {
            error = $"PL4 (peak) must be between PL2 ({pl2Watts}W) and {MaxPl4Watts}W.";
            return false;
        }

        error = null;
        return true;
    }

    public static byte[] BuildArguments(int pl1Watts, int pl2Watts, int pl4Watts)
    {
        if (!ValidatePowerLimits(pl1Watts, pl2Watts, pl4Watts, out var error))
            throw new ArgumentOutOfRangeException(nameof(pl1Watts), error);

        var args = new byte[12];
        BinaryPrimitives.WriteUInt32LittleEndian(args.AsSpan(0, 4), (uint)(pl1Watts * 1000));
        BinaryPrimitives.WriteUInt32LittleEndian(args.AsSpan(4, 4), (uint)(pl2Watts * 1000));
        BinaryPrimitives.WriteUInt32LittleEndian(args.AsSpan(8, 4), (uint)(pl4Watts * 1000));
        return args;
    }

    public static byte[] BuildResetArguments() => new byte[12];

    public static byte[] BuildSetPowerLimitsInput(int pl1Watts, int pl2Watts, int pl4Watts)
    {
        var args = BuildArguments(pl1Watts, pl2Watts, pl4Watts);
        return Clv0001SystemControlPacketBuilder.BuildWriteSystemCommandInput(SetCpuPowerLimitsSubCommand, args);
    }

    public static byte[] BuildResetToEcDefaultInput() =>
        Clv0001SystemControlPacketBuilder.BuildWriteSystemCommandInput(SetCpuPowerLimitsSubCommand, BuildResetArguments());

    public static bool IsValidEncodedPayload(ReadOnlySpan<byte> args)
    {
        if (args.Length != 12)
            return false;

        if (args.IndexOfAnyExcept((byte)0) < 0)
            return true;

        var pl1Mw = BinaryPrimitives.ReadUInt32LittleEndian(args.Slice(0, 4));
        var pl2Mw = BinaryPrimitives.ReadUInt32LittleEndian(args.Slice(4, 4));
        var pl4Mw = BinaryPrimitives.ReadUInt32LittleEndian(args.Slice(8, 4));

        if (pl1Mw % 1000 != 0 || pl2Mw % 1000 != 0 || pl4Mw % 1000 != 0)
            return false;

        return ValidatePowerLimits((int)(pl1Mw / 1000), (int)(pl2Mw / 1000), (int)(pl4Mw / 1000), out _);
    }
}
