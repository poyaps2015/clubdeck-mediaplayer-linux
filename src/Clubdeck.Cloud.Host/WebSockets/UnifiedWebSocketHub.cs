using System.Collections.Concurrent;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using ClubdeckMediaPlayer.Models;
using Microsoft.AspNetCore.Http;

namespace Clubdeck.Cloud.Host.WebSockets;

public sealed record UnifiedWsCommand(
    string RequestId,
    string Action,
    JsonElement Payload,
    string ClientId,
    string Role,
    string AppRole,
    long UserId);

/// <summary>
/// Unified WebSocket bridge mounted on /ws inside the single Kestrel server (Decision 1).
/// Preserves the v0.9.3 PlayerWebSocketHost protocol (welcome, auth, subscribe, ack, self-test,
/// ping/pong, viewer read-only commands, and token-authenticated admin commands) without running
/// a duplicate WebApplication/Kestrel server.
/// </summary>
public sealed class UnifiedWebSocketHub : IAsyncDisposable
{
    private const int ProtocolVersion = 1;
    private static readonly JsonSerializerOptions JsonOpts = new(JsonSerializerDefaults.Web)
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase
    };

    private readonly ConcurrentDictionary<string, WsSession> _clients = new();
    private readonly ConcurrentDictionary<string, string> _selfTests = new();
    private readonly string _accessToken;

    public Func<object>? StateProvider { get; set; }
    public Func<UnifiedWsCommand, Task<object>>? CommandHandler { get; set; }
    public Func<string, (string WsRole, string AppRole, long UserId)?>? TelegramInitDataAuthenticator { get; set; }
    public Func<long, TelegramRole?>? TelegramRoleProvider { get; set; }

    public int ConnectedClients => _clients.Values.Count(c => !c.IsSelfTest);
    public string AccessToken => _accessToken;

    public UnifiedWebSocketHub(string? explicitToken = null)
    {
        var envToken = Environment.GetEnvironmentVariable("CDMP_WS_ACCESS_TOKEN")?.Trim();
        if (!string.IsNullOrWhiteSpace(explicitToken))
        {
            _accessToken = explicitToken.Trim();
        }
        else if (!string.IsNullOrWhiteSpace(envToken))
        {
            _accessToken = envToken;
        }
        else
        {
            var settings = PlayerWebSocketSettings.Load();
            _accessToken = settings.AccessToken;
        }
    }

    public bool ValidateBearerToken(string? candidate) =>
        !string.IsNullOrEmpty(candidate) && TokenEquals(candidate);

    public async Task HandleHttpUpgradeAsync(HttpContext context)
    {
        if (!context.WebSockets.IsWebSocketRequest)
        {
            context.Response.StatusCode = StatusCodes.Status400BadRequest;
            await context.Response.WriteAsync("WebSocket upgrade required.");
            return;
        }

        using var socket = await context.WebSockets.AcceptWebSocketAsync();
        var clientId = Guid.NewGuid().ToString("N");
        var isSelfTest = context.Request.Query.ContainsKey("selfTest");
        var session = new WsSession(clientId, socket, isSelfTest);
        _clients[clientId] = session;

        var ct = context.RequestAborted;
        try
        {
            var nonce = isSelfTest ? Guid.NewGuid().ToString("N") : null;
            await SendAsync(session, new
            {
                type = "welcome",
                protocol = ProtocolVersion,
                clientId,
                role = "viewer",
                serverTime = DateTimeOffset.UtcNow,
                requiresAuthForCommands = true,
                selfTestNonce = nonce
            }, ct);

            // Authentication is performed only through an explicit auth frame.
            // Access tokens in query strings are intentionally not accepted because URLs
            // are commonly captured by proxy, hosting, and request logs.

            await ReceiveLoopAsync(session, ct);
        }
        catch (OperationCanceledException) { }
        catch (WebSocketException) { }
        finally
        {
            _clients.TryRemove(clientId, out _);
            try
            {
                if (socket.State is WebSocketState.Open or WebSocketState.CloseReceived)
                    await socket.CloseAsync(WebSocketCloseStatus.NormalClosure, "closing", CancellationToken.None);
            }
            catch { }
            session.Dispose();
        }
    }

    public async Task BroadcastTopicAsync(string topic, string eventType, object payload)
    {
        var envelope = new
        {
            type = eventType,
            eventId = Guid.NewGuid().ToString("N"),
            at = DateTimeOffset.UtcNow,
            requiresAck = false,
            payload
        };

        var tasks = _clients.Values
            .Where(c => c.Socket.State == WebSocketState.Open &&
                        c.HasTopic(topic) &&
                        c.RefreshTelegramAuthorization(TelegramRoleProvider))
            .Select(c => SendSafeAsync(c, envelope));

        await Task.WhenAll(tasks).ConfigureAwait(false);
    }

    private async Task ReceiveLoopAsync(WsSession client, CancellationToken ct)
    {
        var buf = new byte[16 * 1024];
        while (!ct.IsCancellationRequested && client.Socket.State == WebSocketState.Open)
        {
            using var ms = new MemoryStream();
            WebSocketReceiveResult recv;
            do
            {
                recv = await client.Socket.ReceiveAsync(new ArraySegment<byte>(buf), ct);
                if (recv.MessageType == WebSocketMessageType.Close)
                {
                    try { await client.Socket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "bye", ct); } catch { }
                    return;
                }
                if (recv.MessageType == WebSocketMessageType.Binary) return;
                ms.Write(buf, 0, recv.Count);
            }
            while (!recv.EndOfMessage);

            if (recv.MessageType != WebSocketMessageType.Text) continue;
            await ProcessFrameAsync(client, Encoding.UTF8.GetString(ms.ToArray()), ct);
        }
    }

    private async Task ProcessFrameAsync(WsSession client, string jsonText, CancellationToken ct)
    {
        JsonDocument doc;
        try { doc = JsonDocument.Parse(jsonText); }
        catch
        {
            await SendAsync(client, new { type = "error", error = "Invalid JSON." }, ct);
            return;
        }

        using (doc)
        {
            var root = doc.RootElement;
            var type = GetStr(root, "type").ToLowerInvariant();

            // Re-check Telegram authorization on every inbound frame. Role removal takes
            // effect without waiting for the client to disconnect or reconnect.
            if (client.Authenticated && client.UserId > 0 &&
                !client.RefreshTelegramAuthorization(TelegramRoleProvider))
            {
                await SendAsync(client, new { type = "auth.revoked", ok = false, error = "Telegram access has been revoked." }, ct);
                return;
            }

            // No application data, subscriptions, diagnostics, or commands are available
            // until a valid Telegram identity or bearer token has been verified.
            if (!client.Authenticated && type != "auth")
            {
                await SendAsync(client, new
                {
                    type = "auth.required",
                    ok = false,
                    error = "Authenticate with Telegram Mini App initData or a valid access token before using this connection."
                }, ct);
                return;
            }

            switch (type)
            {
                case "auth":
                {
                    var candidateToken = GetStr(root, "token");
                    var candidateInitData = GetStr(root, "initData");
                    if (!string.IsNullOrEmpty(candidateToken) && TokenEquals(candidateToken))
                    {
                        client.Role = "admin";
                        client.AppRole = "Admin";
                        client.UserId = 0; // A bearer session is server-authenticated, not tied to a Telegram user.
                        client.Authenticated = true;
                        await SendAsync(client, new { type = "auth.ok", ok = true, role = "admin", appRole = "Admin", clientId = client.Id }, ct);
                    }
                    else if (!string.IsNullOrEmpty(candidateInitData) && TelegramInitDataAuthenticator is not null)
                    {
                        var tgAuth = TelegramInitDataAuthenticator(candidateInitData);
                        if (tgAuth is not null)
                        {
                            client.Role = tgAuth.Value.WsRole;
                            client.AppRole = tgAuth.Value.AppRole;
                            client.UserId = tgAuth.Value.UserId;
                            client.Authenticated = true;
                            await SendAsync(client, new
                            {
                                type = "auth.ok",
                                ok = true,
                                role = client.Role,
                                appRole = client.AppRole,
                                userId = client.UserId,
                                clientId = client.Id
                            }, ct);
                        }
                        else
                        {
                            client.Authenticated = false;
                            client.ClearTopics();
                            client.Role = "viewer";
                            client.AppRole = "Listener";
                            client.UserId = 0;
                            await SendAsync(client, new { type = "auth.error", ok = false, error = "Invalid or unauthorized Telegram initData.", role = "viewer" }, ct);
                        }
                    }
                    else
                    {
                        client.Authenticated = false;
                        client.ClearTopics();
                        client.Role = "viewer";
                        client.AppRole = "Listener";
                        client.UserId = 0;
                        await SendAsync(client, new { type = "auth.error", ok = false, error = "Invalid access token.", role = "viewer" }, ct);
                    }
                    break;
                }

                case "subscribe":
                    var requestedTopics = new List<string>();
                    if (root.TryGetProperty("topics", out var topics) && topics.ValueKind == JsonValueKind.Array)
                    {
                        foreach (var t in topics.EnumerateArray())
                        {
                            if (t.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(t.GetString()))
                                requestedTopics.Add(t.GetString()!.Trim().ToLowerInvariant());
                        }
                    }
                    client.SetTopics(requestedTopics);
                    await SendAsync(client, new { type = "subscribed", topics = client.GetTopics() }, ct);
                    if (client.HasTopic("state") && StateProvider is not null)
                    {
                        await SendAsync(client, new { type = "state", at = DateTimeOffset.UtcNow, data = StateProvider() }, ct);
                    }
                    break;

                case "ack":
                {
                    var eventId = GetStr(root, "eventId");
                    if (string.IsNullOrWhiteSpace(eventId))
                    {
                        await SendAsync(client, new { type = "ack.ok", ok = false, error = "eventId is required." }, ct);
                        break;
                    }
                    if (_selfTests.TryRemove(eventId, out var nonce))
                    {
                        await SendAsync(client, new { type = "self-test.ok", ok = true, ackConfirmed = true, eventId, nonce }, ct);
                    }
                    else
                    {
                        await SendAsync(client, new { type = "ack.ok", ok = true, eventId }, ct);
                    }
                    break;
                }

                case "self-test":
                {
                    var nonce = GetStr(root, "nonce");
                    var eventId = Guid.NewGuid().ToString("N");
                    _selfTests[eventId] = nonce;
                    await SendAsync(client, new
                    {
                        type = "self-test.event",
                        eventId,
                        nonce,
                        requiresAck = true,
                        at = DateTimeOffset.UtcNow
                    }, ct);
                    break;
                }

                case "ping":
                    await SendAsync(client, new { type = "pong", at = DateTimeOffset.UtcNow }, ct);
                    break;

                case "command":
                    await HandleCommandAsync(client, root, ct);
                    break;

                default:
                    await SendAsync(client, new { type = "error", error = "Unknown message type: " + type }, ct);
                    break;
            }
        }
    }

    private async Task HandleCommandAsync(WsSession client, JsonElement root, CancellationToken ct)
    {
        var action = GetStr(root, "action");
        var requestId = GetStr(root, "requestId");
        if (string.IsNullOrWhiteSpace(action))
        {
            await SendAsync(client, new { type = "command.result", requestId, ok = false, error = "An action is required." }, ct);
            return;
        }

        if (client.Role is not ("admin" or "dj") && !IsReadOnlyViewerCommand(action))
        {
            await SendAsync(client, new
            {
                type = "command.result",
                requestId,
                ok = false,
                error = "Forbidden: admin access token is required for this command."
            }, ct);
            return;
        }

        if (CommandHandler is null)
        {
            await SendAsync(client, new { type = "command.result", requestId, ok = false, error = "No command handler configured." }, ct);
            return;
        }

        try
        {
            var payload = root.TryGetProperty("payload", out var p) ? p.Clone() : default;
            var res = await CommandHandler(new UnifiedWsCommand(requestId, action, payload, client.Id, client.Role, client.AppRole, client.UserId));
            await SendAsync(client, new { type = "command.result", requestId, ok = true, result = res }, ct);
        }
        catch (Exception ex)
        {
            await SendAsync(client, new { type = "command.result", requestId, ok = false, error = ex.Message }, ct);
        }
    }

    private static bool IsReadOnlyViewerCommand(string action) =>
        action.Equals("state.get", StringComparison.OrdinalIgnoreCase) ||
        action.Equals("ping.status", StringComparison.OrdinalIgnoreCase) ||
        action.Equals("room.status", StringComparison.OrdinalIgnoreCase) ||
        action.Equals("rooms.discover", StringComparison.OrdinalIgnoreCase) ||
        action.Equals("clubdeck.status", StringComparison.OrdinalIgnoreCase) ||
        action.Equals("clubhouseRefresh", StringComparison.OrdinalIgnoreCase);

    private bool TokenEquals(string candidate)
    {
        if (string.IsNullOrEmpty(candidate) || string.IsNullOrEmpty(_accessToken)) return false;
        var a = Encoding.UTF8.GetBytes(candidate);
        var b = Encoding.UTF8.GetBytes(_accessToken);
        return CryptographicOperations.FixedTimeEquals(a, b);
    }

    private static string GetStr(JsonElement obj, string prop) =>
        obj.TryGetProperty(prop, out var n) && n.ValueKind == JsonValueKind.String ? n.GetString() ?? "" : "";

    private static async Task SendAsync(WsSession client, object payload, CancellationToken ct)
    {
        var bytes = JsonSerializer.SerializeToUtf8Bytes(payload, JsonOpts);
        await client.SendGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (client.Socket.State == WebSocketState.Open)
                await client.Socket.SendAsync(new ArraySegment<byte>(bytes), WebSocketMessageType.Text, true, ct).ConfigureAwait(false);
        }
        finally
        {
            client.SendGate.Release();
        }
    }

    private static async Task SendSafeAsync(WsSession client, object payload)
    {
        try { await SendAsync(client, payload, CancellationToken.None).ConfigureAwait(false); } catch { }
    }

    public ValueTask DisposeAsync()
    {
        foreach (var c in _clients.Values)
        {
            try { c.Socket.Abort(); } catch { }
            c.Dispose();
        }
        _clients.Clear();
        return ValueTask.CompletedTask;
    }

    private sealed class WsSession : IDisposable
    {
        private readonly object _sync = new();
        private readonly HashSet<string> _topics = new(StringComparer.OrdinalIgnoreCase);
        public string Id { get; }
        public WebSocket Socket { get; }
        public bool IsSelfTest { get; }
        public bool Authenticated { get; set; }
        public string Role { get; set; } = "viewer";
        public string AppRole { get; set; } = "Listener";
        public long UserId { get; set; }
        public SemaphoreSlim SendGate { get; } = new(1, 1);

        public WsSession(string id, WebSocket socket, bool isSelfTest)
        {
            Id = id;
            Socket = socket;
            IsSelfTest = isSelfTest;
        }

        public void SetTopics(IEnumerable<string> topics)
        {
            lock (_sync)
            {
                _topics.Clear();
                foreach (var topic in topics) _topics.Add(topic);
            }
        }

        public string[] GetTopics()
        {
            lock (_sync) return _topics.ToArray();
        }

        public bool HasTopic(string topic)
        {
            lock (_sync) return _topics.Contains(topic);
        }

        public void ClearTopics()
        {
            lock (_sync) _topics.Clear();
        }

        public bool RefreshTelegramAuthorization(Func<long, TelegramRole?>? roleProvider)
        {
            lock (_sync)
            {
                if (!Authenticated) return false;
                if (UserId <= 0) return true; // Server bearer-token session.
                var role = roleProvider?.Invoke(UserId);
                if (role is null)
                {
                    Authenticated = false;
                    Role = "viewer";
                    AppRole = "Listener";
                    UserId = 0;
                    _topics.Clear();
                    return false;
                }

                Role = role.Value switch
                {
                    TelegramRole.Admin => "admin",
                    TelegramRole.Dj => "dj",
                    _ => "viewer"
                };
                AppRole = role.Value.ToString();
                return true;
            }
        }

        public void Dispose() => SendGate.Dispose();
    }
}
