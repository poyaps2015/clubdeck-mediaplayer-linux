namespace ClubdeckMediaPlayer.Services;

/// <summary>
/// The v6 eligibility rules for a Clubhouse Ping notification, kept as a pure function so the
/// 180-second window, stale suppression and activity-id deduplication can be regression-tested
/// without Clubdeck. The monitor calls this exact function; there is no second copy of the rules.
/// </summary>
public static class PingEligibility
{
    /// <summary>Maximum age of a Ping that may still trigger automation.</summary>
    public const int MaxAgeSeconds = 180;

    /// <summary>
    /// Decides whether one notification row may start a room workflow.
    /// A row is stale when the page marks it stale or its authoritative timestamp is older than
    /// <see cref="MaxAgeSeconds"/>. A handled activity id is never eligible again.
    /// </summary>
    public static PingEligibilityResult Evaluate(
        bool active,
        int? ageSeconds,
        bool pageMarkedStale,
        bool nameValid,
        bool allowlisted,
        bool alreadyHandled,
        bool workflowBusy)
    {
        var stale = pageMarkedStale || (ageSeconds is int age && age > MaxAgeSeconds);
        var eligible = active && !stale && nameValid && allowlisted && !workflowBusy && !alreadyHandled;

        var reason =
            !active ? "notification is not marked happening now"
            : stale ? "notification timestamp is stale"
            : !nameValid ? "sender display name unavailable"
            : !allowlisted ? "sender is not on the allowlist"
            : alreadyHandled ? "already handled in an earlier session"
            : workflowBusy ? "another room workflow is active"
            : "eligible";

        return new PingEligibilityResult(eligible, stale, reason);
    }
}

public readonly record struct PingEligibilityResult(bool Eligible, bool Stale, string Reason);
