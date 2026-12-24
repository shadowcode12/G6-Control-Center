using G6ControlCenter.Models;

namespace G6ControlCenter.Services;

/// <summary>
/// Pure read-only filtering rules for hardware sensor observations.
/// Filters out NaN/Infinity, invalid temperature/clock ranges, and zero/non-positive power placeholders.
/// </summary>
public static class HardwareSensorFilter
{
    public const double MinValidCpuPackagePowerW = 0.1;
    public const double MaxValidCpuPackagePowerW = 300.0;
    public const double MinValidCpuTemperatureC = 0.0;
    public const double MaxValidCpuTemperatureC = 130.0;
    public const double MinValidCpuClockMHz = 0.0;
    public const double MaxValidCpuClockMHz = 10_000.0;
    public const int MaxFanReadings = 8;

    public sealed record SensorObservation(
        string HardwareName,
        string SensorName,
        string SensorType,
        double? Value);

    public static double? NormalizeFiniteValue(float? value) =>
        value.HasValue && float.IsFinite(value.Value) ? value.Value : null;

    public static double? NormalizeFiniteValue(double? value) =>
        value.HasValue && double.IsFinite(value.Value) ? value.Value : null;

    public static SensorObservation? SelectPreferredCpuTemperature(IEnumerable<SensorObservation> cpuSensors)
    {
        var temperatures = cpuSensors
            .Where(sensor =>
                sensor.SensorType.Equals("Temperature", StringComparison.OrdinalIgnoreCase) &&
                NormalizeFiniteValue(sensor.Value) is > MinValidCpuTemperatureC and < MaxValidCpuTemperatureC)
            .ToArray();

        return temperatures.FirstOrDefault(sensor =>
                sensor.SensorName.Contains("Package", StringComparison.OrdinalIgnoreCase))
            ?? temperatures.FirstOrDefault(sensor =>
                sensor.SensorName.Contains("Core Max", StringComparison.OrdinalIgnoreCase))
            ?? temperatures.OrderByDescending(sensor => sensor.Value).FirstOrDefault();
    }

    public static double? ComputeAverageCpuCoreClockMHz(IEnumerable<SensorObservation> cpuSensors)
    {
        var clocks = cpuSensors
            .Where(sensor =>
                sensor.SensorType.Equals("Clock", StringComparison.OrdinalIgnoreCase) &&
                sensor.SensorName.Contains("Core", StringComparison.OrdinalIgnoreCase) &&
                NormalizeFiniteValue(sensor.Value) is > MinValidCpuClockMHz and < MaxValidCpuClockMHz)
            .Select(sensor => sensor.Value!.Value)
            .ToArray();

        return clocks.Length > 0 ? clocks.Average() : null;
    }

    /// <summary>
    /// Selects a valid CPU package-power reading, rejecting null, non-finite, zero,
    /// non-positive, tiny placeholder (&lt;= 0.1 W), and out-of-range (&gt;= 300 W) values.
    /// </summary>
    public static SensorObservation? SelectPreferredCpuPackagePower(IEnumerable<SensorObservation> cpuSensors)
    {
        var powerSensors = cpuSensors
            .Where(sensor =>
                sensor.SensorType.Equals("Power", StringComparison.OrdinalIgnoreCase) &&
                NormalizeFiniteValue(sensor.Value) is > MinValidCpuPackagePowerW and < MaxValidCpuPackagePowerW)
            .ToArray();

        return powerSensors.FirstOrDefault(sensor =>
                sensor.SensorName.Contains("Package", StringComparison.OrdinalIgnoreCase))
            ?? powerSensors.FirstOrDefault();
    }

    public static IReadOnlyList<FanSensorReading> SelectFanReadings(IEnumerable<SensorObservation> allSensors) =>
        allSensors
            .Where(sensor =>
                sensor.SensorType.Equals("Fan", StringComparison.OrdinalIgnoreCase) &&
                NormalizeFiniteValue(sensor.Value) is >= 0)
            .Select(sensor => new FanSensorReading(
                sensor.HardwareName,
                sensor.SensorName,
                sensor.Value!.Value))
            .OrderBy(fan => fan.HardwareName, StringComparer.OrdinalIgnoreCase)
            .ThenBy(fan => fan.SensorName, StringComparer.OrdinalIgnoreCase)
            .Take(MaxFanReadings)
            .ToArray();
}
