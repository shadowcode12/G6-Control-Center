using G6ControlCenter.Models;

namespace G6ControlCenter.Services;

public interface IKeyboardLightingService
{
    event EventHandler? StateChanged;
    KeyboardLightingState CurrentState { get; }
    string StatusMessage { get; }
    Task<SystemControlOperationResult> SetBrightnessAsync(KeyboardBrightnessLevel level, CancellationToken cancellationToken = default);
    Task<SystemControlOperationResult> SetRgbColorAsync(byte r, byte g, byte b, bool allZones = true, CancellationToken cancellationToken = default, string? colorName = null);
    Task<SystemControlOperationResult> SetEffectAsync(KeyboardLightingEffect effect, CancellationToken cancellationToken = default);
    Task<SystemControlOperationResult> SetSleepTimerAsync(int seconds, CancellationToken cancellationToken = default);
    Task<SystemControlOperationResult> SetBootEffectAsync(bool enabled, CancellationToken cancellationToken = default);
    Task<SystemControlOperationResult> ResetToDefaultAsync(CancellationToken cancellationToken = default);
}

public sealed class Clv0001KeyboardLightingService : IKeyboardLightingService
{
    private readonly IClv0001SystemControlChannel _channel;
    private readonly IControlAuditLog _auditLog;
    private readonly Func<bool> _isUnlocked;
    private readonly object _gate = new();
    private const int MaxQueuedOperations = 32;
    private readonly object _queueGate = new();
    private int _queuedOperations;
    private Task _operationTail = Task.CompletedTask;
    private KeyboardLightingState _currentState = KeyboardLightingState.Default;
    private string _statusMessage = "Keyboard lighting ready (unlock hardware control to apply changes).";

    public Clv0001KeyboardLightingService(
        IClv0001SystemControlChannel channel,
        IControlAuditLog auditLog,
        Func<bool> isUnlocked)
    {
        _channel = channel ?? throw new ArgumentNullException(nameof(channel));
        _auditLog = auditLog ?? throw new ArgumentNullException(nameof(auditLog));
        _isUnlocked = isUnlocked ?? throw new ArgumentNullException(nameof(isUnlocked));
    }

    public event EventHandler? StateChanged;
    public KeyboardLightingState CurrentState { get { lock (_gate) return _currentState; } }
    public string StatusMessage { get { lock (_gate) return _statusMessage; } }

    public Task<SystemControlOperationResult> SetBrightnessAsync(KeyboardBrightnessLevel level, CancellationToken cancellationToken = default) =>
        RunSerialized(() => SetBrightnessCore(level), cancellationToken);

    public Task<SystemControlOperationResult> SetRgbColorAsync(byte r, byte g, byte b, bool allZones = true, CancellationToken cancellationToken = default, string? colorName = null) =>
        RunSerialized(() => SetRgbColorCore(r, g, b, allZones, colorName), cancellationToken);

    public Task<SystemControlOperationResult> SetEffectAsync(KeyboardLightingEffect effect, CancellationToken cancellationToken = default) =>
        RunSerialized(() => SetEffectCore(effect), cancellationToken);

    public Task<SystemControlOperationResult> SetSleepTimerAsync(int seconds, CancellationToken cancellationToken = default) =>
        RunSerialized(() => SetSleepTimerCore(seconds), cancellationToken);

    public Task<SystemControlOperationResult> SetBootEffectAsync(bool enabled, CancellationToken cancellationToken = default) =>
        RunSerialized(() => SetBootEffectCore(enabled), cancellationToken);

    public Task<SystemControlOperationResult> ResetToDefaultAsync(CancellationToken cancellationToken = default) =>
        RunSerialized(ResetToDefaultCore, cancellationToken);

    private SystemControlOperationResult SetBrightnessCore(KeyboardBrightnessLevel level)
    {
        EnsureUnlocked();
        var input = Clv0001KeyboardPacketBuilder.BuildBrightnessInput(level);
        var previous = _currentState.BrightnessLabel;
        var nextState = _currentState with { Brightness = level };
        var result = WriteAudited(
            "CLV0001 keyboard brightness (0x67/0xF4)",
            previous,
            nextState.BrightnessLabel,
            () => _channel.WriteKeyboardInput(Clv0001KeyboardPacketBuilder.KeyboardCommandId, input));
        if (!result.Succeeded)
        {
            _statusMessage = $"Failed to set keyboard brightness: {result.Message}";
            return new SystemControlOperationResult(false, _statusMessage);
        }

        _currentState = nextState;
        _statusMessage = $"Keyboard brightness set to {_currentState.BrightnessLabel}.";
        return new SystemControlOperationResult(true, _statusMessage);
    }

