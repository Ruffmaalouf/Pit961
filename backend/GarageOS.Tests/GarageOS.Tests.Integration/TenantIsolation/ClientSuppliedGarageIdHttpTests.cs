using System.Net;
using System.Net.Http.Json;
using GarageOS.Domain.Common;
using GarageOS.Domain.Entities;
using GarageOS.Tests.Integration.TestSupport;
using Microsoft.EntityFrameworkCore;
using static GarageOS.Tests.Integration.Invoices.InvoiceTestSupport;

namespace GarageOS.Tests.Integration.TenantIsolation;

/// <summary>
/// The real proof that a client cannot choose the garage a row is created in: every create
/// endpoint is POSTed a body that also carries a FOREIGN, existing garage's id under both
/// <c>garageId</c> and <c>GarageId</c> (at the top level and, for estimates, inside items), and
/// the stored row must belong to the caller's garage -- with nothing created in the foreign one.
/// (The DbContext-level tests in this folder only check TenantGuard and cannot prove this.)
/// </summary>
[Collection("Integration")]
public class ClientSuppliedGarageIdHttpTests(IntegrationTestFixture fixture)
{
    private async Task<(GarageHarness H, Guid Foreign)> SetUpAsync()
    {
        var h = await GarageHarness.CreateAsync(fixture);
        var others = new TwoTenantFixture();
        await others.SeedAsync(fixture);
        return (h, others.TenantB.Garage.Id);
    }

    private static Dictionary<string, object?> WithForeignGarage(Guid foreign, Dictionary<string, object?> body)
    {
        body["garageId"] = foreign;
        body["GarageId"] = foreign;
        return body;
    }

    private async Task AssertOnlyCallerOwnsAsync<T>(
        GarageHarness h, Guid foreign, Func<GarageOS.Infrastructure.Data.AppDbContext, IQueryable<T>> set, int expectedCount = 1)
        where T : class, ITenantOwned
    {
        await using var db = h.Db();
        var rows = await set(db).IgnoreQueryFilters().ToListAsync();
        Assert.Equal(expectedCount, rows.Count);
        Assert.All(rows, r => Assert.Equal(h.GarageId, r.GarageId));
        Assert.DoesNotContain(rows, r => r.GarageId == foreign);
    }

    [Fact]
    public async Task CreateCustomer_ForeignGarageIdInBody_IsIgnored_RowBelongsToCaller()
    {
        var (h, foreign) = await SetUpAsync();

        var response = await h.SendAsync("owner", HttpMethod.Post, "/api/v1/customers", WithForeignGarage(foreign, new()
        {
            ["firstName"] = "Eve", ["phone"] = "+961 70 000 001", ["isFleet"] = false,
        }));

        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        await AssertOnlyCallerOwnsAsync<Customer>(h, foreign, d => d.Customers);
    }

    [Fact]
    public async Task CreateVehicle_ForeignGarageIdInBody_IsIgnored_RowBelongsToCaller()
    {
        var (h, foreign) = await SetUpAsync();
        var customer = await h.SeedCustomerAsync();

        var response = await h.SendAsync("owner", HttpMethod.Post, "/api/v1/vehicles", WithForeignGarage(foreign, new()
        {
            ["customerId"] = customer.Id, ["plateNumber"] = "EVE1", ["plateCountry"] = "LB", ["make"] = "Kia", ["model"] = "Rio",
        }));

        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        await AssertOnlyCallerOwnsAsync<Vehicle>(h, foreign, d => d.Vehicles);
    }

    [Fact]
    public async Task CreateJob_ForeignGarageIdInBody_IsIgnored_RowBelongsToCaller_AndSoIsItsHistory()
    {
        var (h, foreign) = await SetUpAsync();
        var customer = await h.SeedCustomerAsync();
        var vehicle = await h.SeedVehicleAsync(customer.Id);

        var response = await h.SendAsync("owner", HttpMethod.Post, "/api/v1/jobs", WithForeignGarage(foreign, new()
        {
            ["customerId"] = customer.Id, ["vehicleId"] = vehicle.Id, ["source"] = "walk_in",
            ["customerWaiting"] = false, ["overnight"] = false, ["isWarrantyReturn"] = false,
        }));

        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        await AssertOnlyCallerOwnsAsync<Job>(h, foreign, d => d.Jobs);
    }

    [Fact]
    public async Task TransitionJob_ForeignGarageIdInBody_IsIgnored_HistoryRowBelongsToCaller()
    {
        var (h, foreign) = await SetUpAsync();
        var job = await h.SeedJobAsync(JobStatuses.CheckedIn);

        var response = await h.SendAsync("owner", HttpMethod.Post, $"/api/v1/jobs/{job.Id}/status-transitions",
            WithForeignGarage(foreign, new() { ["targetStatus"] = JobStatuses.EstimatePending }));

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        await AssertOnlyCallerOwnsAsync<JobHistoryEntry>(h, foreign, d => d.JobHistory);
    }

