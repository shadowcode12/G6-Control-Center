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
        byte enable,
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
    private const int MaxQueuedOperations = 32;
    private readonly object _queueGate = new();
    private int _queuedOperations;
    private Task _operationTail = Task.CompletedTask;
    private BatteryChargeModeState? _currentState;
    private bool _isAvailable;
    private bool _flexiChargerAvailable;
    private string _statusMessage = "Waiting for CLV0001 FlexiCharger status (cmd 4 / 0x1E)…";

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
        byte enable,
        byte startPercent,
        byte stopPercent,
        CancellationToken cancellationToken = default) =>
        RunSerialized(() => SetFlexiChargerCore(enable, startPercent, stopPercent), cancellationToken);

    private SystemControlOperationResult ReadModeCore()
    {
        var flexiResult = _channel.ReadSystemCommand(Clv0001SystemControlPacketBuilder.ReadFlexiChargerSubCommand);
        if (flexiResult.Succeeded &&
            flexiResult.Payload is not null &&
            Clv0001SystemControlPacketBuilder.TryParseFlexiChargerResponse(flexiResult.Payload, out var parsedFlexi) &&
            parsedFlexi is not null)
        {
            var legacyResult = _channel.ReadSystemCommand(Clv0001SystemControlPacketBuilder.ReadBatteryModeSubCommand);
            var supportedMask = legacyResult.Succeeded &&
                                legacyResult.Payload is not null &&
                                Clv0001SystemControlPacketBuilder.TryParseBatteryModeResponse(legacyResult.Payload, out var parsedLegacy) &&
                                parsedLegacy is not null
                ? parsedLegacy.SupportedModesMask
                : (byte)0x00;

            _flexiChargerAvailable = true;
            _isAvailable = true;
            _currentState = BuildStateFromFlexi(parsedFlexi, supportedMask);
            _statusMessage = parsedFlexi.IsEnabled
                ? $"FlexiCharger ON · Start {parsedFlexi.StartPercent}% / Stop {parsedFlexi.StopPercent}% (0x1E)"
                : $"FlexiCharger OFF · Full 100% (EC {parsedFlexi.StartPercent}%/{parsedFlexi.StopPercent}%, 0x1E)";
            return new SystemControlOperationResult(true, _statusMessage);
        }

        // Fallback to legacy 0x15 read when 0x1E is unavailable on older EC firmware.
        var fallbackResult = _channel.ReadSystemCommand(Clv0001SystemControlPacketBuilder.ReadBatteryModeSubCommand);
        if (fallbackResult.Succeeded && fallbackResult.Payload is not null &&
            Clv0001SystemControlPacketBuilder.TryParseBatteryModeResponse(fallbackResult.Payload, out var parsed) &&
            parsed is not null)
        {
            _flexiChargerAvailable = false;
            _isAvailable = true;
            _currentState = parsed;
            _statusMessage = $"{_currentState.ModeName} (0x{_currentState.CurrentMode:X2}) · mask 0x{_currentState.SupportedModesMask:X2}";
            return new SystemControlOperationResult(true, _statusMessage);
        }

        _flexiChargerAvailable = false;
        _isAvailable = false;
        _statusMessage = flexiResult.Status == Clv0001ProviderStatus.AccessDenied ||
                         fallbackResult.Status == Clv0001ProviderStatus.AccessDenied
            ? "Access Denied — Run Elevated to read battery charge mode."
            : $"Battery charge mode unavailable: {fallbackResult.Message}";
        return new SystemControlOperationResult(false, _statusMessage);
    }

    private SystemControlOperationResult SetModeCore(byte mode)
    {
        EnsureUnlocked();
        if (mode > 3)
            throw new ArgumentOutOfRangeException(nameof(mode), "Battery charge mode must be between 0 and 3.");

        if (mode == (byte)BatteryChargeMode.FullCapacity)
        {
            if (_currentState is null)
                _ = ReadModeCore();

            if (_flexiChargerAvailable || (_currentState?.SupportedModesMask ?? 0) == 0)
                return SetFlexiChargerCore(0, 95, 100);
        }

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

    private SystemControlOperationResult SetFlexiChargerCore(byte enable, byte startPercent, byte stopPercent)
    {
        EnsureUnlocked();
        if (enable > 1)
            throw new ArgumentOutOfRangeException(nameof(enable), "FlexiCharger enable byte must be 0 (OFF) or 1 (ON).");

        if (!Clv0001SystemControlPacketBuilder.ValidateBatteryThresholds(startPercent, stopPercent, out var error))
            throw new ArgumentOutOfRangeException(nameof(startPercent), error);

        if (_currentState is { SupportedStartPercents: { Count: > 0 } supportedStarts, SupportedStopPercents: { Count: > 0 } supportedStops })
        {
            if (!supportedStarts.Contains(startPercent))
            {
                _statusMessage = $"Unsupported Start threshold {startPercent}%. EC supports: {string.Join(", ", supportedStarts)}%.";
                return new SystemControlOperationResult(false, _statusMessage);
            }

            if (!supportedStops.Contains(stopPercent))
            {
                _statusMessage = $"Unsupported Stop threshold {stopPercent}%. EC supports: {string.Join(", ", supportedStops)}%.";
                return new SystemControlOperationResult(false, _statusMessage);
            }
        }

        var expectedEnabled = enable == 1;
        var previous = _currentState is { StartPercent: not null, StopPercent: not null }
            ? $"{(_currentState.IsFlexiChargerEnabled == true ? "ON" : "OFF")} ({_currentState.StartPercent}%–{_currentState.StopPercent}%)"
            : _currentState?.ModeName ?? "Unknown";
        var target = $"{(expectedEnabled ? "ON" : "OFF")} ({startPercent}%–{stopPercent}%)";
        const string controlType = "CLV0001 FlexiCharger thresholds (0x1F)";

        _auditLog.Write(new ControlAuditEntry(
            DateTimeOffset.UtcNow,
            controlType,
            ControlAction.Requested,
            previous,
            target,
            "CLV0001 cmd=4 FlexiCharger write requested."));

        var writeResult = _channel.WriteSystemCommand(
            Clv0001SystemControlPacketBuilder.SetFlexiChargerSubCommand,
            [enable, startPercent, stopPercent]);
        if (!writeResult.Succeeded)
        {
            _statusMessage = $"Failed to apply FlexiCharger thresholds: {writeResult.Message}";
            _auditLog.Write(new ControlAuditEntry(
                DateTimeOffset.UtcNow,
                controlType,
                ControlAction.Failed,
                previous,
                target,
                writeResult.Message));
            return new SystemControlOperationResult(false, _statusMessage);
        }

        // Verify the EC actually persisted the requested FlexiCharger state via immediate 0x1E read-back.
        var readBackResult = _channel.ReadSystemCommand(Clv0001SystemControlPacketBuilder.ReadFlexiChargerSubCommand);
        if (!readBackResult.Succeeded ||
            readBackResult.Payload is null ||
            !Clv0001SystemControlPacketBuilder.TryParseFlexiChargerResponse(readBackResult.Payload, out var verifiedState) ||
            verifiedState is null)
        {
            _statusMessage = $"FlexiCharger write sent (0x1F), but 0x1E read-back verification failed: {readBackResult.Message}";
            _auditLog.Write(new ControlAuditEntry(
                DateTimeOffset.UtcNow,
                controlType,
                ControlAction.Failed,
                previous,
                target,
                _statusMessage));
            return new SystemControlOperationResult(false, _statusMessage);
        }

        _flexiChargerAvailable = true;
        _isAvailable = true;
        _currentState = BuildStateFromFlexi(verifiedState, _currentState?.SupportedModesMask ?? 0x00);

        var matches = verifiedState.IsEnabled == expectedEnabled &&
                      (!expectedEnabled || (verifiedState.StartPercent == startPercent && verifiedState.StopPercent == stopPercent));
        if (!matches)
        {
            _statusMessage =
                $"EC did not apply FlexiCharger {target}: read-back shows {(verifiedState.IsEnabled ? "ON" : "OFF")} ({verifiedState.StartPercent}%/{verifiedState.StopPercent}%).";
            _auditLog.Write(new ControlAuditEntry(
                DateTimeOffset.UtcNow,
                controlType,
                ControlAction.Failed,
                previous,
                target,
                _statusMessage));
            return new SystemControlOperationResult(false, _statusMessage);
        }

        _statusMessage = expectedEnabled
            ? $"Applied & verified FlexiCharger limit: start {verifiedState.StartPercent}% / stop {verifiedState.StopPercent}%."
            : $"Applied & verified FlexiCharger OFF (Full 100% · EC {verifiedState.StartPercent}%/{verifiedState.StopPercent}%).";
        _auditLog.Write(new ControlAuditEntry(
            DateTimeOffset.UtcNow,
            controlType,
            ControlAction.Applied,
            previous,
            target,
            _statusMessage));
        return new SystemControlOperationResult(true, _statusMessage);
    }

    private static BatteryChargeModeState BuildStateFromFlexi(FlexiChargerState flexi, byte supportedModesMask)
    {
        var currentMode = flexi.IsEnabled ? (byte)BatteryChargeMode.Custom : (byte)BatteryChargeMode.FullCapacity;
        return new BatteryChargeModeState(
            CurrentMode: currentMode,
            SupportedModesMask: supportedModesMask,
            ModeName: BatteryChargeModeState.FormatModeName(currentMode),
            StartPercent: flexi.StartPercent,
            StopPercent: flexi.StopPercent,
            IsFlexiChargerEnabled: flexi.IsEnabled,
            SupportedStartPercents: flexi.SupportedStartPercents,
            SupportedStopPercents: flexi.SupportedStopPercents);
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
            if (_queuedOperations >= MaxQueuedOperations)
                return Task.FromResult(new SystemControlOperationResult(false, "Battery control queue busy; try again shortly."));

            _queuedOperations++;
            var next = _operationTail.ContinueWith(_ =>
            {
                try
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    SystemControlOperationResult result;
                    lock (_gate)
                        result = operation();
                    StateChanged?.Invoke(this, EventArgs.Empty);
                    return result;
                }
                finally
                {
                    lock (_queueGate)
                        _queuedOperations--;
                }
            }, CancellationToken.None, TaskContinuationOptions.None, TaskScheduler.Default);
            _operationTail = next.ContinueWith(_ => { }, CancellationToken.None, TaskContinuationOptions.None, TaskScheduler.Default);
            return next;
        }
    }
}