    private SystemControlOperationResult SetRgbColorCore(byte r, byte g, byte b, bool allZones, string? colorName = null)
    {
        EnsureUnlocked();
        var resolvedName = string.IsNullOrWhiteSpace(colorName) ? $"#{r:X2}{g:X2}{b:X2}" : colorName;
        var previous = $"{_currentState.ColorName} {_currentState.HexColor} ({(_currentState.AllZones ? "All Zones" : "Zone 1")})";
        var targetHex = $"#{r:X2}{g:X2}{b:X2}";
        var targetLabel = $"{resolvedName} {targetHex} ({(allZones ? "All Zones" : "Zone 1")})";

        var zone1Input = Clv0001KeyboardPacketBuilder.BuildRgbColorInput(Clv0001KeyboardPacketBuilder.Zone1SubCommand, r, g, b);
        var zone1Result = WriteAudited(
            "CLV0001 keyboard RGB (0x67/0xF0)",
            previous,
            targetLabel,
            () => _channel.WriteKeyboardInput(Clv0001KeyboardPacketBuilder.KeyboardCommandId, zone1Input));
        if (!zone1Result.Succeeded)
        {
            _statusMessage = $"Failed to set keyboard RGB color: {zone1Result.Message}";
            return new SystemControlOperationResult(false, _statusMessage);
        }

        if (allZones)
        {
            var allInput = Clv0001KeyboardPacketBuilder.BuildRgbColorInput(Clv0001KeyboardPacketBuilder.AllZonesSubCommand, r, g, b);
            var allResult = WriteAudited(
                "CLV0001 keyboard RGB (0x67/0xF6)",
                previous,
                targetLabel,
                () => _channel.WriteKeyboardInput(Clv0001KeyboardPacketBuilder.KeyboardCommandId, allInput));
            if (!allResult.Succeeded)
            {
                _statusMessage = $"Zone 1 updated, but all-zone RGB write failed: {allResult.Message}";
                return new SystemControlOperationResult(false, _statusMessage);
            }
        }

        _currentState = _currentState with
        {
            R = r,
            G = g,
            B = b,
            AllZones = allZones,
            Effect = KeyboardLightingEffect.Static,
            ColorName = resolvedName
        };
        _statusMessage = $"Keyboard color set to {targetLabel} (Static).";
        return new SystemControlOperationResult(true, _statusMessage);
    }

    private SystemControlOperationResult SetEffectCore(KeyboardLightingEffect effect)
    {
        EnsureUnlocked();
        if (effect == KeyboardLightingEffect.Static)
            return SetRgbColorCore(_currentState.R, _currentState.G, _currentState.B, _currentState.AllZones, _currentState.ColorName);

        var input = Clv0001KeyboardPacketBuilder.BuildEffectInput(effect);
        var previous = _currentState.EffectLabel;
        var nextState = _currentState with { Effect = effect };
        var result = WriteAudited(
            $"CLV0001 keyboard effect (0x67/{nextState.EffectLabel})",
            previous,
            nextState.EffectLabel,
            () => _channel.WriteKeyboardInput(Clv0001KeyboardPacketBuilder.KeyboardCommandId, input));
        if (!result.Succeeded)
        {
            _statusMessage = $"Failed to set keyboard lighting effect: {result.Message}";
            return new SystemControlOperationResult(false, _statusMessage);
        }

        _currentState = nextState;
        _statusMessage = $"Keyboard effect set to {_currentState.EffectLabel}. Select any color swatch to return to Static.";
        return new SystemControlOperationResult(true, _statusMessage);
    }

