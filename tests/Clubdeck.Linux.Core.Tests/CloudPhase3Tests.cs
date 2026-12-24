using System.Net;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Clubdeck.Cloud.Host;
using Clubdeck.Cloud.Host.Configuration;
using Clubdeck.Cloud.Host.Logging;
using Clubdeck.Cloud.Host.Player;
using Clubdeck.Cloud.Host.WebSockets;
using Clubdeck.Linux.Core.Bootstrap;
using Clubdeck.Linux.Core.Cdp;
using ClubdeckMediaPlayer.Models;
using ClubdeckMediaPlayer.Services;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Clubdeck.Linux.Core.Tests;

internal static class CloudPhase3Tests
{
    private const string DummyTestBotToken = "1000000001:TEST_ONLY_SYNTHETIC_TOKEN_NOT_REAL_0000";
    private const long DummyAdminUserId = 900000001L;
    private const long DummyUnauthorizedUserId = 900000099L;
    private const string DummyWsAccessToken = "ws-test-token-phase3-isolated";

    public static IReadOnlyList<(string Name, Func<Task> Body)> All => new (string, Func<Task>)[]
    {
        ("P3-1. EncryptedSessionBootstrap round-trip initializes mode 600 profile.json, verifies SHA-256, and wipes temp archive", TestBootstrapRoundTripAndSecureWipeAsync),
        ("P3-2. EncryptedSessionBootstrap rejects wrong passphrase or tampered ciphertext before creating profile.json", TestBootstrapRejectsTamperedOrWrongKeyAsync),
        ("P3-3. EncryptedSessionBootstrap never overwrites an existing valid profile.json", TestBootstrapSkipsExistingValidSessionAsync),
        ("P3-4. SecretRedactor scrubs Telegram Bot tokens and Authorization bearer secrets from logs", TestSecretRedactorAsync),
        ("P3-5. HeadlessPlayerController selects virtual audio sink, plays queue, and enforces single-advance guard", TestHeadlessPlayerControllerPlaybackAndAdvanceAsync),
        ("P3-6. Unified CloudHostApp serves /healthz and MiniApp static assets (/, /app.js, /styles.css) on one Kestrel port", TestUnifiedHttpHealthAndStaticAssetsAsync),
        ("P3-7. Unified CloudHostApp enforces genuine Telegram initData HMAC on /api/v1/state & /api/v1/action and blocks room mutations", TestMiniAppHmacAuthAndReadOnlyGuardAsync),
        ("P3-8. Unified WebSocket /ws supports welcome, auth, self-test, state subscribe, rooms.discover, and legacy loopback port", TestUnifiedWebSocketAndLegacyPortAsync),
        ("P3-9. Read-only Core REST endpoints (/api/v1/core/status & /rooms) enforce auth and expose zero credentials", TestCoreRestEndpointsAuthAndSanitizationAsync),
        ("P4-1. Telegram Bot /start, /status, /rooms, /findroom, and read-only room safeguard over mocked Telegram API + CDP", TestTelegramBotEndToEndPollingAndReadOnlyCommandsAsync),
        ("P4-2. Mini App transport, dynamic library discovery, seek/seekBack/seekForward, volume, and mute toggle", TestMiniAppTransportSeekMuteAndDynamicLibraryAsync),
        ("P4-3. Mini App queue management (queuePlay/Move/Remove/Clear, next/previous) and Admin/DJ/Listener role matrix", TestMiniAppQueueAndRoleAuthorizationMatrixAsync),
        ("P4-4. Mini App onlineSearch & onlineAdd (YouTube/Instagram/X), URL validation, and volume-persisted personal archive", TestMiniAppOnlineMediaAndArchivePersistenceAsync),
        ("P4-5. Mini App real-time WebSocket (/ws) Telegram initData HMAC auth, engine progress push, and live Clubhouse Core sync", TestMiniAppRealTimeWebSocketAndClubhouseCoreAsync),
        ("P4-6. Single active player instance lock rejects concurrent duplicate CloudHostApp on same volume and releases on stop", TestSingleInstanceVolumeLockAsync),
        ("P6-1. Telegram webhook configuration is opt-in via env/config and derives URL from PUBLIC_BASE_URL", TestTelegramWebhookConfigOptInAsync),
        ("P6-2. ClubWatcherService honors an instance-configured CDP port and probes it", TestClubWatcherConfiguredCdpPortAsync),
        ("P6-3. Telegram webhook route enforces secret/shape/running guards, handles callbacks and WS Mini App actions, and enables writes only when requested", TestTelegramWebhookWsAndWriteEnabledAsync)
    };

    private static Task TestBootstrapRoundTripAndSecureWipeAsync()
    {
        var tempRoot = CreateIsolatedTempDir("boot-rt");
        try
        {
            var configDir = Path.Combine(tempRoot, "config", "Clubdeck");
            var archivePath = Path.Combine(tempRoot, "seed.enc");
            var syntheticProfile = """{"userId":1234567,"deviceId":"DEV-SYNTH-01","token":"SYNTHETIC_DUMMY_TOKEN_ABC"}""";
            var syntheticPrefs = """{"audioInput":"clubdeck_player_mic"}""";
            var pass = "Phase3-Test-Passphrase-2026!";

            var bytes = EncryptedSessionBootstrap.CreateArchiveBytes(syntheticProfile, pass, syntheticPrefs);
            File.WriteAllBytes(archivePath, bytes);

            var res = EncryptedSessionBootstrap.TryInitializeVolume(
                clubdeckConfigDir: configDir,
                archiveFilePath: archivePath,
                archiveBase64: null,
                passphrase: pass,
                deleteArchiveFileOnSuccess: true);

            Assert(res.Status == BootstrapStatus.InitializedFromArchive, $"Expected InitializedFromArchive, got {res.Status}: {res.Message}");
            Assert(res.TemporaryMaterialRemoved, "Expected temporary archive file to be securely removed.");
            Assert(!File.Exists(archivePath), "Archive file still exists after wipe.");

            var profilePath = Path.Combine(configDir, "profile.json");
            var prefsPath = Path.Combine(configDir, "preferences.json");
            Assert(File.Exists(profilePath), "profile.json was not created.");
            Assert(File.Exists(prefsPath), "preferences.json was not created.");
            Assert(File.ReadAllText(profilePath) == syntheticProfile, "Restored profile.json content mismatch.");
            Assert(res.ProfileSha256Prefix == EncryptedSessionBootstrap.ComputeSha256Hex(syntheticProfile)[..12], "SHA-256 prefix mismatch.");

            if (OperatingSystem.IsLinux())
            {
                var mode = File.GetUnixFileMode(profilePath);
                var expected = UnixFileMode.UserRead | UnixFileMode.UserWrite;
                Assert(mode == expected, $"Expected Unix mode 600 ({expected}), got {mode}");

                var dirMode = File.GetUnixFileMode(configDir);
                var expectedDir = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;
                Assert(dirMode == expectedDir, $"Expected Unix dir mode 700 ({expectedDir}), got {dirMode}");
            }
        }
        finally
        {
            SafeDeleteDir(tempRoot);
        }
        return Task.CompletedTask;
    }

    private static Task TestBootstrapRejectsTamperedOrWrongKeyAsync()
    {
        var tempRoot = CreateIsolatedTempDir("boot-tamper");
        try
        {
            var configDir = Path.Combine(tempRoot, "config", "Clubdeck");
            var syntheticProfile = """{"userId":7654321,"token":"SYNTHETIC_TOKEN_XYZ"}""";
            var pass = "Correct-Passphrase-987654!";

            var bytes = EncryptedSessionBootstrap.CreateArchiveBytes(syntheticProfile, pass);

            // 1. Wrong passphrase
            var wrongRes = EncryptedSessionBootstrap.TryInitializeVolume(
                configDir, null, Convert.ToBase64String(bytes), "Wrong-Passphrase-000000!");
            Assert(wrongRes.Status == BootstrapStatus.Failed, "Expected failure on wrong passphrase.");
            Assert(!File.Exists(Path.Combine(configDir, "profile.json")), "profile.json must not exist after auth failure.");

            // 2. Tampered ciphertext byte
            var tampered = (byte[])bytes.Clone();
            tampered[^1] ^= 0xFF;
            var tamperRes = EncryptedSessionBootstrap.TryInitializeVolume(
                configDir, null, Convert.ToBase64String(tampered), pass);
            Assert(tamperRes.Status == BootstrapStatus.Failed, "Expected failure on tampered archive.");
            Assert(!File.Exists(Path.Combine(configDir, "profile.json")), "profile.json must not exist after integrity failure.");
        }
        finally
        {
            SafeDeleteDir(tempRoot);
        }
        return Task.CompletedTask;
    }

    private static Task TestBootstrapSkipsExistingValidSessionAsync()
    {
        var tempRoot = CreateIsolatedTempDir("boot-skip");
        try
        {
            var configDir = Path.Combine(tempRoot, "config", "Clubdeck");
            Directory.CreateDirectory(configDir);
            var existingProfile = """{"userId":1111,"token":"ORIGINAL_VALID_SESSION"}""";
            var profilePath = Path.Combine(configDir, "profile.json");
            File.WriteAllText(profilePath, existingProfile);

            var newProfile = """{"userId":2222,"token":"NEW_BOOTSTRAP_SESSION"}""";
            var pass = "Valid-Passphrase-123456!";
            var archiveB64 = Convert.ToBase64String(EncryptedSessionBootstrap.CreateArchiveBytes(newProfile, pass));

            var res = EncryptedSessionBootstrap.TryInitializeVolume(configDir, null, archiveB64, pass);
            Assert(res.Status == BootstrapStatus.SkippedExistingValidSession, $"Expected SkippedExistingValidSession, got {res.Status}");
            Assert(File.ReadAllText(profilePath) == existingProfile, "Existing valid profile.json was overwritten!");
        }
        finally
        {
            SafeDeleteDir(tempRoot);
        }
        return Task.CompletedTask;
    }

    private static Task TestSecretRedactorAsync()
    {
        var raw = "Error calling https://api.telegram.org/bot1234567890:AAFakeBotTokenValue_1234567890abcdef/getMe with Bearer SECRET_JWT_999";
        var safe = SecretRedactor.Sanitize(raw);
        Assert(!safe.Contains("AAFakeBotTokenValue", StringComparison.Ordinal), $"Bot token leaked: {safe}");
        Assert(!safe.Contains("SECRET_JWT_999", StringComparison.Ordinal), $"Bearer token leaked: {safe}");
        return Task.CompletedTask;
    }

