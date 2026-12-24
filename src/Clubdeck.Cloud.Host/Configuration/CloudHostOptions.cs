using System.Globalization;

namespace Clubdeck.Cloud.Host.Configuration;

/// <summary>
/// Cloud-agnostic runtime configuration for Clubdeck.Cloud.Host.
/// Works identically on Railway (via PORT / RAILWAY_PUBLIC_DOMAIN), Ubuntu VPS, and local Linux.
/// </summary>
public sealed class CloudHostOptions
{
    public string BindAddress { get; init; } = "0.0.0.0";
    public int Port { get; init; } = 8787;
    public bool EnableLegacyWsLoopbackPort { get; init; }
    public int LegacyWsPort { get; init; } = 8788;

    public string DataRoot { get; init; } = "/data";
    public string RuntimeDir { get; init; } = "/tmp/cdmp-runtime";
    public string? MiniAppWebRoot { get; init; }
    public string PublicBaseUrl { get; init; } = "";

    // Decision 2: Standard Telegram Bot API by default; configurable for future local server if needed.
    public string TelegramApiBaseUrl { get; init; } = "https://api.telegram.org";
    public string? TelegramBotToken { get; init; }
    public long TelegramAdminUserId { get; init; }
    public bool AutoStartTelegramBot { get; init; } = true;

    // Telegram transport: long polling is the default. Webhook mode is strictly opt-in via an
    // explicit URL or CDMP_TELEGRAM_WEBHOOK_ENABLED=true (which derives the URL from PublicBaseUrl).
    public string? TelegramWebhookUrl { get; init; }
    public string TelegramWebhookPath { get; init; } = "/telegram/webhook";
    public string? TelegramWebhookSecret { get; init; }
    public bool EnableTelegramWebhook { get; init; }

    // Decision 3: One-time encrypted session bootstrap
    public string? BootstrapArchivePath { get; init; }
    public string? BootstrapArchiveBase64 { get; init; }
    public string? BootstrapPassphrase { get; init; }

    // Clubhouse Android phone-login API (used by the --android-login-* CLI commands).
    public string AndroidAuthApiBaseUrl { get; init; } = "https://www.clubhouseapi.com/api/";

    // Room write safeguard: strictly disabled (false) unless explicitly authorized in a future phase
    public bool EnableRoomWrites { get; init; }

    // Managed daemon supervision (PulseAudio, Xvfb, Clubdeck Electron)
    public bool ManagePulseAudio { get; init; }
    public bool ManageXvfb { get; init; }
    public bool ManageClubdeck { get; init; }
    public string XvfbDisplay { get; init; } = ":99";
    public string XvfbScreenSpec { get; init; } = "1024x768x24";
    public string ClubdeckExecutablePath { get; init; } = "/opt/clubdeck/clubdeck";
    public string ClubdeckExtraFlags { get; init; } = "--disable-gpu --disable-dev-shm-usage";
    public int CdpPort { get; init; } = 9222;
    public string PreferredAudioSinkName { get; init; } = "clubdeck_player";
    public TimeSpan RoomPollInterval { get; init; } = TimeSpan.FromSeconds(2);

    // Managed child-process crash recovery (PulseAudio/Xvfb/Clubdeck).
    // Restart counts represent budget-consuming attempt starts (including attempts that fail readiness);
    // dependency-triggered coordinated restarts are tracked separately and do not consume this budget.
    public int ManagedProcessMaxRestarts { get; init; } = 5;
    public TimeSpan ManagedProcessRestartBaseDelay { get; init; } = TimeSpan.FromSeconds(1);
    public TimeSpan ManagedProcessRestartMaxDelay { get; init; } = TimeSpan.FromSeconds(30);
    public double ManagedProcessRestartBackoffMultiplier { get; init; } = 2.0;
    public TimeSpan ManagedProcessRecoveredStateDuration { get; init; } = TimeSpan.FromSeconds(5);
    public TimeSpan ManagedProcessPulseAudioReadyTimeout { get; init; } = TimeSpan.FromSeconds(10);
    public TimeSpan ManagedProcessXvfbReadyTimeout { get; init; } = TimeSpan.FromSeconds(8);
    public TimeSpan ManagedProcessClubdeckReadyTimeout { get; init; } = TimeSpan.FromSeconds(30);

    // Live audio integration/recovery (P8): bounded audio-engine reconnect and isolated PulseAudio probing.
    public int ManagedAudioRecoveryMaxAttempts { get; init; } = 3;
    public TimeSpan ManagedAudioRecoveryRetryDelay { get; init; } = TimeSpan.FromMilliseconds(250);
    public TimeSpan PulseAudioProbeTimeout { get; init; } = TimeSpan.FromSeconds(2);

