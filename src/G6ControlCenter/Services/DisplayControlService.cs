using System.ComponentModel;
using System.IO;

namespace G6ControlCenter.Services;

public sealed record DisplayMode(uint Width, uint Height, uint BitsPerPel, uint RefreshRate);

public interface IDisplayControlBackend
{
    DisplayMode GetCurrentMode();
    IReadOnlyList<DisplayMode> EnumerateModes();
    int TestRefreshRate(uint refreshRate);
    int ApplyRefreshRate(uint refreshRate);
}

public sealed record DisplayControlResult(bool Succeeded, string Detail);

public sealed class DisplayControlService : IDisposable
{
    public const int ConfirmationCountdownSeconds = 15;
    private const int DispChangeSuccessful = 0;
    private readonly IDisplayControlBackend _backend;
    private readonly IControlAuditLog _auditLog;
    private readonly Func<TimeSpan, CancellationToken, Task> _delayAsync;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private CancellationTokenSource? _countdownCancellation;
    private DisplayMode? _pendingPreviousMode;
    private uint? _pendingTargetRate;
    private uint? _previousConfirmedRate;
    private bool _canKeepPendingChange;
    private bool _disposed;
    private string _status = "Choose a supported primary-display refresh rate.";
    private int? _secondsRemaining;

    public DisplayControlService(
        IDisplayControlBackend backend,
        IControlAuditLog auditLog,
        Func<TimeSpan, CancellationToken, Task>? delayAsync = null)
    {
        _backend = backend;
        _auditLog = auditLog;
        _delayAsync = delayAsync ?? Task.Delay;
    }

    public event EventHandler? StateChanged;
    public event EventHandler? AuditEntryWritten;
    public string Status { get => _status; private set { _status = value; StateChanged?.Invoke(this, EventArgs.Empty); } }
    public int? SecondsRemaining { get => _secondsRemaining; private set { _secondsRemaining = value; StateChanged?.Invoke(this, EventArgs.Empty); } }
    public bool IsAwaitingConfirmation => _pendingPreviousMode is not null;
    public bool CanKeepPendingChange => IsAwaitingConfirmation && _canKeepPendingChange;
    public bool CanRevertToPrevious => _previousConfirmedRate.HasValue && !IsAwaitingConfirmation;
    public uint? PendingTargetRate => _pendingTargetRate;
    public void ReportStatus(string status) => Status = status;

    public uint GetCurrentRefreshRate() => _backend.GetCurrentMode().RefreshRate;

    public IReadOnlyList<uint> GetSupportedRefreshRates()
    {
        var current = _backend.GetCurrentMode();
        return _backend.EnumerateModes()
            .Where(mode => mode.Width == current.Width &&
                           mode.Height == current.Height &&
                           mode.BitsPerPel == current.BitsPerPel &&
                           mode.RefreshRate > 0)
            .Select(mode => mode.RefreshRate)
            .Distinct()
            .Order()
            .ToArray();
    }

