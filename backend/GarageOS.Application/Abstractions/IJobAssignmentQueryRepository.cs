namespace GarageOS.Application.Abstractions;

/// <summary>
/// Final decisions contract D3 (matrix Special Rule 1). Read-only port answering "is this job
/// assigned to this mechanic?". A job is assigned to a mechanic when the user is its primary
/// or secondary mechanic, or has a NON-CANCELLED repair task on it assigned to them. The rule
/// is encoded exactly once, as a SQL predicate in the Infrastructure implementation
/// (JobAssignmentScope), and is reused by the floor-board query so lists are filtered in SQL.
/// Application code never re-derives it: it goes through JobAccessScope (GarageOS.Application.Jobs).
/// Reads are tenant-filtered by AppDbContext's global query filter.
/// </summary>
public interface IJobAssignmentQueryRepository
{
    /// <summary>True when the (visible, same-tenant) job is assigned to the mechanic.</summary>
    Task<bool> IsJobAssignedAsync(Guid jobId, Guid mechanicId, CancellationToken ct = default);

    /// <summary>True when the vehicle is on at least one (visible, same-tenant) job assigned
    /// to the mechanic.</summary>
    Task<bool> IsVehicleOnAssignedJobAsync(Guid vehicleId, Guid mechanicId, CancellationToken ct = default);
}
