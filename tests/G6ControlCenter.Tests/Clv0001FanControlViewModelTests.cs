using System.IO;
using G6ControlCenter.Models;
using G6ControlCenter.Services;
using G6ControlCenter.UI;

namespace G6ControlCenter.Tests;

public sealed class Clv0001FanControlViewModelTests
{
    [Fact]
    public void IncrementTargetChangesDoNotWriteUntilApplyIsExecuted()
    {
        var service = new FakeFanControlService();
        using var viewModel = new Clv0001FanControlViewModel(service, new FakeAuditLog());

        viewModel.IncrementPercent = 10;
        viewModel.IncrementPercent = 15;

        Assert.Empty(service.IncrementRequests);
        Assert.Equal("Target: 15%", viewModel.TargetIncrementLabel);
        Assert.Equal("Applied: 0%", viewModel.AppliedIncrementLabel);

        viewModel.ApplyIncrementCommand.Execute(null);

        Assert.Equal(new[] { 15 }, service.IncrementRequests);
        Assert.Equal("Applied: 15%", viewModel.AppliedIncrementLabel);
    }

    [Fact]
    public void UnlockToggleLabelAndCheckedStateTrackSessionArmState()
    {
        var service = new FakeFanControlService();
        using var viewModel = new Clv0001FanControlViewModel(service, new FakeAuditLog());

        Assert.False(viewModel.IsUnlocked);
        Assert.Equal("Unlock Fan Control", viewModel.UnlockToggleLabel);

        viewModel.IsUnlocked = true;

        Assert.True(viewModel.IsUnlocked);
        Assert.Equal("Armed · Click to Lock", viewModel.UnlockToggleLabel);

        viewModel.IsUnlocked = false;

        Assert.False(viewModel.IsUnlocked);
        Assert.Equal("Unlock Fan Control", viewModel.UnlockToggleLabel);
    }

    [Fact]
    public void RestoreAutomaticResetsTargetAndAppliedIncrementToZero()
    {
        var service = new FakeFanControlService();
        using var viewModel = new Clv0001FanControlViewModel(service, new FakeAuditLog());
        viewModel.AutomaticModeCommand.Execute(null);
        viewModel.IncrementPercent = 15;
        viewModel.ApplyIncrementCommand.Execute(null);

        viewModel.RestoreAutomaticCommand.Execute(null);

        Assert.Equal(new[] { 15, 0 }, service.IncrementRequests);
        Assert.Equal(0, viewModel.IncrementPercent);
        Assert.Equal("Target: 0%", viewModel.TargetIncrementLabel);
        Assert.Equal("Applied: 0%", viewModel.AppliedIncrementLabel);
    }

    [Fact]
    public void EditingCurvePointUpdatesPreviewAndDisablesUnsafeCurve()
    {
        var service = new FakeFanControlService();
        using var viewModel = new Clv0001FanControlViewModel(service, new FakeAuditLog());
        viewModel.CustomModeCommand.Execute(null);
        var originalPoint = viewModel.CpuCurvePoints[1];

        viewModel.CpuT1 = 85;

        Assert.NotEqual(originalPoint, viewModel.CpuCurvePoints[1]);
        Assert.False(viewModel.IsCurveValid);
        Assert.False(viewModel.CanApplyCustomCurve);
        Assert.Contains("Curve temperatures must have at least 5°C gaps", viewModel.CurveValidationMessage, StringComparison.Ordinal);
    }

