using G6ControlCenter.Models;
using Microsoft.Win32;

namespace G6ControlCenter.Services;

public interface IKeyboardLightingEngine : IDisposable
{
    KeyboardEffectMode ActiveMode { get; }
    KeyboardEffectSpeed Speed { get; }
    bool IsRunning { get; }
    bool IsPaused { get; }
    void StartEffect(
        KeyboardEffectMode mode,
        RgbColor baseColor,
        KeyboardEffectSpeed speed,
        Func<double?> tempProvider,
        bool allZones = true);
    void UpdateBaseColor(RgbColor baseColor);
    void UpdateSpeed(KeyboardEffectSpeed speed);
    void StopEffect();
}

public sealed class KeyboardLightingEngine : IKeyboardLightingEngine
{
    private readonly IClv0001SystemControlChannel _channel;
    private readonly IControlAuditLog _auditLog;
    private readonly Func<bool> _isKeyboardUnlocked;
    private readonly TimeSpan _frameInterval;
    private readonly object _gate = new();

    private CancellationTokenSource? _cts;
    private Task? _loopTask;
    private KeyboardEffectMode _activeMode = KeyboardEffectMode.Static;
    private KeyboardEffectSpeed _speed = KeyboardEffectSpeed.Medium;
    private RgbColor _baseColor = new(0xFF, 0xFF, 0xFF);
    private bool _allZones = true;
    private bool _isPaused;
    private bool _disposed;
    private int _isFrameInFlight;

    public KeyboardLightingEngine(
        IClv0001SystemControlChannel channel,
        IControlAuditLog auditLog,
        Func<bool> isKeyboardUnlocked,
        TimeSpan? frameInterval = null)
    {
        _channel = channel ?? throw new ArgumentNullException(nameof(channel));
        _auditLog = auditLog ?? throw new ArgumentNullException(nameof(auditLog));
        _isKeyboardUnlocked = isKeyboardUnlocked ?? throw new ArgumentNullException(nameof(isKeyboardUnlocked));
        _frameInterval = frameInterval ?? TimeSpan.FromMilliseconds(90);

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
    public bool IsPaused { get { lock (_gate) return _isPaused; } }

    public static RgbColor ComputeBreathingColor(RgbColor baseColor, double phaseRadians)
    {
        // Smooth cosine wave scaled between 8% floor (avoid hard blink off) and 100% peak.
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
        // <50°C Cool Cyan #00E5FF -> 50-70°C Emerald #00E676 / Amber #FFAB00 -> 70-85°C Flame Orange #FF6D00 -> >85°C Crimson #FF1744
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
        KeyboardEffectMode previousMode;
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            previousMode = _activeMode;
            oldCts = _cts;
            _cts = null;

            _activeMode = mode;
            _baseColor = baseColor;
            _speed = speed;
            _allZones = allZones;
        }

        CancelQuietly(oldCts);

        if (mode == KeyboardEffectMode.Static)
        {
            if (previousMode != KeyboardEffectMode.Static)
                LogModeEvent(ControlAction.Applied, previousMode.ToString(), "Static", "Software lighting effect stopped (returned to Static).");
            return;
        }

        if (!_isKeyboardUnlocked())
            throw new InvalidOperationException("Unlock Keyboard Control before starting a software lighting effect.");

        var cts = new CancellationTokenSource();
        lock (_gate)
        {
            _cts = cts;
            _loopTask = Task.Run(() => RunLoopAsync(mode, tempProvider, cts.Token));
        }

        LogModeEvent(
            ControlAction.Applied,
            previousMode.ToString(),
            $"{mode} ({speed})",
            $"Software lighting engine started ({_frameInterval.TotalMilliseconds:0}ms interval).");
    }

    public void UpdateBaseColor(RgbColor baseColor)
    {
        lock (_gate)
            _baseColor = baseColor;
    }

    public void UpdateSpeed(KeyboardEffectSpeed speed)
    {
        lock (_gate)
            _speed = speed;
    }

