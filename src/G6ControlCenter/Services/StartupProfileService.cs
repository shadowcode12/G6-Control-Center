using System.IO;
using System.Text.Json;
using G6ControlCenter.Models;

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
    private readonly string _path;
    private readonly object _gate = new();
    private StartupProfile _current;
    private bool _fanActive;
    private bool _cpuActive;

    public StartupProfileService(string? path = null)
    {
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
                File.WriteAllText(temp, JsonSerializer.Serialize(next));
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
            return File.Exists(_path)
                ? JsonSerializer.Deserialize<StartupProfile>(File.ReadAllText(_path)) ?? new StartupProfile()
                : new StartupProfile();
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException or NotSupportedException)
        {
            return new StartupProfile();
        }
    }
}
