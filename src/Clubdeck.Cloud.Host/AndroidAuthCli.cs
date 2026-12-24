using System.Text;
using System.Text.Json;
using Clubdeck.Cloud.Host.Configuration;
using Clubdeck.Cloud.Host.Logging;
using Clubdeck.Linux.Core.AndroidAuth;
using Clubdeck.Linux.Core.Bootstrap;

namespace Clubdeck.Cloud.Host;

/// <summary>
/// Operator-facing CLI for the Clubhouse Android sign-in flow (APK 26.12.17):
///   --android-login-password [phone]   password login (hidden prompt / stdin; never argv)
///   --android-login [phone]            SMS fallback: start + prompt for code + complete
///   --android-login-start [phone]      request an SMS and remember the pending phone login
///   --android-login-complete           finish the pending SMS login (code via prompt/stdin only)
///   --android-login-resend [phone]     request another SMS code
///   --android-login-cancel             clear a pending SMS login
///   --android-login-where              show resolved profile/state paths without a network call
///   --android-login-help               show usage
///
/// Security invariants: passwords are never accepted as command-line arguments and are never
/// printed or persisted; SMS codes are accepted only from a hidden prompt or stdin. No request
/// is retried automatically, and no real request is ever issued without an explicit CLI call.
/// </summary>
public static class AndroidAuthCli
{
    private const string StateFileName = "android-auth-state.json";
    private const string ProfileFileName = "profile.json";

    // SourceLocation wire codes from APK 26.12.17 (SourceLocation.java) that route to password
    // entry. 165 = LOGIN_PASSWORD_COLLECTION -> PASSWORD_SIGN_IN; 185 =
    // ONBOARDING_NON_CORE_PASSWORD_CONFIRMATION_LOGIN -> NON_CORE_PASSWORD_VERIFICATION. Both
    // dispatch to complete_password_auth in CollectPasswordViewModel.
    private const int LoginPasswordCollectionSequence = 165;
    private const int OnboardingNonCorePasswordConfirmationLoginSequence = 185;
    private const int OnboardingPasswordLoginInfoSequence = 202; // info screen, not password sign-in

    private static bool IsPasswordNextSequence(int? nextSequence)
        => nextSequence is LoginPasswordCollectionSequence or OnboardingNonCorePasswordConfirmationLoginSequence;

    private static readonly HashSet<string> FlagOptions = new(StringComparer.OrdinalIgnoreCase)
    {
        "--force-sms", "--password-stdin", "--code-stdin", "--replace-profile"
    };

    private static readonly HashSet<string> ValueOptions = new(StringComparer.OrdinalIgnoreCase)
    {
        "--profile", "--state", "--template", "--api-base", "--phone", "--test-root", "--attestation-file"
    };

    public static async Task<int> RunAsync(string[] args)
    {
        try
        {
            return await RunCoreAsync(args).ConfigureAwait(false);
        }
        catch (AndroidAuthException ex)
        {
            Console.Error.WriteLine("Android login failed: " + DescribeApiError(ex));
            return 3;
        }
        catch (ArgumentException ex)
        {
            Console.Error.WriteLine("Invalid argument: " + SecretRedactor.Sanitize(ex.Message));
            PrintUsage();
            return 2;
        }
        catch (InvalidOperationException ex)
        {
            Console.Error.WriteLine("Android login refused: " + SecretRedactor.Sanitize(ex.Message));
            return 2;
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException
                                      or HttpRequestException or TaskCanceledException)
        {
            Console.Error.WriteLine("Android login error: " + SecretRedactor.Sanitize(ex.Message));
            return 4;
        }
    }

