using System.Diagnostics;
using System.Text.Json;
using Clubdeck.Linux.Core.Cdp.Models;

namespace Clubdeck.Linux.Core.Cdp;

/// <summary>
/// Isolated, GUI-independent CDP Integration Adapter for Clubdeck Linux Core.
///
/// Responsibilities (Phase 1 - Read-Only):
/// - Discovers and validates the active Clubdeck renderer page target on 127.0.0.1:9222.
/// - Detects authenticated vs login/loading/error state from DOM structure only.
/// - Reads Hallway room count, room titles, topics, clubs, and speaker/listener counts.
/// - Measures renderer responsiveness.
/// - Handles connection timeouts, stale-socket recovery, and bounded automatic reconnection.
/// - Never reads, stores, or logs tokens, cookies, authorization headers, or query secrets.
/// </summary>
public sealed class ClubdeckCdpAdapter : IAsyncDisposable, IDisposable
{
    private readonly CdpAdapterOptions _options;
    private readonly ICdpTransport _transport;
    private readonly bool _ownsTransport;
    private readonly SemaphoreSlim _sessionLock = new(1, 1);

    private ICdpPageSession? _session;
    private CdpTargetInfo? _activeTarget;
    private bool _disposed;

    public CdpAdapterOptions Options => _options;

    public ClubdeckCdpAdapter(CdpAdapterOptions? options = null, ICdpTransport? transport = null)
    {
        _options = options ?? new CdpAdapterOptions();
        _options.Validate();

        if (transport is null)
        {
            _transport = new HttpWebSocketCdpTransport();
            _ownsTransport = true;
        }
        else
        {
            _transport = transport;
            _ownsTransport = false;
        }
    }

    /// <summary>
    /// Discovers and validates the active Clubdeck renderer page target without opening a persistent command session.
    /// </summary>
    public async Task<CdpTargetInfo> DiscoverActivePageTargetAsync(CancellationToken ct = default)
    {
        ThrowIfDisposed();
        var (info, _) = await SelectValidPageTargetAsync(ct).ConfigureAwait(false);
        return info;
    }

    /// <summary>
    /// Returns a complete read-only status snapshot of the Clubdeck application.
    /// If the CDP endpoint is unreachable, returns a snapshot with <c>IsReachable = false</c> and a clear <c>StatusDetail</c>.
    /// </summary>
    public async Task<ClubdeckAppStatus> GetApplicationStatusAsync(CancellationToken ct = default)
    {
        ThrowIfDisposed();
        var now = DateTimeOffset.UtcNow;

        CdpVersionDescriptor version;
        try
        {
            version = await _transport.GetVersionAsync(_options.BaseHttpUri, _options.ConnectTimeout, ct).ConfigureAwait(false);
        }
        catch (CdpAdapterException ex) when (ex.ErrorCode is CdpErrorCode.EndpointUnreachable or CdpErrorCode.CommandTimeout)
        {
            return new ClubdeckAppStatus(
                IsReachable: false,
                BrowserVersion: null,
                ProtocolVersion: null,
                ActiveTarget: null,
                AuthState: ClubdeckAuthState.Unknown,
                StatusDetail: ex.Message,
                Responsiveness: null,
                HallwayRoomCount: 0,
                InActiveRoom: false,
                CheckedAtUtc: now);
        }

        var sw = Stopwatch.StartNew();
        var rawJson = await EvaluateWithReconnectAsync(
            ClubdeckDomScripts.StatusAndResponsivenessProbe,
            awaitPromise: true,
            ct).ConfigureAwait(false);
        sw.Stop();

        try
        {
            using var doc = JsonDocument.Parse(rawJson);
            var root = doc.RootElement;

            var readyState = root.TryGetProperty("readyState", out var rs) ? rs.GetString() ?? "unknown" : "unknown";
            var authStr = root.TryGetProperty("authState", out var a) ? a.GetString() : null;
            var detail = root.TryGetProperty("detail", out var d) ? d.GetString() ?? "" : "";
            var roomCount = root.TryGetProperty("hallwayRoomCount", out var rc) && rc.TryGetInt32(out var n) ? n : 0;
            var inRoom = root.TryGetProperty("inActiveRoom", out var ir) && ir.ValueKind == JsonValueKind.True;
            var raf = root.TryGetProperty("rafResponded", out var rf) && rf.ValueKind == JsonValueKind.True;
            var loopMs = root.TryGetProperty("eventLoopLatencyMs", out var lm) && lm.TryGetDouble(out var dv) ? dv : 0.0;

            var responsiveness = new RendererResponsiveness(
                IsResponsive: true,
                CdpRoundTripMs: Math.Round(sw.Elapsed.TotalMilliseconds, 2),
                EventLoopLatencyMs: loopMs,
                AnimationFrameResponded: raf,
                ReadyState: readyState);

            return new ClubdeckAppStatus(
                IsReachable: true,
                BrowserVersion: version.Browser,
                ProtocolVersion: version.ProtocolVersion,
                ActiveTarget: _activeTarget,
                AuthState: ParseAuthState(authStr),
                StatusDetail: detail,
                Responsiveness: responsiveness,
                HallwayRoomCount: roomCount,
                InActiveRoom: inRoom,
                CheckedAtUtc: DateTimeOffset.UtcNow);
        }
        catch (JsonException ex)
        {
            throw new CdpAdapterException(CdpErrorCode.InvalidPayload, "Clubdeck status probe returned malformed JSON.", ex);
        }
    }

