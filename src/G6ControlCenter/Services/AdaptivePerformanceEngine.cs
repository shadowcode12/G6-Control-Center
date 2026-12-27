using G6ControlCenter.Models;

namespace G6ControlCenter.Services;

/// <summary>
/// Pure, unit-testable adaptive performance state machine (Smart Auto v2) with:
/// - EMA load smoothing (alpha = 0.35) to ignore brief 1s spikes
/// - Thermal-aware guardrail (MaxTempC >= 82°C sustained 8s -> Editing/High-Cooling)
/// - Anti-flapping hysteresis (scale-up dwell / 25s scale-down cooldown)
/// - Zero-flicker AC/Battery-only display refresh switching
/// </summary>
public sealed class AdaptivePerformanceEngine
{
    public const double EmaAlpha = 0.35;
    public const double ThermalEscalateThresholdC = 82.0;
    public const double ThermalReleaseThresholdC = 70.0;
    public const double ThermalCooldownHoldC = 68.0;
    public const double ThermalCooldownClearC = 65.0;
    public const double UserIdleEcoSeconds = 300.0;
    public const double FullscreenGameMinDgpuLoadPercent = 20.0;

    public static readonly TimeSpan ScaleUpDwell = TimeSpan.FromSeconds(6);
    public static readonly TimeSpan GamingGpuDwell = TimeSpan.FromSeconds(5);
    public static readonly TimeSpan ForegroundAppDwell = TimeSpan.FromSeconds(3);
    public static readonly TimeSpan ThermalGuardrailDwell = TimeSpan.FromSeconds(6);
    public static readonly TimeSpan ThermalCooldownClearDuration = TimeSpan.FromSeconds(15);
    public static readonly TimeSpan ScaleDownCooldown = TimeSpan.FromSeconds(25);

    private static readonly string[] DefaultGameProcesses =
    [
        "cod", "valorant", "cs2", "cyberpunk2077",
        "eldenring", "gta5", "r5apex", "phantomblade"
    ];

    private static readonly string[] DefaultEditingProcesses =
    [
        "premiere", "resolve", "afterfx", "blender",
        "obs64", "devenv", "msbuild", "handbrake"
    ];

    private SmartAutoConfig _config;
    private bool? _lastAcPowerState;
    private AdaptiveTier? _pendingTier;
    private DateTimeOffset _pendingSinceUtc;
    private string _pendingReason = string.Empty;

    private bool _hasEmaSample;
    private double _smoothedCpuLoad;
    private double _smoothedGpuLoad;
    private DateTimeOffset? _highTempSinceUtc;
    private bool _thermalGuardrailActive;
    private DateTimeOffset? _coolTempSinceUtc;
    private bool _thermalCooldownHoldActive;

    public AdaptivePerformanceEngine(SmartAutoConfig? config = null)
    {
        _config = config ?? new SmartAutoConfig();
    }

    public AdaptiveTier CurrentAppliedTier { get; private set; } = AdaptiveTier.Study;
    public string LastReason { get; private set; } = "Initialized (Study)";
    public bool AutoSwitchRefreshOnPowerChange => _config.AutoSwitchRefreshOnPowerChange;
    public double SmoothedCpuLoadPercent => _smoothedCpuLoad;
    public double SmoothedGpuLoadPercent => _smoothedGpuLoad;
    public bool IsThermalGuardrailActive => _thermalGuardrailActive;
    public bool IsThermalCooldownHoldActive => _thermalCooldownHoldActive;

    public void UpdateConfig(SmartAutoConfig config)
    {
        _config = config ?? throw new ArgumentNullException(nameof(config));
    }

