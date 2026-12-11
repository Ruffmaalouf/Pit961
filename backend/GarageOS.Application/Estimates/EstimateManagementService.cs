using GarageOS.Application.Abstractions;
using GarageOS.Application.Common;
using GarageOS.Domain.Common;
using GarageOS.Domain.Entities;

namespace GarageOS.Application.Estimates;

/// <summary>Fix round (Security H-1): <c>Id</c> optionally names an existing item of the same
/// estimate; <c>UnitCost</c> is required only for callers who may see cost and is ignored
/// for everyone else.</summary>
public sealed record EstimateItemFields(
    string Type, string Description, string? PartNumber, decimal Quantity, decimal? UnitCost,
    decimal UnitPrice, int SortOrder, Guid? Id = null);

/// <summary>Fix round: 400 titles for the estimate item / customer-decision rules.</summary>
public static class EstimateMessages
{
    public const string ItemIdNotInEstimate = "An estimate item id is not part of this estimate.";
    public const string DuplicateItemId = "Each estimate item id may appear only once.";
    public const string UnitCostRequired = "Item unit cost is required.";
    public const string ApprovedLinesRequired = "Select the lines the customer approved.";
    public const string ApprovedLineNotInEstimate = "An approved line is not part of this estimate.";
    public const string PartialApprovalNeedsDeclinedLine =
        "A partial approval must leave at least one line declined — record a full approval instead.";
}

public sealed record CreateEstimateFields(Guid JobId, string Type, string? Notes, IReadOnlyList<EstimateItemFields> Items);

public enum EstimateMutationOutcome
{
    Ok, JobNotFound, ParentEstimateNotFound, Superseded, Conflict, NotFound,

    /// The estimate exists, is not superseded, but is no longer in a state this mutation
    /// may touch (P2-WP4 QA gate B1 / Owner Decision #3) -- e.g. items/discount can only be
    /// changed while still "draft"; a customer decision can only be recorded while "sent".
    /// Distinct from Superseded so the message can say exactly what's wrong ("already
    /// submitted -- create a new revision" vs "superseded by a newer revision"), while both
    /// map to the same "this cannot be changed in place" HTTP outcome per endpoint.
    Locked,

    /// RecordCustomerApprovalAsync's `decision` failed the {approved, partially_approved,
    /// rejected} allow-list (P2-WP4 QA gate B2) -- never reaches the repository, never
    /// touches Estimate.Status.
    InvalidDecision,
}

public sealed class EstimateMutationResult
{
    public EstimateMutationOutcome Outcome { get; }
    public Estimate? Estimate { get; }
    public string? ErrorMessage { get; }

    private EstimateMutationResult(EstimateMutationOutcome outcome, Estimate? estimate, string? errorMessage = null)
    {
        Outcome = outcome;
        Estimate = estimate;
        ErrorMessage = errorMessage;
    }

    public static EstimateMutationResult Ok(Estimate estimate) => new(EstimateMutationOutcome.Ok, estimate);
    public static EstimateMutationResult JobNotFound() => new(EstimateMutationOutcome.JobNotFound, null);
    public static EstimateMutationResult ParentEstimateNotFound() => new(EstimateMutationOutcome.ParentEstimateNotFound, null);
    public static EstimateMutationResult Superseded() => new(EstimateMutationOutcome.Superseded, null);
    public static EstimateMutationResult Conflict() => new(EstimateMutationOutcome.Conflict, null);
    public static EstimateMutationResult NotFound() => new(EstimateMutationOutcome.NotFound, null);
    public static EstimateMutationResult Locked(string reason) => new(EstimateMutationOutcome.Locked, null, reason);
    public static EstimateMutationResult InvalidDecision(string reason) => new(EstimateMutationOutcome.InvalidDecision, null, reason);
}

