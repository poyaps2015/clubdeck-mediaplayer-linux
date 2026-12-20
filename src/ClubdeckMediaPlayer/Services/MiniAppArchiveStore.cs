using System.IO;
using System.Text.Json;
using ClubdeckMediaPlayer.Models;

namespace ClubdeckMediaPlayer.Services;

public sealed class MiniAppArchiveStore
{
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };
    private readonly object _sync = new();
    private Dictionary<long, List<MiniAppArchiveEntry>> _entries;

    public MiniAppArchiveStore()
    {
        _entries = Load();
    }

    private static string StorePath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "ClubdeckMediaPlayer", "mini-app-archive.json");

    public IReadOnlyList<MiniAppArchiveEntry> GetForUser(long userId)
    {
        lock (_sync)
        {
            return _entries.TryGetValue(userId, out var entries)
                ? entries.OrderByDescending(entry => entry.AddedAtUtc).ToList()
                : Array.Empty<MiniAppArchiveEntry>();
        }
    }

    public void Add(long userId, string title, string url, string platform)
    {
        if (userId <= 0 || string.IsNullOrWhiteSpace(title) || string.IsNullOrWhiteSpace(url))
            return;

        lock (_sync)
        {
            if (!_entries.TryGetValue(userId, out var entries))
            {
                entries = new List<MiniAppArchiveEntry>();
                _entries[userId] = entries;
            }

            entries.RemoveAll(entry => string.Equals(entry.Url, url, StringComparison.OrdinalIgnoreCase));
            entries.Insert(0, new MiniAppArchiveEntry(title, url, platform, DateTimeOffset.UtcNow));
            if (entries.Count > 100) entries.RemoveRange(100, entries.Count - 100);
            SaveLocked();
        }
    }

    private static Dictionary<long, List<MiniAppArchiveEntry>> Load()
    {
        try
        {
            if (!File.Exists(StorePath))
                return new Dictionary<long, List<MiniAppArchiveEntry>>();
            return JsonSerializer.Deserialize<Dictionary<long, List<MiniAppArchiveEntry>>>(
                       File.ReadAllText(StorePath), JsonOptions)
                   ?? new Dictionary<long, List<MiniAppArchiveEntry>>();
        }
        catch
        {
            return new Dictionary<long, List<MiniAppArchiveEntry>>();
        }
    }

    private void SaveLocked()
    {
        var directory = Path.GetDirectoryName(StorePath)!;
        Directory.CreateDirectory(directory);
        var temporaryPath = StorePath + ".tmp";
        File.WriteAllText(temporaryPath, JsonSerializer.Serialize(_entries, JsonOptions));
        File.Move(temporaryPath, StorePath, overwrite: true);
    }
}
