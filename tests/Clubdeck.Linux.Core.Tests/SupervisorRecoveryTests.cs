using System.Diagnostics;
using Clubdeck.Cloud.Host.Configuration;
using Clubdeck.Cloud.Host.Player;
using Clubdeck.Cloud.Host.Supervisor;
using Clubdeck.Cloud.Host.WebSockets;
using Clubdeck.Linux.Core.Cdp;
using Clubdeck.Linux.Core.Cdp.Models;
using Clubdeck.Linux.Core.Rooms;
using ClubdeckMediaPlayer.Models;

namespace Clubdeck.Linux.Core.Tests;

internal static class SupervisorRecoveryTests
{
    public static IReadOnlyList<(string Name, Func<Task> Body)> All => new (string, Func<Task>)[]
    {
        ("P7-1. Unexpected managed Clubdeck exit triggers automatic restart", TestUnexpectedExitTriggersRestartAsync),
        ("P7-2. Successful recovery rechecks readiness/CDP and preserves session profile and lock", TestSuccessfulRecoveryRechecksReadinessAndCdpAsync),
        ("P7-3. Managed process restart limit is enforced without an unbounded loop", TestRestartLimitReachedAsync),
        ("P7-4. Restart backoff is exponential and capped by the configured maximum", TestExponentialBackoffAsync),
        ("P7-5. Graceful shutdown stops managed children without restarting them", TestGracefulShutdownWithoutRestartAsync),
        ("P7-6. Repeated recovery and shutdown leave no orphan managed process handles", TestNoOrphanProcessesAsync),
        ("P7-7. PulseAudio-only exit restarts PulseAudio and reconnects the playback engine only after readiness", TestPulseAudioRecoveryReconnectsEngineAsync),
        ("P7-8. Xvfb recovery restarts Clubdeck only after Xvfb readiness and does not consume Clubdeck restart budget", TestXvfbRecoveryRestartsClubdeckSafelyAsync),
        ("P7-9. Simultaneous and cascading crashes recover safely with dependency-aware budget handling", TestSimultaneousAndCascadingCrashesAsync),
        ("P7-10. Failed readiness consumes restart budget and enforces the configured limit", TestFailedReadinessConsumesBudgetAsync),
        ("P7-11. Shutdown during restart backoff cancels recovery without starting a replacement", TestShutdownDuringBackoffAsync),
        ("P7-12. Shutdown during active recovery terminates the pending child and awaits monitor completion", TestShutdownDuringActiveRecoveryAsync),
        ("P7-13. Descendant cleanup runs after unexpected parent exit before any replacement starts", TestDescendantCleanupAfterUnexpectedParentExitAsync),
        ("P7-14. Termination failures are reported as cleanup_failed/stop_failed instead of graceful success", TestTerminationFailuresAreSurfacedAsync),
        ("P7-15. Health reports disabled/dependency/CDP semantics accurately", TestHealthStatesAndCdpUnavailabilityAsync),
        ("P7-16. Recovered recovery state is transient and returns to steady", TestRecoveredStateIsTransientAsync),
        ("P7-17. Zero restart limit and invalid configuration are handled safely", TestZeroLimitAndInvalidConfigAsync),
        ("P7-18. Repeated recovery preserves the single-instance lock and authenticated profile", TestRepeatedRecoveryPreservesLockAndProfileAsync)
    };

    private static async Task TestUnexpectedExitTriggersRestartAsync()
    {
        await using var h = await SupervisorHarness.CreateAsync(manageClubdeck: true, maxRestarts: 3, baseDelayMs: 1);
        await h.StartAsync();

        Assert(h.Factory.Count(ManagedProcessKind.Clubdeck) == 1, "Expected one initial Clubdeck process.");
        var initial = h.Factory.Latest(ManagedProcessKind.Clubdeck);
        Assert(!initial.HasExited, "Initial Clubdeck should be alive.");

        initial.SimulateExit(17);

        await WaitUntilAsync(() => h.Factory.Count(ManagedProcessKind.Clubdeck) == 2,
            "Expected an automatic Clubdeck restart after an unexpected exit.");
        var health = await h.WaitForHealthAsync(x => x.ClubdeckRestartCount == 1 && x.ClubdeckRecoveryState == "recovered",
            "Expected health to report one successful Clubdeck recovery.");

        var replacement = h.Factory.Latest(ManagedProcessKind.Clubdeck);
        Assert(initial.Disposed, "Exited Clubdeck handle was not disposed before restart.");
        Assert(initial.TerminateCalls > 0, "Exited Clubdeck should run tree cleanup before restart.");
        Assert(replacement.Id != initial.Id && !replacement.HasExited, "Replacement Clubdeck should be a new live handle.");
        Assert(health.ClubdeckProcessAlive, "Health should report Clubdeck alive after recovery.");
        Assert(health.Status == "ok", $"Expected health status ok after recovery, got {health.Status}.");
    }

    private static async Task TestSuccessfulRecoveryRechecksReadinessAndCdpAsync()
    {
        const string profileJson = """{"userId":123456,"deviceId":"SYNTHETIC","token":"SYNTHETIC_PROFILE_VALUE"}""";
        var readinessCalls = new List<(ManagedProcessKind Kind, int Id)>();

        await using var h = await SupervisorHarness.CreateAsync(
            manageClubdeck: true,
            maxRestarts: 3,
            baseDelayMs: 1,
            profileJson: profileJson,
            readinessProbeFactory: cdp => async (kind, handle, ct) =>
            {
                lock (readinessCalls) readinessCalls.Add((kind, handle.Id));
                var status = await cdp.GetApplicationStatusAsync(ct).ConfigureAwait(false);
                return kind == ManagedProcessKind.Clubdeck && status.IsReachable;
            });
        await h.StartAsync();

        var profilePath = Path.Combine(h.Options.ClubdeckProfileDir, "profile.json");
        Assert(File.Exists(profilePath), "Synthetic profile should exist.");
        Assert(File.ReadAllText(profilePath) == profileJson, "Profile content changed before recovery.");
        if (OperatingSystem.IsLinux())
        {
            var mode = File.GetUnixFileMode(profilePath);
            Assert(mode == (UnixFileMode.UserRead | UnixFileMode.UserWrite), $"Expected profile mode 600, got {mode}.");
        }

        var initial = h.Factory.Latest(ManagedProcessKind.Clubdeck);
        lock (readinessCalls)
        {
            Assert(readinessCalls.Count == 1 && readinessCalls[0].Kind == ManagedProcessKind.Clubdeck && readinessCalls[0].Id == initial.Id,
                "Expected initial readiness probe for Clubdeck.");
        }

        initial.SimulateExit(23);
        await WaitUntilAsync(() => h.Factory.Count(ManagedProcessKind.Clubdeck) == 2,
            "Expected replacement Clubdeck process after exit.");
        var health = await h.WaitForHealthAsync(x => x.ClubdeckRestartCount == 1 && x.ClubdeckRecoveryState == "recovered",
            "Expected health to report restored recovery state.");

        var replacement = h.Factory.Latest(ManagedProcessKind.Clubdeck);
        Assert(replacement.Id != initial.Id && !replacement.HasExited, "Replacement Clubdeck should be alive.");
        Assert(health.ClubdeckProcessAlive && health.CdpReachable, "Health should confirm process alive and CDP reachable after recovery.");
        Assert(health.TotalProcessRestarts == 1 && health.RecoveryState == "recovered",
            $"Expected aggregate recovery state, got state={health.RecoveryState} restarts={health.TotalProcessRestarts}.");
        lock (readinessCalls)
        {
            Assert(readinessCalls.Count >= 2 && readinessCalls[^1].Kind == ManagedProcessKind.Clubdeck && readinessCalls[^1].Id == replacement.Id,
                "Expected readiness/CDP recheck against the restarted Clubdeck handle.");
        }

        Assert(File.ReadAllText(profilePath) == profileJson, "Recovery must not overwrite the authenticated profile.");
        if (OperatingSystem.IsLinux())
        {
            var mode = File.GetUnixFileMode(profilePath);
            Assert(mode == (UnixFileMode.UserRead | UnixFileMode.UserWrite), $"Expected profile mode 600 after recovery, got {mode}.");
        }

        var startInfo = h.Factory.StartInfos(ManagedProcessKind.Clubdeck)[^1];
        Assert(startInfo.ArgumentList.Contains("--remote-debugging-address=127.0.0.1"),
            "Recovered Clubdeck must keep CDP bound to 127.0.0.1.");
        Assert(!h.RoomManager.IsWriteEnabled, "Default room writes must remain disabled.");

        var lockPath = Path.Combine(h.Options.PlayerDataDir, "cloud-host.lock");
        Assert(IsLockHeld(lockPath), "Single-instance lock should remain held during and after recovery.");

        await h.StopAsync();
        Assert(!IsLockHeld(lockPath), "Single-instance lock should release on graceful shutdown.");
    }

