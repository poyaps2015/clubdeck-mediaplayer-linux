using System.IO;
using LibVLCSharp.Shared;
using LibVLCSharp.Shared.Structures;
using ClubdeckMediaPlayer.Models;

namespace ClubdeckMediaPlayer.Services;

public readonly record struct MediaProbe(TimeSpan? Duration, bool HasVideo)
{
    public static MediaProbe Unknown => new(null, false);
}

/// <summary>
/// Single LibVLC engine for both audio and video. Using one MediaPlayer keeps the configured
/// Windows audio output device (for example Voicemeeter VAIO) identical for every item, which is
/// what routes the video soundtrack into the Clubdeck microphone pipeline. There is deliberately
/// no second player: a second engine would open a second audio output and could double the sound.
/// </summary>
public sealed class AudioPlayerService : IDisposable
{
    private readonly LibVLC _libVlc;
    private readonly MediaPlayer _player;
    private readonly SemaphoreSlim _probeGate = new(1, 1);
    private LibVLC? _probeLibVlc;
    private MediaPlayer? _probePlayer;
    private Media? _currentMedia;
    private string? _selectedOutputDeviceId;
    private bool _muted;
    private bool _disposed;

    public AudioPlayerService()
    {
        Core.Initialize();
        // Video output stays enabled: the WPF VideoView supplies the window handle. Audio-only
        // files simply never open a video output.
        _libVlc = new LibVLC("--quiet", "--no-video-title-show", "--no-snapshot-preview");
        _player = new MediaPlayer(_libVlc)
        {
            Volume = 75,
            EnableKeyInput = false,
            EnableMouseInput = false
        };

        _player.EndReached += HandleEndReached;
        _player.EncounteredError += HandleEncounteredError;
    }

    public event EventHandler? PlaybackEnded;
    public event EventHandler<string>? PlaybackFailed;

    public MediaPlayer Player => _player;

    public bool IsPlaying => _player.IsPlaying;
    public long Length => _player.Length;
    public bool HasVideoTrack => _player.VideoTrackCount > 0;

    /// <summary>
    /// Mute is tracked locally because libvlc drops the flag when the audio output is
    /// re-created for a new media item. Applying the remembered value after each load keeps the
    /// "muted stays muted" promise the UI and Telegram controls rely on.
    /// </summary>
    public bool IsMuted
    {
        get => _muted;
        set
        {
            _muted = value;
            _player.Mute = value;
        }
    }

    public float Position
    {
        get => _player.Position;
        set => _player.Position = Math.Clamp(value, 0f, 1f);
    }

    public int Volume
    {
        get => _player.Volume;
        set => _player.Volume = Math.Clamp(value, 0, 100);
    }

    public IReadOnlyList<AudioOutputDeviceOption> GetOutputDevices()
    {
        // Use LibVLC's own device identifiers. NAudio endpoint IDs are not
        // interchangeable with LibVLC output-device identifiers.
        AudioOutputDevice[] devices = _player.AudioOutputDeviceEnum ?? Array.Empty<AudioOutputDevice>();
        return devices
            .Where(device => !string.IsNullOrWhiteSpace(device.DeviceIdentifier))
            .Select(device => new AudioOutputDeviceOption(
                string.IsNullOrWhiteSpace(device.Description) ? device.DeviceIdentifier : device.Description,
                device.DeviceIdentifier))
            .GroupBy(device => device.DeviceIdentifier, StringComparer.OrdinalIgnoreCase)
            .Select(group => group.First())
            .OrderBy(device => device.Name, StringComparer.CurrentCultureIgnoreCase)
            .ToList();
    }

