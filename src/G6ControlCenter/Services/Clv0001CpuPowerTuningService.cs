using G6ControlCenter.Models;

namespace G6ControlCenter.Services;

public interface ICpuPowerTuningService
{
    event EventHandler? StateChanged;
    CpuPowerLimitsState CurrentState { get; }
    bool HasPendingOrActiveOverride => CurrentState.HasSessionOverride;
    string StatusMessage { get; }
    Task<SystemControlOperationResult> ApplyLimitsAsync(int pl1Watts, int pl2Watts, int pl4Watts, CancellationToken cancellationToken = default);
    Task<SystemControlOperationResult> ResetToEcDefaultAsync(CancellationToken cancellationToken = default);
    Task<SystemControlOperationResult> AutoRevertOnShutdownAsync(CancellationToken cancellationToken = default);
}

public sealed class Clv0001CpuPowerTuningService : ICpuPowerTuningService
{
    public const int DefaultShutdownWaitTimeoutMs = 1500;
    public const int MaxQueuedOperations = 32;

    private readonly IClv0001SystemControlChannel _channel;
    private readonly IControlAuditLog _auditLog;
    private readonly Func<bool> _isUnlocked;
    private readonly int _shutdownWaitTimeoutMs;
    private readonly object _gate = new();
    private readonly object _queueGate = new();
    private readonly SemaphoreSlim _writeSemaphore = new(1, 1);
    private Task _operationTail = Task.CompletedTask;
    private int _queuedOperations;
    private int _inFlightWriteCount;
    private int _isExiting;
    private CpuPowerLimitsState _currentState = CpuPowerLimitsState.EcDefault;
    private string _statusMessage = "Active: EC Default (Firmware Managed · 45W / 65W / 95W baseline)";

    public Clv0001CpuPowerTuningService(
        IClv0001SystemControlChannel channel,
        IControlAuditLog auditLog,
        Func<bool> isUnlocked,
        int shutdownWaitTimeoutMs = DefaultShutdownWaitTimeoutMs)
    {
        _channel = channel ?? throw new ArgumentNullException(nameof(channel));
        _auditLog = auditLog ?? throw new ArgumentNullException(nameof(auditLog));
        _isUnlocked = isUnlocked ?? throw new ArgumentNullException(nameof(isUnlocked));
        _shutdownWaitTimeoutMs = Math.Clamp(shutdownWaitTimeoutMs, 50, DefaultShutdownWaitTimeoutMs);
    }

    public event EventHandler? StateChanged;
    public CpuPowerLimitsState CurrentState { get { lock (_gate) return _currentState; } }
    public bool HasPendingOrActiveOverride => Volatile.Read(ref _inFlightWriteCount) > 0 || CurrentState.HasSessionOverride;
    public string StatusMessage { get { lock (_gate) return _statusMessage; } }

    public Task<SystemControlOperationResult> ApplyLimitsAsync(int pl1Watts, int pl2Watts, int pl4Watts, CancellationToken cancellationToken = default) =>
        RunSerializedWrite(() => ApplyLimitsCore(pl1Watts, pl2Watts, pl4Watts), cancellationToken);

    public Task<SystemControlOperationResult> ResetToEcDefaultAsync(CancellationToken cancellationToken = default) =>
        RunSerializedWrite(() => ResetCore(requireUnlock: true, reason: "User reset CPU power limits to EC default."), cancellationToken);

    public async Task<SystemControlOperationResult> AutoRevertOnShutdownAsync(CancellationToken cancellationToken = default)
    {
        // Block any new queued writes before inspecting pending/active state.
        Interlocked.Exchange(ref _isExiting, 1);

        Task pendingTail;
        bool hadPendingOrActive;
        lock (_queueGate)
        {
            hadPendingOrActive = HasPendingOrActiveOverride;
            pendingTail = _operationTail;
        }

        try
        {
            await pendingTail
                .WaitAsync(TimeSpan.FromMilliseconds(_shutdownWaitTimeoutMs), cancellationToken)
                .ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            var timeoutMsg = $"Timed out after {_shutdownWaitTimeoutMs} ms waiting for in-flight CPU power write during shutdown.";
            lock (_gate)
                _statusMessage = timeoutMsg;
            StateChanged?.Invoke(this, EventArgs.Empty);
            return new SystemControlOperationResult(false, timeoutMsg);
        }

        if (!hadPendingOrActive && !CurrentState.HasSessionOverride)
            return new SystemControlOperationResult(true, "No CPU power override active.");

        var acquired = await _writeSemaphore
            .WaitAsync(TimeSpan.FromMilliseconds(_shutdownWaitTimeoutMs), cancellationToken)
            .ConfigureAwait(false);
        if (!acquired)
        {
            var busyMsg = "CPU power channel remained busy during shutdown revert.";
            lock (_gate)
                _statusMessage = busyMsg;
            StateChanged?.Invoke(this, EventArgs.Empty);
            return new SystemControlOperationResult(false, busyMsg);
        }

        SystemControlOperationResult result;
        try
        {
            result = ResetCore(requireUnlock: false, reason: "Auto-revert CPU power limits to EC default on exit.");
        }
        finally
        {
            _writeSemaphore.Release();
        }

        StateChanged?.Invoke(this, EventArgs.Empty);
        return result;
    }

