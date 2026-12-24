# Clubhouse Android password + SMS login (Phase 5.4)

This document covers the Clubhouse Android sign-in implementation in `Clubdeck.Linux.Core` and
the `Clubdeck.Cloud.Host` CLI. It is reconstructed from the decompiled Clubhouse Android APK
(`clubhouse-base.apk`, app build `1039709`, version `26.12.17`).

Phase 5.4 adds **password login** (`complete_password_auth`) as the primary path for accounts that
have migrated to Clubhouse passwords, while keeping the **SMS-code flow** as a fallback. Both
paths write a Clubdeck-compatible `profile.json` directly.

> **Verification status:** all automated checks use synthetic responses and a loopback mock HTTP
> server. No real Clubhouse account, phone number, password, SMS code, or attestation token was
> used. Real server acceptance — including whether a genuine Play Integrity attestation is required
> — is **not yet verified** and must be tested by the operator as an explicit manual action.

## Protocol implemented

Source evidence in the decompiled APK:

- `com.clubhouse.android.data.network.ClubhouseApi` — endpoint annotations
- `DefaultOnboardingRepo` — start / resend / complete / `authenticateWithPassword` call flow
- `CompletePasswordAuthRequest`, `CompletePhoneNumberAuthRequest`, `AttestationRequest`
- `StartPhoneNumberAuthRequest`, `CompleteAuthResponse`, `BasicUser`, `StartPhoneNumberAuthResponse`
- `defpackage.sl1` (`ClubhouseNetworkInterceptor`) — the exact `CH-*` headers
- `defpackage.rw2` — the Android `User-Agent` builder

Endpoints (relative to `https://www.clubhouseapi.com/api/`):

| Step | Method | Endpoint | JSON body |
|---|---|---|---|
| **Password login** | POST | **`complete_password_auth`** | `{"password":"…","phone_number":"+15551234567"}` + optional attestation/permission fields |
| Request SMS | POST | `start_phone_number_auth` | `{"phone_number":"+15551234567"}`, optional `"force_sms":true` and optional `"tokens":{…}` |
| Resend SMS | POST | `resend_phone_number_auth` | `{"phone_number":"+15551234567"}` |
| Verify SMS | POST | `complete_phone_number_auth` | `{"verification_code":"123456","phone_number":"+15551234567"}` + optional attestation/permission fields |

`CompletePasswordAuthRequest` serialization order in the APK is: `password` (required),
`phone_number` (required), `safety_net_nonce`, `safety_net_response`, `integrity_nonce`,
`integrity_response`, `rc_token`, `deep_link_url`, `contact_permission_status`,
`notification_permission_status`, `microphone_permission_status` (all optional, omitted when
null). Both completion endpoints return `CompleteAuthResponse`, which is parsed by the same shared
`ReadCompleteAuthSession` code path.

The **normal Android sequence** (confirmed in APK 26.12.17) is:

1. phone entry → `start_phone_number_auth`, whose response includes `next_sequence` (a
   `SourceLocation` wire integer) and the phone is stored in onboarding state;
2. wire code `165` (`LOGIN_PASSWORD_COLLECTION`) routes to
   `CollectPassword(PASSWORD_SIGN_IN)`, and `185` (`ONBOARDING_NON_CORE_PASSWORD_CONFIRMATION_LOGIN`)
   routes to `NON_CORE_PASSWORD_VERIFICATION`; both dispatch to `complete_password_auth`;
3. `complete_password_auth` with the password and the phone obtained from onboarding state.

