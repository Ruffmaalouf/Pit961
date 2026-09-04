using GarageOS.Domain.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace GarageOS.Infrastructure.Data.Configurations;

public sealed class JobPartConfiguration : IEntityTypeConfiguration<JobPart>
{
    public void Configure(EntityTypeBuilder<JobPart> builder)
    {
        builder.HasKey(jp => jp.Id);
        builder.Property(jp => jp.Id).ValueGeneratedNever();
        builder.Property(jp => jp.Name).IsRequired();
        builder.Property(jp => jp.SuppliedBy).IsRequired();
        builder.Property(jp => jp.Status).HasMaxLength(32).IsRequired();
        builder.Property(jp => jp.Quantity).HasPrecision(12, 3);
        builder.Property(jp => jp.UnitCost).HasPrecision(12, 2);
        builder.Property(jp => jp.UnitPrice).HasPrecision(12, 2);

        builder.ToTable(t => t.HasCheckConstraint("ck_job_parts_status",
            "status IN ('needed','searching','ordered','arrived','installed','returned'," +
            "'issue_wrong_part','issue_damaged')"));

        // P2-WP5: Postgres's built-in xmin system column as an EF Core concurrency token,
        // same pattern/rationale as RepairTaskConfiguration.cs/JobConfiguration.cs/
        // EstimateConfiguration.cs -- two actors (e.g. a mechanic marking a part installed
        // and a manager marking it returned) can race on the same row. `dotnet ef
        // migrations add` still scaffolds a spurious AddColumn<uint>("xmin", ...) for this
        // shadow property; hand-removed from the generated migration's Up/Down exactly as
        // those files' remarks describe.
        builder.Property<uint>("xmin").IsRowVersion();

        // supplier_id intentionally has no FK — see WP-3 brief §2 (V1.1 suppliers table gap).
        builder.HasOne<Garage>().WithMany().HasForeignKey(jp => jp.GarageId).OnDelete(DeleteBehavior.NoAction);
        builder.HasOne<Job>().WithMany().HasForeignKey(jp => jp.JobId).OnDelete(DeleteBehavior.NoAction);

        builder.HasIndex(jp => jp.GarageId).HasDatabaseName("job_parts_garage_idx");
        builder.HasIndex(jp => jp.JobId).HasDatabaseName("job_parts_job_idx");
        // P2-WP5: supports the same garage/job/status-scoped work-item query pattern as
        // RepairTask's composite index. Composite, additive to the existing single-column
        // GarageId/JobId indexes above (not a replacement for them).
        builder.HasIndex(jp => new { jp.GarageId, jp.JobId, jp.Status })
            .HasDatabaseName("job_parts_garage_job_status_idx");
    }
}
