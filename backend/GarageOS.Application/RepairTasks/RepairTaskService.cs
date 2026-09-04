using GarageOS.Application.Abstractions;
using GarageOS.Application.Common;
using GarageOS.Domain.Common;
using GarageOS.Domain.Entities;

namespace GarageOS.Application.RepairTasks;

public sealed record CreateRepairTaskFields(
    Guid JobId, string Name, string? Description, Guid? AssignedMechanicId,
    bool Outsourced, string? OutsourceSupplier, decimal? OutsourceCost, int SortOrder);

/// <summary>Never carries Status/StartedAt/CompletedAt -- the same "there is nothing for a
/// malicious or buggy payload to override" pattern CreateJobFields/UpdateJobIntakeFields
/// establish. Deliberately excludes OutsourceBilled/OutsourceSentAt/OutsourceReturnedAt too
/// (Owner Decision #8 -- no speculative outsourced-part supplier-accountability workflow;
/// only the fields already meaningful at task-edit time are exposed here).</summary>
public sealed record UpdateRepairTaskFields(
    string Name, string? Description, Guid? AssignedMechanicId,
    bool Outsourced, string? OutsourceSupplier, decimal? OutsourceCost, int SortOrder);

/// <summary>
/// QA-remediation (BLOCKER B1): <c>JobNotApproved</c> is returned whenever the parent Job's
/// current status (read via <c>IJobQueryRepository</c>, never <c>Estimate.Status</c>) is not
/// a member of <see cref="JobStatuses.ActivatedForWorkItems"/> -- i.e. the Job has not yet
/// cleared the approval gate (or has been abandoned). Modeled as a distinct Outcome value
/// (not an exception, mirroring the existing <c>JobNotFound</c> precedent) so the controller
/// can map it to a clear, testable HTTP result rather than a generic 500/thrown exception.
/// </summary>
public enum RepairTaskMutationOutcome { Ok, JobNotFound, JobNotApproved, NotFound, Conflict }

public sealed class RepairTaskMutationResult
{
    public RepairTaskMutationOutcome Outcome { get; }
    public RepairTask? RepairTask { get; }

    private RepairTaskMutationResult(RepairTaskMutationOutcome outcome, RepairTask? repairTask)
    {
        Outcome = outcome;
        RepairTask = repairTask;
    }

    public static RepairTaskMutationResult Ok(RepairTask repairTask) => new(RepairTaskMutationOutcome.Ok, repairTask);
    public static RepairTaskMutationResult JobNotFound() => new(RepairTaskMutationOutcome.JobNotFound, null);
    public static RepairTaskMutationResult JobNotApproved() => new(RepairTaskMutationOutcome.JobNotApproved, null);
    public static RepairTaskMutationResult NotFound() => new(RepairTaskMutationOutcome.NotFound, null);
    public static RepairTaskMutationResult Conflict() => new(RepairTaskMutationOutcome.Conflict, null);
}

