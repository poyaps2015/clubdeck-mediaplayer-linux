# Clubdeck Linux Core — Room Management Foundation Report

## 1. Investigation Summary: How Clubdeck Handles Room Lifecycle

Inspection of `/opt/clubdeck-build/main.prod.js`, `/opt/clubdeck-build/dist/renderer.prod.js`, `/opt/clubdeck-build/dist/style.css`, `/opt/clubdeck-build/linux/agora-web-adapter.js`, and `ClubWatcherService` established the following separation between **confirmed facts**, **assumptions**, and **unsupported operations**.

### A. Confirmed Behavior
1. **Multi-layer room coordination inside Electron:**
   - **REST control plane (`main.prod.js`):** Exposes `76` `ipcMain` handlers and calls Clubhouse REST endpoints (`/join_channel`, `/leave_channel`, `/check_channel_link`, `/get_channels`, `/audience_reply`) using the authenticated profile.
   - **Renderer orchestration (`dist/renderer.prod.js`):** Calls `this.props.clubhouseClient.*` (`229` call sites) and coordinates three subsystems simultaneously when entering or leaving a room:
     1. Main-process `/join_channel` or `/leave_channel` call;
     2. **Agora WebRTC bridge** (`linux/agora-web-adapter.js` wrapping `agora-rtc-sdk-ng@4.6.2`): `joinChannel(token, channel, null, uid)`, `setClientRole(1|2)`, `enableLocalAudio(...)`, `muteLocalAudioStream(...)`, `leaveChannel()`;
     3. **PubNub realtime subscription** (`clubhouse.pubnub.com`) for stage promotions, hand-raises, speaker updates, and remote mutes, plus React UI state transitions (`.channel_details`, `.channel_controls`, `.channels-collapsed`).
2. **Joining a room in Clubdeck:**
   - **Hallway card join:** Each `.channels > .channel` card exposes a `.channel_button button` labeled `Join` (or `Leave` when already inside).
   - **Link / URL join:** Pasting a Clubhouse room link into `.header_search` triggers Clubdeck's paste handler and `/check_channel_link`, mounting a `.channel_search_result` preview card with a `Join` button. Note from `ClubWatcherService`: setting `.value` with a synthetic `InputEvent` is treated as plain text search rather than a room-link lookup; native paste handling is required.
3. **Leaving a room:**
   - Triggered in UI via the `Leave` / `Leave quietly` control, which invokes `/leave_channel`, unsubscribes PubNub, and calls `AgoraRtcEngine.leaveChannel()` (`this._joinedChannel = null`).
4. **Detecting whether the user is already in a room:**
   - Confirmed DOM indicators: visible `Leave` / `Leave quietly` / `Leave room` control, visible `.channel_details` or `.channel_controls` pane, `"Currently listening to"` heading paired with `Close`, or a Hallway `.channel` card whose action button is `Leave`.
   - Confirmed on-Stage indicators: `Leave stage` button, or `Move to audience` paired with a `Speakers` heading and an active microphone control (`Mute` / `Unmute`).
5. **Reading speaker and listener information:**
   - **In Hallway:** `.channel_speakers` displays numeric `<listeners> <speakers>` counts alongside sample `img[alt^="Profile photo for <name>"]` avatars.
   - **In Active Room (`.channel_details`):** `.channel_details_section` blocks separate Stage speakers from audience (`Followed by the speakers` / `Others in the room` / `Just listening`), with `img[alt^="Profile photo for <name>"]`, moderator badges (`✳` / `moderator`), mute icons (`faMicrophoneSlash` / `microphone-slash`), and `.current_speaker` active-speaking rings.
6. **Detecting room connection failures:**
   - `linux/agora-web-adapter.js` maps Web SDK `connection-state-change` (`RECONNECTING`, `DISCONNECTED`), `media-reconnect-start`, and `token-privilege-did-expire` (`error 109`) to `connectionLost` and `error` events consumed by the renderer, plus `.remote_audio_muted_notice` and visible alert/modal banners.

---

## 2. Comparison of Control Approaches & Risks

