using GarageOS.Domain.Entities;

namespace GarageOS.Application.Abstractions;

public sealed record NewPaymentFields(
    Guid InvoiceId, Guid IdempotencyKey, decimal Amount, string Method,
    string? Reference, string? Notes, Guid RecordedBy);

public enum PaymentWriteOutcome
{
    Recorded,
    Replayed,
    InvoiceNotFound,
    IntentInvalid,
    InvoiceVoided,
    InvoiceAlreadyPaid,
    InvoiceNotPayable,
    Overpayment,
}

public sealed record PaymentWriteResult(PaymentWriteOutcome Outcome, Payment? Payment, decimal BalanceDue);

public sealed record OpenIntentResult(PaymentIntent Intent, bool Created);

/// <summary>
/// P2-WP6 / P2-WP7. The sole writer of Payment rows, PaymentIntent rows, and of
/// Invoice.TotalPaid plus the payment-driven Invoice.Status values (partial/paid). Never
/// writes void fields. Enforced by PaymentMutationBoundaryTests.
/// </summary>
public interface IPaymentMutationRepository
{
    /// <summary>Returns the issuing user's existing UNCONSUMED intent for the invoice if there
    /// is one (Created = false); otherwise creates a fresh server-generated idempotency key
    /// bound to the invoice, the caller's garage and the issuing user (Created = true). Fix
    /// round (Security L): at most one open intent per (garage, invoice, user), enforced by a
    /// unique partial index; a concurrent duplicate insert returns the row the other request
    /// created.</summary>
    Task<OpenIntentResult> GetOrCreateOpenIntentAsync(Guid garageId, Guid invoiceId, Guid createdBy, CancellationToken ct = default);

    /// <summary>Tenant-filtered, AsNoTracking lookup of an issued key.</summary>
    Task<PaymentIntent?> FindIntentAsync(Guid idempotencyKey, CancellationToken ct = default);

    /// <summary>Tenant-filtered, AsNoTracking lookup of the payment recorded with a key.</summary>
    Task<Payment?> FindPaymentByKeyAsync(Guid idempotencyKey, CancellationToken ct = default);

    /// <summary>THE reconciliation write. In one transaction: locks the invoice row
    /// (SELECT ... FOR UPDATE), re-validates the intent under the lock (a consumed intent
    /// yields Replayed with the original payment), rejects voided/paid invoices and
    /// overpayment, inserts the Payment, sets Invoice.TotalPaid/Status via
    /// PaymentReconciliation, and marks the intent consumed. A unique-index violation on
    /// (garage_id, idempotency_key) is reported as Replayed, never as an error.</summary>
    Task<PaymentWriteResult> RecordAsync(NewPaymentFields fields, CancellationToken ct = default);
}
