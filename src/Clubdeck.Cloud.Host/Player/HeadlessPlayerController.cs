using System.Collections.Concurrent;
using Clubdeck.Cloud.Host.Configuration;
using Clubdeck.Cloud.Host.Logging;
using Clubdeck.Linux.Core.Cdp;
using Clubdeck.Linux.Core.Cdp.Models;
using Clubdeck.Linux.Core.Rooms;
using Clubdeck.Linux.Core.Rooms.Models;
using ClubdeckMediaPlayer.Models;
using ClubdeckMediaPlayer.Services;

namespace Clubdeck.Cloud.Host.Player;

/// <summary>Safe, secret-free snapshot of the controller's live audio output state.</summary>
public sealed record AudioDiagnosticsSnapshot(
    string State,
    string? SelectedSink,
    string? PreferredSink,
    bool SinkAvailable,
    int OutputDeviceCount,
    bool EngineInitialized,
    string EngineName,
    bool EngineHealthy,
    bool AudioOutputInitialized,
    bool IsPlaying,
    bool PlaybackIntentPlaying,
    bool ResumePending,
    string? LastError,
    int RecoveryAttempts,
    int ReconnectCount,
    long Generation,
    long ReadyGeneration,
    long LastRecoveredGeneration);

/// <summary>
/// GUI-independent Media Player, Queue, Mini App, and Telegram Bot controller.
/// Preserves Windows v0.9.4 media & Mini App behavior without WPF or Avalonia dependencies,
/// while keeping room-changing operations disabled.
/// </summary>
public sealed class HeadlessPlayerController : IAsyncDisposable, IDisposable
{
    private const string AudioStateNotInitialized = "not_initialized";
    private const string AudioStateReady = "ready";
    private const string AudioStateInvalidated = "invalidated";
    private const string AudioStateSinkUnavailable = "sink_unavailable";
    private const string AudioStateEngineInitFailed = "engine_init_failed";
    private const string AudioStateEnumerationFailed = "enumeration_failed";
    private const string AudioStateRecoveryFailed = "recovery_failed";

    private readonly CloudHostOptions _options;
    private readonly Func<IMediaPlaybackEngine> _engineFactory;
    private IMediaPlaybackEngine? _engine;
    private readonly bool _ownsEngine;
    private readonly object _audioLock = new();
    private string _audioState = AudioStateNotInitialized;
    private string? _audioSelectedSink;
    private string? _audioLastError;
    private bool _audioSinkAvailable;
    private int _audioOutputDeviceCount;
    private int _audioRecoveryAttempts;
    private int _audioReconnectCount;
    private long _audioGeneration;
    private long _audioReadyGeneration = -1;
    private long _audioLastRecoveredGeneration = -1;
    private int _playbackIntentPlaying;
    private int _audioResumePending;
    private readonly IOnlineMediaResolver _online;
    private readonly IRoomManager _roomManager;
    private readonly ClubdeckCdpAdapter? _cdpAdapter;
    private readonly string _usersSettingsFile;
    private readonly string _archiveFile;
    private readonly string _clubSettingsFile;
    private readonly string _pingSettingsFile;
    private readonly TelegramBotSettings _botSettings;
    private readonly ClubWatchSettings _clubSettings;
    private readonly ClubPingSettings _pingSettings;
    private readonly ClubWatcherService _clubWatcher;
    private readonly ConcurrentDictionary<long, string> _telegramPendingInput = new();
    private readonly Dictionary<long, List<MiniAppArchiveEntry>> _archives = new();
    private readonly PlaybackAdvanceGuard _advanceGuard = new();
    private readonly object _sync = new();
    private RoomCommandService? _roomCommands;
    private string? _telegramWebhookUrl;
    private string? _telegramWebhookSecret;
    private string _telegramWebhookPath = "/telegram/webhook";

    private readonly List<Track> _queue = new();
    private readonly List<Track> _localAudio = new();

    private TelegramBotService? _botService;
    private string? _activeBotToken;
    private int _queueIndex = -1;
    private int _localIndex = -1;
    private bool _localPlaying;
    private string _nowTitle = "Nothing playing";
    private string _nowSubtitle = "Queue is empty";
    private string _statusMessage = "Ready (headless read-only room mode).";
    private string _botStatus = "Stopped";
    private bool _botRunning;
    private DateTime _lastLocalDirWriteUtc = DateTime.MinValue;
    private int _lastLocalFileCount = -1;
    private DateTime _lastCoreRefreshUtc = DateTime.MinValue;
    private CloudMiniAppClubhouseDto _cachedClubhouse;
    private bool _disposed;

    public event Action? StateChanged;

    public IMediaPlaybackEngine Engine => EnsureEngineInitialized();
    public bool IsBotRunning => Volatile.Read(ref _botRunning);
    public string BotStatus => Volatile.Read(ref _botStatus);
    /// <summary>True only when both the room manager and Cloud Host options explicitly enable writes.</summary>
    public bool RoomWritesEnabled => _roomManager.IsWriteEnabled && _options.EnableRoomWrites;
    public bool IsRoomWorkflowRunning => _clubWatcher.IsRoomWorkflowRunning;
    public string RoomWorkflowStatus => _clubWatcher.RoomWorkflowStatus;
    public bool IsClubWatching => _clubWatcher.IsRunning;
    public bool IsPingMonitorRunning => _clubWatcher.IsPingMonitorRunning;
    public string PingMonitorStatus => _clubWatcher.PingMonitorStatus;
    public string? TelegramWebhookUrl => _telegramWebhookUrl;
    public string TelegramWebhookPath => _telegramWebhookPath;
    public bool IsTelegramWebhookConfigured => !string.IsNullOrWhiteSpace(_telegramWebhookUrl);
    public string StatusMessage
    {
        get { lock (_sync) return _statusMessage; }
    }

    public HeadlessPlayerController(
        CloudHostOptions options,
        IRoomManager roomManager,
        IMediaPlaybackEngine? engine = null,
        OnlineMediaService? onlineService = null,
        ClubdeckCdpAdapter? cdpAdapter = null,
        bool deferDefaultEngineInit = false,
        IOnlineMediaResolver? onlineResolver = null,
        Func<IMediaPlaybackEngine>? engineFactory = null)
    {
        _options = options ?? throw new ArgumentNullException(nameof(options));
        _roomManager = roomManager ?? throw new ArgumentNullException(nameof(roomManager));
        _engineFactory = engineFactory ?? (() => new HeadlessVlcEngine());
        _cdpAdapter = cdpAdapter;
        _cachedClubhouse = new CloudMiniAppClubhouseDto(
            CdpReachable: false,
            AuthState: ClubdeckAuthState.Unknown.ToString(),
            RoomPresence: RoomPresenceState.Unknown.ToString(),
            InRoom: false,
            ActiveRoomTitle: null,
            ActiveClubName: null,
            OnStage: false,
            MicrophoneMuted: false,
            ConnectionHealth: RoomConnectionHealth.Healthy.ToString(),
            HallwayRoomCount: 0,
            WriteOperationsEnabled: _roomManager.IsWriteEnabled && _options.EnableRoomWrites,
            HallwayRooms: Array.Empty<CloudMiniAppHallwayRoomDto>());

        if (engine is null)
        {
            _ownsEngine = true;
            if (!deferDefaultEngineInit)
            {
                EnsureEngineInitialized();
            }
        }
        else
        {
            _ownsEngine = false;
            AttachEngine(engine);
        }

        _online = onlineResolver ?? new YtDlpOnlineMediaResolver(onlineService);
        _usersSettingsFile = Path.Combine(_options.PlayerDataDir, "telegram-users.json");
        _botSettings = LoadBotSettingsFrom(_usersSettingsFile);
        if (_options.TelegramAdminUserId > 0 && _botSettings.AdminUserId != _options.TelegramAdminUserId)
        {
            _botSettings.AdminUserId = _options.TelegramAdminUserId;
            SaveBotSettingsTo(_usersSettingsFile, _botSettings);
        }

        _archiveFile = Path.Combine(_options.PlayerDataDir, "mini-app-archive.json");
        LoadArchivesInto(_archiveFile, _archives);

        _clubSettingsFile = Path.Combine(_options.PlayerDataDir, "club-watch.json");
        _pingSettingsFile = Path.Combine(_options.PlayerDataDir, "club-ping-monitor.json");
        _clubSettings = LoadJsonOrDefault(_clubSettingsFile, () => new ClubWatchSettings());
        _pingSettings = LoadJsonOrDefault(_pingSettingsFile, () => new ClubPingSettings());
        _pingSettings.AllowedDisplayNames = (_pingSettings.AllowedDisplayNames ?? new List<string>())
            .Select(ClubPingSettings.NormalizeDisplayName)
            .Where(ClubPingSettings.IsValidDisplayName)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
        _pingSettings.PollIntervalMilliseconds = Math.Clamp(_pingSettings.PollIntervalMilliseconds, 500, 5000);

        _clubWatcher = new ClubWatcherService(_options.CdpPort);
        _clubWatcher.RoomStatusChanged += status => StateChanged?.Invoke();
        _clubWatcher.MonitorStatusChanged += status => StateChanged?.Invoke();
        _clubWatcher.PingObserved += _ => StateChanged?.Invoke();
        _clubWatcher.PingOutcomeReported += outcome => StateChanged?.Invoke();

        ReloadLocalAudioLibrary();
    }

    /// <summary>Configures Telegram webhook transport resolved by CloudHostApp before the bot starts.</summary>
    public void ConfigureTelegramWebhook(string? webhookUrl, string? webhookPath, string? webhookSecret)
    {
        _telegramWebhookUrl = string.IsNullOrWhiteSpace(webhookUrl) ? null : webhookUrl.Trim();
        _telegramWebhookPath = string.IsNullOrWhiteSpace(webhookPath)
            ? "/telegram/webhook"
            : (webhookPath.Trim().StartsWith('/') ? webhookPath.Trim() : "/" + webhookPath.Trim());
        if (_telegramWebhookPath.Length > 1) _telegramWebhookPath = _telegramWebhookPath.TrimEnd('/');
        _telegramWebhookSecret = string.IsNullOrWhiteSpace(webhookSecret) ? null : webhookSecret.Trim();
    }

    /// <summary>Constant-time validation of Telegram's X-Telegram-Bot-Api-Secret-Token header.</summary>
    public bool ValidateTelegramWebhookSecret(string? candidate)
    {
        var expected = _telegramWebhookSecret;
        if (string.IsNullOrEmpty(expected) || string.IsNullOrEmpty(candidate)) return false;
        var a = System.Text.Encoding.UTF8.GetBytes(expected);
        var b = System.Text.Encoding.UTF8.GetBytes(candidate);
        return System.Security.Cryptography.CryptographicOperations.FixedTimeEquals(a, b);
    }

    /// <summary>Processes one Telegram webhook update when the service is running in webhook mode.</summary>
    public async Task<bool> ProcessTelegramWebhookUpdateAsync(System.Text.Json.JsonElement update, CancellationToken ct = default)
    {
        if (_botService is null || !_botService.IsWebhookMode) return false;
        return await _botService.ProcessWebhookUpdateAsync(update, ct).ConfigureAwait(false);
    }

    public static bool ValidateTelegramWebhookUpdateShape(System.Text.Json.JsonElement update) =>
        TelegramBotService.ValidateWebhookUpdateShape(update);

    public IMediaPlaybackEngine EnsureEngineInitialized()
    {
        var existing = Volatile.Read(ref _engine);
        if (existing is not null) return existing;

        lock (_sync)
        {
            if (_engine is not null) return _engine;
            var created = _engineFactory();
            AttachEngine(created);
            return created;
        }
    }

    private void AttachEngine(IMediaPlaybackEngine eng)
    {
        _engine = eng;
        eng.PlaybackEnded += (_, _) => OnPlaybackEnded();
        eng.PlaybackStateChanged += (_, _) => StateChanged?.Invoke();
        eng.PlaybackFailed += (_, err) =>
        {
            lock (_sync) { _statusMessage = "Playback error: " + err; }
            StateChanged?.Invoke();
        };
    }

    public TelegramRole? GetUserRole(long userId)
    {
        lock (_sync) return _botSettings.GetRole(userId);
    }

    public void SetUserRole(long userId, TelegramRole? role)
    {
        lock (_sync)
        {
            if (role is null) _botSettings.Users.Remove(userId);
            else _botSettings.Users[userId] = role.Value;
            SaveBotSettingsTo(_usersSettingsFile, _botSettings);
        }
    }

