namespace ClubdeckMediaPlayer.Models;

/// <summary>
/// One fresh notification row observed by the Ping monitor. Emitted for every new row so the
/// WebSocket clients can see why a Ping was accepted or ignored, not only the accepted ones.
/// </summary>
public sealed record PingObservation(
    string DomId,
    string DisplayName,
    string Club,
    string Text,
    string TimeAgo,
    bool Active,
    bool Stale,
    bool Eligible,
    string Reason,
    DateTimeOffset DetectedAt);

/// <summary>The result of acting on an eligible Ping notification.</summary>
public sealed record PingOutcome(
    string DomId,
    string DisplayName,
    bool Clicked,
    bool WorkflowStarted,
    string Reason,
    DateTimeOffset At);
