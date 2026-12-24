# Clubdeck Android Password Login + Testable Linux Build — Phase 5.4

- **Date:** 2026-12-22 (Asia/Tehran)
- **Repo:** `/home/pouya/clubdeck-mediaplayer-linux` (WSL Ubuntu; Windows UNC prefix `\\wsl.localhost\Ubuntu`)
- **Status:** Implementation complete; **clean full suite 53 passed / 0 failed** and Android auth suite
  15/15 on final binaries; Linux Cloud Host, Avalonia Linux build, and Docker image built.
  **Real-account login has NOT been attempted** — it is left as an explicit user-triggered action.
- **Not performed:** no real Clubhouse login, no real SMS, no real password, no Play Integrity bypass,
  no Railway/remote deployment, no production profile modification, no Docker persistent-data access.

> This report separates **verified synthetic behavior** from **unverified live behavior**. A green test
> suite is not evidence that Clubhouse's live server accepted the request.

---

## 1. Result summary

| Task | Result |
|---|---|
| Implement `complete_password_auth` with APK endpoint/models | Done: exact request fields, `CompleteAuthResponse` shared parser, optional attestation mapping; CLI mirrors the APK start → next_sequence → password-complete sequence |
| Secure password input; never argv or logs | Done: non-echoing prompt or stdin only; argv rejected; no print/log/persist; tests assert no echo/leak |
| Reuse headers / UA / device / session / profile creation | Done: same `CH-*` headers, device profile, shared completion parser and `ClubdeckProfileFactory` |
| Integrate into CLI with clear workflow | Done: `--android-login-password`, `--where`, `--cancel`, `--test-root`, `--replace-profile`, help |
| Preserve SMS fallback | Done: one-shot `--android-login`, two-step start/complete, resend; codes now prompt/stdin-only |
| Fix PubNub key + critical Phase 5.2 defects | Fixed: F1–F8 (details in §3); F9/F10/F11 partially or documented residual |
| Verify generated profile goes to isolated Clubdeck user-data directory | Done: `--test-root` mapping + loopback CLI E2E test asserting exact paths/modes; test root prepared |
| Automated synthetic tests | Done: P5-1 … P5-15; **Android auth suite 15/15**; full-suite result in §5.1 |
| Build actual Linux app + Docker image | Done: Cloud Host publish, Avalonia Linux publish, `clubdeck-cloud:0.9.4-cloud.2` built + CLI smoke-tested |
| Prepare separate test profile/state directory | Done: `/home/pouya/clubdeck-android-test` (mode 700, empty; no profiles/secrets) |
| Real login attempt | **Not attempted** — must be run by the user; see §8 |

---

## 2. Password-auth protocol implemented (APK 26.12.17, build 1039709)

Evidence: jadx sources under `/home/pouya/.cache/apk-analysis/jadx-merged/sources/`.

- Endpoint: `ClubhouseApi.java:687-688` — `@rr7("complete_password_auth")`, response
  `CompleteAuthResponse`. Implemented as `POST complete_password_auth` on the configured base URL.
- Request model: `CompletePasswordAuthRequest.java` — fields in serialization order:
  1. `password` (required)
  2. `phone_number` (required)
  3. `safety_net_nonce`
  4. `safety_net_response`
  5. `integrity_nonce`
  6. `integrity_response`
  7. `rc_token`
  8. `deep_link_url`
  9. `contact_permission_status`
  10. `notification_permission_status`
  11. `microphone_permission_status`
  Optional null fields are omitted, as in the Kotlin serializer.
- Response: shared `CompleteAuthResponse` parser (`ReadCompleteAuthSession` in
  `ClubhouseAndroidAuthClient.cs:168`) used by both password and SMS completion. It requires
  `success=true`, non-empty `auth_token`, a `user_profile` object and positive `user_id`; parses
  `is_verified`, `is_onboarding`, `session_id`, `post_onboarding_url`, attempts fields, feature flags,
  and keeps the full raw response for `_debug`.
