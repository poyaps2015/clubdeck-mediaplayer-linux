namespace ClubdeckMediaPlayer.Services;

/// <summary>
/// The Stage access strategies a Clubdeck room can require. The enum deliberately has a
/// distinct ambiguous value: when the room UI cannot prove one strategy, the workflow must
/// stop instead of guessing.
/// </summary>
public enum StageAccessMode
{
    OpenStage,
    DirectMic,
    RequestToJoin,
    InviteOnlyOrRestricted,
    AlreadyOnStage,
    AmbiguousOrUnknown
}

/// <summary>How firmly a visible microphone control is identified as a Stage-entry control.</summary>
public enum MicrophoneEvidence
{
    /// <summary>No microphone control was found, or several disagreed.</summary>
    None,

    /// <summary>An ordinary mute/unmute control. It is NOT proof of direct Stage entry.</summary>
    Generic,

    /// <summary>The control's own accessible label explicitly says it enters/joins the Stage.</summary>
    StageEntry
}

/// <summary>
/// The observable evidence read from the room page. This mirrors exactly what the injected
/// DOM script reports, and nothing more, so classification cannot invent evidence.
/// </summary>
public sealed record RoomStageSignals(
    bool InRoom,
    bool OnStage,
    bool RequestPending,
    bool RaiseHandAvailable,
    bool OpenStageAvailable,
    bool InviteOnlyLabelVisible,
    int UnmuteControlCount,
    int MuteControlCount,
    MicrophoneEvidence MicrophoneEvidence);

/// <summary>The chosen strategy plus a human-readable justification for the report/status.</summary>
public sealed record StageAccessDecision(StageAccessMode Mode, string Reason);

/// <summary>
/// Conservative, side-effect-free Stage access classification.
///
/// Rules, in order:
/// 1. Already on Stage wins (there is nothing to enter).
/// 2. After that, a confirmed in-room view is required; otherwise the result is ambiguous.
/// 3. Open Stage combined with a contradictory signal (Raise Hand, or an explicit Invite Only
///    label) is a conflict and stops the workflow.
/// 4. Open Stage and Hand Raise keep their existing, unchanged priority. An Invite Only note
///    deliberately does NOT suppress Hand Raise, because that was the existing behavior.
/// 5. An explicit Invite Only label always prevents DirectMic.
/// 6. DirectMic requires exactly one microphone control whose own label proves Stage entry.
///    A generic mute/unmute control is reported as ambiguous, never clicked.
/// 7. Everything else is ambiguous and must not click anything.
/// </summary>
public static class StageAccessClassifier
{
    public static StageAccessDecision Classify(RoomStageSignals signals)
    {
        ArgumentNullException.ThrowIfNull(signals);

        if (signals.OnStage)
            return new(StageAccessMode.AlreadyOnStage, "the room already exposes a confirmed on-Stage state");

        if (!signals.InRoom)
            return new(StageAccessMode.AmbiguousOrUnknown, "no confirmed in-room view was detected, so no Stage control was touched");

        if (signals.OpenStageAvailable && signals.RaiseHandAvailable)
            return new(StageAccessMode.AmbiguousOrUnknown,
                "an Open Stage control and a Raise Hand control are both visible; nothing was clicked");

        if (signals.OpenStageAvailable && signals.InviteOnlyLabelVisible)
            return new(StageAccessMode.AmbiguousOrUnknown,
                "an explicit Invite Only label conflicts with a visible Open Stage control; nothing was clicked");

        // Existing Open Stage behavior is preserved.
        if (signals.OpenStageAvailable)
            return new(StageAccessMode.OpenStage, "an Open Stage control is visible");

        // Existing Hand Raise / Request to Join behavior is preserved, including rooms that
        // display an Invite Only note but still expose a request control.
        if (signals.RaiseHandAvailable)
            return new(StageAccessMode.RequestToJoin, "a Raise Hand / Request to Join control is visible");

        if (signals.RequestPending)
            return new(StageAccessMode.RequestToJoin, "a Stage request is already pending");

        // Invite Only is a hard restriction and always beats DirectMic eligibility.
        if (signals.InviteOnlyLabelVisible)
            return new(StageAccessMode.InviteOnlyOrRestricted,
                "an explicit Invite Only label is visible; direct microphone entry is not permitted");

        if (signals.UnmuteControlCount > 1)
            return new(StageAccessMode.AmbiguousOrUnknown,
                $"more than one microphone control is visible ({signals.UnmuteControlCount}); nothing was clicked");

        if (signals.UnmuteControlCount == 1)
        {
            if (signals.MicrophoneEvidence == MicrophoneEvidence.StageEntry)
                return new(StageAccessMode.DirectMic,
                    "exactly one microphone control proves direct Stage entry, and no Hand Raise control is visible");

            return new(StageAccessMode.AmbiguousOrUnknown,
                "the only microphone control is an ordinary mute/unmute control; a generic microphone icon is not proof of direct Stage entry");
        }

        if (signals.MuteControlCount > 0)
            return new(StageAccessMode.AmbiguousOrUnknown,
                "a mute control is visible but the room is not on Stage; the UI is contradictory, so nothing was clicked");

        return new(StageAccessMode.AmbiguousOrUnknown,
            "no Open Stage, Hand Raise, or positively identified direct-microphone control was found");
    }
}

