namespace G6ControlCenter.Services;

/// <summary>
/// Standalone, pure coordinator for automatic internal-panel 60 Hz (battery) / 165 Hz (AC) switching.
/// Decoupled from Smart Auto so the Dashboard "Auto 60/165Hz on AC/Battery" checkbox always works
/// even when Smart Auto is disabled or paused (for example after turning dGPU OFF).
/// </summary>
public sealed class AutoRefreshRateCoordinator
{
    public const uint BatteryRefreshRateHz = 60u;
    public const uint AcRefreshRateHz = 165u;
    public static readonly TimeSpan ChargerDebounce = TimeSpan.FromSeconds(2);
    public static readonly TimeSpan FailedRetryCooldown = TimeSpan.FromSeconds(10);

    private bool? _lastSyncedAcPower;
    private bool? _pendingAcPower;
    private DateTimeOffset? _pendingAcPowerSinceUtc;
    private bool _deferredForFullscreenGame;
    private DateTimeOffset? _retryAfterUtc;

    public bool NeedsDisplayCheck(bool enabled, bool? isOnAcPower)
    {
        if (!enabled || isOnAcPower is not bool onAc)
            return false;

        return !_lastSyncedAcPower.HasValue ||
               _lastSyncedAcPower.Value != onAc ||
               _deferredForFullscreenGame;
    }

    public void Reset()
    {
        _lastSyncedAcPower = null;
        _pendingAcPower = null;
        _pendingAcPowerSinceUtc = null;
        _deferredForFullscreenGame = false;
        _retryAfterUtc = null;
    }

    public void MarkSwitchFailed(DateTimeOffset now)
    {
        _lastSyncedAcPower = null;
        _pendingAcPower = null;
        _pendingAcPowerSinceUtc = null;
        _retryAfterUtc = now + FailedRetryCooldown;
    }

    public uint? EvaluateTargetRefreshRate(
        bool enabled,
        bool? isOnAcPower,
        bool isInternalPanel,
        uint? currentRefreshRateHz,
        bool isFullscreenGame,
        DateTimeOffset now)
    {
        if (!enabled)
        {
            Reset();
            return null;
        }

        if (_retryAfterUtc is DateTimeOffset retryAfter && now < retryAfter)
            return null;

        if (isOnAcPower is not bool onAc || !isInternalPanel)
            return null;

        var desiredHz = onAc ? AcRefreshRateHz : BatteryRefreshRateHz;

        // If a 60 Hz drop was deferred during a fullscreen game unplug, apply it as soon as
        // the game leaves fullscreen or exits (or cancel cleanly if AC returns).
        if (_deferredForFullscreenGame)
        {
            if (onAc)
            {
                _deferredForFullscreenGame = false;
                _lastSyncedAcPower = true;
                _pendingAcPower = null;
                _pendingAcPowerSinceUtc = null;
                return currentRefreshRateHz == AcRefreshRateHz ? null : AcRefreshRateHz;
            }

            if (!isFullscreenGame)
            {
                _deferredForFullscreenGame = false;
                _lastSyncedAcPower = false;
                return currentRefreshRateHz == BatteryRefreshRateHz ? null : BatteryRefreshRateHz;
            }

            return null;
        }

        // First evaluation after startup or re-enabling the checkbox: immediately sync to power source
        // instead of silently keeping a mismatched Hz until the next unplug/replug.
        if (!_lastSyncedAcPower.HasValue)
        {
            _pendingAcPower = null;
            _pendingAcPowerSinceUtc = null;

            if (!onAc && isFullscreenGame && currentRefreshRateHz != BatteryRefreshRateHz)
            {
                _lastSyncedAcPower = false;
                _deferredForFullscreenGame = true;
                return null;
            }

            _lastSyncedAcPower = onAc;
            return currentRefreshRateHz == desiredHz ? null : desiredHz;
        }

        if (onAc == _lastSyncedAcPower.Value)
        {
            _pendingAcPower = null;
            _pendingAcPowerSinceUtc = null;
            return null;
        }

        // Debounce plug/unplug transitions for 2s to avoid flicker on brief adapter glitches.
        if (_pendingAcPower != onAc)
        {
            _pendingAcPower = onAc;
            _pendingAcPowerSinceUtc = now;
            return null;
        }

        if (now - (_pendingAcPowerSinceUtc ?? now) < ChargerDebounce)
            return null;

        _lastSyncedAcPower = onAc;
        _pendingAcPower = null;
        _pendingAcPowerSinceUtc = null;

        if (!onAc && isFullscreenGame && currentRefreshRateHz != BatteryRefreshRateHz)
        {
            _deferredForFullscreenGame = true;
            return null;
        }

        return currentRefreshRateHz == desiredHz ? null : desiredHz;
    }
}
