namespace Clubdeck.Linux.Core.Cdp;

public sealed record CdpVersionDescriptor(
    string? Browser,
    string? ProtocolVersion);

public sealed record CdpRawTargetDescriptor(
    string Id,
    string Type,
    string Title,
    string Url,
    string? WebSocketDebuggerUrl);

public interface ICdpPageSession : IAsyncDisposable, IDisposable
{
    string TargetId { get; }
    bool IsConnected { get; }

    /// <summary>
    /// Evaluates a read-only JavaScript expression that returns a JSON string (or object serialized to JSON).
    /// </summary>
    Task<string> EvaluateJsonAsync(string expression, bool awaitPromise, TimeSpan timeout, CancellationToken ct);
}

public interface ICdpTransport : IDisposable
{
    Task<CdpVersionDescriptor> GetVersionAsync(Uri baseUri, TimeSpan timeout, CancellationToken ct);
    Task<IReadOnlyList<CdpRawTargetDescriptor>> ListTargetsAsync(Uri baseUri, TimeSpan timeout, CancellationToken ct);
    Task<ICdpPageSession> ConnectPageAsync(string targetId, Uri webSocketUri, TimeSpan timeout, CancellationToken ct);
}