| Approach | Mechanism | Reliability & Risks | Verdict |
|---|---|---|---|
| **1. Two-Phase Verified DOM Action** *(recommended for future write phase)* | Phase 1 read-only scan verifies exact card identity & candidate uniqueness (`candidateCount === 1`), Phase 2 dispatches `control.click()`, Phase 3 independently verifies resulting state (`InRoom` / `OnStage` / `MicOpen`). | Drives React + IPC + PubNub + Agora atomically; works identically under WSLg and headless `Xvfb`. Risk: DOM re-render between check and click (mitigated by uniqueness + post-condition verification and single-attempt guards). | **Safest supported write path** |
| **2. CDP Coordinate Mouse Clicks (`Input.dispatchMouseEvent`)** | Computes `getBoundingClientRect()` center and sends synthetic `mouseMoved`/`mousePressed`/`mouseReleased`. | Fragile if an overlapping toast/modal/drawer covers `(x, y)`, if layout shifts mid-scroll, or under DPI/viewport scaling changes. | **Avoid as primary** (use only if a control ignores `HTMLElement.click()`) |
| **3. Native Clipboard + Key Paste (`Ctrl+A`, `Ctrl+V`, `Enter`)** | Used by `ClubWatcherService` to trigger `.header_search` URL paste handler. | Contends with user clipboard on shared desktop; under dedicated headless `Xvfb` on Ubuntu Server there is no human clipboard contention, or synthetic `ClipboardEvent('paste')` can be evaluated in an isolated test later. | **Requires headless/clipboard isolation** |
| **4. Direct `ipcRenderer` / `clubhouseClient` invocation** | Calls internal main-process RPC methods directly from `Runtime.evaluate`. | **High risk:** bypasses React component state, PubNub channel subscriptions, and Agora WebRTC `joinChannel` initialization—leaving audio silent or UI desynchronized. Also coupled to obfuscated webpack identifiers. | **Do not use** |
| **5. Direct External Clubhouse REST API** | Sends HTTP requests from `.NET` outside Electron using `profile.json` token. | **High risk:** creates a second client on a one-device-per-account service (risking session invalidation) and lacks Chromium WebRTC/Agora audio transport. | **Rejected** |
| **6. React Fiber State Traversal (`__reactFiber$`)** | Walks internal React 17 Fiber tree for off-screen room IDs (`channel` strings). | Read-only enrichment value (room IDs), but coupled to React internal properties. Must remain optional/investigative, not a hard dependency. | **Defer / optional** |

---

## 3. Implemented Room Management Foundation (`Clubdeck.Linux.Core.Rooms`)

- **Interfaces ([IRoomManager.cs](../src/Clubdeck.Linux.Core/Rooms/IRoomManager.cs)):**
  - `IRoomReadOnlyClient`: `DiscoverRoomsAsync`, `GetActiveRoomStateAsync`, `IsInRoomAsync`
  - `IRoomStateTracker`: `CurrentState`, `IsTracking`, `StateChanged`, `RefreshOnceAsync`, `StartTracking`, `StopTrackingAsync`
  - `IRoomController`: `IsWriteEnabled`, `JoinRoomByUrlAsync`, `LeaveCurrentRoomAsync`, `RequestStageAccessAsync`, `SetMicrophoneMutedAsync`
  - `IRoomManager`: unified interface combining read-only inspection, state tracker creation, and controller contract.
- **Implementations:**
  - [CdpRoomManager.cs](../src/Clubdeck.Linux.Core/Rooms/CdpRoomManager.cs): implements `IRoomManager` over `ClubdeckCdpAdapter` (`IsWriteEnabled = false`).
  - [PollingRoomStateTracker.cs](../src/Clubdeck.Linux.Core/Rooms/PollingRoomStateTracker.cs): thread-safe async state tracker with duplicate-event suppression and fault-isolated polling.
  - [RoomStageClassifier.cs](../src/Clubdeck.Linux.Core/Rooms/RoomStageClassifier.cs): conservative, side-effect-free stage-access classifier (`OpenStage`, `DirectMic`, `RequestToJoin`, `InviteOnlyOrRestricted`, `AlreadyOnStage`, `AmbiguousOrUnknown`).
  - [RoomDomScripts.cs](../src/Clubdeck.Linux.Core/Rooms/RoomDomScripts.cs): strictly read-only active-room, participant, search-preview, and connection-health DOM inspector (verified by static safety audit test).

---

## 4. Assumptions & Currently Unsupported Operations

### Unverified Assumptions (until a live room test is approved)
- Active-room `.channel_details_section` participant grouping (`Speakers` vs `Followed by the speakers` / `Others in the room`) and `.current_speaker` / `microphone-slash` DOM markers are derived from `dist/style.css`, `renderer.prod.js` string tables, and `ClubWatcherService` dumps, and verified against mocked DOM snapshots; they have not yet been observed inside a live joined room in this session because live room joining was intentionally prohibited.
- Exact toast/modal wording for every Agora WebRTC failure mode on Linux (`agora-rtc-sdk-ng` errors) beyond standard `connectionLost` / `Room has ended` banners will be refined during Phase-2 live room testing.

### Unsupported / Disabled Operations (Phase 1)
- `JoinRoomByUrlAsync`, `LeaveCurrentRoomAsync`, `RequestStageAccessAsync`, and `SetMicrophoneMutedAsync` are **intentionally disabled** (`IsWriteEnabled == false`, returning `WRITE_DISABLED_READONLY_PHASE` with zero CDP traffic) so no live room state can be modified prematurely.
- Extracting raw 8-character Clubhouse `channel` IDs from Hallway cards without React Fiber or clipboard `Copy this room url` interaction is not yet enabled.
