using System.IO;
using System.Text.Json;
using G6ControlCenter.Models;
using G6ControlCenter.Security;

namespace G6ControlCenter.Services;

public interface IFanPresetService
{
    IReadOnlyList<FanPreset> Presets { get; }
    string PresetsPath { get; }
    bool LastLoadRecoveredFromCorruption { get; }
    Task<IReadOnlyList<FanPreset>> LoadAsync(Clv0001FactoryFanTable? factoryTable = null);
    Task SaveAsync(FanPreset preset, Clv0001FactoryFanTable? factoryTable = null);
    Task<FanPreset> SaveCurrentAsPresetAsync(
        string name,
        Clv0001FanMode mode,
        int incrementPercent,
        FanCurveProfile cpuCurve,
        FanCurveProfile gpuCurve,
        Clv0001FactoryFanTable? factoryTable = null);
    FanPreset SaveCurrentAsPreset(
        string name,
        Clv0001FanMode mode,
        int incrementPercent,
        FanCurveProfile cpuCurve,
        FanCurveProfile gpuCurve);
    Task DeleteAsync(string id);
    Task DeletePresetAsync(string id);
    Task ResetToFactoryAnchorsAsync(Clv0001FactoryFanTable? factoryTable = null);
    bool ValidatePreset(FanPreset preset, Clv0001FactoryFanTable? factoryTable, out string? error);
}

public sealed class JsonFanPresetService : IFanPresetService
{
    public const string SilentStudyId = "builtin-silent-study";
    public const string BalancedId = "builtin-balanced";
    public const string GamingId = "builtin-gaming";

    private static readonly JsonSerializerOptions JsonOptions = ConfigValidator.CreateSafeJsonOptions();

    private readonly string _path;
    private readonly IControlAuditLog? _auditLog;
    private readonly object _gate = new();
    private List<FanPreset> _presets = [];

