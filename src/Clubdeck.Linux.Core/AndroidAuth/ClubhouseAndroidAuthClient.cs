using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Clubdeck.Linux.Core.AndroidAuth;

/// <summary>
/// Implements the Clubhouse Android sign-in protocol reconstructed from APK 26.12.17:
///
///   POST start_phone_number_auth      { phone_number, force_sms?, tokens? }
///   POST resend_phone_number_auth     { phone_number }
///   POST complete_phone_number_auth   { phone_number, verification_code, ...attestation? }
///   POST complete_password_auth       { password, phone_number, ...attestation? }
///
/// It also reproduces the CH-* headers and the "Token &lt;auth_token&gt;" authorization
/// scheme added by ClubhouseNetworkInterceptor (sl1) in the Android client.
/// Optional Play Integrity/SafetyNet/permission fields are sent only when the caller supplies
/// genuine values through <see cref="AndroidAuthAttestation"/>; nothing is fabricated.
/// </summary>
public sealed class ClubhouseAndroidAuthClient : IDisposable
{
    public const string DefaultBaseUrl = "https://www.clubhouseapi.com/api/";

    // Endpoint strings verified against Clubhouse Android 26.12.17 ClubhouseApi.java.
    public const string StartEndpoint = "start_phone_number_auth";
    public const string ResendEndpoint = "resend_phone_number_auth";
    public const string CompletePhoneAuthEndpoint = "complete_phone_number_auth";
    public const string CompletePasswordAuthEndpoint = "complete_password_auth";

    private static readonly Regex KeyboardFilter = new("[^A-Za-z _-]", RegexOptions.Compiled);

    private readonly HttpClient _http;
    private readonly bool _ownsHttpClient;
    private readonly Uri _baseUri;
    private readonly AndroidDeviceProfile _device;

    public ClubhouseAndroidAuthClient(
        AndroidDeviceProfile device,
        string? baseUrl = null,
        HttpClient? httpClient = null)
    {
        _device = device ?? throw new ArgumentNullException(nameof(device));
        _device.EnsureDefaults();

        var url = string.IsNullOrWhiteSpace(baseUrl) ? DefaultBaseUrl : baseUrl.Trim();
        if (!url.EndsWith('/')) url += "/";
        if (!Uri.TryCreate(url, UriKind.Absolute, out var parsed) ||
            (parsed.Scheme != Uri.UriSchemeHttps && parsed.Scheme != Uri.UriSchemeHttp))
        {
            throw new ArgumentException("Clubhouse API base URL must be an absolute http(s) URL.", nameof(baseUrl));
        }
        _baseUri = parsed;

        if (httpClient is null)
        {
            _http = new HttpClient { Timeout = TimeSpan.FromSeconds(30) };
            _ownsHttpClient = true;
        }
        else
        {
            _http = httpClient;
        }
    }

    public AndroidDeviceProfile Device => _device;

    public async Task<AndroidStartAuthResult> StartPhoneNumberAuthAsync(
        string phoneNumber,
        bool forceSms = false,
        CancellationToken cancellationToken = default,
        AndroidAuthAttestation? attestation = null)
    {
        var phone = AndroidAuthInput.NormalizePhoneNumber(phoneNumber);
        var body = new JsonObject { ["phone_number"] = phone };
        if (forceSms) body["force_sms"] = true;
        var tokens = BuildAttestationTokens(attestation);
        if (tokens is not null) body["tokens"] = tokens;

        using var doc = await SendForJsonAsync(StartEndpoint, body, null, cancellationToken)
            .ConfigureAwait(false);
        var root = doc.RootElement;

        if (TryReadBool(root, "success") == false)
            throw CreateServerBodyError(root, 200);

        return new AndroidStartAuthResult
        {
            IsBlocked = TryReadBool(root, "is_blocked") ?? false,
            NumDigits = TryReadInt(root, "num_digits"),
            UseFlashcall = TryReadBool(root, "use_flashcall"),
            Flags = ReadStringArray(root, "flags"),
            NextSequence = TryReadInt(root, "next_sequence"),
            IsLowSmsDeliverabilityCountry = TryReadBool(root, "is_low_sms_deliverability_country"),
            PhoneNumberErrorMessage = TryReadString(root, "phone_number_error_message"),
            SessionId = TryReadString(root, "session_id"),
            Email = TryReadString(root, "email")
        };
    }

