using System.Text.Json;
using Clubdeck.Linux.Core.Cdp;
using Clubdeck.Linux.Core.Cdp.Models;
using Clubdeck.Linux.Core.Rooms.Models;

namespace Clubdeck.Linux.Core.Rooms;

/// <summary>
/// CDP-backed Room Manager foundation for Clubdeck Linux Core.
///
/// Phase-1 behavior:
/// - Implements full read-only room discovery, active-room state inspection, speaker/listener parsing,
///   conservative stage-access classification, and connection-failure detection.
/// - Exposes <see cref="IRoomController"/> contracts behind explicit interfaces while keeping live
///   room-changing write operations disabled (<see cref="IsWriteEnabled"/> = false) until write
///   workflows are explicitly enabled and approved.
/// </summary>
public sealed class CdpRoomManager : IRoomManager
{
    public const string WriteDisabledCode = "WRITE_DISABLED_READONLY_PHASE";

    private readonly ClubdeckCdpAdapter _cdp;
    private readonly bool _enableWriteOperations;

    public bool IsWriteEnabled => _enableWriteOperations;

    public CdpRoomManager(ClubdeckCdpAdapter cdpAdapter, bool enableWriteOperations = false)
    {
        _cdp = cdpAdapter ?? throw new ArgumentNullException(nameof(cdpAdapter));
        _enableWriteOperations = enableWriteOperations;
    }

    public IRoomStateTracker CreateStateTracker() => new PollingRoomStateTracker(this);

    public async Task<RoomDiscoverySnapshot> DiscoverRoomsAsync(CancellationToken ct = default)
    {
        var hallway = await _cdp.GetHallwayRoomsAsync(ct).ConfigureAwait(false);
        var active = await GetActiveRoomStateAsync(ct).ConfigureAwait(false);
        var joinedCard = hallway.Rooms.FirstOrDefault(r => r.IsJoined);

        return new RoomDiscoverySnapshot(
            AuthState: hallway.AuthState,
            HallwayRoomCount: hallway.RoomCount,
            HallwayRooms: hallway.Rooms,
            JoinedHallwayRoom: joinedCard,
            ActiveSearchPreview: active.SearchPreview,
            CapturedAtUtc: DateTimeOffset.UtcNow);
    }

    public async Task<bool> IsInRoomAsync(CancellationToken ct = default)
    {
        var state = await GetActiveRoomStateAsync(ct).ConfigureAwait(false);
        return state.IsInRoom;
    }

    public async Task<ActiveRoomState> GetActiveRoomStateAsync(CancellationToken ct = default)
    {
        string rawJson;
        try
        {
            rawJson = await _cdp.EvaluateReadOnlyScriptAsync(
                RoomDomScripts.ActiveRoomAndPreviewSnapshot,
                awaitPromise: false,
                ct).ConfigureAwait(false);
        }
        catch (CdpAdapterException ex) when (ex.ErrorCode is CdpErrorCode.EndpointUnreachable
                                             or CdpErrorCode.TargetDisconnected
                                             or CdpErrorCode.CommandTimeout
                                             or CdpErrorCode.NoValidPageTarget)
        {
            var emptySignals = new RoomStageSignals(false, false, false, false, false, false, 0, 0, RoomMicrophoneEvidence.None);
            return new ActiveRoomState(
                AuthState: ClubdeckAuthState.Unknown,
                Presence: RoomPresenceState.Unknown,
                IsInRoom: false,
                RoomTitle: null,
                RoomTopic: null,
                ClubName: null,
                IsOnStage: false,
                IsMicrophoneMuted: false,
                IsMicrophoneOpen: false,
                IsHandRaisePending: false,
                StageSignals: emptySignals,
                StageDecision: RoomStageClassifier.Classify(emptySignals),
                SpeakerCount: 0,
                ListenerCount: 0,
                Speakers: Array.Empty<RoomParticipantInfo>(),
                Listeners: Array.Empty<RoomParticipantInfo>(),
                SearchPreview: null,
                Connection: new RoomConnectionDiagnostic(
                    Health: RoomConnectionHealth.CdpDisconnected,
                    RemoteAudioMutedNoticeVisible: false,
                    BannerMessage: ex.Message),
                CapturedAtUtc: DateTimeOffset.UtcNow);
        }

        return ParseActiveRoomState(rawJson);
    }

