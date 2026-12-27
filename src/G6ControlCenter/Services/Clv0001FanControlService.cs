using G6ControlCenter.Models;

namespace G6ControlCenter.Services;

public sealed record Clv0001FanControlOperationResult(bool Succeeded, string Message);

public interface IClv0001FanControlService
{
    event EventHandler? StateChanged;
    bool IsInitialized { get; }
    bool IsAvailable { get; }
    bool IsUnlocked { get; }
    bool AutoRevertOnExit { get; }
    bool HasSessionOverride { get; }
    Clv0001FanMode CurrentMode { get; }
    int CurrentIncrementPercent { get; }
    Clv0001FactoryFanTable FactoryFanTable { get; }
    string StatusMessage { get; }
    string FactoryTableSummary { get; }
    string ModeBadge { get; }
    Clv0001SensorSnapshot? LastReadbackSnapshot { get; }
    (FanCurveProfile Cpu, FanCurveProfile Gpu)? LastAppliedCurves => null;
    void SetUnlocked(bool unlocked);
    void SetAutoRevertOnExit(bool enabled);
    Task<Clv0001FanControlOperationResult> InitializeAsync(CancellationToken cancellationToken = default);
    Task<Clv0001FanControlOperationResult> SetFanModeAsync(
        Clv0001FanMode mode,
        CancellationToken cancellationToken = default);
    Task<Clv0001FanControlOperationResult> SetFanIncrementAsync(
        int percent,
        CancellationToken cancellationToken = default);
    Task<Clv0001FanControlOperationResult> ApplyCustomCurvesAsync(
        FanCurveProfile cpuCurve,
        FanCurveProfile gpuCurve,
        CancellationToken cancellationToken = default);
    Task<Clv0001FanControlOperationResult> RestoreAutomaticAsync(
        CancellationToken cancellationToken = default);
    Task<Clv0001FanControlOperationResult> AutoRevertOnShutdownAsync(
        CancellationToken cancellationToken = default);
}

public sealed class Clv0001FanControlService : IClv0001FanControlService
{
    private readonly object _gate = new();
    private readonly object _initializeGate = new();
    private readonly object _queueGate = new();
    private Task _operationTail = Task.CompletedTask;
    private readonly IClv0001FanControlChannel _channel;
    private readonly IControlAuditLog _auditLog;
    private bool _initialized;
    private bool _available;
    private bool _unlocked;
    private bool _autoRevertOnExit = true;
    private bool _hasSessionOverride;
    private bool _modeStateKnown;
    private bool _incrementStateKnown = true;
    private Clv0001FanMode _currentMode = Clv0001FanMode.Automatic;
    private int _currentIncrementPercent;
    private Clv0001FactoryFanTable _factoryFanTable = new(2, FanCurveProfile.Default, FanCurveProfile.Default);
    private Clv0001SensorSnapshot? _lastReadbackSnapshot;
    private string _statusMessage = "Locked (Safe Mode) · waiting for CLV0001";
    private string _factoryTableSummary = "Factory fan table not loaded; safe defaults are active.";

    public Clv0001FanControlService(IClv0001FanControlChannel channel, IControlAuditLog auditLog)
    {
        _channel = channel ?? throw new ArgumentNullException(nameof(channel));
        _auditLog = auditLog ?? throw new ArgumentNullException(nameof(auditLog));
    }

    public event EventHandler? StateChanged;
    public bool IsInitialized { get { lock (_gate) return _initialized; } }
    public bool IsAvailable { get { lock (_gate) return _available; } }
    public bool IsUnlocked { get { lock (_gate) return _unlocked; } }
    public bool AutoRevertOnExit { get { lock (_gate) return _autoRevertOnExit; } }
    public bool HasSessionOverride { get { lock (_gate) return _hasSessionOverride; } }
    public Clv0001FanMode CurrentMode { get { lock (_gate) return _currentMode; } }
    public int CurrentIncrementPercent { get { lock (_gate) return _currentIncrementPercent; } }
    public Clv0001FactoryFanTable FactoryFanTable { get { lock (_gate) return _factoryFanTable; } }
    public string StatusMessage { get { lock (_gate) return _statusMessage; } }
    public string FactoryTableSummary { get { lock (_gate) return _factoryTableSummary; } }
    public Clv0001SensorSnapshot? LastReadbackSnapshot { get { lock (_gate) return _lastReadbackSnapshot; } }
    private (FanCurveProfile Cpu, FanCurveProfile Gpu)? _lastAppliedCurves;
    public (FanCurveProfile Cpu, FanCurveProfile Gpu)? LastAppliedCurves { get { lock (_gate) return _lastAppliedCurves; } }
    public string ModeBadge
    {
        get
        {
            lock (_gate)
            {
                if (!_hasSessionOverride)
                    return _unlocked ? "EC Default" : "EC Default (Locked)";
                if (!_modeStateKnown)
                    return "Override status unknown";

                return _currentMode switch
                {
                    Clv0001FanMode.Automatic when !_incrementStateKnown =>
                        "Automatic (increment status unknown)",
                    Clv0001FanMode.Automatic when _currentIncrementPercent > 0 =>
                        $"Automatic (+{_currentIncrementPercent}%)",
                    Clv0001FanMode.Automatic => "Automatic",
                    Clv0001FanMode.Maximum => "Maximum",
                    Clv0001FanMode.Custom => "Custom",
                    _ => throw new InvalidOperationException($"Unknown CLV0001 fan mode: {_currentMode}")
                };
            }
        }
    }

