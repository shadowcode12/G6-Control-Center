using G6ControlCenter.Models;

namespace G6ControlCenter.Services;

public interface IBatteryChargeControlService
{
    event EventHandler? StateChanged;
    BatteryChargeModeState? CurrentState { get; }
    bool IsAvailable { get; }
    string StatusMessage { get; }
    Task<SystemControlOperationResult> ReadModeAsync(CancellationToken cancellationToken = default);
    Task<SystemControlOperationResult> SetModeAsync(byte mode, CancellationToken cancellationToken = default);
    Task<SystemControlOperationResult> SetFlexiChargerThresholdsAsync(
        byte mode,
        byte startPercent,
        byte stopPercent,
        CancellationToken cancellationToken = default);
}

public sealed class Clv0001BatteryChargeControlService : IBatteryChargeControlService
{
    private readonly IClv0001SystemControlChannel _channel;
    private readonly IControlAuditLog _auditLog;
    private readonly Func<bool> _isUnlocked;
    private readonly object _gate = new();
    private readonly object _queueGate = new();
    private Task _operationTail = Task.CompletedTask;
    private BatteryChargeModeState? _currentState;
    private bool _isAvailable;
    private string _statusMessage = "Waiting for CLV0001 battery charge mode (cmd 4 / 0x15)…";

    public Clv0001BatteryChargeControlService(
        IClv0001SystemControlChannel channel,
        IControlAuditLog auditLog,
        Func<bool> isUnlocked)
    {
        _channel = channel ?? throw new ArgumentNullException(nameof(channel));
        _auditLog = auditLog ?? throw new ArgumentNullException(nameof(auditLog));
        _isUnlocked = isUnlocked ?? throw new ArgumentNullException(nameof(isUnlocked));
    }

    public event EventHandler? StateChanged;
    public BatteryChargeModeState? CurrentState { get { lock (_gate) return _currentState; } }
    public bool IsAvailable { get { lock (_gate) return _isAvailable; } }
    public string StatusMessage { get { lock (_gate) return _statusMessage; } }

    public Task<SystemControlOperationResult> ReadModeAsync(CancellationToken cancellationToken = default) =>
        RunSerialized(ReadModeCore, cancellationToken);

    public Task<SystemControlOperationResult> SetModeAsync(byte mode, CancellationToken cancellationToken = default) =>
        RunSerialized(() => SetModeCore(mode), cancellationToken);

    public Task<SystemControlOperationResult> SetFlexiChargerThresholdsAsync(
        byte mode,
        byte startPercent,
        byte stopPercent,
        CancellationToken cancellationToken = default) =>
        RunSerialized(() => SetFlexiChargerCore(mode, startPercent, stopPercent), cancellationToken);

    private SystemControlOperationResult ReadModeCore()
    {
        var result = _channel.ReadSystemCommand(Clv0001SystemControlPacketBuilder.ReadBatteryModeSubCommand);
        if (!result.Succeeded || result.Payload is null ||
            !Clv0001SystemControlPacketBuilder.TryParseBatteryModeResponse(result.Payload, out var parsed) ||
            parsed is null)
        {
            _isAvailable = false;
            _statusMessage = result.Status == Clv0001ProviderStatus.AccessDenied
                ? "Access Denied — Run Elevated to read battery charge mode."
                : $"Battery charge mode unavailable: {result.Message}";
            return new SystemControlOperationResult(false, _statusMessage);
        }

        _isAvailable = true;
        _currentState = _currentState is not null &&
                        _currentState.CurrentMode == parsed.CurrentMode &&
                        _currentState.StartPercent.HasValue
            ? parsed with { StartPercent = _currentState.StartPercent, StopPercent = _currentState.StopPercent }
            : parsed;
        _statusMessage = $"{_currentState.ModeName} (0x{_currentState.CurrentMode:X2}) · mask 0x{_currentState.SupportedModesMask:X2}";
        return new SystemControlOperationResult(true, _statusMessage);
    }

