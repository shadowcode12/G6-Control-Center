namespace G6ControlCenter.Services;

public sealed record CpuFrequencyEstimate(double? EffectiveClockMHz, string Detail, bool UsesWmiFallback);

public static class CpuFrequencyEstimator
{
    private const double MinimumNominalClockMHz = 100;
    private const double MaximumNominalClockMHz = 10_000;
    private const double MaximumPerformancePercent = 300;

    public static CpuFrequencyEstimate Estimate(
        double? cpuidBaseClockMHz,
        double? wmiMaximumClockSpeedMHz,
        double? processorPerformancePercent)
    {
        if (IsValidNominalClock(cpuidBaseClockMHz))
            return Calculate(cpuidBaseClockMHz.GetValueOrDefault(), processorPerformancePercent, "CPUID base × PDH % estimate", usesWmiFallback: false);

        if (IsValidNominalClock(wmiMaximumClockSpeedMHz))
            return Calculate(wmiMaximumClockSpeedMHz.GetValueOrDefault(), processorPerformancePercent, "WMI base × PDH % estimate", usesWmiFallback: true);

        return new(
            null,
            "N/A: CPUID nominal clock is unavailable and WMI MaxClockSpeed is missing or outside 100–10,000 MHz.",
            UsesWmiFallback: false);
    }

    private static CpuFrequencyEstimate Calculate(
        double nominalClockMHz,
        double? processorPerformancePercent,
        string source,
        bool usesWmiFallback)
    {
        if (processorPerformancePercent is not double percent ||
            !double.IsFinite(percent) ||
            percent <= 0 ||
            percent > MaximumPerformancePercent)
        {
            return new(null, $"N/A: PDH Processor Performance must be greater than 0% and no more than {MaximumPerformancePercent:0}%.", usesWmiFallback);
        }

        var estimate = nominalClockMHz * percent / 100;
        if (!double.IsFinite(estimate) || estimate <= 0 || estimate > 30_000)
            return new(null, $"N/A: {source} produced an out-of-range result.", usesWmiFallback);

        return new(estimate, $"{source}; derived estimate, not a direct per-core clock.", usesWmiFallback);
    }

    private static bool IsValidNominalClock(double? value) =>
        value is double clockMHz &&
        double.IsFinite(clockMHz) &&
        clockMHz is >= MinimumNominalClockMHz and <= MaximumNominalClockMHz;
}