    public async Task<RoomCommandResult> JoinRoomByUrlAsync(Uri roomUrl, RoomJoinOptions? options = null, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(roomUrl);
        ct.ThrowIfCancellationRequested();

        if (!string.Equals(roomUrl.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase) ||
            !(roomUrl.IdnHost.Equals("clubhouse.com", StringComparison.OrdinalIgnoreCase) ||
              roomUrl.IdnHost.EndsWith(".clubhouse.com", StringComparison.OrdinalIgnoreCase)))
        {
            return new RoomCommandResult(
                Succeeded: false,
                IsSupported: false,
                Code: "INVALID_CLUBHOUSE_URL",
                Message: "Room URL must be a valid HTTPS clubhouse.com link.");
        }

        if (!_enableWriteOperations)
            return WriteDisabledResult("JoinRoomByUrl");

        return await RunWriteScriptAsync(BuildJoinScript(roomUrl.AbsoluteUri), "JoinRoomByUrl", ct).ConfigureAwait(false);
    }

    public async Task<RoomCommandResult> LeaveCurrentRoomAsync(CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        if (!_enableWriteOperations)
            return WriteDisabledResult("LeaveCurrentRoom");

        return await RunWriteScriptAsync(RoomLeaveScript, "LeaveCurrentRoom", ct).ConfigureAwait(false);
    }

    public async Task<RoomCommandResult> RequestStageAccessAsync(CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        if (!_enableWriteOperations)
            return WriteDisabledResult("RequestStageAccess");

        return await RunWriteScriptAsync(RoomRequestStageScript, "RequestStageAccess", ct).ConfigureAwait(false);
    }

    public async Task<RoomCommandResult> SetMicrophoneMutedAsync(bool muted, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        var operation = muted ? "MuteMicrophone" : "UnmuteMicrophone";
        if (!_enableWriteOperations)
            return WriteDisabledResult(operation);

        var script = RoomMicrophoneScript.Replace("__MUTED__", muted ? "true" : "false");
        return await RunWriteScriptAsync(script, operation, ct).ConfigureAwait(false);
    }

    private async Task<RoomCommandResult> RunWriteScriptAsync(string script, string operation, CancellationToken ct)
    {
        try
        {
            var raw = await _cdp.EvaluateReadOnlyScriptAsync(script, awaitPromise: false, ct).ConfigureAwait(false);
            string? code = null;
            string? message = null;
            bool? ok = null;
            try
            {
                using var doc = JsonDocument.Parse(raw);
                var root = doc.RootElement;
                if (root.ValueKind == JsonValueKind.Object)
                {
                    if (root.TryGetProperty("ok", out var okNode) && okNode.ValueKind is JsonValueKind.True or JsonValueKind.False)
                        ok = okNode.GetBoolean();
                    if (root.TryGetProperty("code", out var cNode) && cNode.ValueKind == JsonValueKind.String)
                        code = cNode.GetString();
                    if (root.TryGetProperty("message", out var mNode) && mNode.ValueKind == JsonValueKind.String)
                        message = mNode.GetString();
                }
            }
            catch (JsonException)
            {
                // Non-JSON responses are treated as a successful script execution unless a failure is explicit.
            }

            if (ok == false)
            {
                return new RoomCommandResult(
                    Succeeded: false,
                    IsSupported: true,
                    Code: string.IsNullOrWhiteSpace(code) ? "WRITE_OPERATION_FAILED" : code!,
                    Message: string.IsNullOrWhiteSpace(message) ? $"Operation '{operation}' could not be completed in Clubdeck." : message!);
            }

            return new RoomCommandResult(
                Succeeded: true,
                IsSupported: true,
                Code: string.IsNullOrWhiteSpace(code) ? "OK" : code!,
                Message: string.IsNullOrWhiteSpace(message) ? $"Operation '{operation}' completed." : message!);
        }
        catch (CdpAdapterException ex)
        {
            return new RoomCommandResult(
                Succeeded: false,
                IsSupported: true,
                Code: "CDP_" + ex.ErrorCode,
                Message: ex.Message);
        }
    }

    private static RoomCommandResult WriteDisabledResult(string operation) =>
        new(
            Succeeded: false,
            IsSupported: false,
            Code: WriteDisabledCode,
            Message: $"Operation '{operation}' is disabled in the read-only Room Management foundation phase.");

