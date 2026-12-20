using System.Collections.Concurrent;
using System.IO;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using ClubdeckMediaPlayer.Models;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;

namespace ClubdeckMediaPlayer.Services;

/// <summary>A command received from an authenticated WebSocket client.</summary>
public sealed record PlayerWebSocketCommand(
    string RequestId,
    string Action,
    JsonElement Payload,
    string ClientId,
    string Role);

/// <summary>
/// Player-hosted loopback WebSocket server. It starts before the Telegram bot, exposes a visible
/// URL, verifies itself with a real client connection, broadcasts Ping/room/monitor events, and
/// tracks acknowledgements. Commands require the local access token; viewers are read-only.
/// </summary>
public sealed class PlayerWebSocketHost : IAsyncDisposable
{
    private const int ProtocolVersion = 1;
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase
    };

    private readonly ConcurrentDictionary<string, WsClient> _clients = new();
    private readonly ConcurrentDictionary<string, PendingAck> _pendingAcks = new();
    private readonly ConcurrentDictionary<string, string> _selfTests = new();
    private readonly SemaphoreSlim _verifyLock = new(1, 1);

    private WebApplication? _app;
    private CancellationTokenSource? _cts;
    private Task? _stateLoop;
    private Task? _ackLoop;
    private string _status = "Stopped";
    private string _lastEvent = "";
    private string _lastAck = "";
    private string _token = "";
    private int _port;
    private bool _ready;
    private bool _verified;
    private DateTimeOffset? _readyAt;

    public string Url => _port > 0 ? $"ws://127.0.0.1:{_port}/ws" : "";
    public string AccessToken => _token;
    public string Status => Volatile.Read(ref _status);
    public bool IsReady => Volatile.Read(ref _ready);
    public bool IsVerified => Volatile.Read(ref _verified);
    public int ConnectedClients => _clients.Values.Count(c => !c.IsSelfTest);
    public string LastEventSummary => Volatile.Read(ref _lastEvent);
    public string LastAckSummary => Volatile.Read(ref _lastAck);
    public DateTimeOffset? ReadyAt => _readyAt;

    /// <summary>Builds the current player snapshot for state broadcasts and state.get.</summary>
    public Func<object>? StateProvider { get; set; }

    /// <summary>Handles authenticated commands such as ping.start, ping.stop and room.cancel.</summary>
    public Func<PlayerWebSocketCommand, Task<object>>? CommandHandler { get; set; }

    public event Action? Changed;

    public async Task StartAsync(CancellationToken cancellationToken = default)
    {
        await StopAsync();

        var settings = PlayerWebSocketSettings.Load();
        _token = settings.AccessToken;
        _cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var token = _cts.Token;
        SetStatus("Starting WebSocket server…");

        Exception? lastError = null;
        for (var offset = 0; offset < 10; offset++)
        {
            var port = settings.Port + offset;
            if (port > 65535) break;
            var app = BuildApp(port);
            try
            {
                await app.StartAsync(token);
                _app = app;
                _port = port;
                lastError = null;
                break;
            }
            catch (Exception ex)
            {
                lastError = ex;
                try { await app.DisposeAsync(); } catch { }
            }
        }

        if (_app is null || _port == 0)
        {
            SetStatus("WebSocket server could not start: " + (lastError?.Message ?? "no free loopback port"));
            throw new InvalidOperationException(Status, lastError);
        }

        SetStatus($"Listening on {Url}; verifying…");
        _stateLoop = Task.Run(() => StateLoopAsync(token));
        _ackLoop = Task.Run(() => AckLoopAsync(token));

        try
        {
            await VerifyAsync(token);
        }
        catch (Exception ex)
        {
            SetStatus($"Listening on {Url}, but verification failed: {ex.Message}");
        }
    }

    public async Task StopAsync()
    {
        var cts = _cts;
        _cts = null;
        try { cts?.Cancel(); } catch { }

        foreach (var client in _clients.Values)
        {
            try { client.Socket.Abort(); } catch { }
        }
        _clients.Clear();

        var app = _app;
        _app = null;
        if (app is not null)
        {
            try
            {
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(3));
                await app.StopAsync(timeout.Token);
            }
            catch { }
            try { await app.DisposeAsync(); } catch { }
        }

        var loops = new[] { _stateLoop, _ackLoop }.Where(t => t is not null).Cast<Task>().ToArray();
        _stateLoop = null;
        _ackLoop = null;
        if (loops.Length > 0)
        {
            try { await Task.WhenAll(loops); } catch { }
        }

        cts?.Dispose();
        _port = 0;
        _ready = false;
        _verified = false;
        _readyAt = null;
        _pendingAcks.Clear();
        _selfTests.Clear();
        SetStatus("Stopped");
    }

    /// <summary>Connects a real local client, authenticates, receives an event, acknowledges it,
    /// and waits for the server's confirmation. This is the readiness gate used by the UI.</summary>
    public async Task VerifyAsync(CancellationToken cancellationToken = default)
    {
        if (_app is null || _port == 0)
            throw new InvalidOperationException("The WebSocket server is not running.");

        await _verifyLock.WaitAsync(cancellationToken);
        try
        {
            SetStatus($"Verifying {Url}…");
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(TimeSpan.FromSeconds(12));
            var ct = timeout.Token;

            using var socket = new ClientWebSocket();
            socket.Options.KeepAliveInterval = TimeSpan.FromSeconds(10);
            await socket.ConnectAsync(new Uri($"{Url}?selfTest=1"), ct);

            var welcome = await ReceiveMessageAsync(socket, ct)
                          ?? throw new InvalidOperationException("The server closed before sending a welcome message.");
            if (GetString(welcome, "type") != "welcome")
                throw new InvalidOperationException("The first server message was not a welcome message.");
            var nonce = GetString(welcome, "selfTestNonce");
            if (string.IsNullOrEmpty(nonce))
                throw new InvalidOperationException("The server did not provide a self-test nonce.");

            await SendMessageAsync(socket, new { type = "auth", token = _token, client = "self-test" }, ct);
            var auth = await ReceiveUntilAsync(socket, "auth.ok", ct)
                       ?? throw new InvalidOperationException("The server did not confirm authentication.");
            if (!GetBool(auth, "ok"))
                throw new InvalidOperationException("The server rejected the access token.");

            await SendMessageAsync(socket, new { type = "self-test", nonce }, ct);
            var testEvent = await ReceiveUntilAsync(socket, "self-test.event", ct)
                            ?? throw new InvalidOperationException("The server did not send a self-test event.");
            var eventId = GetString(testEvent, "eventId");
            if (string.IsNullOrEmpty(eventId))
                throw new InvalidOperationException("The self-test event had no event id.");

            await SendMessageAsync(socket, new { type = "ack", eventId, status = "received" }, ct);
            var confirmed = await ReceiveUntilAsync(socket, "self-test.ok", ct)
                            ?? throw new InvalidOperationException("The server did not confirm the acknowledgement.");
            if (!GetBool(confirmed, "ackConfirmed"))
                throw new InvalidOperationException("The server did not confirm the self-test acknowledgement.");

            try { await socket.CloseAsync(WebSocketCloseStatus.NormalClosure, "verified", ct); } catch { }

            _verified = true;
            _ready = true;
            _readyAt = DateTimeOffset.UtcNow;
            SetLastAck("Self-test acknowledgement received.");
            SetStatus($"READY — WebSocket verified at {_readyAt.Value:HH:mm:ss}. {Url}");
        }
        catch (Exception ex)
        {
            _verified = false;
            _ready = false;
            SetStatus($"WebSocket verification failed: {ex.Message}");
            throw;
        }
        finally
        {
            _verifyLock.Release();
        }
    }

    /// <summary>Sends a synthetic event that requires an acknowledgement. It never touches Clubdeck
    /// and is only used to prove event delivery and acknowledgement handling.</summary>
    public void PublishSyntheticTestEvent()
    {
        BroadcastEventAsync("test.event", new
        {
            synthetic = true,
            message = "WebSocket event delivery and acknowledgement test",
            at = DateTimeOffset.UtcNow
        }, true, "Synthetic WebSocket test event sent");
    }

    public void PublishPingObserved(PingObservation observation)
    {
        var payload = new
        {
            synthetic = false,
            domId = observation.DomId,
            displayName = observation.DisplayName,
            club = observation.Club,
            text = observation.Text,
            timeAgo = observation.TimeAgo,
            active = observation.Active,
            stale = observation.Stale,
            eligible = observation.Eligible,
            reason = observation.Reason,
            detectedAt = observation.DetectedAt
        };

        if (observation.Eligible)
            BroadcastEventAsync("ping.detected", payload, true, $"Ping detected from {observation.DisplayName}");
        else
            BroadcastEventAsync("ping.ignored", payload, false, $"Ping ignored ({observation.Reason}) from {observation.DisplayName}");
    }

    public void PublishPingOutcome(PingOutcome outcome)
    {
        var summary = outcome.WorkflowStarted
            ? $"Ping workflow started for {outcome.DisplayName}"
            : $"Ping outcome for {outcome.DisplayName}: {outcome.Reason}";
        BroadcastEventAsync("ping.outcome", new
        {
            synthetic = false,
            domId = outcome.DomId,
            displayName = outcome.DisplayName,
            clicked = outcome.Clicked,
            workflowStarted = outcome.WorkflowStarted,
            reason = outcome.Reason,
            at = outcome.At
        }, false, summary);
    }

    public void PublishMonitorStatus(string status) =>
        BroadcastEventAsync("monitor.status", new { status }, false, "Monitor: " + status);

    public void PublishRoomStatus(string status) =>
        BroadcastEventAsync("room.status", new { status }, false, "Room: " + status);

    public void PublishLog(string level, string message)
    {
        if (string.IsNullOrWhiteSpace(message)) return;
        BroadcastEventAsync("log", new { level, message }, false, message);
    }

    public async ValueTask DisposeAsync()
    {
        await StopAsync();
        _verifyLock.Dispose();
    }

    private WebApplication BuildApp(int port)
    {
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions
        {
            ApplicationName = typeof(PlayerWebSocketHost).Assembly.FullName,
            ContentRootPath = AppContext.BaseDirectory
        });
        builder.Logging.ClearProviders();
        builder.WebHost.UseUrls($"http://127.0.0.1:{port}");

        var app = builder.Build();
        app.UseWebSockets(new WebSocketOptions { KeepAliveInterval = TimeSpan.FromSeconds(30) });

        app.MapGet("/healthz", () => Results.Ok(new
        {
            status = IsReady ? "ready" : "starting",
            verified = IsVerified,
            clients = ConnectedClients,
            protocol = ProtocolVersion
        }));

        app.Map("/ws", async context =>
        {
            if (!context.WebSockets.IsWebSocketRequest)
            {
                context.Response.StatusCode = StatusCodes.Status400BadRequest;
                await context.Response.WriteAsync("WebSocket upgrade required.");
                return;
            }
            if (!IsAllowedOrigin(context))
            {
                context.Response.StatusCode = StatusCodes.Status403Forbidden;
                await context.Response.WriteAsync("Origin not allowed.");
                return;
            }

            using var socket = await context.WebSockets.AcceptWebSocketAsync();
            await HandleClientAsync(context, socket);
        });

        return app;
    }

    private async Task HandleClientAsync(HttpContext context, WebSocket socket)
    {
        var clientId = Guid.NewGuid().ToString("N");
        var isSelfTest = context.Request.Query.ContainsKey("selfTest");
        var client = new WsClient(clientId, socket, isSelfTest);
        _clients[clientId] = client;
        NotifyChanged();

        var ct = _cts?.Token ?? CancellationToken.None;
        try
        {
            var nonce = isSelfTest ? Guid.NewGuid().ToString("N") : null;
            await SendAsync(client, new
            {
                type = "welcome",
                protocol = ProtocolVersion,
                clientId,
                role = "viewer",
                serverTime = DateTimeOffset.UtcNow,
                requiresAuthForCommands = true,
                selfTestNonce = nonce,
                url = Url
            }, ct);

            var queryToken = context.Request.Query["token"].ToString();
            if (!string.IsNullOrEmpty(queryToken) && TokenEquals(queryToken))
            {
                client.Role = "admin";
                await SendAsync(client, new { type = "auth.ok", ok = true, role = "admin", clientId }, ct);
            }

            await ReceiveLoopAsync(client, ct);
        }
        catch (OperationCanceledException) { }
        catch (WebSocketException) { }
        catch (Exception ex)
        {
            try { await SendAsync(client, new { type = "error", error = ex.Message }, ct); } catch { }
        }
        finally
        {
            _clients.TryRemove(clientId, out _);
            try
            {
                if (socket.State is WebSocketState.Open or WebSocketState.CloseReceived)
                    await socket.CloseAsync(WebSocketCloseStatus.NormalClosure, "closing", CancellationToken.None);
            }
            catch { }
            NotifyChanged();
        }
    }

    private async Task ReceiveLoopAsync(WsClient client, CancellationToken ct)
    {
        var buffer = new byte[16384];
        while (!ct.IsCancellationRequested && client.Socket.State == WebSocketState.Open)
        {
            using var ms = new MemoryStream();
            WebSocketReceiveResult result;
            do
            {
                result = await client.Socket.ReceiveAsync(new ArraySegment<byte>(buffer), ct);
                if (result.MessageType == WebSocketMessageType.Close)
                {
                    try { await client.Socket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "bye", ct); } catch { }
                    return;
                }
                if (result.MessageType == WebSocketMessageType.Binary)
                    return;
                ms.Write(buffer, 0, result.Count);
            } while (!result.EndOfMessage);

            if (result.MessageType != WebSocketMessageType.Text)
                continue;

            await HandleMessageAsync(client, Encoding.UTF8.GetString(ms.ToArray()), ct);
        }
    }

    private async Task HandleMessageAsync(WsClient client, string text, CancellationToken ct)
    {
        JsonDocument doc;
        try { doc = JsonDocument.Parse(text); }
        catch
        {
            await SendAsync(client, new { type = "error", error = "Invalid JSON." }, ct);
            return;
        }

        using (doc)
        {
            var root = doc.RootElement;
            var type = GetString(root, "type").ToLowerInvariant();
            switch (type)
            {
                case "auth":
                {
                    if (TokenEquals(GetString(root, "token")))
                    {
                        client.Role = "admin";
                        await SendAsync(client, new { type = "auth.ok", ok = true, role = "admin", clientId = client.Id }, ct);
                    }
                    else
                    {
                        client.Role = "viewer";
                        await SendAsync(client, new { type = "auth.error", ok = false, error = "Invalid access token.", role = "viewer" }, ct);
                    }
                    NotifyChanged();
                    break;
                }
                case "subscribe":
                {
                    if (root.TryGetProperty("topics", out var topics) && topics.ValueKind == JsonValueKind.Array)
                    {
                        client.Topics.Clear();
                        foreach (var topic in topics.EnumerateArray())
                        {
                            if (topic.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(topic.GetString()))
                                client.Topics.Add(topic.GetString()!.ToLowerInvariant());
                        }
                    }
                    await SendAsync(client, new { type = "subscribed", topics = client.Topics.ToArray() }, ct);
                    if (client.Topics.Contains("state"))
                        await SendStateAsync(client, ct);
                    break;
                }
                case "ack":
                {
                    await HandleAckAsync(client, GetString(root, "eventId"), GetString(root, "status"), ct);
                    break;
                }
                case "self-test":
                {
                    var nonce = GetString(root, "nonce");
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
                case "command":
                {
                    await HandleCommandAsync(client, root, ct);
                    break;
                }
                case "ping":
                    await SendAsync(client, new { type = "pong", at = DateTimeOffset.UtcNow }, ct);
                    break;
                default:
                    await SendAsync(client, new { type = "error", error = "Unknown message type: " + type }, ct);
                    break;
            }
        }
    }

    private async Task HandleCommandAsync(WsClient client, JsonElement root, CancellationToken ct)
    {
        var action = GetString(root, "action");
        var requestId = GetString(root, "requestId");
        if (string.IsNullOrWhiteSpace(action))
        {
            await SendAsync(client, new { type = "command.result", requestId, ok = false, error = "An action is required." }, ct);
            return;
        }

        if (client.Role != "admin" && !IsReadOnlyCommand(action))
        {
            await SendAsync(client, new
            {
                type = "command.result",
                requestId,
                ok = false,
                error = "Forbidden: the local access token is required for this command."
            }, ct);
            return;
        }

        if (CommandHandler is null)
        {
            await SendAsync(client, new { type = "command.result", requestId, ok = false, error = "No command handler is attached." }, ct);
            return;
        }

        try
        {
            var payload = root.TryGetProperty("payload", out var p) ? p.Clone() : default;
            var result = await CommandHandler(new PlayerWebSocketCommand(requestId, action, payload, client.Id, client.Role));
            await SendAsync(client, new { type = "command.result", requestId, ok = true, result }, ct);
        }
        catch (Exception ex)
        {
            await SendAsync(client, new { type = "command.result", requestId, ok = false, error = ex.Message }, ct);
        }
    }

    private async Task HandleAckAsync(WsClient client, string eventId, string status, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(eventId))
        {
            await SendAsync(client, new { type = "ack.ok", ok = false, error = "eventId is required." }, ct);
            return;
        }

        if (_selfTests.TryRemove(eventId, out var nonce))
        {
            await SendAsync(client, new
            {
                type = "self-test.ok",
                ok = true,
                ackConfirmed = true,
                eventId,
                nonce
            }, ct);
            SetLastAck($"Self-test acknowledgement from {ShortClient(client.Id)}.");
            return;
        }

        if (_pendingAcks.TryRemove(eventId, out var pending))
        {
            pending.AckedAt = DateTimeOffset.UtcNow;
            pending.AckedBy = client.Id;
            var ackStatus = string.IsNullOrWhiteSpace(status) ? "received" : status;
            await SendAsync(client, new { type = "ack.ok", ok = true, eventId, status = ackStatus }, ct);
            SetLastAck($"Ack from {ShortClient(client.Id)} for {pending.Summary}.");
            _ = BroadcastRawAsync(new { type = "ack", eventId, clientId = client.Id, status = ackStatus, at = DateTimeOffset.UtcNow });
            return;
        }

        await SendAsync(client, new { type = "ack.ok", ok = true, eventId, known = false }, ct);
    }

    private async Task SendStateAsync(WsClient client, CancellationToken ct)
    {
        object? state = null;
        try { state = StateProvider?.Invoke(); }
        catch (Exception ex) { state = new { error = "State provider failed: " + ex.Message }; }
        await SendAsync(client, new { type = "state", at = DateTimeOffset.UtcNow, state }, ct);
    }

    private async Task StateLoopAsync(CancellationToken ct)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(2));
        try
        {
            while (await timer.WaitForNextTickAsync(ct))
            {
                var clients = _clients.Values.Where(c => !c.IsSelfTest).ToArray();
                if (clients.Length == 0) continue;

                object? state = null;
                try { state = StateProvider?.Invoke(); } catch { }
                if (state is null) continue;

                var bytes = JsonSerializer.SerializeToUtf8Bytes(new
                {
                    type = "state",
                    at = DateTimeOffset.UtcNow,
                    state
                }, JsonOptions);

                foreach (var client in clients)
                {
                    try { await client.SendAsync(bytes, ct); }
                    catch { _clients.TryRemove(client.Id, out _); }
                }
            }
        }
        catch (OperationCanceledException) { }
    }

    private async Task AckLoopAsync(CancellationToken ct)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(1));
        try
        {
            while (await timer.WaitForNextTickAsync(ct))
            {
                var now = DateTimeOffset.UtcNow;
                foreach (var pending in _pendingAcks.Values.ToArray())
                {
                    var age = now - pending.SentAt;
                    if (age > TimeSpan.FromSeconds(15))
                    {
                        if (_pendingAcks.TryRemove(pending.EventId, out _))
                        {
                            SetLastAck($"No acknowledgement for {pending.Summary} within 15 seconds.");
                            _ = BroadcastRawAsync(new
                            {
                                type = "ack.timeout",
                                eventId = pending.EventId,
                                summary = pending.Summary,
                                at = now
                            });
                        }
                    }
                    else if (!pending.Redelivered && age > TimeSpan.FromSeconds(5))
                    {
                        pending.Redelivered = true;
                        _ = BroadcastRawAsync(new
                        {
                            type = pending.Type,
                            eventId = pending.EventId,
                            at = now,
                            requiresAck = true,
                            redelivery = true,
                            payload = pending.Payload
                        });
                        SetLastEvent($"{pending.Summary} — redelivered, waiting for ack");
                    }
                }
            }
        }
        catch (OperationCanceledException) { }
    }

    private string? BroadcastEventAsync(string type, object payload, bool requiresAck, string summary)
    {
        var recipients = _clients.Values.Count(c => !c.IsSelfTest);
        if (recipients == 0)
        {
            SetLastEvent(summary + " (no WebSocket clients connected)");
            return null;
        }

        var eventId = Guid.NewGuid().ToString("N");
        var at = DateTimeOffset.UtcNow;
        if (requiresAck)
        {
            _pendingAcks[eventId] = new PendingAck
            {
                EventId = eventId,
                Type = type,
                Summary = summary,
                Payload = payload,
                SentAt = at
            };
        }

        _ = BroadcastRawAsync(new { type, eventId, at, requiresAck, payload });
        SetLastEvent(summary + (requiresAck ? " — waiting for ack" : ""));
        return eventId;
    }

    private async Task BroadcastRawAsync(object message)
    {
        var bytes = JsonSerializer.SerializeToUtf8Bytes(message, JsonOptions);
        var clients = _clients.Values.Where(c => !c.IsSelfTest).ToArray();
        foreach (var client in clients)
        {
            try { await client.SendAsync(bytes, CancellationToken.None); }
            catch { _clients.TryRemove(client.Id, out _); }
        }
    }

    private static Task SendAsync(WsClient client, object message, CancellationToken ct)
    {
        var bytes = JsonSerializer.SerializeToUtf8Bytes(message, JsonOptions);
        return client.SendAsync(bytes, ct);
    }

    private static bool IsAllowedOrigin(HttpContext context)
    {
        var origin = context.Request.Headers.Origin.ToString();
        if (string.IsNullOrWhiteSpace(origin)) return true;
        if (!Uri.TryCreate(origin, UriKind.Absolute, out var uri)) return false;
        return uri.Host.Equals("127.0.0.1", StringComparison.OrdinalIgnoreCase)
               || uri.Host.Equals("localhost", StringComparison.OrdinalIgnoreCase)
               || uri.Host.Equals("::1", StringComparison.OrdinalIgnoreCase);
    }

    private bool TokenEquals(string candidate)
    {
        if (string.IsNullOrEmpty(candidate) || string.IsNullOrEmpty(_token)) return false;
        var a = Encoding.UTF8.GetBytes(candidate);
        var b = Encoding.UTF8.GetBytes(_token);
        return a.Length == b.Length && CryptographicOperations.FixedTimeEquals(a, b);
    }

    private static bool IsReadOnlyCommand(string action) =>
        action.Equals("state.get", StringComparison.OrdinalIgnoreCase)
        || action.Equals("ping.status", StringComparison.OrdinalIgnoreCase)
        || action.Equals("room.status", StringComparison.OrdinalIgnoreCase);

    private static string ShortClient(string clientId) =>
        clientId.Length <= 8 ? clientId : clientId[..8];

    private void SetStatus(string status)
    {
        Volatile.Write(ref _status, status);
        NotifyChanged();
    }

    private void SetLastEvent(string summary)
    {
        Volatile.Write(ref _lastEvent, Trim(summary));
        NotifyChanged();
    }

    private void SetLastAck(string summary)
    {
        Volatile.Write(ref _lastAck, Trim(summary));
        NotifyChanged();
    }

    private static string Trim(string value) =>
        value.Length <= 220 ? value : value[..217] + "…";

    private void NotifyChanged()
    {
        try { Changed?.Invoke(); } catch { }
    }

    private static async Task SendMessageAsync(ClientWebSocket socket, object message, CancellationToken ct)
    {
        var bytes = JsonSerializer.SerializeToUtf8Bytes(message, JsonOptions);
        await socket.SendAsync(new ArraySegment<byte>(bytes), WebSocketMessageType.Text, true, ct);
    }

    private static async Task<JsonElement?> ReceiveMessageAsync(ClientWebSocket socket, CancellationToken ct)
    {
        var buffer = new byte[8192];
        using var ms = new MemoryStream();
        WebSocketReceiveResult result;
        do
        {
            result = await socket.ReceiveAsync(new ArraySegment<byte>(buffer), ct);
            if (result.MessageType == WebSocketMessageType.Close)
                return null;
            ms.Write(buffer, 0, result.Count);
        } while (!result.EndOfMessage);

        if (result.MessageType != WebSocketMessageType.Text)
            return null;

        using var doc = JsonDocument.Parse(ms.ToArray());
        return doc.RootElement.Clone();
    }

    private static async Task<JsonElement?> ReceiveUntilAsync(ClientWebSocket socket, string expectedType, CancellationToken ct)
    {
        for (var i = 0; i < 20; i++)
        {
            var message = await ReceiveMessageAsync(socket, ct);
            if (message is null) return null;
            var type = GetString(message.Value, "type");
            if (type.Equals(expectedType, StringComparison.OrdinalIgnoreCase))
                return message;
            if (type.Equals("error", StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException(GetString(message.Value, "error"));
        }
        return null;
    }

    private static string GetString(JsonElement element, string name) =>
        element.ValueKind == JsonValueKind.Object
        && element.TryGetProperty(name, out var value)
        && value.ValueKind == JsonValueKind.String
            ? value.GetString() ?? ""
            : "";

    private static bool GetBool(JsonElement element, string name)
    {
        if (element.ValueKind != JsonValueKind.Object || !element.TryGetProperty(name, out var value))
            return false;
        return value.ValueKind == JsonValueKind.True
               || (value.ValueKind == JsonValueKind.String && bool.TryParse(value.GetString(), out var parsed) && parsed);
    }

    private sealed class WsClient
    {
        private readonly SemaphoreSlim _sendLock = new(1, 1);

        public WsClient(string id, WebSocket socket, bool isSelfTest)
        {
            Id = id;
            Socket = socket;
            IsSelfTest = isSelfTest;
        }

        public string Id { get; }
        public WebSocket Socket { get; }
        public bool IsSelfTest { get; }
        public string Role { get; set; } = "viewer";
        public HashSet<string> Topics { get; } = new(StringComparer.OrdinalIgnoreCase)
        {
            "state", "ping", "room", "monitor", "log", "ack", "test"
        };

        public async Task SendAsync(byte[] bytes, CancellationToken ct)
        {
            await _sendLock.WaitAsync(ct);
            try
            {
                if (Socket.State == WebSocketState.Open)
                    await Socket.SendAsync(new ArraySegment<byte>(bytes), WebSocketMessageType.Text, true, ct);
            }
            finally
            {
                _sendLock.Release();
            }
        }
    }

    private sealed class PendingAck
    {
        public string EventId { get; init; } = "";
        public string Type { get; init; } = "";
        public string Summary { get; init; } = "";
        public object Payload { get; init; } = new();
        public DateTimeOffset SentAt { get; init; }
        public bool Redelivered { get; set; }
        public DateTimeOffset? AckedAt { get; set; }
        public string AckedBy { get; set; } = "";
    }
}
