using GarageOS.Application.Abstractions;
using GarageOS.Application.Common;
using GarageOS.Application.RepairTasks;
using GarageOS.Domain.Common;
using GarageOS.Domain.Entities;
using Microsoft.EntityFrameworkCore;

namespace GarageOS.Infrastructure.Data.RepairTasks;

/// <summary>
/// P2-WP5. The single Infrastructure class permitted to mutate RepairTask rows -- enforced
/// by RepairTaskMutationBoundaryTests' source-scan (GarageOS.Tests.Unit.Architecture). This
/// is the one allow-listed file in that scan.
///
/// FindByIdAsync/ListByJobIdAsync deliberately use AsNoTracking, and every write method
/// deliberately re-fetches its OWN tracked instance rather than accepting the caller's
/// AsNoTracking() copy back -- closes the same EF Core ambient-change-tracking sharp edge
/// EstimateMutationRepository's class doc comment documents in detail. Do not remove
/// AsNoTracking from the read methods, and do not hold a tracked RepairTask instance across
/// calls within this class.
/// </summary>
public sealed class RepairTaskMutationRepository(AppDbContext db) : IRepairTaskMutationRepository
{
    public Task<RepairTask?> FindByIdAsync(Guid repairTaskId, CancellationToken ct = default) =>
        db.RepairTasks.AsNoTracking().SingleOrDefaultAsync(t => t.Id == repairTaskId, ct);

    public async Task<IReadOnlyList<RepairTask>> ListByJobIdAsync(Guid jobId, CancellationToken ct = default) =>
        await db.RepairTasks.AsNoTracking()
            .Where(t => t.JobId == jobId)
            .OrderBy(t => t.SortOrder)
            .ToListAsync(ct);

    public async Task<RepairTask> InsertAsync(RepairTask repairTask, CancellationToken ct = default)
    {
        db.RepairTasks.Add(repairTask);
        await db.SaveChangesAsync(ct);
        return repairTask;
    }

    public async Task<RepairTask> UpdateFieldsAsync(
        Guid repairTaskId, UpdateRepairTaskFields fields, CancellationToken ct = default)
    {
        var task = await db.RepairTasks.SingleAsync(t => t.Id == repairTaskId, ct);
        task.Name = fields.Name;
        task.Description = fields.Description;
        task.AssignedMechanicId = fields.AssignedMechanicId;
        task.Outsourced = fields.Outsourced;
        task.OutsourceSupplier = fields.OutsourceSupplier;
        task.OutsourceCost = fields.OutsourceCost;
        task.SortOrder = fields.SortOrder;
        task.UpdatedAt = DateTimeOffset.UtcNow;
        // Deliberately never touches Status/StartedAt/CompletedAt -- guarded by
        // RepairTaskMutationBoundaryTests and UpdateRepairTaskFields' own shape (no Status
        // property).
        await SaveOrThrowConflictAsync(repairTaskId, ct);
        return task;
    }

    public async Task<RepairTask> TransitionStatusAsync(
        Guid repairTaskId, string fromStatus, string toStatus, CancellationToken ct = default,
        Guid? requiredAssignedMechanicId = null)
    {
        // Mirrors JobMutationRepository.TransitionStatusAsync's SingleOrDefaultAsync + null
        // check exactly: a concurrent transition that already moved this row out of scope
        // (not applicable here since RepairTask has no soft-delete filter, but kept for the
        // identical "never let a missing row surface as an unhandled 500" defense).
        var task = await db.RepairTasks.SingleOrDefaultAsync(t => t.Id == repairTaskId, ct);
        if (task is null)
        {
            throw new RepairTaskConcurrencyConflictException(repairTaskId);
        }

        // Explicit compare-and-swap in addition to xmin -- see
        // RepairTaskConcurrencyConflictException's doc comment for why both layers are
        // needed (mirrors JobMutationRepository.TransitionStatusAsync's identical
        // reasoning).
        if (task.Status != fromStatus)
        {
            throw new RepairTaskConcurrencyConflictException(repairTaskId);
        }

        // Own-task rule, re-checked on the row about to be written: a task reassigned to
        // someone else between the service's check and this write is a conflict, not a
        // status change on another mechanic's task. (A reassignment that commits after this
        // read is caught by the xmin check on save.)
        if (requiredAssignedMechanicId is not null && task.AssignedMechanicId != requiredAssignedMechanicId)
        {
            throw new RepairTaskConcurrencyConflictException(repairTaskId);
        }

        task.Status = toStatus;
        task.UpdatedAt = DateTimeOffset.UtcNow;

        if (toStatus == RepairTaskStatuses.InProgress && task.StartedAt is null)
        {
            task.StartedAt = DateTimeOffset.UtcNow;
        }
        else if (toStatus == RepairTaskStatuses.Completed)
        {
            task.CompletedAt = DateTimeOffset.UtcNow;
        }

        try
        {
            await db.SaveChangesAsync(ct);
        }
        catch (DbUpdateConcurrencyException)
        {
            throw new RepairTaskConcurrencyConflictException(repairTaskId);
        }

        return task;
    }

    /// <summary>Wraps SaveChangesAsync's DbUpdateConcurrencyException into
    /// RepairTaskConcurrencyConflictException -- keeps the EF Core exception type from
    /// leaking out of GarageOS.Infrastructure, mirroring EstimateMutationRepository's
    /// equivalent wrapping.</summary>
    private async Task SaveOrThrowConflictAsync(Guid repairTaskId, CancellationToken ct)
    {
        try
        {
            await db.SaveChangesAsync(ct);
        }
        catch (DbUpdateConcurrencyException)
        {
            throw new RepairTaskConcurrencyConflictException(repairTaskId);
        }
    }
}