    public JsonFanPresetService(string? path = null, IControlAuditLog? auditLog = null)
    {
        _auditLog = auditLog;
        _path = path ?? Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "G6ControlCenter",
            "presets.json");
    }

    public IReadOnlyList<FanPreset> Presets
    {
        get
        {
            lock (_gate)
                return _presets.Select(p => p.Clone()).ToArray();
        }
    }

    public string PresetsPath => _path;
    public bool LastLoadRecoveredFromCorruption { get; private set; }

    public async Task<IReadOnlyList<FanPreset>> LoadAsync(Clv0001FactoryFanTable? factoryTable = null)
    {
        LastLoadRecoveredFromCorruption = false;

        if (!File.Exists(_path))
        {
            lock (_gate)
                _presets = BuildBuiltInPresets(factoryTable);
            await PersistAsync();
            return Presets;
        }

        List<FanPreset> resolved;
        bool shouldPersist = false;
        try
        {
            var (readOk, json, readError) = await ConfigValidator.TryReadSafeJsonTextAsync(_path);
            if (!readOk)
            {
                LastLoadRecoveredFromCorruption = true;
                ConfigValidator.LogConfigWarning(_auditLog, "presets.json", readError ?? "Presets file rejected.");
                resolved = BuildBuiltInPresets(factoryTable);
                shouldPersist = true;
            }
            else
            {
                var loaded = JsonSerializer.Deserialize<List<FanPreset>>(json, JsonOptions);
                if (loaded is null || loaded.Count == 0)
                {
                    LastLoadRecoveredFromCorruption = true;
                    ConfigValidator.LogConfigWarning(_auditLog, "presets.json", "Presets JSON was empty or null; restored built-ins.");
                    resolved = BuildBuiltInPresets(factoryTable);
                    shouldPersist = true;
                }
                else
                {
                    var valid = new List<FanPreset>();
                    var seenIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                    foreach (var item in loaded)
                    {
                        if (item is null ||
                            string.IsNullOrWhiteSpace(item.Id) ||
                            string.IsNullOrWhiteSpace(item.Name) ||
                            !seenIds.Add(item.Id) ||
                            !item.TryGetFanMode(out _))
                        {
                            ConfigValidator.LogConfigWarning(_auditLog, "presets.json", "Dropped invalid fan preset entry during load.");
                            shouldPersist = true;
                            continue;
                        }

                        var candidate = item.Clone();
                        var clampedInc = Math.Clamp(candidate.IncrementPercent, 0, Clv0001FanControlPacketBuilder.MaximumIncrementPercent);
                        if (clampedInc != candidate.IncrementPercent)
                        {
                            ConfigValidator.LogConfigWarning(_auditLog, "presets.json", $"Clamped preset '{candidate.Name}' increment {candidate.IncrementPercent}% -> {clampedInc}%.");
                            candidate.IncrementPercent = clampedInc;
                            shouldPersist = true;
                        }

                        var cpuAnchor = factoryTable?.CpuFan;
                        var gpuAnchor = factoryTable?.GpuFan;
                        var safeCpu = ConfigValidator.ClampFanCurve(candidate.CpuCurve, cpuAnchor, out var cpuClamped);
                        var safeGpu = ConfigValidator.ClampFanCurve(candidate.GpuCurve, gpuAnchor, out var gpuClamped);
                        if (cpuClamped || gpuClamped)
                        {
                            ConfigValidator.LogConfigWarning(_auditLog, "presets.json", $"Clamped out-of-bounds curve values in preset '{candidate.Name}' to safe bounds.");
                            candidate.CpuCurve = safeCpu;
                            candidate.GpuCurve = safeGpu;
                            shouldPersist = true;
                        }

                        if (!ValidatePreset(candidate, factoryTable, out _))
                        {
                            ConfigValidator.LogConfigWarning(_auditLog, "presets.json", $"Dropped unrecoverable preset '{candidate.Name}'.");
                            shouldPersist = true;
                            continue;
                        }

                        valid.Add(candidate);
                    }

                    var builtIns = BuildBuiltInPresets(factoryTable);
                    foreach (var builtIn in builtIns)
                    {
                        if (!valid.Any(p =>
                                string.Equals(p.Id, builtIn.Id, StringComparison.OrdinalIgnoreCase) ||
                                (p.IsBuiltIn && string.Equals(p.Name, builtIn.Name, StringComparison.OrdinalIgnoreCase))))
                        {
                            valid.Insert(0, builtIn);
                            shouldPersist = true;
                        }
                    }

                    resolved = OrderPresets(valid);
                }
            }
        }
        catch (Exception ex) when (ex is JsonException or IOException or NotSupportedException or UnauthorizedAccessException)
        {
            LastLoadRecoveredFromCorruption = true;
            ConfigValidator.LogConfigWarning(_auditLog, "presets.json", $"Malformed presets JSON ({ex.GetType().Name}); restored built-ins.");
            resolved = BuildBuiltInPresets(factoryTable);
            shouldPersist = true;
        }

        lock (_gate)
            _presets = resolved;

        if (shouldPersist)
            await PersistAsync();

        return Presets;
    }

    public async Task SaveAsync(FanPreset preset, Clv0001FactoryFanTable? factoryTable = null)
    {
        ArgumentNullException.ThrowIfNull(preset);
        if (!ValidatePreset(preset, factoryTable, out var error))
            throw new InvalidOperationException($"Preset validation failed: {error}");

        var clone = preset.Clone();
        clone.Name = clone.Name.Trim();
        clone.Id = string.IsNullOrWhiteSpace(clone.Id) ? Guid.NewGuid().ToString("N") : clone.Id.Trim();
        clone.UpdatedUtc = DateTime.UtcNow;

        lock (_gate)
        {
            var idx = _presets.FindIndex(p => string.Equals(p.Id, clone.Id, StringComparison.OrdinalIgnoreCase));
            if (idx >= 0)
            {
                if (_presets[idx].IsBuiltIn && !clone.IsBuiltIn)
                    throw new InvalidOperationException("Built-in presets cannot be overwritten as custom presets.");
                _presets[idx] = clone;
            }
            else
            {
                _presets.Add(clone);
            }

            _presets = OrderPresets(_presets);
        }

        await PersistAsync();
    }

    public async Task<FanPreset> SaveCurrentAsPresetAsync(
        string name,
        Clv0001FanMode mode,
        int incrementPercent,
        FanCurveProfile cpuCurve,
        FanCurveProfile gpuCurve,
        Clv0001FactoryFanTable? factoryTable = null)
    {
        var preset = CreateCustomPreset(name, mode, incrementPercent, cpuCurve, gpuCurve, factoryTable);
        await SaveAsync(preset, factoryTable);
        return preset.Clone();
    }

    public FanPreset SaveCurrentAsPreset(
        string name,
        Clv0001FanMode mode,
        int incrementPercent,
        FanCurveProfile cpuCurve,
        FanCurveProfile gpuCurve)
    {
        var preset = CreateCustomPreset(name, mode, incrementPercent, cpuCurve, gpuCurve, factoryTable: null);
        lock (_gate)
        {
            _presets.Add(preset.Clone());
            _presets = OrderPresets(_presets);
        }

        return preset.Clone();
    }

    public Task DeletePresetAsync(string id) => DeleteAsync(id);

    public async Task DeleteAsync(string id)
    {
        if (string.IsNullOrWhiteSpace(id))
            return;

        bool removed = false;
        lock (_gate)
        {
            var preset = _presets.FirstOrDefault(p => string.Equals(p.Id, id, StringComparison.OrdinalIgnoreCase));
            if (preset is null)
                return;
            if (preset.IsBuiltIn)
                throw new InvalidOperationException("Built-in presets cannot be deleted.");

            removed = _presets.Remove(preset);
        }

        if (removed)
            await PersistAsync();
    }

    public async Task ResetToFactoryAnchorsAsync(Clv0001FactoryFanTable? factoryTable = null)
    {
        var builtIns = BuildBuiltInPresets(factoryTable);
        var builtInIds = builtIns.Select(b => b.Id).ToHashSet(StringComparer.OrdinalIgnoreCase);

        lock (_gate)
        {
            var customPresets = _presets
                .Where(p => !p.IsBuiltIn && !builtInIds.Contains(p.Id))
                .Select(p => p.Clone())
                .ToList();

            var cpuAnchor = GetSafeAnchor(factoryTable?.CpuFan);
            var gpuAnchor = GetSafeAnchor(factoryTable?.GpuFan);
            foreach (var custom in customPresets)
            {
                custom.CpuCurve = custom.CpuCurve with { T0 = cpuAnchor.T0, D0 = cpuAnchor.D0, T3 = 100, D3 = 100 };
                custom.GpuCurve = custom.GpuCurve with { T0 = gpuAnchor.T0, D0 = gpuAnchor.D0, T3 = 100, D3 = 100 };
                if (!Clv0001FanControlPacketBuilder.ValidateCurve(custom.CpuCurve, out _))
                    custom.CpuCurve = cpuAnchor;
                if (!Clv0001FanControlPacketBuilder.ValidateCurve(custom.GpuCurve, out _))
                    custom.GpuCurve = gpuAnchor;
                custom.UpdatedUtc = DateTime.UtcNow;
            }

            _presets = OrderPresets([.. builtIns, .. customPresets]);
        }

        await PersistAsync();
    }

    public bool ValidatePreset(FanPreset preset, Clv0001FactoryFanTable? factoryTable, out string? error)
    {
        ArgumentNullException.ThrowIfNull(preset);

        if (string.IsNullOrWhiteSpace(preset.Name))
        {
            error = "Preset name is required.";
            return false;
        }

        if (!preset.TryGetFanMode(out _))
        {
            error = $"Unsupported fan mode '{preset.Mode}'.";
            return false;
        }

        if (preset.IncrementPercent is < 0 or > Clv0001FanControlPacketBuilder.MaximumIncrementPercent)
        {
            error = $"Increment percent must be between 0 and {Clv0001FanControlPacketBuilder.MaximumIncrementPercent}.";
            return false;
        }

        if (preset.CpuCurve is null || preset.GpuCurve is null)
        {
            error = "Both CPU and GPU fan curves are required.";
            return false;
        }

        if (!Clv0001FanControlPacketBuilder.ValidateCurve(preset.CpuCurve, out var cpuError))
        {
            error = $"CPU curve invalid: {cpuError}";
            return false;
        }

        if (!Clv0001FanControlPacketBuilder.ValidateCurve(preset.GpuCurve, out var gpuError))
        {
            error = $"GPU curve invalid: {gpuError}";
            return false;
        }

        if (factoryTable is not null)
        {
            if (Clv0001FanControlPacketBuilder.ValidateCurve(factoryTable.CpuFan, out _) &&
                (preset.CpuCurve.T0 != factoryTable.CpuFan.T0 || preset.CpuCurve.D0 != factoryTable.CpuFan.D0))
            {
                error = $"CPU curve anchor must match cmd 13 factory anchor ({factoryTable.CpuFan.T0}°C/{factoryTable.CpuFan.D0}%).";
                return false;
            }

            if (Clv0001FanControlPacketBuilder.ValidateCurve(factoryTable.GpuFan, out _) &&
                (preset.GpuCurve.T0 != factoryTable.GpuFan.T0 || preset.GpuCurve.D0 != factoryTable.GpuFan.D0))
            {
                error = $"GPU curve anchor must match cmd 13 factory anchor ({factoryTable.GpuFan.T0}°C/{factoryTable.GpuFan.D0}%).";
                return false;
            }
        }

        error = null;
        return true;
    }

    public static List<FanPreset> BuildBuiltInPresets(Clv0001FactoryFanTable? factoryTable = null)
    {
        var cpuFactory = GetSafeAnchor(factoryTable?.CpuFan);
        var gpuFactory = GetSafeAnchor(factoryTable?.GpuFan);
        var now = DateTime.UtcNow;

        return
        [
            new FanPreset
            {
                Id = SilentStudyId,
                Name = "Silent Study",
                IsBuiltIn = true,
                Mode = nameof(Clv0001FanMode.Automatic),
                IncrementPercent = 0,
                CpuCurve = BuildGentleCurve(cpuFactory),
                GpuCurve = BuildGentleCurve(gpuFactory),
                UpdatedUtc = now
            },
            new FanPreset
            {
                Id = BalancedId,
                Name = "Balanced",
                IsBuiltIn = true,
                Mode = nameof(Clv0001FanMode.Automatic),
                IncrementPercent = 10,
                CpuCurve = cpuFactory,
                GpuCurve = gpuFactory,
                UpdatedUtc = now
            },
            new FanPreset
            {
                Id = GamingId,
                Name = "Gaming",
                IsBuiltIn = true,
                Mode = nameof(Clv0001FanMode.Custom),
                IncrementPercent = 25,
                CpuCurve = BuildGamingCurve(cpuFactory),
                GpuCurve = BuildGamingCurve(gpuFactory),
                UpdatedUtc = now
            }
        ];
    }

    private FanPreset CreateCustomPreset(
        string name,
        Clv0001FanMode mode,
        int incrementPercent,
        FanCurveProfile cpuCurve,
        FanCurveProfile gpuCurve,
        Clv0001FactoryFanTable? factoryTable)
    {
        var preset = new FanPreset
        {
            Id = Guid.NewGuid().ToString("N"),
            Name = name?.Trim() ?? string.Empty,
            IsBuiltIn = false,
            Mode = mode.ToString(),
            IncrementPercent = Math.Clamp(incrementPercent, 0, Clv0001FanControlPacketBuilder.MaximumIncrementPercent),
            CpuCurve = cpuCurve,
            GpuCurve = gpuCurve,
            UpdatedUtc = DateTime.UtcNow
        };

        if (!ValidatePreset(preset, factoryTable, out var error))
            throw new InvalidOperationException($"Preset validation failed: {error}");

        return preset;
    }

    private static FanCurveProfile GetSafeAnchor(FanCurveProfile? candidate) =>
        candidate is not null && Clv0001FanControlPacketBuilder.ValidateCurve(candidate, out _)
            ? candidate
            : FanCurveProfile.Default;

    private static FanCurveProfile BuildGentleCurve(FanCurveProfile anchor)
    {
        var t1 = Math.Clamp(Math.Max(anchor.T0 + 15, 65), anchor.T0 + 5, 85);
        var d1 = Math.Clamp(Math.Max(anchor.D0 + 10, 38), Math.Max(25, anchor.D0), 100);
        var t2 = Math.Clamp(Math.Max(t1 + 10, 82), t1 + 5, 90);
        var d2 = Math.Clamp(Math.Max(d1 + 18, 60), Math.Max(40, d1), 100);
        var candidate = new FanCurveProfile(anchor.T0, anchor.D0, t1, d1, t2, d2, 100, 100);
        return Clv0001FanControlPacketBuilder.ValidateCurve(candidate, out _) ? candidate : anchor;
    }

    private static FanCurveProfile BuildGamingCurve(FanCurveProfile anchor)
    {
        var t1 = Math.Clamp(Math.Max(anchor.T0 + 10, 62), anchor.T0 + 5, 80);
        var d1 = Math.Clamp(Math.Max(anchor.D0 + 22, 58), Math.Max(25, anchor.D0), 100);
        var t2 = Math.Clamp(Math.Max(t1 + 13, 78), t1 + 5, 85);
        var d2 = Math.Clamp(Math.Max(d1 + 25, 85), Math.Max(40, d1), 100);
        var candidate = new FanCurveProfile(anchor.T0, anchor.D0, t1, d1, t2, d2, 100, 100);
        return Clv0001FanControlPacketBuilder.ValidateCurve(candidate, out _) ? candidate : anchor;
    }

    private static List<FanPreset> OrderPresets(IEnumerable<FanPreset> presets) =>
        presets
            .OrderBy(p => p.IsBuiltIn ? 0 : 1)
            .ThenBy(p => p.Id switch
            {
                SilentStudyId => 0,
                BalancedId => 1,
                GamingId => 2,
                _ => 3
            })
            .ThenBy(p => p.Name, StringComparer.OrdinalIgnoreCase)
            .ToList();

    private async Task PersistAsync()
    {
        var directory = Path.GetDirectoryName(_path);
        if (!string.IsNullOrWhiteSpace(directory))
            Directory.CreateDirectory(directory);

        string json;
        lock (_gate)
            json = JsonSerializer.Serialize(_presets, JsonOptions);

        var tempPath = $"{_path}.{Guid.NewGuid():N}.tmp";
        try
        {
            await File.WriteAllTextAsync(tempPath, json);
            File.Move(tempPath, _path, overwrite: true);
        }
        finally
        {
            if (File.Exists(tempPath))
            {
                try { File.Delete(tempPath); } catch { /* Best-effort cleanup */ }
            }
        }
    }
}
