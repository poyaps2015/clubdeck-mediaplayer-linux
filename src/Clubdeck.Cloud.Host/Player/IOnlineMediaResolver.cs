using ClubdeckMediaPlayer.Services;

namespace Clubdeck.Cloud.Host.Player;

public interface IOnlineMediaResolver
{
    Task<OnlineMediaResult> ResolveUrlAsync(string url, CancellationToken ct = default);
    Task<OnlineMediaResult> SearchAsync(string query, CancellationToken ct = default);
}

public sealed class YtDlpOnlineMediaResolver : IOnlineMediaResolver
{
    private readonly OnlineMediaService _inner;

    public YtDlpOnlineMediaResolver(OnlineMediaService? inner = null)
    {
        _inner = inner ?? new OnlineMediaService();
    }

    public Task<OnlineMediaResult> ResolveUrlAsync(string url, CancellationToken ct = default) =>
        _inner.ResolveUrlAsync(url, ct);

    public Task<OnlineMediaResult> SearchAsync(string query, CancellationToken ct = default) =>
        _inner.SearchAsync(query, ct);
}
