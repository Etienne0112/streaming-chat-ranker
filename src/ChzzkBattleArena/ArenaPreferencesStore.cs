using System.IO;
using System.Text.Json;

namespace ChzzkBattleArena;

public sealed class ArenaPreferencesStore
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = true
    };

    private readonly string _filePath;

    public ArenaPreferencesStore(string dataDirectory)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(dataDirectory);
        var safeDirectory = Path.GetFullPath(dataDirectory);
        Directory.CreateDirectory(safeDirectory);
        _filePath = Path.Combine(safeDirectory, "preferences.json");
    }

    public ArenaPreferences Load()
    {
        try
        {
            if (!File.Exists(_filePath))
            {
                return new ArenaPreferences();
            }

            return JsonSerializer.Deserialize<ArenaPreferences>(
                       File.ReadAllText(_filePath),
                       JsonOptions)
                   ?? new ArenaPreferences();
        }
        catch (Exception exception) when (
            exception is IOException or UnauthorizedAccessException or JsonException)
        {
            return new ArenaPreferences();
        }
    }

    public void Save(ArenaPreferences preferences)
    {
        ArgumentNullException.ThrowIfNull(preferences);
        var temporaryPath = _filePath + ".tmp";
        File.WriteAllText(temporaryPath, JsonSerializer.Serialize(preferences, JsonOptions));
        File.Move(temporaryPath, _filePath, true);
    }
}

public sealed class ArenaPreferences
{
    public string ChannelInput { get; set; } = string.Empty;
    public bool AutoConnect { get; set; } = true;
    public int TeamCount { get; set; } = 2;
    public bool TeamMode { get; set; }
}
