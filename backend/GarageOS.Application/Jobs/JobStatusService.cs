using GarageOS.Application.Abstractions;
using GarageOS.Application.Common;
using GarageOS.Domain.Common;
using GarageOS.Domain.Entities;

namespace GarageOS.Application.Jobs;

public enum JobTransitionOutcome { Ok, NotFound, Conflict }

public sealed class JobTransitionResult
{
    public JobTransitionOutcome Outcome { get; }
    public Job? Job { get; }

    private JobTransitionResult(JobTransitionOutcome outcome, Job? job)
    {
        Outcome = outcome;
        Job = job;
    }

    public static JobTransitionResult Ok(Job job) => new(JobTransitionOutcome.Ok, job);
    public static JobTransitionResult NotFound() => new(JobTransitionOutcome.NotFound, null);
    public static JobTransitionResult Conflict() => new(JobTransitionOutcome.Conflict, null);
}

/// <summary>
/// P2-WP3. The sole authoritative writer of Job.Status, mirroring
/// CustomerManagementService.SoftDeleteAsync's check ordering exactly: not-found/cross-tenant
/// (404) -> transition-validity (400) -> role (403) -> write. Transition-validity is checked
/// before role deliberately -- a garbage targetStatus value should never leak "well at least
/// your role would have been allowed to do that" information, and it lets the Floor Board
/// disable invalid drag targets client-side using the same table without a role-check
/// round-trip first (P2-WP3_ARCHITECTURE.md §3.2).
///
/// AllowedTransitions/RolesFor are the ONLY two places DECISIONS.md #12 Decision #1's state
/// machine and P2-WP3_ARCHITECTURE.md §3.5's proposed role-gating table are encoded --
/// loosening either later (e.g. an IsWarrantyReturn-conditional skip edge, once confirmed by
/// product-manager/business-analyst per §2.4/§10) is a change to these two dictionaries only.
/// </summary>
public sealed class JobStatusService(
    IJobMutationRepository jobs,
    IEstimateQueryRepository estimatesRead,
    IInvoiceQueryRepository invoicesRead,
    IRepairTaskQueryRepository repairTasksRead,
    ICurrentTenant currentTenant,
    JobAccessScope accessScope)
{
    /// <summary>Fix round (QA finding M3): 400 title for in_progress -> completed while the
    /// job still has a pending/in_progress/paused repair task.</summary>
    public const string OpenTasksBlockCompletionMessage = "Finish or cancel the open repair tasks before completing the job.";

    /// <summary>P2-WP6: 400 title when a client tries the manual completed -> invoiced
    /// transition -- the only way into "invoiced" is generating the invoice.</summary>
    public const string InvoiceRequiredMessage = "Create the invoice to mark this job invoiced.";

    /// <summary>400 title when a job is cancelled or deleted without a reason (decision D1).</summary>
    public const string ReasonRequiredMessage = "A reason is required to cancel or delete a job.";

    /// <summary>P2-WP6: 400 title for invoiced -> closed while the invoice is not settled.</summary>
    public const string CloseRequiresPaidInvoiceMessage = "The job cannot be closed until its invoice is fully paid.";

    private static readonly IReadOnlyDictionary<string, IReadOnlySet<string>> AllowedTransitions =
        new Dictionary<string, IReadOnlySet<string>>(StringComparer.Ordinal)
        {
            [JobStatuses.CheckedIn] = Set(JobStatuses.EstimatePending, JobStatuses.Cancelled, JobStatuses.Deleted),
            [JobStatuses.EstimatePending] = Set(JobStatuses.AwaitingApproval, JobStatuses.Cancelled, JobStatuses.Deleted),
            [JobStatuses.AwaitingApproval] = Set(JobStatuses.Approved, JobStatuses.Cancelled, JobStatuses.Deleted),
            [JobStatuses.Approved] = Set(JobStatuses.InProgress, JobStatuses.Cancelled, JobStatuses.Deleted),
            [JobStatuses.InProgress] = Set(JobStatuses.Completed, JobStatuses.Cancelled, JobStatuses.Deleted),
            [JobStatuses.Completed] = Set(JobStatuses.Invoiced, JobStatuses.Cancelled, JobStatuses.Deleted),
            // No cancel/delete once invoiced -- a real Invoice row exists by this point;
            // financial correction after invoicing is Invoice.VoidedAt/VoidReason, a
            // different, already-provisioned mechanism this WP does not touch
            // (P2-WP3_ARCHITECTURE.md §2.3).
            [JobStatuses.Invoiced] = Set(JobStatuses.Closed),
            [JobStatuses.Closed] = Set(),
            [JobStatuses.Cancelled] = Set(JobStatuses.Deleted),
            [JobStatuses.Deleted] = Set(),
        };

    // Final decisions contract D1/D2/D9:
    //  - dispatch (checked_in -> estimate_pending -> awaiting_approval -> approved): owner,
    //    manager, advisor (unchanged);
    //  - work stages (approved -> in_progress, in_progress -> completed): owner, manager, and a
    //    mechanic ON A JOB ASSIGNED TO THEM (the assignment half is enforced by JobAccessScope
    //    before the role check; advisor removed);
    //  - billing (completed -> invoiced, internal-only; invoiced -> closed): owner, manager,
    //    advisor (accountant removed -- the accountant is view-only);
    //  - cancel: owner, manager; delete: owner only.
    private static readonly HashSet<string> DispatchRoles = new(StringComparer.Ordinal) { "advisor", "manager", "owner" };
    private static readonly HashSet<string> FloorRoles = new(StringComparer.Ordinal) { "mechanic", "manager", "owner" };
    private static readonly HashSet<string> BillingRoles = new(StringComparer.Ordinal) { "advisor", "manager", "owner" };
    private static readonly HashSet<string> CancelRoles = new(StringComparer.Ordinal) { "manager", "owner" };
    private static readonly HashSet<string> DeleteRoles = new(StringComparer.Ordinal) { "owner" };

    public async Task<JobTransitionResult> TransitionAsync(
        Guid jobId, string targetStatus, string? reason = null, CancellationToken ct = default)
    {
        var existing = await jobs.FindByIdAsync(jobId, ct);
        if (existing is null)
        {
            return JobTransitionResult.NotFound();
        }

        TenantGuard.EnsureOwned(existing.GarageId, currentTenant); // defense-in-depth

        // D3: a mechanic may only act on a job assigned to them; any other job is reported as
        // not found (never 403), so its existence is not revealed.
        if (!await accessScope.CanAccessJobAsync(jobId, ct))
        {
            return JobTransitionResult.NotFound();
        }

        if (!AllowedTransitions.TryGetValue(existing.Status, out var allowedTargets)
            || !allowedTargets.Contains(targetStatus))
        {
            throw new InvalidJobStatusTransitionException(existing.Status, targetStatus);
        }

        if (!RolesFor(existing.Status, targetStatus).Contains(currentTenant.Role))
        {
            throw new RolePermissionException($"Job.Transition:{existing.Status}->{targetStatus}");
        }

        // Estimate-approval gate (P2-WP4/WP5 data flow): this service is the single arbiter
        // of the approval signal, so it -- not the controller, not RepairTask/JobPart --
        // consults Estimate.Status (through a read-only port) before a job may become
        // approved. Checked AFTER existence/tenant, transition legality and role so none of
        // those can be probed through this message. A 400, not a 409: the frontend treats a
        // 409 on a job transition as a concurrency conflict.
        if (targetStatus == JobStatuses.Approved
            && !await estimatesRead.HasApprovedActiveEstimateAsync(jobId, ct))
        {
            throw new RequestValidationException(
                "The job cannot be approved until the customer has approved its estimate.");
        }

        // P2-WP6: "invoiced" is reachable ONLY through invoice generation
        // (InvoiceService -> MarkInvoicedByInvoiceGenerationAsync below, same transaction as
        // the invoice insert), never through this public, client-driven entry point. The
        // edge stays in AllowedTransitions/RolesFor so legality and role are still checked
        // first (a mechanic still gets 403, a skip-ahead still gets the transition 400).
        if (existing.Status == JobStatuses.Completed && targetStatus == JobStatuses.Invoiced)
        {
            throw new RequestValidationException(InvoiceRequiredMessage);
        }

        // Fix round (QA finding M3): a job cannot be completed while repair work is still
        // open. Parts deliberately do not block completion (a part may legitimately still be
        // on order/returned when the car leaves).
        if (targetStatus == JobStatuses.Completed
            && await repairTasksRead.HasOpenTasksAsync(jobId, ct))
        {
            throw new RequestValidationException(OpenTasksBlockCompletionMessage);
        }

        // P2-WP6: a job may only be closed once its (non-voided) invoice is settled.
        if (targetStatus == JobStatuses.Closed
            && !await invoicesRead.HasSettledActiveInvoiceAsync(jobId, ct))
        {
            throw new RequestValidationException(CloseRequiresPaidInvoiceMessage);
        }

        // Decision D1 / 06_permission_matrix.md Special Rule 5: cancelling or deleting a job
        // must carry a reason, enforced here and not only in the UI. It is persisted trimmed.
        // Checked after existence, legality and role, so it cannot be used to probe those.
        reason = string.IsNullOrWhiteSpace(reason) ? null : reason.Trim();
        if (reason is null && targetStatus is JobStatuses.Cancelled or JobStatuses.Deleted)
        {
            throw new RequestValidationException(ReasonRequiredMessage);
        }

        RequestValidation.MaxLength(reason, TextLimits.MaxNotesLength, "Reason"); // R3

        try
        {
            var updated = await jobs.TransitionStatusAsync(
                jobId, existing.Status, targetStatus, currentTenant.UserId, currentTenant.Role, reason, ct);
            return JobTransitionResult.Ok(updated);
        }
        catch (JobConcurrencyConflictException)
        {
            // The row's xmin changed between FindByIdAsync's read and TransitionStatusAsync's
            // write -- a concurrent transition (e.g. two Floor Board actors) raced this one.
            // Tell the caller to re-fetch and retry rather than silently applying a stale
            // transition (P2-WP3_ARCHITECTURE.md §3.4).
            return JobTransitionResult.Conflict();
        }
    }

    /// <summary>
    /// P2-WP6. completed -> invoiced, reachable ONLY from InvoiceService.GenerateAsync
    /// (internal: no controller or other assembly can call it), inside the same
    /// IUnitOfWork transaction that inserts the invoice. Goes through the same
    /// compare-and-swap IJobMutationRepository.TransitionStatusAsync write (and history
    /// entry) as every other transition, so Job.Status still has exactly one writer. Throws
    /// JobConcurrencyConflictException if the job is no longer "completed".
    /// </summary>
    internal Task<Job> MarkInvoicedByInvoiceGenerationAsync(Guid jobId, string invoiceNumber, CancellationToken ct) =>
        jobs.TransitionStatusAsync(
            jobId, JobStatuses.Completed, JobStatuses.Invoiced, currentTenant.UserId, currentTenant.Role,
            $"Invoice {invoiceNumber} issued", ct);

    /// <summary>
    /// P2-WP6. invoiced -> completed, reachable ONLY from InvoiceService.VoidAsync
    /// (internal), inside the same transaction that voids the invoice, so a corrected
    /// invoice can be issued. Deliberately NOT in AllowedTransitions -- the public
    /// TransitionAsync rejects invoiced -> completed as an invalid transition. Records a
    /// history entry naming the voided invoice. Fix round: the free-text void reason is NOT
    /// copied into the job history (it stays on the invoice row, visible only to invoice
    /// readers; the job history is readable by every garage role, mechanics included).
    /// Throws JobConcurrencyConflictException if the job is no longer "invoiced".
    /// </summary>
    internal Task<Job> RevertToCompletedForInvoiceVoidAsync(
        Guid jobId, string invoiceNumber, CancellationToken ct) =>
        jobs.TransitionStatusAsync(
            jobId, JobStatuses.Invoiced, JobStatuses.Completed, currentTenant.UserId, currentTenant.Role,
            $"Invoice {invoiceNumber} voided", ct);

    /// <summary>
    /// Fix round (QA finding M3). approved -> in_progress, reachable ONLY from
    /// RepairTaskService.TransitionStatusAsync (internal) when the first repair task of an
    /// approved job is started, inside the same IUnitOfWork transaction as the task write.
    /// Uses the same compare-and-swap write (and history entry, attributed to the acting
    /// user) as every other transition, so Job.Status keeps exactly one writer. The role rule
    /// of the public approved -> in_progress edge is re-applied here (every role that may
    /// start a task is in that set, so this never widens or narrows who can do what). Throws
    /// JobConcurrencyConflictException if the job is no longer "approved".
    /// </summary>
    internal Task<Job> AdvanceToInProgressForTaskStartAsync(Guid jobId, string taskName, CancellationToken ct)
    {
        if (!RolesFor(JobStatuses.Approved, JobStatuses.InProgress).Contains(currentTenant.Role))
        {
            throw new RolePermissionException($"Job.Transition:{JobStatuses.Approved}->{JobStatuses.InProgress}");
        }

        return jobs.TransitionStatusAsync(
            jobId, JobStatuses.Approved, JobStatuses.InProgress, currentTenant.UserId, currentTenant.Role,
            $"Repair task \"{taskName}\" started", ct);
    }

    private static IReadOnlySet<string> RolesFor(string from, string to) => (from, to) switch
    {
        (JobStatuses.CheckedIn, JobStatuses.EstimatePending) => DispatchRoles,
        (JobStatuses.EstimatePending, JobStatuses.AwaitingApproval) => DispatchRoles,
        (JobStatuses.AwaitingApproval, JobStatuses.Approved) => DispatchRoles,
        (JobStatuses.Approved, JobStatuses.InProgress) => FloorRoles,
        (JobStatuses.InProgress, JobStatuses.Completed) => FloorRoles,
        (JobStatuses.Completed, JobStatuses.Invoiced) => BillingRoles,
        (JobStatuses.Invoiced, JobStatuses.Closed) => BillingRoles,
        (_, JobStatuses.Cancelled) => CancelRoles,
        (_, JobStatuses.Deleted) => DeleteRoles,
        _ => Set(), // unreachable once AllowedTransitions has already validated (from, to)
    };

    private static HashSet<string> Set(params string[] values) => new(values, StringComparer.Ordinal);
}
