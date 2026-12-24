# Clubdeck Android Login — Real Failure Investigation (Phase 5.4)

- **Date:** 2026-12-22 (Asia/Tehran)
- **Scope:** the single real login failure reported as
  `Android login failed: login did not pass Token <REDACTED>!`
- **No live retry was made.** No production profile was read or modified. No request was sent to
  Clubhouse during this investigation.
- **No credential value (phone, password, SMS code, auth token, attestation value, device ID) is
  included in this report.**
- **Verification after the diagnostic-only fixes:** Android auth suite **16/16**; full suite
  **54/54** (`test-run-6-full-after-fix.txt`). Auth request/response behavior was not changed.

---

## 1. Verdict

| Question | Answer |
|---|---|
| Where did it fail? | **`start_phone_number_auth`** — before the password prompt, before `complete_password_auth`, before pending state was saved, and before profile creation. **No password was sent.** |
| Server error or local rejection? | **Server error/rejection.** The message text is not present in the repo, the test suite, the APK, or the runtime; the only local code that puts such text into an `AndroidAuthException` reads it from the server response (`error_message` / `message` / `no_attempts_remaining_message`). Local parsing/validation did **not** reject a successful start response. |
| Exact output line | `src/Clubdeck.Cloud.Host/AndroidAuthCli.cs:59` in `RunAsync` → `DescribeApiError` (`:611`). Return code from that catch is **3**. |
| Exact message origin | `ClubhouseAndroidAuthClient.cs:293` (non-2xx `CreateHttpError`) or `:315` (HTTP 200 with `success:false` `CreateServerBodyError`). Both read the server-supplied message; both can produce the identical observed line. |
| Why `<REDACTED>` instead of a readable word? | A **local redaction false positive** in `SecretRedactor.TokenSchemeRegex` (`SecretRedactor.cs:23`, applied at `:49`). It treated the ordinary word after “Token” (almost certainly `verification`) as a Token-scheme credential. It did **not** cause the login failure; it hid the server wording. |
| HTTP status | **Not available** from the supplied output/state. The CLI did not print it before this investigation and no response body/log was persisted. Both a 200 `success:false` response and a non-2xx response are possible and produce the same text. |
| `error_code` | **Absent or blank** — otherwise `DescribeApiError` would have appended `(error_code: …)`. |
| `error_message` (sanitized) | `login did not pass Token <REDACTED>!` |
| Likely original wording | `login did not pass Token verification!` — this reproduces the observed sanitized line exactly with the old regex. `… Token authentication!` / `… Token validation!` would also sanitize identically, so the original word cannot be proven from the supplied output. |
| `number_of_attempts_remaining` | **Absent** — otherwise `[attempts remaining: N]` would have been appended. |
| Response field names | Full body was not captured/persisted. The parser consulted `success`, `error_message` → `no_attempts_remaining_message` → `message`, `error_code`, `number_of_attempts_remaining`. See §4 for exactly what is and is not knowable. |
| Local auth/parsing bug? | **Not confirmed / no evidence.** The successful-start parser was never reached. One unrelated local diagnostics bug (redaction) was confirmed and fixed with a regression test. The extra start-side `success == false` guard is noted as a residual uncertainty in §6. |
| Retry / production profile | **No retry performed; production profile unchanged.** |

**Root cause (as far as the available evidence goes):** the server rejected the fresh
`start_phone_number_auth` request with an error message about Token verification. The request sent
no password. The server-side gate that rejected it (most plausibly Play Integrity / attestation
token verification, because no genuine attestation tokens are supplied by default) is external and
remains unconfirmed without the HTTP status/error code. Do not bypass it.

---

## 2. Exact source trace

All line numbers are from the current working tree after the diagnostic fixes; the auth flow
itself was not changed.

### 2.1 Printed line

`src/Clubdeck.Cloud.Host/AndroidAuthCli.cs`

- `:57` `catch (AndroidAuthException ex)`
- `:59` `Console.Error.WriteLine("Android login failed: " + DescribeApiError(ex));`
- `:60` `return 3;`
- `:611` `DescribeApiError`; `:613` sanitizes `ex.Message` with `SecretRedactor.Sanitize`;
- `:617` (new) appends `(HTTP {ex.StatusCode})`; `:618-619` appends `error_code`; `:620-621`
  appends `attempts remaining`.

