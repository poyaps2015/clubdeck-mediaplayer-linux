using System.IO;
using System.Text.Json;

namespace ClubdeckMediaPlayer.Models;

public sealed class ClubWatchSettings
{
    public string ClubName { get; set; } = "";
    public bool Active { get; set; }
    public string ClubdeckPath { get; set; } = "";

    public static string SettingsPath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "ClubdeckMediaPlayer", "club-watch.json");

    public static ClubWatchSettings Load()
    {
        try
        {
            if (!File.Exists(SettingsPath)) return new ClubWatchSettings();
            return JsonSerializer.Deserialize<ClubWatchSettings>(File.ReadAllText(SettingsPath)) ?? new ClubWatchSettings();
        }
        catch
        {
            return new ClubWatchSettings();
        }
    }

    public void Save()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(SettingsPath)!);
        File.WriteAllText(SettingsPath, JsonSerializer.Serialize(this, new JsonSerializerOptions { WriteIndented = true }));
    }
}
