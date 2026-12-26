using G6ControlCenter.Models;

namespace G6ControlCenter.Services;

public interface ICpuPowerTuningService
{
    event EventHandler? StateChanged;
    CpuPowerLimitsState CurrentState { get; }
    string StatusMessage { get; }
    Task<SystemControlOperationResult> ApplyLimitsAsync(int pl1Watts, int pl2Watts, int pl4Watts, CancellationToken cancellationToken = default);
    Task<SystemControlOperationResult> ResetToEcDefaultAsync(CancellationToken cancellationToken = default);
    Task<SystemControlOperationResult> AutoRevertOnShutdownAsync(CancellationToken cancellationToken = default);
}

public sealed class Clv0001CpuPowerTuningService : ICpuPowerTuningService
{
    private readonly IClv0001SystemControlChannel _channel;
    private readonly IControlAuditLog _auditLog;
    private readonly Func<bool> _isUnlocked;
    private readonly object _gate = new();
    private readonly object _queueGate = new();
    private Task _operationTail = Task.CompletedTask;
    private CpuPowerLimitsState _currentState = CpuPowerLimitsState.EcDefault;
    private string _statusMessage = "Active: EC Default (Firmware Managed · 45W / 65W / 95W baseline)";

    public Clv0001CpuPowerTuningService(
        IClv0001SystemControlChannel channel,
        IControlAuditLog auditLog,
        Func<bool> isUnlocked)
    {
        _channel = channel ?? throw new ArgumentNullException(nameof(channel));
        _auditLog = auditLog ?? throw new ArgumentNullException(nameof(auditLog));
        _isUnlocked = isUnlocked ?? throw new ArgumentNullException(nameof(isUnlocked));
    }

    public event EventHandler? StateChanged;
    public CpuPowerLimitsState CurrentState { get { lock (_gate) return _currentState; } }
    public string StatusMessage { get { lock (_gate) return _statusMessage; } }

    public Task<SystemControlOperationResult> ApplyLimitsAsync(int pl1Watts, int pl2Watts, int pl4Watts, CancellationToken cancellationToken = default) =>
        RunSerialized(() => ApplyLimitsCore(pl1Watts, pl2Watts, pl4Watts), cancellationToken);

    public Task<SystemControlOperationResult> ResetToEcDefaultAsync(CancellationToken cancellationToken = default) =>
        RunSerialized(() => ResetCore(requireUnlock: true, reason: "User reset CPU power limits to EC default."), cancellationToken);

    public Task<SystemControlOperationResult> AutoRevertOnShutdownAsync(CancellationToken cancellationToken = default) =>
        RunSerialized(() =>
        {
            if (!_currentState.HasSessionOverride)
                return new SystemControlOperationResult(true, "No CPU power override active.");
            return ResetCore(requireUnlock: false, reason: "Auto-revert CPU power limits to EC default on exit.");
        }, cancellationToken);

    private SystemControlOperationResult ApplyLimitsCore(int pl1Watts, int pl2Watts, int pl4Watts)
    {
        EnsureUnlocked();
        var args = Clv0001CpuPowerPacketBuilder.BuildArguments(pl1Watts, pl2Watts, pl4Watts);
        var previous = _currentState.Summary;
        var target = $"PL1 {pl1Watts}W / PL2 {pl2Watts}W / PL4 {pl4Watts}W";

        var result = WriteAudited(
            "CLV0001 CPU power limits (0x44)",
            previous,
            target,
            "CLV0001 cmd=4 CPU power limit write requested.",
            () => _channel.WriteSystemCommand(Clv0001SystemControlPacketBuilder.SetCpuPowerLimitsSubCommand, args));

        if (!result.Succeeded)
        {
            _statusMessage = $"Failed to apply CPU power limits: {result.Message}";
            return new SystemControlOperationResult(false, _statusMessage);
        }

        _currentState = new CpuPowerLimitsState(pl1Watts, pl2Watts, pl4Watts, IsEcDefault: false, HasSessionOverride: true);
        _statusMessage = $"Applied {target}.";
        return new SystemControlOperationResult(true, _statusMessage);
    }

    private SystemControlOperationResult ResetCore(bool requireUnlock, string reason)
    {
        if (requireUnlock)
            EnsureUnlocked();

        var args = Clv0001CpuPowerPacketBuilder.BuildResetArguments();
        var previous = _currentState.Summary;
        const string target = "EC Default (0/0/0)";

        var result = WriteAudited(
            "CLV0001 CPU power limits reset (0x44)",
            previous,
            target,
            reason,
            () => _channel.WriteSystemCommand(Clv0001SystemControlPacketBuilder.SetCpuPowerLimitsSubCommand, args));

        if (!result.Succeeded)
        {
            _statusMessage = $"Failed to reset CPU power limits: {result.Message}";
            return new SystemControlOperationResult(false, _statusMessage);
        }

        _currentState = CpuPowerLimitsState.EcDefault;
        _statusMessage = "Active: EC Default (Firmware Managed · 45W / 65W / 95W baseline)";
        return new SystemControlOperationResult(true, _statusMessage);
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
