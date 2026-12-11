using GarageOS.Domain.Entities;

namespace GarageOS.Application.Abstractions;

/// <summary>Everything needed to create an invoice row. Carries no TotalPaid and no Status:
/// a new invoice always starts unpaid with nothing paid. Amounts are copied by
/// InvoiceService from the approved estimate revision, never from client input.</summary>
public sealed record NewInvoiceFields(
    Guid GarageId, Guid JobId, Guid EstimateId,
    decimal Subtotal, decimal DiscountAmount, decimal TaxAmount, decimal Total,
    Guid CreatedBy, string InvoicePrefix);

public enum InvoiceVoidWriteOutcome { Ok, NotFound, AlreadyVoided, HasPayments }

/// <summary>
/// P2-WP6 / P2-WP7. The sole writer of Invoice GENERATION and VOID state (number, amounts,
/// source estimate, VoidedAt/VoidedBy/VoidReason, and the unpaid/voided status values).
/// Never writes TotalPaid or the payment-driven partial/paid statuses -- those belong
/// exclusively to IPaymentMutationRepository's reconciliation. Enforced by
/// InvoiceMutationBoundaryTests.
/// </summary>
public interface IInvoiceMutationRepository
{
    /// <summary>Tenant-filtered, AsNoTracking lookup.</summary>
    Task<Invoice?> FindByIdAsync(Guid invoiceId, CancellationToken ct = default);

    /// <summary>Atomically increments garage_sequences.next_invoice_number with a row-locked
    /// UPDATE ... RETURNING (exactly like job numbers) and returns "{prefix}{n:D6}". Must run
    /// inside the same transaction as the insert so a rollback leaves no gap.</summary>
    Task<string> AllocateNextInvoiceNumberAsync(Guid garageId, string prefix, CancellationToken ct = default);

    /// <summary>Allocates the number and inserts the invoice (joining the ambient transaction
    /// when one is open, otherwise opening its own). Throws DuplicateActiveInvoiceException
    /// if the job already has a non-voided invoice (unique partial index backstop).</summary>
    Task<Invoice> InsertAsync(NewInvoiceFields fields, CancellationToken ct = default);

    /// <summary>Locks the invoice row (SELECT ... FOR UPDATE), re-checks under the lock that
    /// it is not voided and has no payment, then sets Status=voided, VoidedAt, VoidedBy,
    /// VoidReason. The lock serializes against the payment path, which takes the same lock.
    /// Throws InvoiceConcurrencyConflictException on a stale xmin.</summary>
    Task<InvoiceVoidWriteOutcome> VoidAsync(Guid invoiceId, Guid voidedBy, string reason, CancellationToken ct = default);
}
