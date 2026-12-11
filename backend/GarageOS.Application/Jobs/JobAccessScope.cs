using GarageOS.Application.Abstractions;

namespace GarageOS.Application.Jobs;

/// <summary>
/// Final decisions contract D3 (matrix Special Rule 1: "mechanics see only their own jobs").
/// The single application-layer gate every job-scoped read and mutation goes through. For any
/// role other than mechanic it is a no-op (other roles are unaffected). For a mechanic, a job
/// that is not assigned to them is treated exactly like a job that does not exist, so callers
/// return 404 and existence is never revealed. The assignment rule itself lives once, in
/// <see cref="IJobAssignmentQueryRepository"/>'s SQL predicate.
/// </summary>
public sealed class JobAccessScope(IJobAssignmentQueryRepository assignments, ICurrentTenant currentTenant)
{
    public const string MechanicRole = "mechanic";

    /// <summary>The mechanic's user id when the caller is a mechanic (lists must be filtered
    /// to jobs assigned to them), otherwise null (no restriction).</summary>
    public Guid? RestrictToMechanicId => currentTenant.Role == MechanicRole ? currentTenant.UserId : null;

    /// <summary>False only when the caller is a mechanic and the job is not assigned to them
    /// (or does not exist / is not visible). Callers map false to 404.</summary>
    public async Task<bool> CanAccessJobAsync(Guid jobId, CancellationToken ct = default) =>
        RestrictToMechanicId is not { } mechanicId
        || await assignments.IsJobAssignedAsync(jobId, mechanicId, ct);

    /// <summary>D4: false only when the caller is a mechanic and the vehicle is not on any job
    /// assigned to them. Callers map false to 404.</summary>
    public async Task<bool> CanAccessVehicleAsync(Guid vehicleId, CancellationToken ct = default) =>
        RestrictToMechanicId is not { } mechanicId
        || await assignments.IsVehicleOnAssignedJobAsync(vehicleId, mechanicId, ct);
}
