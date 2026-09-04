using GarageOS.Application.Abstractions;
using GarageOS.Application.Common;
using GarageOS.Application.JobParts;
using GarageOS.Domain.Common;
using GarageOS.Domain.Entities;
using Microsoft.EntityFrameworkCore;

namespace GarageOS.Infrastructure.Data.JobParts;

/// <summary>
/// P2-WP5. The single Infrastructure class permitted to mutate JobPart rows -- enforced by
/// JobPartMutationBoundaryTests' source-scan (GarageOS.Tests.Unit.Architecture). This is the
/// one allow-listed file in that scan. Mirrors RepairTaskMutationRepository's
/// AsNoTracking-on-read / fresh-tracked-re-fetch-on-write pattern exactly.
/// </summary>
public sealed class JobPartMutationRepository(AppDbContext db) : IJobPartMutationRepository
{
    public Task<JobPart?> FindByIdAsync(Guid jobPartId, CancellationToken ct = default) =>
        db.JobParts.AsNoTracking().SingleOrDefaultAsync(p => p.Id == jobPartId, ct);

    public async Task<IReadOnlyList<JobPart>> ListByJobIdAsync(Guid jobId, CancellationToken ct = default) =>
        await db.JobParts.AsNoTracking()
            .Where(p => p.JobId == jobId)
            .OrderBy(p => p.CreatedAt)
            .ToListAsync(ct);

    public async Task<JobPart> InsertAsync(JobPart jobPart, CancellationToken ct = default)
    {
        db.JobParts.Add(jobPart);
        await db.SaveChangesAsync(ct);
        return jobPart;
    }

    public async Task<JobPart> UpdateFieldsAsync(
        Guid jobPartId, UpdateJobPartFields fields, CancellationToken ct = default)
    {
        var part = await db.JobParts.SingleAsync(p => p.Id == jobPartId, ct);
        part.Name = fields.Name;
        part.PartNumber = fields.PartNumber;
        part.Quantity = fields.Quantity;
        part.UnitCost = fields.UnitCost;
        part.UnitPrice = fields.UnitPrice;
        part.UpdatedAt = DateTimeOffset.UtcNow;
        // Deliberately never touches Status or any status-lifecycle timestamp/reason column
        // -- guarded by JobPartMutationBoundaryTests and UpdateJobPartFields' own shape.
        await SaveOrThrowConflictAsync(jobPartId, ct);
        return part;
    }

    public async Task<JobPart> TransitionStatusAsync(
        Guid jobPartId, string fromStatus, string toStatus, string? returnReason, string? issueNote,
        CancellationToken ct = default)
    {
        var part = await db.JobParts.SingleOrDefaultAsync(p => p.Id == jobPartId, ct);
        if (part is null)
        {
            throw new JobPartConcurrencyConflictException(jobPartId);
        }

        // Explicit compare-and-swap in addition to xmin -- same rationale as
        // RepairTaskMutationRepository.TransitionStatusAsync/JobMutationRepository.
        // TransitionStatusAsync.
        if (part.Status != fromStatus)
        {
            throw new JobPartConcurrencyConflictException(jobPartId);
        }

        part.Status = toStatus;
        part.UpdatedAt = DateTimeOffset.UtcNow;

        switch (toStatus)
        {
            case JobPartStatuses.Ordered:
                part.OrderedAt = DateTimeOffset.UtcNow;
                break;
            case JobPartStatuses.Arrived:
                part.ArrivedAt = DateTimeOffset.UtcNow;
                break;
            case JobPartStatuses.Installed:
                part.InstalledAt = DateTimeOffset.UtcNow;
                break;
            case JobPartStatuses.Returned:
                part.ReturnDate = DateOnly.FromDateTime(DateTime.UtcNow);
                part.ReturnReason = returnReason;
                break;
            case JobPartStatuses.IssueWrongPart:
            case JobPartStatuses.IssueDamaged:
                part.IssueNote = issueNote;
                break;
        }

        try
        {
            await db.SaveChangesAsync(ct);
        }
        catch (DbUpdateConcurrencyException)
        {
            throw new JobPartConcurrencyConflictException(jobPartId);
        }

        return part;
    }

    private async Task SaveOrThrowConflictAsync(Guid jobPartId, CancellationToken ct)
    {
        try
        {
            await db.SaveChangesAsync(ct);
        }
        catch (DbUpdateConcurrencyException)
        {
            throw new JobPartConcurrencyConflictException(jobPartId);
        }
    }
}
