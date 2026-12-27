using System.IO;
using System.Text.Json;

namespace G6ControlCenter.Services;

public sealed class UserPreferences
{
    public bool MinimizeToTrayOnClose { get; set; } = true;
    public bool PauseKeyboardEffectsOnBattery { get; set; } = false;
}

public interface IUserPreferencesService
{
    UserPreferences Current { get; }
    string SettingsPath { get; }
    UserPreferences Load();
    void Save(UserPreferences preferences);
}

public sealed class JsonUserPreferencesService : IUserPreferencesService
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true
    };

    private readonly string _path;
    private readonly object _gate = new();
    private UserPreferences _current = new();

    public JsonUserPreferencesService(string? path = null)
    {
        _path = path ?? Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "G6ControlCenter",
            "settings.json");
    }

    public UserPreferences Current
    {
        get
        {
            lock (_gate)
                return new UserPreferences
                {
                    MinimizeToTrayOnClose = _current.MinimizeToTrayOnClose,
                    PauseKeyboardEffectsOnBattery = _current.PauseKeyboardEffectsOnBattery
                };
        }
    }

    public string SettingsPath => _path;

    public UserPreferences Load()
    {
        UserPreferences loaded;
        if (!File.Exists(_path))
        {
            loaded = new UserPreferences();
            Save(loaded);
            return loaded;
        }

        try
        {
            var json = File.ReadAllText(_path);
            loaded = JsonSerializer.Deserialize<UserPreferences>(json, JsonOptions) ?? new UserPreferences();
        }
        catch (Exception ex) when (ex is JsonException or IOException or NotSupportedException or UnauthorizedAccessException)
        {
            loaded = new UserPreferences();
        }

        lock (_gate)
            _current = new UserPreferences
            {
                MinimizeToTrayOnClose = loaded.MinimizeToTrayOnClose,
                PauseKeyboardEffectsOnBattery = loaded.PauseKeyboardEffectsOnBattery
            };
        return Current;
    }

    public void Save(UserPreferences preferences)
    {
        ArgumentNullException.ThrowIfNull(preferences);
        var snapshot = new UserPreferences
        {
            MinimizeToTrayOnClose = preferences.MinimizeToTrayOnClose,
            PauseKeyboardEffectsOnBattery = preferences.PauseKeyboardEffectsOnBattery
        };
        lock (_gate)
            _current = snapshot;

        try
        {
            var directory = Path.GetDirectoryName(_path);
            if (!string.IsNullOrWhiteSpace(directory))
                Directory.CreateDirectory(directory);

            var tempPath = $"{_path}.{Guid.NewGuid():N}.tmp";
            var json = JsonSerializer.Serialize(snapshot, JsonOptions);
            File.WriteAllText(tempPath, json);
            File.Move(tempPath, _path, overwrite: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Preference write failures must not block UI interactions or exit.
        }
    }
}
