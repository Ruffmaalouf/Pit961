using GarageOS.Application.Abstractions;
using GarageOS.Domain.Entities;
using Microsoft.EntityFrameworkCore;

namespace GarageOS.Infrastructure.Data.Estimates;

/// <summary>Read-only estimate lookups (always AsNoTracking). Never mutates -- all estimate
/// writes stay in EstimateMutationRepository.</summary>
public sealed class EstimateQueryRepository(AppDbContext db) : IEstimateQueryRepository
{
    public Task<bool> HasApprovedActiveEstimateAsync(Guid jobId, CancellationToken ct = default) =>
        db.Estimates.AsNoTracking().AnyAsync(
            e => e.JobId == jobId && (e.Status == "approved" || e.Status == "partially_approved"), ct);

    public Task<Estimate?> FindApprovedActiveEstimateAsync(Guid jobId, CancellationToken ct = default) =>
        db.Estimates.AsNoTracking()
            .Where(e => e.JobId == jobId && (e.Status == "approved" || e.Status == "partially_approved"))
            .OrderByDescending(e => e.RevisionNumber).ThenByDescending(e => e.CreatedAt)
            .FirstOrDefaultAsync(ct);

    public Task<int> CountApprovedActiveEstimatesAsync(Guid jobId, CancellationToken ct = default) =>
        db.Estimates.AsNoTracking()
            .CountAsync(e => e.JobId == jobId && (e.Status == "approved" || e.Status == "partially_approved"), ct);

    public async Task<IReadOnlyList<EstimateItem>> GetItemsAsync(Guid estimateId, CancellationToken ct = default) =>
        await db.EstimateItems.AsNoTracking()
            .Where(i => i.EstimateId == estimateId)
            .OrderBy(i => i.SortOrder).ThenBy(i => i.Id)
            .ToListAsync(ct);

    public Task<Estimate?> FindForInvoicingWithShareLockAsync(Guid estimateId, CancellationToken ct = default) =>
        // Interpolated FromSql = a parameterised query. xmin is selected explicitly because
        // SELECT * never returns Postgres system columns and the entity maps it. EF composes
        // the tenant query filter around this SQL, so another garage's row is never returned.
        db.Estimates
            .FromSql($"SELECT *, xmin FROM estimates WHERE id = {estimateId} FOR SHARE")
            .AsNoTracking()
            .SingleOrDefaultAsync(ct);
}
