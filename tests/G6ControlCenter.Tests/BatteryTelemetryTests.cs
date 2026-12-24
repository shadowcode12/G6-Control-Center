using G6ControlCenter.Models;
using G6ControlCenter.Providers.WmiPdh;
using G6ControlCenter.Services;

namespace G6ControlCenter.Tests;

public sealed class BatteryTelemetryTests
{
    [Fact]
    public void Formatter_FormatsPowerStateAndWearValues()
    {
        Assert.Equal("96%", BatteryTelemetryFormatter.FormatChargePercent(96));
        Assert.Equal("N/A (not reported)", BatteryTelemetryFormatter.FormatChargePercent(255));
        Assert.Equal("AC power", BatteryTelemetryFormatter.FormatPowerSource(1));
        Assert.Equal("On", BatteryTelemetryFormatter.FormatBatterySaver(1));
        Assert.Equal("01h 30m", BatteryTelemetryFormatter.FormatEstimatedTimeRemaining(5400));
        Assert.Equal("36.4 Wh (36,352 mWh)", BatteryTelemetryFormatter.FormatCapacity(36352));
        Assert.Equal("-26.0 W (-25,983 mW)", BatteryTelemetryFormatter.FormatChargeRate(-25983));
        Assert.Equal("N/A (not reported)", BatteryTelemetryFormatter.FormatCapacity(null));
        Assert.Equal("N/A (not reported)", BatteryTelemetryFormatter.FormatChargeRate(null));
        Assert.Equal(25, BatteryTelemetryFormatter.CalculateWearPercent(80000, 60000));
        Assert.Equal("25.0%", BatteryTelemetryFormatter.FormatWearPercent(80000, 60000));
    }

    [Theory]
    [InlineData(null, 60000.0)]
    [InlineData(80000.0, null)]
    [InlineData(0.0, 1000.0)]
    [InlineData(50000.0, 60000.0)]
    public void Formatter_RejectsMissingOrInvalidWearInputs(double? designedCapacityMWh, double? fullChargeCapacityMWh)
    {
        Assert.Null(BatteryTelemetryFormatter.CalculateWearPercent(designedCapacityMWh, fullChargeCapacityMWh));
    }

    [Fact]
    public void Service_FormatsMockedBatteryAndDesignedCapacityReadings()
    {
        var service = CreateService(
            new SystemPowerStatusData(1, 8, 92, 5400, 1),
            new SystemBatteryStateData(true, true, true, false, 60000, 45000, 12000),
            new DesignedCapacityReading(80000, "mock WMI"));

        var snapshot = service.Read();

        Assert.True(snapshot.IsAvailable);
        Assert.Equal("92%", snapshot.ChargePercent);
        Assert.Equal("AC power", snapshot.PowerSource);
        Assert.Equal("Charging", snapshot.ChargeState);
        Assert.Equal("On", snapshot.BatterySaver);
        Assert.Equal("01h 30m", snapshot.EstimatedTimeRemaining);
        Assert.Equal("60.0 Wh (60,000 mWh)", snapshot.FullChargeCapacity);
        Assert.Equal("45.0 Wh (45,000 mWh)", snapshot.RemainingCapacity);
        Assert.Equal("+12.0 W (+12,000 mW)", snapshot.ChargeRate);
        Assert.Equal("80.0 Wh (80,000 mWh)", snapshot.DesignedCapacity);
        Assert.Equal("25.0%", snapshot.WearPercentage);
    }

    [Fact]
    public void Service_ShowsDesignCapacityAndWearAsUnavailableWhenWmiAccessIsDenied()
    {
        var wmi = new FakeWmiQueryExecutor(() =>
            throw new WmiQueryException("Access denied", false, new InvalidOperationException(), isAccessDenied: true));
        var service = new BatteryTelemetryService(
            new FakePowerStatusReader(new SystemPowerStatusData(0, 0, 50, -1, 0)),
            new FakeBatteryStateReader(new SystemBatteryStateData(false, true, false, true, 50000, 30000, -4000)),
            new WmiDesignedBatteryCapacityReader(wmi));

        var snapshot = service.Read();

        Assert.Equal("N/A (requires elevation or not exposed)", snapshot.DesignedCapacity);
        Assert.Equal("N/A (requires elevation or not exposed)", snapshot.WearPercentage);
        Assert.Equal("-4.0 W (-4,000 mW)", snapshot.ChargeRate);
        Assert.Single(wmi.Queries);
    }

    [Fact]
    public void Service_ShowsUnavailableWhenDesignedCapacityIsMissingOrNativeApisFail()
    {
        var missingWmi = new FakeWmiQueryExecutor(() => []);
        var missingDesignService = new BatteryTelemetryService(
            new FakePowerStatusReader(new SystemPowerStatusData(0, 0, 60, -1, 0)),
            new FakeBatteryStateReader(new SystemBatteryStateData(false, true, false, true, 40000, 20000, -1000)),
            new WmiDesignedBatteryCapacityReader(missingWmi));

        var missingDesign = missingDesignService.Read();

        Assert.Equal("N/A (requires elevation or not exposed)", missingDesign.DesignedCapacity);
        Assert.Equal("N/A (requires elevation or not exposed)", missingDesign.WearPercentage);

        var failedApiService = new BatteryTelemetryService(
            new ThrowingPowerStatusReader(),
            new ThrowingBatteryStateReader(),
            new FakeDesignedCapacityReader(new DesignedCapacityReading(80000, "mock WMI")));
        var failed = failedApiService.Read();

        Assert.False(failed.IsAvailable);
        Assert.Contains("N/A", failed.ChargePercent, StringComparison.Ordinal);
        Assert.Contains("N/A", failed.FullChargeCapacity, StringComparison.Ordinal);
        Assert.Contains("access denied", failed.ChargeRate, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("access denied", failed.WearPercentage, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("N/A (", failed.StatusMessage, StringComparison.Ordinal);
    }

    private static BatteryTelemetryService CreateService(
        SystemPowerStatusData powerStatus,
        SystemBatteryStateData batteryState,
        DesignedCapacityReading designedCapacity) =>
        new(
            new FakePowerStatusReader(powerStatus),
            new FakeBatteryStateReader(batteryState),
            new FakeDesignedCapacityReader(designedCapacity));

    private sealed class FakePowerStatusReader(SystemPowerStatusData data) : ISystemPowerStatusReader
    {
        public SystemPowerStatusData Read() => data;
    }

    private sealed class FakeBatteryStateReader(SystemBatteryStateData data) : ISystemBatteryStateReader
    {
        public SystemBatteryStateData Read() => data;
    }

    private sealed class FakeDesignedCapacityReader(DesignedCapacityReading data) : IDesignedBatteryCapacityReader
    {
        public DesignedCapacityReading Read() => data;
    }

    private sealed class ThrowingPowerStatusReader : ISystemPowerStatusReader
    {
        public SystemPowerStatusData Read() => throw new System.ComponentModel.Win32Exception("Access denied");
    }

    private sealed class ThrowingBatteryStateReader : ISystemBatteryStateReader
    {
        public SystemBatteryStateData Read() => throw new PowerInformationException(unchecked((int)0xC0000022));
    }

    private sealed class FakeWmiQueryExecutor(
        Func<IReadOnlyList<IReadOnlyDictionary<string, object?>>> handler) : IWmiQueryExecutor
    {
        public List<(string Namespace, string Query)> Queries { get; } = [];

        public IReadOnlyList<IReadOnlyDictionary<string, object?>> Query(string namespacePath, string query)
        {
            Queries.Add((namespacePath, query));
            return handler();
        }
    }
}
