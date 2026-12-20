using NAudio.CoreAudioApi;
namespace ClubdeckMediaPlayer.Services;

public sealed class AudioDeviceService
{
    public IReadOnlyList<string> GetPlaybackDevices()
    {
        using var enumerator = new MMDeviceEnumerator();
        return enumerator.EnumerateAudioEndPoints(DataFlow.Render, DeviceState.Active)
            .Select(x => x.FriendlyName).ToList();
    }

    public IReadOnlyList<string> GetRecordingDevices()
    {
        using var enumerator = new MMDeviceEnumerator();
        return enumerator.EnumerateAudioEndPoints(DataFlow.Capture, DeviceState.Active)
            .Select(x => x.FriendlyName).ToList();
    }
}