    private static async Task TestRestartLimitReachedAsync()
    {
        await using var h = await SupervisorHarness.CreateAsync(manageClubdeck: true, maxRestarts: 2, baseDelayMs: 1);
        await h.StartAsync();

        for (var attempt = 1; attempt <= 2; attempt++)
        {
            var current = h.Factory.Latest(ManagedProcessKind.Clubdeck);
            current.SimulateExit(30 + attempt);
            var expectedStarts = attempt + 1;
            await WaitUntilAsync(() => h.Factory.Count(ManagedProcessKind.Clubdeck) == expectedStarts,
                $"Expected restart attempt {attempt} to start a replacement process.");
            await h.WaitForHealthAsync(x => x.ClubdeckRestartCount == attempt && x.ClubdeckRecoveryState == "recovered",
                $"Expected successful recovery count {attempt}.");
        }

        h.Factory.Latest(ManagedProcessKind.Clubdeck).SimulateExit(99);
        var health = await h.WaitForHealthAsync(x => x.ClubdeckRecoveryState == "restart_limit_reached",
            "Expected restart limit state after exceeding configured restarts.");

        Assert(h.Factory.Count(ManagedProcessKind.Clubdeck) == 3,
            $"Expected 1 initial + 2 restarts only, got {h.Factory.Count(ManagedProcessKind.Clubdeck)}.");
        Assert(health.ClubdeckRestartCount == 2 && health.TotalProcessRestarts == 2,
            "Expected bounded restart count of 2.");
        Assert(!health.ClubdeckProcessAlive, "No process should be alive after restart limit is reached.");
        Assert(health.Status == "degraded", $"Expected degraded health after restart limit, got {health.Status}.");
        Assert(health.RecoveryState == "restart_limit_reached", "Expected aggregate restart limit state.");

        await Task.Delay(150);
        Assert(h.Factory.Count(ManagedProcessKind.Clubdeck) == 3, "Restart limit must prevent further start attempts.");
    }

    private static async Task TestExponentialBackoffAsync()
    {
        await using var h = await SupervisorHarness.CreateAsync(
            manageClubdeck: true,
            maxRestarts: 3,
            baseDelayMs: 50,
            maxDelayMs: 150,
            backoffMultiplier: 2.0);
        await h.StartAsync();

        for (var attempt = 1; attempt <= 3; attempt++)
        {
            h.Factory.Latest(ManagedProcessKind.Clubdeck).SimulateExit(40 + attempt);
            var expectedStarts = attempt + 1;
            await WaitUntilAsync(() => h.Factory.Count(ManagedProcessKind.Clubdeck) == expectedStarts,
                $"Expected restart attempt {attempt}.");
            await h.WaitForHealthAsync(x => x.ClubdeckRestartCount == attempt && x.ClubdeckRecoveryState == "recovered",
                $"Expected recovered state after restart attempt {attempt}.");
        }

        var delays = h.GetRecordedRestartDelays();
        Assert(delays.Count == 3, $"Expected 3 restart delay requests, got {delays.Count}.");
        var expectedMs = new[] { 50d, 100d, 150d };
        for (var i = 0; i < expectedMs.Length; i++)
        {
            Assert(Math.Abs(delays[i].TotalMilliseconds - expectedMs[i]) < 0.01,
                $"Expected backoff delay {expectedMs[i]} ms at attempt {i + 1}, got {delays[i].TotalMilliseconds} ms.");
        }
    }

    private static async Task TestGracefulShutdownWithoutRestartAsync()
    {
        await using var h = await SupervisorHarness.CreateAsync(
            managePulseAudio: true,
            manageXvfb: true,
            manageClubdeck: true,
            maxRestarts: 3,
            baseDelayMs: 1);
        await h.StartAsync();

        var initialHandles = h.Factory.All.ToArray();
        Assert(h.Factory.Count(ManagedProcessKind.PulseAudio) == 1 &&
               h.Factory.Count(ManagedProcessKind.Xvfb) == 1 &&
               h.Factory.Count(ManagedProcessKind.Clubdeck) == 1,
            "Expected one initial handle for each managed process.");

        await h.StopAsync();

        Assert(h.Factory.Count(ManagedProcessKind.PulseAudio) == 1 &&
               h.Factory.Count(ManagedProcessKind.Xvfb) == 1 &&
               h.Factory.Count(ManagedProcessKind.Clubdeck) == 1,
            "Graceful shutdown must not start replacement processes.");
        foreach (var handle in initialHandles)
        {
            Assert(handle.TerminateCalls > 0, $"Managed {handle.Kind} was not terminated as a process tree.");
            Assert(handle.Disposed, $"Managed {handle.Kind} was not disposed during shutdown.");
            Assert(!handle.HasExited == false, $"Managed {handle.Kind} should be stopped after shutdown.");
        }

        var health = await h.Supervisor.GetHealthSnapshotAsync();
        Assert(health.RecoveryState == "stopped", $"Expected stopped recovery state, got {health.RecoveryState}.");
        Assert(!health.PulseAudioAlive && !health.XvfbAlive && !health.ClubdeckProcessAlive,
            "All managed processes should be reported stopped.");
        Assert(health.TotalProcessRestarts == 0, "Intentional shutdown must not increment restart counts.");

        foreach (var handle in initialHandles) handle.SimulateExit(0);
        await Task.Delay(150);
        Assert(h.Factory.All.Count == 3, "No restart may occur after graceful shutdown completes.");
        Assert(health.PulseAudioRecoveryState == "stopped" &&
               health.XvfbRecoveryState == "stopped" &&
               health.ClubdeckRecoveryState == "stopped",
            "Expected per-process recovery states to be stopped.");
    }

    private static async Task TestNoOrphanProcessesAsync()
    {
        await using var h = await SupervisorHarness.CreateAsync(
            managePulseAudio: true,
            manageXvfb: true,
            manageClubdeck: true,
            maxRestarts: 2,
            baseDelayMs: 1);
        await h.StartAsync();

        // PulseAudio crash and independent recovery.
        var pa1 = h.Factory.Latest(ManagedProcessKind.PulseAudio);
        pa1.SimulateExit(60);
        await WaitUntilAsync(() => h.Factory.Count(ManagedProcessKind.PulseAudio) == 2, "Expected PulseAudio restart.");
        await h.WaitForHealthAsync(x => x.PulseAudioRestartCount == 1 && x.PulseAudioRecoveryState == "recovered",
            "Expected PulseAudio recovered state.");
        Assert(pa1.Disposed && !h.Factory.Latest(ManagedProcessKind.PulseAudio).HasExited, "PulseAudio old handle should be replaced.");

        // Xvfb crash cascades to a dependency-coordinated Clubdeck restart (no Clubdeck budget consumed).
        var xvfb1 = h.Factory.Latest(ManagedProcessKind.Xvfb);
        var club1 = h.Factory.Latest(ManagedProcessKind.Clubdeck);
        xvfb1.SimulateExit(61);
        await WaitUntilAsync(() => h.Factory.Count(ManagedProcessKind.Xvfb) == 2 && h.Factory.Count(ManagedProcessKind.Clubdeck) == 2,
            "Expected Xvfb restart and dependency-coordinated Clubdeck restart.");
        await h.WaitForHealthAsync(x => x.XvfbRestartCount == 1 && x.XvfbRecoveryState == "recovered" &&
                                        x.ClubdeckRestartCount == 0 && x.ClubdeckRecoveryState == "recovered",
            "Expected Xvfb recovery and free Clubdeck dependency recovery.");
        Assert(xvfb1.Disposed && club1.Disposed, "Crashed/killed Xvfb and Clubdeck handles should be disposed.");

        // A subsequent independent Clubdeck crash consumes Clubdeck budget normally.
        var club2 = h.Factory.Latest(ManagedProcessKind.Clubdeck);
        club2.SimulateExit(62);
        await WaitUntilAsync(() => h.Factory.Count(ManagedProcessKind.Clubdeck) == 3, "Expected Clubdeck restart after own crash.");
        await h.WaitForHealthAsync(x => x.ClubdeckRestartCount == 1 && x.ClubdeckRecoveryState == "recovered",
            "Expected Clubdeck recovered state after independent crash.");

        Assert(h.Factory.All.Count == 7, $"Expected 3 initial + 4 coordinated/independent replacements, got {h.Factory.All.Count}.");
        var naturallyExited = new[] { pa1, xvfb1, club1, club2 };
        foreach (var old in naturallyExited)
        {
            Assert(old.HasExited && old.Disposed, $"Unexpectedly exited {old.Kind} handle should be disposed.");
            Assert(old.TerminateCalls > 0, $"Unexpectedly exited {old.Kind} handle should have tree cleanup.");
        }

        var activeBeforeStop = h.Factory.All.Where(x => !x.HasExited).ToArray();
        Assert(activeBeforeStop.Length == 3, "Expected 3 active replacement handles before shutdown.");

        await h.StopAsync();

        foreach (var handle in h.Factory.All)
        {
            Assert(handle.Disposed, $"Handle for {handle.Kind} was not disposed.");
        }
        foreach (var active in activeBeforeStop)
        {
            Assert(active.HasExited && active.TerminateCalls > 0,
                $"Active {active.Kind} handle was not terminated as a process tree during shutdown.");
        }

        var health = await h.Supervisor.GetHealthSnapshotAsync();
        Assert(health.TotalProcessRestarts == 3, $"Expected 3 total charged restarts, got {health.TotalProcessRestarts}.");
        Assert(health.RecoveryState == "stopped", $"Expected stopped aggregate state, got {health.RecoveryState}.");
        Assert(!health.PulseAudioAlive && !health.XvfbAlive && !health.ClubdeckProcessAlive,
            "No managed process may remain alive after shutdown.");
        Assert(health.PulseAudioRestartCount == 1 && health.XvfbRestartCount == 1 && health.ClubdeckRestartCount == 1,
            "Expected one charged restart recorded for each managed process.");

        var countsAtStop = new[] { ManagedProcessKind.PulseAudio, ManagedProcessKind.Xvfb, ManagedProcessKind.Clubdeck }
            .ToDictionary(k => k, k => h.Factory.Count(k));
        await Task.Delay(150);
        foreach (var pair in countsAtStop)
        {
            Assert(h.Factory.Count(pair.Key) == pair.Value,
                $"No orphan/restart attempt should occur for {pair.Key} after shutdown.");
        }
    }

