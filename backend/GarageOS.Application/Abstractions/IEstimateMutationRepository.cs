using GarageOS.Domain.Entities;

namespace GarageOS.Application.Abstractions;

/// <summary>The money figures a service decision was computed from, re-verified by the
/// repository on its tracked re-read (see UpdateApprovalRoutingStatusAsync).</summary>
public sealed record EstimateFigures(decimal Subtotal, decimal DiscountAmount, decimal Total)
{
    public static EstimateFigures Of(Estimate estimate) =>
        new(estimate.Subtotal, estimate.DiscountAmount, estimate.Total);
}

/// <summary>
/// WP-5 brief §7/§8, extended P2-WP4. The single authoritative write surface for
/// Estimate/EstimateItem rows. Guarded by EstimateMutationBoundaryTests
/// (GarageOS.Tests.Unit.Architecture) -- a source-scan architecture test proving no other
/// production file in the solution mutates the `estimates` table via a tracked update, bulk
/// update, Attach(), or raw SQL, and that no other file holds a tracked (non-AsNoTracking)
/// reference to an Estimates query at all -- which is why estimate *creation* (InsertAsync)
/// and revision creation must live here too, even though EstimateMutationBoundaryTests'
/// class doc comment notes Estimates.Add(...) itself isn't restricted by the bypass-pattern
/// test: the tracked-reference test still forces it into this one file.
/// </summary>
public interface IEstimateMutationRepository
{
    /// <summary>
    /// Tenant-filtered, read-only (AsNoTracking) lookup -- see EstimateMutationRepository's
    /// remarks for why AsNoTracking specifically matters here (it is part of the
    /// bypass-protection design, not an incidental performance choice).
    /// </summary>
    Task<Estimate?> FindByIdAsync(Guid estimateId, CancellationToken ct = default);

    /// <summary>Tenant-filtered (global query filter), AsNoTracking, ordered by
    /// RevisionNumber ascending -- every revision of every Estimate on a Job, oldest
    /// first.</summary>
    Task<IReadOnlyList<Estimate>> ListByJobIdAsync(Guid jobId, CancellationToken ct = default);

    /// <summary>Tenant-filtered (global query filter), AsNoTracking, ordered by SortOrder.</summary>
    Task<IReadOnlyList<EstimateItem>> GetItemsAsync(Guid estimateId, CancellationToken ct = default);

    /// <summary>
    /// P2-WP4. Inserts a brand-new draft Estimate together with its items in one
    /// SaveChangesAsync call. Subtotal/Total are computed here from the supplied items
    /// (Quantity * UnitPrice, summed) -- the caller (EstimateManagementService) must never
    /// pass a client-supplied Subtotal/Total/DiscountAmount/Status; the entity it passes in
    /// carries only client-suppliable fields (JobId, Type, Notes) plus GarageId/CreatedBy
    /// already resolved server-side.
    /// </summary>
    Task<Estimate> InsertAsync(Estimate estimate, IReadOnlyList<EstimateItem> items, CancellationToken ct = default);

    /// <summary>
    /// THE only method permitted to write Estimate.DiscountAmount/Estimate.Total. Callers
    /// outside EstimateDiscountService are a bypass-protection violation. Throws
    /// GarageOS.Application.Common.EstimateConcurrencyConflictException if the row's xmin
    /// changed since it was last read.
    /// </summary>
    /// Fix round: also stores the percent the amount was computed from (Estimate.DiscountPercent).
    /// Security re-verification: throws EstimateConcurrencyConflictException unless the row,
    /// re-read inside this write, is still "draft" with Subtotal == <paramref name="expectedSubtotal"/>.
    Task UpdateDiscountAsync(
        Guid estimateId, decimal expectedSubtotal, decimal discountPercent, decimal discountAmount, decimal total,
        CancellationToken ct = default);

    /// <summary>
    /// THE only method permitted to write Estimate.Status as part of the send/approve
    /// approval-threshold routing decision, or the Owner's explicit clear of
    /// pending_owner_approval (both are the same underlying "resolve the routing decision"
    /// concern -- see EstimateApprovalService.ClearOwnerApprovalAsync's remarks). Callers
    /// outside EstimateApprovalService are a bypass-protection violation. Throws
    /// EstimateConcurrencyConflictException if the row's xmin changed since it was last
    /// read.
    /// </summary>
    /// Security re-verification: throws EstimateConcurrencyConflictException unless the row,
    /// re-read inside this write, still has Status == <paramref name="expectedStatus"/> and
    /// (when <paramref name="expectedFigures"/> is given -- submit) the same Subtotal/
    /// DiscountAmount/Total the routing decision was computed from.
    Task UpdateApprovalRoutingStatusAsync(
        Guid estimateId, string expectedStatus, EstimateFigures? expectedFigures, string status,
        CancellationToken ct = default);

