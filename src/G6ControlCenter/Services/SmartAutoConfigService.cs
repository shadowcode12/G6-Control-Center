using System.IO;
using System.Text.Json;
using G6ControlCenter.Models;

namespace G6ControlCenter.Services;

public interface ISmartAutoConfigService
{
    string ConfigPath { get; }
    SmartAutoConfig Load();
    void Save(SmartAutoConfig config);
}

public sealed class JsonSmartAutoConfigService : ISmartAutoConfigService
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true
    };

    public JsonSmartAutoConfigService(string? configPath = null)
    {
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

            var json = File.ReadAllText(ConfigPath);
            var parsed = JsonSerializer.Deserialize<SmartAutoConfig>(json, JsonOptions);
            if (parsed is null)
                return new SmartAutoConfig();

            parsed.CustomGameProcesses ??= [];
            parsed.CustomEditingProcesses ??= [];
            return parsed;
        }
        catch
        {
            return new SmartAutoConfig();
        }
    }

    public void Save(SmartAutoConfig config)
    {
        ArgumentNullException.ThrowIfNull(config);
        try
        {
            var directory = Path.GetDirectoryName(ConfigPath);
            if (!string.IsNullOrWhiteSpace(directory))
                Directory.CreateDirectory(directory);

            var json = JsonSerializer.Serialize(config, JsonOptions);
            File.WriteAllText(ConfigPath, json);
        }
        catch
        {
            // Never crash UI if user-space config persistence fails.
        }
    }
}
