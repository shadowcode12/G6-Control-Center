using G6ControlCenter.Models;

namespace G6ControlCenter.Services;

/// <summary>
/// Pure, deterministic Smart Auto v2 evaluator with zero I/O or Win32 side effects.
/// Exact priority order:
/// ManualPause -&gt; SectionLocks -&gt; BatteryPolicy -&gt; AppRules -&gt; Borderless/Fullscreen + Active dGPU -&gt; LoadHeuristics -&gt; IdleEco.
/// Thermal fan floor is computed independently on top for both AC and DC.
/// </summary>
public static class SmartAutoV2Evaluator
{
    public const double EmaAlpha = 0.35;

    // Fan-only thermal boost thresholds (AC + DC)
    public const double CpuThermalEnterC = 85.0;
    public const double CpuThermalExitC = 75.0;
    public const double GpuThermalEnterC = 80.0;
    public const double GpuThermalExitC = 72.0;

    // Cooldown floor thresholds (holds >= Balanced after Gaming/Editing)
    public const double CooldownEnterC = 72.0;
    public const double CooldownExitC = 70.0;

    // Workload load thresholds
    public const double FullscreenGameMinDgpuLoad = 20.0;
    public const double HeavyGpuEditingThreshold = 45.0;
    public const double HeavyCpuEditingThreshold = 65.0;
    public const double LightEntertainmentCpuThreshold = 25.0;
    public const double LightEntertainmentGpuThreshold = 15.0;
    public const double IdleEcoSeconds = 300.0;

    public static readonly TimeSpan ThermalEnterDwell = TimeSpan.FromSeconds(6);
    public static readonly TimeSpan ThermalExitDwell = TimeSpan.FromSeconds(15);
    public static readonly TimeSpan CooldownExitDwell = TimeSpan.FromSeconds(15);
    public static readonly TimeSpan ScaleUpDwell = TimeSpan.FromSeconds(6);
    public static readonly TimeSpan ForegroundAppDwell = TimeSpan.FromSeconds(3);
    public static readonly TimeSpan ScaleDownCooldown = TimeSpan.FromSeconds(25);
    public static readonly TimeSpan TrackedAppStepDownGrace = TimeSpan.FromSeconds(30);
    public static readonly TimeSpan ChargerDebounce = TimeSpan.FromSeconds(2.5);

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

    public static SmartAutoFanFloor GetTierFanFloor(AdaptiveTier tier) => tier switch
    {
        AdaptiveTier.Study => SmartAutoFanFloor.Silent,
        AdaptiveTier.Entertainment => SmartAutoFanFloor.Balanced,
        AdaptiveTier.Editing => SmartAutoFanFloor.HighCooling,
        AdaptiveTier.Gaming => SmartAutoFanFloor.Gaming,
        _ => SmartAutoFanFloor.Balanced
    };

    /// <summary>
    /// Computes Max across valid non-auto fan floors only (Silent &lt; Balanced &lt; HighCooling &lt; Gaming).
    /// FirmwareAuto (-1) is intentionally excluded from Max() ordering.
    /// </summary>
    public static SmartAutoFanFloor MaxFanFloor(params SmartAutoFanFloor[] floors)
    {
        var max = SmartAutoFanFloor.Silent;
        foreach (var floor in floors)
        {
            if (floor == SmartAutoFanFloor.FirmwareAuto)
                continue;
            if (floor > max)
                max = floor;
        }
        return max;
    }

    public static FanCurveProfile BuildMonotonicCurveForFloor(SmartAutoFanFloor floor, FanCurveProfile? factoryAnchor = null)
    {
        var anchor = factoryAnchor is not null && Clv0001FanControlPacketBuilder.ValidateCurve(factoryAnchor, out _)
            ? factoryAnchor
            : FanCurveProfile.Default;

        var t0 = anchor.T0;
        var d0 = anchor.D0;

        // Guarantee strictly monotonic duty progression: Silent < Balanced < HighCooling < Gaming
        return floor switch
        {
            SmartAutoFanFloor.Silent => MakeValidCurve(t0, d0, Math.Max(t0 + 18, 65), Math.Max(d0 + 4, 30), Math.Max(t0 + 35, 82), Math.Max(d0 + 22, 50)),
            SmartAutoFanFloor.Balanced => MakeValidCurve(t0, d0, Math.Max(t0 + 15, 62), Math.Max(d0 + 16, 44), Math.Max(t0 + 30, 80), Math.Max(d0 + 38, 66)),
            SmartAutoFanFloor.HighCooling => MakeValidCurve(t0, d0, Math.Max(t0 + 12, 60), Math.Max(d0 + 28, 56), Math.Max(t0 + 27, 77), Math.Max(d0 + 50, 78)),
            SmartAutoFanFloor.Gaming => MakeValidCurve(t0, d0, Math.Max(t0 + 10, 58), Math.Max(d0 + 40, 68), Math.Max(t0 + 25, 75), Math.Max(d0 + 62, 90)),
            _ => anchor
        };
    }

