using System.Text.RegularExpressions;

namespace Clubdeck.Cloud.Host.Logging;

/// <summary>
/// Redacts Telegram bot tokens, bearer/Token authorization values, sensitive named JSON/value
/// fields (including the <c>tokens.auth</c> shape used by profile.json), and E.164 phone numbers
/// before logging.
/// </summary>
public static partial class SecretRedactor
{
    [GeneratedRegex(@"(?:(?<=bot)|\b)\d{7,12}:[A-Za-z0-9_-]{25,}\b", RegexOptions.CultureInvariant)]
    private static partial Regex TelegramTokenRegex();

    [GeneratedRegex(@"(?i)\bBearer\s+[A-Za-z0-9._~+/=-]{8,}", RegexOptions.CultureInvariant)]
    private static partial Regex BearerHeaderRegex();

    // A Token-scheme credential is normally a long random value (usually containing digits or
    // symbols). A server error can instead read e.g. "login did not pass Token verification!".
    // Short all-letter values (<16 chars) are therefore treated as ordinary English words and left
    // readable; values of 16+ characters or containing a digit/symbol are still redacted.
    [GeneratedRegex(@"(?i)\bToken\s+(?:(?=[A-Za-z0-9._~+/=-]*(?:[0-9_~+/=.-]))[A-Za-z0-9._~+/=-]{8,}|[A-Za-z0-9._~+/=-]{16,})", RegexOptions.CultureInvariant)]
    private static partial Regex TokenSchemeRegex();

    // Covers flat and nested JSON keys, unquoted key=value pairs, quoted and unquoted values.
    // "auth" is included so {"tokens":{"auth":"..."}} (the exact profile.json layout) is scrubbed;
    // "password" is included for the Phase 5.4 password-login path.
    [GeneratedRegex(@"(?i)(?<![A-Za-z0-9_])((""?(?:Token|token|auth_token|access_token|refresh_token|id_token|session_token|auth|passphrase|password|passwd|new_password|current_password|confirm_password|verification_code|sms_code|flashcall_guid|safety_net_nonce|safety_net_response|integrity_nonce|integrity_response|rc_token|deep_link_url)""?)\s*[:=]\s*""?)[^\s,""&';]+", RegexOptions.CultureInvariant)]
    private static partial Regex NamedSecretRegex();

    // Normalized E.164 numbers (+[1-9] followed by 7..14 digits). Phone is PII and should not be
    // written into diagnostics; userId-only digits (without a leading +) are left untouched.
    [GeneratedRegex(@"(?<![A-Za-z0-9])\+[1-9]\d{7,14}(?![A-Za-z0-9])", RegexOptions.CultureInvariant)]
    private static partial Regex E164PhoneRegex();

    public static string Sanitize(string? input)
    {
        if (string.IsNullOrEmpty(input)) return string.Empty;

        // A JSON document embedded as a string (or an exception message quoting one) escapes its
        // quotes as \". Normalize them for matching so the named-secret regex can see the key.
        // This intentionally only feeds logs/diagnostics, never a JSON parser.
        var s = input.Contains("\\\"", StringComparison.Ordinal)
            ? input.Replace("\\\"", "\"", StringComparison.Ordinal)
            : input;

        s = TelegramTokenRegex().Replace(s, "<REDACTED_TG_TOKEN>");
        s = BearerHeaderRegex().Replace(s, "Bearer <REDACTED>");
        s = TokenSchemeRegex().Replace(s, "Token <REDACTED>");
        s = NamedSecretRegex().Replace(s, "$1<REDACTED>");
        s = E164PhoneRegex().Replace(s, "+<REDACTED_PHONE>");
        return s;
    }
}
