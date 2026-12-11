using GarageOS.Application.Abstractions;
using GarageOS.Application.Common;
using GarageOS.Application.Invoices;
using GarageOS.Domain.Common;
using GarageOS.Domain.Entities;
using GarageOS.Infrastructure.Data.Configurations;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace GarageOS.Infrastructure.Data.Payments;

/// <summary>
/// P2-WP6 / P2-WP7. The single Infrastructure class permitted to write Payment and
/// PaymentIntent rows, and the sole writer of Invoice.TotalPaid and the payment-driven
/// Invoice.Status values (partial/paid, decided only by PaymentReconciliation). It never
/// writes VoidedAt/VoidedBy/VoidReason or the voided status. Enforced by
/// PaymentMutationBoundaryTests / InvoiceMutationBoundaryTests.
/// </summary>
public sealed class PaymentMutationRepository(AppDbContext db) : IPaymentMutationRepository
{
    public const string IdempotencyIndex = "payments_idempotency_idx";

    public async Task<OpenIntentResult> GetOrCreateOpenIntentAsync(
        Guid garageId, Guid invoiceId, Guid createdBy, CancellationToken ct = default)
    {
        // Fix round (Security L): reuse the caller's open intent instead of minting a new row
        // per request (intents were previously unbounded).
        var existing = await FindOpenIntentAsync(garageId, invoiceId, createdBy, ct);
        if (existing is not null)
        {
            return new OpenIntentResult(existing, Created: false);
        }

        var intent = new PaymentIntent
        {
            GarageId = garageId,
            InvoiceId = invoiceId,
            IdempotencyKey = Guid.NewGuid(), // server-generated; never accepted from a client
            CreatedBy = createdBy,
            CreatedAt = DateTimeOffset.UtcNow,
        };
        db.PaymentIntents.Add(intent);
        try
        {
            await db.SaveChangesAsync(ct);
        }
        catch (DbUpdateException ex) when (IsUniqueViolation(ex, PaymentIntentIndexes.OpenIntentPerUser)
                                           && db.Database.CurrentTransaction is null)
        {
            // A concurrent request by the same user for the same invoice inserted its open
            // intent first (the unique partial index serialised the two). Forget this attempt
            // and hand back the winner's row -- one row, one key, for both callers.
            Forget(intent);
            var winner = await FindOpenIntentAsync(garageId, invoiceId, createdBy, ct);
            if (winner is null)
            {
                throw; // the winner was consumed in between -- surface, never mint silently
            }
            return new OpenIntentResult(winner, Created: false);
        }
        return new OpenIntentResult(intent, Created: true);
    }

    private Task<PaymentIntent?> FindOpenIntentAsync(Guid garageId, Guid invoiceId, Guid createdBy, CancellationToken ct) =>
        db.PaymentIntents.AsNoTracking()
            .Where(pi => pi.GarageId == garageId && pi.InvoiceId == invoiceId && pi.CreatedBy == createdBy
                         && pi.ConsumedAt == null)
            .OrderBy(pi => pi.CreatedAt).ThenBy(pi => pi.Id)
            .FirstOrDefaultAsync(ct);

    public Task<PaymentIntent?> FindIntentAsync(Guid idempotencyKey, CancellationToken ct = default) =>
        db.PaymentIntents.AsNoTracking().SingleOrDefaultAsync(pi => pi.IdempotencyKey == idempotencyKey, ct);

    public Task<Payment?> FindPaymentByKeyAsync(Guid idempotencyKey, CancellationToken ct = default) =>
        db.Payments.AsNoTracking().SingleOrDefaultAsync(p => p.IdempotencyKey == idempotencyKey, ct);

