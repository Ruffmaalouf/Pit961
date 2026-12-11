using GarageOS.Application.Abstractions;
using GarageOS.Application.Common;
using GarageOS.Domain.Common;
using GarageOS.Domain.Entities;
using Microsoft.EntityFrameworkCore;

namespace GarageOS.Infrastructure.Data.Jobs;

/// <summary>P2-WP3 read-only Job repository. No single-caller restriction (reads carry no
/// bypass risk) -- see IJobQueryRepository remarks.</summary>
public sealed class JobQueryRepository(AppDbContext db) : IJobQueryRepository
{
    public Task<Job?> FindByIdAsync(Guid jobId, CancellationToken ct = default) =>
        db.Jobs.AsNoTracking().SingleOrDefaultAsync(j => j.Id == jobId, ct);

    public async Task<IReadOnlyList<JobHistoryEntry>> GetHistoryAsync(Guid jobId, CancellationToken ct = default) =>
        await db.JobHistory.AsNoTracking()
            .Where(h => h.JobId == jobId)
            .OrderByDescending(h => h.CreatedAt)
            .ToListAsync(ct);

    public async Task<FloorBoardResult> GetFloorBoardAsync(
        Guid? assignedToMechanicId, bool customerFirstNameOnly, CancellationToken ct = default)
    {
        // Single query -- the default tenant+soft-delete filter is exactly what's wanted
        // here (never IgnoreQueryFilters(), the Floor Board never needs another garage's
        // jobs). Status travels alongside each card in this one projection (rather than a
        // second query) purely so the in-memory grouping below has it to key on --
        // FloorBoardCard itself doesn't carry Status, since it's a column-membership fact,
        // not a card field, per §7's read model.
        var openStatuses = JobStatuses.OpenBoardOrder;

        var jobs = db.Jobs.AsNoTracking().Where(j => openStatuses.Contains(j.Status));
        if (assignedToMechanicId is { } mechanicId)
        {
            // D3: a mechanic's board holds only the jobs assigned to them -- filtered in SQL
            // with the one shared assignment predicate.
            jobs = jobs.Where(JobAssignmentScope.AssignedTo(db, mechanicId));
        }

        var rows = await jobs
            .Join(db.Customers.AsNoTracking(), j => j.CustomerId, c => c.Id, (j, c) => new { j, c })
            .Join(db.Vehicles.AsNoTracking(), x => x.j.VehicleId, v => v.Id, (x, v) => new { x.j, x.c, v })
            .GroupJoin(db.Users.AsNoTracking(), x => x.j.PrimaryMechanicId, u => (Guid?)u.Id, (x, mechanics) => new { x.j, x.c, x.v, mechanics })
            .SelectMany(x => x.mechanics.DefaultIfEmpty(), (x, mechanic) => new
            {
                x.j.Status,
                x.j.Id,
                x.j.JobNumber,
                // D4: only the name parts are read -- never phone/WhatsApp/e-mail -- and they
                // are reduced per role in memory below, before a card exists.
                x.c.FirstName,
                x.c.LastName,
                VehicleDisplay = x.v.Year == null
                    ? x.v.Make + " " + x.v.Model + " — " + x.v.PlateNumber
                    : x.v.Year + " " + x.v.Make + " " + x.v.Model + " — " + x.v.PlateNumber,
                x.j.PrimaryMechanicId,
                MechanicName = mechanic == null ? null : mechanic.Name,
                x.j.CreatedAt,
                x.j.PromisedAt,
                x.j.CustomerWaiting,
                x.j.Overnight,
                x.j.IsWarrantyReturn,
                x.j.UpdatedAt,
            })
            .ToListAsync(ct);

        var cards = rows.Select(r => new
        {
            r.Status,
            Card = new FloorBoardCard(
                r.Id,
                r.JobNumber,
                customerFirstNameOnly
                    ? CustomerPrivacy.FirstToken(r.FirstName, r.LastName)
                    : CustomerPrivacy.FullName(r.FirstName, r.LastName),
                r.VehicleDisplay,
                r.PrimaryMechanicId,
                r.MechanicName,
                r.CreatedAt,
                r.PromisedAt,
                r.CustomerWaiting,
                r.Overnight,
                r.IsWarrantyReturn,
                r.UpdatedAt),
        }).ToList();

        var columns = openStatuses
            .Select(status => new FloorBoardColumn(
                status,
                cards.Where(r => r.Status == status).Select(r => r.Card).ToList()))
            .ToList();

        return new FloorBoardResult(columns);
    }

    public async Task<JobDisplayNames> GetDisplayNamesAsync(
        Guid garageId, Guid customerId, Guid vehicleId, Guid? primaryMechanicId, Guid? secondaryMechanicId,
        CancellationToken ct = default)
    {
        // IgnoreQueryFilters() with the tenant re-applied by hand -- the same pattern
        // CustomerQueryRepository/InvoiceQueryRepository use -- because a job's customer or
        // vehicle may since have been soft-deleted and the job must still say whose car it is.
        var customer = await db.Customers.AsNoTracking().IgnoreQueryFilters()
            .Where(c => c.Id == customerId && c.GarageId == garageId) // tenant re-applied by hand
            .Select(c => new { c.FirstName, c.LastName })
            .SingleOrDefaultAsync(ct);

        var vehicleDisplay = await db.Vehicles.AsNoTracking().IgnoreQueryFilters()
            .Where(v => v.Id == vehicleId && v.GarageId == garageId) // tenant re-applied by hand
            .Select(v => v.Year == null
                ? v.Make + " " + v.Model + " — " + v.PlateNumber
                : v.Year + " " + v.Make + " " + v.Model + " — " + v.PlateNumber)
            .SingleOrDefaultAsync(ct);

        // Users carry no soft-delete; the tenant filter applies. A deactivated user's name
        // still resolves (IsActive is not filtered here).
        var mechanicIds = new[] { primaryMechanicId, secondaryMechanicId }
            .Where(id => id is not null).Select(id => id!.Value).Distinct().ToList();
        var names = mechanicIds.Count == 0
            ? new Dictionary<Guid, string>()
            : await db.Users.AsNoTracking()
                .Where(u => mechanicIds.Contains(u.Id))
                .ToDictionaryAsync(u => u.Id, u => u.Name, ct);

        return new JobDisplayNames(
            customer?.FirstName ?? string.Empty,
            customer?.LastName,
            vehicleDisplay ?? string.Empty,
            primaryMechanicId is { } p && names.TryGetValue(p, out var pn) ? pn : null,
            secondaryMechanicId is { } s && names.TryGetValue(s, out var sn) ? sn : null);
    }
}