    public (string WsRole, string AppRole, long UserId)? AuthenticateWebSocketInitData(string? initData)
    {
        var identity = ValidateMiniAppInitData(initData);
        if (identity is null) return null;
        var role = _botSettings.GetRole(identity.UserId);
        if (role is null) return null;
        var wsRole = role.Value switch
        {
            TelegramRole.Admin => "admin",
            TelegramRole.Dj => "dj",
            _ => "viewer"
        };
        return (wsRole, role.Value.ToString(), identity.UserId);
    }

    public string? SelectPreferredOutputDevice()
    {
        var devices = Engine.GetOutputDevices();
        if (devices.Count == 0) return null;

        var preferred = devices.FirstOrDefault(d =>
            d.DeviceIdentifier.Contains(_options.PreferredAudioSinkName, StringComparison.OrdinalIgnoreCase) ||
            d.Name.Contains(_options.PreferredAudioSinkName, StringComparison.OrdinalIgnoreCase) ||
            d.Name.Contains("ClubdeckPlayer", StringComparison.OrdinalIgnoreCase));

        if (preferred is not null)
        {
            Engine.SetOutputDevice(preferred.DeviceIdentifier);
            lock (_sync)
            {
                _statusMessage = $"Audio routed to virtual sink '{preferred.Name}' ({preferred.DeviceIdentifier}).";
            }
            StateChanged?.Invoke();
            return preferred.DeviceIdentifier;
        }

        return null;
    }

    /// <summary>
    /// Reconnects the playback engine after the managed PulseAudio daemon was restarted.
    /// The old socket/sink selection belongs to the previous daemon instance, so playback is
    /// stopped, the stale selection cleared, and the preferred sink selected again.
    /// </summary>
    public string? ReinitializeAudioAfterPulseAudioRecovery()
    {
        IMediaPlaybackEngine engine;
        try
        {
            engine = Engine;
            engine.Stop();
        }
        catch
        {
            engine = Engine;
        }

        try { engine.ResetAudioOutputSelection(); } catch { }
        var selected = SelectPreferredOutputDevice();
        lock (_sync)
        {
            _statusMessage = selected is null
                ? "PulseAudio recovered; preferred audio sink is not available yet."
                : $"Audio backend reconnected to virtual sink '{selected}'.";
        }
        StateChanged?.Invoke();
        return selected;
    }

    public void ReloadLocalAudioLibrary()
    {
        var localDir = Path.Combine(_options.PlayerDataDir, "LocalAudio");
        Directory.CreateDirectory(localDir);

        var files = Directory.EnumerateFiles(localDir)
            .Where(MediaFormatCatalog.IsKnownMediaFile)
            .OrderBy(p => Path.GetFileName(p), StringComparer.OrdinalIgnoreCase)
            .ToList();

        var tracks = files
            .Select(p => new Track
            {
                Title = Path.GetFileNameWithoutExtension(p),
                FilePath = p,
                Kind = MediaFormatCatalog.DetectKind(p)
            })
            .ToList();

        var writeUtc = Directory.GetLastWriteTimeUtc(localDir);
        lock (_sync)
        {
            _localAudio.Clear();
            _localAudio.AddRange(tracks);
            _lastLocalDirWriteUtc = writeUtc;
            _lastLocalFileCount = files.Count;
        }
    }

    private void SyncLocalAudioLibraryIfChanged()
    {
        try
        {
            var localDir = Path.Combine(_options.PlayerDataDir, "LocalAudio");
            if (!Directory.Exists(localDir)) return;
            var writeUtc = Directory.GetLastWriteTimeUtc(localDir);
            var count = Directory.EnumerateFiles(localDir).Count(MediaFormatCatalog.IsKnownMediaFile);
            bool changed;
            lock (_sync)
            {
                changed = writeUtc != _lastLocalDirWriteUtc || count != _lastLocalFileCount;
            }
            if (changed) ReloadLocalAudioLibrary();
        }
        catch { }
    }

    public void UpdateCoreClubhouseSnapshot(
        bool cdpReachable,
        RoomDiscoverySnapshot? discovery,
        ActiveRoomState? activeRoom)
    {
        var writeEnabled = RoomWritesEnabled;
        var rooms = discovery?.HallwayRooms
            .Take(20)
            .Select(r => new CloudMiniAppHallwayRoomDto(
                r.Index, r.Club, r.Title, r.SpeakerCount, r.ListenerCount, r.IsJoined, r.CanJoin))
            .ToList() ?? (IReadOnlyList<CloudMiniAppHallwayRoomDto>)Array.Empty<CloudMiniAppHallwayRoomDto>();

        var auth = activeRoom?.AuthState ?? discovery?.AuthState ?? ClubdeckAuthState.Unknown;
        var dto = new CloudMiniAppClubhouseDto(
            CdpReachable: cdpReachable,
            AuthState: auth.ToString(),
            RoomPresence: (activeRoom?.Presence ?? RoomPresenceState.Unknown).ToString(),
            InRoom: activeRoom?.IsInRoom ?? false,
            ActiveRoomTitle: activeRoom?.RoomTitle,
            ActiveClubName: activeRoom?.ClubName,
            OnStage: activeRoom?.IsOnStage ?? false,
            MicrophoneMuted: activeRoom?.IsMicrophoneMuted ?? false,
            ConnectionHealth: (activeRoom?.Connection.Health ?? RoomConnectionHealth.Healthy).ToString(),
            HallwayRoomCount: discovery?.HallwayRoomCount ?? rooms.Count,
            WriteOperationsEnabled: writeEnabled,
            HallwayRooms: rooms);

        lock (_sync)
        {
            _cachedClubhouse = dto;
            _lastCoreRefreshUtc = DateTime.UtcNow;
        }
    }

    public async Task<CloudMiniAppClubhouseDto> RefreshCoreClubhouseSnapshotAsync(bool force = false, CancellationToken ct = default)
    {
        lock (_sync)
        {
            if (!force && (DateTime.UtcNow - _lastCoreRefreshUtc) < TimeSpan.FromSeconds(2.5))
            {
                return _cachedClubhouse;
            }
        }

        try
        {
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeoutCts.CancelAfter(TimeSpan.FromSeconds(2.5));

            var appStatus = _cdpAdapter is not null
                ? await _cdpAdapter.GetApplicationStatusAsync(timeoutCts.Token).ConfigureAwait(false)
                : null;
            var cdpReachable = appStatus?.IsReachable ?? false;

            if (cdpReachable || _cdpAdapter is null)
            {
                var discovery = await _roomManager.DiscoverRoomsAsync(timeoutCts.Token).ConfigureAwait(false);
                var active = await _roomManager.GetActiveRoomStateAsync(timeoutCts.Token).ConfigureAwait(false);
                UpdateCoreClubhouseSnapshot(cdpReachable: true, discovery, active);
            }
            else
            {
                UpdateCoreClubhouseSnapshot(cdpReachable: false, null, null);
            }
        }
        catch
        {
            // Preserve last known snapshot with CdpReachable=false if unreachable
            lock (_sync)
            {
                _cachedClubhouse = _cachedClubhouse with { CdpReachable = false };
                _lastCoreRefreshUtc = DateTime.UtcNow;
            }
        }

        lock (_sync) return _cachedClubhouse;
    }

    public Track EnqueueLocalFile(string filePath, string? customTitle = null)
    {
        if (!File.Exists(filePath))
            throw new FileNotFoundException("Media file not found.", filePath);

        var track = new Track
        {
            Title = string.IsNullOrWhiteSpace(customTitle) ? Path.GetFileNameWithoutExtension(filePath) : customTitle.Trim(),
            FilePath = Path.GetFullPath(filePath),
            Kind = MediaFormatCatalog.IsVideoFile(filePath) ? MediaKind.Video : MediaKind.Audio
        };

        lock (_sync)
        {
            _queue.Add(track);
            if (_queueIndex < 0 && !_localPlaying)
            {
                PlayQueueIndexLocked(_queue.Count - 1);
            }
        }
        StateChanged?.Invoke();
        return track;
    }

    public TelegramWebAppIdentity? ValidateMiniAppInitData(string? initData)
    {
        var token = ResolveConfiguredBotToken();
        if (string.IsNullOrWhiteSpace(token) || string.IsNullOrWhiteSpace(initData))
            return null;

        return TelegramWebAppAuth.Validate(initData, token);
    }

    public MiniAppStateDto BuildMiniAppState(TelegramWebAppIdentity identity)
    {
        var cloud = BuildCloudMiniAppStateSnapshot(identity);
        return new MiniAppStateDto(
            ServerOnline: cloud.ServerOnline,
            Role: cloud.Role,
            IsPlaying: cloud.IsPlaying,
            CurrentTitle: cloud.CurrentTitle,
            CurrentSubtitle: cloud.CurrentSubtitle,
            Position: cloud.Position,
            CurrentTimeSeconds: cloud.CurrentTimeSeconds,
            DurationSeconds: cloud.DurationSeconds,
            Volume: cloud.Volume,
            QueueIndex: cloud.QueueIndex,
            Queue: cloud.Queue,
            Library: cloud.Library,
            Archive: cloud.Archive,
            ClubhouseWorkflowRunning: cloud.ClubhouseWorkflowRunning,
            ClubhouseWorkflowStatus: cloud.ClubhouseWorkflowStatus);
    }

    public async Task<CloudMiniAppStateDto> BuildCloudMiniAppStateAsync(TelegramWebAppIdentity identity, CancellationToken ct = default)
    {
        await RefreshCoreClubhouseSnapshotAsync(force: false, ct).ConfigureAwait(false);
        return BuildCloudMiniAppStateSnapshot(identity);
    }

    public CloudMiniAppStateDto BuildCloudMiniAppStateSnapshot(TelegramWebAppIdentity identity)
    {
        var role = _botSettings.GetRole(identity.UserId);
        if (role is null)
            throw new UnauthorizedAccessException("Your Telegram account is not authorized for this player.");

        SyncLocalAudioLibraryIfChanged();

        lock (_sync)
        {
            var queue = _queue.Select((t, i) => new MiniAppTrackDto(
                Index: i,
                Source: "queue",
                Title: t.Title,
                Format: t.Format,
                IsOnline: t.IsOnline,
                IsCurrent: !_localPlaying && i == _queueIndex,
                IsVideo: t.IsVideo)).ToList();

            var library = new List<MiniAppTrackDto>();
            if (role is TelegramRole.Admin or TelegramRole.Dj)
            {
                library.AddRange(_queue
                    .Select((t, i) => (t, i))
                    .Where(x => !x.t.IsOnline)
                    .Select(x => new MiniAppTrackDto(
                        x.i, "queue", x.t.Title, x.t.Format, false,
                        !_localPlaying && x.i == _queueIndex, x.t.IsVideo)));

                library.AddRange(_localAudio.Select((t, i) => new MiniAppTrackDto(
                    i, "local", t.Title, t.Format, false,
                    _localPlaying && i == _localIndex, t.IsVideo)));
            }

            var eng = EnsureEngineInitialized();
            var lengthMs = Math.Max(0, eng.LengthMs);
            var pos = Math.Clamp((double)eng.Position, 0d, 1d);
            var currentSec = lengthMs > 0 ? (long)(lengthMs * pos / 1000d) : 0;
            var durationSec = lengthMs / 1000;

            var ch = _cachedClubhouse;
            var chStatusSummary = ch.CdpReachable
                ? (ch.InRoom
                    ? $"In room: [{ch.ActiveClubName ?? "-"}] {ch.ActiveRoomTitle ?? "-"} ({ch.RoomPresence})"
                    : $"CDP Online · Auth: {ch.AuthState} · Hallway: {ch.HallwayRoomCount} room(s) · Writes: {(ch.WriteOperationsEnabled ? "Enabled" : "Read-only")}")
                : _statusMessage;

            return new CloudMiniAppStateDto(
                ServerOnline: true,
                Role: role.Value.ToString(),
                IsPlaying: eng.IsPlaying,
                IsMuted: eng.IsMuted,
                CurrentTitle: _nowTitle,
                CurrentSubtitle: _nowSubtitle,
                Position: pos,
                CurrentTimeSeconds: currentSec,
                DurationSeconds: durationSec,
                Volume: eng.Volume,
                SelectedAudioSink: eng.SelectedOutputDeviceId,
                QueueIndex: _localPlaying ? -1 : _queueIndex,
                Queue: queue,
                Library: library,
                Archive: GetArchiveForUserLocked(identity.UserId),
                ClubhouseWorkflowRunning: _clubWatcher.IsRoomWorkflowRunning,
                ClubhouseWorkflowStatus: _clubWatcher.RoomWorkflowStatus,
                Clubhouse: ch);
        }
    }

