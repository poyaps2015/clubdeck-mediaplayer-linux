using System.Net.Sockets;
using System.Net.WebSockets;
using System.Reflection;
using System.Text;
using System.Text.Json;
using Clubdeck.Linux.Core.Cdp;
using Clubdeck.Linux.Core.Cdp.Models;
using Clubdeck.Linux.Core.Rooms;

namespace Clubdeck.Linux.Core.Tests;

internal static class Program
{
    private static int _passed;
    private static int _failed;

    public static async Task<int> Main(string[] args)
    {
        if (args.Contains("--verify-live-readonly", StringComparer.OrdinalIgnoreCase))
        {
            return await RunLiveReadOnlyVerificationAsync();
        }

        if (args.Contains("--android-only", StringComparer.OrdinalIgnoreCase))
        {
            Console.WriteLine("=== Clubhouse Android Login Test Suite (Mocked HTTP only) ===");
            foreach (var (name, body) in AndroidAuthTests.All)
                await RunTestAsync(name, body);
            Console.WriteLine($"=== Summary: {_passed} passed, {_failed} failed ===");
            return _failed == 0 ? 0 : 1;
        }

        Console.WriteLine("=== Clubdeck.Linux.Core CDP Adapter Automated Test Suite (Mocked CDP) ===");

        await RunTestAsync("1. UrlRedactor strips query parameters and fragments without leaking secrets", TestUrlRedactorAsync);
        await RunTestAsync("2. Options guard rejects non-loopback host by default", TestNonLoopbackHostRejectedAsync);
        await RunTestAsync("3. Static audit confirms DOM scripts never access credentials or React Fiber", TestDomScriptsSafetyAuditAsync);
        await RunTestAsync("4. Target discovery filters devtools/workers, selects Clubdeck page, and redacts URL", TestTargetDiscoveryAndFilteringAsync);
        await RunTestAsync("5. Target discovery rejects non-loopback webSocketDebuggerUrl", TestUnsafeWsTargetRejectedAsync);
        await RunTestAsync("6. GetApplicationStatusAsync returns authenticated status, count, and responsiveness", TestAuthenticatedStatusAndResponsivenessAsync);
        await RunTestAsync("7. GetAuthStateAsync detects login_required state accurately", TestLoginStateDetectionAsync);
        await RunTestAsync("8. GetHallwayRoomsAsync parses room titles, topics, clubs, and speaker/listener counts", TestHallwayRoomsParsingAsync);
        await RunTestAsync("9. Unreachable CDP endpoint reports IsReachable=false and clear CdpAdapterException", TestUnreachableEndpointHandlingAsync);
        await RunTestAsync("10. Command timeout reports non-responsive renderer and throws CommandTimeout", TestCommandTimeoutHandlingAsync);
        await RunTestAsync("11. Automatic reconnect recovers transparently when WebSocket target disconnects", TestAutomaticReconnectOnDisconnectAsync);
        await RunTestAsync("12. Transport ignores unsolicited DevTools events and reassembles fragmented frames", TestEventFilteringAndFragmentationAsync);

        Console.WriteLine("=== Clubdeck.Linux.Core Room Manager Automated Test Suite (Mocked CDP) ===");
        foreach (var (name, body) in RoomManagerTests.All)
        {
            await RunTestAsync(name, body);
        }

        Console.WriteLine("=== Clubdeck.Cloud.Host & Bootstrap Phase 3 Automated Test Suite ===");
        foreach (var (name, body) in CloudPhase3Tests.All)
        {
            await RunTestAsync(name, body);
        }

        Console.WriteLine("=== Clubdeck.Cloud.Host Managed Process Recovery Automated Test Suite ===");
        foreach (var (name, body) in SupervisorRecoveryTests.All)
        {
            await RunTestAsync(name, body);
        }

        if (OperatingSystem.IsLinux())
        {
            Console.WriteLine("=== Clubdeck.Cloud.Host Linux Process-Group Integration Test Suite (Real Processes) ===");
            foreach (var (name, body) in ManagedProcessGroupIntegrationTests.All)
            {
                await RunTestAsync(name, body);
            }
        }
        else
        {
            Console.WriteLine("=== Clubdeck.Cloud.Host Linux Process-Group Integration Test Suite skipped (Linux-only) ===");
        }

        Console.WriteLine("=== Clubhouse Android Phone Login Test Suite (Mocked HTTP) ===");
        foreach (var (name, body) in AndroidAuthTests.All)
        {
            await RunTestAsync(name, body);
        }

        Console.WriteLine($"=== Summary: {_passed} passed, {_failed} failed ===");
        return _failed == 0 ? 0 : 1;
    }

