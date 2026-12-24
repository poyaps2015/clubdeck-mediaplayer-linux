using ClubdeckMediaPlayer.Models;
using LibVLCSharp.Shared;
using LibVLCSharp.Shared.Structures;

namespace Clubdeck.Cloud.Host.Player;

/// <summary>
/// Headless LibVLC engine configured with --vout=dummy and --aout=pulse for minimal cloud RAM/CPU usage.
/// Decodes both audio and video containers while routing audio directly into PulseAudio (clubdeck_player)
/// without allocating an X11 or OpenGL video window.
/// </summary>
public sealed class HeadlessVlcEngine : IMediaPlaybackEngine
{
    private static readonly string[] AudioLogErrorMarkers =
    {
        "pulse",
        "audio output",
        "audio device",
        "cannot write",
        "connection terminated",
        "failed to connect",
        "could not connect",
        "sink"
    };

    private readonly LibVLC _libVlc;
    private readonly MediaPlayer _player;
    private readonly object _outputSync = new();
    private Media? _currentMedia;
    private string? _selectedOutputDeviceId;
    private string? _lastAudioError;
    private bool _muted;
    private bool _stoppedExplicitly;
    private long _lastProgressBroadcastTicks;
    private bool _disposed;
    private bool _audioOutputInitialized;
    private bool _outputNeedsReconnect;

    public string EngineName => "LibVLC-Headless";
    public bool IsHealthy
    {
        get
        {
            lock (_outputSync)
            {
                return !_disposed &&
                       _audioOutputInitialized &&
                       !_outputNeedsReconnect &&
                       string.IsNullOrEmpty(_lastAudioError);
            }
        }
    }

    public bool AudioOutputInitialized
    {
        get
        {
            lock (_outputSync) return !_disposed && _audioOutputInitialized && !_outputNeedsReconnect;
        }
    }

    public string? LastAudioError
    {
        get
        {
            lock (_outputSync) return _lastAudioError;
        }
    }

    public bool IsPlaying => !_disposed && _player.IsPlaying;
    public long LengthMs => _disposed ? 0 : _player.Length;
    public string? SelectedOutputDeviceId
    {
        get
        {
            lock (_outputSync) return _selectedOutputDeviceId;
        }
    }

    public event EventHandler? PlaybackEnded;
    public event EventHandler<string>? PlaybackFailed;
    public event EventHandler? PlaybackStateChanged;

    public HeadlessVlcEngine()
    {
        Core.Initialize();
        _libVlc = new LibVLC(
            "--quiet",
            "--vout=dummy",
            "--aout=pulse",
            "--no-video-title-show",
            "--no-snapshot-preview",
            "--no-osd",
            "--no-stats");

        _player = new MediaPlayer(_libVlc)
        {
            Volume = 75,
            EnableKeyInput = false,
            EnableMouseInput = false
        };

        try
        {
            _libVlc.Log += OnLibVlcLog;
            if (!_player.SetAudioOutput("pulse"))
            {
                throw new InvalidOperationException(
                    "LibVLC could not initialize the PulseAudio audio output module.");
            }
            _audioOutputInitialized = true;
        }
        catch
        {
            _disposed = true;
            try { _libVlc.Log -= OnLibVlcLog; } catch { }
            try { _player.Dispose(); } catch { }
            try { _libVlc.Dispose(); } catch { }
            throw;
        }

        _player.Playing += (_, _) => RaiseStateChanged();
        _player.Paused += (_, _) => RaiseStateChanged();
        _player.Stopped += (_, _) => RaiseStateChanged();
        _player.LengthChanged += (_, _) => RaiseStateChanged();
        _player.TimeChanged += (_, _) =>
        {
            // Throttle progress notifications to ~2 Hz so WebSocket clients receive smooth real-time progress without flooding
            var now = Environment.TickCount64;
            var prev = Interlocked.Read(ref _lastProgressBroadcastTicks);
            if (now - prev >= 500 && Interlocked.CompareExchange(ref _lastProgressBroadcastTicks, now, prev) == prev)
            {
                RaiseStateChanged();
            }
        };
        _player.EndReached += (_, _) => ThreadPool.QueueUserWorkItem(_ => PlaybackEnded?.Invoke(this, EventArgs.Empty));
        _player.EncounteredError += (_, _) => ThreadPool.QueueUserWorkItem(_ =>
        {
            lock (_outputSync)
            {
                _lastAudioError ??= "LibVLC encountered a playback/decode error.";
            }
            PlaybackFailed?.Invoke(this, "LibVLC could not decode this media item.");
        });
    }