The observed line matches this catch, so the exception type is `AndroidAuthException` and the
process exit code was 3.

### 2.2 Password flow order (what was and was not reached)

`src/Clubdeck.Cloud.Host/AndroidAuthCli.cs` — `PasswordLoginAsync` (`:277`):

1. `:303` `await client.StartPhoneNumberAuthAsync(phone, forceSms: false, attestation: attestation)`
2. `:308-314` only **after** start succeeds: set `state.Pending` and `stateStore.Save(state)`
3. `:316` route check on `start.NextSequence`
4. `:332` `var password = ReadPassword(parsed);` — hidden prompt
5. `:342` `CompletePasswordAuthAsync(...)`
6. `:344` `WriteProfileAndReportAsync` → profile write at `:359`, pending clear/save at `:361-362`

Because the start call throws at step 1, steps 2–6 never run: **no pending state save, no password
prompt, no password request, no profile creation.**

### 2.3 Client error construction

`src/Clubdeck.Linux.Core/AndroidAuth/ClubhouseAndroidAuthClient.cs`

- `:70-100` `StartPhoneNumberAuthAsync`
  - `:82` `SendForJsonAsync(StartEndpoint, body, null, …)`
  - `:86-87` if HTTP 200 body has `success == false` → `CreateServerBodyError(root, 200)`
  - `:89-100` only after that, parse `is_blocked`, `num_digits`, `use_flashcall`, `flags`,
    `next_sequence`, etc.
- `:207-236` `SendForJsonAsync`
  - `:216-217` non-2xx → `CreateHttpError(response.StatusCode, responseText)`
  - `:219-235` empty/non-JSON/unexpected-shape bodies produce **local** messages:
    `Clubhouse API returned an empty response.`, `… unexpected JSON shape.`, `… non-JSON response.`
    (none match the observed line)
- `:279-311` `CreateHttpError`
  - message preference: `error_message` (`:293`) → `no_attempts_remaining_message` (`:294`) →
    `message` (`:295`); `error_code` (`:296`); `number_of_attempts_remaining` (`:297`)
- `:313-329` `CreateServerBodyError`
  - same message preference (`:315-317`), then `number_of_attempts_remaining` (`:318`),
    `error_code` (`:319`)
  - only if no message: local text `Clubhouse did not accept the request…` — does not match.

### 2.4 Completion path — not reached

`CompletePasswordAuthAsync` is at `:140`; shared parsing `ReadCompleteAuthSession` at `:169`.
Its local rejection messages (`Clubhouse accepted the request but returned no auth_token.`,
`… no user_profile …`, `… invalid user id …`) and the profile factory validation
(`ClubdeckProfileFactory`) are **not** the observed message and were never reached. No profile
file exists in the test root.

### 2.5 Redaction path that produced `<REDACTED>`

`src/Clubdeck.Cloud.Host/Logging/SecretRedactor.cs` (pre-fix)

- old `:18` regex: `(?i)\bToken\s+[A-Za-z0-9._~+/=-]{8,}`
- old `:45` replacement: `Token <REDACTED>`

The old regex matched any 8+ character run after “Token”, including ordinary English words such
as `verification` (12 letters). `login did not pass Token verification!` becomes exactly
`login did not pass Token <REDACTED>!`. This was confirmed with the .NET regex engine. It is a
logging/diagnostics bug, not an authentication check.

---

## 3. Runtime evidence (sanitized)

Inspected without printing sensitive values:

- Test root: `/home/pouya/clubdeck-android-test`
- Only file: `share/ClubdeckMediaPlayer/android-auth-state.json`
  - owner `root:root`, mode `600`, size 450 bytes
  - mtime `2026-12-22 09:30:56.547671063 +0330`
  - top-level keys: `device`, `pending`; **`pending: null`**
  - device keys only (`acceptLanguage`, `appBuild`, `appVersion`, `deviceId`, `keyboards`,
    `locale`, `manufacturer`, `model`, `osRelease`, `sdkInt`, `sessionId`,
    `storefrontCountryCode`) — values not printed
  - no token/password/auth keys
