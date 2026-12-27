using System.IO;
using G6ControlCenter.Models;
using G6ControlCenter.Security;
using G6ControlCenter.Services;
using G6ControlCenter.ViewModels;

namespace G6ControlCenter.Tests;

public sealed class SecurityAndHelpCenterTests : IDisposable
{
    private readonly string _tempDir;

    public SecurityAndHelpCenterTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), "G6ControlCenter.SecurityTests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempDir);
    }

    [Fact]
    public void CodebaseAndCsproj_ContainZeroLibreHardwareMonitorOrWinRing0DriverReferences()
    {
        var repoRoot = FindRepoRoot();
        var projectDir = Path.Combine(repoRoot, "src", "G6ControlCenter");
        var csprojPath = Path.Combine(projectDir, "G6ControlCenter.csproj");
        var csproj = File.ReadAllText(csprojPath);

        Assert.DoesNotContain("LibreHardwareMonitor", csproj, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("WinRing0", csproj, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("HidSharp", csproj, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("WebView2", csproj, StringComparison.OrdinalIgnoreCase);

        var sourceFiles = Directory.EnumerateFiles(projectDir, "*.*", SearchOption.AllDirectories)
            .Where(path =>
                !path.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}", StringComparison.OrdinalIgnoreCase) &&
                !path.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}", StringComparison.OrdinalIgnoreCase) &&
                (path.EndsWith(".cs", StringComparison.OrdinalIgnoreCase) || path.EndsWith(".xaml", StringComparison.OrdinalIgnoreCase)));

        foreach (var file in sourceFiles)
        {
            var content = File.ReadAllText(file);
            Assert.DoesNotContain("LibreHardwareMonitor", content, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("WinRing0.sys", content, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("WinRing0.dll", content, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("WinRing0x64", content, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("HidSharp", content, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("DropShadowEffect", content, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("WebView2", content, StringComparison.OrdinalIgnoreCase);
        }
    }

    [Theory]
    [InlineData("obs64.exe", true)]
    [InlineData("cs2", true)]
    [InlineData("valorant-win64-shipping.exe", true)]
    [InlineData("Adobe Premiere Pro", true)]
    [InlineData("cmd.exe /c whoami", false)]
    [InlineData("../evil", false)]
    [InlineData(@"..\evil.exe", false)]
    [InlineData("calc.exe & powershell.exe", false)]
    [InlineData("proc;rm", false)]
    [InlineData("proc|cat", false)]
    [InlineData("\"quoted.exe\"", false)]
    [InlineData("", false)]
    [InlineData("   ", false)]
    public void ConfigValidator_IsValidProcessName_EnforcesStrictAllowlist(string name, bool expected)
    {
        Assert.Equal(expected, ConfigValidator.IsValidProcessName(name));
    }

    [Fact]
    public void ConfigValidator_IsValidProcessName_RejectsOversizedNames()
    {
        var valid64 = new string('a', 64);
        var invalid65 = new string('a', 65);

        Assert.True(ConfigValidator.IsValidProcessName(valid64));
        Assert.False(ConfigValidator.IsValidProcessName(invalid65));
    }

    [Fact]
    public void ConfigValidator_ClampsTamperedHardwareBoundsToSafeEnvelope()
    {
        var (pl1, pl2, pl4) = ConfigValidator.ClampCpuPowerLimits(500, 300, 500, out var cpuClamped);
        Assert.True(cpuClamped);
        Assert.Equal(Clv0001CpuPowerPacketBuilder.MaxPl1Watts, pl1);
        Assert.Equal(Clv0001CpuPowerPacketBuilder.MaxPl2Watts, pl2);
        Assert.Equal(Clv0001CpuPowerPacketBuilder.MaxPl4Watts, pl4);

        var (lowPl1, lowPl2, lowPl4) = ConfigValidator.ClampCpuPowerLimits(1, 5, 10, out var lowClamped);
        Assert.True(lowClamped);
        Assert.Equal(Clv0001CpuPowerPacketBuilder.MinPl1Watts, lowPl1);
        Assert.Equal(lowPl1, lowPl2);
        Assert.Equal(lowPl2, lowPl4);

        var tamperedCurve = new FanCurveProfile(45, 28, 60, 10, 95, 0, 100, 100);
        var safeCurve = ConfigValidator.ClampFanCurve(tamperedCurve, anchor: FanCurveProfile.Default, out var curveClamped);
        Assert.True(curveClamped);
        Assert.InRange(safeCurve.T2, safeCurve.T1 + 5, 90);
        Assert.InRange(safeCurve.D2, 40, 100);
        Assert.Equal(100, safeCurve.T3);
        Assert.Equal(100, safeCurve.D3);
        Assert.True(Clv0001FanControlPacketBuilder.ValidateCurve(safeCurve, out _));

        var (start, stop) = ConfigValidator.ClampBatteryThresholds(5, 10, out var batteryClamped);
        Assert.True(batteryClamped);
        Assert.True(Clv0001SystemControlPacketBuilder.ValidateBatteryThresholds(start, stop, out _));

        var safeGpuCap = ConfigValidator.ClampGpuClockCap(9000, out var gpuClamped);
        Assert.True(gpuClamped);
        Assert.Equal(NvmlGpuTuningService.MaxClockLockMHz, safeGpuCap);
    }

    [Fact]
    public async Task ConfigLoaders_RejectOversizedAndSanitizeTamperedJsonWithAuditWarnings()
    {
        var audit = new CapturingAuditLog();

        // 1. SmartAuto tampered config
        var smartPath = Path.Combine(_tempDir, "smart-auto.json");
        File.WriteAllText(smartPath, """
            {
              "AutoSwitchRefreshOnPowerChange": true,
              "GamingGpuCapMHz": 9999,
              "CustomGameProcesses": ["cs2.exe", "cmd.exe /c calc", "../evil"],
              "CustomEditingProcesses": ["obs64.exe", "bad;app"]
            }
            """);
        var smartService = new JsonSmartAutoConfigService(smartPath, audit);
        var smartConfig = smartService.Load();
        Assert.Equal(NvmlGpuTuningService.MaxClockLockMHz, smartConfig.GamingGpuCapMHz);
        Assert.Equal(["cs2.exe"], smartConfig.CustomGameProcesses);
        Assert.Equal(["obs64.exe"], smartConfig.CustomEditingProcesses);
        Assert.Contains(audit.Entries, e => e.ControlType.Contains("smart-auto.json", StringComparison.Ordinal));

        // 2. Optimizer oversized config (> 256 KB)
        var optPath = Path.Combine(_tempDir, "optimizer.json");
        File.WriteAllText(optPath, new string(' ', (int)ConfigValidator.MaxConfigFileBytes + 128));
        var optService = new JsonOptimizerConfigService(optPath, audit);
        var optConfig = optService.Load();
        Assert.Empty(optConfig.CustomBoostApps);
        Assert.Contains(audit.Entries, e => e.ResultDetail.Contains("256 KB", StringComparison.Ordinal));

        // 3. Fan presets tampered curve (0% duty at 95C)
        var presetsPath = Path.Combine(_tempDir, "presets.json");
        File.WriteAllText(presetsPath, """
            [
              {
                "Id": "tampered-1",
                "Name": "Tampered",
                "IsBuiltIn": false,
                "Mode": "Custom",
                "IncrementPercent": 999,
                "CpuCurve": { "T0": 45, "D0": 28, "T1": 60, "D1": 10, "T2": 95, "D2": 0, "T3": 100, "D3": 100 },
                "GpuCurve": { "T0": 45, "D0": 28, "T1": 60, "D1": 30, "T2": 80, "D2": 60, "T3": 100, "D3": 100 }
              }
            ]
            """);
        var presetService = new JsonFanPresetService(presetsPath, audit);
        var presets = await presetService.LoadAsync();
        var loaded = Assert.Single(presets, p => p.Id == "tampered-1");
        Assert.Equal(100, loaded.IncrementPercent);
        Assert.True(loaded.CpuCurve.T2 <= 90);
        Assert.True(loaded.CpuCurve.D2 >= 40);
        Assert.True(Clv0001FanControlPacketBuilder.ValidateCurve(loaded.CpuCurve, out _));
        Assert.Contains(audit.Entries, e => e.ControlType.Contains("presets.json", StringComparison.Ordinal));
    }

    [Fact]
    public void LogSanitizer_RedactsUserPathsAndMachineName()
    {
        var raw = $@"Presets path: C:\Users\SomeUser\AppData\Local\G6ControlCenter\presets.json
Host: {Environment.MachineName}
Forward: C:/Users/AnotherPerson/Logs/startup.log";

        var sanitized = LogSanitizer.SanitizeForPublicSupport(raw);

        Assert.DoesNotContain("SomeUser", sanitized, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("AnotherPerson", sanitized, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(Environment.MachineName, sanitized, StringComparison.OrdinalIgnoreCase);
        Assert.Contains(@"C:\Users\<REDACTED>\AppData\Local\G6ControlCenter\presets.json", sanitized, StringComparison.Ordinal);
        Assert.Contains("C:/Users/<REDACTED>/Logs/startup.log", sanitized, StringComparison.Ordinal);
        Assert.Contains("Host: <REDACTED>", sanitized, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("https://github.com/shadowcode12/G6-Control-Center", true)]
    [InlineData("https://github.com/shadowcode12/G6-Control-Center/issues", true)]
    [InlineData("https://github.com/shadowcode12/G6-Control-Center/releases", true)]
    [InlineData("http://github.com/shadowcode12/G6-Control-Center/issues", false)]
    [InlineData("file:///C:/Windows/System32/cmd.exe", false)]
    [InlineData("cmd.exe /c whoami", false)]
    [InlineData("https://evil.example.com/phish", false)]
    [InlineData("https://github.com/shadowcode12/G6-Control-Center/issues & calc", false)]
    [InlineData("https://github.com/other/repo", false)]
    [InlineData("", false)]
    public void NativeSecurityBootstrap_IsAllowedHttpsUrl_ValidatesHardcodedAllowlist(string url, bool expected)
    {
        Assert.Equal(expected, NativeSecurityBootstrap.IsAllowedHttpsUrl(url));
    }

    [Fact]
    public async Task HelpCenterViewModel_FiltersFaq_SanitizesReport_BlocksBadUrls_AndRunsEmergencyReset()
    {
        var resetCalled = false;
        var copiedText = string.Empty;
        var openedUrls = new List<string>();

        var vm = new HelpCenterViewModel(
            emergencyResetAction: () =>
            {
                resetCalled = true;
                return Task.FromResult("Reset complete · 6 sections locked.");
            },
            rawSupportReportProvider: () => $@"Log: C:\Users\TestUser\AppData\Local\G6ControlCenter\Logs · Host={Environment.MachineName}",
            copyToClipboard: text => copiedText = text,
            openExternalUrl: url => openedUrls.Add(url),
            isSafeDllSearchEnforcedProvider: () => true);

        Assert.Equal(7, vm.FilteredFaqItems.Count);
        Assert.Contains(vm.SecurityBadges, b => b.Value.Contains("Zero WinRing0", StringComparison.Ordinal));
        Assert.Contains(vm.SecurityBadges, b => b.Value.Contains("Locked to System32", StringComparison.Ordinal));

        // Case-insensitive search
        vm.SearchQuery = "ADMIN";
        Assert.Single(vm.FilteredFaqItems);
        Assert.Contains("Admin", vm.FilteredFaqItems[0].Question, StringComparison.OrdinalIgnoreCase);

        vm.SearchQuery = "zzzz-no-match";
        Assert.Empty(vm.FilteredFaqItems);
        Assert.True(vm.ShowNoFaqResults);

        vm.SearchQuery = string.Empty;
        Assert.Equal(7, vm.FilteredFaqItems.Count);

        // Sanitized report copy
        vm.CopySanitizedSupportReport();
        Assert.DoesNotContain("TestUser", copiedText, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(Environment.MachineName, copiedText, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("<REDACTED>", copiedText, StringComparison.Ordinal);

        // URL validator gating
        Assert.False(vm.OpenAllowedUrl("file:///C:/Windows/win.ini"));
        Assert.False(vm.OpenAllowedUrl("http://github.com/shadowcode12/G6-Control-Center"));
        Assert.Empty(openedUrls);
        Assert.True(vm.OpenAllowedUrl(NativeSecurityBootstrap.IssuesUrl));
        Assert.Equal([NativeSecurityBootstrap.IssuesUrl], openedUrls);

        // Emergency reset invocation
        var status = await vm.ExecuteEmergencyResetAsync();
        Assert.True(resetCalled);
        Assert.Equal("Reset complete · 6 sections locked.", status);
    }

    private static string FindRepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            if (File.Exists(Path.Combine(dir.FullName, "G6ControlCenter.sln")) ||
                Directory.Exists(Path.Combine(dir.FullName, "src", "G6ControlCenter")))
                return dir.FullName;
            dir = dir.Parent;
        }

        throw new DirectoryNotFoundException("Could not locate repository root.");
    }

    public void Dispose()
    {
        if (Directory.Exists(_tempDir))
            Directory.Delete(_tempDir, recursive: true);
    }

    private sealed class CapturingAuditLog : IControlAuditLog
    {
        public List<ControlAuditEntry> Entries { get; } = [];
        public string FilePath => "memory://audit";
        public void Write(ControlAuditEntry entry) => Entries.Add(entry);
        public IReadOnlyList<string> ReadRecent(int count) => Entries.TakeLast(count).Select(FileControlAuditLog.Format).ToArray();
    }
}
