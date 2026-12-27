using G6ControlCenter.Security;

namespace G6ControlCenter.Tests;

public sealed class HardwareModelGateTests
{
    [Theory]
    [InlineData("Gigabyte", "G6 KF", "FD12")]
    [InlineData("GIGABYTE", " G6 KF ", "fd12")]
    public void AllowsVerifiedMachine(string manufacturer, string model, string bios) =>
        Assert.Null(HardwareModelGate.GetBlockReason(manufacturer, model, bios));

    [Theory]
    [InlineData("Gigabyte", "G6 MF", "FD12")]
    [InlineData("Gigabyte", "G6 KF", "FD13")]
    [InlineData("Other", "G6 KF", "FD12")]
    [InlineData(null, null, null)]
    public void BlocksEverythingElse(string? manufacturer, string? model, string? bios) =>
        Assert.NotNull(HardwareModelGate.GetBlockReason(manufacturer, model, bios));
}
