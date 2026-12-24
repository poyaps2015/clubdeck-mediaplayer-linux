using System.Net.Sockets;
using System.Reflection;
using Clubdeck.Linux.Core.Cdp;
using Clubdeck.Linux.Core.Cdp.Models;
using Clubdeck.Linux.Core.Rooms;
using Clubdeck.Linux.Core.Rooms.Models;

namespace Clubdeck.Linux.Core.Tests;

internal static class RoomManagerTests
{
    public static IReadOnlyList<(string Name, Func<Task> Body)> All => new (string, Func<Task>)[]
    {
        ("13. Static audit confirms RoomDomScripts never access credentials, React Fiber, or click/mutate", TestRoomDomScriptsSafetyAuditAsync),
        ("14. DiscoverRoomsAsync combines Hallway rooms, joined-card detection, and search preview", TestDiscoverRoomsWithSearchPreviewAsync),
        ("15. GetActiveRoomStateAsync parses in-room Audience state, speakers, moderators, and listeners", TestInRoomAudienceAndParticipantsAsync),
        ("16. GetActiveRoomStateAsync detects on-Stage state and open microphone", TestInRoomOnStageStateAsync),
        ("17. RoomStageClassifier enforces conservative stage-entry and conflict rules", TestStageClassifierRulesAsync),
        ("18. GetActiveRoomStateAsync detects RoomPreviewOpen when not in a room", TestRoomPreviewOpenStateAsync),
        ("19. GetActiveRoomStateAsync detects ConnectionLost, RoomEnded, Reconnecting, and remote-mute notice", TestConnectionFailureStatesAsync),
        ("20. GetActiveRoomStateAsync reports CdpDisconnected cleanly when Clubdeck CDP is unreachable", TestCdpDisconnectedRoomStateAsync),
        ("21. GetActiveRoomStateAsync throws InvalidPayload on malformed room JSON", TestMalformedRoomPayloadThrowsAsync),
        ("22. PollingRoomStateTracker emits transitions, suppresses duplicates, and stops cleanly", TestPollingRoomStateTrackerTransitionsAsync),
        ("23. Phase-1 write operations validate URLs, return WRITE_DISABLED_READONLY_PHASE, and send zero CDP calls", TestWriteOperationsDisabledAndSafeAsync)
    };

