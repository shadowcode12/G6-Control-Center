using System.Threading.Channels;
using G6ControlCenter.Models;

namespace G6ControlCenter.Services;

/// <summary>
/// Single-writer bounded apply queue (Capacity = 1, DropOldest).
/// Rapid Smart Auto transitions coalesce so stale requests never overwrite the newest tier.
/// Coordinates with manual and exit-revert writes using one shared SemaphoreSlim, and
/// re-verifies pause flags immediately before invoking the apply handler.
/// </summary>
public sealed class SmartAutoApplyQueue : IDisposable
{
    private readonly object _pendingGate = new();
    private SmartAutoApplyRequest? _pendingMerged;
    private readonly Channel<byte> _signal;
    private readonly Func<SmartAutoApplyRequest, CancellationToken, Task> _applyHandler;
    private readonly Func<bool> _isManuallyPaused;
    private readonly SemaphoreSlim _sharedWriteGate;
    private readonly bool _ownsWriteGate;
    private readonly CancellationTokenSource _cts = new();
    private readonly Task _consumerTask;
    private int _enqueuedCount;
    private int _appliedCount;
    private int _skippedPausedCount;
    private int _stopped;
    private bool _disposed;

    public SmartAutoApplyQueue(
        Func<SmartAutoApplyRequest, CancellationToken, Task> applyHandler,
        Func<bool> isManuallyPaused,
        SemaphoreSlim? sharedWriteGate = null)
    {
        _applyHandler = applyHandler ?? throw new ArgumentNullException(nameof(applyHandler));
        _isManuallyPaused = isManuallyPaused ?? throw new ArgumentNullException(nameof(isManuallyPaused));
        _sharedWriteGate = sharedWriteGate ?? new SemaphoreSlim(1, 1);
        _ownsWriteGate = sharedWriteGate is null;
        _signal = Channel.CreateBounded<byte>(new BoundedChannelOptions(1)
        {
            FullMode = BoundedChannelFullMode.DropOldest,
            SingleReader = true,
            SingleWriter = false
        });
        _consumerTask = Task.Run(() => ConsumeLoopAsync(_cts.Token));
    }

    public int EnqueuedCount => Volatile.Read(ref _enqueuedCount);
    public int AppliedCount => Volatile.Read(ref _appliedCount);
    public int SkippedPausedCount => Volatile.Read(ref _skippedPausedCount);

    /// <summary>
    /// Enqueues the latest decision while OR-merging unapplied delta flags (tier, fan floor, refresh rate)
    /// so a newer non-tier transition never drops a pending tier change.
    /// </summary>
    public bool Enqueue(SmartAutoApplyRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (_disposed || Volatile.Read(ref _stopped) != 0)
            return false;

        lock (_pendingGate)
        {
            if (_pendingMerged is { } existing)
            {
                var mergedTier = existing.Decision.IsTierTransition || request.Decision.IsTierTransition;
                var mergedFan = existing.Decision.IsFanFloorTransition || request.Decision.IsFanFloorTransition;
                var mergedHz = existing.Decision.ShouldSwitchRefreshRate || request.Decision.ShouldSwitchRefreshRate;
                var mergedTargetHz = mergedHz
                    ? (request.Decision.ShouldSwitchRefreshRate
                        ? request.Decision.TargetRefreshRateHz
                        : existing.Decision.TargetRefreshRateHz)
                    : null;

                var mergedDecision = request.Decision with
                {
                    IsTierTransition = mergedTier,
                    IsFanFloorTransition = mergedFan,
                    ShouldSwitchRefreshRate = mergedHz,
                    TargetRefreshRateHz = mergedTargetHz
                };
                _pendingMerged = new SmartAutoApplyRequest(mergedDecision, request.Snapshot, request.CreatedAtUtc);
            }
            else
            {
                _pendingMerged = request;
            }
        }

        Interlocked.Increment(ref _enqueuedCount);
        return _signal.Writer.TryWrite(1);
    }

    /// <summary>Stops accepting new items, cancels pending wait, and awaits the consumer within the bounded timeout.</summary>
    public async Task<bool> StopAndWaitAsync(TimeSpan timeout)
    {
        Interlocked.Exchange(ref _stopped, 1);
        _signal.Writer.TryComplete();
        _cts.Cancel();

        try
        {
            await _consumerTask.WaitAsync(timeout).ConfigureAwait(false);
            return true;
        }
        catch (TimeoutException)
        {
            return false;
        }
        catch (OperationCanceledException)
        {
            return true;
        }
    }

    public async Task DrainAsync(TimeSpan timeout)
    {
        var deadline = DateTimeOffset.UtcNow + timeout;
        while (DateTimeOffset.UtcNow < deadline)
        {
            bool hasPending;
            lock (_pendingGate)
                hasPending = _pendingMerged is not null;

            if (!hasPending && _signal.Reader.Count == 0 && Volatile.Read(ref _appliedCount) + Volatile.Read(ref _skippedPausedCount) > 0)
                return;
            await Task.Delay(10).ConfigureAwait(false);
        }
    }

    private async Task ConsumeLoopAsync(CancellationToken cancellationToken)
    {
        try
        {
            await foreach (var _ in _signal.Reader.ReadAllAsync(cancellationToken).ConfigureAwait(false))
            {
                SmartAutoApplyRequest? request;
                lock (_pendingGate)
                {
                    request = _pendingMerged;
                    _pendingMerged = null;
                }

                if (request is null)
                    continue;

                if (request.Decision.IsPaused || _isManuallyPaused())
                {
                    Interlocked.Increment(ref _skippedPausedCount);
                    continue;
                }

                await _sharedWriteGate.WaitAsync(cancellationToken).ConfigureAwait(false);
                try
                {
                    // Re-verify pause flag immediately after acquiring the shared write lock.
                    if (request.Decision.IsPaused || _isManuallyPaused())
                    {
                        Interlocked.Increment(ref _skippedPausedCount);
                        continue;
                    }

                    await _applyHandler(request, cancellationToken).ConfigureAwait(false);
                    Interlocked.Increment(ref _appliedCount);
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    return;
                }
                catch
                {
                    // Consumer must stay alive across transient hardware errors.
                }
                finally
                {
                    try
                    {
                        _sharedWriteGate.Release();
                    }
                    catch (ObjectDisposedException)
                    {
                        // Dispose() may complete its wait while a slow handler is still unwinding.
                    }
                }
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // Clean shutdown.
        }
    }

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;
        Interlocked.Exchange(ref _stopped, 1);
        _signal.Writer.TryComplete();
        _cts.Cancel();
        try { _consumerTask.Wait(TimeSpan.FromMilliseconds(250)); } catch { }
        _cts.Dispose();
        if (_ownsWriteGate)
            _sharedWriteGate.Dispose();
    }
}
