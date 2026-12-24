using System.Globalization;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace Clubdeck.Linux.Core.AndroidAuth;

/// <summary>
/// Device and client identity sent with Clubhouse API calls, mirroring the values read by
/// ClubhouseNetworkInterceptor in the Android client (app build 1039709 / version 26.12.17).
/// These values are persisted so the same synthetic Android device is presented across logins.
/// </summary>
public sealed class AndroidDeviceProfile
{
    public string DeviceId { get; set; } = Guid.NewGuid().ToString();
    public string Manufacturer { get; set; } = "Google";
    public string Model { get; set; } = "Pixel 8";
    public string OsRelease { get; set; } = "15";
    public int SdkInt { get; set; } = 35;
    public string Locale { get; set; } = "en_US";
    public string AcceptLanguage { get; set; } = "en-US";
    public string Keyboards { get; set; } = "com.google.android.inputmethod.latin";
    public string? StorefrontCountryCode { get; set; } = "US";
    public string AppVersion { get; set; } = "26.12.17";
    public string AppBuild { get; set; } = "1039709";
    public string? SessionId { get; set; }

    [JsonIgnore]
    public string UserAgent => $"clubhouse/android/{AppBuild} (Android {OsRelease}; API {SdkInt})";

    public void EnsureDefaults()
    {
        if (string.IsNullOrWhiteSpace(DeviceId)) DeviceId = Guid.NewGuid().ToString();
        if (string.IsNullOrWhiteSpace(Manufacturer)) Manufacturer = "Google";
        if (string.IsNullOrWhiteSpace(Model)) Model = "Pixel 8";
        if (string.IsNullOrWhiteSpace(OsRelease)) OsRelease = "15";
        if (SdkInt <= 0) SdkInt = 35;
        if (string.IsNullOrWhiteSpace(Locale)) Locale = "en_US";
        if (string.IsNullOrWhiteSpace(AcceptLanguage)) AcceptLanguage = "en-US";
        if (string.IsNullOrWhiteSpace(Keyboards)) Keyboards = "com.google.android.inputmethod.latin";
        if (string.IsNullOrWhiteSpace(AppVersion)) AppVersion = "26.12.17";
        if (string.IsNullOrWhiteSpace(AppBuild)) AppBuild = "1039709";
        if (string.IsNullOrWhiteSpace(SessionId)) SessionId = Guid.NewGuid().ToString();
    }
}

public static partial class AndroidAuthInput
{
    [GeneratedRegex(@"[\s()\-]")]
    private static partial Regex PhoneSeparators();

    [GeneratedRegex(@"\A\+[1-9]\d{7,14}\z")]
    private static partial Regex E164Like();

    /// <summary>
    /// Accepts E.164 numbers (optionally formatted with spaces, dashes or parentheses).
    /// A number without a leading '+' is accepted only when it is already a full international
    /// number ending up in the 8..15 digit E.164 range; no country code is inferred.
    /// </summary>
    public static string NormalizePhoneNumber(string? phoneNumber)
    {
        if (string.IsNullOrWhiteSpace(phoneNumber))
            throw new ArgumentException("A phone number is required.", nameof(phoneNumber));

        var normalized = PhoneSeparators().Replace(phoneNumber.Trim(), "");
        if (normalized.Length > 0 && normalized.All(char.IsAsciiDigit) && normalized.Length is >= 8 and <= 15)
            normalized = "+" + normalized;

        if (!E164Like().IsMatch(normalized))
            throw new ArgumentException(
                "Phone number must include the country code in E.164 format (for example +15551234567).",
                nameof(phoneNumber));

        return normalized;
    }

    public static string NormalizeVerificationCode(string? code)
    {
        if (string.IsNullOrWhiteSpace(code))
            throw new ArgumentException("The SMS verification code is required.", nameof(code));

        var normalized = new string(code.Where(c => !char.IsWhiteSpace(c) && c != '-').ToArray());
        if (normalized.Length is < 4 or > 8 || !normalized.All(char.IsAsciiDigit))
            throw new ArgumentException("The SMS verification code must contain 4 to 8 digits.", nameof(code));

        return normalized;
    }
}

/// <summary>Parsed response of POST start_phone_number_auth. Never contains an auth token.</summary>
public sealed class AndroidStartAuthResult
{
    public bool IsBlocked { get; init; }
    public int? NumDigits { get; init; }
    public bool? UseFlashcall { get; init; }
    public IReadOnlyList<string> Flags { get; init; } = Array.Empty<string>();
    /// <summary>
    /// Server-selected next onboarding step (SourceLocation wire code). 165 = LOGIN_PASSWORD_COLLECTION
    /// and 185 = ONBOARDING_NON_CORE_PASSWORD_CONFIRMATION_LOGIN route the Android UI to password entry;
    /// 202 = ONBOARDING_PASSWORD_LOGIN_INFO is an information screen, not password sign-in.
    /// </summary>
    public int? NextSequence { get; init; }
    public bool? IsLowSmsDeliverabilityCountry { get; init; }
    public string? PhoneNumberErrorMessage { get; init; }
    public string? SessionId { get; init; }
    public string? Email { get; init; }

