using GarageOS.Application.RepairTasks;
using GarageOS.Domain.Entities;

namespace GarageOS.Application.Abstractions;

/// <summary>
/// P2-WP5. The single authoritative write surface for RepairTask rows -- mirrors
/// IEstimateMutationRepository/IJobMutationRepository's shape. Guarded by
/// RepairTaskMutationBoundaryTests (GarageOS.Tests.Unit.Architecture) -- a source-scan
/// architecture test proving no other production file in the solution mutates the
/// `repair_tasks` table via a tracked update, bulk update, Attach(), or raw SQL, and that no
/// other file holds a tracked (non-AsNoTracking) reference to a RepairTasks query at all.
/// </summary>
public interface IRepairTaskMutationRepository
{
    /// <summary>Tenant-filtered (global query filter), AsNoTracking lookup -- callers must
    /// never hold a tracked reference outside RepairTaskMutationRepository.</summary>
    Task<RepairTask?> FindByIdAsync(Guid repairTaskId, CancellationToken ct = default);

    /// <summary>Tenant-filtered (global query filter), AsNoTracking, ordered by
    /// SortOrder.</summary>
    Task<IReadOnlyList<RepairTask>> ListByJobIdAsync(Guid jobId, CancellationToken ct = default);

    /// <summary>Inserts a brand-new RepairTask row. Status is never accepted here as a
    /// parameter -- the entity passed in keeps its default ("pending"); RepairTaskService
    /// never sets it from client input.</summary>
    Task<RepairTask> InsertAsync(RepairTask repairTask, CancellationToken ct = default);

    /// <summary>THE only method permitted to write RepairTask.Name/Description/
    /// AssignedMechanicId/Outsourced*/SortOrder. Never touches Status/StartedAt/
    /// CompletedAt. Callers outside RepairTaskService are a bypass-protection violation.
    /// Throws RepairTaskConcurrencyConflictException if the row's xmin changed since it was
    /// last read.</summary>
    Task<RepairTask> UpdateFieldsAsync(Guid repairTaskId, UpdateRepairTaskFields fields, CancellationToken ct = default);

    /// <summary>THE only method permitted to write RepairTask.Status (and the
    /// corresponding StartedAt/CompletedAt bookkeeping columns). Callers outside
    /// RepairTaskService are a bypass-protection violation. Performs an explicit
    /// fromStatus compare-and-swap in addition to the xmin check -- see
    /// RepairTaskConcurrencyConflictException's doc comment for why both are needed.
    /// Throws RepairTaskConcurrencyConflictException on either kind of race.
    /// When <paramref name="requiredAssignedMechanicId"/> is given (the caller is a mechanic
    /// acting under the own-task rule) the row being written must still be assigned to that
    /// mechanic; a task reassigned since the caller's check is the same conflict.</summary>
    Task<RepairTask> TransitionStatusAsync(
        Guid repairTaskId, string fromStatus, string toStatus, CancellationToken ct = default,
        Guid? requiredAssignedMechanicId = null);
}