    public void SetOutputDevice(string deviceIdentifier)
    {
        if (string.IsNullOrWhiteSpace(deviceIdentifier))
            throw new ArgumentException("A valid audio output device must be selected.", nameof(deviceIdentifier));

        _player.SetOutputDevice(deviceIdentifier);
        _selectedOutputDeviceId = deviceIdentifier;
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

    private void StartMedia(Media media)
    {
        _player.Stop();
        _currentMedia?.Dispose();
        _currentMedia = media;
        if (!_player.Play(_currentMedia))
            throw new InvalidOperationException("LibVLC could not start playback.");

        ReapplyOutputDevice();
        if (_muted) _player.Mute = true;
    }

    public void Play()
    {
        if (_currentMedia is null)
            throw new InvalidOperationException("No track is loaded.");
        if (!_player.IsPlaying && !_player.Play())
            throw new InvalidOperationException("LibVLC could not resume playback.");

        ReapplyOutputDevice();
    }

    public void Pause() => _player.Pause();
    public void Stop() => _player.Stop();

    /// <summary>
    /// Copies the current video frame to a JPEG file. Only valid while a video is playing; the
    /// caller keeps the path in the thumbnail cache so playlists can show a preview later.
    /// The width and height are swapped intentionally: libvlc takes the source frame size and
    /// scales into it, while passing 0 keeps the native frame size. A fixed small size is used
    /// here because the list previews never need more.
    /// </summary>
    public bool TakeSnapshot(string filePath, uint width = 320, uint height = 180)
    {
        if (_disposed || string.IsNullOrWhiteSpace(filePath)) return false;
        try
        {
            var folder = Path.GetDirectoryName(filePath);
            if (!string.IsNullOrWhiteSpace(folder)) Directory.CreateDirectory(folder);
            return _player.TakeSnapshot(0, filePath, width, height);
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// Reads duration and stream kinds without touching the active playback. A dedicated probe
    /// engine with a null video/audio output is used because <c>Media.Parse</c> can block
    /// indefinitely inside libvlc for some local containers. That engine never opens a real audio
    /// device, so it cannot disturb the Voicemeeter route of the main player.
    /// </summary>
    public async Task<MediaProbe> ProbeAsync(string path, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
            return MediaProbe.Unknown;

        await _probeGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var (libVlc, player) = EnsureProbeEngine();
            using var media = new Media(libVlc, new Uri(Path.GetFullPath(path)));
            media.AddOption(":no-audio");
            media.AddOption(":no-video");
            media.AddOption(":no-sout-all");
            media.AddOption(":input-repeat=0");

            if (!player.Play(media))
                return MediaProbe.Unknown;

            // Width, height and duration become available once the demuxer has opened the stream.
            // Length is what the playlist shows, so the loop waits for it rather than stopping at
            // the first sign of a video track.
            var deadline = DateTime.UtcNow.AddSeconds(5);
            while (DateTime.UtcNow < deadline && !cancellationToken.IsCancellationRequested)
            {
                if (player.Length > 0) break;
                if (player.State is VLCState.Ended or VLCState.Error)
                    break;
                await Task.Delay(40, cancellationToken).ConfigureAwait(false);
            }

            var length = player.Length;
            var hasVideo = player.VideoTrackCount > 0;

            // The video track is published slightly after the duration for some containers, so give
            // it a short extra window before declaring the file audio-only.
            if (!hasVideo)
            {
                var trackDeadline = DateTime.UtcNow.AddSeconds(2);
                while (DateTime.UtcNow < trackDeadline && !cancellationToken.IsCancellationRequested)
                {
                    if (player.VideoTrackCount > 0) { hasVideo = true; break; }
                    if (player.State is VLCState.Ended or VLCState.Error) break;
                    await Task.Delay(40, cancellationToken).ConfigureAwait(false);
                }
            }

            player.Stop();

            return new MediaProbe(length > 0 ? TimeSpan.FromMilliseconds(length) : null, hasVideo);
        }
        catch (OperationCanceledException)
        {
            return MediaProbe.Unknown;
        }
        catch
        {
            return MediaProbe.Unknown;
        }
        finally
        {
            _probeGate.Release();
        }
    }

    private (LibVLC LibVlc, MediaPlayer Player) EnsureProbeEngine()
    {
        if (_probeLibVlc is not null && _probePlayer is not null) return (_probeLibVlc, _probePlayer);

        // "dummy" output means no window, no audio device and therefore no chance of a second
        // sound path while the main player is routing to Voicemeeter.
        _probeLibVlc = new LibVLC("--quiet", "--vout=dummy", "--aout=dummy", "--no-video-title-show");
        _probePlayer = new MediaPlayer(_probeLibVlc) { EnableKeyInput = false, EnableMouseInput = false, Mute = true };
        return (_probeLibVlc, _probePlayer);
    }

    private void ReapplyOutputDevice()
    {
        // Some Windows audio backends initialize their output only when playback starts, so the
        // selected device is re-applied after each load. This is what keeps video audio on the
        // same Voicemeeter route as audio files.
        if (!string.IsNullOrWhiteSpace(_selectedOutputDeviceId))
            _player.SetOutputDevice(_selectedOutputDeviceId);
    }

    private void HandleEndReached(object? sender, EventArgs e) => PlaybackEnded?.Invoke(this, EventArgs.Empty);

    private void HandleEncounteredError(object? sender, EventArgs e) =>
        PlaybackFailed?.Invoke(this, "LibVLC could not decode this media. The file may be corrupt or use an unsupported codec.");

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;

        try { _player.EndReached -= HandleEndReached; } catch { }
        try { _player.EncounteredError -= HandleEncounteredError; } catch { }
        try { _player.Stop(); } catch { }
        _currentMedia?.Dispose();
        _player.Dispose();

        try { _probePlayer?.Stop(); } catch { }
        try { _probePlayer?.Dispose(); } catch { }
        try { _probeLibVlc?.Dispose(); } catch { }
        _probeGate.Dispose();

        _libVlc.Dispose();
    }
}