    public override string ToString()
        => $"AndroidStartAuthResult(IsBlocked={IsBlocked}, NumDigits={NumDigits?.ToString(CultureInfo.InvariantCulture) ?? "?"}, SessionIdPresent={!string.IsNullOrEmpty(SessionId)})";
}

/// <summary>
/// Authenticated Clubhouse session returned by complete_phone_number_auth. AuthToken is kept
/// out of ToString so accidental logging cannot disclose it.
/// </summary>
public sealed class AndroidAuthSession
{
    public long UserId { get; init; }
    public string AuthToken { get; init; } = "";
    public string Name { get; init; } = "";
    public string? Username { get; init; }
    public string? PhotoUrl { get; init; }
    public string? ShareUrl { get; init; }
    public bool IsVerified { get; init; }
    public bool IsOnboarding { get; init; }
    public string? SessionId { get; init; }
    public string? PostOnboardingUrl { get; init; }
    public int? AttemptsRemaining { get; init; }
    public string? NoAttemptsRemainingMessage { get; init; }
    public IReadOnlyList<string> FeatureFlags { get; init; } = Array.Empty<string>();

    /// <summary>Full JSON response, including auth_token, used to build profile.json's _debug block.</summary>
    public JsonObject RawResponse { get; init; } = new();

    public override string ToString()
        => $"AndroidAuthSession(UserId={UserId}, Username='{Username}', IsVerified={IsVerified}, IsOnboarding={IsOnboarding})";
}

public sealed class PendingAndroidLogin
{
    public string PhoneNumber { get; set; } = "";
    public DateTimeOffset RequestedAtUtc { get; set; }
    /// <summary>
    /// Routing hint returned by start_phone_number_auth (not sensitive). Lets a password retry
    /// reuse the active pending phone login without another start/SMS request.
    /// </summary>
    public int? NextSequence { get; set; }
}

/// <summary>
/// Optional fields from the Android complete_phone_number_auth and complete_password_auth
/// request models. They are populated only with genuine values supplied by the operator (for
/// example from a real Android device's Play Integrity/Google Play services flow). The client
/// never fabricates attestation, and null fields are omitted from the JSON body.
/// </summary>
public sealed class AndroidAuthAttestation
{
    public string? SafetyNetNonce { get; set; }
    public string? SafetyNetResponse { get; set; }
    public string? IntegrityNonce { get; set; }
    public string? IntegrityResponse { get; set; }
    public string? RcToken { get; set; }
    public string? DeepLinkUrl { get; set; }
    public bool? ContactPermissionStatus { get; set; }
    public bool? NotificationPermissionStatus { get; set; }
    public bool? MicrophonePermissionStatus { get; set; }

    public bool HasAttestationTokens =>
        !string.IsNullOrWhiteSpace(SafetyNetNonce) ||
        !string.IsNullOrWhiteSpace(SafetyNetResponse) ||
        !string.IsNullOrWhiteSpace(IntegrityNonce) ||
        !string.IsNullOrWhiteSpace(IntegrityResponse) ||
        !string.IsNullOrWhiteSpace(RcToken);

    public bool IsEmpty =>
        !HasAttestationTokens &&
        string.IsNullOrWhiteSpace(DeepLinkUrl) &&
        ContactPermissionStatus is null &&
        NotificationPermissionStatus is null &&
        MicrophonePermissionStatus is null;

    /// <summary>Never render attestation values; they are authentication material.</summary>
    public override string ToString() => "AndroidAuthAttestation(<redacted>)";
}

/// <summary>Local, mode-600 state shared by the separated login-start / login-complete commands.</summary>
public sealed class AndroidAuthState
{
    public AndroidDeviceProfile Device { get; set; } = new();
    public PendingAndroidLogin? Pending { get; set; }
}

public sealed class AndroidAuthException : Exception
{
    public AndroidAuthException(
        string message,
        int statusCode = 0,
        string? errorCode = null,
        int? attemptsRemaining = null)
        : base(message)
    {
        StatusCode = statusCode;
        ErrorCode = errorCode;
        AttemptsRemaining = attemptsRemaining;
    }

    public int StatusCode { get; }
    public string? ErrorCode { get; }
    public int? AttemptsRemaining { get; }
}