    private static async Task RunTestAsync(string name, Func<Task> body)
    {
        try
        {
            await body();
            _passed++;
            Console.WriteLine($"  [PASS] {name}");
        }
        catch (Exception ex)
        {
            _failed++;
            Console.WriteLine($"  [FAIL] {name}");
            Console.WriteLine($"         {ex.GetType().Name}: {ex.Message}");
        }
    }

    private static Task TestUrlRedactorAsync()
    {
        var raw = "file:///opt/clubdeck-build/resources/app.asar/index.html?auth_token=SECRET123#session=ABC";
        var clean = UrlRedactor.Sanitize(raw);
        Assert(!clean.Contains("SECRET123", StringComparison.Ordinal), "Query secret leaked");
        Assert(!clean.Contains("ABC", StringComparison.Ordinal), "Fragment secret leaked");
        Assert(clean == "file:///opt/clubdeck-build/resources/app.asar/index.html?<REDACTED>#<REDACTED>", $"Unexpected sanitized URL: {clean}");

        var plain = "file:///opt/clubdeck-build/index.html";
        Assert(UrlRedactor.Sanitize(plain) == plain, "Plain URL altered");
        return Task.CompletedTask;
    }

    private static Task TestNonLoopbackHostRejectedAsync()
    {
        var threw = false;
        try
        {
            _ = new ClubdeckCdpAdapter(new CdpAdapterOptions { Host = "192.168.1.50", Port = 9222 });
        }
        catch (ArgumentException)
        {
            threw = true;
        }
        Assert(threw, "Expected ArgumentException for non-loopback host.");
        return Task.CompletedTask;
    }

    private static Task TestDomScriptsSafetyAuditAsync()
    {
        var scriptsType = typeof(ClubdeckCdpAdapter).Assembly.GetType("Clubdeck.Linux.Core.Cdp.ClubdeckDomScripts");
        Assert(scriptsType is not null, "Could not reflect ClubdeckDomScripts.");

        var fields = scriptsType!.GetFields(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static);
        Assert(fields.Length >= 3, "Expected at least 3 script constants.");

        string[] forbidden =
        {
            "document.cookie",
            "localStorage",
            "sessionStorage",
            "indexedDB",
            "profile.json",
            "auth_token",
            "Authorization",
            "__reactFiber",
            "__reactContainer",
            "__reactInternalInstance",
            "dispatchMouseEvent",
            "dispatchKeyEvent",
            ".click(",
            "fetch(",
            "XMLHttpRequest"
        };

        foreach (var f in fields)
        {
            var script = (string?)f.GetValue(null) ?? "";
            foreach (var bad in forbidden)
            {
                Assert(!script.Contains(bad, StringComparison.OrdinalIgnoreCase),
                    $"Script '{f.Name}' contains forbidden token '{bad}'.");
            }
        }
        return Task.CompletedTask;
    }

    private static async Task TestTargetDiscoveryAndFilteringAsync()
    {
        await using var server = await MockCdpServer.StartAsync();
        await using var adapter = new ClubdeckCdpAdapter(new CdpAdapterOptions { Port = server.Port });

        var target = await adapter.DiscoverActivePageTargetAsync();
        Assert(target.Id == "clubdeck-main", $"Expected clubdeck-main, got {target.Id}");
        Assert(target.Title == "Clubdeck", $"Expected title Clubdeck, got {target.Title}");
        Assert(!target.SanitizedUrl.Contains("SHOULD_REDACT", StringComparison.Ordinal), "Query secret was not redacted");
        Assert(!target.SanitizedUrl.Contains("hashSecret", StringComparison.Ordinal), "Hash secret was not redacted");
    }

    private static async Task TestUnsafeWsTargetRejectedAsync()
    {
        await using var server = await MockCdpServer.StartAsync();
        server.TargetsProvider = _ => new object[]
        {
            new
            {
                id = "evil",
                type = "page",
                title = "Clubdeck",
                url = "file:///index.html",
                webSocketDebuggerUrl = "ws://10.0.0.99:9222/devtools/page/evil"
            }
        };

        await using var adapter = new ClubdeckCdpAdapter(new CdpAdapterOptions { Port = server.Port });
        CdpAdapterException? caught = null;
        try
        {
            await adapter.DiscoverActivePageTargetAsync();
        }
        catch (CdpAdapterException ex)
        {
            caught = ex;
        }
        Assert(caught is not null && caught.ErrorCode == CdpErrorCode.UnsafeTargetEndpoint,
            $"Expected UnsafeTargetEndpoint, got {caught?.ErrorCode}");
    }

