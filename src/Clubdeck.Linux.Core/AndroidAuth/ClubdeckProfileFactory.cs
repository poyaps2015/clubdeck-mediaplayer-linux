using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using Clubdeck.Linux.Core.Bootstrap;

namespace Clubdeck.Linux.Core.AndroidAuth;

/// <summary>
/// Builds a Clubdeck-compatible profile.json from an authenticated Android session.
///
/// The Android complete_phone_number_auth response supplies the user profile and auth_token.
/// Clubdeck's Electron renderer additionally expects the static client configuration that its
/// own login screen stores next to those tokens (apiRoot, Agora/PubNub client keys, user agents,
/// locale, etc.). Those defaults are public client constants recovered from the existing working
/// profile and the Android APK. If a previous profile is supplied as a template, its static
/// values are preserved, which also makes re-login safe for an existing installation.
/// </summary>
public static class ClubdeckProfileFactory
{
    public const string DefaultApiRoot = "https://www.clubhouseapi.com/api";
    public const string DefaultUserAgent = "clubhouse/android";
    public const string DefaultUserAgentStatic = "clubhouse/3375 (iPhone; iOS 17.1.2; Scale/3.00)";
    public const string DefaultAppVersion = "24.01.02";
    public const string DefaultAppBuild = "3375";
    public const string DefaultAgoraKey = "938de3e8055e42b281bb8c6f69c21f78";
    public const string DefaultPubNubRoot = "https://clubhouse.pubnub.com";
    public const string DefaultPubNubPubKey = "pub-c-6878d382-5ae6-4494-9099-f930f938868b";
    // Verified against Clubhouse Android 26.12.17 (defpackage.zx.i()) and the working
    // production profile. Do not change without the same evidence.
    public const string DefaultPubNubSubKey = "sub-c-a4abea84-9ca3-11ea-8e71-f2b83ac9263d";
    public const string DefaultPubNubSdk = "PubNFub-ObjC-iOS/4.15.11";
    public const string DefaultLanguages = "en-US";
    public const string DefaultLocale = "en_US";
    public const string DefaultAcceptLanguages = "en-US;q=1";