    [Fact]
    public async Task CreateEstimate_ForeignGarageIdInBodyAndItems_IsIgnored_EstimateAndItemsBelongToCaller()
    {
        var (h, foreign) = await SetUpAsync();
        var job = await h.SeedJobAsync();

        var response = await h.SendAsync("owner", HttpMethod.Post, "/api/v1/estimates", WithForeignGarage(foreign, new()
        {
            ["jobId"] = job.Id, ["type"] = "standard",
            ["items"] = new[]
            {
                WithForeignGarage(foreign, new() { ["type"] = "part", ["description"] = "Pads", ["quantity"] = 1, ["unitCost"] = 0, ["unitPrice"] = 10, ["sortOrder"] = 0 }),
                WithForeignGarage(foreign, new() { ["type"] = "labor", ["description"] = "Fit", ["quantity"] = 1, ["unitCost"] = 0, ["unitPrice"] = 20, ["sortOrder"] = 1 }),
            },
        }));

        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        await AssertOnlyCallerOwnsAsync<Estimate>(h, foreign, d => d.Estimates);
        await AssertOnlyCallerOwnsAsync<EstimateItem>(h, foreign, d => d.EstimateItems, expectedCount: 2);
    }

    [Fact]
    public async Task CreateRepairTask_ForeignGarageIdInBody_IsIgnored_RowBelongsToCaller()
    {
        var (h, foreign) = await SetUpAsync();
        var job = await h.SeedJobAsync(JobStatuses.InProgress);

        var response = await h.SendAsync("owner", HttpMethod.Post, "/api/v1/repair-tasks", WithForeignGarage(foreign, new()
        {
            ["jobId"] = job.Id, ["name"] = "Replace pads", ["outsourced"] = false, ["sortOrder"] = 0,
        }));

        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        await AssertOnlyCallerOwnsAsync<RepairTask>(h, foreign, d => d.RepairTasks);
    }

    [Fact]
    public async Task CreateJobPart_ForeignGarageIdInBody_IsIgnored_RowBelongsToCaller()
    {
        var (h, foreign) = await SetUpAsync();
        var job = await h.SeedJobAsync(JobStatuses.InProgress);

        var response = await h.SendAsync("owner", HttpMethod.Post, "/api/v1/parts", WithForeignGarage(foreign, new()
        {
            ["jobId"] = job.Id, ["name"] = "Pads", ["quantity"] = 1, ["unitCost"] = 5, ["unitPrice"] = 9, ["suppliedBy"] = "garage",
        }));

        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        await AssertOnlyCallerOwnsAsync<JobPart>(h, foreign, d => d.JobParts);
    }

    [Fact]
    public async Task InvoicePaymentIntentAndPayment_ForeignGarageIdInBodies_AreIgnored_RowsBelongToCaller()
    {
        var (h, foreign) = await SetUpAsync();
        var (job, _) = await CompletedJobWithApprovedEstimateAsync(h);

        var invoiceResponse = await h.SendAsync("owner", HttpMethod.Post, $"/api/v1/jobs/{job.Id}/invoices",
            WithForeignGarage(foreign, new()));
        Assert.Equal(HttpStatusCode.Created, invoiceResponse.StatusCode);
        var invoice = (await invoiceResponse.Content.ReadFromJsonAsync<GarageOS.Api.Contracts.InvoiceDetailDto>())!;

        var intentResponse = await h.SendAsync("owner", HttpMethod.Post, $"/api/v1/invoices/{invoice.Id}/payment-intents",
            WithForeignGarage(foreign, new()));
        Assert.Equal(HttpStatusCode.Created, intentResponse.StatusCode);
        var key = (await intentResponse.Content.ReadFromJsonAsync<GarageOS.Api.Contracts.PaymentIntentDto>())!.IdempotencyKey;

        var paymentResponse = await h.SendAsync("owner", HttpMethod.Post, $"/api/v1/invoices/{invoice.Id}/payments",
            WithForeignGarage(foreign, new() { ["idempotencyKey"] = key, ["amount"] = 50m, ["method"] = "cash" }));
        Assert.Equal(HttpStatusCode.Created, paymentResponse.StatusCode);

        await AssertOnlyCallerOwnsAsync<Invoice>(h, foreign, d => d.Invoices);
        await AssertOnlyCallerOwnsAsync<PaymentIntent>(h, foreign, d => d.PaymentIntents);
        await AssertOnlyCallerOwnsAsync<Payment>(h, foreign, d => d.Payments);
    }

    [Fact]
    public async Task Update_ForeignGarageIdInBody_CannotMoveARowToAnotherGarage()
    {
        var (h, foreign) = await SetUpAsync();
        var customer = await h.SeedCustomerAsync();

        var response = await h.SendAsync("owner", HttpMethod.Put, $"/api/v1/customers/{customer.Id}", WithForeignGarage(foreign, new()
        {
            ["firstName"] = "Moved", ["phone"] = "+961 70 000 002", ["isFleet"] = false,
        }));

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        await AssertOnlyCallerOwnsAsync<Customer>(h, foreign, d => d.Customers);
        await using var db = h.Db();
        Assert.Equal("Moved", (await db.Customers.SingleAsync()).FirstName);
    }
}
