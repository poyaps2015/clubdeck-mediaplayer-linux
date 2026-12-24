using System.Diagnostics;
using System.Runtime.InteropServices;

namespace Clubdeck.Cloud.Host.Supervisor;

public enum ManagedProcessKind
{
    PulseAudio,
    Xvfb,
    Clubdeck
}

/// <summary>
/// Minimal handle over a managed child process. On Linux the production implementation starts
/// children in their own session/process group so cleanup can reliably terminate descendants
/// even after the original parent process has already exited.
/// </summary>
public interface IManagedProcessHandle : IDisposable
{
    int Id { get; }
    bool HasExited { get; }
    int ExitCode { get; }
    Task WaitForExitAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Terminates the process and any descendants owned by this handle.
    /// Returns true only when termination of the process (and process group when available)
    /// is confirmed. Returns false if the caller must treat cleanup as unconfirmed/failed.
    /// </summary>
    Task<bool> TerminateTreeAsync(TimeSpan gracePeriod, CancellationToken cancellationToken = default);
}

public interface IManagedProcessFactory
{
    IManagedProcessHandle Start(ProcessStartInfo startInfo, string label, Action<string> log);
}

public sealed class SystemManagedProcessFactory : IManagedProcessFactory
{
    private static readonly string? SetsidPath = ResolveSetsidPath();

    public static bool SupportsProcessGroups => OperatingSystem.IsLinux() && SetsidPath is not null;

    private static string? ResolveSetsidPath()
    {
        if (!OperatingSystem.IsLinux()) return null;
        foreach (var candidate in new[] { "/usr/bin/setsid", "/bin/setsid" })
        {
            try
            {
                if (File.Exists(candidate)) return candidate;
            }
            catch
            {
            }
        }
        return null;
    }

    public IManagedProcessHandle Start(ProcessStartInfo startInfo, string label, Action<string> log)
    {
        bool usingProcessGroup = false;
        if (OperatingSystem.IsLinux())
        {
            if (SetsidPath is not null)
            {
                // The host process is not a process-group leader, so setsid(1) calls setsid()
                // in the child and execs the real daemon without forking. The child PID is
                // therefore also its session ID and process-group ID.
                var originalFile = startInfo.FileName;
                var originalArgs = startInfo.ArgumentList.ToArray();
                startInfo.FileName = SetsidPath;
                startInfo.ArgumentList.Clear();
                startInfo.ArgumentList.Add(originalFile);
                foreach (var arg in originalArgs) startInfo.ArgumentList.Add(arg);
                usingProcessGroup = true;
            }
            else
            {
                log($"[{label}] Warning: setsid is unavailable; falling back to best-effort process-tree cleanup (descendant cleanup after parent exit cannot be confirmed).");
            }
        }

        var proc = new Process { StartInfo = startInfo, EnableRaisingEvents = true };
        proc.OutputDataReceived += (_, e) =>
        {
            if (!string.IsNullOrWhiteSpace(e.Data)) log($"[{label}] {e.Data}");
        };
        proc.ErrorDataReceived += (_, e) =>
        {
            if (!string.IsNullOrWhiteSpace(e.Data)) log($"[{label}] {e.Data}");
        };

        try
        {
            if (!proc.Start())
                throw new InvalidOperationException($"Failed to start {label}.");
            proc.BeginOutputReadLine();
            proc.BeginErrorReadLine();
            log($"Started {label} (PID {proc.Id}{(usingProcessGroup ? ", isolated session/process group" : "")})");
            return new SystemManagedProcessHandle(proc, usingProcessGroup);
        }
        catch
        {
            try { proc.Dispose(); } catch { }
            throw;
        }
    }

    private sealed class SystemManagedProcessHandle : IManagedProcessHandle
    {
        private const int SIGTERM = 15;
        private const int SIGKILL = 9;
        private const int EPERM = 1;

        private readonly Process _process;
        private readonly int _processId;
        private readonly bool _usesProcessGroup;

        public SystemManagedProcessHandle(Process process, bool usesProcessGroup)
        {
            _process = process;
            _processId = process.Id;
            _usesProcessGroup = usesProcessGroup;
        }

