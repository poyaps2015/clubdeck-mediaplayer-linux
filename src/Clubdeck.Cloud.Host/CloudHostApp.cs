using System.Net;
using System.Security.Cryptography;
using System.Text.Json;
using Clubdeck.Cloud.Host.Configuration;
using Clubdeck.Cloud.Host.Player;
using Clubdeck.Cloud.Host.Supervisor;
using Clubdeck.Cloud.Host.WebSockets;
using Clubdeck.Linux.Core.Cdp;
using Clubdeck.Linux.Core.Rooms;
using ClubdeckMediaPlayer.Models;

namespace Clubdeck.Cloud.Host;

/// <summary>
/// Builds the unified single-Kestrel application serving:
/// - Mini App static UI (/)
/// - Mini App authenticated REST API (/api/v1/state, /api/v1/action)
/// - Read-only Core status & Hallway API (/api/v1/core/status, /api/v1/core/rooms)
/// - Centralized health endpoint (/healthz)
/// - Unified WebSocket bridge (/ws)
/// </summary>
public static class CloudHostApp
{
    public static WebApplication Build(
        CloudHostOptions options,
        IMediaPlaybackEngine? customEngine = null,
        ClubdeckCdpAdapter? customCdpAdapter = null,
        string? explicitWsToken = null,
        IOnlineMediaResolver? customOnlineResolver = null)
    {
        ArgumentNullException.ThrowIfNull(options);

        var webRoot = options.MiniAppWebRoot ?? Path.Combine(AppContext.BaseDirectory, "MiniApp");
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions
        {
            ContentRootPath = AppContext.BaseDirectory,
            WebRootPath = webRoot
        });

        builder.Logging.ClearProviders();
        builder.WebHost.ConfigureKestrel(kestrel =>
        {
            if (options.BindAddress is "0.0.0.0" or "*" or "+")
            {
                kestrel.ListenAnyIP(options.Port);
            }
            else if (IPAddress.TryParse(options.BindAddress, out var ip))
            {
                kestrel.Listen(ip, options.Port);
            }
            else
            {
                kestrel.ListenLocalhost(options.Port);
            }

            if (options.EnableLegacyWsLoopbackPort &&
                options.LegacyWsPort > 0 &&
                options.LegacyWsPort != options.Port)
            {
                kestrel.Listen(IPAddress.Loopback, options.LegacyWsPort);
            }
        });

        var cdp = customCdpAdapter ?? new ClubdeckCdpAdapter(new CdpAdapterOptions
        {
            Host = "127.0.0.1",
            Port = options.CdpPort,
            RequireLoopback = true
        });
        var roomManager = new CdpRoomManager(cdp, options.EnableRoomWrites);
        // Lazy-initialize HeadlessVlcEngine after CloudLifecycleSupervisor starts managed PulseAudio
        var player = new HeadlessPlayerController(
            options,
            roomManager,
            customEngine,
            cdpAdapter: cdp,
            deferDefaultEngineInit: customEngine is null,
            onlineResolver: customOnlineResolver);
        var wsHub = new UnifiedWebSocketHub(explicitWsToken)
        {
            TelegramInitDataAuthenticator = player.AuthenticateWebSocketInitData
        };
        var supervisor = new CloudLifecycleSupervisor(options, cdp, roomManager, player, wsHub);

        var webhookPath = options.ResolveTelegramWebhookPath();
        var webhookUrl = options.ResolveTelegramWebhookUrl();
        string? webhookSecret = null;
        if (!string.IsNullOrWhiteSpace(webhookUrl))
        {
            webhookSecret = string.IsNullOrWhiteSpace(options.TelegramWebhookSecret)
                ? GenerateWebhookSecret()
                : options.TelegramWebhookSecret!.Trim();
        }
        player.ConfigureTelegramWebhook(webhookUrl, webhookPath, webhookSecret);

