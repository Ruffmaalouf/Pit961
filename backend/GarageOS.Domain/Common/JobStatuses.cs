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
    /// P2-WP5 QA-remediation (BLOCKER B1), narrowed in the fix round (QA finding M3; this set
    /// replaces the former <c>ActivatedForWorkItems</c>, which also admitted invoiced/closed):
    /// the <c>Job.Status</c> values under which RepairTask/JobPart rows may be created, edited
    /// and moved through their lifecycle. Callers read this against a <c>Job</c> row fetched
    /// via <c>IJobQueryRepository</c> -- never against <c>Estimate.Status</c> -- keeping
    /// <c>JobStatusService</c> the single arbiter of the approval signal.
    ///
    /// <c>CheckedIn</c>/<c>EstimatePending</c>/<c>AwaitingApproval</c> are excluded because the
    /// estimate has not cleared approval yet; <c>Cancelled</c>/<c>Deleted</c> because the job
    /// was abandoned; <c>Invoiced</c>/<c>Closed</c> because the work has been billed (see
    /// <see cref="WorkItemsBilled"/>). <c>Completed</c> stays editable so a completed job can
    /// still be corrected before it is invoiced (parts do not block completion).
    /// </summary>
    public static readonly IReadOnlySet<string> WorkItemsEditable =
        new HashSet<string>(StringComparer.Ordinal) { Approved, InProgress, Completed };

    /// <summary>
    /// Fix round (QA finding M3): job states in which the work has been invoiced, so tasks and
    /// parts are frozen -- no create, no field edit, no status transition -- with the single
    /// exception of sending a part back (<c>JobPart -&gt; returned</c>, manager/owner), which
    /// stays possible after billing.
    /// </summary>
    public static readonly IReadOnlySet<string> WorkItemsBilled =
        new HashSet<string>(StringComparer.Ordinal) { Invoiced, Closed };

    /// <summary>Fix round (QA finding M3): job states in which the intake details
    /// (<c>PUT /api/v1/jobs/{id}</c>) can no longer be edited -- the same three states as
    /// <see cref="ClosedSet"/>.</summary>
    public static readonly IReadOnlySet<string> IntakeLocked = ClosedSet;
}
