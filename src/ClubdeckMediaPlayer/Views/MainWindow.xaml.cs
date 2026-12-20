using System.IO;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;
using ClubdeckMediaPlayer.Models;
using ClubdeckMediaPlayer.Services;
using Microsoft.Win32;

namespace ClubdeckMediaPlayer.Views;

public partial class MainWindow : Window
{
    private readonly AudioPlayerService _audio = new();
    private readonly OnlineMediaService _online = new();
    private readonly TelegramBotService _telegram = new();
    private readonly ClubWatcherService _clubWatcher = new();
    private readonly MediaMetadataService _metadata = new();
    private readonly PlaybackAdvanceGuard _advanceGuard = new();
    private readonly CancellationTokenSource _lifetime = new();
    private readonly ClubWatchSettings _clubSettings = ClubWatchSettings.Load();
    private readonly ClubPingSettings _pingSettings = ClubPingSettings.Load();
    private readonly TelegramBotSettings _telegramSettings = TelegramBotSettings.Load();
    private readonly TelegramMiniAppSettings _miniAppSettings = TelegramMiniAppSettings.Load();
    private readonly MiniAppArchiveStore _miniAppArchive = new();
    private readonly PlayerWebSocketHost _webSocketHost = new();
    private readonly CloudflareTunnelService _cloudflareTunnel = new();
    private TelegramMiniAppHost _miniAppHost = new();
    private readonly ConnectionManager _connectionManager;
    private RoomCommandService? _roomCommands;
    private readonly ObservableCollection<Track> _playlist = new();
    private readonly ObservableCollection<double> _equalizerLevels = new();
    private readonly Random _equalizerRandom = new();
    private readonly DispatcherTimer _timer;
    private bool _isSeeking;
    private bool _loadingOutputDevices;
    private readonly Dictionary<long, string> _telegramPendingInput = new();
    private readonly List<Track> _localAudio = new();
    private int _localIndex = -1;
    private bool _localPlaying;
    private Track? _currentTrack;
    private bool _isVideoActive;
    private bool _isFullscreen;
    private bool _advancing;
    private bool? _muteUiState;
    private WindowStyle _fullscreenPreviousStyle;
    private WindowState _fullscreenPreviousState;
    private ResizeMode _fullscreenPreviousResizeMode;
    private Thickness _fullscreenPreviousMargin;
    private Thickness _fullscreenPreviousPadding;
    private Thickness _fullscreenPreviousBorderThickness;
    private GridLength _fullscreenPreviousSideGapWidth;
    private GridLength _fullscreenPreviousSidePanelWidth;
    private GridLength _fullscreenPreviousPlaybackColumnWidth;
    private CornerRadius _fullscreenPreviousCornerRadius;
    private double _fullscreenPreviousMaxWidth;
    private double _fullscreenPreviousMaxHeight;
    private const int EqualizerBarCount = 24;
    private const string OnlineMenuText = "🌐 Online Stream\nChoose an action:";
    private const string LocalMenuText = "💾 Local Audio\nSend or forward audio files to this chat to add them to the local playlist.\nChoose an action:";
    private const string VideoMenuText = "🎬 Videos\nSend or forward a video file to this chat to add it to the shared playlist.\nUse the buttons to control playback:";

    public MainWindow()
    {
        InitializeComponent();
        FitWindowToWorkArea();
        PlaylistList.ItemsSource = _playlist;
        for (var index = 0; index < EqualizerBarCount; index++) _equalizerLevels.Add(5);
        EqualizerBars.ItemsSource = _equalizerLevels;
        _timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(350) };
        _timer.Tick += Timer_Tick;
        _timer.Start();
        _audio.PlaybackEnded += Audio_PlaybackEnded;
        _audio.PlaybackFailed += Audio_PlaybackFailed;
        VolumeSlider.Value = _audio.Volume;
        UpdateMuteUi();
        TelegramAdminIdBox.Text = _telegramSettings.AdminUserId > 0 ? _telegramSettings.AdminUserId.ToString() : "";
        MiniAppPublicUrlBox.Text = _miniAppSettings.PublicUrl;
        MiniAppPortBox.Text = _miniAppSettings.Port.ToString();
        MiniAppStatus.Text = string.IsNullOrWhiteSpace(_miniAppSettings.PublicUrl)
            ? "Enter a public HTTPS URL to enable the Mini App button in Telegram."
            : $"Configured: {_miniAppSettings.PublicUrl} (auto-start on launch)";
        PingAllowedUsersBox.Text = string.Join("; ", _pingSettings.AllowedDisplayNames);
        PingMonitorStatusText.Text = _pingSettings.Active ? "Saved as enabled. Start the bot to resume monitoring." : "Ping monitor is stopped.";

        _connectionManager = new ConnectionManager(
            _cloudflareTunnel,
            _webSocketHost,
            _miniAppHost,
            _telegram,
            _miniAppSettings);
        _connectionManager.SetDelegates(ReadMiniAppStateAsync, ExecuteMiniAppActionAsync);
        _connectionManager.StateChanged += OnConnectionStateChanged;

        ConfigurePlayerWebSocket();
        LoadOutputDevices();

