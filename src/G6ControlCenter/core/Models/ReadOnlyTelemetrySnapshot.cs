using G6ControlCenter.Core.Capabilities;

namespace G6ControlCenter.Core.Models;

public sealed record TelemetryReading(
    double? Value,
    string Unit,
    ProviderAvailability Availability,
    string Detail);

public sealed record ThermalZoneReading(string Name, double? TemperatureC);

public sealed record ReadOnlyTelemetrySnapshot(
    TelemetryReading CpuMaximumClockSpeed,
    TelemetryReading ProcessorPerformance,
    ProviderCapability ThermalProvider,
    IReadOnlyList<ThermalZoneReading> ThermalZones,
    ProviderCapability ClevoGetProbe,
    DateTimeOffset SampledAt)
{
    public IReadOnlyList<ProviderCapability> Providers =>
    [
        new("wmi.processor", "WMI processor", CpuMaximumClockSpeed.Availability, CpuMaximumClockSpeed.Detail),
        new("pdh.performance", "PDH processor performance", ProcessorPerformance.Availability, ProcessorPerformance.Detail),
        ThermalProvider,
        ClevoGetProbe
    ];
}