        wsHub.StateProvider = player.BuildWebSocketStateSnapshot;
        wsHub.TelegramRoleProvider = player.GetUserRole;
        wsHub.CommandHandler = async cmd =>
        {
            var action = cmd.Action.ToLowerInvariant();
            async Task<object> BroadcastStateAsync(object result)
            {
                await wsHub.BroadcastTopicAsync("state", "state", player.BuildWebSocketStateSnapshot()).ConfigureAwait(false);
                return result;
            }

            switch (action)
            {
                case "state.get":
                    await player.RefreshCoreClubhouseSnapshotAsync();
                    return player.BuildWebSocketStateSnapshot();
                case "clubdeck.status":
                    return await cdp.GetApplicationStatusAsync();
                case "room.status":
                case "ping.status":
                    return await roomManager.GetActiveRoomStateAsync();
                case "rooms.discover":
                    await player.RefreshCoreClubhouseSnapshotAsync(force: true);
                    return await roomManager.DiscoverRoomsAsync();
                case "player.pause":
                    player.Engine.Pause();
                    return await BroadcastStateAsync(player.BuildWebSocketStateSnapshot()).ConfigureAwait(false);
                case "player.stop":
                    player.Engine.Stop();
                    return await BroadcastStateAsync(player.BuildWebSocketStateSnapshot()).ConfigureAwait(false);
                case "player.play":
                    player.Engine.Play();
                    return await BroadcastStateAsync(player.BuildWebSocketStateSnapshot()).ConfigureAwait(false);
                case "player.mute":
                    player.Engine.IsMuted = !player.Engine.IsMuted;
                    return await BroadcastStateAsync(player.BuildWebSocketStateSnapshot()).ConfigureAwait(false);
                case "player.volume":
                {
                    if (cmd.Payload.ValueKind == JsonValueKind.Object &&
                        cmd.Payload.TryGetProperty("volume", out var vNode) &&
                        vNode.TryGetInt32(out var vol) && vol is >= 0 and <= 100)
                    {
                        player.Engine.Volume = vol;
                    }
                    return await BroadcastStateAsync(player.BuildWebSocketStateSnapshot()).ConfigureAwait(false);
                }
                case "room.join":
                case "room.leave":
                case "ping.start":
                case "ping.stop":
                case "room.cancel":
                {
                    if (!player.RoomWritesEnabled)
                    {
                        return new
                        {
                            ok = false,
                            code = CdpRoomManager.WriteDisabledCode,
                            message = "Room-changing operations are disabled in read-only cloud mode."
                        };
                    }

                    var role = ParseWsRole(cmd);
                    var userId = ResolveWsUserId(cmd, role, options.TelegramAdminUserId);
                    var request = action switch
                    {
                        "room.join" => BuildMiniAppRequest(cmd.Payload, "clubhouseOpen"),
                        "room.leave" => BuildMiniAppRequest(cmd.Payload, "roomLeave"),
                        "room.cancel" => BuildMiniAppRequest(cmd.Payload, "clubhouseCancel"),
                        "ping.start" => BuildMiniAppRequest(cmd.Payload, "pingStart"),
                        _ => BuildMiniAppRequest(cmd.Payload, "pingStop")
                    };
                    return await player.ExecuteCloudMiniAppActionForRoleAsync(role, userId, request, CancellationToken.None)
                        .ConfigureAwait(false);
                }
                default:
                    if (IsMiniAppAction(action) && cmd.Role is "admin" or "dj")
                    {
                        var role = ParseWsRole(cmd);
                        var userId = ResolveWsUserId(cmd, role, options.TelegramAdminUserId);
                        var request = BuildMiniAppRequest(cmd.Payload, cmd.Action);
                        return await player.ExecuteCloudMiniAppActionForRoleAsync(role, userId, request, CancellationToken.None)
                            .ConfigureAwait(false);
                    }
                    throw new ArgumentException($"Unsupported WebSocket command '{cmd.Action}'.");
            }
        };

        builder.Services.AddSingleton(options);
        builder.Services.AddSingleton(cdp);
        builder.Services.AddSingleton<IRoomManager>(roomManager);
        builder.Services.AddSingleton(player);
        builder.Services.AddSingleton(wsHub);
        builder.Services.AddSingleton(supervisor);
        builder.Services.AddHostedService(sp => sp.GetRequiredService<CloudLifecycleSupervisor>());

        var app = builder.Build();

        app.UseWebSockets(new WebSocketOptions { KeepAliveInterval = TimeSpan.FromSeconds(30) });

        if (Directory.Exists(webRoot))
        {
            app.UseDefaultFiles();
            app.UseStaticFiles();
        }

        if (!string.IsNullOrWhiteSpace(webhookUrl))
        {
            app.MapPost(webhookPath, async (HttpContext ctx, HeadlessPlayerController ctrl) =>
            {
                var providedSecret = ctx.Request.Headers["X-Telegram-Bot-Api-Secret-Token"].ToString();
                if (!ctrl.ValidateTelegramWebhookSecret(providedSecret))
                    return Results.Unauthorized();

                JsonDocument doc;
                try
                {
                    doc = await JsonDocument.ParseAsync(ctx.Request.Body, cancellationToken: ctx.RequestAborted);
                }
                catch (JsonException)
                {
                    return Results.BadRequest(new { error = "Invalid JSON webhook body." });
                }
                using (doc)
                {
                    if (!HeadlessPlayerController.ValidateTelegramWebhookUpdateShape(doc.RootElement))
                        return Results.BadRequest(new { error = "Invalid Telegram update payload." });

                    var processed = await ctrl.ProcessTelegramWebhookUpdateAsync(doc.RootElement, ctx.RequestAborted)
                        .ConfigureAwait(false);
                    if (!processed)
                        return Results.StatusCode(StatusCodes.Status503ServiceUnavailable);
                }

                return Results.Ok(new { ok = true });
            });
        }