    public void StopEffect()
    {
        CancellationTokenSource? oldCts;
        KeyboardEffectMode previousMode;
        lock (_gate)
        {
            previousMode = _activeMode;
            oldCts = _cts;
            _cts = null;
            _activeMode = KeyboardEffectMode.Static;
        }

        CancelQuietly(oldCts);

        if (previousMode != KeyboardEffectMode.Static)
        {
            LogModeEvent(
                ControlAction.Applied,
                previousMode.ToString(),
                "Static",
                "Software lighting engine stopped.");
        }
    }

    private async Task RunLoopAsync(
        KeyboardEffectMode mode,
        Func<double?> tempProvider,
        CancellationToken token)
    {
        var phase = 0.0;
        var hue = 0.0;
        using var timer = new PeriodicTimer(_frameInterval);

        try
        {
            while (await timer.WaitForNextTickAsync(token).ConfigureAwait(false))
            {
                if (!_isKeyboardUnlocked())
                {
                    StopEffect();
                    return;
                }

                bool paused;
                KeyboardEffectSpeed speed;
                RgbColor baseColor;
                bool allZones;
                lock (_gate)
                {
                    paused = _isPaused;
                    speed = _speed;
                    baseColor = _baseColor;
                    allZones = _allZones;
                }

                if (paused)
                    continue;

                // Never overlap or queue frames if an IOCTL write is slow.
                if (Interlocked.CompareExchange(ref _isFrameInFlight, 1, 0) != 0)
                    continue;

                try
                {
                    var stepMultiplier = speed switch
                    {
                        KeyboardEffectSpeed.Slow => 0.55,
                        KeyboardEffectSpeed.Fast => 1.9,
                        _ => 1.0
                    };

                    RgbColor frameColor;
                    switch (mode)
                    {
                        case KeyboardEffectMode.Breathing:
                            frameColor = ComputeBreathingColor(baseColor, phase);
                            phase = (phase + 0.14 * stepMultiplier) % (Math.PI * 2.0);
                            break;
                        case KeyboardEffectMode.SpectrumCycle:
                            frameColor = ComputeSpectrumColor(hue);
                            hue = (hue + 2.8 * stepMultiplier) % 360.0;
                            break;
                        case KeyboardEffectMode.ThermalReactive:
                            var temp = tempProvider();
                            frameColor = ComputeThermalColor(temp ?? 45.0);
                            break;
                        default:
                            return;
                    }

                    SendFrameColor(frameColor, allZones);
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

    private void SendFrameColor(RgbColor color, bool allZones)
    {
        var zone1 = Clv0001KeyboardPacketBuilder.BuildRgbColorInput(
            Clv0001KeyboardPacketBuilder.Zone1SubCommand,
            color.R, color.G, color.B);
        _ = _channel.WriteKeyboardInput(Clv0001KeyboardPacketBuilder.KeyboardCommandId, zone1);

        if (allZones)
        {
            var all = Clv0001KeyboardPacketBuilder.BuildRgbColorInput(
                Clv0001KeyboardPacketBuilder.AllZonesSubCommand,
                color.R, color.G, color.B);
            _ = _channel.WriteKeyboardInput(Clv0001KeyboardPacketBuilder.KeyboardCommandId, all);
        }
    }

    private void OnSessionSwitch(object sender, SessionSwitchEventArgs e)
    {
        lock (_gate)
        {
            _isPaused = e.Reason switch
            {
                SessionSwitchReason.SessionLock or SessionSwitchReason.SessionLogoff => true,
                SessionSwitchReason.SessionUnlock or SessionSwitchReason.SessionLogon => false,
                _ => _isPaused
            };
        }
    }

    private void OnPowerModeChanged(object sender, PowerModeChangedEventArgs e)
    {
        lock (_gate)
        {
            _isPaused = e.Mode switch
            {
                PowerModes.Suspend => true,
                PowerModes.Resume => false,
                _ => _isPaused
            };
        }
    }

    private void LogModeEvent(ControlAction action, string previousValue, string targetValue, string detail)
    {
        _auditLog.Write(new ControlAuditEntry(
            DateTimeOffset.UtcNow,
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

    private static void CancelQuietly(CancellationTokenSource? cts)
    {
        if (cts is null)
            return;

        try { cts.Cancel(); }
        catch (ObjectDisposedException) { }
        try { cts.Dispose(); }
        catch (ObjectDisposedException) { }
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
