using System.Diagnostics;
using System.IO;
using ClubdeckMediaPlayer.Models;
using ClubdeckMediaPlayer.Services;

namespace ClubdeckMediaPlayer.Tests;

/// <summary>
/// Tests that exercise the real AudioPlayerService against real generated media files. These run
/// the actual LibVLC engine, so they prove audio playback, video-track detection, snapshot capture
/// and end-of-stream notification instead of only checking configuration strings.
/// </summary>
internal static partial class Program
{
    private static string FixtureFolder => Path.Combine(Path.GetTempPath(), "ClubdeckMediaPlayer.Tests");

    private static async Task RunMediaTests()
    {
        // ---------------------------------------------------------------- format catalog
        await Test("CATALOG: video containers are classified as video", () =>
        {
            foreach (var extension in new[] { ".mp4", ".mkv", ".avi", ".mov", ".wmv", ".webm", ".flv", ".mpeg", ".mpg", ".m4v", ".3gp" })
                Equal(MediaKind.Video, MediaFormatCatalog.DetectKind("clip" + extension));
            return Task.CompletedTask;
        });

        await Test("CATALOG: audio containers are classified as audio", () =>
        {
            foreach (var extension in new[] { ".mp3", ".m4a", ".aac", ".ogg", ".opus", ".wav", ".flac", ".wma" })
                Equal(MediaKind.Audio, MediaFormatCatalog.DetectKind("song" + extension));
            return Task.CompletedTask;
        });

        await Test("CATALOG: classification is case-insensitive", () =>
        {
            Equal(MediaKind.Video, MediaFormatCatalog.DetectKind("MOVIE.MKV"));
            Equal(MediaKind.Audio, MediaFormatCatalog.DetectKind("SONG.FLAC"));
            return Task.CompletedTask;
        });

        await Test("CATALOG: extension normalisation accepts bare and dotted values", () =>
        {
            Equal(".mp4", MediaFormatCatalog.NormalizeMediaExtension("mp4"));
            Equal(".mkv", MediaFormatCatalog.NormalizeMediaExtension(".MKV"));
            Equal<string?>(null, MediaFormatCatalog.NormalizeMediaExtension(".exe"));
            Equal<string?>(null, MediaFormatCatalog.NormalizeMediaExtension(""));
            Equal<string?>(null, MediaFormatCatalog.NormalizeMediaExtension("..mp4"));
            return Task.CompletedTask;
        });

        await Test("CATALOG: MIME types map to media containers", () =>
        {
            Equal(".mp4", MediaFormatCatalog.ExtensionFromMime("video/mp4"));
            Equal(".mov", MediaFormatCatalog.ExtensionFromMime("video/quicktime; codecs=h264"));
            Equal(".mkv", MediaFormatCatalog.ExtensionFromMime("video/x-matroska"));
            Equal(".mp3", MediaFormatCatalog.ExtensionFromMime("audio/mpeg"));
            Equal<string?>(null, MediaFormatCatalog.ExtensionFromMime("application/x-msdownload"));
            return Task.CompletedTask;
        });

        await Test("CATALOG: file filters list video and audio patterns", () =>
        {
            Contains("*.mp4", MediaFormatCatalog.VideoFilter);
            Contains("*.mkv", MediaFormatCatalog.MediaFilter);
            Contains("*.mp3", MediaFormatCatalog.MediaFilter);
            Contains("All files", MediaFormatCatalog.MediaFilter);
            return Task.CompletedTask;
        });

        await Test("CATALOG: duration formatting handles null, short and long values", () =>
        {
            Equal("—", MediaFormatCatalog.FormatDuration((TimeSpan?)null));
            Equal("01:05", MediaFormatCatalog.FormatDuration(TimeSpan.FromSeconds(65)));
            Equal("1:01:05", MediaFormatCatalog.FormatDuration(TimeSpan.FromSeconds(3665)));
            Equal("02:00", MediaFormatCatalog.FormatDuration(120_000));
            return Task.CompletedTask;
        });

        // ---------------------------------------------------------------- advance guard
        await Test("GUARD: first end-of-track signal advances, repeats are ignored", () =>
        {
            var guard = new PlaybackAdvanceGuard(1500);
            True(guard.ShouldAdvance(10_000), "first signal must advance");
            False(guard.ShouldAdvance(10_100), "duplicate signal inside the window must be ignored");
            False(guard.ShouldAdvance(11_499), "still inside the debounce window");
            True(guard.ShouldAdvance(11_500), "after the window a new track may advance again");
            return Task.CompletedTask;
        });

        await Test("GUARD: reset clears the debounce window", () =>
        {
            var guard = new PlaybackAdvanceGuard(1500);
            True(guard.ShouldAdvance(5_000), "first signal must advance");
            False(guard.ShouldAdvance(5_500), "duplicate must be ignored");
            guard.Reset();
            True(guard.ShouldAdvance(5_600), "explicit user action may advance immediately");
            return Task.CompletedTask;
        });

        // ---------------------------------------------------------------- real WAV playback
        var wavPath = MediaFixtures.WriteWav(FixtureFolder, "tone-4s.wav", 4.0);

        await Test("WAV: file fixture was written", () =>
        {
            True(File.Exists(wavPath), "WAV fixture must exist");
            True(new FileInfo(wavPath).Length > 44, "WAV fixture must contain samples");
            return Task.CompletedTask;
        });

        await Test("WAV: LibVLC reports the real duration", async () =>
        {
            using var player = new AudioPlayerService();
            var probe = await player.ProbeAsync(wavPath);
            True(probe.Duration is not null, "duration must be readable");
            var seconds = probe.Duration!.Value.TotalSeconds;
            True(seconds is > 3.5 and < 4.5, $"expected about 4 s, got {seconds:0.00} s");
            False(probe.HasVideo, "a WAV file must not be reported as video");
        });

        await Test("WAV: playback starts, advances and reports end of stream", async () =>
        {
            using var player = new AudioPlayerService();
            var ended = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            player.PlaybackEnded += (_, _) => ended.TrySetResult(true);

            player.PlayFile(wavPath);

            var started = await WaitUntilAsync(() => player.IsPlaying, 8000);
            True(started, "LibVLC must enter the playing state");

            var progressed = await WaitUntilAsync(() => player.Position > 0.02f, 8000);
            True(progressed, "position must advance past the start");

            var length = player.Length;
            True(length is > 3500 and < 4500, $"expected about 4000 ms, got {length} ms");

            var finished = await Task.WhenAny(ended.Task, Task.Delay(TimeSpan.FromSeconds(20)));
            True(ReferenceEquals(finished, ended.Task), "EndReached must be raised when the file completes");
        });

        await Test("WAV: pause and resume keep the same position", async () =>
        {
            using var player = new AudioPlayerService();
            player.PlayFile(wavPath);
            True(await WaitUntilAsync(() => player.IsPlaying && player.Position > 0.01f, 8000), "playback must start");

            player.Pause();
            True(await WaitUntilAsync(() => !player.IsPlaying, 5000), "pause must stop playback");
            var paused = player.Position;
            await Task.Delay(400);
            True(Math.Abs(player.Position - paused) < 0.05f, "position must not advance while paused");

            player.Play();
            True(await WaitUntilAsync(() => player.IsPlaying, 5000), "resume must restart playback");
        });

        // ---------------------------------------------------------------- real AVI playback
        var aviPath = MediaFixtures.WriteAvi(FixtureFolder, "pattern-2s.avi", 40, 160, 120, 20);

        await Test("AVI: file fixture was written", () =>
        {
            True(File.Exists(aviPath), "AVI fixture must exist");
            True(new FileInfo(aviPath).Length > 40 * 160 * 120, "AVI fixture must contain raw frames");
            return Task.CompletedTask;
        });

        await Test("AVI: probe detects a real video track and duration", async () =>
        {
            using var player = new AudioPlayerService();
            var probe = await player.ProbeAsync(aviPath);
            Console.WriteLine($"      probe: duration={probe.Duration?.TotalSeconds:0.00}s hasVideo={probe.HasVideo}");
            True(probe.HasVideo, "probe must report a video track (proves --no-video is gone)");
            True(probe.Duration is not null, "duration must be readable");
            var seconds = probe.Duration!.Value.TotalSeconds;
            True(seconds is > 1.5 and < 2.5, $"expected about 2 s, got {seconds:0.00} s");
        });

        await Test("AVI: playback exposes a video track and can capture a snapshot", async () =>
        {
            using var player = new AudioPlayerService();
            player.PlayFile(aviPath);

            True(await WaitUntilAsync(() => player.IsPlaying, 8000), "video playback must start");
            True(await WaitUntilAsync(() => player.HasVideoTrack, 8000), "a video track must be active");

            var snapshotFolder = Path.Combine(FixtureFolder, "snapshots");
            var snapshotPath = Path.Combine(snapshotFolder, "frame.png");
            if (File.Exists(snapshotPath)) File.Delete(snapshotPath);

            // Snapshots need a presented frame; retry for a short while before failing.
            var captured = await WaitUntilAsync(() => player.TakeSnapshot(snapshotPath), 8000, 250);
            True(captured, "TakeSnapshot must succeed while video plays");

            True(await WaitUntilAsync(() => File.Exists(snapshotPath) && new FileInfo(snapshotPath).Length > 512, 5000),
                "the snapshot must be written as a non-empty image");

            // PNG magic number: 89 50 4E 47
            var header = new byte[4];
            using (var stream = File.OpenRead(snapshotPath)) stream.ReadExactly(header, 0, 4);
            Equal((byte)0x89, header[0]);
            Equal((byte)0x50, header[1]);
            Equal((byte)0x4E, header[2]);
            Equal((byte)0x47, header[3]);
        });

        await Test("AVI: video position advances in real time", async () =>
        {
            using var player = new AudioPlayerService();
            player.PlayFile(aviPath);
            True(await WaitUntilAsync(() => player.IsPlaying, 8000), "video playback must start");
            True(await WaitUntilAsync(() => player.Position > 0.02f, 8000), "video position must advance");
            True(player.HasVideoTrack, "video track must still be active while playing");
        });

        // ------------------------------------------------- video audio on the same output path
        var avWithAudio = MediaFixtures.WriteAviWithAudio(FixtureFolder, "video-with-audio.avi", 40, 160, 120, 20);

        await Test("MIXED: video file with an audio track exposes both tracks", async () =>
        {
            using var player = new AudioPlayerService();
            var probe = await player.ProbeAsync(avWithAudio);
            Console.WriteLine($"      probe: duration={probe.Duration?.TotalSeconds:0.00}s hasVideo={probe.HasVideo}");
            True(probe.HasVideo, "the muxed file must report a video track");
            True(probe.Duration is not null, "duration must be readable");
            var seconds = probe.Duration!.Value.TotalSeconds;
            True(seconds is > 1.5 and < 2.5, $"expected about 2 s, got {seconds:0.00}");
        });

        await Test("MIXED: video audio plays through the single LibVLC player (no second engine)", async () =>
        {
            using var player = new AudioPlayerService();
            var audioDeviceBefore = player.GetOutputDevices().Select(device => device.DeviceIdentifier).ToList();

            player.PlayFile(avWithAudio);
            True(await WaitUntilAsync(() => player.IsPlaying, 8000), "video playback must start");
            True(await WaitUntilAsync(() => player.HasVideoTrack, 8000), "video track must be active");
            True(await WaitUntilAsync(() => player.Length > 0, 8000), "audio/video length must be known");

            // Audio must be active on the same player, which proves the soundtrack is not going to
            // a separate engine. VideoTrackCount > 0 plus a running audio clock is the observable
            // proof available without capturing the device.
            True(await WaitUntilAsync(() => player.Position > 0.02f, 8000), "media clock must advance (audio path live)");

            var audioDeviceAfter = player.GetOutputDevices().Select(device => device.DeviceIdentifier).ToList();
            Equal(audioDeviceBefore.Count, audioDeviceAfter.Count);
        });

        await Test("MIXED: the queue advances from audio into video and back", async () =>
        {
            // Mirrors the MainWindow advance logic: one guard, one playlist, kinds mixed freely.
            var queue = new[] { new { Kind = MediaKind.Audio, Path = wavPath }, new { Kind = MediaKind.Video, Path = avWithAudio } };
            var guard = new PlaybackAdvanceGuard(0);
            var index = 0;
            var observed = new List<MediaKind>();

            using var player = new AudioPlayerService();
            for (var step = 0; step < 2; step++)
            {
                var item = queue[index];
                player.PlayFile(item.Path);
                True(await WaitUntilAsync(() => player.IsPlaying, 8000), "each item must start");

                if (item.Kind == MediaKind.Video)
                    True(await WaitUntilAsync(() => player.HasVideoTrack, 8000), "video item must have a video track");
                else
                    False(player.HasVideoTrack, "audio item must not have a video track");

                observed.Add(item.Kind);
                player.Stop();

                True(guard.ShouldAdvance(step * 5000 + 1), "guard must allow the first advance for this item");
                index = (index + 1) % queue.Length;
            }

            Equal(2, observed.Count);
            Equal(MediaKind.Audio, observed[0]);
            Equal(MediaKind.Video, observed[1]);
        });

        await Test("MIXED: guard prevents a doubled skip across a kind boundary", () =>
        {
            var guard = new PlaybackAdvanceGuard(1500);
            // EndReached at t=10000 and the progress timer at t=10050 must move the queue once.
            True(guard.ShouldAdvance(10_000), "LibVLC EndReached advances");
            False(guard.ShouldAdvance(10_050), "timer follow-up must not advance again");
            // The next genuine end, well past the debounce window, advances again.
            True(guard.ShouldAdvance(13_000), "the following track may advance");
            return Task.CompletedTask;
        });

        // ---------------------------------------------------------------- output routing
        await Test("OUTPUT: mute flag round-trips through the player", async () =>
        {
            using var player = new AudioPlayerService();
            player.PlayFile(wavPath);
            True(await WaitUntilAsync(() => player.IsPlaying, 8000), "playback must start");

            player.IsMuted = true;
            True(player.IsMuted, "mute must be observable");
            player.IsMuted = false;
            False(player.IsMuted, "unmute must be observable");
        });

        await Test("OUTPUT: enumerable device list keeps a usable Voicemeeter selection", async () =>
        {
            using var player = new AudioPlayerService();
            var devices = player.GetOutputDevices();
            True(devices.Count > 0, "at least one output device must be enumerable");
            True(devices.All(device => !string.IsNullOrWhiteSpace(device.DeviceIdentifier)), "every device needs an identifier");

            var voicemeeter = devices.FirstOrDefault(device =>
                device.Name.Contains("Voicemeeter Input", StringComparison.OrdinalIgnoreCase) ||
                device.Name.Contains("Voicemeeter VAIO", StringComparison.OrdinalIgnoreCase));

            if (voicemeeter is null)
            {
                Console.WriteLine("      (no Voicemeeter device installed on this machine — selection skipped)");
                return;
            }

            player.SetOutputDevice(voicemeeter.DeviceIdentifier);
            player.PlayFile(wavPath);
            True(await WaitUntilAsync(() => player.IsPlaying, 8000), "playback must start on the selected device");
        });

        // ---------------------------------------------------------------- track model
        await Test("TRACK: video track metadata and change notifications are correct", () =>
        {
            var track = new Track { Title = "Clip", FilePath = @"C:\media\clip.MP4", Kind = MediaKind.Video };
            True(track.IsVideo, "kind must be video");
            Equal("VIDEO", track.KindLabel);
            Equal("MP4", track.Format);
            True(track.MetaText.Contains("MP4"), "metadata must include the container");

            var raised = 0;
            track.PropertyChanged += (_, _) => raised++;
            track.Kind = MediaKind.Audio;
            True(raised >= 4, "kind change must notify dependent properties");
            Equal("AUDIO", track.KindLabel);
            return Task.CompletedTask;
        });

        await Test("TRACK: thumbnail cache path is stable and distinct per file", () =>
        {
            var metadata = new MediaMetadataService();
            var first = metadata.GetThumbnailPath(aviPath);
            var second = metadata.GetThumbnailPath(aviPath);
            var other = metadata.GetThumbnailPath(wavPath);

            Equal(first, second);
            True(!string.Equals(first, other, StringComparison.OrdinalIgnoreCase), "different files need different caches");
            True(first.EndsWith(".png", StringComparison.OrdinalIgnoreCase), "libvlc writes snapshots as PNG");
            True(first.StartsWith(MediaMetadataService.ThumbnailFolder, StringComparison.OrdinalIgnoreCase),
                "thumbnails must live under the app data folder");
            return Task.CompletedTask;
        });

        await Test("TELEGRAM: media info distinguishes video from audio", () =>
        {
            var video = new TelegramMediaInfo("f", "u", "clip.mp4", "Artist", "Title", 1024, false, ".mp4", true, MediaKind.Video, 42);
            var audio = new TelegramMediaInfo("f2", "u2", "song.mp3", "Artist", "Song", 1024, false, ".mp3", true, MediaKind.Audio, 180);

            True(video.IsVideo, "video info must be video");
            False(audio.IsVideo, "audio info must not be video");
            Equal("Artist - Title", video.DisplayTitle);
            Equal("Artist - Song", audio.DisplayTitle);
            True(audio.DisplayTitle.Length > 0, "display title must never be empty");
            return Task.CompletedTask;
        });

        try { Directory.Delete(FixtureFolder, true); } catch { }
    }

    private static async Task<bool> WaitUntilAsync(Func<bool> condition, int timeoutMilliseconds, int pollMilliseconds = 50)
    {
        var watch = Stopwatch.StartNew();
        while (watch.ElapsedMilliseconds < timeoutMilliseconds)
        {
            bool result;
            try { result = condition(); }
            catch { result = false; }
            if (result) return true;
            await Task.Delay(pollMilliseconds);
        }
        return false;
    }
}