    public string ConfigDir => Path.Combine(DataRoot, "config");
    public string ClubdeckProfileDir => Path.Combine(ConfigDir, "Clubdeck");
    public string ShareDir => Path.Combine(DataRoot, "share");
    public string PlayerDataDir => Path.Combine(ShareDir, "ClubdeckMediaPlayer");
    public string LogsDir => Path.Combine(DataRoot, "logs");

    public static CloudHostOptions FromEnvironment()
    {
        var portEnv = Environment.GetEnvironmentVariable("PORT");
        var hasCloudPort = int.TryParse(portEnv, out var parsedPort) && parsedPort is > 0 and <= 65535;
        var port = hasCloudPort
            ? parsedPort
            : ParseInt("CDMP_PORT", 8787);

        var dataRoot = NonEmpty("CDMP_DATA_DIR")
            ?? (Directory.Exists("/data") ? "/data" : Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
                ".local", "share", "clubdeck-cloud"));

        var railwayDomain = NonEmpty("RAILWAY_PUBLIC_DOMAIN");
        var publicUrl = NonEmpty("PUBLIC_BASE_URL")
            ?? (railwayDomain is not null ? $"https://{railwayDomain}" : $"http://127.0.0.1:{port}");

        var legacyWsDefault = !hasCloudPort && railwayDomain is null;

        _ = long.TryParse(NonEmpty("CDMP_TELEGRAM_ADMIN_ID"), out var adminId);