    private static async Task<int> RunCoreAsync(string[] args)
    {
        var command = args[0].ToLowerInvariant();
        if (command == "--android-login-help")
        {
            PrintUsage();
            return 0;
        }

        var parsed = ParseArguments(args);
        var options = CloudHostOptions.FromEnvironment();
        var targets = ResolveTargets(parsed, options);

        if (targets.TestRoot is not null)
            PrepareTestRoot(targets.TestRoot);

        if (command == "--android-login-where")
        {
            PrintWhere(targets);
            return 0;
        }

        if (targets.TestRoot is not null)
        {
            Console.WriteLine("Isolated test root: " + targets.TestRoot);
            Console.WriteLine("  profile: " + targets.ProfilePath);
            Console.WriteLine("  state:   " + targets.StatePath);
        }

        if (command == "--android-login-cancel")
            return CancelPending(targets.StatePath);

        var willWriteProfile = command is "--android-login" or "--android-login-password" or "--android-login-complete";
        var beginsProfileWriteFlow = willWriteProfile || command == "--android-login-start";
        if (beginsProfileWriteFlow && File.Exists(targets.ProfilePath) && !parsed.Flags.Contains("--replace-profile"))
        {
            throw new InvalidOperationException(
                $"Refusing to overwrite the existing profile at {targets.ProfilePath}. " +
                "Use --replace-profile only when you intend to replace that session (keep a backup).");
        }

        var apiBase = GetOption(parsed, "--api-base") ?? options.AndroidAuthApiBaseUrl;

        // Pre-validate a template before any credential is sent so a malformed template cannot
        // consume an SMS code or password attempt.
        string? templateJson = willWriteProfile ? LoadTemplateJson(parsed, targets.ProfilePath) : null;
        var attestation = LoadAttestation(parsed);

        var stateStore = new AndroidAuthStateStore(targets.StatePath);
        var state = stateStore.LoadOrCreate();
        using var client = new ClubhouseAndroidAuthClient(state.Device, apiBase);

        return command switch
        {
            "--android-login" => await InteractiveLoginAsync(parsed, client, state, stateStore, targets.ProfilePath, templateJson, attestation).ConfigureAwait(false),
            "--android-login-start" => await StartLoginAsync(parsed, client, state, stateStore, attestation).ConfigureAwait(false),
            "--android-login-complete" => await CompleteLoginAsync(parsed, client, state, stateStore, targets.ProfilePath, templateJson, attestation).ConfigureAwait(false),
            "--android-login-resend" => await ResendAsync(parsed, client, state).ConfigureAwait(false),
            "--android-login-password" => await PasswordLoginAsync(parsed, client, state, stateStore, targets.ProfilePath, templateJson, attestation).ConfigureAwait(false),
            _ => throw new ArgumentException($"Unknown Android login command '{command}'.")
        };
    }

    // ----- SMS (fallback) flow -------------------------------------------------------------

    private static async Task<int> InteractiveLoginAsync(
        ParsedArguments parsed,
        ClubhouseAndroidAuthClient client,
        AndroidAuthState state,
        AndroidAuthStateStore stateStore,
        string profilePath,
        string? templateJson,
        AndroidAuthAttestation? attestation)
    {
        var phone = ReadPhone(parsed, state, allowPending: false);
        var start = await client
            .StartPhoneNumberAuthAsync(phone, parsed.Flags.Contains("--force-sms"), attestation: attestation)
            .ConfigureAwait(false);
        PrintStartResult(start);
        if (UnsupportedStartExit(start) is { } unsupported) return unsupported;

        state.Pending = new PendingAndroidLogin
        {
            PhoneNumber = phone,
            RequestedAtUtc = DateTimeOffset.UtcNow,
            NextSequence = start.NextSequence
        };
        stateStore.Save(state);

        if (IsPasswordNextSequence(start.NextSequence))
        {
            Console.Error.WriteLine($"Clubhouse routed this phone number to password sign-in (next_sequence={start.NextSequence}) rather than an SMS code. " +
                                    "No SMS code was requested. Use --android-login-password to continue; the pending phone login was saved.");
            return 3;
        }

        var code = ReadSmsCode(parsed, allowEmpty: true);
        if (string.IsNullOrWhiteSpace(code))
        {
            Console.Error.WriteLine("No SMS code supplied. The pending login was saved and expires in " +
                                    $"{(int)AndroidAuthStateStore.PendingLoginLifetime.TotalMinutes} minutes; " +
                                    "run --android-login-complete to finish.");
            return 2;
        }

        return await CompletePhoneAndWriteProfileAsync(
            parsed, client, state, stateStore, profilePath, templateJson, phone, code, attestation).ConfigureAwait(false);
    }

