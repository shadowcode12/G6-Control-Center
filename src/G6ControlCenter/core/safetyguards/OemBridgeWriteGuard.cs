using G6ControlCenter.Core.Config;

namespace G6ControlCenter.Core.SafetyGuards;

public sealed class OemBridgeWriteGuard(OemBridgeOptions options)
{
    public void EnsureWritesAllowed(bool contractVerified)
    {
        if (!options.OemBridgeWritesEnabled)
            throw new InvalidOperationException("OEM bridge writes are disabled by configuration.");

        if (!contractVerified)
            throw new InvalidOperationException("OEM bridge writes are blocked until the device contract is verified.");
    }
}
