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

    private sealed class FakeFanControlService : IClv0001FanControlService
    {
        private bool _isUnlocked = true;
        private bool _autoRevertOnExit = true;

        public event EventHandler? StateChanged;
        public List<int> IncrementRequests { get; } = [];
        public List<Clv0001FanMode> ModeRequests { get; } = [];
        public bool IsInitialized => true;
        public bool IsAvailable => true;
        public bool IsUnlocked => _isUnlocked;
        public bool AutoRevertOnExit => _autoRevertOnExit;
        public bool HasSessionOverride { get; private set; }
        public Clv0001FanMode CurrentMode { get; private set; } = Clv0001FanMode.Automatic;
        public int CurrentIncrementPercent { get; private set; }
        public Clv0001FactoryFanTable FactoryFanTable { get; } =
            new(2, FanCurveProfile.Default, FanCurveProfile.Default);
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

        public Task<Clv0001FanControlOperationResult> SetFanModeAsync(
            Clv0001FanMode mode,
            CancellationToken cancellationToken = default)
        {
            ModeRequests.Add(mode);
            CurrentMode = mode;
            HasSessionOverride = true;
            StateChanged?.Invoke(this, EventArgs.Empty);
            return Task.FromResult(Success());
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
            CancellationToken cancellationToken = default) =>
            Task.FromResult(Success());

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