    /// <summary>
    /// Detects whether Clubdeck is currently on the authenticated screen, login screen, or loading/error state.
    /// </summary>
    public async Task<ClubdeckAuthState> GetAuthStateAsync(CancellationToken ct = default)
    {
        ThrowIfDisposed();
        var (auth, _) = await ReadAuthAndCountInternalAsync(ct).ConfigureAwait(false);
        return auth;
    }

    /// <summary>
    /// Reads the number of visible room cards in the Clubdeck Hallway.
    /// </summary>
    public async Task<int> GetHallwayRoomCountAsync(CancellationToken ct = default)
    {
        ThrowIfDisposed();
        var (_, count) = await ReadAuthAndCountInternalAsync(ct).ConfigureAwait(false);
        return count;
    }

    /// <summary>
    /// Reads visible Hallway rooms (title, topic, club, speaker count, listener count) without modifying state.
    /// </summary>
    public async Task<HallwaySnapshot> GetHallwayRoomsAsync(CancellationToken ct = default)
    {
        ThrowIfDisposed();
        var rawJson = await EvaluateWithReconnectAsync(
            ClubdeckDomScripts.HallwayRoomsSnapshot,
            awaitPromise: false,
            ct).ConfigureAwait(false);

        try
        {
            using var doc = JsonDocument.Parse(rawJson);
            var root = doc.RootElement;
            var auth = ParseAuthState(root.TryGetProperty("authState", out var a) ? a.GetString() : null);

            var rooms = new List<HallwayRoomInfo>();
            if (root.TryGetProperty("rooms", out var arr) && arr.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in arr.EnumerateArray())
                {
                    if (item.ValueKind != JsonValueKind.Object) continue;
                    var idx = item.TryGetProperty("index", out var iNode) && iNode.TryGetInt32(out var iv) ? iv : rooms.Count;
                    var title = item.TryGetProperty("title", out var tNode) ? tNode.GetString() ?? "" : "";
                    var topic = item.TryGetProperty("topic", out var tpNode) ? tpNode.GetString() ?? "" : "";
                    var club = item.TryGetProperty("club", out var cNode) ? cNode.GetString() ?? "" : "";
                    var speakers = item.TryGetProperty("speakerCount", out var sNode) && sNode.TryGetInt32(out var sv) ? sv : 0;
                    var listeners = item.TryGetProperty("listenerCount", out var lNode) && lNode.TryGetInt32(out var lv) ? lv : 0;
                    var avatars = item.TryGetProperty("visibleAvatarCount", out var avNode) && avNode.TryGetInt32(out var av) ? av : 0;
                    var joined = item.TryGetProperty("isJoined", out var jNode) && jNode.ValueKind == JsonValueKind.True;
                    var canJoin = item.TryGetProperty("canJoin", out var cjNode) && cjNode.ValueKind == JsonValueKind.True;

                    rooms.Add(new HallwayRoomInfo(
                        Index: idx,
                        Title: title,
                        Topic: topic,
                        Club: club,
                        SpeakerCount: speakers,
                        ListenerCount: listeners,
                        VisibleAvatarCount: avatars,
                        IsJoined: joined,
                        CanJoin: canJoin));
                }
            }

            return new HallwaySnapshot(
                AuthState: auth,
                RoomCount: rooms.Count,
                Rooms: rooms,
                CapturedAtUtc: DateTimeOffset.UtcNow);
        }
        catch (JsonException ex)
        {
            throw new CdpAdapterException(CdpErrorCode.InvalidPayload, "Hallway snapshot returned malformed JSON.", ex);
        }
    }

    /// <summary>
    /// Probes renderer responsiveness (CDP round-trip time and JS event-loop / animation-frame latency).
    /// </summary>
    public async Task<RendererResponsiveness> CheckResponsivenessAsync(CancellationToken ct = default)
    {
        ThrowIfDisposed();
        var sw = Stopwatch.StartNew();
        try
        {
            var rawJson = await EvaluateWithReconnectAsync(
                ClubdeckDomScripts.StatusAndResponsivenessProbe,
                awaitPromise: true,
                ct).ConfigureAwait(false);
            sw.Stop();

            using var doc = JsonDocument.Parse(rawJson);
            var root = doc.RootElement;
            var readyState = root.TryGetProperty("readyState", out var rs) ? rs.GetString() ?? "unknown" : "unknown";
            var raf = root.TryGetProperty("rafResponded", out var rf) && rf.ValueKind == JsonValueKind.True;
            var loopMs = root.TryGetProperty("eventLoopLatencyMs", out var lm) && lm.TryGetDouble(out var dv) ? dv : 0.0;

            return new RendererResponsiveness(
                IsResponsive: true,
                CdpRoundTripMs: Math.Round(sw.Elapsed.TotalMilliseconds, 2),
                EventLoopLatencyMs: loopMs,
                AnimationFrameResponded: raf,
                ReadyState: readyState);
        }
        catch (CdpAdapterException ex) when (ex.ErrorCode == CdpErrorCode.CommandTimeout)
        {
            sw.Stop();
            return new RendererResponsiveness(
                IsResponsive: false,
                CdpRoundTripMs: Math.Round(sw.Elapsed.TotalMilliseconds, 2),
                EventLoopLatencyMs: -1,
                AnimationFrameResponded: false,
                ReadyState: "timeout");
        }
        catch (JsonException ex)
        {
            throw new CdpAdapterException(CdpErrorCode.InvalidPayload, "Responsiveness probe returned malformed JSON.", ex);
        }
    }

    internal Task<string> EvaluateReadOnlyScriptAsync(string expression, bool awaitPromise, CancellationToken ct)
    {
        ThrowIfDisposed();
        return EvaluateWithReconnectAsync(expression, awaitPromise, ct);
    }

    private async Task<(ClubdeckAuthState Auth, int Count)> ReadAuthAndCountInternalAsync(CancellationToken ct)
    {
        var rawJson = await EvaluateWithReconnectAsync(
            ClubdeckDomScripts.AuthAndCountSnapshot,
            awaitPromise: false,
            ct).ConfigureAwait(false);

        try
        {
            using var doc = JsonDocument.Parse(rawJson);
            var root = doc.RootElement;
            var auth = ParseAuthState(root.TryGetProperty("authState", out var a) ? a.GetString() : null);
            var count = root.TryGetProperty("hallwayRoomCount", out var rc) && rc.TryGetInt32(out var n) ? n : 0;
            return (auth, count);
        }
        catch (JsonException ex)
        {
            throw new CdpAdapterException(CdpErrorCode.InvalidPayload, "Auth/count probe returned malformed JSON.", ex);
        }
    }

    private async Task<string> EvaluateWithReconnectAsync(string expression, bool awaitPromise, CancellationToken ct)
    {
        var maxAttempts = 1 + _options.MaxReconnectAttempts;
        CdpAdapterException? lastDisconnect = null;

        for (var attempt = 1; attempt <= maxAttempts; attempt++)
        {
            ct.ThrowIfCancellationRequested();
            var session = await EnsureSessionAsync(forceReconnect: attempt > 1, ct).ConfigureAwait(false);

            try
            {
                return await session.EvaluateJsonAsync(expression, awaitPromise, _options.CommandTimeout, ct).ConfigureAwait(false);
            }
            catch (CdpAdapterException ex) when (
                ex.ErrorCode == CdpErrorCode.TargetDisconnected ||
                (ex.ErrorCode == CdpErrorCode.EvaluationError &&
                 ex.Message.Contains("Execution context was destroyed", StringComparison.OrdinalIgnoreCase)))
            {
                lastDisconnect = ex;
                await InvalidateSessionAsync(session).ConfigureAwait(false);
                if (attempt < maxAttempts && _options.ReconnectDelay > TimeSpan.Zero)
                {
                    await Task.Delay(_options.ReconnectDelay, ct).ConfigureAwait(false);
                }
            }
        }

        throw new CdpAdapterException(
            CdpErrorCode.TargetDisconnected,
            $"Clubdeck CDP target disconnected and could not be re-established after {maxAttempts} attempt(s).",
            lastDisconnect);
    }

    private async Task<ICdpPageSession> EnsureSessionAsync(bool forceReconnect, CancellationToken ct)
    {
        await _sessionLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (!forceReconnect && _session is { IsConnected: true })
                return _session;

            if (_session is not null)
            {
                await SafeDisposeSessionAsync(_session).ConfigureAwait(false);
                _session = null;
                _activeTarget = null;
            }

            var (targetInfo, wsUri) = await SelectValidPageTargetAsync(ct).ConfigureAwait(false);
            var connected = await _transport.ConnectPageAsync(targetInfo.Id, wsUri, _options.ConnectTimeout, ct).ConfigureAwait(false);
            _session = connected;
            _activeTarget = targetInfo;
            return connected;
        }
        finally
        {
            _sessionLock.Release();
        }
    }

    private async Task InvalidateSessionAsync(ICdpPageSession failedSession)
    {
        await _sessionLock.WaitAsync().ConfigureAwait(false);
        try
        {
            if (ReferenceEquals(_session, failedSession))
            {
                await SafeDisposeSessionAsync(failedSession).ConfigureAwait(false);
                _session = null;
                _activeTarget = null;
            }
        }
        finally
        {
            _sessionLock.Release();
        }
    }

    private async Task<(CdpTargetInfo Info, Uri WsUri)> SelectValidPageTargetAsync(CancellationToken ct)
    {
        var targets = await _transport.ListTargetsAsync(_options.BaseHttpUri, _options.ConnectTimeout, ct).ConfigureAwait(false);

        var candidates = targets
            .Where(IsEligiblePageTarget)
            .OrderByDescending(ScorePageTarget)
            .ToList();

        if (candidates.Count == 0)
        {
            throw new CdpAdapterException(
                CdpErrorCode.NoValidPageTarget,
                $"No valid Clubdeck renderer page target was found on {_options.Host}:{_options.Port} (inspected {targets.Count} target(s)).");
        }

        var chosen = candidates[0];
        if (!Uri.TryCreate(chosen.WebSocketDebuggerUrl, UriKind.Absolute, out var wsUri) ||
            (wsUri.Scheme != "ws" && wsUri.Scheme != "wss"))
        {
            throw new CdpAdapterException(
                CdpErrorCode.ProtocolError,
                "Selected Clubdeck CDP target did not advertise a valid ws:// webSocketDebuggerUrl.");
        }

        if (_options.RequireLoopback && !CdpAdapterOptions.IsLoopbackHost(wsUri.Host))
        {
            throw new CdpAdapterException(
                CdpErrorCode.UnsafeTargetEndpoint,
                $"Rejected non-loopback CDP WebSocket host '{wsUri.Host}'.");
        }

        var info = new CdpTargetInfo(
            Id: chosen.Id,
            Type: chosen.Type,
            Title: chosen.Title,
            SanitizedUrl: UrlRedactor.Sanitize(chosen.Url));

        return (info, wsUri);
    }

    private static bool IsEligiblePageTarget(CdpRawTargetDescriptor t)
    {
        if (!string.Equals(t.Type, "page", StringComparison.OrdinalIgnoreCase))
            return false;
        if (string.IsNullOrWhiteSpace(t.WebSocketDebuggerUrl))
            return false;
        if (t.Url.StartsWith("devtools://", StringComparison.OrdinalIgnoreCase) ||
            t.Url.StartsWith("devtools:", StringComparison.OrdinalIgnoreCase) ||
            t.Url.StartsWith("chrome-extension://", StringComparison.OrdinalIgnoreCase) ||
            t.Url.StartsWith("about:blank", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }
        return true;
    }

    private static int ScorePageTarget(CdpRawTargetDescriptor t)
    {
        var score = 0;
        if (string.Equals(t.Title, "Clubdeck", StringComparison.OrdinalIgnoreCase))
            score += 4;
        if (t.Url.Contains("app.asar/index.html", StringComparison.OrdinalIgnoreCase) ||
            t.Url.EndsWith("/index.html", StringComparison.OrdinalIgnoreCase))
        {
            score += 4;
        }
        if (t.Url.StartsWith("file://", StringComparison.OrdinalIgnoreCase))
            score += 2;
        return score;
    }

    private static ClubdeckAuthState ParseAuthState(string? raw) =>
        raw?.Trim().ToLowerInvariant() switch
        {
            "authenticated" => ClubdeckAuthState.Authenticated,
            "login_required" => ClubdeckAuthState.LoginRequired,
            "loading" => ClubdeckAuthState.Loading,
            "error" => ClubdeckAuthState.Error,
            _ => ClubdeckAuthState.Unknown
        };

    private static async Task SafeDisposeSessionAsync(ICdpPageSession session)
    {
        try { await session.DisposeAsync().ConfigureAwait(false); } catch { }
    }

    private void ThrowIfDisposed()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
    }

    public async ValueTask DisposeAsync()
    {
        if (_disposed) return;
        _disposed = true;

        await _sessionLock.WaitAsync().ConfigureAwait(false);
        try
        {
            if (_session is not null)
            {
                await SafeDisposeSessionAsync(_session).ConfigureAwait(false);
                _session = null;
                _activeTarget = null;
            }
        }
        finally
        {
            _sessionLock.Release();
            _sessionLock.Dispose();
        }

        if (_ownsTransport) _transport.Dispose();
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;

        try { _session?.Dispose(); } catch { }
        _session = null;
        _activeTarget = null;
        _sessionLock.Dispose();
        if (_ownsTransport) _transport.Dispose();
    }
}