        // 1. Health endpoint (for Railway health checks & monitoring)
        app.MapGet("/healthz", async (CloudLifecycleSupervisor sup, HttpContext ctx) =>
        {
            var snap = await sup.GetHealthSnapshotAsync(ctx.RequestAborted);
            // Public platform probes need only a liveness/readiness signal. Do not expose
            // Clubhouse authentication, room counts, process state, audio devices, or bot state.
            return Results.Ok(new { status = snap.Status });
        });

        // 2. Unified WebSocket endpoint (/ws)
        app.Map("/ws", async (HttpContext ctx, UnifiedWebSocketHub hub) =>
        {
            await hub.HandleHttpUpgradeAsync(ctx);
        });

        // 3. Mini App State (genuine Telegram initData HMAC-SHA256 validation)
        app.MapGet("/api/v1/state", async (HttpContext ctx, HeadlessPlayerController ctrl) =>
        {
            var initData = ctx.Request.Headers["X-Telegram-Init-Data"].ToString();
            var user = ctrl.ValidateMiniAppInitData(initData);
            if (user is null) return Results.Unauthorized();

            try
            {
                var state = await ctrl.BuildCloudMiniAppStateAsync(user, ctx.RequestAborted);
                return Results.Ok(state);
            }
            catch (UnauthorizedAccessException ex)
            {
                return Results.Problem(title: "Access denied", detail: ex.Message, statusCode: StatusCodes.Status403Forbidden);
            }
        });

        // 4. Mini App Actions (genuine Telegram initData HMAC-SHA256 validation)
        app.MapPost("/api/v1/action", async (HttpContext ctx, HeadlessPlayerController ctrl) =>
        {
            var initData = ctx.Request.Headers["X-Telegram-Init-Data"].ToString();
            var user = ctrl.ValidateMiniAppInitData(initData);
            if (user is null) return Results.Unauthorized();

            MiniAppActionRequest? req;
            try
            {
                req = await ctx.Request.ReadFromJsonAsync<MiniAppActionRequest>(ctx.RequestAborted);
            }
            catch
            {
                return Results.BadRequest(new { error = "Invalid JSON request body." });
            }

            if (req is null || string.IsNullOrWhiteSpace(req.Action))
                return Results.BadRequest(new { error = "An action is required." });

            try
            {
                var nextState = await ctrl.ExecuteCloudMiniAppActionAsync(user, req, ctx.RequestAborted);
                return Results.Ok(nextState);
            }
            catch (UnauthorizedAccessException ex)
            {
                return Results.Problem(title: "Access denied", detail: ex.Message, statusCode: StatusCodes.Status403Forbidden);
            }
            catch (Exception ex) when (ex is ArgumentException or InvalidOperationException)
            {
                return Results.BadRequest(new { error = ex.Message });
            }
        });

        // 5. Read-only Core endpoints (authorized via Bearer WS token OR Telegram initData HMAC; zero secrets returned)
        app.MapGet("/api/v1/core/status", async (HttpContext ctx, ClubdeckCdpAdapter cdpAdapter, IRoomManager rm, HeadlessPlayerController ctrl, UnifiedWebSocketHub hub) =>
        {
            if (GetCoreApiRole(ctx, ctrl, hub) is null)
                return Results.Unauthorized();

            var appStatus = await cdpAdapter.GetApplicationStatusAsync(ctx.RequestAborted);
            var roomState = await rm.GetActiveRoomStateAsync(ctx.RequestAborted);
            return Results.Ok(new
            {
                clubdeck = appStatus,
                activeRoom = roomState,
                writeOperationsEnabled = rm.IsWriteEnabled
            });
        });

        app.MapGet("/api/v1/core/rooms", async (HttpContext ctx, IRoomManager rm, HeadlessPlayerController ctrl, UnifiedWebSocketHub hub) =>
        {
            if (GetCoreApiRole(ctx, ctrl, hub) is null)
                return Results.Unauthorized();

            var rooms = await rm.DiscoverRoomsAsync(ctx.RequestAborted);
            return Results.Ok(rooms);
        });

