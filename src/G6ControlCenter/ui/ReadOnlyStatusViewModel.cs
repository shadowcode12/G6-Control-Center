using System.Windows.Threading;
using G6ControlCenter.Core.Capabilities;
using G6ControlCenter.Core.Models;
using G6ControlCenter.Infrastructure;
using G6ControlCenter.Providers.OemBridge;
using G6ControlCenter.Providers.WmiPdh;

namespace G6ControlCenter.UI;

public sealed class ReadOnlyStatusViewModel : ObservableObject, IDisposable
{
    private static readonly TimeSpan PollInterval = TimeSpan.FromSeconds(3);
    private readonly Dispatcher _dispatcher = Dispatcher.CurrentDispatcher;
    private readonly WmiPdhTelemetryProvider _telemetry = new(new WindowsWmiQueryExecutor(), new PdhPerformanceCounter());
    private readonly IOemBridgeProvider[] _oemProviders =
    [
        new InsydeDchuProvider(),
        new GetProductDllProvider(),
        new AcpiBridgeProvider()
    ];
    private CancellationTokenSource? _cancellation;
    private string _cpuMaximumClockSpeed = "Waiting for WMI…";
    private string _processorPerformance = "Waiting for PDH…";
    private IReadOnlyList<ProviderCapability> _providers = [];

    public string CpuMaximumClockSpeed { get => _cpuMaximumClockSpeed; private set => SetProperty(ref _cpuMaximumClockSpeed, value); }
    public string ProcessorPerformance { get => _processorPerformance; private set => SetProperty(ref _processorPerformance, value); }
    public IReadOnlyList<ProviderCapability> Providers { get => _providers; private set => SetProperty(ref _providers, value); }
    public string SafetyBadge => "READ-ONLY / UNVERIFIED IOCTLs";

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
                var snapshot = await Task.Run(_telemetry.ReadSnapshot, cancellationToken);
                var providers = snapshot.Providers.Concat(_oemProviders.Select(provider => provider.ReadStatus())).ToArray();
                await _dispatcher.InvokeAsync(() => Apply(snapshot, providers));
                await Task.Delay(PollInterval, cancellationToken);
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            await _dispatcher.InvokeAsync(() =>
            {
                CpuMaximumClockSpeed = "N/A";
                ProcessorPerformance = "N/A";
                Providers =
                [
                    new ProviderCapability("status.error", "Read-only telemetry", ProviderAvailability.Unavailable,
                        $"{ex.GetType().Name}: {ex.Message}")
                ];
            });
        }
        finally
        {
            _telemetry.Dispose();
        }
    }

    private void Apply(ReadOnlyTelemetrySnapshot snapshot, IReadOnlyList<ProviderCapability> providers)
    {
        CpuMaximumClockSpeed = Format(snapshot.CpuMaximumClockSpeed);
        ProcessorPerformance = Format(snapshot.ProcessorPerformance);
        Providers = providers;
    }

    private static string Format(TelemetryReading reading) =>
        reading.Value is double value
            ? $"{value:0.#} {reading.Unit} · {reading.Detail}"
            : $"{reading.Availability} · {reading.Detail}";

    public void Dispose()
    {
        _cancellation?.Cancel();
        _cancellation?.Dispose();
        _cancellation = null;
    }
}
