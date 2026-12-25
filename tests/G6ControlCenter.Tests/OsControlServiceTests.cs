using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Text;
using G6ControlCenter.Services;
using G6ControlCenter.UI;

namespace G6ControlCenter.Tests;

public sealed class OsControlServiceTests
{
    private static readonly DisplayMode InitialDisplayMode = new(2560, 1600, 32, 60);
    private static readonly Guid BalancedPlanId = Guid.Parse("381b4222-f694-41f0-9685-ff5bb260df2e");
    private static readonly Guid PerformancePlanId = Guid.Parse("a1841308-3541-4fab-bc81-f71556f20b4a");

    [Fact]
    public void DisplayRates_AreFilteredToCurrentModeDeduplicatedAndSorted()
    {
        var backend = new FakeDisplayBackend(
            InitialDisplayMode,
            [
                new(2560, 1600, 32, 144),
                new(2560, 1600, 32, 60),
                new(2560, 1600, 32, 60),
                new(1920, 1080, 32, 120),
                new(2560, 1600, 24, 75),
                new(2560, 1600, 32, 0)
            ]);
        using var service = new DisplayControlService(backend, new FakeAuditLog(), NeverDelay);

        Assert.Equal([60u, 144u], service.GetSupportedRefreshRates());
    }

    [Fact]
    public async Task DisplayApply_CdsTestRejectionNeverAppliesAndIsAudited()
    {
        var backend = new FakeDisplayBackend(InitialDisplayMode, [InitialDisplayMode, InitialDisplayMode with { RefreshRate = 120 }])
        {
            TestResult = -2
        };
        var audit = new FakeAuditLog();
        using var service = new DisplayControlService(backend, audit, NeverDelay);

        var result = await service.ApplyAsync(120);

        Assert.False(result.Succeeded);
        Assert.Equal(0, backend.ApplyCount);
        Assert.Contains("CDS_TEST rejected", result.Detail);
        Assert.Contains(audit.Entries, entry => entry.Action == ControlAction.Requested);
        Assert.Contains(audit.Entries, entry => entry.Action == ControlAction.Failed);
    }

    [Fact]
    public async Task DisplayApply_AuditFailureAfterApplyRollsBackTheMode()
    {
        var backend = CreateDisplayBackend();
        var audit = new FakeAuditLog { FailAction = ControlAction.Applied };
        using var service = new DisplayControlService(backend, audit, NeverDelay);

        var result = await service.ApplyAsync(120);

        Assert.False(result.Succeeded);
        Assert.Contains("rolled back", result.Detail);
        Assert.Equal(60u, backend.CurrentMode.RefreshRate);
        Assert.Equal(2, backend.ApplyCount);
        Assert.Equal(new[] { ControlAction.Requested }, audit.Entries.Select(entry => entry.Action));
    }

    [Fact]
    public async Task DisplayApply_RollbackFailureRemainsPendingAndCannotBeKept()
    {
        var backend = CreateDisplayBackend();
        backend.ApplyResults = new Queue<int>([0, -1, 0]);
        var audit = new FakeAuditLog { FailAction = ControlAction.Applied };
        using var service = new DisplayControlService(backend, audit, NeverDelay);

        var result = await service.ApplyAsync(120);

        Assert.False(result.Succeeded);
        Assert.True(service.IsAwaitingConfirmation);
        Assert.False(service.CanKeepPendingChange);
        Assert.Contains("Automatic reversion will retry", result.Detail);
        Assert.False((await service.KeepAsync()).Succeeded);

        Assert.True((await service.RevertPendingAsync()).Succeeded);
        Assert.Equal(60u, backend.CurrentMode.RefreshRate);
        Assert.False(service.IsAwaitingConfirmation);
    }

