using Clubdeck.Linux.Core.Rooms.Models;

namespace Clubdeck.Linux.Core.Rooms;

/// <summary>
/// Background read-only room-state tracker that polls <see cref="IRoomReadOnlyClient"/>
/// and emits <see cref="StateChanged"/> events whenever room presence, stage status,
/// microphone state, or connection health changes.
/// </summary>
public sealed class PollingRoomStateTracker : IRoomStateTracker
{
    private readonly IRoomReadOnlyClient _client;
    private readonly object _sync = new();

    private ActiveRoomState? _currentState;
    private CancellationTokenSource? _loopCts;
    private Task? _loopTask;
    private bool _disposed;

    public ActiveRoomState? CurrentState => Volatile.Read(ref _currentState);
    public bool IsTracking
    {
        get
        {
            lock (_sync)
            {
                return _loopTask is { IsCompleted: false };
            }
        }
    }

    public event EventHandler<RoomStateChangedEventArgs>? StateChanged;

    public PollingRoomStateTracker(IRoomReadOnlyClient client)
    {
        _client = client ?? throw new ArgumentNullException(nameof(client));
    }

    public async Task<ActiveRoomState> RefreshOnceAsync(CancellationToken ct = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        var next = await _client.GetActiveRoomStateAsync(ct).ConfigureAwait(false);
        PublishIfChanged(next);
        return next;
    }

    public void StartTracking(TimeSpan pollInterval)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (pollInterval <= TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(pollInterval), "Poll interval must be positive.");

        lock (_sync)
        {
            if (_loopTask is { IsCompleted: false })
                return;

            _loopCts = new CancellationTokenSource();
            var token = _loopCts.Token;
            _loopTask = Task.Run(() => PollLoopAsync(pollInterval, token), CancellationToken.None);
        }
    }

    public async Task StopTrackingAsync()
    {
        CancellationTokenSource? cts;
        Task? task;
        lock (_sync)
        {
            cts = _loopCts;
            task = _loopTask;
            _loopCts = null;
            _loopTask = null;
        }

        if (cts is not null)
        {
            try { cts.Cancel(); } catch { }
            cts.Dispose();
        }

        if (task is not null)
        {
            try { await task.ConfigureAwait(false); }
            catch (OperationCanceledException) { }
            catch { }
        }
    }

    private async Task PollLoopAsync(TimeSpan interval, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                var next = await _client.GetActiveRoomStateAsync(ct).ConfigureAwait(false);
                PublishIfChanged(next);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                break;
            }
            catch
            {
                // Individual unexpected parse/eval exceptions do not terminate background tracking.
            }

            try
            {
                await Task.Delay(interval, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }
        }
    }

    private void PublishIfChanged(ActiveRoomState next)
    {
        var prev = Interlocked.Exchange(ref _currentState, next);
        var summary = DescribeTransition(prev, next);
        if (summary is null) return;

        StateChanged?.Invoke(this, new RoomStateChangedEventArgs(prev, next, summary));
    }

    private static string? DescribeTransition(ActiveRoomState? prev, ActiveRoomState next)
    {
        if (prev is null)
            return $"Initial state: Presence={next.Presence}, Health={next.Connection.Health}";

        var changes = new List<string>();
        if (prev.Presence != next.Presence)
            changes.Add($"Presence {prev.Presence} -> {next.Presence}");
        if (!string.Equals(prev.RoomTitle, next.RoomTitle, StringComparison.Ordinal))
            changes.Add($"Room '{prev.RoomTitle ?? "-"}' -> '{next.RoomTitle ?? "-"}'");
        if (prev.IsOnStage != next.IsOnStage)
            changes.Add($"OnStage {prev.IsOnStage} -> {next.IsOnStage}");
        if (prev.IsMicrophoneOpen != next.IsMicrophoneOpen || prev.IsMicrophoneMuted != next.IsMicrophoneMuted)
            changes.Add($"MicOpen {prev.IsMicrophoneOpen} -> {next.IsMicrophoneOpen}");
        if (prev.IsHandRaisePending != next.IsHandRaisePending)
            changes.Add($"HandRaisePending {prev.IsHandRaisePending} -> {next.IsHandRaisePending}");
        if (prev.Connection.Health != next.Connection.Health)
            changes.Add($"Connection {prev.Connection.Health} -> {next.Connection.Health}");

        return changes.Count > 0 ? string.Join("; ", changes) : null;
    }

    public async ValueTask DisposeAsync()
    {
        if (_disposed) return;
        _disposed = true;
        await StopTrackingAsync().ConfigureAwait(false);
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        StopTrackingAsync().GetAwaiter().GetResult();
    }
}
