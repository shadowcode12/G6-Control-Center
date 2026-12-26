using System.IO;
using G6ControlCenter.Models;
using G6ControlCenter.Services;

namespace G6ControlCenter.Tests;

public sealed class TrayAndShutdownTests
{
    [Fact]
    public async Task HandleCloseRequest_MinimizesToTrayWithoutRevertingFans()
    {
        var revertCalled = false;
        var hidden = false;

        var outcome = await WindowShutdownCoordinator.HandleCloseRequestAsync(
            minimizeToTrayOnClose: true,
            forceExit: false,
            hasSessionOverride: true,
            autoRevertOnExit: true,
            restoreAutomaticAsync: () =>
            {
                revertCalled = true;
                return Task.FromResult(true);
            },
            revertPendingDisplay: () => true,
            hideToTray: () => hidden = true);

        Assert.Equal(WindowCloseOutcome.HiddenToTray, outcome);
        Assert.True(hidden);
        Assert.False(revertCalled);
    }

    [Fact]
    public async Task HandleCloseRequest_ForceExitWithOverrideAndAutoRevert_TriggersRestore()
    {
        var revertCalled = false;
        var hidden = false;

        var outcome = await WindowShutdownCoordinator.HandleCloseRequestAsync(
            minimizeToTrayOnClose: true,
            forceExit: true,
            hasSessionOverride: true,
            autoRevertOnExit: true,
            restoreAutomaticAsync: () =>
            {
                revertCalled = true;
                return Task.FromResult(true);
            },
            revertPendingDisplay: () => true,
            hideToTray: () => hidden = true);

        Assert.Equal(WindowCloseOutcome.ExitAllowed, outcome);
        Assert.False(hidden);
        Assert.True(revertCalled);
    }

    [Fact]
    public async Task HandleCloseRequest_CloseToTrayDisabled_TriggersRestoreOnFullExit()
    {
        var revertCalled = false;

        var outcome = await WindowShutdownCoordinator.HandleCloseRequestAsync(
            minimizeToTrayOnClose: false,
            forceExit: false,
            hasSessionOverride: true,
            autoRevertOnExit: true,
            restoreAutomaticAsync: () =>
            {
                revertCalled = true;
                return Task.FromResult(true);
            },
            revertPendingDisplay: () => true,
            hideToTray: () => { });

        Assert.Equal(WindowCloseOutcome.ExitAllowed, outcome);
        Assert.True(revertCalled);
    }

    [Fact]
    public async Task HandleCloseRequest_FailedRestore_BlocksExit()
    {
        var outcome = await WindowShutdownCoordinator.HandleCloseRequestAsync(
            minimizeToTrayOnClose: false,
            forceExit: true,
            hasSessionOverride: true,
            autoRevertOnExit: true,
            restoreAutomaticAsync: () => Task.FromResult(false),
            revertPendingDisplay: () => true,
            hideToTray: () => { });

        Assert.Equal(WindowCloseOutcome.ExitBlocked, outcome);
    }

    [Fact]
    public void ExitLifecycle_MinimizeToTrayCancelsCloseWithoutSettingClosingOrReverting()
    {
        var lifecycle = new WindowExitLifecycle();
        var displayReverted = false;

        var outcome = lifecycle.DecideClosing(
            minimizeToTrayOnClose: true,
            hasSessionOverride: true,
            autoRevertOnExit: true,
            revertPendingDisplay: () =>
            {
                displayReverted = true;
                return true;
            },
            out var shouldCancelEvent,
            out var shouldDisposeTrayImmediately);

        Assert.Equal(WindowCloseOutcome.HiddenToTray, outcome);
        Assert.True(shouldCancelEvent);
        Assert.False(shouldDisposeTrayImmediately);
        Assert.False(lifecycle.IsClosing);
        Assert.False(lifecycle.IsExplicitExit);
        Assert.False(lifecycle.AutoRevertCompleted);
        Assert.False(displayReverted);
        Assert.True(lifecycle.CanShowFromTray());
    }