    [Fact]
    public async Task DisplayApply_CanBeKeptAndManuallyReverted()
    {
        var backend = CreateDisplayBackend();
        var audit = new FakeAuditLog();
        using var service = new DisplayControlService(backend, audit, NeverDelay);

        var applied = await service.ApplyAsync(120);
        Assert.True(applied.Succeeded);
        Assert.True(service.IsAwaitingConfirmation);
        Assert.Equal(DisplayControlService.ConfirmationCountdownSeconds, service.SecondsRemaining);
        Assert.Contains("Keep 120 Hz? Reverting in 15s...", service.Status);

        var kept = await service.KeepAsync();
        Assert.True(kept.Succeeded);
        Assert.False(service.IsAwaitingConfirmation);
        Assert.Contains(audit.Entries, entry => entry.Action == ControlAction.Confirmed);

        var reverted = await service.RevertToPreviousAsync();
        Assert.True(reverted.Succeeded);
        Assert.Equal(60u, backend.CurrentMode.RefreshRate);
        Assert.Contains(audit.Entries, entry => entry.Action == ControlAction.Reverted);
    }

    [Fact]
    public async Task DisplayApply_CanBeRevertedImmediatelyBeforeConfirmation()
    {
        var backend = CreateDisplayBackend();
        var audit = new FakeAuditLog();
        using var service = new DisplayControlService(backend, audit, NeverDelay);

        Assert.True((await service.ApplyAsync(120)).Succeeded);
        var reverted = await service.RevertPendingAsync();

        Assert.True(reverted.Succeeded);
        Assert.False(service.IsAwaitingConfirmation);
        Assert.Equal(60u, backend.CurrentMode.RefreshRate);
        Assert.Contains(audit.Entries, entry => entry.Action == ControlAction.Reverted);
    }

    [Fact]
    public async Task DisplayApply_CountdownExpiryAutomaticallyRestoresPreviousRate()
    {
        var backend = CreateDisplayBackend();
        var audit = new FakeAuditLog();
        using var service = new DisplayControlService(backend, audit, (_, _) => Task.CompletedTask);

        var applied = await service.ApplyAsync(120);
        Assert.True(applied.Succeeded);
        await WaitUntilAsync(() => audit.Entries.Any(entry => entry.Action == ControlAction.AutoReverted));

        Assert.Equal(60u, backend.CurrentMode.RefreshRate);
        Assert.False(service.IsAwaitingConfirmation);
    }

    [Fact]
    public async Task Dispose_AutomaticallyRevertsAnUnconfirmedDisplayChange()
    {
        var backend = CreateDisplayBackend();
        var service = new DisplayControlService(backend, new FakeAuditLog(), NeverDelay);
        await service.ApplyAsync(120);

        service.Dispose();

        Assert.Equal(60u, backend.CurrentMode.RefreshRate);
    }

    [Fact]
    public void PowerPlanRefreshEnumeratesSchemesAndSwitchVerifiesAndReverts()
    {
        var backend = new FakePowerPlanBackend(BalancedPlanId,
        [
            new(BalancedPlanId, "Balanced"),
            new(PerformancePlanId, "High performance")
        ]);
        var audit = new FakeAuditLog();
        var service = new PowerPlanControlService(backend, audit);
        service.Refresh();

        Assert.Equal(2, service.Plans.Count);
        Assert.Equal(BalancedPlanId, service.ActivePlanId);
        Assert.True(service.SwitchTo(PerformancePlanId).Succeeded);
        Assert.Equal(PerformancePlanId, service.ActivePlanId);
        Assert.Equal(BalancedPlanId, service.PreviousPlanId);
        Assert.True(service.RevertToPrevious().Succeeded);
        Assert.Equal(BalancedPlanId, service.ActivePlanId);
        Assert.Equal(PerformancePlanId, service.PreviousPlanId);
        Assert.Contains(audit.Entries, entry => entry.Action == ControlAction.Applied);
        Assert.Contains(audit.Entries, entry => entry.Action == ControlAction.Reverted);
    }

