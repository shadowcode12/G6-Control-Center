using G6ControlCenter.Models;
using Microsoft.Win32;

namespace G6ControlCenter.Services;

public interface IKeyboardLightingEngine : IDisposable
{
    KeyboardEffectMode ActiveMode { get; }
    KeyboardEffectSpeed Speed { get; }
    bool IsRunning { get; }
    bool IsPaused { get; }
    bool IsSuspendedForZeroBrightness => false;
    bool IsPausedForBattery => false;
    bool IsDisplayOffSuspended => false;
    long WritesSentCount => 0;
    long WritesSkippedCount => 0;
    long FramesDroppedEcBusy => 0;
    double WritesPerMinute => 0;
    string EcBusHealthSummary => "0/min · 0 dropped · 0 skipped";
    void StartEffect(
        KeyboardEffectMode mode,
        RgbColor baseColor,
        KeyboardEffectSpeed speed,
        Func<double?> tempProvider,
        bool allZones = true);
    void UpdateBaseColor(RgbColor baseColor);
    void UpdateSpeed(KeyboardEffectSpeed speed);
    void SetBrightnessLevel(KeyboardBrightnessLevel level) { }
    void SetPowerState(bool isOnBattery, bool pauseOnBattery) { }
    void SetDisplayOn(bool isDisplayOn) { }
    void SetUiMinimized(bool isMinimized) { }
    void StopEffect();
}

/// <summary>
/// Hardware-safe software keyboard lighting engine over verified CLV0001 cmd=0x67:
/// - Hard 100 ms minimum cooldown between consecutive 0x67 writes
/// - Non-blocking drop-on-busy via shared EC SemaphoreSlim.Wait(0)
/// - Step-8 RGB quantization (0xF8) + _lastSentRgb delta deduplication
/// - Event-driven Thermal Reactive (±2°C deadband + smooth 5-step lerp then idle)
/// - Hardware-safe adaptive pacing (Slow 260ms / Medium 180ms / Fast 130ms; Static 0 Hz)
/// - Display-off, Win+L lock, zero-brightness (0x00), and DC battery auto-suspend
/// </summary>
public sealed class KeyboardLightingEngine : IKeyboardLightingEngine
{
    public const double ThermalDeadbandC = 2.0;
    public const int ThermalLerpSteps = 5;
    public static readonly TimeSpan MinWriteCooldown = TimeSpan.FromMilliseconds(100);

    private readonly IClv0001SystemControlChannel _channel;
    private readonly IControlAuditLog _auditLog;
    private readonly Func<bool> _isKeyboardUnlocked;
    private readonly TimeSpan? _fixedFrameIntervalOverride;
    private readonly Func<DateTimeOffset> _utcNow;
    private readonly SemaphoreSlim? _ecBusLock;
    private readonly object _gate = new();

    private CancellationTokenSource? _cts;
    private Task? _loopTask;
    private KeyboardEffectMode _activeMode = KeyboardEffectMode.Static;
    private KeyboardEffectSpeed _speed = KeyboardEffectSpeed.Medium;
    private RgbColor _baseColor = new(0xFF, 0xFF, 0xFF);
    private RgbColor? _lastSentRgb;
    private DateTimeOffset? _lastWriteUtc;
    private readonly Queue<DateTimeOffset> _recentWriteTimestamps = [];
    private bool _allZones = true;
    private bool _isSystemPaused;
    private bool _isSuspendedZeroBrightness;
    private bool _isPausedForBattery;
    private bool _isDisplayOff;
    private bool _isUiMinimized;
    private bool _disposed;
    private int _isFrameInFlight;
    private int _loopGeneration;
    private long _writesSentCount;
    private long _writesSkippedCount;
    private long _framesDroppedEcBusy;
    private int _consecutiveWriteFailures;
    private DateTimeOffset? _backoffUntilUtc;
    private DateTimeOffset? _lastErrorLogUtc;
    private const int MaxConsecutiveWriteFailures = 5;
    private static readonly TimeSpan ErrorLogCooldown = TimeSpan.FromSeconds(30);

