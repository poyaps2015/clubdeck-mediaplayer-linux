using System.IO;
using System.Text;

namespace ClubdeckMediaPlayer.Tests;

/// <summary>
/// Generates real, self-contained media fixtures so playback tests never depend on sample files
/// that happen to exist on the machine. Both formats are decodable by stock LibVLC/FFmpeg.
/// </summary>
internal static class MediaFixtures
{
    public static string WriteWav(string folder, string name, double seconds = 4.0, int sampleRate = 44100, double frequency = 440)
    {
        Directory.CreateDirectory(folder);
        var path = Path.Combine(folder, name);
        var sampleCount = (int)(sampleRate * seconds);
        var dataBytes = sampleCount * 2;

        using var stream = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.Read);
        using var writer = new BinaryWriter(stream, Encoding.ASCII, leaveOpen: true);

        writer.Write(Encoding.ASCII.GetBytes("RIFF"));
        writer.Write(36 + dataBytes);
        writer.Write(Encoding.ASCII.GetBytes("WAVE"));
        writer.Write(Encoding.ASCII.GetBytes("fmt "));
        writer.Write(16);
        writer.Write((short)1);
        writer.Write((short)1);
        writer.Write(sampleRate);
        writer.Write(sampleRate * 2);
        writer.Write((short)2);
        writer.Write((short)16);
        writer.Write(Encoding.ASCII.GetBytes("data"));
        writer.Write(dataBytes);

        for (var index = 0; index < sampleCount; index++)
        {
            var value = Math.Sin(2 * Math.PI * frequency * index / sampleRate);
            writer.Write((short)(value * 12000));
        }