    public async Task<MiniAppStateDto> ExecuteMiniAppActionAsync(
        TelegramWebAppIdentity identity,
        MiniAppActionRequest command,
        CancellationToken ct = default)
    {
        _ = await ExecuteCloudMiniAppActionAsync(identity, command, ct).ConfigureAwait(false);
        return BuildMiniAppState(identity);
    }

    public async Task<CloudMiniAppStateDto> ExecuteCloudMiniAppActionAsync(
        TelegramWebAppIdentity identity,
        MiniAppActionRequest command,
        CancellationToken ct = default)
    {
        var role = _botSettings.GetRole(identity.UserId);
        if (role is null)
            throw new UnauthorizedAccessException("Your Telegram account is not authorized for this player.");

        return await ExecuteCloudMiniAppActionForRoleAsync(role.Value, identity.UserId, command, ct, identity)
            .ConfigureAwait(false);
    }

    /// <summary>
    /// Executes a Mini App action for an already authenticated role. Used by both HTTP initData and
    /// authenticated WebSocket clients (Admin/DJ via access token or Telegram initData).
    /// </summary>
    public async Task<CloudMiniAppStateDto> ExecuteCloudMiniAppActionForRoleAsync(
        TelegramRole role,
        long userId,
        MiniAppActionRequest command,
        CancellationToken ct = default,
        TelegramWebAppIdentity? identity = null)
    {
        identity ??= new TelegramWebAppIdentity(userId > 0 ? userId : _botSettings.AdminUserId, "Cloud", null);

        if (string.Equals(command.Action, "clubhouseRefresh", StringComparison.OrdinalIgnoreCase))
        {
            await RefreshCoreClubhouseSnapshotAsync(force: true, ct).ConfigureAwait(false);
            StateChanged?.Invoke();
            return BuildCloudMiniAppStateSnapshot(identity);
        }

        EnsureCanControl(role);

        if (command.Action is "clubhouseOpen" or "clubhouseCancel" or "launch" or "clubdeck_launch")
        {
            if (!RoomWritesEnabled)
                throw new InvalidOperationException(
                    "Room-changing and launcher operations are disabled in read-only cloud mode (CDMP_ENABLE_ROOM_WRITES=false).");

            switch (command.Action)
            {
                case "clubhouseOpen":
                {
                    var roomUrl = (command.Url ?? command.RoomUrl)?.Trim();
                    if (string.IsNullOrWhiteSpace(roomUrl))
                        throw new ArgumentException("Paste a valid HTTPS Clubhouse room link first.");
                    ClubWatcherService.ValidateRoomUrl(roomUrl);
                    await _clubWatcher.StartRoomJoinWorkflowAsync(roomUrl, status => _statusMessage = "Clubhouse: " + status)
                        .ConfigureAwait(false);
                    StateChanged?.Invoke();
                    return await BuildCloudMiniAppStateAsync(identity, ct).ConfigureAwait(false);
                }
                case "clubhouseCancel":
                {
                    _clubWatcher.CancelRoomJoinWorkflow();
                    StateChanged?.Invoke();
                    return await BuildCloudMiniAppStateAsync(identity, ct).ConfigureAwait(false);
                }
                default:
                {
                    await LaunchClubdeckForAdminAsync(role, ct).ConfigureAwait(false);
                    StateChanged?.Invoke();
                    return await BuildCloudMiniAppStateAsync(identity, ct).ConfigureAwait(false);
                }
            }
        }

        if (command.Action is "roomLeave" or "clubhouseLeave")
        {
            if (!RoomWritesEnabled)
                throw new InvalidOperationException(
                    "Room-changing and launcher operations are disabled in read-only cloud mode (CDMP_ENABLE_ROOM_WRITES=false).");
            var leave = await _roomManager.LeaveCurrentRoomAsync(ct).ConfigureAwait(false);
            if (!leave.Succeeded)
                throw new InvalidOperationException(leave.Message);
            await RefreshCoreClubhouseSnapshotAsync(force: true, ct).ConfigureAwait(false);
            StateChanged?.Invoke();
            return await BuildCloudMiniAppStateAsync(identity, ct).ConfigureAwait(false);
        }

        if (command.Action is "pingStart" or "pingStop" or "watchStart" or "watchStop")
        {
            if (!RoomWritesEnabled)
                throw new InvalidOperationException(
                    "Room-changing and launcher operations are disabled in read-only cloud mode (CDMP_ENABLE_ROOM_WRITES=false).");
            if (role != TelegramRole.Admin)
                throw new UnauthorizedAccessException("Only the administrator can control Ping/watch automation.");
            switch (command.Action)
            {
                case "pingStart": StartPingMonitorForAdmin(); break;
                case "pingStop": StopPingMonitor(); break;
                case "watchStart": StartClubWatcher(); break;
                case "watchStop": StopClubWatcher(); break;
            }
            StateChanged?.Invoke();
            return await BuildCloudMiniAppStateAsync(identity, ct).ConfigureAwait(false);
        }

        if (command.Action is "onlineAdd" or "onlineSearch")
        {
            OnlineMediaResult resolved;
            string archiveUrl;
            if (command.Action == "onlineAdd")
            {
                var url = command.Url?.Trim();
                if (string.IsNullOrWhiteSpace(url))
                    throw new ArgumentException("Paste a supported YouTube, Instagram, or X URL first.");
                ValidateOnlineSourceUrl(url);
                resolved = await _online.ResolveUrlAsync(url, ct).ConfigureAwait(false);
                archiveUrl = !string.IsNullOrWhiteSpace(resolved.WebpageUrl) ? resolved.WebpageUrl : url;
            }
            else
            {
                var query = command.Query?.Trim();
                if (string.IsNullOrWhiteSpace(query))
                    throw new ArgumentException("Enter a YouTube search phrase first.");
                resolved = await _online.SearchAsync(query, ct).ConfigureAwait(false);
                archiveUrl = !string.IsNullOrWhiteSpace(resolved.WebpageUrl) ? resolved.WebpageUrl : resolved.SourceUrl;
            }

            AddOnlineResult(identity.UserId, resolved, archiveUrl);
            await WaitForEnginePlaybackStartIfNeededAsync(expectPlaying: true, ct).ConfigureAwait(false);
            StateChanged?.Invoke();
            return await BuildCloudMiniAppStateAsync(identity, ct).ConfigureAwait(false);
        }

        SyncLocalAudioLibraryIfChanged();
        bool? expectedPlayingState = null;

        lock (_sync)
        {
            var eng = EnsureEngineInitialized();
            switch (command.Action)
            {
                case "play":
                    if (_localPlaying && _localIndex >= 0 && _localIndex < _localAudio.Count)
                    {
                        if (!eng.IsPlaying && eng.LengthMs <= 0) PlayLocalIndexLocked(_localIndex);
                        else eng.Play();
                        expectedPlayingState = true;
                    }
                    else if (_queueIndex >= 0 && _queueIndex < _queue.Count)
                    {
                        if (eng.LengthMs <= 0 && !eng.IsPlaying) PlayQueueIndexLocked(_queueIndex);
                        else eng.Play();
                        expectedPlayingState = true;
                    }
                    else if (_queue.Count > 0)
                    {
                        PlayQueueIndexLocked(0);
                        expectedPlayingState = true;
                    }
                    else if (_localAudio.Count > 0)
                    {
                        PlayLocalIndexLocked(0);
                        expectedPlayingState = true;
                    }
                    break;

                case "pause":
                    eng.Pause();
                    expectedPlayingState = false;
                    break;

                case "stop":
                    eng.Stop();
                    expectedPlayingState = false;
                    break;

                case "next":
                    if (_localPlaying && _localAudio.Count > 0)
                    {
                        PlayLocalIndexLocked((_localIndex + 1) % _localAudio.Count);
                        expectedPlayingState = true;
                    }
                    else if (_queue.Count > 0)
                    {
                        PlayQueueIndexLocked((_queueIndex + 1) % _queue.Count);
                        expectedPlayingState = true;
                    }
                    break;

                case "previous":
                    if (_localPlaying && _localAudio.Count > 0)
                    {
                        PlayLocalIndexLocked(_localIndex <= 0 ? _localAudio.Count - 1 : _localIndex - 1);
                        expectedPlayingState = true;
                    }
                    else if (_queue.Count > 0)
                    {
                        PlayQueueIndexLocked(_queueIndex <= 0 ? _queue.Count - 1 : _queueIndex - 1);
                        expectedPlayingState = true;
                    }
                    break;

                case "seek":
                    if (command.Position is null)
                        throw new ArgumentException("A playback position is required.");
                    eng.Position = (float)Math.Clamp(command.Position.Value, 0d, 1d);
                    break;

                case "seekBack":
                    if (eng.LengthMs > 0)
                        eng.Position = Math.Clamp(eng.Position - (float)(10_000d / eng.LengthMs), 0f, 1f);
                    break;

                case "seekForward":
                    if (eng.LengthMs > 0)
                        eng.Position = Math.Clamp(eng.Position + (float)(10_000d / eng.LengthMs), 0f, 1f);
                    break;

                case "volume":
                    if (command.Volume is null or < 0 or > 100)
                        throw new ArgumentException("Volume must be between 0 and 100.");
                    eng.Volume = command.Volume.Value;
                    break;

                case "mute":
                    eng.IsMuted = !eng.IsMuted;
                    break;

                case "queuePlay":
                    if (command.Index is null || command.Index < 0 || command.Index >= _queue.Count)
                        throw new ArgumentException("That queue item no longer exists.");
                    PlayQueueIndexLocked(command.Index.Value);
                    expectedPlayingState = true;
                    break;

                case "queueRemove":
                    if (command.Index is null || command.Index < 0 || command.Index >= _queue.Count)
                        throw new ArgumentException("That queue item no longer exists.");
                    RemoveQueueIndexLocked(command.Index.Value);
                    break;

                case "queueMove":
                    MoveQueueItemLocked(command.FromIndex, command.ToIndex);
                    break;

                case "queueClear":
                    if (role != TelegramRole.Admin)
                        throw new UnauthorizedAccessException("Only the administrator can clear the shared queue.");
                    eng.Stop();
                    _queue.Clear();
                    _queueIndex = -1;
                    _nowTitle = "Nothing playing";
                    _nowSubtitle = "Queue cleared";
                    expectedPlayingState = false;
                    break;

                case "libraryPlay":
                    if (command.Index is null || command.Index < 0)
                        throw new ArgumentException("That library item no longer exists.");
                    if (string.Equals(command.Source, "queue", StringComparison.Ordinal))
                    {
                        if (command.Index >= _queue.Count || _queue[command.Index.Value].IsOnline)
                            throw new ArgumentException("That library item no longer exists.");
                        PlayQueueIndexLocked(command.Index.Value);
                        expectedPlayingState = true;
                    }
                    else
                    {
                        if (command.Index >= _localAudio.Count)
                            throw new ArgumentException("That library item no longer exists.");
                        PlayLocalIndexLocked(command.Index.Value);
                        expectedPlayingState = true;
                    }
                    break;

                default:
                    throw new ArgumentException($"Unknown Mini App action '{command.Action}'.");
            }
        }

        if (expectedPlayingState.HasValue)
        {
            await WaitForEnginePlaybackStartIfNeededAsync(expectedPlayingState.Value, ct).ConfigureAwait(false);
        }

        StateChanged?.Invoke();
        return await BuildCloudMiniAppStateAsync(identity, ct).ConfigureAwait(false);
    }

    private async Task WaitForEnginePlaybackStartIfNeededAsync(bool expectPlaying, CancellationToken ct)
    {
        var eng = EnsureEngineInitialized();
        // LibVLC transitions IsPlaying/LengthMs asynchronously on its native decoder thread (~30-250ms)
        for (var i = 0; i < 16; i++)
        {
            if (expectPlaying)
            {
                if (eng.IsPlaying && eng.LengthMs > 0) return;
            }
            else
            {
                if (!eng.IsPlaying) return;
            }
            await Task.Delay(25, ct).ConfigureAwait(false);
        }
    }

