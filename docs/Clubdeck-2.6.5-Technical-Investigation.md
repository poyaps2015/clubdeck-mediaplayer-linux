# Clubdeck 2.6.5 - Technical Investigation (Phase One)

**Evidence base:** the uploaded `Clubdeck.zip` (files dated 2025-01-23), whose `resources/app.asar` was extracted and read, plus the ClubdeckMediaPlayer 0.8.16 source.
**Not available to me:** your live installation, its logs, or a signed-in session. Anything that needs those is marked *unverified*. The main and renderer bundles are obfuscated, so findings from them are strings and structure, not a full reading of the logic.

## 1. Version and installation
| Item | Finding |
|---|---|
| Clubdeck version | **2.6.5** (`package.json` inside `app.asar`), matches what you reported |
| Package | Portable Windows folder: `Clubdeck.exe` (about 130 MB, Electron), `resources/app.asar` (about 139 MB), `resources/app-update.yml` |
| Update feed | `electron-updater`, generic provider: `https://www.clubdeck.app/release/` |
| Install directory on your PC | Not in the upload. ClubdeckMediaPlayer learns it from the running `Clubdeck.exe` process and saves it (`/launch`). |

## 2. Stack
Electron + React 17 (webpack bundles `main.prod.js` and `dist/renderer.prod.js`, both obfuscated). Audio: `agora-electron-sdk 3.5.0-rc.4` (native). Realtime: `pubnub 4.29` + `pubnub-react`. HTTP: `axios 0.21`. Local storage: `electron-json-storage`, `node-localstorage`. Logging: `electron-log 4`.

## 3. Window security settings (important for the integration)
The main window is created with `nodeIntegration: true`, `contextIsolation: false`, `enableRemoteModule: true`, `webviewTag: true`. The page therefore has Node's `require`, and anything run in it through the debug port has full local privileges. `--remote-debugging-port=9222` is a local control surface: keep it on localhost (it is) and never forward it.

## 4. Authentication
Phone-number sign-in endpoints (`start_phone_number_auth`, `resend_phone_number_auth`, `complete_phone_number_auth`); the session is kept in the app's user-data store and attached to API calls by the app. ClubdeckMediaPlayer never reads, copies or stores it, and the new code does not either. It works through the already signed-in window.

## 5. API surface
Base URL in the main process: `https://www.clubhouseapi.com/api`. 157 endpoint names are embedded. The relevant ones:
- Rooms: `get_channels` (Hallway), `get_channel`, `join_channel`, `leave_channel`, `audience_reply`, `check_channel_link`, `search`, `get_channel_shares`
- Notifications and Pings: `get_notifications`, `get_actionable_notifications`, `ignore_actionable_notification`, `active_ping`, `replay_active_ping`
- Events and clubs: `get_events`, `get_event`, `get_clubs`, `get_club`

These are private and undocumented and can change without notice. They were **not** assumed to be callable, and the implementation does not call them.

## 6. WebSockets and realtime
Neither bundle contains a WebSocket client (0 matches for `WebSocket` and `wss://`). Realtime room data uses PubNub over HTTPS (origin `clubhouse.pubnub.com`), and audio uses the Agora native SDK (UDP/TCP). The only WebSocket in your setup is the **local** Chromium DevTools socket on port 9222 that ClubdeckMediaPlayer uses. Any check that expects a WebSocket to Clubhouse will fail by design.

## 7. Room identifiers
A room is identified by its `channel` string (6-20 letters/digits; 8 in practice). Room links are `https://www.clubhouse.com/room/<channel>` (and `https://clubhub.site/room/...`). The same object carries the room title (`topic`), club, users, counts and privacy flags.

## 8. How Clubdeck discovers rooms
The Hallway renders `.channels > .channel` cards with `.channel_club`, `.channel_topic`, `.channel_speakers` and `.channel_button button` (class names from `dist/style.css`; nesting *unverified*). A pasted or clicked room link goes through the search box, `check_channel_link`, and a preview card (`.channel_search_result`) with a Join button. ClubdeckMediaPlayer's `/room` workflow already drives exactly this path.

## 9. Pings and the notification-to-room mapping
From the (obfuscated) notification click handler: a click builds `https://www.clubhouse.com/room/` + the notification's own channel id and sends it through the same link search. The preview card that appears is therefore derived from that notification's data, not from a separate lookup. That is the answer to the earlier "which room does this Ping belong to" question. Confidence: high, not absolute. The 0.8.16 sender-on-card check stays as a safety net.

## 10. Existing ClubdeckMediaPlayer
WPF .NET 8. `ClubWatcherService` (DevTools-protocol automation, Ping monitor, `/room` workflow), Telegram bot, Mini App host (Kestrel, default port 8787: `/api/v1/state`, `/api/v1/action`). No Cloudflare tunnel code exists; the tunnel is started outside the app.

## 11. Reuse decision
- Joining: **reuse** the existing `/room` workflow unchanged.
- Discovery: **new**, read from Clubdeck's own live state (no API calls, no tokens), with a DOM card list as a cross-check.
- Network: **new** diagnostics (`/netdiag`).

## 12. Logs
`electron-log 4` is bundled, so Clubdeck normally writes `main.log` / `renderer.log` under its user-data `logs` folder (typically `%APPDATA%\Clubdeck\logs`). *Unverified on your machine.*

## 13. Confirmed from a live dump (Hallway, 2026-11-16)
A real DOM dump of the Hallway (`clubdeck-ui-dump (23).txt`, page `file:///.../app.asar/index.html#/home`) confirms:

**Room cards.** Per card: `h2.sr-only` "Room <title>", `span.conversation_privacy` = **club name**, a plain `span` with the title, `img.channel_club_photo` ("House profile photo for <club>"), `span.channel_club` = **"Replays: Off · Clips: Off · ∞"** (settings, not the club), `div.channel_speakers` = "<listeners> <speakers>", links with aria-labels "Copy this room url", "Tweet this room url", "Hide this room", speaker photos "Profile photo for <name>", and a `button` "Join" (aria "Join room <title> with N other users of which ...") or "Leave" when you are inside that room.

**Notifications.** `.notification_time_ago_cell` is the *previous* sibling of `.notification_message_cell`. Labels seen: "a few seconds ago", "a minute ago", "an hour ago", "2 hours ago". Ping text: "<display name> pinged you into a room from <club>, happening now." / "..., but you missed it." Rows without a timestamp exist (for example "friend requests") and are not Pings.

**Ping to room.** The club in the Ping text equals the card's `.conversation_privacy` text exactly (same emoji), which agrees with section 9.

## 14. Dropped debugger connections (from your Telegram log)
"The remote party closed the WebSocket connection without completing the close handshake" appeared at the moments the room workflow acted. I could not reproduce the cause without your Clubdeck. A keep-alive ping theory was tested and disproved. What was found and fixed instead: reconnecting discarded notifications that arrived during the gap (see VERSION-0.9.2.txt). `/pingstatus` now records how long each dropped connection had been open.