        Loaded += async (_, _) =>
        {
            AttachVideoView();
            await _connectionManager.StartAsync();
        };
        Closed += async (_, _) => await OnApplicationClosingAsync();
    }

    private void AttachVideoView()
    {
        // LibVLCSharp.WPF renders into a child HWND provided by VideoView. Attaching after the
        // window is loaded guarantees the handle exists before the first video is played.
        try
        {
            VideoViewControl.MediaPlayer = _audio.Player;
        }
        catch (Exception ex)
        {
            StatusText.Text = "Video output could not be initialised: " + ex.Message;
        }
    }

    private void ConfigurePlayerWebSocket()
    {
        _webSocketHost.StateProvider = BuildPlayerState;
        _webSocketHost.CommandHandler = HandlePlayerWebSocketCommandAsync;
        _webSocketHost.Changed += () => Dispatcher.BeginInvoke(new Action(UpdatePlayerWebSocketUi));

        _clubWatcher.PingObserved += observation => _webSocketHost.PublishPingObserved(observation);
        _clubWatcher.PingOutcomeReported += outcome => _webSocketHost.PublishPingOutcome(outcome);
        _clubWatcher.MonitorStatusChanged += status => _webSocketHost.PublishMonitorStatus(status);
        _clubWatcher.RoomStatusChanged += status => _webSocketHost.PublishRoomStatus(status);

        UpdatePlayerWebSocketUi();
    }

    private void OnConnectionStateChanged(string component, ConnectionState state, string? message)
    {
        Dispatcher.BeginInvoke(() =>
        {
            UpdateConnectionIndicators(component, state, message);
            if (!string.IsNullOrWhiteSpace(message))
            {
                StatusText.Text = message;
            }
        });
    }

    private void UpdateConnectionIndicators(string component, ConnectionState state, string? message)
    {
        if (WebSocketIndicator is null) return;

        switch (component)
        {
            case "WebSocket":
                UpdateWebSocketIndicator(state, message);
                UpdatePlayerWebSocketUi();
                break;
            case "MiniApp":
                MiniAppStatus.Text = message ?? (state == ConnectionState.Connected ? "Mini App server running" : state.ToString());
                break;
            case "Tunnel":
                if (!string.IsNullOrWhiteSpace(message)) MiniAppStatus.Text = message;
                break;
            case "PublicEndpoint":
                if (!string.IsNullOrWhiteSpace(message)) MiniAppStatus.Text = message;
                break;
        }
    }

    private void UpdateWebSocketIndicator(ConnectionState state, string? message)
    {
        if (WebSocketIndicator is null) return;

        string color = state switch
        {
            ConnectionState.Connected => "#4CAF50",       // Green
            ConnectionState.Connecting or ConnectionState.Reconnecting => "#FFC107", // Yellow
            ConnectionState.Failed or ConnectionState.Disconnected => "#F44336",   // Red
            _ => "#9E9E9E"
        };

        string tooltip = state switch
        {
            ConnectionState.Connected => "🟢 WebSocket Connected",
            ConnectionState.Connecting => "🟡 WebSocket Connecting",
            ConnectionState.Reconnecting => "🟡 WebSocket Reconnecting",
            ConnectionState.Failed => "🔴 WebSocket Failed",
            ConnectionState.Disconnected => "🔴 WebSocket Disconnected",
            _ => "WebSocket Unknown"
        };

        if (!string.IsNullOrWhiteSpace(message))
        {
            tooltip += $"\n{message}";
        }

        WebSocketIndicator.Fill = new System.Windows.Media.SolidColorBrush(
            (System.Windows.Media.Color)System.Windows.Media.ColorConverter.ConvertFromString(color));
        WebSocketIndicator.ToolTip = tooltip;
    }

    private async Task OnApplicationClosingAsync()
    {
        _timer.Stop();
        try { _lifetime.Cancel(); } catch { }

        try { VideoViewControl.MediaPlayer = null; } catch { }
        _audio.PlaybackEnded -= Audio_PlaybackEnded;
        _audio.PlaybackFailed -= Audio_PlaybackFailed;

        await _connectionManager.StopAsync();
        await _telegram.StopAsync();
        _telegram.Dispose();
        _clubWatcher.Dispose();
        _audio.Dispose();
        _lifetime.Dispose();
    }

    private void UpdatePlayerWebSocketUi()
    {
        if (WebSocketUrlBox is null) return;
        WebSocketUrlBox.Text = _webSocketHost.Url;
        WebSocketTokenBox.Text = _webSocketHost.AccessToken;
        WebSocketReadyText.Text = _webSocketHost.IsReady
            ? "READY — WebSocket verified"
            : _webSocketHost.IsVerified ? "Listening — verified" : "Not ready yet";
        WebSocketStatusText.Text = _webSocketHost.Status;
        WebSocketClientsText.Text = $"Connected clients: {_webSocketHost.ConnectedClients}";
        WebSocketLastEventText.Text = "Last event: " +
            (string.IsNullOrWhiteSpace(_webSocketHost.LastEventSummary) ? "none" : _webSocketHost.LastEventSummary);
        WebSocketLastAckText.Text = "Last acknowledgement: " +
            (string.IsNullOrWhiteSpace(_webSocketHost.LastAckSummary) ? "none" : _webSocketHost.LastAckSummary);
    }

    private object BuildPlayerState()
    {
        var allowed = GetAllowedDisplayNamesSnapshot();

        return new
        {
            app = "Clubdeck Media Player",
            version = "0.9.4",
            telegramBotRunning = _telegram.IsRunning,
            pingMonitorRunning = _clubWatcher.IsPingMonitorRunning,
            pingMonitorStatus = _clubWatcher.PingMonitorStatus,
            roomWorkflowRunning = _clubWatcher.IsRoomWorkflowRunning,
            roomWorkflowStatus = _clubWatcher.RoomWorkflowStatus,
            allowedDisplayNames = allowed,
            audio = new
            {
                playing = _audio.IsPlaying,
                volume = _audio.Volume,
                muted = _audio.IsMuted,
                lengthMs = _audio.Length,
                position = _audio.Position
            },
            video = new
            {
                isVideo = _isVideoActive,
                hasVideoTrack = _audio.HasVideoTrack,
                fullscreen = _isFullscreen,
                title = _currentTrack?.Title
            },
            webSocket = new
            {
                url = _webSocketHost.Url,
                ready = _webSocketHost.IsReady,
                verified = _webSocketHost.IsVerified,
                clients = _webSocketHost.ConnectedClients
            }
        };
    }

    private string[] GetAllowedDisplayNamesSnapshot()
    {
        try { return _pingSettings.AllowedDisplayNames.ToArray(); }
        catch { return Array.Empty<string>(); }
    }

    private async Task<object> HandlePlayerWebSocketCommandAsync(PlayerWebSocketCommand command)
    {
        switch (command.Action.Trim().ToLowerInvariant())
        {
            case "state.get":
                return BuildPlayerState();
            case "ping.status":
                return new
                {
                    running = _clubWatcher.IsPingMonitorRunning,
                    status = _clubWatcher.PingMonitorStatus,
                    allowedDisplayNames = GetAllowedDisplayNamesSnapshot()
                };
            case "room.status":
                return new
                {
                    running = _clubWatcher.IsRoomWorkflowRunning,
                    status = _clubWatcher.RoomWorkflowStatus
                };
            case "ping.start":
                await Dispatcher.InvokeAsync(() =>
                {
                    SavePingAllowedUsersFromInput();
                    StartClubPingMonitor();
                    PingMonitorStatusText.Text = _clubWatcher.PingMonitorStatus;
                });
                return new { started = true, status = _clubWatcher.PingMonitorStatus };
            case "ping.stop":
                await Dispatcher.InvokeAsync(() =>
                {
                    _clubWatcher.StopPingMonitor();
                    _pingSettings.Active = false;
                    _pingSettings.Save();
                    // Keep the visible monitor state identical to the authoritative state, so a
                    // remote stop can never leave the UI claiming the monitor is still running.
                    PingMonitorStatusText.Text = _clubWatcher.PingMonitorStatus;
                });
                return new { started = false, status = "Stopped. Saved allowlist retained." };
            case "room.cancel":
                return new { cancelled = _clubWatcher.CancelRoomJoinWorkflow() };
            default:
                throw new InvalidOperationException("Unknown action: " + command.Action);
        }
    }

    private void CopyWebSocketUrl_Click(object sender, RoutedEventArgs e) =>
        CopyToClipboard(_webSocketHost.Url, "WebSocket URL copied.");

    private void CopyWebSocketToken_Click(object sender, RoutedEventArgs e) =>
        CopyToClipboard(_webSocketHost.AccessToken, "WebSocket access token copied. Keep it private.");

    private void CopyToClipboard(string value, string message)
    {
        try
        {
            Clipboard.SetText(value);
            StatusText.Text = message;
        }
        catch (Exception ex)
        {
            StatusText.Text = "Clipboard unavailable: " + ex.Message;
        }
    }

    private async void VerifyWebSocket_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            await _webSocketHost.VerifyAsync();
            UpdatePlayerWebSocketUi();
            StatusText.Text = "WebSocket verification passed.";
        }
        catch (Exception ex)
        {
            WebSocketReadyText.Text = "Verification failed.";
            WebSocketStatusText.Text = ex.Message;
            StatusText.Text = "WebSocket verification failed.";
        }
    }

    private async void RestartWebSocket_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            WebSocketReadyText.Text = "Restarting WebSocket server…";
            await _webSocketHost.StopAsync();
            await _webSocketHost.StartAsync();
            await _webSocketHost.VerifyAsync();
            UpdatePlayerWebSocketUi();
            StatusText.Text = _webSocketHost.IsVerified ? "WebSocket bridge restarted and verified." : "WebSocket bridge restarted but verification failed.";
        }
        catch (Exception ex)
        {
            WebSocketReadyText.Text = "Restart failed.";
            WebSocketStatusText.Text = ex.Message;
            StatusText.Text = "WebSocket bridge restart failed.";
        }
    }

    private void SendWebSocketTestEvent_Click(object sender, RoutedEventArgs e)
    {
        _webSocketHost.PublishSyntheticTestEvent();
        StatusText.Text = "Synthetic WebSocket test event sent.";
    }


    private void FitWindowToWorkArea()
    {
        // Size against the Windows work area in WPF device-independent units so the whole
        // player remains visible on shorter displays. The window remains normally resizable.
        var workArea = SystemParameters.WorkArea;
        Width = Math.Min(1160, workArea.Width * 0.94);
        Height = Math.Min(740, workArea.Height * 0.92);
        MinWidth = Math.Min(900, Width);
        MinHeight = Math.Min(600, Height);
        MaxWidth = workArea.Width;
        MaxHeight = workArea.Height;
        WindowStartupLocation = WindowStartupLocation.CenterScreen;
    }

    private void LoadOutputDevices()
    {
        _loadingOutputDevices = true;
        try
        {
            var devices = _audio.GetOutputDevices();
            OutputDeviceCombo.ItemsSource = devices;

            var voicemeeterDevice = devices.FirstOrDefault(device =>
                device.Name.Contains("Voicemeeter Input", StringComparison.OrdinalIgnoreCase) ||
                device.Name.Contains("Voicemeeter VAIO", StringComparison.OrdinalIgnoreCase));

            if (voicemeeterDevice is not null)
            {
                OutputDeviceCombo.SelectedItem = voicemeeterDevice;
                _audio.SetOutputDevice(voicemeeterDevice.DeviceIdentifier);
                OutputDeviceHint.Text = "Voicemeeter device detected. B1 must be enabled on the VAIO strip.";
                StatusText.Text = "Voicemeeter output selected. Play a track to test Clubdeck routing.";
            }
            else if (devices.Count > 0)
            {
                OutputDeviceCombo.SelectedIndex = 0;
                OutputDeviceHint.Text = "Voicemeeter was not found in LibVLC's device list. Choose it manually if available.";
                StatusText.Text = $"Found {devices.Count} audio output device(s).";
            }
            else
            {
                OutputDeviceHint.Text = "LibVLC did not return an output-device list. Playback may still use the Windows default device.";
                StatusText.Text = "No selectable output devices were reported by LibVLC.";
            }
        }
        catch (Exception ex)
        {
            OutputDeviceHint.Text = "Could not enumerate audio devices: " + ex.Message;
            StatusText.Text = "Audio device detection failed.";
        }
        finally
        {
            _loadingOutputDevices = false;
        }
    }

    private void RefreshOutputDevices_Click(object sender, RoutedEventArgs e)
    {
        LoadOutputDevices();
    }

    private void OutputDeviceCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_loadingOutputDevices || OutputDeviceCombo.SelectedItem is not AudioOutputDeviceOption device)
            return;

        try
        {
            _audio.SetOutputDevice(device.DeviceIdentifier);
            OutputDeviceHint.Text = "Selected: " + device.Name + ". If music does not reach Clubdeck, verify B1 routing in Voicemeeter.";
            StatusText.Text = "Audio output changed to: " + device.Name;
        }
        catch (Exception ex)
        {
            StatusText.Text = "Could not select output: " + ex.Message;
            MessageBox.Show(this, ex.Message, "Audio output error", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private async void AddFiles_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFileDialog
        {
            Title = "Add audio or video files", Multiselect = true,
            Filter = MediaFormatCatalog.MediaFilter
        };
        if (dialog.ShowDialog(this) != true) return;

        var added = new List<Track>();
        foreach (var path in dialog.FileNames)
        {
            var kind = MediaFormatCatalog.DetectKind(path);
            var track = new Track
            {
                Title = Path.GetFileNameWithoutExtension(path),
                FilePath = path,
                Kind = kind,
                DurationText = ""
            };
            if (track.IsVideo) track.ThumbnailPath = _metadata.FindThumbnail(path);
            _playlist.Add(track);
            added.Add(track);
        }

        var videoCount = added.Count(track => track.IsVideo);
        StatusText.Text = added.Count == videoCount
            ? $"{added.Count} video file(s) added. Reading durations…"
            : $"{added.Count} file(s) added ({videoCount} video). Reading durations…";
        if (PlaylistList.SelectedIndex < 0 && _playlist.Count > 0) PlaylistList.SelectedIndex = 0;

        await EnrichTracksAsync(added);
    }

    /// <summary>
    /// Reads real durations and corrects container guesses off the UI thread. A failure only
    /// leaves the duration blank; the file can still be played and LibVLC will report errors.
    /// </summary>
    private async Task EnrichTracksAsync(IEnumerable<Track> tracks)
    {
        var token = _lifetime.Token;
        foreach (var track in tracks.ToList())
        {
            if (track.IsOnline || token.IsCancellationRequested) continue;
            try
            {
                var probe = await _audio.ProbeAsync(track.FilePath, token);
                if (token.IsCancellationRequested) return;

                if (track.DurationText.Length == 0)
                    track.DurationText = MediaFormatCatalog.FormatDuration(probe.Duration);
                if (probe.HasVideo) track.Kind = MediaKind.Video;
                if (track.IsVideo && string.IsNullOrWhiteSpace(track.ThumbnailPath))
                    track.ThumbnailPath = _metadata.FindThumbnail(track.FilePath);
            }
            catch (OperationCanceledException) { return; }
            catch { }
        }
    }

    private void PlaylistList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (PlaylistList.SelectedItem is not Track track) return;
        PlayTrack(track);
    }

    private void PlayTrack(Track track)
    {
        try
        {
            if (track.IsOnline) _audio.PlayStream(track.StreamUrl!);
            else _audio.PlayFile(track.FilePath);

            _localPlaying = false;
            _currentTrack = track;
            _advanceGuard.Reset();
            ApplyTrackPresentation(track);
            PlayPauseButton.Content = "Ⅱ Pause";
            UpdateMuteUi();
            StatusText.Text = $"Playing {(track.IsVideo ? "video" : "audio")}. Output: " + (OutputDeviceCombo.SelectedItem?.ToString() ?? "LibVLC default");

            if (track.IsVideo) _ = CaptureVideoThumbnailAsync(track);
        }
        catch (Exception ex)
        {
            _audio.Stop();
            StatusText.Text = "Playback error: " + ex.Message;
            MessageBox.Show(this, ex.Message, "Could not play media", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    /// <summary>
    /// Switches the main display between the LibVLC video surface and the audio artwork panel.
    /// The VideoView content is removed (null) while a video plays so WPF never covers the
    /// video HWND. Audio output routing is untouched because the same MediaPlayer keeps playing.
    /// </summary>
    private void ApplyTrackPresentation(Track? track)
    {
        var isVideo = track?.IsVideo == true;
        _isVideoActive = isVideo;

        try { VideoViewControl.Content = isVideo ? null : AudioStageOverlay; }
        catch { }

        KindBadgeText.Text = isVideo ? "VIDEO" : "AUDIO";
        KindBadge.Background = new System.Windows.Media.SolidColorBrush(
            (System.Windows.Media.Color)System.Windows.Media.ColorConverter.ConvertFromString(isVideo ? "#3A2C1A" : "#2A3550"));
        KindBadgeText.Foreground = new System.Windows.Media.SolidColorBrush(
            (System.Windows.Media.Color)System.Windows.Media.ColorConverter.ConvertFromString(isVideo ? "#FFC06A" : "#9AA9BF"));

        NowPlayingSubtitle.Text = track is null
            ? "Add a local audio or video file to begin"
            : track.IsOnline
                ? $"{track.Format} • Online {(isVideo ? "video" : "audio")}"
                : $"{track.Format} • Local {(isVideo ? "video" : "audio")}" + (string.IsNullOrWhiteSpace(track.DurationText) ? "" : $" • {track.DurationText}");

        NowPlayingTitle.Text = track?.Title ?? "Nothing playing";

        if (!isVideo && _isFullscreen) SetFullscreen(false);
    }

    private async Task CaptureVideoThumbnailAsync(Track track)
    {
        if (track.IsOnline || !track.IsVideo || _currentTrack != track) return;
        try
        {
            var thumbnailPath = _metadata.FindThumbnail(track.FilePath) ?? _metadata.GetThumbnailPath(track.FilePath);
            if (File.Exists(thumbnailPath))
            {
                track.ThumbnailPath = thumbnailPath;
                return;
            }

            // Give the video output a moment to present a real frame before taking a snapshot.
            await Task.Delay(1500, _lifetime.Token);
            if (_currentTrack != track || !_audio.IsPlaying) return;

            var captured = await Task.Run(() => _audio.TakeSnapshot(thumbnailPath), _lifetime.Token);
            if (!captured && !File.Exists(thumbnailPath)) return;

            for (var attempt = 0; attempt < 15 && !File.Exists(thumbnailPath); attempt++)
                await Task.Delay(100, _lifetime.Token);

            if (File.Exists(thumbnailPath)) track.ThumbnailPath = thumbnailPath;
        }
        catch (OperationCanceledException) { }
        catch { }
    }

    private async void AddOnlineUrl_Click(object sender, RoutedEventArgs e)
    {
        var url = OnlineUrlBox.Text.Trim();
        if (string.IsNullOrWhiteSpace(url)) { StatusText.Text = "Paste a media URL first."; return; }
        await AddOnlineResultAsync(() => _online.ResolveUrlAsync(url));
    }

    private async void SearchOnline_Click(object sender, RoutedEventArgs e)
    {
        var query = OnlineSearchBox.Text.Trim();
        if (string.IsNullOrWhiteSpace(query)) { StatusText.Text = "Enter a YouTube search phrase first."; return; }
        await AddOnlineResultAsync(() => _online.SearchAsync(query));
    }

    private async void OpenClubhouseRoom_Click(object sender, RoutedEventArgs e)
    {
        var url = ClubhouseRoomUrlBox.Text.Trim();
        try
        {
            var message = await _clubWatcher.StartRoomJoinWorkflowAsync(url, status =>
                Dispatcher.BeginInvoke(new Action(() =>
                {
                    StatusText.Text = "Clubhouse: " + status;
                    ClubhouseWorkflowStatusText.Text = status;
                })));
            StatusText.Text = message;
            ClubhouseWorkflowStatusText.Text = _clubWatcher.RoomWorkflowStatus;
        }
        catch (Exception ex)
        {
            StatusText.Text = "Clubhouse room error: " + ex.Message;
            MessageBox.Show(this, ex.Message, "Clubhouse room", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private void CancelClubhouseWorkflow_Click(object sender, RoutedEventArgs e)
    {
        var cancelled = _clubWatcher.CancelRoomJoinWorkflow(status =>
            Dispatcher.BeginInvoke(new Action(() =>
            {
                StatusText.Text = "Clubhouse: " + status;
                ClubhouseWorkflowStatusText.Text = status;
            })));
        if (!cancelled) StatusText.Text = "No active Clubhouse room workflow.";
    }

    private async Task AddOnlineResultAsync(Func<Task<OnlineMediaResult>> resolver)
    {
        StatusText.Text = "Resolving online media...";
        try
        {
            var result = await resolver();
            AddRemoteTrackToQueue(result);
            PlaylistList.SelectedIndex = _playlist.Count - 1;
            StatusText.Text = "Online media added and playback started.";
        }
        catch (Exception ex)
        {
            StatusText.Text = "Online media error: " + ex.Message;
            MessageBox.Show(this, ex.Message, "Online media", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private async void StartTelegramBot_Click(object sender, RoutedEventArgs e)
    {
        var token = TelegramTokenBox.Password.Trim();
        if (string.IsNullOrWhiteSpace(token))
        {
            StatusText.Text = "Enter the Telegram bot token first.";
            return;
        }
        if (!long.TryParse(TelegramAdminIdBox.Text.Trim(), out var adminId) || adminId <= 0)
        {
            StatusText.Text = "Enter your numeric Telegram user ID as the bot administrator.";
            return;
        }

        var publicUrl = MiniAppPublicUrlBox.Text.Trim();
        if (!string.IsNullOrWhiteSpace(publicUrl) &&
            (!Uri.TryCreate(publicUrl, UriKind.Absolute, out var miniAppUri) || miniAppUri.Scheme != Uri.UriSchemeHttps))
        {
            MiniAppStatus.Text = "The Mini App URL must be a public HTTPS URL. The bot can still start without it.";
            publicUrl = "";
        }

        var port = 8787;
        if (!string.IsNullOrWhiteSpace(MiniAppPortBox.Text) &&
            (!int.TryParse(MiniAppPortBox.Text.Trim(), out port) || port is < 1024 or > 65535))
        {
            MiniAppStatus.Text = "Choose an API port between 1024 and 65535.";
            return;
        }

        try
        {
            _telegramSettings.AdminUserId = adminId;
            _telegramSettings.Users[adminId] = TelegramRole.Admin;
            _telegramSettings.Save();

            _miniAppSettings.PublicUrl = publicUrl;
            _miniAppSettings.Port = port;
            _miniAppSettings.Save();
            _telegram.MiniAppUrl = string.IsNullOrWhiteSpace(publicUrl) ? null : publicUrl;

            // Bot API endpoint settings are read on every start so an edited
            // telegram-bot-api.json takes effect without restarting the app.
            var apiSettings = TelegramApiSettings.Load();
            _telegram.ApiBaseUrl = apiSettings.ApiBaseUrl;

            TelegramBotStatus.Text = "Connecting...";
            await _telegram.StartAsync(token, HandleTelegramMessageAsync, HandleTelegramCallbackAsync, message =>
                Dispatcher.BeginInvoke(new Action(() =>
                {
                    TelegramBotStatus.Text = message;
                    StatusText.Text = message;
                })), HandleTelegramMediaAsync);

            TelegramBotStatus.Text = "Connected. Bot is listening.";
            StatusText.Text = "Telegram remote control is online.";

            if (!string.IsNullOrWhiteSpace(publicUrl))
            {
                try { await _telegram.SetChatMenuButtonAsync(); }
                catch (Exception ex) { MiniAppStatus.Text = "Menu button update failed: " + ex.Message; }

                await _connectionManager.StartMiniAppStackIfNeededAsync();
            }
            else
            {
                MiniAppStatus.Text = "Enter a public HTTPS URL to enable the Mini App button in Telegram.";
            }

            if (_clubSettings.Active && !string.IsNullOrWhiteSpace(_clubSettings.ClubName)) StartClubWatcher();
            if (_pingSettings.Active && _pingSettings.AllowedDisplayNames.Count > 0)
            {
                try { StartClubPingMonitor(); }
                catch (Exception pingException)
                {
                    PingMonitorStatusText.Text = "Saved Ping monitor could not resume: " + pingException.Message;
                }
            }
        }
        catch (Exception ex)
        {
            TelegramBotStatus.Text = "Connection failed: " + ex.Message;
            StatusText.Text = "Telegram setup failed.";
            MessageBox.Show(this, ex.Message, "Telegram bot", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private async void StopTelegramBot_Click(object sender, RoutedEventArgs e)
    {
        _clubWatcher.StopPingMonitor();
        await StopMiniAppHostAsync();
        await _telegram.StopAsync();
        TelegramBotStatus.Text = "Bot stopped.";
        MiniAppStatus.Text = "Mini App API stopped.";
        StatusText.Text = "Telegram remote control stopped.";
    }

    private async Task HandleTelegramMessageAsync(long userId, long chatId, string text)
    {
        var parts = text.Trim().Split(' ', 2, StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length == 0) return;
        var command = parts[0].Split('@')[0].ToLowerInvariant();
        var argument = parts.Length > 1 ? parts[1].Trim() : "";
        var role = _telegramSettings.GetRole(userId);

        if (_telegramPendingInput.Remove(userId, out var pending) && role is TelegramRole.Admin or TelegramRole.Dj)
        {
            var action = pending;
            if (action == "search")
                await HandleTelegramMessageAsync(userId, chatId, "/search " + text.Trim());
            else if (action == "watch")
                await HandleTelegramMessageAsync(userId, chatId, "/watch " + text.Trim());
            else
                await HandleTelegramMessageAsync(userId, chatId, "/add " + text.Trim());
            if (action is "search" or "add") await _telegram.SendOnlineMenuAsync(chatId, OnlineMenuText);
            return;
        }

        if (command is "/start" or "/help")
        {
            var intro = role is null
                ? $"Clubdeck Media Player\nYour Telegram ID: {userId}\nYou are not authorized yet. Ask the bot administrator to run /allow {userId} dj."
                : BuildTelegramHelp(role.Value);
            if (role is null) await _telegram.SendMessageAsync(chatId, intro);
            else await _telegram.SendMenuAsync(chatId, "Clubdeck Media Player\nChoose an action:", role);
            return;
        }
        if (command == "/whoami")
        {
            await _telegram.SendMessageAsync(chatId, $"Your Telegram user ID: {userId}\nAccess: {role?.ToString() ?? "Not authorized"}");
            return;
        }
        if (role is null)
        {
            await _telegram.SendMessageAsync(chatId, $"Access denied. Your Telegram ID is {userId}. Ask the administrator to authorize you.");
            return;
        }
        if (command == "/room")
        {
            if (role == TelegramRole.Listener)
            {
                await _telegram.SendMessageAsync(chatId, "Your Listener role is read-only. Ask an administrator for DJ access to join Clubhouse rooms.");
                return;
            }
            try
            {
                var message = await _clubWatcher.StartRoomJoinWorkflowAsync(argument, status =>
                {
                    _ = _telegram.SendMessageAsync(chatId, "Clubhouse: " + status);
                });
                await _telegram.SendMessageAsync(chatId, message);
            }
            catch (Exception ex)
            {
                await _telegram.SendMessageAsync(chatId, "Could not start Clubhouse room workflow: " + ex.Message);
            }
            return;
        }
        if (command == "/roomcancel")
        {
            if (role == TelegramRole.Listener)
            {
                await _telegram.SendMessageAsync(chatId, "Your Listener role is read-only.");
                return;
            }
            var cancelled = _clubWatcher.CancelRoomJoinWorkflow();
            await _telegram.SendMessageAsync(chatId, cancelled ? "Clubhouse room workflow cancellation requested." : "No active Clubhouse room workflow.");
            return;
        }

        if (RoomCommandService.IsRoomCommand(command))
        {
            if (role == TelegramRole.Listener)
            {
                await _telegram.SendMessageAsync(chatId, "Your Listener role is read-only. Ask an administrator for DJ access.");
                return;
            }
            _roomCommands ??= new RoomCommandService(
                (roomChatId, roomMessage) => _telegram.SendMessageAsync(roomChatId, roomMessage),
                (roomChatId, roomFile, roomCaption) => _telegram.SendDocumentAsync(roomChatId, roomFile, roomCaption),
                roomToken => _clubWatcher.DiscoverRoomsAsync(roomToken),
                (roomUrl, roomNotify) => _clubWatcher.StartRoomJoinWorkflowAsync(roomUrl, roomNotify),
                (roomItem, roomItemToken) => _clubWatcher.ResolveRoomUrlAsync(roomItem, roomItemToken),
                () => _miniAppSettings.Port);
            await _roomCommands.HandleAsync(command, argument, chatId);
            return;
        }

        if (command is "/pingallow" or "/pingremove" or "/pinglist" or "/pingstart" or "/pingstop" or "/pingstatus")
        {
            await HandleClubPingCommandAsync(command, argument, role.Value, chatId);
            return;
        }

        if (command is "/watch" or "/club" or "/setclub" or "/unwatch" or "/watchstatus" or "/uidump" or "/launch")
        {
            await HandleClubWatchAsync(command, argument, role.Value, chatId);
            return;
        }

        if (command == "/queue")
        {
            var queueText = await Dispatcher.InvokeAsync(BuildQueueText);
            await _telegram.SendMessageAsync(chatId, queueText);
            return;
        }
        if (command == "/now")
        {
            var now = await Dispatcher.InvokeAsync(() => NowPlayingTitle.Text);
            await _telegram.SendMessageAsync(chatId, "Now playing: " + now);
            return;
        }

        if (command is "/allow" or "/role" or "/revoke" or "/users")
        {
            if (role != TelegramRole.Admin)
            {
                await _telegram.SendMessageAsync(chatId, "Only the administrator can manage users.");
                return;
            }
            await HandleTelegramAdminCommandAsync(command, argument, userId, chatId);
            return;
        }

        if (role == TelegramRole.Listener)
        {
            await _telegram.SendMessageAsync(chatId, "Your Listener role is read-only. You can use /queue, /now and /help.");
            return;
        }

        switch (command)
        {
            case "/play":
            case "/resume":
                await Dispatcher.InvokeAsync(() =>
                {
                    if (PlaylistList.SelectedIndex < 0 && _playlist.Count > 0) PlaylistList.SelectedIndex = 0;
                    if (PlaylistList.SelectedItem is Track selectedTrack)
                    {
                        if (_localPlaying) PlayTrack(selectedTrack);
                        else _audio.Play();
                    }
                });
                await _telegram.SendMessageAsync(chatId, "Playback started or resumed.");
                break;
            case "/pause":
                await Dispatcher.InvokeAsync(() => _audio.Pause());
                await _telegram.SendMessageAsync(chatId, "Playback paused.");
                break;
            case "/stop":
                await Dispatcher.InvokeAsync(() => _audio.Stop());
                await _telegram.SendMessageAsync(chatId, "Playback stopped.");
                break;
            case "/next":
            case "/skip":
                await Dispatcher.InvokeAsync(() => SelectRelative(1));
                await _telegram.SendMessageAsync(chatId, "Skipped to the next queue item.");
                break;
            case "/prev":
            case "/previous":
                await Dispatcher.InvokeAsync(() => SelectRelative(-1));
                await _telegram.SendMessageAsync(chatId, "Moved to the previous queue item.");
                break;
            case "/volume":
                if (!int.TryParse(argument, out var volume) || volume is < 0 or > 100)
                {
                    await _telegram.SendMessageAsync(chatId, "Usage: /volume 0-100");
                    break;
                }
                await Dispatcher.InvokeAsync(() => VolumeSlider.Value = volume);
                await _telegram.SendMessageAsync(chatId, $"Volume set to {volume}%.");
                break;
            case "/add":
            case "/search":
                if (string.IsNullOrWhiteSpace(argument))
                {
                    await _telegram.SendMessageAsync(chatId, command == "/add" ? "Usage: /add https://..." : "Usage: /search song name");
                    break;
                }
                await _telegram.SendMessageAsync(chatId, "Working on your request. Resolving media...");
                try
                {
                    var result = command == "/add"
                        ? await _online.ResolveUrlAsync(argument)
                        : await _online.SearchAsync(argument);
                    await Dispatcher.InvokeAsync(() => AddRemoteTrackToQueue(result));
                    await _telegram.SendMessageAsync(chatId, $"Added to shared queue: {result.Title}\nUse /queue to view the queue.");
                }
                catch (Exception ex)
                {
                    await _telegram.SendMessageAsync(chatId, "Could not add media: " + ex.Message);
                }
                break;
            case "/clear":
                if (role != TelegramRole.Admin)
                {
                    await _telegram.SendMessageAsync(chatId, "Only the administrator can clear the shared queue.");
                    break;
                }
                await Dispatcher.InvokeAsync(ClearPlaylist_ClickFromRemote);
                await _telegram.SendMessageAsync(chatId, "Shared queue cleared.");
                break;
            default:
                await _telegram.SendMessageAsync(chatId, "Unknown command. Send /help to see available commands.");
                break;
        }
    }


    private async Task HandleTelegramCallbackAsync(long userId, long chatId, string data)
    {
        var role = _telegramSettings.GetRole(userId);
        if (role is null)
        {
            await _telegram.SendMessageAsync(chatId, "Access denied. Ask the administrator to authorize your Telegram ID.");
            return;
        }
        if (data == "view:menu")
        {
            await _telegram.SendMenuAsync(chatId, "Clubdeck Media Player\nChoose an action:", role);
            return;
        }
        if (data == "view:queue")
        {
            var queue = await Dispatcher.InvokeAsync(BuildQueueText);
            await _telegram.SendMenuAsync(chatId, queue, role);
            return;
        }
        if (data == "view:now")
        {
            var now = await Dispatcher.InvokeAsync(() => NowPlayingTitle.Text);
            await _telegram.SendMenuAsync(chatId, "Now playing: " + now, role);
            return;
        }
        if (data.StartsWith("menu:", StringComparison.Ordinal))
        {
            _telegramPendingInput.Remove(userId);
            if (data == "menu:main")
                await _telegram.SendMenuAsync(chatId, "Clubdeck Media Player\nChoose an action:", role);
            else if (role == TelegramRole.Listener)
                await _telegram.SendMessageAsync(chatId, "Your Listener role is read-only.");
            else if (data == "menu:online")
                await _telegram.SendOnlineMenuAsync(chatId, OnlineMenuText);
            else if (data == "menu:local")
                await _telegram.SendLocalMenuAsync(chatId, LocalMenuText, role);
            else if (data == "menu:video")
                await _telegram.SendVideoMenuAsync(chatId, VideoMenuText, role);
            return;
        }
        if (data.StartsWith("loc:", StringComparison.Ordinal))
        {
            await HandleLocalAudioCallbackAsync(chatId, data, role.Value);
            return;
        }
        if (data.StartsWith("vid:", StringComparison.Ordinal))
        {
            await HandleVideoCallbackAsync(chatId, data, role.Value);
            return;
        }
        if (data is "on:now" or "on:queue")
        {
            if (role == TelegramRole.Listener)
            {
                await _telegram.SendMessageAsync(chatId, "Your Listener role is read-only.");
                return;
            }
            var onlineInfo = data == "on:now"
                ? "Now playing: " + await Dispatcher.InvokeAsync(() => NowPlayingTitle.Text)
                : await Dispatcher.InvokeAsync(BuildQueueText);
            await _telegram.SendOnlineMenuAsync(chatId, onlineInfo);
            return;
        }
        if (data.StartsWith("input:", StringComparison.Ordinal))
        {
            if (role == TelegramRole.Listener) return;
            var kind = data[6..];
            _telegramPendingInput[userId] = kind;
            if (kind == "watch")
                await _telegram.SendMessageAsync(chatId, "Send the club name exactly as it appears in Clubdeck:");
            else
                await _telegram.SendButtonRowAsync(chatId, kind == "search" ? "Send the song or artist name:" : "Send the media URL:", ("⬅ Back", "menu:online"));
            return;
        }
        if (data == "admin:users" || data == "admin:clear")
        {
            if (role != TelegramRole.Admin) return;
            if (data == "admin:users")
            {
                var users = "Admin: " + _telegramSettings.AdminUserId + "\n" + string.Join("\n", _telegramSettings.Users.Select(x => $"{x.Key}: {x.Value}"));
                await _telegram.SendMessageAsync(chatId, users);
            }
            else
            {
                await Dispatcher.InvokeAsync(ClearPlaylist_ClickFromRemote);
                await _telegram.SendMenuAsync(chatId, "Shared queue cleared.", role);
            }
            return;
        }
        if (data is "watch:start" or "watch:stop" or "watch:status" or "watch:dump" or "watch:launch")
        {
            var watchCommand = data == "watch:start" ? "/watch" : data == "watch:stop" ? "/unwatch" : data == "watch:status" ? "/watchstatus" : data == "watch:launch" ? "/launch" : "/uidump";
            await HandleClubWatchAsync(watchCommand, "", role.Value, chatId);
            return;
        }
        if (role == TelegramRole.Listener)
        {
            await _telegram.SendMessageAsync(chatId, "Your Listener role is read-only.");
            return;
        }
        await Dispatcher.InvokeAsync(() =>
        {
            switch (data)
            {
                case "ctl:play":
                    if (PlaylistList.SelectedIndex < 0 && _playlist.Count > 0) PlaylistList.SelectedIndex = 0;
                    if (PlaylistList.SelectedItem is Track selectedTrack)
                    {
                        if (_localPlaying) PlayTrack(selectedTrack);
                        else _audio.Play();
                    }
                    break;
                case "ctl:pause": _audio.Pause(); break;
                case "ctl:stop": _audio.Stop(); break;
                case "ctl:next": SelectRelative(1); break;
                case "ctl:prev": SelectRelative(-1); break;
                case "vol:up": VolumeSlider.Value = Math.Min(100, VolumeSlider.Value + 10); break;
                case "vol:down": VolumeSlider.Value = Math.Max(0, VolumeSlider.Value - 10); break;
            }
        });
        await _telegram.SendOnlineMenuAsync(chatId, "Action completed.");
    }

    private async Task StartMiniAppHostAsync(int port)
    {
        await _miniAppHost.StartAsync(
            port,
            initData => _telegram.ValidateMiniAppInitData(initData),
            ReadMiniAppStateAsync,
            ExecuteMiniAppActionAsync);
    }

    private async Task StopMiniAppHostAsync()
    {
        if (_miniAppHost is null) return;
        await _miniAppHost.StopAsync();
    }

    private Task<MiniAppStateDto> ReadMiniAppStateAsync(TelegramWebAppIdentity identity)
    {
        return Dispatcher.InvokeAsync(() => BuildMiniAppState(identity)).Task;
    }

    private MiniAppStateDto BuildMiniAppState(TelegramWebAppIdentity identity)
    {
        var role = _telegramSettings.GetRole(identity.UserId);
        if (role is null)
            throw new UnauthorizedAccessException("Your Telegram account is not authorized for this player.");

        var queue = _playlist.Select((track, index) => new MiniAppTrackDto(
            index, "queue", track.Title, track.Format, track.IsOnline,
            !_localPlaying && index == PlaylistList.SelectedIndex, track.IsVideo)).ToList();

        var library = new List<MiniAppTrackDto>();
        if (role is TelegramRole.Admin or TelegramRole.Dj)
        {
            library.AddRange(_playlist.Select((track, index) => new { track, index })
                .Where(item => !item.track.IsOnline)
                .Select(item => new MiniAppTrackDto(
                    item.index, "queue", item.track.Title, item.track.Format, false,
                    !_localPlaying && item.index == PlaylistList.SelectedIndex, item.track.IsVideo)));
            library.AddRange(_localAudio.Select((track, index) => new MiniAppTrackDto(
                index, "local", track.Title, track.Format, false,
                _localPlaying && index == _localIndex, track.IsVideo)));
        }

        var length = Math.Max(0, _audio.Length);
        var position = Math.Clamp((double)_audio.Position, 0d, 1d);
        var currentSeconds = length > 0 ? (long)(length * position / 1000d) : 0;
        var durationSeconds = length / 1000;

        return new MiniAppStateDto(
            _telegram.IsRunning,
            role.Value.ToString(),
            _audio.IsPlaying,
            NowPlayingTitle.Text,
            NowPlayingSubtitle.Text,
            position,
            currentSeconds,
            durationSeconds,
            _audio.Volume,
            _localPlaying ? -1 : PlaylistList.SelectedIndex,
            queue,
            library,
            _miniAppArchive.GetForUser(identity.UserId),
            _clubWatcher.IsRoomWorkflowRunning,
            _clubWatcher.RoomWorkflowStatus);
    }

    private async Task<MiniAppStateDto> ExecuteMiniAppActionAsync(
        TelegramWebAppIdentity identity,
        MiniAppActionRequest command)
    {
        var role = await Dispatcher.InvokeAsync(() => _telegramSettings.GetRole(identity.UserId));
        if (role is null)
            throw new UnauthorizedAccessException("Your Telegram account is not authorized for this player.");

        if (command.Action == "clubhouseOpen")
        {
            EnsureMiniAppCanControl(role.Value);
            var roomUrl = command.Url?.Trim();
            if (string.IsNullOrWhiteSpace(roomUrl))
                throw new ArgumentException("Paste a Clubhouse room link first.");
            var message = await _clubWatcher.StartRoomJoinWorkflowAsync(roomUrl, status =>
                Dispatcher.InvokeAsync(new Action(() => { StatusText.Text = "Clubhouse: " + status; })));
            await Dispatcher.InvokeAsync(() => StatusText.Text = message);
            return await ReadMiniAppStateAsync(identity);
        }

        if (command.Action == "clubhouseCancel")
        {
            EnsureMiniAppCanControl(role.Value);
            _clubWatcher.CancelRoomJoinWorkflow(status =>
                Dispatcher.InvokeAsync(new Action(() => { StatusText.Text = "Clubhouse: " + status; })));
            return await ReadMiniAppStateAsync(identity);
        }

        if (command.Action is "onlineAdd" or "onlineSearch")
        {
            EnsureMiniAppCanControl(role.Value);

            OnlineMediaResult result;
            string archiveUrl;
            if (command.Action == "onlineAdd")
            {
                var url = command.Url?.Trim();
                if (string.IsNullOrWhiteSpace(url))
                    throw new ArgumentException("Paste a supported YouTube, Instagram, or X URL first.");
                ValidateMiniAppSourceUrl(url);

                result = await _online.ResolveUrlAsync(url);
                archiveUrl = !string.IsNullOrWhiteSpace(result.WebpageUrl) ? result.WebpageUrl : url;
            }
            else
            {
                var query = command.Query?.Trim();
                if (string.IsNullOrWhiteSpace(query))
                    throw new ArgumentException("Enter a YouTube search phrase first.");

                result = await _online.SearchAsync(query);
                archiveUrl = !string.IsNullOrWhiteSpace(result.WebpageUrl) ? result.WebpageUrl : result.SourceUrl;
            }

            await Dispatcher.InvokeAsync(() => AddRemoteTrackToQueue(result));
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
                _miniAppArchive.Add(identity.UserId, result.Title, archiveUrl, platform);
            }

            return await ReadMiniAppStateAsync(identity);
        }

        EnsureMiniAppCanControl(role.Value);
        return await Dispatcher.InvokeAsync(() =>
        {
            switch (command.Action)
            {
                case "play":
                    if (_localPlaying)
                    {
                        _audio.Play();
                    }
                    else if (PlaylistList.SelectedItem is Track selectedTrack)
                    {
                        if (_audio.Length <= 0) PlayTrack(selectedTrack);
                        else _audio.Play();
                    }
                    else if (_playlist.Count > 0)
                    {
                        PlaylistList.SelectedIndex = 0;
                    }
                    break;

                case "pause":
                    _audio.Pause();
                    PlayPauseButton.Content = "▶ Play";
                    break;

                case "stop":
                    _audio.Stop();
                    PlayPauseButton.Content = "▶ Play";
                    break;

                case "next":
                    if (_localPlaying && _localAudio.Count > 0) PlayLocalAt(_localIndex + 1);
                    else SelectRelative(1);
                    break;

                case "previous":
                    if (_localPlaying && _localAudio.Count > 0) PlayLocalAt(_localIndex - 1);
                    else SelectRelative(-1);
                    break;

                case "seek":
                    if (command.Position is null)
                        throw new ArgumentException("A playback position is required.");
                    _audio.Position = (float)Math.Clamp(command.Position.Value, 0d, 1d);
                    break;

                case "seekBack":
                    if (_audio.Length > 0)
                        _audio.Position = Math.Clamp(_audio.Position - (float)(10_000d / _audio.Length), 0f, 1f);
                    break;

                case "seekForward":
                    if (_audio.Length > 0)
                        _audio.Position = Math.Clamp(_audio.Position + (float)(10_000d / _audio.Length), 0f, 1f);
                    break;

                case "volume":
                    if (command.Volume is null || command.Volume is < 0 or > 100)
                        throw new ArgumentException("Volume must be between 0 and 100.");
                    VolumeSlider.Value = command.Volume.Value;
                    break;

                case "queuePlay":
                    if (command.Index is null || command.Index < 0 || command.Index >= _playlist.Count)
                        throw new ArgumentException("That queue item no longer exists.");
                    PlayQueueIndex(command.Index.Value);
                    break;

                case "queueRemove":
                    RemoveMiniAppQueueItem(command.Index);
                    break;

                case "queueMove":
                    MoveMiniAppQueueItem(command.FromIndex, command.ToIndex);
                    break;

                case "queueClear":
                    if (role.Value != TelegramRole.Admin)
                        throw new UnauthorizedAccessException("Only the administrator can clear the shared queue.");
                    ClearPlaylist_ClickFromRemote();
                    break;

                case "libraryPlay":
                    if (command.Index is null || command.Index < 0)
                        throw new ArgumentException("That library item no longer exists.");
                    if (string.Equals(command.Source, "queue", StringComparison.Ordinal))
                    {
                        if (command.Index >= _playlist.Count || _playlist[command.Index.Value].IsOnline)
                            throw new ArgumentException("That library item no longer exists.");
                        PlayQueueIndex(command.Index.Value);
                    }
                    else
                    {
                        if (command.Index >= _localAudio.Count)
                            throw new ArgumentException("That library item no longer exists.");
                        PlayLocalAt(command.Index.Value);
                    }
                    break;

                default:
                    throw new ArgumentException("Unknown Mini App action.");
            }

            return BuildMiniAppState(identity);
        });
    }

    private static void ValidateMiniAppSourceUrl(string value)
    {
        if (value.Length > 2048 ||
            !Uri.TryCreate(value, UriKind.Absolute, out var uri) ||
            (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
            throw new ArgumentException("Enter a valid YouTube, Instagram, or X http/https link.");

        var host = uri.IdnHost.ToLowerInvariant();
        var isYouTube = host == "youtu.be" || host == "youtube.com" || host.EndsWith(".youtube.com", StringComparison.Ordinal);
        var isInstagram = host == "instagram.com" || host.EndsWith(".instagram.com", StringComparison.Ordinal);
        var isX = host == "x.com" || host.EndsWith(".x.com", StringComparison.Ordinal) ||
                  host == "twitter.com" || host.EndsWith(".twitter.com", StringComparison.Ordinal);
        if (!isYouTube && !isInstagram && !isX)
            throw new ArgumentException("Only YouTube, Instagram, and X links can be added from this Mini App.");
    }

    private static void EnsureMiniAppCanControl(TelegramRole role)
    {
        if (role == TelegramRole.Listener)
            throw new UnauthorizedAccessException("Your Listener role is read-only. Ask an administrator for DJ access.");
    }

    private void PlayQueueIndex(int index)
    {
        if (index < 0 || index >= _playlist.Count)
            throw new ArgumentException("That queue item no longer exists.");

        if (PlaylistList.SelectedIndex == index)
            PlayTrack(_playlist[index]);
        else
            PlaylistList.SelectedIndex = index;
    }

    private void RemoveMiniAppQueueItem(int? index)
    {
        if (index is null || index < 0 || index >= _playlist.Count)
            throw new ArgumentException("That queue item no longer exists.");

        var selectedIndex = PlaylistList.SelectedIndex;
        _playlist.RemoveAt(index.Value);

        if (_playlist.Count == 0)
        {
            PlaylistList.SelectedIndex = -1;
            ResetPlaybackSurface();
            return;
        }

        if (selectedIndex == index.Value)
            PlaylistList.SelectedIndex = Math.Min(index.Value, _playlist.Count - 1);
        else if (selectedIndex > index.Value)
            PlaylistList.SelectedIndex = selectedIndex - 1;
    }

    private void MoveMiniAppQueueItem(int? fromIndex, int? toIndex)
    {
        if (fromIndex is null || toIndex is null ||
            fromIndex < 0 || fromIndex >= _playlist.Count ||
            toIndex < 0 || toIndex >= _playlist.Count)
            throw new ArgumentException("The queue position is no longer valid.");

        var selectedTrack = PlaylistList.SelectedItem as Track;
        _playlist.Move(fromIndex.Value, toIndex.Value);
        if (selectedTrack is not null)
            PlaylistList.SelectedIndex = _playlist.IndexOf(selectedTrack);
    }

    private void SavePingAllowedUsersFromInput()
    {
        var rawParts = PingAllowedUsersBox.Text
            .Split(new[] { ';', '|', '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries)
            .Select(ClubPingSettings.NormalizeDisplayName)
            .ToList();

        var invalid = rawParts.Where(value => !ClubPingSettings.IsValidDisplayName(value)).Distinct().ToList();
        if (invalid.Count > 0)
            throw new ArgumentException("Invalid Clubhouse display name(s): " + string.Join("; ", invalid));

        _pingSettings.AllowedDisplayNames = rawParts
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
        _pingSettings.Save();
        PingAllowedUsersBox.Text = string.Join("; ", _pingSettings.AllowedDisplayNames);
    }

    private void SavePingAllowedUsers_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            SavePingAllowedUsersFromInput();
            PingMonitorStatusText.Text = $"Saved {_pingSettings.AllowedDisplayNames.Count} allowed Clubhouse display name(s).";
            StatusText.Text = "Clubhouse Ping allowlist saved.";
        }
        catch (Exception ex)
        {
            PingMonitorStatusText.Text = ex.Message;
            MessageBox.Show(this, ex.Message, "Ping allowlist", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private void StartPingMonitor_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            SavePingAllowedUsersFromInput();
            StartClubPingMonitor();
        }
        catch (Exception ex)
        {
            PingMonitorStatusText.Text = ex.Message;
            StatusText.Text = "Could not start Ping monitor.";
            MessageBox.Show(this, ex.Message, "Clubhouse Ping monitor", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private void StopPingMonitor_Click(object sender, RoutedEventArgs e)
    {
        _clubWatcher.StopPingMonitor(message => Dispatcher.BeginInvoke(new Action(() =>
        {
            PingMonitorStatusText.Text = message;
            if (!_clubWatcher.IsRoomWorkflowRunning)
                ClubhouseWorkflowStatusText.Text = message;
        })));
        _pingSettings.Active = false;
        _pingSettings.Save();
        PingMonitorStatusText.Text = "Stopped. Saved allowlist retained.";
        ClubhouseWorkflowStatusText.Text = _clubWatcher.IsRoomWorkflowRunning
            ? _clubWatcher.RoomWorkflowStatus
            : "Ping monitor stopped.";
    }

    private void StartClubPingMonitor()
    {
        if (_pingSettings.AllowedDisplayNames.Count == 0)
            throw new InvalidOperationException("Add at least one allowed Clubhouse display name first.");

        _pingSettings.Active = true;
        _pingSettings.Save();
        var adminChatId = _telegramSettings.AdminUserId;
        _clubWatcher.StartPingMonitor(
            _pingSettings.AllowedDisplayNames,
            message =>
            {
                _ = SendPingMonitorMessageAsync(adminChatId, "Clubhouse Ping: " + message);
                Dispatcher.BeginInvoke(new Action(() =>
                {
                    PingMonitorStatusText.Text = message;
                    // A routine monitor status message is a heartbeat: it must never overwrite the
                    // status of a room workflow that is currently running.
                    if (!_clubWatcher.IsRoomWorkflowRunning)
                        ClubhouseWorkflowStatusText.Text = message;
                    StatusText.Text = "Clubhouse Ping: " + message;
                }));
            },
            (path, caption) => _ = SendWatchFileAsync(adminChatId, path, caption),
            TimeSpan.FromMilliseconds(_pingSettings.PollIntervalMilliseconds));
        Dispatcher.BeginInvoke(new Action(() =>
        {
            PingMonitorStatusText.Text = "Starting. Recent activities will be kept open and scanned for fresh Pings.";
            ClubhouseWorkflowStatusText.Text = "Starting Ping monitor…";
        }));
    }

    private async Task SendPingMonitorMessageAsync(long chatId, string message)
    {
        try { if (chatId > 0) await _telegram.SendMessageAsync(chatId, message); } catch { }
    }

    private async Task HandleClubPingCommandAsync(string command, string argument, TelegramRole role, long chatId)
    {
        if (role != TelegramRole.Admin)
        {
            await _telegram.SendMessageAsync(chatId, "The Clubhouse Ping monitor and allowlist are Admin only.");
            return;
        }

        switch (command)
        {
            case "/pingallow":
            {
                // A display name may contain spaces. Treat the whole argument as one name;
                // use | or ; only when adding several names in one command.
                var values = ClubPingSettings.ParseDisplayNames(argument);
                if (values.Count == 0)
                {
                    await _telegram.SendMessageAsync(chatId, "Usage: /pingallow Pouya Sky\nFor multiple names: /pingallow Pouya Sky | Another Person");
                    return;
                }
                foreach (var value in values)
                    if (!_pingSettings.AllowedDisplayNames.Contains(value, StringComparer.OrdinalIgnoreCase))
                        _pingSettings.AllowedDisplayNames.Add(value);
                _pingSettings.Save();
                if (_pingSettings.Active && _clubWatcher.IsPingMonitorRunning) StartClubPingMonitor();
                await _telegram.SendMessageAsync(chatId, "Allowed Ping display name(s): " + string.Join("; ", values) + "\nTotal allowed: " + _pingSettings.AllowedDisplayNames.Count);
                return;
            }
            case "/pingremove":
            {
                var values = ClubPingSettings.ParseDisplayNames(argument);
                if (values.Count == 0)
                {
                    await _telegram.SendMessageAsync(chatId, "Usage: /pingremove Pouya Sky");
                    return;
                }
                _pingSettings.AllowedDisplayNames.RemoveAll(existing => values.Contains(existing, StringComparer.OrdinalIgnoreCase));
                _pingSettings.Save();
                if (_pingSettings.AllowedDisplayNames.Count == 0)
                {
                    _clubWatcher.StopPingMonitor();
                    _pingSettings.Active = false;
                    _pingSettings.Save();
                }
                else if (_pingSettings.Active && _clubWatcher.IsPingMonitorRunning) StartClubPingMonitor();
                await _telegram.SendMessageAsync(chatId, "Removed: " + string.Join("; ", values) + "\nRemaining: " + (_pingSettings.AllowedDisplayNames.Count == 0 ? "none" : string.Join("; ", _pingSettings.AllowedDisplayNames)));
                return;
            }
            case "/pinglist":
            {
                var list = _pingSettings.AllowedDisplayNames.Count == 0
                    ? "No allowed display names yet. Add one with /pingallow Pouya Sky."
                    : "Allowed Clubhouse Ping display names:\n" + string.Join("\n", _pingSettings.AllowedDisplayNames.Select(x => "• " + x));
                await _telegram.SendMessageAsync(chatId, list);
                return;
            }
            case "/pingstart":
                try
                {
                    StartClubPingMonitor();
                    await _telegram.SendMessageAsync(chatId, "Always-On Ping monitor started. Existing notifications are baseline only; send a new Ping from an allowlisted display name to test it.");
                }
                catch (Exception ex) { await _telegram.SendMessageAsync(chatId, "Could not start Ping monitor: " + ex.Message); }
                return;
            case "/pingstop":
                _clubWatcher.StopPingMonitor();
                _pingSettings.Active = false;
                _pingSettings.Save();
                await _telegram.SendMessageAsync(chatId, "Ping monitor stopped. Your display-name allowlist was kept.");
                return;
            case "/pingstatus":
                await _telegram.SendMessageAsync(chatId,
                    "Ping monitor: " + (_clubWatcher.IsPingMonitorRunning ? "ON" : "OFF") +
                    "\nStatus: " + _clubWatcher.PingMonitorStatus +
                    "\nAllowed display names: " + (_pingSettings.AllowedDisplayNames.Count == 0 ? "none" : string.Join("; ", _pingSettings.AllowedDisplayNames)) +
                    "\nRoom workflow: " + _clubWatcher.RoomWorkflowStatus);
                return;
        }
    }

    private void StartClubWatcher()
    {
        var chatId = _telegramSettings.AdminUserId;
        _clubWatcher.Start(_clubSettings.ClubName,
            message =>
            {
                _ = SendWatchMessageAsync(chatId, message);
                Dispatcher.BeginInvoke(new Action(() => StatusText.Text = "Club watcher: " + message));
            },
            (path, caption) => _ = SendWatchFileAsync(chatId, path, caption));
        _clubSettings.Active = true;
        _clubSettings.Save();
    }

    private async Task SendWatchMessageAsync(long chatId, string message)
    {
        try { await _telegram.SendMessageAsync(chatId, message); } catch { }
    }

    private async Task SendWatchFileAsync(long chatId, string path, string caption)
    {
        try { await _telegram.SendDocumentAsync(chatId, path, caption); } catch { }
    }

    private async Task HandleClubWatchAsync(string command, string argument, TelegramRole role, long chatId)
    {
        if (role != TelegramRole.Admin)
        {
            await _telegram.SendMessageAsync(chatId, "Club watching is Admin only.");
            return;
        }
        switch (command)
        {
            case "/club":
            case "/setclub":
            case "/watch":
            {
                var start = command == "/watch";
                if (!string.IsNullOrWhiteSpace(argument))
                {
                    _clubSettings.ClubName = argument.Trim();
                    _clubSettings.Save();
                    if (_clubWatcher.IsRunning) start = true;
                }
                if (string.IsNullOrWhiteSpace(_clubSettings.ClubName))
                {
                    _telegramPendingInput[chatId] = "watch";
                    await _telegram.SendMessageAsync(chatId, "Send the club name exactly as it appears in Clubdeck:");
                    return;
                }
                if (!start)
                {
                    await _telegram.SendMenuAsync(chatId, "Current club: " + _clubSettings.ClubName, role);
                    return;
                }
                StartClubWatcher();
                await _telegram.SendMenuAsync(chatId, $"👀 Watching for rooms from \"{_clubSettings.ClubName}\". Keep Clubdeck open on the Hallway screen.", role);
                return;
            }
            case "/unwatch":
                _clubWatcher.Stop();
                _clubSettings.Active = false;
                _clubSettings.Save();
                await _telegram.SendMenuAsync(chatId, "Club watching stopped.", role);
                return;
            case "/watchstatus":
            {
                var saved = string.IsNullOrWhiteSpace(_clubSettings.ClubName) ? "No club set." : "Club: " + _clubSettings.ClubName;
                var port = await ClubWatcherService.IsDebugPortOpenAsync() ? "Clubdeck debug port: open" : "Clubdeck debug port: closed (send /launch)";
                await _telegram.SendMenuAsync(chatId, (_clubWatcher.IsRunning ? "👀 Watching is ON.\n" : "Watching is OFF.\n") + saved + "\n" + port, role);
                return;
            }
            case "/launch":
            {
                if (await ClubWatcherService.IsDebugPortOpenAsync())
                {
                    await _telegram.SendMenuAsync(chatId, "Clubdeck is already running in debug mode.", role);
                    return;
                }
                var running = ClubWatcherService.FindClubdeckPath();
                if (!string.IsNullOrWhiteSpace(running))
                {
                    _clubSettings.ClubdeckPath = running;
                    _clubSettings.Save();
                }
                if (ClubWatcherService.IsClubdeckRunning())
                {
                    await _telegram.SendMessageAsync(chatId, "Clubdeck is running without debug mode. Close it completely (also from the system tray), then send /launch again. Its location is saved.");
                    return;
                }
                if (string.IsNullOrWhiteSpace(_clubSettings.ClubdeckPath) || !File.Exists(_clubSettings.ClubdeckPath))
                {
                    await _telegram.SendMessageAsync(chatId, "I do not know where Clubdeck is installed. Start Clubdeck normally once and send /launch so I can learn the path, then close it and send /launch again.");
                    return;
                }
                ClubWatcherService.Launch(_clubSettings.ClubdeckPath);
                await _telegram.SendMenuAsync(chatId, "Clubdeck started in debug mode. Log in if needed and keep it on the Hallway screen.", role);
                return;
            }
            case "/uidump":
                try
                {
                    var dumpPath = await _clubWatcher.DumpTreeAsync();
                    await _telegram.SendDocumentAsync(chatId, dumpPath, "Clubdeck UI dump");
                }
                catch (Exception ex)
                {
                    await _telegram.SendMessageAsync(chatId, "UI dump failed: " + ex.Message);
                }
                return;
        }
    }

    private async Task HandleTelegramAdminCommandAsync(string command, string argument, long requesterId, long chatId)
    {
        if (command == "/users")
        {
            var lines = _telegramSettings.Users
                .OrderBy(pair => pair.Key)
                .Select(pair => $"{pair.Key}: {pair.Value}")
                .ToList();
            lines.Insert(0, $"Admin: {_telegramSettings.AdminUserId}");
            await _telegram.SendMessageAsync(chatId, "Authorized users:\n" + string.Join("\n", lines));
            return;
        }

        var args = argument.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (args.Length == 0 || !long.TryParse(args[0], out var targetId) || targetId <= 0)
        {
            await _telegram.SendMessageAsync(chatId, command switch
            {
                "/allow" => "Usage: /allow USER_ID dj|listener",
                "/role" => "Usage: /role USER_ID dj|listener|admin",
                _ => "Usage: /revoke USER_ID"
            });
            return;
        }
        if (targetId == _telegramSettings.AdminUserId && command == "/revoke")
        {
            await _telegram.SendMessageAsync(chatId, "The configured administrator cannot revoke their own access.");
            return;
        }

        if (command == "/revoke")
        {
            _telegramSettings.Users.Remove(targetId);
            _telegramSettings.Save();
            await _telegram.SendMessageAsync(chatId, $"Access revoked for {targetId}.");
            return;
        }

        var roleText = args.Length > 1 ? args[1].ToLowerInvariant() : "dj";
        if (!Enum.TryParse<TelegramRole>(roleText, true, out var newRole))
        {
            await _telegram.SendMessageAsync(chatId, "Role must be admin, dj or listener.");
            return;
        }
        if (targetId == _telegramSettings.AdminUserId) newRole = TelegramRole.Admin;
        _telegramSettings.Users[targetId] = newRole;
        _telegramSettings.Save();
        await _telegram.SendMessageAsync(chatId, $"User {targetId} is now {newRole}.");
    }

    private async Task HandleTelegramMediaAsync(long userId, long chatId, TelegramMediaInfo media)
    {
        var role = _telegramSettings.GetRole(userId);
        if (role is null)
        {
            await _telegram.SendMessageAsync(chatId, $"Access denied. Your Telegram ID is {userId}. Ask the administrator to authorize you.");
            return;
        }
        if (role == TelegramRole.Listener)
        {
            await _telegram.SendMessageAsync(chatId, "Your Listener role is read-only. Only Admin and DJ can add media.");
            return;
        }
        if (!media.Supported)
        {
            await _telegram.SendButtonRowAsync(chatId,
                "This file type is not supported. Send a video (mp4, mkv, avi, mov, wmv, webm, flv, mpeg, m4v, 3gp) or audio (mp3, m4a, aac, ogg, opus, wav, flac, wma) file.",
                ("⬅ Back", "menu:main"));
            return;
        }
        var folder = media.IsVideo ? MediaMetadataService.LocalVideoFolder : MediaMetadataService.LocalAudioFolder;
        var baseName = media.FileUniqueId + "_" + SafeFileName(Path.GetFileNameWithoutExtension(media.FileName));
        var path = await _telegram.DownloadFileAsync(media.FileId, folder, baseName, media.Extension);

        var track = new Track
        {
            Title = media.DisplayTitle,
            FilePath = path,
            Kind = media.Kind,
            DurationText = media.DurationSeconds > 0 ? MediaFormatCatalog.FormatDuration(media.DurationSeconds * 1000) : ""
        };
        if (track.IsVideo) track.ThumbnailPath = _metadata.FindThumbnail(path);

        var suffix = media.Forwarded ? " (forwarded)" : "";
        bool added;
        int count;

        if (media.IsVideo)
        {
            // Videos join the shared playlist so audio and video can be mixed in one queue, which
            // is what the Admin/DJ expects when they send a clip during a session.
            (added, count) = await Dispatcher.InvokeAsync(() => AddVideoTrack(track));
            var text = added
                ? $"Added to the shared video playlist ({count}){suffix}:\n{track.Title}"
                : $"Already in the shared playlist:\n{track.Title}";
            await _telegram.SendButtonRowAsync(chatId, text, ("🎬 Videos", "menu:video"), ("⬅ Main menu", "menu:main"));
            if (added) await EnrichTracksAsync(new[] { track });
        }
        else
        {
            (added, count) = await Dispatcher.InvokeAsync(() => AddLocalTrack(track));
            var text = added
                ? $"Added to the local playlist ({count}){suffix}:\n{track.Title}"
                : $"Already in the local playlist:\n{track.Title}";
            await _telegram.SendButtonRowAsync(chatId, text, ("💾 Local Audio", "menu:local"), ("⬅ Main menu", "menu:main"));
            if (added) await EnrichTracksAsync(new[] { track });
        }
    }

    private (bool Added, int Count) AddVideoTrack(Track track)
    {
        if (_playlist.Any(existing => string.Equals(existing.FilePath, track.FilePath, StringComparison.OrdinalIgnoreCase)))
            return (false, _playlist.Count);

        // Uploading never starts playback on its own: the DJ stays in control and starts it from
        // the Videos menu or the desktop playlist, exactly like the local audio list.
        _playlist.Add(track);
        StatusText.Text = "Telegram: added video to the shared playlist: " + track.Title;
        return (true, _playlist.Count);
    }

    private async Task HandleVideoCallbackAsync(long chatId, string data, TelegramRole role)
    {
        if (role == TelegramRole.Listener)
        {
            await _telegram.SendMessageAsync(chatId, "Your Listener role is read-only.");
            return;
        }

        string message;
        try { message = await Dispatcher.InvokeAsync(() => RunVideoAction(data, role)); }
        catch (Exception ex) { message = "Video playback error: " + ex.Message; }
        await _telegram.SendVideoMenuAsync(chatId, message, role);
    }

    private string RunVideoAction(string data, TelegramRole role)
    {
        var videoIndexes = Enumerable.Range(0, _playlist.Count).Where(index => _playlist[index].IsVideo).ToList();
        const string emptyText = "There are no videos in the shared playlist.\nSend or forward a video file to this chat to add one.";

        switch (data)
        {
            case "vid:play":
                if (_isVideoActive && _currentTrack is not null)
                {
                    if (!_audio.IsPlaying) _audio.Play();
                    return "Video playback resumed.";
                }
                if (videoIndexes.Count == 0) return emptyText;
                PlayQueueIndex(videoIndexes[0]);
                return "Playing the first video in the shared playlist.";
            case "vid:pause":
                _audio.Pause();
                return "Playback paused.";
            case "vid:stop":
                _audio.Stop();
                PlayPauseButton.Content = "▶ Play";
                return "Playback stopped.";
            case "vid:next":
                return StepVideo(1, videoIndexes) ?? emptyText;
            case "vid:prev":
                return StepVideo(-1, videoIndexes) ?? emptyText;
            case "vid:volup":
                VolumeSlider.Value = Math.Min(100, VolumeSlider.Value + 10);
                return $"Volume {(int)VolumeSlider.Value}%.";
            case "vid:voldown":
                VolumeSlider.Value = Math.Max(0, VolumeSlider.Value - 10);
                return $"Volume {(int)VolumeSlider.Value}%.";
            case "vid:now":
                return "Now playing: " + NowPlayingTitle.Text + (_isVideoActive ? " (video)" : "");
            case "vid:list":
                return BuildVideoQueueText();
            default:
                return "Unknown video action.";
        }
    }

    private string? StepVideo(int delta, List<int> videoIndexes)
    {
        if (videoIndexes.Count == 0) return null;

        // Step relative to the current video when one is playing; otherwise jump to either end.
        var current = _currentTrack is not null ? _playlist.IndexOf(_currentTrack) : -1;
        var position = videoIndexes.IndexOf(current);
        var next = position < 0
            ? (delta > 0 ? 0 : videoIndexes.Count - 1)
            : ((position + delta) % videoIndexes.Count + videoIndexes.Count) % videoIndexes.Count;

        PlayQueueIndex(videoIndexes[next]);
        return delta > 0 ? "Skipped to the next video." : "Moved to the previous video.";
    }

    private string BuildVideoQueueText()
    {
        var videos = _playlist.Where(track => track.IsVideo).ToList();
        if (videos.Count == 0) return "There are no videos in the shared playlist.\nSend or forward a video file to this chat to add one.";

        var lines = videos.Take(20).Select((track, index) =>
        {
            var title = track.Title.Length > 70 ? track.Title[..70] + "…" : track.Title;
            var marker = _isVideoActive && ReferenceEquals(track, _currentTrack) ? "▶" : $"{index + 1}.";
            var duration = string.IsNullOrWhiteSpace(track.DurationText) ? "" : "  " + track.DurationText;
            return $"{marker} {title}{duration}";
        });
        var suffix = videos.Count > 20 ? $"\n...and {videos.Count - 20} more" : "";
        return "Video playlist:\n" + string.Join("\n", lines) + suffix;
    }

    private async Task HandleLocalAudioCallbackAsync(long chatId, string data, TelegramRole role)
    {
        if (role == TelegramRole.Listener)
        {
            await _telegram.SendMessageAsync(chatId, "Your Listener role is read-only.");
            return;
        }
        string message;
        try { message = await Dispatcher.InvokeAsync(() => RunLocalAudioAction(data, role)); }
        catch (Exception ex) { message = "Local audio error: " + ex.Message; }
        await _telegram.SendLocalMenuAsync(chatId, message, role);
    }

    private string RunLocalAudioAction(string data, TelegramRole role)
    {
        const string emptyText = "The local audio playlist is empty.\nSend or forward audio files to this chat to add them.";
        switch (data)
        {
            case "loc:play":
                if (_localAudio.Count == 0) return emptyText;
                if (_localPlaying) _audio.Play();
                else PlayLocalAt(Math.Max(_localIndex, 0));
                return "Local audio: playing.";
            case "loc:pause":
                _audio.Pause();
                return "Playback paused.";
            case "loc:stop":
                _audio.Stop();
                return "Playback stopped.";
            case "loc:next":
                if (_localAudio.Count == 0) return emptyText;
                PlayLocalAt(_localIndex + 1);
                return "Local audio: next track.";
            case "loc:prev":
                if (_localAudio.Count == 0) return emptyText;
                PlayLocalAt(_localIndex - 1);
                return "Local audio: previous track.";
            case "loc:volup":
                VolumeSlider.Value = Math.Min(100, VolumeSlider.Value + 10);
                return $"Volume {(int)VolumeSlider.Value}%.";
            case "loc:voldown":
                VolumeSlider.Value = Math.Max(0, VolumeSlider.Value - 10);
                return $"Volume {(int)VolumeSlider.Value}%.";
            case "loc:now":
                return "Now playing: " + NowPlayingTitle.Text;
            case "loc:list":
                return BuildLocalListText();
            case "loc:clear":
                if (role != TelegramRole.Admin) return "Only the administrator can clear the local audio list.";
                ClearLocalAudio();
                return "Local audio list cleared.";
            default:
                return "Unknown local audio action.";
        }
    }

    private void PlayLocalAt(int index)
    {
        var count = _localAudio.Count;
        if (count == 0) return;
        var next = ((index % count) + count) % count;
        var track = _localAudio[next];
        _audio.PlayFile(track.FilePath);
        _localIndex = next;
        _localPlaying = true;
        _currentTrack = track;
        _advanceGuard.Reset();
        ApplyTrackPresentation(track);
        PlayPauseButton.Content = "Ⅱ Pause";
        StatusText.Text = "Playing local audio. Output: " + (OutputDeviceCombo.SelectedItem?.ToString() ?? "LibVLC default");
    }

    private (bool Added, int Count) AddLocalTrack(Track track)
    {
        if (_localAudio.Any(t => string.Equals(t.FilePath, track.FilePath, StringComparison.OrdinalIgnoreCase)))
            return (false, _localAudio.Count);
        _localAudio.Add(track);
        if (_localIndex < 0) _localIndex = 0;
        StatusText.Text = "Telegram: added to local audio: " + track.Title;
        return (true, _localAudio.Count);
    }

    private void ClearLocalAudio()
    {
        if (_localPlaying)
        {
            _audio.Stop();
            _localPlaying = false;
            NowPlayingTitle.Text = "Nothing playing";
            NowPlayingSubtitle.Text = "Add a local audio file to begin";
            PlayPauseButton.Content = "▶ Play";
            SeekSlider.Value = 0;
        }
        var files = _localAudio.Select(t => t.FilePath).ToList();
        _localAudio.Clear();
        _localIndex = -1;
        foreach (var file in files)
        {
            try { File.Delete(file); } catch { }
        }
        StatusText.Text = "Telegram: local audio list cleared.";
    }

    private string BuildLocalListText()
    {
        if (_localAudio.Count == 0) return "The local audio playlist is empty.\nSend or forward audio files to this chat to add them.";
        var lines = _localAudio.Take(20).Select((track, index) =>
        {
            var title = track.Title.Length > 80 ? track.Title[..80] + "…" : track.Title;
            return $"{(_localPlaying && index == _localIndex ? "▶" : $"{index + 1}.")} {title}";
        });
        var suffix = _localAudio.Count > 20 ? $"\n...and {_localAudio.Count - 20} more" : "";
        return "Local audio playlist:\n" + string.Join("\n", lines) + suffix;
    }

    private static string SafeFileName(string name)
    {
        var invalid = Path.GetInvalidFileNameChars();
        var cleaned = string.Concat(name.Select(c => invalid.Contains(c) ? '_' : c)).Trim();
        if (cleaned.Length > 60) cleaned = cleaned[..60];
        return cleaned.Length == 0 ? "audio" : cleaned;
    }

    private string BuildQueueText()
    {
        if (_playlist.Count == 0) return "The shared queue is empty.";
        var lines = _playlist.Take(20).Select((track, index) =>
            $"{(index == PlaylistList.SelectedIndex ? "▶" : $"{index + 1}.")} {track.Title}");
        var suffix = _playlist.Count > 20 ? $"\n...and {_playlist.Count - 20} more" : "";
        return "Shared queue:\n" + string.Join("\n", lines) + suffix;
    }

    private static string BuildTelegramHelp(TelegramRole role)
    {
        const string readCommands = "/queue - show shared queue\n/now - current track\n/whoami - your ID and role\n/help - commands";
        if (role == TelegramRole.Listener) return "Clubdeck remote control (Listener)\n" + readCommands;
        var djCommands = readCommands + "\n/play - play or resume\n/pause - pause\n/stop - stop\n/next or /skip - next track\n/prev - previous track\n/add URL - add a link to shared queue\n/search words - search YouTube\n/room CLUBHOUSE_URL - join a room, request stage, and wait for approval\n/roomcancel - stop the current room workflow\n/findroom words - find a room by title, club, speaker or ID\n/joinroom words|#n|id:ID|link - join a found room\n/netdiag - network and Clubdeck connectivity check\n/volume 0-100 - set volume";
        return role == TelegramRole.Admin
            ? "Clubdeck remote control (Admin)\n" + djCommands + "\n/pingallow Display Name - allow a Clubhouse Ping sender (use | for multiple names)\n/pingremove Display Name - remove a sender\n/pinglist - list allowed senders\n/pingstart or /pingstop - control the always-on Ping monitor\n/pingstatus - monitor status\n/club NAME - set or change the club to watch\n/watch [NAME] - start watching (optionally set the club first)\n/unwatch - stop watching\n/watchstatus - watcher state\n/launch - start Clubdeck in debug mode (required for the watcher)\n/uidump - send a dump of the Clubdeck page elements\n/allow ID dj|listener - authorize user\n/role ID ROLE - change role\n/revoke ID - remove access\n/users - list users\n/clear - clear shared queue"
            : "Clubdeck remote control (DJ)\n" + djCommands;
    }

    private void AddRemoteTrackToQueue(OnlineMediaResult result)
    {
        var track = new Track
        {
            Title = result.Title,
            FilePath = result.SourceUrl,
            StreamUrl = result.StreamUrl,
            Kind = result.Kind,
            DurationText = MediaFormatCatalog.FormatDuration(result.Duration)
        };
        _playlist.Add(track);
        if (PlaylistList.SelectedIndex < 0) PlaylistList.SelectedIndex = 0;
        StatusText.Text = "Telegram: added to shared queue: " + result.Title;
    }

    private void ClearPlaylist_ClickFromRemote()
    {
        ResetPlaybackSurface();
        _playlist.Clear();
    }

    private void ResetPlaybackSurface()
    {
        _audio.Stop();
        _advanceGuard.Reset();
        _currentTrack = null;
        ApplyTrackPresentation(null);
        NowPlayingTitle.Text = "Nothing playing";
        NowPlayingSubtitle.Text = "Add a local audio or video file to begin";
        PlayPauseButton.Content = "▶ Play";
        SeekSlider.Value = 0;
        CurrentTimeText.Text = "00:00";
        DurationText.Text = "00:00";
    }

    private void PlayPause_Click(object sender, RoutedEventArgs e)
    {
        if (PlaylistList.SelectedItem is not Track track)
        {
            StatusText.Text = "Add a file and select it first.";
            return;
        }

        if (_audio.IsPlaying)
        {
            _audio.Pause();
            PlayPauseButton.Content = "▶ Play";
            return;
        }

        // After a file finishes, LibVLC keeps the position at the end. Resuming there would
        // immediately finish again, so a finished item is restarted from the beginning.
        if (_audio.Length > 0 && _audio.Position >= 0.999f)
        {
            PlayTrack(track);
            return;
        }

        try
        {
            _audio.Play();
            PlayPauseButton.Content = "Ⅱ Pause";
        }
        catch (Exception ex)
        {
            PlayTrack(track);
            StatusText.Text = "Restarted playback: " + ex.Message;
        }
    }

    private void Stop_Click(object sender, RoutedEventArgs e)
    {
        _audio.Stop();
        PlayPauseButton.Content = "▶ Play";
    }

    private void Previous_Click(object sender, RoutedEventArgs e) => SelectRelative(-1);
    private void Next_Click(object sender, RoutedEventArgs e) => SelectRelative(1);

    private void SelectRelative(int delta)
    {
        if (_playlist.Count == 0) return;
        int index = PlaylistList.SelectedIndex < 0 ? 0 : PlaylistList.SelectedIndex;
        index = (index + delta + _playlist.Count) % _playlist.Count;
        PlaylistList.SelectedIndex = index;
        PlaylistList.ScrollIntoView(PlaylistList.SelectedItem);
    }

    private void ClearPlaylist_Click(object sender, RoutedEventArgs e)
    {
        ResetPlaybackSurface();
        _playlist.Clear();
    }

    private void VolumeSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_audio is null) return;
        _audio.Volume = (int)e.NewValue;
        if (VolumeText is not null) VolumeText.Text = $"{(int)e.NewValue}%";
    }

    private void SeekSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_isSeeking && _audio is not null) _audio.Position = (float)e.NewValue;
    }

    private void SeekSlider_PreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e) => _isSeeking = true;
    private void SeekSlider_PreviewMouseLeftButtonUp(object sender, MouseButtonEventArgs e) => _isSeeking = false;

    private void Timer_Tick(object? sender, EventArgs e)
    {
        UpdateEqualizer();
        UpdateMuteUi();

        if (_audio.Length <= 0)
        {
            if (!_isSeeking) SeekSlider.Value = 0;
            CurrentTimeText.Text = "00:00";
            DurationText.Text = "00:00";
            return;
        }

        if (!_isSeeking) SeekSlider.Value = _audio.Position;
        CurrentTimeText.Text = FormatTime((long)(_audio.Length * _audio.Position / 1000));
        DurationText.Text = FormatTime(_audio.Length / 1000);

        // The progress timer is a safety net only: LibVLC's EndReached normally advances first, and
        // PlaybackAdvanceGuard makes sure the two signals can never both skip a track.
        if (!_audio.IsPlaying && _audio.Position >= 0.999f)
            AdvanceAfterEnd();
    }

    /// <summary>
    /// Animates the audio-stage bars. Values are only randomised while audio is actually playing so
    /// a paused player shows a calm, static row instead of a fake "live" meter.
    /// </summary>
    private void UpdateEqualizer()
    {
        var active = _audio.IsPlaying && !_isVideoActive && !_audio.IsMuted;
        for (var index = 0; index < _equalizerLevels.Count; index++)
        {
            var target = active ? _equalizerRandom.Next(4, 40) : 4d;
            _equalizerLevels[index] = target;
        }
    }

    private void Audio_PlaybackEnded(object? sender, EventArgs e) =>
        Dispatcher.BeginInvoke(new Action(AdvanceAfterEnd));

    private void Audio_PlaybackFailed(object? sender, string message) =>
        Dispatcher.BeginInvoke(new Action(() =>
        {
            StatusText.Text = "Playback error: " + message;
            PlayPauseButton.Content = "▶ Play";
        }));

    /// <summary>
    /// Called from both LibVLC's EndReached event and the progress timer. Only one of the two
    /// signals inside the debounce window is allowed to move the playlist forward. The <c>_advancing</c>
    /// re-entrancy flag covers the case where the guard's window has already expired but the
    /// previous advance is still opening the next file (seeking a new LibVLC media is asynchronous).
    /// </summary>
    private void AdvanceAfterEnd()
    {
        if (_advancing) return;

        if (!_advanceGuard.ShouldAdvance())
        {
            PlayPauseButton.Content = "▶ Play";
            return;
        }

        _advancing = true;
        try
        {
            if (_localPlaying)
            {
                if (_localAudio.Count > 1)
                {
                    try { PlayLocalAt(_localIndex + 1); }
                    catch (Exception ex)
                    {
                        _audio.Stop();
                        _localPlaying = false;
                        PlayPauseButton.Content = "▶ Play";
                        StatusText.Text = "Local audio error: " + ex.Message;
                    }
                }
                else
                {
                    PlayPauseButton.Content = "▶ Play";
                }
                return;
            }

            // A queue with one item simply stops at the end. Looping the same track automatically
            // would keep re-opening the audio output forever.
            if (_playlist.Count <= 1)
            {
                PlayPauseButton.Content = "▶ Play";
                return;
            }

            var current = PlaylistList.SelectedIndex;
            var next = current < 0 ? 0 : (current + 1) % _playlist.Count;
            PlaylistList.SelectedIndex = next;
            PlaylistList.ScrollIntoView(PlaylistList.SelectedItem);
        }
        finally
        {
            _advancing = false;
        }
    }

    private void Fullscreen_Click(object sender, RoutedEventArgs e) => SetFullscreen(!_isFullscreen);

    /// <summary>
    /// Expands the video surface by hiding the chrome around it. The VideoView itself is a native
    /// child window, so the surrounding WPF panels are collapsed instead of layering over it.
    /// Audio-only playback cannot be fullscreened and is left untouched.
    /// </summary>
    private void SetFullscreen(bool enabled)
    {
        if (enabled == _isFullscreen) return;

        if (enabled)
        {
            if (!_isVideoActive)
            {
                StatusText.Text = "Fullscreen is available while a video is playing.";
                return;
            }

            _fullscreenPreviousStyle = WindowStyle;
            _fullscreenPreviousState = WindowState;
            _fullscreenPreviousResizeMode = ResizeMode;
            _fullscreenPreviousMargin = RootGrid.Margin;
            _fullscreenPreviousPadding = PlaybackPanel.Padding;
            _fullscreenPreviousBorderThickness = PlaybackPanel.BorderThickness;
            _fullscreenPreviousSideGapWidth = SideGapColumn.Width;
            _fullscreenPreviousSidePanelWidth = SidePanelColumn.Width;
            _fullscreenPreviousPlaybackColumnWidth = PlaybackColumn.Width;
            _fullscreenPreviousCornerRadius = PlaybackPanel.CornerRadius;
            _fullscreenPreviousMaxWidth = MaxWidth;
            _fullscreenPreviousMaxHeight = MaxHeight;

            HeaderPanel.Visibility = Visibility.Collapsed;
            FooterPanel.Visibility = Visibility.Collapsed;
            SidePanel.Visibility = Visibility.Collapsed;

            RootGrid.Margin = new Thickness(0);
            PlaybackColumn.Width = new GridLength(1, GridUnitType.Star);
            SideGapColumn.Width = new GridLength(0);
            SidePanelColumn.Width = new GridLength(0);
            PlaybackPanel.Padding = new Thickness(0);
            PlaybackPanel.BorderThickness = new Thickness(0);
            PlaybackPanel.CornerRadius = new CornerRadius(0);

            // The rows that carry the title and transport controls must stay usable in fullscreen,
            // so they are kept but the video surface is given every remaining pixel.
            MaxWidth = double.PositiveInfinity;
            MaxHeight = double.PositiveInfinity;
            WindowStyle = WindowStyle.None;
            ResizeMode = ResizeMode.NoResize;
            WindowState = WindowState.Maximized;

            FullscreenButton.Content = "⛶ Exit fullscreen";
            _isFullscreen = true;
            StatusText.Text = "Fullscreen video. Press F11 or Esc to return.";
        }
        else
        {
            WindowState = WindowState.Normal;
            WindowStyle = _fullscreenPreviousStyle;
            ResizeMode = _fullscreenPreviousResizeMode;
            WindowState = _fullscreenPreviousState;

            HeaderPanel.Visibility = Visibility.Visible;
            FooterPanel.Visibility = Visibility.Visible;
            SidePanel.Visibility = Visibility.Visible;

            RootGrid.Margin = _fullscreenPreviousMargin;
            PlaybackColumn.Width = _fullscreenPreviousPlaybackColumnWidth;
            SideGapColumn.Width = _fullscreenPreviousSideGapWidth;
            SidePanelColumn.Width = _fullscreenPreviousSidePanelWidth;
            PlaybackPanel.Padding = _fullscreenPreviousPadding;
            PlaybackPanel.BorderThickness = _fullscreenPreviousBorderThickness;
            PlaybackPanel.CornerRadius = _fullscreenPreviousCornerRadius;

            MaxWidth = _fullscreenPreviousMaxWidth;
            MaxHeight = _fullscreenPreviousMaxHeight;

            FullscreenButton.Content = "⛶ Fullscreen";
            _isFullscreen = false;
            StatusText.Text = "Exited fullscreen.";
        }
    }

    private void Window_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.F11)
        {
            SetFullscreen(!_isFullscreen);
            e.Handled = true;
            return;
        }
        if (e.Key == Key.Escape && _isFullscreen)
        {
            SetFullscreen(false);
            e.Handled = true;
            return;
        }
        if (e.Key == Key.Space && Keyboard.FocusedElement is not TextBox and not PasswordBox)
        {
            if (PlaylistList.SelectedItem is not null)
            {
                PlayPause_Click(this, new RoutedEventArgs());
                e.Handled = true;
            }
            return;
        }
    }

    private void Mute_Click(object sender, RoutedEventArgs e)
    {
        _audio.IsMuted = !_audio.IsMuted;
        UpdateMuteUi();
        StatusText.Text = _audio.IsMuted ? "Audio muted." : "Audio unmuted.";
    }

    /// <summary>
    /// Reflects the real LibVLC mute flag, which Telegram and the Mini App can also change, so the
    /// button never shows a stale icon.
    /// </summary>
    private void UpdateMuteUi()
    {
        if (MuteButton is null) return;

        var muted = _audio.IsMuted;
        if (_muteUiState == muted) return;
        _muteUiState = muted;
        MuteButton.Content = muted ? "🔇" : "🔊";
        MuteButton.ToolTip = muted ? "Unmute" : "Mute";
    }

    private static string FormatTime(long seconds) => TimeSpan.FromSeconds(Math.Max(0, seconds)).ToString(@"mm\:ss");
}