    private static async Task TestPulseAudioRecoveryReconnectsEngineAsync()
    {
        var pulseReady = false;
        var probes = new List<(ManagedProcessKind Kind, int Id)>();
        await using var h = await SupervisorHarness.CreateAsync(
            managePulseAudio: true,
            maxRestarts: 3,
            baseDelayMs: 1,
            readinessProbeFactory: _ => (kind, handle, _) =>
            {
                lock (probes) probes.Add((kind, handle.Id));
                if (kind == ManagedProcessKind.PulseAudio) pulseReady = true;
                return Task.FromResult(true);
            });
        h.Engine.IsPulseReady = () => pulseReady;
        await h.StartAsync();

        var initial = h.Factory.Latest(ManagedProcessKind.PulseAudio);
        Assert(h.Engine.SetOutputDeviceCalls == 1 && h.Engine.SelectedOutputDeviceId == "clubdeck_player",
            "Initial startup should select the virtual sink.");
        Assert(h.Engine.DeviceEnumPulseReady.All(x => x), "Initial sink selection must happen after PulseAudio readiness.");

        pulseReady = false;
        initial.SimulateExit(70);

        await WaitUntilAsync(() => h.Factory.Count(ManagedProcessKind.PulseAudio) == 2,
            "Expected PulseAudio replacement after unexpected exit.");
        var health = await h.WaitForHealthAsync(x => x.PulseAudioRestartCount == 1 && x.PulseAudioRecoveryState == "recovered",
            "Expected recovered PulseAudio state.");

        var replacement = h.Factory.Latest(ManagedProcessKind.PulseAudio);
        Assert(replacement.Id != initial.Id && !replacement.HasExited && initial.Disposed, "Expected new live PulseAudio handle.");
        Assert(health.PulseAudioAlive && health.TotalProcessRestarts == 1, "Expected PulseAudio alive with one restart.");
        Assert(h.Engine.ReinitializeCalls == 1, $"Expected one playback engine reconnect, got {h.Engine.ReinitializeCalls}.");
        Assert(h.Engine.ResetOutputCalls == 1, "Expected stale audio sink selection to be cleared before reconnect.");
        Assert(h.Engine.StopCalls >= 1, "Expected playback engine to stop before reconnecting to restarted PulseAudio.");
        Assert(h.Engine.SetOutputDeviceCalls == 2, $"Expected sink selection at startup and after recovery, got {h.Engine.SetOutputDeviceCalls}.");
        Assert(h.Engine.SelectedOutputDeviceId == "clubdeck_player" && health.SelectedAudioSink == "clubdeck_player",
            "Expected refreshed selected audio sink after PulseAudio recovery.");
        Assert(h.Engine.DeviceEnumPulseReady.Count >= 1 && h.Engine.DeviceEnumPulseReady.All(x => x),
            "Playback engine must not query/reconnect to the sink before PulseAudio readiness.");
        lock (probes)
        {
            Assert(probes.Count(p => p.Kind == ManagedProcessKind.PulseAudio && p.Id == replacement.Id) >= 1,
                "Expected readiness probe against the restarted PulseAudio handle.");
        }
    }

    private static async Task TestXvfbRecoveryRestartsClubdeckSafelyAsync()
    {
        var events = new List<string>();
        var newXvfbReady = false;
        await using var h = await SupervisorHarness.CreateAsync(
            manageXvfb: true,
            manageClubdeck: true,
            maxRestarts: 3,
            baseDelayMs: 1,
            readinessProbeFactory: _ => (kind, handle, _) =>
            {
                lock (events) events.Add($"ready:{kind}:{handle.Id}");
                if (kind == ManagedProcessKind.Xvfb) newXvfbReady = true;
                if (kind == ManagedProcessKind.Clubdeck)
                {
                    Assert(newXvfbReady, "Clubdeck must not become ready/probed after Xvfb failure before new Xvfb readiness.");
                }
                return Task.FromResult(true);
            });
        h.Factory.EventSink = e => { lock (events) events.Add(e); };
        await h.StartAsync();

        var initialXvfb = h.Factory.Latest(ManagedProcessKind.Xvfb);
        var initialClub = h.Factory.Latest(ManagedProcessKind.Clubdeck);
        var initialClubId = initialClub.Id;
        lock (events) events.Clear();

        initialXvfb.SimulateExit(80);

        await WaitUntilAsync(() => h.Factory.Count(ManagedProcessKind.Xvfb) == 2 &&
                                   h.Factory.Count(ManagedProcessKind.Clubdeck) == 2,
            "Expected Xvfb restart and dependency-coordinated Clubdeck restart.");
        var health = await h.WaitForHealthAsync(x => x.XvfbRestartCount == 1 && x.XvfbRecoveryState == "recovered" &&
                                                     x.ClubdeckRestartCount == 0 && x.ClubdeckRecoveryState == "recovered" &&
                                                     x.ClubdeckProcessAlive && x.XvfbAlive,
            "Expected Xvfb and Clubdeck recovered without consuming Clubdeck restart budget.");

        var replacementXvfb = h.Factory.Latest(ManagedProcessKind.Xvfb);
        var replacementClub = h.Factory.Latest(ManagedProcessKind.Clubdeck);
        Assert(replacementXvfb.Id != initialXvfb.Id && replacementClub.Id != initialClub.Id,
            "Expected new live handles for Xvfb and Clubdeck.");
        Assert(initialClub.HasExited && initialClub.Disposed && initialClub.TerminateCalls > 0,
            "Old Clubdeck must be safely terminated/disposed when Xvfb fails.");
        Assert(health.TotalProcessRestarts == 1 && health.ClubdeckRestartCount == 0,
            "Xvfb failure must not charge the Clubdeck restart budget.");
        Assert(health.Status == "ok", $"Expected ok health after coordinated recovery, got {health.Status}.");

        lock (events)
        {
            var xvfbStart = events.IndexOf($"start:Xvfb:{replacementXvfb.Id}");
            var xvfbReady = events.IndexOf($"ready:Xvfb:{replacementXvfb.Id}");
            var oldClubTerminate = events.FindIndex(e => e == $"terminate:Clubdeck:{initialClubId}");
            var clubStart = events.IndexOf($"start:Clubdeck:{replacementClub.Id}");
            Assert(xvfbStart >= 0 && xvfbReady > xvfbStart && clubStart > xvfbReady,
                $"Expected new Clubdeck start only after new Xvfb readiness; events=[{string.Join(", ", events)}].");
            Assert(oldClubTerminate >= 0 && oldClubTerminate < clubStart,
                "Old Clubdeck must be terminated before starting the dependency-coordinated replacement.");
        }
    }

