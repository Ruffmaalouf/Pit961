using GarageOS.Domain.Common;
using GarageOS.Domain.Entities;
using GarageOS.Infrastructure.Data;
using GarageOS.Tests.Integration.TestSupport;
using Microsoft.EntityFrameworkCore;

namespace GarageOS.Tests.Integration.TenantIsolation;

/// <summary>
/// WP-3 brief §16 coverage-completeness meta-test: proves AppDbContext's reflection-based
/// global query filter setup (ApplyTenantQueryFilters) is applied to EVERY entity that
/// implements <see cref="ITenantOwned"/> in the Domain assembly — not just the ones the
/// per-resource tenant-isolation tests happen to sample. This guards against the class of
/// bug where a new tenant-owned entity is added later (a future WP) but someone forgets to
/// wire it into the filter loop: that entity would silently leak cross-tenant data with no
/// single per-resource test catching it, since each per-resource suite only proves its own
/// resource is filtered, never that the filter loop covers the whole entity set.
/// </summary>
[Collection("Integration")]
public class QueryFilterCoverageTests(IntegrationTestFixture fixture)
{
    [Fact]
    public void EveryITenantOwnedEntity_HasANonNullGlobalQueryFilter()
    {
        using var db = fixture.CreateAppDbContext(new FakeCurrentTenant());

        var tenantOwnedClrTypes = typeof(ITenantOwned).Assembly.GetTypes()
            .Where(t => t is { IsClass: true, IsAbstract: false } && typeof(ITenantOwned).IsAssignableFrom(t))
            .ToHashSet();

        Assert.NotEmpty(tenantOwnedClrTypes);

        foreach (var clrType in tenantOwnedClrTypes)
        {
            var entityType = db.Model.FindEntityType(clrType);
            Assert.True(entityType is not null, $"{clrType.Name} implements ITenantOwned but is not part of AppDbContext's model.");
            Assert.True(entityType!.GetQueryFilter() is not null, $"{clrType.Name} implements ITenantOwned but has no global query filter applied.");
        }
    }

    /// <summary>
    /// Behavioural counterpart of the structural check above: for EVERY ITenantOwned entity type
    /// (found by reflection over the model) a row owned by another garage must not be returned by a
    /// plain, unfiltered-by-hand <c>Set&lt;T&gt;()</c> query under the current tenant, while the current
    /// tenant's own row must be. A new ITenantOwned entity without a seeder here fails the test, so
    /// coverage cannot silently rot.
    /// </summary>
    [Fact]
    public async Task EveryITenantOwnedEntity_OtherGaragesRow_IsNotReturnedByAPlainSetQuery()
    {
        await fixture.ResetDatabaseAsync();
        var tenants = new TwoTenantFixture();
        await tenants.SeedAsync(fixture); // owner user, garage_settings and garage_sequences for both garages
        var a = tenants.TenantA.Garage.Id;
        var b = tenants.TenantB.Garage.Id;
        await SeedGraphAsync(a, tenants.TenantA.Owner.Id);
        await SeedGraphAsync(b, tenants.TenantB.Owner.Id);

        await using var db = fixture.CreateAppDbContext(new FakeCurrentTenant { GarageId = a });
        var tenantOwned = db.Model.GetEntityTypes()
            .Select(e => e.ClrType)
            .Where(t => typeof(ITenantOwned).IsAssignableFrom(t))
            .OrderBy(t => t.Name)
            .ToList();
        Assert.NotEmpty(tenantOwned);

        var setMethod = typeof(DbContext).GetMethods().Single(m => m.Name == nameof(DbContext.Set) && m.GetParameters().Length == 0);
        foreach (var clrType in tenantOwned)
        {
            var rows = ((System.Collections.IEnumerable)setMethod.MakeGenericMethod(clrType).Invoke(db, null)!)
                .Cast<ITenantOwned>().ToList();

            Assert.True(rows.Count > 0, $"{clrType.Name}: the current tenant's own seeded row was not returned (seeder missing or filter too strict).");
            Assert.All(rows, r => Assert.True(
                r.GarageId == a,
                $"{clrType.Name}: a row owned by garage {r.GarageId} leaked into a query made as garage {a}."));

            // Prove the other garage really has a row of this type (otherwise the check above is vacuous).
            await using var asB = fixture.CreateAppDbContext(new FakeCurrentTenant { GarageId = b });
            var otherRows = ((System.Collections.IEnumerable)setMethod.MakeGenericMethod(clrType).Invoke(asB, null)!)
                .Cast<ITenantOwned>().ToList();
            Assert.True(otherRows.Count > 0, $"{clrType.Name}: no row was seeded for the other garage, so isolation is unproven.");
            Assert.All(otherRows, r => Assert.Equal(b, r.GarageId));
        }
    }

    /// <summary>One row of every tenant-owned entity type for the given garage.</summary>
    private async Task SeedGraphAsync(Guid garageId, Guid ownerUserId)
    {
        var customer = await ResourceSeedHelpers.SeedCustomerAsync(fixture, garageId);
        await ResourceSeedHelpers.SeedVehicleAsync(fixture, garageId, customer.Id);
        await ResourceSeedHelpers.SeedUserAsync(fixture, garageId, "mechanic");
        var job = await ResourceSeedHelpers.SeedJobAsync(fixture, garageId);
        var estimate = await ResourceSeedHelpers.SeedEstimateAsync(fixture, garageId, job.Id);
        await ResourceSeedHelpers.SeedRepairTaskAsync(fixture, garageId, job.Id);
        await ResourceSeedHelpers.SeedJobPartAsync(fixture, garageId, job.Id);
        var invoice = await ResourceSeedHelpers.SeedInvoiceAsync(fixture, garageId, job.Id);

        await using var db = fixture.CreateAppDbContext(new FakeCurrentTenant { GarageId = garageId });
        db.EstimateItems.Add(new EstimateItem { GarageId = garageId, EstimateId = estimate.Id, Type = "part", Description = "Seed item" });
        db.Payments.Add(new Payment { GarageId = garageId, InvoiceId = invoice.Id, Amount = 10m, Method = "cash" });
        db.PaymentIntents.Add(new PaymentIntent { GarageId = garageId, InvoiceId = invoice.Id, CreatedBy = ownerUserId });
        db.JobHistory.Add(new JobHistoryEntry
        {
            GarageId = garageId, JobId = job.Id, ActorName = "Seed Actor", ActorRole = "owner",
            EventType = "seed_event", Summary = "Seed history entry",
        });
        await db.SaveChangesAsync();
    }

    [Fact]
    public void NoEntityOutsideITenantOwned_HasATenantQueryFilter()
    {
        // Guards the inverse direction: a filter should never be applied to an entity that
        // doesn't declare ITenantOwned, which would indicate the reflection loop is matching
        // on something looser than the marker interface (e.g. a "GarageId"-named property).
        using var db = fixture.CreateAppDbContext(new FakeCurrentTenant());

        var tenantOwnedClrTypes = typeof(ITenantOwned).Assembly.GetTypes()
            .Where(t => t is { IsClass: true, IsAbstract: false } && typeof(ITenantOwned).IsAssignableFrom(t))
            .ToHashSet();

        foreach (var entityType in db.Model.GetEntityTypes())
        {
            if (entityType.ClrType is null || tenantOwnedClrTypes.Contains(entityType.ClrType))
            {
                continue;
            }

            Assert.True(entityType.GetQueryFilter() is null, $"{entityType.ClrType.Name} does not implement ITenantOwned but has a tenant query filter applied.");
        }
    }
}
