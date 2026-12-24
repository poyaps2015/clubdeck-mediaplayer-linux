# Clubdeck Linux Core — CDP Integration Adapter Report

## 1. Scope & Design
`Clubdeck.Linux.Core` (`src/Clubdeck.Linux.Core/Clubdeck.Linux.Core.csproj`) is a standalone, headless-first `.NET 8` (`net8.0`) library with **zero GUI dependencies** (no WPF, no Avalonia, no X11/Wayland bindings). It communicates with an already-running Clubdeck Electron instance exclusively through Chromium's local DevTools Protocol (`127.0.0.1:9222`), making it suitable for both WSLg desktop use and headless `Xvfb` operation on Ubuntu Server.

## 2. Supported Read-Only Operations (`ClubdeckCdpAdapter`)

| Method | Purpose | Underlying Mechanism |
|---|---|---|
| `DiscoverActivePageTargetAsync` | Dynamically queries `/json`, filters out `devtools://`, `chrome-extension://`, `about:blank`, and worker targets, validates loopback-only `ws://` host, and returns a sanitized `CdpTargetInfo`. | HTTP `GET /json` + `UrlRedactor` |
| `GetApplicationStatusAsync` | Returns reachability, Chromium/CDP version, active sanitized target, `ClubdeckAuthState`, Hallway room count, active-room indicator, and responsiveness metrics. | HTTP `GET /json/version` + `Runtime.evaluate` (`StatusAndResponsivenessProbe`) |
| `GetAuthStateAsync` | Classifies current view into `Authenticated`, `LoginRequired`, `Loading`, `Error`, or `Unknown` from visible DOM indicators only. | `Runtime.evaluate` (`AuthAndCountSnapshot`) |
| `GetHallwayRoomCountAsync` | Returns the visible Hallway room card count (`.channels > .channel` with `h2` `"Room ..."` fallback). | `Runtime.evaluate` (`AuthAndCountSnapshot`) |
| `GetHallwayRoomsAsync` | Returns `HallwaySnapshot` containing each room's `Title`, `Topic`, `Club`, `SpeakerCount`, `ListenerCount`, `VisibleAvatarCount`, `IsJoined`, and `CanJoin`. | `Runtime.evaluate` (`HallwayRoomsSnapshot`) |
| `CheckResponsivenessAsync` | Measures end-to-end CDP evaluation round-trip latency and in-renderer JS event-loop / `requestAnimationFrame` latency (`IsResponsive = false` on timeout). | `Runtime.evaluate` (`StatusAndResponsivenessProbe`) |

## 3. Reused Selectors (`ClubWatcherService` Compatibility)
- **Hallway cards:** `.channels > .channel` (primary), with `ClubWatcherService`'s accessibility heading ancestor fallback (`<h2>` matching `/^room\s+/i`).
- **Room title & topic:** `h2` (`"Room <title>"` stripped of prefix) and `.channel_topic`.
- **Club / house label:** `.channel_club` with fallback to `.conversation_privacy`.
- **Listener & speaker counts:** numeric extraction from `.channel_speakers` (`nums[0]` = total listeners/participants, `nums[1]` = speakers on stage) plus `img[alt^="Profile photo for "]` / `.user_photo` count fallback.
- **Room membership flags:** button text match for `Join` vs `Leave` / `Leave quietly`.
- **Authenticated vs login detection:** `.header_profile`, `.clubdeck_user_name`, `.header_log_out`, `.header_search`, `.header_create_channel`, `.channels` vs sign-in prompts (`"Your phone number"`, `"Sign in"`, `"Enter the code"`, `input[type="tel"]`).

## 4. Security & Reliability Safeguards
- **Credential isolation:** Never reads, evaluates, or logs `profile.json`, `document.cookie`, `localStorage`, `sessionStorage`, `indexedDB`, or HTTP `Authorization` headers. Enforced by automated static script-audit tests.
- **URL redaction:** `UrlRedactor.Sanitize` strips and redacts any `?query` or `#fragment` values before storing `CdpTargetInfo`.
- **Loopback enforcement:** `CdpAdapterOptions.RequireLoopback` (`true` by default) rejects both non-loopback HTTP hosts and non-loopback `webSocketDebuggerUrl` targets.
- **Chromium 89 WebSocket compatibility:** `ClientWebSocket.Options.KeepAliveInterval = TimeSpan.Zero` prevents .NET's 30-second protocol ping from causing Chromium 89 DevTools to drop the socket.
- **Timeouts & automatic reconnect:** Bounded `ConnectTimeout` (default `4s`) and `CommandTimeout` (default `8s`). If the target socket drops or reloads, `EvaluateWithReconnectAsync` invalidates the stale session, re-discovers `/json`, and reconnects up to `MaxReconnectAttempts` (default `2`).

## 5. Current Limitations
1. **Strictly read-only (by design for Phase 1):** Room joining, leaving, stage hand-raising, muting/unmuting, and notification clicking are intentionally excluded from this component.
2. **DOM-only Hallway visibility:** Only rooms currently rendered in the Hallway DOM are returned. Off-screen virtualized state or room channel IDs (`channel` strings) are not extracted because React Fiber traversal (`__reactFiber$`) is intentionally excluded from production dependencies pending separate evaluation.
3. **Requires `--remote-debugging-port`:** Clubdeck must be started with `--remote-debugging-port=9222 --remote-debugging-address=127.0.0.1`.
4. **Headless `requestAnimationFrame` throttling:** Under an unmapped or occluded window (or some `Xvfb` configurations), Chromium may throttle `requestAnimationFrame`; the probe handles this via a `60 ms` timer fallback so `IsResponsive` and `EventLoopLatencyMs` remain accurate (`AnimationFrameResponded` indicates whether `rAF` fired).
