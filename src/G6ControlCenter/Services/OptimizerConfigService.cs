using System.IO;
using System.Text.Json;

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
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true
    };

    public JsonOptimizerConfigService(string? configPath = null)
    {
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

            var json = File.ReadAllText(ConfigPath);
            return JsonSerializer.Deserialize<OptimizerConfig>(json, JsonOptions) ?? new OptimizerConfig();
        }
        catch
        {
            return new OptimizerConfig();
        }
    }

    public void Save(OptimizerConfig config)
    {
        ArgumentNullException.ThrowIfNull(config);
        try
        {
            var dir = Path.GetDirectoryName(ConfigPath);
            if (!string.IsNullOrEmpty(dir))
                Directory.CreateDirectory(dir);

            var json = JsonSerializer.Serialize(config, JsonOptions);
            File.WriteAllText(ConfigPath, json);
        }
        catch
        {
            // Best-effort persistence
        }
    }
}
