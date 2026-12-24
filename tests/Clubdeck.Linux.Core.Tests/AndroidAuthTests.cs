using System.Collections.Concurrent;
using System.Net;
using System.Text;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using System.Text.Json;
using System.Text.Json.Nodes;
using Clubdeck.Cloud.Host;
using Clubdeck.Cloud.Host.Logging;
using Clubdeck.Linux.Core.AndroidAuth;
using Clubdeck.Linux.Core.Bootstrap;

namespace Clubdeck.Linux.Core.Tests;

/// <summary>
/// Mocked-HTTP coverage for the Clubhouse Android phone sign-in protocol and the resulting
/// Clubdeck profile.json. No test in this class makes a real Clubhouse API call.
/// </summary>
internal static class AndroidAuthTests
{
    private const string TestToken = "SYNTHETIC_ANDROID_AUTH_TOKEN_DO_NOT_USE_0001";
    private const string TestBaseUrl = "https://clubhouse.example.test/api/";
    private const string FixedDeviceId = "11111111-1111-4111-8111-111111111111";
    private const string FixedSessionId = "11111111-2222-4333-8444-555555555555";

    private const string CompleteResponseJson = """
        {
          "success": true,
          "is_verified": true,
          "user_profile": {
            "user_id": 42424242,
            "name": "Test User",
            "username": "testuser",
            "photo_url": "https://example.test/photo.jpg"
          },
          "auth_token": "SYNTHETIC_ANDROID_AUTH_TOKEN_DO_NOT_USE_0001",
          "is_onboarding": false,
          "feature_flags": ["flag-a", "flag-b"],
          "next_sequence": 7,
          "session_id": "phone-session-complete-1"
        }
        """;

    public static IReadOnlyList<(string Name, Func<Task> Body)> All => new (string, Func<Task>)[]
    {
        ("P5-1. Android start_phone_number_auth sends captured CH-* headers/JSON and parses the SMS response", TestStartAuthRequestAndResponseAsync),
        ("P5-2. Android complete_phone_number_auth sends the code/phone and parses auth_token + user_profile", TestCompleteAuthRequestAndResponseAsync),
        ("P5-3. Android login rejects malformed phone numbers or codes before any HTTP call", TestInputValidationAsync),
        ("P5-4. Android login surfaces Clubhouse error_message/error_code/attempts without leaking response bodies", TestServerErrorHandlingAsync),
        ("P5-5. Android session builds a valid Clubdeck profile.json (template-safe) and round-trips encrypted bootstrap", TestProfileFactoryAndBootstrapCompatibilityAsync),
        ("P5-6. Android auth state store persists device identity/pending login with mode 600", TestAndroidAuthStateStoreAsync),
        ("P5-7. SecretRedactor scrubs Clubhouse 'Token' authorization and JSON auth_token values; session ToString hides the token", TestTokenRedactionAsync),
        ("P5-8. complete_password_auth sends the exact APK password/phone/attestation fields and parses CompleteAuthResponse", TestPasswordAuthRequestAndResponseAsync),
        ("P5-9. Password errors do not leak the password/token/raw body and invalid input is rejected before HTTP", TestPasswordAuthErrorAndValidationAsync),
        ("P5-10. CLI rejects passwords and SMS codes in argv and never echoes them", TestCliRejectsCommandLineSecretsAsync),
        ("P5-11. CLI password login follows start_phone_number_auth -> complete_password_auth, writes only to --test-root, and protects existing profiles", TestCliPasswordLoginIsolatedEndToEndAsync),
        ("P5-12. --where resolves isolated profile/state paths and malformed templates are rejected instead of silently defaulted", TestCliWhereAndTemplateValidationAsync),
        ("P5-13. Pending SMS login expires after the TTL, is cleaned up, and --android-login-cancel clears it", TestPendingLoginExpiryAndCancelAsync),
        ("P5-14. CLI follows APK next_sequence routing: non-password route sends no password; failed password retry reuses pending without another start", TestPasswordCliRouteAndRetryAsync),
        ("P5-15. SMS fallback CLI one-shot still works end-to-end (start -> hidden/stdin code -> complete_phone_number_auth -> profile)", TestCliSmsFallbackEndToEndAsync),
        ("P5-16. start_phone_number_auth server errors (HTTP 200 success=false and HTTP 401) abort before pending/password, preserve ordinary 'Token verification' wording, and show HTTP status", TestStartErrorDiagnosticsAndNoPendingAsync)
    };

    private static async Task TestStartAuthRequestAndResponseAsync()
    {
        const string startJson = """
            {
              "is_blocked": false,
              "num_digits": 6,
              "use_flashcall": false,
              "flags": ["sms", "email"],
              "session_id": "phone-session-start-1",
              "email": "testuser@example.test",
              "next_sequence": 165,
              "is_low_sms_deliverability_country": false
            }
            """;

        var handler = new MockHttpHandler(_ => JsonResponse(HttpStatusCode.OK, startJson));
        var device = CreateDevice();
        using var http = new HttpClient(handler);
        using var client = new ClubhouseAndroidAuthClient(device, TestBaseUrl, http);

        var result = await client.StartPhoneNumberAuthAsync("+1 (555) 010-9999", forceSms: true);

        Assert(handler.Requests.Count == 1, $"Expected 1 request, got {handler.Requests.Count}");
        var req = handler.Requests[0];
        Assert(req.Method == HttpMethod.Post, $"Expected POST, got {req.Method}");
        Assert(req.Uri == "https://clubhouse.example.test/api/start_phone_number_auth",
            $"Unexpected URI: {req.Uri}");

        AssertHeader(req, "Accept", "application/json");
        AssertHeader(req, "User-Agent", "clubhouse/android/1039709 (Android 15; API 35)");
        AssertHeader(req, "CH-AppBuild", "1039709");
        AssertHeader(req, "CH-AppVersion", "26.12.17");
        AssertHeader(req, "CH-DeviceId", FixedDeviceId);
        AssertHeader(req, "CH-DeviceMfr", "Google");
        AssertHeader(req, "CH-DeviceModel", "Pixel 8");
        AssertHeader(req, "CH-Locale", "en_US");
        AssertHeader(req, "CH-Keyboards", "comexampleKeyboard_-");
        AssertHeader(req, "CH-Session-Id", FixedSessionId);
        AssertHeader(req, "CH-Storefront-Country-Code", "US");
        AssertHeader(req, "Accept-Language", "en-US");
        Assert(!req.Headers.ContainsKey("Authorization"), "Unauthenticated start request must not send Authorization");
        Assert(!req.Headers.ContainsKey("CH-UserID"), "Unauthenticated start request must not send CH-UserID");

        using (var body = JsonDocument.Parse(req.Body!))
        {
            var root = body.RootElement;
            Assert(root.GetProperty("phone_number").GetString() == "+15550109999",
                $"Phone was not normalized: {root.GetProperty("phone_number").GetString()}");
            Assert(root.GetProperty("force_sms").GetBoolean(), "Expected force_sms=true");
            Assert(!root.TryGetProperty("tokens", out _), "Attestation tokens should be omitted for the SMS path");
        }

        Assert(!result.IsBlocked, "Expected response not blocked");
        Assert(result.NumDigits == 6, $"Expected 6 digits, got {result.NumDigits}");
        Assert(result.UseFlashcall == false, "Expected use_flashcall=false");
        Assert(result.SessionId == "phone-session-start-1", $"Unexpected session_id: {result.SessionId}");
        Assert(result.Email == "testuser@example.test", "Unexpected email echo");
        Assert(result.Flags.Count == 2 && result.Flags[0] == "sms", "Flags were not parsed");
        Assert(result.NextSequence == 165, $"Expected next_sequence=165, got {result.NextSequence}");
        Assert(result.IsLowSmsDeliverabilityCountry == false, "Expected is_low_sms_deliverability_country=false");

        // force_sms is optional in the Android model and omitted when false (its Kotlin default).
        await client.StartPhoneNumberAuthAsync("+15550109999");
        using var secondBody = JsonDocument.Parse(handler.Requests[1].Body!);
        Assert(!secondBody.RootElement.TryGetProperty("force_sms", out _),
            "force_sms should be omitted when false");
    }

