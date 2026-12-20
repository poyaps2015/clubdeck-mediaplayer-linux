using System.IO;
using System.Security.Cryptography;
using System.Text.Json;

namespace ClubdeckMediaPlayer.Models;

/// <summary>
/// Persistent settings for the player-hosted WebSocket server. The access token is generated once
/// and kept in the user's local application data; it is never written to logs or the source tree.
/// </summary>
public sealed class PlayerWebSocketSettings
{
    public int Port { get; set; } = 8788;
    public string AccessToken { get; set; } = "";

    public static string SettingsPath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "ClubdeckMediaPlayer", "player-websocket.json");

    public static PlayerWebSocketSettings Load()
    {
        PlayerWebSocketSettings settings;
        try
        {
            settings = File.Exists(SettingsPath)
                ? JsonSerializer.Deserialize<PlayerWebSocketSettings>(File.ReadAllText(SettingsPath)) ?? new PlayerWebSocketSettings()
                : new PlayerWebSocketSettings();
        }
        catch
        {
            settings = new PlayerWebSocketSettings();
        }

        if (settings.Port is < 1024 or > 65535)
            settings.Port = 8788;
        if (string.IsNullOrWhiteSpace(settings.AccessToken) || settings.AccessToken.Length < 32)
            settings.AccessToken = NewToken();

        try { settings.Save(); } catch { /* A read-only profile must not prevent the server from starting. */ }
        return settings;
    }

    public void Save()
    {
        var directory = Path.GetDirectoryName(SettingsPath)!;
        Directory.CreateDirectory(directory);
        File.WriteAllText(SettingsPath, JsonSerializer.Serialize(this, new JsonSerializerOptions { WriteIndented = true }));
    }

    public static string NewToken()
    {
        var bytes = RandomNumberGenerator.GetBytes(32);
        return Convert.ToBase64String(bytes).Replace('+', '-').Replace('/', '_').TrimEnd('=');
    }
}
