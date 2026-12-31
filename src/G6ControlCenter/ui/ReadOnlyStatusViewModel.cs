using System.Windows.Threading;
using G6ControlCenter.Core.Capabilities;
using G6ControlCenter.Core.Models;
using G6ControlCenter.Infrastructure;
using G6ControlCenter.Models;
using G6ControlCenter.Providers.OemBridge;
using G6ControlCenter.Providers.WmiPdh;
using G6ControlCenter.Services;

namespace G6ControlCenter.UI;

public sealed class ReadOnlyStatusViewModel : ObservableObject, IDisposable
{
    private static readonly TimeSpan PollInterval = TimeSpan.FromSeconds(3);
    private readonly Dispatcher _dispatcher = Dispatcher.CurrentDispatcher;
    private readonly WmiPdhTelemetryProvider _telemetry = new(new WindowsWmiQueryExecutor(), new PdhPerformanceCounter());
    private readonly OperatingSystemTelemetryService _osTelemetry = new(
        new WindowsActivePowerPlanReader(),
        new WindowsPrimaryDisplayReader());
    private readonly IOemBridgeProvider[] _oemProviders =
    [
        new InsydeDchuProvider(),
        new GetProductDllProvider()
    ];
    private ProviderCapability _clv0001Telemetry = new(
        "oem.clv0001-readonly-telemetry",
        "CLV0001 Read-Only Telemetry",
        ProviderAvailability.Unavailable,
        "Unavailable");
    private CancellationTokenSource? _cancellation;
    private string _cpuMaximumClockSpeed = "Waiting for WMI…";
    private string _processorPerformance = "Waiting for PDH…";
    private double? _cpuMaximumClockSpeedMHz;
    private double? _processorPerformancePercent;
    private string _activePowerPlan = "Waiting for Windows power plan…";
    private string _activePowerPlanDetail = string.Empty;
    private string _primaryDisplayResolution = "Waiting for display settings…";
    private string _primaryDisplayRefreshRate = "N/A";
    private string _primaryDisplayDetail = string.Empty;
    private IReadOnlyList<ProviderCapability> _providers = [];

    public string CpuMaximumClockSpeed { get => _cpuMaximumClockSpeed; private set => SetProperty(ref _cpuMaximumClockSpeed, value); }
    public string ProcessorPerformance { get => _processorPerformance; private set => SetProperty(ref _processorPerformance, value); }
    public double? CpuMaximumClockSpeedMHz { get => _cpuMaximumClockSpeedMHz; private set => SetProperty(ref _cpuMaximumClockSpeedMHz, value); }
    public double? ProcessorPerformancePercent { get => _processorPerformancePercent; private set => SetProperty(ref _processorPerformancePercent, value); }
    public string ActivePowerPlan { get => _activePowerPlan; private set => SetProperty(ref _activePowerPlan, value); }
    public string ActivePowerPlanDetail { get => _activePowerPlanDetail; private set => SetProperty(ref _activePowerPlanDetail, value); }
    public string PrimaryDisplayResolution { get => _primaryDisplayResolution; private set => SetProperty(ref _primaryDisplayResolution, value); }
    public string PrimaryDisplayRefreshRate { get => _primaryDisplayRefreshRate; private set => SetProperty(ref _primaryDisplayRefreshRate, value); }
    public string PrimaryDisplayDetail { get => _primaryDisplayDetail; private set => SetProperty(ref _primaryDisplayDetail, value); }
    public string ProcessorPerformanceNote => "Raw PDH percentage relative to nominal performance; it can exceed 100% under turbo. Zero or missing values display as N/A.";
    public IReadOnlyList<ProviderCapability> Providers { get => _providers; private set => SetProperty(ref _providers, value); }
    public string SafetyBadge => "READ-ONLY · WHITELISTED CLV0001 TELEMETRY";

