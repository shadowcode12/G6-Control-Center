namespace G6ControlCenter.Services;

public interface IClv0001SystemControlChannel
{
    bool HasWriteAccess { get; }
    SemaphoreSlim? EcBusLock => null;
    Clv0001IoctlResult ReadSystemCommand(byte subCommand);
    Clv0001IoctlResult WriteSystemCommand(byte subCommand, ReadOnlySpan<byte> arguments);
    Clv0001IoctlResult WriteKeyboardInput(int commandId, byte[] dsmInput) =>
        throw new NotSupportedException("Keyboard CLV0001 transport is not implemented by this channel.");
}
