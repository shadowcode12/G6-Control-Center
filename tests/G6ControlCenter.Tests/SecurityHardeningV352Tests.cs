using System.Diagnostics;
using System.IO;
using G6ControlCenter.Models;
using G6ControlCenter.Security;
using G6ControlCenter.Services;

namespace G6ControlCenter.Tests;

public sealed class SecurityHardeningV352Tests
{
    private static string CreateTempDir()
    {
        var dir = Path.Combine(Path.GetTempPath(), $"g6cc-v352-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        return dir;
    }

    private static void TryDeleteDir(string dir)
    {
        try
        {
            if (Directory.Exists(dir))
                Directory.Delete(dir, recursive: true);
        }
        catch
        {
            // Best-effort temp cleanup.
        }
    }

    [Fact]
    public void H1_M2_ConfigValidatorAndUserPreferences_UseSafeLocalFileGuard()
    {
        var dir = CreateTempDir();
        try
        {
            var validPath = Path.Combine(dir, "config.json");
            SafeLocalFileGuard.SafeWriteAllTextAtomic(validPath, """{"ok":true}""");
            Assert.True(ConfigValidator.TryReadSafeJsonText(validPath, out var json, out var err));
            Assert.Null(err);
            Assert.Equal("""{"ok":true}""", json);

            // Replace atomically.
            SafeLocalFileGuard.SafeWriteAllTextAtomic(validPath, """{"ok":false}""");
            Assert.True(ConfigValidator.TryReadSafeJsonText(validPath, out var replaced, out _));
            Assert.Equal("""{"ok":false}""", replaced);

            // Oversized config is rejected.
            var oversizedPath = Path.Combine(dir, "huge.json");
            File.WriteAllText(oversizedPath, new string('a', (int)ConfigValidator.MaxConfigFileBytes + 16));
            Assert.False(ConfigValidator.TryReadSafeJsonText(oversizedPath, out _, out var sizeErr));
            Assert.NotNull(sizeErr);

            // Missing path is not treated as a reparse point and SafeDeleteIfExists is a no-op.
            var missingPath = Path.Combine(dir, "does-not-exist.json");
            Assert.False(SafeLocalFileGuard.HasReparsePoint(missingPath));
            SafeLocalFileGuard.SafeDeleteIfExists(missingPath);

            // SafeDeleteIfExists deletes normal files cleanly.
            SafeLocalFileGuard.SafeDeleteIfExists(validPath);
            Assert.False(File.Exists(validPath));

            // UserPreferencesService round-trips through SafeLocalFileGuard.
            var prefsPath = Path.Combine(dir, "settings.json");
            var prefsService = new JsonUserPreferencesService(prefsPath);
            prefsService.Save(new UserPreferences { MinimizeToTrayOnClose = false, PauseKeyboardEffectsOnBattery = true });
            var reloaded = new JsonUserPreferencesService(prefsPath).Load();
            Assert.False(reloaded.MinimizeToTrayOnClose);
            Assert.True(reloaded.PauseKeyboardEffectsOnBattery);
        }
        finally
        {
            TryDeleteDir(dir);
        }
    }

    [Fact]
    public void H2_StartupTaskXmlPath_LivesUnderProtectedProgramDataNotTemp()
    {
        var xmlPath = WindowsStartupRegistration.BuildTaskXmlTempPath();
        var protectedDir = Path.TrimEndingDirectorySeparator(SafeLocalFileGuard.ProtectedProgramDataDirectory)
                           + Path.DirectorySeparatorChar;
        var tempDir = Path.TrimEndingDirectorySeparator(Path.GetTempPath())
                      + Path.DirectorySeparatorChar;

        Assert.StartsWith(protectedDir, Path.GetFullPath(xmlPath), StringComparison.OrdinalIgnoreCase);
        Assert.False(
            Path.GetFullPath(xmlPath).StartsWith(tempDir, StringComparison.OrdinalIgnoreCase),
            $"Task XML path must not reside in %TEMP%: {xmlPath}");
        Assert.EndsWith(".xml", xmlPath, StringComparison.OrdinalIgnoreCase);

        var other = WindowsStartupRegistration.BuildTaskXmlTempPath();
        Assert.NotEqual(xmlPath, other);
    }

    [Fact]
    public void H2_SafeWriteAllTextAtomic_PreservesUtf16BomForSchtasksAndOmitsBomForDefaultUtf8()
    {
        var dir = CreateTempDir();
        try
        {
            var unicodePath = Path.Combine(dir, "task.xml");
            const string xml = """<?xml version="1.0" encoding="UTF-16"?><Task />""";
            SafeLocalFileGuard.SafeWriteAllTextAtomic(unicodePath, xml, System.Text.Encoding.Unicode);
            var unicodeBytes = File.ReadAllBytes(unicodePath);
            Assert.True(unicodeBytes.Length >= 2);
            Assert.Equal((byte)0xFF, unicodeBytes[0]);
            Assert.Equal((byte)0xFE, unicodeBytes[1]);
            Assert.Equal(xml, File.ReadAllText(unicodePath, System.Text.Encoding.Unicode));

            var utf8Path = Path.Combine(dir, "config.json");
            SafeLocalFileGuard.SafeWriteAllTextAtomic(utf8Path, "{}");
            var utf8Bytes = File.ReadAllBytes(utf8Path);
            Assert.Equal([(byte)'{', (byte)'}'], utf8Bytes);
        }
        finally
        {
            TryDeleteDir(dir);
        }
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    public void M1_SetPowerMode_AllowsModes0Through3(byte mode)
    {
        var input = Clv0001SystemControlPacketBuilder.BuildSetPowerModeInput(mode);
        Assert.True(Clv0001SystemControlPacketBuilder.IsAllowedWriteInput(
            Clv0001SystemControlPacketBuilder.SystemControlCommandId, input));
    }

    [Theory]
    [InlineData(4)]
    [InlineData(5)]
    [InlineData(0xFF)]
    public void M1_SetPowerMode_RejectsOutOfRangeModes(byte mode)
    {
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            Clv0001SystemControlPacketBuilder.BuildSetPowerModeInput(mode));
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            Clv0001SystemControlPacketBuilder.BuildWriteSystemCommandInput(
                Clv0001SystemControlPacketBuilder.SetPowerModeSubCommand, [mode]));

        // Construct a tampered raw packet directly and verify IsAllowedWriteInput rejects it.
        var tampered = Clv0001SystemControlPacketBuilder.BuildSetPowerModeInput(0);
        tampered[0x22 + 1] = mode;
        Assert.False(Clv0001SystemControlPacketBuilder.IsAllowedWriteInput(
            Clv0001SystemControlPacketBuilder.SystemControlCommandId, tampered));
    }

