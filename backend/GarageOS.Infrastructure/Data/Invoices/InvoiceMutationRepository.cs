using GarageOS.Application.Abstractions;
using GarageOS.Application.Common;
using GarageOS.Domain.Common;
using GarageOS.Domain.Entities;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace GarageOS.Infrastructure.Data.Invoices;

/// <summary>
/// P2-WP6 / P2-WP7. The single Infrastructure class permitted to write Invoice GENERATION
/// and VOID state: it inserts invoice rows (number, amounts, source estimate, unpaid status)
/// and writes Status=voided/VoidedAt/VoidedBy/VoidReason. It never writes TotalPaid or the
/// partial/paid statuses (PaymentMutationRepository owns those). Enforced by
/// InvoiceMutationBoundaryTests.
/// </summary>
public sealed class InvoiceMutationRepository(AppDbContext db) : IInvoiceMutationRepository
{
    /// <summary>Unique partial index: at most one non-voided invoice per job.</summary>
    public const string ActiveInvoicePerJobIndex = "invoices_job_active_idx";

    public Task<Invoice?> FindByIdAsync(Guid invoiceId, CancellationToken ct = default) =>
        db.Invoices.AsNoTracking().SingleOrDefaultAsync(i => i.Id == invoiceId, ct);

    public async Task<string> AllocateNextInvoiceNumberAsync(Guid garageId, string prefix, CancellationToken ct = default)
    {
        // Identical mechanism to JobMutationRepository.AllocateNextJobNumberAsync: a single
        // UPDATE ... RETURNING takes the garage_sequences row lock, so concurrent invoice
        // generations in one garage serialize on it and can never receive the same number;
        // running inside the insert transaction means a rollback also rolls the increment
        // back (no gap). Materialized with ToListAsync + Single() for the same
        // "non-composable SQL" reason documented there.
        var allocated = (await db.Database
            .SqlQuery<long>($"""
                UPDATE garage_sequences
                SET next_invoice_number = next_invoice_number + 1
                WHERE garage_id = {garageId}
                RETURNING next_invoice_number - 1
                """)
            .ToListAsync(ct))
            .Single();

        return $"{prefix}{allocated:D6}";
    }

    public async Task<Invoice> InsertAsync(NewInvoiceFields fields, CancellationToken ct = default)
    {
        // Joins the caller's transaction (InvoiceService composes this insert with the job's
        // completed -> invoiced transition through IUnitOfWork); opens its own otherwise so
        // the raw-SQL number allocation and the insert are always atomic.
        var ownTransaction = db.Database.CurrentTransaction is null
            ? await db.Database.BeginTransactionAsync(ct)
            : null;
        try
        {
            var now = DateTimeOffset.UtcNow;
            var invoice = new Invoice
            {
                GarageId = fields.GarageId,
                JobId = fields.JobId,
                EstimateId = fields.EstimateId,
                InvoiceNumber = await AllocateNextInvoiceNumberAsync(fields.GarageId, fields.InvoicePrefix, ct),
                // Fix round: a zero-total invoice is born settled ("paid", nothing to collect).
                Status = InvoiceStatuses.InitialFor(fields.Total),
                Subtotal = fields.Subtotal,
                DiscountAmount = fields.DiscountAmount,
                TaxAmount = fields.TaxAmount,
                Total = fields.Total,
                CreatedBy = fields.CreatedBy,
                IssuedAt = now,
                CreatedAt = now,
                UpdatedAt = now,
            };
            db.Invoices.Add(invoice);

            try
            {
                await db.SaveChangesAsync(ct);
            }
            catch (DbUpdateException ex) when (IsUniqueViolation(ex, ActiveInvoicePerJobIndex))
            {
                throw new DuplicateActiveInvoiceException(fields.JobId);
            }

            if (ownTransaction is not null)
            {
                await ownTransaction.CommitAsync(ct);
            }
            return invoice;
        }
        finally
        {
            if (ownTransaction is not null)
            {
                await ownTransaction.DisposeAsync();
            }
        }
    }

    public async Task<InvoiceVoidWriteOutcome> VoidAsync(
        Guid invoiceId, Guid voidedBy, string reason, CancellationToken ct = default)
    {
        var ownTransaction = db.Database.CurrentTransaction is null
            ? await db.Database.BeginTransactionAsync(ct)
            : null;
        try
        {
            // Row lock shared with PaymentMutationRepository.RecordAsync: a payment and a void
            // on the same invoice serialize here, so the "no payment recorded" re-check below
            // cannot be invalidated before this transaction commits. xmin is selected
            // explicitly because SELECT * never returns Postgres system columns and EF needs
            // it as the concurrency token. The tenant query filter is composed around this
            // SQL by EF, so another garage's invoice is never returned.
            var invoice = await db.Invoices
                .FromSql($"SELECT *, xmin FROM invoices WHERE id = {invoiceId} FOR UPDATE")
                .SingleOrDefaultAsync(ct);
            if (invoice is null)
            {
                return InvoiceVoidWriteOutcome.NotFound;
            }
            if (invoice.Status == InvoiceStatuses.Voided)
            {
                return InvoiceVoidWriteOutcome.AlreadyVoided;
            }
            if (invoice.TotalPaid > 0m
                || await db.Payments.AsNoTracking().AnyAsync(p => p.InvoiceId == invoiceId, ct))
            {
                return InvoiceVoidWriteOutcome.HasPayments;
            }

            var now = DateTimeOffset.UtcNow;
            invoice.Status = InvoiceStatuses.Voided;
            invoice.VoidedAt = now;
            invoice.VoidedBy = voidedBy;
            invoice.VoidReason = reason;
            invoice.UpdatedAt = now;

            try
            {
                await db.SaveChangesAsync(ct);
            }
            catch (DbUpdateConcurrencyException)
            {
                throw new InvoiceConcurrencyConflictException(invoiceId);
            }

            if (ownTransaction is not null)
            {
                await ownTransaction.CommitAsync(ct);
            }
            return InvoiceVoidWriteOutcome.Ok;
        }
        finally
        {
            if (ownTransaction is not null)
            {
                await ownTransaction.DisposeAsync();
            }
        }
    }

    private static bool IsUniqueViolation(DbUpdateException ex, string constraintName) =>
        ex.InnerException is PostgresException { SqlState: PostgresErrorCodes.UniqueViolation } pg
        && pg.ConstraintName == constraintName;
}