    private static async Task<int> StartLoginAsync(
        ParsedArguments parsed,
        ClubhouseAndroidAuthClient client,
        AndroidAuthState state,
        AndroidAuthStateStore stateStore,
        AndroidAuthAttestation? attestation)
    {
        var phone = ReadPhone(parsed, state, allowPending: false);
        var start = await client
            .StartPhoneNumberAuthAsync(phone, parsed.Flags.Contains("--force-sms"), attestation: attestation)
            .ConfigureAwait(false);
        PrintStartResult(start);
        if (UnsupportedStartExit(start) is { } unsupported) return unsupported;

        state.Pending = new PendingAndroidLogin
        {
            PhoneNumber = phone,
            RequestedAtUtc = DateTimeOffset.UtcNow,
            NextSequence = start.NextSequence
        };
        stateStore.Save(state);

        if (IsPasswordNextSequence(start.NextSequence))
        {
            Console.Error.WriteLine($"Clubhouse routed this phone number to password sign-in (next_sequence={start.NextSequence}) rather than an SMS code. " +
                                    "No SMS code was requested. Use --android-login-password to continue; the pending phone login was saved.");
            return 3;
        }

        Console.WriteLine("Pending phone login saved. Next: --android-login-complete " +
                          $"(valid for {(int)AndroidAuthStateStore.PendingLoginLifetime.TotalMinutes} minutes; code is read from a hidden prompt/stdin).");
        return 0;
    }

    private static async Task<int> CompleteLoginAsync(
        ParsedArguments parsed,
        ClubhouseAndroidAuthClient client,
        AndroidAuthState state,
        AndroidAuthStateStore stateStore,
        string profilePath,
        string? templateJson,
        AndroidAuthAttestation? attestation)
    {
        if (parsed.Positionals.Count > 0)
        {
            throw new ArgumentException(
                "SMS codes are not accepted as command-line arguments. Enter the code at the prompt " +
                "or pipe it on stdin (optionally with --code-stdin).");
        }

        // LoadOrCreate already removed an expired pending login, so this check is the TTL gate.
        var phone = ReadPhone(parsed, state, allowPending: true);
        var code = ReadSmsCode(parsed, allowEmpty: false);
        return await CompletePhoneAndWriteProfileAsync(
            parsed, client, state, stateStore, profilePath, templateJson, phone, code, attestation).ConfigureAwait(false);
    }

    private static async Task<int> ResendAsync(
        ParsedArguments parsed,
        ClubhouseAndroidAuthClient client,
        AndroidAuthState state)
    {
        var phone = ReadPhone(parsed, state, allowPending: true);
        await client.ResendPhoneNumberAuthAsync(phone).ConfigureAwait(false);
        Console.WriteLine("Verification code resend requested.");
        return 0;
    }

    private static async Task<int> CompletePhoneAndWriteProfileAsync(
        ParsedArguments parsed,
        ClubhouseAndroidAuthClient client,
        AndroidAuthState state,
        AndroidAuthStateStore stateStore,
        string profilePath,
        string? templateJson,
        string phone,
        string code,
        AndroidAuthAttestation? attestation)
    {
        var session = await client
            .CompletePhoneNumberAuthAsync(phone, code, attestation: attestation)
            .ConfigureAwait(false);
        return await WriteProfileAndReportAsync(parsed, state, stateStore, profilePath, templateJson, session).ConfigureAwait(false);
    }

    // ----- Password flow (APK 26.12.17 complete_password_auth) -----------------------------