/// <summary>
/// P2-WP4. Non-financial-decision Estimate CRUD -- creation, item editing, revisioning, and
/// recording a customer's approval/rejection -- deliberately separate from
/// EstimateDiscountService (owns DiscountAmount/Total) and EstimateApprovalService (owns
/// the send/approve threshold routing and the Owner's clear action), mirroring
/// JobManagementService's split from JobStatusService. All four services share ONE
/// IEstimateMutationRepository, each owning a disjoint, explicitly-documented set of
/// guarded columns -- no two of these services ever write the same column.
///
/// CreateEstimateFields/EstimateItemFields carry no Subtotal/Total/DiscountAmount/Status
/// property at all -- the same "there is nothing for a malicious or buggy payload to
/// override, because the DTO shape itself doesn't carry the field" pattern
/// CreateJobFields/CreateCustomerFields already establish. The backend computes Subtotal
/// from the submitted items every time; nothing here ever trusts a client-supplied total.
/// </summary>
public sealed class EstimateManagementService(
    IEstimateMutationRepository estimates,
    IJobQueryRepository jobsRead,
    ICurrentTenant currentTenant)
{
    /// <summary>Matches ck_estimate_items_type exactly (EstimateItemConfiguration.cs).</summary>
    private static readonly HashSet<string> AllowedItemTypes =
        new(StringComparer.Ordinal) { "part", "labor", "service", "misc" };

    /// <summary>Validates every item against the DB CHECK/NOT NULL/precision rules so bad
    /// input is a 400 here instead of a constraint violation (500) at SaveChanges.</summary>
    private static void ValidateItems(IReadOnlyList<EstimateItemFields> items, bool callerCanSeeCost)
    {
        decimal subtotal = 0;
        var seenIds = new HashSet<Guid>();
        foreach (var item in items)
        {
            if (!AllowedItemTypes.Contains(item.Type))
            {
                throw new RequestValidationException(
                    "Item type must be one of: part, labor, service, misc.");
            }
            RequestValidation.Required(item.Description, "Item description");
            // R3: free-text caps.
            RequestValidation.MaxLength(item.Description, TextLimits.MaxItemDescriptionLength, "Item description");
            RequestValidation.MaxLength(item.PartNumber, TextLimits.MaxPartNumberLength, "Item part number");
            RequestValidation.PositiveQuantity(item.Quantity, "Item quantity");
            RequestValidation.MaxDecimals(item.Quantity, RequestValidation.QuantityDecimals, RequestValidation.QuantityTooManyDecimals); // R2
            // Fix round (Security H-1): cost is only validated (and required) for a caller
            // who can see it; for anyone else it is ignored entirely.
            if (callerCanSeeCost)
            {
                if (item.UnitCost is not { } unitCost)
                {
                    throw new RequestValidationException(EstimateMessages.UnitCostRequired);
                }
                RequestValidation.Money(unitCost, "Item unit cost");
                RequestValidation.MaxDecimals(unitCost, RequestValidation.MoneyDecimals, RequestValidation.UnitCostTooManyDecimals); // R2
            }
            RequestValidation.Money(item.UnitPrice, "Item unit price");
            RequestValidation.MaxDecimals(item.UnitPrice, RequestValidation.MoneyDecimals, RequestValidation.UnitPriceTooManyDecimals); // R2
            if (item.Id is { } id && !seenIds.Add(id))
            {
                throw new RequestValidationException(EstimateMessages.DuplicateItemId);
            }
            subtotal += MoneyRounding.LineTotal(item.Quantity, item.UnitPrice);
        }

        if (subtotal > RequestValidation.MaxMoney)
        {
            throw new RequestValidationException("The estimate total is too large.");
        }
    }

    public async Task<EstimateMutationResult> CreateAsync(CreateEstimateFields fields, CancellationToken ct = default)
    {
        RequestValidation.EnsureRole(currentTenant, RoleSets.FrontDesk, "Estimate.Create");
        RequestValidation.Required(fields.Type, "Estimate type");
        RequestValidation.MaxLength(fields.Type, TextLimits.MaxEstimateTypeLength, "Estimate type"); // R3
        RequestValidation.MaxLength(fields.Notes, TextLimits.MaxNotesLength, "Estimate notes"); // R3
        // D5: estimate cost is owner/accountant-only; a manager takes the cost-blind write path.
        var canSeeCost = MoneyVisibility.CanSeeEstimateCost(currentTenant.Role);
        ValidateItems(fields.Items, canSeeCost);

        // A brand-new estimate has no items yet, so no supplied item id can belong to it.
        if (fields.Items.Any(i => i.Id is not null))
        {
            throw new RequestValidationException(EstimateMessages.ItemIdNotInEstimate);
        }

        var job = await jobsRead.FindByIdAsync(fields.JobId, ct);
        if (job is null)
        {
            return EstimateMutationResult.JobNotFound();
        }

        // Defense-in-depth, mirroring JobManagementService.CreateAsync's precedent for its
        // own parent references.
        TenantGuard.EnsureOwned(job.GarageId, currentTenant);

        var estimate = new Estimate
        {
            GarageId = currentTenant.GarageId,
            JobId = fields.JobId,
            Type = fields.Type,
            Notes = fields.Notes,
            CreatedBy = currentTenant.UserId,
            // Status/Subtotal/DiscountAmount/Total are never set from client input here --
            // Status keeps the entity default ("draft"); Subtotal/Total are computed by
            // IEstimateMutationRepository.InsertAsync from the items below.
        };
        // Fix round (Security H-1): a caller who cannot see cost cannot set it -- new lines
        // store 0 whatever was sent.
        var items = fields.Items.Select(f => ToItem(f, canSeeCost)).ToList();

        var inserted = await estimates.InsertAsync(estimate, items, ct);
        return EstimateMutationResult.Ok(inserted);
    }

    public async Task<EstimateMutationResult> ReplaceItemsAsync(
        Guid estimateId, IReadOnlyList<EstimateItemFields> itemFields, CancellationToken ct = default)
    {
        RequestValidation.EnsureRole(currentTenant, RoleSets.FrontDesk, "Estimate.ReplaceItems");
        // D5: estimate cost is owner/accountant-only; a manager takes the cost-blind write path.
        var canSeeCost = MoneyVisibility.CanSeeEstimateCost(currentTenant.Role);
        ValidateItems(itemFields, canSeeCost);

        var existing = await estimates.FindByIdAsync(estimateId, ct);
        if (existing is null)
        {
            return EstimateMutationResult.NotFound();
        }

        TenantGuard.EnsureOwned(existing.GarageId, currentTenant);

        if (existing.Status == "superseded")
        {
            return EstimateMutationResult.Superseded();
        }

        // P2-WP4 QA gate B1 / Owner Decision #3: item edits are only meaningful while the
        // estimate is still "draft" -- once submitted (sent/pending_owner_approval) or
        // decided by the customer (approved/partially_approved/rejected), the numbers the
        // recipient is looking at must not silently change under them. A re-quote goes
        // through CreateRevisionAsync instead, which creates a fresh, independently
        // trackable "draft" and supersedes this one. Mirrors
        // EstimateDiscountService.ApplyDiscountAsync's identical draft-only gate.
        if (existing.Status != "draft")
        {
            return EstimateMutationResult.Locked(
                "This estimate has already been submitted and its items can no longer be edited directly. Create a new revision to change items.");
        }

        // Fix round (Security H-1): a supplied item id must name a line of THIS estimate.
        var existingIds = (await estimates.GetItemsAsync(estimateId, ct)).Select(i => i.Id).ToHashSet();
        if (itemFields.Any(f => f.Id is { } id && !existingIds.Contains(id)))
        {
            throw new RequestValidationException(EstimateMessages.ItemIdNotInEstimate);
        }

        try
        {
            // For a caller who cannot see cost, the repository keeps each matched line's
            // STORED cost (re-read inside its own write, so a concurrent manager edit is not
            // overwritten with a stale value) and stores 0 for new lines, so the advisor's
            // redacted view can never SET a cost. It can reset one to 0, by design: changing a
            // matched line's type or part number makes it a different item, so its stored cost
            // no longer applies and is cleared for a manager to re-enter. Removing a line also
            // removes its cost.
            var updated = await estimates.ReplaceItemsAsync(
                estimateId, itemFields.Select(f => ToItem(f, canSeeCost)).ToList(),
                preserveStoredCost: !canSeeCost, ct);
            return EstimateMutationResult.Ok(updated);
        }
        catch (Application.Common.EstimateConcurrencyConflictException)
        {
            return EstimateMutationResult.Conflict();
        }
    }

    private static readonly HashSet<string> AllowedCustomerDecisions =
        new(StringComparer.Ordinal) { "approved", "partially_approved", "rejected" };

    public async Task<EstimateMutationResult> RecordCustomerApprovalAsync(
        Guid estimateId, string decision, string approvalMethod, string? approvedByName,
        IReadOnlyList<Guid>? approvedItemIds = null, CancellationToken ct = default)
    {
        RequestValidation.EnsureRole(currentTenant, RoleSets.FrontDesk, "Estimate.RecordCustomerApproval");
        RequestValidation.Required(approvalMethod, "Approval method");
        RequestValidation.MaxLength(approvalMethod, TextLimits.MaxApprovalMethodLength, "Approval method");
        RequestValidation.MaxLength(approvedByName, TextLimits.MaxApprovedByNameLength, "Approved by name");

        // P2-WP4 QA gate B2: `decision` is client input, not an authoritative Status value
        // -- it must be exactly one of the three real customer-decision outcomes before it
        // is allowed anywhere near Estimate.Status. Checked before the estimate lookup so a
        // garbage value is rejected the same way regardless of which estimate ID it's
        // pointed at (mirrors JobStatusService.TransitionAsync's not-found-before-role
        // ordering rationale: don't leak state through which check fires first for a
        // clearly-invalid request).
        if (!AllowedCustomerDecisions.Contains(decision))
        {
            return EstimateMutationResult.InvalidDecision(
                "decision must be one of: approved, partially_approved, rejected.");
        }

        // Fix round (contract §2): a partial approval must say WHICH lines were accepted.
        // Shape-only check, before the lookup, like the decision allow-list above.
        if (decision == "partially_approved" && (approvedItemIds is null || approvedItemIds.Count == 0))
        {
            throw new RequestValidationException(EstimateMessages.ApprovedLinesRequired);
        }

        var existing = await estimates.FindByIdAsync(estimateId, ct);
        if (existing is null)
        {
            return EstimateMutationResult.NotFound();
        }

        TenantGuard.EnsureOwned(existing.GarageId, currentTenant);

        if (existing.Status == "superseded")
        {
            return EstimateMutationResult.Superseded();
        }

        // P2-WP4 QA gate B1 / Owner Decision #3: a customer decision only makes sense
        // against an estimate that has actually been sent -- not a "draft" no one has seen
        // yet, not one still "pending_owner_approval" (the Owner hasn't cleared it to go
        // out), and not one that already carries an earlier customer decision
        // (approved/partially_approved/rejected) -- recording a second, different decision
        // over an existing one would silently overwrite history with no revision and no
        // audit trail. A changed decision after the fact goes through CreateRevisionAsync
        // (re-quote) like any other post-decision change.
        if (existing.Status != "sent")
        {
            return EstimateMutationResult.Locked(
                "This estimate is not awaiting a customer decision (it must be in \"sent\" status).");
        }

        // Fix round (contract §2): every listed line must belong to this estimate, and a
        // "partial" approval that covers every line is really a full approval.
        IReadOnlySet<Guid>? approvedLines = null;
        if (decision == "partially_approved")
        {
            var itemIds = (await estimates.GetItemsAsync(estimateId, ct)).Select(i => i.Id).ToHashSet();
            approvedLines = approvedItemIds!.ToHashSet();
            if (approvedLines.Any(id => !itemIds.Contains(id)))
            {
                throw new RequestValidationException(EstimateMessages.ApprovedLineNotInEstimate);
            }
            if (approvedLines.Count >= itemIds.Count)
            {
                throw new RequestValidationException(EstimateMessages.PartialApprovalNeedsDeclinedLine);
            }
        }

        // Customer approval and Owner approval are separate concepts (P2-WP4 order):
        // recording a customer decision never requires the Owner role, and never touches
        // pending_owner_approval -- it is entirely independent of that gate. The repository
        // also writes each item's ApprovalStatus (approved/rejected) in the same save.
        try
        {
            var updated = await estimates.RecordCustomerApprovalAsync(
                estimateId, decision, approvalMethod, approvedByName, approvedLines, ct);
            return EstimateMutationResult.Ok(updated);
        }
        catch (Application.Common.EstimateConcurrencyConflictException)
        {
            return EstimateMutationResult.Conflict();
        }
    }

    /// <summary>
    /// P2-WP4, Owner Decision #3. Creates a new revision from an existing Estimate
    /// (typically one already sent/approved and now needing a re-quote): the parent is
    /// marked superseded and immutable; the new revision starts as a fresh "draft" with
    /// both approval states reset (no ApprovalMethod/ApprovedByName/ApprovedAt carried
    /// forward, and Status is "draft" rather than "pending_owner_approval" -- owner
    /// approval restarts independently the next time this new revision is submitted). Item
    /// lines are carried forward as the new revision's starting point, re-editable via
    /// ReplaceItemsAsync before it is submitted again.
    /// </summary>
    public async Task<EstimateMutationResult> CreateRevisionAsync(Guid parentEstimateId, CancellationToken ct = default)
    {
        RequestValidation.EnsureRole(currentTenant, RoleSets.FrontDesk, "Estimate.CreateRevision");

        var parent = await estimates.FindByIdAsync(parentEstimateId, ct);
        if (parent is null)
        {
            // Also covers the cross-tenant ParentEstimateId case: FindByIdAsync is
            // tenant-scoped by AppDbContext's global query filter, so a real Estimate ID
            // belonging to a different garage returns null here, never leaking its
            // existence via a different status code than a genuine not-found (matches
            // TenantOwnershipException's own 404 mapping in GlobalExceptionHandler).
            return EstimateMutationResult.ParentEstimateNotFound();
        }

        // Defense-in-depth alongside the tenant-scoped read above.
        TenantGuard.EnsureOwned(parent.GarageId, currentTenant);

        if (parent.Status == "superseded")
        {
            return EstimateMutationResult.Superseded();
        }

        try
        {
            // The carried lines are copied by the repository from its own re-read of the
            // parent inside the superseding save (residual QA finding: building them here from
            // this untracked read let a concurrent item replace be silently lost).
            var revision = await estimates.CreateRevisionAsync(parentEstimateId, currentTenant.UserId, ct);
            return EstimateMutationResult.Ok(revision);
        }
        catch (Application.Common.EstimateConcurrencyConflictException)
        {
            // Someone else's concurrent CreateRevisionAsync (or a discount/approval write)
            // against the same parent already landed -- refuse rather than risk two
            // revisions both claiming the same RevisionNumber.
            return EstimateMutationResult.Conflict();
        }
    }

    // D3 (matrix: Mechanic = None on estimates): every estimate read is refused to a mechanic
    // with 403, before any lookup (the check depends only on the caller, so nothing about the
    // estimate's existence leaks). Mutations are already front-desk only.
    public Task<Estimate?> GetByIdAsync(Guid estimateId, CancellationToken ct = default)
    {
        RequestValidation.EnsureRole(currentTenant, RoleSets.NonMechanic, "Estimate.View");
        return estimates.FindByIdAsync(estimateId, ct);
    }

    public Task<IReadOnlyList<EstimateItem>> GetItemsAsync(Guid estimateId, CancellationToken ct = default)
    {
        RequestValidation.EnsureRole(currentTenant, RoleSets.NonMechanic, "Estimate.View");
        return estimates.GetItemsAsync(estimateId, ct);
    }

    public Task<IReadOnlyList<Estimate>> ListByJobIdAsync(Guid jobId, CancellationToken ct = default)
    {
        RequestValidation.EnsureRole(currentTenant, RoleSets.NonMechanic, "Estimate.View");
        return estimates.ListByJobIdAsync(jobId, ct);
    }

    private static EstimateItem ToItem(EstimateItemFields fields, bool callerCanSeeCost) => new()
    {
        Id = fields.Id ?? Guid.NewGuid(),
        Type = fields.Type,
        Description = fields.Description,
        PartNumber = fields.PartNumber,
        Quantity = fields.Quantity,
        UnitCost = callerCanSeeCost ? fields.UnitCost ?? 0m : 0m,
        UnitPrice = fields.UnitPrice,
        ApprovalStatus = "pending",
        SortOrder = fields.SortOrder,
    };
}