/// <summary>
/// P2-WP5. The sole authoritative writer of RepairTask rows -- creation, approved-field
/// edits (name/description/assigned mechanic), AND the status lifecycle, all routed through
/// this one service, backed by ONE IRepairTaskMutationRepository (mirrors
/// EstimateManagementService/JobStatusService's shared-repository, disjoint-guarded-columns
/// pattern, collapsed into a single service class per the P2-WP5 brief).
///
/// Permission matrix (server-side authoritative, never trust a client claim):
///  - Create / edit fields (name/description/assigned mechanic) / cancel: Manager or Owner
///    only -- a Mechanic never dispatches or reassigns work, only executes it.
///  - Start/pause/resume/complete: Manager/Owner (any task in their garage), OR the
///    Mechanic actually assigned to that specific task (AssignedMechanicId compared against
///    ICurrentTenant.UserId server-side -- see AuthorizeTransition). A Mechanic can never
///    touch a task assigned to someone else.
///  - Advisor/Accountant: read-only for RepairTask -- never in either role set below.
///  - View (GetByIdAsync/ListByJobIdAsync): unrestricted for any authenticated tenant role
///    -- a Mechanic must see the whole garage's task board, not just their own tasks.
///
/// Owner Decision #7: a superseded Estimate never cascades into RepairTask state -- nothing
/// in this service (or IRepairTaskMutationRepository) reads Estimate.Status or reacts to an
/// Estimate revision at all. RepairTasks are independent of Estimate revisioning once
/// created.
/// </summary>
public sealed class RepairTaskService(
    IRepairTaskMutationRepository repairTasks,
    IJobQueryRepository jobsRead,
    ICurrentTenant currentTenant)
{
    private static readonly HashSet<string> ManageRoles = new(StringComparer.Ordinal) { "manager", "owner" };

    /// <summary>DECISIONS.md-style ratified vocabulary for RepairTask.Status (matches
    /// ck_repair_tasks_status exactly): pending -> in_progress -> {paused <-> in_progress,
    /// completed}, plus cancellation from any non-terminal state. This is the ONLY place
    /// the transition graph is encoded -- loosening it later is a change to this one
    /// dictionary.</summary>
    private static readonly IReadOnlyDictionary<string, IReadOnlySet<string>> AllowedTransitions =
        new Dictionary<string, IReadOnlySet<string>>(StringComparer.Ordinal)
        {
            [RepairTaskStatuses.Pending] = Set(RepairTaskStatuses.InProgress, RepairTaskStatuses.Cancelled),
            [RepairTaskStatuses.InProgress] = Set(RepairTaskStatuses.Paused, RepairTaskStatuses.Completed, RepairTaskStatuses.Cancelled),
            [RepairTaskStatuses.Paused] = Set(RepairTaskStatuses.InProgress, RepairTaskStatuses.Cancelled),
            [RepairTaskStatuses.Completed] = Set(),
            [RepairTaskStatuses.Cancelled] = Set(),
        };

    public async Task<RepairTaskMutationResult> CreateAsync(CreateRepairTaskFields fields, CancellationToken ct = default)
    {
        var job = await jobsRead.FindByIdAsync(fields.JobId, ct);
        if (job is null)
        {
            return RepairTaskMutationResult.JobNotFound();
        }

        // Defense-in-depth, mirroring EstimateManagementService.CreateAsync's precedent for
        // its own parent reference.
        TenantGuard.EnsureOwned(job.GarageId, currentTenant);

        // QA-remediation (BLOCKER B1): activation gate -- a RepairTask may only be created
        // once the parent Job has cleared the approval gate (see
        // JobStatuses.ActivatedForWorkItems' doc comment for the full membership rationale).
        // Checked before the role check, mirroring JobStatusService.TransitionAsync's
        // "transition/state-validity before role" ordering precedent -- a caller with the
        // right role should not learn "and yes, your role would also have been allowed"
        // about a Job that was never eligible for task activity in the first place.
        if (!JobStatuses.ActivatedForWorkItems.Contains(job.Status))
        {
            return RepairTaskMutationResult.JobNotApproved();
        }

        if (!ManageRoles.Contains(currentTenant.Role))
        {
            throw new RolePermissionException("RepairTask.Create");
        }

        var repairTask = new RepairTask
        {
            GarageId = currentTenant.GarageId,
            JobId = fields.JobId,
            Name = fields.Name,
            Description = fields.Description,
            AssignedMechanicId = fields.AssignedMechanicId,
            Outsourced = fields.Outsourced,
            OutsourceSupplier = fields.OutsourceSupplier,
            OutsourceCost = fields.OutsourceCost,
            SortOrder = fields.SortOrder,
            // Status is never set from client input -- keeps the entity default ("pending").
        };

        var inserted = await repairTasks.InsertAsync(repairTask, ct);
        return RepairTaskMutationResult.Ok(inserted);
    }

    public async Task<RepairTaskMutationResult> UpdateFieldsAsync(
        Guid repairTaskId, UpdateRepairTaskFields fields, CancellationToken ct = default)
    {
        var existing = await repairTasks.FindByIdAsync(repairTaskId, ct);
        if (existing is null)
        {
            return RepairTaskMutationResult.NotFound();
        }

        TenantGuard.EnsureOwned(existing.GarageId, currentTenant);

        if (!ManageRoles.Contains(currentTenant.Role))
        {
            throw new RolePermissionException("RepairTask.UpdateFields");
        }

        try
        {
            var updated = await repairTasks.UpdateFieldsAsync(repairTaskId, fields, ct);
            return RepairTaskMutationResult.Ok(updated);
        }
        catch (RepairTaskConcurrencyConflictException)
        {
            return RepairTaskMutationResult.Conflict();
        }
    }

    /// <summary>The ONLY method that may change RepairTask.Status. Check ordering: not-found/
    /// cross-tenant (404) -> job-activation gate (409, QA-remediation BLOCKER B1) ->
    /// transition-validity (400) -> role/ownership (403) -> write. The job-activation gate is
    /// placed immediately after the not-found/tenant checks and before the RepairTask's own
    /// transition-validity check, mirroring JobStatusService.TransitionAsync's
    /// "state-validity before role" ordering precedent for the same reason: a Job that was
    /// never (or is no longer) eligible for task activity should be reported uniformly,
    /// before deciding whether the specific requested transition would otherwise have been
    /// legal.</summary>
    public async Task<RepairTaskMutationResult> TransitionStatusAsync(
        Guid repairTaskId, string targetStatus, CancellationToken ct = default)
    {
        var existing = await repairTasks.FindByIdAsync(repairTaskId, ct);
        if (existing is null)
        {
            return RepairTaskMutationResult.NotFound();
        }

        TenantGuard.EnsureOwned(existing.GarageId, currentTenant); // defense-in-depth

        // QA-remediation (BLOCKER B1): re-read the parent Job's current status (never
        // Estimate.Status) on every transition, not only at create time -- a Job could in
        // principle be cancelled/deleted after a RepairTask already exists.
        var job = await jobsRead.FindByIdAsync(existing.JobId, ct);
        if (job is null || !JobStatuses.ActivatedForWorkItems.Contains(job.Status))
        {
            return RepairTaskMutationResult.JobNotApproved();
        }

        if (!AllowedTransitions.TryGetValue(existing.Status, out var allowedTargets)
            || !allowedTargets.Contains(targetStatus))
        {
            throw new InvalidRepairTaskStatusTransitionException(existing.Status, targetStatus);
        }

        AuthorizeTransition(existing, targetStatus);

        try
        {
            var updated = await repairTasks.TransitionStatusAsync(repairTaskId, existing.Status, targetStatus, ct);
            return RepairTaskMutationResult.Ok(updated);
        }
        catch (RepairTaskConcurrencyConflictException)
        {
            return RepairTaskMutationResult.Conflict();
        }
    }

    /// <summary>Server-authoritative permission check for a status transition. Manager/Owner
    /// may transition any task in their garage, including cancellation. A Mechanic may
    /// start/pause/resume/complete ONLY a task assigned to them -- AssignedMechanicId is
    /// compared against ICurrentTenant.UserId (resolved server-side from the validated JWT,
    /// never a client-supplied field) -- and may never cancel a task regardless of
    /// assignment. Advisor/Accountant are never authorized to transition a task at
    /// all.</summary>
    private void AuthorizeTransition(RepairTask task, string targetStatus)
    {
        if (ManageRoles.Contains(currentTenant.Role))
        {
            return;
        }

        if (targetStatus == RepairTaskStatuses.Cancelled)
        {
            throw new RolePermissionException("RepairTask.Cancel");
        }

        if (currentTenant.Role != "mechanic")
        {
            throw new RolePermissionException($"RepairTask.Transition:{task.Status}->{targetStatus}");
        }

        if (task.AssignedMechanicId != currentTenant.UserId)
        {
            throw new RolePermissionException("RepairTask.TransitionNotOwnTask");
        }
    }

    public Task<RepairTask?> GetByIdAsync(Guid repairTaskId, CancellationToken ct = default) =>
        repairTasks.FindByIdAsync(repairTaskId, ct);

    public Task<IReadOnlyList<RepairTask>> ListByJobIdAsync(Guid jobId, CancellationToken ct = default) =>
        repairTasks.ListByJobIdAsync(jobId, ct);

    private static HashSet<string> Set(params string[] values) => new(values, StringComparer.Ordinal);
}