    private static async Task TestSimultaneousAndCascadingCrashesAsync()
    {
        await using var h = await SupervisorHarness.CreateAsync(
            managePulseAudio: true,
            manageXvfb: true,
            manageClubdeck: true,
            maxRestarts: 2,
            baseDelayMs: 1);
        await h.StartAsync();

        var pa1 = h.Factory.Latest(ManagedProcessKind.PulseAudio);
        var xvfb1 = h.Factory.Latest(ManagedProcessKind.Xvfb);
        var club1 = h.Factory.Latest(ManagedProcessKind.Clubdeck);

        // Crash all three at once; Clubdeck must wait for Xvfb instead of burning its budget.
        pa1.SimulateExit(91);
        xvfb1.SimulateExit(92);
        club1.SimulateExit(93);

        await WaitUntilAsync(() => h.Factory.Count(ManagedProcessKind.PulseAudio) == 2 &&
                                   h.Factory.Count(ManagedProcessKind.Xvfb) == 2 &&
                                   h.Factory.Count(ManagedProcessKind.Clubdeck) == 2,
            "Expected one coordinated replacement for each simultaneously crashed process.");
        var health = await h.WaitForHealthAsync(x => x.PulseAudioRestartCount == 1 && x.PulseAudioRecoveryState == "recovered" &&
                                                     x.XvfbRestartCount == 1 && x.XvfbRecoveryState == "recovered" &&
                                                     x.ClubdeckRestartCount == 0 && x.ClubdeckRecoveryState == "recovered" &&
                                                     x.PulseAudioAlive && x.XvfbAlive && x.ClubdeckProcessAlive,
            "Expected simultaneous recovery with no Clubdeck restart budget consumed by dependency failure.");

        Assert(h.Factory.All.Count == 6, $"Expected exactly 6 handles, got {h.Factory.All.Count}.");
        Assert(pa1.Disposed && xvfb1.Disposed && club1.Disposed, "All crashed handles should be disposed.");
        Assert(h.Engine.ReinitializeCalls == 1, $"Expected engine reconnect once after PulseAudio recovery, got {h.Engine.ReinitializeCalls}.");
        Assert(health.TotalProcessRestarts == 2 && health.Status == "ok", "Expected two charged restarts and ok health.");

        await Task.Delay(150);
        Assert(h.Factory.Count(ManagedProcessKind.PulseAudio) == 2 &&
               h.Factory.Count(ManagedProcessKind.Xvfb) == 2 &&
               h.Factory.Count(ManagedProcessKind.Clubdeck) == 2,
            "Simultaneous crashes must not trigger duplicate replacement starts.");
    }

    private static async Task TestFailedReadinessConsumesBudgetAsync()
    {
        var probeCalls = 0;
        await using var h = await SupervisorHarness.CreateAsync(
            manageClubdeck: true,
            maxRestarts: 2,
            baseDelayMs: 1,
            readyTimeoutMs: 120,
            readinessProbeFactory: _ => (kind, handle, _) =>
            {
                var call = Interlocked.Increment(ref probeCalls);
                return Task.FromResult(call == 1); // only initial startup becomes ready
            });
        await h.StartAsync();

        var initial = h.Factory.Latest(ManagedProcessKind.Clubdeck);
        Assert(probeCalls == 1, "Expected only initial readiness probe before crash.");
        initial.SimulateExit(101);

        var health = await h.WaitForHealthAsync(x => x.ClubdeckRecoveryState == "restart_limit_reached",
            "Expected restart limit reached after failed readiness attempts.", timeoutMs: 5000);

        Assert(h.Factory.Count(ManagedProcessKind.Clubdeck) == 3,
            $"Expected initial + 2 failed restart attempts, got {h.Factory.Count(ManagedProcessKind.Clubdeck)}.");
        Assert(health.ClubdeckRestartCount == 2 && health.TotalProcessRestarts == 2,
            "Failed readiness attempts must consume the configured restart budget.");
        Assert(!health.ClubdeckProcessAlive && health.Status == "degraded",
            "Unready replacements must be terminated and health must be degraded.");
        foreach (var handle in h.Factory.All.Where(x => x.Kind == ManagedProcessKind.Clubdeck))
        {
            Assert(handle.HasExited && handle.Disposed && handle.TerminateCalls > 0,
                "Initial and failed replacement handles must be terminated/disposed.");
        }

        await Task.Delay(150);
        Assert(h.Factory.Count(ManagedProcessKind.Clubdeck) == 3, "No additional attempts may start after the limit.");
        Assert(probeCalls >= 3, $"Expected readiness probes for initial + 2 attempts, got {probeCalls}.");
    }

    private static async Task TestShutdownDuringBackoffAsync()
    {
        await using var h = await SupervisorHarness.CreateAsync(
            manageClubdeck: true,
            maxRestarts: 3,
            baseDelayMs: 5000,
            maxDelayMs: 5000,
            useRealRestartDelay: true);
        await h.StartAsync();

        var initial = h.Factory.Latest(ManagedProcessKind.Clubdeck);
        initial.SimulateExit(111);

        await h.WaitForHealthAsync(x => x.ClubdeckRecoveryState == "backoff",
            "Expected monitor to enter backoff before shutdown.", timeoutMs: 2000);
        Assert(h.Factory.Count(ManagedProcessKind.Clubdeck) == 1, "Backoff should not have started a replacement yet.");

        var sw = Stopwatch.StartNew();
        await h.StopAsync();
        sw.Stop();

        Assert(sw.Elapsed < TimeSpan.FromSeconds(3), $"Shutdown during backoff took too long: {sw.Elapsed}.");
        Assert(h.Factory.Count(ManagedProcessKind.Clubdeck) == 1, "Shutdown during backoff must cancel restart without starting a replacement.");
        var health = await h.Supervisor.GetHealthSnapshotAsync();
        Assert(health.RecoveryState == "stopped" && health.ClubdeckRecoveryState == "stopped",
            $"Expected stopped states after shutdown during backoff, got aggregate={health.RecoveryState}, club={health.ClubdeckRecoveryState}.");
        Assert(health.ClubdeckRestartCount == 0, "Aborted backoff must not consume a restart attempt.");

        await Task.Delay(120);
        Assert(h.Factory.Count(ManagedProcessKind.Clubdeck) == 1, "No delayed replacement may start after shutdown completed.");
    }

    private static async Task TestShutdownDuringActiveRecoveryAsync()
    {
        var replacementProbeEntered = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var calls = 0;
        await using var h = await SupervisorHarness.CreateAsync(
            manageClubdeck: true,
            maxRestarts: 3,
            baseDelayMs: 1,
            readyTimeoutMs: 5000,
            readinessProbeFactory: _ => async (kind, handle, ct) =>
            {
                var call = Interlocked.Increment(ref calls);
                if (call == 1) return true;
                replacementProbeEntered.TrySetResult(true);
                await Task.Delay(Timeout.Infinite, ct).ConfigureAwait(false);
                return true;
            });
        await h.StartAsync();

        var initial = h.Factory.Latest(ManagedProcessKind.Clubdeck);
        initial.SimulateExit(121);
        await replacementProbeEntered.Task.WaitAsync(TimeSpan.FromSeconds(3));

        var pending = h.Factory.Latest(ManagedProcessKind.Clubdeck);
        Assert(pending.Id != initial.Id && !pending.HasExited, "Expected a live pending replacement during readiness wait.");
        Assert(h.Factory.Count(ManagedProcessKind.Clubdeck) == 2, "Expected exactly one pending replacement.");

        var sw = Stopwatch.StartNew();
        await h.StopAsync();
        sw.Stop();

        Assert(sw.Elapsed < TimeSpan.FromSeconds(3), $"Shutdown during active recovery took too long: {sw.Elapsed}.");
        Assert(pending.HasExited && pending.TerminateCalls > 0 && pending.Disposed,
            "Shutdown must terminate and dispose the pending replacement handle.");
        Assert(h.Factory.Count(ManagedProcessKind.Clubdeck) == 2, "Shutdown must not start another replacement.");
        var health = await h.Supervisor.GetHealthSnapshotAsync();
        Assert(health.RecoveryState == "stopped" && health.ClubdeckRecoveryState == "stopped",
            $"Expected stopped recovery states, got aggregate={health.RecoveryState}, club={health.ClubdeckRecoveryState}.");
        Assert(!health.ClubdeckProcessAlive && health.ClubdeckRestartCount == 1,
            "Pending attempt was charged when started, then aborted cleanly by shutdown.");
    }

