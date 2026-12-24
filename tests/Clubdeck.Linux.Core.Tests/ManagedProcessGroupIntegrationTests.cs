using System.Diagnostics;
using System.Runtime.InteropServices;
using Clubdeck.Cloud.Host.Supervisor;

namespace Clubdeck.Linux.Core.Tests;

/// <summary>
/// Linux-only integration tests for the production <see cref="SystemManagedProcessFactory"/>.
/// These tests spawn real helper processes in isolated sessions/process groups and never touch
/// Clubdeck profiles, production audio, Xvfb, CDP, or the production Cloud Host.
/// </summary>
internal static class ManagedProcessGroupIntegrationTests
{
    private const int SIGKILL = 9;
    private const int SIGTERM = 15;
    private const int EPERM = 1;

    public static IReadOnlyList<(string Name, Func<Task> Body)> All => new (string, Func<Task>)[]
    {
        ("PG-1. Production setsid factory records parent/child/grandchild leader identity and cleans descendants after unexpected parent exit without touching unrelated processes", TestProcessGroupLifecycleAsync),
        ("PG-2. Production process-group cleanup waits through ignored SIGTERM and escalates to SIGKILL", TestSigtermTimeoutThenSigkillAsync),
        ("PG-3. Production process-group cleanup returns false when group membership cannot be confirmed, then safely cleans up", TestUnconfirmableCleanupReturnsFalseAsync)
    };

    private static async Task TestProcessGroupLifecycleAsync()
    {
        await using var scope = new TestScope();
        var script = scope.WriteScript("normal_tree.py", NormalTreeScript);
        scope.StartManaged(script);

        var parentPid = await scope.WaitForPidAsync("parent");
        var childPid = await scope.WaitForPidAsync("child");
        var grandchildPid = await scope.WaitForPidAsync("grandchild");
        scope.TrackPid(parentPid, childPid, grandchildPid);
        scope.GroupId = parentPid;

        Assert(scope.Handle is not null && scope.Handle.Id == parentPid,
            $"Factory handle PID must match parent PID {parentPid}.");
        Assert(SystemManagedProcessFactory.SupportsProcessGroups,
            "Expected production setsid process-group support on Linux.");

        var parentStat = RequireStat(parentPid, "parent");
        Assert(parentStat.ProcessGroupId == parentPid && parentStat.SessionId == parentPid,
            $"Parent must be session/process-group leader: pid={parentPid} pgrp={parentStat.ProcessGroupId} sid={parentStat.SessionId}.");

        foreach (var (name, pid) in new[] { ("child", childPid), ("grandchild", grandchildPid) })
        {
            var stat = RequireStat(pid, name);
            Assert(stat.ProcessGroupId == parentPid,
                $"{name} PID {pid} pgrp {stat.ProcessGroupId} must equal parent group {parentPid}.");
            Assert(stat.SessionId == parentPid,
                $"{name} PID {pid} session {stat.SessionId} must equal parent session {parentPid}.");
            Assert(IsAlivePid(pid), $"{name} PID {pid} should be alive before parent termination.");
        }

        var unrelated = TestScope.StartUnrelated();
        scope.Unrelated = unrelated;
        var unrelatedPid = unrelated.Id;
        scope.TrackPid(unrelatedPid);
        var unrelatedStat = RequireStat(unrelatedPid, "unrelated");
        Assert(unrelatedStat.ProcessGroupId != parentPid,
            $"Unrelated PID {unrelatedPid} must be outside target process group {parentPid}.");

        Console.WriteLine($"    [PG-1] parent={parentPid} pgrp={parentStat.ProcessGroupId} sid={parentStat.SessionId}; " +
                          $"child={childPid} pgrp={RequireStat(childPid, "child").ProcessGroupId}; " +
                          $"grandchild={grandchildPid} pgrp={RequireStat(grandchildPid, "grandchild").ProcessGroupId}; " +
                          $"unrelated={unrelatedPid} pgrp={unrelatedStat.ProcessGroupId}");

        // Simulate an unexpected parent exit while descendants remain in the original group.
        // Avoid WaitForExitAsync here: forked descendants inherit the redirected stdout/stderr
        // pipes, and WaitForExitAsync waits for those pipes to close as well as process exit.
        Signal(parentPid, SIGKILL);
        await WaitUntilAsync(() => scope.Handle!.HasExited,
            $"Parent PID {parentPid} did not exit/reap after unexpected SIGKILL.", timeoutMs: 5000);
        Assert(scope.Handle!.HasExited, "Parent handle should report exited after unexpected SIGKILL.");
        Assert(!IsAlivePid(parentPid), "Parent must be reaped/exited before descendant cleanup.");
        Assert(IsAlivePid(childPid) && IsAlivePid(grandchildPid),
            "Child and grandchild must remain alive after only the parent exits unexpectedly.");
        Assert(RequireStat(childPid, "child").ProcessGroupId == parentPid &&
               RequireStat(grandchildPid, "grandchild").ProcessGroupId == parentPid,
            "Descendants must keep the original process group after parent exit.");

        var cleanupOk = await scope.Handle.TerminateTreeAsync(TimeSpan.FromMilliseconds(500));
        Assert(cleanupOk,
            $"Cleanup after unexpected parent exit should succeed, childAlive={IsAlivePid(childPid)} grandchildAlive={IsAlivePid(grandchildPid)} groupAlive={IsGroupAlive(parentPid)}.");

        foreach (var (name, pid) in new[] { ("child", childPid), ("grandchild", grandchildPid) })
        {
            Assert(GetStat(pid) is null && !IsAlivePid(pid), $"{name} PID {pid} was not terminated.");
        }
        Assert(!IsGroupAlive(parentPid), $"Target process group {parentPid} should no longer exist.");
        Assert(IsAlivePid(unrelatedPid),
            $"Unrelated PID {unrelatedPid} must not be terminated by target group cleanup.");
        Console.WriteLine($"    [PG-1] cleanup returned true; child={childPid} grandchild={grandchildPid} removed; " +
                          $"unrelated={unrelatedPid} still alive; group {parentPid} gone.");
    }

