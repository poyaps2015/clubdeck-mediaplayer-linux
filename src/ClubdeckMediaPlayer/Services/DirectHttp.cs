using System.Net.Http;

namespace ClubdeckMediaPlayer.Services;

/// <summary>
/// Creates HttpClients that always connect directly. The player must not inherit a stale or
/// disabled system proxy: Telegram polling, file downloads and network diagnostics use the
/// normal direct internet connection.
/// </summary>
internal static class DirectHttp
{
    public static HttpClient Create(TimeSpan timeout)
    {
        var handler = new HttpClientHandler { UseProxy = false };
        return new HttpClient(handler) { Timeout = timeout };
    }
}