    public void SetUnlocked(bool unlocked)
    {
        lock (_gate)
        {
            if (unlocked && (!_initialized || !_available))
                unlocked = false;
            _unlocked = unlocked;
            _statusMessage = !_initialized
                ? "Locked (Safe Mode) · CLV0001 initialization is pending"
                : !_available
                    ? _channel.WriteBlockReason ?? "Unavailable · CLV0001 write handle is not available"
                    : unlocked
                        ? "Armed · session fan writes enabled"
                        : _hasSessionOverride
                            ? $"Locked · {_currentMode} override remains active; Restore Automatic is available"
                            : "Locked (Safe Mode) · fan writes disabled";
        }

        StateChanged?.Invoke(this, EventArgs.Empty);
    }

    public void SetAutoRevertOnExit(bool enabled)
    {
        lock (_gate)
            _autoRevertOnExit = enabled;
        StateChanged?.Invoke(this, EventArgs.Empty);
    }

    public Task<Clv0001FanControlOperationResult> InitializeAsync(
        CancellationToken cancellationToken = default) =>
        Task.Run(() => Initialize(), cancellationToken);

    public Task<Clv0001FanControlOperationResult> SetFanModeAsync(
        Clv0001FanMode mode,
        CancellationToken cancellationToken = default) =>
        RunOperation(() => SetFanMode(mode), cancellationToken);

    public Task<Clv0001FanControlOperationResult> SetFanIncrementAsync(
        int percent,
        CancellationToken cancellationToken = default) =>
        RunOperation(() => SetFanIncrement(percent), cancellationToken);

    public Task<Clv0001FanControlOperationResult> ApplyCustomCurvesAsync(
        FanCurveProfile cpuCurve,
        FanCurveProfile gpuCurve,
        CancellationToken cancellationToken = default) =>
        RunOperation(() => ApplyCustomCurves(cpuCurve, gpuCurve), cancellationToken);

    public Task<Clv0001FanControlOperationResult> RestoreAutomaticAsync(
        CancellationToken cancellationToken = default) =>
        RunOperation(() => RestoreAutomatic(automaticRevert: false), cancellationToken);

    public Task<Clv0001FanControlOperationResult> AutoRevertOnShutdownAsync(
        CancellationToken cancellationToken = default) =>
        RunOperation(() =>
        {
            if (!_autoRevertOnExit || !_hasSessionOverride)
                return new Clv0001FanControlOperationResult(true, "Auto-revert not required.");
            return RestoreAutomatic(automaticRevert: true);
        }, cancellationToken);

    private Clv0001FanControlOperationResult Initialize()
    {
        lock (_initializeGate)
        {
            lock (_gate)
            {
                if (_initialized)
                    return new Clv0001FanControlOperationResult(_available, _statusMessage);
            }

            var result = _channel.ReadCommand(Clv0001TelemetryPacketParser.FactoryFanTableCommandId);
            Clv0001FactoryFanTable? parsedTable = null;
            var hasFactoryTable = result.Succeeded &&
                                  result.Payload is not null &&
                                  Clv0001TelemetryPacketParser.TryParseFactoryFanTable(result.Payload, out parsedTable);
            var canWrite = _channel.HasWriteAccess;
            lock (_gate)
            {
                _initialized = true;
                _available = canWrite;
                if (hasFactoryTable && parsedTable is not null)
                {
                    _factoryFanTable = parsedTable;
                    _factoryTableSummary = parsedTable.Summary;
                }

                _statusMessage = _channel.WriteBlockReason is { } blockReason
                    ? blockReason
                    : !_available
                    ? result.Status == Clv0001ProviderStatus.AccessDenied || result.Succeeded
                        ? "Access Denied — Run Elevated"
                        : "Unavailable · CLV0001 write handle is not available"
                    : hasFactoryTable
                        ? "Locked (Safe Mode) · factory fan table loaded from cmd 13"
                        : "Locked (Safe Mode) · using verified safe curve defaults; cmd 13 unavailable";
            }
        }

        StateChanged?.Invoke(this, EventArgs.Empty);
        lock (_gate)
            return new Clv0001FanControlOperationResult(_available, _statusMessage);
    }