`DefaultOnboardingRepo.authenticateWithPassword` itself does not call start; it reads the phone
from state (`pn7.b`, populated by start) and posts once. The CLI mirrors the whole sequence:
`--android-login-password` calls `start_phone_number_auth` first, saves the pending phone and route,
and prompts for the password only when `next_sequence` is 165 or 185. If the route is `202`
(`ONBOARDING_PASSWORD_LOGIN_INFO`, the password-setup information screen) or any other step, **no
password is sent**; the pending phone login is saved so the SMS flow can finish. A `null`
`next_sequence` produces a warning and a direct `complete_password_auth` attempt. After a wrong
password, the pending password route is reused: a deliberate retry sends only `complete_password_auth`
(no second start), matching Android's password screen. One invocation sends at most one
`complete_password_auth`; there is no automatic retry and no automatic SMS fallback. Whether the
backend accepts this client's request (or requires genuine attestation) remains unverified until
the live test.

Request headers reproduced from the Android interceptor:

- `Accept: application/json`, `User-Agent: clubhouse/android/1039709 (Android <release>; API <sdk>)`
- `CH-AppBuild: 1039709`, `CH-AppVersion: 26.12.17`
- `CH-DeviceId`, `CH-DeviceMfr`, `CH-DeviceModel`, `CH-Locale`, `CH-Keyboards` (filtered like the
  app with `[^A-Za-z _-]`), `CH-Session-Id`, `CH-Storefront-Country-Code`, `Accept-Language`
- For authenticated calls: `CH-UserID: <user_id>` and `Authorization: Token <auth_token>`
  (not sent for login requests)

Response parsing follows the Android models:

- Start: `is_blocked`, `num_digits`, `use_flashcall`, `flags`, `next_sequence`, `session_id`,
  `phone_number_error_message`, `is_low_sms_deliverability_country`, `email`.
- Complete (both password and SMS): `success`, `is_verified`, `user_profile` (`user_id`, `name`,
  `username`, `photo_url`), `auth_token`, `is_onboarding`, `session_id`, `feature_flags`,
  `number_of_attempts_remaining`, `no_attempts_remaining_message`, `post_onboarding_url`.
- Server errors (HTTP non-2xx): `error_message`, `error_code`, `number_of_attempts_remaining`.
  Raw response bodies are never copied into exceptions or logs.

### Attestation and optional fields

The APK request models carry optional Play Integrity / SafetyNet and permission fields. Phase 5.4
lets the operator supply **genuine** values via `--attestation-file <path>` (JSON, mode 600); the
implementation never fabricates or bypasses attestation, and never prints or persists the values.
Without the option, all optional fields are omitted (as in the SMS-only Phase 5.2 path).

```json
{
  "safety_net_nonce": "<genuine value>",
  "safety_net_response": "<genuine value>",
  "integrity_nonce": "<genuine value>",
  "integrity_response": "<genuine value>",
  "rc_token": "<genuine value>",
  "deep_link_url": "https://www.clubhouse.com/...",
  "contact_permission_status": true,
  "notification_permission_status": true,
  "microphone_permission_status": true
}
```

The first five become the start request's `tokens` object (only the five `AttestationRequest`
fields; `deep_link_url` and the three booleans are not sent on start). All nine are appended to a
completion request when present. The file must be `chmod 600` and is read-only input.

**This is not a substitute for a real Android attestation provider.** Obtaining valid Play Integrity
tokens is outside this CLI. If Clubhouse requires them for a live login, the request will be
rejected and that must be reported as an unresolved blocker rather than bypassed.

### Flash-call and onboarding limits

- If the start response has `use_flashcall: true`, the CLI aborts with exit code 3 and does not
  pretend an SMS was sent. It suggests trying `--force-sms` once or using password login.
  `call_phone_number_auth` is not implemented.
- Onboarding screens (`is_onboarding: true`) are not implemented. The profile is still written and
  the CLI prints a warning; an account that has never completed Clubhouse onboarding may stop on
  the onboarding UI.

## Security model (Phase 5.4)

- **Passwords are never command-line arguments.** `--password`, `--password=…`, `--pass`, `-p` are
  rejected before any request; the error message never echoes the value. Use the non-echoing
  interactive prompt or pipe the password on stdin with `--password-stdin`.