- Android flow (confirmed static evidence): normal phone entry calls `start_phone_number_auth`; its
  `next_sequence` routes to password entry for wire code `165` (`LOGIN_PASSWORD_COLLECTION` →
  `PASSWORD_SIGN_IN`) or `185` (`ONBOARDING_NON_CORE_PASSWORD_CONFIRMATION_LOGIN` →
  `NON_CORE_PASSWORD_VERIFICATION`). `DefaultOnboardingRepo.authenticateWithPassword` then reads phone
  `pn7.b` and posts `complete_password_auth` once; it does not call start itself. `202`
  (`ONBOARDING_PASSWORD_LOGIN_INFO`) is an information screen, not password sign-in. The CLI mirrors
  the proven sequence: start → route check → password prompt → complete; non-password routes abort
  without sending a password and keep the pending phone login for SMS completion. A retry after a
  wrong password reuses a pending password route without another start. **Whether the live server
  accepts this client's exact requests is unverified until the real test.**
- Exact password body from the CLI when no attestation is supplied: only `password` and
  `phone_number`; password is not trimmed/normalized (empty rejected before HTTP; length cap 1024).
- Password-route detection uses `next_sequence` from the start response;
  `AndroidStartAuthResult.NextSequence` was added and `PendingAndroidLogin.NextSequence` persists it
  across invocations. `--android-login-password` calls start at most once per invocation and sends at
  most one `complete_password_auth`.
- Headers: same verified interceptor headers (`Accept`, exact `User-Agent`, `CH-AppBuild 1039709`,
  `CH-AppVersion 26.12.17`, `CH-DeviceId/Mfr/Model/Locale/Keyboards/Session-Id/Storefront`,
  `Accept-Language`); no `Authorization` is sent for password login. Device identity and profile
  creation are unchanged from Phase 5.2.
- Attestation: `AndroidAuthAttestation` (`AndroidAuthModels.cs`) added. All nine optional
  completion fields map to request names exactly; the five `AttestationRequest` fields map into the
  start request's `tokens` object. Values are only sent when the operator supplies genuine values
  via `--attestation-file` (mode-600 JSON); nothing is synthesized/bypassed, and values are never
  printed or persisted.
- SMS fallback unchanged at the protocol level: `start_phone_number_auth`,
  `resend_phone_number_auth`, `complete_phone_number_auth` with the same bodies/headers; optional
  attestation is also accepted on start/SMS-complete.

**PubNub fix (F1):** `ClubdeckProfileFactory.DefaultPubNubSubKey` now equals
`sub-c-a4abea84-9ca3-11ea-8e71-f2b83ac9263d` (`ClubdeckProfileFactory.cs:30`; APK `defpackage/zx.java:53`
and the working profile). A literal regression assertion was added to P5-5.

---

## 3. Phase 5.2 defects — disposition

| ID | Severity | Disposition |
|---|---|---|
| F1 wrong PubNub subkey | High | **Fixed**; constant corrected + test asserts literal |
| F2 no password login | High | **Fixed**; APK start→route→complete flow, CLI, tests |
| F3 phone/code argv, code leakage | Medium | **Fixed for credentials**: positional SMS codes rejected; `--password`/`--pass`/`-p` rejected; old `CDMP_ANDROID_SMS_CODE` path removed; hidden prompt/stdin for both secrets. Phone can still be passed positionally/`--phone` for automation; if omitted, prompt. Docs recommend interactive prompt. |
| F4 pending login never expires / dead sessionId | Medium | **Fixed**: 10-minute `PendingLoginLifetime`, TTL cleanup on load/save (rewrites state), `--android-login-cancel`, dead `Pending.SessionId` removed; pending now also stores the non-sensitive `next_sequence` route for retries |
| F5 SecretRedactor gaps | Medium | **Fixed**: nested `tokens.auth`, bare `auth`, `password`, `refresh_token`/`id_token`/`session_token`, verification/SMS/attestation keys, E.164 phone, escaped JSON; exception-text tests added |
| F6 flashcall unhandled | Medium | **Fixed**: `use_flashcall=true` aborts with exit 3, no pending state; suggests `--force-sms` or password |
| F7 malformed template silently ignored | Low | **Fixed**: strict `InvalidDataException` for bad JSON/non-object, pre-validated before any credential is sent |
| F8 state load doesn't enforce 600 | Low | **Fixed**: `EnforceFileMode600` on load; test |
| F9 no cancellation wired | Low | **Residual**: client methods accept `CancellationToken`; CLI uses default Ctrl+C process termination and the existing 30 s HTTP timeout; no custom Ctrl+C handler |
| F10 raw server text / identity output | Low | **Mitigated**: server messages and error codes/fields sanitized; identity label sanitized/control-stripped/truncated; name/username/userId are still printed on success (needed to confirm account) |
| F11 arbitrary http `--api-base` / timezone fallback | Low | **Residual**: HTTPS default; arbitrary base accepted for loopback mocks only (docs warn); timezone still falls back to host local when no template |

