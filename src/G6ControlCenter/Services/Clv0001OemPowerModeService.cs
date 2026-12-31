using G6ControlCenter.Models;

namespace G6ControlCenter.Services;

public interface IOemPowerModeService
{
    event EventHandler? StateChanged;
    OemPowerModeState? CurrentState { get; }
    bool IsAvailable { get; }
    string StatusMessage { get; }
    Task<SystemControlOperationResult> ReadModeAsync(CancellationToken cancellationToken = default);
    Task<SystemControlOperationResult> SetModeAsync(byte modeIndex, CancellationToken cancellationToken = default);
}

public sealed class Clv0001OemPowerModeService : IOemPowerModeService
{
    private readonly IClv0001SystemControlChannel _channel;
    private readonly IControlAuditLog _auditLog;
    private readonly Func<bool> _isUnlocked;
    private readonly object _gate = new();
    private const int MaxQueuedOperations = 32;
    private readonly object _queueGate = new();
    private int _queuedOperations;
    private Task _operationTail = Task.CompletedTask;
    private OemPowerModeState? _currentState;
    private bool _isAvailable;
    private string _statusMessage = "Waiting for CLV0001 OEM power mode (cmd 4 / 0x36)…";

    public Clv0001OemPowerModeService(
        IClv0001SystemControlChannel channel,
        IControlAuditLog auditLog,
        Func<bool> isUnlocked)
    {
        _channel = channel ?? throw new ArgumentNullException(nameof(channel));
        _auditLog = auditLog ?? throw new ArgumentNullException(nameof(auditLog));
        _isUnlocked = isUnlocked ?? throw new ArgumentNullException(nameof(isUnlocked));
    }

    public event EventHandler? StateChanged;
    public OemPowerModeState? CurrentState { get { lock (_gate) return _currentState; } }
    public bool IsAvailable { get { lock (_gate) return _isAvailable; } }
    public string StatusMessage { get { lock (_gate) return _statusMessage; } }

    public Task<SystemControlOperationResult> ReadModeAsync(CancellationToken cancellationToken = default) =>
        RunSerialized(ReadModeCore, cancellationToken);

    public Task<SystemControlOperationResult> SetModeAsync(byte modeIndex, CancellationToken cancellationToken = default) =>
        RunSerialized(() => SetModeCore(modeIndex), cancellationToken);

    private SystemControlOperationResult ReadModeCore()
    {
        var result = _channel.ReadSystemCommand(Clv0001SystemControlPacketBuilder.ReadPowerModeSubCommand);
        if (!result.Succeeded || result.Payload is null ||
            !Clv0001SystemControlPacketBuilder.TryParsePowerModeResponse(result.Payload, out var parsed) ||
            parsed is null)
        {
            _isAvailable = false;
            _statusMessage = result.Status == Clv0001ProviderStatus.AccessDenied
                ? "Access Denied — Run Elevated to read OEM power mode."
                : $"OEM power mode unavailable: {result.Message}";
            return new SystemControlOperationResult(false, _statusMessage);
        }

        _isAvailable = true;
        _currentState = parsed;
        _statusMessage = $"{parsed.CurrentModeName} (index {parsed.CurrentModeIndex}/{parsed.ModeCount})";
        return new SystemControlOperationResult(true, _statusMessage);
    }

    private SystemControlOperationResult SetModeCore(byte modeIndex)
    {
        EnsureUnlocked();
        if (_currentState is not null &&
            !_currentState.SupportedModes.Any(option => option.Index == modeIndex))
        {
            throw new ArgumentOutOfRangeException(
                nameof(modeIndex),
                $"OEM power mode index {modeIndex} is not reported by cmd 4 / 0x36.");
        }

        var previous = _currentState is not null
            ? $"{_currentState.CurrentModeName} ({_currentState.CurrentModeIndex})"
            : "Unknown";
        var target = $"{OemPowerModeState.FormatModeName(modeIndex)} ({modeIndex})";

        _auditLog.Write(new ControlAuditEntry(
            DateTimeOffset.UtcNow,
            "CLV0001 OEM power mode (0x37)",
            ControlAction.Requested,
            previous,
            target,
            "CLV0001 cmd=4 OEM power mode change requested."));

        var writeResult = _channel.WriteSystemCommand(
            Clv0001SystemControlPacketBuilder.SetPowerModeSubCommand,
            [modeIndex]);

        _auditLog.Write(new ControlAuditEntry(
            DateTimeOffset.UtcNow,
            "CLV0001 OEM power mode (0x37)",
            writeResult.Succeeded ? ControlAction.Applied : ControlAction.Failed,
            previous,
            target,
            writeResult.Message));

        if (!writeResult.Succeeded)
        {
            _statusMessage = $"Failed to set OEM power mode: {writeResult.Message}";
            return new SystemControlOperationResult(false, _statusMessage);
        }

        _ = ReadModeCore();
        _statusMessage = $"OEM power mode set to {OemPowerModeState.FormatModeName(modeIndex)}.";
        return new SystemControlOperationResult(true, _statusMessage);
    }

    private void EnsureUnlocked()
    {
        if (!_isUnlocked())
            throw new InvalidOperationException("Unlock hardware control for this session before changing OEM power mode.");
    }

    private Task<SystemControlOperationResult> RunSerialized(
        Func<SystemControlOperationResult> operation,
        CancellationToken cancellationToken)
    {
        lock (_queueGate)
        {
            if (_queuedOperations >= MaxQueuedOperations)
                return Task.FromResult(new SystemControlOperationResult(false, "OEM power mode queue busy; try again shortly."));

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