    private static async Task TestAuthenticatedStatusAndResponsivenessAsync()
    {
        await using var server = await MockCdpServer.StartAsync();
        server.EvaluationResponder = _ => new
        {
            readyState = "complete",
            authState = "authenticated",
            detail = "Authenticated UI active (7 Hallway room(s) visible).",
            hallwayRoomCount = 7,
            inActiveRoom = false,
            rafResponded = true,
            eventLoopLatencyMs = 4.25
        };

        await using var adapter = new ClubdeckCdpAdapter(new CdpAdapterOptions { Port = server.Port });
        var status = await adapter.GetApplicationStatusAsync();

        Assert(status.IsReachable, "Expected IsReachable=true");
        Assert(status.BrowserVersion == "Chrome/89.0.4389.69", $"Unexpected browser {status.BrowserVersion}");
        Assert(status.ProtocolVersion == "1.3", $"Unexpected protocol {status.ProtocolVersion}");
        Assert(status.AuthState == ClubdeckAuthState.Authenticated, $"Unexpected auth {status.AuthState}");
        Assert(status.HallwayRoomCount == 7, $"Expected 7 rooms, got {status.HallwayRoomCount}");
        Assert(status.Responsiveness is { IsResponsive: true, AnimationFrameResponded: true }, "Expected responsive renderer");
    }

    private static async Task TestLoginStateDetectionAsync()
    {
        await using var server = await MockCdpServer.StartAsync();
        server.EvaluationResponder = _ => new
        {
            authState = "login_required",
            hallwayRoomCount = 0
        };

        await using var adapter = new ClubdeckCdpAdapter(new CdpAdapterOptions { Port = server.Port });
        var auth = await adapter.GetAuthStateAsync();
        var count = await adapter.GetHallwayRoomCountAsync();

        Assert(auth == ClubdeckAuthState.LoginRequired, $"Expected LoginRequired, got {auth}");
        Assert(count == 0, $"Expected 0 rooms on login screen, got {count}");
    }

    private static async Task TestHallwayRoomsParsingAsync()
    {
        await using var server = await MockCdpServer.StartAsync();
        server.EvaluationResponder = _ => new
        {
            authState = "authenticated",
            roomCount = 2,
            rooms = new object[]
            {
                new
                {
                    index = 0,
                    title = "Linux Audio Engineering",
                    topic = "Linux Audio Engineering",
                    club = "Systems Club",
                    speakerCount = 5,
                    listenerCount = 42,
                    visibleAvatarCount = 5,
                    isJoined = false,
                    canJoin = true
                },
                new
                {
                    index = 1,
                    title = "Late Night Music Lounge",
                    topic = "Late Night Music Lounge",
                    club = "Midnight Beats",
                    speakerCount = 3,
                    listenerCount = 19,
                    visibleAvatarCount = 3,
                    isJoined = true,
                    canJoin = false
                }
            }
        };

        await using var adapter = new ClubdeckCdpAdapter(new CdpAdapterOptions { Port = server.Port });
        var snapshot = await adapter.GetHallwayRoomsAsync();

        Assert(snapshot.AuthState == ClubdeckAuthState.Authenticated, "Expected Authenticated");
        Assert(snapshot.RoomCount == 2, $"Expected 2 rooms, got {snapshot.RoomCount}");
        Assert(snapshot.Rooms[0].Title == "Linux Audio Engineering", "Room 0 title mismatch");
        Assert(snapshot.Rooms[0].Club == "Systems Club", "Room 0 club mismatch");
        Assert(snapshot.Rooms[0].SpeakerCount == 5 && snapshot.Rooms[0].ListenerCount == 42, "Room 0 counts mismatch");
        Assert(snapshot.Rooms[0].CanJoin && !snapshot.Rooms[0].IsJoined, "Room 0 join flags mismatch");
        Assert(snapshot.Rooms[1].IsJoined && snapshot.Rooms[1].SpeakerCount == 3, "Room 1 flags/counts mismatch");
    }