- No `config/Clubdeck/profile.json` under the test root.
- No other `android-auth-state.json` found under `/home/pouya`, `/tmp`, `/var/tmp` (the production
  profile is the only other `profile.json`; not read).
- The test root's directories remain mode 700 pouya-owned; the state file alone is root-owned.
- Production profile metadata unchanged: mode 600, 3519 bytes, mtime
  `2026-12-18 21:33:50.396741916 +0330`, SHA-256 prefix `c0e43b288a1e3fb3d0c88d51` (not read).
- No Docker containers exist; the read of the root-owned state was done in an ephemeral,
  `--network none`, read-only bind-mounted container; it wrote nothing. Docker images `.1`, `.2`
  preserved; a new diagnostic tag `.3` was built (see §7).

### Why `pending: null` matters

`AndroidAuthStateStore.LoadOrCreate` does **not** write a file when none exists. `Save` is called
by `--android-login-cancel` and by the login flow **only after** a successful start (CLI `:314`).
A failed start cannot create or update pending state.

The state mtime (`09:30:56.547`) is consistent with the pre-attempt cancel writing the device-only
state; the failing login attempt did not rewrite it. Under the stated sequence (“cancelled previous
pending login, then freshly entered phone and ran the attempt”), this places the failure before
the pending save, i.e. **inside `start_phone_number_auth`**. The phone entry itself and the
password prompt had both already happened before start saved anything.

**Caveats to confirm with the operator:** this relies on (a) using `--test-root
/home/pouya/clubdeck-android-test` (the only state file found), and (b) not having run another
`--android-login-cancel` after the failure. If a second cancel was run after the error, we cannot
distinguish start vs. complete from state alone; if a different state path/build was used, the
state evidence does not apply.

The login process evidently ran as **root** (state file `root:root` while directories are
`pouya:pouya`). This is not the error cause, but matters for the next run: a subsequent run as
`pouya` would be unable to read this 600 root-owned state file. Either keep the same execution
identity or fix ownership before the next attempt.

---

## 4. HTTP status, error_code, error_message, response fields

| Item | Value available | Basis |
|---|---|---|
| HTTP status | **unavailable** | CLI did not print it in the failed attempt; response body was not persisted. Either non-2xx (`CreateHttpError`) or HTTP 200 with `success:false` (`CreateServerBodyError`) matches. Not enough evidence to choose. |
| `error_code` | **absent/blank** | Would have produced ` (error_code: …)` via `DescribeApiError` (`:618-619`). |
| `error_message` (sanitized) | `login did not pass Token <REDACTED>!` | Reported output; `DescribeApiError` sanitizes `ex.Message`. |
| likely raw wording | `login did not pass Token verification!` (not proven) | Exact reproduction of the sanitized output with the old Token regex; `authentication`/`validation` also produce it. |
| `number_of_attempts_remaining` | **absent** | Would have produced ` [attempts remaining: N]`. |
| response field names | **full list unavailable** | Not persisted. Parser looked at `success`, `error_message`, `no_attempts_remaining_message`, `message`, `error_code`, `number_of_attempts_remaining`. The successful-start fields (`is_blocked`, `num_digits`, `use_flashcall`, `flags`, `next_sequence`, `is_low_sms_deliverability_country`, `phone_number_error_message`, `session_id`, `email`) were never parsed because the error threw first. |
| exit code | **3** | `AndroidAuthCli.cs:57-60` catch for `AndroidAuthException`; matches the reported prefix. |

The error message was almost certainly supplied through `error_message` (first preference in both
error parsers); if that key was absent it could have come from `message` or
`no_attempts_remaining_message`. The body itself is not available, so neither the actual key nor
other response field names can be asserted.

---

## 5. Request context / what the server saw

- Endpoint: `POST {api-base}start_phone_number_auth` (default Clubhouse API base).
- Body in the password flow: `{"phone_number":"<normalized>"}` only — no `password`, no
  `force_sms:true`, no `tokens` (unless `--attestation-file` was supplied with genuine values).
  This matches the APK `StartPhoneNumberAuthRequest` model: `tokens` is optional (`StartPhoneNumberAuthRequest.java:31-33`)
  and `force_sms` is omitted when false (`:87-89`).