    [Fact]
    public void PowerPlanBackend_EnumeratesAllSchemesAndRetriesMoreDataBuffer()
    {
        var native = new FakePowerPlanNativeMethods(
            [
                new(234, RequiredSize: 32),
                new(0, SchemeId: BalancedPlanId),
                new(0, SchemeId: PerformancePlanId),
                new(259)
            ],
            new Dictionary<Guid, string>
            {
                [BalancedPlanId] = "Balanced",
                [PerformancePlanId] = "High performance"
            });
        var backend = new WindowsPowerPlanControlBackend(native);

        var plans = backend.EnumeratePowerPlans();

        Assert.Equal(
            [new PowerPlan(BalancedPlanId, "Balanced"), new PowerPlan(PerformancePlanId, "High performance")],
            plans);
        Assert.Equal([0u, 0u, 1u, 2u], native.EnumerationCalls.Select(call => call.Index));
        Assert.Equal([16u, 32u, 16u, 16u], native.EnumerationCalls.Select(call => call.BufferSize));
        Assert.All(native.EnumerationCalls, call =>
        {
            Assert.Equal(IntPtr.Zero, call.RootPowerKey);
            Assert.Equal(IntPtr.Zero, call.SchemeGuid);
            Assert.Equal(IntPtr.Zero, call.SubGroupGuid);
            Assert.Equal(16u, call.AccessFlags);
        });
    }

    [Fact]
    public void PowerPlanBackend_FallsBackToGuidWhenFriendlyNameCannotBeRead()
    {
        var native = new FakePowerPlanNativeMethods(
            [new(0, SchemeId: BalancedPlanId), new(259)],
            new Dictionary<Guid, string>());
        native.FriendlyNameError = 5;

        var plans = new WindowsPowerPlanControlBackend(native).EnumeratePowerPlans();

        Assert.Equal(BalancedPlanId.ToString("D"), Assert.Single(plans).Name);
    }

    [Fact]
    public void PowerPlan_ToStringReturnsFriendlyName()
    {
        var plan = new PowerPlan(BalancedPlanId, "Balanced");

        Assert.Equal("Balanced", plan.ToString());
    }

    [Theory]
    [InlineData(0)]
    [InlineData(234)]
    public void PowerPlanBackend_FriendlyNameSizeQueryAcceptsSuccessOrMoreData(int queryStatus)
    {
        var native = new FakePowerPlanNativeMethods(
            [new(0, SchemeId: BalancedPlanId), new(259)],
            new Dictionary<Guid, string> { [BalancedPlanId] = "Balanced" })
        {
            FriendlyNameQueryStatus = (uint)queryStatus
        };

        var plans = new WindowsPowerPlanControlBackend(native).EnumeratePowerPlans();

        Assert.Equal("Balanced", Assert.Single(plans).Name);
        Assert.All(native.FriendlyNameCalls, call =>
        {
            Assert.Equal(IntPtr.Zero, call.RootPowerKey);
            Assert.Equal(BalancedPlanId, call.SchemeGuid);
            Assert.Equal(IntPtr.Zero, call.SubGroupGuid);
            Assert.Equal(IntPtr.Zero, call.PowerSettingGuid);
        });
    }

    [Fact]
    public void PowerPlanViewModel_PreselectsActivePlanAndPreservesUserSelectionOnRefresh()
    {
        var powerBackend = new FakePowerPlanBackend(BalancedPlanId,
        [
            new(BalancedPlanId, "Balanced"),
            new(PerformancePlanId, "High performance")
        ]);
        using var viewModel = new OsControlViewModel(
            CreateDisplayBackend(), powerBackend, new FakeAuditLog());

        Assert.Equal(BalancedPlanId, viewModel.SelectedPowerPlanId);
        viewModel.SelectedPowerPlanId = PerformancePlanId;

        viewModel.RefreshPowerPlans();

        Assert.Equal(PerformancePlanId, viewModel.SelectedPowerPlanId);
    }

    [Fact]
    public void DisplayViewModel_PollDuringConfirmationPreservesTargetAndLocksControls()
    {
        using var viewModel = new OsControlViewModel(
            CreateDisplayBackend(),
            new FakePowerPlanBackend(BalancedPlanId, [new(BalancedPlanId, "Balanced")]),
            new FakeAuditLog());
        viewModel.SelectedDisplayRefreshRate = 120;

        viewModel.ApplyDisplayRefreshRateCommand.Execute(null);

        Assert.True(viewModel.IsDisplayChangePending);
        viewModel.RefreshDisplayRates();

        Assert.Equal(120u, viewModel.SelectedDisplayRefreshRate);
        Assert.False(viewModel.CanApplyDisplayRefreshRate);
        Assert.False(viewModel.CanChangeDisplayRefreshRate);
        Assert.False(viewModel.CanRevertToPreviousDisplay);

        viewModel.RevertPendingDisplayCommand.Execute(null);

        Assert.False(viewModel.IsDisplayChangePending);
        Assert.True(viewModel.CanChangeDisplayRefreshRate);
    }

