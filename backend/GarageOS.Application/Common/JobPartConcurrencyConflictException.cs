namespace GarageOS.Application.Common;

/// <summary>
/// P2-WP5. Thrown by IJobPartMutationRepository's write methods when the JobPart row's
/// concurrency token (Postgres xmin) changed between the read and the write, OR when the
/// row's Status no longer matches the fromStatus the caller validated against -- same
/// compare-and-swap rationale as RepairTaskConcurrencyConflictException/
/// JobConcurrencyConflictException. GarageOS.Application stays framework-free (no EF Core
/// reference), so this wraps Microsoft.EntityFrameworkCore.DbUpdateConcurrencyException
/// rather than letting that EF type leak out of GarageOS.Infrastructure. JobPartService
/// catches this and reports a 409 Conflict (JobPartsController maps it to Conflict()).
/// </summary>
public sealed class JobPartConcurrencyConflictException(Guid jobPartId)
    : Exception($"JobPart {jobPartId} was modified concurrently; the change was not applied.")
{
    public Guid JobPartId { get; } = jobPartId;
}
