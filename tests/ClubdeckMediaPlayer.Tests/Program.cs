using ClubdeckMediaPlayer.Services;

namespace ClubdeckMediaPlayer.Tests;

/// <summary>
/// Self-contained regression test runner. It intentionally has no NuGet test-framework dependency
/// so it can run on this machine offline. Every test exercises the real production types in
/// ClubdeckMediaPlayer.Services/Models, not a copy.
/// Exit code 0 = all passed, 1 = at least one failure.
/// </summary>
internal static partial class Program
{
    private static int _passed;
    private static int _failed;

    private static async Task<int> Main()
    {
        Console.WriteLine("Clubdeck Media Player — regression + media playback suite");
        Console.WriteLine("Target: " + typeof(StageAccessClassifier).Assembly.GetName().Version);
        Console.WriteLine(new string('-', 78));

        // ---------- Open Stage regression (existing behavior unchanged) ----------
        await Test("REGRESSION OpenStage: Open Stage control -> OpenStage", () =>
        {
            var decision = StageAccessClassifier.Classify(Signals(openStage: true));
            Equal(StageAccessMode.OpenStage, decision.Mode);
            return Task.CompletedTask;
        });

        await Test("REGRESSION OpenStage: already on Stage -> AlreadyOnStage", () =>
        {
            var decision = StageAccessClassifier.Classify(Signals(onStage: true));
            Equal(StageAccessMode.AlreadyOnStage, decision.Mode);
            return Task.CompletedTask;
        });

        // ---------- Hand Raise regression (existing behavior unchanged) ----------
        await Test("REGRESSION HandRaise: Raise Hand control -> RequestToJoin", () =>
        {
            var decision = StageAccessClassifier.Classify(Signals(raiseHand: true));
            Equal(StageAccessMode.RequestToJoin, decision.Mode);
            return Task.CompletedTask;
        });

        await Test("REGRESSION HandRaise: pending request -> RequestToJoin", () =>
        {
            var decision = StageAccessClassifier.Classify(Signals(requestPending: true));
            Equal(StageAccessMode.RequestToJoin, decision.Mode);
            return Task.CompletedTask;
        });

        await Test("REGRESSION HandRaise: Raise Hand still wins over an Invite Only note", () =>
        {
            var decision = StageAccessClassifier.Classify(Signals(raiseHand: true, inviteOnly: true));
            Equal(StageAccessMode.RequestToJoin, decision.Mode);
            return Task.CompletedTask;
        });

        await Test("REGRESSION HandRaise: Raise Hand wins even when a mic is visible", () =>
        {
            var decision = StageAccessClassifier.Classify(Signals(raiseHand: true, unmute: 1, mic: MicrophoneEvidence.StageEntry));
            Equal(StageAccessMode.RequestToJoin, decision.Mode);
            return Task.CompletedTask;
        });

        // ---------- DirectMic success ----------
        await Test("V7 DirectMic: one positively identified mic control, no Hand Raise -> DirectMic", () =>
        {
            var decision = StageAccessClassifier.Classify(Signals(unmute: 1, mic: MicrophoneEvidence.StageEntry));
            Equal(StageAccessMode.DirectMic, decision.Mode);
            Contains("direct Stage entry", decision.Reason);
            return Task.CompletedTask;
        });

        // ---------- DirectMic safety ----------
        await Test("V7 DirectMic: explicit Invite Only + missing Hand Raise + mic -> NOT DirectMic", () =>
        {
            var decision = StageAccessClassifier.Classify(Signals(inviteOnly: true, unmute: 1, mic: MicrophoneEvidence.StageEntry));
            Equal(StageAccessMode.InviteOnlyOrRestricted, decision.Mode);
            return Task.CompletedTask;
        });

        await Test("V7 DirectMic: Invite Only with no mic and no Hand Raise -> InviteOnlyOrRestricted", () =>
        {
            var decision = StageAccessClassifier.Classify(Signals(inviteOnly: true));
            Equal(StageAccessMode.InviteOnlyOrRestricted, decision.Mode);
            return Task.CompletedTask;
        });

        await Test("V7 DirectMic: generic mute/unmute only -> Ambiguous (not proof of Stage entry)", () =>
        {
            var decision = StageAccessClassifier.Classify(Signals(unmute: 1, mic: MicrophoneEvidence.Generic));
            Equal(StageAccessMode.AmbiguousOrUnknown, decision.Mode);
            Contains("not proof", decision.Reason);
            return Task.CompletedTask;
        });

        await Test("V7 DirectMic: multiple microphone controls -> Ambiguous, nothing clicked", () =>
        {
            var decision = StageAccessClassifier.Classify(Signals(unmute: 2, mic: MicrophoneEvidence.StageEntry));
            Equal(StageAccessMode.AmbiguousOrUnknown, decision.Mode);
            Contains("more than one microphone", decision.Reason);
            return Task.CompletedTask;
        });

        await Test("V7 DirectMic: mute control while not on Stage -> Ambiguous (contradictory UI)", () =>
        {
            var decision = StageAccessClassifier.Classify(Signals(mute: 1));
            Equal(StageAccessMode.AmbiguousOrUnknown, decision.Mode);
            return Task.CompletedTask;
        });

        // ---------- Ambiguous / conflicting signals ----------
        await Test("V7 Ambiguous: no recognizable control -> Ambiguous, nothing clicked", () =>
        {
            var decision = StageAccessClassifier.Classify(Signals());
            Equal(StageAccessMode.AmbiguousOrUnknown, decision.Mode);
            Contains("no Open Stage", decision.Reason);
            return Task.CompletedTask;
        });

        await Test("V7 Ambiguous: room not entered -> Ambiguous, no Join Request", () =>
        {
            var decision = StageAccessClassifier.Classify(Signals(inRoom: false, openStage: true, raiseHand: true));
            Equal(StageAccessMode.AmbiguousOrUnknown, decision.Mode);
            Contains("in-room", decision.Reason);
            return Task.CompletedTask;
        });

        await Test("V7 Conflict: Invite Only + Open Stage -> Ambiguous stop", () =>
        {
            var decision = StageAccessClassifier.Classify(Signals(inviteOnly: true, openStage: true));
            Equal(StageAccessMode.AmbiguousOrUnknown, decision.Mode);
            Contains("conflicts", decision.Reason);
            return Task.CompletedTask;
        });

        await Test("V7 Conflict: Open Stage + Raise Hand -> Ambiguous stop", () =>
        {
            var decision = StageAccessClassifier.Classify(Signals(openStage: true, raiseHand: true));
            Equal(StageAccessMode.AmbiguousOrUnknown, decision.Mode);
            return Task.CompletedTask;
        });

        await Test("V7 Conflict: already on Stage ignores Invite Only (nothing to enter)", () =>
        {
            var decision = StageAccessClassifier.Classify(Signals(onStage: true, inviteOnly: true));
            Equal(StageAccessMode.AlreadyOnStage, decision.Mode);
            return Task.CompletedTask;
        });

        // ---------- Duplicate-click prevention ----------
        await Test("V7 Duplicate click: guard allows exactly one direct-mic click per workflow", () =>
        {
            var guard = new StageAccessAttemptGuard();
            True(guard.TryClaimDirectMicClick(), "first click must be allowed");
            False(guard.TryClaimDirectMicClick(), "second click must be refused");
            False(guard.TryClaimDirectMicClick(), "third click must be refused");
            Equal(1, guard.DirectMicClicks);
            return Task.CompletedTask;
        });

        await Test("V7 Duplicate click: refused click is not counted as an attempt", () =>
        {
            var guard = new StageAccessAttemptGuard();
            True(guard.TryClaimDirectMicClick(), "first click must be allowed");
            for (var i = 0; i < 5; i++) False(guard.TryClaimDirectMicClick(), "retry must be refused");
            Equal(1, guard.DirectMicClicks);
            return Task.CompletedTask;
        });

        // ---------- Stage membership + microphone verification ----------
        await Test("V7 Verify: Stage appears then mic opens -> both confirmed independently", async () =>
        {
            var snapshots = new Queue<StageSnapshot>(new[]
            {
                new StageSnapshot(false, false),
                new StageSnapshot(true, false),
                new StageSnapshot(true, true)
            });
            var result = await DirectMicVerifier.VerifyAsync(_ => Task.FromResult(snapshots.Dequeue()), 5, null, default);
            True(result.StageConfirmed, "stage must be confirmed");
            True(result.MicrophoneConfirmed, "microphone must be confirmed");
            Equal(3, result.Probes);
        });

        await Test("V7 Verify: Stage never appears -> failure, no further clicks", async () =>
        {
            var probes = 0;
            var result = await DirectMicVerifier.VerifyAsync(_ =>
            {
                probes++;
                return Task.FromResult(new StageSnapshot(false, false));
            }, 3, null, default);
            False(result.StageConfirmed, "stage must not be confirmed");
            False(result.MicrophoneConfirmed, "microphone must not be confirmed");
            Equal(3, probes);
            Equal(3, result.Probes);
            Contains("not confirmed", result.Detail);
        });

        await Test("V7 Verify: Stage confirmed but mic stays closed -> mic reported unverified", async () =>
        {
            var result = await DirectMicVerifier.VerifyAsync(
                _ => Task.FromResult(new StageSnapshot(true, false)), 4, null, default);
            True(result.StageConfirmed, "stage must be confirmed");
            False(result.MicrophoneConfirmed, "microphone must remain unverified");
            Equal(4, result.Probes);
            Contains("microphone", result.Detail);
        });

        await Test("V7 Verify: verification is bounded by attempts, never loops forever", async () =>
        {
            var probes = 0;
            var result = await DirectMicVerifier.VerifyAsync(_ =>
            {
                probes++;
                return Task.FromResult(new StageSnapshot(false, false));
            }, 12, null, default);
            Equal(12, probes);
            False(result.StageConfirmed, "stage must not be confirmed");
        });

        // ---------- v6 Ping protections: 180 s window, stale suppression, dedupe ----------
        await Test("V6 Ping: fresh active allowlisted Ping is eligible", () =>
        {
            var r = PingEligibility.Evaluate(true, 5, false, true, true, false, false);
            True(r.Eligible, "fresh Ping must be eligible");
            False(r.Stale, "fresh Ping must not be stale");
            Equal("eligible", r.Reason);
            return Task.CompletedTask;
        });

        await Test("V6 Ping: Ping older than 180 s is stale and never eligible", () =>
        {
            var r = PingEligibility.Evaluate(true, 181, false, true, true, false, false);
            False(r.Eligible, "old Ping must not be eligible");
            True(r.Stale, "old Ping must be stale");
            Contains("stale", r.Reason);
            return Task.CompletedTask;
        });

        await Test("V6 Ping: exactly 180 s is still inside the window", () =>
        {
            var r = PingEligibility.Evaluate(true, 180, false, true, true, false, false);
            True(r.Eligible, "180 s must still be eligible");
            False(r.Stale, "180 s is not stale");
            return Task.CompletedTask;
        });

        await Test("V6 Ping: page-marked stale is rejected even with a fresh timestamp", () =>
        {
            var r = PingEligibility.Evaluate(true, 1, true, true, true, false, false);
            False(r.Eligible, "page-marked stale must not be eligible");
            True(r.Stale, "must report stale");
            return Task.CompletedTask;
        });

        await Test("V6 Ping: already-handled activity id is never eligible again", () =>
        {
            var r = PingEligibility.Evaluate(true, 5, false, true, true, true, false);
            False(r.Eligible, "handled Ping must not be eligible");
            Contains("already handled", r.Reason);
            return Task.CompletedTask;
        });

        await Test("V6 Ping: not-allowlisted sender is rejected", () =>
        {
            var r = PingEligibility.Evaluate(true, 5, false, true, false, false, false);
            False(r.Eligible, "non-allowlisted sender must not be eligible");
            Contains("allowlist", r.Reason);
            return Task.CompletedTask;
        });

        await Test("V6 Ping: busy workflow blocks a second Ping", () =>
        {
            var r = PingEligibility.Evaluate(true, 5, false, true, true, false, true);
            False(r.Eligible, "busy workflow must block");
            Contains("another room workflow", r.Reason);
            return Task.CompletedTask;
        });

        await Test("V6 Ping: missed / not-happening-now row is rejected", () =>
        {
            var r = PingEligibility.Evaluate(false, 5, false, true, true, false, false);
            False(r.Eligible, "inactive row must not be eligible");
            Contains("happening now", r.Reason);
            return Task.CompletedTask;
        });

        // ---------- Media format catalog, advance guard, and real LibVLC playback ----------
        Console.WriteLine();
        Console.WriteLine("Media formats, playback guard and LibVLC playback");
        await RunMediaTests();

        Console.WriteLine();
        Console.WriteLine("Main window UI smoke tests");
        await RunUiSmokeTests();

        Console.WriteLine(new string('-', 78));
        Console.WriteLine($"Passed: {_passed}   Failed: {_failed}");
        return _failed == 0 ? 0 : 1;
    }