    private static async Task TestSigtermTimeoutThenSigkillAsync()
    {
        await using var scope = new TestScope();
        var script = scope.WriteScript("ignore_term_tree.py", NormalTreeScript);
        scope.StartManaged(script, "ignore-term");

        var parentPid = await scope.WaitForPidAsync("parent");
        var childPid = await scope.WaitForPidAsync("child");
        var grandchildPid = await scope.WaitForPidAsync("grandchild");
        scope.TrackPid(parentPid, childPid, grandchildPid);
        scope.GroupId = parentPid;

        var parentStat = RequireStat(parentPid, "parent");
        Assert(parentStat.ProcessGroupId == parentPid && parentStat.SessionId == parentPid,
            $"Parent must be session/process-group leader: pid={parentPid} pgrp={parentStat.ProcessGroupId} sid={parentStat.SessionId}.");

        var unrelated = TestScope.StartUnrelated();
        scope.Unrelated = unrelated;
        var unrelatedPid = unrelated.Id;
        scope.TrackPid(unrelatedPid);
        Assert(RequireStat(unrelatedPid, "unrelated").ProcessGroupId != parentPid,
            "Unrelated process must be outside target process group.");

        Console.WriteLine($"    [PG-2] parent={parentPid} pgrp={parentStat.ProcessGroupId} sid={parentStat.SessionId}; " +
                          $"child={childPid}; grandchild={grandchildPid}; unrelated={unrelatedPid}");

        var sw = Stopwatch.StartNew();
        var cleanupTask = scope.Handle!.TerminateTreeAsync(TimeSpan.FromMilliseconds(500));
        await Task.Delay(200);
        Assert(!cleanupTask.IsCompleted,
            "Cleanup should still be waiting during the SIGTERM grace period when SIGTERM is ignored.");
        Assert(IsAlivePid(parentPid) && IsAlivePid(childPid) && IsAlivePid(grandchildPid),
            "All target processes must still be alive after ignored SIGTERM and before SIGKILL escalation.");

        var cleanupOk = await cleanupTask.WaitAsync(TimeSpan.FromSeconds(5));
        sw.Stop();
        Assert(cleanupOk, "Cleanup should return true after SIGKILL escalation.");
        Assert(sw.Elapsed >= TimeSpan.FromMilliseconds(450),
            $"Cleanup returned too early ({sw.ElapsedMilliseconds} ms); expected SIGTERM timeout (~500 ms) before SIGKILL.");
        Assert(sw.Elapsed < TimeSpan.FromSeconds(4),
            $"Cleanup took too long ({sw.ElapsedMilliseconds} ms) for a 500 ms grace period.");

        foreach (var (name, pid) in new[] { ("parent", parentPid), ("child", childPid), ("grandchild", grandchildPid) })
        {
            Assert(GetStat(pid) is null && !IsAlivePid(pid), $"{name} PID {pid} was not terminated by SIGKILL escalation.");
        }
        Assert(!IsGroupAlive(parentPid), $"Target process group {parentPid} should no longer exist.");
        Assert(IsAlivePid(unrelatedPid),
            $"Unrelated PID {unrelatedPid} must remain alive after target group cleanup.");
        Console.WriteLine($"    [PG-2] cleanup returned true after {sw.ElapsedMilliseconds} ms; all target PIDs removed; " +
                          $"unrelated={unrelatedPid} still alive; group {parentPid} gone.");
    }

