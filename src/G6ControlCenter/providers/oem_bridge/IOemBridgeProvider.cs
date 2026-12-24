using G6ControlCenter.Core.Capabilities;

namespace G6ControlCenter.Providers.OemBridge;

public interface IOemBridgeProvider
{
    string Name { get; }
    ProviderCapability ReadStatus();
}