- **SMS codes are never command-line arguments.** Positional arguments to
  `--android-login-complete` are rejected. Codes are read from a hidden prompt or stdin
  (`--code-stdin` for explicit pipes). The old `CDMP_ANDROID_SMS_CODE` environment-variable path is
  removed.
- Passwords, SMS codes, and attestation values are never printed, logged, put into the state file,
  or written into `profile.json`; only the resulting session token goes into the profile (which is
  the profile's purpose, mode 600).
- **No automatic retries.** One CLI invocation performs at most one authentication completion
  request. Password login first calls `start_phone_number_auth` for the server-selected route then
  at most one `complete_password_auth`; SMS is start + complete. After a failed password no retry is
  made automatically; a deliberate re-run reuses the pending password route without another start.
  Password login never silently falls back to SMS. If a password login is routed to a non-password
  step, the CLI aborts after start without sending a password.
- **Existing profiles are protected.** Any login command that would write `profile.json` refuses
  with exit code 2 if the target already exists and `--replace-profile` was not supplied. This
  check runs before any network call. Existing profiles are also used as the static template only
  after that explicit opt-in.
- **Isolated test workflow.** `--test-root <dir>` maps the profile to
  `<dir>/config/Clubdeck/profile.json` and state to
  `<dir>/share/ClubdeckMediaPlayer/android-auth-state.json`, creates those directories mode 700,
  and prints the resolved paths. It cannot be combined with `--profile`/`--state`. Use a dedicated
  directory such as `/home/pouya/clubdeck-android-test`; never point the test at
  `~/.config/Clubdeck/profile.json` or `/data`.
- **Pending SMS login state** is mode 600 (mode enforced on load as well as save), expires after
  **10 minutes**, and is removed on load/save when expired; `--android-login-cancel` clears it.
  The state file holds the synthetic Android device identity and (only while pending) the phone
  number and server route (`next_sequence`, not sensitive). It is plain JSON, not encrypted; it
  contains no auth token and the dead unused `pending.sessionId` field was removed.
- **Redaction.** `SecretRedactor` now covers `tokens.auth` (the exact profile shape),
  `auth`, `password`, `refresh_token`, `verification_code`, `integrity_*`/`rc_token`/`safety_net_*`,
  E.164 phone numbers, and JSON-escaped strings, in addition to Telegram/Bearer/Token values.
  Exceptions never include raw response bodies.
- **Error diagnostics.** A server rejection prints `(HTTP <status>)` plus sanitized
  `(error_code: …)` and `[attempts remaining: N]` when present. Token-scheme redaction no longer
  treats short all-letter words after "Token" (e.g. `Token verification`) as credentials, while
  long or digit/symbol-containing token values remain redacted.
- `--template` is strict: malformed JSON or a non-object now fails with an error before any
  credential is sent, instead of silently falling back to default client constants.
- `--api-base` remains available for the loopback mock tests. Keep the HTTPS default for real
  account traffic; an arbitrary plain-HTTP base URL should only be a localhost mock.
- A synthetic state file can be inspected, but the real test root contains no profile until the
  operator runs the login command.

## Files

`src/Clubdeck.Linux.Core/AndroidAuth/`

- `AndroidAuthModels.cs` — device profile, input normalisation, start/session/exception models,
  pending-login state, `AndroidAuthAttestation`.
- `ClubhouseAndroidAuthClient.cs` — HTTP client for start / resend / complete-phone /
  **complete-password**, endpoint constants, shared `CompleteAuthResponse` parser, optional
  attestation mapping.
- `AndroidAuthStateStore.cs` — mode-600 state with 10-minute pending-login TTL and cleanup.
- `AndroidAuthFile.cs` — atomic mode-600 file writes for auth material.
- `ClubdeckProfileFactory.cs` — constructs and writes `profile.json`; corrected PubNub subscriber
  key and strict template validation.

`src/Clubdeck.Cloud.Host/`

- `AndroidAuthCli.cs` — password/SMS workflows, hidden/stdin secret input, `--test-root`,
  overwrite guard, `--attestation-file`, cancel/where/help.
- `AndroidAuthPrompt.cs` — non-echoing terminal prompt or stdin line reader.
- `Logging/SecretRedactor.cs` — expanded redaction patterns.
- `Program.cs` routes `--android-*` arguments to the CLI before the web host starts.

`tests/Clubdeck.Linux.Core.Tests/AndroidAuthTests.cs` — P5-1 … P5-16.
`scripts/prepare-android-test-dir.sh` — creates a private isolated test root (does not touch the
production profile, `/data`, or Docker data). `docs/Android-Login.md` — this document.

## Build

```bash
cd /home/pouya/clubdeck-mediaplayer-linux
export DOTNET_ROOT=/home/pouya/.dotnet
export PATH="$DOTNET_ROOT:$PATH"

# Build/test (synthetic tests, no real network)
dotnet build src/Clubdeck.Cloud.Host/Clubdeck.Cloud.Host.csproj -c Release
dotnet run --project tests/Clubdeck.Linux.Core.Tests/Clubdeck.Linux.Core.Tests.csproj -c Release

# Framework-dependent Linux Cloud Host publish
dotnet publish src/Clubdeck.Cloud.Host/Clubdeck.Cloud.Host.csproj -c Release \
  -o release/phase54/cloud-host

# Optional native Linux UI (Avalonia) publish; it does not contain the Android auth CLI
dotnet publish src/ClubdeckMediaPlayer.Linux/ClubdeckMediaPlayer.Linux.csproj -c Release \
  -r linux-x64 --self-contained false -o release/phase54/avalonia-linux-x64
```

The host can then be invoked as:

```bash
CLUBDECK_DLL=/home/pouya/clubdeck-mediaplayer-linux/release/phase54/cloud-host/Clubdeck.Cloud.Host.dll
dotnet "$CLUBDECK_DLL" --android-login-help
```

### Docker image

The existing Docker pipeline stages the prebuilt Clubdeck Electron runtime into `vendor/clubdeck`
(gitignored, no credentials) and builds the Cloud Host image:

```bash
cd /home/pouya/clubdeck-mediaplayer-linux
bash scripts/stage-docker-context.sh
TMPDIR=/var/tmp docker build -t clubdeck-cloud:0.9.4-cloud.3 .
```

Do not overwrite the previous `clubdeck-cloud:0.9.4-cloud.1` or `.2` images. Never add production
`profile.json` or Docker persistent data to the image/context. `.3` is the latest build (adds the
non-auth diagnostic fixes from the 2026-12-22 failure investigation; `.2` was the build used for the
failed live attempt). Smoke-test the CLI inside the image with no network and no persistent mounts:

```bash
docker run --rm --network none --user 10001:10001 --entrypoint /usr/bin/dotnet \
  clubdeck-cloud:0.9.4-cloud.3 /app/Clubdeck.Cloud.Host.dll --android-login-help
```

No deployment (Railway or otherwise) is part of Phase 5.4.

## CLI usage

Command names and options are shown by `--android-login-help`.

### 1. Password login — recommended for password-migrated accounts

Interactive (phone and password are typed at prompts; the password prompt does not echo):

```bash
dotnet "$CLUBDECK_DLL" --android-login-password --test-root "$HOME/clubdeck-android-test"
```

or pass the phone explicitly (the password is still prompted, never passed as an argument):

```bash
dotnet "$CLUBDECK_DLL" --android-login-password +15551234567 \
  --test-root "$HOME/clubdeck-android-test"
```

Non-interactive password supply via stdin (no shell history/argv exposure; use a private pipe):

```bash
read -rsp 'Clubhouse password: ' CLUBHOUSE_PASSWORD; echo
printf '%s\n' "$CLUBHOUSE_PASSWORD" | dotnet "$CLUBDECK_DLL" \
  --android-login-password +15551234567 \
  --test-root "$HOME/clubdeck-android-test" --password-stdin
unset CLUBHOUSE_PASSWORD
```

The password command follows the Android sequence:

1. `start_phone_number_auth` for the phone (unless a matching pending password route is already
   active). This may route to password sign-in, an SMS code, or password-setup info.
2. If `next_sequence` is `165` or `185`, the CLI prompts for the password (non-echoing) and sends
   exactly one `complete_password_auth`. If it is `202` or another step, **no password is sent**:
   the CLI exits 3 and tells you to finish `--android-login-complete` if an SMS arrived, or to use
   `--android-login`.
3. On success the profile and state are written to:

- profile: `<test-root>/config/Clubdeck/profile.json`
- state: `<test-root>/share/ClubdeckMediaPlayer/android-auth-state.json` (no pending phone;
  contains only the synthetic device identity)

The CLI prints the resolved paths, the start result (`next_sequence`), the target profile path, and
the login identity. It never prints the password or auth token. If Clubhouse rejects the password,
the error message and `attempts remaining` are shown and the CLI exits 3; nothing is retried or
switched to SMS. The pending phone route stays for up to 10 minutes, so a deliberate re-run with the
same phone reuses it and sends only another `complete_password_auth` (no new start). Use
`--android-login-cancel` to clear it. Discard the password variable and use the prompt if possible.

### 2. SMS fallback

Interactive one-shot (prompts for the SMS code at a hidden prompt):

```bash
dotnet "$CLUBDECK_DLL" --android-login +15551234567 \
  --test-root "$HOME/clubdeck-android-test"
```

Two-step flow (phone/device state is shared; pending logins expire after 10 minutes):

```bash
dotnet "$CLUBDECK_DLL" --android-login-start +15551234567 \
  --test-root "$HOME/clubdeck-android-test"
# ... SMS arrives ...
dotnet "$CLUBDECK_DLL" --android-login-complete \
  --test-root "$HOME/clubdeck-android-test"        # hidden prompt
# or pipe the code on stdin (no argv, no env var):
printf '%s\n' "$SMS_CODE" | dotnet "$CLUBDECK_DLL" --android-login-complete \
  --code-stdin --test-root "$HOME/clubdeck-android-test"
```

`--android-login-complete` rejects positional codes; use the prompt or stdin. `--code-stdin`
forces stdin when input is a terminal. `--android-login-cancel` clears a pending login. Resend:

```bash
dotnet "$CLUBDECK_DLL" --android-login-resend +15551234567 \
  --test-root "$HOME/clubdeck-android-test"
```

If `start_phone_number_auth` reports `is_blocked` or `use_flashcall`, the CLI exits 3 without
requesting an SMS code. If the server routes the number to password sign-in (`next_sequence`
165/185), the SMS commands save the pending route and exit 3 with a message to run
`--android-login-password` (no SMS prompt; the password command then reuses the pending route
without another start). SMS availability for password-migrated accounts is not guaranteed; try
password login first.

### Verify isolation before sending anything

```bash
dotnet "$CLUBDECK_DLL" --android-login-where --test-root "$HOME/clubdeck-android-test"
```

This creates/prepares the mode-700 test-root directories and prints the exact profile and state
paths without any network call. The prepared test root for this workspace is
`/home/pouya/clubdeck-android-test` (empty; no profile yet).

To run Clubdeck against the generated profile in isolation, use the same root as its user-data
directory and config home:

```bash
XDG_CONFIG_HOME="$HOME/clubdeck-android-test/config" \
  /opt/clubdeck-build/release/linux-unpacked/clubdeck \
  --user-data-dir="$HOME/clubdeck-android-test/config/Clubdeck"
```

Alternatively, the isolated root can serve as the Cloud Host data dir (`CDMP_DATA_DIR`) without
touching `/data`. Never export that for the production host.

### Where the profile goes without `--test-root`

- `--profile <path>` / `--state <path>` override individual targets.
- Otherwise `<data-dir>/config/Clubdeck/profile.json` and
  `<data-dir>/share/ClubdeckMediaPlayer/android-auth-state.json`, where `<data-dir>` is
  `CDMP_DATA_DIR` if set, `/data` when it exists (Cloud Host volume), or
  `~/.local/share/clubdeck-cloud`.
- A local Clubdeck installation reads `~/.config/Clubdeck/profile.json`; for that target pass
  `--profile ~/.config/Clubdeck/profile.json`, but **do not use the production profile for a
  real-account test**. Use the dedicated test root.
- `--replace-profile` is required before any existing target profile can be overwritten; without
  it, the command refuses before sending credentials.
- Stop the running Clubdeck/Cloud Host before replacing its profile, then restart it. The finished
  profile is a regular Clubdeck session.

Other options:

- `--template <path>` — existing profile used to preserve static client fields (API root,
  Agora/PubNub keys, user agents, locale, etc.). Malformed/non-object templates fail before any
  credential is sent. Old tokens in the template are never reused.
- `--force-sms` — sends `force_sms:true` on start.
- `--attestation-file <path>` — private JSON with genuine optional attestation fields (see above).
- `--replace-profile` — explicit opt-in to overwrite an existing target profile.
- `--api-base <url>` — override API base (loopback mocks/tests only for real-account safety).
- `--android-login-where`, `--android-login-cancel`, `--android-login-help`.

## profile.json contents

The factory writes the same 21 top-level keys the Clubdeck Electron login screen stores:

`apiRoot`, `userAgent`, `userAgentStatic`, `appVersion`, `appBuild`, `agoraKey`, `pubnubRoot`,
`pubnubPubKey`, `pubnubSubKey`, `pubnubSDK`, `languages`, `locale`, `acceptLanguages`, `deviceId`,
`timezone`, `user`, `tokens.auth`, `token`, `userId`, `verified`, `_debug`.

- `user` comes from Android's `user_profile` (`user_id`, `name`, `username`, `photo_url`); a
  `share_url` is synthesised from the username if Android omitted it (or preserved from a
  template for the same user).
- `token`, `tokens.auth`, `userId`, `verified` come from `auth_token`, `user_profile.user_id`
  and `is_verified`.
- `_debug` is the complete Android response (including `auth_token`), matching the Electron
  profile layout.
- Static defaults are the public client constants already present in the working Clubdeck
  profile and the APK. The corrected default PubNub subscriber key is
  `sub-c-a4abea84-9ca3-11ea-8e71-f2b83ac9263d` (APK 26.12.17 `zx.java:53` and the working
  production profile). Templates still override defaults when supplied.
- `EncryptedSessionBootstrap.IsValidClubdeckProfileJson` must accept the result; the profile is
  written atomically with mode 600 (directory mode 700) on Linux.

## Tests (synthetic only)

`tests/Clubdeck.Linux.Core.Tests/AndroidAuthTests.cs` now contains P5-1 … P5-16. All HTTP calls
are to `MockHttpHandler` or a loopback Kestrel mock. No test contacts Clubhouse.

New in Phase 5.4:

- **P5-8** exact `complete_password_auth` endpoint/headers, password + normalised phone body,
  optional attestation names/counts, `CompleteAuthResponse` parsing, `tokens` on start.
- **P5-9** password error parsing/attempts, exception/ToString no password or token/raw-body leak,
  one request only (no retry), empty password/invalid phone rejected before HTTP.
- **P5-10** CLI rejects `--password` argv and positional SMS code, never echoes them, writes no
  profile/state.
- **P5-11** CLI password E2E through a loopback mock: `start_phone_number_auth` (phone only, never
  a password) → `complete_password_auth`; profile/state land only in the `--test-root`, mode
  600/700, correct token/user, no pending phone after success, output has no password/token, and a
  second invocation without `--replace-profile` exits 2 before any request and leaves the profile
  untouched.
- **P5-12** `--android-login-where` path resolution/mode 700 and malformed-template rejection.
- **P5-13** pending SMS login TTL boundary (valid just before 10 min, cleared after), persisted
  cleanup, `--android-login-cancel`, and mode-600 enforcement on load.
- **P5-14** CLI `next_sequence` routing: a 202 (password-setup info) route sends no password and
  saves the pending route; a wrong password (route 165) yields start + one complete, exit 3 and a
  retained pending route; the deliberate retry reuses the pending route (no second start) and
  succeeds; no automatic retry.
- **P5-15** SMS fallback one-shot CLI E2E: start → code via stdin → `complete_phone_number_auth`
  → profile; never contains a password, never echoes the code/token.
- **P5-16** `start_phone_number_auth` failure path (loopback mock): HTTP 200 `success:false` and
  HTTP 401 + `error_code`/attempts both exit 3 **before** any pending state, password prompt or
  `complete_password_auth`; the server wording `login did not pass Token verification!` stays
  readable; `(HTTP 200)`/`(HTTP 401)` and `error_code`/attempts are shown; no password leaks.
- **P5-7** expanded redaction: nested `tokens.auth`, password, phone, escaped JSON,
  refresh/verification/integrity fields, exception text; short all-letter words after "Token"
  (e.g. `verification`) are preserved while long or digit/symbol token values stay redacted.
- **P5-5** now also asserts the corrected PubNub subscriber key and rejects the old typo.

After the 2026-12-22 failure investigation (P5-16): Android auth suite **16/16** and full suite
**54/54** on the diagnostic build.

Run the full harness with:

```bash
dotnet run --project tests/Clubdeck.Linux.Core.Tests/Clubdeck.Linux.Core.Tests.csproj -c Release
# fast auth-only iteration:
dotnet tests/Clubdeck.Linux.Core.Tests/bin/Release/net8.0/Clubdeck.Linux.Core.Tests.dll --android-only
```

## Observed live failure (2026-12-22)

The first explicit live password attempt **failed during `start_phone_number_auth`**, before any
password prompt or `complete_password_auth`; no password was sent and no profile was written. The
state file remained `pending:null`. The server error was sanitized as
`Android login failed: login did not pass Token <REDACTED>!`; the `<REDACTED>` part was a local
over-redaction of an ordinary word (almost certainly `verification`), now fixed. A local
redaction/diagnostics bug was confirmed; no local auth parsing/validation bug was found. The HTTP
status/error_code were not captured by that build. Details, evidence and open questions are in
[Android-Login-Failure-Investigation.md](Android-Login-Failure-Investigation.md). No live retry was
performed and the production profile was untouched.

## Not verified / remaining risks

- **No successful real sign-in has occurred.** The 2026-12-22 attempt failed at
  `start_phone_number_auth` (see above). Whether Clubhouse accepts the remaining sequence, whether
  the account has a password, what `next_sequence` it returns, and whether genuine attestation is
  mandatory remain unverified. The error wording suggests a Token/attestation gate; that is not
  confirmed without the HTTP status/error code.
- The password route codes `165`/`185` and the non-password `202` come from static APK routing
  evidence. If the live server returns a different code, the CLI saves the pending phone login and
  exits 3 without sending a password — report the sanitized `next_sequence`/error for adjustment.
- The `phone_number` used for password login comes from local input/pending state; the actual
  phone account eligibility is server-side.
- Play Integrity/SafetyNet attestation values are not produced or synthesized. `--attestation-file`
  only forwards genuine values an operator already has. A live failure caused by missing/expired
  attestation is an unresolved external dependency, not something to bypass.
- `--attestation-file` is untested against a real server; its JSON mapping is unit-tested only.
- Flash-call challenge flow and Clubhouse onboarding are not implemented.
- Live SMS delivery and live password acceptance are untested; password-migrated accounts may not
  accept SMS.
- Launching Clubdeck against the generated profile, audio, and Cloud Host integration with the
  test root are not part of the mocked tests.
- State and profile are plaintext on disk by design (mode 600, directory 700); protect the test
  root and delete/rotate test credentials as appropriate.