    private static async Task TestUnconfirmableCleanupReturnsFalseAsync()
    {
        await using var scope = new TestScope();
        var script = scope.WriteScript("zombie_group_tree.py", ZombieGroupScript);
        scope.StartManaged(script);

        var parentPid = await scope.WaitForPidAsync("parent");
        var keeperPid = await scope.WaitForPidAsync("keeper");
        var zombiePid = await scope.WaitForPidAsync("zombie");
        scope.TrackPid(parentPid, keeperPid, zombiePid);
        scope.GroupId = parentPid;
        scope.KeeperPid = keeperPid;

        var parentStat = RequireStat(parentPid, "parent");
        var keeperStat = RequireStat(keeperPid, "keeper");
        Assert(parentStat.ProcessGroupId == parentPid && parentStat.SessionId == parentPid,
            $"Parent must be session/process-group leader: pid={parentPid} pgrp={parentStat.ProcessGroupId} sid={parentStat.SessionId}.");
        Assert(keeperStat.ProcessGroupId == keeperPid && keeperStat.SessionId == parentPid,
            $"Keeper must be in a separate process group within the parent session: keeper={keeperPid} pgrp={keeperStat.ProcessGroupId} sid={keeperStat.SessionId}.");

        await WaitUntilAsync(() => GetStat(zombiePid) is { State: 'Z' },
            $"Timed out waiting for zombie PID {zombiePid} in process group {parentPid}.");
        Assert(RequireStat(zombiePid, "zombie").ProcessGroupId == parentPid,
            $"Zombie PID {zombiePid} must remain a member of target process group {parentPid}.");

        var unrelated = TestScope.StartUnrelated();
        scope.Unrelated = unrelated;
        var unrelatedPid = unrelated.Id;
        scope.TrackPid(unrelatedPid);
        Assert(RequireStat(unrelatedPid, "unrelated").ProcessGroupId != parentPid,
            "Unrelated process must be outside target process group.");

        Console.WriteLine($"    [PG-3] parent={parentPid} pgrp={parentStat.ProcessGroupId} sid={parentStat.SessionId}; " +
                          $"keeper={keeperPid} pgrp={keeperStat.ProcessGroupId}; zombie={zombiePid} state=Z pgrp={RequireStat(zombiePid, "zombie").ProcessGroupId}; " +
                          $"unrelated={unrelatedPid} pgrp={RequireStat(unrelatedPid, "unrelated").ProcessGroupId}");

        // Unexpected parent termination leaves the unreaped zombie in the original group. The
        // keeper (different process group, same session) keeps the zombie unreaped, so group
        // disappearance cannot be confirmed while the zombie remains.
        Signal(parentPid, SIGKILL);
        await WaitUntilAsync(() => scope.Handle!.HasExited,
            $"Parent PID {parentPid} did not exit/reap after unexpected SIGKILL.", timeoutMs: 5000);
        Assert(scope.Handle!.HasExited, "Parent handle should report exited after unexpected SIGKILL.");
        Assert(IsAlivePid(keeperPid), "Keeper in a different process group must remain alive.");
        Assert(GetStat(zombiePid) is { State: 'Z' }, "Zombie must remain present before cleanup.");

        var sw = Stopwatch.StartNew();
        var cleanupOk = await scope.Handle.TerminateTreeAsync(TimeSpan.FromMilliseconds(150));
        sw.Stop();
        Assert(!cleanupOk,
            "Cleanup must return false when the process group still exists (unreaped zombie prevents confirmation).");
        Assert(IsAlivePid(keeperPid),
            "Cleanup of the target group must not terminate the keeper in another process group of the same session.");
        Assert(GetStat(zombiePid) is { State: 'Z' },
            "Zombie group member should remain until its parent reaps it.");
        Assert(IsAlivePid(unrelatedPid),
            $"Unrelated PID {unrelatedPid} must not be terminated when cleanup fails.");

        // Clean up the keeper, which reaps the zombie and lets the target group disappear.
        Signal(keeperPid, SIGTERM);
        await WaitUntilAsync(() => !IsAlivePid(keeperPid),
            $"Keeper PID {keeperPid} did not exit after cleanup request.", timeoutMs: 3000);
        await WaitUntilAsync(() => !IsGroupAlive(parentPid),
            $"Target process group {parentPid} did not disappear after keeper reaped the zombie.", timeoutMs: 3000);
        scope.KeeperPid = null;

        var retryOk = await scope.Handle.TerminateTreeAsync(TimeSpan.FromMilliseconds(150));
        Assert(retryOk, "Cleanup should return true once the zombie is reaped and the group is gone.");
        Assert(IsAlivePid(unrelatedPid),
            $"Unrelated PID {unrelatedPid} must remain alive after cleanup retry.");
        Console.WriteLine($"    [PG-3] first cleanup returned false after {sw.ElapsedMilliseconds} ms; " +
                          $"keeper={keeperPid} and zombie={zombiePid} cleaned up; retry returned true; " +
                          $"unrelated={unrelatedPid} still alive; group {parentPid} gone.");
    }

