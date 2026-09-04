namespace GarageOS.Domain.Common;

/// <summary>
/// P2-WP3. Shared Job.Status string constants (DECISIONS.md #12 Decision #1's ratified
/// 8-state-plus-2-exception vocabulary) so JobStatusService's transition table and any
/// read-side "is this job closed" logic reference one source of truth instead of hand-copied
/// literal lists that can drift. CustomerQueryRepository.ClosedJobStatuses (P2-WP2, a
/// different WP's owned file) is a separate hand-copied array with the same three values --
/// flagged in P2-WP3_ARCHITECTURE.md §6 as an optional follow-up to reconcile, not required
/// by this WP.
/// </summary>
public static class JobStatuses
{
    public const string CheckedIn = "checked_in";
    public const string EstimatePending = "estimate_pending";
    public const string AwaitingApproval = "awaiting_approval";
    public const string Approved = "approved";
    public const string InProgress = "in_progress";
    public const string Completed = "completed";
    public const string Invoiced = "invoiced";
    public const string Closed = "closed";
    public const string Cancelled = "cancelled";
    public const string Deleted = "deleted";

    /// <summary>The three terminal/exception states a Job is considered "closed" in for
    /// read-side purposes (e.g. Floor Board exclusion, HasOpenJobsAsync-style checks).
    /// "invoiced" is deliberately NOT included -- a job isn't fully wrapped up until
    /// closed, even once invoiced (P2-WP3_ARCHITECTURE.md §7).</summary>
    public static readonly IReadOnlySet<string> ClosedSet =
        new HashSet<string>(StringComparer.Ordinal) { Closed, Cancelled, Deleted };

    /// <summary>Floor Board columns, in fixed display order (P2-WP3_ARCHITECTURE.md §7).
    /// Excludes the three ClosedSet states -- the Floor Board is a working view, not a
    /// full history.</summary>
    public static readonly IReadOnlyList<string> OpenBoardOrder =
        [CheckedIn, EstimatePending, AwaitingApproval, Approved, InProgress, Completed, Invoiced];

    /// <summary>
    /// P2-WP5 QA-remediation (BLOCKER B1, `14_phase2_execution_plan.md` P2-WP5's data-flow
    /// clarification / `DECISIONS.md` #12 line 112): the set of <c>Job.Status</c> values
    /// under which RepairTask/JobPart creation and status-transition activity is permitted.
    /// Callers read this against a <c>Job</c> row fetched via <c>IJobQueryRepository</c> --
    /// the read side of the table <c>JobStatusService</c> is the sole authoritative writer
    /// of -- never against <c>Estimate.Status</c> directly, keeping <c>JobStatusService</c>
    /// (which itself already consulted <c>Estimate.Status</c> before writing
    /// <c>approved</c>) the single arbiter of the approval signal.
    ///
    /// Membership reasoning (documented per QA's explicit request to justify the exact
    /// set, not just cite the plan text verbatim): <c>Approved</c> and <c>InProgress</c> are
    /// the two states the plan text names by name ("the approved/in_progress transition").
    /// This set additionally includes <c>Completed</c>, <c>Invoiced</c>, and <c>Closed</c> --
    /// once a Job has genuinely cleared the approval gate, work items already created under
    /// it must remain fully operable through the rest of the Job's own forward lifecycle
    /// (e.g. a Mechanic completing the very last RepairTask, or a JobPart being flagged
    /// arrived/returned) even if a different actor has already advanced the Job itself to
    /// Completed/Invoiced/Closed in the meantime -- JobStatusService does not require every
    /// RepairTask/JobPart to be terminal before allowing that Job transition, so gating task/
    /// part activity strictly to Approved/InProgress would create a real usability trap
    /// (legitimate in-flight work suddenly un-actionable). Owner Decision #7 (`DECISIONS.md`
    /// #12) makes the same "do not destroy or freeze already-real work" call for a
    /// superseded Estimate ("already-performed work... stays attached to the Job...
    /// reconciled at invoicing regardless of which Estimate revision authorized [it]"); this
    /// set applies that same non-destructive principle symmetrically to the Job's own
    /// forward status progression. <c>CheckedIn</c>, <c>EstimatePending</c>, and
    /// <c>AwaitingApproval</c> are excluded because the estimate has not yet cleared
    /// approval -- this is the actual gate the acceptance criterion ("tasks/parts only
    /// activate once gated by an approved estimate") requires. <c>Cancelled</c> and
    /// <c>Deleted</c> are excluded because the garage has explicitly abandoned the Job; no
    /// new or continued work-item activity should be possible against an abandoned
    /// Job.</summary>
    public static readonly IReadOnlySet<string> ActivatedForWorkItems =
        new HashSet<string>(StringComparer.Ordinal) { Approved, InProgress, Completed, Invoiced, Closed };
}
