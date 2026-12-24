using Clubdeck.Linux.Core.Cdp.Models;
using Clubdeck.Linux.Core.Rooms.Models;
using ClubdeckMediaPlayer.Models;

namespace Clubdeck.Cloud.Host.Player;

public sealed record CloudMiniAppHallwayRoomDto(
    int Index,
    string Club,
    string Title,
    int SpeakerCount,
    int ListenerCount,
    bool IsJoined,
    bool CanJoin);

public sealed record CloudMiniAppClubhouseDto(
    bool CdpReachable,
    string AuthState,
    string RoomPresence,
    bool InRoom,
    string? ActiveRoomTitle,
    string? ActiveClubName,
    bool OnStage,
    bool MicrophoneMuted,
    string ConnectionHealth,
    int HallwayRoomCount,
    bool WriteOperationsEnabled,
    IReadOnlyList<CloudMiniAppHallwayRoomDto> HallwayRooms);

/// <summary>
/// Superset of Windows v0.9.4 MiniAppStateDto: preserves every existing JSON property name and type
/// while adding real IsMuted, SelectedAudioSink, and live Clubdeck.Linux.Core Clubhouse telemetry.
/// </summary>
public sealed record CloudMiniAppStateDto(
    bool ServerOnline,
    string Role,
    bool IsPlaying,
    bool IsMuted,
    string CurrentTitle,
    string CurrentSubtitle,
    double Position,
    long CurrentTimeSeconds,
    long DurationSeconds,
    int Volume,
    string? SelectedAudioSink,
    int QueueIndex,
    IReadOnlyList<MiniAppTrackDto> Queue,
    IReadOnlyList<MiniAppTrackDto> Library,
    IReadOnlyList<MiniAppArchiveEntry> Archive,
    bool ClubhouseWorkflowRunning,
    string ClubhouseWorkflowStatus,
    CloudMiniAppClubhouseDto Clubhouse);