    private const string NormalTreeScript = """
import os
import signal
import sys
import time

out_dir = sys.argv[1]
if len(sys.argv) > 2 and sys.argv[2] == "ignore-term":
    signal.signal(signal.SIGTERM, signal.SIG_IGN)

def write_pid(name):
    pid = os.getpid()
    tmp = os.path.join(out_dir, "." + name + ".tmp")
    with open(tmp, "w", encoding="utf-8") as f:
        f.write(str(pid) + "\n")
        f.flush()
        os.fsync(f.fileno())
    os.replace(tmp, os.path.join(out_dir, name + ".pid"))

def run_forever():
    while True:
        time.sleep(0.2)

write_pid("parent")
child = os.fork()
if child == 0:
    write_pid("child")
    grandchild = os.fork()
    if grandchild == 0:
        write_pid("grandchild")
        run_forever()
    run_forever()
run_forever()
""";

    private const string ZombieGroupScript = """
import os
import signal
import sys
import time

out_dir = sys.argv[1]

def write_pid(name, pid=None):
    if pid is None:
        pid = os.getpid()
    tmp = os.path.join(out_dir, "." + name + ".tmp")
    with open(tmp, "w", encoding="utf-8") as f:
        f.write(str(pid) + "\n")
        f.flush()
        os.fsync(f.fileno())
    os.replace(tmp, os.path.join(out_dir, name + ".pid"))

def run_keeper(parent_pgid):
    os.setpgid(0, 0)
    write_pid("keeper")
    read_fd, write_fd = os.pipe()
    zombie = os.fork()
    if zombie == 0:
        signal.signal(signal.SIGTERM, signal.SIG_IGN)
        os.close(write_fd)
        os.read(read_fd, 1)
        os.close(read_fd)
        os._exit(0)

    os.close(read_fd)
    os.setpgid(zombie, parent_pgid)
    stop = [False]

    def on_term(_signum, _frame):
        stop[0] = True

    signal.signal(signal.SIGTERM, on_term)
    os.write(write_fd, b"x")
    os.close(write_fd)
    write_pid("zombie", zombie)
    while not stop[0]:
        time.sleep(0.05)
    try:
        os.waitpid(zombie, 0)
    except ChildProcessError:
        pass
    os._exit(0)

parent_pgid = os.getpid()
write_pid("parent")
keeper = os.fork()
if keeper == 0:
    try:
        run_keeper(parent_pgid)
    except Exception:
        os._exit(1)
while True:
    time.sleep(0.2)
""";

