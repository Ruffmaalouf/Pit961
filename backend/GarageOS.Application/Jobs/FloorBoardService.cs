using GarageOS.Application.Abstractions;
using GarageOS.Application.Common;

namespace GarageOS.Application.Jobs;

/// <summary>
/// P2-WP3. Thin pass-through over IJobQueryRepository.GetFloorBoardAsync -- the fixed-column
/// grouping/ordering logic lives in the Infrastructure repository (one query, grouped in
/// memory into JobStatuses.OpenBoardOrder), not here; this service exists purely so
/// JobsController depends on an Application-layer service rather than an
/// Infrastructure-layer repository directly, matching every other controller in this
/// codebase.
///
/// D3/D4: this is where the caller's role decides the board's scope (a mechanic gets only the
/// jobs assigned to them, filtered in SQL) and the customer-name privacy level (first name
/// only for a mechanic).
/// </summary>
public sealed class FloorBoardService(IJobQueryRepository jobsRead, JobAccessScope accessScope, ICurrentTenant currentTenant)
{
    public Task<FloorBoardResult> GetBoardAsync(CancellationToken ct = default) =>
        jobsRead.GetFloorBoardAsync(
            accessScope.RestrictToMechanicId,
            CustomerPrivacy.FirstNameOnly(currentTenant.Role),
            ct);
}
