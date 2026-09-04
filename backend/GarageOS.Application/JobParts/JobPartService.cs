using GarageOS.Application.Abstractions;
using GarageOS.Application.Common;
using GarageOS.Domain.Common;
using GarageOS.Domain.Entities;

namespace GarageOS.Application.JobParts;

public sealed record CreateJobPartFields(
    Guid JobId, string Name, string? PartNumber, Guid? SupplierId, string? SupplierNameSnapshot,
    decimal Quantity, decimal UnitCost, decimal UnitPrice, string SuppliedBy);

/// <summary>Exactly the "edit-approved-fields" set the P2-WP5 brief lists for JobPart --
/// name/part number/quantity/unit cost/unit price. Never carries Status or any of the
/// status-lifecycle timestamp/reason columns -- same "nothing for a buggy or malicious
/// payload to override" pattern UpdateRepairTaskFields/UpdateJobIntakeFields
/// establish.</summary>
public sealed record UpdateJobPartFields(
    string Name, string? PartNumber, decimal Quantity, decimal UnitCost, decimal UnitPrice);

/// <summary>
/// QA-remediation (BLOCKER B1): <c>JobNotApproved</c> is returned whenever the parent Job's
/// current status (read via <c>IJobQueryRepository</c>, never <c>Estimate.Status</c>) is not
/// a member of <see cref="JobStatuses.ActivatedForWorkItems"/> -- see RepairTaskService's
/// identically-named outcome/rationale, mirrored here exactly.
/// </summary>
public enum JobPartMutationOutcome { Ok, JobNotFound, JobNotApproved, NotFound, Conflict, InvalidFields, MissingReturnReason }

public sealed class JobPartMutationResult
{
    public JobPartMutationOutcome Outcome { get; }
    public JobPart? JobPart { get; }
    public string? ErrorMessage { get; }

    private JobPartMutationResult(JobPartMutationOutcome outcome, JobPart? jobPart, string? errorMessage = null)
    {
        Outcome = outcome;
        JobPart = jobPart;
        ErrorMessage = errorMessage;
    }

    public static JobPartMutationResult Ok(JobPart jobPart) => new(JobPartMutationOutcome.Ok, jobPart);
    public static JobPartMutationResult JobNotFound() => new(JobPartMutationOutcome.JobNotFound, null);
    public static JobPartMutationResult JobNotApproved() => new(JobPartMutationOutcome.JobNotApproved, null);
    public static JobPartMutationResult NotFound() => new(JobPartMutationOutcome.NotFound, null);
    public static JobPartMutationResult Conflict() => new(JobPartMutationOutcome.Conflict, null);
    public static JobPartMutationResult InvalidFields(string reason) => new(JobPartMutationOutcome.InvalidFields, null, reason);
    public static JobPartMutationResult MissingReturnReason() => new(
        JobPartMutationOutcome.MissingReturnReason, null,
        "A ReturnReason is required to transition a part to \"returned\".");
}