    public void SetClv0001TelemetryState(ProviderAvailability availability, string detail)
    {
        _clv0001Telemetry = new ProviderCapability(
            "oem.clv0001-readonly-telemetry",
            "CLV0001 Read-Only Telemetry",
            availability,
            detail);
        Providers = Providers
            .Where(provider => provider.Id != _clv0001Telemetry.Id)
            .Append(_clv0001Telemetry)
            .ToArray();
    }

    public void Start()
    {
        if (_cancellation is not null)
            return;

        _cancellation = new CancellationTokenSource();
        _ = PollAsync(_cancellation.Token);
    }

    private async Task PollAsync(CancellationToken cancellationToken)
    {
        try
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                try
                {
                    var snapshot = await Task.Run(_telemetry.ReadSnapshot, cancellationToken);
                    var osSnapshot = await Task.Run(_osTelemetry.Read, cancellationToken);
                    var providers = snapshot.Providers
                        .Concat(_oemProviders.Select(provider => provider.ReadStatus()))
                        .Append(_clv0001Telemetry)
                        .Append(new ProviderCapability(
                            "windows.active-power-plan",
                            "Active power plan",
                            osSnapshot.ActivePowerPlan.IsAvailable ? ProviderAvailability.Available : ProviderAvailability.Unavailable,
                            osSnapshot.ActivePowerPlan.Detail))
                        .Append(new ProviderCapability(
                            "windows.primary-display",
                            "Primary display mode",
                            osSnapshot.PrimaryDisplay.IsAvailable ? ProviderAvailability.Available : ProviderAvailability.Unavailable,
                            osSnapshot.PrimaryDisplay.Detail))
                        .ToArray();
                    await _dispatcher.InvokeAsync(() => Apply(snapshot, osSnapshot, providers));
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    return;
                }
                catch (Exception ex)
                {
                    await _dispatcher.InvokeAsync(() =>
                    {
                        CpuMaximumClockSpeed = "N/A";
                        ProcessorPerformance = "N/A";
                        CpuMaximumClockSpeedMHz = null;
                        ProcessorPerformancePercent = null;
                        ActivePowerPlan = "N/A";
                        ActivePowerPlanDetail = $"{ex.Message} (retrying)";
                        PrimaryDisplayResolution = "N/A";
                        PrimaryDisplayRefreshRate = "N/A";
                        PrimaryDisplayDetail = $"{ex.Message} (retrying)";
                        Providers =
                        [
                            new ProviderCapability("status.error", "Read-only telemetry", ProviderAvailability.Unavailable,
                                $"{ex.GetType().Name}: {ex.Message} (retrying)")
                        ];
                    });
                }

                await Task.Delay(PollInterval, cancellationToken);
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
        finally
        {
            _telemetry.Dispose();
        }
    }

    private void Apply(
        ReadOnlyTelemetrySnapshot snapshot,
        OperatingSystemTelemetrySnapshot osSnapshot,
        IReadOnlyList<ProviderCapability> providers)
    {
        CpuMaximumClockSpeed = Format(snapshot.CpuMaximumClockSpeed);
        ProcessorPerformance = Format(snapshot.ProcessorPerformance);
        CpuMaximumClockSpeedMHz = snapshot.CpuMaximumClockSpeed.Value;
        ProcessorPerformancePercent = snapshot.ProcessorPerformance.Value;
        ActivePowerPlan = osSnapshot.ActivePowerPlan.Value;
        ActivePowerPlanDetail = osSnapshot.ActivePowerPlan.Detail;
        PrimaryDisplayResolution = osSnapshot.PrimaryDisplay.Resolution;
        PrimaryDisplayRefreshRate = osSnapshot.PrimaryDisplay.RefreshRate;
        PrimaryDisplayDetail = osSnapshot.PrimaryDisplay.Detail;
        Providers = providers;
    }

    private static string Format(TelemetryReading reading) =>
        reading.Value is double value
            ? $"{value:0.#} {reading.Unit} · {reading.Detail}"
            : $"N/A · {reading.Detail}";

    public void Dispose()
    {
        _cancellation?.Cancel();
        _cancellation?.Dispose();
        _cancellation = null;
    }
}