    public async Task ResendPhoneNumberAuthAsync(string phoneNumber, CancellationToken cancellationToken = default)
    {
        var phone = AndroidAuthInput.NormalizePhoneNumber(phoneNumber);
        var body = new JsonObject { ["phone_number"] = phone };
        using var doc = await SendForJsonAsync(ResendEndpoint, body, null, cancellationToken)
            .ConfigureAwait(false);
        if (TryReadBool(doc.RootElement, "success") == false)
            throw CreateServerBodyError(doc.RootElement, 200);
    }

    public async Task<AndroidAuthSession> CompletePhoneNumberAuthAsync(
        string phoneNumber,
        string verificationCode,
        CancellationToken cancellationToken = default,
        AndroidAuthAttestation? attestation = null)
    {
        var phone = AndroidAuthInput.NormalizePhoneNumber(phoneNumber);
        var code = AndroidAuthInput.NormalizeVerificationCode(verificationCode);

        var body = new JsonObject
        {
            ["verification_code"] = code,
            ["phone_number"] = phone
        };
        AddCompleteAuthFields(body, attestation);

        using var doc = await SendForJsonAsync(CompletePhoneAuthEndpoint, body, null, cancellationToken)
            .ConfigureAwait(false);
        return ReadCompleteAuthSession(doc.RootElement);
    }

    /// <summary>
    /// Clubhouse 26.12.17 password sign-in: POST complete_password_auth using the exact
    /// CompletePasswordAuthRequest field names (password, phone_number, optional attestation).
    /// The password is never logged and is never included in an exception message; callers must
    /// supply it from a hidden prompt or stdin (never command-line arguments).
    /// </summary>
    public async Task<AndroidAuthSession> CompletePasswordAuthAsync(
        string phoneNumber,
        string password,
        CancellationToken cancellationToken = default,
        AndroidAuthAttestation? attestation = null)
    {
        var phone = AndroidAuthInput.NormalizePhoneNumber(phoneNumber);
        if (string.IsNullOrEmpty(password))
            throw new ArgumentException("The Clubhouse password is required.", nameof(password));
        if (password.Length > 1024)
            throw new ArgumentException("The Clubhouse password is too long.", nameof(password));

        // Serialization order and names mirror CompletePasswordAuthRequest.kt in APK 26.12.17.
        var body = new JsonObject
        {
            ["password"] = password,
            ["phone_number"] = phone
        };
        AddCompleteAuthFields(body, attestation);

        using var doc = await SendForJsonAsync(CompletePasswordAuthEndpoint, body, null, cancellationToken)
            .ConfigureAwait(false);
        return ReadCompleteAuthSession(doc.RootElement);
    }

    /// <summary>
    /// Parses the shared CompleteAuthResponse model (used by both complete_phone_number_auth
    /// and complete_password_auth) exactly as the Android client consumes it.
    /// </summary>
    private static AndroidAuthSession ReadCompleteAuthSession(JsonElement root)
    {
        if (TryReadBool(root, "success") != true)
            throw CreateServerBodyError(root, 200);

        var token = TryReadString(root, "auth_token");
        if (string.IsNullOrWhiteSpace(token))
            throw new AndroidAuthException("Clubhouse accepted the request but returned no auth_token.", 200);

        if (!root.TryGetProperty("user_profile", out var userElement) || userElement.ValueKind != JsonValueKind.Object)
            throw new AndroidAuthException("Clubhouse returned no user_profile for the authenticated session.", 200);

        var userId = TryReadLong(userElement, "user_id") ?? 0;
        if (userId <= 0)
            throw new AndroidAuthException("Clubhouse returned an invalid user id for the authenticated session.", 200);

        return new AndroidAuthSession
        {
            UserId = userId,
            AuthToken = token,
            Name = TryReadString(userElement, "name") ?? "",
            Username = TryReadString(userElement, "username"),
            PhotoUrl = TryReadString(userElement, "photo_url"),
            ShareUrl = TryReadString(userElement, "share_url"),
            IsVerified = TryReadBool(root, "is_verified") ?? false,
            IsOnboarding = TryReadBool(root, "is_onboarding") ?? false,
            SessionId = TryReadString(root, "session_id"),
            PostOnboardingUrl = TryReadString(root, "post_onboarding_url"),
            AttemptsRemaining = TryReadInt(root, "number_of_attempts_remaining"),
            NoAttemptsRemainingMessage = TryReadString(root, "no_attempts_remaining_message"),
            FeatureFlags = ReadStringArray(root, "feature_flags"),
            RawResponse = JsonNode.Parse(root.GetRawText())!.AsObject()
        };
    }