    public async Task<PaymentWriteResult> RecordAsync(NewPaymentFields fields, CancellationToken ct = default)
    {
        var ownTransaction = db.Database.CurrentTransaction is null
            ? await db.Database.BeginTransactionAsync(ct)
            : null;
        Payment? payment = null;
        Invoice? invoice = null;
        PaymentIntent? intent = null;
        try
        {
            // Row lock on the invoice (shared with InvoiceMutationRepository.VoidAsync): two
            // concurrent payments on the same invoice serialize here, so each one reconciles
            // against the other's committed TotalPaid -- no lost update, and two payments that
            // together exceed the balance cannot both pass the overpayment check. Same-key
            // duplicates serialize here too, and the second sees the consumed intent below.
            // xmin selected explicitly (SELECT * never returns system columns). The tenant
            // query filter is composed around this SQL by EF.
            invoice = await db.Invoices
                .FromSql($"SELECT *, xmin FROM invoices WHERE id = {fields.InvoiceId} FOR UPDATE")
                .SingleOrDefaultAsync(ct);
            if (invoice is null)
            {
                return new PaymentWriteResult(PaymentWriteOutcome.InvoiceNotFound, null, 0m);
            }

            intent = await db.PaymentIntents.SingleOrDefaultAsync(pi => pi.IdempotencyKey == fields.IdempotencyKey, ct);
            if (intent is null || intent.InvoiceId != fields.InvoiceId || intent.CreatedBy != fields.RecordedBy)
            {
                return new PaymentWriteResult(PaymentWriteOutcome.IntentInvalid, null, 0m);
            }
            if (intent.ConsumedAt is not null)
            {
                var original = await FindPaymentByKeyAsync(fields.IdempotencyKey, ct);
                return new PaymentWriteResult(PaymentWriteOutcome.Replayed, original, invoice.Total - invoice.TotalPaid);
            }

            switch (invoice.Status)
            {
                case InvoiceStatuses.Voided:
                    return new PaymentWriteResult(PaymentWriteOutcome.InvoiceVoided, null, 0m);
                case InvoiceStatuses.Paid:
                    return new PaymentWriteResult(PaymentWriteOutcome.InvoiceAlreadyPaid, null, 0m);
                case InvoiceStatuses.Unpaid:
                case InvoiceStatuses.Partial:
                    break;
                default:
                    return new PaymentWriteResult(PaymentWriteOutcome.InvoiceNotPayable, null, 0m);
            }

            var reconciliation = PaymentReconciliation.Apply(invoice.Total, invoice.TotalPaid, fields.Amount);
            if (reconciliation.Outcome == ReconciliationOutcome.Overpayment)
            {
                return new PaymentWriteResult(PaymentWriteOutcome.Overpayment, null, reconciliation.BalanceDue);
            }
            if (reconciliation.Outcome != ReconciliationOutcome.Ok)
            {
                // Amount shape is validated by PaymentService before this call; reaching
                // here means a caller skipped that validation -- fail closed.
                throw new InvalidOperationException($"Payment amount rejected by reconciliation: {reconciliation.Outcome}.");
            }

            var now = DateTimeOffset.UtcNow;
            payment = new Payment
            {
                GarageId = invoice.GarageId,
                InvoiceId = invoice.Id,
                Amount = fields.Amount,
                Method = fields.Method,
                Reference = fields.Reference,
                Notes = fields.Notes,
                IdempotencyKey = fields.IdempotencyKey,
                RecordedBy = fields.RecordedBy,
                RecordedAt = now,
            };
            db.Payments.Add(payment);

            invoice.TotalPaid = reconciliation.TotalPaid;
            invoice.Status = reconciliation.Status;
            invoice.UpdatedAt = now;
            intent.ConsumedAt = now;

            try
            {
                await db.SaveChangesAsync(ct);
            }
            catch (DbUpdateConcurrencyException)
            {
                throw new InvoiceConcurrencyConflictException(invoice.Id);
            }
            catch (DbUpdateException ex) when (IsUniqueViolation(ex, IdempotencyIndex) && ownTransaction is not null)
            {
                // Last line of defence: the (garage_id, idempotency_key) unique index caught a
                // duplicate the intent lock did not. Treat it as the replay it is -- roll back,
                // forget this attempt's tracked changes, and return the original payment.
                await ownTransaction.RollbackAsync(ct);
                Forget(payment, invoice, intent);
                var original = await FindPaymentByKeyAsync(fields.IdempotencyKey, ct);
                return new PaymentWriteResult(PaymentWriteOutcome.Replayed, original, 0m);
            }

            if (ownTransaction is not null)
            {
                await ownTransaction.CommitAsync(ct);
            }
            return new PaymentWriteResult(PaymentWriteOutcome.Recorded, payment, reconciliation.BalanceDue);
        }
        finally
        {
            if (ownTransaction is not null)
            {
                await ownTransaction.DisposeAsync();
            }
        }
    }

    private void Forget(params object?[] entities)
    {
        foreach (var entity in entities)
        {
            if (entity is not null)
            {
                db.Entry(entity).State = EntityState.Detached;
            }
        }
    }

    private static bool IsUniqueViolation(DbUpdateException ex, string constraintName) =>
        ex.InnerException is PostgresException { SqlState: PostgresErrorCodes.UniqueViolation } pg
        && pg.ConstraintName == constraintName;
}