    private static string BuildJoinScript(string urlJson)
    {
        var urlLiteral = JsonSerializer.Serialize(urlJson);
        return """
(() => {
  const url = __URL__;
  const clean = s => (s || '').replace(/\s+/g, ' ').trim();
  const visible = e => { if (!e) return false; const r = e.getBoundingClientRect(); return r.width > 0 && r.height > 0 && getComputedStyle(e).visibility !== 'hidden'; };
  const controls = Array.from(document.querySelectorAll('button,a,[role="button"],[role="menuitem"]')).filter(visible);
  const label = e => clean(e.getAttribute('aria-label') || e.innerText || e.textContent || e.getAttribute('title') || '').toLowerCase();
  const shouldJoin = e => /^(join|join room|join now)(?:\s*\([^)]*\))?$/.test(label(e)) || /^open stage|request to join|raise hand/.test(label(e));
  const joinButton = controls.find(shouldJoin);
  if (joinButton) { joinButton.click(); return JSON.stringify({ ok: true, code: 'JOIN_CLICKED', message: 'Join control clicked in Clubdeck.' }); }
  const input = Array.from(document.querySelectorAll('input[type="text"],input[type="url"],input:not([type])')).find(visible);
  if (input) {
    const setter = Object.getOwnPropertyDescriptor(HTMLInputElement.prototype, 'value')?.set;
    if (setter) setter.call(input, url); else input.value = url;
    input.dispatchEvent(new Event('input', { bubbles: true }));
    input.dispatchEvent(new Event('change', { bubbles: true }));
    input.focus();
    input.dispatchEvent(new KeyboardEvent('keydown', { key: 'Enter', code: 'Enter', keyCode: 13, which: 13, bubbles: true }));
    return JSON.stringify({ ok: true, code: 'JOIN_SUBMITTED', message: 'Room link submitted in Clubdeck.' });
  }
  try { location.href = url; return JSON.stringify({ ok: true, code: 'JOIN_NAVIGATED', message: 'Navigated Clubdeck to the room link.' }); }
  catch (e) { return JSON.stringify({ ok: false, code: 'NO_JOIN_CONTROL', message: 'No room join or link control was found in Clubdeck.' }); }
})()
""".Replace("__URL__", urlLiteral);
    }

    private const string RoomLeaveScript = """
(() => {
  const clean = s => (s || '').replace(/\s+/g, ' ').trim();
  const visible = e => { if (!e) return false; const r = e.getBoundingClientRect(); return r.width > 0 && r.height > 0 && getComputedStyle(e).visibility !== 'hidden'; };
  const controls = Array.from(document.querySelectorAll('button,a,[role="button"],[role="menuitem"]')).filter(visible);
  const label = e => clean(e.getAttribute('aria-label') || e.innerText || e.textContent || e.getAttribute('title') || '').toLowerCase();
  const leave = controls.find(e => /^(leave|leave quietly|leave room)(?:\b|$)/.test(label(e)));
  if (!leave) return JSON.stringify({ ok: false, code: 'NO_LEAVE_CONTROL', message: 'No Leave room control is visible in Clubdeck.' });
  leave.click();
  return JSON.stringify({ ok: true, code: 'LEFT_ROOM', message: 'Leave room control clicked.' });
})()
""";

    private const string RoomRequestStageScript = """
(() => {
  const clean = s => (s || '').replace(/\s+/g, ' ').trim();
  const visible = e => { if (!e) return false; const r = e.getBoundingClientRect(); return r.width > 0 && r.height > 0 && getComputedStyle(e).visibility !== 'hidden'; };
  const controls = Array.from(document.querySelectorAll('button,a,[role="button"],[role="menuitem"]')).filter(visible);
  const label = e => clean(e.getAttribute('aria-label') || e.innerText || e.textContent || e.getAttribute('title') || '').toLowerCase();
  const request = controls.find(e => /^(raise hand|request to join|request to speak|open stage|open the stage|join stage directly|ask to speak)(?:\s*\([^)]*\))?$/.test(label(e)));
  if (!request) return JSON.stringify({ ok: false, code: 'NO_STAGE_CONTROL', message: 'No safe stage access control is visible in Clubdeck.' });
  request.click();
  return JSON.stringify({ ok: true, code: 'STAGE_REQUESTED', message: 'Stage access control clicked.' });
})()
""";