    private static async Task<int> PasswordLoginAsync(
        ParsedArguments parsed,
        ClubhouseAndroidAuthClient client,
        AndroidAuthState state,
        AndroidAuthStateStore stateStore,
        string profilePath,
        string? templateJson,
        AndroidAuthAttestation? attestation)
    {
        if (parsed.Flags.Contains("--force-sms"))
            throw new ArgumentException("--force-sms is only valid for SMS login; use --android-login ... for the SMS fallback.");

        var phone = ReadPhone(parsed, state, allowPending: true);

        // Android phone entry calls start_phone_number_auth first; the server-selected
        // next_sequence is what routes the UI to CollectPassword(PASSWORD_SIGN_IN). Mirror that
        // sequence rather than posting a password blindly. A retry while a password-route pending
        // login is active reuses the pending state (no second start call), matching the Android
        // password screen's behaviour after a wrong password.
        if (state.Pending is not null && state.Pending.PhoneNumber == phone && IsPasswordNextSequence(state.Pending.NextSequence))
        {
            Console.WriteLine("Reusing the active pending phone login for password sign-in (no new start_phone_number_auth request).");
        }
        else
        {
            var start = await client
                .StartPhoneNumberAuthAsync(phone, forceSms: false, attestation: attestation)
                .ConfigureAwait(false);
            PrintStartResult(start);
            if (UnsupportedStartExit(start, passwordFlow: true) is { } unsupported) return unsupported;

            state.Pending = new PendingAndroidLogin
            {
                PhoneNumber = phone,
                RequestedAtUtc = DateTimeOffset.UtcNow,
                NextSequence = start.NextSequence
            };
            stateStore.Save(state);

            if (start.NextSequence is int sequence && !IsPasswordNextSequence(sequence))
            {
                Console.Error.WriteLine(sequence == OnboardingPasswordLoginInfoSequence
                    ? "Clubhouse routed this account to password-login setup info (next_sequence=202), not password sign-in. " +
                      "This account does not have password sign-in available yet; no password was sent. If an SMS code was requested, " +
                      "finish with --android-login-complete; otherwise restart with --android-login for the SMS fallback. The pending phone login was saved."
                    : $"Clubhouse routed this phone number to a different sign-in step (next_sequence={sequence}), not password sign-in (expected 165 or 185). " +
                      "No password was sent. If an SMS code was requested, finish with --android-login-complete; otherwise restart with --android-login for the SMS fallback. " +
                      "The pending phone login was saved.");
                return 3;
            }

            if (start.NextSequence is null)
                Console.Error.WriteLine("WARNING: start_phone_number_auth returned no next_sequence; attempting complete_password_auth anyway.");
        }

        var password = ReadPassword(parsed);
        if (string.IsNullOrEmpty(password))
        {
            throw new ArgumentException(
                "No password supplied. Enter it at the hidden prompt, or pipe it on stdin " +
                "(optionally with --password-stdin). Passwords are never accepted as command-line arguments.");
        }

        // One complete_password_auth request. No retry and no automatic SMS fallback: the operator decides.
        var session = await client
            .CompletePasswordAuthAsync(phone, password, attestation: attestation)
            .ConfigureAwait(false);
        return await WriteProfileAndReportAsync(parsed, state, stateStore, profilePath, templateJson, session).ConfigureAwait(false);
    }

    // ----- Shared profile writing ---------------------------------------------------------

    private static async Task<int> WriteProfileAndReportAsync(
        ParsedArguments parsed,
        AndroidAuthState state,
        AndroidAuthStateStore stateStore,
        string profilePath,
        string? templateJson,
        AndroidAuthSession session)
    {
        var profileJson = ClubdeckProfileFactory.BuildProfileJson(
            session, state.Device, timeZoneId: null, templateProfileJson: templateJson);
        ClubdeckProfileFactory.WriteProfileFile(profilePath, profileJson);

        state.Pending = null;
        stateStore.Save(state);

        Console.WriteLine($"Logged in as {SafeLabel(session.Name)} (@{SafeLabel(session.Username)}) | userId={session.UserId} " +
                          $"| verified={session.IsVerified} | onboarding={session.IsOnboarding}");
        if (session.IsOnboarding)
        {
            Console.WriteLine("WARNING: Clubhouse reports this account still requires onboarding. " +
                              "The profile was written, but Clubdeck may stop on an onboarding screen.");
        }
        Console.WriteLine($"Clubdeck profile written: {profilePath}");
        await Task.CompletedTask.ConfigureAwait(false);
        return 0;
    }

    // ----- Target paths / test isolation --------------------------------------------------

    private static TargetPaths ResolveTargets(ParsedArguments parsed, CloudHostOptions options)
    {
        var testRootOpt = GetOption(parsed, "--test-root");
        var profileOpt = GetOption(parsed, "--profile");
        var stateOpt = GetOption(parsed, "--state");

        if (testRootOpt is not null && (profileOpt is not null || stateOpt is not null))
            throw new ArgumentException("--test-root cannot be combined with --profile or --state.");

        if (testRootOpt is not null)
        {
            var root = ResolvePath(testRootOpt);
            var rootPath = Path.GetPathRoot(root);
            if (string.IsNullOrEmpty(rootPath) || string.Equals(root, rootPath, StringComparison.Ordinal))
                throw new ArgumentException("--test-root must be a dedicated directory, not the filesystem root.");
            return new TargetPaths(
                Path.Combine(root, "config", "Clubdeck", ProfileFileName),
                Path.Combine(root, "share", "ClubdeckMediaPlayer", StateFileName),
                root);
        }

        return new TargetPaths(
            ResolvePath(profileOpt ?? Path.Combine(options.ClubdeckProfileDir, ProfileFileName)),
            ResolvePath(stateOpt ?? Path.Combine(options.PlayerDataDir, StateFileName)),
            null);
    }

