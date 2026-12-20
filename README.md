# Clubdeck Media Player 0.9.4

A Windows desktop audio and video player designed to route music and video sound into Clubdeck through Voicemeeter.

## Features

- Local audio playback and a shared playlist
- Local video playback with a native video stage, fullscreen and mute
- Mixed audio/video/online playlist with automatic next-track across kinds
- Video thumbnails captured from playback and cached on disk
- Online audio and video resolution and YouTube search through `yt-dlp`
- LibVLC audio output selection, including Voicemeeter devices (one engine for audio and video)
- Optional Telegram remote control with a shared queue and video uploads
- Telegram roles: Admin, DJ and Listener

## Requirements

- Windows 10/11
- .NET 8 SDK
- `yt-dlp.exe` beside `src/ClubdeckMediaPlayer/ClubdeckMediaPlayer.csproj` or available in PATH
- Telegram bot token from BotFather (optional, for remote control)

## Build and run

From the repository root:

```powershell
dotnet restore
dotnet build
dotnet run --project .\src\ClubdeckMediaPlayer
```

## Telegram remote control setup

1. Create a bot with Telegram's `@BotFather` and copy its token.
2. Open the player and expand **TELEGRAM REMOTE CONTROL**.
3. Paste the bot token.
4. Enter your own numeric Telegram user ID as the administrator ID. You can obtain it from a trusted Telegram user-ID lookup bot, or send `/whoami` after the bot is running if you have already configured an administrator ID.
5. Click **Start bot**. The app validates the token and starts Telegram long polling.
6. Open a private chat with your bot and send `/start`.
7. Authorize other people from the admin account:

```text
/allow 123456789 dj
/allow 987654321 listener
/users
/role 987654321 dj
/revoke 987654321
```

The numeric IDs above are examples. Replace them with the actual Telegram user IDs.

### Telegram commands

| Command | DJ / Admin | Listener |
|---|---:|---:|
| `/queue`, `/now`, `/help`, `/whoami` | Yes | Yes |
| `/play`, `/resume`, `/pause`, `/stop` | Yes | No |
| `/next`, `/skip`, `/prev` | Yes | No |
| `/add URL` | Yes | No |
| `/search words` | Yes | No |
| `/volume 0-100` | Yes | No |
| `/room URL`, `/roomcancel` | Yes | No |
| `/allow`, `/role`, `/revoke`, `/users`, `/clear` | Admin only | No |

Tracks added from Telegram are appended to the same playlist shown in the desktop app. If the playlist is empty, the first added track starts automatically; otherwise it waits in the shared queue. All bot conversations must be private chats. Group messages are ignored.

### Network and security notes

- The player makes an outbound HTTPS connection to Telegram using long polling. No inbound port, public IP, VPS or router port-forwarding is required.
- The bot token is held in memory and is not written to the settings file. You must paste it again after restarting the player.
- The administrator ID and authorized user roles are stored in `%LocalAppData%\ClubdeckMediaPlayer\telegram-users.json`.
- Treat the bot token like a password. If it is exposed, revoke it with BotFather and generate a new one.
- Keep the Windows app running while you want remote control to work. If the PC sleeps, shuts down or loses internet, the bot cannot control playback.
- Only authorize people you trust. DJs can control playback and add media to the shared queue; Listeners can only view the queue and current track.

## Notes

- Online extraction depends on `yt-dlp` and each platform's public access rules. Private or login-protected content is not supported.
- Stream URLs may expire; add the source again if playback fails later.
- Voicemeeter routing is independent from Telegram control. Keep the existing working B1 routing to Clubdeck.

## Video playback (0.9.4)

Video and audio share one LibVLC engine and one playlist, so a clip's soundtrack goes to the same Voicemeeter output device as every audio track. There is no second player, so sound is never doubled.

### Supported containers

`mp4`, `mkv`, `avi`, `mov`, `wmv`, `webm`, `flv`, `mpeg`, `mpg`, `m4v`, `3gp`, `ts`, `m2ts`, `mts`, `vob`, `ogv`, `divx`, `asf`, `f4v`.

Containers are only a first filter: LibVLC decides whether a codec can actually be decoded. Audio: `mp3`, `m4a`, `aac`, `ogg`, `oga`, `opus`, `wav`, `flac`, `wma`, `weba`, `mka`, `aiff`, `aif`, `amr`, `mid`, `midi`.