    private static async Task TestCompleteAuthRequestAndResponseAsync()
    {
        var handler = new MockHttpHandler(_ => JsonResponse(HttpStatusCode.OK, CompleteResponseJson));
        var device = CreateDevice();
        using var http = new HttpClient(handler);
        using var client = new ClubhouseAndroidAuthClient(device, TestBaseUrl, http);

        var session = await client.CompletePhoneNumberAuthAsync("+1 555 010 9999", " 12-34 56 ");

        var req = handler.Requests.Single();
        Assert(req.Method == HttpMethod.Post, "complete auth must be POST");
        Assert(req.Uri == "https://clubhouse.example.test/api/complete_phone_number_auth",
            $"Unexpected URI: {req.Uri}");
        Assert(!req.Headers.ContainsKey("Authorization"), "Unauthenticated complete request must not send Authorization");
        Assert(!req.Headers.ContainsKey("CH-UserID"), "Unauthenticated complete request must not send CH-UserID");
        AssertHeader(req, "CH-DeviceId", FixedDeviceId);
        AssertHeader(req, "CH-AppVersion", "26.12.17");

        using (var body = JsonDocument.Parse(req.Body!))
        {
            var root = body.RootElement;
            Assert(root.GetProperty("phone_number").GetString() == "+15550109999", "Phone was not normalized");
            Assert(root.GetProperty("verification_code").GetString() == "123456", "Code was not normalized");
            Assert(!root.TryGetProperty("safety_net_response", out _), "Attestation fields should be omitted");
            Assert(!root.TryGetProperty("integrity_response", out _), "Attestation fields should be omitted");
        }

        Assert(session.UserId == 42424242, $"Unexpected user id: {session.UserId}");
        Assert(session.AuthToken == TestToken, "Auth token not parsed");
        Assert(session.Name == "Test User", "Name not parsed");
        Assert(session.Username == "testuser", "Username not parsed");
        Assert(session.PhotoUrl == "https://example.test/photo.jpg", "Photo URL not parsed");
        Assert(session.IsVerified, "is_verified not parsed");
        Assert(!session.IsOnboarding, "is_onboarding not parsed");
        Assert(session.SessionId == "phone-session-complete-1", "Session id not parsed");
        Assert(session.FeatureFlags.SequenceEqual(new[] { "flag-a", "flag-b" }), "Feature flags not parsed");
        Assert(session.RawResponse["auth_token"]?.GetValue<string>() == TestToken, "RawResponse missing auth_token");
        Assert(!session.ToString().Contains(TestToken, StringComparison.Ordinal),
            "AndroidAuthSession.ToString() must never print the token");
    }

    private static async Task TestInputValidationAsync()
    {
        Assert(AndroidAuthInput.NormalizePhoneNumber(" +1 (555) 010-9999 ") == "+15550109999",
            "Formatted E.164 phone was not normalized");
        Assert(AndroidAuthInput.NormalizePhoneNumber("15550109999") == "+15550109999",
            "Digits-only international phone should gain a leading +");
        Assert(AndroidAuthInput.NormalizeVerificationCode(" 12-34 56 ") == "123456",
            "Formatted SMS code was not normalized");

        foreach (var badPhone in new[] { "", "123", "+1", "+abc", "++15550109999" })
        {
            await AssertThrowsAsync<ArgumentException>(
                () => Task.FromResult(AndroidAuthInput.NormalizePhoneNumber(badPhone)));
        }

        foreach (var badCode in new[] { "", "12", "abcdef", "123456789" })
        {
            await AssertThrowsAsync<ArgumentException>(
                () => Task.FromResult(AndroidAuthInput.NormalizeVerificationCode(badCode)));
        }

        var handler = new MockHttpHandler(_ => throw new InvalidOperationException("No HTTP call expected"));
        var device = CreateDevice();
        using var http = new HttpClient(handler);
        using var client = new ClubhouseAndroidAuthClient(device, TestBaseUrl, http);

        await AssertThrowsAsync<ArgumentException>(() => client.StartPhoneNumberAuthAsync("not-a-phone"));
        await AssertThrowsAsync<ArgumentException>(() => client.CompletePhoneNumberAuthAsync("+15550109999", "abc"));
        Assert(handler.Requests.Count == 0, "Validation failures must not reach the network");
    }

