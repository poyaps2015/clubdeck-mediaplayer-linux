(() => {
  "use strict";

  const tg = window.Telegram?.WebApp;
  if (tg) {
    tg.ready();
    tg.expand();
    try {
      tg.setHeaderColor("#0b1020");
      tg.setBackgroundColor("#090e19");
    } catch (_) {}
  }

  const initData = tg?.initData || "";
  const translations = {
    en: {
      mediaPlayer: "MEDIA PLAYER", connecting: "CONNECTING", controlCenter: "CONTROL CENTER",
      welcomeBack: "Welcome back", dashboardSubtitle: "Your Clubdeck audio desk, wherever you are.",
      nowPlaying: "NOW PLAYING", liveSession: "LIVE SESSION", liveWsSession: "LIVE · WS",
      waitingForPlayback: "Waiting for playback",
      overview: "OVERVIEW", yourWorkspace: "Your workspace", queueItems: "Queue items",
      libraryTracks: "Library tracks", openQueue: "Open queue", addOnlineMedia: "Add online media",
      yourCollection: "YOUR COLLECTION", library: "Library", librarySubtitle: "Audio files available on your Clubdeck player.",
      localAudio: "Local audio", libraryEmpty: "No local audio files yet. Send audio to your Telegram bot to add files.",
      libraryBotNote: "Your existing Telegram bot remains the way to upload and forward audio files.",
      libraryRestricted: "The local audio library is available to Admin and DJ roles.",
      playbackControls: "PLAYBACK CONTROLS", player: "Player", playerSubtitle: "Control the audio playing through your Clubdeck server.",
      volume: "VOLUME", playbackServerNote: "Audio is played by Clubdeck Media Player on your server. This app is a remote control.",
      upNext: "UP NEXT", queue: "Queue", queueSubtitle: "Manage the shared playback list.",
      queueEmpty: "The shared queue is empty. Add media from Online Media or the bot.",
      clearQueue: "Clear shared queue", discover: "DISCOVER & ADD", onlineMedia: "Online Media",
      onlineSubtitle: "Add public media or inspect live Clubhouse rooms.", youtubeDescription: "Search a track or paste a public link.",
      searchYouTube: "Search YouTube", search: "Search", orPasteLink: "OR PASTE A LINK", youtubeUrl: "YouTube URL",
      addToQueue: "Add to queue", instagramDescription: "Add a public post or Reel link.",
      instagramUrl: "Post or Reel URL",
      instagramSupportNote: "Instagram extraction depends on public access and yt-dlp support. Private, login-protected, or restricted content may not work.",
      xDescription: "Add a public X post that contains playable audio or video.",
      xUrl: "Public X post URL",
      xSupportNote: "X uses the existing yt-dlp resolver. Only public posts with accessible audio/video can be queued. Text-only posts, images, protected posts, or restricted media are not playable.",
      personalCollection: "PERSONAL COLLECTION", personalArchive: "Personal archive",
      archiveEmpty: "Links you add here will appear in your personal archive.",
      preferences: "PREFERENCES", settings: "Settings", settingsSubtitle: "Choose how Clubdeck looks and feels.",
      language: "Language", languageDescription: "Choose the Mini App language.", accessLevel: "Access level",
      accessLevelDescription: "Your permissions come from the Telegram bot.", serverConnection: "Server connection",
      serverConnectionDescription: "Cloud player, WebSocket, and Core status.",
      settingsBotNote: "Bot commands, media uploads, and authorization remain available in your Telegram chat with the bot.",
      home: "Home", onlineMediaShort: "Online", noServer: "SERVER OFFLINE", connected: "CONNECTED", connectedWs: "CONNECTED · WS",
      listener: "Listener", admin: "Admin", dj: "DJ", playing: "Playing", paused: "Paused",
      serverOffline: "Offline", noTrack: "Nothing playing", currentTrack: "Current track",
      formatOnline: "Online stream", localFile: "Local file", play: "Play", pause: "Pause",
      remove: "Remove", moveUp: "Move up", moveDown: "Move down", added: "Added to the shared queue.",
      addedArchive: "Added and saved to your personal archive.", working: "Resolving media…",
      emptyArchive: "Your archive is empty.", openLink: "Open link", clearQueueConfirm: "Clear the shared queue?",
      onlyAdminCanClear: "Only the administrator can clear the queue.", requestFailed: "The request could not be completed.",
      telegramOnly: "Open this page from your Clubdeck Telegram bot to connect securely.",
      authExpired: "Telegram authorization is missing or expired. Close and reopen the Mini App from the bot.",
      readOnly: "Your Listener role is read-only.", volumeSet: "Volume updated.",
      noSupportedSearch: "Search is available for YouTube only.", current: "CURRENT",
      noUrl: "Please enter a valid link.", noQuery: "Please enter a search phrase.",
      noLibrary: "No local audio tracks are available.", platformYouTube: "YouTube",
      platformInstagram: "Instagram", platformX: "X", searchAdded: "Search result added to the queue.",
      clubhouse: "Clubhouse", clubhouseDescription: "Live Clubhouse Core status, Hallway rooms, and room workflow.",
      clubhouseCoreStatus: "Core & Session Status", cdpBridge: "CDP Bridge", roomPresence: "Room Presence",
      hallwayCountLabel: "Hallway Rooms", writeModeLabel: "Room Writes", liveHallwayRooms: "Live Hallway Rooms",
      refreshRooms: "↻ Refresh", hallwayEmpty: "No visible Hallway rooms right now.",
      cdpOnline: "Online", cdpOffline: "Offline", writeReadOnly: "Read-only", writeEnabled: "Enabled",
      speakersShort: "spk", listenersShort: "lst",
      clubhouseRoomUrl: "Clubhouse room link", openInClubdeck: "Open room in Clubdeck",
      startRoomWorkflow: "Join room + request Stage", roomWorkflowStatus: "Room workflow status",
      clubhouseIdle: "Paste a room link to begin.", cancelRoomWorkflow: "Cancel workflow",
      clubhouseSupportNote: "The app joins the room, requests the stage, waits for moderator approval, accepts the invitation, and unmutes only after stage membership is verified. Private-room access and moderator approval cannot be bypassed.",
      clubhouseOpened: "Room workflow started in Clubdeck.", workflowRunning: "RUNNING", workflowIdle: "IDLE"
    },
    fa: {
      mediaPlayer: "پخش‌کننده رسانه", connecting: "در حال اتصال", controlCenter: "مرکز کنترل",
      welcomeBack: "خوش آمدید", dashboardSubtitle: "کنترل صدای کلاب‌دک، هر جا که باشید.",
      nowPlaying: "در حال پخش", liveSession: "جلسه فعال", liveWsSession: "زنده · WS",
      waitingForPlayback: "در انتظار پخش",
      overview: "نمای کلی", yourWorkspace: "فضای کاری شما", queueItems: "آیتم‌های صف",
      libraryTracks: "فایل‌های کتابخانه", openQueue: "مشاهده صف", addOnlineMedia: "افزودن رسانه آنلاین",
      yourCollection: "مجموعه شما", library: "کتابخانه", librarySubtitle: "فایل‌های صوتی موجود روی سرور کلاب‌دک.",
      localAudio: "فایل‌های صوتی محلی", libraryEmpty: "هنوز فایلی وجود ندارد. فایل صوتی را برای ربات تلگرام بفرستید.",
      libraryBotNote: "برای ارسال یا فوروارد فایل‌ها همچنان از ربات تلگرام استفاده کنید.",
      libraryRestricted: "کتابخانه فایل‌های محلی برای نقش‌های مدیر و دی‌جی در دسترس است.",
      playbackControls: "کنترل پخش", player: "پلیر", playerSubtitle: "پخش روی سرور کلاب‌دک را کنترل کنید.",
      volume: "بلندی صدا", playbackServerNote: "صدا توسط Clubdeck Media Player روی سرور پخش می‌شود. این برنامه کنترل از راه دور است.",
      upNext: "در صف پخش", queue: "صف پخش", queueSubtitle: "مدیریت فهرست پخش مشترک.",
      queueEmpty: "صف پخش خالی است. از بخش رسانه آنلاین یا ربات رسانه اضافه کنید.",
      clearQueue: "پاک کردن صف", discover: "جستجو و افزودن", onlineMedia: "رسانه آنلاین",
      onlineSubtitle: "رسانه عمومی اضافه کنید یا اتاق‌های زنده کلاب‌هاوس را ببینید.", youtubeDescription: "جستجوی آهنگ یا وارد کردن لینک عمومی.",
      searchYouTube: "جستجو در یوتیوب", search: "جستجو", orPasteLink: "یا لینک را وارد کنید", youtubeUrl: "لینک یوتیوب",
      addToQueue: "افزودن به صف", instagramDescription: "لینک عمومی پست یا ریلز را وارد کنید.",
      instagramUrl: "لینک پست یا ریلز",
      instagramSupportNote: "استخراج اینستاگرام به دسترسی عمومی و پشتیبانی yt-dlp بستگی دارد. محتوای خصوصی یا نیازمند ورود ممکن است کار نکند.",
      xDescription: "لینک یک پست عمومی X که دارای صدا یا ویدئوی قابل پخش باشد وارد کنید.",
      xUrl: "لینک پست عمومی X",
      xSupportNote: "دریافت محتوای X با همان yt-dlp انجام می‌شود. فقط پست عمومی دارای صدا یا ویدئوی قابل دسترس به صف اضافه می‌شود. پست متنی، تصویر، محتوای محافظت‌شده یا محدودشده قابل پخش نیست.",
      personalCollection: "مجموعه شخصی", personalArchive: "آرشیو شخصی",
      archiveEmpty: "لینک‌هایی که اضافه می‌کنید در آرشیو شخصی نمایش داده می‌شوند.",
      preferences: "تنظیمات دلخواه", settings: "تنظیمات", settingsSubtitle: "ظاهر و زبان برنامه را انتخاب کنید.",
      language: "زبان", languageDescription: "زبان مینی‌اپ را انتخاب کنید.", accessLevel: "سطح دسترسی",
      accessLevelDescription: "مجوزها از ربات تلگرام دریافت می‌شوند.", serverConnection: "اتصال سرور",
      serverConnectionDescription: "وضعیت پلیر، وب‌سوکت و هسته کلاب‌دک.",
      settingsBotNote: "دستورات ربات، ارسال رسانه و مدیریت دسترسی همچنان در گفت‌وگوی تلگرام با ربات در دسترس هستند.",
      home: "خانه", onlineMediaShort: "آنلاین", noServer: "سرور قطع است", connected: "متصل", connectedWs: "متصل · WS",
      listener: "شنونده", admin: "مدیر", dj: "دی‌جی", playing: "در حال پخش", paused: "متوقف موقت",
      serverOffline: "قطع", noTrack: "موردی در حال پخش نیست", currentTrack: "آهنگ فعلی",
      formatOnline: "پخش آنلاین", localFile: "فایل محلی", play: "پخش", pause: "مکث",
      remove: "حذف", moveUp: "انتقال به بالا", moveDown: "انتقال به پایین", added: "به صف مشترک اضافه شد.",
      addedArchive: "اضافه شد و در آرشیو شخصی ذخیره شد.", working: "در حال دریافت اطلاعات رسانه…",
      emptyArchive: "آرشیو شما خالی است.", openLink: "باز کردن لینک", clearQueueConfirm: "صف مشترک پاک شود؟",
      onlyAdminCanClear: "فقط مدیر می‌تواند صف را پاک کند.", requestFailed: "انجام درخواست ممکن نشد.",
      telegramOnly: "برای اتصال امن، این صفحه را از ربات تلگرام Clubdeck باز کنید.",
      authExpired: "مجوز تلگرام وجود ندارد یا منقضی شده است. مینی‌اپ را از ربات دوباره باز کنید.",
      readOnly: "دسترسی شنونده فقط برای مشاهده است.", volumeSet: "بلندی صدا تغییر کرد.",
      noSupportedSearch: "جستجو فقط برای یوتیوب فعال است.", current: "در حال پخش",
      noUrl: "لطفاً لینک معتبر وارد کنید.", noQuery: "عبارت جستجو را وارد کنید.",
      noLibrary: "فایل صوتی محلی موجود نیست.", platformYouTube: "یوتیوب",
      platformInstagram: "اینستاگرام", platformX: "ایکس", searchAdded: "نتیجه جستجو به صف اضافه شد.",
      clubhouse: "کلاب‌هاوس", clubhouseDescription: "وضعیت زنده کلاب‌هاوس، اتاق‌های هالوی و فرایند ورود.",
      clubhouseCoreStatus: "وضعیت هسته و نشست", cdpBridge: "پل CDP", roomPresence: "وضعیت اتاق",
      hallwayCountLabel: "اتاق‌های هالوی", writeModeLabel: "تغییر اتاق", liveHallwayRooms: "اتاق‌های زنده هالوی",
      refreshRooms: "↻ بروزرسانی", hallwayEmpty: "در حال حاضر اتاقی در هالوی دیده نمی‌شود.",
      cdpOnline: "متصل", cdpOffline: "قطع", writeReadOnly: "فقط خواندنی", writeEnabled: "فعال",
      speakersShort: "گوینده", listenersShort: "شنونده",
      clubhouseRoomUrl: "لینک اتاق کلاب‌هاوس", openInClubdeck: "باز کردن اتاق در Clubdeck",
      startRoomWorkflow: "ورود به اتاق + درخواست استیج", roomWorkflowStatus: "وضعیت فرایند ورود",
      clubhouseIdle: "برای شروع، لینک اتاق را وارد کنید.", cancelRoomWorkflow: "لغو فرایند",
      clubhouseSupportNote: "برنامه وارد اتاق می‌شود، درخواست استیج می‌دهد، منتظر تأیید مدیر می‌ماند، دعوت را می‌پذیرد و فقط پس از تأیید حضور روی استیج میکروفون را باز می‌کند. محدودیت اتاق خصوصی یا تأیید مدیر دور زده نمی‌شود.",
      clubhouseOpened: "فرایند ورود به اتاق در Clubdeck آغاز شد.", workflowRunning: "در حال اجرا", workflowIdle: "آماده"
    }
  };

  let language = localStorage.getItem("clubdeck-language") || "en";
  let state = null;
  let toastTimer = null;
  let isSeeking = false;
  let requestBusy = false;
  let ws = null;
  let wsConnected = false;
  let wsReconnectTimer = null;

  const $ = (selector, root = document) => root.querySelector(selector);
  const $$ = (selector, root = document) => Array.from(root.querySelectorAll(selector));
  const tr = key => translations[language]?.[key] || translations.en[key] || key;

  function setLanguage(next) {
    language = next === "fa" ? "fa" : "en";
    localStorage.setItem("clubdeck-language", language);
    document.documentElement.lang = language;
    document.documentElement.dir = language === "fa" ? "rtl" : "ltr";
    $("#languageSelect").value = language;
    $$("[data-i18n]").forEach(node => {
      const value = tr(node.dataset.i18n);
      if (value) node.textContent = value;
    });
    if (state) renderState(state);
  }

  function showToast(message) {
    const toast = $("#toast");
    toast.textContent = message;
    toast.classList.add("show");
    clearTimeout(toastTimer);
    toastTimer = setTimeout(() => toast.classList.remove("show"), 2600);
  }

  function showPage(page) {
    const target = document.getElementById(`page-${page}`);
    if (!target) return;
    $$(".page").forEach(node => node.classList.toggle("active", node === target));
    $$(".nav-item").forEach(node => node.classList.toggle("active", node.dataset.page === page));
    if (page === "online" || page === "queue" || page === "library") refreshState();
  }

  function formatTime(totalSeconds) {
    const seconds = Math.max(0, Math.floor(totalSeconds || 0));
    const minutes = Math.floor(seconds / 60);
    const remainder = seconds % 60;
    return `${String(minutes).padStart(2, "0")}:${String(remainder).padStart(2, "0")}`;
  }

  function setRangeProgress(input, value) {
    input.style.setProperty("--range-progress", `${Math.round(Math.max(0, Math.min(1, value)) * 100)}%`);
  }

  async function api(path, body) {
    if (!initData) throw new Error(tr("telegramOnly"));
    const options = {
      method: body ? "POST" : "GET",
      headers: { "X-Telegram-Init-Data": initData }
    };
    if (body) {
      options.headers["Content-Type"] = "application/json";
      options.body = JSON.stringify(body);
    }
    const response = await fetch(path, options);
    let data = null;
    try { data = await response.json(); } catch (_) {}
    if (response.status === 401) throw new Error(tr("authExpired"));
    if (!response.ok) throw new Error(data?.detail || data?.error || data?.title || tr("requestFailed"));
    return data;
  }

  async function refreshState() {
    if (requestBusy || !initData) return;
    try {
      const nextState = await api("/api/v1/state");
      renderState(nextState);
    } catch (error) {
      setConnection(false);
      if (error.message === tr("authExpired")) showToast(error.message);
    }
  }

  async function sendAction(action, extra = {}) {
    if (!state) {
      showToast(tr("requestFailed"));
      return false;
    }
    if (action !== "clubhouseRefresh" && state.role === "Listener") {
      showToast(tr("readOnly"));
      return false;
    }
    if (requestBusy) return false;
    requestBusy = true;
    try {
      const nextState = await api("/api/v1/action", { action, ...extra });
      renderState(nextState);
      return true;
    } catch (error) {
      showToast(error.message || tr("requestFailed"));
      return false;
    } finally {
      requestBusy = false;
    }
  }

  function connectWebSocket() {
    if (!initData) return;
    if (ws && (ws.readyState === WebSocket.OPEN || ws.readyState === WebSocket.CONNECTING)) return;

    clearTimeout(wsReconnectTimer);
    const proto = window.location.protocol === "https:" ? "wss:" : "ws:";
    const socket = new WebSocket(`${proto}//${window.location.host}/ws`);
    ws = socket;

    socket.addEventListener("open", () => {
      socket.send(JSON.stringify({ type: "auth", initData }));
      socket.send(JSON.stringify({ type: "subscribe", topics: ["state", "room"] }));
    });

    socket.addEventListener("message", event => {
      let frame;
      try { frame = JSON.parse(event.data); } catch (_) { return; }

      if (frame.type === "auth.ok") {
        wsConnected = true;
        if (state) setConnection(!!state.serverOnline);
        return;
      }

      if (frame.type === "state") {
        const snap = frame.payload || frame.data;
        if (snap && state && !requestBusy) {
          applyWebSocketSnapshot(snap);
        }
        return;
      }

      if (frame.type === "room.status" && frame.payload && state?.clubhouse) {
        state = {
          ...state,
          clubhouse: {
            ...state.clubhouse,
            roomPresence: frame.payload.presence || state.clubhouse.roomPresence,
            inRoom: !!frame.payload.inRoom,
            activeRoomTitle: frame.payload.roomTitle ?? state.clubhouse.activeRoomTitle,
            activeClubName: frame.payload.clubName ?? state.clubhouse.activeClubName,
            onStage: !!frame.payload.onStage,
            connectionHealth: frame.payload.connectionHealth || state.clubhouse.connectionHealth
          }
        };
        renderState(state);
      }
    });

    const handleClose = () => {
      if (ws === socket) ws = null;
      wsConnected = false;
      if (state) setConnection(!!state.serverOnline);
      clearTimeout(wsReconnectTimer);
      wsReconnectTimer = setTimeout(() => {
        if (!document.hidden) connectWebSocket();
      }, 4000);
    };

    socket.addEventListener("close", handleClose);
    socket.addEventListener("error", () => {
      try { socket.close(); } catch (_) {}
    });
  }

  function applyWebSocketSnapshot(snap) {
    if (!state) return;
    const merged = {
      ...state,
      serverOnline: true,
      isPlaying: typeof snap.isPlaying === "boolean" ? snap.isPlaying : state.isPlaying,
      isMuted: typeof snap.isMuted === "boolean" ? snap.isMuted : !!state.isMuted,
      currentTitle: snap.currentTitle ?? snap.nowPlaying ?? state.currentTitle,
      currentSubtitle: snap.currentSubtitle ?? snap.subtitle ?? state.currentSubtitle,
      position: typeof snap.position === "number" ? snap.position : state.position,
      currentTimeSeconds: typeof snap.currentTimeSeconds === "number" ? snap.currentTimeSeconds : state.currentTimeSeconds,
      durationSeconds: typeof snap.durationSeconds === "number" ? snap.durationSeconds : state.durationSeconds,
      volume: typeof snap.volume === "number" ? snap.volume : state.volume,
      selectedAudioSink: snap.outputDevice ?? state.selectedAudioSink,
      queueIndex: typeof snap.queueIndex === "number" ? snap.queueIndex : state.queueIndex,
      queue: Array.isArray(snap.queue) ? snap.queue : state.queue,
      library: state.role === "Listener" ? [] : (Array.isArray(snap.library) ? snap.library : state.library),
      clubhouse: snap.clubhouse || state.clubhouse,
      clubhouseWorkflowRunning: typeof snap.clubhouseWorkflowRunning === "boolean" ? snap.clubhouseWorkflowRunning : state.clubhouseWorkflowRunning,
      clubhouseWorkflowStatus: typeof snap.clubhouseWorkflowStatus === "string" ? snap.clubhouseWorkflowStatus : state.clubhouseWorkflowStatus
    };
    renderState(merged);
  }

  function setConnection(online) {
    const pill = $("#connectionPill");
    pill.classList.toggle("online", !!online);
    const labelKey = !online ? "noServer" : (wsConnected ? "connectedWs" : "connected");
    $("#connectionLabel").textContent = tr(labelKey);
    $("#settingsConnection").textContent = !online ? tr("serverOffline") : tr(labelKey);
    const rtBadge = $("#realtimeBadge");
    if (rtBadge) rtBadge.textContent = wsConnected ? tr("liveWsSession") : tr("liveSession");
  }

  function localizeWorkflowStatus(status) {
    if (language !== "fa") return status;
    const exact = {
      "Idle": "آماده",
      "Starting room-link workflow…": "در حال آغاز فرایند با لینک اتاق…",
      "Opening the supplied room link in Clubdeck…": "در حال باز کردن لینک اتاق در Clubdeck…",
      "Finding the room and joining…": "در حال پیدا کردن اتاق و ورود…",
      "Join selected. Waiting for Clubhouse to finish opening the room…": "ورود انتخاب شد؛ منتظر باز شدن کامل اتاق هستیم…",
      "In the room. Sending a stage request…": "وارد اتاق شدیم؛ درخواست حضور روی استیج ارسال می‌شود…",
      "Stage request sent. Waiting for the room moderator to accept…": "درخواست استیج ارسال شد؛ منتظر تأیید مدیر اتاق هستیم…",
      "The moderator's stage invitation was accepted. Confirming speaker access…": "دعوت مدیر پذیرفته شد؛ در حال تأیید دسترسی سخنران…",
      "Moderator invitation accepted. Verifying stage access…": "دعوت مدیر پذیرفته شد؛ در حال بررسی حضور روی استیج…",
      "You are on stage. Checking microphone state…": "روی استیج هستید؛ وضعیت میکروفون بررسی می‌شود…",
      "Completed: on stage and microphone unmuted.": "انجام شد: روی استیج هستید و میکروفون باز است.",
      "Completed: on stage; microphone was already unmuted.": "انجام شد: روی استیج هستید و میکروفون از قبل باز بود.",
      "On stage, but the microphone control could not be verified. It was not toggled blindly; check the Clubdeck mic button.": "روی استیج هستید، اما وضعیت کنترل میکروفون تأیید نشد؛ برای جلوگیری از تغییر اشتباه، میکروفون خودکار تغییر نکرد. دکمه میکروفون Clubdeck را بررسی کنید.",
      "Cancelled by user.": "فرایند به درخواست شما لغو شد."
    };
    if (exact[status]) return exact[status];
    if (status.startsWith("Stopped: ")) return "فرایند متوقف شد: " + status.slice(8);
    return status;
  }

  function roleName(role) {
    if (role === "Admin") return tr("admin");
    if (role === "Dj") return tr("dj");
    return tr("listener");
  }

  function applyPermissionState() {
    const controller = state && state.role !== "Listener";
    $$("[data-action]").forEach(button => {
      const action = button.dataset.action;
      if (action === "queueClear") {
        button.classList.toggle("hidden", state?.role !== "Admin");
      } else {
        button.disabled = !controller;
      }
    });
    const writesAllowed = controller && !!state?.clubhouse?.writeOperationsEnabled;
    ["youtubeSearchForm", "youtubeLinkForm", "instagramLinkForm", "xLinkForm"].forEach(id => {
      const form = document.getElementById(id);
      if (form) $$("input, button", form).forEach(control => control.disabled = !controller);
    });
    const chForm = document.getElementById("clubhouseRoomForm");
    if (chForm) $$("input, button", chForm).forEach(control => control.disabled = !writesAllowed);
  }

  function renderState(nextState) {
    state = nextState;
    setConnection(!!state.serverOnline);
    const title = state.currentTitle || tr("noTrack");
    const subtitle = state.currentSubtitle || "—";
    $("#homeTrackTitle").textContent = title;
    $("#playerTrackTitle").textContent = title;
    $("#homeTrackSubtitle").textContent = subtitle;
    $("#playerTrackSubtitle").textContent = subtitle;

    const playIcon = state.isPlaying ? "Ⅱ" : "▶";
    $("#homePlayIcon").textContent = playIcon;
    $("#playerPlayIcon").textContent = playIcon;
    $("#homeCurrentTime").textContent = formatTime(state.currentTimeSeconds);
    $("#playerCurrentTime").textContent = formatTime(state.currentTimeSeconds);
    $("#homeDuration").textContent = formatTime(state.durationSeconds);
    $("#playerDuration").textContent = formatTime(state.durationSeconds);

    const muted = !!state.isMuted;
    const muteGlyph = muted ? "🔇" : "◖";
    if ($("#homeMuteIcon")) $("#homeMuteIcon").textContent = muteGlyph;
    if ($("#playerMuteIcon")) $("#playerMuteIcon").textContent = muteGlyph;
    if ($("#homeMuteButton")) $("#homeMuteButton").classList.toggle("is-muted", muted);
    if ($("#playerMuteButton")) $("#playerMuteButton").classList.toggle("is-muted", muted);

    if (!isSeeking) {
      ["homeSeek", "playerSeek"].forEach(id => {
        const input = document.getElementById(id);
        input.value = state.position || 0;
        setRangeProgress(input, state.position || 0);
      });
    }

    ["homeVolume", "playerVolume"].forEach(id => {
      const input = document.getElementById(id);
      input.value = state.volume;
      setRangeProgress(input, state.volume / 100);
    });
    $("#homeVolumeValue").textContent = `${state.volume}%`;
    $("#playerVolumeValue").textContent = `${state.volume}%`;

    const sinkNote = $("#audioSinkNote");
    if (sinkNote) {
      sinkNote.textContent = state.selectedAudioSink
        ? `${tr("playbackServerNote")} (${state.selectedAudioSink})`
        : tr("playbackServerNote");
    }

    $("#queueTotal").textContent = state.queue.length;
    $("#queueCount").textContent = state.queue.length;
    $("#libraryTotal").textContent = state.library.length;
    $("#libraryCount").textContent = state.library.length;
    $("#archiveCount").textContent = state.archive.length;
    $("#roleLabel").textContent = roleName(state.role);

    const workflowStatus = state.clubhouseWorkflowStatus || tr("clubhouseIdle");
    $("#clubhouseWorkflowStatus").textContent = localizeWorkflowStatus(workflowStatus);
    $("#clubhouseWorkflowBadge").textContent = state.clubhouseWorkflowRunning ? tr("workflowRunning") : tr("workflowIdle");
    $("#clubhouseCancelButton").disabled = state.role === "Listener" || !state.clubhouseWorkflowRunning;

    renderClubhouseCore();
    renderQueue();
    renderLibrary();
    renderArchive();
    applyPermissionState();
  }

  function renderClubhouseCore() {
    const ch = state?.clubhouse;
    if (!ch || !$("#clubhouseAuthBadge")) return;

    $("#clubhouseAuthBadge").textContent = ch.authState || "Unknown";
    $("#clubhouseCdpStatus").textContent = ch.cdpReachable ? tr("cdpOnline") : tr("cdpOffline");
    $("#clubhousePresenceStatus").textContent = ch.inRoom
      ? `${ch.activeRoomTitle || ch.roomPresence}`
      : (ch.roomPresence || "—");
    $("#clubhouseHallwayCount").textContent = String(ch.hallwayRoomCount ?? 0);
    $("#clubhouseWriteMode").textContent = ch.writeOperationsEnabled ? tr("writeEnabled") : tr("writeReadOnly");

    const list = $("#clubhouseHallwayList");
    list.replaceChildren();
    const rooms = Array.isArray(ch.hallwayRooms) ? ch.hallwayRooms : [];
    if (!rooms.length) {
      list.className = "media-list empty-state";
      list.textContent = tr("hallwayEmpty");
      return;
    }

    list.className = "media-list";
    rooms.forEach((room, idx) => {
      const row = document.createElement("div");
      row.className = `media-row${room.isJoined ? " is-current" : ""}`;
      const badge = createText("div", "media-index", room.isJoined ? "◉" : String(idx + 1));
      const details = createText("div", "media-details", "");
      details.append(createText("strong", "", room.title || "(Untitled room)"));
      const clubLabel = room.club ? `${room.club} · ` : "";
      details.append(createText("span", "", `${clubLabel}${room.speakerCount} ${tr("speakersShort")} / ${room.listenerCount} ${tr("listenersShort")}`));
      row.append(badge, details);
      list.append(row);
    });
  }

  function createText(tag, className, text) {
    const node = document.createElement(tag);
    if (className) node.className = className;
    node.textContent = text;
    return node;
  }

  function renderQueue() {
    const list = $("#queueList");
    list.replaceChildren();
    if (!state?.queue?.length) {
      list.className = "media-list empty-state";
      list.textContent = tr("queueEmpty");
      return;
    }
    list.className = "media-list";
    state.queue.forEach((track, index) => {
      const row = document.createElement("div");
      row.className = `media-row${track.isCurrent ? " is-current" : ""}`;
      const number = createText("div", "media-index", track.isCurrent ? "▶" : track.isVideo ? "🎬" : String(index + 1));
      const details = createText("div", "media-details", "");
      details.append(createText("strong", "", track.title));
      details.append(createText("span", "", `${track.format}${track.isCurrent ? ` · ${tr("current")}` : ""}`));

      const actions = document.createElement("div");
      actions.className = "row-actions";
      actions.append(actionButton("▶", "queuePlay", { index }, tr("play")));
      actions.append(actionButton("↑", "queueMove", { fromIndex: index, toIndex: Math.max(0, index - 1) }, tr("moveUp"), index === 0));
      actions.append(actionButton("↓", "queueMove", { fromIndex: index, toIndex: Math.min(state.queue.length - 1, index + 1) }, tr("moveDown"), index === state.queue.length - 1));
      actions.append(actionButton("×", "queueRemove", { index }, tr("remove"), false, "remove"));
      row.append(number, details, actions);
      list.append(row);
    });
  }

  function renderLibrary() {
    const list = $("#libraryList");
    list.replaceChildren();
    if (state?.role === "Listener") {
      list.className = "media-list empty-state";
      list.textContent = tr("libraryRestricted");
      return;
    }
    if (!state?.library?.length) {
      list.className = "media-list empty-state";
      list.textContent = tr("libraryEmpty");
      return;
    }
    list.className = "media-list";
    state.library.forEach(track => {
      const row = document.createElement("div");
      row.className = `media-row${track.isCurrent ? " is-current" : ""}`;
      row.append(createText("div", "media-index", track.isCurrent ? "▶" : track.isVideo ? "🎬" : "♫"));
      const details = createText("div", "media-details", "");
      details.append(createText("strong", "", track.title));
      details.append(createText("span", "", track.format));
      const actions = document.createElement("div");
      actions.className = "row-actions";
      actions.append(actionButton("▶", "libraryPlay", { index: track.index, source: track.source }, tr("play")));
      row.append(details, actions);
      list.append(row);
    });
  }

  function renderArchive() {
    const list = $("#archiveList");
    list.replaceChildren();
    if (!state?.archive?.length) {
      list.className = "media-list empty-state";
      list.textContent = tr("archiveEmpty");
      return;
    }
    list.className = "media-list";
    state.archive.forEach(item => {
      const row = document.createElement("div");
      row.className = "media-row";
      const platformMark = item.platform === "Instagram" ? "◎" : item.platform === "X" ? "𝕏" : "▶";
      const platform = createText("div", "media-index", platformMark);
      const details = createText("div", "media-details", "");
      details.append(createText("strong", "", item.title));
      details.append(createText("span", "", `${item.platform} · ${new Date(item.addedAtUtc).toLocaleDateString(language === "fa" ? "fa-IR" : "en-US")}`));
      const open = document.createElement("button");
      open.className = "small-action primary";
      open.type = "button";
      open.textContent = "↗";
      open.title = tr("openLink");
      open.addEventListener("click", () => {
        if (tg?.openLink) tg.openLink(item.url);
        else window.open(item.url, "_blank", "noopener");
      });
      row.append(platform, details, open);
      list.append(row);
    });
  }

  function actionButton(label, action, payload, title, disabled = false, style = "primary") {
    const button = createText("button", `small-action ${style}`, label);
    button.type = "button";
    button.title = title;
    button.disabled = disabled || state?.role === "Listener";
    button.addEventListener("click", () => sendAction(action, payload));
    return button;
  }

  async function submitOnline(action, payload, clearInputId, successText) {
    if (state?.role === "Listener") {
      showToast(tr("readOnly"));
      return;
    }
    if (requestBusy) return;
    requestBusy = true;
    showToast(tr("working"));
    try {
      const nextState = await api("/api/v1/action", { action, ...payload });
      renderState(nextState);
      if (clearInputId) document.getElementById(clearInputId).value = "";
      showToast(successText);
    } catch (error) {
      showToast(error.message || tr("requestFailed"));
    } finally {
      requestBusy = false;
    }
  }

  document.addEventListener("click", event => {
    const pageButton = event.target.closest("[data-page]");
    if (pageButton) {
      showPage(pageButton.dataset.page);
      return;
    }

    const actionButtonElement = event.target.closest("[data-action]");
    if (actionButtonElement && !actionButtonElement.disabled) {
      const action = actionButtonElement.dataset.action;
      if (action === "toggle") {
        sendAction(state?.isPlaying ? "pause" : "play");
      } else if (action === "queueClear") {
        if (window.confirm(tr("clearQueueConfirm"))) sendAction(action);
      } else {
        sendAction(action);
      }
    }
  });

  $$("[data-platform]").forEach(button => {
    button.addEventListener("click", () => {
      const selectedPlatform = button.dataset.platform;
      $$("[data-platform]").forEach(item => item.classList.toggle("active", item === button));
      $$(".platform-panel").forEach(panel => panel.classList.toggle("active", panel.id === `${selectedPlatform}Panel`));
      if (selectedPlatform === "clubhouse") sendAction("clubhouseRefresh");
    });
  });

  $("#clubhouseRefreshButton")?.addEventListener("click", () => {
    sendAction("clubhouseRefresh");
  });

  ["homeSeek", "playerSeek"].forEach(id => {
    const input = document.getElementById(id);
    input.addEventListener("pointerdown", () => { isSeeking = true; });
    input.addEventListener("input", () => {
      setRangeProgress(input, Number(input.value));
      const counterpart = id === "homeSeek" ? $("#playerSeek") : $("#homeSeek");
      counterpart.value = input.value;
      setRangeProgress(counterpart, Number(input.value));
    });
    input.addEventListener("change", async () => {
      const value = Number(input.value);
      isSeeking = false;
      await sendAction("seek", { position: value });
    });
  });

  ["homeVolume", "playerVolume"].forEach(id => {
    const input = document.getElementById(id);
    input.addEventListener("input", () => {
      const value = Number(input.value);
      setRangeProgress(input, value / 100);
      $("#homeVolume").value = value;
      $("#playerVolume").value = value;
      $("#homeVolumeValue").textContent = `${value}%`;
      $("#playerVolumeValue").textContent = `${value}%`;
    });
    input.addEventListener("change", () => sendAction("volume", { volume: Number(input.value) }));
  });

  $("#youtubeSearchForm").addEventListener("submit", event => {
    event.preventDefault();
    const query = $("#youtubeSearch").value.trim();
    if (!query) return showToast(tr("noQuery"));
    submitOnline("onlineSearch", { query }, "youtubeSearch", tr("searchAdded"));
  });
  $("#youtubeLinkForm").addEventListener("submit", event => {
    event.preventDefault();
    const url = $("#youtubeUrl").value.trim();
    if (!url) return showToast(tr("noUrl"));
    submitOnline("onlineAdd", { url }, "youtubeUrl", tr("addedArchive"));
  });
  $("#instagramLinkForm").addEventListener("submit", event => {
    event.preventDefault();
    const url = $("#instagramUrl").value.trim();
    if (!url) return showToast(tr("noUrl"));
    submitOnline("onlineAdd", { url }, "instagramUrl", tr("addedArchive"));
  });
  $("#xLinkForm").addEventListener("submit", event => {
    event.preventDefault();
    const url = $("#xUrl").value.trim();
    if (!url) return showToast(tr("noUrl"));
    submitOnline("onlineAdd", { url }, "xUrl", tr("addedArchive"));
  });

  $("#clubhouseRoomForm").addEventListener("submit", async event => {
    event.preventDefault();
    const url = $("#clubhouseUrl").value.trim();
    if (!url) return showToast(tr("noUrl"));
    const succeeded = await sendAction("clubhouseOpen", { url });
    if (succeeded) {
      $("#clubhouseUrl").value = "";
      showToast(tr("clubhouseOpened"));
    }
  });
  $("#clubhouseCancelButton").addEventListener("click", async () => {
    await sendAction("clubhouseCancel");
  });

  $("#languageSelect").addEventListener("change", event => setLanguage(event.target.value));
  setLanguage(language);
  if (!initData) {
    setConnection(false);
    showToast(tr("telegramOnly"));
  } else {
    refreshState();
    connectWebSocket();
  }

  // When WebSocket is connected, use a slow 15s safety heartbeat instead of 2.2s HTTP polling
  setInterval(() => {
    if (!document.hidden && !wsConnected) refreshState();
  }, 2500);
  setInterval(() => {
    if (!document.hidden && wsConnected) refreshState();
  }, 15000);

  document.addEventListener("visibilitychange", () => {
    if (!document.hidden) {
      refreshState();
      connectWebSocket();
    }
  });
})();
