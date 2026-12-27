using System.Globalization;
using G6ControlCenter.Core.Capabilities;
using G6ControlCenter.Core.Models;

namespace G6ControlCenter.Providers.WmiPdh;

public sealed class WmiPdhTelemetryProvider(IWmiQueryExecutor wmi, IPdhPerformanceCounter pdh) : IDisposable
{
    private const string CimV2 = @"ROOT\CIMV2";
    private const string Wmi = @"ROOT\WMI";
    private bool _disposed;
    private TelemetryReading? _cachedMaxClock;
    private (ProviderCapability Provider, IReadOnlyList<ThermalZoneReading> Zones)? _cachedThermal;
    private ProviderCapability? _cachedClevoProbe;

    public ReadOnlyTelemetrySnapshot ReadSnapshot()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        // Cache static WMI metadata once to eliminate per-tick WMI RPC & GC churn.
        _cachedMaxClock ??= ReadMaximumClockSpeed();
        _cachedThermal ??= ReadThermalZones();
        _cachedClevoProbe ??= ProbeClevoGet();

        var performance = pdh.Read();
        if (performance.Value is double performancePercent &&
            (!double.IsFinite(performancePercent) || performancePercent <= 0 || performancePercent > 300))
        {
            performance = new(
                null,
                "%",
                ProviderAvailability.Sampling,
                "Zero or out-of-range Processor Performance sample (valid range is up to 300%); display as N/A.");
        }

        return new ReadOnlyTelemetrySnapshot(
            _cachedMaxClock,
            performance,
            _cachedThermal.Value.Provider,
            _cachedThermal.Value.Zones,
            _cachedClevoProbe,
            DateTimeOffset.Now);
    }

    private TelemetryReading ReadMaximumClockSpeed()
    {
        try
        {
            var rows = wmi.Query(CimV2, "SELECT MaxClockSpeed FROM Win32_Processor");
            if (rows.Count == 0 || !rows[0].TryGetValue("MaxClockSpeed", out var raw))
                return new(null, "MHz", ProviderAvailability.Unsupported, "Win32_Processor did not report MaxClockSpeed.");

            if (!TryReadNumber(raw, out var value) || value <= 0)
                return new(null, "MHz", ProviderAvailability.Unsupported, "Win32_Processor returned no usable MaxClockSpeed value.");

            return new(value, "MHz", ProviderAvailability.Available, @"ROOT\CIMV2 Win32_Processor.MaxClockSpeed");
        }
        catch (WmiQueryException ex)
        {
            return new(null, "MHz", ex.IsUnsupported ? ProviderAvailability.Unsupported : ProviderAvailability.Unavailable, ex.Message);
        }
    }

    private (ProviderCapability Provider, IReadOnlyList<ThermalZoneReading> Zones) ReadThermalZones()
    {
        try
        {
            var rows = wmi.Query(Wmi, "SELECT InstanceName, CurrentTemperature FROM MSAcpi_ThermalZoneTemperature");
            var zones = new List<ThermalZoneReading>();

            foreach (var row in rows)
            {
                var name = row.TryGetValue("InstanceName", out var rawName)
                    ? Convert.ToString(rawName, CultureInfo.InvariantCulture) ?? "ACPI thermal zone"
                    : "ACPI thermal zone";
                double? temperatureC = null;
                if (row.TryGetValue("CurrentTemperature", out var rawTemperature) &&
                    TryReadNumber(rawTemperature, out var tenthsKelvin) &&
                    tenthsKelvin > 0)
                {
                    var converted = tenthsKelvin / 10d - 273.15d;
                    if (double.IsFinite(converted) && converted is >= -100 and <= 250)
                        temperatureC = converted;
                }

                zones.Add(new ThermalZoneReading(name, temperatureC));
            }

            var capability = rows.Count == 0
                ? new ProviderCapability("wmi.thermal", "WMI ACPI thermal zones", ProviderAvailability.Unavailable, "Static stub (TZ0__0 excluded from live CPU temp); no ACPI thermal-zone instances were reported.")
                : new ProviderCapability("wmi.thermal", "WMI ACPI thermal zones", ProviderAvailability.Available, "Static stub (TZ0__0 excluded from live CPU temp). WMI values are diagnostics only.");
            return (capability, zones);
        }
        catch (WmiQueryException ex)
        {
            var state = ex.IsUnsupported ? ProviderAvailability.Unsupported : ProviderAvailability.Unavailable;
            return (new ProviderCapability("wmi.thermal", "WMI ACPI thermal zones", state, ex.Message), []);
        }
    }

    private ProviderCapability ProbeClevoGet()
    {
        try
        {
            var rows = wmi.Query(Wmi, "SELECT __CLASS FROM meta_class WHERE __CLASS = 'CLEVO_GET'");
            return rows.Count == 0
                ? new ProviderCapability("wmi.clevo_get", "CLEVO_GET class", ProviderAvailability.Unsupported, "Class metadata was not found; no method or instance was invoked.")
                : new ProviderCapability("wmi.clevo_get", "CLEVO_GET class", ProviderAvailability.Unverified, "Class metadata exists; methods and instances were not invoked.");
        }
        catch (WmiQueryException ex)
        {
            var state = ex.IsUnsupported ? ProviderAvailability.Unsupported : ProviderAvailability.Unavailable;
            return new ProviderCapability("wmi.clevo_get", "CLEVO_GET class", state, ex.Message);
        }
    }

    private static bool TryReadNumber(object? value, out double result)
    {
        if (value is null)
        {
            result = 0;
            return false;
        }

        try
        {
            result = Convert.ToDouble(value, CultureInfo.InvariantCulture);
            return double.IsFinite(result);
        }
        catch (Exception ex) when (ex is FormatException or InvalidCastException or OverflowException)
        {
            result = 0;
            return false;
        }
    }

    public void Dispose()
    {
        if (_disposed)
            return;

        _disposed = true;
        pdh.Dispose();
    }
}
