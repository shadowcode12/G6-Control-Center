using G6ControlCenter.Core.Capabilities;

namespace G6ControlCenter.Providers.OemBridge;

public abstract class UnverifiedOemBridgeProvider(string name) : IOemBridgeProvider
{
    public string Name { get; } = name;

    public ProviderCapability ReadStatus() =>
        new(
            $"oem.{Name.ToLowerInvariant()}",
            Name,
            ProviderAvailability.Unverified,
            "unverified_contract: no device handle is opened and no IOCTL, WMI method, ACPI, or EC request is issued.");
}

public sealed class InsydeDchuProvider() : UnverifiedOemBridgeProvider("InsydeDCHU");

public sealed class GetProductDllProvider() : UnverifiedOemBridgeProvider("GetProductdll");

public sealed class AcpiBridgeProvider() : UnverifiedOemBridgeProvider("AcpiBridge");
