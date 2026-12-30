using System.IO;
using System.Text.Json;

namespace IslandOne;

/// <summary>User settings, stored as JSON in %AppData%\IslandOne\settings.json.</summary>
public sealed class AppSettings
{
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };

    public bool StartWithWindows { get; set; }
    public bool DropZone { get; set; } = true;
    public bool ChargingAlerts { get; set; } = true;
    public bool CallDetection { get; set; } = true;

    /// <summary>Optional add-on. Needs administrator permission; the app works fully without it.</summary>
    public bool HardwareSensors { get; set; }

    public event Action? Changed;

    private static string FilePath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "IslandOne", "settings.json");

    public static AppSettings Load()
    {
        try
        {
            if (File.Exists(FilePath))
                return JsonSerializer.Deserialize<AppSettings>(File.ReadAllText(FilePath)) ?? new AppSettings();
        }
        catch
        {
            // a broken settings file should never stop the island from starting
        }
        return new AppSettings();
    }

    public void Save()
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
            File.WriteAllText(FilePath, JsonSerializer.Serialize(this, JsonOptions));
        }
        catch
        {
            // read-only profile etc.: keep running with the in-memory values
        }
        Changed?.Invoke();
    }
}