    private static async Task TestDescendantCleanupAfterUnexpectedParentExitAsync()
    {
        var events = new List<string>();
        await using var h = await SupervisorHarness.CreateAsync(manageClubdeck: true, maxRestarts: 2, baseDelayMs: 1);
        h.Factory.EventSink = e => { lock (events) events.Add(e); };
        await h.StartAsync();

        var initial = h.Factory.Latest(ManagedProcessKind.Clubdeck);
        initial.AddDescendant(2);
        Assert(initial.DescendantsAlive, "Synthetic descendant processes should be alive before parent exit.");
        var initialId = initial.Id;

        // Parent exits unexpectedly; descendants remain in its process group.
        initial.SimulateExit(131);
        Assert(initial.HasExited && initial.DescendantsAlive, "Parent exited while simulated descendants remain alive.");

        await WaitUntilAsync(() => h.Factory.Count(ManagedProcessKind.Clubdeck) == 2,
            "Expected replacement Clubdeck after parent exit.");
        await h.WaitForHealthAsync(x => x.ClubdeckRestartCount == 1 && x.ClubdeckRecoveryState == "recovered",
            "Expected recovered state after parent exit.");

        var replacement = h.Factory.Latest(ManagedProcessKind.Clubdeck);
        Assert(initial.TerminateCalls > 0 && !initial.DescendantsAlive && initial.Disposed,
            "Unexpected parent exit must trigger descendant/process-group cleanup before replacement.");
        Assert(!replacement.HasExited, "Replacement Clubdeck should be alive.");

        lock (events)
        {
            var terminate = events.IndexOf($"terminate:Clubdeck:{initialId}");
            var startNew = events.IndexOf($"start:Clubdeck:{replacement.Id}");
            Assert(terminate >= 0 && startNew > terminate,
                $"Descendant cleanup must complete before starting replacement; events=[{string.Join(", ", events)}].");
        }
    }

    private static async Task TestTerminationFailuresAreSurfacedAsync()
    {
        // Scenario A: descendant cleanup after unexpected exit fails -> cleanup_failed, no replacement.
        await using (var h = await SupervisorHarness.CreateAsync(manageClubdeck: true, maxRestarts: 2, baseDelayMs: 1))
        {
            await h.StartAsync();
            var initial = h.Factory.Latest(ManagedProcessKind.Clubdeck);
            initial.AddDescendant(1);
            initial.RefuseTermination = true;
            initial.SimulateExit(141);

            var health = await h.WaitForHealthAsync(x => x.ClubdeckRecoveryState == "cleanup_failed",
                "Expected cleanup_failed state when descendant cleanup cannot be confirmed.");
            Assert(h.Factory.Count(ManagedProcessKind.Clubdeck) == 1, "No replacement may start after failed cleanup.");
            Assert(health.Status == "degraded" && health.RecoveryState == "cleanup_failed",
                $"Expected degraded/cleanup_failed health, got status={health.Status}, state={health.RecoveryState}.");

            // Allowing cleanup on shutdown retries termination instead of silently claiming success.
            initial.RefuseTermination = false;
            await h.Supervisor.StopAsync(CancellationToken.None);
            Assert(!initial.DescendantsAlive && initial.Disposed, "Shutdown retry should clean descendants once termination succeeds.");
            var after = await h.Supervisor.GetHealthSnapshotAsync();
            Assert(after.RecoveryState == "stopped", $"Expected stopped after successful cleanup retry, got {after.RecoveryState}.");
        }

        // Scenario B: active process refuses termination during shutdown -> stop_failed, lock retained.
        await using (var h = await SupervisorHarness.CreateAsync(manageClubdeck: true, maxRestarts: 2, baseDelayMs: 1))
        {
            await h.StartAsync();
            var initial = h.Factory.Latest(ManagedProcessKind.Clubdeck);
            initial.RefuseTermination = true;

            await h.StopAsync();
            var health = await h.Supervisor.GetHealthSnapshotAsync();
            Assert(health.ClubdeckProcessAlive && health.ClubdeckRecoveryState == "stop_failed" &&
                   health.RecoveryState == "stop_failed" && health.Status == "degraded",
                $"Expected stop_failed health while process remains alive, got status={health.Status}, " +
                $"state={health.RecoveryState}, club={health.ClubdeckRecoveryState}, alive={health.ClubdeckProcessAlive}.");

            var lockPath = Path.Combine(h.Options.PlayerDataDir, "cloud-host.lock");
            Assert(IsLockHeld(lockPath), "Single-instance lock must not be released while a managed process remains alive.");

            initial.RefuseTermination = false;
            await h.Supervisor.StopAsync(CancellationToken.None);
            var after = await h.Supervisor.GetHealthSnapshotAsync();
            Assert(after.RecoveryState == "stopped" && after.ClubdeckRecoveryState == "stopped",
                $"Expected stopped after termination retry, got aggregate={after.RecoveryState}, club={after.ClubdeckRecoveryState}.");
            Assert(!IsLockHeld(lockPath), "Single-instance lock should release after successful termination.");
        }
    }

    private static async Task TestHealthStatesAndCdpUnavailabilityAsync()
    {
        await using var h = await SupervisorHarness.CreateAsync();
        await h.StartAsync();

        var health = await h.Supervisor.GetHealthSnapshotAsync();
        Assert(health.Status == "ok" && health.RecoveryState == "disabled",
            $"Expected ok/disabled with all managed processes disabled, got status={health.Status}, recovery={health.RecoveryState}.");
        Assert(health.PulseAudioRecoveryState == "disabled" &&
               health.XvfbRecoveryState == "disabled" &&
               health.ClubdeckRecoveryState == "disabled",
            "Expected each unmanaged process to report disabled.");

        await h.StopMockCdpAsync();
        var degraded = await h.Supervisor.GetHealthSnapshotAsync();
        Assert(!degraded.CdpReachable && degraded.Status == "degraded",
            $"Expected degraded health when CDP is unreachable, got cdpReachable={degraded.CdpReachable}, status={degraded.Status}.");
        Assert(degraded.RecoveryState == "disabled", "Recovery state should remain disabled when no processes are managed.");
    }

    private static async Task TestRecoveredStateIsTransientAsync()
    {
        await using var h = await SupervisorHarness.CreateAsync(
            manageClubdeck: true,
            maxRestarts: 2,
            baseDelayMs: 1,
            recoveredStateDelayMs: 350);
        await h.StartAsync();

        h.Factory.Latest(ManagedProcessKind.Clubdeck).SimulateExit(151);
        var recovered = await h.WaitForHealthAsync(x => x.ClubdeckRecoveryState == "recovered" && x.RecoveryState == "recovered",
            "Expected recovered state immediately after recovery.");
        Assert(recovered.ClubdeckProcessAlive, "Recovered process should be alive.");

        var steady = await h.WaitForHealthAsync(x => x.ClubdeckRecoveryState == "steady" && x.RecoveryState == "steady",
            "Expected recovered state to transition back to steady.", timeoutMs: 3000);
        Assert(steady.ClubdeckRestartCount == 1 && steady.TotalProcessRestarts == 1,
            "Restart attempt count should persist while state returns to steady.");
    }

