using G6ControlCenter.Models;

namespace G6ControlCenter.Services;

/// <summary>
/// Pure, unit-testable adaptive performance state machine with anti-flapping hysteresis
/// and zero-flicker AC/Battery-only display refresh switching.
/// </summary>
public sealed class AdaptivePerformanceEngine
{
    public static readonly TimeSpan ScaleUpDwell = TimeSpan.FromSeconds(6);
    public static readonly TimeSpan GamingGpuDwell = TimeSpan.FromSeconds(5);
    public static readonly TimeSpan ForegroundAppDwell = TimeSpan.FromSeconds(3);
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

    public AdaptivePerformanceEngine(SmartAutoConfig? config = null)
    {
        _config = config ?? new SmartAutoConfig();
    }

    public AdaptiveTier CurrentAppliedTier { get; private set; } = AdaptiveTier.Study;
    public string LastReason { get; private set; } = "Initialized (Study)";
    public bool AutoSwitchRefreshOnPowerChange => _config.AutoSwitchRefreshOnPowerChange;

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
            var isTransition = CurrentAppliedTier != AdaptiveTier.Study;
            CurrentAppliedTier = AdaptiveTier.Study;
            LastReason = "On Battery";
            return new AdaptiveTierDecision(AdaptiveTier.Study, LastReason, isTransition, shouldSwitchRefresh, targetRefresh);
        }

        // 3. Determine raw candidate tier on AC power
        var (candidateTier, reason, dwellRequired) = ClassifyAcTier(snapshot);

        if (candidateTier == CurrentAppliedTier)
        {
            _pendingTier = null;
            LastReason = reason;
            return new AdaptiveTierDecision(CurrentAppliedTier, reason, IsTransition: false, shouldSwitchRefresh, targetRefresh);
        }

        // 4. Enforce anti-flapping hysteresis (scale-up dwell vs scale-down cooldown)
        var isScaleUp = candidateTier > CurrentAppliedTier;
        var requiredDwell = isScaleUp ? dwellRequired : ScaleDownCooldown;

        if (_pendingTier != candidateTier)
        {
            _pendingTier = candidateTier;
            _pendingSinceUtc = snapshot.TimestampUtc;
            _pendingReason = reason;
            return new AdaptiveTierDecision(CurrentAppliedTier, LastReason, IsTransition: false, shouldSwitchRefresh, targetRefresh);
        }

        var elapsed = snapshot.TimestampUtc - _pendingSinceUtc;
        if (elapsed >= requiredDwell)
        {
            CurrentAppliedTier = candidateTier;
            LastReason = _pendingReason;
            _pendingTier = null;
            return new AdaptiveTierDecision(CurrentAppliedTier, LastReason, IsTransition: true, shouldSwitchRefresh, targetRefresh);
        }

        return new AdaptiveTierDecision(CurrentAppliedTier, LastReason, IsTransition: false, shouldSwitchRefresh, targetRefresh);
    }

    public void ResetTo(AdaptiveTier tier, string reason)
    {
        CurrentAppliedTier = tier;
        LastReason = reason;
        _pendingTier = null;
    }

    private (AdaptiveTier Tier, string Reason, TimeSpan Dwell) ClassifyAcTier(AdaptiveTelemetrySnapshot snapshot)
    {
        var proc = NormalizeProcessName(snapshot.ForegroundProcessName);

        if (!string.IsNullOrEmpty(proc) && IsGameProcess(proc))
            return (AdaptiveTier.Gaming, $"Game process ({proc}.exe)", ForegroundAppDwell);

        if (snapshot.IsDgpuActive && snapshot.Gpu3DLoadPercent >= 45.0)
            return (AdaptiveTier.Gaming, $"dGPU {snapshot.Gpu3DLoadPercent:0}%", GamingGpuDwell);

        if (!string.IsNullOrEmpty(proc) && IsEditingProcess(proc))
            return (AdaptiveTier.Editing, $"Editing app ({proc}.exe)", ForegroundAppDwell);

        if (snapshot.CpuLoadPercent >= 65.0 && (!snapshot.IsDgpuActive || snapshot.Gpu3DLoadPercent < 45.0))
            return (AdaptiveTier.Editing, $"CPU {snapshot.CpuLoadPercent:0}%", ScaleUpDwell);

        if (snapshot.CpuLoadPercent >= 25.0 || (snapshot.IsDgpuActive && snapshot.Gpu3DLoadPercent >= 15.0))
        {
            var reason = snapshot.IsDgpuActive && snapshot.Gpu3DLoadPercent >= 15.0
                ? $"dGPU {snapshot.Gpu3DLoadPercent:0}%"
                : $"CPU {snapshot.CpuLoadPercent:0}%";
            return (AdaptiveTier.Entertainment, reason, ScaleUpDwell);
        }

        return (AdaptiveTier.Study, "Idle / Light Load", ScaleDownCooldown);
    }

    private bool IsGameProcess(string normalizedProc) =>
        DefaultGameProcesses.Contains(normalizedProc, StringComparer.OrdinalIgnoreCase) ||
        _config.CustomGameProcesses.Any(p => string.Equals(NormalizeProcessName(p), normalizedProc, StringComparison.OrdinalIgnoreCase));

    private bool IsEditingProcess(string normalizedProc) =>
        DefaultEditingProcesses.Contains(normalizedProc, StringComparer.OrdinalIgnoreCase) ||
        _config.CustomEditingProcesses.Any(p => string.Equals(NormalizeProcessName(p), normalizedProc, StringComparison.OrdinalIgnoreCase));
}
