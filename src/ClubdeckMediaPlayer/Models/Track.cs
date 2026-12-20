using System.ComponentModel;
using System.IO;
using System.Runtime.CompilerServices;

namespace ClubdeckMediaPlayer.Models;

public sealed class Track : INotifyPropertyChanged
{
    private MediaKind _kind = MediaKind.Audio;
    private string? _durationText = "";
    private string? _thumbnailPath;

    public required string Title { get; init; }
    public required string FilePath { get; init; }
    public string? StreamUrl { get; init; }

    public MediaKind Kind
    {
        get => _kind;
        set
        {
            if (_kind == value) return;
            _kind = value;
            RaisePropertyChanged();
            RaisePropertyChanged(nameof(IsVideo));
            RaisePropertyChanged(nameof(IsAudio));
            RaisePropertyChanged(nameof(KindLabel));
            RaisePropertyChanged(nameof(MetaText));
        }
    }

    public bool IsOnline => !string.IsNullOrWhiteSpace(StreamUrl);
    public bool IsVideo => Kind == MediaKind.Video;
    public bool IsAudio => Kind == MediaKind.Audio;

    public string Format => IsOnline ? "ONLINE" : Path.GetExtension(FilePath).TrimStart('.').ToUpperInvariant();
    public string KindLabel => IsVideo ? "VIDEO" : "AUDIO";

    public string DurationText
    {
        get => _durationText ?? "";
        set
        {
            if (_durationText == value) return;
            _durationText = value;
            RaisePropertyChanged();
            RaisePropertyChanged(nameof(MetaText));
        }
    }

    public string? ThumbnailPath
    {
        get => _thumbnailPath;
        set
        {
            if (_thumbnailPath == value) return;
            _thumbnailPath = value;
            RaisePropertyChanged();
            RaisePropertyChanged(nameof(HasThumbnail));
        }
    }

    public bool HasThumbnail => !string.IsNullOrWhiteSpace(_thumbnailPath) && File.Exists(_thumbnailPath);

    public string MetaText
    {
        get
        {
            var pieces = new List<string> { Format };
            if (!string.IsNullOrWhiteSpace(DurationText)) pieces.Add(DurationText);
            return string.Join("  •  ", pieces);
        }
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    private void RaisePropertyChanged([CallerMemberName] string? propertyName = null) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
}