    public object BuildWebSocketStateSnapshot()
    {
        SyncLocalAudioLibraryIfChanged();
        lock (_sync)
        {
            var eng = EnsureEngineInitialized();
            var lengthMs = Math.Max(0, eng.LengthMs);
            var pos = Math.Clamp((double)eng.Position, 0d, 1d);
            var currentSec = lengthMs > 0 ? (long)(lengthMs * pos / 1000d) : 0;
            var durationSec = lengthMs / 1000;

            var queue = _queue.Select((t, i) => new MiniAppTrackDto(
                Index: i,
                Source: "queue",
                Title: t.Title,
                Format: t.Format,
                IsOnline: t.IsOnline,
                IsCurrent: !_localPlaying && i == _queueIndex,
                IsVideo: t.IsVideo)).ToList();

            var library = new List<MiniAppTrackDto>();
            library.AddRange(_queue
                .Select((t, i) => (t, i))
                .Where(x => !x.t.IsOnline)
                .Select(x => new MiniAppTrackDto(
                    x.i, "queue", x.t.Title, x.t.Format, false,
                    !_localPlaying && x.i == _queueIndex, x.t.IsVideo)));
            library.AddRange(_localAudio.Select((t, i) => new MiniAppTrackDto(
                i, "local", t.Title, t.Format, false,
                _localPlaying && i == _localIndex, t.IsVideo)));

            return new
            {
                nowPlaying = _nowTitle,
                currentTitle = _nowTitle,
                subtitle = _nowSubtitle,
                currentSubtitle = _nowSubtitle,
                isPlaying = eng.IsPlaying,
                isMuted = eng.IsMuted,
                volume = eng.Volume,
                position = pos,
                currentTimeSeconds = currentSec,
                durationSeconds = durationSec,
                lengthMs,
                queueCount = _queue.Count,
                queueIndex = _localPlaying ? -1 : _queueIndex,
                queue,
                library,
                outputDevice = eng.SelectedOutputDeviceId,
                botRunning = _botRunning,
                status = _statusMessage,
                clubhouseWorkflowRunning = _clubWatcher.IsRoomWorkflowRunning,
                clubhouseWorkflowStatus = _clubWatcher.RoomWorkflowStatus,
                clubhouse = _cachedClubhouse
            };
        }
    }

    public async Task StartTelegramBotIfConfiguredAsync(Action<string>? log = null, CancellationToken ct = default)
    {
        var token = ResolveConfiguredBotToken();
        if (string.IsNullOrWhiteSpace(token))
        {
            Volatile.Write(ref _botStatus, "Waiting for CDMP_TELEGRAM_BOT_TOKEN");
            Volatile.Write(ref _botRunning, false);
            log?.Invoke("Telegram Bot skipped: no CDMP_TELEGRAM_BOT_TOKEN configured.");
            return;
        }

        _activeBotToken = token;
        _botService ??= new TelegramBotService();
        _botService.ApiBaseUrl = _options.TelegramApiBaseUrl;
        _botService.MiniAppUrl = _options.PublicBaseUrl;

        try
        {
            Action<string> status = msg =>
            {
                var safe = SecretRedactor.Sanitize(msg);
                Volatile.Write(ref _botStatus, safe);
                log?.Invoke("[TelegramBot] " + safe);
                StateChanged?.Invoke();
            };

            if (IsTelegramWebhookConfigured)
            {
                await _botService.StartWebhookAsync(
                    token,
                    _telegramWebhookUrl!,
                    _telegramWebhookSecret,
                    onMessage: HandleBotMessageAsync,
                    onCallback: HandleBotCallbackAsync,
                    onStatus: status,
                    onMedia: HandleBotMediaUploadAsync,
                    cancellationToken: ct).ConfigureAwait(false);
            }
            else
            {
                await _botService.StartAsync(
                    token,
                    onMessage: HandleBotMessageAsync,
                    onCallback: HandleBotCallbackAsync,
                    onStatus: status,
                    onMedia: HandleBotMediaUploadAsync).ConfigureAwait(false);
            }
            Volatile.Write(ref _botRunning, true);
            StateChanged?.Invoke();

            try { await _botService.SetChatMenuButtonAsync(ct).ConfigureAwait(false); }
            catch (Exception ex)
            {
                log?.Invoke("[TelegramBot] Mini App menu button could not be set: " + SecretRedactor.Sanitize(ex.Message));
            }
        }
        catch (Exception ex)
        {
            var safe = SecretRedactor.Sanitize(ex.Message);
            Volatile.Write(ref _botStatus, "Error: " + safe);
            Volatile.Write(ref _botRunning, false);
            log?.Invoke("[TelegramBot ERROR] " + safe);
        }
    }

    public async Task StopTelegramBotAsync()
    {
        if (_botService is not null)
        {
            try { await _botService.StopAsync().ConfigureAwait(false); } catch { }
        }
        Volatile.Write(ref _botRunning, false);
        Volatile.Write(ref _botStatus, "Stopped");
        StateChanged?.Invoke();
    }