### Using it

1. Click **＋ Add media** or **＋ Import media files** and choose any mix of audio and video.
2. Select an item to play it. Video replaces the artwork stage automatically; audio restores it.
3. **Fullscreen** (or `F11`) expands the video; `Esc` or `F11` returns. Fullscreen is only available while a video plays.
4. **Mute** reflects the real engine state and stays muted across track changes.
5. Videos get a thumbnail in the playlist, captured from the first frames and cached in `%LOCALAPPDATA%\ClubdeckMediaPlayer\Thumbnails`.
6. When a track ends, the next queue item plays — audio, video or online, in any order.

### Telegram video uploads

As Admin or DJ, send or forward a video to the bot. It is added to the shared **Videos** playlist, which has its own Play, Pause, Stop, Next, Previous, Volume and listing buttons. Telegram audio still goes to the separate **Local Audio** list. Listeners remain read-only. Telegram bots can download up to 20 MB; larger files are rejected with an explanation.

### Manual checklist

- Play an MP3, then an MP4: audio must still reach Voicemeeter with no echo or doubled sound, and the video must appear in the stage.
- Queue audio → video → audio and let each finish; the queue must advance once per file.
- Press `F11` during a video, then `Esc`; window chrome and panel widths must return exactly as before.
- Press Mute during a video, change tracks, and confirm it is still muted.
- Send a small MP4 to the bot as DJ; then use **Videos → Play / Next / Video playlist**.
- Send a `.exe` or a file over 20 MB to the bot; it must be refused with a message.

### Automated tests

The self-contained runner uses real generated WAV/AVI media and drives the real window:

```powershell
dotnet build .\ClubdeckMediaPlayer.sln
.\tests\ClubdeckMediaPlayer.Tests\bin\Debug\net8.0-windows\ClubdeckMediaPlayer.Tests.exe
```

Exit code `0` means every test passed. Coverage: format catalog, duration formatting, the auto-advance guard, real WAV playback and end-of-stream, real AVI video track detection, snapshot capture, a muxed AVI (video + audio) on the single engine, mute, output-device enumeration, the track model, thumbnail caching, Telegram media classification, and UI smoke tests for the video surface, badge switching, fullscreen (button and F11/Esc), and mute.

## Telegram button menu (0.5)

The Telegram bot now sends an inline keyboard after `/start` for authorized users. Button callbacks are received through the existing HTTPS long-polling connection (no inbound port or webhook required). The menu includes playback controls, now playing, shared queue, YouTube search, link input, volume controls, and administrator actions. DJ/Listener/Admin permissions are checked again when a callback is handled. Text commands remain supported.

The bot token is entered in the app at runtime and is not stored in the source tree. Authorized user roles remain in `%LOCALAPPDATA%\\ClubdeckMediaPlayer\\telegram-users.json`.

Build on Windows with .NET 8 SDK:

```powershell
dotnet restore .\\src\\ClubdeckMediaPlayer\\ClubdeckMediaPlayer.csproj
dotnet build .\\src\\ClubdeckMediaPlayer\\ClubdeckMediaPlayer.csproj
```

## Club watcher (0.6)

Admin-only. The player watches the Clubdeck window through Windows UI Automation. When a room card containing the club name appears on the Hallway screen, it opens the room and presses the raise-hand button. The host still has to bring you on stage.

Telegram: `/watch CLUB`, `/unwatch`, `/watchstatus`, `/uidump` (or the new admin buttons in the menu).

Requirements: Clubdeck open, not minimized, on the Hallway screen; Windows session unlocked. If clicks are needed the mouse cursor moves briefly.

Run `/uidump` once while the club has a live room visible. It writes `%LocalAppData%\\ClubdeckMediaPlayer\\clubdeck-ui-dump.txt` with the element names Clubdeck exposes. If the raise-hand button name differs, edit `RaiseHandNames` in `Services/ClubWatcherService.cs`.

Also fixed: `TelegramRole.DJ` was referenced in two places but the enum member is `Dj` (build error in 0.5).