    private static async Task TestUnreachableEndpointHandlingAsync()
    {
        // Bind and immediately release an ephemeral port so nothing is listening on it
        int closedPort;
        using (var listener = new TcpListener(System.Net.IPAddress.Loopback, 0))
        {
            listener.Start();
            closedPort = ((System.Net.IPEndPoint)listener.LocalEndpoint).Port;
        }

        await using var adapter = new ClubdeckCdpAdapter(new CdpAdapterOptions
        {
            Port = closedPort,
            ConnectTimeout = TimeSpan.FromMilliseconds(600)
        });

        var status = await adapter.GetApplicationStatusAsync();
        Assert(!status.IsReachable, "Expected IsReachable=false for closed port");
        Assert(status.StatusDetail.Contains(closedPort.ToString(), StringComparison.Ordinal), "Expected clear port detail");

        CdpAdapterException? caught = null;
        try { await adapter.GetHallwayRoomsAsync(); }
        catch (CdpAdapterException ex) { caught = ex; }

        Assert(caught is not null && caught.ErrorCode == CdpErrorCode.EndpointUnreachable,
            $"Expected EndpointUnreachable, got {caught?.ErrorCode}");
    }

    private static async Task TestCommandTimeoutHandlingAsync()
    {
        await using var server = await MockCdpServer.StartAsync();
        server.CustomWsHandler = async (_, _, _, ct) =>
        {
            await Task.Delay(TimeSpan.FromSeconds(5), ct);
        };

        await using var adapter = new ClubdeckCdpAdapter(new CdpAdapterOptions
        {
            Port = server.Port,
            CommandTimeout = TimeSpan.FromMilliseconds(300),
            MaxReconnectAttempts = 0
        });

        var resp = await adapter.CheckResponsivenessAsync();
        Assert(!resp.IsResponsive && resp.ReadyState == "timeout", "Expected timeout responsiveness result");

        CdpAdapterException? caught = null;
        try { await adapter.GetHallwayRoomCountAsync(); }
        catch (CdpAdapterException ex) { caught = ex; }

        Assert(caught is not null && caught.ErrorCode == CdpErrorCode.CommandTimeout,
            $"Expected CommandTimeout, got {caught?.ErrorCode}");
    }

    private static async Task TestAutomaticReconnectOnDisconnectAsync()
    {
        await using var server = await MockCdpServer.StartAsync();
        var requestCount = 0;

        server.CustomWsHandler = async (connIndex, req, ws, ct) =>
        {
            var reqNum = Interlocked.Increment(ref requestCount);
            if (connIndex == 1 && reqNum == 2)
            {
                // Simulate renderer reload / abrupt socket close on second call over first connection
                await ws.CloseOutputAsync(WebSocketCloseStatus.EndpointUnavailable, "reload", ct);
                return;
            }

            var id = req.GetProperty("id").GetInt32();
            var valueJson = JsonSerializer.Serialize(new { authState = "authenticated", hallwayRoomCount = 11 });
            var reply = JsonSerializer.SerializeToUtf8Bytes(new
            {
                id,
                result = new { result = new { type = "string", value = valueJson } }
            });
            await ws.SendAsync(new ArraySegment<byte>(reply), WebSocketMessageType.Text, true, ct);
        };

        await using var adapter = new ClubdeckCdpAdapter(new CdpAdapterOptions
        {
            Port = server.Port,
            MaxReconnectAttempts = 2,
            ReconnectDelay = TimeSpan.FromMilliseconds(50)
        });

        var c1 = await adapter.GetHallwayRoomCountAsync();
        var c2 = await adapter.GetHallwayRoomCountAsync();

        Assert(c1 == 11 && c2 == 11, $"Expected 11 on both calls, got {c1} and {c2}");
        Assert(server.WebSocketConnectionsAccepted == 2, $"Expected reconnect to open 2nd socket, got {server.WebSocketConnectionsAccepted}");
    }

    private static async Task TestEventFilteringAndFragmentationAsync()
    {
        await using var server = await MockCdpServer.StartAsync();
        server.SendNoiseEventBeforeReply = true;
        server.EvaluationResponder = _ => new { authState = "authenticated", hallwayRoomCount = 9 };

        await using var adapter = new ClubdeckCdpAdapter(new CdpAdapterOptions { Port = server.Port });
        var count = await adapter.GetHallwayRoomCountAsync();
        Assert(count == 9, $"Expected 9, got {count}");
    }