    public async Task<string?> BuildBotCommandReplyAsync(long userId, string text, CancellationToken ct = default, long? replyChatId = null)
    {
        var trimmed = (text ?? "").Trim();
        if (string.IsNullOrEmpty(trimmed)) return null;

        var parts = trimmed.Split(' ', 2, StringSplitOptions.RemoveEmptyEntries);
        var cmd = parts[0].Split('@')[0].ToLowerInvariant();
        var arg = parts.Length > 1 ? parts[1].Trim() : "";
        var chatId = replyChatId ?? userId;

        var role = _botSettings.GetRole(userId);
        if (cmd is "/start" or "/help")
        {
            if (role is null)
            {
                return $"Clubdeck Cloud Media Player (Headless Linux)\nTelegram User ID: {userId}\nAccess: Not authorized. Ask the administrator to grant access.";
            }

            var writeMode = RoomWritesEnabled ? "Enabled" : "Disabled (read-only mode)";
            return $"Clubdeck Cloud Media Player (Headless Linux)\n" +
                   $"Telegram User ID: {userId}\n" +
                   $"Role: {role.Value} | Room writes: {writeMode}\n\n" +
                   BuildTelegramHelp(role.Value, RoomWritesEnabled);
        }

        if (cmd == "/whoami")
        {
            return $"User ID: {userId} | Role: {role?.ToString() ?? "Not authorized"}";
        }

        if (role is null)
        {
            return $"Access denied. Your Telegram ID is {userId}. Ask the administrator to authorize you.";
        }

        if (cmd is "/room" or "/joinroom" or "/leaveroom" or "/roomcancel" or "/pingstart" or "/pingstop" or "/watch" or "/launch" &&
            !RoomWritesEnabled)
        {
            return "Room-changing operations are disabled in read-only cloud mode.";
        }

        if (role == TelegramRole.Listener && cmd is not ("/status" or "/now" or "/queue" or "/rooms" or "/findroom"))
        {
            return "Your Listener role is read-only. You can use /queue, /now, /status, /rooms and /help.";
        }

        if (cmd is "/allow" or "/role" or "/revoke" or "/users")
        {
            if (role != TelegramRole.Admin)
                return "Only the administrator can manage users.";
            return HandleTelegramAdminUserCommand(cmd, arg);
        }

        switch (cmd)
        {
            case "/status":
            {
                var appStatus = _cdpAdapter is not null
                    ? await _cdpAdapter.GetApplicationStatusAsync(ct).ConfigureAwait(false)
                    : null;
                var activeRoom = await _roomManager.GetActiveRoomStateAsync(ct).ConfigureAwait(false);
                var eng = EnsureEngineInitialized();

                var cdpLine = appStatus is not null
                    ? $"CDP: {(appStatus.IsReachable ? "Online" : "Offline")} ({appStatus.Responsiveness?.CdpRoundTripMs.ToString("0.#") ?? "-"} ms) | Auth: {appStatus.AuthState} | Hallway: {appStatus.HallwayRoomCount} room(s)"
                    : $"Auth: {activeRoom.AuthState}";
                var roomLine = activeRoom.IsInRoom
                    ? $"Room: IN ROOM — [{activeRoom.ClubName ?? "-"}] {activeRoom.RoomTitle ?? "-"} (Presence={activeRoom.Presence}, OnStage={activeRoom.IsOnStage}, MicOpen={activeRoom.IsMicrophoneOpen})"
                    : $"Room: {activeRoom.Presence} (Health={activeRoom.Connection.Health})";
                var audioLine = $"Audio: Engine={eng.EngineName} | Sink={eng.SelectedOutputDeviceId ?? "default"} | Playing={eng.IsPlaying} | Track={_nowTitle} ({eng.Volume}%)";
                var modeLine = $"Room Writes: {(RoomWritesEnabled ? "ENABLED" : "DISABLED (read-only safeguard)")}";
                var automationLine = $"Automation: ClubWatcher={(IsClubWatching ? "ON" : "OFF")} | Ping={(IsPingMonitorRunning ? "ON" : "OFF")} | Workflow={RoomWorkflowStatus}";

                return $"Clubdeck Cloud Status\n{cdpLine}\n{roomLine}\n{audioLine}\n{modeLine}\n{automationLine}";
            }

            case "/now":
                return $"Now playing: {_nowTitle} (Volume {Engine.Volume}%)";

            case "/queue":
            {
                lock (_sync)
                {
                    return _queue.Count == 0
                        ? "Queue is empty."
                        : string.Join("\n", _queue.Select((t, i) => $"{(i == _queueIndex ? "▶ " : "")}{i + 1}. {t.Title} [{t.Format}]"));
                }
            }

            case "/rooms":
            {
                var snap = await _roomManager.DiscoverRoomsAsync(ct).ConfigureAwait(false);
                return snap.HallwayRoomCount == 0
                    ? $"Auth={snap.AuthState}; 0 visible Hallway rooms."
                    : $"Hallway ({snap.HallwayRoomCount} rooms):\n" +
                      string.Join("\n", snap.HallwayRooms.Take(8).Select(r => $"• [{(string.IsNullOrWhiteSpace(r.Club) ? "Room" : r.Club)}] {r.Title} ({r.SpeakerCount} spk / {r.ListenerCount} lst)"));
            }

            case "/findroom":
            {
                if (string.IsNullOrWhiteSpace(arg))
                    return "Usage: /findroom <keywords>\nSearches live Hallway rooms by title or club (read-only).";
                var snap = await _roomManager.DiscoverRoomsAsync(ct).ConfigureAwait(false);
                var matches = snap.HallwayRooms
                    .Where(r => r.Title.Contains(arg, StringComparison.OrdinalIgnoreCase) ||
                                r.Club.Contains(arg, StringComparison.OrdinalIgnoreCase))
                    .Take(8)
                    .ToList();
                return matches.Count == 0
                    ? $"No visible Hallway room matched \"{arg}\" (inspected {snap.HallwayRoomCount} rooms)."
                    : $"Found {matches.Count} matching room(s):\n" +
                      string.Join("\n", matches.Select((r, i) => $"#{i + 1} [{(string.IsNullOrWhiteSpace(r.Club) ? "Room" : r.Club)}] {r.Title} ({r.SpeakerCount} spk / {r.ListenerCount} lst)"));
            }

            case "/add":
            case "/search":
            {
                if (string.IsNullOrWhiteSpace(arg))
                    return cmd == "/add" ? "Usage: /add https://..." : "Usage: /search song name";
                await SendTelegramTextSafeAsync(chatId, "Working on your request. Resolving media...").ConfigureAwait(false);
                try
                {
                    var result = cmd == "/add"
                        ? await _online.ResolveUrlAsync(arg, ct).ConfigureAwait(false)
                        : await _online.SearchAsync(arg, ct).ConfigureAwait(false);
                    var archiveUrl = !string.IsNullOrWhiteSpace(result.WebpageUrl) ? result.WebpageUrl : result.SourceUrl;
                    AddOnlineResult(userId, result, archiveUrl);
                    return $"Added to shared queue: {result.Title}\nUse /queue to view the queue.";
                }
                catch (Exception ex)
                {
                    return "Could not add media: " + SecretRedactor.Sanitize(ex.Message);
                }
            }

            case "/clear":
            {
                if (role != TelegramRole.Admin)
                    return "Only the administrator can clear the shared queue.";
                lock (_sync)
                {
                    EnsureEngineInitialized().Stop();
                    _queue.Clear();
                    _queueIndex = -1;
                    _nowTitle = "Nothing playing";
                    _nowSubtitle = "Queue cleared";
                }
                StateChanged?.Invoke();
                return "Shared queue cleared.";
            }

            case "/play":
            case "/resume":
                EnsureCanControl(role.Value);
                await ExecuteCloudMiniAppActionForRoleAsync(role.Value, userId,
                    new MiniAppActionRequest { Action = "play" }, ct).ConfigureAwait(false);
                return $"Playing: {_nowTitle}";

            case "/pause":
                EnsureCanControl(role.Value);
                EnsureEngineInitialized().Pause();
                StateChanged?.Invoke();
                return "Paused.";

            case "/stop":
                EnsureCanControl(role.Value);
                EnsureEngineInitialized().Stop();
                StateChanged?.Invoke();
                return "Stopped.";

            case "/next":
            case "/skip":
                EnsureCanControl(role.Value);
                await ExecuteCloudMiniAppActionForRoleAsync(role.Value, userId,
                    new MiniAppActionRequest { Action = "next" }, ct).ConfigureAwait(false);
                return $"Next: {_nowTitle}";

            case "/prev":
            case "/previous":
                EnsureCanControl(role.Value);
                await ExecuteCloudMiniAppActionForRoleAsync(role.Value, userId,
                    new MiniAppActionRequest { Action = "previous" }, ct).ConfigureAwait(false);
                return $"Previous: {_nowTitle}";

            case "/volume":
            {
                EnsureCanControl(role.Value);
                if (!int.TryParse(arg, out var volume) || volume is < 0 or > 100)
                    return "Usage: /volume <0-100>";
                Engine.Volume = volume;
                StateChanged?.Invoke();
                return $"Volume set to {volume}%.";
            }

            case "/room":
            {
                if (string.IsNullOrWhiteSpace(arg))
                    return "Usage: /room https://www.clubhouse.com/room/...";
                try
                {
                    ClubWatcherService.ValidateRoomUrl(arg);
                    var message = await _clubWatcher.StartRoomJoinWorkflowAsync(arg, status =>
                    {
                        _ = SendTelegramTextSafeAsync(chatId, "Clubhouse: " + status);
                    }).ConfigureAwait(false);
                    StateChanged?.Invoke();
                    return message;
                }
                catch (Exception ex)
                {
                    return "Could not start Clubhouse room workflow: " + SecretRedactor.Sanitize(ex.Message);
                }
            }

            case "/roomcancel":
            {
                var cancelled = _clubWatcher.CancelRoomJoinWorkflow();
                StateChanged?.Invoke();
                return cancelled ? "Clubhouse room workflow cancellation requested." : "No active Clubhouse room workflow.";
            }

            case "/leaveroom":
            {
                var result = await _roomManager.LeaveCurrentRoomAsync(ct).ConfigureAwait(false);
                await RefreshCoreClubhouseSnapshotAsync(force: true, ct).ConfigureAwait(false);
                StateChanged?.Invoke();
                return result.Succeeded ? result.Message : "Leave room failed: " + result.Message;
            }

            case "/pingallow":
            {
                if (role != TelegramRole.Admin) return "The Clubhouse Ping monitor and allowlist are Admin only.";
                var values = ClubPingSettings.ParseDisplayNames(arg);
                if (values.Count == 0)
                    return "Usage: /pingallow Pouya Sky\nFor multiple names: /pingallow Pouya Sky | Another Person";
                foreach (var value in values)
                    if (!_pingSettings.AllowedDisplayNames.Contains(value, StringComparer.OrdinalIgnoreCase))
                        _pingSettings.AllowedDisplayNames.Add(value);
                SavePingSettings();
                if (_pingSettings.Active && _clubWatcher.IsPingMonitorRunning)
                {
                    try { StartPingMonitorForAdmin(); } catch { }
                }
                return "Allowed Ping display name(s): " + string.Join("; ", values) +
                       "\nTotal allowed: " + _pingSettings.AllowedDisplayNames.Count;
            }

            case "/pingremove":
            {
                if (role != TelegramRole.Admin) return "The Clubhouse Ping monitor and allowlist are Admin only.";
                var values = ClubPingSettings.ParseDisplayNames(arg);
                if (values.Count == 0) return "Usage: /pingremove Pouya Sky";
                _pingSettings.AllowedDisplayNames.RemoveAll(existing => values.Contains(existing, StringComparer.OrdinalIgnoreCase));
                if (_pingSettings.AllowedDisplayNames.Count == 0)
                {
                    _clubWatcher.StopPingMonitor();
                    _pingSettings.Active = false;
                }
                SavePingSettings();
                if (_pingSettings.AllowedDisplayNames.Count > 0 && _pingSettings.Active && _clubWatcher.IsPingMonitorRunning)
                {
                    try { StartPingMonitorForAdmin(); } catch { }
                }
                return "Removed: " + string.Join("; ", values) +
                       "\nRemaining: " + (_pingSettings.AllowedDisplayNames.Count == 0 ? "none" : string.Join("; ", _pingSettings.AllowedDisplayNames));
            }

            case "/pinglist":
            {
                if (role != TelegramRole.Admin) return "The Clubhouse Ping monitor and allowlist are Admin only.";
                return _pingSettings.AllowedDisplayNames.Count == 0
                    ? "No allowed display names yet. Add one with /pingallow Pouya Sky."
                    : "Allowed Clubhouse Ping display names:\n" + string.Join("\n", _pingSettings.AllowedDisplayNames.Select(x => "• " + x));
            }

            case "/pingstart":
            {
                if (role != TelegramRole.Admin) return "The Clubhouse Ping monitor and allowlist are Admin only.";
                try
                {
                    StartPingMonitorForAdmin();
                    StateChanged?.Invoke();
                    return "Always-On Ping monitor started. Existing notifications are baseline only; send a new Ping from an allowlisted display name to test it.";
                }
                catch (Exception ex)
                {
                    return "Could not start Ping monitor: " + SecretRedactor.Sanitize(ex.Message);
                }
            }

            case "/pingstop":
            {
                if (role != TelegramRole.Admin) return "The Clubhouse Ping monitor and allowlist are Admin only.";
                StopPingMonitor();
                StateChanged?.Invoke();
                return "Ping monitor stopped. Your display-name allowlist was kept.";
            }

            case "/pingstatus":
            {
                if (role != TelegramRole.Admin) return "The Clubhouse Ping monitor and allowlist are Admin only.";
                return "Ping monitor: " + (_clubWatcher.IsPingMonitorRunning ? "ON" : "OFF") +
                       "\nStatus: " + _clubWatcher.PingMonitorStatus +
                       "\nAllowed display names: " + (_pingSettings.AllowedDisplayNames.Count == 0 ? "none" : string.Join("; ", _pingSettings.AllowedDisplayNames)) +
                       "\nRoom workflow: " + _clubWatcher.RoomWorkflowStatus;
            }

            case "/club":
            case "/setclub":
            case "/watch":
            {
                if (role != TelegramRole.Admin) return "Club watching is Admin only.";
                var start = cmd == "/watch";
                if (!string.IsNullOrWhiteSpace(arg))
                {
                    _clubSettings.ClubName = arg.Trim();
                    SaveClubSettings();
                    if (_clubWatcher.IsRunning) start = true;
                }
                if (string.IsNullOrWhiteSpace(_clubSettings.ClubName))
                {
                    _telegramPendingInput[userId] = "watch";
                    return "Send the club name exactly as it appears in Clubdeck:";
                }
                if (!start)
                    return "Current club: " + _clubSettings.ClubName;
                if (!RoomWritesEnabled)
                    return "Room-changing operations are disabled in read-only cloud mode.";
                StartClubWatcher();
                StateChanged?.Invoke();
                return $"👀 Watching for rooms from \"{_clubSettings.ClubName}\". Keep Clubdeck open on the Hallway screen.";
            }

            case "/unwatch":
            {
                if (role != TelegramRole.Admin) return "Club watching is Admin only.";
                StopClubWatcher();
                StateChanged?.Invoke();
                return "Club watching stopped.";
            }

            case "/watchstatus":
            {
                if (role != TelegramRole.Admin) return "Club watching is Admin only.";
                var saved = string.IsNullOrWhiteSpace(_clubSettings.ClubName) ? "No club set." : "Club: " + _clubSettings.ClubName;
                var port = await _clubWatcher.IsDebugPortReachableAsync().ConfigureAwait(false)
                    ? "Clubdeck debug port: open"
                    : $"Clubdeck debug port: closed on {_options.CdpPort} (send /launch)";
                return (_clubWatcher.IsRunning ? "👀 Watching is ON.\n" : "Watching is OFF.\n") + saved + "\n" + port;
            }

            case "/launch":
            {
                if (role != TelegramRole.Admin) return "Club watching is Admin only.";
                try
                {
                    await LaunchClubdeckForAdminAsync(role.Value, ct).ConfigureAwait(false);
                    StateChanged?.Invoke();
                    return "Clubdeck started in debug mode. Log in if needed and keep it on the Hallway screen.";
                }
                catch (Exception ex)
                {
                    return SecretRedactor.Sanitize(ex.Message);
                }
            }

            case "/uidump":
            {
                if (role != TelegramRole.Admin) return "Club watching is Admin only.";
                try
                {
                    var dumpPath = await _clubWatcher.DumpTreeAsync(ct).ConfigureAwait(false);
                    if (_botService is not null && IsBotRunning)
                    {
                        await _botService.SendDocumentAsync(chatId, dumpPath, "Clubdeck UI dump", ct).ConfigureAwait(false);
                        return "Clubdeck UI dump sent.";
                    }
                    return "Clubdeck UI dump saved: " + dumpPath;
                }
                catch (Exception ex)
                {
                    return "UI dump failed: " + SecretRedactor.Sanitize(ex.Message);
                }
            }

            default:
                return null;
        }
    }

    private static string BuildTelegramHelp(TelegramRole role, bool writesEnabled)
    {
        var readCommands = "/status - Clubhouse auth, CDP, room, audio & automation status\n/queue - show shared queue\n/now - current track\n/rooms - live Hallway rooms\n/findroom words - search Hallway rooms\n/whoami - your ID and role\n/help - commands";
        if (role == TelegramRole.Listener)
            return "Clubdeck remote control (Listener)\n" + readCommands;

        var djCommands = readCommands +
            "\n/play - play or resume\n/pause - pause\n/stop - stop\n/next or /skip - next track\n/prev - previous track\n/add URL - add a link to shared queue\n/search words - search YouTube\n/netdiag - network and Clubdeck connectivity check\n/volume 0-100 - set volume";
        if (writesEnabled)
        {
            djCommands += "\n/room CLUBHOUSE_URL - join a room, request stage, and wait for approval\n/roomcancel - stop the current room workflow\n/joinroom words|#n|id:ID|link - join a found room\n/leaveroom - leave the current room";
        }
        else
        {
            djCommands += "\n(Room join/leave, /watch, /pingstart and /launch are disabled while CDMP_ENABLE_ROOM_WRITES=false.)";
        }

        if (role != TelegramRole.Admin)
            return "Clubdeck remote control (DJ)\n" + djCommands;

        var adminCommands = djCommands +
            "\n/pingallow Display Name - allow a Clubhouse Ping sender (use | for multiple names)\n/pingremove Display Name - remove a sender\n/pinglist - list allowed senders" +
            (writesEnabled ? "\n/pingstart or /pingstop - control the always-on Ping monitor" : "") +
            "\n/pingstatus - monitor status\n/club NAME - set or change the club to watch\n/watch [NAME] - start watching (optionally set the club first)\n/unwatch - stop watching\n/watchstatus - watcher state" +
            (writesEnabled ? "\n/launch - start Clubdeck in debug mode (required for the watcher)" : "") +
            "\n/uidump - send a dump of the Clubdeck page elements\n/allow ID dj|listener - authorize user\n/role ID ROLE - change role\n/revoke ID - remove access\n/users - list users\n/clear - clear shared queue";
        return "Clubdeck remote control (Admin)\n" + adminCommands;
    }

    private string HandleTelegramAdminUserCommand(string command, string argument)
    {
        if (command == "/users")
        {
            var lines = _botSettings.Users
                .OrderBy(pair => pair.Key)
                .Select(pair => $"{pair.Key}: {pair.Value}")
                .ToList();
            lines.Insert(0, $"Admin: {_botSettings.AdminUserId}");
            return "Authorized users:\n" + string.Join("\n", lines);
        }

        var args = argument.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (args.Length == 0 || !long.TryParse(args[0], out var targetId) || targetId <= 0)
        {
            return command switch
            {
                "/allow" => "Usage: /allow USER_ID dj|listener",
                "/role" => "Usage: /role USER_ID dj|listener|admin",
                _ => "Usage: /revoke USER_ID"
            };
        }
        if (targetId == _botSettings.AdminUserId && command == "/revoke")
            return "The configured administrator cannot revoke their own access.";

        if (command == "/revoke")
        {
            _botSettings.Users.Remove(targetId);
            SaveBotSettingsTo(_usersSettingsFile, _botSettings);
            StateChanged?.Invoke();
            return $"Access revoked for {targetId}.";
        }

        var roleText = args.Length > 1 ? args[1].ToLowerInvariant() : "dj";
        if (!Enum.TryParse<TelegramRole>(roleText, true, out var newRole))
            return "Role must be admin, dj or listener.";
        if (targetId == _botSettings.AdminUserId) newRole = TelegramRole.Admin;
        _botSettings.Users[targetId] = newRole;
        SaveBotSettingsTo(_usersSettingsFile, _botSettings);
        StateChanged?.Invoke();
        return $"User {targetId} is now {newRole}.";
    }

