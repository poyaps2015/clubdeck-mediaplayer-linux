using System.IO;
using System.Text;
using System.Text.Json;

namespace ClubdeckMediaPlayer.Models;

/// <summary>Persistent allowlist and polling preferences for the Clubhouse Ping monitor.</summary>
public sealed class ClubPingSettings
{
    // The allowlist intentionally uses the sender's visible Clubhouse display name,
    // not the @username. This matches the text exposed by Recent activities in Clubdeck 2.6.5.
    public bool Active { get; set; }
    public List<string> AllowedDisplayNames { get; set; } = new() { "Pouya Sky" };
    public int PollIntervalMilliseconds { get; set; } = 800;

    public static string SettingsPath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "ClubdeckMediaPlayer", "club-ping-monitor.json");

    public static ClubPingSettings Load()
    {
        try
        {
            if (!File.Exists(SettingsPath))
                return new ClubPingSettings();

            var settings = JsonSerializer.Deserialize<ClubPingSettings>(File.ReadAllText(SettingsPath))
                ?? new ClubPingSettings();
            settings.AllowedDisplayNames ??= new List<string>();
            settings.AllowedDisplayNames = settings.AllowedDisplayNames
                .Select(NormalizeDisplayName)
                .Where(IsValidDisplayName)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();
            settings.PollIntervalMilliseconds = Math.Clamp(settings.PollIntervalMilliseconds, 500, 5000);
            return settings;
        }
        catch
        {
            return new ClubPingSettings();
        }
    }

    public void Save()
    {
        AllowedDisplayNames = (AllowedDisplayNames ?? new List<string>())
            .Select(NormalizeDisplayName)
            .Where(IsValidDisplayName)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(x => x, StringComparer.OrdinalIgnoreCase)
            .ToList();
        PollIntervalMilliseconds = Math.Clamp(PollIntervalMilliseconds, 500, 5000);
        Directory.CreateDirectory(Path.GetDirectoryName(SettingsPath)!);
        File.WriteAllText(SettingsPath, JsonSerializer.Serialize(this, new JsonSerializerOptions { WriteIndented = true }));
    }

    /// <summary>Normalize whitespace and Unicode composition, while preserving the visible name and its casing.</summary>
    public static string NormalizeDisplayName(string? value)
    {
        var normalized = (value ?? string.Empty).Normalize(NormalizationForm.FormC);
        return string.Join(" ", normalized.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
    }

    public static bool IsValidDisplayName(string value) =>
        value.Length is >= 1 and <= 80 && !value.Any(char.IsControl);

    /// <summary>Display names contain spaces, so semicolon, pipe, or newline are the multi-entry separators.</summary>
    public static List<string> ParseDisplayNames(string? input) =>
        (input ?? string.Empty)
            .Split(new[] { ';', '|', '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries)
            .Select(NormalizeDisplayName)
            .Where(IsValidDisplayName)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
}
