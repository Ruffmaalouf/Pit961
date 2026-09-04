using GarageOS.Domain.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace GarageOS.Infrastructure.Data.Configurations;

public sealed class RepairTaskConfiguration : IEntityTypeConfiguration<RepairTask>
{
    public void Configure(EntityTypeBuilder<RepairTask> builder)
    {
        builder.HasKey(rt => rt.Id);
        builder.Property(rt => rt.Id).ValueGeneratedNever();
        builder.Property(rt => rt.Name).IsRequired();
        builder.Property(rt => rt.Status).HasMaxLength(32).IsRequired();
        builder.Property(rt => rt.OutsourceCost).HasPrecision(12, 2);
        builder.Property(rt => rt.OutsourceBilled).HasPrecision(12, 2);

        builder.ToTable(t => t.HasCheckConstraint("ck_repair_tasks_status",
            "status IN ('pending','in_progress','paused','completed','cancelled')"));

        // P2-WP5: Postgres's built-in xmin system column as an EF Core concurrency token,
        // same pattern/rationale as JobConfiguration.cs/EstimateConfiguration.cs -- a
        // Mechanic starting/completing their own task and a Manager/Owner overriding the
        // same task can race on the same row. `dotnet ef migrations add` still scaffolds a
        // spurious AddColumn<uint>("xmin", ...) for this shadow property; that operation
        // must be hand-removed from the generated migration's Up/Down exactly as those two
        // files' remarks describe -- "xmin" already exists on every table and Postgres
        // rejects adding a column by that name.
        builder.Property<uint>("xmin").IsRowVersion();

        builder.HasOne<Garage>().WithMany().HasForeignKey(rt => rt.GarageId).OnDelete(DeleteBehavior.NoAction);
        builder.HasOne<Job>().WithMany().HasForeignKey(rt => rt.JobId).OnDelete(DeleteBehavior.NoAction);
        builder.HasOne<User>().WithMany().HasForeignKey(rt => rt.AssignedMechanicId).OnDelete(DeleteBehavior.NoAction);

        builder.HasIndex(rt => rt.GarageId).HasDatabaseName("repair_tasks_garage_idx");
        builder.HasIndex(rt => rt.JobId).HasDatabaseName("repair_tasks_job_idx");
        builder.HasIndex(rt => rt.AssignedMechanicId)
            .HasDatabaseName("repair_tasks_mechanic_idx").HasFilter("assigned_mechanic_id IS NOT NULL");
        // P2-WP5: supports the Mechanic own-task-list query ("my tasks in this job with
        // status X, scoped to my garage"). Composite, additive to the existing single-column
        // GarageId/JobId indexes above (not a replacement for them).
        builder.HasIndex(rt => new { rt.GarageId, rt.JobId, rt.Status })
            .HasDatabaseName("repair_tasks_garage_job_status_idx");
    }
}
