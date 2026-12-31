using System.Windows.Threading;
using G6ControlCenter.Infrastructure;
using G6ControlCenter.Models;
using G6ControlCenter.Providers.WmiPdh;
using G6ControlCenter.Services;

namespace G6ControlCenter.UI;

public sealed class BatteryTelemetryViewModel : ObservableObject, IDisposable
{
    private static readonly TimeSpan PollInterval = TimeSpan.FromSeconds(15);
    private readonly Dispatcher _dispatcher = Dispatcher.CurrentDispatcher;
    private readonly BatteryTelemetryService _service = new(
        new WindowsSystemPowerStatusReader(),
        new WindowsSystemBatteryStateReader(),
        new WmiDesignedBatteryCapacityReader(new WindowsWmiQueryExecutor()));
    private CancellationTokenSource? _cancellation;
    private bool _isAvailable;
    private string _statusMessage = "Waiting for Windows battery telemetry…";
    private string _chargePercent = "N/A";
    private string _powerSource = "N/A";
    private string _chargeState = "N/A";
    private string _batterySaver = "N/A";
    private string _estimatedTimeRemaining = "N/A";
    private string _fullChargeCapacity = "N/A";
    private string _remainingCapacity = "N/A";
    private string _chargeRate = "N/A";
    private double? _chargeRateWatts;
    private string _designedCapacity = "N/A (requires elevation or not exposed)";
    private string _wearPercentage = "N/A (requires elevation or not exposed)";

    public bool IsAvailable { get => _isAvailable; private set => SetProperty(ref _isAvailable, value); }
    public string StatusMessage { get => _statusMessage; private set => SetProperty(ref _statusMessage, value); }
    public string ChargePercent { get => _chargePercent; private set => SetProperty(ref _chargePercent, value); }
    public string PowerSource { get => _powerSource; private set => SetProperty(ref _powerSource, value); }
    public string ChargeState { get => _chargeState; private set => SetProperty(ref _chargeState, value); }
    public string BatterySaver { get => _batterySaver; private set => SetProperty(ref _batterySaver, value); }
    public string EstimatedTimeRemaining { get => _estimatedTimeRemaining; private set => SetProperty(ref _estimatedTimeRemaining, value); }
    public string FullChargeCapacity { get => _fullChargeCapacity; private set => SetProperty(ref _fullChargeCapacity, value); }
    public string RemainingCapacity { get => _remainingCapacity; private set => SetProperty(ref _remainingCapacity, value); }
    public string ChargeRate { get => _chargeRate; private set => SetProperty(ref _chargeRate, value); }
    public double? ChargeRateWatts { get => _chargeRateWatts; private set => SetProperty(ref _chargeRateWatts, value); }
    public string DesignedCapacity { get => _designedCapacity; private set => SetProperty(ref _designedCapacity, value); }
    public string WearPercentage { get => _wearPercentage; private set => SetProperty(ref _wearPercentage, value); }
    public event Action<double?, string>? ChargeRateSampled;

    public void Start()
    {
        if (_cancellation is not null)
            return;

        _cancellation = new CancellationTokenSource();
        _ = PollAsync(_cancellation.Token);
    }

    private async Task PollAsync(CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            try
            {
                var snapshot = await Task.Run(_service.Read, cancellationToken);
                await _dispatcher.InvokeAsync(() => Apply(snapshot));
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex)
            {
                await _dispatcher.InvokeAsync(() =>
                {
                    IsAvailable = false;
                    StatusMessage = $"Battery telemetry error: {ex.GetType().Name}: {ex.Message} (retrying)";
                    ChargePercent = "N/A";
                    PowerSource = "N/A";
                    ChargeState = "N/A";
                    BatterySaver = "N/A";
                    EstimatedTimeRemaining = "N/A";
                    FullChargeCapacity = "N/A";
                    RemainingCapacity = "N/A";
                    ChargeRate = "N/A";
                    ChargeRateWatts = null;
                    ChargeRateSampled?.Invoke(null, ChargeRate);
                    DesignedCapacity = "N/A (requires elevation or not exposed)";
                    WearPercentage = "N/A (requires elevation or not exposed)";
                });
            }

            try
            {
                await Task.Delay(PollInterval, cancellationToken);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                return;
            }
        }
    }

    private void Apply(BatteryTelemetrySnapshot snapshot)
    {
        IsAvailable = snapshot.IsAvailable;
        StatusMessage = snapshot.StatusMessage;
        ChargePercent = snapshot.ChargePercent;
        PowerSource = snapshot.PowerSource;
        ChargeState = snapshot.ChargeState;
        BatterySaver = snapshot.BatterySaver;
        EstimatedTimeRemaining = snapshot.EstimatedTimeRemaining;
        FullChargeCapacity = snapshot.FullChargeCapacity;
        RemainingCapacity = snapshot.RemainingCapacity;
        ChargeRate = snapshot.ChargeRate;
        ChargeRateWatts = snapshot.ChargeRateMilliwatts is double rateMilliwatts
            ? rateMilliwatts / 1000
            : null;
        ChargeRateSampled?.Invoke(ChargeRateWatts, ChargeRate);
        DesignedCapacity = snapshot.DesignedCapacity;
        WearPercentage = snapshot.WearPercentage;
    }

    public void Dispose()
    {
        _cancellation?.Cancel();
        _cancellation?.Dispose();
        _cancellation = null;
    }
}