- No `Authorization` / `CH-UserID` is sent for login requests. Same verified `CH-*` headers,
  user-agent, synthetic Android device profile, and session ID as Phase 5.2/5.4.
- Therefore, if the server's “Token verification” wording refers to an attestation/token gate,
  the most likely missing input is the optional `tokens` object (Play Integrity / SafetyNet
  values), which this client does not fabricate. **This is an inference, not confirmed.**
- It is unknown whether `--attestation-file` was used for this attempt or for the earlier attempt
  that produced the previous pending login. Please confirm so we can distinguish “missing token”
  from “expired/rejected supplied token”.

---

## 6. Did any local validation wrongly reject a valid start response?

- No local parsing message matches. The message came from the server body through
  `CreateHttpError` / `CreateServerBodyError`.
- `TryReadBool(root, "success") == false` at `:86` is an **extra guard not in the APK
  `StartPhoneNumberAuthResponse` model** (the APK model has 9 fields and no `success`,
  `StartPhoneNumberAuthResponse.java:53-61`). It rejects only an explicit JSON boolean `false`.
  - If the server returned HTTP 200 with `success:false` **and** a valid start body, this guard
    would be a local cause. There is no evidence of that: the error text itself reports failed
    Token verification, which indicates a server-side error response, not valid start data.
  - This guard was **not changed** — no auth behavior was modified. If the next explicit attempt
    with status diagnostics shows HTTP 200 + `success:false` alongside valid `next_sequence`/other
    start fields, this is the first thing to revisit.
- The start success parser accepts a missing `success` field (as the APK does), and no
  `next_sequence` was parsed because of the exception.
- No profile/token validation code ran.

**Conclusion on local bug:** no confirmed local parsing/validation bug caused the login failure.
One confirmed local *diagnostics* bug (over-redaction of “Token verification”) was fixed, with
regression tests; that fix does not change requests, retries, routing, pending state, or auth
acceptance.

---

## 7. Changes made in this investigation (non-auth diagnostics only)

Authentication request flow, start/complete sequence, retry policy, state TTL, and profile
creation were **not changed**.

1. `src/Clubdeck.Cloud.Host/Logging/SecretRedactor.cs`
   - `TokenSchemeRegex` now redacts Token values that are 16+ characters **or** contain a
     digit/symbol; short all-letter words (e.g. `verification`, `Verification`, `authentication`)
     remain readable. `TestToken` (long) and long/underscore/digit tokens are still redacted.
2. `src/Clubdeck.Cloud.Host/AndroidAuthCli.cs` — `DescribeApiError` now appends
   `(HTTP {status})`. Future failures will show the status without exposing the response body.
3. Tests (`tests/Clubdeck.Linux.Core.Tests/AndroidAuthTests.cs`)
   - **P5-7** extended: `login did not pass Token verification!` and Title-case are preserved;
     long all-letter Token value and short digit-containing Token value remain redacted.
   - **P5-16 (new)** reproduces the failure path with a loopback mock:
     - HTTP 200 `{"success":false,"error_message":"login did not pass Token verification!"}` →
       exit 3, only one `start_phone_number_auth` request, no `complete_password_auth`, no pending
       state file, no profile, no password in request/output, readable message, `(HTTP 200)`.
     - HTTP 401 with `error_code: token_verification_failed` and `attempts=0` → same message,
       `(HTTP 401)`, `(error_code: …)`, `[attempts remaining: 0]`, no password/complete/pending.
   - `AndroidAuthTests.All` now P5-1 … P5-16.

### Verification and artifacts

- Android auth suite: **16 passed / 0 failed**
  (`C:\\AI-Bridge\\diagnostics\\phase54\\investigate-failure\\test-android-only-after-fix.txt`).
- Full suite: **54 passed / 0 failed** (`C:\\AI-Bridge\\diagnostics\\phase54\\investigate-failure\\test-run-6-full-after-fix.txt`).
- Host publish: `release/phase54/cloud-host/Clubdeck.Cloud.Host.dll` size 349696 B,
  SHA-256 prefix `921fe9299b9b9a11bbf0…` (rebuilt with diagnostics).
