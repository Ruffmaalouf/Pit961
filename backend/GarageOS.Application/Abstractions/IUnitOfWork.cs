namespace GarageOS.Application.Abstractions;

/// <summary>
/// P2-WP6. Runs several repository calls inside ONE database transaction on the request's
/// shared, scoped AppDbContext -- the mechanism that lets InvoiceService compose the
/// invoice write (IInvoiceMutationRepository) with the job status write (JobStatusService /
/// IJobMutationRepository, still the sole writer of Job.Status) atomically: either both
/// persist or neither does. Every SaveChanges issued by any repository inside
/// <paramref name="work"/> enlists in the ambient transaction; an exception thrown from
/// <paramref name="work"/> rolls everything back. If a transaction is already open, the call
/// joins it instead of nesting.
/// </summary>
public interface IUnitOfWork
{
    Task<T> ExecuteInTransactionAsync<T>(Func<CancellationToken, Task<T>> work, CancellationToken ct = default);
}
