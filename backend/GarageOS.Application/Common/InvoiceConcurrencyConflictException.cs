namespace GarageOS.Application.Common;

/// <summary>
/// P2-WP6. Thrown by the invoice/payment mutation repositories when the Invoice row's xmin
/// concurrency token changed between read and write (wraps EF Core's
/// DbUpdateConcurrencyException so the Application layer stays framework-free, exactly like
/// JobConcurrencyConflictException). Services map it to a 409 Conflict outcome.
/// </summary>
public sealed class InvoiceConcurrencyConflictException(Guid invoiceId)
    : Exception($"Invoice {invoiceId} was modified concurrently; the change was not applied.")
{
    public Guid InvoiceId { get; } = invoiceId;
}

/// <summary>
/// P2-WP6. Thrown by IInvoiceMutationRepository.InsertAsync when the unique partial index
/// invoices_job_active_idx (one non-voided invoice per job) rejects the insert -- the
/// database-level backstop for two concurrent invoice generations on the same job.
/// </summary>
public sealed class DuplicateActiveInvoiceException(Guid jobId)
    : Exception($"Job {jobId} already has a non-voided invoice.")
{
    public Guid JobId { get; } = jobId;
}
