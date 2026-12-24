using Clubdeck.Linux.Core.Rooms.Models;

namespace Clubdeck.Linux.Core.Rooms;

/// <summary>
/// Conservative, side-effect-free Stage access classifier for Clubdeck Linux Core.
/// Preserves the verified v0.9.4 StageAccessClassifier decision rules without UI dependencies.
/// </summary>
public static class RoomStageClassifier
{
    public static RoomStageDecision Classify(RoomStageSignals signals)
    {
        ArgumentNullException.ThrowIfNull(signals);

        if (signals.OnStage)
            return new(RoomStageAccessMode.AlreadyOnStage, "Confirmed on-Stage state is active.");

        if (!signals.InRoom)
            return new(RoomStageAccessMode.AmbiguousOrUnknown, "No confirmed in-room view is active.");

        if (signals.OpenStageAvailable && signals.RaiseHandAvailable)
            return new(RoomStageAccessMode.AmbiguousOrUnknown, "Conflicting Open Stage and Raise Hand controls are both visible.");

        if (signals.OpenStageAvailable && signals.InviteOnlyLabelVisible)
            return new(RoomStageAccessMode.AmbiguousOrUnknown, "Explicit Invite Only label conflicts with visible Open Stage control.");

        if (signals.OpenStageAvailable)
            return new(RoomStageAccessMode.OpenStage, "Open Stage control is visible.");

        if (signals.RaiseHandAvailable)
            return new(RoomStageAccessMode.RequestToJoin, "Raise Hand / Request to Join control is visible.");

        if (signals.RequestPending)
            return new(RoomStageAccessMode.RequestToJoin, "Stage request / hand-raise is already pending.");

        if (signals.InviteOnlyLabelVisible)
            return new(RoomStageAccessMode.InviteOnlyOrRestricted, "Explicit Invite Only restriction label is visible.");

        if (signals.UnmuteControlCount > 1)
            return new(RoomStageAccessMode.AmbiguousOrUnknown, $"Multiple unmute controls ({signals.UnmuteControlCount}) are visible.");

        if (signals.UnmuteControlCount == 1)
        {
            return signals.MicrophoneEvidence == RoomMicrophoneEvidence.StageEntry
                ? new(RoomStageAccessMode.DirectMic, "Single microphone control explicitly proves direct Stage entry.")
                : new(RoomStageAccessMode.AmbiguousOrUnknown, "Generic mute/unmute control is not proof of direct Stage entry.");
        }

        if (signals.MuteControlCount > 0)
            return new(RoomStageAccessMode.AmbiguousOrUnknown, "Mute control is visible without confirmed on-Stage state.");

        return new(RoomStageAccessMode.AmbiguousOrUnknown, "No unambiguous Stage entry control was detected.");
    }
}
