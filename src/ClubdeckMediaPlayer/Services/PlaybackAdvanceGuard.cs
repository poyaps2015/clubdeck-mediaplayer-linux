namespace ClubdeckMediaPlayer.Services;

/// <summary>
/// Prevents LibVLC's EndReached event and the progress timer from both advancing the playlist
/// when a track finishes. Only the first signal inside the debounce window is accepted.
/// </summary>
public sealed class PlaybackAdvanceGuard
{
    private readonly long _debounceMilliseconds;
    private long _lastAdvanceTicks = long.MinValue / 2;

    public PlaybackAdvanceGuard(long debounceMilliseconds = 1500)
    {
        _debounceMilliseconds = Math.Max(0, debounceMilliseconds);
    }

    public bool ShouldAdvance(long nowMilliseconds)
    {
        if (nowMilliseconds - _lastAdvanceTicks < _debounceMilliseconds) return false;
        _lastAdvanceTicks = nowMilliseconds;
        return true;
    }

    public bool ShouldAdvance() => ShouldAdvance(Environment.TickCount64);

    public void Reset() => _lastAdvanceTicks = long.MinValue / 2;
}
