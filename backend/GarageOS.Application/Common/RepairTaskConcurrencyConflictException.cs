namespace GarageOS.Application.Common;

/// <summary>
/// P2-WP5. Thrown by IRepairTaskMutationRepository's write methods when the RepairTask
/// row's concurrency token (Postgres xmin) changed between the read and the write, OR when
/// the row's Status no longer matches the fromStatus the caller validated against (the same
/// compare-and-swap gap JobMutationRepository.TransitionStatusAsync's remarks document --
/// xmin alone only catches two writers racing from the same pre-commit snapshot, not a
/// writer whose earlier validation read is stale relative to current business state).
/// GarageOS.Application stays framework-free (no EF Core reference), so this wraps
/// Microsoft.EntityFrameworkCore.DbUpdateConcurrencyException rather than letting that EF
/// type leak out of GarageOS.Infrastructure. RepairTaskService catches this and reports a
/// 409 Conflict (RepairTasksController maps it to Conflict()).
/// </summary>
public sealed class RepairTaskConcurrencyConflictException(Guid repairTaskId)
    : Exception($"RepairTask {repairTaskId} was modified concurrently; the change was not applied.")
{
    public Guid RepairTaskId { get; } = repairTaskId;
}
