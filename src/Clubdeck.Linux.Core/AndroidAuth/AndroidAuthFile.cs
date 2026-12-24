using System.Text;
using Clubdeck.Linux.Core.Bootstrap;

namespace Clubdeck.Linux.Core.AndroidAuth;

internal static class AndroidAuthFile
{
    /// <summary>
    /// Writes text through a private temporary file and atomically renames it to the destination.
    /// Directories are mode 700 and files are mode 600 on Linux so auth material is never
    /// world-readable.
    /// </summary>
    public static void WriteAllTextAtomic600(string path, string content)
    {
        var fullPath = Path.GetFullPath(path);
        var directory = Path.GetDirectoryName(fullPath)
                        ?? throw new ArgumentException("Target path has no directory.", nameof(path));
        EncryptedSessionBootstrap.EnsureDirectoryMode700(directory);

        var tempPath = Path.Combine(directory, $".{Path.GetFileName(fullPath)}.{Guid.NewGuid():N}.tmp");
        var bytes = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false).GetBytes(content);
        try
        {
            using (var stream = new FileStream(tempPath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                if (OperatingSystem.IsLinux())
                    File.SetUnixFileMode(tempPath, UnixFileMode.UserRead | UnixFileMode.UserWrite);
                stream.Write(bytes, 0, bytes.Length);
                stream.Flush(flushToDisk: true);
            }

            EncryptedSessionBootstrap.EnforceFileMode600(tempPath);
            File.Move(tempPath, fullPath, overwrite: true);
            EncryptedSessionBootstrap.EnforceFileMode600(fullPath);
        }
        finally
        {
            try { if (File.Exists(tempPath)) File.Delete(tempPath); } catch { }
        }
    }
}
