using GarageOS.Application.Abstractions;
using GarageOS.Application.Common;
using GarageOS.Domain.Common;
using GarageOS.Domain.Entities;
using Microsoft.EntityFrameworkCore;

namespace GarageOS.Infrastructure.Data.Estimates;

/// <summary>
/// WP-5 brief §7/§8, extended P2-WP4. The single Infrastructure class permitted to mutate
/// Estimate/EstimateItem rows -- enforced by EstimateMutationBoundaryTests' source-scan
/// (GarageOS.Tests.Unit.Architecture). This is the one allow-listed file in that scan.
///
/// FindByIdAsync deliberately uses AsNoTracking, and every write method deliberately
/// re-fetches its OWN tracked instance rather than accepting the caller's AsNoTracking()
/// copy back. This closes a real EF Core sharp edge: if FindByIdAsync returned a TRACKED
/// entity and some unrelated caller mutated its properties in memory without persisting,
/// EF's ambient change tracking could silently flush that dangling mutation the next time
/// ANY SaveChangesAsync ran on the same per-request AppDbContext instance -- a bypass
/// vector no source-scan regex could ever catch, since it involves no suspicious call-site
/// text at all. AsNoTracking on the read side plus a fresh tracked re-fetch here closes it
/// structurally instead. Do not remove AsNoTracking from FindByIdAsync/ListByJobIdAsync/
/// GetItemsAsync, and do not hold a tracked Estimate/EstimateItem instance across calls
/// within this class.
/// </summary>
public sealed class EstimateMutationRepository(AppDbContext db) : IEstimateMutationRepository
{
    public Task<Estimate?> FindByIdAsync(Guid estimateId, CancellationToken ct = default) =>
        db.Estimates.AsNoTracking().SingleOrDefaultAsync(e => e.Id == estimateId, ct);

    public async Task<IReadOnlyList<Estimate>> ListByJobIdAsync(Guid jobId, CancellationToken ct = default) =>
        await db.Estimates.AsNoTracking()
            .Where(e => e.JobId == jobId)
            .OrderBy(e => e.RevisionNumber)
            .ToListAsync(ct);

    public async Task<IReadOnlyList<EstimateItem>> GetItemsAsync(Guid estimateId, CancellationToken ct = default) =>
        await db.EstimateItems.AsNoTracking()
            .Where(i => i.EstimateId == estimateId)
            .OrderBy(i => i.SortOrder)
            .ToListAsync(ct);

    public async Task<Estimate> InsertAsync(
        Estimate estimate, IReadOnlyList<EstimateItem> items, CancellationToken ct = default)
    {
        estimate.Subtotal = ComputeSubtotal(items);
        estimate.Total = estimate.Subtotal + estimate.TaxAmount;

        db.Estimates.Add(estimate);
        foreach (var item in items)
        {
            item.EstimateId = estimate.Id;
            item.GarageId = estimate.GarageId;
            db.EstimateItems.Add(item);
        }

        await db.SaveChangesAsync(ct);
        return estimate;
    }

    public async Task UpdateDiscountAsync(
        Guid estimateId, decimal expectedSubtotal, decimal discountPercent, decimal discountAmount, decimal total,
        CancellationToken ct = default)
    {
        var estimate = await db.Estimates.SingleAsync(e => e.Id == estimateId, ct);
        // Re-verify, on this tracked re-read, the state the service computed the discount
        // from (see EnsureExpectedState): still draft, and the same subtotal -- a concurrent
        // item replace would otherwise leave a discount amount computed from stale figures.
        EnsureExpectedState(estimate, "draft");
        if (estimate.Subtotal != expectedSubtotal)
        {
            throw new EstimateConcurrencyConflictException(estimateId);
        }

        estimate.DiscountPercent = discountPercent;
        estimate.DiscountAmount = discountAmount;
        estimate.Total = total;
        estimate.UpdatedAt = DateTimeOffset.UtcNow;
        await SaveOrThrowConflictAsync(estimateId, ct);
    }

    public async Task UpdateApprovalRoutingStatusAsync(
        Guid estimateId, string expectedStatus, EstimateFigures? expectedFigures, string status,
        CancellationToken ct = default)
    {
        var estimate = await db.Estimates.SingleAsync(e => e.Id == estimateId, ct);
        // Submit: the $500 routing decision was computed from expectedFigures -- if the
        // amounts moved since (a concurrent item replace or discount), that decision is stale
        // and must not be applied (Owner Decision #2). Owner clear: still pending.
        EnsureExpectedState(estimate, expectedStatus);
        if (expectedFigures is not null
            && (estimate.Subtotal != expectedFigures.Subtotal
                || estimate.DiscountAmount != expectedFigures.DiscountAmount
                || estimate.Total != expectedFigures.Total))
        {
            throw new EstimateConcurrencyConflictException(estimateId);
        }

        estimate.Status = status;
        if (status == "sent")
        {
            // Both ways an estimate becomes "sent" (direct submit, and the Owner clearing
            // pending_owner_approval) flow through here, so this is the one place SentAt
            // needs to be recorded.
            estimate.SentAt = DateTimeOffset.UtcNow;
        }
        estimate.UpdatedAt = DateTimeOffset.UtcNow;
        await SaveOrThrowConflictAsync(estimateId, ct);
    }