/// <summary>
/// Ensures a direct-microphone click can happen at most once per workflow run, even if a
/// retry loop or a duplicated probe asks again. Thread-safe.
/// </summary>
public sealed class StageAccessAttemptGuard
{
    private int _directMicClicks;

    public int DirectMicClicks => Volatile.Read(ref _directMicClicks);

    /// <summary>Returns true only for the first caller; every later call is refused.</summary>
    public bool TryClaimDirectMicClick()
    {
        if (Interlocked.Increment(ref _directMicClicks) == 1) return true;
        // The losing caller must not leave the counter inflated for diagnostics.
        Interlocked.Decrement(ref _directMicClicks);
        return false;
    }
}

/// <summary>A single independent observation of Stage membership and microphone state.</summary>
public readonly record struct StageSnapshot(bool OnStage, bool MicrophoneOpen);

/// <summary>Outcome of the post-click verification. <see cref="StageConfirmed"/> and
/// <see cref="MicrophoneConfirmed"/> are independent facts, never inferred from the click.</summary>
public sealed record DirectMicVerification(bool StageConfirmed, bool MicrophoneConfirmed, int Probes, string Detail);

/// <summary>
/// Verifies a direct-microphone entry after the single click. It never clicks again: it only
/// observes. Attempts are bounded by a count (not wall-clock) so the result is deterministic.
/// </summary>
public static class DirectMicVerifier
{
    public static async Task<DirectMicVerification> VerifyAsync(
        Func<CancellationToken, Task<StageSnapshot>> probe,
        int maxAttempts,
        Func<CancellationToken, Task>? delay,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(probe);
        if (maxAttempts < 1) throw new ArgumentOutOfRangeException(nameof(maxAttempts));

        var stageConfirmed = false;
        var probes = 0;
        for (var attempt = 0; attempt < maxAttempts; attempt++)
        {
            ct.ThrowIfCancellationRequested();
            var snapshot = await probe(ct);
            probes++;
            if (snapshot.OnStage) stageConfirmed = true;
            if (stageConfirmed && snapshot.MicrophoneOpen)
                return new(true, true, probes, "Stage membership and microphone state were independently confirmed.");

            if (attempt + 1 < maxAttempts && delay is not null)
                await delay(ct);
        }

        return stageConfirmed
            ? new(true, false, probes, "Stage membership was confirmed, but the microphone did not report an open state.")
            : new(false, false, probes, "Stage membership was not confirmed after the single microphone click.");
    }
}
