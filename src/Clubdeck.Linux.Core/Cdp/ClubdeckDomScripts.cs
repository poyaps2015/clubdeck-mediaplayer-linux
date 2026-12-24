namespace Clubdeck.Linux.Core.Cdp;

/// <summary>
/// Strictly read-only DOM inspection scripts evaluated inside Clubdeck's renderer via CDP.
///
/// Safety invariants:
/// - Never reads cookies, localStorage, sessionStorage, IndexedDB, network headers, or files.
/// - Never traverses React Fiber internals (__reactFiber / __reactContainer).
/// - Never mutates DOM nodes, dispatches input events, or triggers navigation/API calls.
/// - Reuses verified CSS/DOM selectors from ClubWatcherService.
/// </summary>
internal static class ClubdeckDomScripts
{
    /// <summary>
    /// Evaluates authentication/screen state, Hallway room count, active-room presence,
    /// and renderer event-loop responsiveness in a single read-only pass.
    /// </summary>
    public const string StatusAndResponsivenessProbe = """
(() => {
  const t0 = performance.now();
  const readyState = document.readyState || 'unknown';
  const root = document.getElementById('root');
  const rootChildren = root ? root.childElementCount : 0;
  const bodyText = (document.body && document.body.innerText) || '';

  const has = sel => document.querySelector(sel) !== null;
  const count = sel => document.querySelectorAll(sel).length;

  const isLogin =
    !has('.header_profile, .clubdeck_user_name, .header_log_out, .channels') &&
    (/Your phone number/i.test(bodyText) ||
     /(^|\n)\s*Sign in\s*(\n|$)/i.test(bodyText) ||
     /Enter the code|verification code/i.test(bodyText) ||
     has('input[type="tel"]'));

  const channelCards = count('.channels > .channel');
  const fallbackRoomHeadings = Array.from(document.querySelectorAll('h2'))
    .filter(h => /^room\s+/i.test((h.textContent || '').trim())).length;
  const hallwayCount = channelCards > 0 ? channelCards : fallbackRoomHeadings;

  const hasAuthChrome = has(
    '.header_profile, .clubdeck_user_name, .header_log_out, .header_search, .header_create_channel, .channels');
  const inActiveRoom = Array.from(document.querySelectorAll('button'))
    .some(b => /^(leave|leave quietly)$/i.test((b.textContent || '').trim()));

  let authState = 'unknown';
  let detail = 'Unable to classify current screen.';
  if (isLogin) {
    authState = 'login_required';
    detail = 'Sign-in or phone verification screen is active.';
  } else if (hasAuthChrome || hallwayCount > 0 || inActiveRoom) {
    authState = 'authenticated';
    detail = `Authenticated UI active (${hallwayCount} Hallway room(s) visible).`;
  } else if (readyState !== 'complete' || rootChildren === 0) {
    authState = 'loading';
    detail = `Renderer still initializing (readyState=${readyState}, rootChildren=${rootChildren}).`;
  } else if (/something went wrong|failed to load|network error/i.test(bodyText)) {
    authState = 'error';
    detail = 'Error state visible in unauthenticated/empty view.';
  }

  return new Promise(resolve => {
    let done = false;
    let loopMs = 0;
    setTimeout(() => { loopMs = Math.max(0, performance.now() - t0); }, 0);

    const finish = viaRaf => {
      if (done) return;
      done = true;
      const elapsed = Math.round(Math.max(loopMs, viaRaf ? (performance.now() - t0) : loopMs) * 100) / 100;
      resolve(JSON.stringify({
        readyState,
        authState,
        detail,
        hallwayRoomCount: hallwayCount,
        inActiveRoom,
        rafResponded: viaRaf,
        eventLoopLatencyMs: elapsed
      }));
    };

    if (typeof requestAnimationFrame === 'function') {
      requestAnimationFrame(() => finish(true));
    }
    setTimeout(() => finish(false), 60);
  });
})()
""";

    /// <summary>
    /// Fast synchronous read-only check for authenticated vs login state and Hallway count.
    /// </summary>
    public const string AuthAndCountSnapshot = """
(() => {
  const readyState = document.readyState || 'unknown';
  const root = document.getElementById('root');
  const rootChildren = root ? root.childElementCount : 0;
  const bodyText = (document.body && document.body.innerText) || '';
  const has = sel => document.querySelector(sel) !== null;

  const channelCards = document.querySelectorAll('.channels > .channel').length;
  const fallbackRoomHeadings = Array.from(document.querySelectorAll('h2'))
    .filter(h => /^room\s+/i.test((h.textContent || '').trim())).length;
  const hallwayCount = channelCards > 0 ? channelCards : fallbackRoomHeadings;

  const hasAuthChrome = has(
    '.header_profile, .clubdeck_user_name, .header_log_out, .header_search, .header_create_channel, .channels');
  const inActiveRoom = Array.from(document.querySelectorAll('button'))
    .some(b => /^(leave|leave quietly)$/i.test((b.textContent || '').trim()));

  const isLogin =
    !hasAuthChrome &&
    (/Your phone number/i.test(bodyText) ||
     /(^|\n)\s*Sign in\s*(\n|$)/i.test(bodyText) ||
     /Enter the code|verification code/i.test(bodyText) ||
     has('input[type="tel"]'));

  let authState = 'unknown';
  if (isLogin) authState = 'login_required';
  else if (hasAuthChrome || hallwayCount > 0 || inActiveRoom) authState = 'authenticated';
  else if (readyState !== 'complete' || rootChildren === 0) authState = 'loading';
  else if (/something went wrong|failed to load|network error/i.test(bodyText)) authState = 'error';

  return JSON.stringify({
    authState,
    hallwayRoomCount: hallwayCount
  });
})()
""";