    [Fact]
    public async Task ExitLifecycle_ExplicitExitRevertsExactlyOnceDisposesTrayAndAllowsFinalClose()
    {
        var lifecycle = new WindowExitLifecycle();
        var revertCount = 0;
        var disposeCount = 0;
        var shutdownCount = 0;
        var showCount = 0;
        var revertGate = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

        var firstExit = lifecycle.RequestExplicitExitAsync(
            hasSessionOverride: true,
            autoRevertOnExit: true,
            restoreAutomaticAsync: () =>
            {
                revertCount++;
                return revertGate.Task;
            },
            revertPendingDisplay: () => true,
            disposeTray: () => disposeCount++,
            scheduleShutdown: () => shutdownCount++);

        Assert.True(lifecycle.IsClosing);
        Assert.True(lifecycle.IsExplicitExit);
        Assert.False(lifecycle.TryShowFromTray(() => showCount++));

        var duplicateExit = await lifecycle.RequestExplicitExitAsync(
            hasSessionOverride: true,
            autoRevertOnExit: true,
            restoreAutomaticAsync: () =>
            {
                revertCount++;
                return Task.FromResult(true);
            },
            revertPendingDisplay: () => true,
            disposeTray: () => disposeCount++,
            scheduleShutdown: () => shutdownCount++);
        Assert.Equal(WindowCloseOutcome.IgnoredAlreadyClosing, duplicateExit);

        var reentrantClosing = lifecycle.DecideClosing(
            minimizeToTrayOnClose: true,
            hasSessionOverride: true,
            autoRevertOnExit: true,
            revertPendingDisplay: () => true,
            out var reentrantCancel,
            out var reentrantDispose);
        Assert.Equal(WindowCloseOutcome.IgnoredAlreadyClosing, reentrantClosing);
        Assert.True(reentrantCancel);
        Assert.False(reentrantDispose);

        revertGate.SetResult(true);
        var exitOutcome = await firstExit;

        Assert.Equal(WindowCloseOutcome.ExitAllowed, exitOutcome);
        Assert.True(lifecycle.AutoRevertCompleted);
        Assert.True(lifecycle.IsShutdownScheduled);
        Assert.Equal(1, revertCount);
        Assert.Equal(1, disposeCount);
        Assert.Equal(1, shutdownCount);
        Assert.Equal(0, showCount);
        Assert.False(lifecycle.TryShowFromTray(() => showCount++));
        Assert.Equal(0, showCount);

        var finalClose = lifecycle.DecideClosing(
            minimizeToTrayOnClose: true,
            hasSessionOverride: true,
            autoRevertOnExit: true,
            revertPendingDisplay: () => true,
            out var finalCancel,
            out var finalDispose);
        Assert.Equal(WindowCloseOutcome.ExitAllowed, finalClose);
        Assert.False(finalCancel);
        Assert.True(finalDispose);
    }

    [Fact]
    public async Task ExitLifecycle_CloseWithOverrideSchedulesDeferredRevertAndIgnoresReentrantClose()
    {
        var lifecycle = new WindowExitLifecycle();
        var revertCount = 0;
        var disposeCount = 0;
        var shutdownCount = 0;

        var initial = lifecycle.DecideClosing(
            minimizeToTrayOnClose: false,
            hasSessionOverride: true,
            autoRevertOnExit: true,
            revertPendingDisplay: () => true,
            out var shouldCancelEvent,
            out var shouldDisposeTrayImmediately);

        Assert.Equal(WindowCloseOutcome.RevertScheduled, initial);
        Assert.True(shouldCancelEvent);
        Assert.False(shouldDisposeTrayImmediately);
        Assert.True(lifecycle.IsClosing);
        Assert.False(lifecycle.CanShowFromTray());

        var second = lifecycle.DecideClosing(
            minimizeToTrayOnClose: false,
            hasSessionOverride: true,
            autoRevertOnExit: true,
            revertPendingDisplay: () => true,
            out var secondCancel,
            out _);
        Assert.Equal(WindowCloseOutcome.IgnoredAlreadyClosing, second);
        Assert.True(secondCancel);

        var completed = await lifecycle.CompleteDeferredExitAsync(
            hasSessionOverride: true,
            autoRevertOnExit: true,
            restoreAutomaticAsync: () =>
            {
                revertCount++;
                return Task.FromResult(true);
            },
            revertPendingDisplay: () => true,
            disposeTray: () => disposeCount++,
            scheduleShutdown: () => shutdownCount++);

        Assert.Equal(WindowCloseOutcome.ExitAllowed, completed);
        Assert.Equal(1, revertCount);
        Assert.Equal(1, disposeCount);
        Assert.Equal(1, shutdownCount);
    }