0.6.1: club names now match as whole words only. For names shorter than 4 characters, elements already on screen when `/watch` starts are treated as normal UI and ignored; the bot lists them in Telegram.

0.6.2: added the missing `using ClubdeckMediaPlayer.Models;` in TelegramBotService.cs, matched the Clubdeck window by process name only, small compile-safety fixes.

0.6.3: PollLoopAsync now receives the onCallback handler (inline buttons were never wired in 0.5; build error CS0103).

0.7: the club name is saved (`%LocalAppData%\\ClubdeckMediaPlayer\\club-watch.json`) and can be changed from Telegram with `/club NAME`, `/watch NAME` or the "Set club & watch" button. Watching resumes automatically when the bot starts if it was on. UI dumps are sent to Telegram as a file, automatically if the raise-hand button is not found.

0.8: Clubdeck's web content is invisible to Windows UI Automation (the UI dump only showed the window frame), so the watcher now uses Chromium's remote-debugging port instead. Clubdeck must be started with `--remote-debugging-port=9222`; send `/launch` (or press the Launch Clubdeck button) to do that. Check it works by opening http://127.0.0.1:9222/json in a browser. The port listens on localhost only.

0.8.1: the watcher matched the club-name text, which is a link to the club page, so the room was never joined. It now matches only the club name inside each room card, clicks that card's Join button first (retrying once if still visible), and only then looks for the raise-hand button.

0.8.2: the Join button is now pressed with a DOM click (a real mouse click is only the fallback), and the raise-hand button is searched on every Clubdeck page target, because Clubdeck drops the debugging connection / may open the room in another page when joining. The failure dump now contains all pages with their URLs.

## Telegram playback modes (0.8.3)

The bot menu now has two independent playback sections. Both have a Back button.

- **Online Stream** - the existing shared queue and controls (Play, Pause, Next, Previous, Stop, Search YouTube, Add link, Volume, Now playing, Queue).
- **Local Audio** - audio you send or forward to the bot (audio messages, audio documents such as mp3/m4a/aac/ogg/opus/wav/flac/wma, and voice notes). Files are saved in `%LocalAppData%\\ClubdeckMediaPlayer\\LocalAudio`, listed in the local playlist, and played with their own Play/Pause/Next/Previous/Stop controls. Adding a file does not start playback. Admin can clear the local list (this also deletes the downloaded files).

Only Admin and DJ can add audio or open these sections; Listeners keep their read-only menu. Telegram bots can download files up to 20 MB.


## Telegram Mini App (8.3)

The outbound-only network note above describes the Telegram bot's long-polling connection. The optional Mini App additionally needs a public HTTPS URL through a reverse proxy or outbound tunnel; the embedded player API itself remains loopback-only and should not be port-forwarded.

The 8.3 Mini App is an HTML/CSS/JavaScript interface served by the existing Windows player process. It does not contain an audio engine: playback, queue ownership, local audio, LibVLC, and Voicemeeter output remain in `ClubdeckMediaPlayer`.

### What is included

- Home dashboard with server status, now-playing metadata, progress, transport controls, and volume.
- Library view for the local audio list already maintained by the desktop app and Telegram bot.
- Player view with seek, play/pause, previous/next, stop, and volume.
- Shared queue view with play, remove, move up/down, and Admin-only clear.
- Online Media with YouTube search/link add, Instagram public post/Reel link add, and X (Twitter) public post link add.
- A personal archive of successfully added public online links, stored per Telegram user in `%LocalAppData%\ClubdeckMediaPlayer\mini-app-archive.json`.
- English and Persian (RTL) UI language selection.
- Telegram `initData` HMAC validation on the Windows server. The bot token is never sent to the browser.
- Existing Telegram commands, local-audio upload flow, and Admin/DJ/Listener authorization remain in place.

The UI polls the local player API about every 2.2 seconds while visible. This is lightweight status polling, not a WebSocket push connection.

### Enable it

1. Make a stable public HTTPS hostname available for the Mini App. Telegram cannot open the local `127.0.0.1` address directly.
2. Route that HTTPS hostname to `http://127.0.0.1:8787` on the Windows PC using a trusted reverse proxy or tunnel. The embedded API binds to loopback only; do not port-forward the player API directly to the public internet.
3. In the WPF app's **TELEGRAM** tab, enter the public HTTPS URL and local API port (`8787` by default).
4. Start the bot. The Mini App API starts in the same Windows process, and the bot's `/start` menu gains an **Open Clubdeck Mini App** button.
5. Configure/enable the Mini App and its domain for the bot in `@BotFather` if Telegram prompts you to do so. Open the bot in a private chat and tap the Mini App button.

