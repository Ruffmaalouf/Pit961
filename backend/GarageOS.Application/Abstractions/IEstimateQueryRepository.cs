using GarageOS.Domain.Entities;

namespace GarageOS.Application.Abstractions;

/// <summary>
/// Narrow READ-ONLY estimate port for services that must consult Estimate state without
/// being allowed to write estimates (JobStatusService -- the single arbiter of job
/// approval -- and InvoiceService, which copies totals from the approved revision). All
/// writes remain exclusively behind IEstimateMutationRepository.
/// </summary>
public interface IEstimateQueryRepository
{
    /// <summary>True if the job has an active (non-superseded) estimate whose status is
    /// "approved" or "partially_approved". Tenant-filtered by the global query filter.</summary>
    Task<bool> HasApprovedActiveEstimateAsync(Guid jobId, CancellationToken ct = default);

    /// <summary>P2-WP6: the job's active estimate revision with status "approved" or
    /// "partially_approved" (highest revision number if, abnormally, more than one), or
    /// null. A superseded revision is never returned -- its status is "superseded".
    /// AsNoTracking, tenant-filtered.</summary>
    Task<Estimate?> FindApprovedActiveEstimateAsync(Guid jobId, CancellationToken ct = default);

    /// <summary>Fix round (contract §2): how many active revisions of the job are
    /// approved/partially_approved -- invoicing requires exactly one.</summary>
    Task<int> CountApprovedActiveEstimatesAsync(Guid jobId, CancellationToken ct = default);

    /// <summary>Fix round: the estimate's lines, ordered by SortOrder then Id. AsNoTracking,
    /// tenant-filtered.</summary>
    Task<IReadOnlyList<EstimateItem>> GetItemsAsync(Guid estimateId, CancellationToken ct = default);

    /// <summary>
    /// Fix round (Security L, invoice/re-quote race): re-reads the estimate row with a
    /// <c>FOR SHARE</c> row lock (parameterised, tenant-filtered by the global query filter) --
    /// must be called inside the invoice-generation transaction. A concurrent revision
    /// (which UPDATEs this row to "superseded") blocks until that transaction ends, and a
    /// revision that committed before the lock is visible here. Read-only: the row is never
    /// modified through this port.
    /// </summary>
    Task<Estimate?> FindForInvoicingWithShareLockAsync(Guid estimateId, CancellationToken ct = default);
}