    public static SmartAutoDecision Evaluate(
        SmartAutoSensorSnapshot snapshot,
        SmartAutoEngineState state,
        DateTimeOffset now,
        SmartAutoConfig? config = null)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        ArgumentNullException.ThrowIfNull(state);
        config ??= new SmartAutoConfig();

        var previousTier = state.CurrentTier;
        var previousFan = state.EffectiveFanFloor;

        // 1. ManualPause — highest priority; never touch hardware or advance transitions.
        if (snapshot.IsManuallyPaused)
        {
            return new SmartAutoDecision(
                PowerTier: state.CurrentTier,
                EffectiveFan: state.EffectiveFanFloor,
                TierFan: GetTierFanFloor(state.CurrentTier),
                ThermalFloorFan: SmartAutoFanFloor.Silent,
                CooldownFloorFan: SmartAutoFanFloor.Silent,
                IsTierTransition: false,
                IsFanFloorTransition: false,
                PreviousTier: previousTier,
                PreviousFan: previousFan,
                ShouldSwitchRefreshRate: false,
                TargetRefreshRateHz: null,
                ApplyFans: false,
                ApplyCpuPower: false,
                ApplyGpuTuning: false,
                ApplyOptimizer: false,
                IsPaused: true,
                SensorsStale: false,
                Reason: "Paused (manual override)");
        }

        // 2. SectionLocks — compute allowed write masks.
        var applyFans = snapshot.FansUnlocked;
        var applyCpu = snapshot.CpuPowerUnlocked;
        var applyGpu = snapshot.GpuTuningUnlocked;
        var applyOpt = snapshot.OptimizerUnlocked;

        // Update EMA ONLY for valid, non-stale numeric readings (never coerce null/missing to 0).
        if (snapshot.CpuLoadPercent is double cpuLoad && double.IsFinite(cpuLoad))
        {
            if (!state.HasEmaSample)
            {
                state.SmoothedCpuLoad = Math.Clamp(cpuLoad, 0, 100);
                state.HasEmaSample = true;
            }
            else
            {
                state.SmoothedCpuLoad = EmaAlpha * Math.Clamp(cpuLoad, 0, 100) + (1.0 - EmaAlpha) * state.SmoothedCpuLoad;
            }
        }

        var isGpuOffOrGated = snapshot.IsDgpuAsleep ||
                              snapshot.DgpuPowerState is DgpuPowerState.AsleepD3 or DgpuPowerState.HardwareGated;

        var validGpuLoad = snapshot.IsDgpuActive &&
                           !isGpuOffOrGated &&
                           snapshot.IsGpuLoadValid &&
                           snapshot.Gpu3DLoadPercent is double gpuLoadRaw &&
                           double.IsFinite(gpuLoadRaw);
        if (validGpuLoad)
        {
            var clampedGpu = Math.Clamp(snapshot.Gpu3DLoadPercent!.Value, 0, 100);
            state.SmoothedGpuLoad = EmaAlpha * clampedGpu + (1.0 - EmaAlpha) * state.SmoothedGpuLoad;
        }
        else if (!snapshot.IsDgpuActive || isGpuOffOrGated)
        {
            state.SmoothedGpuLoad = 0;
        }

        // Compute independent AC <-> DC display refresh transition with 2.5s debounce, internal panel only.
        var (shouldSwitchRefresh, targetHz) = EvaluateRefreshRateTransition(snapshot, state, now, config, validGpuLoad);

        // Compute independent thermal & cooldown fan floors (applies on BOTH AC and DC!).
        // GPU Asleep / HardwareGated is a valid state: no GPU thermal floor and NOT treated as stale.
        var (cpuValid, cpuTemp) = ValidateTemperature(snapshot.CpuTempC, snapshot.IsCpuTempValid);
        var (gpuValid, gpuTemp) = isGpuOffOrGated
            ? (false, 0.0)
            : ValidateTemperature(snapshot.GpuTempC, snapshot.IsGpuTempValid);