    private void OnLibVlcLog(object? sender, LogEventArgs e)
    {
        if (_disposed || e is null) return;
        if (e.Level < LibVLCSharp.Shared.LogLevel.Warning) return;

        var message = e.Message ?? string.Empty;
        var module = e.Module ?? string.Empty;
        var combined = module + " " + message;

        var isAudioError = false;
        foreach (var marker in AudioLogErrorMarkers)
        {
            if (combined.Contains(marker, StringComparison.OrdinalIgnoreCase))
            {
                isAudioError = true;
                break;
            }
        }
        if (!isAudioError) return;

        var detail = message.Trim();
        if (detail.Length == 0) detail = module.Trim();
        if (!string.IsNullOrWhiteSpace(module) &&
            detail.IndexOf(module, StringComparison.OrdinalIgnoreCase) < 0)
        {
            detail = $"{module}: {detail}";
        }
        if (detail.Length > 240) detail = detail[..240];

        lock (_outputSync)
        {
            if (_disposed) return;
            _lastAudioError = "LibVLC audio output error: " + detail;
            _audioOutputInitialized = false;
            _outputNeedsReconnect = true;
        }
    }

    private void RaiseStateChanged() =>
        ThreadPool.QueueUserWorkItem(_ =>
        {
            if (!_disposed) PlaybackStateChanged?.Invoke(this, EventArgs.Empty);
        });

    public bool IsMuted
    {
        get => _muted;
        set
        {
            _muted = value;
            if (!_disposed) _player.Mute = value;
        }
    }

    public int Volume
    {
        get => _disposed ? 0 : _player.Volume;
        set
        {
            if (!_disposed) _player.Volume = Math.Clamp(value, 0, 100);
        }
    }

    public float Position
    {
        get => _disposed ? 0f : _player.Position;
        set
        {
            if (!_disposed) _player.Position = Math.Clamp(value, 0f, 1f);
        }
    }

    public IReadOnlyList<AudioOutputDeviceOption> GetOutputDevices()
    {
        if (_disposed) return Array.Empty<AudioOutputDeviceOption>();

        lock (_outputSync)
        {
            if (!EnsureAudioOutputReadyLocked())
                throw new InvalidOperationException(_lastAudioError ?? "LibVLC audio output is not ready.");

            AudioOutputDevice[] devices = _player.AudioOutputDeviceEnum ?? Array.Empty<AudioOutputDevice>();
            return devices
                .Where(d => !string.IsNullOrWhiteSpace(d.DeviceIdentifier))
                .Select(d => new AudioOutputDeviceOption(
                    string.IsNullOrWhiteSpace(d.Description) ? d.DeviceIdentifier : d.Description,
                    d.DeviceIdentifier))
                .GroupBy(d => d.DeviceIdentifier, StringComparer.OrdinalIgnoreCase)
                .Select(g => g.First())
                .OrderBy(d => d.Name, StringComparer.OrdinalIgnoreCase)
                .ToList();
        }
    }

    public void SetOutputDevice(string deviceIdentifier)
    {
        if (string.IsNullOrWhiteSpace(deviceIdentifier))
            throw new ArgumentException("Device identifier is required.", nameof(deviceIdentifier));
        if (_disposed) return;

        lock (_outputSync)
        {
            if (!EnsureAudioOutputReadyLocked())
                throw new InvalidOperationException(_lastAudioError ?? "LibVLC audio output is not ready.");

            _player.SetOutputDevice(deviceIdentifier);

            var actual = _player.OutputDevice;
            if (!string.IsNullOrWhiteSpace(actual) &&
                !string.Equals(actual, deviceIdentifier, StringComparison.OrdinalIgnoreCase))
            {
                var error = $"LibVLC did not accept audio sink '{deviceIdentifier}' (active sink is '{actual}').";
                _lastAudioError = error;
                _outputNeedsReconnect = true;
                throw new InvalidOperationException(error);
            }

            _selectedOutputDeviceId = deviceIdentifier;
            _lastAudioError = null;
        }
    }

    public void ResetAudioOutputSelection()
    {
        if (_disposed) return;

        lock (_outputSync)
        {
            _selectedOutputDeviceId = null;
            _lastAudioError = null;

            if (!_player.SetAudioOutput("pulse"))
            {
                var error = "LibVLC could not re-initialize the PulseAudio audio output module.";
                _lastAudioError = error;
                _audioOutputInitialized = false;
                _outputNeedsReconnect = true;
                throw new InvalidOperationException(error);
            }

            _audioOutputInitialized = true;
            _outputNeedsReconnect = false;
        }
    }

