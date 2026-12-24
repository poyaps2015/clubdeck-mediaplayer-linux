using Clubdeck.Linux.Core.Rooms.Models;

namespace Clubdeck.Linux.Core.Rooms;

/// <summary>
/// Raised when <see cref="IRoomStateTracker"/> observes a meaningful room presence, stage, microphone,
/// or connection-health change.
/// </summary>
public sealed class RoomStateChangedEventArgs : EventArgs
{
    public ActiveRoomState? Previous { get; }
    public ActiveRoomState Current { get; }
    public string ChangeSummary { get; }

    public RoomStateChangedEventArgs(ActiveRoomState? previous, ActiveRoomState current, string changeSummary)
    {
        Previous = previous;
        Current = current;
        ChangeSummary = changeSummary;
    }
}

/// <summary>
/// Strictly read-only room discovery and active-room state inspection contract.
/// Safe to run against a live authenticated Clubdeck session without modifying state.
/// </summary>
public interface IRoomReadOnlyClient
{
    Task<RoomDiscoverySnapshot> DiscoverRoomsAsync(CancellationToken ct = default);
    Task<ActiveRoomState> GetActiveRoomStateAsync(CancellationToken ct = default);
    Task<bool> IsInRoomAsync(CancellationToken ct = default);
}

/// <summary>
/// Polls or observes live room state read-only and emits transition events.
/// </summary>
public interface IRoomStateTracker : IAsyncDisposable, IDisposable
{
    ActiveRoomState? CurrentState { get; }
    bool IsTracking { get; }
    event EventHandler<RoomStateChangedEventArgs>? StateChanged;

    Task<ActiveRoomState> RefreshOnceAsync(CancellationToken ct = default);
    void StartTracking(TimeSpan pollInterval);
    Task StopTrackingAsync();
}

/// <summary>
/// Explicit contract for future state-changing room operations.
/// Kept behind an interface so join/leave/stage/mute strategies can evolve independently
/// and remain disabled in Phase-1 read-only mode.
/// </summary>
public interface IRoomController
{
    bool IsWriteEnabled { get; }

    Task<RoomCommandResult> JoinRoomByUrlAsync(Uri roomUrl, RoomJoinOptions? options = null, CancellationToken ct = default);
    Task<RoomCommandResult> LeaveCurrentRoomAsync(CancellationToken ct = default);
    Task<RoomCommandResult> RequestStageAccessAsync(CancellationToken ct = default);
    Task<RoomCommandResult> SetMicrophoneMutedAsync(bool muted, CancellationToken ct = default);
}

/// <summary>
/// Unified Room Management facade for Clubdeck Linux Core.
/// </summary>
public interface IRoomManager : IRoomReadOnlyClient, IRoomController
{
    IRoomStateTracker CreateStateTracker();
}
