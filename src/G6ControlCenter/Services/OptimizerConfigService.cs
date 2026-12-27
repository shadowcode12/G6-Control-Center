using System.IO;
using System.Text.Json;
using G6ControlCenter.Security;

namespace G6ControlCenter.Services;

public sealed class OptimizerConfig
{
    public List<string> CustomBoostApps { get; set; } = [];
    public List<string> UncheckedApps { get; set; } = [];
}

public interface IOptimizerConfigService
{
    string ConfigPath { get; }
    OptimizerConfig Load();
    void Save(OptimizerConfig config);
}

public sealed class JsonOptimizerConfigService : IOptimizerConfigService
{
    private static readonly JsonSerializerOptions JsonOptions = ConfigValidator.CreateSafeJsonOptions();
    private readonly IControlAuditLog? _auditLog;

    public JsonOptimizerConfigService(string? configPath = null, IControlAuditLog? auditLog = null)
    {
        _auditLog = auditLog;
        ConfigPath = string.IsNullOrWhiteSpace(configPath)
            ? Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "G6ControlCenter",
                "optimizer.json")
            : configPath;
    }

    public string ConfigPath { get; }

    public OptimizerConfig Load()
    {
        try
        {
            if (!File.Exists(ConfigPath))
                return new OptimizerConfig();

            if (!ConfigValidator.TryReadSafeJsonText(ConfigPath, out var json, out var readError))
            {
                ConfigValidator.LogConfigWarning(_auditLog, "optimizer.json", readError ?? "Config rejected.");
                return new OptimizerConfig();
            }

            var parsed = JsonSerializer.Deserialize<OptimizerConfig>(json, JsonOptions);
            if (parsed is null)
            {
                ConfigValidator.LogConfigWarning(_auditLog, "optimizer.json", "Config deserialized to null; using defaults.");
                return new OptimizerConfig();
            }

            var safeCustom = ConfigValidator.SanitizeProcessList(parsed.CustomBoostApps, out var rejectedCustom);
            if (rejectedCustom > 0)
                ConfigValidator.LogConfigWarning(_auditLog, "optimizer.json", $"Rejected {rejectedCustom} invalid custom boost app entry(ies).");

            var safeUnchecked = ConfigValidator.SanitizeProcessList(parsed.UncheckedApps, out var rejectedUnchecked);
            if (rejectedUnchecked > 0)
                ConfigValidator.LogConfigWarning(_auditLog, "optimizer.json", $"Rejected {rejectedUnchecked} invalid unchecked app entry(ies).");

            return new OptimizerConfig
            {
                CustomBoostApps = safeCustom,
                UncheckedApps = safeUnchecked
            };
        }
        catch (Exception ex) when (ex is JsonException or IOException or NotSupportedException or UnauthorizedAccessException)
        {
            ConfigValidator.LogConfigWarning(_auditLog, "optimizer.json", $"Malformed config ({ex.GetType().Name}); using defaults.");
            return new OptimizerConfig();
        }
    }

    public void Save(OptimizerConfig config)
    {
        ArgumentNullException.ThrowIfNull(config);
        try
        {
            var sanitized = new OptimizerConfig
            {
                CustomBoostApps = ConfigValidator.SanitizeProcessList(config.CustomBoostApps, out _),
                UncheckedApps = ConfigValidator.SanitizeProcessList(config.UncheckedApps, out _)
            };

            var dir = Path.GetDirectoryName(ConfigPath);
            if (!string.IsNullOrEmpty(dir))
                Directory.CreateDirectory(dir);

            var json = JsonSerializer.Serialize(sanitized, JsonOptions);
            File.WriteAllText(ConfigPath, json);
        }
        catch
        {
            // Best-effort persistence
        }
    }
}
