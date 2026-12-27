using System.IO;
using G6ControlCenter.Models;
using G6ControlCenter.Services;
using G6ControlCenter.UI;
using G6ControlCenter.ViewModels;

namespace G6ControlCenter.Tests;

public sealed class V300UiStateTests
{
    [Fact]
    public void SmartAuto_HeroStateAndManualProfileOverride_UpdateCleanly()
    {
        using var vm = new MainViewModel();

        // Starts OFF in safe mode
        Assert.False(vm.IsSmartAutoActive);
        Assert.Equal("Off", vm.SmartAutoAccentState);
        Assert.Equal("OFF", vm.SmartAutoBadgeText);
        Assert.Null(vm.ActiveMasterProfile);

        // Toggle Smart Auto ON -> Emerald/Cyan active state, clears manual profile highlight
        vm.SmartAutoEnabled = true;
        Assert.True(vm.IsSmartAutoActive);
        Assert.Equal("Active", vm.SmartAutoAccentState);
        Assert.Equal("ON", vm.SmartAutoBadgeText);
        Assert.False(vm.IsStudyActive);
        Assert.False(vm.IsGamingActive);

        // Manual override pauses Smart Auto cleanly
        vm.PauseSmartAutoForManualOverride();
        Assert.False(vm.IsSmartAutoActive);
        Assert.Equal("Off", vm.SmartAutoAccentState);
        Assert.Equal("Paused · Manual Override", vm.SmartAutoTriggerText);
        Assert.Equal("Smart Auto paused (manual override)", vm.SmartAutoStatus);
    }

    [Fact]
    public void Optimizer_CustomAppListPersistsAndRejectsProtectedProcesses()
    {
        var tempPath = Path.Combine(Path.GetTempPath(), "G6ControlCenter.Tests", $"{Guid.NewGuid():N}-optimizer.json");
        try
        {
            var configService = new JsonOptimizerConfigService(tempPath);
            var fakeService = new FakeOptimizerService();
            using var vm = new OptimizerViewModel(fakeService, () => true, configService);
            vm.RefreshSummary(includeProcessScan: true);

            // Reject protected Windows/driver processes
            Assert.False(vm.AddCustomBoostApp("explorer.exe"));
            Assert.False(vm.AddCustomBoostApp("dwm"));
            Assert.False(vm.AddCustomBoostApp("csrss"));
            Assert.Contains("protected", vm.StatusMessage, StringComparison.OrdinalIgnoreCase);

            // Add custom non-essential app & persist
            Assert.True(vm.AddCustomBoostApp("slack.exe"));
            var added = vm.BoostableApps.SingleOrDefault(a => a.ProcessName == "slack");
            Assert.NotNull(added);
            Assert.True(added!.IsCustom);
            Assert.True(added.IsSelected);

            // Uncheck an app & verify round-trip persistence on reload
            added.IsSelected = false;
            using var reloaded = new OptimizerViewModel(fakeService, () => true, configService);
            var reloadedSlack = reloaded.BoostableApps.SingleOrDefault(a => a.ProcessName == "slack");
            Assert.NotNull(reloadedSlack);
            Assert.True(reloadedSlack!.IsCustom);
            Assert.False(reloadedSlack.IsSelected);
        }
        finally
        {
            if (File.Exists(tempPath)) File.Delete(tempPath);
        }
    }

    [Fact]
    public void Optimizer_UpdatesLiveRunningMemoryStatusPerApp()
    {
        var tempPath = Path.Combine(Path.GetTempPath(), "G6ControlCenter.Tests", $"{Guid.NewGuid():N}-optimizer.json");
        try
        {
            var configService = new JsonOptimizerConfigService(tempPath);
            var fakeService = new FakeOptimizerService
            {
                RunningApps = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase)
                {
                    ["chrome"] = 842.4,
                    ["discord"] = 310.1
                }
            };
            using var vm = new OptimizerViewModel(fakeService, () => true, configService);
            vm.RefreshSummary(includeProcessScan: true);

            var chrome = vm.BoostableApps.Single(a => a.ProcessName == "chrome");
            var edge = vm.BoostableApps.Single(a => a.ProcessName == "msedge");

            Assert.True(chrome.IsRunning);
            Assert.Equal("Running (842 MB)", chrome.StatusLabel);
            Assert.False(edge.IsRunning);
            Assert.Equal("Idle", edge.StatusLabel);
        }
        finally
        {
            if (File.Exists(tempPath)) File.Delete(tempPath);
        }
    }

    [Fact]
    public async Task Optimizer_SetsRamCleanBannerAfterCleaning()
    {
        var tempPath = Path.Combine(Path.GetTempPath(), "G6ControlCenter.Tests", $"{Guid.NewGuid():N}-optimizer.json");
        try
        {
            var configService = new JsonOptimizerConfigService(tempPath);
            var fakeService = new FakeOptimizerService();
            using var vm = new OptimizerViewModel(fakeService, () => true, configService);
            vm.RefreshSummary(includeProcessScan: true);

            Assert.False(vm.HasRamCleanResult);
            var result = await vm.CleanRamAsync();
            Assert.NotNull(result);
            Assert.True(vm.HasRamCleanResult);
            Assert.Equal("Freed 512 MB across 14 processes (32 protected skipped).", vm.LastRamCleanMessage);
        }
        finally
        {
            if (File.Exists(tempPath)) File.Delete(tempPath);
        }
    }

    private sealed class FakeOptimizerService : ISystemOptimizerService
    {
        public event EventHandler? StateChanged { add { } remove { } }
        public bool IsGamingBoostActive => false;
        public int BoostedProcessCount => 0;
        public string StatusMessage => "ok";
        public string DiagnosticSummary => "Normal";
        public IReadOnlyDictionary<string, double> RunningApps { get; set; } = new Dictionary<string, double>();

        public RamSummary GetRamSummary(bool includeProcessCount = true) => new(16384, 8192, 8192, 4096, 50, 50, 25, includeProcessCount ? 18 : 0);
        public IReadOnlyDictionary<string, double> GetRunningAppMemoryMB() => RunningApps;
        public Task<RamCleanResult> CleanRamAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(new RamCleanResult(true, 14, 32, 512, "Freed 512 MB across 14 processes (32 protected skipped)."));
        public Task<GamingBoostResult> ActivateGamingBoostAsync(IEnumerable<string> selectedAppProcessNames, CancellationToken cancellationToken = default) =>
            Task.FromResult(new GamingBoostResult(true, true, 2, 0, "Ultimate Performance", "Boost ON"));
        public Task<GamingBoostResult> RestoreNormalModeAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(new GamingBoostResult(true, false, 0, 2, "Balanced", "Normal"));
        public Task<GamingBoostResult> AutoRevertOnShutdownAsync(CancellationToken cancellationToken = default) =>
            RestoreNormalModeAsync(cancellationToken);
    }
}
