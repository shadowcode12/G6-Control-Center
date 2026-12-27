using G6ControlCenter.Models;
using G6ControlCenter.Services;
using G6ControlCenter.UI;
using G6ControlCenter.ViewModels;

namespace G6ControlCenter.Tests;

public sealed class V301PolishTests
{
    [Fact]
    public async Task LiveSpeedChange_WhileSpectrumCycleRunning_UpdatesEngineStatusAndAuditLog()
    {
        var audit = new FakeAuditLog();
        var channel = new FakeKeyboardChannel();
        using var engine = new KeyboardLightingEngine(channel, audit, () => true, TimeSpan.FromMilliseconds(200));
        using var vm = new SystemControlsViewModel(
            new FakeBatteryService(),
            new FakePowerModeService(),
            new FakeDisplayRefreshService(),
            () => true,
            new FakeKeyboardService(),
            lightingEngine: engine);

        await vm.SetKeyboardEffectModeAsync(KeyboardEffectMode.SpectrumCycle);
        Assert.True(engine.IsRunning);
        Assert.Equal(KeyboardEffectSpeed.Medium, engine.Speed);
        Assert.Equal("Spectrum Cycle active (Medium · smooth HSV loop).", vm.KeyboardStatus);
        var entriesAfterStart = audit.Entries.Count;

        vm.SetKeyboardEffectSpeed(KeyboardEffectSpeed.Fast);
        Assert.Equal(KeyboardEffectSpeed.Fast, engine.Speed);
        Assert.Equal("Spectrum Cycle active (Fast · smooth HSV loop).", vm.KeyboardStatus);
        Assert.Equal(entriesAfterStart + 1, audit.Entries.Count);
        Assert.Contains("SpectrumCycle (Fast)", audit.Entries.Last().TargetValue, StringComparison.Ordinal);

        engine.StopEffect();
    }

    [Fact]
    public async Task DashboardKeyboardQuickSummary_ReactivelyUpdatesOnColorAndEffectChanges()
    {
        using var main = new MainViewModel();
        var raised = new List<string>();
        main.PropertyChanged += (_, e) => { if (e.PropertyName is not null) raised.Add(e.PropertyName); };

        Assert.Equal("Static · Pure White", main.KeyboardQuickSummary);

        // Select Cyan swatch (even while locked, UI selection syncs)
        var cyan = main.SystemControls.KeyboardColorSwatches.Single(s => s.Name == "Cyan");
        main.SystemControls.SelectKeyboardSwatchCommand.Execute(cyan);
        Assert.Equal("Static · Cyan", main.KeyboardQuickSummary);
        Assert.Contains(nameof(MainViewModel.KeyboardQuickSummary), raised);

        // Switch to Breathing + Fast while armed (using isolated VM for engine check)
        var audit = new FakeAuditLog();
        var channel = new FakeKeyboardChannel();
        using var engine = new KeyboardLightingEngine(channel, audit, () => true, TimeSpan.FromMilliseconds(200));
        using var sys = new SystemControlsViewModel(
            new FakeBatteryService(),
            new FakePowerModeService(),
            new FakeDisplayRefreshService(),
            () => true,
            new FakeKeyboardService(),
            lightingEngine: engine);

        await sys.SetKeyboardEffectModeAsync(KeyboardEffectMode.Breathing);
        Assert.Equal("Breathing · Medium", sys.KeyboardQuickSummary);
        sys.SetKeyboardEffectSpeed(KeyboardEffectSpeed.Fast);
        Assert.Equal("Breathing · Fast", sys.KeyboardQuickSummary);
        engine.StopEffect();
    }

    [Fact]
    public void CpuTemperatureSparkline_RecordsLiveSamplesOnFixedScale()
    {
        using var main = new MainViewModel();

        main.CpuTemperatureSparkline.Record(52, "52°C");
        main.CpuTemperatureSparkline.Record(64, "64°C");
        main.CpuTemperatureSparkline.Record(71, "71°C");

        Assert.Equal("71°C", main.CpuTemperatureSparkline.ValueText);
        Assert.Equal(3, main.CpuTemperatureSparkline.Points.Count);
        Assert.True(main.CpuTemperatureSparkline.Points[2].Y < main.CpuTemperatureSparkline.Points[0].Y);
    }