    private static Task TestRoomDomScriptsSafetyAuditAsync()
    {
        var scriptsType = typeof(CdpRoomManager).Assembly.GetType("Clubdeck.Linux.Core.Rooms.RoomDomScripts");
        Assert(scriptsType is not null, "Could not reflect RoomDomScripts.");

        var fields = scriptsType!.GetFields(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static);
        Assert(fields.Length >= 1, "Expected at least 1 script constant in RoomDomScripts.");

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
                    $"RoomDomScripts.{f.Name} contains forbidden token '{bad}'.");
            }
        }
        return Task.CompletedTask;
    }

    private static async Task TestDiscoverRoomsWithSearchPreviewAsync()
    {
        await using var server = await MockCdpServer.StartAsync();
        server.EvaluationResponder = expr =>
        {
            if (expr.Contains("roomCount", StringComparison.Ordinal))
            {
                return new
                {
                    authState = "authenticated",
                    roomCount = 2,
                    rooms = new object[]
                    {
                        new { index = 0, title = "Hallway One", topic = "Hallway One", club = "Tech House", speakerCount = 4, listenerCount = 25, visibleAvatarCount = 4, isJoined = false, canJoin = true },
                        new { index = 1, title = "Joined Lounge", topic = "Joined Lounge", club = "Music Club", speakerCount = 2, listenerCount = 9, visibleAvatarCount = 2, isJoined = true, canJoin = false }
                    }
                };
            }

            return new
            {
                authState = "authenticated",
                inRoom = false,
                searchPreview = new { title = "Previewed Room", club = "Preview Club", speakerCount = 3, listenerCount = 14, canJoin = true },
                connection = new { health = "healthy", remoteAudioMutedNoticeVisible = false, bannerMessage = (string?)null }
            };
        };

        await using var cdp = new ClubdeckCdpAdapter(new CdpAdapterOptions { Port = server.Port });
        IRoomManager rooms = new CdpRoomManager(cdp);

        var snap = await rooms.DiscoverRoomsAsync();
        Assert(snap.AuthState == ClubdeckAuthState.Authenticated, "Expected Authenticated");
        Assert(snap.HallwayRoomCount == 2, $"Expected 2 rooms, got {snap.HallwayRoomCount}");
        Assert(snap.JoinedHallwayRoom?.Title == "Joined Lounge", "Expected JoinedHallwayRoom to match Joined Lounge");
        Assert(snap.ActiveSearchPreview?.Title == "Previewed Room" && snap.ActiveSearchPreview.CanJoin, "Expected search preview");
    }

    private static async Task TestInRoomAudienceAndParticipantsAsync()
    {
        await using var server = await MockCdpServer.StartAsync();
        server.EvaluationResponder = _ => new
        {
            authState = "authenticated",
            inRoom = true,
            roomTitle = "Linux Architecture Deep Dive",
            roomTopic = "Headless Xvfb & PulseAudio Routing",
            clubName = "Systems Engineering",
            onStage = false,
            microphoneMuted = false,
            microphoneOpen = false,
            requestPending = false,
            raiseHandAvailable = true,
            openStageAvailable = false,
            inviteOnlyVisible = false,
            unmuteCount = 0,
            muteCount = 0,
            micEvidence = "none",
            speakerCount = 2,
            listenerCount = 4,
            speakers = new object[]
            {
                new { displayName = "Pouya Sky", role = "moderator", isModerator = true, isMuted = false, isSpeaking = true },
                new { displayName = "Sara Dev", role = "speaker", isModerator = false, isMuted = true, isSpeaking = false }
            },
            listeners = new object[]
            {
                new { displayName = "Ali Listener", role = "listener", isModerator = false, isMuted = true, isSpeaking = false },
                new { displayName = "Mina Reader", role = "listener", isModerator = false, isMuted = true, isSpeaking = false }
            },
            searchPreview = (object?)null,
            connection = new { health = "healthy", remoteAudioMutedNoticeVisible = false, bannerMessage = (string?)null }
        };

        await using var cdp = new ClubdeckCdpAdapter(new CdpAdapterOptions { Port = server.Port });
        IRoomManager rooms = new CdpRoomManager(cdp);

        Assert(await rooms.IsInRoomAsync(), "Expected IsInRoomAsync() == true");
        var state = await rooms.GetActiveRoomStateAsync();

        Assert(state.Presence == RoomPresenceState.InRoomAudience, $"Expected InRoomAudience, got {state.Presence}");
        Assert(state.RoomTitle == "Linux Architecture Deep Dive", "Room title mismatch");
        Assert(state.RoomTopic == "Headless Xvfb & PulseAudio Routing", "Room topic mismatch");
        Assert(state.ClubName == "Systems Engineering", "Club name mismatch");
        Assert(state.StageDecision.Mode == RoomStageAccessMode.RequestToJoin, $"Expected RequestToJoin, got {state.StageDecision.Mode}");
        Assert(state.Speakers.Count == 2 && state.Listeners.Count == 2, "Participants count mismatch");
        Assert(state.Speakers[0].IsModerator && state.Speakers[0].IsSpeaking && state.Speakers[0].Role == RoomParticipantRole.Moderator, "Moderator flags mismatch");
        Assert(state.Speakers[1].IsMuted && !state.Speakers[1].IsModerator, "Speaker 2 flags mismatch");
    }

    private static async Task TestInRoomOnStageStateAsync()
    {
        await using var server = await MockCdpServer.StartAsync();
        server.EvaluationResponder = _ => new
        {
            authState = "authenticated",
            inRoom = true,
            roomTitle = "Music Broadcast Room",
            roomTopic = "Music Broadcast Room",
            clubName = "Radio Club",
            onStage = true,
            microphoneMuted = false,
            microphoneOpen = true,
            requestPending = false,
            raiseHandAvailable = false,
            openStageAvailable = false,
            inviteOnlyVisible = false,
            unmuteCount = 0,
            muteCount = 1,
            micEvidence = "none",
            speakerCount = 1,
            listenerCount = 12,
            speakers = new object[]
            {
                new { displayName = "Media Bot", role = "speaker", isModerator = false, isMuted = false, isSpeaking = true }
            },
            listeners = Array.Empty<object>(),
            connection = new { health = "healthy", remoteAudioMutedNoticeVisible = false, bannerMessage = (string?)null }
        };

        await using var cdp = new ClubdeckCdpAdapter(new CdpAdapterOptions { Port = server.Port });
        var rooms = new CdpRoomManager(cdp);
        var state = await rooms.GetActiveRoomStateAsync();

        Assert(state.Presence == RoomPresenceState.InRoomOnStage, $"Expected InRoomOnStage, got {state.Presence}");
        Assert(state.IsOnStage && state.IsMicrophoneOpen && !state.IsMicrophoneMuted, "Expected open mic on stage");
        Assert(state.StageDecision.Mode == RoomStageAccessMode.AlreadyOnStage, "Expected AlreadyOnStage");
        Assert(state.ListenerCount == 12, $"Expected 12 listeners, got {state.ListenerCount}");
    }

    private static Task TestStageClassifierRulesAsync()
    {
        // Conflict: OpenStage + RaiseHand -> AmbiguousOrUnknown
        var conflict1 = RoomStageClassifier.Classify(new RoomStageSignals(
            InRoom: true, OnStage: false, RequestPending: false, RaiseHandAvailable: true,
            OpenStageAvailable: true, InviteOnlyLabelVisible: false, UnmuteControlCount: 0, MuteControlCount: 0,
            MicrophoneEvidence: RoomMicrophoneEvidence.None));
        Assert(conflict1.Mode == RoomStageAccessMode.AmbiguousOrUnknown, "OpenStage+RaiseHand must be ambiguous");

        // Conflict: OpenStage + InviteOnly -> AmbiguousOrUnknown
        var conflict2 = RoomStageClassifier.Classify(new RoomStageSignals(
            InRoom: true, OnStage: false, RequestPending: false, RaiseHandAvailable: false,
            OpenStageAvailable: true, InviteOnlyLabelVisible: true, UnmuteControlCount: 0, MuteControlCount: 0,
            MicrophoneEvidence: RoomMicrophoneEvidence.None));
        Assert(conflict2.Mode == RoomStageAccessMode.AmbiguousOrUnknown, "OpenStage+InviteOnly must be ambiguous");

        // Generic unmute icon is NOT DirectMic
        var genericMic = RoomStageClassifier.Classify(new RoomStageSignals(
            InRoom: true, OnStage: false, RequestPending: false, RaiseHandAvailable: false,
            OpenStageAvailable: false, InviteOnlyLabelVisible: false, UnmuteControlCount: 1, MuteControlCount: 0,
            MicrophoneEvidence: RoomMicrophoneEvidence.Generic));
        Assert(genericMic.Mode == RoomStageAccessMode.AmbiguousOrUnknown, "Generic mic must be ambiguous");

        // Explicit stage-entry mic without InviteOnly -> DirectMic
        var directMic = RoomStageClassifier.Classify(new RoomStageSignals(
            InRoom: true, OnStage: false, RequestPending: false, RaiseHandAvailable: false,
            OpenStageAvailable: false, InviteOnlyLabelVisible: false, UnmuteControlCount: 1, MuteControlCount: 0,
            MicrophoneEvidence: RoomMicrophoneEvidence.StageEntry));
        Assert(directMic.Mode == RoomStageAccessMode.DirectMic, "Explicit stageEntry mic should classify as DirectMic");

        // Explicit InviteOnly beats DirectMic
        var inviteOnly = RoomStageClassifier.Classify(new RoomStageSignals(
            InRoom: true, OnStage: false, RequestPending: false, RaiseHandAvailable: false,
            OpenStageAvailable: false, InviteOnlyLabelVisible: true, UnmuteControlCount: 1, MuteControlCount: 0,
            MicrophoneEvidence: RoomMicrophoneEvidence.StageEntry));
        Assert(inviteOnly.Mode == RoomStageAccessMode.InviteOnlyOrRestricted, "InviteOnly must override DirectMic");

        return Task.CompletedTask;
    }

    private static async Task TestRoomPreviewOpenStateAsync()
    {
        await using var server = await MockCdpServer.StartAsync();
        server.EvaluationResponder = _ => new
        {
            authState = "authenticated",
            inRoom = false,
            searchPreview = new { title = "Link Preview Room", club = "Night Owls", speakerCount = 6, listenerCount = 44, canJoin = true },
            connection = new { health = "healthy", remoteAudioMutedNoticeVisible = false, bannerMessage = (string?)null }
        };

        await using var cdp = new ClubdeckCdpAdapter(new CdpAdapterOptions { Port = server.Port });
        var rooms = new CdpRoomManager(cdp);
        var state = await rooms.GetActiveRoomStateAsync();

        Assert(!state.IsInRoom, "Preview is not an active joined room");
        Assert(state.Presence == RoomPresenceState.RoomPreviewOpen, $"Expected RoomPreviewOpen, got {state.Presence}");
        Assert(state.SearchPreview?.Club == "Night Owls" && state.SearchPreview.ListenerCount == 44, "Preview metadata mismatch");
    }

    private static async Task TestConnectionFailureStatesAsync()
    {
        var currentHealth = "connection_lost";
        var remoteMuted = true;
        var banner = "Audio connection lost";

        await using var server = await MockCdpServer.StartAsync();
        server.EvaluationResponder = _ => new
        {
            authState = "authenticated",
            inRoom = true,
            roomTitle = "Test Room",
            onStage = false,
            connection = new
            {
                health = currentHealth,
                remoteAudioMutedNoticeVisible = remoteMuted,
                bannerMessage = banner
            }
        };

        await using var cdp = new ClubdeckCdpAdapter(new CdpAdapterOptions { Port = server.Port });
        var rooms = new CdpRoomManager(cdp);

        var lost = await rooms.GetActiveRoomStateAsync();
        Assert(lost.Connection.Health == RoomConnectionHealth.ConnectionLost, "Expected ConnectionLost");
        Assert(lost.Presence == RoomPresenceState.RoomEndedOrDisconnected, "Expected RoomEndedOrDisconnected on connection_lost");
        Assert(lost.Connection.RemoteAudioMutedNoticeVisible, "Expected remote audio muted flag");

        currentHealth = "room_ended";
        remoteMuted = false;
        banner = "This room has ended.";
        var ended = await rooms.GetActiveRoomStateAsync();
        Assert(ended.Connection.Health == RoomConnectionHealth.RoomEnded, "Expected RoomEnded");
        Assert(ended.Presence == RoomPresenceState.RoomEndedOrDisconnected, "Expected RoomEndedOrDisconnected on room_ended");

        currentHealth = "reconnecting";
        banner = "Reconnecting...";
        var reconnecting = await rooms.GetActiveRoomStateAsync();
        Assert(reconnecting.Connection.Health == RoomConnectionHealth.Reconnecting, "Expected Reconnecting");
        Assert(reconnecting.Presence == RoomPresenceState.InRoomAudience, "Reconnecting while inRoom keeps InRoomAudience");
    }

    private static async Task TestCdpDisconnectedRoomStateAsync()
    {
        int closedPort;
        using (var listener = new TcpListener(System.Net.IPAddress.Loopback, 0))
        {
            listener.Start();
            closedPort = ((System.Net.IPEndPoint)listener.LocalEndpoint).Port;
        }

        await using var cdp = new ClubdeckCdpAdapter(new CdpAdapterOptions
        {
            Port = closedPort,
            ConnectTimeout = TimeSpan.FromMilliseconds(400),
            MaxReconnectAttempts = 0
        });
        var rooms = new CdpRoomManager(cdp);

        var state = await rooms.GetActiveRoomStateAsync();
        Assert(!state.IsInRoom && state.Presence == RoomPresenceState.Unknown, "Expected Unknown presence when CDP closed");
        Assert(state.Connection.Health == RoomConnectionHealth.CdpDisconnected, $"Expected CdpDisconnected, got {state.Connection.Health}");
        Assert(!string.IsNullOrWhiteSpace(state.Connection.BannerMessage), "Expected diagnostic message");
    }

    private static async Task TestMalformedRoomPayloadThrowsAsync()
    {
        await using var server = await MockCdpServer.StartAsync();
        server.EvaluationResponder = _ => "not-valid-json{{{";

        await using var cdp = new ClubdeckCdpAdapter(new CdpAdapterOptions { Port = server.Port });
        var rooms = new CdpRoomManager(cdp);

        CdpAdapterException? caught = null;
        try { await rooms.GetActiveRoomStateAsync(); }
        catch (CdpAdapterException ex) { caught = ex; }

        Assert(caught is not null && caught.ErrorCode == CdpErrorCode.InvalidPayload,
            $"Expected InvalidPayload, got {caught?.ErrorCode}");
    }

    private static async Task TestPollingRoomStateTrackerTransitionsAsync()
    {
        var phase = 0;
        await using var server = await MockCdpServer.StartAsync();
        server.EvaluationResponder = _ => phase switch
        {
            0 => new { authState = "authenticated", inRoom = false, connection = new { health = "healthy" } },
            1 => new { authState = "authenticated", inRoom = true, roomTitle = "Room Alpha", onStage = false, connection = new { health = "healthy" } },
            _ => new { authState = "authenticated", inRoom = true, roomTitle = "Room Alpha", onStage = true, microphoneOpen = true, muteCount = 1, connection = new { health = "healthy" } }
        };

        await using var cdp = new ClubdeckCdpAdapter(new CdpAdapterOptions { Port = server.Port });
        var rooms = new CdpRoomManager(cdp);
        await using var tracker = rooms.CreateStateTracker();

        var events = new List<RoomStateChangedEventArgs>();
        tracker.StateChanged += (_, e) => events.Add(e);

        // Initial refresh -> emits 1st event
        await tracker.RefreshOnceAsync();
        // Identical state -> must NOT emit duplicate event
        await tracker.RefreshOnceAsync();
        Assert(events.Count == 1, $"Expected 1 event after duplicate state, got {events.Count}");

        // Transition to Audience
        phase = 1;
        await tracker.RefreshOnceAsync();
        Assert(events.Count == 2 && events[1].Current.Presence == RoomPresenceState.InRoomAudience, "Expected InRoomAudience transition");

        // Background polling transitions to OnStage
        phase = 2;
        tracker.StartTracking(TimeSpan.FromMilliseconds(60));
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(3);
        while (events.Count < 3 && DateTime.UtcNow < deadline)
        {
            await Task.Delay(30);
        }
        await tracker.StopTrackingAsync();

        Assert(!tracker.IsTracking, "Tracker should stop cleanly");
        Assert(events.Count == 3 && events[2].Current.Presence == RoomPresenceState.InRoomOnStage,
            $"Expected 3rd transition to InRoomOnStage, got count={events.Count}");
    }

    private static async Task TestWriteOperationsDisabledAndSafeAsync()
    {
        await using var server = await MockCdpServer.StartAsync();
        await using var cdp = new ClubdeckCdpAdapter(new CdpAdapterOptions { Port = server.Port });
        IRoomManager rooms = new CdpRoomManager(cdp);

        Assert(!rooms.IsWriteEnabled, "Expected IsWriteEnabled == false");

        var badUrl = await rooms.JoinRoomByUrlAsync(new Uri("http://evil.example.com/room/123"));
        Assert(!badUrl.Succeeded && badUrl.Code == "INVALID_CLUBHOUSE_URL", $"Expected INVALID_CLUBHOUSE_URL, got {badUrl.Code}");

        var join = await rooms.JoinRoomByUrlAsync(new Uri("https://www.clubhouse.com/room/m1234567"));
        var leave = await rooms.LeaveCurrentRoomAsync();
        var stage = await rooms.RequestStageAccessAsync();
        var mute = await rooms.SetMicrophoneMutedAsync(true);

        foreach (var r in new[] { join, leave, stage, mute })
        {
            Assert(!r.Succeeded && !r.IsSupported && r.Code == CdpRoomManager.WriteDisabledCode,
                $"Expected WriteDisabledCode, got {r.Code}");
        }

        // Verify zero WebSocket connections were opened by any write-method call!
        Assert(server.WebSocketConnectionsAccepted == 0,
            $"Write methods must not touch CDP in read-only phase, but opened {server.WebSocketConnectionsAccepted} connection(s)");
    }

    private static void Assert(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }
}
