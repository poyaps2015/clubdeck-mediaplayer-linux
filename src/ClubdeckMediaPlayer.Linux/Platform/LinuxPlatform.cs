using System.Diagnostics;
using System.Text;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Threading;

namespace ClubdeckMediaPlayer.Services;

/// <summary>
/// Linux implementations of the few Windows-specific operations used by the shared services.
/// Compiled only into the Linux project (CDMP_LINUX); the Windows build keeps its original code.
/// </summary>
public static class LinuxPlatform
{
    /// <summary>Optional override: absolute path of the Clubdeck executable or AppImage.</summary>
    public static string? ClubdeckPathOverride => Environment.GetEnvironmentVariable("CDMP_CLUBDECK_PATH");

    public static bool IsWsl =>
        File.Exists("/proc/sys/fs/binfmt_misc/WSLInterop") ||
        (ReadText("/proc/version")?.Contains("microsoft", StringComparison.OrdinalIgnoreCase) ?? false);

    /// <summary>
    /// Returns a stable, relaunchable path for the running Clubdeck. For an AppImage the process
    /// executable lives in a temporary /tmp/.mount_* directory that disappears when the app exits,
    /// so the original AppImage file (APPIMAGE environment variable) is returned instead.
    /// </summary>
    public static string? FindClubdeckPath(IEnumerable<Process> processes)
    {
        if (!string.IsNullOrWhiteSpace(ClubdeckPathOverride) && File.Exists(ClubdeckPathOverride))
            return ClubdeckPathOverride;

        string? fallback = null;
        foreach (var p in processes)
        {
            try
            {
                var appImage = ReadEnviron(p.Id, "APPIMAGE");
                if (!string.IsNullOrWhiteSpace(appImage) && File.Exists(appImage)) return appImage;

                var exe = new FileInfo($"/proc/{p.Id}/exe").LinkTarget;
                if (string.IsNullOrWhiteSpace(exe) || exe.StartsWith("/tmp/.mount_", StringComparison.Ordinal)) continue;
                // Prefer the browser (main) process over zygote/renderer/gpu helpers.
                var cmd = ReadText($"/proc/{p.Id}/cmdline") ?? "";
                if (!cmd.Contains("--type=", StringComparison.Ordinal)) return exe;
                fallback ??= exe;
            }
            catch { }
        }
        return fallback ?? FindInstalledClubdeckPath();
    }

    public static string? FindInstalledClubdeckPath()
    {
        if (!string.IsNullOrWhiteSpace(ClubdeckPathOverride) && File.Exists(ClubdeckPathOverride))
            return ClubdeckPathOverride;

        string[] candidates =
        {
            "/opt/clubdeck-build/release/linux-unpacked/clubdeck",
            "/opt/Clubdeck/clubdeck",
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "apps", "clubdeck-2.6.5-x86_64.AppImage")
        };
        return candidates.FirstOrDefault(File.Exists);
    }

    public static void LaunchClubdeck(string exePath, int debugPort)
    {
        var psi = new ProcessStartInfo(exePath)
        {
            UseShellExecute = false,
            WorkingDirectory = Path.GetDirectoryName(exePath)!
        };
        psi.ArgumentList.Add($"--remote-debugging-port={debugPort}");
        // Keep the control port on loopback only (it grants full local control of Clubdeck).
        psi.ArgumentList.Add("--remote-debugging-address=127.0.0.1");
        if (NeedsNoSandbox(exePath)) psi.ArgumentList.Add("--no-sandbox");
        Process.Start(psi);
    }

    /// <summary>
    /// AppImages cannot use Chromium's setuid sandbox helper, and WSL / root sessions usually
    /// cannot create the user-namespace sandbox. CDMP_CLUBDECK_NO_SANDBOX=0/1 overrides.
    /// </summary>
    public static bool NeedsNoSandbox(string exePath)
    {
        var flag = Environment.GetEnvironmentVariable("CDMP_CLUBDECK_NO_SANDBOX");
        if (flag == "1") return true;
        if (flag == "0") return false;
        return exePath.EndsWith(".AppImage", StringComparison.OrdinalIgnoreCase) || IsWsl || Environment.UserName == "root";
    }

    /// <summary>Places text on the desktop clipboard and returns the previous text, if any.</summary>
    public static async Task<string?> SetClipboardTextAsync(string text)
    {
        return await Dispatcher.UIThread.InvokeAsync(async () =>
        {
            var clipboard = (Avalonia.Application.Current?.ApplicationLifetime as IClassicDesktopStyleApplicationLifetime)
                ?.MainWindow?.Clipboard
                ?? throw new InvalidOperationException("Could not place the Clubhouse link on the clipboard (no desktop clipboard available).");
            string? previous = null;
            try
            {
                var old = await clipboard.GetTextAsync();
                if (!string.IsNullOrEmpty(old)) previous = old;
            }
            catch { }
            Exception? lastError = null;
            for (var attempt = 0; attempt < 8; attempt++)
            {
                try { await clipboard.SetTextAsync(text); return previous; }
                catch (Exception ex) { lastError = ex; await Task.Delay(40); }
            }
            throw new InvalidOperationException("Could not place the Clubhouse link on the clipboard.", lastError);
        });
    }

    private static string? ReadEnviron(int pid, string name)
    {
        var raw = ReadText($"/proc/{pid}/environ");
        if (raw is null) return null;
        var prefix = name + "=";
        foreach (var entry in raw.Split('\0'))
            if (entry.StartsWith(prefix, StringComparison.Ordinal)) return entry[prefix.Length..];
        return null;
    }

    private static string? ReadText(string path)
    {
        try { return Encoding.UTF8.GetString(File.ReadAllBytes(path)).Replace('\0', ' ') is var s && path.EndsWith("environ") ? Encoding.UTF8.GetString(File.ReadAllBytes(path)) : s; }
        catch { return null; }
    }
}
