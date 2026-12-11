using GarageOS.Application.Abstractions;
using GarageOS.Application.Common;
using GarageOS.Domain.Common;
using GarageOS.Domain.Entities;

namespace GarageOS.Application.Invoices;

/// <summary>Client intent for one payment: an amount, a method and the server-issued
/// idempotency key. Never a TotalPaid or a Status.</summary>
public sealed record RecordPaymentFields(
    Guid? IdempotencyKey, decimal? Amount, string? Method, string? Reference, string? Notes);

public enum PaymentOutcome
{
    Recorded,
    Replayed,
    NotFound,
    InvoiceVoided,
    InvoiceAlreadyPaid,
    InvoiceNotPayable,
    Overpayment,
    KeyReused,
    Conflict,
}

public sealed class PaymentResult
{
    public PaymentOutcome Outcome { get; }
    public Payment? Payment { get; }
    public PaymentIntent? Intent { get; }
    public decimal BalanceDue { get; }

    private PaymentResult(PaymentOutcome outcome, Payment? payment, PaymentIntent? intent, decimal balanceDue)
    {
        Outcome = outcome;
        Payment = payment;
        Intent = intent;
        BalanceDue = balanceDue;
    }

    public static PaymentResult Recorded(Payment payment) => new(PaymentOutcome.Recorded, payment, null, 0m);
    public static PaymentResult Replayed(Payment payment) => new(PaymentOutcome.Replayed, payment, null, 0m);
    /// <summary>Fix round: <paramref name="reused"/> = the caller's existing open intent was returned (HTTP 200) rather than a new one created (201).</summary>
    public static PaymentResult IntentIssued(PaymentIntent intent, bool reused) =>
        new(PaymentOutcome.Recorded, null, intent, 0m) { IntentReused = reused };

    public bool IntentReused { get; private init; }
    public static PaymentResult Overpayment(decimal balanceDue) => new(PaymentOutcome.Overpayment, null, null, balanceDue);
    public static PaymentResult Fail(PaymentOutcome outcome) => new(outcome, null, null, 0m);
}