    private static void Assert(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }

    private static ProcStat RequireStat(int pid, string label)
    {
        var stat = GetStat(pid);
        if (stat is null)
            throw new InvalidOperationException($"Expected {label} PID {pid} to exist in /proc.");
        return stat.Value;
    }

    private static ProcStat? GetStat(int pid)
    {
        if (pid <= 1) return null;
        try
        {
            var raw = File.ReadAllText($"/proc/{pid}/stat");
            var close = raw.LastIndexOf(')');
            if (close < 0 || close + 2 >= raw.Length) return null;
            var rest = raw[(close + 2)..].Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (rest.Length < 4) return null;
            return new ProcStat(
                rest[0][0],
                int.Parse(rest[1]),
                int.Parse(rest[2]),
                int.Parse(rest[3]));
        }
        catch
        {
            return null;
        }
    }

    private static bool IsAlivePid(int pid) =>
        GetStat(pid) is { State: not ('Z' or 'X' or 'x') };

    private static bool IsGroupAlive(int pgid)
    {
        if (pgid <= 1) return false;
        var rc = kill(-pgid, 0);
        if (rc == 0) return true;
        return Marshal.GetLastPInvokeError() == EPERM;
    }

    private static void Signal(int pidOrNegativeGroup, int signal)
    {
        _ = kill(pidOrNegativeGroup, signal);
    }