For a short-lived test only, Cloudflare Quick Tunnel can expose the local listener:

```powershell
cloudflared tunnel --url http://127.0.0.1:8787
```

Copy the generated `https://...trycloudflare.com` address into **Public HTTPS URL**, then restart the bot. A Quick Tunnel URL can change; use a named tunnel and your own stable hostname for regular use. Keep the tunnel running while users access the Mini App.

The bot must be connected and the Windows app must remain running. Stopping the bot also stops the Mini App API. The app stores the public URL and port in `%LocalAppData%\ClubdeckMediaPlayer\telegram-mini-app.json`; it does not store the bot token there.

### Media support boundaries

- YouTube search reuses the existing `ytsearch1:` resolver.
- YouTube, Instagram, and X URL submissions reuse the existing generic `yt-dlp` URL resolver. Instagram and X support are best-effort and depend on the bundled `yt-dlp` extractor version and each platform's public access rules. For X, submit an individual public post URL that contains playable audio/video; text-only posts, images, protected posts, Spaces, and restricted content are not guaranteed to work. Private, login-protected, age-restricted, or otherwise blocked content may fail. The app does not scrape these platforms separately or bypass platform restrictions.
- Search is implemented for YouTube only. There is no separate Instagram or X search backend in version 8.3.
- The personal archive records successful online additions for the Telegram user who submitted them. Existing local audio remains the shared local list already maintained by the Windows app/bot.
- Telegram bot file uploads and bot commands continue to work as before. Users can still send or forward audio files directly to the bot.

### Build

The project now references the shared `Microsoft.AspNetCore.App` framework to host the lightweight loopback API. Build on Windows with the .NET 8 SDK:

```powershell
dotnet restore .\src\ClubdeckMediaPlayer\ClubdeckMediaPlayer.csproj
dotnet build .\src\ClubdeckMediaPlayer\ClubdeckMediaPlayer.csproj
```

The Mini App static files are copied to the output `MiniApp` folder. `yt-dlp.exe`, LibVLC audio routing, and the existing Windows playback process are retained.

## Clubhouse link-to-stage workflow (0.8.5)

The Clubhouse panel now uses a **room-link-triggered workflow**. Paste a live room URL in the Windows player, Telegram Mini App, or send `/room CLUBHOUSE_URL` to the bot. The app then:

1. Pastes the link through the native Windows clipboard into the already signed-in Clubdeck client search field, then presses Enter.
2. Selects a single unambiguous room **Join** button (if the room is not already open).
3. Finds and clicks a visible **Raise Hand / Request to Join** control.
4. Waits up to 15 minutes for a moderator's stage invitation.
5. Accepts a clearly labelled invitation to join the stage.
6. Confirms that Clubdeck shows on-stage status, then clicks **Unmute** only when the page explicitly exposes that control. If stage/mic state cannot be verified, it leaves the microphone untouched.

The Telegram command `/roomcancel` and the Mini App / desktop Cancel workflow buttons stop the automation. Status is sent to Telegram and is also visible in the Mini App. DJ/Admin permission is checked before a request starts; Listener is read-only.

Requirements and safety behavior:

- Clubdeck must be installed, signed in to the account that should join the room, and started with Chromium remote debugging on `127.0.0.1:9222`. If it is running normally, close it fully and send `/launch` to the bot; the launcher uses the required debug flag.
- The workflow does not bypass sign-in, room privacy, invitation restrictions, hand-raise permissions, or moderator approval. If Clubdeck exposes multiple possible Join or Stage controls, the workflow stops instead of guessing.
- The microphone is never opened while the account is in the audience. It is unmuted only after an explicit on-stage indicator is detected and a visible Unmute button is found. If the installed Clubdeck UI uses different labels, send `/uidump` and adapt the selectors before relying on automation.
- The existing Windows audio route remains unchanged: route the player output through the configured Voicemeeter input/B1 path and choose the matching Clubdeck microphone input. This workflow does not start or alter media playback automatically.
- The Mini App action uses the existing Telegram `initData` validation and Admin/DJ role checks. Clubhouse credentials and session cookies remain in the signed-in desktop app and are never sent to Cloudflare.