- Docker: **`clubdeck-cloud:0.9.4-cloud.3`**, image ID `8a885f98df46`, built from the diagnostic
  fix; previous `.2` (`0bcf3d5b921e`, the tag used for the failed live attempt build) and `.1`
  (`1cd7f7d14b8f`) preserved. No live request was made with it.
- The `.2` tag and the pre-fix host publish are not rebuilt in place; `.3` is the updated
  diagnostic build.

Reproduction scripts/findings:
`C:\\AI-Bridge\\diagnostics\\phase54\\investigate-failure\\`
(`safe_state_inspect.py`, `safe_state_inspect_container.py`, `history_scan.py`,
`apply_diagnostic_fixes.py`, test logs, `docker-build-cloud3.txt`).

---

## 8. What is needed to narrow the server rejection

No live retry was made and none should be made until the operator decides. To interpret the next
explicit attempt (or to correct this one without another request), please confirm:

1. **Was an `--attestation-file` supplied** for this attempt? For the earlier attempt that produced
   the previous pending login? (Genuine values only; do not paste them.)
2. **Which artifact and identity** ran the attempt — host DLL vs Docker, and root vs `pouya`?
   (The state file is root-owned, so at least the cancel/login were run as root / in a root
   container.)
3. **Was another `--android-login-cancel` run after the failure?** (Affects how strongly
   `pending:null` proves the failure stage.)
4. **Did any output appear before the error** — any start-result lines, `next_sequence`, or a
   password prompt? (Expected: none if start failed. If you saw a password prompt, the failure was
   actually in `complete_password_auth`, and the state file was later cleared; tell me.)
5. **The original word after “Token”** in the terminal scrollback, if it is an ordinary word such as
   `verification` (do **not** send a token/credential). The old sanitizer hid it; the new build
   will print it.
6. Any sanitized `HTTP <status>`/`error_code` from a future explicit attempt using `.3` or the
   republished host DLL. A 401/403 with a Token-verification message supports the attestation
   hypothesis; a 200 `success:false` is also informative.

### Suggested next steps

- If the message is **Token verification** and no attestation was supplied, this is the known
  external Play Integrity/attestation gate: supply genuine values via `--attestation-file` from a
  real device/flow, or stop. **Do not bypass it and do not retry in a loop.**
- Before any next attempt as `pouya`, either keep running as root or fix ownership of the test
  state file (`sudo chown pouya:pouya /home/pouya/clubdeck-android-test/share/ClubdeckMediaPlayer/android-auth-state.json`)
  so the CLI can read it. Do not touch the production profile.
- If a next explicit attempt uses the diagnostic build, report only the sanitized
  `Android login failed:` line (now including `(HTTP nnn)`), `error_code`, attempts, and whether
  a password prompt appeared — never the password, token, verification code, or attestation
  values.

---

## 9. References

- Failure report context: `C:\\AI-Bridge\\reports\\Clubdeck-Android-Login-Phase5.4-Report-20261222.md`
  and `/home/pouya/clubdeck-mediaplayer-linux/docs/Android-Login.md`
- Source:
  - `src/Clubdeck.Cloud.Host/AndroidAuthCli.cs` (`:59`, `:277-344`, `:611-624`)
  - `src/Clubdeck.Linux.Core/AndroidAuth/ClubhouseAndroidAuthClient.cs` (`:70-100`, `:207-236`, `:279-329`)
  - `src/Clubdeck.Cloud.Host/Logging/SecretRedactor.cs` (`:23`, `:49`)
  - `src/Clubdeck.Linux.Core/AndroidAuth/AndroidAuthStateStore.cs` (`:37-96`)
  - APK: `StartPhoneNumberAuthRequest.java` (`:31-33`, `:87-89`),
    `StartPhoneNumberAuthResponse.java` (`:53-61`)
- Tests: `tests/Clubdeck.Linux.Core.Tests/AndroidAuthTests.cs` (P5-7, P5-16)
- Logs/scratch: `C:\\AI-Bridge\\diagnostics\\phase54\\investigate-failure\\`