    private static async Task TestZeroLimitAndInvalidConfigAsync()
    {
        var keys = new[]
        {
            "CDMP_PROCESS_MAX_RESTARTS",
            "CDMP_PROCESS_RESTART_BASE_DELAY_MS",
            "CDMP_PROCESS_RESTART_MAX_DELAY_MS",
            "CDMP_PROCESS_RESTART_BACKOFF_MULTIPLIER",
            "CDMP_PROCESS_RECOVERED_STEADY_DELAY_MS",
            "CDMP_PROCESS_PULSE_READY_TIMEOUT_MS",
            "CDMP_PROCESS_XVFB_READY_TIMEOUT_MS",
            "CDMP_PROCESS_CLUBDECK_READY_TIMEOUT_MS"
        };
        var saved = keys.ToDictionary(k => k, k => Environment.GetEnvironmentVariable(k));
        try
        {
            Environment.SetEnvironmentVariable("CDMP_PROCESS_MAX_RESTARTS", "-1");
            Environment.SetEnvironmentVariable("CDMP_PROCESS_RESTART_BASE_DELAY_MS", "nope");
            Environment.SetEnvironmentVariable("CDMP_PROCESS_RESTART_MAX_DELAY_MS", "-5");
            Environment.SetEnvironmentVariable("CDMP_PROCESS_RESTART_BACKOFF_MULTIPLIER", "NaN");
            Environment.SetEnvironmentVariable("CDMP_PROCESS_RECOVERED_STEADY_DELAY_MS", "-2");
            Environment.SetEnvironmentVariable("CDMP_PROCESS_PULSE_READY_TIMEOUT_MS", "0");
            Environment.SetEnvironmentVariable("CDMP_PROCESS_XVFB_READY_TIMEOUT_MS", "bad");
            Environment.SetEnvironmentVariable("CDMP_PROCESS_CLUBDECK_READY_TIMEOUT_MS", "-9");

            var fallback = CloudHostOptions.FromEnvironment();
            Assert(fallback.ManagedProcessMaxRestarts == 5, "Invalid max restarts should fall back to 5.");
            Assert(fallback.ManagedProcessRestartBaseDelay == TimeSpan.FromMilliseconds(1000), "Invalid base delay should fall back to 1000ms.");
            Assert(fallback.ManagedProcessRestartMaxDelay == TimeSpan.FromMilliseconds(30000), "Invalid max delay should fall back to 30000ms.");
            Assert(Math.Abs(fallback.ManagedProcessRestartBackoffMultiplier - 2.0) < 0.0001, "Invalid multiplier should fall back to 2.0.");
            Assert(fallback.ManagedProcessRecoveredStateDuration == TimeSpan.FromMilliseconds(5000), "Invalid recovered-state delay should fall back to 5000ms.");
            Assert(fallback.ManagedProcessPulseAudioReadyTimeout == TimeSpan.FromMilliseconds(10000), "Invalid PulseAudio readiness timeout should fall back to 10000ms.");
            Assert(fallback.ManagedProcessXvfbReadyTimeout == TimeSpan.FromMilliseconds(8000), "Invalid Xvfb readiness timeout should fall back to 8000ms.");
            Assert(fallback.ManagedProcessClubdeckReadyTimeout == TimeSpan.FromMilliseconds(30000), "Invalid Clubdeck readiness timeout should fall back to 30000ms.");

            Environment.SetEnvironmentVariable("CDMP_PROCESS_MAX_RESTARTS", "0");
            Environment.SetEnvironmentVariable("CDMP_PROCESS_RESTART_BASE_DELAY_MS", "250");
            Environment.SetEnvironmentVariable("CDMP_PROCESS_RESTART_MAX_DELAY_MS", "1200");
            Environment.SetEnvironmentVariable("CDMP_PROCESS_RESTART_BACKOFF_MULTIPLIER", "1.5");
            Environment.SetEnvironmentVariable("CDMP_PROCESS_RECOVERED_STEADY_DELAY_MS", "300");
            Environment.SetEnvironmentVariable("CDMP_PROCESS_PULSE_READY_TIMEOUT_MS", "400");
            Environment.SetEnvironmentVariable("CDMP_PROCESS_XVFB_READY_TIMEOUT_MS", "500");
            Environment.SetEnvironmentVariable("CDMP_PROCESS_CLUBDECK_READY_TIMEOUT_MS", "600");

            var custom = CloudHostOptions.FromEnvironment();
            Assert(custom.ManagedProcessMaxRestarts == 0, "Zero max restarts should be accepted.");
            Assert(custom.ManagedProcessRestartBaseDelay == TimeSpan.FromMilliseconds(250), "Custom base delay parse failed.");
            Assert(custom.ManagedProcessRestartMaxDelay == TimeSpan.FromMilliseconds(1200), "Custom max delay parse failed.");
            Assert(Math.Abs(custom.ManagedProcessRestartBackoffMultiplier - 1.5) < 0.0001, "Custom multiplier parse failed.");
            Assert(custom.ManagedProcessRecoveredStateDuration == TimeSpan.FromMilliseconds(300), "Custom recovered delay parse failed.");
            Assert(custom.ManagedProcessPulseAudioReadyTimeout == TimeSpan.FromMilliseconds(400), "Custom PulseAudio timeout parse failed.");
            Assert(custom.ManagedProcessXvfbReadyTimeout == TimeSpan.FromMilliseconds(500), "Custom Xvfb timeout parse failed.");
            Assert(custom.ManagedProcessClubdeckReadyTimeout == TimeSpan.FromMilliseconds(600), "Custom Clubdeck timeout parse failed.");
        }
        finally
        {
            foreach (var pair in saved) Environment.SetEnvironmentVariable(pair.Key, pair.Value);
        }

        await using var h = await SupervisorHarness.CreateAsync(manageClubdeck: true, maxRestarts: 0, baseDelayMs: 1);
        await h.StartAsync();
        var initial = h.Factory.Latest(ManagedProcessKind.Clubdeck);
        initial.SimulateExit(161);

        var health = await h.WaitForHealthAsync(x => x.ClubdeckRecoveryState == "restart_limit_reached",
            "Expected immediate restart limit reached when max restarts is zero.");
        Assert(h.Factory.Count(ManagedProcessKind.Clubdeck) == 1,
            "Zero restart limit must not start any replacement process.");
        Assert(health.ClubdeckRestartCount == 0 && health.TotalProcessRestarts == 0 && health.Status == "degraded",
            "Zero restart limit should consume no budget and report degraded health.");
        Assert(initial.Disposed && initial.TerminateCalls > 0, "Crashed initial handle should still be cleaned up/disposed.");
    }

    private static async Task TestRepeatedRecoveryPreservesLockAndProfileAsync()
    {
        const string profileJson = """{"userId":654321,"deviceId":"SYNTHETIC_REPEAT","token":"SYNTHETIC_REPEAT_VALUE"}""";
        await using var h = await SupervisorHarness.CreateAsync(
            manageClubdeck: true,
            maxRestarts: 3,
            baseDelayMs: 1,
            profileJson: profileJson);
        await h.StartAsync();

        var profilePath = Path.Combine(h.Options.ClubdeckProfileDir, "profile.json");
        var lockPath = Path.Combine(h.Options.PlayerDataDir, "cloud-host.lock");
        AssertProfilePreserved(profilePath, profileJson);
        Assert(IsLockHeld(lockPath), "Lock should be held after startup.");

        for (var attempt = 1; attempt <= 3; attempt++)
        {
            var current = h.Factory.Latest(ManagedProcessKind.Clubdeck);
            current.SimulateExit(170 + attempt);
            await WaitUntilAsync(() => h.Factory.Count(ManagedProcessKind.Clubdeck) == attempt + 1,
                $"Expected replacement on recovery attempt {attempt}.");
            var health = await h.WaitForHealthAsync(x => x.ClubdeckRestartCount == attempt && x.ClubdeckRecoveryState == "recovered",
                $"Expected recovered count {attempt} during repeated recovery.");
            Assert(health.ClubdeckProcessAlive, "Recovered Clubdeck should be alive.");
            AssertProfilePreserved(profilePath, profileJson);
            Assert(IsLockHeld(lockPath), $"Lock should remain held during repeated recovery attempt {attempt}.");
        }

        var finalStart = h.Factory.StartInfos(ManagedProcessKind.Clubdeck)[^1];
        Assert(finalStart.ArgumentList.Contains("--remote-debugging-address=127.0.0.1"),
            "Repeated recovery must keep CDP bound to loopback.");
        Assert(!h.RoomManager.IsWriteEnabled, "Room writes must stay disabled by default.");
        AssertProfilePreserved(profilePath, profileJson);

        await h.StopAsync();
        Assert(!IsLockHeld(lockPath), "Lock should release after graceful shutdown.");
        AssertProfilePreserved(profilePath, profileJson);
    }

    private static void AssertProfilePreserved(string profilePath, string expectedJson)
    {
        Assert(File.Exists(profilePath), "Synthetic profile should exist.");
        Assert(File.ReadAllText(profilePath) == expectedJson, "Profile content changed during recovery.");
        if (OperatingSystem.IsLinux())
        {
            var mode = File.GetUnixFileMode(profilePath);
            Assert(mode == (UnixFileMode.UserRead | UnixFileMode.UserWrite), $"Expected profile mode 600, got {mode}.");
        }
    }