This build uses a supplied room link as the trigger. **Ping and chat-mention detection are not part of this workflow**. The older `/watch` club-name watcher remains a separate legacy feature and is not used by `/room`.

The DOM labels and room states vary by Clubdeck version, so the automation needs a live Windows test against the user's installed Clubdeck before it can be considered fully verified. If any step is not recognized, the workflow stops safely and writes a page UI dump to `%LocalAppData%\ClubdeckMediaPlayer\clubdeck-ui-dump.txt` for diagnosis.


## Version 0.8.6 — Room-control detection fix



- The link-to-stage workflow now scans Clubdeck buttons, anchors, and menu items. This addresses Clubdeck room controls that are rendered as links rather than HTML buttons.
- If no request control is exposed, it sends the documented Ctrl+Shift+R Audience shortcut at most once on the uniquely identified room page, then verifies the request state.
- Stage confirmation also recognizes the speaker view when Clubdeck exposes its “Move to audience” action, Speakers heading, and microphone control together.
- The workflow remains fail-closed: it will not accept ambiguous controls or unmute until stage membership is verified.
- Windows build and live-room integration testing are still required.


## Version 0.8.7 — Native Clubdeck room-link paste

The 0.8.6 automation populated the search field by assigning its DOM value and dispatching a synthetic `input` event. The user's Clubdeck 2.6.5 UI dump showed that this was interpreted as an ordinary search query (`Search for https://...`) rather than the documented paste-a-link action.

Version 0.8.7 changes the submission path to match Clubdeck's documented workflow: focus the real search field, put the provided HTTPS Clubhouse URL on the Windows clipboard, issue native Chromium Ctrl+A / Ctrl+V key input, then press Enter. The input is no longer populated by a synthetic DOM value change. This is intended to trigger Clubdeck's link-paste handler for current `/i/room/{id}` URLs.

The workflow attempts to restore the previous plain-text Windows clipboard after pasting. If the previous clipboard did not contain text, the supplied room URL remains on the clipboard. No URL route rewriting is performed; the original `/i/room/...` link is pasted unchanged.

This is a targeted compatibility change for Clubdeck 2.6.5. It has not been compiled or live-tested on Windows in this environment. Verify with a known public test room and inspect `/uidump` immediately after link submission if Clubdeck still shows `Search for https://...`.


## Clubhouse Smart Ping Monitor (0.8.15)

The monitor watches Clubdeck 2.6.5's **Recent activities** panel for fresh Ping notifications. It accepts only notifications whose message contains `pinged you into` and `happening now`, is not marked `missed it`, and whose sender's **visible display name** exactly matches the configured allowlist. It does not compare `@username` values.

### What it does

- Opens Clubdeck's Recent activities panel automatically if it is closed.
- Attaches a DOM `MutationObserver` and performs a lightweight 800 ms fallback scan; it does not reload Clubdeck or spam the Clubhouse network with artificial refresh requests.
- Extracts the sender display name from the beginning of the notification text, for example `Pouya Sky` from `Pouya Sky pinged you into a room from me, happening now.`
- Matches display names case-insensitively after Unicode normalization and whitespace cleanup. The whole visible name must match; it does not use the profile `@username`.
- Ignores notifications already visible when monitoring starts, missed notifications, ordinary invitations, and Ping senders not in the allowlist.
- Clicks only the matching new Ping notification. It then waits for the target room to open, joins only when a unique ordinary Join action is visible, requests Stage, waits for moderator approval, accepts only a clearly identified Stage invitation, and unmutes only after Clubdeck confirms Stage membership.
- Does not bypass Invite Only or Request to Join permissions, and does not unmute based on a guessed state.

### First-run allowlist

The first run seeds the allowlist with the display name `Pouya Sky`, as requested. Additional names can be entered in the Windows TELEGRAM tab. Since display names contain spaces, use a semicolon, vertical bar (`|`), or a new line to separate multiple names. Example: `Pouya Sky; Another Person`.

### Telegram commands

