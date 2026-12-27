using System.IO;
using System.Text.Json;
using G6ControlCenter.Models;
using G6ControlCenter.Security;

namespace G6ControlCenter.Services;

public sealed record SavedFanSettings(Clv0001FanMode Mode, int IncrementPercent, FanCurveProfile? CpuCurve, FanCurveProfile? GpuCurve);

public sealed record SavedCpuPowerSettings(int Pl1Watts, int Pl2Watts, int Pl4Watts);

public sealed record StartupProfile(bool RestoreOnStartup = false, SavedFanSettings? Fan = null, SavedCpuPowerSettings? CpuPower = null);

/// <summary>
/// Remembers the fan and CPU power overrides that are active so they can be applied again
/// after a restart or sleep. Returning to the EC default removes the saved entry, except
/// while <see cref="Suspended"/> is set for the revert that runs on exit.
/// </summary>
public sealed class StartupProfileService
{
    private static readonly JsonSerializerOptions JsonOptions = ConfigValidator.CreateSafeJsonOptions();

    private readonly string _path;
    private readonly IControlAuditLog? _auditLog;
    private readonly object _gate = new();
    private StartupProfile _current;
    private bool _fanActive;
    private bool _cpuActive;

    public StartupProfileService(string? path = null, IControlAuditLog? auditLog = null)
    {
        _auditLog = auditLog;
        _path = path ?? Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "G6ControlCenter",
            "startup-profile.json");
        _current = Load();
    }

    public bool Suspended { get; set; }

    /// <summary>Set while saved values are being applied, so a failed write cannot overwrite them.</summary>
    public bool Restoring { get; set; }

    public StartupProfile Current { get { lock (_gate) return _current; } }

    public void SetRestoreOnStartup(bool enabled) => Update(p => p with { RestoreOnStartup = enabled });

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
                Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
                var temp = _path + ".tmp";
                File.WriteAllText(temp, JsonSerializer.Serialize(next, JsonOptions));
                File.Move(temp, _path, overwrite: true);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // Saving is best-effort and must never block a hardware control.
            }
        }
    }

    private StartupProfile Load()
    {
        try
        {
            if (!File.Exists(_path))
                return new StartupProfile();

            if (!ConfigValidator.TryReadSafeJsonText(_path, out var json, out var readError))
            {
                ConfigValidator.LogConfigWarning(_auditLog, "startup-profile.json", readError ?? "Startup profile rejected.");
                return new StartupProfile();
            }

            var parsed = JsonSerializer.Deserialize<StartupProfile>(json, JsonOptions);
            if (parsed is null)
            {
                ConfigValidator.LogConfigWarning(_auditLog, "startup-profile.json", "Startup profile deserialized to null; using defaults.");
                return new StartupProfile();
            }

            return SanitizeProfile(parsed);
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException or NotSupportedException)
        {
            ConfigValidator.LogConfigWarning(_auditLog, "startup-profile.json", $"Malformed startup profile ({ex.GetType().Name}); using defaults.");
            return new StartupProfile();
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

        return new StartupProfile(profile.RestoreOnStartup, safeFan, safeCpu);
    }
}
