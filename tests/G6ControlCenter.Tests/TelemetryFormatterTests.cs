using G6ControlCenter.Services;

namespace G6ControlCenter.Tests;

public sealed class TelemetryFormatterTests
{
    [Theory]
    [InlineData(null, "N/A")]
    [InlineData(0.0, "N/A")]
    [InlineData(-2.5, "N/A")]
    [InlineData(0.1, "N/A")]
    [InlineData(300.0, "N/A")]
    [InlineData(double.NaN, "N/A")]
    [InlineData(double.PositiveInfinity, "N/A")]
    [InlineData(12.34, "12.3 W")]
    [InlineData(0.15, "0.2 W")]
    public void FormatCpuPackagePower_AppliesFilterAndFormatsInvariant(double? value, string expected)
    {
        Assert.Equal(expected, TelemetryFormatter.FormatCpuPackagePower(value));
    }

    [Theory]
    [InlineData(null, "0", "%", "N/A")]
    [InlineData(double.NaN, "0", "°C", "N/A")]
    [InlineData(double.NegativeInfinity, "0.0", " W", "N/A")]
    [InlineData(64.6, "0", "°C", "65°C")]
    [InlineData(24.5, "0.0", " W", "24.5 W")]
    public void FormatMetric_FormatsOrReturnsNa(double? value, string format, string suffix, string expected)
    {
        Assert.Equal(expected, TelemetryFormatter.FormatMetric(value, format, suffix));
    }

    [Fact]
    public void FormatUptime_FormatsDaysAndSubDayDurations()
    {
        Assert.Equal("01h 05m 09s", TelemetryFormatter.FormatUptime(new TimeSpan(1, 5, 9)));
        Assert.Equal("2d 03h 04m", TelemetryFormatter.FormatUptime(new TimeSpan(2, 3, 4, 59)));
        Assert.Equal("00h 00m 00s", TelemetryFormatter.FormatUptime(TimeSpan.FromSeconds(-5)));
    }
}
