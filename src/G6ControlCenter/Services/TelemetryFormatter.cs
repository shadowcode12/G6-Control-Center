using System.Globalization;

namespace G6ControlCenter.Services;

/// <summary>
/// Locale-invariant formatting helpers for read-only telemetry display.
/// Unavailable or filtered readings always render as "N/A".
/// </summary>
public static class TelemetryFormatter
{
    public const string UnavailableText = "N/A";
    public const string GpuEcGatedText = "N/A (dGPU gated)";
    public const double MinValidGatedGpuEcTempC = 25.0;

    public static string FormatMetric(double? value, string format, string suffix) =>
        value is double number && double.IsFinite(number)
            ? number.ToString(format, CultureInfo.InvariantCulture) + suffix
            : UnavailableText;

    public static string FormatGpuEcTemperature(double? gpuEcTempC, bool isNvidiaAvailable)
    {
        if (!isNvidiaAvailable && (gpuEcTempC is null || !double.IsFinite(gpuEcTempC.Value) || gpuEcTempC.Value < MinValidGatedGpuEcTempC))
            return GpuEcGatedText;

        return gpuEcTempC is double temperature && double.IsFinite(temperature)
            ? $"{temperature.ToString("0", CultureInfo.InvariantCulture)}°C"
            : "Unavailable";
    }

    public static string FormatCpuPackagePower(double? powerWatts) =>
        powerWatts is double power &&
        double.IsFinite(power) &&
        power > HardwareSensorFilter.MinValidCpuPackagePowerW &&
        power < HardwareSensorFilter.MaxValidCpuPackagePowerW
            ? power.ToString("0.0", CultureInfo.InvariantCulture) + " W"
            : UnavailableText;

    public static string FormatUptime(TimeSpan uptime)
    {
        if (uptime < TimeSpan.Zero)
            uptime = TimeSpan.Zero;

        var days = (int)uptime.TotalDays;
        return days > 0
            ? $"{days}d {uptime.Hours:00}h {uptime.Minutes:00}m"
            : $"{uptime.Hours:00}h {uptime.Minutes:00}m {uptime.Seconds:00}s";
    }
}