| Command | Action |
|---|---|
| `/pingallow Pouya Sky` | Add a display name |
| `/pingallow Pouya Sky | Another Person` | Add multiple display names |
| `/pingremove Pouya Sky` | Remove a display name |
| `/pinglist` | Show the current allowlist |
| `/pingstart` | Start the always-on monitor |
| `/pingstop` | Stop monitoring but keep the allowlist |
| `/pingstatus` | Show monitor and room-workflow state |
| `/roomcancel` | Cancel an active room workflow |
| `/launch` | Start Clubdeck with Chromium remote debugging on port 9222 |
| `/uidump` | Export the current Clubdeck DOM snapshot for diagnostics |

### Important first-test behavior

When the monitor starts, it takes a baseline of all notifications already visible. This prevents old or missed Ping notifications from suddenly opening rooms. To test, start the monitor first, then have an allowlisted account send a **new** Ping. The monitor should report that it detected the display name and is opening the Ping room.

The notification selector follows the DOM observed in the supplied Clubdeck 2.6.5 dump: `.notification_message_cell` and `.notification_time_ago_cell`. The sender's visible name is parsed from the notification sentence itself. Clubdeck 2.6.5 places each notification age immediately before its message cell in DOM order, so the monitor reads the previous sibling when determining freshness. If Clubdeck changes these DOM details, the monitor stops safely rather than clicking unrelated controls.

### Local settings

The monitor saves preferences to:

`%LOCALAPPDATA%\ClubdeckMediaPlayer\club-ping-monitor.json`

The `Active` flag is resumed when the Telegram bot is started again. The monitor itself runs on the same Windows PC as Clubdeck and requires the app to have been launched with remote debugging enabled (`/launch`).

### Validation status

The source package includes the complete WPF project, static Telegram Mini App assets, and Windows build scripts. Static checks are performed in this environment, but the .NET 8 Windows/WPF build and a live Ping → Stage → microphone test must still be run on the user's Windows PC. The project is not represented as compiled or live-tested here.


The manual `/room URL` workflow is retained as a separate fallback command for troubleshooting and manual use. The automatic Smart Ping Monitor does not require a room URL and is the primary new workflow in 0.8.9.


## 0.8.9 build fix

Added the missing `using ClubdeckMediaPlayer.Models;` import to `Services/ClubWatcherService.cs`, which resolves the `ClubPingSettings` symbol errors reported when compiling 0.8.8. The `allowed.Count` diagnostic was a follow-on error from the unresolved type chain. Build still needs to be run on Windows with the .NET 8 SDK.


## Version 0.8.10 — Build correction and Smart Ping entry point

- Fixed the `ClickPoint.Value` compile error: `ClickPoint` is a nullable reference record, so after the null check its `X` and `Y` properties are accessed directly.
- Removed the unused `_roomWorkflowStartedByPing` field and assignments that produced compiler warning CS0414.
- Updated the desktop build label and build-script text to 0.8.10.
- Clarified where the feature is opened: **Clubdeck Media Player desktop app → TELEGRAM tab → CLUBHOUSE PING MONITOR**. It is not a menu inside the separate Clubdeck 2.6.5 client.

### Open and start Smart Ping Monitor

1. Run `ClubdeckMediaPlayer.exe` (the Clubdeck Media Player app).
2. Select the `TELEGRAM` tab in the right-hand panel.
3. In `CLUBHOUSE PING MONITOR`, keep `Pouya Sky` or add more allowed display names, then click `Save users`.
4. Configure the Telegram bot and Admin ID and click `Start bot` if not already connected.
5. If Clubdeck is already open normally, close it completely including its system-tray process, then send `/launch` to the bot. This restarts Clubdeck with remote debugging on port 9222.
6. Return to the Clubdeck Media Player `TELEGRAM` tab and click `Start monitor`. Wait for the status to say `Ready`.
7. Only then send a fresh Ping from an allowlisted account. Existing and missed notifications are intentionally ignored.

The monitor control is not located inside Clubdeck 2.6.5; it lives in the companion Clubdeck Media Player desktop app. The monitor requires the signed-in Clubdeck client to be accessible at `http://127.0.0.1:9222`.

### 0.8.10 validation note