    private static async Task TestHeadlessPlayerControllerPlaybackAndAdvanceAsync()
    {
        var tempRoot = CreateIsolatedTempDir("player-ctrl");
        try
        {
            await using var mockCdp = await MockCdpServer.StartAsync();
            await using var adapter = new ClubdeckCdpAdapter(new CdpAdapterOptions { Port = mockCdp.Port });
            var roomMgr = new Clubdeck.Linux.Core.Rooms.CdpRoomManager(adapter);
            using var engine = new FakePlaybackEngine();

            var opts = CreateTestOptions(tempRoot, GetFreeTcpPort(), mockCdp.Port);
            var track1 = Path.Combine(tempRoot, "tone1.wav");
            var track2 = Path.Combine(tempRoot, "tone2.wav");
            await File.WriteAllBytesAsync(track1, new byte[] { 0x52, 0x49, 0x46, 0x46 });
            await File.WriteAllBytesAsync(track2, new byte[] { 0x52, 0x49, 0x46, 0x46 });

            await using var player = new HeadlessPlayerController(opts, roomMgr, engine);
            var selectedSink = player.SelectPreferredOutputDevice();
            Assert(selectedSink == "clubdeck_player", $"Expected clubdeck_player sink, got {selectedSink}");

            player.EnqueueLocalFile(track1, "First Synthetic Tone");
            player.EnqueueLocalFile(track2, "Second Synthetic Tone");

            var identity = new TelegramWebAppIdentity(DummyAdminUserId, "Tester", "tester");
            var st1 = player.BuildMiniAppState(identity);
            Assert(st1.IsPlaying && st1.CurrentTitle == "First Synthetic Tone", $"Unexpected state: {st1.CurrentTitle}");
            Assert(st1.Queue.Count == 2 && st1.QueueIndex == 0, "Expected 2 items at index 0");

            // Simulate duplicate EndReached callbacks firing back-to-back; PlaybackAdvanceGuard must advance only once
            engine.SimulateEnded();
            engine.SimulateEnded();

            var st2 = player.BuildMiniAppState(identity);
            Assert(st2.QueueIndex == 1 && st2.CurrentTitle == "Second Synthetic Tone",
                $"Expected single advance to index 1, got index={st2.QueueIndex} title={st2.CurrentTitle}");
            Assert(engine.PlayFileCalls == 2, $"Expected exactly 2 PlayFile calls, got {engine.PlayFileCalls}");
        }
        finally
        {
            SafeDeleteDir(tempRoot);
        }
    }

    private static async Task TestUnifiedHttpHealthAndStaticAssetsAsync()
    {
        var tempRoot = CreateIsolatedTempDir("http-unified");
        try
        {
            await using var mockCdp = await MockCdpServer.StartAsync();
            mockCdp.EvaluationResponder = _ => new
            {
                readyState = "complete",
                authState = "authenticated",
                detail = "Authenticated UI active",
                hallwayRoomCount = 4,
                inActiveRoom = false,
                rafResponded = true,
                eventLoopLatencyMs = 2.1
            };

            var httpPort = GetFreeTcpPort();
            var opts = CreateTestOptions(tempRoot, httpPort, mockCdp.Port);
            using var engine = new FakePlaybackEngine();
            await using var app = CloudHostApp.Build(opts, customEngine: engine, explicitWsToken: DummyWsAccessToken);
            await app.StartAsync();

            try
            {
                using var http = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{httpPort}") };

                var healthResp = await http.GetAsync("/healthz");
                Assert(healthResp.StatusCode == HttpStatusCode.OK, $"Expected 200 on /healthz, got {healthResp.StatusCode}");
                using var healthDoc = JsonDocument.Parse(await healthResp.Content.ReadAsStringAsync());
                Assert(healthDoc.RootElement.GetProperty("status").GetString() == "ok", "Expected health status 'ok'");
                Assert(healthDoc.RootElement.EnumerateObject().Count() == 1,
                    "Public /healthz must expose only the status field and no runtime or Clubhouse details.");

                var indexResp = await http.GetAsync("/");
                Assert(indexResp.StatusCode == HttpStatusCode.OK, $"Expected 200 on /, got {indexResp.StatusCode}");
                var indexHtml = await indexResp.Content.ReadAsStringAsync();
                Assert(indexHtml.Contains("telegram-web-app.js", StringComparison.OrdinalIgnoreCase) ||
                       indexHtml.Contains("app.js", StringComparison.OrdinalIgnoreCase), "MiniApp index.html content unexpected.");

                var jsResp = await http.GetAsync("/app.js");
                Assert(jsResp.StatusCode == HttpStatusCode.OK, $"Expected 200 on /app.js, got {jsResp.StatusCode}");

                var cssResp = await http.GetAsync("/styles.css");
                Assert(cssResp.StatusCode == HttpStatusCode.OK, $"Expected 200 on /styles.css, got {cssResp.StatusCode}");
            }
            finally
            {
                await app.StopAsync();
            }
        }
        finally
        {
            SafeDeleteDir(tempRoot);
        }
    }

    private static async Task TestMiniAppHmacAuthAndReadOnlyGuardAsync()
    {
        var tempRoot = CreateIsolatedTempDir("miniapp-hmac");
        try
        {
            await using var mockCdp = await MockCdpServer.StartAsync();
            var httpPort = GetFreeTcpPort();
            var opts = CreateTestOptions(tempRoot, httpPort, mockCdp.Port);
            using var engine = new FakePlaybackEngine();
            await using var app = CloudHostApp.Build(opts, customEngine: engine, explicitWsToken: DummyWsAccessToken);
            await app.StartAsync();

            try
            {
                var ctrl = (HeadlessPlayerController)app.Services.GetService(typeof(HeadlessPlayerController))!;
                var wav = Path.Combine(tempRoot, "demo.wav");
                await File.WriteAllBytesAsync(wav, new byte[] { 1, 2, 3, 4 });
                ctrl.EnqueueLocalFile(wav, "HMAC Verified Track");

                using var http = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{httpPort}") };

                // 1. Missing X-Telegram-Init-Data -> 401
                var unauthResp = await http.GetAsync("/api/v1/state");
                Assert(unauthResp.StatusCode == HttpStatusCode.Unauthorized, $"Expected 401 without header, got {unauthResp.StatusCode}");

                // 2. Forged signature -> 401
                using (var forgedReq = new HttpRequestMessage(HttpMethod.Get, "/api/v1/state"))
                {
                    forgedReq.Headers.Add("X-Telegram-Init-Data",
                        "auth_date=1700000000&user=%7B%22id%22%3A900000001%7D&hash=" + new string('a', 64));
                    var forgedResp = await http.SendAsync(forgedReq);
                    Assert(forgedResp.StatusCode == HttpStatusCode.Unauthorized, $"Expected 401 for forged hash, got {forgedResp.StatusCode}");
                }

                // 3. Valid HMAC signature for unauthorized Telegram user -> 403 Forbidden
                var strangerInitData = CreateSignedTelegramInitData(DummyTestBotToken, DummyUnauthorizedUserId, "Stranger");
                using (var strangerReq = new HttpRequestMessage(HttpMethod.Get, "/api/v1/state"))
                {
                    strangerReq.Headers.Add("X-Telegram-Init-Data", strangerInitData);
                    var strangerResp = await http.SendAsync(strangerReq);
                    Assert(strangerResp.StatusCode == HttpStatusCode.Forbidden, $"Expected 403 for unauthorized user, got {strangerResp.StatusCode}");
                }

                // 4. Genuine HMAC signature for configured Admin -> 200 OK + volume/pause actions work
                var adminInitData = CreateSignedTelegramInitData(DummyTestBotToken, DummyAdminUserId, "AdminTester");
                using (var stateReq = new HttpRequestMessage(HttpMethod.Get, "/api/v1/state"))
                {
                    stateReq.Headers.Add("X-Telegram-Init-Data", adminInitData);
                    var stateResp = await http.SendAsync(stateReq);
                    Assert(stateResp.StatusCode == HttpStatusCode.OK, $"Expected 200 for valid admin HMAC, got {stateResp.StatusCode}");
                    using var doc = JsonDocument.Parse(await stateResp.Content.ReadAsStringAsync());
                    Assert(doc.RootElement.GetProperty("currentTitle").GetString() == "HMAC Verified Track", "Track title mismatch");
                    Assert(doc.RootElement.GetProperty("role").GetString() == "Admin", "Expected Admin role");
                }

                using (var volReq = new HttpRequestMessage(HttpMethod.Post, "/api/v1/action"))
                {
                    volReq.Headers.Add("X-Telegram-Init-Data", adminInitData);
                    volReq.Content = new StringContent("""{"action":"volume","volume":65}""", Encoding.UTF8, "application/json");
                    var volResp = await http.SendAsync(volReq);
                    Assert(volResp.StatusCode == HttpStatusCode.OK, $"Expected 200 on volume action, got {volResp.StatusCode}");
                    Assert(engine.Volume == 65, $"Expected engine volume 65, got {engine.Volume}");
                }

                // 5. Room-changing action clubhouseOpen must be rejected (400) in read-only mode
                using (var roomReq = new HttpRequestMessage(HttpMethod.Post, "/api/v1/action"))
                {
                    roomReq.Headers.Add("X-Telegram-Init-Data", adminInitData);
                    roomReq.Content = new StringContent("""{"action":"clubhouseOpen","roomUrl":"https://www.clubhouse.com/room/x"}""", Encoding.UTF8, "application/json");
                    var roomResp = await http.SendAsync(roomReq);
                    Assert(roomResp.StatusCode == HttpStatusCode.BadRequest, $"Expected 400 for disabled clubhouseOpen, got {roomResp.StatusCode}");
                }
            }
            finally
            {
                await app.StopAsync();
            }
        }
        finally
        {
            SafeDeleteDir(tempRoot);
        }
    }

    private static async Task TestUnifiedWebSocketAndLegacyPortAsync()
    {
        var tempRoot = CreateIsolatedTempDir("ws-unified");
        try
        {
            await using var mockCdp = await MockCdpServer.StartAsync();
            mockCdp.EvaluationResponder = expr =>
            {
                if (expr.Contains("rooms", StringComparison.Ordinal))
                {
                    return new
                    {
                        authState = "authenticated",
                        roomCount = 1,
                        rooms = new object[]
                        {
                            new { index = 0, title = "Cloud WS Test Room", topic = "Cloud WS Test Room", club = "DevOps", speakerCount = 2, listenerCount = 8, visibleAvatarCount = 2, isJoined = false, canJoin = true }
                        }
                    };
                }
                return new { authState = "authenticated", hallwayRoomCount = 1, presence = "none", inRoom = false };
            };

            var unifiedPort = GetFreeTcpPort();
            var legacyPort = GetFreeTcpPort();
            var opts = CreateTestOptions(tempRoot, unifiedPort, mockCdp.Port, enableLegacyWs: true, legacyWsPort: legacyPort);
            using var engine = new FakePlaybackEngine();
            await using var app = CloudHostApp.Build(opts, customEngine: engine, explicitWsToken: DummyWsAccessToken);
            await app.StartAsync();

            try
            {
                // Verify unified /ws on primary Kestrel port
                await VerifyWebSocketFlowAsync($"ws://127.0.0.1:{unifiedPort}/ws");

                // Verify optional local-dev legacy port compatibility
                await VerifyWebSocketFlowAsync($"ws://127.0.0.1:{legacyPort}/ws");
            }
            finally
            {
                await app.StopAsync();
            }
        }
        finally
        {
            SafeDeleteDir(tempRoot);
        }
    }