    private Clv0001FanControlOperationResult SetFanMode(Clv0001FanMode mode)
    {
        EnsureUnlockedAndAvailable();
        if (mode is not (Clv0001FanMode.Automatic or Clv0001FanMode.Maximum))
            throw new InvalidOperationException("Custom mode can only be activated by applying a validated custom curve.");

        var previous = ModeBadge;
        _modeStateKnown = false;
        var modeResult = WriteAudited(
            "CLV0001 fan mode",
            previous,
            mode.ToString(),
            () => _channel.SetFanMode(mode),
            ControlAction.Applied);
        if (!modeResult.Succeeded)
            return SetFailure(modeResult.Message);

        _hasSessionOverride = true;
        _currentMode = mode;
        _modeStateKnown = true;
        if (mode == Clv0001FanMode.Automatic)
        {
            var incrementResult = WriteIncrement(_currentIncrementPercent, ControlAction.Applied);
            if (!incrementResult.Succeeded)
                return SetFailure($"Automatic mode is active, but applying the current increment failed: {incrementResult.Message}");
        }

        ReadBackTelemetry();
        _statusMessage = $"Armed · {ModeBadge} active";
        return new Clv0001FanControlOperationResult(true, _statusMessage);
    }

    private Clv0001FanControlOperationResult SetFanIncrement(int percent)
    {
        EnsureUnlockedAndAvailable();
        if (percent is < 0 or > Clv0001FanControlPacketBuilder.MaximumIncrementPercent)
            throw new ArgumentOutOfRangeException(nameof(percent), "Fan increment must be from 0% through 100%.");
        if (!_hasSessionOverride || !_modeStateKnown || _currentMode != Clv0001FanMode.Automatic)
            return SetFailure("Select Automatic mode before applying a fan increment.");

        var result = WriteIncrement(percent, ControlAction.Applied);
        if (!result.Succeeded)
            return SetFailure(result.Message);

        _currentIncrementPercent = percent;
        ReadBackTelemetry();
        _statusMessage = $"Armed · {ModeBadge} active";
        return new Clv0001FanControlOperationResult(true, _statusMessage);
    }

    private Clv0001FanControlOperationResult ApplyCustomCurves(
        FanCurveProfile cpuCurve,
        FanCurveProfile gpuCurve)
    {
        EnsureUnlockedAndAvailable();
        _ = Clv0001FanControlPacketBuilder.BuildCustomCurveInput(cpuCurve, gpuCurve);

        var curveResult = WriteAudited(
            "CLV0001 custom fan curve",
            _hasSessionOverride ? ModeBadge : "EC Default",
            $"CPU {FormatCurve(cpuCurve)}; GPU {FormatCurve(gpuCurve)}",
            () => _channel.ApplyCustomCurves(cpuCurve, gpuCurve),
            ControlAction.Applied);
        if (!curveResult.Succeeded)
            return SetFailure(curveResult.Message);

        _hasSessionOverride = true;
        _modeStateKnown = false;
        var modeResult = WriteAudited(
            "CLV0001 fan mode",
            _currentMode.ToString(),
            Clv0001FanMode.Custom.ToString(),
            () => _channel.SetFanMode(Clv0001FanMode.Custom),
            ControlAction.Applied);
        if (!modeResult.Succeeded)
            return SetFailure($"Custom curve was sent, but activating Custom mode failed: {modeResult.Message}");

        _currentMode = Clv0001FanMode.Custom;
        _modeStateKnown = true;
        _lastAppliedCurves = (cpuCurve, gpuCurve);
        ReadBackTelemetry();
        _statusMessage = "Armed · Custom fan curves active";
        return new Clv0001FanControlOperationResult(true, _statusMessage);
    }

