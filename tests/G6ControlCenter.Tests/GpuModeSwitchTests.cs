using G6ControlCenter.Models;
using G6ControlCenter.Services;
using G6ControlCenter.ViewModels;

namespace G6ControlCenter.Tests;

public sealed class GpuModeSwitchTests
{
    private const int PayloadOffset = 0x22;

    [Fact]
    public void DgpuPowerPacketBuilder_BuildsExact0x22Packets_AndEnforcesStrictAllowlist()
    {
        Assert.Equal((byte)0x22, Clv0001SystemControlPacketBuilder.SetDgpuPowerSubCommand);
        Assert.True(Clv0001SystemControlPacketBuilder.IsAllowedWriteSubCommand(0x22));

        var offPacket = Clv0001SystemControlPacketBuilder.BuildSetDgpuPowerInput(false);
        Assert.Equal(new byte[] { 0x22, 0x00 }, offPacket.AsSpan(PayloadOffset, 2).ToArray());
        Assert.True(Clv0001SystemControlPacketBuilder.IsAllowedWriteInput(4, offPacket));

        var onPacket = Clv0001SystemControlPacketBuilder.BuildSetDgpuPowerInput(true);
        Assert.Equal(new byte[] { 0x22, 0x01 }, onPacket.AsSpan(PayloadOffset, 2).ToArray());
        Assert.True(Clv0001SystemControlPacketBuilder.IsAllowedWriteInput(4, onPacket));

        Assert.Throws<ArgumentOutOfRangeException>(() =>
            Clv0001SystemControlPacketBuilder.BuildWriteSystemCommandInput(0x22, [0x02]));
        Assert.Throws<ArgumentException>(() =>
            Clv0001SystemControlPacketBuilder.BuildWriteSystemCommandInput(0x22, [0x00, 0x01]));

        var badArg = (byte[])onPacket.Clone();
        badArg[PayloadOffset + 1] = 0x02;
        Assert.False(Clv0001SystemControlPacketBuilder.IsAllowedWriteInput(4, badArg));

        var badTrailing = (byte[])offPacket.Clone();
        badTrailing[PayloadOffset + 2] = 0x01;
        Assert.False(Clv0001SystemControlPacketBuilder.IsAllowedWriteInput(4, badTrailing));
    }

    [Fact]
    public async Task DgpuOff_ExecutesInOneClickWithoutUnlockOrHdmiBlock_PausesSmartAuto_AndAudits()
    {
        var callLog = new List<string>();
        var channel = new FakeSystemControlChannel(callLog);
        var nvpcf = new FakeNvpcfController(callLog);
        var monitor = new SequenceDgpuMonitor(DgpuPowerState.HardwareGated);
        var audit = new FakeAuditLog();

        using var vm = CreateVm(
            channel, nvpcf, monitor, audit,
            isElevated: () => true,
            shutdownNvml: () => callLog.Add("NVML:Shutdown"));

        // Leave CpuPowerUnlocked == false to confirm 1-click toggle works without session unlock.
        Assert.False(vm.CpuPowerUnlocked);
        vm.SmartAutoEnabled = true;

        var ok = await vm.SetDgpuEnabledAsync(false);

        Assert.True(ok);
        Assert.Equal(
            ["NVML:Shutdown", "NVPCF:Disable", "CLV0001:0x22=0x00"],
            callLog);
        Assert.True(monitor.InvalidateCount >= 1);
        Assert.DoesNotContain(channel.WrittenSubCommands, sub => sub == Clv0001SystemControlPacketBuilder.SetPowerModeSubCommand);
        Assert.False(vm.SmartAutoEnabled);
        Assert.True(vm.IsDgpuPowerOffActive);
        Assert.False(vm.IsDgpuPowerOnActive);
        Assert.Equal(GpuUiState.HardwareGated, vm.GpuUiState);
        Assert.Equal("dGPU OFF (0W · iGPU only)", vm.DgpuToggleStatus);
        Assert.Contains(audit.Entries, e => e.ControlType == "dGPU Power (0x22)" && e.Action == ControlAction.Confirmed);
    }