    private SystemControlOperationResult ApplyLimitsCore(int pl1Watts, int pl2Watts, int pl4Watts)
    {
        EnsureUnlocked();
        var args = Clv0001CpuPowerPacketBuilder.BuildArguments(pl1Watts, pl2Watts, pl4Watts);
        string previous;
        lock (_gate)
            previous = _currentState.Summary;
        var target = $"PL1 {pl1Watts}W / PL2 {pl2Watts}W / PL4 {pl4Watts}W";

        // Never hold _gate across CLV0001 IOCTL calls so UI reads of CurrentState stay instant.
        var result = WriteAudited(
            "CLV0001 CPU power limits (0x44)",
            previous,
            target,
            "CLV0001 cmd=4 CPU power limit write requested.",
            () => _channel.WriteSystemCommand(Clv0001SystemControlPacketBuilder.SetCpuPowerLimitsSubCommand, args));

        lock (_gate)
        {
            if (!result.Succeeded)
            {
                _statusMessage = $"Failed to apply CPU power limits: {result.Message}";
                return new SystemControlOperationResult(false, _statusMessage);
            }

            _currentState = new CpuPowerLimitsState(pl1Watts, pl2Watts, pl4Watts, IsEcDefault: false, HasSessionOverride: true);
            _statusMessage = $"Applied {target}.";
            return new SystemControlOperationResult(true, _statusMessage);
        }
    }

    private SystemControlOperationResult ResetCore(bool requireUnlock, string reason)
    {
        if (requireUnlock)
            EnsureUnlocked();

        var args = Clv0001CpuPowerPacketBuilder.BuildResetArguments();
        string previous;
        lock (_gate)
            previous = _currentState.Summary;
        const string target = "EC Default (0/0/0)";

        // Never hold _gate across CLV0001 IOCTL calls so UI reads of CurrentState stay instant.
        var result = WriteAudited(
            "CLV0001 CPU power limits reset (0x44)",
            previous,
            target,
            reason,
            () => _channel.WriteSystemCommand(Clv0001SystemControlPacketBuilder.SetCpuPowerLimitsSubCommand, args));

        lock (_gate)
        {
            if (!result.Succeeded)
            {
                _statusMessage = $"Failed to reset CPU power limits: {result.Message}";
                return new SystemControlOperationResult(false, _statusMessage);
            }

            _currentState = CpuPowerLimitsState.EcDefault;
            _statusMessage = "Active: EC Default (Firmware Managed · 45W / 65W / 95W baseline)";
            return new SystemControlOperationResult(true, _statusMessage);
        }
    }

    private Clv0001IoctlResult WriteAudited(
        string controlType,
        string previousValue,
        string targetValue,
        string detail,
        Func<Clv0001IoctlResult> write)
    {
        _auditLog.Write(new ControlAuditEntry(
            DateTimeOffset.UtcNow,
            controlType,
            ControlAction.Requested,
            previousValue,
            targetValue,
            detail));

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
            throw new InvalidOperationException("Unlock hardware control for this session before changing CPU power limits.");
    }

    private Task<SystemControlOperationResult> RunSerializedWrite(
        Func<SystemControlOperationResult> operation,
        CancellationToken cancellationToken)
    {
        lock (_queueGate)
        {
            if (Volatile.Read(ref _isExiting) != 0)
                return Task.FromResult(new SystemControlOperationResult(false, "Shutdown in progress; CPU power write skipped."));

            if (_queuedOperations >= MaxQueuedOperations)
                return Task.FromResult(new SystemControlOperationResult(false, "CPU power queue busy; try again shortly."));

            _queuedOperations++;
            Interlocked.Increment(ref _inFlightWriteCount);
            var next = _operationTail.ContinueWith(_ =>
            {
                try
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (Volatile.Read(ref _isExiting) != 0)
                        return new SystemControlOperationResult(false, "Shutdown in progress; CPU power write skipped.");

                    _writeSemaphore.Wait();
                    SystemControlOperationResult result;
                    try
                    {
                        result = operation();
                    }
                    finally
                    {
                        _writeSemaphore.Release();
                    }

                    StateChanged?.Invoke(this, EventArgs.Empty);
                    return result;
                }
                finally
                {
                    Interlocked.Decrement(ref _inFlightWriteCount);
                    lock (_queueGate)
                        _queuedOperations--;
                }
            }, CancellationToken.None, TaskContinuationOptions.None, TaskScheduler.Default);
            _operationTail = next.ContinueWith(_ => { }, CancellationToken.None, TaskContinuationOptions.None, TaskScheduler.Default);
            return next;
        }
    }
}
