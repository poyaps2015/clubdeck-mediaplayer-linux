namespace ClubdeckMediaPlayer.Models;

public sealed record TelegramWebAppIdentity(
    long UserId,
    string FirstName,
    string? Username);

public sealed record MiniAppTrackDto(
    int Index,
    string Source,
    string Title,
    string Format,
    bool IsOnline,
    bool IsCurrent,
    bool IsVideo = false);

public sealed record MiniAppArchiveEntry(
    string Title,
    string Url,
    string Platform,
    DateTimeOffset AddedAtUtc);

public sealed record MiniAppStateDto(
    bool ServerOnline,
    string Role,
    bool IsPlaying,
    string CurrentTitle,
    string CurrentSubtitle,
    double Position,
    long CurrentTimeSeconds,
    long DurationSeconds,
    int Volume,
    int QueueIndex,
    IReadOnlyList<MiniAppTrackDto> Queue,
    IReadOnlyList<MiniAppTrackDto> Library,
    IReadOnlyList<MiniAppArchiveEntry> Archive,
    bool ClubhouseWorkflowRunning,
    string ClubhouseWorkflowStatus);

public sealed class MiniAppActionRequest
{
    public string Action { get; set; } = "";
    public int? Index { get; set; }
    public string? Source { get; set; }
    public int? FromIndex { get; set; }
    public int? ToIndex { get; set; }
    public double? Position { get; set; }
    public int? Volume { get; set; }
    public string? Url { get; set; }
    public string? RoomUrl { get; set; }
    public string? Query { get; set; }
}