    private static async Task VerifyWebSocketFlowAsync(string wsUrl)
    {
        using var ws = new ClientWebSocket();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(8));
        // A bearer token in the URL must not authenticate the connection.
        await ws.ConnectAsync(new Uri($"{wsUrl}?token={Uri.EscapeDataString(DummyWsAccessToken)}"), cts.Token);

        // A successful WebSocket upgrade must not expose application data before authentication.
        using (var welcome = await ReceiveJsonAsync(ws, cts.Token))
        {
            Assert(welcome.RootElement.GetProperty("type").GetString() == "welcome", "Expected welcome frame");
            Assert(welcome.RootElement.GetProperty("role").GetString() == "viewer", "Expected unauthenticated viewer role");
        }

        await SendJsonAsync(ws, new { type = "subscribe", topics = new[] { "state", "room" } }, cts.Token);
        using (var blockedSubscribe = await ReceiveJsonAsync(ws, cts.Token))
        {
            Assert(blockedSubscribe.RootElement.GetProperty("type").GetString() == "auth.required",
                "Unauthenticated subscribe must be rejected before any state is sent.");
        }

        await SendJsonAsync(ws, new { type = "command", requestId = "anonymous", action = "rooms.discover" }, cts.Token);
        using (var blockedCommand = await ReceiveJsonAsync(ws, cts.Token))
        {
            Assert(blockedCommand.RootElement.GetProperty("type").GetString() == "auth.required",
                "Unauthenticated room discovery must be rejected.");
        }

        await SendJsonAsync(ws, new { type = "self-test", nonce = "anonymous" }, cts.Token);
        using (var blockedSelfTest = await ReceiveJsonAsync(ws, cts.Token))
        {
            Assert(blockedSelfTest.RootElement.GetProperty("type").GetString() == "auth.required",
                "Unauthenticated self-test must be rejected.");
        }

        // Authenticate with the configured test-only bearer token.
        await SendJsonAsync(ws, new { type = "auth", token = DummyWsAccessToken }, cts.Token);
        using (var authOk = await ReceiveJsonAsync(ws, cts.Token))
        {
            Assert(authOk.RootElement.GetProperty("type").GetString() == "auth.ok", "Expected auth.ok");
            Assert(authOk.RootElement.GetProperty("role").GetString() == "admin", "Expected admin role");
        }

        await SendJsonAsync(ws, new { type = "subscribe", topics = new[] { "state", "room" } }, cts.Token);
        using (var sub = await ReceiveJsonAsync(ws, cts.Token))
        {
            Assert(sub.RootElement.GetProperty("type").GetString() == "subscribed", "Expected subscribed after auth");
        }
        using (var initialState = await ReceiveJsonAsync(ws, cts.Token))
        {
            Assert(initialState.RootElement.GetProperty("type").GetString() == "state",
                "Expected initial state only after authentication");
        }

        await SendJsonAsync(ws, new { type = "self-test", nonce = "n-42" }, cts.Token);
        string eventId;
        using (var stEvt = await ReceiveJsonAsync(ws, cts.Token))
        {
            Assert(stEvt.RootElement.GetProperty("type").GetString() == "self-test.event", "Expected self-test.event");
            eventId = stEvt.RootElement.GetProperty("eventId").GetString()!;
        }
        await SendJsonAsync(ws, new { type = "ack", eventId }, cts.Token);
        using (var stOk = await ReceiveJsonAsync(ws, cts.Token))
        {
            Assert(stOk.RootElement.GetProperty("type").GetString() == "self-test.ok", "Expected self-test.ok");
            Assert(stOk.RootElement.GetProperty("ackConfirmed").GetBoolean(), "Expected ackConfirmed=true");
        }

        await SendJsonAsync(ws, new { type = "command", requestId = "r1", action = "player.pause" }, cts.Token);
        var gotPauseResult = false;
        for (var i = 0; i < 12 && !gotPauseResult; i++)
        {
            using var frame = await ReceiveJsonAsync(ws, cts.Token);
            // State broadcasts can race ahead of the command acknowledgement.
            if (frame.RootElement.GetProperty("type").GetString() != "command.result" ||
                frame.RootElement.GetProperty("requestId").GetString() != "r1")
                continue;

            Assert(frame.RootElement.GetProperty("ok").GetBoolean(), "Authenticated admin should be able to pause player.");
            gotPauseResult = true;
        }
        Assert(gotPauseResult, "No command.result received for player.pause.");

        // Room writes remain disabled unless explicitly enabled, even for an authenticated admin.
        await SendJsonAsync(ws, new { type = "command", requestId = "r3", action = "room.join" }, cts.Token);
        var gotJoinResult = false;
        for (var i = 0; i < 12 && !gotJoinResult; i++)
        {
            using var frame = await ReceiveJsonAsync(ws, cts.Token);
            if (frame.RootElement.GetProperty("type").GetString() != "command.result" ||
                frame.RootElement.GetProperty("requestId").GetString() != "r3")
                continue;

            var resObj = frame.RootElement.GetProperty("result");
            Assert(!resObj.GetProperty("ok").GetBoolean(), "Expected room.join result ok=false");
            Assert(resObj.GetProperty("code").GetString() == Clubdeck.Linux.Core.Rooms.CdpRoomManager.WriteDisabledCode,
                "Expected WRITE_DISABLED_READONLY_PHASE code");
            gotJoinResult = true;
        }
        Assert(gotJoinResult, "No command.result received for room.join.");

