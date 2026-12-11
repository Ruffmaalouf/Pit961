using GarageOS.Application.Abstractions;

namespace GarageOS.Infrastructure.Data;

/// <summary>
/// P2-WP6. IUnitOfWork over the request-scoped AppDbContext: every repository resolved in
/// the same request shares this one context instance, so any SaveChanges they issue inside
/// <see cref="ExecuteInTransactionAsync{T}"/> enlists in the transaction opened here (EF Core
/// uses the context's current transaction instead of an implicit per-SaveChanges one).
/// Raw SQL issued through db.Database (e.g. the garage_sequences number allocation) runs on
/// the same connection/transaction too. Joins an already-open transaction instead of
/// nesting; an exception from <c>work</c> disposes the transaction uncommitted (rollback).
/// </summary>
public sealed class EfUnitOfWork(AppDbContext db) : IUnitOfWork
{
    public async Task<T> ExecuteInTransactionAsync<T>(Func<CancellationToken, Task<T>> work, CancellationToken ct = default)
    {
        if (db.Database.CurrentTransaction is not null)
        {
            return await work(ct);
        }

        await using var tx = await db.Database.BeginTransactionAsync(ct);
        var result = await work(ct);
        await tx.CommitAsync(ct);
        return result;
    }
}