        public int Id => _processId;

        public bool HasExited
        {
            get
            {
                try { return _process.HasExited; }
                catch { return true; }
            }
        }

        public int ExitCode
        {
            get
            {
                try { return _process.ExitCode; }
                catch { return -1; }
            }
        }

        public Task WaitForExitAsync(CancellationToken cancellationToken = default) =>
            _process.WaitForExitAsync(cancellationToken);

        public async Task<bool> TerminateTreeAsync(TimeSpan gracePeriod, CancellationToken cancellationToken = default)
        {
            if (!OperatingSystem.IsLinux() || !_usesProcessGroup)
                return await TerminateFallbackAsync(gracePeriod, cancellationToken).ConfigureAwait(false);

            var pgid = _processId;
            try
            {
                if (pgid <= 1) return false;

                // Even when the parent has already exited, descendants can remain in the same
                // session/process group. Signal the whole group instead of relying on the
                // (already exited) parent's descendant walk.
                if (ProcessGroupExists(pgid))
                {
                    SendSignalToGroup(pgid, SIGTERM);
                    await WaitForGroupGoneAsync(pgid, gracePeriod, cancellationToken).ConfigureAwait(false);
                }

                if (ProcessGroupExists(pgid))
                {
                    SendSignalToGroup(pgid, SIGKILL);
                    await WaitForGroupGoneAsync(pgid, TimeSpan.FromSeconds(2), cancellationToken).ConfigureAwait(false);
                }

                // Defensive fallback in case setsid did not isolate the process group as expected.
                if (!HasExited)
                {
                    try { _process.Kill(entireProcessTree: true); } catch { }
                    try
                    {
                        using var killCts = new CancellationTokenSource(TimeSpan.FromSeconds(2));
                        await _process.WaitForExitAsync(killCts.Token).ConfigureAwait(false);
                    }
                    catch
                    {
                    }
                }

                _ = HasExited; // reap direct child if it is a zombie
                return HasExited && !ProcessGroupExists(pgid);
            }
            catch
            {
                try
                {
                    _ = HasExited;
                    return HasExited && !ProcessGroupExists(pgid);
                }
                catch
                {
                    return false;
                }
            }
        }

        private async Task<bool> TerminateFallbackAsync(TimeSpan gracePeriod, CancellationToken cancellationToken)
        {
            try
            {
                if (!HasExited)
                {
                    _process.Kill(entireProcessTree: true);
                    var timeout = gracePeriod > TimeSpan.Zero ? gracePeriod : TimeSpan.FromSeconds(2);
                    using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                    cts.CancelAfter(timeout);
                    try { await _process.WaitForExitAsync(cts.Token).ConfigureAwait(false); } catch { }
                }
                _ = HasExited;
                return HasExited;
            }
            catch
            {
                return HasExited;
            }
        }

        private async Task WaitForGroupGoneAsync(int pgid, TimeSpan timeout, CancellationToken cancellationToken)
        {
            var deadline = Stopwatch.GetTimestamp() + (long)(Math.Max(0, timeout.TotalSeconds) * Stopwatch.Frequency);
            while (true)
            {
                // Accessing HasExited reaps the direct child so a zombie does not keep the group alive.
                _ = HasExited;
                if (!ProcessGroupExists(pgid)) return;
                if (Stopwatch.GetTimestamp() >= deadline) return;
                try
                {
                    await Task.Delay(25, cancellationToken).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    return;
                }
            }
        }

        private static bool ProcessGroupExists(int pgid)
        {
            var rc = kill(-pgid, 0);
            if (rc == 0) return true;
            var errno = Marshal.GetLastPInvokeError();
            return errno == EPERM;
        }

        private static void SendSignalToGroup(int pgid, int signal)
        {
            _ = kill(-pgid, signal);
        }

        public void Dispose()
        {
            try { _process.Dispose(); } catch { }
        }

        [DllImport("libc", SetLastError = true)]
        private static extern int kill(int pid, int signal);
    }
}
