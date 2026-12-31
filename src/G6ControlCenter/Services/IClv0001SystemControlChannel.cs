namespace G6ControlCenter.Services;

public interface IClv0001SystemControlChannel
{
    bool HasWriteAccess { get; }
    string? WriteBlockReason => null;
    SemaphoreSlim? EcBusLock => null;
    Clv0001IoctlResult ReadSystemCommand(byte subCommand);
    Clv0001IoctlResult WriteSystemCommand(byte subCommand, ReadOnlySpan<byte> arguments);
    /// <summary>
    /// Narrow recovery-only path allowing CLV0001 0x22 [0x01] (dGPU ON) even if HardwareModelGate
    /// changed after a BIOS update, solely when this app recorded turning the dGPU off.
    /// </summary>
    Clv0001IoctlResult WriteRecoveryDgpuOn() =>
        WriteSystemCommand(Clv0001SystemControlPacketBuilder.SetDgpuPowerSubCommand, [0x01]);
    Clv0001IoctlResult WriteKeyboardInput(int commandId, byte[] dsmInput) =>
        throw new NotSupportedException("Keyboard CLV0001 transport is not implemented by this channel.");
}