    private static readonly JsonSerializerOptions OutputOptions = new()
    {
        WriteIndented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    public static string BuildProfileJson(
        AndroidAuthSession session,
        AndroidDeviceProfile device,
        string? timeZoneId = null,
        string? templateProfileJson = null)
    {
        ArgumentNullException.ThrowIfNull(session);
        ArgumentNullException.ThrowIfNull(device);
        device.EnsureDefaults();

        var template = TryParseTemplate(templateProfileJson);
        var templateUser = template?["user"] as JsonObject;
        var templateUserId = TryReadUserId(templateUser);

        var user = session.RawResponse["user_profile"]?.DeepClone() as JsonObject ?? new JsonObject();
        user["user_id"] = session.UserId;
        if (string.IsNullOrEmpty(ReadString(user, "name")) && !string.IsNullOrEmpty(session.Name))
            user["name"] = session.Name;
        if (string.IsNullOrEmpty(ReadString(user, "username")) && !string.IsNullOrEmpty(session.Username))
            user["username"] = session.Username;
        if (string.IsNullOrEmpty(ReadString(user, "photo_url")) && !string.IsNullOrEmpty(session.PhotoUrl))
            user["photo_url"] = session.PhotoUrl;

        var shareUrl = session.ShareUrl;
        if (string.IsNullOrWhiteSpace(shareUrl) && templateUser is not null && templateUserId == session.UserId)
            shareUrl = ReadString(templateUser, "share_url");
        if (string.IsNullOrWhiteSpace(shareUrl) && !string.IsNullOrWhiteSpace(session.Username))
            shareUrl = "https://www.clubhouse.com/@" + Uri.EscapeDataString(session.Username!);
        if (!string.IsNullOrWhiteSpace(shareUrl))
            user["share_url"] = shareUrl;

        var debug = session.RawResponse.DeepClone().AsObject();
        if (debug["user_profile"] is JsonObject debugUser && !string.IsNullOrWhiteSpace(shareUrl))
            debugUser["share_url"] = shareUrl;

        var effectiveTimeZone = !string.IsNullOrWhiteSpace(timeZoneId)
            ? timeZoneId!
            : ResolveString(template, "timezone", TimeZoneInfo.Local.Id);

        var profile = new JsonObject
        {
            ["apiRoot"] = ResolveString(template, "apiRoot", DefaultApiRoot),
            ["userAgent"] = ResolveString(template, "userAgent", DefaultUserAgent),
            ["userAgentStatic"] = ResolveString(template, "userAgentStatic", DefaultUserAgentStatic),
            ["appVersion"] = ResolveString(template, "appVersion", DefaultAppVersion),
            ["appBuild"] = ResolveString(template, "appBuild", DefaultAppBuild),
            ["agoraKey"] = ResolveString(template, "agoraKey", DefaultAgoraKey),
            ["pubnubRoot"] = ResolveString(template, "pubnubRoot", DefaultPubNubRoot),
            ["pubnubPubKey"] = ResolveString(template, "pubnubPubKey", DefaultPubNubPubKey),
            ["pubnubSubKey"] = ResolveString(template, "pubnubSubKey", DefaultPubNubSubKey),
            ["pubnubSDK"] = ResolveString(template, "pubnubSDK", DefaultPubNubSdk),
            ["languages"] = ResolveString(template, "languages", DefaultLanguages),
            ["locale"] = ResolveString(template, "locale", DefaultLocale),
            ["acceptLanguages"] = ResolveString(template, "acceptLanguages", DefaultAcceptLanguages),
            ["deviceId"] = device.DeviceId,
            ["timezone"] = effectiveTimeZone,
            ["user"] = user,
            ["tokens"] = new JsonObject { ["auth"] = session.AuthToken },
            ["token"] = session.AuthToken,
            ["userId"] = session.UserId,
            ["verified"] = session.IsVerified,
            ["_debug"] = debug
        };

        return profile.ToJsonString(OutputOptions);
    }

    /// <summary>Validates and writes profile.json atomically with mode 600.</summary>
    public static void WriteProfileFile(string profilePath, string profileJson)
    {
        if (string.IsNullOrWhiteSpace(profilePath))
            throw new ArgumentException("Profile path is required.", nameof(profilePath));
        if (!EncryptedSessionBootstrap.IsValidClubdeckProfileJson(profileJson))
            throw new InvalidOperationException("Generated profile.json failed Clubdeck schema validation.");
        AndroidAuthFile.WriteAllTextAtomic600(profilePath, profileJson);
    }

    private static JsonObject? TryParseTemplate(string? templateProfileJson)
    {
        if (string.IsNullOrWhiteSpace(templateProfileJson)) return null;
        try
        {
            using var doc = JsonDocument.Parse(templateProfileJson);
            if (doc.RootElement.ValueKind != JsonValueKind.Object)
                throw new InvalidDataException("The profile template must be a JSON object.");
            return JsonNode.Parse(templateProfileJson) as JsonObject
                   ?? throw new InvalidDataException("The profile template could not be parsed as a JSON object.");
        }
        catch (JsonException ex)
        {
            // Never silently fall back to defaults when the caller explicitly supplied a template:
            // that would silently drop the preserved client configuration.
            throw new InvalidDataException("The profile template is not valid JSON.", ex);
        }
    }

    private static string ResolveString(JsonObject? template, string name, string fallback)
        => ReadString(template, name) is { Length: > 0 } value ? value : fallback;

    private static string? ReadString(JsonObject? parent, string name)
        => parent?[name] is JsonValue value && value.TryGetValue<string>(out var text) &&
           !string.IsNullOrWhiteSpace(text)
            ? text
            : null;

    private static long? TryReadUserId(JsonObject? user)
    {
        if (user?["user_id"] is not JsonValue value) return null;
        if (value.TryGetValue<long>(out var id)) return id;
        if (value.TryGetValue<string>(out var text) &&
            long.TryParse(text, System.Globalization.NumberStyles.Integer,
                System.Globalization.CultureInfo.InvariantCulture, out var parsed))
            return parsed;
        return null;
    }
}