The source fix addresses the reported `ClickPoint.Value` compiler error. This environment does not have the .NET SDK or Windows WPF toolchain, so a Windows build cannot be truthfully marked as passed here. Run `dotnet build .\src\ClubdeckMediaPlayer\ClubdeckMediaPlayer.csproj` on the Windows PC and share any subsequent compiler output if further issues remain.


## Version 0.8.11 — Telegram tab scrolling

- Wrapped the WPF TELEGRAM tab content in a vertical `ScrollViewer` with horizontal scrolling disabled.
- Changed the Telegram tab content rows to auto height so the full content participates in scrolling.
- Added a visible hint that the Mini App and Clubhouse Ping Monitor settings are farther down the TELEGRAM tab.
- No Ping-monitor detection, Clubdeck automation, audio routing, or Telegram command behavior was changed in this layout-only update.

Open the desktop player's `TELEGRAM` tab and scroll down inside its right-hand content panel. The `CLUBHOUSE PING MONITOR` card appears below the `TELEGRAM MINI APP` card.


## Version 0.8.15 UI and Ping allowlist changes

- The desktop player uses the glass-style button template while preserving existing control positions and sizes.
- The main window adapts its initial size to the Windows work area and remains resizable.
- The Ping allowlist now uses exact visible display names such as `Pouya Sky`; it does not use `@pouya299`.
- The Windows TELEGRAM panel accepts multiple names separated by semicolon, `|`, or new lines.
- Admin Telegram commands accept full display names with spaces, for example `/pingallow Pouya Sky`.
- Existing old username-based settings are not silently interpreted as display names. On upgrade, the first-run display-name default is `Pouya Sky` unless a new display-name allowlist has already been saved.



### Clubhouse Ping Stage access (0.8.15)

The Ping workflow uses the visible controls in the room:
- **Open Stage:** click the unique Open Stage control and verify Stage membership.
- **Request to Join:** send a visible Raise Hand / Request to Join action and wait for the moderator invitation.
- **Invite Only / restricted:** when no self-entry action is exposed, wait for a moderator invitation; do not send a blind Raise Hand shortcut.

The app checks microphone state only after confirming Stage membership. Clubdeck may not expose the configured permission label to an audience member, so absence of self-entry controls is treated conservatively as restricted/unknown, not as proof of the exact setting.

## Room discovery and network diagnostics (0.9.0)

`/findroom words`, `/joinroom words|#n|id:ROOMID|link` and `/netdiag` (Admin and DJ). See `VERSION-0.9.0.txt` and `docs/Clubdeck-2.6.5-Technical-Investigation.md`.

0.9.2: see VERSION-0.9.2.txt (Ping monitor reconnect fix, room cards read from the real Hallway structure).

## Player-hosted WebSocket bridge (0.9.3)

The player now starts a local WebSocket server automatically on launch. It is independent of the Telegram bot and the Mini App.

- Default URL: `ws://127.0.0.1:8788/ws` (loopback only). The actual URL is shown in the new **WEBSOCKET** tab; if 8788 is busy the server uses the next free port up to 8797.
- The tab shows readiness, connected clients, the last event and the last acknowledgement, with **Copy URL**, **Copy token**, **Verify now**, **Restart** and **Send test event** controls.
- Startup runs a real self-test (local connection, token authentication, synthetic event, acknowledgement and confirmation). The tab shows `READY — WebSocket verified` only after it passes.
- Events: `ping.detected`, `ping.ignored` (with the exact reason), `ping.outcome`, `monitor.status`, `room.status`, `state`, `log`, `test.event`, `ack`, `ack.ok`, `ack.timeout`.
- Tracked events are redelivered after 5 seconds and time out after 15 seconds. Acknowledgements are confirmed and broadcast.
- Viewers are read-only. `state.get`, `ping.status` and `room.status` are open to viewers; `ping.start`, `ping.stop` and `room.cancel` require the local access token.
- The token is stored at `%LOCALAPPDATA%\ClubdeckMediaPlayer\player-websocket.json` and is never logged.
- The Ping monitor now reports every new notification row, including ignored and non-allowlisted rows, so live debugging can distinguish "no event arrived" from "event arrived and was rejected".

See `VERSION-0.9.3.txt` and `docs/Player-WebSocket-Protocol.md`.
