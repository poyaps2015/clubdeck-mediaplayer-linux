using System.IO;
using System.Diagnostics;
using System.Text.Json;
using ClubdeckMediaPlayer.Models;

namespace ClubdeckMediaPlayer.Services;

public sealed record OnlineMediaResult(
    string Title,
    string StreamUrl,
    string SourceUrl,
    string? WebpageUrl = null,
    MediaKind Kind = MediaKind.Audio,
    TimeSpan? Duration = null);

public sealed class OnlineMediaService
{
    private static string YtDlpPath => Path.Combine(AppContext.BaseDirectory, OperatingSystem.IsLinux() ? "yt-dlp" : "yt-dlp.exe");

    public async Task<OnlineMediaResult> ResolveUrlAsync(string url, CancellationToken cancellationToken = default)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
            throw new ArgumentException("Please enter a valid http/https URL.");
        return await ResolveAsync(url, cancellationToken);
    }

    public async Task<OnlineMediaResult> SearchAsync(string query, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(query)) throw new ArgumentException("Enter a search phrase first.");
        return await ResolveAsync("ytsearch1:" + query.Trim(), cancellationToken);
    }

    private async Task<OnlineMediaResult> ResolveAsync(string input, CancellationToken cancellationToken)
    {
        var executable = File.Exists(YtDlpPath) ? YtDlpPath : "yt-dlp";
        var start = new ProcessStartInfo(executable)
        {
            UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true,
            CreateNoWindow = true
        };
        start.ArgumentList.Add("--no-warnings");
        start.ArgumentList.Add("--no-playlist");
        // Prefer a single progressive stream that already contains both video and audio. That is
        // the only kind of format LibVLC can play directly without a merge step. When no muxed
        // stream exists the best audio-only stream is used, exactly like previous versions.
        start.ArgumentList.Add("-f"); start.ArgumentList.Add("best[acodec!=none][vcodec!=none]/best/bestaudio");
        start.ArgumentList.Add("--dump-single-json");
        start.ArgumentList.Add(input);
        using var process = new Process { StartInfo = start };
        try { process.Start(); }
        catch (Exception ex) { throw new InvalidOperationException("yt-dlp was not found. Put yt-dlp.exe beside the app or add it to PATH. " + ex.Message, ex); }

        var outputTask = process.StandardOutput.ReadToEndAsync(cancellationToken);
        var errorTask = process.StandardError.ReadToEndAsync(cancellationToken);
        await process.WaitForExitAsync(cancellationToken);
        var output = await outputTask;
        var error = await errorTask;
        if (process.ExitCode != 0 || string.IsNullOrWhiteSpace(output))
            throw new InvalidOperationException(string.IsNullOrWhiteSpace(error) ? "Could not resolve this media URL." : error.Trim());

        using var doc = JsonDocument.Parse(output);
        var root = doc.RootElement;
        if (root.TryGetProperty("entries", out var entries) && entries.ValueKind == JsonValueKind.Array)
            root = entries.EnumerateArray().FirstOrDefault();
        var title = root.TryGetProperty("title", out var titleNode) ? titleNode.GetString() : null;
        var webpageUrl = root.TryGetProperty("webpage_url", out var webpageUrlNode) ? webpageUrlNode.GetString() : null;
        var stream = root.TryGetProperty("url", out var urlNode) ? urlNode.GetString() : null;
        if (string.IsNullOrWhiteSpace(stream) && root.TryGetProperty("requested_formats", out var formats) && formats.ValueKind == JsonValueKind.Array)
            stream = formats.EnumerateArray().FirstOrDefault().GetProperty("url").GetString();
        if (string.IsNullOrWhiteSpace(stream)) throw new InvalidOperationException("The extractor did not return a playable stream.");

        var kind = DetectKind(root, stream);
        var duration = ReadDuration(root);
        return new OnlineMediaResult(string.IsNullOrWhiteSpace(title) ? "Online media" : title, stream, input, webpageUrl, kind, duration);
    }

    private static MediaKind DetectKind(JsonElement root, string streamUrl)
    {
        var videoCodec = ReadString(root, "vcodec");
        if (!string.IsNullOrWhiteSpace(videoCodec) && !string.Equals(videoCodec, "none", StringComparison.OrdinalIgnoreCase))
            return MediaKind.Video;
        if (string.Equals(videoCodec, "none", StringComparison.OrdinalIgnoreCase))
            return MediaKind.Audio;

        // Older extractors omit vcodec. A video height or width is still proof of a video stream,
        // and a video container extension is a reasonable last resort.
        if (root.TryGetProperty("height", out var heightNode) && heightNode.ValueKind == JsonValueKind.Number && heightNode.GetInt32() > 0)
            return MediaKind.Video;

        if (Uri.TryCreate(streamUrl, UriKind.Absolute, out var uri))
        {
            var extension = Path.GetExtension(uri.AbsolutePath);
            if (MediaFormatCatalog.IsVideoFile(extension)) return MediaKind.Video;
        }
        return MediaKind.Audio;
    }

    private static TimeSpan? ReadDuration(JsonElement root)
    {
        if (!root.TryGetProperty("duration", out var durationNode) || durationNode.ValueKind != JsonValueKind.Number)
            return null;
        if (!durationNode.TryGetDouble(out var seconds) || seconds <= 0)
            return null;
        return TimeSpan.FromSeconds(seconds);
    }

    private static string? ReadString(JsonElement element, string name) =>
        element.TryGetProperty(name, out var node) && node.ValueKind == JsonValueKind.String ? node.GetString() : null;
}
