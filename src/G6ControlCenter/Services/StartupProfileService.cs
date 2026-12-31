using System.IO;
using System.Text.Json;
using G6ControlCenter.Models;
using G6ControlCenter.Security;

namespace G6ControlCenter.Services;

public sealed record SavedFanSettings(Clv0001FanMode Mode, int IncrementPercent, FanCurveProfile? CpuCurve, FanCurveProfile? GpuCurve);

public sealed record SavedCpuPowerSettings(int Pl1Watts, int Pl2Watts, int Pl4Watts);

public sealed record SavedCpuTuningSettings(CpuTurboBoostMode TurboBoostMode, int Epp, int MaxProcessorStatePercent);

public sealed record SavedGpuTuningSettings(int CoreOffsetMHz, int MemoryOffsetMHz, int MaxClockLockMHz, int? PowerLimitWatts = null);

public sealed record StartupProfile(
    bool RestoreOnStartup = false,
    SavedFanSettings? Fan = null,
    SavedCpuPowerSettings? CpuPower = null,
    SavedCpuTuningSettings? CpuTuning = null,
    SavedGpuTuningSettings? GpuTuning = null,
    byte? OemPowerModeIndex = null,
    bool DgpuDisabled = false);

/// <summary>
/// Remembers the user's last tuning and hardware selections (dGPU OFF, fans, CPU power limits,
/// CPU Turbo/EPP/Max State, GPU tuning, and OEM power mode) so they are re-applied automatically
/// after restart, cold boot, or sleep. Explicit reset clears the saved entry; exit revert runs
/// while <see cref="Suspended"/> is set so saved choices survive shutdown.
/// </summary>
public sealed class StartupProfileService
{
    private const int MaxStartupProfileBytes = 256 * 1024;
    private static readonly JsonSerializerOptions JsonOptions = ConfigValidator.CreateSafeJsonOptions();

    private readonly string _path;
    private readonly bool _useProtectedAcl;
    private readonly IControlAuditLog? _auditLog;
    private readonly object _gate = new();
    private StartupProfile _current;
    private bool _fanActive;
    private bool _cpuActive;
    private bool _cpuTuningActive;
    private bool _gpuTuningActive;

    public StartupProfileService(string? path = null, IControlAuditLog? auditLog = null)
    {
        _auditLog = auditLog;
        _useProtectedAcl = path is null;
        _path = path ?? SafeLocalFileGuard.ProtectedStartupProfilePath;
        _current = Load();
    }

    public bool Suspended { get; set; }

    /// <summary>Set while saved values are being applied, so a failed write cannot overwrite them.</summary>
    public bool Restoring { get; set; }

    public StartupProfile Current { get { lock (_gate) return _current; } }

    public void SetRestoreOnStartup(bool enabled) => Update(p => p with { RestoreOnStartup = enabled });

    public void TrackDgpuDisabled(bool disabled)
    {
        if (Suspended || Restoring)
            return;

        Update(p => p with { DgpuDisabled = disabled });
    }

    public void TrackOemPowerMode(byte? modeIndex)
    {
        if (Suspended || Restoring)
            return;

        if (modeIndex is byte idx && idx > 3)
            return;

        Update(p => p with { OemPowerModeIndex = modeIndex });
    }

    public void TrackCpuTuning(CpuTuningState state)
    {
        if (Suspended)
            return;

        if (state.HasSessionOverride)
        {
            _cpuTuningActive = true;
            if (Restoring)
                return;

            Update(p => p with
            {
                CpuTuning = new SavedCpuTuningSettings(
                    state.TurboBoostMode,
                    WindowsCpuTuningService.ClampEpp(state.Epp),
                    WindowsCpuTuningService.ClampMaxProcessorState(state.MaxProcessorStatePercent))
            });
        }
        else if (_cpuTuningActive)
        {
            _cpuTuningActive = false;
            Update(p => p with { CpuTuning = null });
        }
    }

    public void TrackGpuTuning(GpuTuningState state)
    {
        if (Suspended)
            return;

        if (state.HasSessionOverride)
        {
            _gpuTuningActive = true;
            if (Restoring)
                return;

            Update(p => p with
            {
                GpuTuning = new SavedGpuTuningSettings(
                    state.CoreOffsetMHz,
                    state.MemoryOffsetMHz,
                    state.MaxClockLockMHz,
                    state.PowerLimit.IsAdjustable ? state.PowerLimit.CurrentWatts : null)
            });
        }
        else if (_gpuTuningActive)
        {
            _gpuTuningActive = false;
            Update(p => p with { GpuTuning = null });
        }
    }

