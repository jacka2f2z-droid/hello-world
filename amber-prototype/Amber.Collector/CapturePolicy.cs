using System;

namespace Amber.Collector;

// This policy is shared by the Windows collector and the portable offline test harness.
// It evaluates already-observed control snapshots; it cannot make OS reads atomic.
internal sealed record ControlSnapshot(string Session, int ProcessId, long WindowHandle,
    string Title, string Status, bool Paused, long? ControlEpoch);

internal sealed record CaptureDecision(bool Allowed, string Reason, bool StopRun);

internal sealed record RunTermination(string EndReason, string Detail, string? Failure);

// A worker stopping is not necessarily a successful or requested fixture finish.
// Keep this reducer shared with the offline harness so a prior good frame cannot
// erase a later identity/contract failure.
internal static class RunOutcomePolicy
{
    public static RunTermination FromEndRunGap(string code) => code switch
    {
        "fixture_finished" or "control_finished" => new("fixture_finished", code, null),
        "fixture_exited_after_done" or "fixture_exited_after_stopped" => new("fixture_exited", code, null),
        "fixture_exited" => new("fixture_exited", "fixture_exited_without_terminal_contract", "fixture_exited_without_terminal_contract"),
        "fixture_exited_nonzero" => new("fixture_exited", code, code),
        _ => new("capture_contract_failed", code, code)
    };

    public static string? FailureForRun(long framesSaved, string? failure, string? journalFailure) =>
        failure ?? journalFailure ?? (framesSaved == 0 ? "no_successful_frame" : null);

    public static int ExitCode(long framesSaved, string? failure, string? journalFailure) =>
        FailureForRun(framesSaved, failure, journalFailure) == null ? 0 : 1;
}

internal static class CapturePolicy
{
    public static CaptureDecision Evaluate(ControlSnapshot before, ControlSnapshot after,
        ControlSnapshot atCommit, bool stopping)
    {
        if (stopping) return Deny("collector_stopping", true);
        foreach (ControlSnapshot state in new[] { before, after, atCommit })
        {
            if (!Guid.TryParseExact(state.Session, "N", out _) || state.ProcessId <= 0
                || state.WindowHandle == 0 || state.Title != "Amber Synthetic Desk [" + state.Session + "]"
                || state.ControlEpoch is null || state.ControlEpoch < 0)
                return Deny("control_contract_invalid", true);
            if (state.Status is "done" or "stopped") return Deny("control_finished", true);
            if (state.Paused || state.Status == "paused") return Deny("control_paused");
            if (state.Status is not ("ready" or "running")) return Deny("control_contract_invalid", true);
        }
        if (!SameIdentity(before, after) || !SameIdentity(before, atCommit))
            return Deny("control_identity_changed", true);
        if (before.ControlEpoch != after.ControlEpoch || before.ControlEpoch != atCommit.ControlEpoch)
            return Deny("control_epoch_changed_during_capture");
        return new CaptureDecision(true, "accepted_same_control_epoch", false);
    }

    private static bool SameIdentity(ControlSnapshot left, ControlSnapshot right) =>
        left.Session == right.Session && left.ProcessId == right.ProcessId
        && left.WindowHandle == right.WindowHandle && left.Title == right.Title;
    private static CaptureDecision Deny(string reason, bool stopRun = false) => new(false, reason, stopRun);
}