    private void StartPingMonitorForAdmin()
    {
        if (_pingSettings.AllowedDisplayNames.Count == 0)
            throw new InvalidOperationException("Add at least one allowed Clubhouse display name first.");
        _pingSettings.Active = true;
        SavePingSettings();
        var adminChatId = _botSettings.AdminUserId > 0 ? _botSettings.AdminUserId : _options.TelegramAdminUserId;
        _clubWatcher.StartPingMonitor(
            _pingSettings.AllowedDisplayNames,
            message =>
            {
                _ = SendTelegramTextSafeAsync(adminChatId, "Clubhouse Ping: " + message);
                lock (_sync) _statusMessage = "Clubhouse Ping: " + message;
                StateChanged?.Invoke();
            },
            (path, caption) => _ = SendTelegramDocumentSafeAsync(adminChatId, path, caption),
            TimeSpan.FromMilliseconds(_pingSettings.PollIntervalMilliseconds));
    }

    private void StopPingMonitor()
    {
        _clubWatcher.StopPingMonitor();
        _pingSettings.Active = false;
        SavePingSettings();
    }

    private void StartClubWatcher()
    {
        var adminChatId = _botSettings.AdminUserId > 0 ? _botSettings.AdminUserId : _options.TelegramAdminUserId;
        _clubSettings.Active = true;
        SaveClubSettings();
        _clubWatcher.Start(_clubSettings.ClubName,
            message =>
            {
                _ = SendTelegramTextSafeAsync(adminChatId, message);
                lock (_sync) _statusMessage = "Club watcher: " + message;
                StateChanged?.Invoke();
            },
            (path, caption) => _ = SendTelegramDocumentSafeAsync(adminChatId, path, caption));
    }

    private void StopClubWatcher()
    {
        _clubWatcher.Stop();
        _clubSettings.Active = false;
        SaveClubSettings();
    }

    private async Task LaunchClubdeckForAdminAsync(TelegramRole role, CancellationToken ct)
    {
        if (!RoomWritesEnabled)
            throw new InvalidOperationException("Room-changing and launcher operations are disabled in read-only cloud mode (CDMP_ENABLE_ROOM_WRITES=false).");
        if (role != TelegramRole.Admin)
            throw new UnauthorizedAccessException("Only the administrator can launch Clubdeck.");

        if (await _clubWatcher.IsDebugPortReachableAsync().ConfigureAwait(false))
            return;

        var running = ClubWatcherService.FindClubdeckPath();
        if (!string.IsNullOrWhiteSpace(running))
        {
            _clubSettings.ClubdeckPath = running;
            SaveClubSettings();
        }
        if (ClubWatcherService.IsClubdeckRunning())
            throw new InvalidOperationException("Clubdeck is running without debug mode. Close it completely, then send /launch again. Its location is saved.");

        var path = !string.IsNullOrWhiteSpace(_clubSettings.ClubdeckPath) && File.Exists(_clubSettings.ClubdeckPath)
            ? _clubSettings.ClubdeckPath
            : ClubWatcherService.FindClubdeckPath();
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
            throw new InvalidOperationException("I do not know where Clubdeck is installed. Start Clubdeck normally once and send /launch so I can learn the path, then close it and send /launch again.");

        _clubWatcher.LaunchClubdeck(path);
        _clubSettings.ClubdeckPath = path;
        SaveClubSettings();
    }