    private static async Task<int> RunLiveReadOnlyVerificationAsync()
    {
        Console.WriteLine("=== Live Read-Only Verification against Clubdeck CDP (127.0.0.1:9222) ===");
        await using var adapter = new ClubdeckCdpAdapter();

        var status = await adapter.GetApplicationStatusAsync();
        Console.WriteLine($"Reachable        : {status.IsReachable}");
        Console.WriteLine($"Browser          : {status.BrowserVersion} (Protocol {status.ProtocolVersion})");
        Console.WriteLine($"Target           : [{status.ActiveTarget?.Type}] {status.ActiveTarget?.Title} -> {status.ActiveTarget?.SanitizedUrl}");
        Console.WriteLine($"AuthState        : {status.AuthState}");
        Console.WriteLine($"StatusDetail     : {status.StatusDetail}");
        Console.WriteLine($"InActiveRoom     : {status.InActiveRoom}");
        if (status.Responsiveness is not null)
        {
            Console.WriteLine($"Responsiveness   : responsive={status.Responsiveness.IsResponsive}, cdpRtt={status.Responsiveness.CdpRoundTripMs}ms, loop={status.Responsiveness.EventLoopLatencyMs}ms, rAF={status.Responsiveness.AnimationFrameResponded}, readyState={status.Responsiveness.ReadyState}");
        }

        if (!status.IsReachable) return 2;

        var auth = await adapter.GetAuthStateAsync();
        var count = await adapter.GetHallwayRoomCountAsync();
        var hallway = await adapter.GetHallwayRoomsAsync();
        var resp = await adapter.CheckResponsivenessAsync();

        Console.WriteLine($"GetAuthState     : {auth}");
        Console.WriteLine($"GetHallwayCount  : {count}");
        Console.WriteLine($"SnapshotCount    : {hallway.RoomCount}");
        Console.WriteLine($"CheckResponsive  : {resp.IsResponsive} ({resp.CdpRoundTripMs}ms)");

        foreach (var room in hallway.Rooms.Take(5))
        {
            Console.WriteLine($"  Room[{room.Index}]: club='{room.Club}' | title='{room.Title}' | speakers={room.SpeakerCount} | listeners={room.ListenerCount} | canJoin={room.CanJoin} | joined={room.IsJoined}");
        }

        Console.WriteLine("--- Room Manager Live Read-Only State ---");
        IRoomManager roomManager = new CdpRoomManager(adapter);
        var discovery = await roomManager.DiscoverRoomsAsync();
        var activeState = await roomManager.GetActiveRoomStateAsync();
        await using var tracker = roomManager.CreateStateTracker();
        var tracked = await tracker.RefreshOnceAsync();

        Console.WriteLine($"RoomManager.IsWriteEnabled : {roomManager.IsWriteEnabled}");
        Console.WriteLine($"Discovery.HallwayRoomCount : {discovery.HallwayRoomCount} (JoinedCard={discovery.JoinedHallwayRoom?.Title ?? "none"}, Preview={discovery.ActiveSearchPreview?.Title ?? "none"})");
        Console.WriteLine($"ActiveRoom.Presence        : {activeState.Presence} (IsInRoom={activeState.IsInRoom})");
        Console.WriteLine($"ActiveRoom.Room            : club='{activeState.ClubName ?? "-"}' | title='{activeState.RoomTitle ?? "-"}'");
        Console.WriteLine($"ActiveRoom.Stage           : onStage={activeState.IsOnStage}, micOpen={activeState.IsMicrophoneOpen}, micMuted={activeState.IsMicrophoneMuted}, mode={activeState.StageDecision.Mode}");
        Console.WriteLine($"ActiveRoom.Participants    : speakers={activeState.SpeakerCount} (listed={activeState.Speakers.Count}), listeners={activeState.ListenerCount} (listed={activeState.Listeners.Count})");
        Console.WriteLine($"ActiveRoom.Connection      : health={activeState.Connection.Health}, remoteMutedNotice={activeState.Connection.RemoteAudioMutedNoticeVisible}, banner='{activeState.Connection.BannerMessage ?? "-"}'");
        Console.WriteLine($"Tracker.CurrentPresence    : {tracked.Presence}");

        return (status.IsReachable && auth == ClubdeckAuthState.Authenticated && discovery.HallwayRoomCount >= 0 && resp.IsResponsive) ? 0 : 1;
    }

    private static void Assert(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }
}
