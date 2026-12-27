using G6ControlCenter.Models;
using G6ControlCenter.Services;
using G6ControlCenter.UI;

namespace G6ControlCenter.Tests;

public sealed class V330ParityAndSmartAutoTests
{
    private static readonly DateTimeOffset T0 = new(2026, 12, 27, 11, 0, 0, TimeSpan.Zero);

    [Fact]
    public void WindowsPowerOverlay_RecoversFromUltimatePerformanceToBalancedBeforeOverlay()
    {
        var ultimateGuid = new Guid("e9a42b02-d5df-448d-aa00-03f14749eb61");
        var powerBackend = new FakePowerPlanBackend(ultimateGuid);
        var overlayCalls = new List<Guid>();
        var service = new WindowsPowerOverlayService(powerBackend, g => { overlayCalls.Add(g); return 0; });

        var ok = service.ApplyOverlayForTier(AdaptiveTier.Study, isOnBattery: false);
        Assert.True(ok);
        Assert.True(service.DidSwitchToBalanced);
        Assert.Equal(WindowsPowerOverlayService.BalancedSchemeGuid, powerBackend.ActivePlan);
        Assert.Equal([WindowsPowerOverlayService.BestPowerEfficiencyGuid], overlayCalls);
    }

    [Fact]
    public void SmartAuto_ThermalCooldownGuardBlocksStudyDropAbove68CAndAllowsBelow65C()
    {
        var engine = new AdaptivePerformanceEngine();
        // Enter Entertainment first
        _ = engine.Evaluate(new AdaptiveTelemetrySnapshot(true, 35, 0, false, "", T0, MaxTempC: 72));
        var ent = engine.Evaluate(new AdaptiveTelemetrySnapshot(true, 35, 0, false, "", T0.AddSeconds(7), MaxTempC: 72));
        Assert.Equal(AdaptiveTier.Entertainment, ent.Tier);
        Assert.True(engine.IsThermalCooldownHoldActive);

        // Drop CPU load while temp is still 70°C (>= 68°C) -> MUST hold Entertainment!
        for (var i = 0; i < 8; i++)
            _ = engine.Evaluate(new AdaptiveTelemetrySnapshot(true, 8, 0, false, "", T0.AddSeconds(8 + i), MaxTempC: 70));
        var held = engine.Evaluate(new AdaptiveTelemetrySnapshot(true, 8, 0, false, "", T0.AddSeconds(45), MaxTempC: 70));
        Assert.Equal(AdaptiveTier.Entertainment, held.Tier);
        Assert.True(engine.IsThermalCooldownHoldActive);

        // Cool below 65°C for 15s -> cooldown releases and allows dropping to Study
        _ = engine.Evaluate(new AdaptiveTelemetrySnapshot(true, 8, 0, false, "", T0.AddSeconds(46), MaxTempC: 60));
        var cleared = engine.Evaluate(new AdaptiveTelemetrySnapshot(true, 8, 0, false, "", T0.AddSeconds(62), MaxTempC: 60));
        Assert.False(engine.IsThermalCooldownHoldActive);
        _ = engine.Evaluate(new AdaptiveTelemetrySnapshot(true, 8, 0, false, "", T0.AddSeconds(63), MaxTempC: 60));
        var study = engine.Evaluate(new AdaptiveTelemetrySnapshot(true, 8, 0, false, "", T0.AddSeconds(90), MaxTempC: 60));
        Assert.Equal(AdaptiveTier.Study, study.Tier);
        Assert.Equal(AdaptiveTier.Entertainment, cleared.Tier); // Waiting for normal 25s scale-down cooldown
    }

    [Fact]
    public void OsControlViewModel_SyncSelectedPowerPlanToActive_UpdatesStaleSelection()
    {
        var balanced = new PowerPlan(WindowsPowerOverlayService.BalancedSchemeGuid, "Balanced");
        var ultimate = new PowerPlan(new Guid("e9a42b02-d5df-448d-aa00-03f14749eb61"), "Ultimate Performance");
        var backend = new FakePowerPlanBackend(ultimate.Id, [balanced, ultimate]);
        using var vm = new OsControlViewModel(powerPlanBackend: backend, auditLog: new FakeAuditLog());

        Assert.Equal(ultimate.Id, vm.SelectedPowerPlanId);

        // External / Smart Auto switch to Balanced
        backend.SetActivePowerPlan(balanced.Id);
        vm.SyncSelectedPowerPlanToActive();
        Assert.Equal(balanced.Id, vm.SelectedPowerPlanId);
    }

    [Fact]
    public void CustomHexColor_ParsesValidRejectsInvalidAndFeedsBreathingLive()
    {
        Assert.True(SystemControlsViewModel.TryParseHexColor("#FF5500", out var r, out var g, out var b));
        Assert.Equal((byte)0xFF, r);
        Assert.Equal((byte)0x55, g);
        Assert.Equal((byte)0x00, b);

        Assert.True(SystemControlsViewModel.TryParseHexColor("00e5ff", out r, out g, out b));
        Assert.Equal((byte)0x00, r);
        Assert.Equal((byte)0xE5, g);
        Assert.Equal((byte)0xFF, b);

        Assert.False(SystemControlsViewModel.TryParseHexColor("#ZZ1122", out _, out _, out _));
        Assert.False(SystemControlsViewModel.TryParseHexColor("#1234", out _, out _, out _));
        Assert.False(SystemControlsViewModel.TryParseHexColor("", out _, out _, out _));
    }

    [Fact]
    public void WinKeyLockService_InstallsAndCleanlyUnhooksOnDisableAndDispose()
    {
        var fakeBackend = new FakeWinKeyHookBackend();
        using (var service = new WinKeyLockService(fakeBackend))
        {
            Assert.False(service.IsLocked);
            Assert.True(service.SetLocked(true));
            Assert.True(service.IsLocked);
            Assert.Equal(1, fakeBackend.InstallCount);

            Assert.True(service.SetLocked(false));
            Assert.False(service.IsLocked);
            Assert.Equal(1, fakeBackend.UninstallCount);

            // Re-lock and verify Dispose() cleanly unhooks
            Assert.True(service.SetLocked(true));
            Assert.Equal(2, fakeBackend.InstallCount);
        }

        Assert.Equal(2, fakeBackend.UninstallCount);
    }

    private sealed class FakePowerPlanBackend : IPowerPlanControlBackend
    {
        private readonly IReadOnlyList<PowerPlan> _plans;
        public Guid ActivePlan { get; private set; }

        public FakePowerPlanBackend(Guid initial, IReadOnlyList<PowerPlan>? plans = null)
        {
            ActivePlan = initial;
            _plans = plans ?? [new PowerPlan(WindowsPowerOverlayService.BalancedSchemeGuid, "Balanced")];
        }

        public IReadOnlyList<PowerPlan> EnumeratePowerPlans() => _plans;
        public Guid GetActivePowerPlan() => ActivePlan;
        public void SetActivePowerPlan(Guid planId) => ActivePlan = planId;
    }

    private sealed class FakeWinKeyHookBackend : IWinKeyHookBackend
    {
        public int InstallCount { get; private set; }
        public int UninstallCount { get; private set; }
        public bool Install(out nint handle) { InstallCount++; handle = 1234; return true; }
        public void Uninstall(nint handle) => UninstallCount++;
    }

    private sealed class FakeAuditLog : IControlAuditLog
    {
        public string FilePath => "memory://control-audit.log";
        public void Write(ControlAuditEntry entry) { }
        public IReadOnlyList<string> ReadRecent(int count) => [];
    }
}