    private sealed class FakeAuditLog : IControlAuditLog
    {
        public List<ControlAuditEntry> Entries { get; } = [];
        public string FilePath => "memory://control-audit.log";
        public void Write(ControlAuditEntry entry) => Entries.Add(entry);
        public IReadOnlyList<string> ReadRecent(int count) =>
            Entries.TakeLast(count).Select(FileControlAuditLog.Format).ToArray();
    }

    private sealed class FakeKeyboardChannel : IClv0001SystemControlChannel
    {
        public bool HasWriteAccess => true;
        public Clv0001IoctlResult ReadSystemCommand(byte subCommand) =>
            new(Clv0001ProviderStatus.Available, "ok", [0, 4]);
        public Clv0001IoctlResult WriteSystemCommand(byte subCommand, ReadOnlySpan<byte> arguments) =>
            new(Clv0001ProviderStatus.Available, "ok");
        public Clv0001IoctlResult WriteKeyboardInput(int commandId, byte[] dsmInput) =>
            new(Clv0001ProviderStatus.Available, "ok");
    }

    private sealed class FakeBatteryService : IBatteryChargeControlService
    {
        public event EventHandler? StateChanged { add { } remove { } }
        public BatteryChargeModeState? CurrentState => null;
        public bool IsAvailable => false;
        public string StatusMessage => "ok";
        public Task<SystemControlOperationResult> ReadModeAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(new SystemControlOperationResult(true, "ok"));
        public Task<SystemControlOperationResult> SetModeAsync(byte mode, CancellationToken cancellationToken = default) =>
            Task.FromResult(new SystemControlOperationResult(true, "ok"));
        public Task<SystemControlOperationResult> SetFlexiChargerThresholdsAsync(byte mode, byte startPercent, byte stopPercent, CancellationToken cancellationToken = default) =>
            Task.FromResult(new SystemControlOperationResult(true, "ok"));
    }

    private sealed class FakePowerModeService : IOemPowerModeService
    {
        public event EventHandler? StateChanged { add { } remove { } }
        public OemPowerModeState? CurrentState => null;
        public bool IsAvailable => false;
        public string StatusMessage => "ok";
        public Task<SystemControlOperationResult> ReadModeAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(new SystemControlOperationResult(true, "ok"));
        public Task<SystemControlOperationResult> SetModeAsync(byte modeIndex, CancellationToken cancellationToken = default) =>
            Task.FromResult(new SystemControlOperationResult(true, "ok"));
    }

    private sealed class FakeDisplayRefreshService : IDisplayRefreshService
    {
        public IReadOnlyList<uint> GetSupportedRefreshRates() => [60u, 165u];
        public uint GetCurrentRefreshRate() => 165u;
        public uint? GetAlternateRefreshRate() => 60u;
        public Task<DisplayControlResult> TogglePrimaryRefreshRateAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(new DisplayControlResult(true, "ok"));
        public Task<DisplayControlResult> SwitchRefreshRateAsync(uint targetRefreshRate, CancellationToken cancellationToken = default) =>
            Task.FromResult(new DisplayControlResult(true, "ok"));
    }

    private sealed class FakeKeyboardService : IKeyboardLightingService
    {
        public event EventHandler? StateChanged { add { } remove { } }
        public KeyboardLightingState CurrentState => KeyboardLightingState.Default;
        public bool IsAvailable => true;
        public string StatusMessage => "ok";
        public Task<SystemControlOperationResult> SetBrightnessAsync(KeyboardBrightnessLevel level, CancellationToken cancellationToken = default) =>
            Task.FromResult(new SystemControlOperationResult(true, "ok"));
        public Task<SystemControlOperationResult> SetRgbColorAsync(byte r, byte g, byte b, bool allZones = true, CancellationToken cancellationToken = default, string? colorName = null) =>
            Task.FromResult(new SystemControlOperationResult(true, "ok"));
        public Task<SystemControlOperationResult> SetEffectAsync(KeyboardLightingEffect effect, CancellationToken cancellationToken = default) =>
            Task.FromResult(new SystemControlOperationResult(true, "ok"));
        public Task<SystemControlOperationResult> ResetToDefaultAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(new SystemControlOperationResult(true, "ok"));
        public Task<SystemControlOperationResult> SetSleepTimerAsync(int seconds, CancellationToken cancellationToken = default) =>
            Task.FromResult(new SystemControlOperationResult(true, "ok"));
        public Task<SystemControlOperationResult> SetBootEffectAsync(bool enabled, CancellationToken cancellationToken = default) =>
            Task.FromResult(new SystemControlOperationResult(true, "ok"));
    }
}
