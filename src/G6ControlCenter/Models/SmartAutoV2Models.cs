namespace G6ControlCenter.Models;

/// <summary>
/// Explicit fan floor ordering: Silent (0) &lt; Balanced (1) &lt; HighCooling (2) &lt; Gaming (3).
/// FirmwareAuto (-1) is reserved strictly as the safe fallback when thermal sensors are stale/unavailable.
/// </summary>
public enum SmartAutoFanFloor
{
    FirmwareAuto = -1,
    Silent = 0,
    Balanced = 1,
    HighCooling = 2,
    Gaming = 3
}

public sealed record SmartAutoSensorSnapshot(
    bool IsOnAcPower,
    bool IsManuallyPaused,
    bool FansUnlocked,
    bool CpuPowerUnlocked,
    bool GpuTuningUnlocked,
    bool OptimizerUnlocked,
    double? CpuLoadPercent,
    double? CpuTempC,
    bool IsCpuTempValid,
    double? GpuTempC,
    bool IsGpuTempValid,
    double? Gpu3DLoadPercent,
    bool IsGpuLoadValid,
    bool IsDgpuActive,
    bool IsDgpuAsleep,
    string ForegroundProcessName,
    int ForegroundProcessId,
    bool IsFullscreenD3D,
    bool IsBorderlessFullscreen,
    bool IsMediaOrDisplayAwake,
    bool IsDisplayOff,
    double UserIdleSeconds,
    bool IsTrackedProcessAliveAndBusy = false,
    bool IsInternalPanelTarget = true,
    bool IsTrackedProcessAlive = true,
    Services.DgpuPowerState DgpuPowerState = Services.DgpuPowerState.Unknown);

public sealed class SmartAutoEngineState
{
    public AdaptiveTier CurrentTier { get; set; } = AdaptiveTier.Study;
    public SmartAutoFanFloor EffectiveFanFloor { get; set; } = SmartAutoFanFloor.Silent;

    public bool IsCpuThermalBoostActive { get; set; }
    public DateTimeOffset? CpuHighTempSinceUtc { get; set; }
    public DateTimeOffset? CpuCoolTempSinceUtc { get; set; }

    public bool IsGpuThermalBoostActive { get; set; }
    public DateTimeOffset? GpuHighTempSinceUtc { get; set; }
    public DateTimeOffset? GpuCoolTempSinceUtc { get; set; }

    public bool IsCooldownFloorActive { get; set; }
    public DateTimeOffset? CooldownClearSinceUtc { get; set; }

    public AdaptiveTier? PendingTier { get; set; }
    public DateTimeOffset? PendingTierSinceUtc { get; set; }
    public string PendingReason { get; set; } = string.Empty;

    public int? TrackedWorkloadPid { get; set; }
    public string? TrackedWorkloadProcessName { get; set; }
    public AdaptiveTier? TrackedWorkloadTier { get; set; }
    public DateTimeOffset? TrackedWorkloadIdleSinceUtc { get; set; }

    public bool? LastDebouncedAcPower { get; set; }
    public bool? PendingAcPower { get; set; }
    public DateTimeOffset? PendingAcPowerSinceUtc { get; set; }
    public bool IsRefresh60DeferredForFullscreenGame { get; set; }

    public bool HasEmaSample { get; set; }
    public double SmoothedCpuLoad { get; set; }
    public double SmoothedGpuLoad { get; set; }

    public void Reset()
    {
        CurrentTier = AdaptiveTier.Study;
        EffectiveFanFloor = SmartAutoFanFloor.Silent;
        IsCpuThermalBoostActive = false;
        CpuHighTempSinceUtc = null;
        CpuCoolTempSinceUtc = null;
        IsGpuThermalBoostActive = false;
        GpuHighTempSinceUtc = null;
        GpuCoolTempSinceUtc = null;
        IsCooldownFloorActive = false;
        CooldownClearSinceUtc = null;
        PendingTier = null;
        PendingTierSinceUtc = null;
        PendingReason = string.Empty;
        TrackedWorkloadPid = null;
        TrackedWorkloadProcessName = null;
        TrackedWorkloadTier = null;
        TrackedWorkloadIdleSinceUtc = null;
        LastDebouncedAcPower = null;
        PendingAcPower = null;
        PendingAcPowerSinceUtc = null;
        IsRefresh60DeferredForFullscreenGame = false;
        HasEmaSample = false;
        SmoothedCpuLoad = 0;
        SmoothedGpuLoad = 0;
    }
}

public sealed record SmartAutoDecision(
    AdaptiveTier PowerTier,
    SmartAutoFanFloor EffectiveFan,
    SmartAutoFanFloor TierFan,
    SmartAutoFanFloor ThermalFloorFan,
    SmartAutoFanFloor CooldownFloorFan,
    bool IsTierTransition,
    bool IsFanFloorTransition,
    AdaptiveTier? PreviousTier,
    SmartAutoFanFloor? PreviousFan,
    bool ShouldSwitchRefreshRate,
    uint? TargetRefreshRateHz,
    bool ApplyFans,
    bool ApplyCpuPower,
    bool ApplyGpuTuning,
    bool ApplyOptimizer,
    bool IsPaused,
    bool SensorsStale,
    string Reason);

public sealed record SmartAutoApplyRequest(
    SmartAutoDecision Decision,
    SmartAutoSensorSnapshot Snapshot,
    DateTimeOffset CreatedAtUtc);