    private async Task<JsonDocument> SendForJsonAsync(
        string endpoint,
        JsonObject? body,
        AndroidAuthSession? session,
        CancellationToken cancellationToken)
    {
        using var request = CreateRequest(HttpMethod.Post, endpoint, body, session);
        using var response = await _http
            .SendAsync(request, HttpCompletionOption.ResponseContentRead, cancellationToken)
            .ConfigureAwait(false);

        var responseText = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
            throw CreateHttpError(response.StatusCode, responseText);

        if (string.IsNullOrWhiteSpace(responseText))
            throw new AndroidAuthException("Clubhouse API returned an empty response.", (int)response.StatusCode);

        try
        {
            var doc = JsonDocument.Parse(responseText);
            if (doc.RootElement.ValueKind != JsonValueKind.Object)
            {
                doc.Dispose();
                throw new AndroidAuthException("Clubhouse API returned an unexpected JSON shape.", (int)response.StatusCode);
            }
            return doc;
        }
        catch (JsonException)
        {
            throw new AndroidAuthException("Clubhouse API returned a non-JSON response.", (int)response.StatusCode);
        }
    }

    private HttpRequestMessage CreateRequest(
        HttpMethod method,
        string endpoint,
        JsonObject? body,
        AndroidAuthSession? session)
    {
        var request = new HttpRequestMessage(method, new Uri(_baseUri, endpoint));

        TryAddHeader(request, "Accept", "application/json");
        TryAddHeader(request, "User-Agent", _device.UserAgent);
        TryAddHeader(request, "CH-AppBuild", _device.AppBuild);
        TryAddHeader(request, "CH-AppVersion", _device.AppVersion);
        TryAddHeader(request, "CH-DeviceId", _device.DeviceId);
        TryAddHeader(request, "CH-DeviceMfr", _device.Manufacturer);
        TryAddHeader(request, "CH-DeviceModel", _device.Model);
        TryAddHeader(request, "CH-Locale", _device.Locale);
        TryAddHeader(request, "CH-Keyboards", KeyboardFilter.Replace(_device.Keyboards, ""));
        TryAddHeader(request, "CH-Session-Id", _device.SessionId);
        TryAddHeader(request, "CH-Storefront-Country-Code", _device.StorefrontCountryCode);
        TryAddHeader(request, "Accept-Language", _device.AcceptLanguage);

        if (session is not null)
        {
            TryAddHeader(request, "CH-UserID", session.UserId.ToString(CultureInfo.InvariantCulture));
            TryAddHeader(request, "Authorization", "Token " + session.AuthToken);
        }

        if (body is not null)
        {
            request.Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json");
        }

        return request;
    }

    private static void TryAddHeader(HttpRequestMessage request, string name, string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return;
        request.Headers.TryAddWithoutValidation(name, value);
    }

    private static AndroidAuthException CreateHttpError(HttpStatusCode statusCode, string? responseText)
    {
        string? message = null;
        string? errorCode = null;
        int? attemptsRemaining = null;

        if (!string.IsNullOrWhiteSpace(responseText))
        {
            try
            {
                using var doc = JsonDocument.Parse(responseText);
                if (doc.RootElement.ValueKind == JsonValueKind.Object)
                {
                    var root = doc.RootElement;
                    message = TryReadString(root, "error_message")
                              ?? TryReadString(root, "no_attempts_remaining_message")
                              ?? TryReadString(root, "message");
                    errorCode = TryReadString(root, "error_code");
                    attemptsRemaining = TryReadInt(root, "number_of_attempts_remaining");
                }
            }
            catch (JsonException)
            {
                // Do not put a raw (possibly large/HTML) error body into exceptions or logs.
            }
        }

        return new AndroidAuthException(
            string.IsNullOrWhiteSpace(message) ? $"Clubhouse API returned HTTP {(int)statusCode}." : message!,
            (int)statusCode,
            errorCode,
            attemptsRemaining);
    }