Additional hardening in this phase: overwrite guard for existing target profiles, `--test-root`
isolation, strict private-permission check for `--attestation-file`, no retries, no automatic
password→SMS fallback, server-route gating (no password sent on non-password routes), and redacted
errors.

---

## 4. Files changed / added

- `src/Clubdeck.Linux.Core/AndroidAuth/ClubhouseAndroidAuthClient.cs` — password endpoint/method
  (`:140`), shared `ReadCompleteAuthSession` (`:169`), optional attestation helpers (`:351`), endpoint
  constants, `next_sequence` parsing in start.
- `src/Clubdeck.Linux.Core/AndroidAuth/AndroidAuthModels.cs` — `AndroidAuthAttestation`;
  `AndroidStartAuthResult.NextSequence` (`:102`); `PendingAndroidLogin.NextSequence` (`:147`); removed
  dead `PendingAndroidLogin.SessionId`.
- `src/Clubdeck.Linux.Core/AndroidAuth/AndroidAuthStateStore.cs` — `PendingLoginLifetime = 10 min`
  (`:17`), TTL cleanup on load/save (`:66`, `:93`), mode-600 enforcement on load (`:43`).
- `src/Clubdeck.Linux.Core/AndroidAuth/ClubdeckProfileFactory.cs` — PubNub key (`:30`), strict
  template (`:119`).
- `src/Clubdeck.Cloud.Host/AndroidAuthCli.cs` — route constants/helper (`:34-39`), password flow
  (`:277`) with start→route check→password→complete, pending-route reuse, stdin-only secrets,
  `--test-root` (`:405`), attestation file loader (`:475`), overwrite guard (`:118`), argv rejection in
  parser (`:631`), flash-call abort, cancel/where/help; SMS flows also save the route and stop if the
  server routes to password sign-in (`:170`, `:212`).
- `src/Clubdeck.Cloud.Host/AndroidAuthPrompt.cs` — new non-echoing prompt/stdin reader
  (`ReadSecret`, `:12`).
- `src/Clubdeck.Cloud.Host/Logging/SecretRedactor.cs` — expanded patterns (`:25`, `:30`, `:32`).
- `tests/Clubdeck.Linux.Core.Tests/AndroidAuthTests.cs` — P5-8 … P5-15 (`All` list `:58-65`),
  P5-1/5/6/7/11 updated; loopback Kestrel CLI E2E helpers; route/retry and SMS-fallback E2E.
- `tests/Clubdeck.Linux.Core.Tests/Program.cs` — `--android-only` fast auth-suite switch.
- `docs/Android-Login.md` — rewritten for Phase 5.4 (protocol, route/start sequence, security, exact
  commands, build, attestation file format, tests, unverified items).
- `scripts/prepare-android-test-dir.sh` — new; prepares a dedicated mode-700 test root and refuses
  production/config paths; does not delete or read credentials.
- `docs/Phase-5.4-Report.md` — copy of this report.

---

## 5. Automated verification

### 5.1 Test runs

Harness: custom console runner `tests/Clubdeck.Linux.Core.Tests` (no xunit).

