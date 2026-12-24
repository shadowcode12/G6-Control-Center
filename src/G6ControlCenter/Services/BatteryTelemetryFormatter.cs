using System.Globalization;

namespace G6ControlCenter.Services;

public static class BatteryTelemetryFormatter
{
    public static string FormatChargePercent(byte? value) =>
        value is >= 0 and <= 100
            ? $"{value}%"
            : "N/A (not reported)";

    public static string FormatPowerSource(byte? acLineStatus) => acLineStatus switch
    {
        0 => "Battery (DC)",
        1 => "AC power",
        _ => "N/A (not reported)"
    };

    public static string FormatBatterySaver(byte? value) => value switch
    {
        0 => "Off",
        1 => "On",
        _ => "N/A (not reported)"
    };

    public static string FormatEstimatedTimeRemaining(int? seconds)
    {
        if (seconds is not > 0)
            return "N/A (not reported)";

        var duration = TimeSpan.FromSeconds(seconds.Value);
        return duration.TotalDays >= 1
            ? $"{(int)duration.TotalDays}d {duration.Hours:00}h {duration.Minutes:00}m"
            : $"{duration.Hours:00}h {duration.Minutes:00}m";
    }

    public static string FormatCapacity(double? milliWattHours, string missingText = "N/A (not reported)") =>
        milliWattHours is double value && double.IsFinite(value) && value > 0
            ? $"{(value / 1000).ToString("0.0", CultureInfo.InvariantCulture)} Wh ({value.ToString("#,0", CultureInfo.InvariantCulture)} mWh)"
            : missingText;

    public static string FormatChargeRate(double? milliWatts) =>
        milliWatts is double value && double.IsFinite(value)
            ? $"{(value / 1000).ToString("+0.0;-0.0;0.0", CultureInfo.InvariantCulture)} W ({value.ToString("+#,##0;-#,##0;0", CultureInfo.InvariantCulture)} mW)"
            : "N/A (not reported)";

    public static double? CalculateWearPercent(double? designedCapacityMWh, double? fullChargeCapacityMWh)
    {
        if (designedCapacityMWh is not double designed ||
            fullChargeCapacityMWh is not double full ||
            !double.IsFinite(designed) ||
            !double.IsFinite(full) ||
            designed <= 0 ||
            full <= 0 ||
            full > designed)
        {
            return null;
        }

        return (designed - full) * 100 / designed;
    }

    public static string FormatWearPercent(double? designedCapacityMWh, double? fullChargeCapacityMWh)
    {
        var wear = CalculateWearPercent(designedCapacityMWh, fullChargeCapacityMWh);
        return wear is double value
            ? $"{value.ToString("0.0", CultureInfo.InvariantCulture)}%"
            : designedCapacityMWh is null or <= 0
                ? "N/A (requires elevation or not exposed)"
                : "N/A (full-charge capacity unavailable)";
    }
}