    private static bool IsLockHeld(string lockPath)
    {
        try
        {
            using var fs = new FileStream(lockPath, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
            return false;
        }
        catch (IOException)
        {
            return true;
        }
    }

    private static async Task WaitUntilAsync(Func<bool> condition, string failureMessage, int timeoutMs = 5000)
    {
        var deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);
        while (DateTime.UtcNow < deadline)
        {
            if (condition()) return;
            await Task.Delay(10).ConfigureAwait(false);
        }
        Assert(condition(), failureMessage);
    }

    private static void Assert(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }

    private static int _displayCounter;

    private sealed class SupervisorHarness : IAsyncDisposable
    {
        private readonly MockCdpServer _mockCdp;
        private readonly ClubdeckCdpAdapter _cdp;
        private readonly HeadlessPlayerController _player;
        private readonly UnifiedWebSocketHub _wsHub;
        private readonly FakePlaybackEngine _engine;
        private readonly string _tempRoot;
        private readonly string? _savedPulseServer;
        private readonly string? _savedDisplay;
        private bool _started;
        private bool _stopped;
        private bool _mockCdpStopped;

        private SupervisorHarness(
            CloudHostOptions options,
            FakeProcessFactory factory,
            ClubdeckCdpAdapter cdp,
            CdpRoomManager roomManager,
            HeadlessPlayerController player,
            UnifiedWebSocketHub wsHub,
            CloudLifecycleSupervisor supervisor,
            MockCdpServer mockCdp,
            FakePlaybackEngine engine,
            string tempRoot,
            string? savedPulseServer,
            string? savedDisplay)
        {
            Options = options;
            Factory = factory;
            _cdp = cdp;
            RoomManager = roomManager;
            _player = player;
            _wsHub = wsHub;
            Supervisor = supervisor;
            _mockCdp = mockCdp;
            _engine = engine;
            _tempRoot = tempRoot;
            _savedPulseServer = savedPulseServer;
            _savedDisplay = savedDisplay;
        }

        public CloudHostOptions Options { get; }
        public FakeProcessFactory Factory { get; }
        public CdpRoomManager RoomManager { get; }
        public CloudLifecycleSupervisor Supervisor { get; }
        public FakePlaybackEngine Engine => _engine;

        public static async Task<SupervisorHarness> CreateAsync(
            bool managePulseAudio = false,
            bool manageXvfb = false,
            bool manageClubdeck = false,
            int maxRestarts = 3,
            int baseDelayMs = 1,
            int maxDelayMs = 1000,
            double backoffMultiplier = 2.0,
            int recoveredStateDelayMs = 5000,
            int readyTimeoutMs = 500,
            string? profileJson = null,
            Func<ClubdeckCdpAdapter, Func<ManagedProcessKind, IManagedProcessHandle, CancellationToken, Task<bool>>>? readinessProbeFactory = null,
            bool useRealRestartDelay = false)
        {
            var tempRoot = Path.Combine(Path.GetTempPath(), "clubdeck-supervisor-recovery-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(tempRoot);

            var savedPulse = Environment.GetEnvironmentVariable("PULSE_SERVER");
            var savedDisplay = Environment.GetEnvironmentVariable("DISPLAY");

            var mockCdp = await MockCdpServer.StartAsync().ConfigureAwait(false);
            mockCdp.EvaluationResponder = _ => new
            {
                readyState = "complete",
                authState = "authenticated",
                detail = "Synthetic authenticated UI",
                hallwayRoomCount = 2,
                inActiveRoom = false,
                rafResponded = true,
                eventLoopLatencyMs = 1.5
            };

            var executable = Path.Combine(tempRoot, "clubdeck");
            await File.WriteAllTextAsync(executable, "#!/bin/sh\nexit 0\n").ConfigureAwait(false);
            var displayNum = 100 + ((Environment.ProcessId * 31 + Interlocked.Increment(ref _displayCounter)) % 800);

            var options = new CloudHostOptions
            {
                BindAddress = "127.0.0.1",
                Port = 0,
                EnableLegacyWsLoopbackPort = false,
                DataRoot = Path.Combine(tempRoot, "data"),
                RuntimeDir = Path.Combine(tempRoot, "runtime"),
                PublicBaseUrl = "http://127.0.0.1",
                AutoStartTelegramBot = false,
                ManagePulseAudio = managePulseAudio,
                ManageXvfb = manageXvfb,
                ManageClubdeck = manageClubdeck,
                XvfbDisplay = ":" + displayNum,
                ClubdeckExecutablePath = executable,
                CdpPort = mockCdp.Port,
                PreferredAudioSinkName = "clubdeck_player",
                RoomPollInterval = TimeSpan.FromSeconds(30),
                ManagedProcessMaxRestarts = maxRestarts,
                ManagedProcessRestartBaseDelay = TimeSpan.FromMilliseconds(baseDelayMs),
                ManagedProcessRestartMaxDelay = TimeSpan.FromMilliseconds(maxDelayMs),
                ManagedProcessRestartBackoffMultiplier = backoffMultiplier,
                ManagedProcessRecoveredStateDuration = TimeSpan.FromMilliseconds(recoveredStateDelayMs),
                ManagedProcessPulseAudioReadyTimeout = TimeSpan.FromMilliseconds(readyTimeoutMs),
                ManagedProcessXvfbReadyTimeout = TimeSpan.FromMilliseconds(readyTimeoutMs),
                ManagedProcessClubdeckReadyTimeout = TimeSpan.FromMilliseconds(readyTimeoutMs)
            };

            if (profileJson is not null)
            {
                Directory.CreateDirectory(options.ClubdeckProfileDir);
                var profilePath = Path.Combine(options.ClubdeckProfileDir, "profile.json");
                await File.WriteAllTextAsync(profilePath, profileJson).ConfigureAwait(false);
                if (OperatingSystem.IsLinux())
                {
                    File.SetUnixFileMode(profilePath, UnixFileMode.UserRead | UnixFileMode.UserWrite);
                    File.SetUnixFileMode(options.ClubdeckProfileDir,
                        UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
                }
            }

            var cdp = new ClubdeckCdpAdapter(new CdpAdapterOptions
            {
                Host = "127.0.0.1",
                Port = mockCdp.Port,
                RequireLoopback = true
            });
            var roomManager = new CdpRoomManager(cdp, enableWriteOperations: false);
            var engine = new FakePlaybackEngine();
            var player = new HeadlessPlayerController(options, roomManager, engine, cdpAdapter: cdp, deferDefaultEngineInit: true);
            var wsHub = new UnifiedWebSocketHub("supervisor-test-token-not-real");
            var factory = new FakeProcessFactory();
            var recordedDelays = new List<TimeSpan>();
            Func<TimeSpan, CancellationToken, Task> restartDelay = async (delay, ct) =>
            {
                lock (recordedDelays) recordedDelays.Add(delay);
                if (useRealRestartDelay && delay > TimeSpan.Zero)
                    await Task.Delay(delay, ct).ConfigureAwait(false);
            };
            var readinessProbe = readinessProbeFactory?.Invoke(cdp) ??
                ((_, _, _) => Task.FromResult(true));
            var supervisor = new CloudLifecycleSupervisor(
                options,
                cdp,
                roomManager,
                player,
                wsHub,
                processFactory: factory,
                readinessProbe: readinessProbe,
                restartDelayAsync: restartDelay);

            var harness = new SupervisorHarness(
                options, factory, cdp, roomManager, player, wsHub, supervisor, mockCdp, engine, tempRoot, savedPulse, savedDisplay);
            harness.AttachDelays(recordedDelays);
            return harness;
        }

        private List<TimeSpan>? _delaysRef;

        private void AttachDelays(List<TimeSpan> delays) => _delaysRef = delays;

        public async Task StartAsync()
        {
            await Supervisor.StartAsync(CancellationToken.None).ConfigureAwait(false);
            _started = true;
        }

        public async Task StopAsync()
        {
            if (_stopped) return;
            await Supervisor.StopAsync(CancellationToken.None).ConfigureAwait(false);
            _stopped = true;
        }

        public async Task StopMockCdpAsync()
        {
            if (_mockCdpStopped) return;
            _mockCdpStopped = true;
            await _mockCdp.DisposeAsync().ConfigureAwait(false);
        }

        public async Task<CloudHealthSnapshot> WaitForHealthAsync(
            Func<CloudHealthSnapshot, bool> predicate,
            string failureMessage,
            int timeoutMs = 5000)
        {
            var deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);
            CloudHealthSnapshot? last = null;
            while (DateTime.UtcNow < deadline)
            {
                last = await Supervisor.GetHealthSnapshotAsync().ConfigureAwait(false);
                if (predicate(last)) return last;
                await Task.Delay(20).ConfigureAwait(false);
            }
            last = await Supervisor.GetHealthSnapshotAsync().ConfigureAwait(false);
            if (predicate(last)) return last;
            throw new InvalidOperationException(
                $"{failureMessage} Last health: status={last.Status}, recovery={last.RecoveryState}, " +
                $"pa={last.PulseAudioRestartCount}/{last.PulseAudioRecoveryState}, " +
                $"xvfb={last.XvfbRestartCount}/{last.XvfbRecoveryState}, " +
                $"club={last.ClubdeckRestartCount}/{last.ClubdeckRecoveryState}, " +
                $"totalRestarts={last.TotalProcessRestarts}");
        }

        public IReadOnlyList<TimeSpan> GetRecordedRestartDelays()
        {
            if (_delaysRef is null) return Array.Empty<TimeSpan>();
            lock (_delaysRef) return _delaysRef.ToArray();
        }

        public async ValueTask DisposeAsync()
        {
            try
            {
                if (_started && !_stopped)
                {
                    try { await Supervisor.StopAsync(CancellationToken.None).ConfigureAwait(false); } catch { }
                }
                _stopped = true;
                try { await Supervisor.DisposeAsync().ConfigureAwait(false); } catch { }
                try { await _wsHub.DisposeAsync().ConfigureAwait(false); } catch { }
                try { await _player.DisposeAsync().ConfigureAwait(false); } catch { }
                _engine.Dispose();
                try { await _cdp.DisposeAsync().ConfigureAwait(false); } catch { }
                if (!_mockCdpStopped)
                {
                    try { await _mockCdp.DisposeAsync().ConfigureAwait(false); } catch { }
                }
            }
            finally
            {
                Environment.SetEnvironmentVariable("PULSE_SERVER", _savedPulseServer);
                Environment.SetEnvironmentVariable("DISPLAY", _savedDisplay);
                try { if (Directory.Exists(_tempRoot)) Directory.Delete(_tempRoot, recursive: true); } catch { }
            }
        }
    }

