using GarageOS.Domain.Entities;
using GarageOS.Tests.Integration.TestSupport;
using Microsoft.EntityFrameworkCore;

namespace GarageOS.Tests.Integration.TenantIsolation;

/// <summary>P2-WP6: payment_intents is tenant-owned. Same DbContext-level isolation proofs
/// as the other *TenantIsolationTests; the HTTP-level "key from another tenant" proof lives
/// in InvoicesApiTests.</summary>
[Collection("Integration")]
public class PaymentIntentsTenantIsolationTests(IntegrationTestFixture fixture)
{
    private static async Task<PaymentIntent> SeedIntentAsync(IntegrationTestFixture fixture, Guid garageId, Guid invoiceId, Guid userId)
    {
        await using var db = fixture.CreateAppDbContext(new FakeCurrentTenant { GarageId = garageId });
        var intent = new PaymentIntent { GarageId = garageId, InvoiceId = invoiceId, CreatedBy = userId };
        db.PaymentIntents.Add(intent);
        await db.SaveChangesAsync();
        return intent;
    }

    private async Task<(TwoTenantFixture Tenants, PaymentIntent A, PaymentIntent B)> SeedBothAsync()
    {
        await fixture.ResetDatabaseAsync();
        var tenants = new TwoTenantFixture();
        await tenants.SeedAsync(fixture);
        var jobA = await ResourceSeedHelpers.SeedJobAsync(fixture, tenants.TenantA.Garage.Id);
        var invoiceA = await ResourceSeedHelpers.SeedInvoiceAsync(fixture, tenants.TenantA.Garage.Id, jobA.Id);
        var a = await SeedIntentAsync(fixture, tenants.TenantA.Garage.Id, invoiceA.Id, tenants.TenantA.Owner.Id);
        var jobB = await ResourceSeedHelpers.SeedJobAsync(fixture, tenants.TenantB.Garage.Id);
        var invoiceB = await ResourceSeedHelpers.SeedInvoiceAsync(fixture, tenants.TenantB.Garage.Id, jobB.Id);
        var b = await SeedIntentAsync(fixture, tenants.TenantB.Garage.Id, invoiceB.Id, tenants.TenantB.Owner.Id);
        return (tenants, a, b);
    }

    [Fact]
    public async Task CrossTenantLookupByIdempotencyKey_ReturnsNothing()
    {
        var (tenants, _, b) = await SeedBothAsync();

        await using var dbAsA = fixture.CreateAppDbContext(new FakeCurrentTenant { GarageId = tenants.TenantA.Garage.Id });

        Assert.Null(await dbAsA.PaymentIntents.FirstOrDefaultAsync(i => i.IdempotencyKey == b.IdempotencyKey));
        Assert.Null(await dbAsA.PaymentIntents.FirstOrDefaultAsync(i => i.Id == b.Id));
    }

    [Fact]
    public async Task List_OnlyReturnsOwnTenantRows()
    {
        var (tenants, a, _) = await SeedBothAsync();

        await using var dbAsA = fixture.CreateAppDbContext(new FakeCurrentTenant { GarageId = tenants.TenantA.Garage.Id });
        var all = await dbAsA.PaymentIntents.ToListAsync();

        Assert.Equal(a.Id, Assert.Single(all).Id);
    }
}
