using GarageOS.Application.Abstractions;
using GarageOS.Application.Common;
using GarageOS.Application.Jobs;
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
/// QA-remediation (BLOCKER B1): <c>JobNotApproved</c> is returned whenever the parent Job has
/// not cleared the approval gate (or was abandoned / is missing); fix round (QA finding M3):
/// <c>JobInvoiced</c> when the parent Job is invoiced/closed -- see RepairTaskService's
/// identically-named outcomes/rationale, mirrored here exactly.
/// </summary>
public enum JobPartMutationOutcome { Ok, JobNotFound, JobNotApproved, NotFound, Conflict, InvalidFields, MissingReturnReason, JobInvoiced }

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
    public static JobPartMutationResult JobInvoiced() => new(JobPartMutationOutcome.JobInvoiced, null);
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
///  - Status transitions: final decisions contract D10, per action -- see RolesFor for the
///    exact mapping (procurement: owner/manager/advisor; install: owner/manager/mechanic;
///    issue flag: owner/manager/advisor/mechanic; return and issue resolution: owner/manager).
///    A Mechanic may act only on parts of a job assigned to them (D3, JobAccessScope -- 404
///    otherwise).
///  - Accountant: read-only for JobPart in every role set below (add/edit and transitions
///    alike).
///  - View (GetByIdAsync/ListByJobIdAsync): any authenticated tenant role, except that a
///    Mechanic only sees the parts of jobs assigned to them (D3).
/// </summary>
public sealed class JobPartService(
    IJobPartMutationRepository jobParts,
    IJobQueryRepository jobsRead,
    ICurrentTenant currentTenant,
    JobAccessScope accessScope)
{
    /// <summary>QA-remediation (CRITICAL C1): the Create/UpdateFields ("add/edit") role set --
    /// Advisor/Manager/Owner, matching the approved permission matrix. Deliberately a
    /// DIFFERENT concern from the D10 transition role sets below -- do not merge them into one
    /// "MutateRoles" without re-checking every call site against the approved matrix.</summary>
    private static readonly HashSet<string> CreateEditRoles = new(StringComparer.Ordinal) { "advisor", "manager", "owner" };

    // Final decisions contract D10 -- per-action transition role sets (see RolesFor for the
    // exact mapping onto transition names). A mechanic's actions additionally require the
    // part's job to be assigned to them (JobAccessScope, checked before any of these).
    /// <summary>D10 "Part status needed -> searching -> ordered -> arrived": owner, manager,
    /// advisor (mechanic removed).</summary>
    private static readonly HashSet<string> ProcurementRoles = new(StringComparer.Ordinal) { "advisor", "manager", "owner" };

    /// <summary>D10 "Mark part installed": owner, manager, mechanic (advisor not allowed).</summary>
    private static readonly HashSet<string> InstallRoles = new(StringComparer.Ordinal) { "mechanic", "manager", "owner" };

    /// <summary>D10 "Flag part issue (wrong/damaged)": owner, manager, advisor, mechanic.</summary>
    private static readonly HashSet<string> IssueFlagRoles = new(StringComparer.Ordinal) { "advisor", "mechanic", "manager", "owner" };

    /// <summary>D10 "Return, cancel or delete a part": owner, manager. Also (unchanged) the
    /// resolution of an issue state back to searching/ordered.</summary>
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

    /// <summary>
    /// D10: the role set for one legal transition (AllowedTransitions has already validated
    /// the pair). Exact mapping:
    ///  - needed -> searching, needed -> ordered, searching -> ordered, ordered -> arrived:
    ///    owner, manager, advisor;
    ///  - arrived -> installed: owner, manager, mechanic (assigned job);
    ///  - ordered|arrived -> issue_wrong_part|issue_damaged: owner, manager, advisor, mechanic
    ///    (assigned job);
    ///  - arrived|installed -> returned: owner, manager;
    ///  - issue_wrong_part|issue_damaged -> searching|ordered (issue resolution): owner,
    ///    manager (unchanged -- the contract is silent on it).
    /// There is no part cancel or delete transition/endpoint in Phase 2, so the contract's
    /// "cancel or delete" maps to nothing.
    /// </summary>
    private static IReadOnlySet<string> RolesFor(string fromStatus, string toStatus)
    {
        if (fromStatus is JobPartStatuses.IssueWrongPart or JobPartStatuses.IssueDamaged)
        {
            return ManageRoles;
        }

        return toStatus switch
        {
            JobPartStatuses.Searching or JobPartStatuses.Ordered or JobPartStatuses.Arrived => ProcurementRoles,
            JobPartStatuses.Installed => InstallRoles,
            JobPartStatuses.IssueWrongPart or JobPartStatuses.IssueDamaged => IssueFlagRoles,
            JobPartStatuses.Returned => ManageRoles,
            _ => new HashSet<string>(StringComparer.Ordinal), // unreachable after AllowedTransitions
        };
    }

    /// <summary>Fix round: the values JobPart.SuppliedBy may take. There is no DB CHECK on
    /// job_parts.supplied_by and no configuration for it; the design documents
    /// (07_edge_cases.md, 11_engineering_handoff.md default 'garage') and the frontend's
    /// JOB_PART_SUPPLIED_BY name exactly these two.</summary>
    public static readonly IReadOnlySet<string> AllowedSuppliedBy =
        new HashSet<string>(StringComparer.Ordinal) { "garage", "customer" };

    public const string SuppliedByInvalidMessage = "Supplied by must be one of: garage, customer.";

    /// <summary>Job-state gate shared by every part write. <paramref name="allowBilled"/> is
    /// true only for the "-> returned" transition, which stays possible after invoicing.</summary>
    private static JobPartMutationResult? JobGate(Job? job, bool allowBilled = false)
    {
        if (job is not null && JobStatuses.WorkItemsBilled.Contains(job.Status))
        {
            return allowBilled ? null : JobPartMutationResult.JobInvoiced();
        }
        return job is null || !JobStatuses.WorkItemsEditable.Contains(job.Status)
            ? JobPartMutationResult.JobNotApproved()
            : null;
    }

    private static void ValidateText(string? name, string? partNumber)
    {
        RequestValidation.MaxLength(name, TextLimits.MaxNameLength, "Part name");
        RequestValidation.MaxLength(partNumber, TextLimits.MaxPartNumberLength, "Part number");
    }

    public async Task<JobPartMutationResult> CreateAsync(CreateJobPartFields fields, CancellationToken ct = default)
    {
        var job = await jobsRead.FindByIdAsync(fields.JobId, ct);
        if (job is null)
        {
            return JobPartMutationResult.JobNotFound();
        }

        TenantGuard.EnsureOwned(job.GarageId, currentTenant);

        // D3: a job not assigned to a calling mechanic does not exist for them.
        if (!await accessScope.CanAccessJobAsync(job.Id, ct))
        {
            return JobPartMutationResult.JobNotFound();
        }

        // QA-remediation (BLOCKER B1): activation gate -- a JobPart may only be created once
        // the parent Job has cleared the approval gate (see JobStatuses.ActivatedForWorkItems'
        // doc comment for the full membership rationale). Checked before the role check, same
        // ordering rationale as RepairTaskService.CreateAsync.
        if (JobGate(job) is { } gated)
        {
            return gated;
        }

        if (!CreateEditRoles.Contains(currentTenant.Role))
        {
            throw new RolePermissionException("JobPart.Create");
        }

        ValidateText(fields.Name, fields.PartNumber);
        RequestValidation.MaxLength(fields.SupplierNameSnapshot, TextLimits.MaxSupplierNameLength, "Supplier name");
        if (fields.SuppliedBy is null || !AllowedSuppliedBy.Contains(fields.SuppliedBy))
        {
            throw new RequestValidationException(SuppliedByInvalidMessage);
        }

        // An advisor may not see or set supplier cost (MoneyVisibility): any supplied cost is ignored
        // and 0 is stored, so the redacted UI can never write a bogus figure.
        if (!MoneyVisibility.CanSeeCost(currentTenant.Role))
        {
            fields = fields with { UnitCost = 0m };
        }

        var fieldsError = ValidateFields(fields.Name, fields.Quantity, fields.UnitCost, fields.UnitPrice);
        if (fieldsError is not null)
        {
            return JobPartMutationResult.InvalidFields(fieldsError);
        }

        ValidateDecimals(fields.Quantity, fields.UnitCost, fields.UnitPrice, MoneyVisibility.CanSeeCost(currentTenant.Role));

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

        // D3: a part on a job not assigned to a calling mechanic does not exist for them.
        if (!await accessScope.CanAccessJobAsync(existing.JobId, ct))
        {
            return JobPartMutationResult.NotFound();
        }

        // Fix round: the role check runs BEFORE the job-state gate -- it depends only on the
        // caller, so a mechanic/accountant gets 403 whatever the job's status (previously a
        // mechanic editing a part on an unapproved job saw the 409 instead).
        if (!CreateEditRoles.Contains(currentTenant.Role))
        {
            throw new RolePermissionException("JobPart.UpdateFields");
        }

        // Same job-state gate (and same outcome/status codes) CreateAsync and
        // TransitionStatusAsync apply -- a part under a job that has not cleared approval,
        // was abandoned, or has been invoiced must not be editable either.
        var job = await jobsRead.FindByIdAsync(existing.JobId, ct);
        if (JobGate(job) is { } gated)
        {
            return gated;
        }

        ValidateText(fields.Name, fields.PartNumber);

        // An advisor cannot see supplier cost, so whatever cost they send is ignored and the stored
        // cost is preserved (redaction must never cause data loss).
        if (!MoneyVisibility.CanSeeCost(currentTenant.Role))
        {
            fields = fields with { UnitCost = existing.UnitCost };
        }

        var fieldsError = ValidateFields(fields.Name, fields.Quantity, fields.UnitCost, fields.UnitPrice);
        if (fieldsError is not null)
        {
            return JobPartMutationResult.InvalidFields(fieldsError);
        }

        ValidateDecimals(fields.Quantity, fields.UnitCost, fields.UnitPrice, MoneyVisibility.CanSeeCost(currentTenant.Role));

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

        // D3: a part on a job not assigned to a calling mechanic does not exist for them (404),
        // so a mechanic's install / issue-flag actions are limited to their assigned jobs.
        if (!await accessScope.CanAccessJobAsync(existing.JobId, ct))
        {
            return JobPartMutationResult.NotFound();
        }

        // QA-remediation (BLOCKER B1): re-read the parent Job's current status (never
        // Estimate.Status) on every transition, not only at create time.
        // Fix round (QA finding M3): on an invoiced/closed job only "-> returned" stays
        // possible (it is still validated and Manager/Owner-gated below).
        var job = await jobsRead.FindByIdAsync(existing.JobId, ct);
        if (JobGate(job, allowBilled: targetStatus == JobPartStatuses.Returned) is { } gated)
        {
            return gated;
        }

        RequestValidation.MaxLength(returnReason, TextLimits.MaxNotesLength, "Return reason");
        RequestValidation.MaxLength(issueNote, TextLimits.MaxNotesLength, "Issue note");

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

    /// <summary>Server-authoritative permission check for a status transition, per the D10
    /// table in <see cref="RolesFor"/>. Accountant is never authorized (view-only, D9).</summary>
    private void AuthorizeTransition(string fromStatus, string toStatus)
    {
        if (!RolesFor(fromStatus, toStatus).Contains(currentTenant.Role))
        {
            throw new RolePermissionException($"JobPart.Transition:{fromStatus}->{toStatus}");
        }
    }

    /// <summary>R2: 400 (ProblemDetails title) for money with more than 2 decimals or a
    /// quantity with more than 3. Cost is only checked when the caller may set it.</summary>
    private static void ValidateDecimals(decimal quantity, decimal unitCost, decimal unitPrice, bool checkCost)
    {
        RequestValidation.MaxDecimals(quantity, RequestValidation.QuantityDecimals, RequestValidation.QuantityTooManyDecimals);
        if (checkCost)
        {
            RequestValidation.MaxDecimals(unitCost, RequestValidation.MoneyDecimals, RequestValidation.UnitCostTooManyDecimals);
        }
        RequestValidation.MaxDecimals(unitPrice, RequestValidation.MoneyDecimals, RequestValidation.UnitPriceTooManyDecimals);
    }

    private static string? ValidateFields(string name, decimal quantity, decimal unitCost, decimal unitPrice)
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            return "Name is required.";
        }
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
        // numeric(12,3) / numeric(12,2) column precision -- anything larger is a DB overflow (500).
        if (quantity > RequestValidation.MaxQuantity || unitCost > RequestValidation.MaxMoney
            || unitPrice > RequestValidation.MaxMoney)
        {
            return "Quantity, UnitCost or UnitPrice is too large.";
        }
        return null;
    }

    /// <summary>D3: null (404) when the part's job is not assigned to a calling mechanic.</summary>
    public async Task<JobPart?> GetByIdAsync(Guid jobPartId, CancellationToken ct = default)
    {
        var part = await jobParts.FindByIdAsync(jobPartId, ct);
        return part is null || !await accessScope.CanAccessJobAsync(part.JobId, ct) ? null : part;
    }

    /// <summary>D3: null (404) when the job is not assigned to a calling mechanic. Other roles
    /// keep the existing behaviour (an unknown / cross-tenant job yields an empty list).</summary>
    public async Task<IReadOnlyList<JobPart>?> ListByJobIdAsync(Guid jobId, CancellationToken ct = default) =>
        await accessScope.CanAccessJobAsync(jobId, ct) ? await jobParts.ListByJobIdAsync(jobId, ct) : null;

    private static HashSet<string> Set(params string[] values) => new(values, StringComparer.Ordinal);
}