    private Clv0001FanControlOperationResult RestoreAutomatic(bool automaticRevert)
    {
        if (!_hasSessionOverride)
            return new Clv0001FanControlOperationResult(true, "No session fan override is active.");

        var completionAction = automaticRevert ? ControlAction.AutoReverted : ControlAction.Reverted;
        _modeStateKnown = false;
        var modeResult = WriteAudited(
            "CLV0001 fan mode",
            ModeBadge,
            Clv0001FanMode.Automatic.ToString(),
            () => _channel.SetFanMode(Clv0001FanMode.Automatic),
            completionAction);
        if (modeResult.Succeeded)
        {
            _currentMode = Clv0001FanMode.Automatic;
            _modeStateKnown = true;
        }

        var incrementResult = WriteIncrement(0, completionAction);
        if (incrementResult.Succeeded)
            _currentIncrementPercent = 0;

        if (!modeResult.Succeeded || !incrementResult.Succeeded)
        {
            var failures = new[] { modeResult, incrementResult }
                .Where(result => !result.Succeeded)
                .Select(result => result.Message);
            return SetFailure($"Automatic restore incomplete: {string.Join("; ", failures)}");
        }

        _hasSessionOverride = false;
        ReadBackTelemetry();
        _statusMessage = "Locked · Automatic mode restored";
        return new Clv0001FanControlOperationResult(true, _statusMessage);
    }

    private void ReadBackTelemetry()
    {
        var readback = _channel.ReadCommand(Clv0001TelemetryPacketParser.ReadOnlyCommandId);
        if (readback.Succeeded &&
            readback.Payload is not null &&
            Clv0001TelemetryPacketParser.TryParseTelemetryPayload(readback.Payload, out var snapshot))
        {
            _lastReadbackSnapshot = snapshot;
        }
    }

    private Clv0001IoctlResult WriteIncrement(int percent, ControlAction completionAction)
    {
        var previous = _currentIncrementPercent;
        _incrementStateKnown = false;
        var result = WriteAudited(
            "CLV0001 fan increment",
            $"{previous}%",
            $"{percent}%",
            () => _channel.SetFanIncrement(percent),
            completionAction);
        _incrementStateKnown = result.Succeeded;
        return result;
    }

    private Clv0001IoctlResult WriteAudited(
        string controlType,
        string previousValue,
        string targetValue,
        Func<Clv0001IoctlResult> write,
        ControlAction completionAction)
    {
        _auditLog.Write(new ControlAuditEntry(
            DateTimeOffset.UtcNow,
            controlType,
            ControlAction.Requested,
            previousValue,
            targetValue,
            "CLV0001 volatile fan command requested."));

        _hasSessionOverride = true;
        var result = write();
        _auditLog.Write(new ControlAuditEntry(
            DateTimeOffset.UtcNow,
            controlType,
            result.Succeeded ? completionAction : ControlAction.Failed,
            previousValue,
            targetValue,
            result.Message));
        return result;
    }

    private void EnsureUnlockedAndAvailable()
    {
        if (!_initialized || !_available)
            throw new InvalidOperationException("CLV0001 fan control is unavailable.");
        if (!_unlocked)
            throw new InvalidOperationException("Unlock fan control for this session before sending fan commands.");
    }

    private Clv0001FanControlOperationResult SetFailure(string message)
    {
        _statusMessage = message;
        return new Clv0001FanControlOperationResult(false, message);
    }

    private Task<Clv0001FanControlOperationResult> RunOperation(
        Func<Clv0001FanControlOperationResult> operation,
        CancellationToken cancellationToken)
    {
        lock (_queueGate)
        {
            var next = _operationTail.ContinueWith(_ =>
            {
                cancellationToken.ThrowIfCancellationRequested();
                Clv0001FanControlOperationResult result;
                lock (_gate)
                    result = operation();
                StateChanged?.Invoke(this, EventArgs.Empty);
                return result;
            }, CancellationToken.None, TaskContinuationOptions.None, TaskScheduler.Default);
            _operationTail = next.ContinueWith(_ => { }, CancellationToken.None, TaskContinuationOptions.None, TaskScheduler.Default);
            return next;
        }
    }

    private static string FormatCurve(FanCurveProfile curve) =>
        $"{curve.T0}°C/{curve.D0}%→{curve.T1}°C/{curve.D1}%→{curve.T2}°C/{curve.D2}%→100°C/100%";
}
