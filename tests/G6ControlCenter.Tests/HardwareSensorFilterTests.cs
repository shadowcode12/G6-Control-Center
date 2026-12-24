using G6ControlCenter.Services;
using static G6ControlCenter.Services.HardwareSensorFilter;

namespace G6ControlCenter.Tests;

public sealed class HardwareSensorFilterTests
{
    [Theory]
    [InlineData(null)]
    [InlineData(0.0)]
    [InlineData(-1.5)]
    [InlineData(0.05)]
    [InlineData(0.1)]
    [InlineData(300.0)]
    [InlineData(450.0)]
    [InlineData(double.NaN)]
    [InlineData(double.PositiveInfinity)]
    [InlineData(double.NegativeInfinity)]
    public void SelectPreferredCpuPackagePower_InvalidOrPlaceholderValues_ReturnsNull(double? value)
    {
        var sensors = new[]
        {
            new SensorObservation("Intel Core i7-13620H", "CPU Package", "Power", value)
        };

        var result = SelectPreferredCpuPackagePower(sensors);

        Assert.Null(result);
    }

    [Fact]
    public void SelectPreferredCpuPackagePower_PrefersPackageOverOtherValidPowerSensors()
    {
        var sensors = new[]
        {
            new SensorObservation("Intel Core i7-13620H", "CPU Cores", "Power", 18.4),
            new SensorObservation("Intel Core i7-13620H", "CPU Package", "Power", 29.7),
            new SensorObservation("Intel Core i7-13620H", "CPU Platform", "Power", 0.0)
        };

        var result = SelectPreferredCpuPackagePower(sensors);

        Assert.NotNull(result);
        Assert.Equal("CPU Package", result.SensorName);
        Assert.Equal(29.7, result.Value);
    }

    [Fact]
    public void SelectPreferredCpuTemperature_PrefersPackageThenCoreMaxThenHighest()
    {
        var withPackage = new[]
        {
            new SensorObservation("CPU", "Core Max", "Temperature", 72),
            new SensorObservation("CPU", "CPU Package", "Temperature", 68),
            new SensorObservation("CPU", "Core #1", "Temperature", 99)
        };
        Assert.Equal("CPU Package", SelectPreferredCpuTemperature(withPackage)?.SensorName);

        var withCoreMax = new[]
        {
            new SensorObservation("CPU", "Core #1", "Temperature", 60),
            new SensorObservation("CPU", "Core Max", "Temperature", 65),
            new SensorObservation("CPU", "Core #2", "Temperature", 0)
        };
        Assert.Equal("Core Max", SelectPreferredCpuTemperature(withCoreMax)?.SensorName);

        var withOnlyCores = new[]
        {
            new SensorObservation("CPU", "Core #1", "Temperature", 58),
            new SensorObservation("CPU", "Core #2", "Temperature", 130),
            new SensorObservation("CPU", "Core #3", "Temperature", 63)
        };
        Assert.Equal("Core #3", SelectPreferredCpuTemperature(withOnlyCores)?.SensorName);
    }

    [Fact]
    public void ComputeAverageCpuCoreClockMHz_FiltersNonCoreAndInvalidClocks()
    {
        var sensors = new[]
        {
            new SensorObservation("CPU", "Core #1", "Clock", 2400),
            new SensorObservation("CPU", "Core #2", "Clock", 3600),
            new SensorObservation("CPU", "Bus Speed", "Clock", 100),
            new SensorObservation("CPU", "Core #3", "Clock", 0),
            new SensorObservation("CPU", "Core #4", "Clock", 12000),
            new SensorObservation("CPU", "Core #5", "Clock", double.NaN)
        };

        var average = ComputeAverageCpuCoreClockMHz(sensors);

        Assert.Equal(3000, average);
    }

    [Fact]
    public void SelectFanReadings_FiltersInvalidValuesSortsAndCapsAtEight()
    {
        var sensors = Enumerable.Range(1, 10)
            .Select(i => new SensorObservation("Board", $"Fan #{i:00}", "Fan", i * 100))
            .Concat(new[]
            {
                new SensorObservation("Board", "Invalid Negative", "Fan", -50),
                new SensorObservation("Board", "Invalid NaN", "Fan", double.NaN),
                new SensorObservation("Board", "Invalid Null", "Fan", null)
            });

        var fans = SelectFanReadings(sensors);

        Assert.Equal(MaxFanReadings, fans.Count);
        Assert.Equal("Fan #01", fans[0].SensorName);
        Assert.Equal("Fan #08", fans[^1].SensorName);
    }
}
