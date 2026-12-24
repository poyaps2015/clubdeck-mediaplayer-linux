using System.Diagnostics;
using System.Text;

namespace ClubdeckMediaPlayer.Services;

/// <summary>
/// Non-Avalonia Linux platform seam for Clubdeck.Cloud.Host. Mirrors the shared LinuxPlatform API
/// used by ClubWatcherService without pulling in the Avalonia desktop project. Clipboard access
/// shells out to xclip/xsel when available; ClubWatcherService falls back to CDP Input.insertText
/// when no X11 clipboard tool is installed.
/// </summary>
public static class LinuxPlatform
{
    public static string? ClubdeckPathOverride => Environment.GetEnvironmentVariable("CDMP_CLUBDECK_PATH");

    public static bool IsWsl =>
        File.Exists("/proc/sys/fs/binfmt_misc/WSLInterop") ||
        (ReadText("/proc/version")?.Contains("microsoft", StringComparison.OrdinalIgnoreCase) ?? false);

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
        psi.ArgumentList.Add("--remote-debugging-address=127.0.0.1");
        if (NeedsNoSandbox(exePath)) psi.ArgumentList.Add("--no-sandbox");
        Process.Start(psi);
    }

    public static bool NeedsNoSandbox(string exePath)
    {
        var flag = Environment.GetEnvironmentVariable("CDMP_CLUBDECK_NO_SANDBOX");
        if (flag == "1") return true;
        if (flag == "0") return false;
        return exePath.EndsWith(".AppImage", StringComparison.OrdinalIgnoreCase) || IsWsl || Environment.UserName == "root";
    }

    /// <summary>Places text on the X clipboard through xclip or xsel and returns the previous text when readable.</summary>
    public static async Task<string?> SetClipboardTextAsync(string text)
    {
        var tools = new[]
        {
            (File: "xclip", ReadArgs: new[] { "-selection", "clipboard", "-o" }, WriteArgs: new[] { "-selection", "clipboard", "-i" }),
            (File: "xsel", ReadArgs: new[] { "--clipboard", "--output" }, WriteArgs: new[] { "--clipboard", "--input" })
        };

        Exception? lastError = null;
        foreach (var tool in tools)
        {
            var executable = FindOnPath(tool.File);
            if (executable is null) continue;

            try
            {
                string? previous = null;
                try
                {
                    var (code, output, _) = await RunAsync(executable, tool.ReadArgs, null, CancellationToken.None).ConfigureAwait(false);
                    if (code == 0 && !string.IsNullOrEmpty(output)) previous = output;
                }
                catch { }

                var (exitCode, _, error) = await RunAsync(executable, tool.WriteArgs, text, CancellationToken.None).ConfigureAwait(false);
                if (exitCode != 0)
                    throw new InvalidOperationException($"{tool.File} exited with code {exitCode}: {error.Trim()}");
                return previous;
            }
            catch (Exception ex)
            {
                lastError = ex;
            }
        }

        throw new InvalidOperationException(
            "Could not place the Clubhouse link on the clipboard (install xclip or xsel for X11 clipboard support).",
            lastError);
    }

    private static string? FindOnPath(string file)
    {
        var path = Environment.GetEnvironmentVariable("PATH") ?? "";
        foreach (var dir in path.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            try
            {
                var candidate = Path.Combine(dir.Trim(), file);
                if (File.Exists(candidate)) return candidate;
            }
            catch { }
        }
        return null;
    }

    private static async Task<(int ExitCode, string StdOut, string StdErr)> RunAsync(
        string executable, string[] args, string? stdin, CancellationToken ct)
    {
        var psi = new ProcessStartInfo(executable)
        {
            UseShellExecute = false,
            RedirectStandardInput = stdin is not null,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true
        };
        foreach (var arg in args) psi.ArgumentList.Add(arg);

        using var proc = Process.Start(psi) ?? throw new InvalidOperationException($"Could not start {Path.GetFileName(executable)}.");
        if (stdin is not null)
        {
            await proc.StandardInput.WriteAsync(stdin).ConfigureAwait(false);
            proc.StandardInput.Close();
        }
        var stdoutTask = proc.StandardOutput.ReadToEndAsync(ct);
        var stderrTask = proc.StandardError.ReadToEndAsync(ct);
        try
        {
            await proc.WaitForExitAsync(ct).WaitAsync(TimeSpan.FromSeconds(8), ct).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            try { proc.Kill(entireProcessTree: true); } catch { }
            throw new TimeoutException($"{Path.GetFileName(executable)} did not finish within 8 seconds.");
        }
        return (proc.ExitCode, await stdoutTask.ConfigureAwait(false), await stderrTask.ConfigureAwait(false));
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
        try { return Encoding.UTF8.GetString(File.ReadAllBytes(path)).Replace('\0', ' '); }
        catch { return null; }
    }
}