    public async Task<DisplayControlResult> ApplyAsync(uint targetRate)
    {
        await _gate.WaitAsync();
        try
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (IsAwaitingConfirmation)
                return Fail("A display change is awaiting confirmation or reversion.");

            var current = _backend.GetCurrentMode();
            var previous = $"{current.RefreshRate} Hz";
            var target = $"{targetRate} Hz";
            WriteAudit(Entry(ControlAction.Requested, previous, target, "User requested display refresh-rate change."));

            var supported = _backend.EnumerateModes().Any(mode =>
                mode.Width == current.Width &&
                mode.Height == current.Height &&
                mode.BitsPerPel == current.BitsPerPel &&
                mode.RefreshRate == targetRate);
            if (!supported)
                return FailAndAudit(previous, target, "Target refresh rate is not supported for the current display mode.");

            var testResult = _backend.TestRefreshRate(targetRate);
            if (testResult != DispChangeSuccessful)
                return FailAndAudit(previous, target, $"CDS_TEST rejected the requested mode (DISP_CHANGE {testResult}).");

            var applyResult = _backend.ApplyRefreshRate(targetRate);
            if (applyResult != DispChangeSuccessful)
                return FailAndAudit(previous, target, $"Display mode application failed (DISP_CHANGE {applyResult}).");

            _pendingPreviousMode = current;
            _pendingTargetRate = targetRate;
            SecondsRemaining = ConfirmationCountdownSeconds;
            try
            {
                WriteAudit(Entry(ControlAction.Applied, previous, target, "Applied; awaiting user confirmation."));
            }
            catch (IOException ex)
            {
                return RollBackAfterAuditFailure(current, ex.Message);
            }
            catch (UnauthorizedAccessException ex)
            {
                return RollBackAfterAuditFailure(current, ex.Message);
            }

            _canKeepPendingChange = true;
            Status = $"Keep {target}? Reverting in {ConfirmationCountdownSeconds}s...";
            StartCountdown();
            return new DisplayControlResult(true, Status);
        }
        catch (Win32Exception ex)
        {
            return FailAndAudit("Unknown", $"{targetRate} Hz", $"Display API access failed: {ex.Message}");
        }
        catch (DllNotFoundException ex)
        {
            return FailAndAudit("Unknown", $"{targetRate} Hz", ex.Message);
        }
        catch (EntryPointNotFoundException ex)
        {
            return FailAndAudit("Unknown", $"{targetRate} Hz", ex.Message);
        }
        catch (InvalidOperationException ex)
        {
            return FailAndAudit("Unknown", $"{targetRate} Hz", ex.Message);
        }
        catch (UnauthorizedAccessException ex)
        {
            return FailAndAudit("Unknown", $"{targetRate} Hz", ex.Message);
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<DisplayControlResult> KeepAsync()
    {
        await _gate.WaitAsync();
        try
        {
            if (_pendingPreviousMode is null || _pendingTargetRate is null)
                return Fail("There is no pending display change to keep.");
            if (!_canKeepPendingChange)
                return Fail("The display change cannot be kept because its audit entry was not written; it will be reverted.");

            var previousMode = _pendingPreviousMode;
            var targetRate = _pendingTargetRate.Value;
            WriteAudit(Entry(ControlAction.Confirmed, $"{previousMode.RefreshRate} Hz", $"{targetRate} Hz", "User kept the display mode."));
            _previousConfirmedRate = previousMode.RefreshRate;
            ClearPending();
            Status = $"Kept {targetRate} Hz. Previous rate {previousMode.RefreshRate} Hz can be restored.";
            return new DisplayControlResult(true, Status);
        }
        catch (IOException ex)
        {
            return Fail($"Could not write control audit entry; display change remains pending: {ex.Message}");
        }
        catch (UnauthorizedAccessException ex)
        {
            return Fail($"Could not write control audit entry; display change remains pending: {ex.Message}");
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<DisplayControlResult> RevertPendingAsync(bool automatic = false)
    {
        await _gate.WaitAsync();
        try
        {
            if (_pendingPreviousMode is null || _pendingTargetRate is null)
                return Fail("There is no pending display change to revert.");

            return RevertPendingCore(automatic);
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<DisplayControlResult> RevertToPreviousAsync()
    {
        await _gate.WaitAsync();
        try
        {
            if (_previousConfirmedRate is not uint previousRate)
                return Fail("There is no previously confirmed display rate to restore.");

            var current = _backend.GetCurrentMode();
            var previous = $"{current.RefreshRate} Hz";
            var target = $"{previousRate} Hz";
            WriteAudit(Entry(ControlAction.Requested, previous, target, "User requested restoration of the previous confirmed display rate."));
            var testResult = _backend.TestRefreshRate(previousRate);
            if (testResult != DispChangeSuccessful)
                return FailAndAudit(previous, target, $"CDS_TEST rejected the previous mode (DISP_CHANGE {testResult}).");

            var applyResult = _backend.ApplyRefreshRate(previousRate);
            if (applyResult != DispChangeSuccessful)
                return FailAndAudit(previous, target, $"Display mode restoration failed (DISP_CHANGE {applyResult}).");

            _previousConfirmedRate = current.RefreshRate;
            WriteAudit(Entry(ControlAction.Reverted, previous, target, "Restored the previous confirmed display rate."));
            Status = $"Restored {target}.";
            StateChanged?.Invoke(this, EventArgs.Empty);
            return new DisplayControlResult(true, Status);
        }
        catch (Win32Exception ex)
        {
            return Fail($"Display API access failed: {ex.Message}");
        }
        catch (IOException ex)
        {
            return Fail($"Display change or audit log failed: {ex.Message}");
        }
        catch (UnauthorizedAccessException ex)
        {
            return Fail($"Display change or audit log access denied: {ex.Message}");
        }
        catch (DllNotFoundException ex)
        {
            return Fail($"Display settings API unavailable: {ex.Message}");
        }
        catch (EntryPointNotFoundException ex)
        {
            return Fail($"Display settings API unavailable: {ex.Message}");
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task RunCountdownAsync(CancellationToken cancellationToken)
    {
        try
        {
            for (var seconds = ConfirmationCountdownSeconds - 1; seconds >= 0; seconds--)
            {
                await _delayAsync(TimeSpan.FromSeconds(1), cancellationToken);
                if (cancellationToken.IsCancellationRequested)
                    return;

                await _gate.WaitAsync(cancellationToken);
                try
                {
                    if (!IsAwaitingConfirmation)
                        return;
                    SecondsRemaining = seconds;
                    if (seconds == 0)
                        RevertPendingCore(automatic: true);
                    else
                        Status = $"Keep {_pendingTargetRate} Hz? Reverting in {seconds}s...";
                }
                finally
                {
                    _gate.Release();
                }
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
        catch (Win32Exception ex)
        {
            Status = $"Automatic display revert failed: {ex.Message}. Use Revert Now to retry.";
        }
        catch (IOException ex)
        {
            Status = $"Automatic display revert audit failed: {ex.Message}.";
        }
        catch (UnauthorizedAccessException ex)
        {
            Status = $"Automatic display revert access denied: {ex.Message}.";
        }
        catch (DllNotFoundException ex)
        {
            Status = $"Automatic display revert API unavailable: {ex.Message}.";
        }
        catch (EntryPointNotFoundException ex)
        {
            Status = $"Automatic display revert API unavailable: {ex.Message}.";
        }
        catch (InvalidOperationException ex)
        {
            Status = $"Automatic display revert failed: {ex.Message}. Use Revert Now to retry.";
        }
    }

    private DisplayControlResult RevertPendingCore(bool automatic)
    {
        var previousMode = _pendingPreviousMode!;
        var targetRate = _pendingTargetRate!.Value;
        var currentRate = _backend.GetCurrentMode().RefreshRate;
        var testResult = _backend.TestRefreshRate(previousMode.RefreshRate);
        if (testResult != DispChangeSuccessful)
            return FailAndAudit($"{currentRate} Hz", $"{previousMode.RefreshRate} Hz",
                $"CDS_TEST rejected the revert mode (DISP_CHANGE {testResult}).");

        var applyResult = _backend.ApplyRefreshRate(previousMode.RefreshRate);
        if (applyResult != DispChangeSuccessful)
            return FailAndAudit($"{currentRate} Hz", $"{previousMode.RefreshRate} Hz",
                $"Display revert failed (DISP_CHANGE {applyResult}).");

        ClearPending();
        var action = automatic ? ControlAction.AutoReverted : ControlAction.Reverted;
        WriteAudit(Entry(action, $"{targetRate} Hz", $"{previousMode.RefreshRate} Hz",
            automatic ? "Confirmation countdown expired; previous refresh rate restored." : "User reverted the unconfirmed display change."));
        Status = automatic
            ? $"Confirmation expired. Restored {previousMode.RefreshRate} Hz."
            : $"Restored {previousMode.RefreshRate} Hz.";
        return new DisplayControlResult(true, Status);
    }

    private DisplayControlResult RollBackAfterAuditFailure(DisplayMode previousMode, string auditError)
    {
        int testResult;
        int rollbackResult;
        try
        {
            testResult = _backend.TestRefreshRate(previousMode.RefreshRate);
            rollbackResult = testResult == DispChangeSuccessful
                ? _backend.ApplyRefreshRate(previousMode.RefreshRate)
                : testResult;
        }
        catch (Exception ex) when (ex is Win32Exception or UnauthorizedAccessException or DllNotFoundException or EntryPointNotFoundException or InvalidOperationException)
        {
            return KeepPendingForAutomaticRevert(previousMode.RefreshRate, ex.Message, auditError);
        }

        if (testResult == DispChangeSuccessful && rollbackResult == DispChangeSuccessful)
        {
            ClearPending();
            return Fail($"Audit logging failed; display change was rolled back. {auditError}");
        }

        var detail = testResult != DispChangeSuccessful
            ? $"CDS_TEST rejected the rollback mode (DISP_CHANGE {testResult})."
            : $"Display rollback failed (DISP_CHANGE {rollbackResult}).";
        return KeepPendingForAutomaticRevert(previousMode.RefreshRate, detail, auditError);
    }

    private DisplayControlResult KeepPendingForAutomaticRevert(uint previousRate, string rollbackError, string auditError)
    {
        _pendingPreviousMode ??= _backend.GetCurrentMode() with { RefreshRate = previousRate };
        _canKeepPendingChange = false;
        SecondsRemaining = ConfirmationCountdownSeconds;
        var detail = $"Audit logging failed and rollback did not complete: {rollbackError} Automatic reversion will retry in 15 seconds. {auditError}";
        Status = detail;
        StartCountdown();
        return new DisplayControlResult(false, detail);
    }

    private DisplayControlResult FailAndAudit(string previous, string target, string detail)
    {
        WriteAudit(Entry(ControlAction.Failed, previous, target, detail));
        return Fail(detail);
    }

    private void WriteAudit(ControlAuditEntry entry)
    {
        _auditLog.Write(entry);
        AuditEntryWritten?.Invoke(this, EventArgs.Empty);
    }

    private ControlAuditEntry Entry(ControlAction action, string previous, string target, string detail) =>
        new(DateTimeOffset.UtcNow, "Display Refresh Rate", action, previous, target, detail);

    private DisplayControlResult Fail(string detail)
    {
        Status = detail;
        return new DisplayControlResult(false, detail);
    }

    private void ClearPending()
    {
        _countdownCancellation?.Cancel();
        _countdownCancellation?.Dispose();
        _countdownCancellation = null;
        _pendingPreviousMode = null;
        _pendingTargetRate = null;
        _canKeepPendingChange = false;
        SecondsRemaining = null;
    }

    private void StartCountdown()
    {
        _countdownCancellation = new CancellationTokenSource();
        _ = RunCountdownAsync(_countdownCancellation.Token);
    }

    public void Dispose()
    {
        if (_disposed)
            return;
        if (IsAwaitingConfirmation)
            RevertPendingAsync(automatic: true).GetAwaiter().GetResult();
        _disposed = true;
        _countdownCancellation?.Cancel();
        _countdownCancellation?.Dispose();
        _gate.Dispose();
    }
}
