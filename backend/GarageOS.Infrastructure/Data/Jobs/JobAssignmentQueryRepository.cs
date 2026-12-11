using System.Linq.Expressions;
using GarageOS.Application.Abstractions;
using GarageOS.Domain.Common;
using GarageOS.Domain.Entities;
using Microsoft.EntityFrameworkCore;

namespace GarageOS.Infrastructure.Data.Jobs;

/// <summary>
/// Final decisions contract D3. THE one encoding of "this job is assigned to this mechanic":
/// primary mechanic, secondary mechanic, or a non-cancelled repair task on the job assigned to
/// them. Built as an expression so it translates to SQL (an EXISTS subquery for the task
/// branch) and every caller -- the floor board list, the per-job check, the vehicle check --
/// filters in the database with the identical rule. The repair-task subquery goes through the
/// DbSet, so it carries the same tenant query filter as everything else.
/// </summary>
internal static class JobAssignmentScope
{
    public static Expression<Func<Job, bool>> AssignedTo(AppDbContext db, Guid mechanicId) =>
        j => j.PrimaryMechanicId == mechanicId
             || j.SecondaryMechanicId == mechanicId
             || db.RepairTasks.AsNoTracking().Any(t =>
                 t.JobId == j.Id
                 && t.AssignedMechanicId == mechanicId
                 && t.Status != RepairTaskStatuses.Cancelled);
}

/// <summary>D3 read-only assignment checks (AsNoTracking, tenant+soft-delete filtered).</summary>
public sealed class JobAssignmentQueryRepository(AppDbContext db) : IJobAssignmentQueryRepository
{
    public Task<bool> IsJobAssignedAsync(Guid jobId, Guid mechanicId, CancellationToken ct = default) =>
        db.Jobs.AsNoTracking()
            .Where(j => j.Id == jobId)
            .Where(JobAssignmentScope.AssignedTo(db, mechanicId))
            .AnyAsync(ct);

    public Task<bool> IsVehicleOnAssignedJobAsync(Guid vehicleId, Guid mechanicId, CancellationToken ct = default) =>
        db.Jobs.AsNoTracking()
            .Where(j => j.VehicleId == vehicleId)
            .Where(JobAssignmentScope.AssignedTo(db, mechanicId))
            .AnyAsync(ct);
}