    private sealed class FakeProcessFactory : IManagedProcessFactory
    {
        private readonly object _sync = new();
        private readonly List<FakeManagedProcessHandle> _handles = new();
        private readonly Dictionary<ManagedProcessKind, List<ProcessStartInfo>> _startInfos = new();
        private int _nextPid = 3_000_000;

        public Action<string>? EventSink { get; set; }

        public IReadOnlyList<FakeManagedProcessHandle> All
        {
            get { lock (_sync) return _handles.ToArray(); }
        }

        public IManagedProcessHandle Start(ProcessStartInfo startInfo, string label, Action<string> log)
        {
            var kind = label switch
            {
                "PulseAudio" => ManagedProcessKind.PulseAudio,
                "Xvfb" => ManagedProcessKind.Xvfb,
                "Clubdeck" => ManagedProcessKind.Clubdeck,
                _ => throw new InvalidOperationException($"Unexpected managed process label: {label}")
            };

            lock (_sync)
            {
                var handle = new FakeManagedProcessHandle(++_nextPid, kind, e => EventSink?.Invoke(e));
                _handles.Add(handle);
                if (!_startInfos.TryGetValue(kind, out var infos))
                {
                    infos = new List<ProcessStartInfo>();
                    _startInfos[kind] = infos;
                }
                infos.Add(startInfo);
                EventSink?.Invoke($"start:{kind}:{handle.Id}");
                return handle;
            }
        }

        public int Count(ManagedProcessKind kind)
        {
            lock (_sync) return _handles.Count(h => h.Kind == kind);
        }

        public FakeManagedProcessHandle Latest(ManagedProcessKind kind)
        {
            lock (_sync) return _handles.Last(h => h.Kind == kind);
        }

        public IReadOnlyList<ProcessStartInfo> StartInfos(ManagedProcessKind kind)
        {
            lock (_sync)
                return _startInfos.TryGetValue(kind, out var infos)
                    ? infos.ToArray()
                    : Array.Empty<ProcessStartInfo>();
        }
    }

    private sealed class FakeManagedProcessHandle : IManagedProcessHandle
    {
        private readonly TaskCompletionSource<bool> _exit = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly Action<string> _eventSink;
        private int _exited;
        private int _exitCode;
        private int _disposed;
        private int _terminateCalls;
        private int _descendants;
        private int _refuseTermination;

        public FakeManagedProcessHandle(int id, ManagedProcessKind kind, Action<string> eventSink)
        {
            Id = id;
            Kind = kind;
            _eventSink = eventSink;
        }

        public int Id { get; }
        public ManagedProcessKind Kind { get; }
        public bool HasExited => Volatile.Read(ref _exited) != 0;
        public int ExitCode => Volatile.Read(ref _exitCode);
        public bool Disposed => Volatile.Read(ref _disposed) != 0;
        public int TerminateCalls => Volatile.Read(ref _terminateCalls);
        public bool DescendantsAlive => Volatile.Read(ref _descendants) > 0;

        public bool RefuseTermination
        {
            get => Volatile.Read(ref _refuseTermination) != 0;
            set => Volatile.Write(ref _refuseTermination, value ? 1 : 0);
        }

        public void AddDescendant(int count) => Interlocked.Add(ref _descendants, Math.Max(0, count));

        public void SimulateExit(int exitCode)
        {
            Interlocked.Exchange(ref _exitCode, exitCode);
            if (Interlocked.Exchange(ref _exited, 1) == 0)
                _exit.TrySetResult(true);
        }

        public async Task<bool> TerminateTreeAsync(TimeSpan gracePeriod, CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref _terminateCalls);
            _eventSink($"terminate:{Kind}:{Id}");
            await Task.Yield();
            if (RefuseTermination) return false;
            Volatile.Write(ref _descendants, 0);
            SimulateExit(137);
            return true;
        }

        public Task WaitForExitAsync(CancellationToken cancellationToken = default) =>
            _exit.Task.WaitAsync(cancellationToken);

        public void Dispose() => Interlocked.Exchange(ref _disposed, 1);
    }

    private sealed class FakePlaybackEngine : IMediaPlaybackEngine
    {
        private readonly object _sync = new();
        private readonly List<bool> _deviceEnumPulseReady = new();

        public string EngineName => "Fake-Engine";
        public bool IsHealthy => true;
        public bool IsPlaying { get; private set; }
        public bool IsMuted { get; set; }
        public int Volume { get; set; } = 100;
        public float Position { get; set; }
        public long LengthMs => 0;
        public string? SelectedOutputDeviceId { get; private set; } = "clubdeck_player";
        public Func<bool>? IsPulseReady { get; set; }
        public int ResetOutputCalls { get; private set; }
        public int SetOutputDeviceCalls { get; private set; }
        public int StopCalls { get; private set; }
        public int ReinitializeCalls { get; private set; }

        public IReadOnlyList<bool> DeviceEnumPulseReady
        {
            get { lock (_sync) return _deviceEnumPulseReady.ToArray(); }
        }

        public event EventHandler? PlaybackEnded { add { } remove { } }
        public event EventHandler<string>? PlaybackFailed { add { } remove { } }
        public event EventHandler? PlaybackStateChanged { add { } remove { } }

        public IReadOnlyList<AudioOutputDeviceOption> GetOutputDevices()
        {
            lock (_sync) _deviceEnumPulseReady.Add(IsPulseReady?.Invoke() ?? true);
            return new[] { new AudioOutputDeviceOption("ClubdeckPlayer", "clubdeck_player") };
        }

        public void SetOutputDevice(string deviceIdentifier)
        {
            lock (_sync)
            {
                SelectedOutputDeviceId = deviceIdentifier;
                SetOutputDeviceCalls++;
            }
        }

        public void ResetAudioOutputSelection()
        {
            lock (_sync)
            {
                SelectedOutputDeviceId = null;
                ResetOutputCalls++;
                ReinitializeCalls++;
            }
        }

        public void PlayFile(string path) => IsPlaying = true;
        public void PlayStream(string streamUrl) => IsPlaying = true;
        public void Play() => IsPlaying = true;
        public void Pause() => IsPlaying = false;
        public void Stop()
        {
            lock (_sync)
            {
                IsPlaying = false;
                StopCalls++;
            }
        }

        public void Dispose() { }
    }
}
