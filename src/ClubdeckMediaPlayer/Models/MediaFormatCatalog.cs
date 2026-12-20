using System.IO;

namespace ClubdeckMediaPlayer.Models;

public enum MediaKind
{
    Audio,
    Video
}

/// <summary>
/// Central list of the audio/video container formats the player accepts. Extension checks are
/// only a first pass; LibVLC remains the authority on whether a file can actually be decoded.
/// </summary>
public static class MediaFormatCatalog
{
    public static readonly IReadOnlySet<string> VideoExtensions = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        ".mp4", ".mkv", ".avi", ".mov", ".wmv", ".webm", ".flv", ".mpeg", ".mpg", ".m4v", ".3gp",
        ".ts", ".m2ts", ".mts", ".vob", ".ogv", ".divx", ".asf", ".f4v"
    };

    public static readonly IReadOnlySet<string> AudioExtensions = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        ".mp3", ".m4a", ".aac", ".ogg", ".oga", ".opus", ".wav", ".flac", ".wma", ".weba",
        ".mka", ".aiff", ".aif", ".amr", ".mid", ".midi"
    };

    private static readonly string VideoPattern = string.Join(";", VideoExtensions.Select(extension => "*" + extension));
    private static readonly string AudioPattern = string.Join(";", AudioExtensions.Select(extension => "*" + extension));

    public static readonly string VideoFilter = "Video files|" + VideoPattern;
    public static readonly string AudioFilter = "Audio files|" + AudioPattern;
    public static readonly string MediaFilter =
        "Media files|" + VideoPattern + ";" + AudioPattern + "|" + VideoFilter + "|" + AudioFilter + "|All files|*.*";

    public static bool IsVideoFile(string path) => IsVideoExtension(SafeExtension(path));

    public static bool IsAudioFile(string path) => IsAudioExtension(SafeExtension(path));

    public static bool IsVideoExtension(string? extension) =>
        !string.IsNullOrWhiteSpace(extension) && VideoExtensions.Contains(extension.StartsWith('.') ? extension : "." + extension);

    public static bool IsAudioExtension(string? extension) =>
        !string.IsNullOrWhiteSpace(extension) && AudioExtensions.Contains(extension.StartsWith('.') ? extension : "." + extension);

    public static bool IsKnownMediaFile(string path) => IsVideoFile(path) || IsAudioFile(path);

    public static MediaKind DetectKind(string path) => IsVideoFile(path) ? MediaKind.Video : MediaKind.Audio;

    /// <summary>
    /// Returns a lower-case extension with a leading dot when it is a known media container,
    /// otherwise null. Used to reject unexpectedly named Telegram documents.
    /// </summary>
    public static string? NormalizeMediaExtension(string? extension)
    {
        if (string.IsNullOrWhiteSpace(extension)) return null;

        var value = extension.Trim();
        if (!value.StartsWith('.')) value = "." + value;
        if (value.Length is < 2 or > 12) return null;
        if (value.Any(character => !char.IsLetterOrDigit(character) && character != '.')) return null;

        value = value.ToLowerInvariant();
        return VideoExtensions.Contains(value) || AudioExtensions.Contains(value) ? value : null;
    }

    public static string? ExtensionFromMime(string? mimeType)
    {
        if (string.IsNullOrWhiteSpace(mimeType)) return null;
        var mime = mimeType.Split(';')[0].Trim().ToLowerInvariant();
        return mime switch
        {
            "video/mp4" => ".mp4",
            "video/quicktime" => ".mov",
            "video/x-msvideo" or "video/avi" => ".avi",
            "video/x-matroska" => ".mkv",
            "video/webm" => ".webm",
            "video/x-ms-wmv" or "video/x-ms-asf" => ".wmv",
            "video/x-flv" => ".flv",
            "video/mpeg" or "video/mp2t" => ".mpg",
            "video/3gpp" => ".3gp",
            "video/x-m4v" => ".m4v",
            "video/ogg" => ".ogv",
            "audio/mpeg" or "audio/mp3" => ".mp3",
            "audio/mp4" or "audio/x-m4a" or "audio/m4a" => ".m4a",
            "audio/aac" => ".aac",
            "audio/ogg" or "audio/opus" => ".ogg",
            "audio/wav" or "audio/x-wav" or "audio/wave" => ".wav",
            "audio/flac" or "audio/x-flac" => ".flac",
            "audio/x-ms-wma" => ".wma",
            _ => null
        };
    }

    public static string FormatDuration(TimeSpan? duration)
    {
        if (duration is null || duration.Value <= TimeSpan.Zero) return "—";
        var value = duration.Value;
        return value.TotalHours >= 1
            ? value.ToString(@"h\:mm\:ss")
            : value.ToString(@"mm\:ss");
    }

    public static string FormatDuration(long milliseconds) =>
        FormatDuration(milliseconds > 0 ? TimeSpan.FromMilliseconds(milliseconds) : null);

    private static string SafeExtension(string path)
    {
        try { return Path.GetExtension(path).ToLowerInvariant(); }
        catch { return ""; }
    }
}