```
run 1 (pre where-order fix):                     50 passed, 1 failed  (P5-12 test-root mode; fixed)
run 2 (after where-order fix):                   51 passed, 0 failed
run 3 (pre start-route, P5-1..13):               50 passed, 1 failed  (all P5 pass; unrelated P4-5 flake)
run 4 (final start-route binaries, P5-1..15):    52 passed, 1 failed  (all P5 pass; same unrelated P4-5 flake)
run 5 (clean final rerun, no concurrent load):   53 passed, 0 failed  <-- final full-suite result
Android-only (final binaries):                   15 passed, 0 failed
```

- **Final full-suite log:** `C:\AI-Bridge\diagnostics\phase54\test-run-5-full.txt` (53/53)
- **Final auth-only log:** `C:\AI-Bridge\diagnostics\phase54\test-android-only-2.txt` (15/15)
- Earlier logs: `test-run-2.txt`, `test-run-3-final.txt`, `test-run-4-final.txt`
- P4-5 is the pre-existing real-time Mini App WebSocket test (`CloudPhase3Tests.cs`); it flaked in
  runs 3 and 4 (while Docker image smoke tests were running concurrently) and passed in runs 2 and
  5. It is not an Android-auth test and was not modified. No P5 test failed in any run after the
  P5-12 ordering fix.
- `--android-only` is a fast auth-suite switch added to the test harness; the default invocation
  still runs all 53 tests.
- All auth tests use `MockHttpHandler` or a loopback Kestrel mock on `127.0.0.1`; no Clubhouse
  domain or outbound auth call is used.

### 5.2 New Phase 5.4 tests (P5-8 … P5-15)

- **P5-8** `complete_password_auth`: exact path/URI, POST, `CH-*` headers, normalized phone,
  untrimmed password, only 2 fields by default, all 11 fields with attestation, start `tokens`
  object has only the five AttestationRequest fields, response parsed including `_debug`.
- **P5-9** password error body parsing (attempts/error code), no password/auth-token/raw-body in
  exception/ToString, exactly 1 request (no retry), empty password/invalid phone rejected pre-HTTP.
- **P5-10** CLI rejects `--password` argv and positional SMS code (exit 2, no echo, no profile/state).
- **P5-11** CLI password E2E via loopback mock: `start_phone_number_auth` (phone only, never a
  password) → `complete_password_auth`; profile/state only under `--test-root`; mode 600/700;
  token/user correct; no pending phone; no password/token in stdout/stderr; 2nd run without
  `--replace-profile` exits 2 before any HTTP and leaves profile bytes unchanged.
- **P5-12** `--android-login-where` resolves test-root profile/state paths, creates mode-700 dirs,
  no network; `--test-root` + `--profile` rejected; malformed/non-object template throws
  `InvalidDataException`.
- **P5-13** pending TTL boundary (valid at 10 min − 1 s, cleared at +1 s), phone removed from
  rewritten state, `--android-login-cancel` clears live pending, mode-600 enforced on load.
- **P5-14** CLI `next_sequence` routing: a `202` route sends no password (exit 3), keeps pending
  route; a wrong password on route `165` sends start + exactly one complete (exit 3) and retains the
  pending route; the deliberate retry skips start (one complete only) and succeeds; attempts-remaining
  surfaced and password never printed.
- **P5-15** SMS fallback one-shot CLI E2E: start → code via stdin (`--code-stdin`) →
  `complete_phone_number_auth` → isolated profile; request bodies carry no password; output does not
  echo code/token.
- **P5-7 (extended)** nested `tokens.auth`, password, phone, escaped JSON, refresh/verification/
  integrity/rc_token fields, exception text; attestation ToString redacted.
- **P5-5** corrected PubNub subscriber key; **P5-6** live timestamp + no sessionId field.

### 5.3 Production-data safety verification

- Production profile `/home/pouya/.config/Clubdeck/profile.json`:
  - before: mode 600, 3519 bytes, mtime 2026-12-18 21:33:50 +0330, SHA-256 prefix `c0e43b288a1e3fb3…`
  - after: identical mode/size/mtime and prefix — **not modified**.