        var cpuStale = !cpuValid;
        var gpuStale = !isGpuOffOrGated && !gpuValid;
        var sensorsStale = cpuStale || gpuStale;

        double? maxValidTemp = (cpuValid, gpuValid) switch
        {
            (true, true) => Math.Max(cpuTemp, gpuTemp),
            (true, false) => cpuTemp,
            (false, true) => gpuTemp,
            _ => null
        };

        var thermalFloorFan = EvaluateThermalFloor(
            cpuValid, cpuTemp,
            gpuValid, gpuTemp,
            isGpuOffOrGated,
            state, now);

        // 3. BatteryPolicy — DC forces Study power tier immediately (thermal fan floor still runs on top!).
        AdaptiveTier targetTier;
        string reason;
        bool isTierTransition;

        if (!snapshot.IsOnAcPower)
        {
            state.PendingTier = null;
            state.PendingTierSinceUtc = null;
            state.TrackedWorkloadPid = null;
            state.TrackedWorkloadProcessName = null;
            state.TrackedWorkloadTier = null;
            state.TrackedWorkloadIdleSinceUtc = null;

            targetTier = AdaptiveTier.Study;
            isTierTransition = state.CurrentTier != AdaptiveTier.Study;
            if (isTierTransition && state.CurrentTier is AdaptiveTier.Gaming or AdaptiveTier.Editing &&
                maxValidTemp is double tBattery && tBattery >= CooldownEnterC)
            {
                state.IsCooldownFloorActive = true;
                state.CooldownClearSinceUtc = null;
            }

            state.CurrentTier = targetTier;
            reason = thermalFloorFan > SmartAutoFanFloor.Silent
                ? $"On Battery (power=Study · thermal fan floor={thermalFloorFan})"
                : "On Battery";
        }
        else
        {
            // 4–7. AC Priority: AppRules -> Borderless/Fullscreen + Active dGPU -> LoadHeuristics -> IdleEco
            var (candidateTier, candidateReason, dwell) = ClassifyAcWorkload(snapshot, state, now, config, validGpuLoad);

            if (candidateTier == state.CurrentTier)
            {
                state.PendingTier = null;
                state.PendingTierSinceUtc = null;
                targetTier = state.CurrentTier;
                reason = candidateReason;
                isTierTransition = false;
            }
            else if (dwell == TimeSpan.Zero)
            {
                if (candidateTier < state.CurrentTier &&
                    state.CurrentTier is AdaptiveTier.Gaming or AdaptiveTier.Editing &&
                    maxValidTemp is double tDrop && tDrop >= CooldownEnterC)
                {
                    state.IsCooldownFloorActive = true;
                    state.CooldownClearSinceUtc = null;
                }

                state.CurrentTier = candidateTier;
                state.PendingTier = null;
                state.PendingTierSinceUtc = null;
                targetTier = candidateTier;
                reason = candidateReason;
                isTierTransition = true;
            }
            else
            {
                var requiredDwell = candidateTier > state.CurrentTier ? dwell : ScaleDownCooldown;
                if (state.PendingTier != candidateTier)
                {
                    state.PendingTier = candidateTier;
                    state.PendingTierSinceUtc = now;
                    state.PendingReason = candidateReason;
                    targetTier = state.CurrentTier;
                    reason = candidateReason;
                    isTierTransition = false;
                }
                else
                {
                    var elapsed = now - (state.PendingTierSinceUtc ?? now);
                    if (elapsed >= requiredDwell)
                    {
                        if (candidateTier < state.CurrentTier &&
                            state.CurrentTier is AdaptiveTier.Gaming or AdaptiveTier.Editing &&
                            maxValidTemp is double tCool && tCool >= CooldownEnterC)
                        {
                            state.IsCooldownFloorActive = true;
                            state.CooldownClearSinceUtc = null;
                        }

                        state.CurrentTier = candidateTier;
                        state.PendingTier = null;
                        state.PendingTierSinceUtc = null;
                        targetTier = candidateTier;
                        reason = state.PendingReason;
                        isTierTransition = true;
                    }
                    else
                    {
                        var remaining = (int)Math.Ceiling((requiredDwell - elapsed).TotalSeconds);
                        targetTier = state.CurrentTier;
                        reason = candidateTier > state.CurrentTier
                            ? $"{candidateReason} (verifying {remaining}s)"
                            : $"{candidateReason} (cooling {remaining}s)";
                        isTierTransition = false;
                    }
                }
            }
        }

