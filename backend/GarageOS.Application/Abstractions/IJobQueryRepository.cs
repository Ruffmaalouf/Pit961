using GarageOS.Domain.Entities;

namespace GarageOS.Application.Abstractions;

/// <summary>D4: <see cref="CustomerDisplayName"/> is already reduced to what the caller's role
/// may see (first name only for a mechanic -- see CustomerPrivacy); the card carries no other
/// customer datum.</summary>
public sealed record FloorBoardCard(
    Guid JobId, string JobNumber, string CustomerDisplayName, string VehicleDisplay,
    Guid? PrimaryMechanicId, string? PrimaryMechanicName, DateTimeOffset CheckedInAt,
    DateTimeOffset? PromisedAt, bool CustomerWaiting, bool Overnight, bool IsWarrantyReturn,
    DateTimeOffset StatusUpdatedAt);

public sealed record FloorBoardColumn(string Status, IReadOnlyList<FloorBoardCard> Cards);

public sealed record FloorBoardResult(IReadOnlyList<FloorBoardColumn> Columns);

/// <summary>D4: raw display data for one job (customer name parts, vehicle label, assigned
/// mechanics' names). Never exposed as-is: JobManagementService reduces the customer name per
/// role before it reaches a DTO. Mechanic names resolve even if the user was deactivated;
/// customer/vehicle names resolve even if they were soft-deleted.</summary>
public sealed record JobDisplayNames(
    string CustomerFirstName, string? CustomerLastName, string VehicleDisplay,
    string? PrimaryMechanicName, string? SecondaryMechanicName);

/// <summary>
/// P2-WP3 read-only repository. Unlike IJobMutationRepository, this has no single-caller
/// constraint -- reads carry no tenant-guard-bypass risk, same reasoning as
/// ICustomerQueryRepository's remarks.
/// </summary>
public interface IJobQueryRepository
{
    Task<Job?> FindByIdAsync(Guid jobId, CancellationToken ct = default);

    Task<IReadOnlyList<JobHistoryEntry>> GetHistoryAsync(Guid jobId, CancellationToken ct = default);

    /// <summary>One query, grouped in memory into JobStatuses.OpenBoardOrder's fixed column
    /// order (every column present, even empty ones, for a stable UI grid). Never uses
    /// IgnoreQueryFilters() -- the Floor Board never needs another garage's jobs, so the
    /// default tenant+soft-delete filter is exactly what's wanted.
    /// D3: when <paramref name="assignedToMechanicId"/> is set, only jobs assigned to that
    /// mechanic are returned (filtered in SQL with the shared assignment predicate).
    /// D4: when <paramref name="customerFirstNameOnly"/> is true, each card's customer name is
    /// reduced to the first name.</summary>
    Task<FloorBoardResult> GetFloorBoardAsync(
        Guid? assignedToMechanicId, bool customerFirstNameOnly, CancellationToken ct = default);

    /// <summary>D4: display names for a job's customer, vehicle and mechanics, all scoped to
    /// <paramref name="garageId"/> (the caller's own garage, already verified).</summary>
    Task<JobDisplayNames> GetDisplayNamesAsync(
        Guid garageId, Guid customerId, Guid vehicleId, Guid? primaryMechanicId, Guid? secondaryMechanicId,
        CancellationToken ct = default);
}