    public async Task<Estimate> ReplaceItemsAsync(
        Guid estimateId, IReadOnlyList<EstimateItem> items, bool preserveStoredCost, CancellationToken ct = default)
    {
        var estimate = await db.Estimates.SingleAsync(e => e.Id == estimateId, ct);
        EnsureExpectedState(estimate, "draft");

        var existingItems = await db.EstimateItems
            .Where(i => i.EstimateId == estimateId)
            .ToListAsync(ct);
        var existingById = existingItems.ToDictionary(i => i.Id);
        var finalItems = new List<EstimateItem>(items.Count);

        foreach (var item in items)
        {
            if (existingById.Remove(item.Id, out var existing))
            {
                // Matched line: updated in place (same Id, same tracked row). A caller who
                // cannot see cost keeps the STORED cost read here, inside this write -- but
                // only while the line is still the same item: if its type or part number
                // changed, the stored cost belonged to a different item, so it is treated as
                // a new line (cost 0) for a cost-blind caller; a manager re-enters the cost.
                // (A missing and an empty part number count as the same.)
                var sameItem = existing.Type == item.Type
                    && string.Equals(existing.PartNumber ?? string.Empty, item.PartNumber ?? string.Empty, StringComparison.Ordinal);
                if (preserveStoredCost && !sameItem)
                {
                    existing.UnitCost = 0m;
                }
                existing.Type = item.Type;
                existing.Description = item.Description;
                existing.PartNumber = item.PartNumber;
                existing.Quantity = item.Quantity;
                existing.UnitPrice = item.UnitPrice;
                existing.SortOrder = item.SortOrder;
                if (!preserveStoredCost)
                {
                    existing.UnitCost = item.UnitCost;
                }
                finalItems.Add(existing);
                continue;
            }

            if (existingItems.Any(e => e.Id == item.Id))
            {
                // The same id twice in one request -- the service rejects this with a 400;
                // fail closed here too rather than inserting a duplicate key.
                throw new RequestValidationException("Each estimate item id may appear only once.");
            }

            if (preserveStoredCost)
            {
                item.UnitCost = 0m; // a new line from a cost-blind caller never carries cost
            }
            item.EstimateId = estimateId;
            item.GarageId = estimate.GarageId;
            item.ApprovalStatus = "pending";
            db.EstimateItems.Add(item);
            finalItems.Add(item);
        }

        // Lines the request no longer lists.
        db.EstimateItems.RemoveRange(existingById.Values);

        estimate.Subtotal = ComputeSubtotal(finalItems);
        estimate.DiscountAmount = 0; // a changed item list invalidates any prior discount
        estimate.DiscountPercent = 0;
        estimate.Total = estimate.Subtotal + estimate.TaxAmount;
        estimate.UpdatedAt = DateTimeOffset.UtcNow;

        await SaveOrThrowConflictAsync(estimateId, ct);
        return estimate;
    }

    public async Task<Estimate> RecordCustomerApprovalAsync(
        Guid estimateId, string status, string approvalMethod, string? approvedByName,
        IReadOnlySet<Guid>? approvedItemIds, CancellationToken ct = default)
    {
        var estimate = await db.Estimates.SingleAsync(e => e.Id == estimateId, ct);
        EnsureExpectedState(estimate, "sent");
        estimate.Status = status;
        estimate.ApprovalMethod = approvalMethod;
        estimate.ApprovedByName = approvedByName;
        estimate.ApprovedAt = DateTimeOffset.UtcNow;
        estimate.UpdatedAt = DateTimeOffset.UtcNow;

        // Fix round (contract §2): the per-line outcome, written in the same SaveChanges.
        var items = await db.EstimateItems.Where(i => i.EstimateId == estimateId).ToListAsync(ct);
        foreach (var item in items)
        {
            item.ApprovalStatus = status switch
            {
                "approved" => "approved",
                "partially_approved" when approvedItemIds is not null && approvedItemIds.Contains(item.Id) => "approved",
                _ => "rejected",
            };
        }
        await SaveOrThrowConflictAsync(estimateId, ct);
        return estimate;
    }