    private SystemControlOperationResult ResetToDefaultCore()
    {
        EnsureUnlocked();
        var colorResult = SetRgbColorCore(0xFF, 0xFF, 0xFF, allZones: true, colorName: "Pure White");
        if (!colorResult.Succeeded)
            return colorResult;

        var brightnessResult = SetBrightnessCore(KeyboardBrightnessLevel.Percent50);
        if (!brightnessResult.Succeeded)
            return brightnessResult;

        var sleepResult = SetSleepTimerCore(0);
        if (!sleepResult.Succeeded)
            return sleepResult;

        _currentState = KeyboardLightingState.Default;
        _statusMessage = "Restored Keyboard Default: Static · Pure White (#FFFFFF) · 50% brightness · Sleep Timer Off.";
        return new SystemControlOperationResult(true, _statusMessage);
    }

    private SystemControlOperationResult SetSleepTimerCore(int seconds)
    {
        EnsureUnlocked();
        var input = Clv0001KeyboardPacketBuilder.BuildSleepTimerInput(seconds);
        var previous = _currentState.SleepTimerLabel;
        var nextState = _currentState with { SleepTimerSeconds = seconds };
        var result = WriteAudited(
            "CLV0001 keyboard sleep timer (0x79/0x18)",
            previous,
            nextState.SleepTimerLabel,
            () => _channel.WriteKeyboardInput(Clv0001KeyboardPacketBuilder.SystemWmiCommandId, input));
        if (!result.Succeeded)
        {
            _statusMessage = $"Failed to set keyboard sleep timer: {result.Message}";
            return new SystemControlOperationResult(false, _statusMessage);
        }

        _currentState = nextState;
        _statusMessage = $"Keyboard backlight sleep timer set to {_currentState.SleepTimerLabel}.";
        return new SystemControlOperationResult(true, _statusMessage);
    }

    private SystemControlOperationResult SetBootEffectCore(bool enabled)
    {
        EnsureUnlocked();
        var input = Clv0001KeyboardPacketBuilder.BuildBootEffectInput(enabled);
        var previous = _currentState.BootEffectEnabled ? "On" : "Off";
        var target = enabled ? "On" : "Off";
        var result = WriteAudited(
            "CLV0001 keyboard boot effect (0x79/0x1E)",
            previous,
            target,
            () => _channel.WriteKeyboardInput(Clv0001KeyboardPacketBuilder.SystemWmiCommandId, input));
        if (!result.Succeeded)
        {
            _statusMessage = $"Failed to set keyboard boot effect: {result.Message}";
            return new SystemControlOperationResult(false, _statusMessage);
        }

        _currentState = _currentState with { BootEffectEnabled = enabled };
        _statusMessage = $"Keyboard boot effect turned {target}.";
        return new SystemControlOperationResult(true, _statusMessage);
    }

    private Clv0001IoctlResult WriteAudited(
        string controlType,
        string previousValue,
        string targetValue,
        Func<Clv0001IoctlResult> write)
    {
        _auditLog.Write(new ControlAuditEntry(
            DateTimeOffset.UtcNow,
            controlType,
            ControlAction.Requested,
            previousValue,
            targetValue,
            "CLV0001 keyboard control requested."));

        var result = write();
        _auditLog.Write(new ControlAuditEntry(
            DateTimeOffset.UtcNow,
            controlType,
            result.Succeeded ? ControlAction.Applied : ControlAction.Failed,
            previousValue,
            targetValue,
            result.Message));
        return result;
    }

    private void EnsureUnlocked()
    {
        if (!_isUnlocked())
            throw new InvalidOperationException("Unlock hardware control for this session before changing keyboard lighting.");
    }

    private Task<SystemControlOperationResult> RunSerialized(
        Func<SystemControlOperationResult> operation,
        CancellationToken cancellationToken)
    {
        lock (_queueGate)
        {
            if (_queuedOperations >= MaxQueuedOperations)
                return Task.FromResult(new SystemControlOperationResult(false, "Keyboard lighting queue busy; try again shortly."));

            _queuedOperations++;
            var next = _operationTail.ContinueWith(_ =>
            {
                try
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    SystemControlOperationResult result;
                    lock (_gate)
                        result = operation();
                    StateChanged?.Invoke(this, EventArgs.Empty);
                    return result;
                }
                finally
                {
                    lock (_queueGate)
                        _queuedOperations--;
                }
            }, CancellationToken.None, TaskContinuationOptions.None, TaskScheduler.Default);
            _operationTail = next.ContinueWith(_ => { }, CancellationToken.None, TaskContinuationOptions.None, TaskScheduler.Default);
            return next;
        }
    }
}