    private static async Task WaitUntilAsync(Func<bool> condition, string failureMessage, int timeoutMs = 5000)
    {
        var deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);
        while (DateTime.UtcNow < deadline)
        {
            if (condition()) return;
            await Task.Delay(20).ConfigureAwait(false);
        }
        if (condition()) return;
        throw new InvalidOperationException(failureMessage);
    }

    private static bool TryReadPidFile(string path, out int pid)
    {
        pid = 0;
        try
        {
            if (!File.Exists(path)) return false;
            return int.TryParse(File.ReadAllText(path).Trim(), out pid) && pid > 1;
        }
        catch
        {
            return false;
        }
    }

    private readonly record struct ProcStat(char State, int ParentPid, int ProcessGroupId, int SessionId);

    private sealed class TestScope : IAsyncDisposable
    {
        private readonly List<string> _logs = new();
        private readonly List<int> _trackedPids = new();

        public TestScope()
        {
            TempDir = Path.Combine(Path.GetTempPath(), "clubdeck-pg-integration-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(TempDir);
        }

        public string TempDir { get; }
        public IManagedProcessHandle? Handle { get; set; }
        public int? GroupId { get; set; }
        public int? KeeperPid { get; set; }
        public Process? Unrelated { get; set; }

        public static Process StartUnrelated()
        {
            var psi = new ProcessStartInfo("/bin/sleep")
            {
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true
            };
            psi.ArgumentList.Add("60");
            var proc = Process.Start(psi) ?? throw new InvalidOperationException("Failed to start unrelated marker process.");
            return proc;
        }

        public string WriteScript(string fileName, string content)
        {
            var path = Path.Combine(TempDir, fileName);
            File.WriteAllText(path, content);
            return path;
        }

        public void StartManaged(string scriptPath, params string[] extraArgs)
        {
            var psi = new ProcessStartInfo("/usr/bin/python3")
            {
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true
            };
            psi.ArgumentList.Add(scriptPath);
            psi.ArgumentList.Add(TempDir);
            foreach (var arg in extraArgs) psi.ArgumentList.Add(arg);

            var factory = new SystemManagedProcessFactory();
            Handle = factory.Start(psi, "PG-Integration", message =>
            {
                lock (_logs) _logs.Add(message);
            });
            GroupId = Handle.Id;
            TrackPid(Handle.Id);
        }

        public async Task<int> WaitForPidAsync(string name, int timeoutMs = 5000)
        {
            var path = Path.Combine(TempDir, name + ".pid");
            var deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);
            while (DateTime.UtcNow < deadline)
            {
                if (TryReadPidFile(path, out var pid)) return pid;
                await Task.Delay(20).ConfigureAwait(false);
            }
            if (TryReadPidFile(path, out var last)) return last;
            string logText;
            lock (_logs) logText = string.Join(" | ", _logs.TakeLast(10));
            throw new InvalidOperationException(
                $"Timed out waiting for {name} PID file '{path}'. Logs: {logText}");
        }

        public void TrackPid(params int[] pids)
        {
            foreach (var pid in pids)
            {
                if (pid > 1 && !_trackedPids.Contains(pid)) _trackedPids.Add(pid);
            }
        }

        public async ValueTask DisposeAsync()
        {
            var groupBefore = GroupId;
            var files = ReadPidFiles();
            foreach (var pid in files) TrackPid(pid);

            // The keeper in PG-3 can reap its zombie when asked; do that before force cleanup.
            if (KeeperPid is int keeper && IsAlivePid(keeper))
            {
                Signal(keeper, SIGTERM);
                try { await WaitUntilAsync(() => !IsAlivePid(keeper), "keeper wait", 1500); } catch { }
                if (IsAlivePid(keeper)) Signal(keeper, SIGKILL);
                try { await WaitUntilAsync(() => !IsAlivePid(keeper), "keeper kill wait", 1500); } catch { }
            }

            // Kill the target process group and any individually recorded helper PIDs.
            if (groupBefore is int g && g > 1) Signal(-g, SIGKILL);
            foreach (var pid in _trackedPids.ToArray())
            {
                if (IsAlivePid(pid) || GetStat(pid) is not null) Signal(pid, SIGKILL);
            }

            if (Handle is not null)
            {
                var direct = Handle;
                if (groupBefore is int gid && gid > 1) Signal(-gid, SIGKILL);
                try { await WaitUntilAsync(() => direct.HasExited, "cleanup parent reap wait", 2000); } catch { }
                try { direct.Dispose(); } catch { }
            }

            if (Unrelated is not null)
            {
                try
                {
                    if (!Unrelated.HasExited)
                    {
                        Unrelated.Kill(entireProcessTree: true);
                        Unrelated.WaitForExit(2000);
                    }
                }
                catch
                {
                }
                try { Unrelated.Dispose(); } catch { }
            }

            if (groupBefore is int groupId)
            {
                try { await WaitUntilAsync(() => !IsGroupAlive(groupId), "group cleanup wait", 2000); } catch { }
            }

            for (var attempt = 0; attempt < 8; attempt++)
            {
                try
                {
                    if (Directory.Exists(TempDir)) Directory.Delete(TempDir, recursive: true);
                    return;
                }
                catch
                {
                    await Task.Delay(50).ConfigureAwait(false);
                }
            }
        }

        private List<int> ReadPidFiles()
        {
            var result = new List<int>();
            try
            {
                foreach (var file in Directory.EnumerateFiles(TempDir, "*.pid"))
                {
                    if (TryReadPidFile(file, out var pid)) result.Add(pid);
                }
            }
            catch
            {
            }
            return result;
        }
    }

    [DllImport("libc", SetLastError = true)]
    private static extern int kill(int pid, int signal);
}