    [Fact]
    public async Task DgpuOn_ExecutesInOneClickWithoutUnlock_InvalidatesCache_Reenumerates_AndEnablesNvpcf()
    {
        var callLog = new List<string>();
        var channel = new FakeSystemControlChannel(callLog);
        var nvpcf = new FakeNvpcfController(callLog);
        var monitor = new SequenceDgpuMonitor(DgpuPowerState.AwakeD0);
        var audit = new FakeAuditLog();
        var telemetryRefreshes = 0;

        using var vm = CreateVm(
            channel, nvpcf, monitor, audit,
            isElevated: () => true,
            shutdownNvml: () => callLog.Add("NVML:Shutdown"),
            refreshTelemetry: _ => { telemetryRefreshes++; return Task.CompletedTask; });

        Assert.False(vm.CpuPowerUnlocked);
        var ok = await vm.SetDgpuEnabledAsync(true);

        Assert.True(ok);
        Assert.Equal(
            ["CLV0001:0x22=0x01", "PCIe:Reenumerate", "NVPCF:Enable"],
            callLog);
        Assert.True(monitor.InvalidateCount >= 1);
        Assert.DoesNotContain(channel.WrittenSubCommands, sub => sub == Clv0001SystemControlPacketBuilder.SetPowerModeSubCommand);
        Assert.Equal(1, telemetryRefreshes);
        Assert.Equal("dGPU ON (RTX 4060 ready)", vm.DgpuToggleStatus);
        Assert.Contains(audit.Entries, e => e.ControlType == "dGPU Power (0x22)" && e.Action == ControlAction.Confirmed);
    }

    [Fact]
    public async Task DgpuOn_ConfirmsOnlineFromLiveNvml_AndUpgradesPendingStatusOnLiveSnapshot()
    {
        // Pure cfgmgr32 DN_STARTED fallback check
        Assert.Equal(
            DgpuPowerState.AwakeD0,
            CfgMgr32DgpuPowerStateMonitor.FallbackFromStartedStatus(0x00000008, 0, DgpuPowerState.Unknown));
        Assert.Equal(
            DgpuPowerState.Unknown,
            CfgMgr32DgpuPowerStateMonitor.FallbackFromStartedStatus(0x00000008, CfgMgr32DgpuPowerStateMonitor.CmProbPhantom, DgpuPowerState.Unknown));
        Assert.Equal(
            DgpuPowerState.AsleepD3,
            CfgMgr32DgpuPowerStateMonitor.FallbackFromStartedStatus(0x00000008, 0, DgpuPowerState.AsleepD3));

        // 1. Live NVML probe confirms online even when cfgmgr32 still reports HardwareGated.
        var callLog = new List<string>();
        var channel = new FakeSystemControlChannel(callLog);
        var nvpcf = new FakeNvpcfController(callLog);
        var monitor = new SequenceDgpuMonitor(DgpuPowerState.HardwareGated);
        var audit = new FakeAuditLog();

        using var vm = CreateVm(
            channel, nvpcf, monitor, audit,
            isElevated: () => true,
            probeLiveNvml: () => true);

        var ok = await vm.SetDgpuEnabledAsync(true);
        Assert.True(ok);
        Assert.Equal("dGPU ON (RTX 4060 ready)", vm.DgpuToggleStatus);

        // 2. If TurnOn timed out pending, a subsequent live NVML snapshot immediately upgrades status to ready.
        var pendingLog = new List<string>();
        var pendingChannel = new FakeSystemControlChannel(pendingLog);
        var pendingNvpcf = new FakeNvpcfController(pendingLog);
        var pendingMonitor = new SequenceDgpuMonitor(DgpuPowerState.HardwareGated);
        using var pendingVm = CreateVm(
            pendingChannel, pendingNvpcf, pendingMonitor, new FakeAuditLog(),
            isElevated: () => true,
            probeLiveNvml: () => false);

        Assert.True(await pendingVm.SetDgpuEnabledAsync(true));
        Assert.Equal(Clv0001DgpuPowerControlService.StatusOnPending, pendingVm.DgpuToggleStatus);

        pendingVm.ApplyGpuSnapshot(new GpuSnapshot(
            IsAvailable: true,
            Name: "NVIDIA GeForce RTX 4060 Laptop GPU",
            TemperatureC: 42,
            UtilizationPercent: 5,
            PowerWatts: 12.0,
            MemoryUsedMiB: 256,
            MemoryTotalMiB: 8188,
            GraphicsClockMHz: 210,
            MemoryClockMHz: 405,
            DriverVersion: "566.00",
            StatusMessage: "Online"), DgpuPowerState.HardwareGated);

        Assert.Equal(Clv0001DgpuPowerControlService.StatusOnVerified, pendingVm.DgpuToggleStatus);
        Assert.Equal(GpuUiState.Active, pendingVm.GpuUiState);
    }