    private const string RoomMicrophoneScript = """
(() => {
  const wantMuted = __MUTED__;
  const clean = s => (s || '').replace(/\s+/g, ' ').trim();
  const visible = e => { if (!e) return false; const r = e.getBoundingClientRect(); return r.width > 0 && r.height > 0 && getComputedStyle(e).visibility !== 'hidden'; };
  const controls = Array.from(document.querySelectorAll('button,a,[role="button"],[role="menuitem"]')).filter(visible);
  const label = e => clean(e.getAttribute('aria-label') || e.innerText || e.textContent || e.getAttribute('title') || '').toLowerCase();
  const isMute = e => /^(mute|mute microphone|turn off microphone|turn mic off)(?:\s*\([^)]*\))?$/.test(label(e));
  const isUnmute = e => /^(unmute|unmute microphone|turn on microphone|turn mic on)(?:\s*\([^)]*\))?$/.test(label(e));
  const mutedNow = controls.some(isUnmute);
  const openNow = controls.some(isMute);
  if (wantMuted && mutedNow) return JSON.stringify({ ok: true, code: 'ALREADY_MUTED', message: 'Microphone is already muted.' });
  if (!wantMuted && openNow) return JSON.stringify({ ok: true, code: 'ALREADY_UNMUTED', message: 'Microphone is already unmuted.' });
  const action = controls.find(wantMuted ? isMute : isUnmute);
  if (!action) return JSON.stringify({ ok: false, code: 'NO_MICROPHONE_CONTROL', message: 'The requested microphone control is not visible in Clubdeck.' });
  action.click();
  return JSON.stringify({ ok: true, code: wantMuted ? 'MICROPHONE_MUTED' : 'MICROPHONE_UNMUTED', message: wantMuted ? 'Microphone mute clicked.' : 'Microphone unmute clicked.' });
})()
""";

    private static ActiveRoomState ParseActiveRoomState(string rawJson)
    {
        try
        {
            using var doc = JsonDocument.Parse(rawJson);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
                throw new CdpAdapterException(CdpErrorCode.InvalidPayload, "Active room snapshot did not return a JSON object.");

            var auth = ParseAuthState(GetString(root, "authState"));
            var inRoom = GetBool(root, "inRoom");
            var onStage = GetBool(root, "onStage");
            var micMuted = GetBool(root, "microphoneMuted");
            var micOpen = GetBool(root, "microphoneOpen");
            var reqPending = GetBool(root, "requestPending");
            var raiseHand = GetBool(root, "raiseHandAvailable");
            var openStage = GetBool(root, "openStageAvailable");
            var inviteOnly = GetBool(root, "inviteOnlyVisible");
            var unmuteCount = GetInt(root, "unmuteCount");
            var muteCount = GetInt(root, "muteCount");
            var micEvidence = ParseMicEvidence(GetString(root, "micEvidence"));

            var signals = new RoomStageSignals(
                InRoom: inRoom,
                OnStage: onStage,
                RequestPending: reqPending,
                RaiseHandAvailable: raiseHand,
                OpenStageAvailable: openStage,
                InviteOnlyLabelVisible: inviteOnly,
                UnmuteControlCount: unmuteCount,
                MuteControlCount: muteCount,
                MicrophoneEvidence: micEvidence);

            var stageDecision = RoomStageClassifier.Classify(signals);

            var speakers = ParseParticipants(root, "speakers");
            var listeners = ParseParticipants(root, "listeners");
            var speakerCount = Math.Max(GetInt(root, "speakerCount"), speakers.Count);
            var listenerCount = Math.Max(GetInt(root, "listenerCount"), speakers.Count + listeners.Count);

            RoomSearchPreviewInfo? preview = null;
            if (root.TryGetProperty("searchPreview", out var pNode) && pNode.ValueKind == JsonValueKind.Object)
            {
                preview = new RoomSearchPreviewInfo(
                    Title: GetString(pNode, "title") ?? "",
                    Club: GetString(pNode, "club") ?? "",
                    SpeakerCount: GetInt(pNode, "speakerCount"),
                    ListenerCount: GetInt(pNode, "listenerCount"),
                    CanJoin: GetBool(pNode, "canJoin"));
            }

            var health = RoomConnectionHealth.Healthy;
            var remoteMuted = false;
            string? banner = null;
            if (root.TryGetProperty("connection", out var cNode) && cNode.ValueKind == JsonValueKind.Object)
            {
                health = ParseHealth(GetString(cNode, "health"));
                remoteMuted = GetBool(cNode, "remoteAudioMutedNoticeVisible");
                banner = GetString(cNode, "bannerMessage");
            }

            var presence = DeterminePresence(auth, inRoom, onStage, preview, health);

            return new ActiveRoomState(
                AuthState: auth,
                Presence: presence,
                IsInRoom: inRoom,
                RoomTitle: NullIfWhiteSpace(GetString(root, "roomTitle")),
                RoomTopic: NullIfWhiteSpace(GetString(root, "roomTopic")),
                ClubName: NullIfWhiteSpace(GetString(root, "clubName")),
                IsOnStage: onStage,
                IsMicrophoneMuted: micMuted,
                IsMicrophoneOpen: micOpen,
                IsHandRaisePending: reqPending,
                StageSignals: signals,
                StageDecision: stageDecision,
                SpeakerCount: speakerCount,
                ListenerCount: listenerCount,
                Speakers: speakers,
                Listeners: listeners,
                SearchPreview: preview,
                Connection: new RoomConnectionDiagnostic(health, remoteMuted, NullIfWhiteSpace(banner)),
                CapturedAtUtc: DateTimeOffset.UtcNow);
        }
        catch (JsonException ex)
        {
            throw new CdpAdapterException(CdpErrorCode.InvalidPayload, "Active room snapshot returned malformed JSON.", ex);
        }
    }

