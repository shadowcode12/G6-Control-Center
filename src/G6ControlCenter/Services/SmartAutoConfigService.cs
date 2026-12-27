using System.IO;
using System.Text.Json;
using G6ControlCenter.Models;
using G6ControlCenter.Security;

namespace G6ControlCenter.Services;

public interface ISmartAutoConfigService
{
    string ConfigPath { get; }
    SmartAutoConfig Load();
    void Save(SmartAutoConfig config);
}

public sealed class JsonSmartAutoConfigService : ISmartAutoConfigService
{
    private static readonly JsonSerializerOptions JsonOptions = ConfigValidator.CreateSafeJsonOptions();
    private readonly IControlAuditLog? _auditLog;

    public JsonSmartAutoConfigService(string? configPath = null, IControlAuditLog? auditLog = null)
    {
        _auditLog = auditLog;
        ConfigPath = string.IsNullOrWhiteSpace(configPath)
            ? Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "G6ControlCenter",
                "smart-auto.json")
            : configPath;
    }

    public string ConfigPath { get; }

    public SmartAutoConfig Load()
    {
        try
        {
            if (!File.Exists(ConfigPath))
                return new SmartAutoConfig();

            if (!ConfigValidator.TryReadSafeJsonText(ConfigPath, out var json, out var readError))
            {
                ConfigValidator.LogConfigWarning(_auditLog, "smart-auto.json", readError ?? "Config rejected.");
                return new SmartAutoConfig();
            }

            var parsed = JsonSerializer.Deserialize<SmartAutoConfig>(json, JsonOptions);
            if (parsed is null)
            {
                ConfigValidator.LogConfigWarning(_auditLog, "smart-auto.json", "Config deserialized to null; using defaults.");
                return new SmartAutoConfig();
            }

            var safeGpuCap = ConfigValidator.ClampGpuClockCap(parsed.GamingGpuCapMHz, out var gpuClamped);
            if (gpuClamped)
            {
                ConfigValidator.LogConfigWarning(
                    _auditLog,
                    "smart-auto.json",
                    $"GamingGpuCapMHz ({parsed.GamingGpuCapMHz}) clamped to {safeGpuCap} MHz.");
                parsed.GamingGpuCapMHz = safeGpuCap;
            }

            var safeGames = ConfigValidator.SanitizeProcessList(parsed.CustomGameProcesses, out var rejectedGames);
            if (rejectedGames > 0)
                ConfigValidator.LogConfigWarning(_auditLog, "smart-auto.json", $"Rejected {rejectedGames} invalid custom game process entry(ies).");
            parsed.CustomGameProcesses = safeGames;

            var safeEditing = ConfigValidator.SanitizeProcessList(parsed.CustomEditingProcesses, out var rejectedEditing);
            if (rejectedEditing > 0)
                ConfigValidator.LogConfigWarning(_auditLog, "smart-auto.json", $"Rejected {rejectedEditing} invalid custom editing process entry(ies).");
            parsed.CustomEditingProcesses = safeEditing;

            return parsed;
        }
        catch (Exception ex) when (ex is JsonException or IOException or NotSupportedException or UnauthorizedAccessException)
        {
            ConfigValidator.LogConfigWarning(_auditLog, "smart-auto.json", $"Malformed config ({ex.GetType().Name}); using defaults.");
            return new SmartAutoConfig();
        }
    }

    public void Save(SmartAutoConfig config)
    {
        ArgumentNullException.ThrowIfNull(config);
        try
        {
            var sanitized = new SmartAutoConfig
            {
                AutoSwitchRefreshOnPowerChange = config.AutoSwitchRefreshOnPowerChange,
                GamingGpuCapMHz = ConfigValidator.ClampGpuClockCap(config.GamingGpuCapMHz, out _),
                CustomGameProcesses = ConfigValidator.SanitizeProcessList(config.CustomGameProcesses, out _),
                CustomEditingProcesses = ConfigValidator.SanitizeProcessList(config.CustomEditingProcesses, out _)
            };

            var directory = Path.GetDirectoryName(ConfigPath);
            if (!string.IsNullOrWhiteSpace(directory))
                Directory.CreateDirectory(directory);

            var json = JsonSerializer.Serialize(sanitized, JsonOptions);
            File.WriteAllText(ConfigPath, json);
        }
        catch
        {
            // Never crash UI if user-space config persistence fails.
        }
    }
}