    [Fact]
    public void PowerPlanAccessDeniedIsReturnedAsInlineFailureAndAudited()
    {
        var backend = new FakePowerPlanBackend(BalancedPlanId, [new(BalancedPlanId, "Balanced")])
        {
            SetException = new Win32Exception(5)
        };
        var audit = new FakeAuditLog();
        var service = new PowerPlanControlService(backend, audit);
        service.Refresh();

        var result = service.SwitchTo(BalancedPlanId);

        Assert.False(result.Succeeded);
        Assert.Contains("access denied", result.Detail, StringComparison.OrdinalIgnoreCase);
        Assert.Contains(audit.Entries, entry => entry.Action == ControlAction.Failed);
    }

    [Fact]
    public void PowerPlanAuditFailureAfterSwitchRollsBackTheActiveScheme()
    {
        var backend = new FakePowerPlanBackend(BalancedPlanId,
        [
            new(BalancedPlanId, "Balanced"),
            new(PerformancePlanId, "High performance")
        ]);
        var audit = new FakeAuditLog { FailAction = ControlAction.Applied };
        var service = new PowerPlanControlService(backend, audit);
        service.Refresh();

        var result = service.SwitchTo(PerformancePlanId);

        Assert.False(result.Succeeded);
        Assert.Contains("rolled back", result.Detail);
        Assert.Equal(BalancedPlanId, backend.ActivePlanId);
        Assert.Null(service.PreviousPlanId);
    }

    [Fact]
    public void PowerPlanMismatchIsReportedAndAuditedAsFailure()
    {
        var backend = new FakePowerPlanBackend(BalancedPlanId,
        [
            new(BalancedPlanId, "Balanced"),
            new(PerformancePlanId, "High performance")
        ])
        {
            IgnoreNextSet = true
        };
        var audit = new FakeAuditLog();
        var service = new PowerPlanControlService(backend, audit);
        service.Refresh();

        var result = service.SwitchTo(PerformancePlanId);

        Assert.False(result.Succeeded);
        Assert.Contains("instead of the requested plan", result.Detail);
        Assert.Contains(audit.Entries, entry => entry.Action == ControlAction.Failed);
        Assert.Equal(BalancedPlanId, backend.ActivePlanId);
    }

    private static FakeDisplayBackend CreateDisplayBackend() =>
        new(InitialDisplayMode, [InitialDisplayMode, InitialDisplayMode with { RefreshRate = 120 }]);