        return path;
    }

    /// <summary>
    /// Writes an AVI with one uncompressed 24-bit RGB video stream and no audio stream. Frames are
    /// distinct so a decoder must really decode picture data.
    /// </summary>
    public static string WriteAvi(string folder, string name, int frames = 40, int width = 160, int height = 120, int framesPerSecond = 20)
    {
        Directory.CreateDirectory(folder);
        var path = Path.Combine(folder, name);

        var stride = (width * 3 + 3) & ~3;
        var frameSize = stride * height;
        var microSecPerFrame = (int)(1_000_000.0 / framesPerSecond);

        using var stream = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.Read);
        using var writer = new BinaryWriter(stream, Encoding.ASCII, leaveOpen: true);

        writer.Write(Encoding.ASCII.GetBytes("RIFF"));
        var riffSizePosition = stream.Position;
        writer.Write(0);
        writer.Write(Encoding.ASCII.GetBytes("AVI "));

        writer.Write(Encoding.ASCII.GetBytes("LIST"));
        var hdrlSizePosition = stream.Position;
        writer.Write(0);
        var hdrlStart = stream.Position;
        writer.Write(Encoding.ASCII.GetBytes("hdrl"));

        writer.Write(Encoding.ASCII.GetBytes("avih"));
        writer.Write(56);
        writer.Write(microSecPerFrame);
        writer.Write(frameSize * framesPerSecond);
        writer.Write(0);
        writer.Write(0x10);   // AVIF_HASINDEX: an idx1 chunk follows the movi list
        writer.Write(frames);
        writer.Write(0);
        writer.Write(1);
        writer.Write(frameSize);
        writer.Write(width);
        writer.Write(height);
        for (var index = 0; index < 4; index++) writer.Write(0);

        writer.Write(Encoding.ASCII.GetBytes("LIST"));
        var strlSizePosition = stream.Position;
        writer.Write(0);
        var strlStart = stream.Position;
        writer.Write(Encoding.ASCII.GetBytes("strl"));

        writer.Write(Encoding.ASCII.GetBytes("strh"));
        writer.Write(56);
        writer.Write(Encoding.ASCII.GetBytes("vids"));
        writer.Write(Encoding.ASCII.GetBytes("DIB "));
        writer.Write(0);
        writer.Write((short)0);
        writer.Write((short)0);
        writer.Write(0);
        writer.Write(1);
        writer.Write(framesPerSecond);
        writer.Write(0);
        writer.Write(frames);
        writer.Write(frameSize);
        writer.Write(-1);
        writer.Write(0);
        writer.Write((short)0);
        writer.Write((short)0);
        writer.Write((short)width);
        writer.Write((short)height);

        writer.Write(Encoding.ASCII.GetBytes("strf"));
        writer.Write(40);
        writer.Write(40);
        writer.Write(width);
        writer.Write(height);
        writer.Write((short)1);
        writer.Write((short)24);
        writer.Write(0);
        writer.Write(frameSize);
        writer.Write(0);
        writer.Write(0);
        writer.Write(0);
        writer.Write(0);

        PatchListSize(stream, writer, strlSizePosition, strlStart);
        PatchListSize(stream, writer, hdrlSizePosition, hdrlStart);

        writer.Write(Encoding.ASCII.GetBytes("LIST"));
        var moviSizePosition = stream.Position;
        writer.Write(0);
        var moviStart = stream.Position;
        writer.Write(Encoding.ASCII.GetBytes("movi"));

        var frame = new byte[frameSize];
        var frameOffsets = new long[frames];
        for (var frameIndex = 0; frameIndex < frames; frameIndex++)
        {
            FillFrame(frame, stride, width, height, frameIndex, frames);
            // The index stores the offset of the chunk id relative to the start of the movi list
            // data (i.e. just after the "movi" fourcc).
            frameOffsets[frameIndex] = stream.Position - (moviStart + 4);
            writer.Write(Encoding.ASCII.GetBytes("00db"));
            writer.Write(frameSize);
            writer.Write(frame);
            if ((frameSize & 1) != 0) writer.Write((byte)0);
        }

        PatchListSize(stream, writer, moviSizePosition, moviStart);

        // ---- idx1 ----
        writer.Write(Encoding.ASCII.GetBytes("idx1"));
        writer.Write(frames * 16);
        for (var frameIndex = 0; frameIndex < frames; frameIndex++)
        {
            writer.Write(Encoding.ASCII.GetBytes("00db"));
            writer.Write(0x10);                       // AVIIF_KEYFRAME
            writer.Write((int)frameOffsets[frameIndex]);
            writer.Write(frameSize);
        }

        var end = stream.Position;
        stream.Position = riffSizePosition;
        writer.Write((int)(end - riffSizePosition - 4));
        writer.Flush();
        return path;
    }

    private static void PatchListSize(FileStream stream, BinaryWriter writer, long sizePosition, long listStart)
    {
        var listEnd = stream.Position;
        stream.Position = sizePosition;
        writer.Write((int)(listEnd - listStart));
        stream.Position = listEnd;
    }

    /// <summary>
    /// Writes an AVI that contains both an uncompressed video stream and an uncompressed PCM
    /// audio stream. This is the fixture used to prove that video audio is routed through the same
    /// LibVLC audio output as audio-only files, and that a mixed playlist advances across kinds.
    /// </summary>
    public static string WriteAviWithAudio(
        string folder, string name,
        int frames = 40, int width = 160, int height = 120, int framesPerSecond = 20,
        int sampleRate = 22050, double frequency = 660)
    {
        Directory.CreateDirectory(folder);
        var path = Path.Combine(folder, name);

        var stride = (width * 3 + 3) & ~3;
        var frameSize = stride * height;
        var microSecPerFrame = (int)(1_000_000.0 / framesPerSecond);

        var samplesPerFrame = sampleRate / framesPerSecond;
        var audioChunkSize = samplesPerFrame * 2; // 16-bit mono
        var totalAudioSamples = samplesPerFrame * frames;
        var audioBytesPerSecond = sampleRate * 2;

        using var stream = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.Read);
        using var writer = new BinaryWriter(stream, Encoding.ASCII, leaveOpen: true);

        writer.Write(Encoding.ASCII.GetBytes("RIFF"));
        var riffSizePosition = stream.Position;
        writer.Write(0);
        writer.Write(Encoding.ASCII.GetBytes("AVI "));

        writer.Write(Encoding.ASCII.GetBytes("LIST"));
        var hdrlSizePosition = stream.Position;
        writer.Write(0);
        var hdrlStart = stream.Position;
        writer.Write(Encoding.ASCII.GetBytes("hdrl"));

        writer.Write(Encoding.ASCII.GetBytes("avih"));
        writer.Write(56);
        writer.Write(microSecPerFrame);
        writer.Write(frameSize * framesPerSecond + audioBytesPerSecond);
        writer.Write(0);
        writer.Write(0x10);
        writer.Write(frames);
        writer.Write(0);
        writer.Write(2);   // video + audio
        writer.Write(frameSize);
        writer.Write(width);
        writer.Write(height);
        for (var index = 0; index < 4; index++) writer.Write(0);

        // ---- video stream ----
        writer.Write(Encoding.ASCII.GetBytes("LIST"));
        var videoStrlSizePosition = stream.Position;
        writer.Write(0);
        var videoStrlStart = stream.Position;
        writer.Write(Encoding.ASCII.GetBytes("strl"));

        writer.Write(Encoding.ASCII.GetBytes("strh"));
        writer.Write(56);
        writer.Write(Encoding.ASCII.GetBytes("vids"));
        writer.Write(Encoding.ASCII.GetBytes("DIB "));
        writer.Write(0);
        writer.Write((short)0);
        writer.Write((short)0);
        writer.Write(0);
        writer.Write(1);
        writer.Write(framesPerSecond);
        writer.Write(0);
        writer.Write(frames);
        writer.Write(frameSize);
        writer.Write(-1);
        writer.Write(0);
        writer.Write((short)0);
        writer.Write((short)0);
        writer.Write((short)width);
        writer.Write((short)height);

        writer.Write(Encoding.ASCII.GetBytes("strf"));
        writer.Write(40);
        writer.Write(40);
        writer.Write(width);
        writer.Write(height);
        writer.Write((short)1);
        writer.Write((short)24);
        writer.Write(0);
        writer.Write(frameSize);
        writer.Write(0);
        writer.Write(0);
        writer.Write(0);
        writer.Write(0);

        PatchListSize(stream, writer, videoStrlSizePosition, videoStrlStart);

        // ---- audio stream ----
        writer.Write(Encoding.ASCII.GetBytes("LIST"));
        var audioStrlSizePosition = stream.Position;
        writer.Write(0);
        var audioStrlStart = stream.Position;
        writer.Write(Encoding.ASCII.GetBytes("strl"));

        writer.Write(Encoding.ASCII.GetBytes("strh"));
        writer.Write(56);
        writer.Write(Encoding.ASCII.GetBytes("auds"));
        writer.Write(new byte[] { 0, 0, 0, 0 });
        writer.Write(0);
        writer.Write((short)0);
        writer.Write((short)0);
        writer.Write(0);
        writer.Write(1);
        writer.Write(audioBytesPerSecond);
        writer.Write(0);
        writer.Write(totalAudioSamples);   // length in samples
        writer.Write(audioChunkSize);
        writer.Write(-1);
        writer.Write(0);
        writer.Write((short)0);
        writer.Write((short)0);
        writer.Write((short)0);
        writer.Write((short)0);

        writer.Write(Encoding.ASCII.GetBytes("strf"));
        writer.Write(18);
        writer.Write((short)1);            // WAVE_FORMAT_PCM
        writer.Write((short)1);            // mono
        writer.Write(sampleRate);
        writer.Write(audioBytesPerSecond);
        writer.Write((short)2);            // block align
        writer.Write((short)16);           // bits per sample
        writer.Write((short)0);            // cbSize

        PatchListSize(stream, writer, audioStrlSizePosition, audioStrlStart);
        PatchListSize(stream, writer, hdrlSizePosition, hdrlStart);

        // ---- movi ----
        writer.Write(Encoding.ASCII.GetBytes("LIST"));
        var moviSizePosition = stream.Position;
        writer.Write(0);
        var moviStart = stream.Position;
        writer.Write(Encoding.ASCII.GetBytes("movi"));

        var frame = new byte[frameSize];
        var audioSample = 0;
        var indexEntries = new List<(string Tag, long Offset, int Size)>();
        for (var frameIndex = 0; frameIndex < frames; frameIndex++)
        {
            FillFrame(frame, stride, width, height, frameIndex, frames);

            indexEntries.Add(("00db", stream.Position - (moviStart + 4), frameSize));
            writer.Write(Encoding.ASCII.GetBytes("00db"));
            writer.Write(frameSize);
            writer.Write(frame);
            if ((frameSize & 1) != 0) writer.Write((byte)0);

            indexEntries.Add(("01wb", stream.Position - (moviStart + 4), audioChunkSize));
            writer.Write(Encoding.ASCII.GetBytes("01wb"));
            writer.Write(audioChunkSize);
            for (var sampleIndex = 0; sampleIndex < samplesPerFrame; sampleIndex++, audioSample++)
            {
                var value = Math.Sin(2 * Math.PI * frequency * audioSample / sampleRate);
                writer.Write((short)(value * 9000));
            }
            if ((audioChunkSize & 1) != 0) writer.Write((byte)0);
        }

        PatchListSize(stream, writer, moviSizePosition, moviStart);

        // ---- idx1 ----
        writer.Write(Encoding.ASCII.GetBytes("idx1"));
        writer.Write(indexEntries.Count * 16);
        foreach (var entry in indexEntries)
        {
            writer.Write(Encoding.ASCII.GetBytes(entry.Tag));
            writer.Write(0x10);            // AVIIF_KEYFRAME
            writer.Write((int)entry.Offset);
            writer.Write(entry.Size);
        }

        var end = stream.Position;
        stream.Position = riffSizePosition;
        writer.Write((int)(end - riffSizePosition - 4));
        writer.Flush();
        return path;
    }

    private static void FillFrame(byte[] frame, int stride, int width, int height, int frameIndex, int frameCount)
    {
        var phase = frameIndex * 255 / Math.Max(1, frameCount);
        for (var y = 0; y < height; y++)
        {
            var row = y * stride;
            for (var x = 0; x < width; x++)
            {
                var offset = row + x * 3;
                frame[offset] = (byte)((x * 255 / Math.Max(1, width - 1) + phase) & 0xFF);
                frame[offset + 1] = (byte)(y * 255 / Math.Max(1, height - 1));
                frame[offset + 2] = (byte)(255 - phase);
            }
        }
    }
}