    public void InvalidateAudioOutputState()
    {
        if (_disposed) return;

        lock (_outputSync)
        {
            _selectedOutputDeviceId = null;
            _audioOutputInitialized = false;
            _outputNeedsReconnect = true;
            _lastAudioError ??= "PulseAudio became unavailable; LibVLC audio output state was invalidated.";
        }

        _stoppedExplicitly = true;
        try { _player.Stop(); } catch { }
    }

    private bool EnsureAudioOutputReadyLocked()
    {
        if (_disposed) return false;
        if (_audioOutputInitialized && !_outputNeedsReconnect) return true;

        if (!_player.SetAudioOutput("pulse"))
        {
            _lastAudioError ??= "LibVLC could not re-initialize the PulseAudio audio output module.";
            _audioOutputInitialized = false;
            _outputNeedsReconnect = true;
            return false;
        }

        _audioOutputInitialized = true;
        _outputNeedsReconnect = false;
        _lastAudioError = null;
        return true;
    }

    public void PlayFile(string path)
    {
        if (!File.Exists(path))
            throw new FileNotFoundException("Media file not found.", path);
        StartMedia(new Media(_libVlc, new Uri(Path.GetFullPath(path))));
    }

    public void PlayStream(string streamUrl)
    {
        if (!Uri.TryCreate(streamUrl, UriKind.Absolute, out var uri))
            throw new ArgumentException("Invalid stream URL.", nameof(streamUrl));
        StartMedia(new Media(_libVlc, uri));
    }

    public void Play()
    {
        if (_disposed) return;

        lock (_outputSync)
        {
            if (!EnsureAudioOutputReadyLocked())
                throw new InvalidOperationException(_lastAudioError ?? "LibVLC audio output is not ready.");

            if (!string.IsNullOrWhiteSpace(_selectedOutputDeviceId))
            {
                _player.SetOutputDevice(_selectedOutputDeviceId);
            }

            var hadCurrentMedia = _currentMedia is not null;
            var wasPlaying = false;
            try { wasPlaying = _player.IsPlaying; } catch { }

            bool started;
            if (_stoppedExplicitly && _currentMedia is not null)
            {
                _stoppedExplicitly = false;
                started = _player.Play(_currentMedia);
            }
            else
            {
                _stoppedExplicitly = false;
                started = _player.Play();
            }

            if (!started && !wasPlaying)
            {
                var error = hadCurrentMedia
                    ? "LibVLC could not resume media playback."
                    : null;
                if (error is not null)
                {
                    _lastAudioError = error;
                    throw new InvalidOperationException(error);
                }
                // No media loaded yet: Play() returning false is not an error and must not throw.
                return;
            }

            _lastAudioError = null;
            _player.Mute = _muted;
        }
    }

    public void Pause()
    {
        if (!_disposed) _player.SetPause(true);
    }

    public void Stop()
    {
        if (_disposed) return;
        _stoppedExplicitly = true;
        _player.Stop();
    }

    private void StartMedia(Media media)
    {
        if (_disposed)
        {
            media.Dispose();
            return;
        }

        lock (_outputSync)
        {
            if (!EnsureAudioOutputReadyLocked())
            {
                media.Dispose();
                throw new InvalidOperationException(_lastAudioError ?? "LibVLC audio output is not ready.");
            }

            if (!string.IsNullOrWhiteSpace(_selectedOutputDeviceId))
            {
                _player.SetOutputDevice(_selectedOutputDeviceId);
            }

            _stoppedExplicitly = false;
            var old = Interlocked.Exchange(ref _currentMedia, media);
            try { old?.Dispose(); } catch { }

            if (!_player.Play(media))
            {
                var error = "LibVLC could not start media playback.";
                _lastAudioError = error;
                throw new InvalidOperationException(error);
            }

            _lastAudioError = null;
            _player.Mute = _muted;
        }
    }

    public void Dispose()
    {
        lock (_outputSync)
        {
            if (_disposed) return;
            _disposed = true;
            _audioOutputInitialized = false;
        }
        try { _libVlc.Log -= OnLibVlcLog; } catch { }
        try { _player.Stop(); } catch { }
        try { _currentMedia?.Dispose(); } catch { }
        try { _player.Dispose(); } catch { }
        try { _libVlc.Dispose(); } catch { }
    }
}