    private static Task NeverDelay(TimeSpan _, CancellationToken cancellationToken) =>
        Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);

    private static async Task WaitUntilAsync(Func<bool> condition)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        while (!condition())
            await Task.Delay(10, timeout.Token);
    }

    private sealed class FakeDisplayBackend(DisplayMode currentMode, IReadOnlyList<DisplayMode> modes) : IDisplayControlBackend
    {
        public DisplayMode CurrentMode { get; private set; } = currentMode;
        public int TestResult { get; set; }
        public int ApplyResult { get; set; }
        public int ApplyCount { get; private set; }
        public int TestCount { get; private set; }
        public Queue<int> ApplyResults { get; set; } = new();

        public DisplayMode GetCurrentMode() => CurrentMode;
        public IReadOnlyList<DisplayMode> EnumerateModes() => modes;
        public int TestRefreshRate(uint refreshRate)
        {
            TestCount++;
            return TestResult;
        }

        public int ApplyRefreshRate(uint refreshRate)
        {
            ApplyCount++;
            var result = ApplyResults.Count > 0 ? ApplyResults.Dequeue() : ApplyResult;
            if (result == 0)
                CurrentMode = CurrentMode with { RefreshRate = refreshRate };
            return result;
        }
    }

    private sealed class FakePowerPlanBackend(Guid activePlanId, IReadOnlyList<PowerPlan> plans) : IPowerPlanControlBackend
    {
        public Guid ActivePlanId { get; private set; } = activePlanId;
        public Exception? SetException { get; set; }
        public bool IgnoreNextSet { get; set; }

        public IReadOnlyList<PowerPlan> EnumeratePowerPlans() => plans;
        public Guid GetActivePowerPlan() => ActivePlanId;

        public void SetActivePowerPlan(Guid planId)
        {
            if (SetException is not null)
                throw SetException;
            if (IgnoreNextSet)
            {
                IgnoreNextSet = false;
                return;
            }
            ActivePlanId = planId;
        }
    }

    private sealed record EnumerationStep(uint Status, uint RequiredSize = 0, Guid? SchemeId = null);

    private sealed class FakePowerPlanNativeMethods(
        IReadOnlyList<EnumerationStep> enumerationSteps,
        IReadOnlyDictionary<Guid, string> friendlyNames) : IPowerPlanNativeMethods
    {
        private int _enumerationStep;
        public List<(IntPtr RootPowerKey, IntPtr SchemeGuid, IntPtr SubGroupGuid, uint AccessFlags, uint Index, uint BufferSize)> EnumerationCalls { get; } = [];
        public List<(IntPtr RootPowerKey, Guid SchemeGuid, IntPtr SubGroupGuid, IntPtr PowerSettingGuid)> FriendlyNameCalls { get; } = [];
        public uint FriendlyNameError { get; set; }
        public uint FriendlyNameQueryStatus { get; set; } = 234;

        public uint PowerEnumerate(
            IntPtr RootPowerKey,
            IntPtr SchemeGuid,
            IntPtr SubGroupOfPowerSettingsGuid,
            uint AccessFlags,
            uint Index,
            IntPtr Buffer,
            ref uint BufferSize)
        {
            EnumerationCalls.Add((
                RootPowerKey, SchemeGuid, SubGroupOfPowerSettingsGuid, AccessFlags, Index, BufferSize));
            var step = enumerationSteps[_enumerationStep++];
            if (step.Status != 0)
            {
                if (step.Status == 234)
                    BufferSize = step.RequiredSize;
                return step.Status;
            }

            Marshal.StructureToPtr(step.SchemeId!.Value, Buffer, false);
            BufferSize = (uint)Marshal.SizeOf<Guid>();
            return 0;
        }

        public uint PowerReadFriendlyName(
            IntPtr RootPowerKey,
            ref Guid SchemeGuid,
            IntPtr SubGroupOfPowerSettingsGuid,
            IntPtr PowerSettingGuid,
            IntPtr Buffer,
            ref uint BufferSize)
        {
            FriendlyNameCalls.Add((RootPowerKey, SchemeGuid, SubGroupOfPowerSettingsGuid, PowerSettingGuid));
            if (FriendlyNameError != 0)
                return FriendlyNameError;
            var bytes = Encoding.Unicode.GetBytes(friendlyNames[SchemeGuid] + "\0");
            if (Buffer == IntPtr.Zero)
            {
                BufferSize = (uint)bytes.Length;
                return FriendlyNameQueryStatus;
            }

            Marshal.Copy(bytes, 0, Buffer, bytes.Length);
            BufferSize = (uint)bytes.Length;
            return 0;
        }
    }

    private sealed class FakeAuditLog : IControlAuditLog
    {
        public List<ControlAuditEntry> Entries { get; } = [];
        public ControlAction? FailAction { get; init; }
        public string FilePath => "mock-control-audit.log";

        public void Write(ControlAuditEntry entry)
        {
            if (entry.Action == FailAction)
                throw new IOException("Mock audit failure.");
            Entries.Add(entry);
        }
        public IReadOnlyList<string> ReadRecent(int count) =>
            Entries.TakeLast(count).Select(FileControlAuditLog.Format).ToArray();
    }
}
