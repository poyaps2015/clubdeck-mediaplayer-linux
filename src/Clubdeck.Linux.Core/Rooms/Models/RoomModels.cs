using Clubdeck.Linux.Core.Cdp.Models;

namespace Clubdeck.Linux.Core.Rooms.Models;

/// <summary>
/// High-level presence of the local user with respect to a Clubhouse room.
/// </summary>
public enum RoomPresenceState
{
    Unknown = 0,
    NotAuthenticated = 1,
    NotInRoom = 2,
    RoomPreviewOpen = 3,
    InRoomAudience = 4,
    InRoomOnStage = 5,
    RoomEndedOrDisconnected = 6,
    Ambiguous = 7
}

/// <summary>
/// Role of a participant observed inside an active room.
/// </summary>
public enum RoomParticipantRole
{
    Speaker = 0,
    Moderator = 1,
    Listener = 2
}

/// <summary>
/// Stage entry policy inferred conservatively from visible room controls.
/// </summary>
public enum RoomStageAccessMode
{
    OpenStage = 0,
    DirectMic = 1,
    RequestToJoin = 2,
    InviteOnlyOrRestricted = 3,
    AlreadyOnStage = 4,
    AmbiguousOrUnknown = 5
}

/// <summary>
/// Strength of evidence that a visible microphone button directly enters Stage.
/// </summary>
public enum RoomMicrophoneEvidence
{
    None = 0,
    Generic = 1,
    StageEntry = 2
}

/// <summary>
/// Classification of room-level connection or audio health.
/// </summary>
public enum RoomConnectionHealth
{
    Healthy = 0,
    Reconnecting = 1,
    ConnectionLost = 2,
    RoomEnded = 3,
    JoinFailed = 4,
    CdpDisconnected = 5
}

/// <summary>
/// Read-only participant summary from an active room's Speakers or Audience section.
/// </summary>
public sealed record RoomParticipantInfo(
    string DisplayName,
    RoomParticipantRole Role,
    bool IsModerator,
    bool IsMuted,
    bool IsSpeaking);

/// <summary>
/// Observable stage/microphone control signals read directly from the active room DOM.
/// </summary>
public sealed record RoomStageSignals(
    bool InRoom,
    bool OnStage,
    bool RequestPending,
    bool RaiseHandAvailable,
    bool OpenStageAvailable,
    bool InviteOnlyLabelVisible,
    int UnmuteControlCount,
    int MuteControlCount,
    RoomMicrophoneEvidence MicrophoneEvidence);

/// <summary>
/// Conservative stage-access classification result with human-readable explanation.
/// </summary>
public sealed record RoomStageDecision(
    RoomStageAccessMode Mode,
    string Reason);

/// <summary>
/// Read-only summary of a `.channel_search_result` preview card if one is currently visible.
/// </summary>
public sealed record RoomSearchPreviewInfo(
    string Title,
    string Club,
    int SpeakerCount,
    int ListenerCount,
    bool CanJoin);

/// <summary>
/// Diagnostic snapshot for room/audio connection failures or notices.
/// </summary>
public sealed record RoomConnectionDiagnostic(
    RoomConnectionHealth Health,
    bool RemoteAudioMutedNoticeVisible,
    string? BannerMessage);

/// <summary>
/// Complete read-only snapshot of the user's current room state in Clubdeck.
/// </summary>
public sealed record ActiveRoomState(
    ClubdeckAuthState AuthState,
    RoomPresenceState Presence,
    bool IsInRoom,
    string? RoomTitle,
    string? RoomTopic,
    string? ClubName,
    bool IsOnStage,
    bool IsMicrophoneMuted,
    bool IsMicrophoneOpen,
    bool IsHandRaisePending,
    RoomStageSignals StageSignals,
    RoomStageDecision StageDecision,
    int SpeakerCount,
    int ListenerCount,
    IReadOnlyList<RoomParticipantInfo> Speakers,
    IReadOnlyList<RoomParticipantInfo> Listeners,
    RoomSearchPreviewInfo? SearchPreview,
    RoomConnectionDiagnostic Connection,
    DateTimeOffset CapturedAtUtc);

/// <summary>
/// Extended read-only room discovery snapshot combining Hallway cards, any open search preview card,
/// and whether the user is currently joined to one of the discovered rooms.
/// </summary>
public sealed record RoomDiscoverySnapshot(
    ClubdeckAuthState AuthState,
    int HallwayRoomCount,
    IReadOnlyList<HallwayRoomInfo> HallwayRooms,
    HallwayRoomInfo? JoinedHallwayRoom,
    RoomSearchPreviewInfo? ActiveSearchPreview,
    DateTimeOffset CapturedAtUtc);

/// <summary>
/// Options for future controlled room-join operations.
/// </summary>
public sealed record RoomJoinOptions(
    string? ExpectedClub = null,
    string? ExpectedSpeakerDisplayName = null,
    bool RequestStageAfterJoin = false,
    TimeSpan? Timeout = null);

/// <summary>
/// Explicit result contract for room-changing commands.
/// </summary>
public sealed record RoomCommandResult(
    bool Succeeded,
    bool IsSupported,
    string Code,
    string Message);