    private static RoomPresenceState DeterminePresence(
        ClubdeckAuthState auth,
        bool inRoom,
        bool onStage,
        RoomSearchPreviewInfo? preview,
        RoomConnectionHealth health)
    {
        if (auth == ClubdeckAuthState.LoginRequired)
            return RoomPresenceState.NotAuthenticated;

        if (health is RoomConnectionHealth.RoomEnded or RoomConnectionHealth.ConnectionLost)
            return RoomPresenceState.RoomEndedOrDisconnected;

        if (inRoom)
            return onStage ? RoomPresenceState.InRoomOnStage : RoomPresenceState.InRoomAudience;

        if (!inRoom && onStage)
            return RoomPresenceState.Ambiguous;

        if (preview is not null)
            return RoomPresenceState.RoomPreviewOpen;

        if (auth == ClubdeckAuthState.Authenticated)
            return RoomPresenceState.NotInRoom;

        return RoomPresenceState.Unknown;
    }

    private static IReadOnlyList<RoomParticipantInfo> ParseParticipants(JsonElement root, string propName)
    {
        if (!root.TryGetProperty(propName, out var arr) || arr.ValueKind != JsonValueKind.Array)
            return Array.Empty<RoomParticipantInfo>();

        var list = new List<RoomParticipantInfo>();
        foreach (var item in arr.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object) continue;
            var name = GetString(item, "displayName");
            if (string.IsNullOrWhiteSpace(name)) continue;

            var isMod = GetBool(item, "isModerator");
            var roleStr = GetString(item, "role")?.ToLowerInvariant();
            var role = roleStr switch
            {
                "moderator" => RoomParticipantRole.Moderator,
                "listener" => RoomParticipantRole.Listener,
                _ => isMod ? RoomParticipantRole.Moderator : RoomParticipantRole.Speaker
            };

            list.Add(new RoomParticipantInfo(
                DisplayName: name.Trim(),
                Role: role,
                IsModerator: isMod,
                IsMuted: GetBool(item, "isMuted"),
                IsSpeaking: GetBool(item, "isSpeaking")));
        }
        return list;
    }

    private static ClubdeckAuthState ParseAuthState(string? raw) =>
        raw?.Trim().ToLowerInvariant() switch
        {
            "authenticated" => ClubdeckAuthState.Authenticated,
            "login_required" => ClubdeckAuthState.LoginRequired,
            "loading" => ClubdeckAuthState.Loading,
            "error" => ClubdeckAuthState.Error,
            _ => ClubdeckAuthState.Unknown
        };

    private static RoomMicrophoneEvidence ParseMicEvidence(string? raw) =>
        raw?.Trim().ToLowerInvariant() switch
        {
            "stageentry" => RoomMicrophoneEvidence.StageEntry,
            "generic" => RoomMicrophoneEvidence.Generic,
            _ => RoomMicrophoneEvidence.None
        };

    private static RoomConnectionHealth ParseHealth(string? raw) =>
        raw?.Trim().ToLowerInvariant() switch
        {
            "reconnecting" => RoomConnectionHealth.Reconnecting,
            "connection_lost" => RoomConnectionHealth.ConnectionLost,
            "room_ended" => RoomConnectionHealth.RoomEnded,
            "join_failed" => RoomConnectionHealth.JoinFailed,
            _ => RoomConnectionHealth.Healthy
        };

    private static string? GetString(JsonElement obj, string prop) =>
        obj.TryGetProperty(prop, out var n) && n.ValueKind == JsonValueKind.String ? n.GetString() : null;

    private static bool GetBool(JsonElement obj, string prop) =>
        obj.TryGetProperty(prop, out var n) && n.ValueKind == JsonValueKind.True;

    private static int GetInt(JsonElement obj, string prop) =>
        obj.TryGetProperty(prop, out var n) && n.TryGetInt32(out var v) ? v : 0;

    private static string? NullIfWhiteSpace(string? s) =>
        string.IsNullOrWhiteSpace(s) ? null : s.Trim();
}