/// <summary>
/// P2-WP5. The sole authoritative writer of JobPart rows -- add, approved-field edits
/// (name/part number/quantity/unit cost/unit price), AND the status lifecycle, all routed
/// through this one service, backed by ONE IJobPartMutationRepository. Mirrors
/// RepairTaskService's shape exactly.
///
/// Permission matrix (server-side authoritative, never trust a client claim):
///  - Add / edit fields (name/part number/quantity/unit cost/unit price): Advisor, Manager,
///    or Owner ONLY -- QA-remediation (CRITICAL C1): this matches
///    `14_phase2_execution_plan.md`'s P2-WP5 Authorization section verbatim ("parts add/edit:
///    Advisor/Manager/Owner"). This is a NARROWER, and role-DISJOINT-in-one-direction, set
///    from the one used for the ordinary status-transition workflow immediately below
///    (Mechanic/Manager/Owner) -- Mechanic is deliberately excluded here (dispatch-level
///    add/edit is not a Mechanic capability per the approved matrix; a Mechanic's only
///    JobPart-related capability is working an already-created part through its ordinary
///    lifecycle, see CreateEditRoles vs. the transition role set below), and Advisor is
///    deliberately included here even though Advisor may never transition a part's status at
///    all -- add/edit and status-transition are two independently-scoped permission sets,
///    not one shared role list, mirroring how RepairTaskService already keeps its own
///    Create/UpdateFields roles (Manager/Owner) and Mechanic's own-task transition scoping
///    conceptually separate.
///  - Ordinary status transitions (needed through issue-flagging and installation): Mechanic,
///    Manager, or Owner -- JobPart carries no per-part "assigned mechanic" the way RepairTask
///    does, so there is no ownership scoping to check; any Mechanic in the garage may work a
///    part through its ordinary lifecycle even though a Mechanic may not create or edit one.
///  - The "returned" branch (installed/arrived -> returned) and resolving an issue state
///    back to searching/ordered: Manager or Owner ONLY -- both are explicitly called out as
///    elevated/approved actions in the P2-WP5 brief (a Mechanic can flag a wrong/damaged
///    part, but only a Manager/Owner decides to send it back or how to re-procure it).
///  - Accountant: read-only for JobPart in every role set below (add/edit and transitions
///    alike).
///  - View (GetByIdAsync/ListByJobIdAsync): unrestricted for any authenticated tenant role.
/// </summary>
public sealed class JobPartService(
    IJobPartMutationRepository jobParts,
    IJobQueryRepository jobsRead,
    ICurrentTenant currentTenant)
{
    /// <summary>QA-remediation (CRITICAL C1): the Create/UpdateFields ("add/edit") role set --
    /// Advisor/Manager/Owner, matching the approved permission matrix. Deliberately a
    /// DIFFERENT set from <see cref="TransitionRoles"/> below (which governs the ordinary
    /// status-transition workflow and still includes Mechanic) -- do not merge these two
    /// sets back into one "MutateRoles" without re-checking both call sites against the
    /// approved matrix.</summary>
    private static readonly HashSet<string> CreateEditRoles = new(StringComparer.Ordinal) { "advisor", "manager", "owner" };

    /// <summary>The "ordinary transition" role set used only by <see cref="AuthorizeTransition"/>
    /// -- Mechanic/Manager/Owner. Distinct from <see cref="CreateEditRoles"/>; see that
    /// field's doc comment.</summary>
    private static readonly HashSet<string> TransitionRoles = new(StringComparer.Ordinal) { "mechanic", "manager", "owner" };
    private static readonly HashSet<string> ManageRoles = new(StringComparer.Ordinal) { "manager", "owner" };

    /// <summary>Matches ck_job_parts_status exactly (JobPartConfiguration.cs):
    /// needed -> (searching) -> ordered -> arrived -> installed, an approved "returned"
    /// branch off arrived/installed, and two issue states reachable from ordered/arrived
    /// that resolve back to searching/ordered.</summary>
    private static readonly IReadOnlyDictionary<string, IReadOnlySet<string>> AllowedTransitions =
        new Dictionary<string, IReadOnlySet<string>>(StringComparer.Ordinal)
        {
            [JobPartStatuses.Needed] = Set(JobPartStatuses.Searching, JobPartStatuses.Ordered),
            [JobPartStatuses.Searching] = Set(JobPartStatuses.Ordered),
            [JobPartStatuses.Ordered] = Set(JobPartStatuses.Arrived, JobPartStatuses.IssueWrongPart, JobPartStatuses.IssueDamaged),
            [JobPartStatuses.Arrived] = Set(
                JobPartStatuses.Installed, JobPartStatuses.Returned,
                JobPartStatuses.IssueWrongPart, JobPartStatuses.IssueDamaged),
            [JobPartStatuses.Installed] = Set(JobPartStatuses.Returned),
            [JobPartStatuses.Returned] = Set(),
            [JobPartStatuses.IssueWrongPart] = Set(JobPartStatuses.Searching, JobPartStatuses.Ordered),
            [JobPartStatuses.IssueDamaged] = Set(JobPartStatuses.Searching, JobPartStatuses.Ordered),
        };

    /// <summary>Manager/Owner-only transitions -- the "approved returned branch" and
    /// resolving an issue state back to searching/ordered (both explicitly called out in
    /// the P2-WP5 brief as requiring elevated authorization).</summary>
    private static readonly HashSet<(string From, string To)> ManageOnlyTransitions = new()
    {
        (JobPartStatuses.Arrived, JobPartStatuses.Returned),
        (JobPartStatuses.Installed, JobPartStatuses.Returned),
        (JobPartStatuses.IssueWrongPart, JobPartStatuses.Searching),
        (JobPartStatuses.IssueWrongPart, JobPartStatuses.Ordered),
        (JobPartStatuses.IssueDamaged, JobPartStatuses.Searching),
        (JobPartStatuses.IssueDamaged, JobPartStatuses.Ordered),
    };

    public async Task<JobPartMutationResult> CreateAsync(CreateJobPartFields fields, CancellationToken ct = default)
    {
        var job = await jobsRead.FindByIdAsync(fields.JobId, ct);
        if (job is null)
        {
            return JobPartMutationResult.JobNotFound();
        }

        TenantGuard.EnsureOwned(job.GarageId, currentTenant);

        // QA-remediation (BLOCKER B1): activation gate -- a JobPart may only be created once
        // the parent Job has cleared the approval gate (see JobStatuses.ActivatedForWorkItems'
        // doc comment for the full membership rationale). Checked before the role check, same
        // ordering rationale as RepairTaskService.CreateAsync.
        if (!JobStatuses.ActivatedForWorkItems.Contains(job.Status))
        {
            return JobPartMutationResult.JobNotApproved();
        }

        if (!CreateEditRoles.Contains(currentTenant.Role))
        {
            throw new RolePermissionException("JobPart.Create");
        }

        var fieldsError = ValidateFields(fields.Quantity, fields.UnitCost, fields.UnitPrice);
        if (fieldsError is not null)
        {
            return JobPartMutationResult.InvalidFields(fieldsError);
        }

        var jobPart = new JobPart
        {
            GarageId = currentTenant.GarageId,
            JobId = fields.JobId,
            Name = fields.Name,
            PartNumber = fields.PartNumber,
            SupplierId = fields.SupplierId,
            SupplierNameSnapshot = fields.SupplierNameSnapshot,
            Quantity = fields.Quantity,
            UnitCost = fields.UnitCost,
            UnitPrice = fields.UnitPrice,
            SuppliedBy = fields.SuppliedBy,
            // Status is never set from client input -- keeps the entity default ("needed").
        };

        var inserted = await jobParts.InsertAsync(jobPart, ct);
        return JobPartMutationResult.Ok(inserted);
    }

    public async Task<JobPartMutationResult> UpdateFieldsAsync(
        Guid jobPartId, UpdateJobPartFields fields, CancellationToken ct = default)
    {
        var existing = await jobParts.FindByIdAsync(jobPartId, ct);
        if (existing is null)
        {
            return JobPartMutationResult.NotFound();
        }

        TenantGuard.EnsureOwned(existing.GarageId, currentTenant);

        if (!CreateEditRoles.Contains(currentTenant.Role))
        {
            throw new RolePermissionException("JobPart.UpdateFields");
        }

        var fieldsError = ValidateFields(fields.Quantity, fields.UnitCost, fields.UnitPrice);
        if (fieldsError is not null)
        {
            return JobPartMutationResult.InvalidFields(fieldsError);
        }

        try
        {
            var updated = await jobParts.UpdateFieldsAsync(jobPartId, fields, ct);
            return JobPartMutationResult.Ok(updated);
        }
        catch (JobPartConcurrencyConflictException)
        {
            return JobPartMutationResult.Conflict();
        }
    }

    /// <summary>The ONLY method that may change JobPart.Status. Check ordering: not-found/
    /// cross-tenant (404) -> job-activation gate (409, QA-remediation BLOCKER B1) ->
    /// transition-validity (400) -> return-reason completeness (400) -> role (403) -> write.
    /// The job-activation gate sits immediately after the not-found/tenant checks, mirroring
    /// RepairTaskService.TransitionStatusAsync's identical placement/rationale.</summary>
    public async Task<JobPartMutationResult> TransitionStatusAsync(
        Guid jobPartId, string targetStatus, string? returnReason, string? issueNote, CancellationToken ct = default)
    {
        var existing = await jobParts.FindByIdAsync(jobPartId, ct);
        if (existing is null)
        {
            return JobPartMutationResult.NotFound();
        }

        TenantGuard.EnsureOwned(existing.GarageId, currentTenant); // defense-in-depth

        // QA-remediation (BLOCKER B1): re-read the parent Job's current status (never
        // Estimate.Status) on every transition, not only at create time.
        var job = await jobsRead.FindByIdAsync(existing.JobId, ct);
        if (job is null || !JobStatuses.ActivatedForWorkItems.Contains(job.Status))
        {
            return JobPartMutationResult.JobNotApproved();
        }

        if (!AllowedTransitions.TryGetValue(existing.Status, out var allowedTargets)
            || !allowedTargets.Contains(targetStatus))
        {
            throw new InvalidJobPartStatusTransitionException(existing.Status, targetStatus);
        }

        // P2-WP5 brief: the "returned" branch must carry an explicit ReturnReason -- never
        // silently defaulted or left null.
        if (targetStatus == JobPartStatuses.Returned && string.IsNullOrWhiteSpace(returnReason))
        {
            return JobPartMutationResult.MissingReturnReason();
        }

        AuthorizeTransition(existing.Status, targetStatus);

        try
        {
            var updated = await jobParts.TransitionStatusAsync(
                jobPartId, existing.Status, targetStatus, returnReason, issueNote, ct);
            return JobPartMutationResult.Ok(updated);
        }
        catch (JobPartConcurrencyConflictException)
        {
            return JobPartMutationResult.Conflict();
        }
    }

    /// <summary>Server-authoritative permission check for a status transition. Manager/Owner
    /// may perform any legal transition. Mechanic/Manager/Owner may perform the "ordinary"
    /// procurement/installation/issue-flagging transitions. Only Manager/Owner may perform
    /// the elevated ManageOnlyTransitions set (returned, issue resolution). Advisor/
    /// Accountant are never authorized to transition a part at all.</summary>
    private void AuthorizeTransition(string fromStatus, string toStatus)
    {
        if (ManageRoles.Contains(currentTenant.Role))
        {
            return;
        }

        if (ManageOnlyTransitions.Contains((fromStatus, toStatus)))
        {
            throw new RolePermissionException($"JobPart.Transition:{fromStatus}->{toStatus}");
        }

        if (!TransitionRoles.Contains(currentTenant.Role))
        {
            throw new RolePermissionException($"JobPart.Transition:{fromStatus}->{toStatus}");
        }
    }

    private static string? ValidateFields(decimal quantity, decimal unitCost, decimal unitPrice)
    {
        if (quantity <= 0)
        {
            return "Quantity must be greater than zero.";
        }
        if (unitCost < 0)
        {
            return "UnitCost must not be negative.";
        }
        if (unitPrice < 0)
        {
            return "UnitPrice must not be negative.";
        }
        return null;
    }

    public Task<JobPart?> GetByIdAsync(Guid jobPartId, CancellationToken ct = default) =>
        jobParts.FindByIdAsync(jobPartId, ct);

    public Task<IReadOnlyList<JobPart>> ListByJobIdAsync(Guid jobId, CancellationToken ct = default) =>
        jobParts.ListByJobIdAsync(jobId, ct);

    private static HashSet<string> Set(params string[] values) => new(values, StringComparer.Ordinal);
}