    [Fact]
    public async Task DgpuToggle_RequiresElevationOnly_WithZeroWritesWhenNotAdmin()
    {
        var callLog = new List<string>();
        var channel = new FakeSystemControlChannel(callLog);
        var nvpcf = new FakeNvpcfController(callLog);
        var monitor = new SequenceDgpuMonitor(DgpuPowerState.AwakeD0);
        var audit = new FakeAuditLog();

        using var vm = CreateVm(
            channel, nvpcf, monitor, audit,
            isElevated: () => false);

        var ok = await vm.SetDgpuEnabledAsync(false);
        Assert.False(ok);
        Assert.True(vm.DgpuToggleRequiresElevation);
        Assert.Empty(callLog);
        Assert.Empty(channel.WrittenSubCommands);
        Assert.Contains("Administrator", vm.DgpuToggleStatus, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void DgpuToggleStrings_ContainZeroOemModeNames()
    {
        string[] forbiddenModeNames = ["Hybrid", "Eco", "Entertainment", "Power Saving", "Quiet"];
        string[] statusStrings =
        [
            Clv0001DgpuPowerControlService.StatusTurningOff,
            Clv0001DgpuPowerControlService.StatusTurningOn,
            Clv0001DgpuPowerControlService.StatusOffVerified,
            Clv0001DgpuPowerControlService.StatusOffPending,
            Clv0001DgpuPowerControlService.StatusOnVerified,
            Clv0001DgpuPowerControlService.StatusOnPending
        ];

        foreach (var text in statusStrings)
        {
            foreach (var forbidden in forbiddenModeNames)
                Assert.DoesNotContain(forbidden, text, StringComparison.OrdinalIgnoreCase);
        }

        using var vm = new MainViewModel();
        foreach (var forbidden in forbiddenModeNames)
            Assert.DoesNotContain(forbidden, vm.DgpuToggleStatus, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task DgpuOff_TimeoutWaitingForHardwareGate_ReportsHonestPendingStatus()
    {
        var callLog = new List<string>();
        var channel = new FakeSystemControlChannel(callLog);
        var nvpcf = new FakeNvpcfController(callLog);
        var monitor = new SequenceDgpuMonitor(DgpuPowerState.AwakeD0);
        var audit = new FakeAuditLog();

        using var vm = CreateVm(
            channel, nvpcf, monitor, audit,
            isElevated: () => true);

        var ok = await vm.SetDgpuEnabledAsync(false);

        Assert.True(ok);
        Assert.Equal("dGPU OFF command sent, waiting for hardware gate…", vm.DgpuToggleStatus);
        Assert.Contains(audit.Entries, e => e.ControlType == "dGPU Power (0x22)" && e.Action == ControlAction.Applied);
    }

    [Fact]
    public void IgpuTelemetryService_MatchesLuidEngtypesAndFormatsSharedMemory()
    {
        var luid = IgpuTelemetryService.FormatLuidToken(0, 0x0000ABCDu);
        Assert.Equal("luid_0x00000000_0x0000ABCD", luid);

        Assert.True(IgpuTelemetryService.MatchesEngineType(
            "pid_1234_luid_0x00000000_0x0000ABCD_phys_0_eng_0_engtype_3D", luid, "3D"));
        Assert.False(IgpuTelemetryService.MatchesEngineType(
            "pid_1234_luid_0x00000000_0x0000ABCD_phys_0_eng_0_engtype_3DOther", luid, "3D"));
        Assert.True(IgpuTelemetryService.MatchesEngineType(
            "pid_5678_luid_0x00000000_0x0000ABCD_phys_0_eng_2_engtype_VideoDecode", luid, "VideoDecode"));
        Assert.False(IgpuTelemetryService.MatchesEngineType(
            "pid_5678_luid_0x00000000_0x00009999_phys_0_eng_2_engtype_3D", luid, "3D"));

        var engineSamples = new (string, double)[]
        {
            ($"pid_100_{luid}_phys_0_eng_0_engtype_3D", 14.5),
            ($"pid_200_{luid}_phys_0_eng_0_engtype_3D", 22.0),
            ($"pid_300_{luid}_phys_0_eng_2_engtype_VideoDecode", 48.2),
            ($"pid_400_{luid}_phys_0_eng_3_engtype_VideoDecode", 70.0), // Sums > 100 -> clamped to 100
            ("pid_500_luid_0x00000000_0x00009999_phys_0_eng_0_engtype_3D", 99.0), // Different GPU (NVIDIA) ignored
        };
        var memorySamples = new (string, double)[]
        {
            ($"pid_100_{luid}_phys_0", 512.0 * 1024.0 * 1024.0),
            ($"pid_200_{luid}_phys_0", 512.0 * 1024.0 * 1024.0), // Total 1.0 GB
            ("pid_999_luid_0x00000000_0x00009999_phys_0", 4.0 * 1024.0 * 1024.0 * 1024.0),
        };

        var agg = IgpuTelemetryService.AggregatePdhSamples(luid, engineSamples, memorySamples, sharedTotalGiB: 7.8);
        Assert.True(agg.HasAnySample);
        Assert.Equal(36.5, agg.Engine3dPercent!.Value, precision: 2);
        Assert.Equal(100.0, agg.VideoDecodePercent!.Value, precision: 2);
        Assert.Equal(1.0, agg.SharedMemoryUsedGiB!.Value, precision: 2);
        Assert.Equal("1.0 / 7.8 GB", IgpuTelemetryService.FormatSharedMemory(agg.SharedMemoryUsedGiB, agg.SharedMemoryTotalGiB));
        Assert.Equal("1.0 GB", IgpuTelemetryService.FormatSharedMemory(1.0, null));
        Assert.Equal("N/A", IgpuTelemetryService.FormatSharedMemory(null, 7.8));

        Assert.Equal("Active", IgpuTelemetryService.ResolveStatusLabel(isAvailable: true, isDgpuHardwareGated: false));
        Assert.Equal("Primary (iGPU-Only)", IgpuTelemetryService.ResolveStatusLabel(isAvailable: true, isDgpuHardwareGated: true));
        Assert.Equal("Primary (iGPU-Only)", IgpuTelemetryService.ResolveStatusLabel(isAvailable: false, isDgpuHardwareGated: true));
        Assert.Equal("Unavailable", IgpuTelemetryService.ResolveStatusLabel(isAvailable: false, isDgpuHardwareGated: false));
    }

    private static MainViewModel CreateVm(
        IClv0001SystemControlChannel channel,
        INvpcfDeviceController nvpcf,
        IDgpuPowerStateMonitor monitor,
        IControlAuditLog audit,
        Func<bool> isElevated,
        Action? shutdownNvml = null,
        Func<bool>? probeLiveNvml = null,
        Func<CancellationToken, Task>? refreshTelemetry = null) =>
        new(
            new JsonUserPreferencesService(),
            new JsonFanPresetService(auditLog: audit),
            powerOverlayService: new WindowsPowerOverlayService(setOverlayNative: _ => 0, auditLog: audit),
            dgpuDeps: new MainViewModel.DgpuPowerDependencies(
                DgpuPowerMonitor: monitor,
                NvpcfController: nvpcf,
                IsElevated: isElevated,
                ShutdownNvml: shutdownNvml ?? (() => { }),
                ProbeLiveNvml: probeLiveNvml,
                RefreshGpuTelemetryAsync: refreshTelemetry ?? (_ => Task.CompletedTask),
                DelayAsync: (_, _) => Task.CompletedTask,
                AuditLog: audit,
                OffStateStore: new MemoryOffStateStore(),
                StartupProfilePath: Path.Combine(Path.GetTempPath(), $"g6-gpu-test-{Guid.NewGuid():N}.json"),
                DgpuPowerControlService: new Clv0001DgpuPowerControlService(
                    channel,
                    nvpcf,
                    monitor,
                    shutdownNvml ?? (() => { }),
                    audit,
                    probeLiveNvml,
                    (_, _) => Task.CompletedTask,
                    new MemoryOffStateStore())));

    private sealed class MemoryOffStateStore : IDgpuOffStateStore
    {
        public bool IsDisabledByApp { get; set; }
        public void SetDisabledByApp(bool disabled) => IsDisabledByApp = disabled;
    }

    private sealed class FakeSystemControlChannel(List<string> callLog) : IClv0001SystemControlChannel
    {
        public bool HasWriteAccess => true;
        public List<byte> WrittenSubCommands { get; } = [];

        public Clv0001IoctlResult ReadSystemCommand(byte subCommand) =>
            new(Clv0001ProviderStatus.Unavailable, "Not used", null);

        public Clv0001IoctlResult WriteSystemCommand(byte subCommand, ReadOnlySpan<byte> arguments)
        {
            _ = Clv0001SystemControlPacketBuilder.BuildWriteSystemCommandInput(subCommand, arguments);
            WrittenSubCommands.Add(subCommand);
            var argHex = arguments.Length > 0 ? $"0x{arguments[0]:X2}" : "none";
            callLog.Add($"CLV0001:0x{subCommand:X2}={argHex}");
            return new Clv0001IoctlResult(Clv0001ProviderStatus.Available, "OK");
        }
    }

    private sealed class FakeNvpcfController(List<string> callLog) : INvpcfDeviceController
    {
        public bool DisableNvpcf() { callLog.Add("NVPCF:Disable"); return true; }
        public bool EnableNvpcf() { callLog.Add("NVPCF:Enable"); return true; }
        public bool ReenumeratePcieBus() { callLog.Add("PCIe:Reenumerate"); return true; }
    }

    private sealed class SequenceDgpuMonitor : IDgpuPowerStateMonitor
    {
        private readonly DgpuPowerState[] _states;
        private int _index;
        public int InvalidateCount { get; private set; }

        public SequenceDgpuMonitor(params DgpuPowerState[] states) =>
            _states = states.Length > 0 ? states : [DgpuPowerState.Unknown];

        public void InvalidateCache() => InvalidateCount++;

        public DgpuPowerState QueryPowerState()
        {
            var value = _states[Math.Min(_index, _states.Length - 1)];
            _index++;
            return value;
        }
    }

    private sealed class FakeAuditLog : IControlAuditLog
    {
        public List<ControlAuditEntry> Entries { get; } = [];
        public string FilePath => "memory://control-audit.log";
        public void Write(ControlAuditEntry entry) => Entries.Add(entry);
        public IReadOnlyList<string> ReadRecent(int count) =>
            Entries.TakeLast(count).Select(FileControlAuditLog.Format).ToArray();
    }
}