- `/data` and `/home/pouya/.local/share/clubdeck-cloud` do not exist; not created.
- Test root `/home/pouya/clubdeck-android-test`: only five mode-700 directories; **zero files**.
  No profile/state exists until the user runs a real login.
- `vendor/clubdeck` staged runtime contains no `profile.json`/`*.enc` (script guard verified);
  `.gitignore` excludes `vendor/` and `release/`.
- No Docker containers left (`docker ps -a` empty); existing `clubdeck-cloud:0.9.4-cloud.1` image
  preserved (not overwritten).
- No Railway/remote deploy performed.

---

## 6. Builds and artifacts

All build commands use `DOTNET_ROOT=/home/pouya/.dotnet` and `/home/pouya/.dotnet/dotnet`.

| Artifact | Path | Notes |
|---|---|---|
| Linux Cloud Host publish (FDD) | `/home/pouya/clubdeck-mediaplayer-linux/release/phase54/cloud-host/` | 1.1 MB; `Clubdeck.Cloud.Host.dll` 349184 B, SHA-256 prefix `dc201e3776edec67…`; includes Android auth CLI + start-route password flow |
| Avalonia Linux UI publish (FDD) | `/home/pouya/clubdeck-mediaplayer-linux/release/phase54/avalonia-linux-x64/` | 19 MB; builds successfully; separate desktop UI, does not contain the Android auth CLI (auth is in Cloud Host as before) |
| Docker image | `clubdeck-cloud:0.9.4-cloud.2`, image ID `0bcf3d5b921e` | 1.74 GB; built from `Dockerfile` with `vendor/clubdeck` Electron 2.6.5 runtime; old `0.9.4-cloud.1` preserved |
| Staged runtime (gitignored) | `/home/pouya/clubdeck-mediaplayer-linux/vendor/clubdeck` | 368 MB, copied by `scripts/stage-docker-context.sh`; no credentials |
| Test root | `/home/pouya/clubdeck-android-test` | mode 700, empty profile/state directories prepared |

Docker build log: `C:\AI-Bridge\diagnostics\phase54\docker-build-final2.txt` (final; earlier `docker-build-final.txt`/`docker-build.txt` were pre-start-route builds overwritten by the final tag).
Docker smoke (no network, no mounts, `--rm`, user 10001):

```
docker run --rm --network none --user 10001:10001 --entrypoint /usr/bin/dotnet \
  clubdeck-cloud:0.9.4-cloud.2 /app/Clubdeck.Cloud.Host.dll --android-login-help
docker run ... --android-login-where --test-root /tmp/cdmp-smoke-root
docker run ... --android-login-password --test-root ... --password does-not-matter
```

Results: help printed the Phase 5.4 password/SMS usage; `where` resolved
`/tmp/cdmp-smoke-root/config/Clubdeck/profile.json` and
`/tmp/cdmp-smoke-root/share/ClubdeckMediaPlayer/android-auth-state.json`; argv password rejection
printed the “never accepted as command-line arguments” message and did not echo the value.
`docker ps -a` remained empty. These container checks created nothing on the host.

No `docker compose`, persistent volume mount, or prune was used.

---

## 7. Real-account test procedure (must be run by the user)

The automation intentionally did **not** run any command below. Use the dedicated test root only;
do not point at `~/.config/Clubdeck/profile.json`, `/data`, or an existing authenticated profile.

From WSL:

```bash
cd /home/pouya/clubdeck-mediaplayer-linux
DLL=/home/pouya/clubdeck-mediaplayer-linux/release/phase54/cloud-host/Clubdeck.Cloud.Host.dll

# No-network path check (optional):
DOTNET_ROOT=/home/pouya/.dotnet /home/pouya/.dotnet/dotnet "$DLL" \
  --android-login-where --test-root /home/pouya/clubdeck-android-test

# Explicit user-triggered password login. Both prompts are non-echoing for the password.
# Typing the phone at the prompt avoids even the phone being in argv.
DOTNET_ROOT=/home/pouya/.dotnet /home/pouya/.dotnet/dotnet "$DLL" \
  --android-login-password --test-root /home/pouya/clubdeck-android-test

# Or pass the phone explicitly:
DOTNET_ROOT=/home/pouya/.dotnet /home/pouya/.dotnet/dotnet "$DLL" \
  --android-login-password +15551234567 --test-root /home/pouya/clubdeck-android-test
```