        // Update Cooldown floor timer cleanly (holds >= Balanced while >= 72°C until < 70°C for 15s).
        var cooldownFloorFan = EvaluateCooldownFloor(maxValidTemp, state, now);

        // Compute effective fan floor independently of power tier.
        // Stale sensor rule: if any valid sensor requires boost, keep the boost; otherwise use EC Auto.
        // FirmwareAuto is never part of Max() ordering.
        var tierFan = GetTierFanFloor(targetTier);
        var anyValidBoostRequired = thermalFloorFan == SmartAutoFanFloor.HighCooling;
        SmartAutoFanFloor effectiveFan;
        if (sensorsStale)
        {
            effectiveFan = anyValidBoostRequired ? SmartAutoFanFloor.HighCooling : SmartAutoFanFloor.FirmwareAuto;
            reason = anyValidBoostRequired
                ? $"{reason} · Partial stale sensor (keeping boost)"
                : $"{reason} · Thermal sensors stale (EC Default)";
        }
        else
        {
            effectiveFan = MaxFanFloor(tierFan, thermalFloorFan, cooldownFloorFan);
        }

        var isFanFloorTransition = effectiveFan != previousFan;
        state.EffectiveFanFloor = effectiveFan;

        return new SmartAutoDecision(
            PowerTier: targetTier,
            EffectiveFan: effectiveFan,
            TierFan: tierFan,
            ThermalFloorFan: thermalFloorFan,
            CooldownFloorFan: cooldownFloorFan,
            IsTierTransition: isTierTransition,
            IsFanFloorTransition: isFanFloorTransition,
            PreviousTier: previousTier,
            PreviousFan: previousFan,
            ShouldSwitchRefreshRate: shouldSwitchRefresh,
            TargetRefreshRateHz: targetHz,
            ApplyFans: applyFans,
            ApplyCpuPower: applyCpu,
            ApplyGpuTuning: applyGpu,
            ApplyOptimizer: applyOpt,
            IsPaused: false,
            SensorsStale: sensorsStale,
            Reason: reason);
    }

    private static (bool ShouldSwitch, uint? TargetHz) EvaluateRefreshRateTransition(
        SmartAutoSensorSnapshot snapshot,
        SmartAutoEngineState state,
        DateTimeOffset now,
        SmartAutoConfig config,
        bool validGpuLoad)
    {
        if (!config.AutoSwitchRefreshOnPowerChange || !snapshot.IsInternalPanelTarget)
            return (false, null);

        var fgProc = AdaptivePerformanceEngine.NormalizeProcessName(snapshot.ForegroundProcessName);
        var isForegroundGame = !string.IsNullOrEmpty(fgProc) && IsGameProcess(fgProc, config);
        var isFullscreen = snapshot.IsFullscreenD3D || snapshot.IsBorderlessFullscreen;
        var isFullscreenGame = isFullscreen &&
                               (isForegroundGame ||
                                state.CurrentTier == AdaptiveTier.Gaming ||
                                state.TrackedWorkloadTier == AdaptiveTier.Gaming ||
                                (validGpuLoad && state.SmoothedGpuLoad >= FullscreenGameMinDgpuLoad));

        // If a 60 Hz drop was deferred during a fullscreen game unplug, apply it as soon as
        // the game loses fullscreen or exits — or cancel it cleanly if AC power returned.
        if (state.IsRefresh60DeferredForFullscreenGame)
        {
            if (snapshot.IsOnAcPower)
            {
                state.IsRefresh60DeferredForFullscreenGame = false;
                state.LastDebouncedAcPower = true;
                state.PendingAcPower = null;
                state.PendingAcPowerSinceUtc = null;
                return (false, null);
            }

            if (!isFullscreenGame)
            {
                state.IsRefresh60DeferredForFullscreenGame = false;
                state.LastDebouncedAcPower = false;
                return (true, 60u);
            }

            return (false, null);
        }

        if (!state.LastDebouncedAcPower.HasValue)
        {
            state.LastDebouncedAcPower = snapshot.IsOnAcPower;
            state.PendingAcPower = null;
            state.PendingAcPowerSinceUtc = null;
            return (false, null);
        }

        if (snapshot.IsOnAcPower == state.LastDebouncedAcPower.Value)
        {
            state.PendingAcPower = null;
            state.PendingAcPowerSinceUtc = null;
            return (false, null);
        }

        // 2.5s charger debounce so brief plug glitches do not flicker the internal display.
        if (state.PendingAcPower != snapshot.IsOnAcPower)
        {
            state.PendingAcPower = snapshot.IsOnAcPower;
            state.PendingAcPowerSinceUtc = now;
            return (false, null);
        }

        if (now - (state.PendingAcPowerSinceUtc ?? now) < ChargerDebounce)
            return (false, null);

        state.LastDebouncedAcPower = snapshot.IsOnAcPower;
        state.PendingAcPower = null;
        state.PendingAcPowerSinceUtc = null;

        // Unplug during a fullscreen game: defer 60 Hz until the game loses fullscreen or exits.
        if (!snapshot.IsOnAcPower && isFullscreenGame)
        {
            state.IsRefresh60DeferredForFullscreenGame = true;
            return (false, null);
        }

        return (true, snapshot.IsOnAcPower ? 165u : 60u);
    }

    private static SmartAutoFanFloor EvaluateThermalFloor(
        bool cpuValid,
        double cpuTemp,
        bool gpuValid,
        double gpuTemp,
        bool isGpuAsleep,
        SmartAutoEngineState state,
        DateTimeOffset now)
    {
        if (cpuValid)
        {
            if (cpuTemp >= CpuThermalEnterC)
            {
                state.CpuCoolTempSinceUtc = null;
                state.CpuHighTempSinceUtc ??= now;
                if (now - state.CpuHighTempSinceUtc.Value >= ThermalEnterDwell)
                    state.IsCpuThermalBoostActive = true;
            }
            else if (cpuTemp < CpuThermalExitC)
            {
                state.CpuHighTempSinceUtc = null;
                if (state.IsCpuThermalBoostActive)
                {
                    state.CpuCoolTempSinceUtc ??= now;
                    if (now - state.CpuCoolTempSinceUtc.Value >= ThermalExitDwell)
                        state.IsCpuThermalBoostActive = false;
                }
            }
            else
            {
                state.CpuCoolTempSinceUtc = null;
                if (!state.IsCpuThermalBoostActive)
                    state.CpuHighTempSinceUtc = null;
            }
        }
        else
        {
            state.CpuHighTempSinceUtc = null;
            state.CpuCoolTempSinceUtc = null;
        }

        if (isGpuAsleep)
        {
            // GPU Asleep is a valid zero-power state: no GPU thermal floor.
            state.IsGpuThermalBoostActive = false;
            state.GpuHighTempSinceUtc = null;
            state.GpuCoolTempSinceUtc = null;
        }
        else if (gpuValid)
        {
            if (gpuTemp >= GpuThermalEnterC)
            {
                state.GpuCoolTempSinceUtc = null;
                state.GpuHighTempSinceUtc ??= now;
                if (now - state.GpuHighTempSinceUtc.Value >= ThermalEnterDwell)
                    state.IsGpuThermalBoostActive = true;
            }
            else if (gpuTemp < GpuThermalExitC)
            {
                state.GpuHighTempSinceUtc = null;
                if (state.IsGpuThermalBoostActive)
                {
                    state.GpuCoolTempSinceUtc ??= now;
                    if (now - state.GpuCoolTempSinceUtc.Value >= ThermalExitDwell)
                        state.IsGpuThermalBoostActive = false;
                }
            }
            else
            {
                state.GpuCoolTempSinceUtc = null;
                if (!state.IsGpuThermalBoostActive)
                    state.GpuHighTempSinceUtc = null;
            }
        }
        else
        {
            state.GpuHighTempSinceUtc = null;
            state.GpuCoolTempSinceUtc = null;
        }

        var validCpuBoost = cpuValid && state.IsCpuThermalBoostActive;
        var validGpuBoost = !isGpuAsleep && gpuValid && state.IsGpuThermalBoostActive;
        return (validCpuBoost || validGpuBoost)
            ? SmartAutoFanFloor.HighCooling
            : SmartAutoFanFloor.Silent;
    }

    private static SmartAutoFanFloor EvaluateCooldownFloor(
        double? maxValidTemp,
        SmartAutoEngineState state,
        DateTimeOffset now)
    {
        if (!state.IsCooldownFloorActive || maxValidTemp is not double temp)
            return SmartAutoFanFloor.Silent;

        if (temp >= CooldownExitC)
        {
            state.CooldownClearSinceUtc = null;
            return SmartAutoFanFloor.Balanced;
        }

        state.CooldownClearSinceUtc ??= now;
        if (now - state.CooldownClearSinceUtc.Value >= CooldownExitDwell)
        {
            state.IsCooldownFloorActive = false;
            state.CooldownClearSinceUtc = null;
            return SmartAutoFanFloor.Silent;
        }

        return SmartAutoFanFloor.Balanced;
    }

    private static (AdaptiveTier Tier, string Reason, TimeSpan Dwell) ClassifyAcWorkload(
        SmartAutoSensorSnapshot snapshot,
        SmartAutoEngineState state,
        DateTimeOffset now,
        SmartAutoConfig config,
        bool validGpuLoad)
    {
        var proc = AdaptivePerformanceEngine.NormalizeProcessName(snapshot.ForegroundProcessName);
        var isForegroundGame = !string.IsNullOrEmpty(proc) && IsGameProcess(proc, config);
        var isForegroundEditing = !string.IsNullOrEmpty(proc) && IsEditingProcess(proc, config);

        // 4. AppRules (highest AC workload priority)
        if (isForegroundGame)
        {
            TrackWorkload(state, snapshot.ForegroundProcessId, proc, AdaptiveTier.Gaming);
            // Paused Game Idle Guard: never drop to Study while a recognized game is in the foreground.
            return (AdaptiveTier.Gaming, $"Game app ({proc}.exe)", ForegroundAppDwell);
        }

        if (isForegroundEditing)
        {
            TrackWorkload(state, snapshot.ForegroundProcessId, proc, AdaptiveTier.Editing);
            return (AdaptiveTier.Editing, $"Editing app ({proc}.exe)", ForegroundAppDwell);
        }

        // 5. Borderless/Fullscreen + Active dGPU (>= 20%)
        if (snapshot.IsFullscreenD3D || snapshot.IsBorderlessFullscreen)
        {
            if (validGpuLoad && state.SmoothedGpuLoad >= FullscreenGameMinDgpuLoad)
            {
                TrackWorkload(state, snapshot.ForegroundProcessId, proc, AdaptiveTier.Gaming);
                var label = snapshot.IsFullscreenD3D ? "Fullscreen D3D game" : "Borderless fullscreen game";
                return (AdaptiveTier.Gaming, $"{label} (dGPU {state.SmoothedGpuLoad:0}%)", ForegroundAppDwell);
            }

            return (AdaptiveTier.Entertainment,
                snapshot.IsFullscreenD3D ? "Fullscreen video / iGPU" : "Borderless fullscreen video / iGPU",
                ScaleUpDwell);
        }

        // Alt-Tab / Background Busy Hold for tracked Gaming or Editing PID
        // Busy = tracked process CPU >= 10% of total, or (on AC) dGPU >= 20% while PID is still alive.
        if (state.TrackedWorkloadPid is int && state.TrackedWorkloadTier is AdaptiveTier heldTier)
        {
            var isTrackedBusy = snapshot.IsTrackedProcessAlive &&
                                (snapshot.IsTrackedProcessAliveAndBusy ||
                                 (snapshot.IsOnAcPower && validGpuLoad && state.SmoothedGpuLoad >= FullscreenGameMinDgpuLoad));
            if (isTrackedBusy)
            {
                state.TrackedWorkloadIdleSinceUtc = null;
                return (heldTier, $"Holding {heldTier} (background {state.TrackedWorkloadProcessName} busy)", TimeSpan.Zero);
            }

            state.TrackedWorkloadIdleSinceUtc ??= now;
            if (now - state.TrackedWorkloadIdleSinceUtc.Value < TrackedAppStepDownGrace)
            {
                var rem = (int)Math.Ceiling((TrackedAppStepDownGrace - (now - state.TrackedWorkloadIdleSinceUtc.Value)).TotalSeconds);
                return (heldTier, $"Holding {heldTier} (grace {rem}s)", TimeSpan.Zero);
            }

            // 30s grace expired after busy stopped / PID exited -> clear tracked app
            state.TrackedWorkloadPid = null;
            state.TrackedWorkloadProcessName = null;
            state.TrackedWorkloadTier = null;
            state.TrackedWorkloadIdleSinceUtc = null;
        }

        // 6. Display Off Eco (only when no tracked app is held)
        if (snapshot.IsDisplayOff)
            return (AdaptiveTier.Study, "Display Off · Eco", TimeSpan.Zero);

        // 7. LoadHeuristics — Unknown processes at >= 45% dGPU classify as Editing (GPU-intensive), NEVER Gaming!
        if (validGpuLoad && state.SmoothedGpuLoad >= HeavyGpuEditingThreshold)
            return (AdaptiveTier.Editing, $"GPU-intensive workload (dGPU {state.SmoothedGpuLoad:0}%)", ScaleUpDwell);

        if (state.HasEmaSample && state.SmoothedCpuLoad >= HeavyCpuEditingThreshold)
            return (AdaptiveTier.Editing, $"CPU {state.SmoothedCpuLoad:0}%", ScaleUpDwell);

        // 8. IdleEco (blocked during active media / display-awake playback)
        if (snapshot.UserIdleSeconds >= IdleEcoSeconds)
        {
            if (snapshot.IsMediaOrDisplayAwake)
                return (state.CurrentTier > AdaptiveTier.Study ? state.CurrentTier : AdaptiveTier.Entertainment, "Media / display-awake active (idle drop held)", ScaleDownCooldown);

            if ((!state.HasEmaSample || state.SmoothedCpuLoad < 20.0) &&
                (!validGpuLoad || state.SmoothedGpuLoad < LightEntertainmentGpuThreshold))
                return (AdaptiveTier.Study, "Idle 5m+ · Eco", TimeSpan.Zero);
        }

        if ((state.HasEmaSample && state.SmoothedCpuLoad >= LightEntertainmentCpuThreshold) ||
            (validGpuLoad && state.SmoothedGpuLoad >= LightEntertainmentGpuThreshold))
        {
            var why = validGpuLoad && state.SmoothedGpuLoad >= LightEntertainmentGpuThreshold
                ? $"dGPU {state.SmoothedGpuLoad:0}%"
                : $"CPU {state.SmoothedCpuLoad:0}%";
            return (AdaptiveTier.Entertainment, why, ScaleUpDwell);
        }

        return (AdaptiveTier.Study, $"AC Light Load (CPU {state.SmoothedCpuLoad:0}%)", ScaleDownCooldown);
    }

    private static void TrackWorkload(SmartAutoEngineState state, int pid, string procName, AdaptiveTier tier)
    {
        state.TrackedWorkloadPid = pid;
        state.TrackedWorkloadProcessName = string.IsNullOrEmpty(procName) ? "app" : $"{procName}.exe";
        state.TrackedWorkloadTier = tier;
        state.TrackedWorkloadIdleSinceUtc = null;
    }

    private static (bool IsValid, double Value) ValidateTemperature(double? temp, bool flaggedValid)
    {
        if (!flaggedValid || temp is not double value || !double.IsFinite(value) || value <= 0 || value >= 130)
            return (false, 0);
        return (true, value);
    }

    private static FanCurveProfile MakeValidCurve(int t0, int d0, int t1, int d1, int t2, int d2)
    {
        var safeT1 = Math.Clamp(t1, t0 + 5, 85);
        var safeT2 = Math.Clamp(t2, safeT1 + 5, 90);
        var safeD1 = Math.Clamp(d1, Math.Max(25, d0), 100);
        var safeD2 = Math.Clamp(d2, Math.Max(40, safeD1), 100);
        return new FanCurveProfile(t0, d0, safeT1, safeD1, safeT2, safeD2, 100, 100);
    }

    internal static bool IsGameProcess(string normalizedProc, SmartAutoConfig config) =>
        DefaultGameProcesses.Contains(normalizedProc, StringComparer.OrdinalIgnoreCase) ||
        config.CustomGameProcesses.Any(p =>
            string.Equals(AdaptivePerformanceEngine.NormalizeProcessName(p), normalizedProc, StringComparison.OrdinalIgnoreCase));

    internal static bool IsEditingProcess(string normalizedProc, SmartAutoConfig config) =>
        DefaultEditingProcesses.Contains(normalizedProc, StringComparer.OrdinalIgnoreCase) ||
        config.CustomEditingProcesses.Any(p =>
            string.Equals(AdaptivePerformanceEngine.NormalizeProcessName(p), normalizedProc, StringComparison.OrdinalIgnoreCase));
}
