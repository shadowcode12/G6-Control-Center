using System.IO;

namespace G6ControlCenter.Services;

public sealed record DgpuPowerToggleResult(
    bool Succeeded,
    bool VerifiedTargetState,
    DgpuPowerState ObservedPowerState,
    string Message);

public interface IDgpuOffStateStore
{
    bool IsDisabledByApp { get; }
    void SetDisabledByApp(bool disabled);
}

public sealed class FileDgpuOffStateStore : IDgpuOffStateStore
{
    private readonly string _path;
    private readonly bool _useProtectedAcl;

    public FileDgpuOffStateStore(string? path = null)
    {
        _useProtectedAcl = path is null;
        _path = path ?? SafeLocalFileGuard.ProtectedDgpuOffFlagPath;
    }

    public bool IsDisabledByApp
    {
        get
        {
            try
            {
                return File.Exists(_path) && !SafeLocalFileGuard.HasReparsePoint(_path);
            }
            catch
            {
                return false;
            }
        }
    }

    public void SetDisabledByApp(bool disabled)
    {
        try
        {
            if (disabled)
            {
                SafeLocalFileGuard.SafeWriteAllTextAtomic(
                    _path,
                    DateTimeOffset.UtcNow.ToString("O"),
                    applyAdminOnlyWriteAcl: _useProtectedAcl);
            }
            else if (File.Exists(_path) && !SafeLocalFileGuard.HasReparsePoint(_path))
            {
                File.Delete(_path);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Marker persistence is best-effort; never block turning the dGPU ON/OFF.
        }
    }
}

public interface IDgpuPowerControlService
{
    bool IsDisabledByApp { get; }
    void ClearOffStateMarker() { }
    Task<DgpuPowerToggleResult> SetDgpuEnabledAsync(bool enabled, CancellationToken cancellationToken = default);
}

/// <summary>
/// Native forceful dGPU ON/OFF controller using verified CLV0001 cmd=4 / sub-command 0x22
/// combined with cfgmgr32 NVPCF (ACPI\NVDA0820\NPCF) disable/enable and PCIe bus re-enumeration.
/// Decoupled from CPU Power / session unlock locks (requires Administrator privileges only).
/// Never sends SetPowerModeSubCommand (0x37).
/// </summary>
public sealed class Clv0001DgpuPowerControlService : IDgpuPowerControlService
{
    public const string StatusTurningOff = "Turning dGPU OFF…";
    public const string StatusTurningOn = "Turning dGPU ON…";
    public const string StatusOffVerified = "dGPU OFF (0W · iGPU only)";
    public const string StatusOffPending = "dGPU OFF command sent, waiting for hardware gate…";
    public const string StatusOnVerified = "dGPU ON (RTX 4060 ready)";
    public const string StatusOnPending = "dGPU ON command sent, waiting for RTX 4060…";

    private static readonly TimeSpan NvpcfSettleDelay = TimeSpan.FromMilliseconds(300);
    private static readonly TimeSpan PowerOnSettleDelay = TimeSpan.FromMilliseconds(1500);
    private static readonly TimeSpan PollInterval = TimeSpan.FromMilliseconds(500);
    private const int OffPollAttempts = 8;  // ~4s
    private const int OnPollAttempts = 10;  // ~5s

    private readonly IClv0001SystemControlChannel _channel;
    private readonly INvpcfDeviceController _nvpcfController;
    private readonly IDgpuPowerStateMonitor _dgpuPowerMonitor;
    private readonly Action _shutdownNvml;
    private readonly IControlAuditLog _auditLog;
    private readonly Func<bool>? _probeLiveNvml;
    private readonly Func<TimeSpan, CancellationToken, Task> _delayAsync;
    private readonly IDgpuOffStateStore _offStateStore;
    private volatile bool _disabledByAppMemory;

    public Clv0001DgpuPowerControlService(
        IClv0001SystemControlChannel channel,
        INvpcfDeviceController nvpcfController,
        IDgpuPowerStateMonitor dgpuPowerMonitor,
        Action shutdownNvml,
        IControlAuditLog auditLog,
        Func<bool>? probeLiveNvml = null,
        Func<TimeSpan, CancellationToken, Task>? delayAsync = null,
        IDgpuOffStateStore? offStateStore = null)
    {
        _channel = channel ?? throw new ArgumentNullException(nameof(channel));
        _nvpcfController = nvpcfController ?? throw new ArgumentNullException(nameof(nvpcfController));
        _dgpuPowerMonitor = dgpuPowerMonitor ?? throw new ArgumentNullException(nameof(dgpuPowerMonitor));
        _shutdownNvml = shutdownNvml ?? throw new ArgumentNullException(nameof(shutdownNvml));
        _auditLog = auditLog ?? throw new ArgumentNullException(nameof(auditLog));
        _probeLiveNvml = probeLiveNvml;
        _delayAsync = delayAsync ?? Task.Delay;
        _offStateStore = offStateStore ?? new FileDgpuOffStateStore();
        _disabledByAppMemory = _offStateStore.IsDisabledByApp;
    }

