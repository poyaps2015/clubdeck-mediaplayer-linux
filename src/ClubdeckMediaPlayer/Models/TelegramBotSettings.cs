using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace ClubdeckMediaPlayer.Models;

public sealed class TelegramBotSettings
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter() }
    };

    public long AdminUserId { get; set; }
    public Dictionary<long, TelegramRole> Users { get; set; } = new();

    public static string SettingsPath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "ClubdeckMediaPlayer", "telegram-users.json");

    public static TelegramBotSettings Load()
    {
        try
        {
            if (!File.Exists(SettingsPath)) return new TelegramBotSettings();
            return JsonSerializer.Deserialize<TelegramBotSettings>(File.ReadAllText(SettingsPath), JsonOptions)
                   ?? new TelegramBotSettings();
        }
        catch
        {
            return new TelegramBotSettings();
        }
    }

    public void Save()
    {
        var directory = Path.GetDirectoryName(SettingsPath)!;
        Directory.CreateDirectory(directory);
        File.WriteAllText(SettingsPath, JsonSerializer.Serialize(this, JsonOptions));
    }

    public TelegramRole? GetRole(long userId)
    {
        if (userId == AdminUserId && AdminUserId > 0) return TelegramRole.Admin;
        return Users.TryGetValue(userId, out var role) ? role : null;
    }
}