/// <summary>
/// P2-WP6. Payment recording with server-generated idempotency keys. Sole-writer split
/// (P2-WP7): every payment write -- the Payment row, Invoice.TotalPaid and the
/// payment-driven partial/paid status -- goes through IPaymentMutationRepository.RecordAsync
/// (PaymentReconciliation inside a row lock). This service never writes void fields and
/// never depends on IInvoiceMutationRepository (asserted by PaymentMutationBoundaryTests).
///
/// Idempotency flow: (1) POST /invoices/{id}/payment-intents issues a fresh key bound to
/// that invoice, tenant and user; (2) POST /invoices/{id}/payments carries the key; only a
/// key this server issued for that invoice to that user in that garage is accepted; (3) the
/// first use records the payment and consumes the key in the same transaction; any replay
/// returns the ORIGINAL payment (no second row, TotalPaid counted once).
/// </summary>
public sealed class PaymentService(
    IPaymentMutationRepository payments,
    IInvoiceQueryRepository invoicesRead,
    ICurrentTenant currentTenant)
{
    public const int MaxReferenceLength = 200;
    public const int MaxNotesLength = 2000;

    public async Task<PaymentResult> CreateIntentAsync(Guid invoiceId, CancellationToken ct = default)
    {
        RequestValidation.EnsureRole(currentTenant, RoleSets.FrontDesk, "Payment.CreateIntent");

        var invoice = await invoicesRead.FindInvoiceAsync(invoiceId, ct);
        if (invoice is null)
        {
            return PaymentResult.Fail(PaymentOutcome.NotFound);
        }

        TenantGuard.EnsureOwned(invoice.GarageId, currentTenant);

        var notPayable = NotPayableOutcome(invoice.Status);
        if (notPayable is not null)
        {
            return PaymentResult.Fail(notPayable.Value);
        }

        var open = await payments.GetOrCreateOpenIntentAsync(currentTenant.GarageId, invoiceId, currentTenant.UserId, ct);
        return PaymentResult.IntentIssued(open.Intent, reused: !open.Created);
    }

    public async Task<PaymentResult> RecordAsync(Guid invoiceId, RecordPaymentFields fields, CancellationToken ct = default)
    {
        RequestValidation.EnsureRole(currentTenant, RoleSets.FrontDesk, "Payment.Record");

        if (fields.IdempotencyKey is not { } key || key == Guid.Empty)
        {
            throw new RequestValidationException(InvoiceMessages.IdempotencyKeyRequired);
        }

        var amount = fields.Amount ?? 0m;
        if (amount <= 0m)
        {
            throw new RequestValidationException(InvoiceMessages.AmountNotPositive);
        }
        if (amount > RequestValidation.MaxMoney)
        {
            throw new RequestValidationException(InvoiceMessages.AmountTooLarge);
        }
        if (!PaymentReconciliation.HasAtMostTwoDecimals(amount))
        {
            throw new RequestValidationException(InvoiceMessages.AmountTooManyDecimals);
        }

        var method = fields.Method?.Trim();
        if (string.IsNullOrEmpty(method) || !PaymentMethods.All.Contains(method))
        {
            throw new RequestValidationException(InvoiceMessages.MethodInvalid);
        }

        var reference = string.IsNullOrWhiteSpace(fields.Reference) ? null : fields.Reference.Trim();
        if (reference is { Length: > MaxReferenceLength })
        {
            throw new RequestValidationException(InvoiceMessages.ReferenceTooLong);
        }
        var notes = string.IsNullOrWhiteSpace(fields.Notes) ? null : fields.Notes.Trim();
        if (notes is { Length: > MaxNotesLength })
        {
            throw new RequestValidationException(InvoiceMessages.NotesTooLong);
        }

        var invoice = await invoicesRead.FindInvoiceAsync(invoiceId, ct);
        if (invoice is null)
        {
            return PaymentResult.Fail(PaymentOutcome.NotFound);
        }

        TenantGuard.EnsureOwned(invoice.GarageId, currentTenant);

        // Only keys this server issued, for THIS invoice, to THIS user, are accepted. An
        // unknown key, a key from another garage (invisible through the tenant filter), a key
        // issued for another invoice, or a colleague's key all get the same 400.
        var intent = await payments.FindIntentAsync(key, ct);
        if (intent is null || intent.InvoiceId != invoiceId || intent.CreatedBy != currentTenant.UserId)
        {
            throw new RequestValidationException(InvoiceMessages.IdempotencyKeyInvalid);
        }

        if (intent.ConsumedAt is not null)
        {
            // Fast-path replay; the authoritative replay check also runs under the row lock.
            var original = await payments.FindPaymentByKeyAsync(key, ct);
            return original is null
                ? PaymentResult.Fail(PaymentOutcome.Conflict)
                : ReplayOf(original, amount, method);
        }

        PaymentWriteResult written;
        try
        {
            written = await payments.RecordAsync(
                new NewPaymentFields(invoiceId, key, amount, method, reference, notes, currentTenant.UserId), ct);
        }
        catch (InvoiceConcurrencyConflictException)
        {
            return PaymentResult.Fail(PaymentOutcome.Conflict);
        }

        return written.Outcome switch
        {
            PaymentWriteOutcome.Recorded => PaymentResult.Recorded(written.Payment!),
            PaymentWriteOutcome.Replayed => written.Payment is null
                ? PaymentResult.Fail(PaymentOutcome.Conflict)
                : ReplayOf(written.Payment, amount, method),
            PaymentWriteOutcome.InvoiceNotFound => PaymentResult.Fail(PaymentOutcome.NotFound),
            PaymentWriteOutcome.IntentInvalid => throw new RequestValidationException(InvoiceMessages.IdempotencyKeyInvalid),
            PaymentWriteOutcome.InvoiceVoided => PaymentResult.Fail(PaymentOutcome.InvoiceVoided),
            PaymentWriteOutcome.InvoiceAlreadyPaid => PaymentResult.Fail(PaymentOutcome.InvoiceAlreadyPaid),
            PaymentWriteOutcome.InvoiceNotPayable => PaymentResult.Fail(PaymentOutcome.InvoiceNotPayable),
            PaymentWriteOutcome.Overpayment => PaymentResult.Overpayment(written.BalanceDue),
            _ => PaymentResult.Fail(PaymentOutcome.Conflict),
        };
    }

    /// <summary>A replay returns the original payment -- but only if it describes the same
    /// payment (amount + method). Reusing a key for a different payment is a 409.</summary>
    private static PaymentResult ReplayOf(Payment original, decimal amount, string method) =>
        original.Amount == amount && original.Method == method
            ? PaymentResult.Replayed(original)
            : PaymentResult.Fail(PaymentOutcome.KeyReused);

    private static PaymentOutcome? NotPayableOutcome(string status) => status switch
    {
        InvoiceStatuses.Unpaid or InvoiceStatuses.Partial => null,
        InvoiceStatuses.Voided => PaymentOutcome.InvoiceVoided,
        InvoiceStatuses.Paid => PaymentOutcome.InvoiceAlreadyPaid,
        _ => PaymentOutcome.InvoiceNotPayable,
    };
}