    private static void PrepareTestRoot(string root)
    {
        EncryptedSessionBootstrap.EnsureDirectoryMode700(root);
        EncryptedSessionBootstrap.EnsureDirectoryMode700(Path.Combine(root, "config", "Clubdeck"));
        EncryptedSessionBootstrap.EnsureDirectoryMode700(Path.Combine(root, "share", "ClubdeckMediaPlayer"));
    }

    private static void PrintWhere(TargetPaths targets)
    {
        Console.WriteLine("Profile path: " + targets.ProfilePath +
                          (File.Exists(targets.ProfilePath) ? " (exists)" : " (absent)"));
        Console.WriteLine("State path:   " + targets.StatePath +
                          (File.Exists(targets.StatePath) ? " (exists)" : " (absent)"));
        if (targets.TestRoot is not null)
        {
            Console.WriteLine("Test root:    " + targets.TestRoot);
            Console.WriteLine("Launch an isolated Clubdeck against this test root with:");
            Console.WriteLine($"  XDG_CONFIG_HOME=\"{Path.Combine(targets.TestRoot, "config")}\" " +
                              $"clubdeck --user-data-dir=\"{Path.Combine(targets.TestRoot, "config", "Clubdeck")}\"");
        }
        Console.WriteLine("No network request was made.");
    }

    private static int CancelPending(string statePath)
    {
        if (!File.Exists(statePath))
        {
            Console.WriteLine("No pending login state file exists; nothing to clear.");
            return 0;
        }

        var store = new AndroidAuthStateStore(statePath);
        var state = store.LoadOrCreate();
        var hadPending = state.Pending is not null;
        state.Pending = null;
        store.Save(state);
        Console.WriteLine(hadPending
            ? "Pending phone login cleared."
            : "No pending phone login was present; state file left with device identity only.");
        return 0;
    }

    // ----- Template / attestation loading -------------------------------------------------