    // Event-driven Thermal Reactive state
    private double? _lastThermalAnchorC;
    private RgbColor _thermalStartColor;
    private RgbColor _thermalTargetColor;
    private int _thermalLerpStep;
    private bool _thermalLerpActive;
    private Func<double?>? _lastTempProvider;

    public KeyboardLightingEngine(
        IClv0001SystemControlChannel channel,
        IControlAuditLog auditLog,
        Func<bool> isKeyboardUnlocked,
        TimeSpan? frameInterval = null,
        SemaphoreSlim? ecBusLock = null,
        Func<DateTimeOffset>? utcNow = null)
    {
        _channel = channel ?? throw new ArgumentNullException(nameof(channel));
        _auditLog = auditLog ?? throw new ArgumentNullException(nameof(auditLog));
        _isKeyboardUnlocked = isKeyboardUnlocked ?? throw new ArgumentNullException(nameof(isKeyboardUnlocked));
        _fixedFrameIntervalOverride = frameInterval;
        _ecBusLock = ecBusLock ?? channel.EcBusLock;
        _utcNow = utcNow ?? (() => DateTimeOffset.UtcNow);

        try
        {
            SystemEvents.SessionSwitch += OnSessionSwitch;
            SystemEvents.PowerModeChanged += OnPowerModeChanged;
        }
        catch
        {
            // Non-interactive hosts (e.g., headless test runners) may not support SystemEvents.
        }
    }

    public KeyboardEffectMode ActiveMode { get { lock (_gate) return _activeMode; } }
    public KeyboardEffectSpeed Speed { get { lock (_gate) return _speed; } }
    public bool IsRunning { get { lock (_gate) return _cts is { IsCancellationRequested: false }; } }
    public bool IsPaused
    {
        get
        {
            lock (_gate)
                return _isSystemPaused || _isSuspendedZeroBrightness || _isPausedForBattery || _isDisplayOff;
        }
    }
    public bool IsSuspendedForZeroBrightness { get { lock (_gate) return _isSuspendedZeroBrightness; } }
    public bool IsPausedForBattery { get { lock (_gate) return _isPausedForBattery; } }
    public bool IsDisplayOffSuspended { get { lock (_gate) return _isDisplayOff; } }
    public bool IsUiMinimized { get { lock (_gate) return _isUiMinimized; } }
    public long WritesSentCount => Interlocked.Read(ref _writesSentCount);
    public long WritesSkippedCount => Interlocked.Read(ref _writesSkippedCount);
    public long FramesDroppedEcBusy => Interlocked.Read(ref _framesDroppedEcBusy);

    public double WritesPerMinute
    {
        get
        {
            var cutoff = _utcNow() - TimeSpan.FromMinutes(1);
            lock (_gate)
            {
                while (_recentWriteTimestamps.Count > 0 && _recentWriteTimestamps.Peek() < cutoff)
                    _recentWriteTimestamps.Dequeue();
                return _recentWriteTimestamps.Count;
            }
        }
    }

    public string EcBusHealthSummary =>
        $"{WritesPerMinute:0} writes/min · {FramesDroppedEcBusy} dropped (EC busy) · {WritesSkippedCount} skipped (delta/display-off)";

    public static TimeSpan GetFrameIntervalForSpeed(KeyboardEffectSpeed speed) => speed switch
    {
        KeyboardEffectSpeed.Slow => TimeSpan.FromMilliseconds(280),
        KeyboardEffectSpeed.Fast => TimeSpan.FromMilliseconds(150),
        _ => TimeSpan.FromMilliseconds(200)
    };

    /// <summary>
    /// Quantizes each RGB channel to step 8 (0xF8 mask) so imperceptible shifts
    /// do not trigger unnecessary CLV0001 kernel/EC IOCTLs.
    /// </summary>
    public static RgbColor QuantizeRgb(RgbColor color) =>
        new((byte)(color.R & 0xF8), (byte)(color.G & 0xF8), (byte)(color.B & 0xF8));