    private void SavePingSettings()
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(_pingSettingsFile)!);
            var opts = new System.Text.Json.JsonSerializerOptions
            {
                WriteIndented = true,
                Converters = { new System.Text.Json.Serialization.JsonStringEnumConverter() }
            };
            File.WriteAllText(_pingSettingsFile, System.Text.Json.JsonSerializer.Serialize(_pingSettings, opts));
        }
        catch { }
    }

    private void SaveClubSettings()
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(_clubSettingsFile)!);
            File.WriteAllText(_clubSettingsFile,
                System.Text.Json.JsonSerializer.Serialize(_clubSettings, new System.Text.Json.JsonSerializerOptions { WriteIndented = true }));
        }
        catch { }
    }

    private static T LoadJsonOrDefault<T>(string path, Func<T> fallback) where T : class
    {
        try
        {
            if (!File.Exists(path)) return fallback();
            return System.Text.Json.JsonSerializer.Deserialize<T>(File.ReadAllText(path)) ?? fallback();
        }
        catch
        {
            return fallback();
        }
    }

    private async Task SendTelegramTextSafeAsync(long chatId, string message)
    {
        if (chatId <= 0 || _botService is null) return;
        try { await _botService.SendMessageAsync(chatId, message).ConfigureAwait(false); } catch { }
    }

    private async Task SendTelegramDocumentSafeAsync(long chatId, string path, string caption)
    {
        if (chatId <= 0 || _botService is null) return;
        try { await _botService.SendDocumentAsync(chatId, path, caption).ConfigureAwait(false); } catch { }
    }

    public sealed record BotCommandVerificationResult(
        string Command,
        string ReplyText,
        bool TelegramAttempted,
        bool TelegramDelivered,
        string? TelegramDeliveryNote);

    public async Task<BotCommandVerificationResult> ExecuteReadOnlyBotCommandForAdminAsync(
        string commandText,
        bool sendToAdminChat,
        CancellationToken ct = default)
    {
        var trimmed = (commandText ?? "").Trim();
        var verb = trimmed.Split(' ', 2, StringSplitOptions.RemoveEmptyEntries).FirstOrDefault()?.Split('@')[0].ToLowerInvariant() ?? "";
        var allowedReadOnly = verb is "/start" or "/help" or "/status" or "/rooms" or "/findroom" or "/now" or "/queue" or "/whoami";
        if (!allowedReadOnly)
            throw new ArgumentException($"Only read-only commands are permitted on this diagnostic endpoint (got '{verb}').");

        var adminId = _botSettings.AdminUserId > 0 ? _botSettings.AdminUserId : _options.TelegramAdminUserId;
        if (adminId <= 0)
            throw new InvalidOperationException("No Telegram AdminUserId is configured.");

        var reply = await BuildBotCommandReplyAsync(adminId, trimmed, ct).ConfigureAwait(false)
                    ?? "(no reply)";

        if (!sendToAdminChat)
        {
            return new BotCommandVerificationResult(trimmed, reply, false, false, "Local dry-run only.");
        }

        if (_botService is null || !IsBotRunning)
        {
            return new BotCommandVerificationResult(trimmed, reply, false, false, "TelegramBotService is not currently running.");
        }

        try
        {
            await _botService.SendMessageAsync(adminId, reply, ct).ConfigureAwait(false);
            return new BotCommandVerificationResult(trimmed, reply, true, true, $"Delivered via Telegram sendMessage to Admin chat {adminId}.");
        }
        catch (Exception ex)
        {
            return new BotCommandVerificationResult(trimmed, reply, true, false, SecretRedactor.Sanitize(ex.Message));
        }
    }

    // Note: TelegramBotService invokes onMessage(userId, chatId, text) — userId is FIRST, chatId is SECOND!
    private async Task HandleBotMessageAsync(long userId, long chatId, string text)
    {
        if (_botService is null) return;
        try
        {
            var role = _botSettings.GetRole(userId);
            var trimmed = (text ?? "").Trim();
            if (trimmed.Length == 0) return;

            if (_telegramPendingInput.TryRemove(userId, out var pending) && role is TelegramRole.Admin or TelegramRole.Dj)
            {
                var translated = pending switch
                {
                    "search" => "/search " + trimmed,
                    "watch" => "/watch " + trimmed,
                    _ => "/add " + trimmed
                };
                var pendingReply = await BuildBotCommandReplyAsync(userId, translated, replyChatId: chatId).ConfigureAwait(false);
                if (pending is "search" or "add")
                {
                    await _botService.SendOnlineMenuAsync(chatId, pendingReply ?? "Action completed.").ConfigureAwait(false);
                }
                else if (!string.IsNullOrWhiteSpace(pendingReply))
                {
                    await _botService.SendMessageAsync(chatId, pendingReply).ConfigureAwait(false);
                }
                return;
            }

            var parts = trimmed.Split(' ', 2, StringSplitOptions.RemoveEmptyEntries);
            var command = parts[0].Split('@')[0].ToLowerInvariant();
            var argument = parts.Length > 1 ? parts[1].Trim() : "";

            if (command is "/start" or "/help")
            {
                var startReply = await BuildBotCommandReplyAsync(userId, trimmed, replyChatId: chatId).ConfigureAwait(false);
                if (!string.IsNullOrWhiteSpace(startReply))
                {
                    if (role is null)
                        await _botService.SendMessageAsync(chatId, startReply).ConfigureAwait(false);
                    else
                        await _botService.SendMenuAsync(chatId, startReply, role).ConfigureAwait(false);
                }
                return;
            }

            if (command == "/whoami")
            {
                await _botService.SendMessageAsync(chatId,
                    $"Your Telegram user ID: {userId}\nAccess: {role?.ToString() ?? "Not authorized"}").ConfigureAwait(false);
                return;
            }

            if (role is null)
            {
                await _botService.SendMessageAsync(chatId,
                    $"Access denied. Your Telegram ID is {userId}. Ask the administrator to authorize you.").ConfigureAwait(false);
                return;
            }

            if (command == "/joinroom" && !RoomWritesEnabled)
            {
                await _botService.SendMessageAsync(chatId,
                    "Room-changing operations are disabled in read-only cloud mode.").ConfigureAwait(false);
                return;
            }

            if (command == "/netdiag")
            {
                try
                {
                    var net = new NetworkDiagnosticsService { DebugPort = _options.CdpPort };
                    var report = await net.RunAsync(_options.Port).ConfigureAwait(false);
                    var summary = report.ToSummary();
                    if (summary.Length > 3800) summary = summary[..3800] + "…";
                    await _botService.SendMessageAsync(chatId, summary).ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    await _botService.SendMessageAsync(chatId, "Network diagnostics failed: " + SecretRedactor.Sanitize(ex.Message)).ConfigureAwait(false);
                }
                return;
            }

            if (RoomCommandService.IsRoomCommand(command) && RoomWritesEnabled)
            {
                _roomCommands ??= new RoomCommandService(
                    (roomChatId, roomMessage) => { _ = SendTelegramTextSafeAsync(roomChatId, roomMessage); return Task.CompletedTask; },
                    (roomChatId, roomFile, roomCaption) => { _ = SendTelegramDocumentSafeAsync(roomChatId, roomFile, roomCaption); return Task.CompletedTask; },
                    roomToken => _clubWatcher.DiscoverRoomsAsync(roomToken),
                    (roomUrl, roomNotify) => _clubWatcher.StartRoomJoinWorkflowAsync(roomUrl, roomNotify),
                    (roomItem, roomItemToken) => _clubWatcher.ResolveRoomUrlAsync(roomItem, roomItemToken),
                    () => _options.Port);
                await _roomCommands.HandleAsync(command, argument, chatId).ConfigureAwait(false);
                StateChanged?.Invoke();
                return;
            }

            var reply = await BuildBotCommandReplyAsync(userId, trimmed, replyChatId: chatId).ConfigureAwait(false);
            if (!string.IsNullOrWhiteSpace(reply))
            {
                await _botService.SendMessageAsync(chatId, reply).ConfigureAwait(false);
            }
        }
        catch (Exception ex)
        {
            try { await _botService.SendMessageAsync(chatId, "Error: " + SecretRedactor.Sanitize(ex.Message)).ConfigureAwait(false); } catch { }
        }
    }

    private async Task HandleBotCallbackAsync(long userId, long chatId, string data)
    {
        if (_botService is null) return;
        try
        {
            var role = _botSettings.GetRole(userId);
            if (role is null)
            {
                await _botService.SendMessageAsync(chatId,
                    "Access denied. Ask the administrator to authorize your Telegram ID.").ConfigureAwait(false);
                return;
            }

            if (data == "view:menu")
            {
                await _botService.SendMenuAsync(chatId, "Clubdeck Cloud Media Player\nChoose an action:", role).ConfigureAwait(false);
                return;
            }
            if (data == "view:queue")
            {
                await _botService.SendMenuAsync(chatId, BuildQueueText(), role).ConfigureAwait(false);
                return;
            }
            if (data == "view:now")
            {
                await _botService.SendMenuAsync(chatId, "Now playing: " + _nowTitle, role).ConfigureAwait(false);
                return;
            }
            if (data.StartsWith("menu:", StringComparison.Ordinal))
            {
                _telegramPendingInput.TryRemove(userId, out _);
                if (data == "menu:main")
                    await _botService.SendMenuAsync(chatId, "Clubdeck Cloud Media Player\nChoose an action:", role).ConfigureAwait(false);
                else if (role == TelegramRole.Listener)
                    await _botService.SendMessageAsync(chatId, "Your Listener role is read-only.").ConfigureAwait(false);
                else if (data == "menu:online")
                    await _botService.SendOnlineMenuAsync(chatId, OnlineMenuText).ConfigureAwait(false);
                else if (data == "menu:local")
                    await _botService.SendLocalMenuAsync(chatId, LocalMenuText, role).ConfigureAwait(false);
                else if (data == "menu:video")
                    await _botService.SendVideoMenuAsync(chatId, VideoMenuText, role).ConfigureAwait(false);
                return;
            }
            if (data.StartsWith("loc:", StringComparison.Ordinal))
            {
                await HandleLocalAudioCallbackAsync(chatId, data, role.Value).ConfigureAwait(false);
                return;
            }
            if (data.StartsWith("vid:", StringComparison.Ordinal))
            {
                await HandleVideoCallbackAsync(chatId, data, role.Value).ConfigureAwait(false);
                return;
            }
            if (data is "on:now" or "on:queue")
            {
                if (role == TelegramRole.Listener)
                {
                    await _botService.SendMessageAsync(chatId, "Your Listener role is read-only.").ConfigureAwait(false);
                    return;
                }
                var onlineInfo = data == "on:now" ? "Now playing: " + _nowTitle : BuildQueueText();
                await _botService.SendOnlineMenuAsync(chatId, onlineInfo).ConfigureAwait(false);
                return;
            }
            if (data.StartsWith("input:", StringComparison.Ordinal))
            {
                if (role == TelegramRole.Listener) return;
                var kind = data[6..];
                _telegramPendingInput[userId] = kind;
                if (kind == "watch")
                    await _botService.SendMessageAsync(chatId, "Send the club name exactly as it appears in Clubdeck:").ConfigureAwait(false);
                else
                    await _botService.SendButtonRowAsync(chatId,
                        kind == "search" ? "Send the song or artist name:" : "Send the media URL:",
                        ("⬅ Back", "menu:online")).ConfigureAwait(false);
                return;
            }
            if (data is "admin:users" or "admin:clear")
            {
                if (role != TelegramRole.Admin) return;
                if (data == "admin:users")
                {
                    await _botService.SendMessageAsync(chatId, HandleTelegramAdminUserCommand("/users", "")).ConfigureAwait(false);
                }
                else
                {
                    lock (_sync)
                    {
                        EnsureEngineInitialized().Stop();
                        _queue.Clear();
                        _queueIndex = -1;
                        _nowTitle = "Nothing playing";
                        _nowSubtitle = "Queue cleared";
                    }
                    StateChanged?.Invoke();
                    await _botService.SendMenuAsync(chatId, "Shared queue cleared.", role).ConfigureAwait(false);
                }
                return;
            }
            if (data is "watch:start" or "watch:stop" or "watch:status" or "watch:dump" or "watch:launch")
            {
                var watchCommand = data == "watch:start" ? "/watch" : data == "watch:stop" ? "/unwatch" : data == "watch:status" ? "/watchstatus" : data == "watch:launch" ? "/launch" : "/uidump";
                var reply = await BuildBotCommandReplyAsync(userId, watchCommand, replyChatId: chatId).ConfigureAwait(false);
                if (!string.IsNullOrWhiteSpace(reply))
                    await _botService.SendMessageAsync(chatId, reply).ConfigureAwait(false);
                return;
            }
            if (role == TelegramRole.Listener)
            {
                await _botService.SendMessageAsync(chatId, "Your Listener role is read-only.").ConfigureAwait(false);
                return;
            }

            switch (data)
            {
                case "ctl:play":
                    await ExecuteCloudMiniAppActionForRoleAsync(role.Value, userId, new MiniAppActionRequest { Action = "play" }).ConfigureAwait(false);
                    break;
                case "ctl:pause":
                    await ExecuteCloudMiniAppActionForRoleAsync(role.Value, userId, new MiniAppActionRequest { Action = "pause" }).ConfigureAwait(false);
                    break;
                case "ctl:stop":
                    await ExecuteCloudMiniAppActionForRoleAsync(role.Value, userId, new MiniAppActionRequest { Action = "stop" }).ConfigureAwait(false);
                    break;
                case "ctl:next":
                    await ExecuteCloudMiniAppActionForRoleAsync(role.Value, userId, new MiniAppActionRequest { Action = "next" }).ConfigureAwait(false);
                    break;
                case "ctl:prev":
                    await ExecuteCloudMiniAppActionForRoleAsync(role.Value, userId, new MiniAppActionRequest { Action = "previous" }).ConfigureAwait(false);
                    break;
                case "vol:up":
                    EnsureEngineInitialized().Volume = Math.Min(100, EnsureEngineInitialized().Volume + 10);
                    StateChanged?.Invoke();
                    break;
                case "vol:down":
                    EnsureEngineInitialized().Volume = Math.Max(0, EnsureEngineInitialized().Volume - 10);
                    StateChanged?.Invoke();
                    break;
            }
            await _botService.SendOnlineMenuAsync(chatId, "Action completed.").ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            try { await _botService.SendMessageAsync(chatId, "Error: " + SecretRedactor.Sanitize(ex.Message)).ConfigureAwait(false); } catch { }
        }
    }

    private string BuildQueueText()
    {
        lock (_sync)
        {
            if (_queue.Count == 0) return "The shared queue is empty.";
            var lines = _queue.Take(20).Select((track, index) =>
                $"{(index == _queueIndex ? "▶" : $"{index + 1}.")} {track.Title}");
            var suffix = _queue.Count > 20 ? $"\n...and {_queue.Count - 20} more" : "";
            return "Shared queue:\n" + string.Join("\n", lines) + suffix;
        }
    }

    private async Task HandleVideoCallbackAsync(long chatId, string data, TelegramRole role)
    {
        if (_botService is null) return;
        if (role == TelegramRole.Listener)
        {
            await _botService.SendMessageAsync(chatId, "Your Listener role is read-only.").ConfigureAwait(false);
            return;
        }
        string message;
        try { message = RunVideoAction(data); }
        catch (Exception ex) { message = "Video playback error: " + SecretRedactor.Sanitize(ex.Message); }
        await _botService.SendVideoMenuAsync(chatId, message, role).ConfigureAwait(false);
    }

    private string RunVideoAction(string data)
    {
        const string emptyText = "There are no videos in the shared playlist.\nSend or forward a video file to this chat to add one.";
        lock (_sync)
        {
            var videoIndexes = Enumerable.Range(0, _queue.Count).Where(index => _queue[index].IsVideo).ToList();
            switch (data)
            {
                case "vid:play":
                    if (!_localPlaying && _queueIndex >= 0 && _queueIndex < _queue.Count && _queue[_queueIndex].IsVideo)
                    {
                        EnsureEngineInitialized().Play();
                        return "Video playback resumed.";
                    }
                    if (videoIndexes.Count == 0) return emptyText;
                    PlayQueueIndexLocked(videoIndexes[0]);
                    _statusMessage = "Video playback started.";
                    return "Playing the first video in the shared playlist.";
                case "vid:pause":
                    EnsureEngineInitialized().Pause();
                    return "Playback paused.";
                case "vid:stop":
                    EnsureEngineInitialized().Stop();
                    return "Playback stopped.";
                case "vid:next":
                    return StepVideoLocked(1, videoIndexes) ?? emptyText;
                case "vid:prev":
                    return StepVideoLocked(-1, videoIndexes) ?? emptyText;
                case "vid:volup":
                {
                    var eng = EnsureEngineInitialized();
                    eng.Volume = Math.Min(100, eng.Volume + 10);
                    return $"Volume {eng.Volume}%.";
                }
                case "vid:voldown":
                {
                    var eng = EnsureEngineInitialized();
                    eng.Volume = Math.Max(0, eng.Volume - 10);
                    return $"Volume {eng.Volume}%.";
                }
                case "vid:now":
                    return "Now playing: " + _nowTitle;
                case "vid:list":
                    if (videoIndexes.Count == 0) return emptyText;
                    var lines = videoIndexes.Take(20).Select((idx, position) =>
                    {
                        var title = _queue[idx].Title;
                        if (title.Length > 70) title = title[..70] + "…";
                        var marker = !_localPlaying && idx == _queueIndex ? "▶" : $"{position + 1}.";
                        var duration = string.IsNullOrWhiteSpace(_queue[idx].DurationText) ? "" : "  " + _queue[idx].DurationText;
                        return $"{marker} {title}{duration}";
                    });
                    var suffix = videoIndexes.Count > 20 ? $"\n...and {videoIndexes.Count - 20} more" : "";
                    return "Video playlist:\n" + string.Join("\n", lines) + suffix;
                default:
                    return "Unknown video action.";
            }
        }
    }

    private string? StepVideoLocked(int delta, List<int> videoIndexes)
    {
        if (videoIndexes.Count == 0) return null;
        var current = _queueIndex;
        var position = videoIndexes.IndexOf(current);
        var next = position < 0
            ? (delta > 0 ? 0 : videoIndexes.Count - 1)
            : ((position + delta) % videoIndexes.Count + videoIndexes.Count) % videoIndexes.Count;
        PlayQueueIndexLocked(videoIndexes[next]);
        _statusMessage = "Video playback moved.";
        StateChanged?.Invoke();
        return delta > 0 ? "Skipped to the next video." : "Moved to the previous video.";
    }

    private async Task HandleLocalAudioCallbackAsync(long chatId, string data, TelegramRole role)
    {
        if (_botService is null) return;
        if (role == TelegramRole.Listener)
        {
            await _botService.SendMessageAsync(chatId, "Your Listener role is read-only.").ConfigureAwait(false);
            return;
        }
        string message;
        try { message = RunLocalAudioAction(data, role); }
        catch (Exception ex) { message = "Local audio error: " + SecretRedactor.Sanitize(ex.Message); }
        await _botService.SendLocalMenuAsync(chatId, message, role).ConfigureAwait(false);
    }

    private string RunLocalAudioAction(string data, TelegramRole role)
    {
        const string emptyText = "The local audio playlist is empty.\nSend or forward audio files to this chat to add them.";
        lock (_sync)
        {
            switch (data)
            {
                case "loc:play":
                    if (_localAudio.Count == 0) return emptyText;
                    if (_localPlaying) EnsureEngineInitialized().Play();
                    else PlayLocalIndexLocked(Math.Max(_localIndex, 0));
                    StateChanged?.Invoke();
                    return "Local audio: playing.";
                case "loc:pause":
                    EnsureEngineInitialized().Pause();
                    return "Playback paused.";
                case "loc:stop":
                    EnsureEngineInitialized().Stop();
                    return "Playback stopped.";
                case "loc:next":
                    if (_localAudio.Count == 0) return emptyText;
                    PlayLocalIndexLocked((_localIndex + 1) % _localAudio.Count);
                    StateChanged?.Invoke();
                    return "Local audio: next track.";
                case "loc:prev":
                    if (_localAudio.Count == 0) return emptyText;
                    PlayLocalIndexLocked(((_localIndex - 1) % _localAudio.Count + _localAudio.Count) % _localAudio.Count);
                    StateChanged?.Invoke();
                    return "Local audio: previous track.";
                case "loc:volup":
                {
                    var eng = EnsureEngineInitialized();
                    eng.Volume = Math.Min(100, eng.Volume + 10);
                    return $"Volume {eng.Volume}%.";
                }
                case "loc:voldown":
                {
                    var eng = EnsureEngineInitialized();
                    eng.Volume = Math.Max(0, eng.Volume - 10);
                    return $"Volume {eng.Volume}%.";
                }
                case "loc:now":
                    return "Now playing: " + _nowTitle;
                case "loc:list":
                    if (_localAudio.Count == 0) return emptyText;
                    var lines = _localAudio.Take(20).Select((track, index) =>
                    {
                        var title = track.Title.Length > 80 ? track.Title[..80] + "…" : track.Title;
                        return $"{(_localPlaying && index == _localIndex ? "▶" : $"{index + 1}.")} {title}";
                    });
                    var suffix = _localAudio.Count > 20 ? $"\n...and {_localAudio.Count - 20} more" : "";
                    return "Local audio playlist:\n" + string.Join("\n", lines) + suffix;
                case "loc:clear":
                    if (role != TelegramRole.Admin) return "Only the administrator can clear the local audio list.";
                    ClearLocalAudioLocked();
                    StateChanged?.Invoke();
                    return "Local audio list cleared.";
                default:
                    return "Unknown local audio action.";
            }
        }
    }

    private void ClearLocalAudioLocked()
    {
        if (_localPlaying)
        {
            EnsureEngineInitialized().Stop();
            _localPlaying = false;
            _nowTitle = "Nothing playing";
            _nowSubtitle = "Add a local audio file to begin";
        }
        var files = _localAudio.Select(t => t.FilePath).ToList();
        _localAudio.Clear();
        _localIndex = -1;
        foreach (var file in files)
        {
            try { File.Delete(file); } catch { }
        }
    }

    private const string OnlineMenuText = "🌐 Online Stream\nChoose an action:";
    private const string LocalMenuText = "💾 Local Audio\nSend or forward audio files to this chat to add them to the local playlist.\nChoose an action:";
    private const string VideoMenuText = "🎬 Videos\nSend or forward a video file to this chat to add it to the shared playlist.\nUse the buttons to control playback:";

    private void AddOnlineResult(long userId, OnlineMediaResult res, string archiveUrl)
    {
        var track = new Track
        {
            Title = res.Title,
            FilePath = res.StreamUrl,
            StreamUrl = res.StreamUrl,
            Kind = res.Kind
        };

        lock (_sync)
        {
            _queue.Add(track);
            if (_queueIndex < 0 && !_localPlaying)
            {
                PlayQueueIndexLocked(_queue.Count - 1);
            }
        }

        if (Uri.TryCreate(archiveUrl, UriKind.Absolute, out var archiveUri) &&
            (archiveUri.Scheme == Uri.UriSchemeHttp || archiveUri.Scheme == Uri.UriSchemeHttps))
        {
            var host = archiveUri.IdnHost.ToLowerInvariant();
            var platform = host == "instagram.com" || host.EndsWith(".instagram.com", StringComparison.Ordinal)
                ? "Instagram"
                : host == "x.com" || host.EndsWith(".x.com", StringComparison.Ordinal) ||
                  host == "twitter.com" || host.EndsWith(".twitter.com", StringComparison.Ordinal)
                    ? "X"
                    : host == "youtube.com" || host.EndsWith(".youtube.com", StringComparison.Ordinal) || host == "youtu.be"
                        ? "YouTube"
                        : "Online";
            AddArchiveEntryLocked(userId, res.Title, archiveUrl, platform);
        }

        StateChanged?.Invoke();
    }

    private async Task HandleBotMediaUploadAsync(long userId, long chatId, TelegramMediaInfo media)
    {
        if (_botService is null) return;
        var role = _botSettings.GetRole(userId);
        if (role is not (TelegramRole.Admin or TelegramRole.Dj)) return;
        if (!media.Supported)
        {
            await _botService.SendMessageAsync(chatId, $"Unsupported media format: {media.FileName}").ConfigureAwait(false);
            return;
        }

        var localDir = Path.Combine(_options.PlayerDataDir, "LocalAudio");
        Directory.CreateDirectory(localDir);
        var savedPath = await _botService.DownloadFileAsync(media.FileId, localDir, media.DisplayTitle, media.Extension).ConfigureAwait(false);
        ReloadLocalAudioLibrary();
        var queued = EnqueueLocalFile(savedPath, media.DisplayTitle);
        await _botService.SendMessageAsync(chatId, $"Saved to Library & queued: {queued.Title} [{queued.Format}]").ConfigureAwait(false);
    }

    private IReadOnlyList<MiniAppArchiveEntry> GetArchiveForUserLocked(long userId)
    {
        return _archives.TryGetValue(userId, out var list)
            ? list.OrderByDescending(e => e.AddedAtUtc).ToList()
            : Array.Empty<MiniAppArchiveEntry>();
    }

    private void AddArchiveEntryLocked(long userId, string title, string url, string platform)
    {
        if (userId <= 0 || string.IsNullOrWhiteSpace(title) || string.IsNullOrWhiteSpace(url)) return;
        lock (_sync)
        {
            if (!_archives.TryGetValue(userId, out var list))
            {
                list = new List<MiniAppArchiveEntry>();
                _archives[userId] = list;
            }
            list.RemoveAll(e => string.Equals(e.Url, url, StringComparison.OrdinalIgnoreCase));
            list.Insert(0, new MiniAppArchiveEntry(title, url, platform, DateTimeOffset.UtcNow));
            if (list.Count > 100) list.RemoveRange(100, list.Count - 100);
            SaveArchivesFrom(_archiveFile, _archives);
        }
    }

    private static void LoadArchivesInto(string path, Dictionary<long, List<MiniAppArchiveEntry>> target)
    {
        try
        {
            if (!File.Exists(path)) return;
            var loaded = System.Text.Json.JsonSerializer.Deserialize<Dictionary<long, List<MiniAppArchiveEntry>>>(File.ReadAllText(path));
            if (loaded is null) return;
            target.Clear();
            foreach (var kv in loaded) target[kv.Key] = kv.Value;
        }
        catch { }
    }

    private static void SaveArchivesFrom(string path, Dictionary<long, List<MiniAppArchiveEntry>> source)
    {
        try
        {
            var dir = Path.GetDirectoryName(path)!;
            Directory.CreateDirectory(dir);
            var tmp = path + ".tmp";
            File.WriteAllText(tmp, System.Text.Json.JsonSerializer.Serialize(source, new System.Text.Json.JsonSerializerOptions { WriteIndented = true }));
            File.Move(tmp, path, overwrite: true);
        }
        catch { }
    }

    private void PlayQueueIndexLocked(int index)
    {
        if (index < 0 || index >= _queue.Count) return;
        _localPlaying = false;
        _queueIndex = index;
        var track = _queue[index];
        _advanceGuard.Reset();

        var eng = EnsureEngineInitialized();
        if (track.IsOnline && !string.IsNullOrWhiteSpace(track.StreamUrl))
            eng.PlayStream(track.StreamUrl);
        else
            eng.PlayFile(track.FilePath);

        _nowTitle = track.Title;
        _nowSubtitle = track.IsOnline ? "Online Stream" : Path.GetFileName(track.FilePath);
        _statusMessage = $"Playing {track.KindLabel.ToLowerInvariant()}: {track.Title}";
    }

    private void PlayLocalIndexLocked(int index)
    {
        if (index < 0 || index >= _localAudio.Count) return;
        _localPlaying = true;
        _localIndex = index;
        var track = _localAudio[index];
        _advanceGuard.Reset();

        EnsureEngineInitialized().PlayFile(track.FilePath);
        _nowTitle = track.Title;
        _nowSubtitle = "Local Audio Library";
        _statusMessage = $"Playing local audio: {track.Title}";
    }

    private void RemoveQueueIndexLocked(int index)
    {
        var wasCurrent = !_localPlaying && index == _queueIndex;
        _queue.RemoveAt(index);
        if (_queue.Count == 0)
        {
            _queueIndex = -1;
            if (wasCurrent)
            {
                EnsureEngineInitialized().Stop();
                _nowTitle = "Nothing playing";
                _nowSubtitle = "Queue is empty";
            }
            return;
        }

        if (wasCurrent)
        {
            var next = Math.Min(index, _queue.Count - 1);
            PlayQueueIndexLocked(next);
        }
        else if (index < _queueIndex)
        {
            _queueIndex--;
        }
    }

    private void MoveQueueItemLocked(int? from, int? to)
    {
        if (from is null || to is null ||
            from < 0 || from >= _queue.Count ||
            to < 0 || to >= _queue.Count ||
            from == to)
        {
            return;
        }

        var current = (_queueIndex >= 0 && _queueIndex < _queue.Count) ? _queue[_queueIndex] : null;
        var item = _queue[from.Value];
        _queue.RemoveAt(from.Value);
        _queue.Insert(to.Value, item);
        if (current is not null)
        {
            _queueIndex = _queue.IndexOf(current);
        }
    }

    private void OnPlaybackEnded()
    {
        if (!_advanceGuard.ShouldAdvance()) return;

        lock (_sync)
        {
            if (_localPlaying)
            {
                if (_localIndex + 1 < _localAudio.Count)
                    PlayLocalIndexLocked(_localIndex + 1);
                else
                    _statusMessage = "Local audio playlist finished.";
            }
            else
            {
                if (_queueIndex + 1 < _queue.Count)
                    PlayQueueIndexLocked(_queueIndex + 1);
                else
                    _statusMessage = "Queue finished.";
            }
        }
        StateChanged?.Invoke();
    }

    private string? ResolveConfiguredBotToken()
    {
        if (!string.IsNullOrWhiteSpace(_activeBotToken)) return _activeBotToken;
        if (!string.IsNullOrWhiteSpace(_options.TelegramBotToken)) return _options.TelegramBotToken;

        try
        {
            var localCfgPath = Path.Combine(_options.PlayerDataDir, "telegram-bot-linux.json");
            if (File.Exists(localCfgPath))
            {
                using var doc = System.Text.Json.JsonDocument.Parse(File.ReadAllText(localCfgPath));
                if (doc.RootElement.TryGetProperty("BotToken", out var t) && !string.IsNullOrWhiteSpace(t.GetString()))
                {
                    return t.GetString()!.Trim();
                }
            }
        }
        catch { }

        return null;
    }

    private static TelegramBotSettings LoadBotSettingsFrom(string path)
    {
        try
        {
            if (!File.Exists(path)) return new TelegramBotSettings();
            var jsonOpts = new System.Text.Json.JsonSerializerOptions
            {
                Converters = { new System.Text.Json.Serialization.JsonStringEnumConverter() }
            };
            return System.Text.Json.JsonSerializer.Deserialize<TelegramBotSettings>(File.ReadAllText(path), jsonOpts)
                   ?? new TelegramBotSettings();
        }
        catch
        {
            return new TelegramBotSettings();
        }
    }

    private static void SaveBotSettingsTo(string path, TelegramBotSettings settings)
    {
        var dir = Path.GetDirectoryName(path)!;
        Directory.CreateDirectory(dir);
        var jsonOpts = new System.Text.Json.JsonSerializerOptions
        {
            WriteIndented = true,
            Converters = { new System.Text.Json.Serialization.JsonStringEnumConverter() }
        };
        File.WriteAllText(path, System.Text.Json.JsonSerializer.Serialize(settings, jsonOpts));
    }

    private static void EnsureCanControl(TelegramRole role)
    {
        if (role == TelegramRole.Listener)
            throw new UnauthorizedAccessException("Listener role is read-only.");
    }

    private static void ValidateOnlineSourceUrl(string value)
    {
        if (value.Length > 2048 ||
            !Uri.TryCreate(value, UriKind.Absolute, out var uri) ||
            (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
        {
            throw new ArgumentException("Enter a valid YouTube, Instagram, or X http/https link.");
        }

        var host = uri.IdnHost.ToLowerInvariant();
        var allowed = host == "youtu.be" || host == "youtube.com" || host.EndsWith(".youtube.com", StringComparison.Ordinal)
                      || host == "instagram.com" || host.EndsWith(".instagram.com", StringComparison.Ordinal)
                      || host == "x.com" || host.EndsWith(".x.com", StringComparison.Ordinal)
                      || host == "twitter.com" || host.EndsWith(".twitter.com", StringComparison.Ordinal);
        if (!allowed)
            throw new ArgumentException("Only YouTube, Instagram, and X links are supported.");
    }

    public async ValueTask DisposeAsync()
    {
        if (_disposed) return;
        _disposed = true;
        await StopTelegramBotAsync().ConfigureAwait(false);
        try { _botService?.Dispose(); } catch { }
        try { _clubWatcher.Dispose(); } catch { }
        if (_ownsEngine) _engine?.Dispose();
    }

    public void Dispose()
    {
        DisposeAsync().AsTask().GetAwaiter().GetResult();
    }
}