    public bool IsDisabledByApp => _disabledByAppMemory || _offStateStore.IsDisabledByApp;

    public void ClearOffStateMarker()
    {
        _disabledByAppMemory = false;
        _offStateStore.SetDisabledByApp(false);
    }

    public Task<DgpuPowerToggleResult> SetDgpuEnabledAsync(bool enabled, CancellationToken cancellationToken = default) =>
        enabled
            ? TurnOnAsync(cancellationToken)
            : TurnOffAsync(cancellationToken);

    private async Task<DgpuPowerToggleResult> TurnOffAsync(CancellationToken cancellationToken)
    {
        // Pre-flight model gate check BEFORE touching NVML or disabling NVPCF.
        if (_channel.WriteBlockReason is { Length: > 0 } blockReason)
        {
            var blockedMsg = $"Failed to toggle dGPU: {blockReason}";
            _auditLog.Write(new ControlAuditEntry(
                DateTimeOffset.UtcNow,
                "dGPU Power (0x22)",
                ControlAction.Failed,
                "ON",
                "OFF",
                blockedMsg));
            return new DgpuPowerToggleResult(false, false, DgpuPowerState.Unknown, blockedMsg);
        }

        // 1. Release our own in-process NVML handle first.
        _shutdownNvml();

        // 2. Disable NVPCF (ACPI\NVDA0820\NPCF) so the driver yields control cleanly.
        var nvpcfDisabled = _nvpcfController.DisableNvpcf();

        Clv0001IoctlResult writeResult;
        try
        {
            // 3. Brief settle delay, then write CLV0001 cmd=4, sub-command 0x22, arg=[0x00].
            await _delayAsync(NvpcfSettleDelay, cancellationToken).ConfigureAwait(false);

            _auditLog.Write(new ControlAuditEntry(
                DateTimeOffset.UtcNow,
                "dGPU Power (0x22)",
                ControlAction.Requested,
                "ON",
                "OFF",
                "NVML shut down, NVPCF disabled; sending CLV0001 0x22 [0x00]."));

            writeResult = _channel.WriteSystemCommand(
                Clv0001SystemControlPacketBuilder.SetDgpuPowerSubCommand,
                [0x00]);
        }
        catch (Exception ex)
        {
            if (nvpcfDisabled)
                _ = _nvpcfController.EnableNvpcf();
            var exMsg = $"Failed to toggle dGPU ({ex.GetType().Name}): {ex.Message}; NVPCF re-enabled.";
            _auditLog.Write(new ControlAuditEntry(
                DateTimeOffset.UtcNow,
                "dGPU Power (0x22)",
                ControlAction.Failed,
                "ON",
                "OFF",
                exMsg));
            if (ex is OperationCanceledException)
                throw;
            return new DgpuPowerToggleResult(false, false, DgpuPowerState.Unknown, exMsg);
        }

        if (!writeResult.Succeeded)
        {
            // Roll back NVPCF immediately so it is never left disabled on a refused/failed write.
            if (nvpcfDisabled)
                _ = _nvpcfController.EnableNvpcf();

            var failMsg = $"Failed to toggle dGPU: {writeResult.Message} (NVPCF restored).";
            _auditLog.Write(new ControlAuditEntry(
                DateTimeOffset.UtcNow,
                "dGPU Power (0x22)",
                ControlAction.Failed,
                "ON",
                "OFF",
                failMsg));
            return new DgpuPowerToggleResult(false, false, DgpuPowerState.Unknown, failMsg);
        }

        _disabledByAppMemory = true;
        _offStateStore.SetDisabledByApp(true);

        // 4. Poll cfgmgr32 up to ~4s for CM_PROB_PHANTOM / HardwareGated confirmation.
        _dgpuPowerMonitor.InvalidateCache();
        var observed = DgpuPowerState.Unknown;
        for (var i = 0; i < OffPollAttempts; i++)
        {
            await _delayAsync(PollInterval, cancellationToken).ConfigureAwait(false);
            observed = _dgpuPowerMonitor.QueryPowerState();
            if (observed == DgpuPowerState.HardwareGated)
                break;
        }

        if (observed == DgpuPowerState.HardwareGated)
        {
            _auditLog.Write(new ControlAuditEntry(
                DateTimeOffset.UtcNow,
                "dGPU Power (0x22)",
                ControlAction.Confirmed,
                "ON",
                "OFF",
                StatusOffVerified));
            return new DgpuPowerToggleResult(true, true, observed, StatusOffVerified);
        }

        _auditLog.Write(new ControlAuditEntry(
            DateTimeOffset.UtcNow,
            "dGPU Power (0x22)",
            ControlAction.Applied,
            "ON",
            "OFF",
            $"{StatusOffPending} (state: {observed})"));
        return new DgpuPowerToggleResult(true, false, observed, StatusOffPending);
    }