    public static RgbColor ComputeBreathingColor(RgbColor baseColor, double phaseRadians)
    {
        var normalized = 0.5 - 0.5 * Math.Cos(phaseRadians);
        var factor = 0.08 + 0.92 * normalized;
        return new RgbColor(
            (byte)Math.Clamp((int)Math.Round(baseColor.R * factor), 0, 255),
            (byte)Math.Clamp((int)Math.Round(baseColor.G * factor), 0, 255),
            (byte)Math.Clamp((int)Math.Round(baseColor.B * factor), 0, 255));
    }

    public static RgbColor ComputeSpectrumColor(double hueDegrees)
    {
        var h = hueDegrees % 360.0;
        if (h < 0) h += 360.0;

        var c = 1.0;
        var x = c * (1.0 - Math.Abs((h / 60.0) % 2.0 - 1.0));
        var (r, g, b) = h switch
        {
            < 60 => (c, x, 0.0),
            < 120 => (x, c, 0.0),
            < 180 => (0.0, c, x),
            < 240 => (0.0, x, c),
            < 300 => (x, 0.0, c),
            _ => (c, 0.0, x)
        };

        return new RgbColor(
            (byte)Math.Clamp((int)Math.Round(r * 255.0), 0, 255),
            (byte)Math.Clamp((int)Math.Round(g * 255.0), 0, 255),
            (byte)Math.Clamp((int)Math.Round(b * 255.0), 0, 255));
    }

    public static RgbColor ComputeThermalColor(double tempC)
    {
        var cyan = new RgbColor(0x00, 0xE5, 0xFF);
        var emerald = new RgbColor(0x00, 0xE6, 0x76);
        var amber = new RgbColor(0xFF, 0xAB, 0x00);
        var orange = new RgbColor(0xFF, 0x6D, 0x00);
        var crimson = new RgbColor(0xFF, 0x17, 0x44);

        if (tempC < 50.0)
            return cyan;
        if (tempC < 60.0)
            return Lerp(cyan, emerald, (tempC - 50.0) / 10.0);
        if (tempC < 70.0)
            return Lerp(emerald, amber, (tempC - 60.0) / 10.0);
        if (tempC < 85.0)
            return Lerp(amber, orange, (tempC - 70.0) / 15.0);
        return crimson;
    }

    public void StartEffect(
        KeyboardEffectMode mode,
        RgbColor baseColor,
        KeyboardEffectSpeed speed,
        Func<double?> tempProvider,
        bool allZones = true)
    {
        ArgumentNullException.ThrowIfNull(tempProvider);

        CancellationTokenSource? oldCts;
        Task? oldTask;
        KeyboardEffectMode previousMode;
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            previousMode = _activeMode;
            oldCts = _cts;
            oldTask = _loopTask;
            _cts = null;
            _loopTask = null;

            _activeMode = mode;
            _baseColor = baseColor;
            _speed = speed;
            _allZones = allZones;
            _lastSentRgb = null;
            _lastThermalAnchorC = null;
            _thermalLerpActive = false;
            _thermalLerpStep = 0;
            _consecutiveWriteFailures = 0;
            _backoffUntilUtc = null;
            _lastTempProvider = tempProvider;
        }

        RetireLoop(oldCts, oldTask);

        if (mode == KeyboardEffectMode.Static)
        {
            if (previousMode != KeyboardEffectMode.Static)
                LogModeEvent(ControlAction.Applied, previousMode.ToString(), "Static", "Software lighting effect stopped (returned to Static).");
            return;
        }

        if (!_isKeyboardUnlocked())
            throw new InvalidOperationException("Unlock Keyboard Control before starting a software lighting effect.");

        var interval = EffectiveInterval(speed);
        var cts = new CancellationTokenSource();
        int generation;
        lock (_gate)
        {
            _cts = cts;
            generation = ++_loopGeneration;
            _loopTask = Task.Run(() => RunLoopAsync(mode, interval, tempProvider, cts.Token, generation));
        }