    public async Task<Estimate> CreateRevisionAsync(
        Guid parentEstimateId, Guid createdBy, CancellationToken ct = default)
    {
        var parent = await db.Estimates.SingleAsync(e => e.Id == parentEstimateId, ct);

        // Repository-level defense-in-depth, mirroring JobMutationRepository.
        // TransitionStatusAsync's explicit fromStatus compare-and-swap: EstimateManagementService.
        // CreateRevisionAsync already checks this before calling here, but that check and
        // this fetch are two separate reads -- a second caller whose own read landed AFTER
        // a first caller's commit already flipped this row to "superseded" would otherwise
        // sail straight through xmin's optimistic check (its own fresh SingleAsync above
        // captures the CURRENT, already-superseded row's xmin, so the later UPDATE's
        // xmin-guarded WHERE clause would still match). xmin alone only catches two writers
        // racing from the SAME pre-commit snapshot; it does not catch a writer that reads
        // fresh, but stale-relative-to-business-state, data. This explicit check closes
        // that gap deterministically, not just when the two calls happen to overlap in
        // real time.
        if (parent.Status == "superseded")
        {
            throw new EstimateConcurrencyConflictException(parentEstimateId);
        }

        // Residual QA finding (revision lost update): the carried lines are built HERE, from
        // the parent's items read after the tracked parent re-read above and committed in the
        // same SaveChanges that supersedes the parent -- never from an earlier read in the
        // service. Every item replace also updates the parent row (Subtotal/UpdatedAt) in the
        // same commit, so a replace that commits after the parent re-read changes the
        // parent's xmin and this save becomes a 409; one that committed before it is already
        // visible to the items read below. Either way the revision never carries stale lines.
        var parentItems = await db.EstimateItems.AsNoTracking()
            .Where(i => i.EstimateId == parentEstimateId)
            .OrderBy(i => i.SortOrder)
            .ToListAsync(ct);
        var carriedItems = parentItems
            .Select(i => new EstimateItem
            {
                Type = i.Type,
                Description = i.Description,
                PartNumber = i.PartNumber,
                Quantity = i.Quantity,
                UnitCost = i.UnitCost,
                UnitPrice = i.UnitPrice,
                ApprovalStatus = "pending", // a new revision restarts the customer decision
                SortOrder = i.SortOrder,
            })
            .ToList();

        var revision = new Estimate
        {
            GarageId = parent.GarageId,
            JobId = parent.JobId,
            Type = parent.Type,
            ParentEstimateId = parent.Id,
            RevisionNumber = parent.RevisionNumber + 1,
            Status = "draft",
            TaxAmount = parent.TaxAmount,
            Notes = parent.Notes,
            CreatedBy = createdBy, // the user creating the revision, not the parent's author
        };
        revision.Subtotal = ComputeSubtotal(carriedItems);
        revision.Total = revision.Subtotal + revision.TaxAmount;

        parent.Status = "superseded";
        parent.UpdatedAt = DateTimeOffset.UtcNow;

        db.Estimates.Add(revision);
        foreach (var item in carriedItems)
        {
            item.EstimateId = revision.Id;
            item.GarageId = revision.GarageId;
            db.EstimateItems.Add(item);
        }

        // One SaveChangesAsync -- the parent's supersede-write and the new revision's
        // insert commit atomically together, or neither does. The parent update is the
        // concurrency-checked half (its captured xmin from the SingleAsync above), so a
        // losing concurrent CreateRevisionAsync call against the same parent throws here
        // before either the parent's Status flip or the new revision row is persisted.
        await SaveOrThrowConflictAsync(parentEstimateId, ct);
        return revision;
    }

    /// <summary>
    /// Security re-verification (check-then-write race): the services validate business state
    /// on an untracked read, and every write method re-fetches the row. xmin alone only
    /// rejects a writer whose re-fetch saw the SAME version another writer then changed; it
    /// does not reject a writer whose re-fetch is fresh but no longer in the state the
    /// service's decision was based on. So each write re-verifies that state here, on its
    /// tracked re-read, before mutating (as CreateRevisionAsync already does). Two writers
    /// that both pass this check still cannot both commit: each UPDATE carries the re-read
    /// xmin in its WHERE clause, and under READ COMMITTED Postgres re-evaluates that WHERE
    /// against the latest committed version after waiting on any concurrent writer, so the
    /// second UPDATE matches 0 rows and SaveOrThrowConflictAsync turns it into a 409.
    /// </summary>
    private static void EnsureExpectedState(Estimate estimate, string expectedStatus)
    {
        if (estimate.Status != expectedStatus)
        {
            throw new EstimateConcurrencyConflictException(estimate.Id);
        }
    }

    /// <summary>Fix round (QA M4): the sum of the ROUNDED line totals (MoneyRounding), so the
    /// stored subtotal always equals the sum of the displayed lines.</summary>
    private static decimal ComputeSubtotal(IReadOnlyList<EstimateItem> items) =>
        MoneyRounding.Subtotal(items.Select(i => (i.Quantity, i.UnitPrice)));

    /// <summary>
    /// Wraps SaveChangesAsync's DbUpdateConcurrencyException (thrown when a row's xmin,
    /// captured by one of this class's SingleAsync re-fetches above, no longer matches at
    /// UPDATE time because a concurrent write already changed it) into
    /// EstimateConcurrencyConflictException -- keeps the EF Core exception type from
    /// leaking out of GarageOS.Infrastructure, mirroring JobMutationRepository's equivalent
    /// wrapping for Job.
    /// </summary>
    private async Task SaveOrThrowConflictAsync(Guid estimateId, CancellationToken ct)
    {
        try
        {
            await db.SaveChangesAsync(ct);
        }
        catch (DbUpdateConcurrencyException)
        {
            throw new EstimateConcurrencyConflictException(estimateId);
        }
    }
}
