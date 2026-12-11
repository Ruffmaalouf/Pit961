namespace GarageOS.Application.Abstractions;

/// <summary>Minimal public staff projection -- id and display name only, never email,
/// role, password hash or any other column.</summary>
public sealed record StaffMemberSummary(Guid Id, string Name);

/// <summary>
/// Read-only, tenant-scoped (AppDbContext global query filter) lookups against Users, for
/// validating staff references supplied by clients (mechanic assignments). Distinct from
/// IUserAuthLookupRepository, which deliberately bypasses the tenant filter for login.
/// </summary>
public interface IUserQueryRepository
{
    /// <summary>True only if the user exists in the CALLER's garage, is active, and has
    /// role "mechanic". A user belonging to another garage is indistinguishable from a
    /// non-existent one (the global query filter hides it).</summary>
    Task<bool> IsActiveMechanicAsync(Guid userId, CancellationToken ct = default);

    /// <summary>Active users with role "mechanic" in the CALLER's garage, ordered by name.</summary>
    Task<IReadOnlyList<StaffMemberSummary>> ListActiveMechanicsAsync(CancellationToken ct = default);
}
