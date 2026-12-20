using System.IO;
using System.Security.Cryptography;
using System.Text;

namespace ClubdeckMediaPlayer.Services;

/// <summary>
/// Owns the on-disk locations used for Telegram downloads and cached video thumbnails.
/// All paths stay under %LOCALAPPDATA%\ClubdeckMediaPlayer so downloaded media can never be
/// written next to the application binaries.
/// </summary>
public sealed class MediaMetadataService
{
    public static string RootFolder => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "ClubdeckMediaPlayer");

    public static string LocalAudioFolder => Path.Combine(RootFolder, "LocalAudio");
    public static string LocalVideoFolder => Path.Combine(RootFolder, "LocalVideo");
    public static string ThumbnailFolder => Path.Combine(RootFolder, "Thumbnails");

    public string? FindThumbnail(string mediaPath) => File.Exists(GetThumbnailPath(mediaPath)) ? GetThumbnailPath(mediaPath) : null;

    /// <summary>
    /// Returns the cache path for a video thumbnail. The extension is .png because libvlc 3.x
    /// always writes snapshot files as PNG regardless of the requested file extension.
    /// </summary>
    public string GetThumbnailPath(string mediaPath)
    {
        var fullPath = SafeFullPath(mediaPath);
        var stamp = "";
        try
        {
            var info = new FileInfo(fullPath);
            if (info.Exists) stamp = info.Length.ToString() + ":" + info.LastWriteTimeUtc.Ticks.ToString();
        }
        catch { }

        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(fullPath.ToLowerInvariant() + "|" + stamp));
        return Path.Combine(ThumbnailFolder, Convert.ToHexString(hash)[..24].ToLowerInvariant() + ".png");
    }

    public static void EnsureFolder(string folder)
    {
        if (string.IsNullOrWhiteSpace(folder)) return;
        Directory.CreateDirectory(folder);
    }

    private static string SafeFullPath(string path)
    {
        try { return Path.GetFullPath(path); }
        catch { return path; }
    }
}