    public void ClearAllSavedOverrides()
    {
        if (Suspended)
            return;

        _fanActive = false;
        _cpuActive = false;
        _cpuTuningActive = false;
        _gpuTuningActive = false;
        Update(p => new StartupProfile(RestoreOnStartup: p.RestoreOnStartup));
    }

    public void TrackFan(IClv0001FanControlService fan)
    {
        if (Suspended)
            return;

        if (fan.HasSessionOverride)
        {
            _fanActive = true;
            if (Restoring)
                return;

            var curves = fan.LastAppliedCurves;
            Update(p => p with { Fan = new SavedFanSettings(fan.CurrentMode, fan.CurrentIncrementPercent, curves?.Cpu, curves?.Gpu) });
        }
        else if (_fanActive)
        {
            _fanActive = false;
            Update(p => p with { Fan = null });
        }
    }

    public void TrackCpuPower(CpuPowerLimitsState state)
    {
        if (Suspended)
            return;

        if (state.HasSessionOverride)
        {
            _cpuActive = true;
            if (Restoring)
                return;

            Update(p => p with { CpuPower = new SavedCpuPowerSettings(state.Pl1Watts, state.Pl2Watts, state.Pl4Watts) });
        }
        else if (_cpuActive)
        {
            _cpuActive = false;
            Update(p => p with { CpuPower = null });
        }
    }

    private void Update(Func<StartupProfile, StartupProfile> change)
    {
        lock (_gate)
        {
            var next = change(_current);
            if (next == _current)
                return;
            _current = next;

            try
            {
                SafeLocalFileGuard.SafeWriteAllTextAtomic(
                    _path,
                    JsonSerializer.Serialize(next, JsonOptions),
                    applyAdminOnlyWriteAcl: _useProtectedAcl);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception)
            {
                // Saving is best-effort and must never block a hardware control.
            }
        }
    }

    private StartupProfile Load()
    {
        try
        {
            // Fresh install (no profile yet): remember and restore user selections by default.
            if (!File.Exists(_path))
                return new StartupProfile(RestoreOnStartup: true);

            if (!SafeLocalFileGuard.TryReadSafeText(_path, MaxStartupProfileBytes, out var json, out var readError))
            {
                ConfigValidator.LogConfigWarning(_auditLog, "startup-profile.json", readError ?? "Startup profile rejected.");
                return new StartupProfile(RestoreOnStartup: false);
            }

            var parsed = JsonSerializer.Deserialize<StartupProfile>(json, JsonOptions);
            if (parsed is null)
            {
                ConfigValidator.LogConfigWarning(_auditLog, "startup-profile.json", "Startup profile deserialized to null; using defaults.");
                return new StartupProfile(RestoreOnStartup: false);
            }

            return SanitizeProfile(parsed);
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException or NotSupportedException)
        {
            ConfigValidator.LogConfigWarning(_auditLog, "startup-profile.json", $"Malformed startup profile ({ex.GetType().Name}); using defaults.");
            return new StartupProfile(RestoreOnStartup: false);
        }
    }