        return new CloudHostOptions
        {
            BindAddress = NonEmpty("CDMP_BIND_ADDRESS") ?? "0.0.0.0",
            Port = port,
            EnableLegacyWsLoopbackPort = ParseBool("CDMP_ENABLE_LEGACY_WS_PORT", legacyWsDefault),
            LegacyWsPort = ParseInt("CDMP_LEGACY_WS_PORT", 8788),
            DataRoot = dataRoot,
            RuntimeDir = NonEmpty("CDMP_RUNTIME_DIR") ?? "/tmp/cdmp-runtime",
            PublicBaseUrl = publicUrl.TrimEnd('/'),
            TelegramApiBaseUrl = NonEmpty("CDMP_TELEGRAM_API_BASE_URL") ?? "https://api.telegram.org",
            TelegramBotToken = NonEmpty("CDMP_TELEGRAM_BOT_TOKEN"),
            TelegramAdminUserId = adminId,
            AutoStartTelegramBot = ParseBool("CDMP_AUTOSTART_TELEGRAM_BOT", true),
            TelegramWebhookUrl = NonEmpty("CDMP_TELEGRAM_WEBHOOK_URL"),
            TelegramWebhookPath = NormalizeWebhookPath(NonEmpty("CDMP_TELEGRAM_WEBHOOK_PATH") ?? "/telegram/webhook"),
            TelegramWebhookSecret = NonEmpty("CDMP_TELEGRAM_WEBHOOK_SECRET"),
            EnableTelegramWebhook = ParseBool("CDMP_TELEGRAM_WEBHOOK_ENABLED", false),
            BootstrapArchivePath = NonEmpty("CDMP_BOOTSTRAP_ARCHIVE_PATH"),
            BootstrapArchiveBase64 = NonEmpty("CDMP_BOOTSTRAP_ARCHIVE_B64"),
            BootstrapPassphrase = NonEmpty("CDMP_BOOTSTRAP_PASSPHRASE"),
            AndroidAuthApiBaseUrl = NonEmpty("CDMP_ANDROID_AUTH_API_BASE_URL") ?? "https://www.clubhouseapi.com/api/",
            EnableRoomWrites = ParseBool("CDMP_ENABLE_ROOM_WRITES", false),
            ManagePulseAudio = ParseBool("CDMP_MANAGE_PULSEAUDIO", false),
            ManageXvfb = ParseBool("CDMP_MANAGE_XVFB", false),
            ManageClubdeck = ParseBool("CDMP_MANAGE_CLUBDECK", false),
            XvfbDisplay = NonEmpty("CDMP_XVFB_DISPLAY") ?? ":99",
            XvfbScreenSpec = NonEmpty("CDMP_XVFB_SCREEN") ?? "1024x768x24",
            ClubdeckExecutablePath = NonEmpty("CDMP_CLUBDECK_PATH") ?? "/opt/clubdeck/clubdeck",
            ClubdeckExtraFlags = Environment.GetEnvironmentVariable("CDMP_CLUBDECK_EXTRA_FLAGS") ?? "--disable-gpu --disable-dev-shm-usage",
            CdpPort = ParseInt("CDMP_CDP_PORT", 9222),
            PreferredAudioSinkName = NonEmpty("CDMP_AUDIO_SINK") ?? "clubdeck_player",
            RoomPollInterval = TimeSpan.FromSeconds(Math.Max(2, ParseInt("CDMP_ROOM_POLL_SECONDS", 5))),
            ManagedProcessMaxRestarts = ParseNonNegativeInt("CDMP_PROCESS_MAX_RESTARTS", 5),
            ManagedProcessRestartBaseDelay = TimeSpan.FromMilliseconds(ParseNonNegativeInt("CDMP_PROCESS_RESTART_BASE_DELAY_MS", 1000)),
            ManagedProcessRestartMaxDelay = TimeSpan.FromMilliseconds(ParseNonNegativeInt("CDMP_PROCESS_RESTART_MAX_DELAY_MS", 30000)),
            ManagedProcessRestartBackoffMultiplier = ParseDouble("CDMP_PROCESS_RESTART_BACKOFF_MULTIPLIER", 2.0),
            ManagedProcessRecoveredStateDuration = TimeSpan.FromMilliseconds(ParseNonNegativeInt("CDMP_PROCESS_RECOVERED_STEADY_DELAY_MS", 5000)),
            ManagedProcessPulseAudioReadyTimeout = TimeSpan.FromMilliseconds(ParseInt("CDMP_PROCESS_PULSE_READY_TIMEOUT_MS", 10000)),
            ManagedProcessXvfbReadyTimeout = TimeSpan.FromMilliseconds(ParseInt("CDMP_PROCESS_XVFB_READY_TIMEOUT_MS", 8000)),
            ManagedProcessClubdeckReadyTimeout = TimeSpan.FromMilliseconds(ParseInt("CDMP_PROCESS_CLUBDECK_READY_TIMEOUT_MS", 30000)),
            ManagedAudioRecoveryMaxAttempts = ParseNonNegativeInt("CDMP_AUDIO_RECOVERY_MAX_ATTEMPTS", 3),
            ManagedAudioRecoveryRetryDelay = TimeSpan.FromMilliseconds(ParseNonNegativeInt("CDMP_AUDIO_RECOVERY_RETRY_DELAY_MS", 250)),
            PulseAudioProbeTimeout = TimeSpan.FromMilliseconds(ParseInt("CDMP_PULSE_PROBE_TIMEOUT_MS", 2000))
        };
    }

    public string ResolveTelegramWebhookPath() => NormalizeWebhookPath(TelegramWebhookPath);

    /// <summary>
    /// Returns the absolute HTTPS webhook URL when webhook mode is explicitly enabled, otherwise null
    /// so the bot keeps using long polling.
    /// </summary>
    public string? ResolveTelegramWebhookUrl()
    {
        if (!string.IsNullOrWhiteSpace(TelegramWebhookUrl))
        {
            var explicitUrl = TelegramWebhookUrl.Trim();
            if (!Uri.TryCreate(explicitUrl, UriKind.Absolute, out var uri) ||
                (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
                throw new InvalidOperationException("CDMP_TELEGRAM_WEBHOOK_URL must be an absolute http or https URL.");
            return explicitUrl;
        }

        if (!EnableTelegramWebhook) return null;
        if (string.IsNullOrWhiteSpace(PublicBaseUrl) ||
            !Uri.TryCreate(PublicBaseUrl.Trim(), UriKind.Absolute, out var baseUri) ||
            (baseUri.Scheme != Uri.UriSchemeHttp && baseUri.Scheme != Uri.UriSchemeHttps))
            throw new InvalidOperationException("CDMP_TELEGRAM_WEBHOOK_ENABLED requires an absolute PUBLIC_BASE_URL.");

        var relative = ResolveTelegramWebhookPath().TrimStart('/');
        return PublicBaseUrl.TrimEnd('/') + "/" + relative;
    }

    private static string NormalizeWebhookPath(string? value)
    {
        var trimmed = (value ?? "").Trim();
        if (string.IsNullOrEmpty(trimmed)) return "/telegram/webhook";
        if (!trimmed.StartsWith('/')) trimmed = "/" + trimmed;
        return trimmed.Length > 1 ? trimmed.TrimEnd('/') : trimmed;
    }

    private static string? NonEmpty(string key)
    {
        var v = Environment.GetEnvironmentVariable(key);
        return string.IsNullOrWhiteSpace(v) ? null : v.Trim();
    }

    private static int ParseInt(string key, int fallback) =>
        int.TryParse(NonEmpty(key), out var n) && n > 0 ? n : fallback;

    private static int ParseNonNegativeInt(string key, int fallback) =>
        int.TryParse(NonEmpty(key), out var n) && n >= 0 ? n : fallback;

    private static double ParseDouble(string key, double fallback) =>
        double.TryParse(NonEmpty(key), NumberStyles.Float, CultureInfo.InvariantCulture, out var d) &&
        !double.IsNaN(d) && !double.IsInfinity(d) && d > 0
            ? d
            : fallback;

    private static bool ParseBool(string key, bool fallback)
    {
        var v = NonEmpty(key);
        if (v is null) return fallback;
        return v.Equals("1", StringComparison.OrdinalIgnoreCase) ||
               v.Equals("true", StringComparison.OrdinalIgnoreCase) ||
               v.Equals("yes", StringComparison.OrdinalIgnoreCase);
    }
}
