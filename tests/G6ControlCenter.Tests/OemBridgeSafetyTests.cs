using G6ControlCenter.Core.Capabilities;
using G6ControlCenter.Core.Config;
using G6ControlCenter.Core.SafetyGuards;
using G6ControlCenter.Providers.OemBridge;

namespace G6ControlCenter.Tests;

public sealed class OemBridgeSafetyTests
{
    [Fact]
    public void WritesAreDisabledByDefaultAndCannotPassGuard()
    {
        var options = new OemBridgeOptions();
        var guard = new OemBridgeWriteGuard(options);

        Assert.False(OemBridgeConfiguration.OEM_BRIDGE_WRITES_ENABLED);
        Assert.False(options.OemBridgeWritesEnabled);
        Assert.Throws<InvalidOperationException>(() => guard.EnsureWritesAllowed(contractVerified: true));
    }

    [Fact]
    public void AdaptersReportUnverifiedContractWithoutExposingWriteOperations()
    {
        IOemBridgeProvider[] providers =
        [
            new InsydeDchuProvider(),
            new GetProductDllProvider(),
            new AcpiBridgeProvider()
        ];

        Assert.All(providers, provider =>
        {
            var status = provider.ReadStatus();
            Assert.Equal(ProviderAvailability.Unverified, status.Availability);
            Assert.Contains("unverified_contract", status.Detail, StringComparison.Ordinal);
            Assert.Contains("no device handle", status.Detail, StringComparison.Ordinal);
        });
    }
}