    public static string NormalizeProcessName(string? name)
    {
        if (string.IsNullOrWhiteSpace(name))
            return string.Empty;

        var trimmed = name.Trim();
        if (trimmed.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
            trimmed = trimmed[..^4];
        return trimmed.ToLowerInvariant();
    }

    public AdaptiveTierDecision Evaluate(AdaptiveTelemetrySnapshot snapshot)
    {
        ArgumentNullException.ThrowIfNull(snapshot);

        // 0. Smooth CPU / GPU utilization with Exponential Moving Average (alpha = 0.35)
        if (!_hasEmaSample)
        {
            _smoothedCpuLoad = snapshot.CpuLoadPercent;
            _smoothedGpuLoad = snapshot.IsDgpuActive ? snapshot.Gpu3DLoadPercent : 0.0;
            _hasEmaSample = true;
        }
        else
        {
            _smoothedCpuLoad = EmaAlpha * snapshot.CpuLoadPercent + (1.0 - EmaAlpha) * _smoothedCpuLoad;
            var gpuSample = snapshot.IsDgpuActive ? snapshot.Gpu3DLoadPercent : 0.0;
            _smoothedGpuLoad = EmaAlpha * gpuSample + (1.0 - EmaAlpha) * _smoothedGpuLoad;
        }

        // 1. Detect AC <-> DC power-line transition (ONLY place display refresh rate may switch)
        var shouldSwitchRefresh = false;
        uint? targetRefresh = null;
        if (_lastAcPowerState.HasValue && _lastAcPowerState.Value != snapshot.IsOnAcPower)
        {
            if (_config.AutoSwitchRefreshOnPowerChange)
            {
                shouldSwitchRefresh = true;
                targetRefresh = snapshot.IsOnAcPower ? 165u : 60u;
            }
        }
        _lastAcPowerState = snapshot.IsOnAcPower;

        // 2. On DC Battery: immediately force Study / Battery Saver tier
        if (!snapshot.IsOnAcPower)
        {
            _pendingTier = null;
            _highTempSinceUtc = null;
            _thermalGuardrailActive = false;
            _coolTempSinceUtc = null;
            _thermalCooldownHoldActive = false;
            var isTransition = CurrentAppliedTier != AdaptiveTier.Study;
            CurrentAppliedTier = AdaptiveTier.Study;
            LastReason = "On Battery";
            return new AdaptiveTierDecision(AdaptiveTier.Study, LastReason, isTransition, shouldSwitchRefresh, targetRefresh);
        }

        // 3. Evaluate thermal-aware guardrail on AC power
        if (snapshot.MaxTempC is double maxTemp)
        {
            if (maxTemp >= ThermalEscalateThresholdC)
            {
                _highTempSinceUtc ??= snapshot.TimestampUtc;
                if (snapshot.TimestampUtc - _highTempSinceUtc.Value >= ThermalGuardrailDwell)
                    _thermalGuardrailActive = true;
            }
            else if (maxTemp < ThermalReleaseThresholdC)
            {
                _highTempSinceUtc = null;
                _thermalGuardrailActive = false;
            }
            else
            {
                // Between 70°C and 82°C: reset escalation timer if not yet active, keep active if already triggered.
                if (!_thermalGuardrailActive)
                    _highTempSinceUtc = null;
            }
            // Thermal Cooldown Guard: prevent Silent Study fan drop while >= 68°C until < 65°C for 15s
            if (maxTemp >= ThermalCooldownHoldC)
            {
                _thermalCooldownHoldActive = true;
                _coolTempSinceUtc = null;
            }
            else if (maxTemp < ThermalCooldownClearC)
            {
                _coolTempSinceUtc ??= snapshot.TimestampUtc;
                if (snapshot.TimestampUtc - _coolTempSinceUtc.Value >= ThermalCooldownClearDuration)
                    _thermalCooldownHoldActive = false;
            }
            else
            {
                _coolTempSinceUtc = null;
            }
        }
        else
        {
            _highTempSinceUtc = null;
            _thermalGuardrailActive = false;
            _coolTempSinceUtc = null;
            _thermalCooldownHoldActive = false;
        }

        // 4. Determine candidate tier on AC power using smoothed utilization + thermal guardrail
        var (candidateTier, reason, dwellRequired) = ClassifyAcTier(snapshot);

        // Thermal guardrail overrides light tiers immediately once sustained 6s
        if (_thermalGuardrailActive && candidateTier < AdaptiveTier.Editing)
        {
            candidateTier = AdaptiveTier.Editing;
            reason = $"Thermal guardrail ({snapshot.MaxTempC:0}°C)";
            dwellRequired = TimeSpan.Zero;
        }
        else if (_thermalCooldownHoldActive && candidateTier == AdaptiveTier.Study)
        {
            candidateTier = AdaptiveTier.Entertainment;
            reason = $"Thermal cooldown hold ({snapshot.MaxTempC:0}°C)";
            dwellRequired = ScaleDownCooldown;
        }
        else if (snapshot.IsDisplayOff && !_thermalGuardrailActive)
        {
            candidateTier = AdaptiveTier.Study;
            reason = "Display Off · Eco";
            dwellRequired = TimeSpan.Zero;
        }
        else if (snapshot.UserIdleSeconds >= UserIdleEcoSeconds &&
                 _smoothedCpuLoad < 20.0 &&
                 (!snapshot.IsDgpuActive || _smoothedGpuLoad < 15.0) &&
                 !_thermalGuardrailActive)
        {
            candidateTier = AdaptiveTier.Study;
            reason = "Idle 5m+ · Eco";
            dwellRequired = TimeSpan.Zero;
        }

        if (candidateTier == CurrentAppliedTier)
        {
            _pendingTier = null;
            LastReason = reason;
            return new AdaptiveTierDecision(CurrentAppliedTier, reason, IsTransition: false, shouldSwitchRefresh, targetRefresh);
        }

        // 5. Enforce anti-flapping hysteresis (honor immediate TimeSpan.Zero overrides for thermal/display-off/idle-eco)
        var isScaleUp = candidateTier > CurrentAppliedTier;
        var requiredDwell = dwellRequired == TimeSpan.Zero
            ? TimeSpan.Zero
            : isScaleUp ? dwellRequired : ScaleDownCooldown;

        if (requiredDwell == TimeSpan.Zero)
        {
            CurrentAppliedTier = candidateTier;
            LastReason = reason;
            _pendingTier = null;
            return new AdaptiveTierDecision(CurrentAppliedTier, LastReason, IsTransition: true, shouldSwitchRefresh, targetRefresh);
        }

        if (_pendingTier != candidateTier)
        {
            _pendingTier = candidateTier;
            _pendingSinceUtc = snapshot.TimestampUtc;
            _pendingReason = reason;
            return new AdaptiveTierDecision(CurrentAppliedTier, reason, IsTransition: false, shouldSwitchRefresh, targetRefresh);
        }

        var elapsed = snapshot.TimestampUtc - _pendingSinceUtc;
        if (elapsed >= requiredDwell)
        {
            CurrentAppliedTier = candidateTier;
            LastReason = _pendingReason;
            _pendingTier = null;
            return new AdaptiveTierDecision(CurrentAppliedTier, LastReason, IsTransition: true, shouldSwitchRefresh, targetRefresh);
        }

        var remaining = (int)Math.Ceiling((requiredDwell - elapsed).TotalSeconds);
        LastReason = isScaleUp
            ? $"{reason} (verifying {remaining}s)"
            : $"{reason} (cooling {remaining}s)";
        return new AdaptiveTierDecision(CurrentAppliedTier, LastReason, IsTransition: false, shouldSwitchRefresh, targetRefresh);
    }

    public void ResetTo(AdaptiveTier tier, string reason)
    {
        CurrentAppliedTier = tier;
        LastReason = reason;
        _pendingTier = null;
        _highTempSinceUtc = null;
        _thermalGuardrailActive = false;
        _coolTempSinceUtc = null;
        _thermalCooldownHoldActive = false;
        _hasEmaSample = false;
        _smoothedCpuLoad = 0;
        _smoothedGpuLoad = 0;
    }

    private (AdaptiveTier Tier, string Reason, TimeSpan Dwell) ClassifyAcTier(AdaptiveTelemetrySnapshot snapshot)
    {
        var proc = NormalizeProcessName(snapshot.ForegroundProcessName);

        if (!string.IsNullOrEmpty(proc) && IsGameProcess(proc))
            return (AdaptiveTier.Gaming, $"Game process ({proc}.exe)", ForegroundAppDwell);

        // Fullscreen D3D game detection (requires active dGPU load so fullscreen video on iGPU routes to Entertainment)
        if (snapshot.IsFullscreenD3D)
        {
            if (snapshot.IsDgpuActive && _smoothedGpuLoad >= FullscreenGameMinDgpuLoadPercent)
                return (AdaptiveTier.Gaming, $"Fullscreen D3D game (dGPU {_smoothedGpuLoad:0}%)", ForegroundAppDwell);
            return (AdaptiveTier.Entertainment, "Fullscreen video / iGPU", ScaleUpDwell);
        }

        // External HDMI / awake dGPU protection: require >= 45% sustained 3D load
        if (snapshot.IsDgpuActive && _smoothedGpuLoad >= 45.0)
            return (AdaptiveTier.Gaming, $"dGPU {_smoothedGpuLoad:0}%", GamingGpuDwell);

        if (!string.IsNullOrEmpty(proc) && IsEditingProcess(proc))
            return (AdaptiveTier.Editing, $"Editing app ({proc}.exe)", ForegroundAppDwell);

        if (_smoothedCpuLoad >= 65.0 && (!snapshot.IsDgpuActive || _smoothedGpuLoad < 45.0))
            return (AdaptiveTier.Editing, $"CPU {_smoothedCpuLoad:0}%", ScaleUpDwell);

        if (_smoothedCpuLoad >= 25.0 || (snapshot.IsDgpuActive && _smoothedGpuLoad >= 15.0))
        {
            var reason = snapshot.IsDgpuActive && _smoothedGpuLoad >= 15.0
                ? $"dGPU {_smoothedGpuLoad:0}%"
                : $"CPU {_smoothedCpuLoad:0}%";
            return (AdaptiveTier.Entertainment, reason, ScaleUpDwell);
        }

        return (AdaptiveTier.Study, $"AC Light Load (CPU {_smoothedCpuLoad:0}%)", ScaleDownCooldown);
    }

    private bool IsGameProcess(string normalizedProc) =>
        DefaultGameProcesses.Contains(normalizedProc, StringComparer.OrdinalIgnoreCase) ||
        _config.CustomGameProcesses.Any(p => string.Equals(NormalizeProcessName(p), normalizedProc, StringComparison.OrdinalIgnoreCase));

    private bool IsEditingProcess(string normalizedProc) =>
        DefaultEditingProcesses.Contains(normalizedProc, StringComparer.OrdinalIgnoreCase) ||
        _config.CustomEditingProcesses.Any(p => string.Equals(NormalizeProcessName(p), normalizedProc, StringComparison.OrdinalIgnoreCase));
}
