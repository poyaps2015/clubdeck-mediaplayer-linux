using System.IO;
using System.Text.Json;

namespace ClubdeckMediaPlayer.Models;

/// <summary>
/// Telegram Bot API endpoint settings. The default is the official cloud API.
/// A custom base URL must be a loopback address: the local Bot API server must never
/// be exposed publicly.
/// </summary>
public sealed class TelegramApiSettings
{
    public const string DefaultApiBaseUrl = "https://api.telegram.org";

    public string ApiBaseUrl { get; set; } = DefaultApiBaseUrl;

    public static string SettingsPath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "ClubdeckMediaPlayer", "telegram-bot-api.json");

    public static TelegramApiSettings Load()
    {
        try
        {
            if (!File.Exists(SettingsPath)) return new TelegramApiSettings();
            var settings = JsonSerializer.Deserialize<TelegramApiSettings>(File.ReadAllText(SettingsPath))
                           ?? new TelegramApiSettings();
            if (string.IsNullOrWhiteSpace(settings.ApiBaseUrl))
                settings.ApiBaseUrl = DefaultApiBaseUrl;
            return settings;
        }
        catch
        {
            return new TelegramApiSettings();
        }
    }

    public void Save()
    {
        var directory = Path.GetDirectoryName(SettingsPath)!;
        Directory.CreateDirectory(directory);
        File.WriteAllText(SettingsPath, JsonSerializer.Serialize(this, new JsonSerializerOptions { WriteIndented = true }));
    }
}
