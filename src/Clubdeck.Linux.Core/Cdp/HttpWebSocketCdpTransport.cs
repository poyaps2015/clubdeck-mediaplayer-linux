using System.Net.WebSockets;
using System.Text;
using System.Text.Json;

namespace Clubdeck.Linux.Core.Cdp;

/// <summary>
/// Production CDP transport over loopback HTTP (/json, /json/version) and ClientWebSocket.
/// </summary>
public sealed class HttpWebSocketCdpTransport : ICdpTransport
{
    private readonly HttpClient _http;
    private readonly bool _ownsHttp;

    public HttpWebSocketCdpTransport(HttpClient? httpClient = null)
    {
        if (httpClient is null)
        {
            _http = new HttpClient(new SocketsHttpHandler { UseProxy = false })
            {
                Timeout = Timeout.InfiniteTimeSpan
            };
            _ownsHttp = true;
        }
        else
        {
            _http = httpClient;
            _ownsHttp = false;
        }
    }

    public async Task<CdpVersionDescriptor> GetVersionAsync(Uri baseUri, TimeSpan timeout, CancellationToken ct)
    {
        var json = await GetStringWithTimeoutAsync(new Uri(baseUri, "/json/version"), timeout, ct).ConfigureAwait(false);
        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
                throw new CdpAdapterException(CdpErrorCode.InvalidPayload, "CDP /json/version did not return a JSON object.");

            var browser = root.TryGetProperty("Browser", out var b) ? b.GetString() : null;
            var proto = root.TryGetProperty("Protocol-Version", out var p) ? p.GetString() : null;
            return new CdpVersionDescriptor(browser, proto);
        }
        catch (JsonException ex)
        {
            throw new CdpAdapterException(CdpErrorCode.InvalidPayload, "CDP /json/version returned invalid JSON.", ex);
        }
    }

    public async Task<IReadOnlyList<CdpRawTargetDescriptor>> ListTargetsAsync(Uri baseUri, TimeSpan timeout, CancellationToken ct)
    {
        var json = await GetStringWithTimeoutAsync(new Uri(baseUri, "/json"), timeout, ct).ConfigureAwait(false);
        try
        {
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.ValueKind != JsonValueKind.Array)
                throw new CdpAdapterException(CdpErrorCode.InvalidPayload, "CDP /json did not return a target array.");

            var list = new List<CdpRawTargetDescriptor>();
            foreach (var item in doc.RootElement.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Object) continue;
                var id = item.TryGetProperty("id", out var idNode) ? idNode.GetString() ?? "" : "";
                var type = item.TryGetProperty("type", out var typeNode) ? typeNode.GetString() ?? "" : "";
                var title = item.TryGetProperty("title", out var titleNode) ? titleNode.GetString() ?? "" : "";
                var url = item.TryGetProperty("url", out var urlNode) ? urlNode.GetString() ?? "" : "";
                var ws = item.TryGetProperty("webSocketDebuggerUrl", out var wsNode) ? wsNode.GetString() : null;
                list.Add(new CdpRawTargetDescriptor(id, type, title, url, ws));
            }
            return list;
        }
        catch (JsonException ex)
        {
            throw new CdpAdapterException(CdpErrorCode.InvalidPayload, "CDP /json returned invalid JSON.", ex);
        }
    }

    public async Task<ICdpPageSession> ConnectPageAsync(string targetId, Uri webSocketUri, TimeSpan timeout, CancellationToken ct)
    {
        var ws = new ClientWebSocket();
        // Chromium 89 DevTools closes the socket if .NET sends unsolicited 30s WebSocket protocol pings.
        ws.Options.KeepAliveInterval = TimeSpan.Zero;
        ws.Options.Proxy = null;

        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(timeout);
        try
        {
            await ws.ConnectAsync(webSocketUri, cts.Token).ConfigureAwait(false);
            return new WebSocketCdpPageSession(targetId, ws);
        }
        catch (OperationCanceledException ex) when (!ct.IsCancellationRequested)
        {
            ws.Dispose();
            throw new CdpAdapterException(
                CdpErrorCode.CommandTimeout,
                $"Timed out after {timeout.TotalMilliseconds:0} ms connecting to Clubdeck CDP target WebSocket.",
                ex);
        }
        catch (WebSocketException ex)
        {
            ws.Dispose();
            throw new CdpAdapterException(
                CdpErrorCode.EndpointUnreachable,
                $"Could not connect to Clubdeck CDP target WebSocket on {webSocketUri.Host}:{webSocketUri.Port}.",
                ex);
        }
        catch
        {
            ws.Dispose();
            throw;
        }
    }

    private async Task<string> GetStringWithTimeoutAsync(Uri uri, TimeSpan timeout, CancellationToken ct)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(timeout);
        try
        {
            using var resp = await _http.GetAsync(uri, cts.Token).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode)
            {
                throw new CdpAdapterException(
                    CdpErrorCode.ProtocolError,
                    $"CDP HTTP endpoint {uri.AbsolutePath} returned status {(int)resp.StatusCode}.");
            }
            return await resp.Content.ReadAsStringAsync(cts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException ex) when (!ct.IsCancellationRequested)
        {
            throw new CdpAdapterException(
                CdpErrorCode.CommandTimeout,
                $"Timed out after {timeout.TotalMilliseconds:0} ms querying Clubdeck CDP endpoint {uri.Host}:{uri.Port}{uri.AbsolutePath}.",
                ex);
        }
        catch (HttpRequestException ex)
        {
            throw new CdpAdapterException(
                CdpErrorCode.EndpointUnreachable,
                $"Clubdeck CDP endpoint at {uri.Host}:{uri.Port} is unreachable. Ensure Clubdeck was started with --remote-debugging-port={uri.Port}.",
                ex);
        }
    }

    public void Dispose()
    {
        if (_ownsHttp) _http.Dispose();
    }

    private sealed class WebSocketCdpPageSession : ICdpPageSession
    {
        private readonly ClientWebSocket _ws;
        private readonly SemaphoreSlim _gate = new(1, 1);
        private int _nextId;
        private bool _disposed;

        public string TargetId { get; }
        public bool IsConnected => !_disposed && _ws.State == WebSocketState.Open;

        public WebSocketCdpPageSession(string targetId, ClientWebSocket ws)
        {
            TargetId = targetId;
            _ws = ws;
        }

        public async Task<string> EvaluateJsonAsync(string expression, bool awaitPromise, TimeSpan timeout, CancellationToken ct)
        {
            await _gate.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                if (!IsConnected)
                    throw new CdpAdapterException(CdpErrorCode.TargetDisconnected, "CDP WebSocket session is not open.");

                var id = Interlocked.Increment(ref _nextId);
                var payload = JsonSerializer.SerializeToUtf8Bytes(new
                {
                    id,
                    method = "Runtime.evaluate",
                    @params = new
                    {
                        expression,
                        returnByValue = true,
                        awaitPromise
                    }
                });

                using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                cts.CancelAfter(timeout);

                try
                {
                    await _ws.SendAsync(new ArraySegment<byte>(payload), WebSocketMessageType.Text, true, cts.Token).ConfigureAwait(false);
                    var buffer = new byte[32 * 1024];

                    while (true)
                    {
                        using var ms = new MemoryStream();
                        WebSocketReceiveResult recv;
                        do
                        {
                            recv = await _ws.ReceiveAsync(new ArraySegment<byte>(buffer), cts.Token).ConfigureAwait(false);
                            if (recv.MessageType == WebSocketMessageType.Close)
                            {
                                throw new CdpAdapterException(
                                    CdpErrorCode.TargetDisconnected,
                                    "Clubdeck closed the CDP WebSocket session.");
                            }
                            ms.Write(buffer, 0, recv.Count);
                        }
                        while (!recv.EndOfMessage);

                        using var doc = JsonDocument.Parse(ms.ToArray());
                        var root = doc.RootElement;
                        if (!root.TryGetProperty("id", out var idProp) || idProp.ValueKind != JsonValueKind.Number || idProp.GetInt32() != id)
                        {
                            // Ignore asynchronous DevTools notifications/events that do not match our command id.
                            continue;
                        }

                        if (root.TryGetProperty("error", out var errObj) && errObj.ValueKind == JsonValueKind.Object)
                        {
                            var msg = errObj.TryGetProperty("message", out var m) ? m.GetString() : "unknown CDP protocol error";
                            throw new CdpAdapterException(CdpErrorCode.ProtocolError, $"CDP Runtime.evaluate error: {msg}");
                        }

                        if (!root.TryGetProperty("result", out var resultObj) || resultObj.ValueKind != JsonValueKind.Object)
                            throw new CdpAdapterException(CdpErrorCode.InvalidPayload, "CDP response missing 'result' object.");

                        if (resultObj.TryGetProperty("exceptionDetails", out var exDetails))
                        {
                            var exText = exDetails.TryGetProperty("text", out var t) ? t.GetString() : "Runtime exception in evaluated expression.";
                            throw new CdpAdapterException(CdpErrorCode.EvaluationError, $"Page evaluation threw an exception: {exText}");
                        }

                        if (!resultObj.TryGetProperty("result", out var remoteObj) || remoteObj.ValueKind != JsonValueKind.Object)
                            throw new CdpAdapterException(CdpErrorCode.InvalidPayload, "CDP response missing remote value descriptor.");

                        if (!remoteObj.TryGetProperty("value", out var val))
                            return string.Empty;

                        return val.ValueKind == JsonValueKind.String
                            ? val.GetString() ?? string.Empty
                            : val.GetRawText();
                    }
                }
                catch (OperationCanceledException ex) when (!ct.IsCancellationRequested)
                {
                    AbortSocketSafe();
                    throw new CdpAdapterException(
                        CdpErrorCode.CommandTimeout,
                        $"CDP Runtime.evaluate timed out after {timeout.TotalMilliseconds:0} ms.",
                        ex);
                }
                catch (WebSocketException ex)
                {
                    AbortSocketSafe();
                    throw new CdpAdapterException(
                        CdpErrorCode.TargetDisconnected,
                        "CDP WebSocket connection dropped during evaluation.",
                        ex);
                }
            }
            finally
            {
                _gate.Release();
            }
        }

        private void AbortSocketSafe()
        {
            try { _ws.Abort(); } catch { }
        }

        public async ValueTask DisposeAsync()
        {
            if (_disposed) return;
            _disposed = true;
            try
            {
                if (_ws.State == WebSocketState.Open)
                {
                    using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(500));
                    await _ws.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "dispose", cts.Token).ConfigureAwait(false);
                }
            }
            catch { }
            finally
            {
                _ws.Dispose();
                _gate.Dispose();
            }
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            AbortSocketSafe();
            _ws.Dispose();
            _gate.Dispose();
        }
    }
}