    private static RoomStageSignals Signals(
        bool inRoom = true,
        bool onStage = false,
        bool requestPending = false,
        bool raiseHand = false,
        bool openStage = false,
        bool inviteOnly = false,
        int unmute = 0,
        int mute = 0,
        MicrophoneEvidence mic = MicrophoneEvidence.None)
        => new(inRoom, onStage, requestPending, raiseHand, openStage, inviteOnly, unmute, mute, mic);

    private static async Task Test(string name, Func<Task> body)
    {
        try
        {
            // A stalled LibVLC call must fail the test instead of blocking the whole run.
            var work = body();
            if (await Task.WhenAny(work, Task.Delay(TimeSpan.FromSeconds(60))) != work)
                throw new TimeoutException("test did not finish within 60 s");

            await work;
            _passed++;
            Console.WriteLine("PASS  " + name);
        }
        catch (Exception ex)
        {
            _failed++;
            Console.WriteLine("FAIL  " + name);
            Console.WriteLine("      " + ex.GetType().Name + ": " + ex.Message);
        }
    }

    private static void Equal<T>(T expected, T actual)
    {
        if (!EqualityComparer<T>.Default.Equals(expected, actual))
            throw new InvalidOperationException($"expected {expected}, got {actual}");
    }

    private static void True(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }

    private static void False(bool condition, string message) => True(!condition, message);

    private static void Contains(string expected, string actual)
    {
        if (!(actual ?? "").Contains(expected, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException($"expected text containing \"{expected}\", got \"{actual}\"");
    }
}