Expected sequence: `start_phone_number_auth` (phone only, no password) → server `next_sequence`
165 or 185 → hidden password prompt → exactly one `complete_password_auth`; output prints
`next_sequence`, the start result and on success
`Clubdeck profile written: /home/pouya/clubdeck-android-test/config/Clubdeck/profile.json`.
State at `/home/pouya/clubdeck-android-test/share/ClubdeckMediaPlayer/android-auth-state.json`
then contains only the synthetic device identity (no pending phone).

If the start response routes elsewhere (`next_sequence` 202 password-setup info or any other step),
the CLI **does not send a password**: it exits 3, prints the route and saves the pending phone login.
If an SMS arrives, finish with `--android-login-complete --test-root ...`; otherwise restart with
`--android-login` (SMS fallback). If the password is rejected, exit is 3 and no retry is made
automatically; the pending password route is kept (≤10 min), so re-running the password command
reuses it and sends only another `complete_password_auth` (no new start).

Exit codes: `0` success; `2` usage/precondition (overwrite refused, expired/missing pending,
bad args, no secret); `3` Clubhouse rejected/blocked/flashcall/non-password route; `4` transport/file
error.

If the account has no password / chooses SMS fallback:

```bash
DOTNET_ROOT=/home/pouya/.dotnet /home/pouya/.dotnet/dotnet "$DLL" \
  --android-login --test-root /home/pouya/clubdeck-android-test
# or two-step:
... --android-login-start +15551234567 --test-root /home/pouya/clubdeck-android-test
... --android-login-complete --test-root /home/pouya/clubdeck-android-test   # hidden prompt
```

If Clubhouse requires real Play Integrity attestation, supply genuine values only via
`--attestation-file <mode-600 JSON>` (format in `docs/Android-Login.md`). If rejected without them,
that is an external blocker; do not bypass the protection. No valid attestation values exist in this
repo or test environment.

After a successful real login, verify the target with:

```bash
stat -c '%a %s %y %n' /home/pouya/clubdeck-android-test/config/Clubdeck/profile.json
# should be mode 600; launch isolated Clubdeck with:
XDG_CONFIG_HOME=/home/pouya/clubdeck-android-test/config \
  /opt/clubdeck-build/release/linux-unpacked/clubdeck \
  --user-data-dir=/home/pouya/clubdeck-android-test/config/Clubdeck
```

Or use the same root as `CDMP_DATA_DIR` for an isolated Cloud Host (never for production).
To clear a pending login (SMS or password route): `... --android-login-cancel --test-root ...`.

Please report back only the exit code, sanitized `next_sequence` (if shown), and sanitized
`error_message`/`error_code`/attempts-remaining text if it fails — **never** the password, SMS code,
auth token, or attestation values.

---

## 8. Untested / remaining risks (explicit)

1. **No live authentication was attempted or verified.** Clubhouse server acceptance of this exact
   request sequence from this Linux client is unproven. The account may have no password, may require
   genuine Play Integrity attestation, may return a different `next_sequence`, or may have another
   server-side gate. The static APK evidence for the sequence is in
   `C:\AI-Bridge\diagnostics\phase54\apk-password-findings.md`.
2. **Attestation:** no real SafetyNet/Play Integrity tokens are generated or available. Optional
   forwarding is unit-tested only and cannot be validated without genuine values. Do not bypass.
2b. **Route codes** `165`/`185` (password) and `202` (password-setup info) come from static APK
   routing evidence. If the live server returns another `next_sequence`, the CLI saves the pending
   phone login and exits 3 without sending a password; report that sanitized value for adjustment.
3. **SMS fallback live delivery** is untested in this phase (Phase 5.2 was also synthetic-only).
   Password-migrated accounts may not accept SMS; the APK still ships SMS endpoints. The SMS CLI
   one-shot path now has a synthetic loopback E2E (P5-15), not a live test.
