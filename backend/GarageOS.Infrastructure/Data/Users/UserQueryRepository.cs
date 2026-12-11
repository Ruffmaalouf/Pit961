using GarageOS.Application.Abstractions;
using Microsoft.EntityFrameworkCore;

namespace GarageOS.Infrastructure.Data.Users;

/// <summary>Read-only, tenant-scoped User lookups -- relies on AppDbContext's global query
/// filter (User is ITenantOwned), never IgnoreQueryFilters().</summary>
public sealed class UserQueryRepository(AppDbContext db) : IUserQueryRepository
{
    public Task<bool> IsActiveMechanicAsync(Guid userId, CancellationToken ct = default) =>
        db.Users.AsNoTracking().AnyAsync(u => u.Id == userId && u.IsActive && u.Role == "mechanic", ct);

    public async Task<IReadOnlyList<StaffMemberSummary>> ListActiveMechanicsAsync(CancellationToken ct = default) =>
        await db.Users.AsNoTracking()
            .Where(u => u.IsActive && u.Role == "mechanic")
            .OrderBy(u => u.Name).ThenBy(u => u.Id)
            .Select(u => new StaffMemberSummary(u.Id, u.Name))
            .ToListAsync(ct);
}
