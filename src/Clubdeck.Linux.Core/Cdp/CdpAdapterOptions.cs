namespace Clubdeck.Linux.Core.Cdp;

/// <summary>
/// Configuration for connecting to a local Clubdeck Chromium DevTools Protocol (CDP) endpoint.
/// </summary>
public sealed class CdpAdapterOptions
{
    /// <summary>Loopback host where Clubdeck exposes CDP. Defaults to 127.0.0.1.</summary>
    public string Host { get; init; } = "127.0.0.1";

    /// <summary>CDP port. Defaults to 9222.</summary>
    public int Port { get; init; } = 9222;

    /// <summary>
    /// Restricts connections and target WebSocket URLs to loopback addresses only.
    /// Keep enabled because Clubdeck's renderer runs with nodeIntegration enabled.
    /// </summary>
    public bool RequireLoopback { get; init; } = true;

    /// <summary>Timeout for HTTP target discovery and WebSocket handshake.</summary>
    public TimeSpan ConnectTimeout { get; init; } = TimeSpan.FromSeconds(4);

    /// <summary>Timeout for individual read-only Runtime.evaluate commands.</summary>
    public TimeSpan CommandTimeout { get; init; } = TimeSpan.FromSeconds(8);

    /// <summary>Number of automatic reconnect attempts when an active target disconnects.</summary>
    public int MaxReconnectAttempts { get; init; } = 2;

    /// <summary>Delay between automatic reconnect attempts.</summary>
    public TimeSpan ReconnectDelay { get; init; } = TimeSpan.FromMilliseconds(200);

    public Uri BaseHttpUri => new($"http://{Host}:{Port}");

    public void Validate()
    {
        if (string.IsNullOrWhiteSpace(Host))
            throw new ArgumentException("CDP host cannot be empty.", nameof(Host));
        if (Port is <= 0 or > 65535)
            throw new ArgumentOutOfRangeException(nameof(Port), "CDP port must be between 1 and 65535.");
        if (RequireLoopback && !IsLoopbackHost(Host))
            throw new ArgumentException($"CDP host '{Host}' must be a loopback address when RequireLoopback is true.", nameof(Host));
        if (ConnectTimeout <= TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(ConnectTimeout));
        if (CommandTimeout <= TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(CommandTimeout));
        if (MaxReconnectAttempts < 0)
            throw new ArgumentOutOfRangeException(nameof(MaxReconnectAttempts));
    }

    public static bool IsLoopbackHost(string host)
    {
        if (string.Equals(host, "127.0.0.1", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(host, "localhost", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(host, "::1", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(host, "[::1]", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }
        return System.Net.IPAddress.TryParse(host, out var ip) && System.Net.IPAddress.IsLoopback(ip);
    }
}