4. **Flash-call challenge** (`call_phone_number_auth`) is not implemented; CLI aborts clearly.
5. **Onboarding** (`is_onboarding=true`) screens are not implemented; warning only.
6. **Launching Clubdeck / Cloud Host against the generated test profile**, audio, and real
   end-to-end UI use are untested here.
7. **Avalonia Linux UI** was built successfully but is a separate app; it does not include the
   Android-auth CLI. The Cloud Host build is the Phase 5.4-capable Linux application.
8. Residual low-severity audit items: CLI cancellation tokens not wired; arbitrary
   `--api-base` (including http) remains for mocks; timezone falls back to host local without
   template. Phone may still be provided in argv for convenience (credential secrecy applies to
   passwords/codes/tokens; prompt preferred).
9. State/profile are plaintext at rest (mode 600, dir 700) by design; protect the test root.

---

## 9. References

- Login docs: `/home/pouya/clubdeck-mediaplayer-linux/docs/Android-Login.md`
- Report copy: `/home/pouya/clubdeck-mediaplayer-linux/docs/Phase-5.4-Report.md`
- Tests: `/home/pouya/clubdeck-mediaplayer-linux/tests/Clubdeck.Linux.Core.Tests/AndroidAuthTests.cs`
- Implementation: `/home/pouya/clubdeck-mediaplayer-linux/src/Clubdeck.Linux.Core/AndroidAuth/`,
  `/home/pouya/clubdeck-mediaplayer-linux/src/Clubdeck.Cloud.Host/AndroidAuthCli.cs`,
  `AndroidAuthPrompt.cs`, `Logging/SecretRedactor.cs`
- Test-dir helper: `/home/pouya/clubdeck-mediaplayer-linux/scripts/prepare-android-test-dir.sh`
- Prior audit: `C:\AI-Bridge\reports\Clubdeck-Android-Login-Phase5.2-Audit-20261222.md`
- APK evidence: `/home/pouya/.cache/apk-analysis/jadx-merged/sources/`
- Scratch/diagnostics: `C:\AI-Bridge\diagnostics\phase54\`
  (`test-run-5-full.txt`, `test-run-4-final.txt`, `test-android-only-2.txt`, `docker-build-final2.txt`,
  `build-findings.md`, `apk-password-findings.md`, patch scripts)
- Build-pipeline inspection: `C:\AI-Bridge\diagnostics\phase54\build-findings.md`

### Suggested next step

The user runs the isolated password-login command in §7 (or returns the sanitized failure plus
`next_sequence`) so we can confirm live acceptance and adjust only if the real server requires a
different route, handshake, or attestation.

---

## 10. Post-live-attempt addendum — 2026-12-22 (failure investigation)

After this report was delivered, the operator ran the first explicit live password login. It failed
inside `start_phone_number_auth` before any password prompt/request. The sanitized error was
`Android login failed: login did not pass Token <REDACTED>!`; the server message was a Token
verification error, and the `<REDACTED>` was an over-broad local `Token` regex hiding an ordinary
word (almost certainly `verification`), not a credential. The state file was `pending:null` and no
profile was written. No live retry was made and the production profile was untouched.

Full investigation: `C:\AI-Bridge\reports\Clubdeck-Android-Login-Failure-Investigation-20261222.md`
(repo copy: `docs/Android-Login-Failure-Investigation.md`).

Diagnostic-only changes: `SecretRedactor` now preserves short all-letter words after "Token" while
still redacting real long/digit/symbol tokens; the CLI now prints `(HTTP <status>)` on
`AndroidAuthException`; P5-16 was added for the start-error path. Authentication request/response
flow was not changed. Post-fix verification: Android suite 16/16, full suite **54 passed / 0 failed**.
Updated artifacts: host DLL SHA-256 prefix `921fe9299b9b9a11bbf0…`; Docker
`clubdeck-cloud:0.9.4-cloud.3` (`8a885f98df46`), with `.1` and `.2` preserved.