        LogModeEvent(
            ControlAction.Applied,
            previousMode.ToString(),
            $"{mode} ({speed})",
            $"Software lighting engine started ({interval.TotalMilliseconds:0}ms interval, step-8 dedup, 100ms cooldown).");
    }

    public void UpdateBaseColor(RgbColor baseColor)
    {
        lock (_gate)
            _baseColor = baseColor;
    }

    public void UpdateSpeed(KeyboardEffectSpeed speed)
    {
        KeyboardEffectSpeed previousSpeed;
        KeyboardEffectMode activeMode;
        bool isRunning;
        CancellationTokenSource? oldCts = null;
        Task? oldTask = null;
        Func<double?>? tempProvider;
        lock (_gate)
        {
            previousSpeed = _speed;
            _speed = speed;
            activeMode = _activeMode;
            isRunning = _cts is { IsCancellationRequested: false } && activeMode != KeyboardEffectMode.Static;
            tempProvider = _lastTempProvider;
            if (isRunning && previousSpeed != speed && tempProvider is not null)
            {
                oldCts = _cts;
                oldTask = _loopTask;
            }
        }

        if (isRunning && previousSpeed != speed)
        {
            if (oldCts is not null && tempProvider is not null)
            {
                RetireLoop(oldCts, oldTask);
                var interval = EffectiveInterval(speed);
                var cts = new CancellationTokenSource();
                int generation;
                lock (_gate)
                {
                    _cts = cts;
                    generation = ++_loopGeneration;
                    _loopTask = Task.Run(() => RunLoopAsync(activeMode, interval, tempProvider, cts.Token, generation));
                }
            }

            LogModeEvent(
                ControlAction.Applied,
                $"{activeMode} ({previousSpeed})",
                $"{activeMode} ({speed})",
                $"Software lighting engine speed updated live to {speed} ({EffectiveInterval(speed).TotalMilliseconds:0}ms).");
        }
    }

    public void SetBrightnessLevel(KeyboardBrightnessLevel level)
    {
        var shouldSuspend = level == KeyboardBrightnessLevel.Off;
        lock (_gate)
        {
            if (_isSuspendedZeroBrightness == shouldSuspend)
                return;
            _isSuspendedZeroBrightness = shouldSuspend;
        }
    }

    public void SetDisplayOn(bool isDisplayOn)
    {
        var shouldSuspend = !isDisplayOn;
        lock (_gate)
        {
            if (_isDisplayOff == shouldSuspend)
                return;
            _isDisplayOff = shouldSuspend;
        }
    }

    public void SetPowerState(bool isOnBattery, bool pauseOnBattery)
    {
        var shouldPause = isOnBattery && pauseOnBattery;
        bool changed;
        RgbColor frozenColor;
        bool allZones;
        KeyboardEffectMode mode;
        lock (_gate)
        {
            changed = _isPausedForBattery != shouldPause;
            _isPausedForBattery = shouldPause;
            frozenColor = _lastSentRgb ?? _baseColor;
            allZones = _allZones;
            mode = _activeMode;
        }

        if (changed && mode != KeyboardEffectMode.Static && _isKeyboardUnlocked())
        {
            if (shouldPause)
            {
                TrySendFrameColor(frozenColor, allZones);
                LogModeEvent(ControlAction.Applied, mode.ToString(), $"{mode} (Paused on Battery)", "Frozen in Static on DC battery.");
            }
            else
            {
                LogModeEvent(ControlAction.Applied, $"{mode} (Paused on Battery)", mode.ToString(), "Resumed animated lighting on AC power.");
            }
        }
    }

    public void SetUiMinimized(bool isMinimized)
    {
        lock (_gate)
            _isUiMinimized = isMinimized;
    }

    public void StopEffect()
    {
        CancellationTokenSource? oldCts;
        Task? oldTask;
        KeyboardEffectMode previousMode;
        lock (_gate)
        {
            previousMode = _activeMode;
            oldCts = _cts;
            oldTask = _loopTask;
            _cts = null;
            _loopTask = null;
            _activeMode = KeyboardEffectMode.Static;
            _lastSentRgb = null;
            _lastThermalAnchorC = null;
            _thermalLerpActive = false;
            _thermalLerpStep = 0;
            _consecutiveWriteFailures = 0;
            _backoffUntilUtc = null;
        }

        RetireLoop(oldCts, oldTask);

        if (previousMode != KeyboardEffectMode.Static)
        {
            LogModeEvent(
                ControlAction.Applied,
                previousMode.ToString(),
                "Static",
                "Software lighting engine stopped.");
        }
    }

    private void StopEffectFromLoop(int generation, string reason)
    {
        KeyboardEffectMode previousMode;
        CancellationTokenSource? oldCts;
        Task? oldTask;
        lock (_gate)
        {
            if (_loopGeneration != generation || _activeMode == KeyboardEffectMode.Static)
                return;
            previousMode = _activeMode;
            oldCts = _cts;
            oldTask = _loopTask;
            _cts = null;
            _loopTask = null;
            _activeMode = KeyboardEffectMode.Static;
            _lastSentRgb = null;
            _lastThermalAnchorC = null;
            _thermalLerpActive = false;
            _thermalLerpStep = 0;
            _consecutiveWriteFailures = 0;
            _backoffUntilUtc = null;
        }

        // Cancel immediately and schedule CTS disposal after RunLoopAsync exits (never self-dispose while running).
        RetireLoop(oldCts, oldTask);

        LogModeEvent(ControlAction.Reverted, previousMode.ToString(), "Static", reason);
    }

    internal bool StepThermalFrame(double tempC)
    {
        RgbColor? colorToSend = null;
        bool allZones;

        lock (_gate)
        {
            allZones = _allZones;
            if (!_lastThermalAnchorC.HasValue || Math.Abs(tempC - _lastThermalAnchorC.Value) >= ThermalDeadbandC)
            {
                var target = ComputeThermalColor(tempC);
                if (!_lastThermalAnchorC.HasValue)
                {
                    _lastThermalAnchorC = tempC;
                    _thermalStartColor = target;
                    _thermalTargetColor = target;
                    _thermalLerpActive = false;
                    colorToSend = target;
                }
                else
                {
                    _lastThermalAnchorC = tempC;
                    _thermalStartColor = _lastSentRgb ?? _baseColor;
                    _thermalTargetColor = target;
                    _thermalLerpStep = 0;
                    _thermalLerpActive = true;
                }
            }

            if (_thermalLerpActive)
            {
                _thermalLerpStep++;
                var t = Math.Clamp((double)_thermalLerpStep / ThermalLerpSteps, 0.0, 1.0);
                colorToSend = Lerp(_thermalStartColor, _thermalTargetColor, t);
                if (_thermalLerpStep >= ThermalLerpSteps)
                    _thermalLerpActive = false;
            }
        }

        if (colorToSend is not RgbColor frame)
            return false;

        return TrySendFrameColor(frame, allZones);
    }

    /// <summary>
    /// Hardware-safe animated frame send:
    /// 1. Skips if display off / system paused / brightness 0% / battery-paused
    /// 2. Quantizes RGB to step-8 and skips if identical to _lastSentRgb
    /// 3. Enforces >= 100 ms minimum cooldown between consecutive 0x67 writes
    /// 4. Uses non-blocking SemaphoreSlim.Wait(0) — drops frame silently if EC bus is busy
    /// </summary>
    internal bool TrySendFrameColor(RgbColor color, bool allZones)
    {
        var now = _utcNow();
        var quantized = QuantizeRgb(color);

        lock (_gate)
        {
            if (_isDisplayOff || _isSystemPaused || _isSuspendedZeroBrightness)
            {
                Interlocked.Increment(ref _writesSkippedCount);
                return false;
            }

            if (_backoffUntilUtc is DateTimeOffset backoffUntil && now < backoffUntil)
            {
                Interlocked.Increment(ref _writesSkippedCount);
                return false;
            }

            if (_lastSentRgb is RgbColor prev && prev == quantized)
            {
                Interlocked.Increment(ref _writesSkippedCount);
                return false;
            }

            if (_lastWriteUtc is DateTimeOffset lastWrite && now - lastWrite < MinWriteCooldown)
            {
                Interlocked.Increment(ref _writesSkippedCount);
                return false;
            }
        }

        var acquired = false;
        if (_ecBusLock is not null)
        {
            if (!_ecBusLock.Wait(0))
            {
                Interlocked.Increment(ref _framesDroppedEcBusy);
                return false;
            }

            acquired = true;
        }

        try
        {
            var zone1 = Clv0001KeyboardPacketBuilder.BuildRgbColorInput(
                Clv0001KeyboardPacketBuilder.Zone1SubCommand,
                quantized.R, quantized.G, quantized.B);
            var writeResult = _channel.WriteKeyboardInput(Clv0001KeyboardPacketBuilder.KeyboardCommandId, zone1);
            if (!writeResult.Succeeded)
            {
                HandleWriteFailure(now, writeResult);
                return false;
            }

            if (allZones)
            {
                var all = Clv0001KeyboardPacketBuilder.BuildRgbColorInput(
                    Clv0001KeyboardPacketBuilder.AllZonesSubCommand,
                    quantized.R, quantized.G, quantized.B);
                var allResult = _channel.WriteKeyboardInput(Clv0001KeyboardPacketBuilder.KeyboardCommandId, all);
                if (!allResult.Succeeded)
                {
                    HandleWriteFailure(now, allResult);
                    return false;
                }
            }

            lock (_gate)
            {
                _lastSentRgb = quantized;
                _lastWriteUtc = now;
                _consecutiveWriteFailures = 0;
                _backoffUntilUtc = null;
                _recentWriteTimestamps.Enqueue(now);
                var cutoff = now - TimeSpan.FromMinutes(1);
                while (_recentWriteTimestamps.Count > 0 && _recentWriteTimestamps.Peek() < cutoff)
                    _recentWriteTimestamps.Dequeue();
            }

            Interlocked.Increment(ref _writesSentCount);
            return true;
        }
        finally
        {
            if (acquired)
                _ecBusLock!.Release();
        }
    }

    private void HandleWriteFailure(DateTimeOffset now, Clv0001IoctlResult result)
    {
        bool shouldLog;
        int failures;
        int generation;
        bool stopNow;
        lock (_gate)
        {
            _consecutiveWriteFailures++;
            failures = _consecutiveWriteFailures;
            generation = _loopGeneration;
            var delayMs = Math.Min(2000, 250 * (1 << Math.Min(failures - 1, 3)));
            _backoffUntilUtc = now.AddMilliseconds(delayMs);
            shouldLog = failures == 1 || _lastErrorLogUtc is null || now - _lastErrorLogUtc.Value >= ErrorLogCooldown;
            if (shouldLog)
                _lastErrorLogUtc = now;
            stopNow = result.Status == Clv0001ProviderStatus.AccessDenied || failures >= MaxConsecutiveWriteFailures;
        }

        if (shouldLog)
            LogModeEvent(ControlAction.Failed, "Active effect", "Backoff", $"Keyboard EC write failed (#{failures}, {result.Status}): {result.Message}");

        if (stopNow)
            StopEffectFromLoop(generation, $"Stopped automatically after {(result.Status == Clv0001ProviderStatus.AccessDenied ? "AccessDenied" : $"{failures} consecutive write failures")}.");
    }

    private TimeSpan EffectiveInterval(KeyboardEffectSpeed speed) =>
        _fixedFrameIntervalOverride ?? GetFrameIntervalForSpeed(speed);

    private async Task RunLoopAsync(
        KeyboardEffectMode mode,
        TimeSpan interval,
        Func<double?> tempProvider,
        CancellationToken token,
        int generation)
    {
        var phase = 0.0;
        var hue = 0.0;
        using var timer = new PeriodicTimer(interval);

        try
        {
            while (await timer.WaitForNextTickAsync(token).ConfigureAwait(false))
            {
                if (!_isKeyboardUnlocked())
                {
                    StopEffectFromLoop(generation, "Stopped automatically because Keyboard Control was locked.");
                    return;
                }

                bool paused;
                KeyboardEffectSpeed speed;
                RgbColor baseColor;
                bool allZones;
                lock (_gate)
                {
                    if (_loopGeneration != generation || _activeMode == KeyboardEffectMode.Static)
                        return;
                    paused = _isSystemPaused || _isSuspendedZeroBrightness || _isPausedForBattery || _isDisplayOff;
                    speed = _speed;
                    baseColor = _baseColor;
                    allZones = _allZones;
                }

                if (paused)
                    continue;

                if (Interlocked.CompareExchange(ref _isFrameInFlight, 1, 0) != 0)
                    continue;

                try
                {
                    var stepMultiplier = speed switch
                    {
                        KeyboardEffectSpeed.Slow => 0.75,
                        KeyboardEffectSpeed.Fast => 1.4,
                        _ => 1.0
                    };

                    switch (mode)
                    {
                        case KeyboardEffectMode.Breathing:
                            var breathColor = ComputeBreathingColor(baseColor, phase);
                            phase = (phase + 0.16 * stepMultiplier) % (Math.PI * 2.0);
                            _ = TrySendFrameColor(breathColor, allZones);
                            break;
                        case KeyboardEffectMode.SpectrumCycle:
                            var spectrumColor = ComputeSpectrumColor(hue);
                            hue = (hue + 3.5 * stepMultiplier) % 360.0;
                            _ = TrySendFrameColor(spectrumColor, allZones);
                            break;
                        case KeyboardEffectMode.ThermalReactive:
                            var temp = tempProvider();
                            _ = StepThermalFrame(temp ?? 45.0);
                            break;
                        default:
                            return;
                    }
                }
                finally
                {
                    Volatile.Write(ref _isFrameInFlight, 0);
                }
            }
        }
        catch (OperationCanceledException)
        {
            // Normal stop / shutdown.
        }
    }

    private void OnSessionSwitch(object sender, SessionSwitchEventArgs e)
    {
        lock (_gate)
        {
            _isSystemPaused = e.Reason switch
            {
                SessionSwitchReason.SessionLock or SessionSwitchReason.SessionLogoff => true,
                SessionSwitchReason.SessionUnlock or SessionSwitchReason.SessionLogon => false,
                _ => _isSystemPaused
            };
        }
    }

    private void OnPowerModeChanged(object sender, PowerModeChangedEventArgs e)
    {
        lock (_gate)
        {
            _isSystemPaused = e.Mode switch
            {
                PowerModes.Suspend => true,
                PowerModes.Resume => false,
                _ => _isSystemPaused
            };
        }
    }

    private void LogModeEvent(ControlAction action, string previousValue, string targetValue, string detail)
    {
        _auditLog.Write(new ControlAuditEntry(
            _utcNow(),
            "CLV0001 keyboard software lighting engine",
            action,
            previousValue,
            targetValue,
            detail));
    }

    private static RgbColor Lerp(RgbColor from, RgbColor to, double t)
    {
        t = Math.Clamp(t, 0.0, 1.0);
        return new RgbColor(
            (byte)Math.Round(from.R + (to.R - from.R) * t),
            (byte)Math.Round(from.G + (to.G - from.G) * t),
            (byte)Math.Round(from.B + (to.B - from.B) * t));
    }

    private static void RetireLoop(CancellationTokenSource? cts, Task? loopTask)
    {
        if (cts is null)
            return;

        try { cts.Cancel(); }
        catch (ObjectDisposedException) { }

        if (loopTask is null || loopTask.IsCompleted)
        {
            try { cts.Dispose(); }
            catch (ObjectDisposedException) { }
            return;
        }

        _ = loopTask.ContinueWith(_ =>
        {
            try { cts.Dispose(); }
            catch (ObjectDisposedException) { }
        }, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed)
                return;
            _disposed = true;
        }

        try
        {
            SystemEvents.SessionSwitch -= OnSessionSwitch;
            SystemEvents.PowerModeChanged -= OnPowerModeChanged;
        }
        catch
        {
            // Ignore in non-interactive hosts.
        }

        StopEffect();
    }
}