    /// <summary>
    /// P2-WP4. Replaces an Estimate's item list wholesale (delete-all-and-reinsert, the
    /// simplest correct model for an MVP quoting tool) and recomputes Subtotal from the new
    /// items. DiscountAmount is reset to 0 and Total recomputed to Subtotal + TaxAmount --
    /// changing line items invalidates any previously-applied percentage discount, so it is
    /// never silently carried forward; the caller must reapply it. Callers outside
    /// EstimateManagementService are a bypass-protection violation for the same reason as
    /// the two methods above. Throws EstimateConcurrencyConflictException if the row's xmin
    /// changed since it was last read.
    /// </summary>
    /// Fix round (Security H-1): items whose Id matches an existing line of the estimate update
    /// that line in place (keeping its Id); others are inserted; unmatched existing lines are
    /// deleted. When <paramref name="preserveStoredCost"/> is true (a caller who may not see
    /// cost) a matched line keeps its STORED UnitCost and a new line stores 0, whatever the
    /// supplied items carry. A matched line keeps its stored cost only while its Type and
    /// PartNumber are unchanged; otherwise it is treated as a new line (cost 0).
    /// Security re-verification: throws EstimateConcurrencyConflictException unless the row,
    /// re-read inside this write, is still "draft".
    Task<Estimate> ReplaceItemsAsync(
        Guid estimateId, IReadOnlyList<EstimateItem> items, bool preserveStoredCost, CancellationToken ct = default);

    /// <summary>
    /// THE only method permitted to write Estimate.Status/ApprovalMethod/ApprovedByName/
    /// ApprovedAt as a customer-approval outcome (approved/partially_approved/rejected) --
    /// a distinct concern from the send/approve threshold routing above per
    /// IEstimateMutationRepository's original WP-5 doc comment ("any FUTURE, unrelated
    /// status transition... MUST use a differently-named method"). Callers outside
    /// EstimateManagementService are a bypass-protection violation. Throws
    /// EstimateConcurrencyConflictException if the row's xmin changed since it was last
    /// read. Fix round (contract §2): also the only writer of EstimateItem.ApprovalStatus --
    /// "approved" marks every line approved, "rejected" every line rejected, and
    /// "partially_approved" marks the lines in <paramref name="approvedItemIds"/> approved and
    /// every other line rejected, in the same SaveChanges as the estimate row.
    /// Security re-verification: throws EstimateConcurrencyConflictException unless the row,
    /// re-read inside this write, is still "sent".
    /// </summary>
    Task<Estimate> RecordCustomerApprovalAsync(
        Guid estimateId, string status, string approvalMethod, string? approvedByName,
        IReadOnlySet<Guid>? approvedItemIds, CancellationToken ct = default);

    /// <summary>
    /// P2-WP4, Owner Decision #3. Marks the parent Estimate "superseded" and inserts a new
    /// revision row (ParentEstimateId = parent.Id, RevisionNumber = parent.RevisionNumber +
    /// 1, Status = "draft", approval fields reset to null) together with its carried-forward
    /// items, all in ONE SaveChangesAsync call -- atomic, and concurrency-checked on the
    /// parent's xmin. Two concurrent revision-creation attempts against the same parent can
    /// therefore never both succeed and produce duplicate RevisionNumbers: the loser's
    /// SaveChangesAsync throws EstimateConcurrencyConflictException (its captured parent
    /// xmin no longer matches), and nothing it staged -- including the new child row -- is
    /// persisted, since a failed SaveChangesAsync commits nothing. Callers outside
    /// EstimateManagementService are a bypass-protection violation.
    /// Residual QA finding (revision lost update): the carried-forward items are copied from
    /// the parent's CURRENT items inside this write (after its tracked parent re-read, in the
    /// same save), never supplied by the caller -- so an item replace committed after the
    /// caller's own read is either carried or makes this write a 409, never silently lost.
    /// </summary>
    Task<Estimate> CreateRevisionAsync(Guid parentEstimateId, Guid createdBy, CancellationToken ct = default);
}
