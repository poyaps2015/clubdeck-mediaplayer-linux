using ClubdeckMediaPlayer.Models;

namespace Clubdeck.Cloud.Host.Player;

/// <summary>
/// Headless media playback abstraction so cloud host and automated tests do not depend on a GUI VideoView.
/// </summary>
public interface IMediaPlaybackEngine : IDisposable
{
    string EngineName { get; }
    bool IsHealthy { get; }
    bool IsPlaying { get; }
    bool IsMuted { get; set; }
    int Volume { get; set; }
    float Position { get; set; }
    long LengthMs { get; }
    string? SelectedOutputDeviceId { get; }
    /// <summary>True when the audio output module is initialized and usable.</summary>
    bool AudioOutputInitialized => IsHealthy;
    /// <summary>Last observed audio output error, if any.</summary>
    string? LastAudioError => null;

    event EventHandler? PlaybackEnded;
    event EventHandler<string>? PlaybackFailed;
    event EventHandler? PlaybackStateChanged;

    IReadOnlyList<AudioOutputDeviceOption> GetOutputDevices();
    void SetOutputDevice(string deviceIdentifier);
    /// <summary>Clears the previously selected audio sink, e.g. after the audio daemon restarted.</summary>
    void ResetAudioOutputSelection() { }
    /// <summary>Invalidates stale audio output state after the audio daemon becomes unavailable.</summary>
    void InvalidateAudioOutputState() { }
    void PlayFile(string path);
    void PlayStream(string streamUrl);
    void Play();
    void Pause();
    void Stop();
}
