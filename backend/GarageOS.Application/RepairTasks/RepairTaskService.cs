using GarageOS.Application.Abstractions;
using GarageOS.Application.Common;
using GarageOS.Application.Jobs;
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
/// QA-remediation (BLOCKER B1): <c>JobNotApproved</c> is returned whenever the parent Job has
/// not yet cleared the approval gate (or has been abandoned / is missing). Fix round (QA
/// finding M3): <c>JobInvoiced</c> when the parent Job is invoiced/closed
/// (<see cref="JobStatuses.WorkItemsBilled"/>), and <c>TaskClosed</c> when the fields of a
/// completed/cancelled task are edited. All are distinct Outcome values (not exceptions,
/// mirroring the existing <c>JobNotFound</c> precedent) mapped to 409 by the controller.
/// </summary>
public enum RepairTaskMutationOutcome { Ok, JobNotFound, JobNotApproved, NotFound, Conflict, JobInvoiced, TaskClosed }

/// <summary>Fix round: user-facing 409 messages shared by the task and part controllers.</summary>
public static class WorkItemMessages
{
    public const string JobInvoiced = "This job has been invoiced, so its tasks and parts can no longer be changed.";
    public const string TaskClosed = "A completed or cancelled task can no longer be edited.";
}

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
    public static RepairTaskMutationResult JobInvoiced() => new(RepairTaskMutationOutcome.JobInvoiced, null);
    public static RepairTaskMutationResult TaskClosed() => new(RepairTaskMutationOutcome.TaskClosed, null);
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
///  - View (GetByIdAsync/ListByJobIdAsync): any authenticated tenant role, EXCEPT that a
///    Mechanic only sees the tasks of jobs assigned to them (final decisions contract D3,
///    JobAccessScope) -- every task of such a job, not just their own.
///
/// Owner Decision #7: a superseded Estimate never cascades into RepairTask state -- nothing
/// in this service (or IRepairTaskMutationRepository) reads Estimate.Status or reacts to an
/// Estimate revision at all. RepairTasks are independent of Estimate revisioning once
/// created.
///
/// Fix round (QA finding M3): starting a task on an "approved" job moves the job to
/// "in_progress" in the same transaction, through JobStatusService (the sole Job.Status
/// writer) and IUnitOfWork; tasks are frozen once the job is invoiced/closed; completed and
/// cancelled tasks can no longer have their fields edited.
/// </summary>
public sealed class RepairTaskService(
    IRepairTaskMutationRepository repairTasks,
    IJobQueryRepository jobsRead,
    IUserQueryRepository usersRead,
    ICurrentTenant currentTenant,
    JobStatusService jobStatus,
    IUnitOfWork unitOfWork,
    JobAccessScope accessScope)
{
    /// <summary>Job-state gate shared by every task write: null when the job allows task
    /// activity, otherwise the outcome to return.</summary>
    private static RepairTaskMutationResult? JobGate(Job? job)
    {
        if (job is not null && JobStatuses.WorkItemsBilled.Contains(job.Status))
        {
            return RepairTaskMutationResult.JobInvoiced();
        }
        return job is null || !JobStatuses.WorkItemsEditable.Contains(job.Status)
            ? RepairTaskMutationResult.JobNotApproved()
            : null;
    }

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

        // D3: a job not assigned to a calling mechanic does not exist for them.
        if (!await accessScope.CanAccessJobAsync(job.Id, ct))
        {
            return RepairTaskMutationResult.JobNotFound();
        }

        // QA-remediation (BLOCKER B1): activation gate -- a RepairTask may only be created
        // once the parent Job has cleared the approval gate (see
        // JobStatuses.ActivatedForWorkItems' doc comment for the full membership rationale).
        // Checked before the role check, mirroring JobStatusService.TransitionAsync's
        // "transition/state-validity before role" ordering precedent -- a caller with the
        // right role should not learn "and yes, your role would also have been allowed"
        // about a Job that was never eligible for task activity in the first place.
        if (JobGate(job) is { } gated)
        {
            return gated;
        }

        if (!ManageRoles.Contains(currentTenant.Role))
        {
            throw new RolePermissionException("RepairTask.Create");
        }

        ValidateFields(fields.Name, fields.Description, fields.OutsourceSupplier, fields.OutsourceCost);
        await RequestValidation.EnsureMechanicAsync(usersRead, fields.AssignedMechanicId, "Assigned mechanic", ct);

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

        // D3: a task on a job not assigned to a calling mechanic does not exist for them.
        if (!await accessScope.CanAccessJobAsync(existing.JobId, ct))
        {
            return RepairTaskMutationResult.NotFound();
        }

        if (!ManageRoles.Contains(currentTenant.Role))
        {
            throw new RolePermissionException("RepairTask.UpdateFields");
        }

        // Fix round (QA finding M3): field edits obey the same job-state gate as create and
        // transitions (previously UpdateFields had no job gate at all), and a finished task's
        // record is frozen. Role first: it depends only on the caller.
        var job = await jobsRead.FindByIdAsync(existing.JobId, ct);
        if (JobGate(job) is { } gated)
        {
            return gated;
        }

        if (existing.Status is RepairTaskStatuses.Completed or RepairTaskStatuses.Cancelled)
        {
            return RepairTaskMutationResult.TaskClosed();
        }

        ValidateFields(fields.Name, fields.Description, fields.OutsourceSupplier, fields.OutsourceCost);
        // An unchanged assignment is not re-validated (the mechanic may have been
        // deactivated since); only a NEW assignee must be an active mechanic of this garage.
        if (fields.AssignedMechanicId != existing.AssignedMechanicId)
        {
            await RequestValidation.EnsureMechanicAsync(usersRead, fields.AssignedMechanicId, "Assigned mechanic", ct);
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

        // D3: a task on a job not assigned to a calling mechanic does not exist for them (404).
        // A mechanic on an assigned job still gets 403 for another mechanic's task (stricter
        // own-task rule in AuthorizeTransition).
        if (!await accessScope.CanAccessJobAsync(existing.JobId, ct))
        {
            return RepairTaskMutationResult.NotFound();
        }

        // QA-remediation (BLOCKER B1): re-read the parent Job's current status (never
        // Estimate.Status) on every transition, not only at create time -- a Job could in
        // principle be cancelled/deleted after a RepairTask already exists.
        var job = await jobsRead.FindByIdAsync(existing.JobId, ct);
        if (JobGate(job) is { } gated)
        {
            return gated;
        }

        if (!AllowedTransitions.TryGetValue(existing.Status, out var allowedTargets)
            || !allowedTargets.Contains(targetStatus))
        {
            throw new InvalidRepairTaskStatusTransitionException(existing.Status, targetStatus);
        }

        AuthorizeTransition(existing, targetStatus);

        // A mechanic acts under the own-task rule; the repository re-checks the assignment on
        // the row it writes so a concurrent reassignment cannot slip between check and write.
        Guid? ownTaskMechanicId = currentTenant.Role == "mechanic" ? currentTenant.UserId : null;

        try
        {
            // Fix round (QA finding M3): the first task started on an "approved" job moves the
            // job to "in_progress" atomically with the task write -- both commit or neither
            // does. A concurrent change to the job (e.g. another task start that already
            // advanced it) surfaces as the ordinary 409 "refresh and retry".
            if (targetStatus == RepairTaskStatuses.InProgress && job!.Status == JobStatuses.Approved)
            {
                var started = await unitOfWork.ExecuteInTransactionAsync(async innerCt =>
                {
                    var task = await repairTasks.TransitionStatusAsync(
                        repairTaskId, existing.Status, targetStatus, innerCt, ownTaskMechanicId);
                    await jobStatus.AdvanceToInProgressForTaskStartAsync(job.Id, existing.Name, innerCt);
                    return task;
                }, ct);
                return RepairTaskMutationResult.Ok(started);
            }

            var updated = await repairTasks.TransitionStatusAsync(
                repairTaskId, existing.Status, targetStatus, ct, ownTaskMechanicId);
            return RepairTaskMutationResult.Ok(updated);
        }
        catch (RepairTaskConcurrencyConflictException)
        {
            return RepairTaskMutationResult.Conflict();
        }
        catch (JobConcurrencyConflictException)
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

    private static void ValidateFields(string name, string? description, string? outsourceSupplier, decimal? outsourceCost)
    {
        RequestValidation.Required(name, "Task name");
        RequestValidation.MaxLength(name, TextLimits.MaxNameLength, "Task name");
        RequestValidation.MaxLength(description, TextLimits.MaxNotesLength, "Task description");
        RequestValidation.MaxLength(outsourceSupplier, TextLimits.MaxSupplierNameLength, "Outsource supplier");
        if (outsourceCost is { } cost)
        {
            RequestValidation.Money(cost, "Outsource cost");
            RequestValidation.MaxDecimals(cost, RequestValidation.MoneyDecimals, RequestValidation.OutsourceCostTooManyDecimals); // R2
        }
    }

    /// <summary>D3: null (404) when the task's job is not assigned to a calling mechanic.</summary>
    public async Task<RepairTask?> GetByIdAsync(Guid repairTaskId, CancellationToken ct = default)
    {
        var task = await repairTasks.FindByIdAsync(repairTaskId, ct);
        return task is null || !await accessScope.CanAccessJobAsync(task.JobId, ct) ? null : task;
    }

    /// <summary>D3: null (404) when the job is not assigned to a calling mechanic. Other roles
    /// keep the existing behaviour (an unknown / cross-tenant job yields an empty list).</summary>
    public async Task<IReadOnlyList<RepairTask>?> ListByJobIdAsync(Guid jobId, CancellationToken ct = default) =>
        await accessScope.CanAccessJobAsync(jobId, ct) ? await repairTasks.ListByJobIdAsync(jobId, ct) : null;

    private static HashSet<string> Set(params string[] values) => new(values, StringComparer.Ordinal);
}
