using GarageOS.Domain.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace GarageOS.Infrastructure.Data.Configurations;

public sealed class InvoiceConfiguration : IEntityTypeConfiguration<Invoice>
{
    public void Configure(EntityTypeBuilder<Invoice> builder)
    {
        builder.HasKey(i => i.Id);
        builder.Property(i => i.Id).ValueGeneratedNever();
        builder.Property(i => i.InvoiceNumber).IsRequired();
        // P2-WP10 (KI-5 rider): explicit column defaults where meaningful -- a new invoice is
        // unpaid with nothing paid, no tax and no discount unless stated otherwise.
        builder.Property(i => i.Status).HasMaxLength(32).IsRequired().HasDefaultValue("unpaid");
        builder.Property(i => i.Subtotal).HasPrecision(12, 2);
        builder.Property(i => i.Total).HasPrecision(12, 2);
        builder.Property(i => i.TaxAmount).HasPrecision(12, 2).HasDefaultValue(0m);
        builder.Property(i => i.DiscountAmount).HasPrecision(12, 2).HasDefaultValue(0m);
        builder.Property(i => i.TotalPaid).HasPrecision(12, 2).HasDefaultValue(0m);
        builder.Property(i => i.DisplayRateSnapshot).HasPrecision(12, 4);

        builder.ToTable(t =>
        {
            t.HasCheckConstraint("ck_invoices_status",
                "status IN ('unpaid','partial','paid','voided','written_off')");
            // P2-WP6: a voided invoice must always say why (AddInvoiceVoidReasonCheck).
            t.HasCheckConstraint("ck_invoices_void_reason",
                "voided_at IS NULL OR void_reason IS NOT NULL");
            // Security re-verification: an invoice is never negative (AddInvoiceAmountChecks)
            // -- the database backstop behind InvoiceService's DiscountExceedsTotal refusal.
            t.HasCheckConstraint("ck_invoices_subtotal_nonnegative", "subtotal >= 0");
            t.HasCheckConstraint("ck_invoices_discount_nonnegative", "discount_amount >= 0");
            t.HasCheckConstraint("ck_invoices_total_nonnegative", "total >= 0");
            t.HasCheckConstraint("ck_invoices_total_paid_nonnegative", "total_paid >= 0");
        });

        // P2-WP6: Postgres's built-in xmin system column as an EF Core concurrency token --
        // same pattern/rationale as JobConfiguration/EstimateConfiguration/
        // RepairTaskConfiguration. `dotnet ef migrations add` scaffolds a spurious
        // AddColumn<uint>("xmin", ...) for this shadow property; it is hand-removed from the
        // generated migration (AddInvoiceVoidReasonCheck) because "xmin" already exists on
        // every table and Postgres rejects adding a column by that name.
        builder.Property<uint>("xmin").IsRowVersion();

        // FKs confirmed per P2-WP6's Database work: invoices.job_id -> jobs.id (and the new
        // invoices.estimate_id -> estimates.id source-of-totals audit link).
        builder.HasOne<Garage>().WithMany().HasForeignKey(i => i.GarageId).OnDelete(DeleteBehavior.NoAction);
        builder.HasOne<Job>().WithMany().HasForeignKey(i => i.JobId).OnDelete(DeleteBehavior.NoAction);
        builder.HasOne<Estimate>().WithMany().HasForeignKey(i => i.EstimateId).OnDelete(DeleteBehavior.NoAction);
        builder.HasOne<User>().WithMany().HasForeignKey(i => i.VoidedBy).OnDelete(DeleteBehavior.NoAction);
        builder.HasOne<User>().WithMany().HasForeignKey(i => i.CreatedBy).OnDelete(DeleteBehavior.NoAction);

        builder.HasIndex(i => new { i.GarageId, i.InvoiceNumber }).IsUnique().HasDatabaseName("invoices_number_idx");
        // Both job_id indexes use the NAMED HasIndex(expr, name) overload so EF keeps them as
        // two distinct indexes instead of collapsing them onto one builder -- the exact KI-9
        // bug GarageConfiguration documents. SchemaCatalogTests asserts both exist.
        builder.HasIndex(i => i.JobId, "invoices_job_idx").HasDatabaseName("invoices_job_idx");
        // P2-WP6: at most ONE non-voided invoice per job -- the database backstop for two
        // concurrent invoice generations on the same job (DuplicateActiveInvoiceException).
        builder.HasIndex(i => i.JobId, "invoices_job_active_idx")
            .HasDatabaseName("invoices_job_active_idx").IsUnique().HasFilter("status <> 'voided'");
        // P2-WP6 (AddInvoicePaymentIndexes): Money-screen status filter and per-job lookup,
        // both tenant-leading.
        builder.HasIndex(i => new { i.GarageId, i.Status }).HasDatabaseName("invoices_garage_status_idx");
        builder.HasIndex(i => new { i.GarageId, i.JobId }).HasDatabaseName("invoices_garage_job_idx");
        builder.HasIndex(i => i.EstimateId)
            .HasDatabaseName("invoices_estimate_idx").HasFilter("estimate_id IS NOT NULL");
    }
}