    [Fact]
    public async Task RapidModeSwitches_ExecuteInStrictFifoOrderAndGateIsApplyingFanCommand()
    {
        var gate1 = new TaskCompletionSource<Clv0001FanControlOperationResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        var gate2 = new TaskCompletionSource<Clv0001FanControlOperationResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        var service = new FakeFanControlService();
        service.QueuedModeResponses.Enqueue(gate1.Task);
        service.QueuedModeResponses.Enqueue(gate2.Task);
        using var viewModel = new Clv0001FanControlViewModel(service, new FakeAuditLog());
        viewModel.IsUnlocked = true;

        var maxTask = viewModel.EnqueueModeSwitchAsync(Clv0001FanMode.Maximum);
        var autoTask = viewModel.EnqueueModeSwitchAsync(Clv0001FanMode.Automatic);
        var customTask = viewModel.EnqueueModeSwitchAsync(Clv0001FanMode.Custom);

        Assert.True(viewModel.IsApplyingFanCommand);
        Assert.False(viewModel.CanControl);
        Assert.Equal(new[] { Clv0001FanMode.Maximum }, service.ModeRequests);

        gate1.SetResult(new Clv0001FanControlOperationResult(true, "Max applied"));
        await maxTask;
        Assert.True(viewModel.IsApplyingFanCommand);
        Assert.Equal(Clv0001FanMode.Maximum, viewModel.SelectedMode);

        // Allow continuation to dispatch Automatic
        for (var i = 0; i < 20 && service.ModeRequests.Count < 2; i++)
            await Task.Delay(5);
        Assert.Equal(new[] { Clv0001FanMode.Maximum, Clv0001FanMode.Automatic }, service.ModeRequests);

        gate2.SetResult(new Clv0001FanControlOperationResult(true, "Auto applied"));
        await Task.WhenAll(autoTask, customTask);

        Assert.False(viewModel.IsApplyingFanCommand);
        Assert.True(viewModel.CanControl);
        Assert.Equal(Clv0001FanMode.Custom, viewModel.SelectedMode);
    }

    [Fact]
    public async Task PresetsCanBeSavedWhileLockedButCannotBeAppliedUntilArmed()
    {
        var tempPath = Path.Combine(Path.GetTempPath(), "G6ControlCenter.Tests", $"{Guid.NewGuid():N}-presets.json");
        try
        {
            var presetService = new JsonFanPresetService(tempPath);
            var service = new FakeFanControlService();
            service.SetUnlocked(false);
            using var viewModel = new Clv0001FanControlViewModel(service, new FakeAuditLog(), presetService);
            await viewModel.LoadPresetsAsync();

            viewModel.NewPresetName = "Night Coding";
            Assert.True(viewModel.CanSavePreset);
            viewModel.SaveCurrentPresetCommand.Execute(null);
            await viewModel.WaitForPendingOperationsAsync();

            Assert.Contains(viewModel.Presets, p => p.Name == "Night Coding");
            Assert.False(viewModel.CanApplyPreset);
            viewModel.ApplyPresetCommand.Execute(null);
            await viewModel.WaitForPendingOperationsAsync();
            Assert.Empty(service.ModeRequests);
        }
        finally
        {
            if (File.Exists(tempPath)) File.Delete(tempPath);
        }
    }

    [Fact]
    public async Task DiagnosticStatus_IncludesActivePresetNameWhenArmed()
    {
        var tempPath = Path.Combine(Path.GetTempPath(), "G6ControlCenter.Tests", $"{Guid.NewGuid():N}-presets.json");
        try
        {
            var presetService = new JsonFanPresetService(tempPath);
            var service = new FakeFanControlService();
            using var viewModel = new Clv0001FanControlViewModel(service, new FakeAuditLog(), presetService);
            await viewModel.LoadPresetsAsync();
            viewModel.IsUnlocked = true;

            var customPreset = await presetService.SaveCurrentAsPresetAsync(
                "cool silent",
                Clv0001FanMode.Custom,
                0,
                FanCurveProfile.Default,
                FanCurveProfile.Default,
                service.FactoryFanTable);
            await viewModel.LoadPresetsAsync();
            viewModel.SelectedPreset = viewModel.Presets.Single(p => p.Id == customPreset.Id);
            viewModel.ApplyPresetCommand.Execute(null);
            await viewModel.WaitForPendingOperationsAsync();

            Assert.Equal("Armed · Mode=Custom (cool silent)", viewModel.DiagnosticStatus);
        }
        finally
        {
            if (File.Exists(tempPath)) File.Delete(tempPath);
        }
    }

    private sealed class FakeFanControlService : IClv0001FanControlService
    {
        private bool _isUnlocked = true;
        private bool _autoRevertOnExit = true;

