using G6ControlCenter.Services;

namespace G6ControlCenter.Tests;

public sealed class AutoRefreshRateCoordinatorTests
{
    [Fact]
    public void InitialTick_ImmediatelySyncsMismatchedRefreshRate()
    {
        var now = new DateTimeOffset(2026, 12, 31, 12, 0, 0, TimeSpan.Zero);
        var onBattery = new AutoRefreshRateCoordinator();
        Assert.Equal(60u, onBattery.EvaluateTargetRefreshRate(true, false, true, 165u, false, now));

        var onAc = new AutoRefreshRateCoordinator();
        Assert.Equal(165u, onAc.EvaluateTargetRefreshRate(true, true, true, 60u, false, now));

        var alreadySynced = new AutoRefreshRateCoordinator();
        Assert.Null(alreadySynced.EvaluateTargetRefreshRate(true, true, true, 165u, false, now));
    }

    [Fact]
    public void DisabledCheckbox_NeverSwitchesAndResetsState()
    {
        var now = new DateTimeOffset(2026, 12, 31, 12, 0, 0, TimeSpan.Zero);
        var coord = new AutoRefreshRateCoordinator();

        Assert.Null(coord.EvaluateTargetRefreshRate(false, false, true, 165u, false, now));
        Assert.Null(coord.EvaluateTargetRefreshRate(false, true, true, 60u, false, now.AddSeconds(5)));

        // Re-enabling immediately syncs to the current power state.
        Assert.Equal(60u, coord.EvaluateTargetRefreshRate(true, false, true, 165u, false, now.AddSeconds(6)));
    }

    [Fact]
    public void PowerTransition_Debounces2SecondsThenSwitches60And165()
    {
        var t0 = new DateTimeOffset(2026, 12, 31, 12, 0, 0, TimeSpan.Zero);
        var coord = new AutoRefreshRateCoordinator();

        // Start synced on AC at 165 Hz.
        Assert.Null(coord.EvaluateTargetRefreshRate(true, true, true, 165u, false, t0));

        // Unplug starts debounce; does not switch immediately.
        Assert.Null(coord.EvaluateTargetRefreshRate(true, false, true, 165u, false, t0.AddSeconds(1)));
        Assert.Null(coord.EvaluateTargetRefreshRate(true, false, true, 165u, false, t0.AddSeconds(2.5)));

        // After 2s sustained on battery -> switches to 60 Hz.
        Assert.Equal(60u, coord.EvaluateTargetRefreshRate(true, false, true, 165u, false, t0.AddSeconds(3)));

        // Replug starts debounce; after 2s -> switches back to 165 Hz.
        Assert.Null(coord.EvaluateTargetRefreshRate(true, true, true, 60u, false, t0.AddSeconds(10)));
        Assert.Equal(165u, coord.EvaluateTargetRefreshRate(true, true, true, 60u, false, t0.AddSeconds(12)));
    }

    [Fact]
    public void ExternalPanelAndFullscreenGame_AreProtected()
    {
        var t0 = new DateTimeOffset(2026, 12, 31, 12, 0, 0, TimeSpan.Zero);
        var coord = new AutoRefreshRateCoordinator();

        // Never touches external monitor.
        Assert.Null(coord.EvaluateTargetRefreshRate(true, false, isInternalPanel: false, 165u, false, t0));

        // Start synced on AC at 165 Hz.
        Assert.Null(coord.EvaluateTargetRefreshRate(true, true, isInternalPanel: true, 165u, false, t0.AddSeconds(1)));

        // Unplug during fullscreen game defers 60 Hz drop until game exits fullscreen.
        Assert.Null(coord.EvaluateTargetRefreshRate(true, false, true, 165u, isFullscreenGame: true, t0.AddSeconds(2)));
        Assert.Null(coord.EvaluateTargetRefreshRate(true, false, true, 165u, isFullscreenGame: true, t0.AddSeconds(5)));

        // Exiting fullscreen triggers the deferred 60 Hz switch.
        Assert.Equal(60u, coord.EvaluateTargetRefreshRate(true, false, true, 165u, isFullscreenGame: false, t0.AddSeconds(6)));
    }

    [Fact]
    public void FailedSwitch_WaitsForRetryCooldownThenRetries()
    {
        var t0 = new DateTimeOffset(2026, 12, 31, 12, 0, 0, TimeSpan.Zero);
        var coord = new AutoRefreshRateCoordinator();

        Assert.Equal(60u, coord.EvaluateTargetRefreshRate(true, false, true, 165u, false, t0));
        coord.MarkSwitchFailed(t0);

        Assert.Null(coord.EvaluateTargetRefreshRate(true, false, true, 165u, false, t0.AddSeconds(5)));
        Assert.Equal(60u, coord.EvaluateTargetRefreshRate(true, false, true, 165u, false, t0.AddSeconds(10)));
    }
}
