using GarageOS.Domain.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace GarageOS.Infrastructure.Data.Configurations;

public static class PaymentIntentIndexes
{
    /// <summary>Unique partial index: one unconsumed intent per (garage, invoice, user).</summary>
    public const string OpenIntentPerUser = "payment_intents_open_per_user_idx";
}

/// <summary>P2-WP6: server-issued payment idempotency keys (see PaymentIntent).</summary>
public sealed class PaymentIntentConfiguration : IEntityTypeConfiguration<PaymentIntent>
{
    public void Configure(EntityTypeBuilder<PaymentIntent> builder)
    {
        builder.ToTable("payment_intents");
        builder.HasKey(pi => pi.Id);
        builder.Property(pi => pi.Id).ValueGeneratedNever();
        builder.Property(pi => pi.CreatedAt).HasDefaultValueSql("now()"); // KI-5 rider

        builder.HasOne<Garage>().WithMany().HasForeignKey(pi => pi.GarageId).OnDelete(DeleteBehavior.NoAction);
        builder.HasOne<Invoice>().WithMany().HasForeignKey(pi => pi.InvoiceId).OnDelete(DeleteBehavior.NoAction);
        builder.HasOne<User>().WithMany().HasForeignKey(pi => pi.CreatedBy).OnDelete(DeleteBehavior.NoAction);

        // A key is globally unique per garage, mirroring payments_idempotency_idx.
        builder.HasIndex(pi => new { pi.GarageId, pi.IdempotencyKey }).IsUnique()
            .HasDatabaseName("payment_intents_key_idx");
        builder.HasIndex(pi => pi.InvoiceId).HasDatabaseName("payment_intents_invoice_idx");

        // Fix round (Security L): at most ONE unconsumed intent per (garage, invoice, user).
        // PaymentMutationRepository.CreateIntentAsync reuses that row instead of inserting a new
        // one, and treats a violation of this index (two concurrent requests) as "the other
        // request created it" -- so intents can no longer be minted without bound.
        builder.HasIndex(pi => new { pi.GarageId, pi.InvoiceId, pi.CreatedBy })
            .IsUnique()
            .HasFilter("consumed_at IS NULL")
            .HasDatabaseName(PaymentIntentIndexes.OpenIntentPerUser);
    }
}