    /// <summary>
    /// Reads Hallway room cards using ClubWatcherService DOM selectors only (no React Fiber).
    /// Extracts title, topic, club, speaker count, listener count, and join/joined button flags.
    /// </summary>
    public const string HallwayRoomsSnapshot = """
(() => {
  const clean = s => (s || '').replace(/\s+/g, ' ').trim();
  const txt = (el, sel) => {
    const n = el.querySelector(sel);
    return n ? clean(n.textContent) : '';
  };
  const buttonWith = (el, label) =>
    Array.from(el.querySelectorAll('button')).some(b => clean(b.textContent).toLowerCase() === label);

  const readyState = document.readyState || 'unknown';
  const root = document.getElementById('root');
  const rootChildren = root ? root.childElementCount : 0;
  const bodyText = (document.body && document.body.innerText) || '';
  const has = sel => document.querySelector(sel) !== null;

  const hasAuthChrome = has(
    '.header_profile, .clubdeck_user_name, .header_log_out, .header_search, .header_create_channel, .channels');
  const isLogin =
    !hasAuthChrome &&
    (/Your phone number/i.test(bodyText) ||
     /(^|\n)\s*Sign in\s*(\n|$)/i.test(bodyText) ||
     /Enter the code|verification code/i.test(bodyText) ||
     has('input[type="tel"]'));

  // Primary selector: .channels > .channel cards.
  // Fallback selector (from ClubWatcherService): ancestor card of each sr-only <h2>"Room <title>"</h2>.
  let cardElements = Array.from(document.querySelectorAll('.channels > .channel'));
  if (cardElements.length === 0) {
    const isRoomH2 = h => /^room\s+/i.test(clean(h.textContent));
    const headings = Array.from(document.querySelectorAll('h2')).filter(isRoomH2);
    cardElements = headings.map(h => {
      let card = h;
      while (card.parentElement && card.parentElement !== document.body) {
        const up = card.parentElement;
        if (Array.from(up.querySelectorAll('h2')).filter(isRoomH2).length !== 1) break;
        card = up;
      }
      return card;
    });
  }

  let authState = 'unknown';
  if (isLogin) authState = 'login_required';
  else if (hasAuthChrome || cardElements.length > 0) authState = 'authenticated';
  else if (readyState !== 'complete' || rootChildren === 0) authState = 'loading';

  const rooms = cardElements.slice(0, 100).map((el, index) => {
    const h2 = Array.from(el.querySelectorAll('h2'))
      .map(h => clean(h.textContent))
      .find(t => /^room\s+/i.test(t)) || '';
    const h2Title = h2.replace(/^room\s+/i, '').trim();
    const topicText = txt(el, '.channel_topic');
    const title = h2Title || topicText;
    const topic = topicText || h2Title;

    const clubPrimary = txt(el, '.channel_club');
    const clubPrivacy = txt(el, '.conversation_privacy');
    const club = clubPrimary || clubPrivacy;

    // ClubWatcherService convention: .channel_speakers renders "<listeners> <speakers>" counts.
    const nums = (txt(el, '.channel_speakers').match(/\d+/g) || []).map(Number);
    const avatarCount = el.querySelectorAll('img[alt^="Profile photo for "], .channel_sample_users .user_photo').length;

    let listeners = 0;
    let speakers = 0;
    if (nums.length >= 2) {
      listeners = nums[0];
      speakers = nums[1];
    } else if (nums.length === 1) {
      listeners = nums[0];
      speakers = avatarCount > 0 ? Math.min(nums[0], avatarCount) : nums[0];
    } else {
      speakers = avatarCount;
      listeners = avatarCount;
    }

    return {
      index,
      title,
      topic,
      club,
      speakerCount: speakers,
      listenerCount: listeners,
      visibleAvatarCount: avatarCount,
      isJoined: buttonWith(el, 'leave') || buttonWith(el, 'leave quietly'),
      canJoin: buttonWith(el, 'join')
    };
  });

  return JSON.stringify({
    authState,
    roomCount: rooms.length,
    rooms
  });
})()
""";
}