    [Fact]
    public async Task ExitLifecycle_BlockedRevertResetsFlagsSoShowAndRetryWork()
    {
        var lifecycle = new WindowExitLifecycle();

        var blocked = await lifecycle.RequestExplicitExitAsync(
            hasSessionOverride: true,
            autoRevertOnExit: true,
            restoreAutomaticAsync: () => Task.FromResult(false),
            revertPendingDisplay: () => true,
            disposeTray: () => throw new InvalidOperationException("Must not dispose when blocked."),
            scheduleShutdown: () => throw new InvalidOperationException("Must not shut down when blocked."));

        Assert.Equal(WindowCloseOutcome.ExitBlocked, blocked);
        Assert.False(lifecycle.IsClosing);
        Assert.False(lifecycle.IsExplicitExit);
        Assert.False(lifecycle.AutoRevertCompleted);
        Assert.True(lifecycle.CanShowFromTray());
    }

    [Fact]
    public void ExitLifecycle_DirectCloseWithoutOverrideAllowsCloseWithoutDeferral()
    {
        var lifecycle = new WindowExitLifecycle();

        var outcome = lifecycle.DecideClosing(
            minimizeToTrayOnClose: false,
            hasSessionOverride: false,
            autoRevertOnExit: true,
            revertPendingDisplay: () => true,
            out var shouldCancelEvent,
            out var shouldDisposeTrayImmediately);

        Assert.Equal(WindowCloseOutcome.ExitAllowed, outcome);
        Assert.False(shouldCancelEvent);
        Assert.True(shouldDisposeTrayImmediately);
        Assert.True(lifecycle.IsClosing);
        Assert.False(lifecycle.CanShowFromTray());
    }

    [Fact]
    public void TrayIconService_TeardownSuppressesDuplicateExitAndOpenRequests()
    {
        using var tray = new TrayIconService();
        var openCount = 0;
        var exitCount = 0;
        tray.OpenRequested += (_, _) => openCount++;
        tray.ExitRequested += (_, _) => exitCount++;

        Assert.True(tray.TryTriggerOpenRequest());
        Assert.True(tray.TryTriggerExitRequest());
        Assert.False(tray.TryTriggerExitRequest());
        Assert.False(tray.TryTriggerOpenRequest());
        Assert.True(tray.IsTearingDown);
        Assert.Equal(1, openCount);
        Assert.Equal(1, exitCount);

        tray.CancelTeardown();
        Assert.False(tray.IsTearingDown);
        Assert.True(tray.TryTriggerOpenRequest());
        Assert.Equal(2, openCount);
    }

    [Fact]
    public void FormatTooltip_CompactsGatedGpuAndRespectsLengthLimit()
    {
        var tooltip = TrayIconService.FormatTooltip(
            cpuTemp: "55°C",
            gpuEcTemp: TelemetryFormatter.GpuEcGatedText,
            cpuFanRpm: "2400 RPM",
            gpuFanRpm: "2240 RPM",
            isArmed: true);

        Assert.True(tooltip.Length <= TrayIconService.MaxTooltipLength);
        Assert.Contains("55°C", tooltip, StringComparison.Ordinal);
        Assert.Contains("G N/A", tooltip, StringComparison.Ordinal);
        Assert.Contains("2400/2240", tooltip, StringComparison.Ordinal);
        Assert.Contains("Armed", tooltip, StringComparison.Ordinal);
    }

    [Fact]
    public void UserPreferences_DefaultsMinimizeToTrayTrueAndRecoversFromCorruption()
    {
        var path = Path.Combine(Path.GetTempPath(), "G6ControlCenter.Tests", $"{Guid.NewGuid():N}-settings.json");
        try
        {
            var service = new JsonUserPreferencesService(path);
            var defaults = service.Load();
            Assert.True(defaults.MinimizeToTrayOnClose);

            service.Save(new UserPreferences { MinimizeToTrayOnClose = false });
            var reloaded = new JsonUserPreferencesService(path).Load();
            Assert.False(reloaded.MinimizeToTrayOnClose);

            File.WriteAllText(path, "corrupt{{{");
            var recovered = new JsonUserPreferencesService(path).Load();
            Assert.True(recovered.MinimizeToTrayOnClose);
        }
        finally
        {
            if (File.Exists(path)) File.Delete(path);
        }
    }
}