        public event EventHandler? StateChanged;
        public List<int> IncrementRequests { get; } = [];
        public List<Clv0001FanMode> ModeRequests { get; } = [];
        public Queue<Task<Clv0001FanControlOperationResult>> QueuedModeResponses { get; } = new();
        public bool IsInitialized => true;
        public bool IsAvailable => true;
        public bool IsUnlocked => _isUnlocked;
        public bool AutoRevertOnExit => _autoRevertOnExit;
        public bool HasSessionOverride { get; private set; }
        public Clv0001FanMode CurrentMode { get; private set; } = Clv0001FanMode.Automatic;
        public int CurrentIncrementPercent { get; private set; }
        public Clv0001FactoryFanTable FactoryFanTable { get; } =
            new(2, FanCurveProfile.Default, FanCurveProfile.Default);
        public Clv0001SensorSnapshot? LastReadbackSnapshot => null;
        public string StatusMessage => "Ready";
        public string FactoryTableSummary => FactoryFanTable.Summary;
        public string ModeBadge => CurrentMode == Clv0001FanMode.Automatic && CurrentIncrementPercent > 0
            ? $"Automatic (+{CurrentIncrementPercent}%)"
            : CurrentMode.ToString();

        public void SetUnlocked(bool unlocked)
        {
            _isUnlocked = unlocked;
            StateChanged?.Invoke(this, EventArgs.Empty);
        }

        public void SetAutoRevertOnExit(bool enabled)
        {
            _autoRevertOnExit = enabled;
            StateChanged?.Invoke(this, EventArgs.Empty);
        }

        public Task<Clv0001FanControlOperationResult> InitializeAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(Success());

        public async Task<Clv0001FanControlOperationResult> SetFanModeAsync(
            Clv0001FanMode mode,
            CancellationToken cancellationToken = default)
        {
            ModeRequests.Add(mode);
            var result = QueuedModeResponses.Count > 0
                ? await QueuedModeResponses.Dequeue()
                : Success();
            if (result.Succeeded)
            {
                CurrentMode = mode;
                HasSessionOverride = true;
                StateChanged?.Invoke(this, EventArgs.Empty);
            }

            return result;
        }

        public Task<Clv0001FanControlOperationResult> SetFanIncrementAsync(
            int percent,
            CancellationToken cancellationToken = default)
        {
            IncrementRequests.Add(percent);
            CurrentIncrementPercent = percent;
            HasSessionOverride = true;
            StateChanged?.Invoke(this, EventArgs.Empty);
            return Task.FromResult(Success());
        }

        public Task<Clv0001FanControlOperationResult> ApplyCustomCurvesAsync(
            FanCurveProfile cpuCurve,
            FanCurveProfile gpuCurve,
            CancellationToken cancellationToken = default)
        {
            CurrentMode = Clv0001FanMode.Custom;
            HasSessionOverride = true;
            StateChanged?.Invoke(this, EventArgs.Empty);
            return Task.FromResult(Success());
        }

        public Task<Clv0001FanControlOperationResult> RestoreAutomaticAsync(
            CancellationToken cancellationToken = default)
        {
            ModeRequests.Add(Clv0001FanMode.Automatic);
            IncrementRequests.Add(0);
            CurrentMode = Clv0001FanMode.Automatic;
            CurrentIncrementPercent = 0;
            HasSessionOverride = false;
            StateChanged?.Invoke(this, EventArgs.Empty);
            return Task.FromResult(Success());
        }

        public Task<Clv0001FanControlOperationResult> AutoRevertOnShutdownAsync(
            CancellationToken cancellationToken = default) =>
            Task.FromResult(Success());

        private static Clv0001FanControlOperationResult Success() =>
            new(true, "Completed");
    }

    private sealed class FakeAuditLog : IControlAuditLog
    {
        public string FilePath => "memory://control-audit.log";
        public void Write(ControlAuditEntry entry) { }
        public IReadOnlyList<string> ReadRecent(int count) => [];
    }
}
