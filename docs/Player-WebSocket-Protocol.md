# Player-hosted WebSocket bridge (0.9.3)

The Windows player runs a local WebSocket server that starts automatically when the
player window loads. It is independent of the Telegram bot and the Mini App: it is
available even when the bot is stopped.

- Default URL: `ws://127.0.0.1:8788/ws`
- If 8788 is occupied, the server tries the next ports up to 8797 and shows the actual
  URL in the **WEBSOCKET** tab.
- It binds loopback (`127.0.0.1`) only. Do not expose or port-forward it.
- The **WEBSOCKET** tab displays the URL, the local access token, readiness, connected
  clients, the last event and the last acknowledgement. **Copy URL**, **Copy token**,
  **Verify now**, **Restart** and **Send test event** are available there.
- The server performs a real self-test on startup: it opens a local client connection,
  authenticates, receives a synthetic event, acknowledges it, and waits for the server's
  confirmation. The tab shows `READY — WebSocket verified` only after this succeeds.

## Access token

The token is generated once and stored at:

```
%LOCALAPPDATA%\ClubdeckMediaPlayer\player-websocket.json
```

It is never written to logs. Connected clients are **viewers** by default and receive
events read-only. Sending `auth` with the token upgrades that connection to **admin**
and unlocks the commands marked below.

## Message format

All messages are UTF-8 JSON text frames. Every server message has a `type` field.
Event messages also carry `eventId`, `at`, `requiresAck` and (for test events) `payload`.

### Client → server

```json
{"type":"auth","token":"<local access token>"}
{"type":"subscribe","topics":["state","ping","room","monitor","log","ack","test"]}
{"type":"ack","eventId":"<event id>","status":"received"}
{"type":"ping"}
{"type":"command","requestId":"1","action":"ping.status","payload":{}}
{"type":"self-test","nonce":"<nonce from welcome>"}
```

### Server → client

| Type | Meaning |
| --- | --- |
| `welcome` | Sent immediately. Contains `protocol`, `clientId`, `role`, `url`, `serverTime` and, for self-test connections, `selfTestNonce`. |
| `auth.ok` / `auth.error` | Result of a token authentication attempt. |
| `subscribed` | Confirms the active topic list. Subscribing to `state` also sends an immediate snapshot. |
| `state` | Player snapshot: bot/monitor/room status, allowlist, audio state, WebSocket readiness. Broadcast every 2 seconds while clients are connected. |
| `ping.detected` | A fresh, eligible Ping notification. `requiresAck: true`. |
| `ping.ignored` | A new notification row that was not acted on, with a `payload.reason` such as `notification is not marked happening now`, `sender is not on the allowlist`, or `another room workflow is active`. |
| `ping.outcome` | The decision taken for an eligible Ping: `clicked`, `workflowStarted`, `reason`. |
| `monitor.status` | Ping monitor status text changed. |
| `room.status` | Room workflow status text changed. |
| `log` | Informational message from the player. |
| `ack` | Broadcast after any client acknowledges a tracked event. |
| `ack.ok` | The acknowledgement was accepted for that client. |
| `ack.timeout` | No acknowledgement arrived within 15 seconds. |
| `test.event` | Synthetic event sent by the **Send test event** button. `requiresAck: true`. |
| `command.result` | Command result. Contains `requestId`, `ok`, and either `result` or `error`. |
| `pong` | Reply to `ping`. |
| `error` | Protocol error, invalid JSON, or unknown message type. |

## Acknowledgements

Events with `requiresAck: true` are tracked by the server:

1. The event is sent with a unique `eventId`.
2. If no acknowledgement arrives within 5 seconds, the same event is redelivered with
   `redelivery: true`.
3. If no acknowledgement arrives within 15 seconds, `ack.timeout` is broadcast and the
   event is dropped.
4. An acknowledgement removes the pending event, sends `ack.ok` to the acknowledging
   client, and broadcasts an `ack` message to all clients.

## Commands

| Action | Permission | Effect |
| --- | --- | --- |
| `state.get` | viewer | Returns the current player snapshot. |
| `ping.status` | viewer | Returns Ping monitor state, status text and the allowlist. |
| `room.status` | viewer | Returns room workflow state and status text. |
| `ping.start` | admin | Saves the allowlist from the UI and starts the Ping monitor. |
| `ping.stop` | admin | Stops the Ping monitor and marks it disabled in settings. |
| `room.cancel` | admin | Cancels the active room workflow. |

Admin commands without a successful `auth` receive:

```json
{"type":"command.result","requestId":"…","ok":false,"error":"Forbidden: the local access token is required for this command."}
```

## Health check

```
GET http://127.0.0.1:8788/healthz
```

Returns the server state, verification flag, connected-client count and protocol
version. This endpoint does not require the token and does not expose it.

## Live debugging workflow

1. Start the player. Confirm the **WEBSOCKET** tab says `READY — WebSocket verified`.
2. Connect a client to the displayed URL and send `auth` with the copied token.
3. Subscribe to `state`, `ping`, `room`, `monitor`, `ack`, `test`.
4. Send **Send test event** in the player or `{"type":"self-test"}` from the client.
   The client should receive the event, acknowledge it, receive `ack.ok`, and the player
   should show the acknowledgement in the tab.
5. Start the Telegram bot and the Ping monitor.
6. Every new notification row produces `ping.detected` or `ping.ignored` with a reason.
   Eligible Pings produce `ping.outcome` and then `room.status` updates.
7. Use the acknowledgement and timeout messages to distinguish "event was delivered but
   not acknowledged" from "the workflow never produced an event".
