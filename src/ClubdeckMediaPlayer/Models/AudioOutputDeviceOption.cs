namespace ClubdeckMediaPlayer.Models;

public sealed record AudioOutputDeviceOption(string Name, string DeviceIdentifier)
{
    public override string ToString() => Name;
}