        await ws.CloseAsync(WebSocketCloseStatus.NormalClosure, "done", cts.Token);
    }

    private static async Task TestCoreRestEndpointsAuthAndSanitizationAsync()
    {
        var tempRoot = CreateIsolatedTempDir("core-rest");
        try
        {
            await using var mockCdp = await MockCdpServer.StartAsync();
            mockCdp.EvaluationResponder = _ => new
            {
                readyState = "complete",
                authState = "authenticated",
                hallwayRoomCount = 2,
                roomCount = 2,
                rooms = new object[]
                {
                    new { index = 0, title = "Room Alpha", topic = "Room Alpha", club = "Club A", speakerCount = 3, listenerCount = 10, visibleAvatarCount = 3, isJoined = false, canJoin = true }
                }
            };

            var httpPort = GetFreeTcpPort();
            var opts = CreateTestOptions(tempRoot, httpPort, mockCdp.Port);
            using var engine = new FakePlaybackEngine();
            await using var app = CloudHostApp.Build(opts, customEngine: engine, explicitWsToken: DummyWsAccessToken);
            await app.StartAsync();

            try
            {
                var ctrl = app.Services.GetRequiredService<HeadlessPlayerController>();
                const long listenerUserId = 900000003L;
                const long unapprovedUserId = 900000099L;
                ctrl.SetUserRole(listenerUserId, TelegramRole.Listener);

                using var http = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{httpPort}") };

                // Unauthenticated -> 401
                var r401 = await http.GetAsync("/api/v1/core/status");
                Assert(r401.StatusCode == HttpStatusCode.Unauthorized, "Expected 401 on unauthenticated /api/v1/core/status");

                // Authenticated with Bearer token -> 200 and URL secrets from MockCdpServer target are redacted
                http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", DummyWsAccessToken);
                var statusResp = await http.GetAsync("/api/v1/core/status");
                Assert(statusResp.StatusCode == HttpStatusCode.OK, $"Expected 200, got {statusResp.StatusCode}");
                var statusJson = await statusResp.Content.ReadAsStringAsync();
                Assert(!statusJson.Contains("SHOULD_REDACT", StringComparison.Ordinal), "Query secret leaked in /api/v1/core/status!");
                Assert(!statusJson.Contains("hashSecret", StringComparison.Ordinal), "Fragment secret leaked in /api/v1/core/status!");
                Assert(statusJson.Contains("\"writeOperationsEnabled\":false", StringComparison.OrdinalIgnoreCase), "Expected writeOperationsEnabled:false");

                var roomsResp = await http.GetAsync("/api/v1/core/rooms");
                Assert(roomsResp.StatusCode == HttpStatusCode.OK, $"Expected 200 on /api/v1/core/rooms, got {roomsResp.StatusCode}");
                var roomsJson = await roomsResp.Content.ReadAsStringAsync();
                Assert(roomsJson.Contains("Room Alpha", StringComparison.Ordinal), "Expected Room Alpha in /api/v1/core/rooms");

                // A valid Telegram signature without an explicit allowlist role is not authorization.
                http.DefaultRequestHeaders.Authorization = null;
                http.DefaultRequestHeaders.Add("X-Telegram-Init-Data",
                    CreateSignedTelegramInitData(DummyTestBotToken, unapprovedUserId, "Unapproved"));
                var unapprovedResp = await http.GetAsync("/api/v1/core/status");
                Assert(unapprovedResp.StatusCode == HttpStatusCode.Unauthorized,
                    "Signed but unapproved Telegram user must not access Core status.");
                http.DefaultRequestHeaders.Remove("X-Telegram-Init-Data");

                // An explicitly authorized Listener may read Core status and rooms.
                http.DefaultRequestHeaders.Add("X-Telegram-Init-Data",
                    CreateSignedTelegramInitData(DummyTestBotToken, listenerUserId, "Listener"));
                var listenerStatus = await http.GetAsync("/api/v1/core/status");
                Assert(listenerStatus.StatusCode == HttpStatusCode.OK,
                    "Authorized Listener should be able to read Core status.");
                var listenerRooms = await http.GetAsync("/api/v1/core/rooms");
                Assert(listenerRooms.StatusCode == HttpStatusCode.OK,
                    "Authorized Listener should be able to read Core rooms.");

                // The Telegram verification endpoint can trigger a message to the Admin chat: Admin only.
                using var verifyReq = new HttpRequestMessage(HttpMethod.Post, "/api/v1/core/bot-readonly-verify")
                {
                    Content = new StringContent("""{"command":"/status","deliverToTelegram":false}""", Encoding.UTF8, "application/json")
                };
                using var verifyResp = await http.SendAsync(verifyReq);
                Assert(verifyResp.StatusCode == HttpStatusCode.Forbidden,
                    "Authorized non-Admin user must not invoke bot-readonly-verify.");
            }
            finally
            {
                await app.StopAsync();
            }
        }
        finally
        {
            SafeDeleteDir(tempRoot);
        }
    }

    private static async Task TestTelegramBotEndToEndPollingAndReadOnlyCommandsAsync()
    {
        var tempRoot = CreateIsolatedTempDir("tg-bot-p4");
        try
        {
            await using var mockCdp = await MockCdpServer.StartAsync();
            mockCdp.EvaluationResponder = expr =>
            {
                if (expr.Contains("rooms", StringComparison.Ordinal))
                {
                    return new
                    {
                        authState = "authenticated",
                        roomCount = 2,
                        rooms = new object[]
                        {
                            new { index = 0, title = "Mafia Night", topic = "Mafia Night", club = "The Game Arena", speakerCount = 8, listenerCount = 25, visibleAvatarCount = 5, isJoined = false, canJoin = true },
                            new { index = 1, title = "Linux Systems Architecture", topic = "Linux Systems Architecture", club = "Engineering Club", speakerCount = 4, listenerCount = 19, visibleAvatarCount = 4, isJoined = false, canJoin = true }
                        }
                    };
                }
                return new
                {
                    readyState = "complete",
                    authState = "authenticated",
                    hallwayRoomCount = 2,
                    inRoom = false,
                    onStage = false,
                    rafResponded = true,
                    eventLoopLatencyMs = 3.2
                };
            };

            // Local loopback mock Telegram Bot API server verifying getMe, deleteWebhook, getUpdates, and sendMessage
            var sentReplies = new System.Collections.Concurrent.ConcurrentQueue<(long ChatId, string Text)>();
            var deliveredBatch = 0;

            var tgBuilder = Microsoft.AspNetCore.Builder.WebApplication.CreateBuilder();
            tgBuilder.Logging.ClearProviders();
            tgBuilder.WebHost.UseKestrel(o => o.Listen(IPAddress.Loopback, 0));
            await using var tgApp = tgBuilder.Build();

            tgApp.MapGet("/bot{token}/getMe", () => Microsoft.AspNetCore.Http.Results.Json(new
            {
                ok = true,
                result = new { id = 1000000001L, is_bot = true, first_name = "MockClubdeckBot", username = "mock_cd_bot" }
            }));
            tgApp.MapGet("/bot{token}/deleteWebhook", () => Microsoft.AspNetCore.Http.Results.Json(new { ok = true, result = true }));
            tgApp.MapGet("/bot{token}/getUpdates", async (Microsoft.AspNetCore.Http.HttpContext ctx) =>
            {
                if (Interlocked.Exchange(ref deliveredBatch, 1) == 0)
                {
                    // Deliver 5 real private-chat updates where userId (DummyAdminUserId) != chatId (777000111)
                    // to prove (userId, chatId) parameter order is exact!
                    return Microsoft.AspNetCore.Http.Results.Json(new
                    {
                        ok = true,
                        result = new object[]
                        {
                            MakePrivateTextUpdate(101, DummyAdminUserId, 777000111L, "/start@mock_cd_bot"),
                            MakePrivateTextUpdate(102, DummyAdminUserId, 777000111L, "/status"),
                            MakePrivateTextUpdate(103, DummyAdminUserId, 777000111L, "/rooms"),
                            MakePrivateTextUpdate(104, DummyAdminUserId, 777000111L, "/findroom Linux"),
                            MakePrivateTextUpdate(105, DummyAdminUserId, 777000111L, "/joinroom #1")
                        }
                    });
                }

                try { await Task.Delay(300, ctx.RequestAborted); } catch { }
                return Microsoft.AspNetCore.Http.Results.Json(new { ok = true, result = Array.Empty<object>() });
            });
            tgApp.MapPost("/bot{token}/sendMessage", async (Microsoft.AspNetCore.Http.HttpContext ctx) =>
            {
                using var bodyDoc = await JsonDocument.ParseAsync(ctx.Request.Body, cancellationToken: ctx.RequestAborted);
                var cid = bodyDoc.RootElement.GetProperty("chat_id").GetInt64();
                var txt = bodyDoc.RootElement.GetProperty("text").GetString() ?? "";
                sentReplies.Enqueue((cid, txt));
                return Microsoft.AspNetCore.Http.Results.Json(new { ok = true, result = new { message_id = sentReplies.Count } });
            });

            await tgApp.StartAsync();
            var tgAddr = tgApp.Services
                .GetRequiredService<Microsoft.AspNetCore.Hosting.Server.IServer>()
                .Features.Get<Microsoft.AspNetCore.Hosting.Server.Features.IServerAddressesFeature>()!
                .Addresses.First();

            var httpPort = GetFreeTcpPort();
            var baseOpts = CreateTestOptions(tempRoot, httpPort, mockCdp.Port);
            var opts = new CloudHostOptions
            {
                BindAddress = baseOpts.BindAddress,
                Port = baseOpts.Port,
                DataRoot = baseOpts.DataRoot,
                RuntimeDir = baseOpts.RuntimeDir,
                MiniAppWebRoot = baseOpts.MiniAppWebRoot,
                PublicBaseUrl = baseOpts.PublicBaseUrl,
                TelegramApiBaseUrl = tgAddr,
                TelegramBotToken = DummyTestBotToken,
                TelegramAdminUserId = DummyAdminUserId,
                AutoStartTelegramBot = true,
                CdpPort = mockCdp.Port,
                PreferredAudioSinkName = "clubdeck_player"
            };

            using var engine = new FakePlaybackEngine();
            await using var app = CloudHostApp.Build(opts, customEngine: engine, explicitWsToken: DummyWsAccessToken);
            await app.StartAsync();

            try
            {
                var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(6);
                while (sentReplies.Count < 5 && DateTime.UtcNow < deadline)
                {
                    await Task.Delay(100);
                }

                Assert(sentReplies.Count == 5, $"Expected 5 bot replies, got {sentReplies.Count}");
                var list = sentReplies.ToArray();

                // Verify every reply went to chatId=777000111 (not userId=900000001!)
                foreach (var (cid, _) in list)
                {
                    Assert(cid == 777000111L, $"Expected reply on chatId 777000111, got {cid}");
                }

                Assert(list[0].Text.Contains("Role: Admin", StringComparison.Ordinal) &&
                       list[0].Text.Contains("/status", StringComparison.Ordinal) &&
                       list[0].Text.Contains("/rooms", StringComparison.Ordinal),
                    $"Unexpected /start reply: {list[0].Text}");

                Assert(list[1].Text.Contains("CDP: Online", StringComparison.Ordinal) &&
                       list[1].Text.Contains("Auth: Authenticated", StringComparison.Ordinal) &&
                       list[1].Text.Contains("Sink=clubdeck_player", StringComparison.Ordinal) &&
                       list[1].Text.Contains("DISABLED", StringComparison.Ordinal),
                    $"Unexpected /status reply: {list[1].Text}");

                Assert(list[2].Text.Contains("Hallway (2 rooms):", StringComparison.Ordinal) &&
                       list[2].Text.Contains("Mafia Night", StringComparison.Ordinal) &&
                       list[2].Text.Contains("Linux Systems Architecture", StringComparison.Ordinal),
                    $"Unexpected /rooms reply: {list[2].Text}");

                Assert(list[3].Text.Contains("Found 1 matching room(s):", StringComparison.Ordinal) &&
                       list[3].Text.Contains("Linux Systems Architecture", StringComparison.Ordinal),
                    $"Unexpected /findroom reply: {list[3].Text}");

                Assert(list[4].Text.Contains("disabled in read-only cloud mode", StringComparison.OrdinalIgnoreCase),
                    $"Unexpected /joinroom safeguard reply: {list[4].Text}");
            }
            finally
            {
                await app.StopAsync();
                await tgApp.StopAsync();
            }
        }
        finally
        {
            SafeDeleteDir(tempRoot);
        }
    }

    private static object MakePrivateTextUpdate(long updateId, long fromUserId, long chatId, string text) => new
    {
        update_id = updateId,
        message = new
        {
            message_id = updateId,
            from = new { id = fromUserId, is_bot = false, first_name = "Tester" },
            chat = new { id = chatId, type = "private" },
            date = DateTimeOffset.UtcNow.ToUnixTimeSeconds(),
            text
        }
    };

    private static async Task TestMiniAppTransportSeekMuteAndDynamicLibraryAsync()
    {
        var tempRoot = CreateIsolatedTempDir("miniapp-transport");
        try
        {
            await using var mockCdp = await MockCdpServer.StartAsync();
            var httpPort = GetFreeTcpPort();
            var opts = CreateTestOptions(tempRoot, httpPort, mockCdp.Port);
            using var engine = new FakePlaybackEngine();
            await using var app = CloudHostApp.Build(opts, customEngine: engine, explicitWsToken: DummyWsAccessToken);
            await app.StartAsync();

            try
            {
                // Drop two audio files into LocalAudio AFTER startup to verify dynamic library discovery without restart
                var localDir = Path.Combine(opts.PlayerDataDir, "LocalAudio");
                Directory.CreateDirectory(localDir);
                await File.WriteAllBytesAsync(Path.Combine(localDir, "01-intro.wav"), new byte[] { 1, 2, 3, 4 });
                await File.WriteAllBytesAsync(Path.Combine(localDir, "02-outro.mp3"), new byte[] { 1, 2, 3, 4 });

                using var http = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{httpPort}") };
                var adminInit = CreateSignedTelegramInitData(DummyTestBotToken, DummyAdminUserId, "Admin");
                http.DefaultRequestHeaders.Add("X-Telegram-Init-Data", adminInit);

                // 1. Dynamic library discovery
                using (var stDoc = JsonDocument.Parse(await http.GetStringAsync("/api/v1/state")))
                {
                    var lib = stDoc.RootElement.GetProperty("library");
                    Assert(lib.GetArrayLength() == 2, $"Expected 2 dynamic library tracks, got {lib.GetArrayLength()}");
                    Assert(lib[0].GetProperty("title").GetString() == "01-intro", "Expected 01-intro first");
                }

                // 2. libraryPlay
                using (var doc = await PostActionAsync(http, new { action = "libraryPlay", source = "local", index = 0 }))
                {
                    Assert(doc.RootElement.GetProperty("isPlaying").GetBoolean(), "Expected isPlaying=true after libraryPlay");
                    Assert(doc.RootElement.GetProperty("currentTitle").GetString() == "01-intro", "Expected 01-intro playing");
                    Assert(doc.RootElement.GetProperty("selectedAudioSink").GetString() == "clubdeck_player", "Expected clubdeck_player sink");
                }

                // 3. seek -> 0.50 (60s of 120s), seekForward (+10s -> 70s), seekBack (-10s -> 60s)
                using (var doc = await PostActionAsync(http, new { action = "seek", position = 0.5 }))
                {
                    var sec = doc.RootElement.GetProperty("currentTimeSeconds").GetInt64();
                    Assert(sec is >= 59 and <= 61, $"Expected ~60s after seek 0.5, got {sec}");
                }
                using (var doc = await PostActionAsync(http, new { action = "seekForward" }))
                {
                    var sec = doc.RootElement.GetProperty("currentTimeSeconds").GetInt64();
                    Assert(sec is >= 69 and <= 71, $"Expected ~70s after seekForward, got {sec}");
                }
                using (var doc = await PostActionAsync(http, new { action = "seekBack" }))
                {
                    var sec = doc.RootElement.GetProperty("currentTimeSeconds").GetInt64();
                    Assert(sec is >= 59 and <= 61, $"Expected ~60s after seekBack, got {sec}");
                }

                // 4. mute toggle + volume
                using (var doc = await PostActionAsync(http, new { action = "mute" }))
                {
                    Assert(doc.RootElement.GetProperty("isMuted").GetBoolean() && engine.IsMuted, "Expected isMuted=true");
                }
                using (var doc = await PostActionAsync(http, new { action = "mute" }))
                {
                    Assert(!doc.RootElement.GetProperty("isMuted").GetBoolean() && !engine.IsMuted, "Expected isMuted=false");
                }
                using (var doc = await PostActionAsync(http, new { action = "volume", volume = 42 }))
                {
                    Assert(doc.RootElement.GetProperty("volume").GetInt32() == 42 && engine.Volume == 42, "Expected volume=42");
                }

                // 5. pause -> stop -> play recovery
                using (var doc = await PostActionAsync(http, new { action = "pause" }))
                {
                    Assert(!doc.RootElement.GetProperty("isPlaying").GetBoolean(), "Expected paused");
                }
                using (var doc = await PostActionAsync(http, new { action = "stop" }))
                {
                    Assert(!doc.RootElement.GetProperty("isPlaying").GetBoolean(), "Expected stopped");
                }
                using (var doc = await PostActionAsync(http, new { action = "play" }))
                {
                    Assert(doc.RootElement.GetProperty("isPlaying").GetBoolean(), "Expected play after stop to resume");
                }
            }
            finally
            {
                await app.StopAsync();
            }
        }
        finally
        {
            SafeDeleteDir(tempRoot);
        }
    }

    private static async Task TestMiniAppQueueAndRoleAuthorizationMatrixAsync()
    {
        var tempRoot = CreateIsolatedTempDir("miniapp-roles");
        try
        {
            await using var mockCdp = await MockCdpServer.StartAsync();
            var httpPort = GetFreeTcpPort();
            var opts = CreateTestOptions(tempRoot, httpPort, mockCdp.Port);
            using var engine = new FakePlaybackEngine();
            await using var app = CloudHostApp.Build(opts, customEngine: engine, explicitWsToken: DummyWsAccessToken);
            await app.StartAsync();

            try
            {
                var ctrl = (HeadlessPlayerController)app.Services.GetService(typeof(HeadlessPlayerController))!;
                const long djUserId = 900000002L;
                const long listenerUserId = 900000003L;
                ctrl.SetUserRole(djUserId, TelegramRole.Dj);
                ctrl.SetUserRole(listenerUserId, TelegramRole.Listener);

                for (var i = 1; i <= 3; i++)
                {
                    var f = Path.Combine(tempRoot, $"q{i}.wav");
                    await File.WriteAllBytesAsync(f, new byte[] { 1, 2, 3 });
                    ctrl.EnqueueLocalFile(f, $"Track {i}");
                }

                // DJ can control queuePlay, next, previous, queueMove, queueRemove, but NOT queueClear (403)
                using var djHttp = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{httpPort}") };
                djHttp.DefaultRequestHeaders.Add("X-Telegram-Init-Data", CreateSignedTelegramInitData(DummyTestBotToken, djUserId, "DJ"));

                using (var doc = await PostActionAsync(djHttp, new { action = "queuePlay", index = 1 }))
                {
                    Assert(doc.RootElement.GetProperty("currentTitle").GetString() == "Track 2", "Expected Track 2");
                }
                using (var doc = await PostActionAsync(djHttp, new { action = "next" }))
                {
                    Assert(doc.RootElement.GetProperty("currentTitle").GetString() == "Track 3", "Expected Track 3 on next");
                }
                using (var doc = await PostActionAsync(djHttp, new { action = "previous" }))
                {
                    Assert(doc.RootElement.GetProperty("currentTitle").GetString() == "Track 2", "Expected Track 2 on previous");
                }
                using (var doc = await PostActionAsync(djHttp, new { action = "queueMove", fromIndex = 2, toIndex = 0 }))
                {
                    var q = doc.RootElement.GetProperty("queue");
                    Assert(q[0].GetProperty("title").GetString() == "Track 3", "Expected Track 3 moved to index 0");
                    Assert(doc.RootElement.GetProperty("queueIndex").GetInt32() == 2, "Expected active Track 2 index shifted to 2");
                }
                using (var doc = await PostActionAsync(djHttp, new { action = "queueRemove", index = 0 }))
                {
                    Assert(doc.RootElement.GetProperty("queue").GetArrayLength() == 2, "Expected 2 tracks after queueRemove");
                }

                var djClearResp = await djHttp.PostAsync("/api/v1/action",
                    new StringContent("""{"action":"queueClear"}""", Encoding.UTF8, "application/json"));
                Assert(djClearResp.StatusCode == HttpStatusCode.Forbidden, $"Expected 403 when DJ calls queueClear, got {djClearResp.StatusCode}");

                // Listener can read state (with hidden library) and refresh Clubhouse rooms, but gets 403 on mutations
                using var listenerHttp = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{httpPort}") };
                listenerHttp.DefaultRequestHeaders.Add("X-Telegram-Init-Data", CreateSignedTelegramInitData(DummyTestBotToken, listenerUserId, "Listener"));

                using (var lState = JsonDocument.Parse(await listenerHttp.GetStringAsync("/api/v1/state")))
                {
                    Assert(lState.RootElement.GetProperty("role").GetString() == "Listener", "Expected Listener role");
                    Assert(lState.RootElement.GetProperty("library").GetArrayLength() == 0, "Listener must not see local library");
                }
                var listenerPauseResp = await listenerHttp.PostAsync("/api/v1/action",
                    new StringContent("""{"action":"pause"}""", Encoding.UTF8, "application/json"));
                Assert(listenerPauseResp.StatusCode == HttpStatusCode.Forbidden, "Expected 403 when Listener calls pause");

                var listenerRefreshResp = await listenerHttp.PostAsync("/api/v1/action",
                    new StringContent("""{"action":"clubhouseRefresh"}""", Encoding.UTF8, "application/json"));
                Assert(listenerRefreshResp.StatusCode == HttpStatusCode.OK, "Listener should be allowed read-only clubhouseRefresh");

                // Admin CAN call queueClear -> empties queue and stops engine
                using var adminHttp = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{httpPort}") };
                adminHttp.DefaultRequestHeaders.Add("X-Telegram-Init-Data", CreateSignedTelegramInitData(DummyTestBotToken, DummyAdminUserId, "Admin"));
                using (var doc = await PostActionAsync(adminHttp, new { action = "queueClear" }))
                {
                    Assert(doc.RootElement.GetProperty("queue").GetArrayLength() == 0, "Expected empty queue after Admin queueClear");
                    Assert(!doc.RootElement.GetProperty("isPlaying").GetBoolean(), "Expected stopped after queueClear");
                }
            }
            finally
            {
                await app.StopAsync();
            }
        }
        finally
        {
            SafeDeleteDir(tempRoot);
        }
    }

    private static async Task TestMiniAppOnlineMediaAndArchivePersistenceAsync()
    {
        var tempRoot = CreateIsolatedTempDir("miniapp-online");
        try
        {
            await using var mockCdp = await MockCdpServer.StartAsync();
            var resolver = new FakeOnlineMediaResolver();

            var httpPort1 = GetFreeTcpPort();
            var opts1 = CreateTestOptions(tempRoot, httpPort1, mockCdp.Port);
            using var engine1 = new FakePlaybackEngine();
            await using (var app1 = CloudHostApp.Build(opts1, customEngine: engine1, explicitWsToken: DummyWsAccessToken, customOnlineResolver: resolver))
            {
                await app1.StartAsync();
                try
                {
                    using var http = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{httpPort1}") };
                    http.DefaultRequestHeaders.Add("X-Telegram-Init-Data", CreateSignedTelegramInitData(DummyTestBotToken, DummyAdminUserId, "Admin"));

                    // 1. onlineSearch
                    using (var doc = await PostActionAsync(http, new { action = "onlineSearch", query = "ambient synth" }))
                    {
                        Assert(doc.RootElement.GetProperty("queue").GetArrayLength() == 1, "Expected 1 track from onlineSearch");
                        Assert(doc.RootElement.GetProperty("currentTitle").GetString() == "Search: ambient synth", "Title mismatch");
                    }

                    // 2. onlineAdd for YouTube, Instagram, and X
                    await PostActionAsync(http, new { action = "onlineAdd", url = "https://www.youtube.com/watch?v=dQw4w9WgXcQ" });
                    await PostActionAsync(http, new { action = "onlineAdd", url = "https://www.instagram.com/reel/C12345/" });
                    using (var doc = await PostActionAsync(http, new { action = "onlineAdd", url = "https://x.com/user/status/999" }))
                    {
                        Assert(doc.RootElement.GetProperty("queue").GetArrayLength() == 4, "Expected 4 online tracks in queue");
                        var arch = doc.RootElement.GetProperty("archive");
                        Assert(arch.GetArrayLength() == 4, $"Expected 4 archive entries, got {arch.GetArrayLength()}");
                        Assert(arch[0].GetProperty("platform").GetString() == "X", "Expected latest archive platform X");
                        Assert(arch[1].GetProperty("platform").GetString() == "Instagram", "Expected Instagram platform");
                    }

                    // 3. Unsupported domain rejected with 400
                    var badResp = await http.PostAsync("/api/v1/action",
                        new StringContent("""{"action":"onlineAdd","url":"https://evil.example.com/track.mp3"}""", Encoding.UTF8, "application/json"));
                    Assert(badResp.StatusCode == HttpStatusCode.BadRequest, "Expected 400 for unsupported online domain");
                }
                finally
                {
                    await app1.StopAsync();
                }
            }

            // 4. Restart a second CloudHostApp instance on the same DataRoot -> verify personal archive persisted on volume!
            var httpPort2 = GetFreeTcpPort();
            var opts2 = CreateTestOptions(tempRoot, httpPort2, mockCdp.Port);
            using var engine2 = new FakePlaybackEngine();
            await using (var app2 = CloudHostApp.Build(opts2, customEngine: engine2, explicitWsToken: DummyWsAccessToken, customOnlineResolver: resolver))
            {
                await app2.StartAsync();
                try
                {
                    using var http2 = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{httpPort2}") };
                    http2.DefaultRequestHeaders.Add("X-Telegram-Init-Data", CreateSignedTelegramInitData(DummyTestBotToken, DummyAdminUserId, "Admin"));
                    using var stDoc = JsonDocument.Parse(await http2.GetStringAsync("/api/v1/state"));
                    Assert(stDoc.RootElement.GetProperty("archive").GetArrayLength() == 4, "Personal archive did not persist across restart!");
                }
                finally
                {
                    await app2.StopAsync();
                }
            }
        }
        finally
        {
            SafeDeleteDir(tempRoot);
        }
    }

    private static async Task TestMiniAppRealTimeWebSocketAndClubhouseCoreAsync()
    {
        var tempRoot = CreateIsolatedTempDir("miniapp-ws-rt");
        try
        {
            await using var mockCdp = await MockCdpServer.StartAsync();
            mockCdp.EvaluationResponder = expr =>
            {
                if (expr.Contains("rooms", StringComparison.Ordinal))
                {
                    return new
                    {
                        authState = "authenticated",
                        roomCount = 2,
                        rooms = new object[]
                        {
                            new { index = 0, title = "Live Audio Desk", topic = "Live Audio Desk", club = "Cloud Club", speakerCount = 5, listenerCount = 44, visibleAvatarCount = 5, isJoined = false, canJoin = true },
                            new { index = 1, title = "Mini App Sync", topic = "Mini App Sync", club = "Systems", speakerCount = 2, listenerCount = 12, visibleAvatarCount = 2, isJoined = false, canJoin = true }
                        }
                    };
                }
                return new
                {
                    readyState = "complete",
                    authState = "authenticated",
                    hallwayRoomCount = 2,
                    inRoom = false,
                    onStage = false,
                    rafResponded = true,
                    eventLoopLatencyMs = 2.0
                };
            };

            var httpPort = GetFreeTcpPort();
            var opts = CreateTestOptions(tempRoot, httpPort, mockCdp.Port);
            using var engine = new FakePlaybackEngine();
            await using var app = CloudHostApp.Build(opts, customEngine: engine, explicitWsToken: DummyWsAccessToken);
            await app.StartAsync();

            try
            {
                var localDir = Path.Combine(opts.PlayerDataDir, "LocalAudio");
                Directory.CreateDirectory(localDir);
                await File.WriteAllBytesAsync(Path.Combine(localDir, "ws-live.wav"), new byte[] { 1, 2, 3 });

                const long revocableUserId = 900000004L;
                var player = app.Services.GetRequiredService<HeadlessPlayerController>();
                player.SetUserRole(revocableUserId, TelegramRole.Admin);
                var adminInit = CreateSignedTelegramInitData(DummyTestBotToken, revocableUserId, "AdminWS");

                using var ws = new ClientWebSocket();
                using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
                await ws.ConnectAsync(new Uri($"ws://127.0.0.1:{httpPort}/ws"), cts.Token);

                using (var welcome = await ReceiveJsonAsync(ws, cts.Token))
                {
                    Assert(welcome.RootElement.GetProperty("type").GetString() == "welcome", "Expected welcome");
                }

                // Authenticate WebSocket using genuine Telegram Mini App initData HMAC (just like MiniApp/app.js)
                await SendJsonAsync(ws, new { type = "auth", initData = adminInit }, cts.Token);
                using (var authOk = await ReceiveJsonAsync(ws, cts.Token))
                {
                    Assert(authOk.RootElement.GetProperty("type").GetString() == "auth.ok", "Expected auth.ok for MiniApp initData");
                    Assert(authOk.RootElement.GetProperty("role").GetString() == "admin", "Expected admin WS role");
                    Assert(authOk.RootElement.GetProperty("appRole").GetString() == "Admin", "Expected Admin appRole");
                }

                await SendJsonAsync(ws, new { type = "subscribe", topics = new[] { "state", "room" } }, cts.Token);
                using (var sub = await ReceiveJsonAsync(ws, cts.Token))
                {
                    Assert(sub.RootElement.GetProperty("type").GetString() == "subscribed", "Expected subscribed");
                }
                using (var initSnap = await ReceiveJsonAsync(ws, cts.Token))
                {
                    Assert(initSnap.RootElement.GetProperty("type").GetString() == "state", "Expected initial state frame");
                }

                // Trigger libraryPlay + clubhouseRefresh over HTTP -> WebSocket must receive real-time state updates with live track & Hallway rooms!
                using var http = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{httpPort}") };
                http.DefaultRequestHeaders.Add("X-Telegram-Init-Data", adminInit);
                await PostActionAsync(http, new { action = "libraryPlay", source = "local", index = 0 });

                // Also simulate native engine progress tick -> must push another real-time state frame!
                engine.Position = 0.25f;
                engine.SimulateProgressChanged();

                var sawLiveTrackAndProgress = false;
                for (var i = 0; i < 6 && !sawLiveTrackAndProgress; i++)
                {
                    using var evt = await ReceiveJsonAsync(ws, cts.Token);
                    if (evt.RootElement.GetProperty("type").GetString() == "state" &&
                        evt.RootElement.TryGetProperty("payload", out var p))
                    {
                        var title = p.GetProperty("currentTitle").GetString();
                        var sec = p.GetProperty("currentTimeSeconds").GetInt64();
                        var ch = p.GetProperty("clubhouse");
                        if (title == "ws-live" && sec >= 29 && ch.GetProperty("hallwayRoomCount").GetInt32() == 2)
                        {
                            sawLiveTrackAndProgress = true;
                        }
                    }
                }
                Assert(sawLiveTrackAndProgress, "Did not receive real-time WebSocket state update with engine progress and live Clubhouse Hallway!");

                // Revoking the Telegram role must invalidate the already-open socket immediately.
                player.SetUserRole(revocableUserId, null);
                await SendJsonAsync(ws, new { type = "ping" }, cts.Token);
                using (var revoked = await ReceiveJsonAsync(ws, cts.Token))
                {
                    Assert(revoked.RootElement.GetProperty("type").GetString() == "auth.revoked",
                        "A Telegram WebSocket must be rejected immediately after its role is revoked.");
                }

                var hub = app.Services.GetRequiredService<UnifiedWebSocketHub>();
                await hub.BroadcastTopicAsync("state", "state", new { secret = "must-not-be-delivered" });
                await SendJsonAsync(ws, new { type = "ping" }, cts.Token);
                using (var blocked = await ReceiveJsonAsync(ws, cts.Token))
                {
                    Assert(blocked.RootElement.GetProperty("type").GetString() == "auth.required",
                        "A revoked WebSocket must remain unauthenticated and unsubscribed.");
                }

                await ws.CloseAsync(WebSocketCloseStatus.NormalClosure, "done", cts.Token);
            }
            finally
            {
                await app.StopAsync();
            }
        }
        finally
        {
            SafeDeleteDir(tempRoot);
        }
    }

    private static async Task TestSingleInstanceVolumeLockAsync()
    {
        var tempRoot = CreateIsolatedTempDir("single-lock");
        try
        {
            await using var mockCdp = await MockCdpServer.StartAsync();
            var opts1 = CreateTestOptions(tempRoot, GetFreeTcpPort(), mockCdp.Port);
            var opts2 = CreateTestOptions(tempRoot, GetFreeTcpPort(), mockCdp.Port);

            using var eng1 = new FakePlaybackEngine();
            using var eng2 = new FakePlaybackEngine();
            await using var app1 = CloudHostApp.Build(opts1, customEngine: eng1, explicitWsToken: DummyWsAccessToken);
            await app1.StartAsync();

            try
            {
                var duplicateBlocked = false;
                await using var app2 = CloudHostApp.Build(opts2, customEngine: eng2, explicitWsToken: DummyWsAccessToken);
                try
                {
                    await app2.StartAsync();
                }
                catch (InvalidOperationException ex) when (ex.Message.Contains("exclusive lock", StringComparison.OrdinalIgnoreCase))
                {
                    duplicateBlocked = true;
                }
                Assert(duplicateBlocked, "Expected second CloudHostApp on same DataRoot to be rejected by exclusive lock!");
            }
            finally
            {
                await app1.StopAsync();
            }

            // After app1 stops, lock must release cleanly so a restarted instance can start
            using var eng3 = new FakePlaybackEngine();
            await using var app3 = CloudHostApp.Build(CreateTestOptions(tempRoot, GetFreeTcpPort(), mockCdp.Port), customEngine: eng3, explicitWsToken: DummyWsAccessToken);
            await app3.StartAsync();
            await app3.StopAsync();
        }
        finally
        {
            SafeDeleteDir(tempRoot);
        }
    }

    private static Task TestTelegramWebhookConfigOptInAsync()
    {
        var names = new[]
        {
            "CDMP_PORT", "PORT", "CDMP_DATA_DIR", "PUBLIC_BASE_URL", "RAILWAY_PUBLIC_DOMAIN",
            "CDMP_TELEGRAM_WEBHOOK_URL", "CDMP_TELEGRAM_WEBHOOK_ENABLED", "CDMP_TELEGRAM_WEBHOOK_SECRET",
            "CDMP_TELEGRAM_WEBHOOK_PATH", "CDMP_ENABLE_ROOM_WRITES"
        };
        var saved = names.ToDictionary(n => n, n => Environment.GetEnvironmentVariable(n));
        var savedData = saved["CDMP_DATA_DIR"];
        try
        {
            foreach (var n in names) Environment.SetEnvironmentVariable(n, null);
            Environment.SetEnvironmentVariable("CDMP_PORT", "8787");
            Environment.SetEnvironmentVariable("CDMP_DATA_DIR", Path.Combine(Path.GetTempPath(), "cdmp-p6-config"));
            Environment.SetEnvironmentVariable("PUBLIC_BASE_URL", "https://cloud.example.test/");
            var def = CloudHostOptions.FromEnvironment();
            Assert(def.ResolveTelegramWebhookUrl() is null, "Default polling mode must not resolve a webhook URL.");
            Assert(!def.EnableRoomWrites && !def.EnableTelegramWebhook, "Defaults must be read-only and polling.");

            Environment.SetEnvironmentVariable("CDMP_TELEGRAM_WEBHOOK_ENABLED", "true");
            Environment.SetEnvironmentVariable("CDMP_TELEGRAM_WEBHOOK_PATH", "hooks/telegram/");
            var derived = CloudHostOptions.FromEnvironment();
            Assert(derived.ResolveTelegramWebhookUrl() == "https://cloud.example.test/hooks/telegram",
                $"Unexpected derived webhook URL: {derived.ResolveTelegramWebhookUrl()}");
            Assert(derived.ResolveTelegramWebhookPath() == "/hooks/telegram", $"Unexpected webhook path: {derived.ResolveTelegramWebhookPath()}");

            Environment.SetEnvironmentVariable("CDMP_TELEGRAM_WEBHOOK_URL", "https://explicit.example.test/tg");
            var explicitOpts = CloudHostOptions.FromEnvironment();
            Assert(explicitOpts.ResolveTelegramWebhookUrl() == "https://explicit.example.test/tg", "Explicit webhook URL should win.");

            Environment.SetEnvironmentVariable("CDMP_TELEGRAM_WEBHOOK_URL", "not-a-url");
            var threw = false;
            try { _ = CloudHostOptions.FromEnvironment().ResolveTelegramWebhookUrl(); }
            catch (InvalidOperationException) { threw = true; }
            Assert(threw, "Malformed explicit webhook URL must throw.");

            Environment.SetEnvironmentVariable("CDMP_ENABLE_ROOM_WRITES", "true");
            Assert(CloudHostOptions.FromEnvironment().EnableRoomWrites, "Explicit CDMP_ENABLE_ROOM_WRITES=true must opt in.");
            return Task.CompletedTask;
        }
        finally
        {
            foreach (var kv in saved) Environment.SetEnvironmentVariable(kv.Key, kv.Value);
        }
    }

    private static async Task TestClubWatcherConfiguredCdpPortAsync()
    {
        await using var mockCdp = await MockCdpServer.StartAsync();
        using var watcher = new ClubWatcherService(mockCdp.Port);
        Assert(watcher.CdpPort == mockCdp.Port, $"Expected watcher CdpPort={mockCdp.Port}, got {watcher.CdpPort}");
        Assert(await watcher.IsDebugPortReachableAsync(), "Expected configured mock CDP port to be reachable.");

        var closedPort = GetFreeTcpPort();
        using var unreachable = new ClubWatcherService(closedPort);
        Assert(!await unreachable.IsDebugPortReachableAsync(), "Expected closed port to be unreachable.");
    }

    private static async Task TestTelegramWebhookWsAndWriteEnabledAsync()
    {
        var tempRoot = CreateIsolatedTempDir("tg-webhook-p6");
        try
        {
            await using var mockCdp = await MockCdpServer.StartAsync();
            mockCdp.EvaluationResponder = expr =>
            {
                if (expr.Contains("rooms", StringComparison.Ordinal))
                {
                    return new
                    {
                        authState = "authenticated",
                        roomCount = 1,
                        rooms = new object[]
                        {
                            new { index = 0, title = "Webhook Test Room", topic = "Webhook Test Room", club = "Cloud Club", speakerCount = 2, listenerCount = 8, visibleAvatarCount = 2, isJoined = false, canJoin = true }
                        }
                    };
                }
                return new
                {
                    readyState = "complete",
                    authState = "authenticated",
                    hallwayRoomCount = 1,
                    inRoom = false,
                    onStage = false,
                    rafResponded = true,
                    eventLoopLatencyMs = 1.5
                };
            };

            var sent = new System.Collections.Concurrent.ConcurrentQueue<(long ChatId, string Text)>();
            string? setWebhookBody = null;
            var callbackAnswers = 0;

            var tgBuilder = Microsoft.AspNetCore.Builder.WebApplication.CreateBuilder();
            tgBuilder.Logging.ClearProviders();
            tgBuilder.WebHost.UseKestrel(o => o.Listen(IPAddress.Loopback, 0));
            await using var tgApp = tgBuilder.Build();
            tgApp.MapGet("/bot{token}/getMe", () => Microsoft.AspNetCore.Http.Results.Json(new
            {
                ok = true,
                result = new { id = 1000000001L, is_bot = true, first_name = "MockWebhookBot", username = "mock_webhook_bot" }
            }));
            tgApp.MapPost("/bot{token}/setWebhook", async (Microsoft.AspNetCore.Http.HttpContext ctx) =>
            {
                using var reader = new StreamReader(ctx.Request.Body, Encoding.UTF8);
                setWebhookBody = await reader.ReadToEndAsync();
                return Microsoft.AspNetCore.Http.Results.Json(new { ok = true, result = true });
            });
            tgApp.MapPost("/bot{token}/setChatMenuButton", () => Microsoft.AspNetCore.Http.Results.Json(new { ok = true, result = true }));
            tgApp.MapPost("/bot{token}/answerCallbackQuery", () =>
            {
                Interlocked.Increment(ref callbackAnswers);
                return Microsoft.AspNetCore.Http.Results.Json(new { ok = true, result = true });
            });
            tgApp.MapGet("/bot{token}/deleteWebhook", () => Microsoft.AspNetCore.Http.Results.Json(new { ok = true, result = true }));
            tgApp.MapPost("/bot{token}/sendMessage", async (Microsoft.AspNetCore.Http.HttpContext ctx) =>
            {
                using var doc = await JsonDocument.ParseAsync(ctx.Request.Body, cancellationToken: ctx.RequestAborted);
                var chatId = doc.RootElement.GetProperty("chat_id").GetInt64();
                var text = doc.RootElement.GetProperty("text").GetString() ?? "";
                sent.Enqueue((chatId, text));
                return Microsoft.AspNetCore.Http.Results.Json(new { ok = true, result = new { message_id = sent.Count } });
            });

            await tgApp.StartAsync();
            var tgAddr = tgApp.Services
                .GetRequiredService<Microsoft.AspNetCore.Hosting.Server.IServer>()
                .Features.Get<Microsoft.AspNetCore.Hosting.Server.Features.IServerAddressesFeature>()!
                .Addresses.First();

            var httpPort = GetFreeTcpPort();
            var baseOpts = CreateTestOptions(tempRoot, httpPort, mockCdp.Port);
            var opts = new CloudHostOptions
            {
                BindAddress = baseOpts.BindAddress,
                Port = baseOpts.Port,
                DataRoot = baseOpts.DataRoot,
                RuntimeDir = baseOpts.RuntimeDir,
                MiniAppWebRoot = baseOpts.MiniAppWebRoot,
                PublicBaseUrl = "https://cloud.example.test",
                TelegramApiBaseUrl = tgAddr,
                TelegramBotToken = DummyTestBotToken,
                TelegramAdminUserId = DummyAdminUserId,
                AutoStartTelegramBot = true,
                TelegramWebhookUrl = "https://cloud.example.test/telegram/webhook",
                TelegramWebhookSecret = "p6-webhook-secret",
                EnableRoomWrites = true,
                CdpPort = mockCdp.Port,
                PreferredAudioSinkName = "clubdeck_player"
            };

            using var engine = new FakePlaybackEngine();
            await using var app = CloudHostApp.Build(opts, customEngine: engine, explicitWsToken: DummyWsAccessToken);
            await app.StartAsync();
            try
            {
                var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(8);
                while (setWebhookBody is null && DateTime.UtcNow < deadline) await Task.Delay(50);
                Assert(setWebhookBody is not null, "Webhook mode did not call Telegram setWebhook.");

                using (var hookDoc = JsonDocument.Parse(setWebhookBody!))
                {
                    var root = hookDoc.RootElement;
                    Assert(root.GetProperty("url").GetString() == "https://cloud.example.test/telegram/webhook", "Unexpected setWebhook url.");
                    Assert(root.GetProperty("secret_token").GetString() == "p6-webhook-secret", "Expected secret_token to be registered.");
                    var updates = root.GetProperty("allowed_updates").EnumerateArray().Select(x => x.GetString()).ToArray();
                    Assert(updates.Contains("message") && updates.Contains("callback_query"), "Expected message and callback_query allowed updates.");
                }

                using var http = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{httpPort}") };
                var validUpdate = JsonSerializer.Serialize(MakePrivateTextUpdate(10, DummyAdminUserId, 555000111L, "/whoami"));

                async Task<HttpStatusCode> PostHookAsync(string? secret, string body)
                {
                    using var req = new HttpRequestMessage(HttpMethod.Post, "/telegram/webhook")
                    {
                        Content = new StringContent(body, Encoding.UTF8, "application/json")
                    };
                    if (secret is not null) req.Headers.TryAddWithoutValidation("X-Telegram-Bot-Api-Secret-Token", secret);
                    using var resp = await http.SendAsync(req);
                    return resp.StatusCode;
                }

                Assert(await PostHookAsync(null, validUpdate) == HttpStatusCode.Unauthorized, "Missing webhook secret must be 401.");
                Assert(await PostHookAsync("wrong-secret", validUpdate) == HttpStatusCode.Unauthorized, "Wrong webhook secret must be 401.");
                Assert(await PostHookAsync("p6-webhook-secret", "{not-json") == HttpStatusCode.BadRequest, "Malformed JSON must be 400.");
                Assert(await PostHookAsync("p6-webhook-secret", "{\"hello\":1}") == HttpStatusCode.BadRequest, "Invalid update shape must be 400.");
                Assert(await PostHookAsync("p6-webhook-secret", validUpdate) == HttpStatusCode.OK, "Valid webhook update must be 200.");

                deadline = DateTime.UtcNow + TimeSpan.FromSeconds(5);
                while (DateTime.UtcNow < deadline && !sent.Any(x => x.ChatId == 555000111L && x.Text.Contains("Access: Admin", StringComparison.Ordinal)))
                    await Task.Delay(50);
                Assert(sent.Any(x => x.ChatId == 555000111L && x.Text.Contains("Access: Admin", StringComparison.Ordinal)),
                    "Webhook /whoami reply was not delivered to chat.");

                var callbackUpdate = JsonSerializer.Serialize(new
                {
                    update_id = 11,
                    callback_query = new
                    {
                        id = "cb-1",
                        from = new { id = DummyAdminUserId, is_bot = false, first_name = "Tester" },
                        message = new
                        {
                            message_id = 42,
                            chat = new { id = 555000111L, type = "private" },
                            date = DateTimeOffset.UtcNow.ToUnixTimeSeconds(),
                            text = "menu"
                        },
                        data = "view:menu"
                    }
                });
                Assert(await PostHookAsync("p6-webhook-secret", callbackUpdate) == HttpStatusCode.OK, "Valid callback webhook must be 200.");
                deadline = DateTime.UtcNow + TimeSpan.FromSeconds(5);
                while (DateTime.UtcNow < deadline && !sent.Any(x => x.ChatId == 555000111L && x.Text.Contains("Choose an action:", StringComparison.Ordinal)))
                    await Task.Delay(50);
                Assert(sent.Any(x => x.ChatId == 555000111L && x.Text.Contains("Choose an action:", StringComparison.Ordinal)),
                    "Webhook callback menu was not delivered.");
                Assert(callbackAnswers >= 1, "Expected answerCallbackQuery to be called.");

                // Authenticated admin WebSocket can execute Mini App actions and receives broadcast state.
                using var ws = new ClientWebSocket();
                using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
                await ws.ConnectAsync(new Uri($"ws://127.0.0.1:{httpPort}/ws"), cts.Token);
                using (var welcome = await ReceiveJsonAsync(ws, cts.Token))
                    Assert(welcome.RootElement.GetProperty("type").GetString() == "welcome", "Expected WS welcome.");
                await SendJsonAsync(ws, new { type = "auth", token = DummyWsAccessToken }, cts.Token);
                using (var authOk = await ReceiveJsonAsync(ws, cts.Token))
                {
                    Assert(authOk.RootElement.GetProperty("type").GetString() == "auth.ok", "Expected WS auth.ok.");
                    Assert(authOk.RootElement.GetProperty("appRole").GetString() == "Admin", "Expected Admin appRole for access token.");
                }
                await SendJsonAsync(ws, new { type = "subscribe", topics = new[] { "state", "room" } }, cts.Token);
                using (var subscribed = await ReceiveJsonAsync(ws, cts.Token))
                    Assert(subscribed.RootElement.GetProperty("type").GetString() == "subscribed", "Expected WS subscribed.");
                using (var initialState = await ReceiveJsonAsync(ws, cts.Token))
                    Assert(initialState.RootElement.GetProperty("type").GetString() == "state", "Expected initial WS state.");

                await SendJsonAsync(ws, new { type = "command", requestId = "m1", action = "mute" }, cts.Token);
                var gotResult = false;
                var gotBroadcast = false;
                for (var i = 0; i < 8 && (!gotResult || !gotBroadcast); i++)
                {
                    using var frame = await ReceiveJsonAsync(ws, cts.Token);
                    var type = frame.RootElement.GetProperty("type").GetString();
                    if (type == "command.result" && frame.RootElement.GetProperty("requestId").GetString() == "m1")
                    {
                        Assert(frame.RootElement.GetProperty("ok").GetBoolean(), "Expected admin WS mute ok=true.");
                        var res = frame.RootElement.GetProperty("result");
                        Assert(res.GetProperty("isMuted").GetBoolean() && engine.IsMuted, "Expected WS Mini App mute result and engine state.");
                        gotResult = true;
                    }
                    else if (type == "state" && frame.RootElement.TryGetProperty("payload", out var p) &&
                             p.TryGetProperty("isMuted", out var muted) && muted.GetBoolean())
                    {
                        gotBroadcast = true;
                    }
                }
                Assert(gotResult && gotBroadcast, $"Expected WS command result and state broadcast (result={gotResult}, broadcast={gotBroadcast}).");

                await SendJsonAsync(ws, new { type = "command", requestId = "w1", action = "clubhouseCancel" }, cts.Token);
                var gotCancel = false;
                for (var i = 0; i < 8 && !gotCancel; i++)
                {
                    using var frame = await ReceiveJsonAsync(ws, cts.Token);
                    if (frame.RootElement.GetProperty("type").GetString() == "command.result" &&
                        frame.RootElement.GetProperty("requestId").GetString() == "w1")
                    {
                        Assert(frame.RootElement.GetProperty("ok").GetBoolean(), "Expected admin WS clubhouseCancel ok=true when writes enabled.");
                        Assert(frame.RootElement.GetProperty("result").TryGetProperty("clubhouse", out _), "Expected Mini App state DTO result.");
                        gotCancel = true;
                    }
                }
                Assert(gotCancel, "No command.result received for WS clubhouseCancel.");
                await ws.CloseAsync(WebSocketCloseStatus.NormalClosure, "done", cts.Token);

                // HTTP write-enabled guard reflects EnableRoomWrites and executes clubhouseCancel.
                using var coreReq = new HttpRequestMessage(HttpMethod.Get, "/api/v1/core/status");
                coreReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", DummyWsAccessToken);
                using (var coreResp = await http.SendAsync(coreReq))
                {
                    Assert(coreResp.StatusCode == HttpStatusCode.OK, "Expected authorized core status 200.");
                    using var coreDoc = JsonDocument.Parse(await coreResp.Content.ReadAsStringAsync());
                    Assert(coreDoc.RootElement.GetProperty("writeOperationsEnabled").GetBoolean(), "Expected writeOperationsEnabled=true when opted in.");
                }

                var adminInit = CreateSignedTelegramInitData(DummyTestBotToken, DummyAdminUserId, "Admin");
                using (var actionReq = new HttpRequestMessage(HttpMethod.Post, "/api/v1/action"))
                {
                    actionReq.Headers.TryAddWithoutValidation("X-Telegram-Init-Data", adminInit);
                    actionReq.Content = new StringContent("{\"action\":\"clubhouseCancel\"}", Encoding.UTF8, "application/json");
                    using var actionResp = await http.SendAsync(actionReq);
                    Assert(actionResp.StatusCode == HttpStatusCode.OK, $"Expected write-enabled clubhouseCancel 200, got {actionResp.StatusCode}.");
                }

                // Stop the bot: a valid webhook call must report 503 rather than process or 200.
                var player = app.Services.GetRequiredService<HeadlessPlayerController>();
                await player.StopTelegramBotAsync();
                Assert(await PostHookAsync("p6-webhook-secret", validUpdate) == HttpStatusCode.ServiceUnavailable,
                    "Stopped webhook bot must return 503.");
            }
            finally
            {
                await app.StopAsync();
                await tgApp.StopAsync();
            }
        }
        finally
        {
            SafeDeleteDir(tempRoot);
        }
    }

    private static async Task<JsonDocument> PostActionAsync(HttpClient http, object payload)
    {
        var resp = await http.PostAsync("/api/v1/action",
            new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json"));
        var body = await resp.Content.ReadAsStringAsync();
        Assert(resp.StatusCode == HttpStatusCode.OK, $"Expected 200 for {JsonSerializer.Serialize(payload)}, got {resp.StatusCode}: {body}");
        return JsonDocument.Parse(body);
    }

    private static CloudHostOptions CreateTestOptions(
        string tempRoot,
        int httpPort,
        int cdpPort,
        bool enableLegacyWs = false,
        int legacyWsPort = 0)
    {
        var repoMiniApp = Path.GetFullPath(Path.Combine(
            AppContext.BaseDirectory, "..", "..", "..", "..", "..", "src", "Clubdeck.Cloud.Host", "MiniApp"));

        return new CloudHostOptions
        {
            BindAddress = "127.0.0.1",
            Port = httpPort,
            EnableLegacyWsLoopbackPort = enableLegacyWs,
            LegacyWsPort = legacyWsPort,
            DataRoot = Path.Combine(tempRoot, "data"),
            RuntimeDir = Path.Combine(tempRoot, "runtime"),
            MiniAppWebRoot = Directory.Exists(repoMiniApp) ? repoMiniApp : null,
            PublicBaseUrl = $"http://127.0.0.1:{httpPort}",
            TelegramBotToken = DummyTestBotToken,
            TelegramAdminUserId = DummyAdminUserId,
            AutoStartTelegramBot = false,
            ManagePulseAudio = false,
            ManageXvfb = false,
            ManageClubdeck = false,
            CdpPort = cdpPort,
            PreferredAudioSinkName = "clubdeck_player",
            RoomPollInterval = TimeSpan.FromSeconds(30)
        };
    }

    private static string CreateSignedTelegramInitData(string botToken, long userId, string firstName)
    {
        var authDate = DateTimeOffset.UtcNow.ToUnixTimeSeconds().ToString();
        var userJson = JsonSerializer.Serialize(new { id = userId, first_name = firstName, username = "phase3_test" });
        var checkString = $"auth_date={authDate}\nquery_id=AAEAAAE\nuser={userJson}";

        var secretKey = HMACSHA256.HashData(
            Encoding.UTF8.GetBytes("WebAppData"),
            Encoding.UTF8.GetBytes(botToken));
        var hashHex = Convert.ToHexString(HMACSHA256.HashData(secretKey, Encoding.UTF8.GetBytes(checkString))).ToLowerInvariant();

        return $"query_id=AAEAAAE&user={Uri.EscapeDataString(userJson)}&auth_date={authDate}&hash={hashHex}";
    }

    private static async Task SendJsonAsync(ClientWebSocket ws, object payload, CancellationToken ct)
    {
        var bytes = JsonSerializer.SerializeToUtf8Bytes(payload);
        await ws.SendAsync(new ArraySegment<byte>(bytes), WebSocketMessageType.Text, true, ct);
    }

    private static async Task<JsonDocument> ReceiveJsonAsync(ClientWebSocket ws, CancellationToken ct)
    {
        var buf = new byte[16 * 1024];
        using var ms = new MemoryStream();
        WebSocketReceiveResult res;
        do
        {
            res = await ws.ReceiveAsync(new ArraySegment<byte>(buf), ct);
            ms.Write(buf, 0, res.Count);
        }
        while (!res.EndOfMessage);
        return JsonDocument.Parse(ms.ToArray());
    }

    private static int GetFreeTcpPort()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        return ((IPEndPoint)listener.LocalEndpoint).Port;
    }

    private static string CreateIsolatedTempDir(string prefix)
    {
        var path = Path.Combine(Path.GetTempPath(), $"cdmp-p3test-{prefix}-{Guid.NewGuid():N}");
        Directory.CreateDirectory(path);
        return path;
    }

    private static void SafeDeleteDir(string path)
    {
        try { if (Directory.Exists(path)) Directory.Delete(path, recursive: true); } catch { }
    }

    private static void Assert(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }

    private sealed class FakePlaybackEngine : IMediaPlaybackEngine
    {
        public string EngineName => "FakeHeadlessEngine";
        public bool IsHealthy => true;
        public bool IsPlaying { get; private set; }
        public bool IsMuted { get; set; }
        public int Volume { get; set; } = 100;
        public float Position { get; set; }
        public long LengthMs => 120_000;
        public string? SelectedOutputDeviceId { get; private set; }
        public int PlayFileCalls { get; private set; }

        public event EventHandler? PlaybackEnded;
        public event EventHandler<string>? PlaybackFailed;
        public event EventHandler? PlaybackStateChanged;

        public IReadOnlyList<AudioOutputDeviceOption> GetOutputDevices() => new[]
        {
            new AudioOutputDeviceOption("System Default", "default"),
            new AudioOutputDeviceOption("ClubdeckPlayer Virtual Sink", "clubdeck_player")
        };

        public void SetOutputDevice(string deviceIdentifier) => SelectedOutputDeviceId = deviceIdentifier;

        public void PlayFile(string path)
        {
            PlayFileCalls++;
            IsPlaying = true;
            Position = 0f;
            PlaybackStateChanged?.Invoke(this, EventArgs.Empty);
        }

        public void PlayStream(string streamUrl)
        {
            IsPlaying = true;
            Position = 0f;
            PlaybackStateChanged?.Invoke(this, EventArgs.Empty);
        }

        public void Play() { IsPlaying = true; PlaybackStateChanged?.Invoke(this, EventArgs.Empty); }
        public void Pause() { IsPlaying = false; PlaybackStateChanged?.Invoke(this, EventArgs.Empty); }
        public void Stop() { IsPlaying = false; Position = 0f; PlaybackStateChanged?.Invoke(this, EventArgs.Empty); }
        public void SimulateEnded() => PlaybackEnded?.Invoke(this, EventArgs.Empty);
        public void SimulateFailed(string err) => PlaybackFailed?.Invoke(this, err);
        public void SimulateProgressChanged() => PlaybackStateChanged?.Invoke(this, EventArgs.Empty);
        public void Dispose() { IsPlaying = false; }
    }

    private sealed class FakeOnlineMediaResolver : IOnlineMediaResolver
    {
        public Task<OnlineMediaResult> ResolveUrlAsync(string url, CancellationToken ct = default)
        {
            return Task.FromResult(new OnlineMediaResult(
                Title: "Resolved: " + new Uri(url).Host,
                StreamUrl: "https://cdn.example.test/audio.m4a",
                SourceUrl: url,
                WebpageUrl: url,
                Kind: MediaKind.Audio,
                Duration: TimeSpan.FromSeconds(180)));
        }

        public Task<OnlineMediaResult> SearchAsync(string query, CancellationToken ct = default)
        {
            var page = "https://www.youtube.com/watch?v=synth001";
            return Task.FromResult(new OnlineMediaResult(
                Title: "Search: " + query,
                StreamUrl: "https://cdn.example.test/search.m4a",
                SourceUrl: "ytsearch1:" + query,
                WebpageUrl: page,
                Kind: MediaKind.Audio,
                Duration: TimeSpan.FromSeconds(200)));
        }
    }
}