    private StartupProfile SanitizeProfile(StartupProfile profile)
    {
        SavedCpuPowerSettings? safeCpu = null;
        if (profile.CpuPower is { } cpu)
        {
            var (pl1, pl2, pl4) = ConfigValidator.ClampCpuPowerLimits(
                cpu.Pl1Watts,
                cpu.Pl2Watts,
                cpu.Pl4Watts,
                out var cpuClamped);
            if (cpuClamped)
            {
                ConfigValidator.LogConfigWarning(
                    _auditLog,
                    "startup-profile.json",
                    $"Clamped CPU power limits ({cpu.Pl1Watts}/{cpu.Pl2Watts}/{cpu.Pl4Watts}W) to safe bounds ({pl1}/{pl2}/{pl4}W).");
            }
            safeCpu = new SavedCpuPowerSettings(pl1, pl2, pl4);
        }

        SavedFanSettings? safeFan = null;
        if (profile.Fan is { } fan)
        {
            if (fan.Mode is not (Clv0001FanMode.Automatic or Clv0001FanMode.Maximum or Clv0001FanMode.Custom))
            {
                ConfigValidator.LogConfigWarning(
                    _auditLog,
                    "startup-profile.json",
                    $"Dropped invalid saved fan mode '{fan.Mode}'.");
            }
            else
            {
                var safeInc = Math.Clamp(fan.IncrementPercent, 0, Clv0001FanControlPacketBuilder.MaximumIncrementPercent);
                if (safeInc != fan.IncrementPercent)
                {
                    ConfigValidator.LogConfigWarning(
                        _auditLog,
                        "startup-profile.json",
                        $"Clamped saved fan increment ({fan.IncrementPercent}%) to {safeInc}%.");
                }

                FanCurveProfile? safeCpuCurve = null;
                if (fan.CpuCurve is not null)
                {
                    safeCpuCurve = ConfigValidator.ClampFanCurve(fan.CpuCurve, anchor: null, out var cpuCurveClamped);
                    if (cpuCurveClamped)
                        ConfigValidator.LogConfigWarning(_auditLog, "startup-profile.json", "Clamped saved CPU fan curve to safe bounds.");
                }

                FanCurveProfile? safeGpuCurve = null;
                if (fan.GpuCurve is not null)
                {
                    safeGpuCurve = ConfigValidator.ClampFanCurve(fan.GpuCurve, anchor: null, out var gpuCurveClamped);
                    if (gpuCurveClamped)
                        ConfigValidator.LogConfigWarning(_auditLog, "startup-profile.json", "Clamped saved GPU fan curve to safe bounds.");
                }

                safeFan = new SavedFanSettings(fan.Mode, safeInc, safeCpuCurve, safeGpuCurve);
            }
        }

        SavedCpuTuningSettings? safeCpuTuning = null;
        if (profile.CpuTuning is { } tune)
        {
            var mode = WindowsCpuTuningService.ValidateTurboBoostMode(tune.TurboBoostMode, out _)
                ? tune.TurboBoostMode
                : WindowsCpuTuningService.DefaultTurboBoostMode;
            var epp = WindowsCpuTuningService.ClampEpp(tune.Epp);
            var maxState = WindowsCpuTuningService.ClampMaxProcessorState(tune.MaxProcessorStatePercent);
            if (mode != tune.TurboBoostMode || epp != tune.Epp || maxState != tune.MaxProcessorStatePercent)
            {
                ConfigValidator.LogConfigWarning(
                    _auditLog,
                    "startup-profile.json",
                    "Clamped saved Windows CPU tuning settings to safe bounds.");
            }
            safeCpuTuning = new SavedCpuTuningSettings(mode, epp, maxState);
        }

        SavedGpuTuningSettings? safeGpuTuning = null;
        if (profile.GpuTuning is { } gpu)
        {
            var core = Math.Clamp(gpu.CoreOffsetMHz, NvmlGpuTuningService.MinCoreOffsetMHz, NvmlGpuTuningService.MaxCoreOffsetMHz);
            var mem = Math.Clamp(gpu.MemoryOffsetMHz, NvmlGpuTuningService.MinMemoryOffsetMHz, NvmlGpuTuningService.MaxMemoryOffsetMHz);
            var lockMhz = gpu.MaxClockLockMHz == 0
                ? 0
                : Math.Clamp(gpu.MaxClockLockMHz, NvmlGpuTuningService.MinClockLockMHz, NvmlGpuTuningService.MaxClockLockMHz);
            if (core != gpu.CoreOffsetMHz || mem != gpu.MemoryOffsetMHz || lockMhz != gpu.MaxClockLockMHz)
            {
                ConfigValidator.LogConfigWarning(
                    _auditLog,
                    "startup-profile.json",
                    "Clamped saved GPU tuning settings to safe bounds.");
            }
            safeGpuTuning = new SavedGpuTuningSettings(core, mem, lockMhz, gpu.PowerLimitWatts);
        }

        byte? safeOemMode = profile.OemPowerModeIndex is byte oem && oem <= 3 ? oem : null;
        if (profile.OemPowerModeIndex.HasValue && safeOemMode is null)
            ConfigValidator.LogConfigWarning(_auditLog, "startup-profile.json", $"Dropped invalid saved OEM power mode '{profile.OemPowerModeIndex}'.");

        return new StartupProfile(
            profile.RestoreOnStartup,
            safeFan,
            safeCpu,
            safeCpuTuning,
            safeGpuTuning,
            safeOemMode,
            profile.DgpuDisabled);
    }
}