    private static async Task TestServerErrorHandlingAsync()
    {
        var device = CreateDevice();

        // 1. HTTP 400 with Android BaseErrorResponse fields.
        {
            using var http = new HttpClient(new MockHttpHandler(_ => JsonResponse(HttpStatusCode.BadRequest,
                """{"error_message":"Invalid verification code","error_code":"invalid_code","number_of_attempts_remaining":2}""")));
            using var client = new ClubhouseAndroidAuthClient(device, TestBaseUrl, http);
            var ex = await AssertThrowsAsync<AndroidAuthException>(
                () => client.CompletePhoneNumberAuthAsync("+15550109999", "123456"));
            Assert(ex.StatusCode == 400, $"Expected 400, got {ex.StatusCode}");
            Assert(ex.Message == "Invalid verification code", $"Unexpected message: {ex.Message}");
            Assert(ex.ErrorCode == "invalid_code", $"Unexpected error code: {ex.ErrorCode}");
            Assert(ex.AttemptsRemaining == 2, $"Unexpected attempts remaining: {ex.AttemptsRemaining}");
        }

        // 2. HTTP 200 with success=false and no_attempts_remaining_message.
        {
            using var http = new HttpClient(new MockHttpHandler(_ => JsonResponse(HttpStatusCode.OK,
                """{"success":false,"number_of_attempts_remaining":0,"no_attempts_remaining_message":"Too many attempts."}""")));
            using var client = new ClubhouseAndroidAuthClient(device, TestBaseUrl, http);
            var ex = await AssertThrowsAsync<AndroidAuthException>(
                () => client.CompletePhoneNumberAuthAsync("+15550109999", "123456"));
            Assert(ex.Message == "Too many attempts.", $"Unexpected message: {ex.Message}");
            Assert(ex.AttemptsRemaining == 0, $"Expected 0 attempts remaining, got {ex.AttemptsRemaining}");
        }

        // 3. HTTP 502 HTML body must not be copied into the exception/log surface.
        {
            using var http = new HttpClient(new MockHttpHandler(_ => new HttpResponseMessage(HttpStatusCode.BadGateway)
            {
                Content = new StringContent("<html><body>SECRET_GATEWAY_BODY_12345</body></html>")
            }));
            using var client = new ClubhouseAndroidAuthClient(device, TestBaseUrl, http);
            var ex = await AssertThrowsAsync<AndroidAuthException>(
                () => client.StartPhoneNumberAuthAsync("+15550109999"));
            Assert(ex.StatusCode == 502, $"Expected 502, got {ex.StatusCode}");
            Assert(ex.Message == "Clubhouse API returned HTTP 502.", $"Unexpected message: {ex.Message}");
            Assert(!ex.ToString().Contains("SECRET_GATEWAY_BODY_12345", StringComparison.Ordinal),
                "Raw HTTP error body leaked into exception");
        }

        // 4. Non-JSON 200 response.
        {
            using var http = new HttpClient(new MockHttpHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("not json")
            }));
            using var client = new ClubhouseAndroidAuthClient(device, TestBaseUrl, http);
            var ex = await AssertThrowsAsync<AndroidAuthException>(
                () => client.StartPhoneNumberAuthAsync("+15550109999"));
            Assert(ex.Message.Contains("non-JSON", StringComparison.Ordinal), $"Unexpected message: {ex.Message}");
        }
    }

    private static async Task TestProfileFactoryAndBootstrapCompatibilityAsync()
    {
        var tempRoot = CreateIsolatedTempDir("android-profile");
        try
        {
            var device = CreateDevice();
            var raw = JsonNode.Parse(CompleteResponseJson)!.AsObject();
            var session = new AndroidAuthSession
            {
                UserId = 42424242,
                AuthToken = TestToken,
                Name = "Test User",
                Username = "testuser",
                PhotoUrl = "https://example.test/photo.jpg",
                IsVerified = true,
                IsOnboarding = false,
                RawResponse = raw
            };

            var profileJson = ClubdeckProfileFactory.BuildProfileJson(session, device, "Asia/Tehran");
            Assert(EncryptedSessionBootstrap.IsValidClubdeckProfileJson(profileJson),
                "Generated profile.json must pass EncryptedSessionBootstrap validation");

            using (var doc = JsonDocument.Parse(profileJson))
            {
                var root = doc.RootElement;
                Assert(root.GetProperty("apiRoot").GetString() == ClubdeckProfileFactory.DefaultApiRoot, "apiRoot default mismatch");
                Assert(root.GetProperty("agoraKey").GetString() == ClubdeckProfileFactory.DefaultAgoraKey, "agoraKey default mismatch");
                Assert(root.GetProperty("pubnubPubKey").GetString() == ClubdeckProfileFactory.DefaultPubNubPubKey, "pubnubPubKey mismatch");
                Assert(root.GetProperty("pubnubSubKey").GetString() == "sub-c-a4abea84-9ca3-11ea-8e71-f2b83ac9263d",
                    "pubnubSubKey default mismatch (APK 26.12.17 zx.java:53 / working profile)");
                Assert(ClubdeckProfileFactory.DefaultPubNubSubKey == "sub-c-a4abea84-9ca3-11ea-8e71-f2b83ac9263d",
                    "DefaultPubNubSubKey typo regressed");
                Assert(root.GetProperty("deviceId").GetString() == FixedDeviceId, "deviceId mismatch");
                Assert(root.GetProperty("timezone").GetString() == "Asia/Tehran", "timezone mismatch");
                Assert(root.GetProperty("languages").GetString() == "en-US", "languages mismatch");
                Assert(root.GetProperty("userId").GetInt64() == 42424242, "userId mismatch");
                Assert(root.GetProperty("token").GetString() == TestToken, "token mismatch");
                Assert(root.GetProperty("tokens").GetProperty("auth").GetString() == TestToken, "tokens.auth mismatch");
                Assert(root.GetProperty("verified").GetBoolean(), "verified mismatch");
                Assert(root.GetProperty("user").GetProperty("user_id").GetInt64() == 42424242, "user.user_id mismatch");
                Assert(root.GetProperty("user").GetProperty("username").GetString() == "testuser", "user.username mismatch");
                Assert(root.GetProperty("user").GetProperty("share_url").GetString() == "https://www.clubhouse.com/@testuser",
                    "share_url fallback not synthesized");
                Assert(root.GetProperty("_debug").GetProperty("auth_token").GetString() == TestToken,
                    "_debug.auth_token missing from raw response");
            }

            // The new profile must be accepted by the same encrypted volume bootstrap path used in the cloud.
            var passphrase = "Android-Login-Test-Passphrase-2026!";
            var archive = EncryptedSessionBootstrap.CreateArchiveBytes(profileJson, passphrase);
            var configDir = Path.Combine(tempRoot, "bootstrap-config", "Clubdeck");
            var bootstrap = EncryptedSessionBootstrap.TryInitializeVolume(
                configDir, null, Convert.ToBase64String(archive), passphrase);
            Assert(bootstrap.Status == BootstrapStatus.InitializedFromArchive,
                $"Bootstrap rejected generated profile: {bootstrap.Status}: {bootstrap.Message}");
            Assert(File.ReadAllText(Path.Combine(configDir, "profile.json")) == profileJson,
                "Bootstrapped profile content differs");

            // Existing static client config from a working profile must be preserved on re-login.
            const string template = """
                {
                  "apiRoot": "https://custom.example/api",
                  "userAgent": "custom-ua",
                  "userAgentStatic": "custom-static",
                  "appVersion": "99.1",
                  "appBuild": "9999",
                  "agoraKey": "custom-agora",
                  "pubnubRoot": "https://custom.pubnub",
                  "pubnubPubKey": "custom-pub",
                  "pubnubSubKey": "custom-sub",
                  "pubnubSDK": "custom-sdk",
                  "languages": "fa-IR",
                  "locale": "fa_IR",
                  "acceptLanguages": "fa-IR;q=1",
                  "timezone": "Europe/Berlin",
                  "deviceId": "old-device",
                  "user": {
                    "user_id": 42424242,
                    "share_url": "https://www.clubhouse.com/@legacy"
                  },
                  "token": "OLD_TOKEN",
                  "tokens": { "auth": "OLD_TOKEN" },
                  "userId": 42424242,
                  "verified": false,
                  "_debug": { "auth_token": "OLD_TOKEN" }
                }
                """;
            var templatedJson = ClubdeckProfileFactory.BuildProfileJson(session, device, null, template);
            using (var doc = JsonDocument.Parse(templatedJson))
            {
                var root = doc.RootElement;
                Assert(root.GetProperty("apiRoot").GetString() == "https://custom.example/api", "template apiRoot not preserved");
                Assert(root.GetProperty("agoraKey").GetString() == "custom-agora", "template agoraKey not preserved");
                Assert(root.GetProperty("userAgentStatic").GetString() == "custom-static", "template userAgentStatic not preserved");
                Assert(root.GetProperty("timezone").GetString() == "Europe/Berlin", "template timezone not preserved");
                Assert(root.GetProperty("deviceId").GetString() == FixedDeviceId, "deviceId should be the new Android device");
                Assert(root.GetProperty("user").GetProperty("share_url").GetString() == "https://www.clubhouse.com/@legacy",
                    "matching user's custom share_url should be preserved");
                Assert(root.GetProperty("token").GetString() == TestToken, "old token was not replaced by new token");
                Assert(root.GetProperty("_debug").GetProperty("auth_token").GetString() == TestToken,
                    "old _debug auth token was not replaced");
                Assert(root.GetProperty("verified").GetBoolean(), "session is_verified should drive verified");
            }

            var writtenPath = Path.Combine(tempRoot, "config", "Clubdeck", "profile.json");
            ClubdeckProfileFactory.WriteProfileFile(writtenPath, templatedJson);
            Assert(File.Exists(writtenPath), "profile.json was not written");
            Assert(File.ReadAllText(writtenPath) == templatedJson, "written profile differs");
            if (OperatingSystem.IsLinux())
            {
                Assert(File.GetUnixFileMode(writtenPath) == (UnixFileMode.UserRead | UnixFileMode.UserWrite),
                    $"Expected mode 600, got {File.GetUnixFileMode(writtenPath)}");
                Assert(File.GetUnixFileMode(Path.GetDirectoryName(writtenPath)!) ==
                       (UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute),
                    "Expected profile directory mode 700");
            }
        }
        finally
        {
            SafeDeleteDir(tempRoot);
        }

        await Task.CompletedTask;
    }

    private static async Task TestAndroidAuthStateStoreAsync()
    {
        var tempRoot = CreateIsolatedTempDir("android-state");
        try
        {
            var statePath = Path.Combine(tempRoot, "share", "ClubdeckMediaPlayer", "android-auth-state.json");
            var store = new AndroidAuthStateStore(statePath);
            var state = store.LoadOrCreate();
            Assert(!string.IsNullOrWhiteSpace(state.Device.DeviceId), "New state should have a generated device id");
            Assert(state.Pending is null, "New state should not have pending login");

            var requestedAt = DateTimeOffset.UtcNow.AddSeconds(-5);
            state.Pending = new PendingAndroidLogin
            {
                PhoneNumber = "+15550109999",
                RequestedAtUtc = requestedAt,
                NextSequence = 165
            };
            store.Save(state);
            Assert(File.Exists(statePath), "State file was not written");

            if (OperatingSystem.IsLinux())
            {
                Assert(File.GetUnixFileMode(statePath) == (UnixFileMode.UserRead | UnixFileMode.UserWrite),
                    $"Expected state file mode 600, got {File.GetUnixFileMode(statePath)}");
            }
            Assert(!string.IsNullOrWhiteSpace(state.Device.SessionId), "CH-Session-Id should be generated on save");

            var firstDeviceId = state.Device.DeviceId;
            var firstSessionId = state.Device.SessionId;
            var reloaded = new AndroidAuthStateStore(statePath).LoadOrCreate();
            Assert(reloaded.Device.DeviceId == firstDeviceId, "Device id did not persist");
            Assert(reloaded.Device.SessionId == firstSessionId, "CH-Session-Id did not persist");
            Assert(reloaded.Pending?.PhoneNumber == "+15550109999", "Pending phone did not persist");
            Assert(reloaded.Pending?.RequestedAtUtc == requestedAt,
                "Pending request timestamp did not persist");
            Assert(reloaded.Pending?.NextSequence == 165, "Pending next_sequence route did not persist");

            var reopened = new AndroidAuthStateStore(statePath);
            var third = reopened.LoadOrCreate();
            Assert(third.Device.DeviceId == firstDeviceId, "Device id must be stable across separate starts");
            await Task.CompletedTask;
        }
        finally
        {
            SafeDeleteDir(tempRoot);
        }
    }

    private static Task TestTokenRedactionAsync()
    {
        var header = SecretRedactor.Sanitize($"Authorization: Token {TestToken}");
        Assert(!header.Contains(TestToken, StringComparison.Ordinal), $"Token scheme leaked: {header}");
        Assert(header.Contains("Token <REDACTED>", StringComparison.Ordinal), $"Unexpected header redaction: {header}");

        // Regression: a server error such as "login did not pass Token verification!" must not lose
        // the ordinary English word after "Token" (short all-letter words are not credentials).
        var englishVerification = SecretRedactor.Sanitize("login did not pass Token verification!");
        Assert(englishVerification == "login did not pass Token verification!",
            $"Token-scheme redaction hid ordinary server wording: {englishVerification}");
        var englishTitle = SecretRedactor.Sanitize("login did not pass Token Verification!");
        Assert(englishTitle == "login did not pass Token Verification!",
            $"Token-scheme redaction hid title-cased server wording: {englishTitle}");
        var longLowerToken = SecretRedactor.Sanitize("Authorization: Token abcdefghijklmnop");
        Assert(longLowerToken.Contains("Token <REDACTED>", StringComparison.Ordinal),
            $"Long all-letter Token value was not redacted: {longLowerToken}");
        var shortTokenWithDigit = SecretRedactor.Sanitize("Authorization: Token abc12345");
        Assert(shortTokenWithDigit.Contains("Token <REDACTED>", StringComparison.Ordinal),
            $"Short Token value containing a digit was not redacted: {shortTokenWithDigit}");

        var bearer = SecretRedactor.Sanitize($"Authorization: Bearer {TestToken}");
        Assert(!bearer.Contains(TestToken, StringComparison.Ordinal), $"Bearer scheme leaked: {bearer}");

        var json = SecretRedactor.Sanitize($"{{\"auth_token\":\"{TestToken}\",\"ok\":true}}");
        Assert(!json.Contains(TestToken, StringComparison.Ordinal), $"JSON auth_token leaked: {json}");

        // Exact profile.json layout: nested tokens.auth + _debug.auth_token + password + phone.
        var profileLog = SecretRedactor.Sanitize(
            $"{{\"token\":\"{TestToken}\",\"_debug\":{{\"auth_token\":\"{TestToken}\"}},\"tokens\":{{\"auth\":\"{TestToken}\"}},\"password\":\"{SyntheticPassword}\",\"phone_number\":\"+15550109999\"}}");
        Assert(!profileLog.Contains(TestToken, StringComparison.Ordinal), $"Nested tokens.auth leaked: {profileLog}");
        Assert(!profileLog.Contains(SyntheticPassword, StringComparison.Ordinal), $"Password leaked: {profileLog}");
        Assert(!profileLog.Contains("+15550109999", StringComparison.Ordinal), $"Phone number leaked: {profileLog}");

        var escaped = SecretRedactor.Sanitize("{\"body\":\"{\\\"auth_token\\\":\\\"" + TestToken + "\\\"}\"}");
        Assert(!escaped.Contains(TestToken, StringComparison.Ordinal), $"Escaped JSON auth_token leaked: {escaped}");

        var extra = SecretRedactor.Sanitize(
            $"{{\"refresh_token\":\"{TestToken}\",\"verification_code\":\"654321\",\"integrity_nonce\":\"nonce-value\",\"rc_token\":\"rc-value\"}}");
        Assert(!extra.Contains(TestToken, StringComparison.Ordinal), $"refresh_token leaked: {extra}");
        Assert(!extra.Contains("654321", StringComparison.Ordinal), $"verification_code leaked: {extra}");
        Assert(!extra.Contains("nonce-value", StringComparison.Ordinal), $"integrity_nonce leaked: {extra}");
        Assert(!extra.Contains("rc-value", StringComparison.Ordinal), $"rc_token leaked: {extra}");

        var exception = SecretRedactor.Sanitize(
            new AndroidAuthException($"rejected auth_token={TestToken} for +15550109999").ToString());
        Assert(!exception.Contains(TestToken, StringComparison.Ordinal), $"Exception text leaked token: {exception}");
        Assert(!exception.Contains("+15550109999", StringComparison.Ordinal), $"Exception text leaked phone: {exception}");
        Assert(!SecretRedactor.Sanitize($"+15550109999").Contains("+15550109999", StringComparison.Ordinal), "E.164 phone not redacted");

        var session = new AndroidAuthSession { UserId = 42424242, AuthToken = TestToken, Username = "testuser" };
        Assert(!session.ToString().Contains(TestToken, StringComparison.Ordinal),
            "AndroidAuthSession.ToString leaked auth token");
        Assert(!new AndroidAuthAttestation { IntegrityResponse = "synthetic-secret" }.ToString().Contains("synthetic-secret", StringComparison.Ordinal),
            "AndroidAuthAttestation.ToString leaked attestation value");
        return Task.CompletedTask;
    }

    private const string SyntheticPassword = "SYNTHETIC-Password_DoNotUse-42!";

    private static async Task TestPasswordAuthRequestAndResponseAsync()
    {
        var handler = new MockHttpHandler(_ => JsonResponse(HttpStatusCode.OK, CompleteResponseJson));
        var device = CreateDevice();
        using var http = new HttpClient(handler);
        using var client = new ClubhouseAndroidAuthClient(device, TestBaseUrl, http);

        var password = "  S3cret Pa55word!  ";
        var session = await client.CompletePasswordAuthAsync("+1 (555) 010-9999", password);

        Assert(handler.Requests.Count == 1, $"Expected exactly 1 complete_password_auth request, got {handler.Requests.Count}");
        var req = handler.Requests[0];
        Assert(req.Method == HttpMethod.Post, $"Expected POST, got {req.Method}");
        Assert(req.Uri == "https://clubhouse.example.test/api/complete_password_auth", $"Unexpected URI: {req.Uri}");
        using var body = JsonDocument.Parse(req.Body!);
        var root = body.RootElement;
        Assert(root.GetProperty("password").GetString() == password, "Password was altered or missing (must not be trimmed/normalized)");
        Assert(root.GetProperty("phone_number").GetString() == "+15550109999", "phone_number not normalized");
        Assert(root.EnumerateObject().Count() == 2, "Default password request must contain only password + phone_number");
        AssertHeader(req, "Accept", "application/json");
        AssertHeader(req, "CH-AppBuild", "1039709");
        AssertHeader(req, "CH-AppVersion", "26.12.17");
        AssertHeader(req, "CH-DeviceId", FixedDeviceId);
        AssertHeader(req, "CH-Session-Id", FixedSessionId);
        AssertHeader(req, "User-Agent", "clubhouse/android/1039709 (Android 15; API 35)");
        Assert(!req.Headers.ContainsKey("Authorization"), "Password login must not send a stale Authorization header");

        Assert(session.UserId == 42424242 && session.AuthToken == TestToken, "Response not parsed via CompleteAuthResponse model");
        Assert(session.IsVerified && !session.IsOnboarding, "is_verified/is_onboarding parsing mismatch");
        Assert(!session.ToString().Contains(TestToken, StringComparison.Ordinal), "Session.ToString leaked token");

        // Exact optional attestation/permission field names from CompletePasswordAuthRequest.
        var attHandler = new MockHttpHandler(_ => JsonResponse(HttpStatusCode.OK, CompleteResponseJson));
        using var attHttp = new HttpClient(attHandler);
        using var attClient = new ClubhouseAndroidAuthClient(device, TestBaseUrl, attHttp);
        var att = new AndroidAuthAttestation
        {
            SafetyNetNonce = "synthetic-sn-nonce",
            SafetyNetResponse = "synthetic-sn-response",
            IntegrityNonce = "synthetic-integrity-nonce",
            IntegrityResponse = "synthetic-integrity-response",
            RcToken = "synthetic-rc-token",
            DeepLinkUrl = "https://example.test/deep-link",
            ContactPermissionStatus = true,
            NotificationPermissionStatus = false,
            MicrophonePermissionStatus = true
        };
        _ = await attClient.CompletePasswordAuthAsync("+15550109999", SyntheticPassword, attestation: att);
        using var attBody = JsonDocument.Parse(attHandler.Requests[0].Body!);
        var ar = attBody.RootElement;
        Assert(ar.GetProperty("password").GetString() == SyntheticPassword, "attestation request password mismatch");
        Assert(ar.GetProperty("safety_net_nonce").GetString() == "synthetic-sn-nonce", "safety_net_nonce missing");
        Assert(ar.GetProperty("safety_net_response").GetString() == "synthetic-sn-response", "safety_net_response missing");
        Assert(ar.GetProperty("integrity_nonce").GetString() == "synthetic-integrity-nonce", "integrity_nonce missing");
        Assert(ar.GetProperty("integrity_response").GetString() == "synthetic-integrity-response", "integrity_response missing");
        Assert(ar.GetProperty("rc_token").GetString() == "synthetic-rc-token", "rc_token missing");
        Assert(ar.GetProperty("deep_link_url").GetString() == "https://example.test/deep-link", "deep_link_url missing");
        Assert(ar.GetProperty("contact_permission_status").GetBoolean(), "contact_permission_status missing");
        Assert(!ar.GetProperty("notification_permission_status").GetBoolean(), "notification_permission_status mismatch");
        Assert(ar.GetProperty("microphone_permission_status").GetBoolean(), "microphone_permission_status mismatch");
        Assert(ar.EnumerateObject().Count() == 11, $"Expected 11 password+attestation fields, got {ar.EnumerateObject().Count()}");
        Assert(!att.ToString().Contains("synthetic-", StringComparison.Ordinal), "Attestation ToString leaked values");

        // StartPhoneNumberAuthRequest carries only the 5 AttestationRequest fields in "tokens".
        var startHandler = new MockHttpHandler(_ => JsonResponse(HttpStatusCode.OK, "{\"is_blocked\":false,\"num_digits\":6}"));
        using var startHttp = new HttpClient(startHandler);
        using var startClient = new ClubhouseAndroidAuthClient(device, TestBaseUrl, startHttp);
        _ = await startClient.StartPhoneNumberAuthAsync("+15550109999", attestation: att);
        using var startBody = JsonDocument.Parse(startHandler.Requests[0].Body!);
        var tokens = startBody.RootElement.GetProperty("tokens");
        Assert(tokens.EnumerateObject().Count() == 5, "start tokens must have the 5 AttestationRequest fields only");
        Assert(tokens.GetProperty("integrity_nonce").GetString() == "synthetic-integrity-nonce", "tokens.integrity_nonce missing");
        Assert(!startBody.RootElement.TryGetProperty("deep_link_url", out _), "deep_link_url must not be on the start request");
    }

    private static async Task TestPasswordAuthErrorAndValidationAsync()
    {
        const string tokenSentinel = "SYNTHETIC_PASSWORD_RESPONSE_TOKEN_DO_NOT_LEAK";
        const string rawBodySentinel = "SECRET_GATEWAY_BODY_PASSWORD_12345";
        var handler = new MockHttpHandler(_ => JsonResponse(HttpStatusCode.OK,
            $"{{\"success\":false,\"error_message\":\"Incorrect password for +15550109999\",\"error_code\":\"invalid_password\",\"number_of_attempts_remaining\":2,\"auth_token\":\"{tokenSentinel}\",\"raw\":\"{rawBodySentinel}\"}}"));
        using var http = new HttpClient(handler);
        using var client = new ClubhouseAndroidAuthClient(CreateDevice(), TestBaseUrl, http);

        var ex = await AssertThrowsAsync<AndroidAuthException>(() =>
            client.CompletePasswordAuthAsync("+15550109999", SyntheticPassword));
        Assert(ex.StatusCode == 200, $"Status code mismatch: {ex.StatusCode}");
        Assert(ex.ErrorCode == "invalid_password", "error_code not parsed");
        Assert(ex.AttemptsRemaining == 2, "attempts remaining not parsed");
        Assert(!ex.Message.Contains(SyntheticPassword, StringComparison.Ordinal), "Exception message leaked the password");
        Assert(!ex.Message.Contains(tokenSentinel, StringComparison.Ordinal), "Exception message leaked auth_token");
        Assert(!ex.Message.Contains(rawBodySentinel, StringComparison.Ordinal), "Exception message leaked raw body");
        Assert(!ex.ToString().Contains(SyntheticPassword, StringComparison.Ordinal), "Exception ToString leaked the password");
        Assert(handler.Requests.Count == 1, "Password authentication must not automatically retry");
        var sanitized = SecretRedactor.Sanitize(ex.Message);
        Assert(!sanitized.Contains("+15550109999", StringComparison.Ordinal), "Sanitized error leaked phone");
        Assert(sanitized.Contains("password", StringComparison.OrdinalIgnoreCase), "Sanitized error unexpectedly removed all context");

        // Invalid inputs are rejected before any HTTP request (handler intentionally unreachable).
        var unreachable = new MockHttpHandler(_ => throw new InvalidOperationException("No HTTP call expected"));
        using var badHttp = new HttpClient(unreachable);
        using var badClient = new ClubhouseAndroidAuthClient(CreateDevice(), TestBaseUrl, badHttp);
        await AssertThrowsAsync<ArgumentException>(() => badClient.CompletePasswordAuthAsync("+15550109999", ""));
        await AssertThrowsAsync<ArgumentException>(() => badClient.CompletePasswordAuthAsync("not-a-phone", "password"));
        Assert(unreachable.Requests.Count == 0, "Invalid password/auth input made an HTTP request");
    }

    private static async Task TestCliRejectsCommandLineSecretsAsync()
    {
        var tempRoot = CreateIsolatedTempDir("p54-argv");
        try
        {
            var (exit, stdout, stderr) = await RunCliWithCapturedConsoleAsync(
                new[] { "--android-login-password", "+15550109999", "--password", SyntheticPassword, "--test-root", tempRoot },
                stdin: null);

            Assert(exit == 2, $"Expected exit 2 for --password argv, got {exit}");
            var combined = stdout + stderr;
            Assert(combined.Contains("never accepted as command-line arguments", StringComparison.OrdinalIgnoreCase),
                $"Expected rejection message, got: {combined}");
            Assert(!combined.Contains(SyntheticPassword, StringComparison.Ordinal), "CLI echoed the rejected password");
            Assert(!File.Exists(Path.Combine(tempRoot, "config", "Clubdeck", "profile.json")), "Rejected argv password still wrote a profile");

            const string syntheticCode = "987654";
            var (exit2, stdout2, stderr2) = await RunCliWithCapturedConsoleAsync(
                new[] { "--android-login-complete", syntheticCode, "--test-root", tempRoot }, stdin: null);
            Assert(exit2 == 2, $"Expected exit 2 for positional SMS code, got {exit2}");
            Assert((stdout2 + stderr2).Contains("not accepted as command-line arguments", StringComparison.OrdinalIgnoreCase),
                "Positional SMS code was not rejected clearly");
            Assert(!(stdout2 + stderr2).Contains(syntheticCode, StringComparison.Ordinal), "CLI echoed the rejected SMS code");
            Assert(!File.Exists(Path.Combine(tempRoot, "share", "ClubdeckMediaPlayer", "android-auth-state.json")),
                "Rejected code still wrote state");
        }
        finally { SafeDeleteDir(tempRoot); }
    }

    private static async Task TestCliPasswordLoginIsolatedEndToEndAsync()
    {
        var tempRoot = CreateIsolatedTempDir("p54-e2e");
        var builder = WebApplication.CreateBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.UseKestrel(o => o.Listen(IPAddress.Loopback, 0));
        await using var app = builder.Build();
        var captured = new ConcurrentQueue<(string Path, string Body, Dictionary<string, string> Headers)>();
        app.MapPost("/api/start_phone_number_auth", async (HttpContext ctx) =>
        {
            using var reader = new StreamReader(ctx.Request.Body);
            var body = await reader.ReadToEndAsync();
            var headers = ctx.Request.Headers.ToDictionary(h => h.Key, h => h.Value.ToString(), StringComparer.OrdinalIgnoreCase);
            captured.Enqueue((ctx.Request.Path.Value ?? "/api/start_phone_number_auth", body, headers));
            return Results.Text(StartResponseWithNextSequence(165), "application/json");
        });
        app.MapPost("/api/complete_password_auth", async (HttpContext ctx) =>
        {
            using var reader = new StreamReader(ctx.Request.Body);
            var body = await reader.ReadToEndAsync();
            var headers = ctx.Request.Headers.ToDictionary(h => h.Key, h => h.Value.ToString(), StringComparer.OrdinalIgnoreCase);
            captured.Enqueue((ctx.Request.Path.Value ?? "/api/complete_password_auth", body, headers));
            return Results.Text(CompleteResponseJson, "application/json");
        });
        await app.StartAsync();
        try
        {
            var apiBase = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.First().TrimEnd('/') + "/api/";
            var profilePath = Path.Combine(tempRoot, "config", "Clubdeck", "profile.json");
            var statePath = Path.Combine(tempRoot, "share", "ClubdeckMediaPlayer", "android-auth-state.json");
            var args = new[] { "--android-login-password", "+15550109999", "--test-root", tempRoot, "--api-base", apiBase, "--password-stdin" };

            var (exit, stdout, stderr) = await RunCliWithCapturedConsoleAsync(args, SyntheticPassword + "\n");
            Assert(exit == 0, $"CLI password login failed ({exit}): {stderr} {stdout}");
            Assert(captured.Count == 2, $"Expected exactly start_phone_number_auth + complete_password_auth, got {captured.Count}");
            var requests = captured.ToArray();
            var startReq = requests[0];
            var req = requests[1];
            Assert(startReq.Path == "/api/start_phone_number_auth", $"Unexpected first request path: {startReq.Path}");
            Assert(req.Path == "/api/complete_password_auth", $"Unexpected second request path: {req.Path}");
            using (var startDoc = JsonDocument.Parse(startReq.Body))
            {
                var sr = startDoc.RootElement;
                Assert(sr.GetProperty("phone_number").GetString() == "+15550109999", "CLI sent wrong/non-normalized phone to start");
                Assert(sr.EnumerateObject().Count() == 1, "Password-flow start request should contain only phone_number");
                Assert(!sr.TryGetProperty("password", out _), "start_phone_number_auth must never receive a password");
            }
            Assert(startReq.Headers.TryGetValue("CH-AppBuild", out var startBuild) && startBuild == "1039709", "CLI missing CH-AppBuild header on start");
            using (var doc = JsonDocument.Parse(req.Body))
            {
                Assert(doc.RootElement.GetProperty("password").GetString() == SyntheticPassword, "CLI sent wrong password");
                Assert(doc.RootElement.GetProperty("phone_number").GetString() == "+15550109999", "CLI sent wrong/non-normalized phone");
            }
            Assert(req.Headers.TryGetValue("CH-AppBuild", out var build) && build == "1039709", "CLI missing CH-AppBuild header");

            Assert(File.Exists(profilePath), $"Profile was not written to isolated test-root path: {profilePath}");
            Assert(File.Exists(statePath), $"State was not written to isolated test-root path: {statePath}");
            var profileText = File.ReadAllText(profilePath);
            using var profile = JsonDocument.Parse(profileText);
            Assert(profile.RootElement.GetProperty("token").GetString() == TestToken, "profile token mismatch");
            Assert(profile.RootElement.GetProperty("tokens").GetProperty("auth").GetString() == TestToken, "profile tokens.auth mismatch");
            Assert(profile.RootElement.GetProperty("user").GetProperty("user_id").GetInt64() == 42424242, "profile user mismatch");
            Assert(profile.RootElement.GetProperty("_debug").GetProperty("auth_token").GetString() == TestToken, "profile _debug token missing");
            var stateText = File.ReadAllText(statePath);
            Assert(!stateText.Contains("+15550109999", StringComparison.Ordinal), "state still has pending phone after success");
            if (OperatingSystem.IsLinux())
            {
                Assert(File.GetUnixFileMode(profilePath) == (UnixFileMode.UserRead | UnixFileMode.UserWrite), "profile should be mode 600");
                Assert(File.GetUnixFileMode(statePath) == (UnixFileMode.UserRead | UnixFileMode.UserWrite), "state should be mode 600");
                Assert(File.GetUnixFileMode(Path.GetDirectoryName(profilePath)!) ==
                       (UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute), "profile dir should be mode 700");
                Assert(File.GetUnixFileMode(tempRoot) ==
                       (UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute), "test root should be mode 700");
            }
            Assert(!stdout.Contains(SyntheticPassword, StringComparison.Ordinal) && !stderr.Contains(SyntheticPassword, StringComparison.Ordinal),
                "CLI output leaked the password");
            Assert(!stdout.Contains(TestToken, StringComparison.Ordinal) && !stderr.Contains(TestToken, StringComparison.Ordinal),
                "CLI output leaked auth_token");
            Assert(stdout.Contains("Clubdeck profile written: " + profilePath, StringComparison.Ordinal), "CLI did not report isolated profile path");

            // Overwrite guard: a second invocation without --replace-profile must exit 2 before any HTTP.
            var countBefore = captured.Count;
            var profileBefore = File.ReadAllBytes(profilePath);
            var (exit2, stdout2, stderr2) = await RunCliWithCapturedConsoleAsync(args, SyntheticPassword + "\n");
            Assert(exit2 == 2, $"Overwrite guard expected exit 2, got {exit2}: {stderr2} {stdout2}");
            Assert(captured.Count == countBefore, "Overwrite guard still sent an HTTP request");
            Assert((stdout2 + stderr2).Contains("--replace-profile", StringComparison.Ordinal), "Overwrite refusal did not mention --replace-profile");
            Assert(File.ReadAllBytes(profilePath).SequenceEqual(profileBefore), "Refused overwrite changed the profile");
        }
        finally
        {
            await app.StopAsync();
            SafeDeleteDir(tempRoot);
        }
    }

    private static async Task TestCliWhereAndTemplateValidationAsync()
    {
        var tempRoot = CreateIsolatedTempDir("p54-where");
        try
        {
            var (exit, stdout, stderr) = await RunCliWithCapturedConsoleAsync(
                new[] { "--android-login-where", "--test-root", tempRoot }, stdin: null);
            Assert(exit == 0, $"where failed: {exit} {stderr}");
            Assert(stdout.Contains(Path.Combine(tempRoot, "config", "Clubdeck", "profile.json")), "where did not print isolated profile path");
            Assert(stdout.Contains(Path.Combine(tempRoot, "share", "ClubdeckMediaPlayer", "android-auth-state.json")), "where did not print isolated state path");
            Assert(stdout.Contains("No network request was made"), "where did not say no network call");
            if (OperatingSystem.IsLinux())
            {
                Assert(File.GetUnixFileMode(tempRoot) == (UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute), "test root mode not 700");
                Assert(File.GetUnixFileMode(Path.Combine(tempRoot, "config", "Clubdeck")) ==
                       (UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute), "test profile dir mode not 700");
            }

            var (exit2, stdout2, stderr2) = await RunCliWithCapturedConsoleAsync(
                new[] { "--android-login-where", "--test-root", tempRoot, "--profile", "/tmp/elsewhere/profile.json" }, stdin: null);
            Assert(exit2 == 2, "Combining --test-root with --profile must be rejected");
            Assert((stdout2 + stderr2).Contains("cannot be combined", StringComparison.OrdinalIgnoreCase),
                "Combining --test-root with --profile was not explained");

            // Malformed template must throw instead of silently falling back to defaults.
            var session = MakeSyntheticSession();
            await AssertThrowsAsync<InvalidDataException>(() =>
            {
                _ = ClubdeckProfileFactory.BuildProfileJson(session, CreateDevice(), templateProfileJson: "{ not valid json");
                return Task.CompletedTask;
            });
            await AssertThrowsAsync<InvalidDataException>(() =>
            {
                _ = ClubdeckProfileFactory.BuildProfileJson(session, CreateDevice(), templateProfileJson: "[]");
                return Task.CompletedTask;
            });
        }
        finally { SafeDeleteDir(tempRoot); }
    }

    private static async Task TestPendingLoginExpiryAndCancelAsync()
    {
        var tempRoot = CreateIsolatedTempDir("p54-ttl");
        try
        {
            var statePath = Path.Combine(tempRoot, "share", "ClubdeckMediaPlayer", "android-auth-state.json");
            var t0 = new DateTimeOffset(2026, 12, 22, 0, 0, 0, TimeSpan.Zero);
            var store = new AndroidAuthStateStore(statePath, new FixedTimeProvider(t0));
            var state = store.LoadOrCreate();
            state.Pending = new PendingAndroidLogin { PhoneNumber = "+15550109999", RequestedAtUtc = t0 };
            store.Save(state);
            Assert(store.LoadOrCreate().Pending is not null, "Fresh pending login should survive load");

            var justBefore = new AndroidAuthStateStore(statePath,
                new FixedTimeProvider(t0 + AndroidAuthStateStore.PendingLoginLifetime - TimeSpan.FromSeconds(1)));
            Assert(justBefore.LoadOrCreate().Pending is not null, "Pending login expired early");

            var after = new AndroidAuthStateStore(statePath,
                new FixedTimeProvider(t0 + AndroidAuthStateStore.PendingLoginLifetime + TimeSpan.FromSeconds(1)));
            Assert(after.LoadOrCreate().Pending is null, "Expired pending login was not cleared");
            Assert(!File.ReadAllText(statePath).Contains("+15550109999", StringComparison.Ordinal),
                "Expired phone number remained in the state file");

            // CLI cancel command clears a live pending login and exits 0 without network.
            var liveStore = new AndroidAuthStateStore(statePath);
            var live = liveStore.LoadOrCreate();
            live.Pending = new PendingAndroidLogin { PhoneNumber = "+15550109999", RequestedAtUtc = DateTimeOffset.UtcNow };
            liveStore.Save(live);
            var (exit, stdout, stderr) = await RunCliWithCapturedConsoleAsync(new[] { "--android-login-cancel", "--test-root", tempRoot }, stdin: null);
            Assert(exit == 0, $"cancel failed: {exit} {stderr}");
            Assert(stdout.Contains("cleared", StringComparison.OrdinalIgnoreCase), "cancel did not report clearing");
            Assert(new AndroidAuthStateStore(statePath).LoadOrCreate().Pending is null, "cancel left pending login");

            // Mode enforcement on an existing state file.
            if (OperatingSystem.IsLinux())
            {
                File.SetUnixFileMode(statePath,
                    UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead | UnixFileMode.OtherRead);
                _ = after.LoadOrCreate();
                Assert(File.GetUnixFileMode(statePath) == (UnixFileMode.UserRead | UnixFileMode.UserWrite),
                    "LoadOrCreate did not enforce mode 600");
            }
        }
        finally { SafeDeleteDir(tempRoot); }
    }

    private static async Task TestPasswordCliRouteAndRetryAsync()
    {
        var tempRootA = CreateIsolatedTempDir("p54-route-info");
        var tempRootB = CreateIsolatedTempDir("p54-route-retry");
        var builder = WebApplication.CreateBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.UseKestrel(o => o.Listen(IPAddress.Loopback, 0));
        await using var app = builder.Build();
        var captured = new ConcurrentQueue<(string Path, string Body)>();
        var completeCalls = 0;
        app.MapPost("/api/start_phone_number_auth", async (HttpContext ctx) =>
        {
            using var reader = new StreamReader(ctx.Request.Body);
            var body = await reader.ReadToEndAsync();
            captured.Enqueue(("/api/start_phone_number_auth", body));
            using var doc = JsonDocument.Parse(body);
            var phone = doc.RootElement.GetProperty("phone_number").GetString() ?? "";
            var next = phone.EndsWith("0202", StringComparison.Ordinal) ? 202 : 165;
            return Results.Text(StartResponseWithNextSequence(next), "application/json");
        });
        app.MapPost("/api/complete_password_auth", async (HttpContext ctx) =>
        {
            using var reader = new StreamReader(ctx.Request.Body);
            var body = await reader.ReadToEndAsync();
            captured.Enqueue(("/api/complete_password_auth", body));
            var attempt = Interlocked.Increment(ref completeCalls);
            if (attempt == 1)
            {
                return Results.Text(
                    "{\"success\":false,\"error_message\":\"Incorrect password for +15550109999\",\"error_code\":\"invalid_password\",\"number_of_attempts_remaining\":2,\"next_sequence\":165}",
                    "application/json");
            }
            return Results.Text(CompleteResponseJson, "application/json");
        });
        await app.StartAsync();
        try
        {
            var apiBase = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.First().TrimEnd('/') + "/api/";

            // A) Non-password route 202: start happens once, no password request, pending route saved.
            var statePathA = Path.Combine(tempRootA, "share", "ClubdeckMediaPlayer", "android-auth-state.json");
            var profilePathA = Path.Combine(tempRootA, "config", "Clubdeck", "profile.json");
            var argsA = new[] { "--android-login-password", "+15550100202", "--test-root", tempRootA, "--api-base", apiBase, "--password-stdin" };
            var (exitA, outA, errA) = await RunCliWithCapturedConsoleAsync(argsA, SyntheticPassword + "\n");
            Assert(exitA == 3, $"Expected exit 3 for non-password route, got {exitA}: {errA} {outA}");
            Assert(captured.Count == 1 && captured.Single().Path == "/api/start_phone_number_auth", "Non-password route must not send a password request");
            Assert(!File.Exists(profilePathA), "Non-password route wrote a profile");
            var pendingA = new AndroidAuthStateStore(statePathA).LoadOrCreate().Pending;
            Assert(pendingA?.PhoneNumber == "+15550100202" && pendingA.NextSequence == 202, "Non-password route pending state was not saved");
            var combinedA = outA + errA;
            Assert(combinedA.Contains("next_sequence=202", StringComparison.Ordinal), "Non-password route message missing next_sequence");
            Assert(!combinedA.Contains(SyntheticPassword, StringComparison.Ordinal), "Non-password route output leaked password");

            // B) Password route 165 + wrong password: start + one complete, exit 3, pending kept; no auto retry.
            var statePathB = Path.Combine(tempRootB, "share", "ClubdeckMediaPlayer", "android-auth-state.json");
            var profilePathB = Path.Combine(tempRootB, "config", "Clubdeck", "profile.json");
            var argsB = new[] { "--android-login-password", "+15550109999", "--test-root", tempRootB, "--api-base", apiBase, "--password-stdin" };
            var (exitB1, outB1, errB1) = await RunCliWithCapturedConsoleAsync(argsB, SyntheticPassword + "\n");
            Assert(exitB1 == 3, $"Wrong password expected exit 3, got {exitB1}: {errB1} {outB1}");
            Assert(captured.Count == 3, $"Expected start + exactly one complete after failed password; total captured={captured.Count}");
            Assert(captured.Last().Path == "/api/complete_password_auth", "Expected complete_password_auth attempt");
            Assert(!File.Exists(profilePathB), "Wrong password wrote a profile");
            var pendingB = new AndroidAuthStateStore(statePathB).LoadOrCreate().Pending;
            Assert(pendingB?.PhoneNumber == "+15550109999" && pendingB.NextSequence == 165, "Wrong password did not retain password-route pending login");
            var combinedB = outB1 + errB1;
            Assert(combinedB.Contains("attempts remaining: 2", StringComparison.Ordinal), "Attempts remaining not surfaced");
            Assert(!combinedB.Contains(SyntheticPassword, StringComparison.Ordinal), "Wrong password output leaked password");

            // C) Retry reuses active pending route: no new start call, one more complete, success.
            var (exitB2, outB2, errB2) = await RunCliWithCapturedConsoleAsync(argsB, SyntheticPassword + "\n");
            Assert(exitB2 == 0, $"Password retry failed {exitB2}: {errB2} {outB2}");
            Assert(captured.Count == 4, $"Retry should add only one complete_password_auth request; total captured={captured.Count}");
            Assert(captured.Count(c => c.Path == "/api/start_phone_number_auth") == 2, "Expected one start per test root only (no new start on retry)");
            Assert(captured.Count(c => c.Path == "/api/complete_password_auth") == 2, "Expected exactly two complete_password_auth calls (one failed, one successful)");
            Assert(File.Exists(profilePathB), "Successful retry did not write the isolated profile");
            var pendingAfter = new AndroidAuthStateStore(statePathB).LoadOrCreate().Pending;
            Assert(pendingAfter is null, "Successful retry did not clear pending login");
            Assert(!(outB2 + errB2).Contains(SyntheticPassword, StringComparison.Ordinal), "Retry output leaked password");
        }
        finally
        {
            await app.StopAsync();
            SafeDeleteDir(tempRootA);
            SafeDeleteDir(tempRootB);
        }
    }

    private static string StartResponseWithNextSequence(int nextSequence)
        => $"{{\"is_blocked\":false,\"num_digits\":6,\"use_flashcall\":false,\"flags\":[],\"next_sequence\":{nextSequence},\"is_low_sms_deliverability_country\":false}}";

    private static async Task TestCliSmsFallbackEndToEndAsync()
    {
        var tempRoot = CreateIsolatedTempDir("p55-sms-e2e");
        var builder = WebApplication.CreateBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.UseKestrel(o => o.Listen(IPAddress.Loopback, 0));
        await using var app = builder.Build();
        var captured = new ConcurrentQueue<(string Path, string Body)>();
        app.MapPost("/api/start_phone_number_auth", async (HttpContext ctx) =>
        {
            using var reader = new StreamReader(ctx.Request.Body);
            captured.Enqueue(("/api/start_phone_number_auth", await reader.ReadToEndAsync()));
            return Results.Text(StartResponseWithNextSequence(153), "application/json"); // VALIDATE_PHONE_NUMBER_SMS_CODE
        });
        app.MapPost("/api/complete_phone_number_auth", async (HttpContext ctx) =>
        {
            using var reader = new StreamReader(ctx.Request.Body);
            captured.Enqueue(("/api/complete_phone_number_auth", await reader.ReadToEndAsync()));
            return Results.Text(CompleteResponseJson, "application/json");
        });
        await app.StartAsync();
        try
        {
            var apiBase = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.First().TrimEnd('/') + "/api/";
            var profilePath = Path.Combine(tempRoot, "config", "Clubdeck", "profile.json");
            var statePath = Path.Combine(tempRoot, "share", "ClubdeckMediaPlayer", "android-auth-state.json");
            var args = new[] { "--android-login", "+15550109999", "--test-root", tempRoot, "--api-base", apiBase, "--code-stdin" };
            const string syntheticCode = "729184";

            var (exit, stdout, stderr) = await RunCliWithCapturedConsoleAsync(args, syntheticCode + "\n");
            Assert(exit == 0, $"SMS fallback CLI failed ({exit}): {stderr} {stdout}");
            Assert(captured.Count == 2, $"Expected start + complete_phone_number_auth, got {captured.Count}");
            var requests = captured.ToArray();
            Assert(requests[0].Path == "/api/start_phone_number_auth", $"Unexpected first path: {requests[0].Path}");
            Assert(requests[1].Path == "/api/complete_phone_number_auth", $"Unexpected second path: {requests[1].Path}");
            using (var startDoc = JsonDocument.Parse(requests[0].Body))
            {
                Assert(startDoc.RootElement.GetProperty("phone_number").GetString() == "+15550109999", "SMS start phone mismatch");
                Assert(!startDoc.RootElement.TryGetProperty("password", out _), "SMS start must not contain a password");
            }
            using (var completeDoc = JsonDocument.Parse(requests[1].Body))
            {
                Assert(completeDoc.RootElement.GetProperty("verification_code").GetString() == syntheticCode, "SMS complete code mismatch");
                Assert(completeDoc.RootElement.GetProperty("phone_number").GetString() == "+15550109999", "SMS complete phone mismatch");
                Assert(!completeDoc.RootElement.TryGetProperty("password", out _), "SMS complete must not contain a password");
            }
            Assert(File.Exists(profilePath), "SMS fallback did not write the isolated profile");
            Assert(!File.ReadAllText(statePath).Contains("+15550109999", StringComparison.Ordinal), "SMS fallback left pending phone after success");
            Assert(!stdout.Contains(syntheticCode, StringComparison.Ordinal) && !stderr.Contains(syntheticCode, StringComparison.Ordinal),
                "SMS fallback output echoed the verification code");
            Assert(!stdout.Contains(TestToken, StringComparison.Ordinal) && !stderr.Contains(TestToken, StringComparison.Ordinal),
                "SMS fallback output leaked auth_token");
        }
        finally
        {
            await app.StopAsync();
            SafeDeleteDir(tempRoot);
        }
    }

    private static async Task TestStartErrorDiagnosticsAndNoPendingAsync()
    {
        var tempRootA = CreateIsolatedTempDir("p54-start-200");
        var tempRootB = CreateIsolatedTempDir("p54-start-401");
        var builder = WebApplication.CreateBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.UseKestrel(o => o.Listen(IPAddress.Loopback, 0));
        await using var app = builder.Build();
        var captured = new ConcurrentQueue<(string Path, string Body)>();
        app.MapPost("/api/start_phone_number_auth", async (HttpContext ctx) =>
        {
            using var reader = new StreamReader(ctx.Request.Body);
            var body = await reader.ReadToEndAsync();
            captured.Enqueue(("/api/start_phone_number_auth", body));
            using var doc = JsonDocument.Parse(body);
            var phone = doc.RootElement.GetProperty("phone_number").GetString() ?? "";
            if (phone.EndsWith("0401", StringComparison.Ordinal))
            {
                return Results.Text(
                    "{\"success\":false,\"error_message\":\"login did not pass Token verification!\",\"error_code\":\"token_verification_failed\",\"number_of_attempts_remaining\":0}",
                    "application/json", statusCode: 401);
            }
            return Results.Text(
                "{\"success\":false,\"error_message\":\"login did not pass Token verification!\"}",
                "application/json", statusCode: 200);
        });
        app.MapPost("/api/complete_password_auth", async (HttpContext ctx) =>
        {
            using var reader = new StreamReader(ctx.Request.Body);
            captured.Enqueue(("/api/complete_password_auth", await reader.ReadToEndAsync()));
            return Results.Text(CompleteResponseJson, "application/json");
        });
        await app.StartAsync();
        try
        {
            var apiBase = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.First().TrimEnd('/') + "/api/";

            // A) HTTP 200 + success=false + error_message: the start_error branch. Must abort before
            //    pending save / password prompt / complete_password_auth, and keep "verification" readable.
            var statePathA = Path.Combine(tempRootA, "share", "ClubdeckMediaPlayer", "android-auth-state.json");
            var profilePathA = Path.Combine(tempRootA, "config", "Clubdeck", "profile.json");
            var argsA = new[] { "--android-login-password", "+15550109999", "--test-root", tempRootA, "--api-base", apiBase, "--password-stdin" };
            var (exitA, outA, errA) = await RunCliWithCapturedConsoleAsync(argsA, SyntheticPassword + "\n");
            Assert(exitA == 3, $"Start error should exit 3, got {exitA}: {errA} {outA}");
            Assert(captured.Count == 1 && captured.Single().Path == "/api/start_phone_number_auth",
                "Start error must not send a password request or any second request");
            var startBodyA = captured.Single().Body;
            Assert(!startBodyA.Contains(SyntheticPassword, StringComparison.Ordinal), "Password leaked into start_phone_number_auth");
            Assert(!startBodyA.Contains("\"password\"", StringComparison.Ordinal), "Start request must not contain a password field");
            var msgA = outA + errA;
            Assert(msgA.Contains("Android login failed: login did not pass Token verification! (HTTP 200)", StringComparison.Ordinal),
                $"Unexpected sanitized start error: {msgA}");
            Assert(!msgA.Contains("<REDACTED>", StringComparison.Ordinal), "Ordinary server wording was over-redacted");
            Assert(!msgA.Contains("error_code:", StringComparison.Ordinal), "Unexpected error_code for body without one");
            Assert(!msgA.Contains("attempts remaining:", StringComparison.Ordinal), "Unexpected attempts for body without one");
            Assert(!msgA.Contains(SyntheticPassword, StringComparison.Ordinal), "Start error output leaked the password");
            Assert(!File.Exists(profilePathA), "Start error wrote a profile");
            Assert(!File.Exists(statePathA), "Start error created pending state before the pending-save step");

            // B) HTTP 401 + error_message + error_code + attempts: server rejection on a non-2xx
            //    status must surface the same message plus HTTP status/error_code/attempts, still
            //    without pending/password/complete.
            var statePathB = Path.Combine(tempRootB, "share", "ClubdeckMediaPlayer", "android-auth-state.json");
            var profilePathB = Path.Combine(tempRootB, "config", "Clubdeck", "profile.json");
            var argsB = new[] { "--android-login-password", "+15550100401", "--test-root", tempRootB, "--api-base", apiBase, "--password-stdin" };
            var (exitB, outB, errB) = await RunCliWithCapturedConsoleAsync(argsB, SyntheticPassword + "\n");
            Assert(exitB == 3, $"HTTP 401 start error should exit 3, got {exitB}: {errB} {outB}");
            Assert(captured.Count == 2 && captured.Last().Path == "/api/start_phone_number_auth",
                "HTTP 401 start error must not send a password request");
            var msgB = outB + errB;
            Assert(msgB.Contains("Android login failed: login did not pass Token verification! (HTTP 401)", StringComparison.Ordinal),
                $"HTTP 401 sanitized error missing/incorrect: {msgB}");
            Assert(msgB.Contains("(error_code: token_verification_failed)", StringComparison.Ordinal), "error_code not surfaced in CLI error");
            Assert(msgB.Contains("[attempts remaining: 0]", StringComparison.Ordinal), "attempts remaining not surfaced in CLI error");
            Assert(!msgB.Contains("<REDACTED>", StringComparison.Ordinal), "Ordinary server wording was over-redacted (401)");
            Assert(!msgB.Contains(SyntheticPassword, StringComparison.Ordinal), "HTTP 401 error output leaked the password");
            Assert(!File.Exists(profilePathB), "HTTP 401 start error wrote a profile");
            Assert(!File.Exists(statePathB), "HTTP 401 start error created pending state");
        }
        finally
        {
            await app.StopAsync();
            SafeDeleteDir(tempRootA);
            SafeDeleteDir(tempRootB);
        }
    }

    private static AndroidAuthSession MakeSyntheticSession()
    {
        var raw = JsonNode.Parse(CompleteResponseJson)!.AsObject();
        return new AndroidAuthSession
        {
            UserId = 42424242,
            AuthToken = TestToken,
            Name = "Test User",
            Username = "testuser",
            PhotoUrl = "https://example.test/photo.jpg",
            IsVerified = true,
            IsOnboarding = false,
            RawResponse = raw
        };
    }

    private static async Task<(int ExitCode, string StdOut, string StdErr)> RunCliWithCapturedConsoleAsync(string[] args, string? stdin)
    {
        var oldIn = Console.In;
        var oldOut = Console.Out;
        var oldErr = Console.Error;
        var outWriter = new StringWriter();
        var errWriter = new StringWriter();
        try
        {
            if (stdin is not null) Console.SetIn(new StringReader(stdin));
            Console.SetOut(outWriter);
            Console.SetError(errWriter);
            var code = await AndroidAuthCli.RunAsync(args);
            return (code, outWriter.ToString(), errWriter.ToString());
        }
        finally
        {
            Console.SetIn(oldIn);
            Console.SetOut(oldOut);
            Console.SetError(oldErr);
        }
    }

    private sealed class FixedTimeProvider : TimeProvider
    {
        private readonly DateTimeOffset _now;
        public FixedTimeProvider(DateTimeOffset now) => _now = now;
        public override DateTimeOffset GetUtcNow() => _now;
    }

    private static AndroidDeviceProfile CreateDevice() => new()
    {
        DeviceId = FixedDeviceId,
        Manufacturer = "Google",
        Model = "Pixel 8",
        OsRelease = "15",
        SdkInt = 35,
        Locale = "en_US",
        AcceptLanguage = "en-US",
        Keyboards = "com.example.Keyboard_1-2!",
        StorefrontCountryCode = "US",
        AppVersion = "26.12.17",
        AppBuild = "1039709",
        SessionId = FixedSessionId
    };

    private static HttpResponseMessage JsonResponse(HttpStatusCode status, string json)
        => new(status) { Content = new StringContent(json, Encoding.UTF8, "application/json") };

    private static void AssertHeader(CapturedRequest request, string name, string expected)
    {
        Assert(request.Headers.TryGetValue(name, out var actual),
            $"Missing header {name}. Present: {string.Join(", ", request.Headers.Keys)}");
        Assert(actual == expected, $"Header {name}: expected '{expected}', got '{actual}'");
    }

    private static async Task<T> AssertThrowsAsync<T>(Func<Task> action) where T : Exception
    {
        try
        {
            await action();
        }
        catch (T ex)
        {
            return ex;
        }
        throw new InvalidOperationException($"Expected {typeof(T).Name} but no exception was thrown.");
    }

    private static string CreateIsolatedTempDir(string prefix)
    {
        var path = Path.Combine(Path.GetTempPath(), $"cdmp-p5test-{prefix}-{Guid.NewGuid():N}");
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

    private sealed class CapturedRequest
    {
        public HttpMethod Method { get; init; } = HttpMethod.Get;
        public string Uri { get; init; } = "";
        public Dictionary<string, string> Headers { get; init; } = new(StringComparer.OrdinalIgnoreCase);
        public string? Body { get; init; }
    }

    private sealed class MockHttpHandler : HttpMessageHandler
    {
        private readonly Func<CapturedRequest, HttpResponseMessage> _responder;

        public MockHttpHandler(Func<CapturedRequest, HttpResponseMessage> responder)
        {
            _responder = responder;
        }

        public List<CapturedRequest> Requests { get; } = new();

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var header in request.Headers)
                headers[header.Key] = string.Join(", ", header.Value);

            var body = request.Content is null
                ? null
                : await request.Content.ReadAsStringAsync(cancellationToken);

            var captured = new CapturedRequest
            {
                Method = request.Method,
                Uri = request.RequestUri?.ToString() ?? "",
                Headers = headers,
                Body = body
            };
            Requests.Add(captured);
            return _responder(captured);
        }
    }
}