    private static AndroidAuthException CreateServerBodyError(JsonElement root, int statusCode)
    {
        var message = TryReadString(root, "error_message")
                      ?? TryReadString(root, "no_attempts_remaining_message")
                      ?? TryReadString(root, "message");
        var attempts = TryReadInt(root, "number_of_attempts_remaining");
        var errorCode = TryReadString(root, "error_code");

        if (string.IsNullOrWhiteSpace(message))
        {
            message = attempts is not null
                ? $"Clubhouse did not accept the request ({attempts} attempt(s) remaining)."
                : "Clubhouse did not accept the request.";
        }

        return new AndroidAuthException(message!, statusCode, errorCode, attempts);
    }

    /// <summary>
    /// Adds optional CompletePhoneNumberAuthRequest/CompletePasswordAuthRequest fields. Kotlin
    /// serialization omits null optional fields; we mirror that by only adding non-blank values.
    /// </summary>
    private static void AddCompleteAuthFields(JsonObject body, AndroidAuthAttestation? attestation)
    {
        if (attestation is null) return;

        AddIfPresent(body, "safety_net_nonce", attestation.SafetyNetNonce);
        AddIfPresent(body, "safety_net_response", attestation.SafetyNetResponse);
        AddIfPresent(body, "integrity_nonce", attestation.IntegrityNonce);
        AddIfPresent(body, "integrity_response", attestation.IntegrityResponse);
        AddIfPresent(body, "rc_token", attestation.RcToken);
        AddIfPresent(body, "deep_link_url", attestation.DeepLinkUrl);
        if (attestation.ContactPermissionStatus is { } contact) body["contact_permission_status"] = contact;
        if (attestation.NotificationPermissionStatus is { } notification) body["notification_permission_status"] = notification;
        if (attestation.MicrophonePermissionStatus is { } microphone) body["microphone_permission_status"] = microphone;
    }

    /// <summary>StartPhoneNumberAuthRequest's optional "tokens" object (AttestationRequest).</summary>
    private static JsonObject? BuildAttestationTokens(AndroidAuthAttestation? attestation)
    {
        if (attestation is null || !attestation.HasAttestationTokens) return null;

        var tokens = new JsonObject();
        AddIfPresent(tokens, "safety_net_nonce", attestation.SafetyNetNonce);
        AddIfPresent(tokens, "safety_net_response", attestation.SafetyNetResponse);
        AddIfPresent(tokens, "integrity_nonce", attestation.IntegrityNonce);
        AddIfPresent(tokens, "integrity_response", attestation.IntegrityResponse);
        AddIfPresent(tokens, "rc_token", attestation.RcToken);
        return tokens.Count == 0 ? null : tokens;
    }

    private static void AddIfPresent(JsonObject body, string name, string? value)
    {
        if (!string.IsNullOrWhiteSpace(value)) body[name] = value;
    }

    private static string? TryReadString(JsonElement parent, string name)
        => parent.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;

    private static bool? TryReadBool(JsonElement parent, string name)
    {
        if (!parent.TryGetProperty(name, out var value)) return null;
        return value.ValueKind switch
        {
            JsonValueKind.True => true,
            JsonValueKind.False => false,
            _ => null
        };
    }

    private static int? TryReadInt(JsonElement parent, string name)
    {
        if (!parent.TryGetProperty(name, out var value)) return null;
        if (value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out var number)) return number;
        if (value.ValueKind == JsonValueKind.String &&
            int.TryParse(value.GetString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed))
            return parsed;
        return null;
    }

    private static long? TryReadLong(JsonElement parent, string name)
    {
        if (!parent.TryGetProperty(name, out var value)) return null;
        if (value.ValueKind == JsonValueKind.Number && value.TryGetInt64(out var number)) return number;
        if (value.ValueKind == JsonValueKind.String &&
            long.TryParse(value.GetString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed))
            return parsed;
        return null;
    }

    private static IReadOnlyList<string> ReadStringArray(JsonElement parent, string name)
    {
        if (!parent.TryGetProperty(name, out var value) || value.ValueKind != JsonValueKind.Array)
            return Array.Empty<string>();

        var result = new List<string>();
        foreach (var item in value.EnumerateArray())
        {
            if (item.ValueKind == JsonValueKind.String && item.GetString() is { } s)
                result.Add(s);
        }
        return result;
    }

    public void Dispose()
    {
        if (_ownsHttpClient) _http.Dispose();
    }
}