    [Fact]
    public void M1_SetPowerMode_RejectsNonZeroTrailingByte()
    {
        var tampered = Clv0001SystemControlPacketBuilder.BuildSetPowerModeInput(1);
        tampered[0x22 + 2] = 0x01;
        Assert.False(Clv0001SystemControlPacketBuilder.IsAllowedWriteInput(
            Clv0001SystemControlPacketBuilder.SystemControlCommandId, tampered));
    }

    [Fact]
    public void M3_DgpuPowerControlService_ClearOffStateMarkerClearsMemoryAndStore()
    {
        var store = new FakeDgpuOffStateStore(initial: true);
        var audit = new FakeAuditLog();
        var service = new Clv0001DgpuPowerControlService(
            new FakeSystemControlChannel(),
            new FakeNvpcfController(),
            new FakeDgpuPowerStateMonitor(DgpuPowerState.AwakeD0),
            shutdownNvml: static () => { },
            audit,
            delayAsync: static (_, _) => Task.CompletedTask,
            offStateStore: store);

        Assert.True(service.IsDisabledByApp);
        service.ClearOffStateMarker();
        Assert.False(service.IsDisabledByApp);
        Assert.False(store.IsDisabledByApp);
    }

    [Fact]
    public void M4_WriteRecoveryDgpuOn_DeniesWhenAppDidNotDisableDgpu()
    {
        var store = new FakeDgpuOffStateStore(initial: false);
        using var provider = new Clv0001ReadOnlyTelemetryProvider(
            dgpuOffStateStore: store,
            writeBlockReasonOverride: static () => "Blocked test model");

        var result = ((IClv0001SystemControlChannel)provider).WriteRecoveryDgpuOn();
        Assert.False(result.Succeeded);
        Assert.Equal(Clv0001ProviderStatus.AccessDenied, result.Status);
        Assert.Contains("no record", result.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void M5_KeyboardLightingEngine_StopsOnAccessDeniedWithoutDisposingError()
    {
        var now = DateTimeOffset.UtcNow;
        var channel = new FakeSystemControlChannel
        {
            NextKeyboardWriteResult = new Clv0001IoctlResult(Clv0001ProviderStatus.AccessDenied, "Access Denied")
        };
        var audit = new FakeAuditLog();
        using var engine = new KeyboardLightingEngine(
            channel,
            audit,
            isKeyboardUnlocked: () => true,
            frameInterval: TimeSpan.FromMilliseconds(20),
            utcNow: () => now);

        engine.StartEffect(KeyboardEffectMode.SpectrumCycle, new RgbColor(0xFF, 0x00, 0x00), KeyboardEffectSpeed.Fast, () => 45.0);
        Assert.False(engine.TrySendFrameColor(new RgbColor(0x00, 0xFF, 0x00), allZones: false));
        Assert.Equal(KeyboardEffectMode.Static, engine.ActiveMode);
        Assert.False(engine.IsRunning);
        Assert.Contains(audit.Entries, e => e.Action == ControlAction.Failed && e.ResultDetail.Contains("AccessDenied", StringComparison.Ordinal));
        Assert.Contains(audit.Entries, e => e.Action == ControlAction.Reverted && e.ResultDetail.Contains("AccessDenied", StringComparison.Ordinal));

        // Repeated start/stop cycles must not throw ObjectDisposedException.
        for (var i = 0; i < 5; i++)
        {
            engine.StartEffect(KeyboardEffectMode.Breathing, new RgbColor(0x40, 0x80, 0xFF), KeyboardEffectSpeed.Medium, () => 45.0);
            engine.StopEffect();
        }

        Assert.Equal(KeyboardEffectMode.Static, engine.ActiveMode);
    }

    [Fact]
    public void M5_KeyboardLightingEngine_AppliesBackoffAndStopsAfterFiveFailures()
    {
        var now = new DateTimeOffset(2026, 12, 31, 12, 0, 0, TimeSpan.Zero);
        var channel = new FakeSystemControlChannel
        {
            NextKeyboardWriteResult = new Clv0001IoctlResult(Clv0001ProviderStatus.Unavailable, "EC timeout")
        };
        var audit = new FakeAuditLog();
        using var engine = new KeyboardLightingEngine(
            channel,
            audit,
            isKeyboardUnlocked: () => true,
            frameInterval: TimeSpan.FromSeconds(30),
            utcNow: () => now);

        engine.StartEffect(KeyboardEffectMode.Breathing, new RgbColor(0xFF, 0x00, 0x00), KeyboardEffectSpeed.Slow, () => 45.0);
        for (var i = 1; i <= 5; i++)
        {
            var sent = engine.TrySendFrameColor(new RgbColor((byte)(i * 24), 0x10, 0x10), allZones: false);
            Assert.False(sent);
            if (i < 5)
            {
                // Immediate retry is skipped due to backoff.
                Assert.False(engine.TrySendFrameColor(new RgbColor((byte)(i * 24 + 8), 0x20, 0x20), allZones: false));
                Assert.Equal(i, channel.KeyboardWriteCalls);
                now = now.AddSeconds(3);
            }
        }

        Assert.Equal(5, channel.KeyboardWriteCalls);
        Assert.Equal(KeyboardEffectMode.Static, engine.ActiveMode);
        Assert.False(engine.IsRunning);
        // Only the 1st error is logged during the 30s cooldown window (rate-limited).
        Assert.Equal(1, audit.Entries.Count(e => e.Action == ControlAction.Failed));
        Assert.Contains(audit.Entries, e => e.Action == ControlAction.Reverted && e.ResultDetail.Contains("5 consecutive", StringComparison.Ordinal));
    }

    [Fact]
    public async Task M6_CpuPowerTuningService_CapsQueueAt32Operations()
    {
        Assert.Equal(32, Clv0001CpuPowerTuningService.MaxQueuedOperations);

        var enteredFirst = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseFirst = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var firstBlocked = 0;

        var channel = new FakeSystemControlChannel
        {
            OnWriteSystemCommand = (sub, _) =>
            {
                if (Interlocked.CompareExchange(ref firstBlocked, 1, 0) == 0)
                {
                    enteredFirst.TrySetResult();
                    releaseFirst.Task.GetAwaiter().GetResult();
                }

                return new Clv0001IoctlResult(Clv0001ProviderStatus.Available, $"ok 0x{sub:X2}");
            }
        };

        var service = new Clv0001CpuPowerTuningService(channel, new FakeAuditLog(), () => true);

        var tasks = new List<Task<SystemControlOperationResult>>();
        tasks.Add(service.ApplyLimitsAsync(45, 65, 95));
        await enteredFirst.Task.WaitAsync(TimeSpan.FromSeconds(5));

        for (var i = 0; i < Clv0001CpuPowerTuningService.MaxQueuedOperations + 4; i++)
            tasks.Add(service.ApplyLimitsAsync(45, 65, 95));

        var overflowResults = tasks
            .Where(t => t.IsCompletedSuccessfully && t.Result.Message.Contains("queue busy", StringComparison.OrdinalIgnoreCase))
            .ToList();
        Assert.NotEmpty(overflowResults);
        Assert.All(overflowResults, r => Assert.False(r.Result.Succeeded));

        releaseFirst.TrySetResult();
        var allResults = await Task.WhenAll(tasks).WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(Clv0001CpuPowerTuningService.MaxQueuedOperations, allResults.Count(r => r.Succeeded));
        Assert.Equal(5, allResults.Count(r => !r.Succeeded && r.Message.Contains("queue busy", StringComparison.OrdinalIgnoreCase)));
    }

    [Theory]
    [InlineData(null, false, 0xC0000000u)]
    [InlineData(null, true, 0xC0000000u)]
    [InlineData("Unsupported model", false, 0x80000000u)]
    [InlineData("Unsupported model", true, 0xC0000000u)]
    public void M7_GetDesiredAccessForOpen_UsesGenericReadOnlyWhenBlocked(
        string? writeBlockReason,
        bool allowRecoveryWrite,
        uint expectedAccess)
    {
        Assert.Equal(
            expectedAccess,
            Clv0001ReadOnlyTelemetryProvider.GetDesiredAccessForOpen(writeBlockReason, allowRecoveryWrite));
    }

    [Fact]
    public void L1_FanAllowlist_RetainsSharedCmd0x79KeyboardSubCommands()
    {
        var sleepTimer = Clv0001KeyboardPacketBuilder.BuildSleepTimerInput(60);
        var bootEffect = Clv0001KeyboardPacketBuilder.BuildBootEffectInput(enabled: true);

        Assert.True(Clv0001FanControlPacketBuilder.IsAllowedWriteInput(Clv0001KeyboardPacketBuilder.SystemWmiCommandId, sleepTimer));
        Assert.True(Clv0001FanControlPacketBuilder.IsAllowedWriteInput(Clv0001KeyboardPacketBuilder.SystemWmiCommandId, bootEffect));
    }

    [Fact]
    public void L5_ForegroundAppMonitor_PrunesExitedPidsWhileKeepingLivePids()
    {
        using var monitor = new Win32ForegroundAppMonitor();
        var livePid = Process.GetCurrentProcess().Id;
        var deadPid = 999_999;

        monitor.SeedSampleForTest(livePid, TimeSpan.FromSeconds(1), DateTimeOffset.UtcNow);
        monitor.SeedSampleForTest(deadPid, TimeSpan.FromSeconds(1), DateTimeOffset.UtcNow);
        Assert.True(monitor.TrackedSampleCount >= 2);

        var pruned = monitor.PruneExitedProcesses();
        Assert.True(pruned >= 1);
        Assert.True(monitor.TrackedSampleCount >= 1);

        // Re-pruning with only live PID removes nothing more.
        Assert.Equal(0, monitor.PruneExitedProcesses());
    }

    private sealed class FakeDgpuOffStateStore(bool initial) : IDgpuOffStateStore
    {
        public bool IsDisabledByApp { get; private set; } = initial;
        public void SetDisabledByApp(bool disabled) => IsDisabledByApp = disabled;
    }

    private sealed class FakeNvpcfController : INvpcfDeviceController
    {
        public bool DisableNvpcf() => true;
        public bool EnableNvpcf() => true;
        public bool ReenumeratePcieBus() => true;
    }

    private sealed class FakeDgpuPowerStateMonitor(DgpuPowerState state) : IDgpuPowerStateMonitor
    {
        public DgpuPowerState QueryPowerState() => state;
    }

    private sealed class FakeAuditLog : IControlAuditLog
    {
        public List<ControlAuditEntry> Entries { get; } = [];
        public string FilePath => "in-memory";
        public void Write(ControlAuditEntry entry) { lock (Entries) Entries.Add(entry); }
        public IReadOnlyList<string> ReadRecent(int count) { lock (Entries) return Entries.TakeLast(count).Select(e => e.ResultDetail).ToArray(); }
    }

    private sealed class FakeSystemControlChannel : IClv0001SystemControlChannel
    {
        public bool HasWriteAccess => true;
        public int KeyboardWriteCalls { get; private set; }
        public Clv0001IoctlResult NextKeyboardWriteResult { get; set; } = new(Clv0001ProviderStatus.Available, "ok");
        public Func<byte, byte[], Clv0001IoctlResult>? OnWriteSystemCommand { get; set; }

        public Clv0001IoctlResult ReadSystemCommand(byte subCommand) =>
            new(Clv0001ProviderStatus.Available, "ok", new byte[16]);

        public Clv0001IoctlResult WriteSystemCommand(byte subCommand, ReadOnlySpan<byte> arguments) =>
            OnWriteSystemCommand is not null
                ? OnWriteSystemCommand(subCommand, arguments.ToArray())
                : new(Clv0001ProviderStatus.Available, "ok");

        public Clv0001IoctlResult WriteKeyboardInput(int commandId, byte[] dsmInput)
        {
            KeyboardWriteCalls++;
            return NextKeyboardWriteResult;
        }
    }
}
