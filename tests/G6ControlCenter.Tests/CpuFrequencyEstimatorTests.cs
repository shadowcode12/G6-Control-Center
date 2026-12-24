using G6ControlCenter.Services;

namespace G6ControlCenter.Tests;

public sealed class CpuFrequencyEstimatorTests
{
    [Fact]
    public void Estimate_UsesWmiFallbackWhenCpuidClockIsUnavailableAndAcceptsTurboPercent()
    {
        var estimate = CpuFrequencyEstimator.Estimate(
            cpuidBaseClockMHz: 0,
            wmiMaximumClockSpeedMHz: 4800,
            processorPerformancePercent: 164.7);

        Assert.True(estimate.UsesWmiFallback);
        Assert.Equal(7905.6, estimate.EffectiveClockMHz!.Value, 1);
        Assert.Equal("WMI base × PDH % derived estimate, not a direct per-core clock.", estimate.Detail);
        Assert.Contains("not a direct per-core clock", estimate.Detail, StringComparison.Ordinal);
    }

    [Fact]
    public void Estimate_PrefersValidCpuidNominalClock()
    {
        var estimate = CpuFrequencyEstimator.Estimate(4000, 4800, 164.7);

        Assert.False(estimate.UsesWmiFallback);
        Assert.Equal(6588, estimate.EffectiveClockMHz);
        Assert.Equal("CPUID base × PDH % derived estimate, not a direct per-core clock.", estimate.Detail);
    }

    [Theory]
    [InlineData(0, 164.7)]
    [InlineData(4800, 0)]
    [InlineData(4800, 301)]
    [InlineData(12000, 164.7)]
    public void Estimate_ReturnsUnavailableForMissingZeroOrOutOfRangeInputs(
        double wmiMaximumClockSpeedMHz,
        double processorPerformancePercent)
    {
        var estimate = CpuFrequencyEstimator.Estimate(
            cpuidBaseClockMHz: null,
            wmiMaximumClockSpeedMHz,
            processorPerformancePercent);

        Assert.Null(estimate.EffectiveClockMHz);
        Assert.StartsWith("N/A:", estimate.Detail, StringComparison.Ordinal);
    }

    [Fact]
    public void Estimate_DoesNotFallbackToWmiWhenCpuidIsValidButPdhIsUnavailable()
    {
        var estimate = CpuFrequencyEstimator.Estimate(4000, 4800, null);

        Assert.False(estimate.UsesWmiFallback);
        Assert.Null(estimate.EffectiveClockMHz);
        Assert.Contains("PDH", estimate.Detail, StringComparison.Ordinal);
    }
}