    private SystemControlOperationResult SetModeCore(byte mode)
    {
        EnsureUnlocked();
        if (mode > 3)
            throw new ArgumentOutOfRangeException(nameof(mode), "Battery charge mode must be between 0 and 3.");

        var previous = _currentState is not null
            ? $"{_currentState.ModeName} (0x{_currentState.CurrentMode:X2})"
            : "Unknown";
        var target = $"{BatteryChargeModeState.FormatModeName(mode)} (0x{mode:X2})";

        var writeResult = WriteAudited(
            "CLV0001 battery charge mode (0x16)",
            previous,
            target,
            () => _channel.WriteSystemCommand(Clv0001SystemControlPacketBuilder.SetBatteryModeSubCommand, [mode]));
        if (!writeResult.Succeeded)
        {
            _statusMessage = $"Failed to set battery charge mode: {writeResult.Message}";
            return new SystemControlOperationResult(false, _statusMessage);
        }

        _ = ReadModeCore();
        _statusMessage = $"Battery charge mode set to {BatteryChargeModeState.FormatModeName(mode)}.";
        return new SystemControlOperationResult(true, _statusMessage);
    }

    private SystemControlOperationResult SetFlexiChargerCore(byte mode, byte startPercent, byte stopPercent)
    {
        EnsureUnlocked();
        if (!Clv0001SystemControlPacketBuilder.ValidateBatteryThresholds(startPercent, stopPercent, out var error))
            throw new ArgumentOutOfRangeException(nameof(startPercent), error);

        var previous = _currentState is { StartPercent: not null, StopPercent: not null }
            ? $"{_currentState.ModeName} ({_currentState.StartPercent}%–{_currentState.StopPercent}%)"
            : _currentState?.ModeName ?? "Unknown";
        var target = $"Mode 0x{mode:X2} ({startPercent}%–{stopPercent}%)";

        var writeResult = WriteAudited(
            "CLV0001 FlexiCharger thresholds (0x1F)",
            previous,
            target,
            () => _channel.WriteSystemCommand(
                Clv0001SystemControlPacketBuilder.SetFlexiChargerSubCommand,
                [mode, startPercent, stopPercent]));
        if (!writeResult.Succeeded)
        {
            _statusMessage = $"Failed to apply FlexiCharger thresholds: {writeResult.Message}";
            return new SystemControlOperationResult(false, _statusMessage);
        }

        _currentState = (_currentState ?? new BatteryChargeModeState(mode, 0x0F, BatteryChargeModeState.FormatModeName(mode))) with
        {
            CurrentMode = mode,
            ModeName = BatteryChargeModeState.FormatModeName(mode),
            StartPercent = startPercent,
            StopPercent = stopPercent
        };
        _ = ReadModeCore();
        _statusMessage = $"Applied FlexiCharger limit: start {startPercent}% / stop {stopPercent}%.";
        return new SystemControlOperationResult(true, _statusMessage);
    }

    private Clv0001IoctlResult WriteAudited(
        string controlType,
        string previousValue,
        string targetValue,
        Func<Clv0001IoctlResult> write)
    {
        _auditLog.Write(new ControlAuditEntry(
            DateTimeOffset.UtcNow,
            controlType,
            ControlAction.Requested,
            previousValue,
            targetValue,
            "CLV0001 cmd=4 battery control requested."));

        var result = write();
        _auditLog.Write(new ControlAuditEntry(
            DateTimeOffset.UtcNow,
            controlType,
            result.Succeeded ? ControlAction.Applied : ControlAction.Failed,
            previousValue,
            targetValue,
            result.Message));
        return result;
    }

    private void EnsureUnlocked()
    {
        if (!_isUnlocked())
            throw new InvalidOperationException("Unlock hardware control for this session before changing battery charge settings.");
    }

    private Task<SystemControlOperationResult> RunSerialized(
        Func<SystemControlOperationResult> operation,
        CancellationToken cancellationToken)
    {
        lock (_queueGate)
        {
            var next = _operationTail.ContinueWith(_ =>
            {
                cancellationToken.ThrowIfCancellationRequested();
                SystemControlOperationResult result;
                lock (_gate)
                    result = operation();
                StateChanged?.Invoke(this, EventArgs.Empty);
                return result;
            }, CancellationToken.None, TaskContinuationOptions.None, TaskScheduler.Default);
            _operationTail = next.ContinueWith(_ => { }, CancellationToken.None, TaskContinuationOptions.None, TaskScheduler.Default);
            return next;
        }
    }
}
