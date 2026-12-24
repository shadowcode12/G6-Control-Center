using G6ControlCenter.Core.Capabilities;
using G6ControlCenter.Core.Models;
using G6ControlCenter.Providers.WmiPdh;

namespace G6ControlCenter.Tests;

public sealed class WmiPdhTelemetryProviderTests
{
    [Fact]
    public void ReadSnapshot_UsesMockedWmiAndPdhInputs()
    {
        var wmi = new FakeWmiQueryExecutor(query => query switch
        {
            "SELECT MaxClockSpeed FROM Win32_Processor" =>
                [Row(("MaxClockSpeed", 4800u))],
            "SELECT InstanceName, CurrentTemperature FROM MSAcpi_ThermalZoneTemperature" =>
                [Row(("InstanceName", "TZ00"), ("CurrentTemperature", 3000u))],
            "SELECT __CLASS FROM meta_class WHERE __CLASS = 'CLEVO_GET'" =>
                [Row(("__CLASS", "CLEVO_GET"))],
            _ => throw new InvalidOperationException($"Unexpected mocked WMI query: {query}")
        });
        using var provider = new WmiPdhTelemetryProvider(wmi, new FakePdhCounter(77.5));

        ReadOnlyTelemetrySnapshot snapshot = provider.ReadSnapshot();

        Assert.Equal(4800, snapshot.CpuMaximumClockSpeed.Value);
        Assert.Equal(77.5, snapshot.ProcessorPerformance.Value);
        Assert.Equal(ProviderAvailability.Available, snapshot.CpuMaximumClockSpeed.Availability);
        Assert.Equal("TZ00", Assert.Single(snapshot.ThermalZones).Name);
        Assert.Equal(26.85, snapshot.ThermalZones[0].TemperatureC!.Value, 2);
        Assert.Equal(ProviderAvailability.Unverified, snapshot.ClevoGetProbe.Availability);
        Assert.Contains(wmi.Queries, item => item.Query.Contains("meta_class", StringComparison.Ordinal));
    }

    [Fact]
    public void ReadSnapshot_ReportsMissingClassesAndMissingValuesWithoutInvokingClevoMethods()
    {
        var wmi = new FakeWmiQueryExecutor(query => query switch
        {
            "SELECT MaxClockSpeed FROM Win32_Processor" => [Row(("OtherProperty", 123))],
            "SELECT InstanceName, CurrentTemperature FROM MSAcpi_ThermalZoneTemperature" =>
                throw new WmiQueryException("Invalid class", true, new InvalidOperationException()),
            "SELECT __CLASS FROM meta_class WHERE __CLASS = 'CLEVO_GET'" => [],
            _ => throw new InvalidOperationException($"Unexpected mocked WMI query: {query}")
        });
        using var provider = new WmiPdhTelemetryProvider(wmi, new FakePdhCounter(null));

        var snapshot = provider.ReadSnapshot();

        Assert.Equal(ProviderAvailability.Unsupported, snapshot.CpuMaximumClockSpeed.Availability);
        Assert.Equal(ProviderAvailability.Unsupported, snapshot.ThermalProvider.Availability);
        Assert.Equal(ProviderAvailability.Unsupported, snapshot.ClevoGetProbe.Availability);
        Assert.Equal(ProviderAvailability.Sampling, snapshot.ProcessorPerformance.Availability);
        Assert.All(wmi.Queries, item => Assert.DoesNotContain("InvokeMethod", item.Query, StringComparison.OrdinalIgnoreCase));
        Assert.All(wmi.Queries, item => Assert.DoesNotContain("CLEVO_GET FROM", item.Query, StringComparison.OrdinalIgnoreCase));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    [InlineData(1001)]
    public void ReadSnapshot_ExposesZeroOrOutOfRangePerformanceAsUnavailable(double performance)
    {
        var wmi = new FakeWmiQueryExecutor(_ => []);
        using var provider = new WmiPdhTelemetryProvider(wmi, new FakePdhCounter(performance));

        var reading = provider.ReadSnapshot().ProcessorPerformance;

        Assert.Null(reading.Value);
        Assert.Equal(ProviderAvailability.Sampling, reading.Availability);
        Assert.Contains("N/A", reading.Detail, StringComparison.Ordinal);
    }

    private static IReadOnlyDictionary<string, object?> Row(params (string Name, object? Value)[] values) =>
        values.ToDictionary(item => item.Name, item => item.Value, StringComparer.OrdinalIgnoreCase);

    private sealed class FakeWmiQueryExecutor(Func<string, IReadOnlyList<IReadOnlyDictionary<string, object?>>> handler)
        : IWmiQueryExecutor
    {
        public List<(string Namespace, string Query)> Queries { get; } = [];

        public IReadOnlyList<IReadOnlyDictionary<string, object?>> Query(string namespacePath, string query)
        {
            Queries.Add((namespacePath, query));
            return handler(query);
        }
    }

    private sealed class FakePdhCounter(double? value) : IPdhPerformanceCounter
    {
        public TelemetryReading Read() =>
            value is double sample
                ? new(sample, "%", ProviderAvailability.Available, "mock PDH")
                : new(null, "%", ProviderAvailability.Sampling, "mock PDH awaiting a valid sample");

        public void Dispose()
        {
        }
    }
}
