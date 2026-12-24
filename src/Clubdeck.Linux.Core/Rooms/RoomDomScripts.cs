namespace Clubdeck.Linux.Core.Rooms;

/// <summary>
/// Strictly read-only DOM scripts for active room, stage, participant, search-preview,
/// and connection-failure inspection.
///
/// Safety invariants (enforced by automated static script audit):
/// - Never reads cookies, storage, headers, tokens, or files.
/// - Never accesses React Fiber internals.
/// - Never clicks, focuses, scrolls, or mutates DOM/application state.
/// </summary>
internal static class RoomDomScripts
{
    public const string ActiveRoomAndPreviewSnapshot = """
(() => {
  const clean = s => (s || '').replace(/\s+/g, ' ').trim();
  const redact = s => clean(s).replace(/[A-Za-z0-9+\/=_-]{24,}/g, '<REDACTED>').slice(0, 180);
  const visible = e => {
    if (!e) return false;
    const r = e.getBoundingClientRect();
    return r.width > 0 && r.height > 0 && getComputedStyle(e).visibility !== 'hidden';
  };
  const txt = (root, sel) => {
    if (!root) return '';
    const n = root.querySelector(sel);
    return n ? clean(n.textContent) : '';
  };
  const labelOf = e => clean(
    e.getAttribute('aria-label') || e.innerText || e.textContent || e.getAttribute('title') || ''
  ).slice(0, 180);
  const lowerLabel = e => labelOf(e).toLowerCase();

  const readyState = document.readyState || 'unknown';
  const rootEl = document.getElementById('root');
  const rootChildren = rootEl ? rootEl.childElementCount : 0;
  const bodyRaw = (document.body && document.body.innerText) || '';
  const bodyLower = clean(bodyRaw).toLowerCase();
  const has = sel => document.querySelector(sel) !== null;

  const hasAuthChrome = has(
    '.header_profile, .clubdeck_user_name, .header_log_out, .header_search, .header_create_channel, .channels, .channel_details');
  const isLogin =
    !hasAuthChrome &&
    (/your phone number/i.test(bodyRaw) ||
     /(^|\n)\s*sign in\s*(\n|$)/i.test(bodyRaw) ||
     /enter the code|verification code/i.test(bodyRaw) ||
     has('input[type="tel"]'));

  let authState = 'unknown';
  if (isLogin) authState = 'login_required';
  else if (hasAuthChrome) authState = 'authenticated';
  else if (readyState !== 'complete' || rootChildren === 0) authState = 'loading';
  else if (/something went wrong|failed to load|network error/i.test(bodyRaw)) authState = 'error';

  // Enabled visible interactive controls (reused from ClubWatcherService RoomProbeScript)
  const controls = Array.from(document.querySelectorAll('button,a,[role="button"],[role="menuitem"]'))
    .filter(e => visible(e) && !e.disabled && e.getAttribute('aria-disabled') !== 'true');
  const controlLabelsLower = controls.map(lowerLabel);
  const hasControl = re => controlLabelsLower.some(x => re.test(x));

  // Search preview card (.channel_search_result)
  let searchPreview = null;
  const previewEl = Array.from(document.querySelectorAll('.channel_search_result, .channel_search_result_wrapper .channel'))
    .find(visible) || null;
  if (previewEl) {
    const pH2 = Array.from(previewEl.querySelectorAll('h1,h2,h3'))
      .map(h => clean(h.textContent))
      .find(Boolean) || '';
    const pTitle = pH2.replace(/^room\s+/i, '').trim() || txt(previewEl, '.channel_topic');
    const pClub = txt(previewEl, '.channel_club') || txt(previewEl, '.conversation_privacy');
    const pNums = (txt(previewEl, '.channel_speakers').match(/\d+/g) || []).map(Number);
    const pCanJoin = Array.from(previewEl.querySelectorAll('button,a,[role="button"]'))
      .filter(visible)
      .some(b => /^(join|join room|join now)(?:\s*\([^)]*\))?$/i.test(labelOf(b)));
    searchPreview = {
      title: pTitle,
      club: pClub,
      listenerCount: pNums.length >= 1 ? pNums[0] : 0,
      speakerCount: pNums.length >= 2 ? pNums[1] : (pNums[0] || 0),
      canJoin: pCanJoin
    };
  }

  // Joined Hallway card fallback (a .channel card displaying a "Leave" button)
  const joinedCard = Array.from(document.querySelectorAll('.channels > .channel, .channel'))
    .filter(c => c !== previewEl)
    .find(c => Array.from(c.querySelectorAll('button')).some(b => /^(leave|leave quietly)$/i.test(clean(b.textContent)))) || null;

  // Active room pane & presence signals
  const detailsPane = Array.from(document.querySelectorAll('.channel_details, .channel_details_content_wrapper'))
    .find(visible) || null;
  const controlsPane = Array.from(document.querySelectorAll('.channel_controls, .channel_controls_wrapper'))
    .find(visible) || null;
  const hasListeningView = Array.from(document.querySelectorAll('h1,h2,h3'))
    .some(e => /^currently listening to$/i.test(clean(e.innerText || e.textContent))) &&
    Array.from(document.querySelectorAll('button')).some(e => visible(e) && /^close$/i.test(labelOf(e)));

  const leaveControlVisible = hasControl(/^leave( quietly| room)?(?:\b|$)/);
  const inRoom = leaveControlVisible ||
    /leave quietly|leave room/.test(bodyLower) ||
    (hasListeningView && /speakers?/.test(bodyLower)) ||
    detailsPane !== null ||
    controlsPane !== null ||
    joinedCard !== null;

  // Stage & microphone signals (exact ClubWatcherService semantics)
  const handRaisedArrow = controls.filter(e => ['⇣', '↓', '⬇'].includes(clean(e.innerText || e.textContent)));
  const requestPending =
    hasControl(/^(unraise hand(?: \/ raise hand)?|cancel request|withdraw request|request pending)(?:\s*\([^)]*\))?$/) ||
    /request to speak sent|request pending|hand raised/.test(bodyLower) ||
    (bodyLower.includes('just listening') && handRaisedArrow.length === 1);

  const roomItems = Array.from(document.querySelectorAll('button,a,[role="button"],[role="menuitem"],li,div[role="listitem"]'))
    .filter(visible);
  const moveToAudience = roomItems.some(e => /^move to audience(?:\s*\([^)]*\))?$/.test(lowerLabel(e)));
  const speakerHeading = Array.from(document.querySelectorAll('h1,h2,h3,h4'))
    .some(e => /^speakers?\s*(?:\(\d+\))?$/i.test(clean(e.innerText || e.textContent)));
  const micControlPresent = hasControl(/^(mute|unmute|mute microphone|unmute microphone|turn on microphone|turn off microphone|turn mic on|turn mic off)$/);

  const onStage =
    hasControl(/^leave stage(?:\b|$)/) ||
    /you are (now )?on stage|you joined the stage|speaker controls/.test(bodyLower) ||
    (moveToAudience && speakerHeading && micControlPresent);

  const unmuteControls = controls.filter(e => /^(unmute|unmute microphone|turn on microphone|turn mic on)(?:\s*\([^)]*\))?$/.test(lowerLabel(e)));
  const muteControls = controls.filter(e => /^(mute|mute microphone|turn off microphone|turn mic off)(?:\s*\([^)]*\))?$/.test(lowerLabel(e)));
  const microphoneMuted = unmuteControls.length > 0;
  const microphoneOpen = onStage && muteControls.length > 0;

  const openStageControls = controls.filter(e => /^(open stage|open the stage|join stage directly)(?:\s*\([^)]*\))?$/.test(lowerLabel(e)));
  const requestControls = controls.filter(e => /^(raise hand(?: \/ unraise hand)?|raise your hand|hand raise|request to speak|request to join|request to join stage|ask to speak|join stage|join the stage|join as speaker)(?:\s*\([^)]*\))?$/.test(lowerLabel(e)));
  const handRaiseArrows = controls.filter(e => ['⇡', '↑', '⬆'].includes(clean(e.innerText || e.textContent)));
  const raiseHandAvailable = requestControls.length > 0 || (bodyLower.includes('just listening') && handRaiseArrows.length === 1);
  const openStageAvailable = openStageControls.length > 0;

  const inviteOnlyVisible =
    controls.some(e => /^(invite only|stage access: invite only|speakers: invite only)$/.test(lowerLabel(e))) ||
    Array.from(document.querySelectorAll('[aria-label],[title],[data-testid],span,small,strong,em,p'))
      .filter(visible)
      .some(e => /^(invite[- ]only|stage: invite only|stage access: invite only|speakers: invite only|invite only stage)$/i
        .test(clean(e.getAttribute('aria-label') || e.getAttribute('title') || e.textContent || '')));

  const stageEntryRe = /(?:join|go|enter|step|come|take)\s+(?:up\s+)?(?:to\s+)?(?:the\s+)?stage\b|stage\s+(?:with\s+)?(?:your\s+)?(?:mic|microphone)\b|(?:mic|microphone)\s+(?:on\s+)?(?:to\s+)?(?:join|enter)\s+(?:the\s+)?stage\b|join\s+(?:the\s+)?stage\s+(?:with\s+)?(?:your\s+)?(?:mic|microphone)|speak\s+on\s+stage/i;
  const micEvidenceOf = e => {
    const own = [labelOf(e), e.getAttribute('aria-label'), e.getAttribute('title'), e.getAttribute('data-testid'), e.getAttribute('name')]
      .filter(Boolean).map(clean).join(' ');
    return stageEntryRe.test(own) ? 'stageEntry' : 'generic';
  };
  const micEvidence = unmuteControls.length === 1 ? micEvidenceOf(unmuteControls[0]) : 'none';

  // Room title, topic, and club extraction
  let roomTitle = '';
  let roomTopic = '';
  let clubName = '';
  if (detailsPane) {
    roomTopic = txt(detailsPane, '.channel_details_topic') || txt(detailsPane, '.channel_topic');
    const hdrH = Array.from(detailsPane.querySelectorAll('.channel_details_header h1, .channel_details_header h2, .channel_details_header h3, h1, h2'))
      .map(h => clean(h.textContent))
      .find(t => t && !/^speakers?|^audience|^just listening|^others in|^followed by/i.test(t)) || '';
    roomTitle = hdrH.replace(/^room\s+/i, '').trim() || roomTopic;
    if (!roomTopic) roomTopic = roomTitle;
    clubName = txt(detailsPane, '.channel_club') || txt(detailsPane, '.conversation_privacy');
  }
  if (joinedCard) {
    const jH2 = Array.from(joinedCard.querySelectorAll('h2'))
      .map(h => clean(h.textContent))
      .find(t => /^room\s+/i.test(t)) || '';
    const jTitle = jH2.replace(/^room\s+/i, '').trim();
    const jTopic = txt(joinedCard, '.channel_topic');
    if (!roomTitle) roomTitle = jTitle || jTopic;
    if (!roomTopic) roomTopic = jTopic || jTitle;
    if (!clubName) clubName = txt(joinedCard, '.channel_club') || txt(joinedCard, '.conversation_privacy');
  }

  // Speakers and Listeners extraction from active room sections
  const speakers = [];
  const listeners = [];
  const seenSpeakers = new Set();
  const seenListeners = new Set();

  const extractParticipantsFromContainer = (container, isStageSection) => {
    const imgs = Array.from(container.querySelectorAll('img[alt^="Profile photo for "]'));
    for (const img of imgs) {
      const name = clean((img.getAttribute('alt') || '').replace(/^Profile photo for /i, ''));
      if (!name) continue;
      let tile = img.parentElement;
      for (let d = 0; d < 4 && tile && tile !== container; d++) {
        if (tile.querySelectorAll('img[alt^="Profile photo for "]').length > 1) break;
        tile = tile.parentElement || tile;
      }
      const tileNode = tile || img.parentElement || img;
      const tileText = clean(tileNode.textContent || '');
      const tileHtmlCheck = tileNode.querySelector('[class*="microphone-slash" i], [data-icon="microphone-slash"], [aria-label*="muted" i], [title*="muted" i]') !== null;
      const isMod = /✳|moderator/i.test(tileText) ||
        tileNode.querySelector('[aria-label*="moderator" i], [title*="moderator" i]') !== null;
      const isSpeaking = tileNode.classList.contains('current_speaker') ||
        tileNode.querySelector('.current_speaker') !== null;

      if (isStageSection) {
        if (seenSpeakers.has(name)) continue;
        seenSpeakers.add(name);
        speakers.push({
          displayName: name,
          role: isMod ? 'moderator' : 'speaker',
          isModerator: isMod,
          isMuted: tileHtmlCheck,
          isSpeaking
        });
      } else {
        if (seenSpeakers.has(name) || seenListeners.has(name)) continue;
        seenListeners.add(name);
        listeners.push({
          displayName: name,
          role: 'listener',
          isModerator: false,
          isMuted: true,
          isSpeaking: false
        });
      }
    }
  };

  if (detailsPane) {
    const sections = Array.from(detailsPane.querySelectorAll('.channel_details_section'));
    if (sections.length > 0) {
      sections.forEach((sec, idx) => {
        const heading = clean((sec.querySelector('h1,h2,h3,h4,header') || {}).textContent || '').toLowerCase();
        const isAudience = /followed by|others in|just listening|audience|listeners/.test(heading);
        const isStage = /speaker|stage/.test(heading) || (!isAudience && idx === 0);
        extractParticipantsFromContainer(sec, isStage);
      });
    } else {
      extractParticipantsFromContainer(detailsPane, true);
    }
  }

  let speakerCount = speakers.length;
  let listenerCount = speakers.length + listeners.length;
  if (joinedCard) {
    const jNums = (txt(joinedCard, '.channel_speakers').match(/\d+/g) || []).map(Number);
    if (jNums.length >= 2) {
      if (listenerCount === 0) listenerCount = jNums[0];
      if (speakerCount === 0) speakerCount = jNums[1];
    } else if (jNums.length === 1 && listenerCount === 0) {
      listenerCount = jNums[0];
    }
  }

  // Connection health and room error/banner detection
  const remoteMutedNotice = Array.from(document.querySelectorAll('.remote_audio_muted_notice')).some(visible);
  const alertTexts = Array.from(document.querySelectorAll('[role="alert"], [role="dialog"], .toast, .modal, .error'))
    .filter(visible)
    .map(e => clean(e.innerText || e.textContent))
    .filter(Boolean);
  const combinedAlerts = alertTexts.join(' | ');
  const checkSpace = (combinedAlerts + ' ' + (inRoom ? '' : bodyRaw.slice(0, 800))).toLowerCase();

  let connectionHealth = 'healthy';
  let bannerMessage = null;

  if (/this room has ended|room has ended|conversation has ended/.test(checkSpace)) {
    connectionHealth = 'room_ended';
    bannerMessage = redact(alertTexts[0] || 'The room has ended.');
  } else if (/could not join|unable to join|failed to join|room not found/.test(checkSpace)) {
    connectionHealth = 'join_failed';
    bannerMessage = redact(alertTexts[0] || 'Clubdeck reported a room join failure.');
  } else if (/connection lost|audio disconnected|token expired|unable to connect to audio/.test(checkSpace)) {
    connectionHealth = 'connection_lost';
    bannerMessage = redact(alertTexts[0] || 'Room audio/realtime connection lost.');
  } else if (/\breconnecting\b|trying to reconnect/.test(checkSpace)) {
    connectionHealth = 'reconnecting';
    bannerMessage = redact(alertTexts[0] || 'Clubdeck is reconnecting to the room.');
  } else if (remoteMutedNotice) {
    bannerMessage = 'Remote audio is currently muted in Clubdeck.';
  }

  return JSON.stringify({
    authState,
    inRoom,
    roomTitle: roomTitle || null,
    roomTopic: roomTopic || null,
    clubName: clubName || null,
    onStage,
    microphoneMuted,
    microphoneOpen,
    requestPending,
    raiseHandAvailable,
    openStageAvailable,
    inviteOnlyVisible,
    unmuteCount: unmuteControls.length,
    muteCount: muteControls.length,
    micEvidence,
    speakerCount,
    listenerCount,
    speakers,
    listeners,
    searchPreview,
    connection: {
      health: connectionHealth,
      remoteAudioMutedNoticeVisible: remoteMutedNotice,
      bannerMessage
    }
  });
})()
""";
}
