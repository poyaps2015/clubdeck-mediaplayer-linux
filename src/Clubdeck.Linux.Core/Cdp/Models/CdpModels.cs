namespace Clubdeck.Linux.Core.Cdp.Models;

/// <summary>
/// Read-only authentication/screen state inferred strictly from visible DOM structure.
/// Never inspects tokens, cookies, or localStorage.
/// </summary>
public enum ClubdeckAuthState
{
    Unknown = 0,
    Loading = 1,
    LoginRequired = 2,
    Authenticated = 3,
    Error = 4
}

/// <summary>
/// Metadata for a discovered CDP target with query and fragment parameters redacted.
/// </summary>
public sealed record CdpTargetInfo(
    string Id,
    string Type,
    string Title,
    string SanitizedUrl);

/// <summary>
/// Renderer responsiveness metrics gathered via read-only CDP evaluation.
/// </summary>
public sealed record RendererResponsiveness(
    bool IsResponsive,
    double CdpRoundTripMs,
    double EventLoopLatencyMs,
    bool AnimationFrameResponded,
    string ReadyState);

/// <summary>
/// High-level read-only status snapshot of the running Clubdeck instance.
/// </summary>
public sealed record ClubdeckAppStatus(
    bool IsReachable,
    string? BrowserVersion,
    string? ProtocolVersion,
    CdpTargetInfo? ActiveTarget,
    ClubdeckAuthState AuthState,
    string StatusDetail,
    RendererResponsiveness? Responsiveness,
    int HallwayRoomCount,
    bool InActiveRoom,
    DateTimeOffset CheckedAtUtc);

/// <summary>
/// Read-only summary of a single room card visible in the Clubdeck Hallway DOM.
/// </summary>
public sealed record HallwayRoomInfo(
    int Index,
    string Title,
    string Topic,
    string Club,
    int SpeakerCount,
    int ListenerCount,
    int VisibleAvatarCount,
    bool IsJoined,
    bool CanJoin);

/// <summary>
/// Read-only snapshot of the Clubdeck Hallway.
/// </summary>
public sealed record HallwaySnapshot(
    ClubdeckAuthState AuthState,
    int RoomCount,
    IReadOnlyList<HallwayRoomInfo> Rooms,
    DateTimeOffset CapturedAtUtc);
