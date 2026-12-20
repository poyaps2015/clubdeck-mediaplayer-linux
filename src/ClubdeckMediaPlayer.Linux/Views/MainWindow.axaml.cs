using System.Collections.ObjectModel;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using ClubdeckMediaPlayer.Models;
using ClubdeckMediaPlayer.Services;
using Track = ClubdeckMediaPlayer.Models.Track;

namespace ClubdeckMediaPlayer.Views;

public partial class MainWindow : Window
{
    private readonly AudioPlayerService _audio = new();
    private readonly OnlineMediaService _online = new();
    private readonly ClubWatcherService _clubWatcher = new();
    private readonly CloudflareTunnelService _tunnel = new();
    private readonly PlaybackAdvanceGuard _advanceGuard = new();
    private readonly ObservableCollection<Track> _playlist = new();
    private readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromMilliseconds(350) };

    private readonly PlayerWebSocketSettings _wsSettings = PlayerWebSocketSettings.Load();
    private readonly TelegramBotSettings _telegramSettings = TelegramBotSettings.Load();
    private readonly TelegramMiniAppSettings _miniAppSettings = TelegramMiniAppSettings.Load();
    private readonly ClubPingSettings _pingSettings = ClubPingSettings.Load();

    private PlayerWebSocketHost? _webSocketHost;
    private TelegramBotService? _telegramBot;
    private TelegramMiniAppHost? _miniAppHost;

    private int _currentIndex = -1;
    private bool _isSeeking;
    private bool _isFullscreen;
    private WindowState _prevWindowState = WindowState.Normal;

    public MainWindow()
    {
        InitializeComponent();
        PlaylistList.ItemsSource = _playlist;

        _audio.PlaybackEnded += (_, _) => Dispatcher.UIThread.Post(AdvanceAfterEnd);
        _audio.PlaybackFailed += (_, msg) => Dispatcher.UIThread.Post(() => StatusText.Text = msg);

        _timer.Tick += (_, _) => UpdateProgress();
        _timer.Start();

        Opened += (_, _) => OnWindowOpened();
        Closing += (_, _) => OnWindowClosing();
    }

    private async void OnWindowOpened()
    {
        try
        {
            VideoViewControl.MediaPlayer = _audio.Player;
        }
        catch { }

        RefreshOutputDevices();
        VolumeSlider.Value = _audio.Volume;
        VolumeText.Text = $"{_audio.Volume}%";

        PingAllowedUsersBox.Text = string.Join("; ", _pingSettings.AllowedDisplayNames);
        MiniAppPortBox.Text = _miniAppSettings.Port.ToString();
        MiniAppPublicUrlBox.Text = _miniAppSettings.PublicUrl;

        await StartWebSocketHostAsync();
    }

    private void OnWindowClosing()
    {
        _timer.Stop();
        try { _telegramBot?.Dispose(); } catch { }
        try { _miniAppHost?.DisposeAsync().AsTask().GetAwaiter().GetResult(); } catch { }
        try { _tunnel.Dispose(); } catch { }
        try { _clubWatcher.Dispose(); } catch { }
        try { _webSocketHost?.DisposeAsync().AsTask().GetAwaiter().GetResult(); } catch { }
        try { _audio.Dispose(); } catch { }
    }

    private async Task StartWebSocketHostAsync()
    {
        try
        {
            _webSocketHost = new PlayerWebSocketHost
            {
                StateProvider = BuildWsStateSnapshot,
                CommandHandler = HandleWsAdminCommandAsync
            };
            _webSocketHost.Changed += () => Dispatcher.UIThread.Post(UpdateWebSocketUi);
            await _webSocketHost.StartAsync();
            UpdateWebSocketUi();
        }
        catch (Exception ex)
        {
            WebSocketReadyText.Text = "WebSocket failed: " + ex.Message;
            WebSocketIndicator.Fill = Brushes.IndianRed;
        }
    }

    private object BuildWsStateSnapshot() => new
    {
        nowPlaying = _currentIndex >= 0 && _currentIndex < _playlist.Count ? _playlist[_currentIndex].Title : null,
        isPlaying = _audio.IsPlaying,
        isMuted = _audio.IsMuted,
        volume = _audio.Volume,
        queueCount = _playlist.Count
    };

    private async Task<object> HandleWsAdminCommandAsync(PlayerWebSocketCommand cmd)
    {
        switch (cmd.Action)
        {
            case "ping.start":
                await Dispatcher.UIThread.InvokeAsync(() => StartPingMonitor_Click(this, new RoutedEventArgs()));
                return new { ok = true, message = "Ping monitor started." };
            case "ping.stop":
                await Dispatcher.UIThread.InvokeAsync(() => StopPingMonitor_Click(this, new RoutedEventArgs()));
                return new { ok = true, message = "Ping monitor stopped." };
            case "room.cancel":
                _clubWatcher.CancelRoomJoinWorkflow();
                return new { ok = true, message = "Room workflow cancelled." };
            default:
                return new { ok = false, message = "Unsupported command: " + cmd.Action };
        }
    }

    private void UpdateWebSocketUi()
    {
        if (_webSocketHost is null) return;
        WebSocketUrlBox.Text = _webSocketHost.Url;
        WebSocketTokenBox.Text = _webSocketHost.AccessToken;
        WebSocketReadyText.Text = _webSocketHost.IsVerified ? "READY — WebSocket verified" : "Starting…";
        WebSocketStatusText.Text = _webSocketHost.Status;
        WebSocketClientsText.Text = $"Connected clients: {_webSocketHost.ConnectedClients}";
        WebSocketLastEventText.Text = "Last event: " + (_webSocketHost.LastEventSummary ?? "none");
        WebSocketLastAckText.Text = "Last acknowledgement: " + (_webSocketHost.LastAckSummary ?? "none");
        WebSocketIndicator.Fill = _webSocketHost.IsVerified ? Brushes.LimeGreen : Brushes.Orange;
    }

    private void RefreshOutputDevices()
    {
        var devices = _audio.GetOutputDevices();
        OutputDeviceCombo.ItemsSource = devices;
        if (devices.Count == 0)
        {
            OutputDeviceHint.Text = "LibVLC did not return an output-device list. Playback uses the PulseAudio default.";
            return;
        }

        var preferred = devices.FirstOrDefault(d =>
            d.Name.Contains("ClubdeckPlayer", StringComparison.OrdinalIgnoreCase) ||
            d.DeviceIdentifier.Contains("clubdeck_player", StringComparison.OrdinalIgnoreCase));
        OutputDeviceCombo.SelectedItem = preferred ?? devices[0];
        if (preferred is null)
            OutputDeviceHint.Text = "ClubdeckPlayer sink not found. Run setup-audio-routing.sh or choose a device manually.";
    }

    private void OutputDeviceCombo_SelectionChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (OutputDeviceCombo.SelectedItem is AudioOutputDeviceOption opt)
        {
            _audio.SetOutputDevice(opt.DeviceIdentifier);
            StatusText.Text = $"Output device: {opt.Name}";
        }
    }

    private void RefreshDevices_Click(object? sender, RoutedEventArgs e) => RefreshOutputDevices();

    private async void AddFiles_Click(object? sender, RoutedEventArgs e)
    {
        var files = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = "Add Audio or Video Files",
            AllowMultiple = true
        });
        foreach (var file in files)
        {
            var path = file.TryGetLocalPath();
            if (string.IsNullOrWhiteSpace(path)) continue;
            var kind = MediaFormatCatalog.IsVideoFile(path) ? MediaKind.Video : MediaKind.Audio;
            _playlist.Add(new Track
            {
                Title = Path.GetFileNameWithoutExtension(path),
                FilePath = path,
                Kind = kind
            });
        }
        if (_currentIndex < 0 && _playlist.Count > 0) PlayIndex(0);
    }

    private async void AddOnlineUrl_Click(object? sender, RoutedEventArgs e)
    {
        var url = OnlineUrlBox.Text?.Trim();
        if (string.IsNullOrWhiteSpace(url)) return;
        StatusText.Text = "Resolving URL with yt-dlp…";
        try
        {
            var res = await _online.ResolveUrlAsync(url);
            _playlist.Add(new Track
            {
                Title = res.Title,
                FilePath = res.StreamUrl,
                StreamUrl = res.StreamUrl,
                Kind = MediaKind.Audio
            });
            OnlineUrlBox.Text = "";
            StatusText.Text = "Added: " + res.Title;
            if (_currentIndex < 0) PlayIndex(_playlist.Count - 1);
        }
        catch (Exception ex)
        {
            StatusText.Text = "Error: " + ex.Message;
        }
    }

    private async void SearchOnline_Click(object? sender, RoutedEventArgs e)
    {
        var q = OnlineSearchBox.Text?.Trim();
        if (string.IsNullOrWhiteSpace(q)) return;
        StatusText.Text = "Searching YouTube…";
        try
        {
            var res = await _online.SearchAsync(q);
            _playlist.Add(new Track
            {
                Title = res.Title,
                FilePath = res.StreamUrl,
                StreamUrl = res.StreamUrl,
                Kind = MediaKind.Audio
            });
            OnlineSearchBox.Text = "";
            StatusText.Text = "Added: " + res.Title;
            if (_currentIndex < 0) PlayIndex(_playlist.Count - 1);
        }
        catch (Exception ex)
        {
            StatusText.Text = "Search error: " + ex.Message;
        }
    }

    private void ClearPlaylist_Click(object? sender, RoutedEventArgs e)
    {
        _audio.Stop();
        _playlist.Clear();
        _currentIndex = -1;
        NowPlayingTitle.Text = "Nothing playing";
        NowPlayingSubtitle.Text = "Add a local audio or video file to begin";
        AudioStageOverlay.IsVisible = true;
        PlayPauseButton.Content = "▶ Play";
    }

    private void PlaylistList_DoubleTapped(object? sender, TappedEventArgs e)
    {
        if (PlaylistList.SelectedIndex >= 0) PlayIndex(PlaylistList.SelectedIndex);
    }

    private void PlayIndex(int index)
    {
        if (index < 0 || index >= _playlist.Count) return;
        _currentIndex = index;
        PlaylistList.SelectedIndex = index;
        var track = _playlist[index];

        _advanceGuard.Reset();
        try
        {
            if (track.IsOnline && track.StreamUrl is not null) _audio.PlayStream(track.StreamUrl);
            else _audio.PlayFile(track.FilePath);

            NowPlayingTitle.Text = track.Title;
            NowPlayingSubtitle.Text = track.IsOnline ? (track.StreamUrl ?? track.FilePath) : track.FilePath;
            KindBadgeText.Text = track.KindLabel;
            AudioStageOverlay.IsVisible = !track.IsVideo;
            PlayPauseButton.Content = "⏸ Pause";
            StatusText.Text = $"Playing {track.KindLabel.ToLowerInvariant()}: {track.Title}";
        }
        catch (Exception ex)
        {
            StatusText.Text = "Playback error: " + ex.Message;
        }
    }

    private void AdvanceAfterEnd()
    {
        if (!_advanceGuard.ShouldAdvance()) return;
        if (_currentIndex + 1 < _playlist.Count) PlayIndex(_currentIndex + 1);
        else
        {
            PlayPauseButton.Content = "▶ Play";
            StatusText.Text = "Playlist finished.";
        }
    }

    private void PlayPause_Click(object? sender, RoutedEventArgs e)
    {
        if (_audio.IsPlaying)
        {
            _audio.Pause();
            PlayPauseButton.Content = "▶ Play";
        }
        else if (_currentIndex >= 0)
        {
            _audio.Play();
            PlayPauseButton.Content = "⏸ Pause";
        }
        else if (_playlist.Count > 0)
        {
            PlayIndex(0);
        }
    }

    private void Stop_Click(object? sender, RoutedEventArgs e)
    {
        _audio.Stop();
        PlayPauseButton.Content = "▶ Play";
    }

    private void Next_Click(object? sender, RoutedEventArgs e)
    {
        if (_playlist.Count == 0) return;
        PlayIndex((_currentIndex + 1) % _playlist.Count);
    }

    private void Prev_Click(object? sender, RoutedEventArgs e)
    {
        if (_playlist.Count == 0) return;
        PlayIndex(_currentIndex <= 0 ? _playlist.Count - 1 : _currentIndex - 1);
    }

    private void Mute_Click(object? sender, RoutedEventArgs e)
    {
        _audio.IsMuted = !_audio.IsMuted;
        MuteButton.Content = _audio.IsMuted ? "🔇" : "🔊";
    }

    private void VolumeSlider_ValueChanged(object? sender, RangeBaseValueChangedEventArgs e)
    {
        var v = (int)Math.Round(e.NewValue);
        _audio.Volume = v;
        if (VolumeText is not null) VolumeText.Text = $"{v}%";
    }

    private void SeekSlider_ValueChanged(object? sender, RangeBaseValueChangedEventArgs e)
    {
        if (_isSeeking) return;
        if (Math.Abs(e.NewValue - e.OldValue) > 0.02)
            _audio.Position = (float)e.NewValue;
    }

    private void UpdateProgress()
    {
        if (!_audio.IsPlaying) return;
        _isSeeking = true;
        SeekSlider.Value = _audio.Position;
        _isSeeking = false;
        var len = _audio.Length;
        CurrentTimeText.Text = len > 0 ? FormatTime((long)(_audio.Position * len)) : "00:00";
        DurationText.Text = FormatTime(len);
    }

    private static string FormatTime(long ms)
    {
        if (ms <= 0) return "00:00";
        var t = TimeSpan.FromMilliseconds(ms);
        return t.TotalHours >= 1 ? t.ToString(@"hh\:mm\:ss") : t.ToString(@"mm\:ss");
    }

    private void Fullscreen_Click(object? sender, RoutedEventArgs e) => ToggleFullscreen();

    private void Window_KeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key == Key.F11) ToggleFullscreen();
        else if (e.Key == Key.Escape && _isFullscreen) ToggleFullscreen();
    }

    private void ToggleFullscreen()
    {
        _isFullscreen = !_isFullscreen;
        if (_isFullscreen)
        {
            _prevWindowState = WindowState;
            WindowState = WindowState.FullScreen;
            SidePanel.IsVisible = false;
            HeaderPanel.IsVisible = false;
            FooterPanel.IsVisible = false;
        }
        else
        {
            WindowState = _prevWindowState;
            SidePanel.IsVisible = true;
            HeaderPanel.IsVisible = true;
            FooterPanel.IsVisible = true;
        }
    }

    private async void JoinRoom_Click(object? sender, RoutedEventArgs e)
    {
        var url = ClubhouseRoomUrlBox.Text?.Trim();
        if (string.IsNullOrWhiteSpace(url)) return;
        ClubhouseWorkflowStatusText.Text = "Joining room…";
        try
        {
            await _clubWatcher.StartRoomJoinWorkflowAsync(url, msg =>
                Dispatcher.UIThread.Post(() => ClubhouseWorkflowStatusText.Text = msg));
        }
        catch (Exception ex)
        {
            ClubhouseWorkflowStatusText.Text = "Room error: " + ex.Message;
        }
    }

    private void CancelRoom_Click(object? sender, RoutedEventArgs e)
    {
        _clubWatcher.CancelRoomJoinWorkflow();
        ClubhouseWorkflowStatusText.Text = "Room workflow cancelled.";
    }

    private void StartPingMonitor_Click(object? sender, RoutedEventArgs e)
    {
        var names = (PingAllowedUsersBox.Text ?? "")
            .Split(new[] { ';', '|', '\n', '\r' }, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        _pingSettings.AllowedDisplayNames = names.ToList();
        _pingSettings.Save();
        _clubWatcher.StartPingMonitor(_pingSettings.AllowedDisplayNames, msg =>
            Dispatcher.UIThread.Post(() => PingMonitorStatusText.Text = msg));
    }

    private void StopPingMonitor_Click(object? sender, RoutedEventArgs e) =>
        _clubWatcher.StopPingMonitor(msg => Dispatcher.UIThread.Post(() => PingMonitorStatusText.Text = msg));

    private void LaunchClubdeck_Click(object? sender, RoutedEventArgs e)
    {
        var path = ClubWatcherService.FindClubdeckPath();
        if (string.IsNullOrWhiteSpace(path))
        {
            PingMonitorStatusText.Text = "Clubdeck not found. Set CDMP_CLUBDECK_PATH or start Clubdeck first.";
            return;
        }
        ClubWatcherService.Launch(path);
        PingMonitorStatusText.Text = "Launched Clubdeck with --remote-debugging-port=9222.";
    }

    private void StartTelegramBot_Click(object? sender, RoutedEventArgs e)
    {
        var token = TelegramTokenBox.Text?.Trim();
        if (string.IsNullOrWhiteSpace(token))
        {
            TelegramBotStatus.Text = "Enter a bot token first.";
            return;
        }
        if (long.TryParse(TelegramAdminIdBox.Text?.Trim(), out var adminId))
        {
            _telegramSettings.AdminUserId = adminId;
            _telegramSettings.Save();
        }
        TelegramBotStatus.Text = "Bot token accepted (wire full TelegramBotService handlers next).";
    }

    private async void StopTelegramBot_Click(object? sender, RoutedEventArgs e)
    {
        if (_telegramBot is not null) await _telegramBot.StopAsync();
        TelegramBotStatus.Text = "Bot is stopped.";
    }

    private async void StartTunnel_Click(object? sender, RoutedEventArgs e)
    {
        if (!int.TryParse(MiniAppPortBox.Text, out var port)) port = 8787;
        var ok = await _tunnel.StartAsync("clubdeck-miniapp", MiniAppPublicUrlBox.Text?.Trim() ?? "", port, msg =>
            Dispatcher.UIThread.Post(() => MiniAppStatus.Text = msg));
        if (!ok) MiniAppStatus.Text = "Failed to start cloudflared tunnel.";
    }

    private async void CopyWebSocketUrl_Click(object? sender, RoutedEventArgs e)
    {
        if (Clipboard is not null && !string.IsNullOrEmpty(WebSocketUrlBox.Text))
            await Clipboard.SetTextAsync(WebSocketUrlBox.Text);
    }

    private async void CopyWebSocketToken_Click(object? sender, RoutedEventArgs e)
    {
        if (Clipboard is not null && !string.IsNullOrEmpty(WebSocketTokenBox.Text))
            await Clipboard.SetTextAsync(WebSocketTokenBox.Text);
    }

    private async void VerifyWebSocket_Click(object? sender, RoutedEventArgs e)
    {
        if (_webSocketHost is not null) await _webSocketHost.VerifyAsync();
        UpdateWebSocketUi();
    }

    private async void RestartWebSocket_Click(object? sender, RoutedEventArgs e)
    {
        if (_webSocketHost is not null) await _webSocketHost.DisposeAsync();
        await StartWebSocketHostAsync();
    }

    private void SendTestWebSocketEvent_Click(object? sender, RoutedEventArgs e)
    {
        _webSocketHost?.PublishSyntheticTestEvent();
        UpdateWebSocketUi();
    }
}
