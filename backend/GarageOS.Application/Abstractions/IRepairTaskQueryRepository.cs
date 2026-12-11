namespace GarageOS.Application.Abstractions;

/// <summary>
/// Fix round (QA finding M3). Narrow READ-ONLY repair-task port for JobStatusService, which
/// must refuse to complete a job while it still has open work but must never be able to
/// write repair tasks (all writes stay behind IRepairTaskMutationRepository). AsNoTracking,
/// tenant-filtered by AppDbContext's global query filter.
/// </summary>
public interface IRepairTaskQueryRepository
{
    /// <summary>True if the job has any repair task in pending, in_progress or paused.</summary>
    Task<bool> HasOpenTasksAsync(Guid jobId, CancellationToken ct = default);
}