        app.MapPost("/api/v1/core/bot-readonly-verify", async (HttpContext ctx, HeadlessPlayerController ctrl, UnifiedWebSocketHub hub) =>
        {
            var role = GetCoreApiRole(ctx, ctrl, hub);
            if (role is null)
                return Results.Unauthorized();
            if (role != TelegramRole.Admin)
                return Results.StatusCode(StatusCodes.Status403Forbidden);

            using var doc = await System.Text.Json.JsonDocument.ParseAsync(ctx.Request.Body, cancellationToken: ctx.RequestAborted);
            var cmd = doc.RootElement.TryGetProperty("command", out var c) ? c.GetString() ?? "" : "";
            var deliver = !doc.RootElement.TryGetProperty("deliverToTelegram", out var d) || d.ValueKind != System.Text.Json.JsonValueKind.False;

            try
            {
                var res = await ctrl.ExecuteReadOnlyBotCommandForAdminAsync(cmd, deliver, ctx.RequestAborted);
                return Results.Ok(res);
            }
            catch (Exception ex) when (ex is ArgumentException or InvalidOperationException)
            {
                return Results.BadRequest(new { error = ex.Message });
            }
        });

        if (Directory.Exists(webRoot) && File.Exists(Path.Combine(webRoot, "index.html")))
        {
            app.MapFallbackToFile("index.html");
        }

        return app;
    }

    private static string GenerateWebhookSecret()
    {
        var bytes = RandomNumberGenerator.GetBytes(32);
        return Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');
    }

    private static readonly HashSet<string> MiniAppActions = new(StringComparer.OrdinalIgnoreCase)
    {
        "play", "pause", "stop", "next", "previous", "seek", "seekBack", "seekForward", "volume", "mute",
        "queuePlay", "queueRemove", "queueMove", "queueClear", "libraryPlay",
        "onlineAdd", "onlineSearch", "clubhouseRefresh", "clubhouseOpen", "clubhouseCancel",
        "clubhouseLeave", "roomLeave", "pingStart", "pingStop", "watchStart", "watchStop",
        "launch", "clubdeck_launch"
    };

    private static bool IsMiniAppAction(string action) => MiniAppActions.Contains(action);

    private static TelegramRole ParseWsRole(UnifiedWsCommand cmd)
    {
        if (Enum.TryParse<TelegramRole>(cmd.AppRole, ignoreCase: true, out var role)) return role;
        return cmd.Role.ToLowerInvariant() switch
        {
            "admin" => TelegramRole.Admin,
            "dj" => TelegramRole.Dj,
            _ => TelegramRole.Listener
        };
    }

    private static long ResolveWsUserId(UnifiedWsCommand cmd, TelegramRole role, long configuredAdminId)
    {
        if (cmd.UserId > 0) return cmd.UserId;
        if (role == TelegramRole.Admin && configuredAdminId > 0) return configuredAdminId;
        return 0;
    }

    private static MiniAppActionRequest BuildMiniAppRequest(JsonElement payload, string action)
    {
        MiniAppActionRequest request;
        if (payload.ValueKind == JsonValueKind.Object)
        {
            try
            {
                request = payload.Deserialize<MiniAppActionRequest>(new JsonSerializerOptions(JsonSerializerDefaults.Web))
                          ?? new MiniAppActionRequest();
            }
            catch (JsonException)
            {
                request = new MiniAppActionRequest();
            }
        }
        else
        {
            request = new MiniAppActionRequest();
        }

        request.Action = action;
        if (string.IsNullOrWhiteSpace(request.Url) && payload.ValueKind == JsonValueKind.Object)
        {
            if (payload.TryGetProperty("url", out var u) && u.ValueKind == JsonValueKind.String)
                request.Url = u.GetString();
            else if (payload.TryGetProperty("roomUrl", out var ru) && ru.ValueKind == JsonValueKind.String)
                request.RoomUrl = ru.GetString();
            else if (payload.TryGetProperty("link", out var lnk) && lnk.ValueKind == JsonValueKind.String)
                request.Url = lnk.GetString();
        }
        return request;
    }

    private static TelegramRole? GetCoreApiRole(HttpContext ctx, HeadlessPlayerController ctrl, UnifiedWebSocketHub hub)
    {
        var authHeader = ctx.Request.Headers.Authorization.ToString();
        if (authHeader.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase))
        {
            var token = authHeader["Bearer ".Length..].Trim();
            // The configured server access token is an explicit administrative credential.
            if (hub.ValidateBearerToken(token)) return TelegramRole.Admin;
        }

        var initData = ctx.Request.Headers["X-Telegram-Init-Data"].ToString();
        if (string.IsNullOrWhiteSpace(initData)) return null;

        var identity = ctrl.ValidateMiniAppInitData(initData);
        if (identity is null) return null;

        // A valid Telegram signature proves identity, not authorization.
        // Require an explicit role assignment and return that role to the endpoint.
        return ctrl.GetUserRole(identity.UserId);
    }
}
