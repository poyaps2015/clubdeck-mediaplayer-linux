using System.IO;
using System.Text.Json;

namespace ClubdeckMediaPlayer.Models;

public sealed class TelegramMiniAppSettings
{
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };

    public int Port { get; set; } = 8787;
    public string PublicUrl { get; set; } = "";

    public static string SettingsPath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "ClubdeckMediaPlayer", "telegram-mini-app.json");

    public static TelegramMiniAppSettings Load()
    {
        try
        {
            if (!File.Exists(SettingsPath)) return new TelegramMiniAppSettings();
            return JsonSerializer.Deserialize<TelegramMiniAppSettings>(File.ReadAllText(SettingsPath), JsonOptions)
                   ?? new TelegramMiniAppSettings();
        }
        catch
        {
            return new TelegramMiniAppSettings();
        }
    }

    public void Save()
    {
        var directory = Path.GetDirectoryName(SettingsPath)!;
        Directory.CreateDirectory(directory);
        File.WriteAllText(SettingsPath, JsonSerializer.Serialize(this, JsonOptions));
    }
}
