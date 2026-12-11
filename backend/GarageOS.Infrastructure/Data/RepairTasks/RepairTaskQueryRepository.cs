using GarageOS.Application.Abstractions;
using GarageOS.Domain.Common;
using Microsoft.EntityFrameworkCore;

namespace GarageOS.Infrastructure.Data.RepairTasks;

/// <summary>Fix round: read-only repair-task lookups (always AsNoTracking). Never mutates --
/// every repair-task write stays in RepairTaskMutationRepository.</summary>
public sealed class RepairTaskQueryRepository(AppDbContext db) : IRepairTaskQueryRepository
{
    public Task<bool> HasOpenTasksAsync(Guid jobId, CancellationToken ct = default) =>
        db.RepairTasks.AsNoTracking().AnyAsync(
            t => t.JobId == jobId
                 && (t.Status == RepairTaskStatuses.Pending
                     || t.Status == RepairTaskStatuses.InProgress
                     || t.Status == RepairTaskStatuses.Paused),
            ct);
}
