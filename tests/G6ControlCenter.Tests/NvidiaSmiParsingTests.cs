using G6ControlCenter.Services;

namespace G6ControlCenter.Tests;

public sealed class NvidiaSmiParsingTests
{
    [Fact]
    public void ParseCsvOutput_ValidLine_ReturnsPopulatedGpuSnapshot()
    {
        const string csv =
            "NVIDIA GeForce RTX 4060 Laptop GPU, 52, 18, 24.5, 1024, 8188, 1470, 8001, 566.36\r\n";

        var snapshot = NvidiaSmiService.ParseCsvOutput(csv);

        Assert.True(snapshot.IsAvailable);
        Assert.Equal("NVIDIA GeForce RTX 4060 Laptop GPU", snapshot.Name);
        Assert.Equal(52, snapshot.TemperatureC);
        Assert.Equal(18, snapshot.UtilizationPercent);
        Assert.Equal(24.5, snapshot.PowerWatts);
        Assert.Equal(1024, snapshot.MemoryUsedMiB);
        Assert.Equal(8188, snapshot.MemoryTotalMiB);
        Assert.Equal(1470, snapshot.GraphicsClockMHz);
        Assert.Equal(8001, snapshot.MemoryClockMHz);
        Assert.Equal("566.36", snapshot.DriverVersion);
    }

    [Fact]
    public void ParseCsvOutput_UnavailableFields_ReturnsNullValuesAndUnknownDriver()
    {
        const string csv =
            "\"NVIDIA GeForce RTX 4060 Laptop GPU\", N/A, [N/A], Not Supported, [Not Supported], , NaN, Infinity, N/A";

        var snapshot = NvidiaSmiService.ParseCsvOutput(csv);

        Assert.True(snapshot.IsAvailable);
        Assert.Equal("NVIDIA GeForce RTX 4060 Laptop GPU", snapshot.Name);
        Assert.Null(snapshot.TemperatureC);
        Assert.Null(snapshot.UtilizationPercent);
        Assert.Null(snapshot.PowerWatts);
        Assert.Null(snapshot.MemoryUsedMiB);
        Assert.Null(snapshot.MemoryTotalMiB);
        Assert.Null(snapshot.GraphicsClockMHz);
        Assert.Null(snapshot.MemoryClockMHz);
        Assert.Equal("Unknown", snapshot.DriverVersion);
    }

    [Theory]
    [InlineData("")]
    [InlineData("   \r\n  ")]
    [InlineData("only,two,fields")]
    [InlineData(", 50, 10, 20, 100, 8192, 1200, 7000, 566.36")]
    public void ParseCsvOutput_EmptyOrMalformed_ReturnsUnavailable(string output)
    {
        var snapshot = NvidiaSmiService.ParseCsvOutput(output);

        Assert.False(snapshot.IsAvailable);
        Assert.Equal("NVIDIA GPU unavailable", snapshot.Name);
        Assert.Equal("N/A", snapshot.DriverVersion);
    }

    [Theory]
    [InlineData("", true)]
    [InlineData("   ", true)]
    [InlineData("N/A", true)]
    [InlineData("n/a", true)]
    [InlineData("[N/A]", true)]
    [InlineData("Not Supported", true)]
    [InlineData("[Not Supported]", true)]
    [InlineData("42.5", false)]
    public void IsUnavailable_RecognizesKnownSentinelStrings(string value, bool expected)
    {
        Assert.Equal(expected, NvidiaSmiService.IsUnavailable(value));
    }
}