    private async Task<DgpuPowerToggleResult> TurnOnAsync(CancellationToken cancellationToken)
    {
        // Allow recovery ON even after a BIOS change ONLY when this app recorded turning dGPU OFF.
        var useRecovery = IsDisabledByApp && _channel.WriteBlockReason is { Length: > 0 };

        // 1. Send CLV0001 cmd=4, sub-command 0x22, arg=[0x01].
        _auditLog.Write(new ControlAuditEntry(
            DateTimeOffset.UtcNow,
            "dGPU Power (0x22)",
            ControlAction.Requested,
            "OFF",
            "ON",
            useRecovery
                ? "Recovery path: BIOS/model lock active, but app turned dGPU OFF; sending CLV0001 0x22 [0x01]."
                : "Sending CLV0001 0x22 [0x01]."));

        var writeResult = useRecovery
            ? _channel.WriteRecoveryDgpuOn()
            : _channel.WriteSystemCommand(
                Clv0001SystemControlPacketBuilder.SetDgpuPowerSubCommand,
                [0x01]);

        if (!writeResult.Succeeded)
        {
            var failMsg = $"Failed to toggle dGPU: {writeResult.Message}";
            _auditLog.Write(new ControlAuditEntry(
                DateTimeOffset.UtcNow,
                "dGPU Power (0x22)",
                ControlAction.Failed,
                "OFF",
                "ON",
                failMsg));
            return new DgpuPowerToggleResult(false, false, DgpuPowerState.Unknown, failMsg);
        }

        // 2. Wait ~1.5s for rail power-up, then trigger PCIe bus re-enumeration.
        await _delayAsync(PowerOnSettleDelay, cancellationToken).ConfigureAwait(false);
        _ = _nvpcfController.ReenumeratePcieBus();

        // 3. Re-enable NVPCF (ACPI\NVDA0820\NPCF) and clear any stale phantom devInst cache.
        _ = _nvpcfController.EnableNvpcf();
        _dgpuPowerMonitor.InvalidateCache();

        // 4. Poll cfgmgr32 (and live NVML probe if provided) up to ~5s until dGPU is online.
        var observed = DgpuPowerState.HardwareGated;
        for (var i = 0; i < OnPollAttempts; i++)
        {
            await _delayAsync(PollInterval, cancellationToken).ConfigureAwait(false);
            observed = _dgpuPowerMonitor.QueryPowerState();
            if (observed is DgpuPowerState.AwakeD0 or DgpuPowerState.AsleepD3)
                break;

            if (_probeLiveNvml?.Invoke() == true)
            {
                observed = DgpuPowerState.AwakeD0;
                break;
            }
        }

        if (observed is DgpuPowerState.AwakeD0 or DgpuPowerState.AsleepD3)
        {
            _disabledByAppMemory = false;
            _offStateStore.SetDisabledByApp(false);
            _auditLog.Write(new ControlAuditEntry(
                DateTimeOffset.UtcNow,
                "dGPU Power (0x22)",
                ControlAction.Confirmed,
                "OFF",
                "ON",
                StatusOnVerified));
            return new DgpuPowerToggleResult(true, true, observed, StatusOnVerified);
        }

        _auditLog.Write(new ControlAuditEntry(
            DateTimeOffset.UtcNow,
            "dGPU Power (0x22)",
            ControlAction.Applied,
            "OFF",
            "ON",
            $"{StatusOnPending} (state: {observed})"));
        return new DgpuPowerToggleResult(true, false, observed, StatusOnPending);
    }
}
