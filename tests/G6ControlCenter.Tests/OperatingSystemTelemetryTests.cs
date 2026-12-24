using G6ControlCenter.Models;
using G6ControlCenter.Services;
using System.Runtime.InteropServices;

namespace G6ControlCenter.Tests;

public sealed class OperatingSystemTelemetryTests
{
    [Fact]
    public void WindowsDisplayMode_UsesDocumentedDevModeWLayout()
    {
        Assert.Equal(220, Marshal.SizeOf<DEVMODEW>());
        Assert.Equal(168, Marshal.OffsetOf<DEVMODEW>(nameof(DEVMODEW.dmBitsPerPel)).ToInt32());
        Assert.Equal(172, Marshal.OffsetOf<DEVMODEW>(nameof(DEVMODEW.dmPelsWidth)).ToInt32());
        Assert.Equal(176, Marshal.OffsetOf<DEVMODEW>(nameof(DEVMODEW.dmPelsHeight)).ToInt32());
        Assert.Equal(184, Marshal.OffsetOf<DEVMODEW>(nameof(DEVMODEW.dmDisplayFrequency)).ToInt32());
    }

    [Fact]
    public void Service_ReturnsMockedPowerPlanAndPrimaryDisplayStatus()
    {
        var service = new OperatingSystemTelemetryService(
            new FakePowerPlanReader(new OperatingSystemStatusReading("Balanced", "Active plan", true)),
            new FakeDisplayReader(new DisplayStatusReading("2560 × 1600", "165 Hz", "Current display mode", true)));

        var snapshot = service.Read();

        Assert.Equal("Balanced", snapshot.ActivePowerPlan.Value);
        Assert.Equal("2560 × 1600", snapshot.PrimaryDisplay.Resolution);
        Assert.Equal("165 Hz", snapshot.PrimaryDisplay.RefreshRate);
        Assert.True(snapshot.ActivePowerPlan.IsAvailable);
        Assert.True(snapshot.PrimaryDisplay.IsAvailable);
    }

    private sealed class FakePowerPlanReader(OperatingSystemStatusReading reading) : IActivePowerPlanReader
    {
        public OperatingSystemStatusReading Read() => reading;
    }

    private sealed class FakeDisplayReader(DisplayStatusReading reading) : IPrimaryDisplayReader
    {
        public DisplayStatusReading Read() => reading;
    }
}
