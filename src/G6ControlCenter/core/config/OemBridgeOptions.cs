namespace G6ControlCenter.Core.Config;

public sealed record OemBridgeOptions(bool OemBridgeWritesEnabled = OemBridgeConfiguration.OEM_BRIDGE_WRITES_ENABLED);

public static class OemBridgeConfiguration
{
    public const bool OEM_BRIDGE_WRITES_ENABLED = false;
}