    private static string? LoadTemplateJson(ParsedArguments parsed, string profilePath)
    {
        var templatePath = GetOption(parsed, "--template");
        if (templatePath is not null)
            templatePath = ResolvePath(templatePath);
        else if (File.Exists(profilePath))
            templatePath = profilePath;

        if (string.IsNullOrWhiteSpace(templatePath)) return null;
        if (!File.Exists(templatePath))
            throw new FileNotFoundException("Profile template was not found.", templatePath);

        var json = File.ReadAllText(templatePath);
        try
        {
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.ValueKind != JsonValueKind.Object)
                throw new InvalidDataException("The profile template must be a JSON object.");
        }
        catch (JsonException ex)
        {
            throw new InvalidDataException("The profile template is not valid JSON.", ex);
        }
        return json;
    }

    private static AndroidAuthAttestation? LoadAttestation(ParsedArguments parsed)
    {
        var rawPath = GetOption(parsed, "--attestation-file");
        if (rawPath is null) return null;

        var path = ResolvePath(rawPath);
        if (!File.Exists(path))
            throw new FileNotFoundException("Attestation file was not found.", path);

        if (OperatingSystem.IsLinux())
        {
            var mode = File.GetUnixFileMode(path);
            const UnixFileMode forbidden = UnixFileMode.GroupRead | UnixFileMode.GroupWrite | UnixFileMode.GroupExecute |
                                           UnixFileMode.OtherRead | UnixFileMode.OtherWrite | UnixFileMode.OtherExecute;
            if ((mode & forbidden) != 0)
                throw new InvalidOperationException("The attestation file must be private (chmod 600 <file>).");
        }

        if (new FileInfo(path).Length > 64 * 1024)
            throw new InvalidDataException("The attestation file is too large (limit 64 KiB).");

        try
        {
            using var doc = JsonDocument.Parse(File.ReadAllText(path));
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
                throw new InvalidDataException("The attestation file must contain a JSON object.");

            string? S(string name) => root.TryGetProperty(name, out var e) && e.ValueKind == JsonValueKind.String
                ? e.GetString() : null;
            bool? B(string name) => root.TryGetProperty(name, out var e)
                ? e.ValueKind switch { JsonValueKind.True => true, JsonValueKind.False => false, _ => null }
                : null;

            var attestation = new AndroidAuthAttestation
            {
                SafetyNetNonce = S("safety_net_nonce"),
                SafetyNetResponse = S("safety_net_response"),
                IntegrityNonce = S("integrity_nonce"),
                IntegrityResponse = S("integrity_response"),
                RcToken = S("rc_token"),
                DeepLinkUrl = S("deep_link_url"),
                ContactPermissionStatus = B("contact_permission_status"),
                NotificationPermissionStatus = B("notification_permission_status"),
                MicrophonePermissionStatus = B("microphone_permission_status")
            };
            if (attestation.IsEmpty)
                throw new InvalidDataException("The attestation file contained no recognized fields.");
            return attestation;
        }
        catch (JsonException ex)
        {
            throw new InvalidDataException("The attestation file is not valid JSON.", ex);
        }
    }

    // ----- Secure / interactive input ------------------------------------------------------

    private static string ReadPhone(ParsedArguments parsed, AndroidAuthState state, bool allowPending)
    {
        if (parsed.Positionals.Count > 1)
            throw new ArgumentException("Only one phone-number argument is allowed; SMS codes are never accepted as command-line arguments.");

        var phone = parsed.Positionals.Count == 1 ? parsed.Positionals[0] : GetOption(parsed, "--phone");
        if (string.IsNullOrWhiteSpace(phone) && allowPending)
            phone = state.Pending?.PhoneNumber;

        if (string.IsNullOrWhiteSpace(phone))
        {
            if (Console.IsInputRedirected || parsed.Flags.Contains("--password-stdin") || parsed.Flags.Contains("--code-stdin"))
            {
                throw new ArgumentException(
                    "A phone number is required when stdin is used for a secret; pass it as the positional argument or --phone.");
            }
            Console.Error.Write("Phone number (E.164, e.g. +15551234567): ");
            phone = Console.ReadLine();
        }

        if (string.IsNullOrWhiteSpace(phone))
            throw new ArgumentException("A phone number is required.");
        return AndroidAuthInput.NormalizePhoneNumber(phone);
    }

    private static string ReadPassword(ParsedArguments parsed)
    {
        var forceStdin = parsed.Flags.Contains("--password-stdin") || Console.IsInputRedirected;
        return AndroidAuthPrompt.ReadSecret("Clubhouse password: ", forceStdin) ?? "";
    }

    private static string ReadSmsCode(ParsedArguments parsed, bool allowEmpty)
    {
        var forceStdin = parsed.Flags.Contains("--code-stdin") || Console.IsInputRedirected;
        var code = AndroidAuthPrompt.ReadSecret("SMS verification code: ", forceStdin);
        if (!string.IsNullOrWhiteSpace(code)) return code;
        if (allowEmpty) return "";
        throw new ArgumentException(
            "No SMS code supplied. Enter it at the prompt or pipe it on stdin (optionally with --code-stdin).");
    }

    // ----- Output helpers -----------------------------------------------------------------

    private static void PrintStartResult(AndroidStartAuthResult result)
    {
        Console.WriteLine(result.IsBlocked
            ? "Clubhouse blocked the phone-number request."
            : result.UseFlashcall == true
                ? "Flash-call verification requested."
                : IsPasswordNextSequence(result.NextSequence)
                    ? "Clubhouse routed this phone number to password sign-in."
                    : result.NextSequence == OnboardingPasswordLoginInfoSequence
                        ? "Clubhouse routed this phone number to password-login setup info."
                        : "SMS verification requested.");
        if (result.NumDigits is int digits) Console.WriteLine($"  code digits: {digits}");
        if (result.UseFlashcall is bool flash) Console.WriteLine($"  flash call: {flash}");
        if (result.NextSequence is int nextSequence) Console.WriteLine($"  next sequence: {nextSequence}");
        if (result.Flags.Count > 0) Console.WriteLine("  flags: " + SecretRedactor.Sanitize(string.Join(", ", result.Flags)));
        if (!string.IsNullOrWhiteSpace(result.PhoneNumberErrorMessage))
            Console.WriteLine("  message: " + SecretRedactor.Sanitize(result.PhoneNumberErrorMessage));
    }

    private static int? UnsupportedStartExit(AndroidStartAuthResult result, bool passwordFlow = false)
    {
        if (result.IsBlocked) return 3;
        if (result.UseFlashcall == true)
        {
            Console.Error.WriteLine(passwordFlow
                ? "Clubhouse requested flash-call verification (use_flashcall=true). This CLI supports SMS-code or password login only; " +
                  "no password was sent. Use --android-login with --force-sms for the SMS fallback."
                : "Clubhouse requested flash-call verification (use_flashcall=true). " +
                  "This CLI supports SMS-code or password login only; no code was requested. " +
                  "Try --force-sms once, or use --android-login-password.");
            return 3;
        }
        return null;
    }

    private static string DescribeApiError(AndroidAuthException ex)
    {
        var text = SecretRedactor.Sanitize(ex.Message);
        // HTTP status is non-sensitive and was previously missing from the user-facing failure
        // line, which made server rejections indistinguishable from local validation failures.
        if (ex.StatusCode > 0)
            text += $" (HTTP {ex.StatusCode})";
        if (!string.IsNullOrWhiteSpace(ex.ErrorCode))
            text += " (error_code: " + SecretRedactor.Sanitize(ex.ErrorCode) + ")";
        if (ex.AttemptsRemaining is int attempts)
            text += " [attempts remaining: " + attempts + "]";
        return text;
    }

    private static string SafeLabel(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return "-";
        var noControls = new string(value.Where(c => !char.IsControl(c)).ToArray());
        var clean = SecretRedactor.Sanitize(noControls);
        return clean.Length <= 80 ? clean : clean[..80] + "…";
    }

    // ----- Parsing -------------------------------------------------------------------------

    private static ParsedArguments ParseArguments(string[] args)
    {
        var parsed = new ParsedArguments();
        for (var i = 1; i < args.Length; i++)
        {
            var arg = args[i];

            if (arg.Equals("--password", StringComparison.OrdinalIgnoreCase) ||
                arg.StartsWith("--password=", StringComparison.OrdinalIgnoreCase) ||
                arg.Equals("--pass", StringComparison.OrdinalIgnoreCase) ||
                arg.Equals("-p", StringComparison.OrdinalIgnoreCase))
            {
                throw new ArgumentException(
                    "Passwords are never accepted as command-line arguments. Run --android-login-password " +
                    "and type the password at the hidden prompt, or pipe it on stdin with --password-stdin.");
            }

            if (FlagOptions.Contains(arg))
            {
                parsed.Flags.Add(arg);
            }
            else if (arg.StartsWith("--", StringComparison.Ordinal))
            {
                if (!ValueOptions.Contains(arg))
                    throw new ArgumentException($"Unknown option '{arg}'.");
                if (i + 1 >= args.Length || args[i + 1].StartsWith("--", StringComparison.Ordinal))
                    throw new ArgumentException($"Option '{arg}' requires a value.");
                parsed.Options[arg] = args[++i];
            }
            else
            {
                parsed.Positionals.Add(arg);
            }
        }
        return parsed;
    }

    private static string? GetOption(ParsedArguments parsed, string name)
        => parsed.Options.TryGetValue(name, out var value) ? value : null;

    private static string ResolvePath(string path)
    {
        if (path == "~" || path.StartsWith("~/", StringComparison.Ordinal) ||
            path.StartsWith("~\\", StringComparison.Ordinal))
        {
            var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            var rest = path.Length <= 2 ? "" : path[2..];
            path = Path.Combine(home, rest);
        }
        return Path.GetFullPath(path);
    }

    private static void PrintUsage()
    {
        Console.WriteLine("""
Clubhouse Android sign-in (APK 26.12.17: complete_password_auth + SMS fallback)

Usage:
  Clubdeck.Cloud.Host --android-login-password [phone] [options]
      Password sign-in (preferred for password-migrated accounts). Mirrors the Android flow:
      calls start_phone_number_auth, accepts only a server password route (next_sequence
      165/185), then sends one complete_password_auth. Prompts for the phone number (if
      omitted) and the password at a hidden prompt. A retry while the password route is
      pending reuses it without another start call. No automatic retry and no automatic SMS
      fallback; only one complete_password_auth is sent per invocation.

  Clubdeck.Cloud.Host --android-login [phone] [options]
      SMS fallback: request an SMS, prompt for the code at a hidden prompt, complete
      complete_phone_number_auth and write profile.json.

  Clubdeck.Cloud.Host --android-login-start [phone] [options]
  Clubdeck.Cloud.Host --android-login-complete [--phone <phone>] [options]
      Two-step SMS fallback. The pending phone/device state is mode-600 and expires after
      10 minutes. Codes are read from a hidden prompt or stdin (never argv).

  Clubdeck.Cloud.Host --android-login-resend [phone] [options]
  Clubdeck.Cloud.Host --android-login-cancel [options]
  Clubdeck.Cloud.Host --android-login-where [options]
  Clubdeck.Cloud.Host --android-login-help

Options:
  --test-root <dir>      Dedicated isolated test root. Sets profile to
                         <dir>/config/Clubdeck/profile.json and state to
                         <dir>/share/ClubdeckMediaPlayer/android-auth-state.json, creates
                         those directories with mode 700, and prints the resolved paths.
                         Cannot be combined with --profile/--state.
  --profile <path>       Target profile.json (default: <data-dir>/config/Clubdeck/profile.json)
  --state <path>         Device/pending-login state (default: <data-dir>/share/ClubdeckMediaPlayer/android-auth-state.json)
  --template <path>      Existing profile.json whose static client fields should be preserved
  --api-base <url>       Clubhouse API base URL (default: https://www.clubhouseapi.com/api/)
  --attestation-file <path>
                         Private (mode 600) JSON file with genuine optional attestation/
                         permission fields; never fabricated, never printed or persisted.
  --force-sms            Ask Clubhouse to force an SMS instead of another verification channel
  --replace-profile      Explicitly allow replacing an existing target profile.json. Without
                         this flag an existing target is refused before any network call.
  --password-stdin       Read the password from the first stdin line (for pipes/automation)
  --code-stdin           Read the SMS code from the first stdin line (for pipes/automation)

Security:
  Passwords are NEVER accepted on the command line (--password/--pass/-p are rejected) and are
  never printed or written to logs/profile. SMS codes are not accepted as positional arguments
  either. Use the hidden prompt in a terminal, or pipe the secret on stdin with the respective
  *-stdin flag. Both values remain in memory only for the request and are not persisted.
  The tool performs one request per invocation and never retries real authentication requests.

Exit codes: 0 success; 2 usage/precondition (including refused overwrite, expired pending);
3 Clubhouse rejected the request/blocked/flash-call; 4 transport or file error.

Example isolated real-account test (explicit manual action; never targets the production profile):
  Clubdeck.Cloud.Host --android-login-password --test-root "$HOME/clubdeck-android-test"
  Clubdeck.Cloud.Host --android-login-password +15551234567 --test-root "$HOME/clubdeck-android-test"
  printf '%s\n' "$CLUBHOUSE_PASSWORD" | Clubdeck.Cloud.Host --android-login-password +15551234567 \
      --test-root "$HOME/clubdeck-android-test" --password-stdin

The data directory for --profile/--state defaults comes from CDMP_DATA_DIR, /data when present
(the Cloud Host volume), or ~/.local/share/clubdeck-cloud. For a local ~/.config/Clubdeck runtime
pass --profile ~/.config/Clubdeck/profile.json explicitly. Launch an isolated Clubdeck against
a test root with XDG_CONFIG_HOME=<root>/config and --user-data-dir=<root>/config/Clubdeck.
""");
    }

    private sealed record TargetPaths(string ProfilePath, string StatePath, string? TestRoot);

    private sealed class ParsedArguments
    {
        public List<string> Positionals { get; } = new();
        public Dictionary<string, string> Options { get; } = new(StringComparer.OrdinalIgnoreCase);
        public HashSet<string> Flags { get; } = new(StringComparer.OrdinalIgnoreCase);
    }
}
