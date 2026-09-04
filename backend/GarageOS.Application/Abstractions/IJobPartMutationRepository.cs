using GarageOS.Application.JobParts;
using GarageOS.Domain.Entities;

namespace GarageOS.Application.Abstractions;

/// <summary>
/// P2-WP5. The single authoritative write surface for JobPart rows -- mirrors
/// IRepairTaskMutationRepository/IEstimateMutationRepository's shape. Guarded by
/// JobPartMutationBoundaryTests (GarageOS.Tests.Unit.Architecture) -- a source-scan
/// architecture test proving no other production file in the solution mutates the
/// `job_parts` table via a tracked update, bulk update, Attach(), or raw SQL, and that no
/// other file holds a tracked (non-AsNoTracking) reference to a JobParts query at all.
/// </summary>
public interface IJobPartMutationRepository
{
    /// <summary>Tenant-filtered (global query filter), AsNoTracking lookup -- callers must
    /// never hold a tracked reference outside JobPartMutationRepository.</summary>
    Task<JobPart?> FindByIdAsync(Guid jobPartId, CancellationToken ct = default);

    /// <summary>Tenant-filtered (global query filter), AsNoTracking, ordered by
    /// CreatedAt.</summary>
    Task<IReadOnlyList<JobPart>> ListByJobIdAsync(Guid jobId, CancellationToken ct = default);

    /// <summary>Inserts a brand-new JobPart row. Status is never accepted here as a
    /// parameter -- the entity passed in keeps its default ("needed"); JobPartService never
    /// sets it from client input.</summary>
    Task<JobPart> InsertAsync(JobPart jobPart, CancellationToken ct = default);

    /// <summary>THE only method permitted to write JobPart.Name/PartNumber/Quantity/
    /// UnitCost/UnitPrice. Never touches Status or any of the status-lifecycle timestamp/
    /// reason columns. Callers outside JobPartService are a bypass-protection violation.
    /// Throws JobPartConcurrencyConflictException if the row's xmin changed since it was
    /// last read.</summary>
    Task<JobPart> UpdateFieldsAsync(Guid jobPartId, UpdateJobPartFields fields, CancellationToken ct = default);

    /// <summary>THE only method permitted to write JobPart.Status (and the corresponding
    /// OrderedAt/ArrivedAt/InstalledAt/ReturnDate/ReturnReason/IssueNote bookkeeping
    /// columns). Callers outside JobPartService are a bypass-protection violation. Performs
    /// an explicit fromStatus compare-and-swap in addition to the xmin check -- see
    /// JobPartConcurrencyConflictException's doc comment for why both are needed. Throws
    /// JobPartConcurrencyConflictException on either kind of race.</summary>
    Task<JobPart> TransitionStatusAsync(
        Guid jobPartId, string fromStatus, string toStatus, string? returnReason, string? issueNote,
        CancellationToken ct = default);
}
