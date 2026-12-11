using System.Net;
using System.Net.Http.Json;
using GarageOS.Api.Contracts;
using Microsoft.EntityFrameworkCore;
using GarageOS.Tests.Integration.TestSupport;

namespace GarageOS.Tests.Integration.Hardening;

/// <summary>
/// Server-side role gates on the intake/quoting mutations (approved plan + permission
/// matrix): customer/vehicle create+edit, job create+intake edit, estimate create/replace
/// items/submit/record customer decision/revision are owner/manager/advisor only. A denied
/// role (mechanic, accountant) must get 403 with NOTHING persisted; the allowed roles must
/// still succeed. Reads and the unchanged rules (deletes, discount, clear-owner-approval,
/// transitions, tasks, parts) are deliberately not covered here.
/// </summary>
[Collection("Integration")]
public class RoleGatingApiTests(IntegrationTestFixture fixture)
{
    private static object NewCustomer(string first = "Jane") =>
        new CreateCustomerRequest(first, "Doe", "+961 70 111 222", null, null, null, false);

    private static object NewVehicle(Guid customerId) =>
        new CreateVehicleRequest(customerId, "ABC123", "LB", "Toyota", "Corolla", 2015, null, null, null, null, null, null, null, 1000);

    private static object NewJob(Guid customerId, Guid vehicleId) =>
        new CreateJobRequest(customerId, vehicleId, null, null, null, "Noise", null, null, false, "walk_in", false, null, false, null);

    private static EstimateItemRequest Item(decimal price = 100m) => new("part", "Brake pads", null, 1, 0m, price, 0);

    public static TheoryData<string> DeniedRoles => new() { "mechanic", "accountant" };
    public static TheoryData<string> AllowedRoles => new() { "owner", "manager", "advisor" };

    // ---- Customers -------------------------------------------------------------------

    [Theory, MemberData(nameof(DeniedRoles))]
    public async Task CreateCustomer_DeniedRole_Is403_AndNothingPersisted(string role)
    {
        var h = await GarageHarness.CreateAsync(fixture);

        var response = await h.SendAsync(role, HttpMethod.Post, "/api/v1/customers", NewCustomer());

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        await using var db = h.Db();
        Assert.Equal(0, await db.Customers.CountAsync());
    }

    [Theory, MemberData(nameof(AllowedRoles))]
    public async Task CreateCustomer_AllowedRole_Succeeds(string role)
    {
        var h = await GarageHarness.CreateAsync(fixture);

        var response = await h.SendAsync(role, HttpMethod.Post, "/api/v1/customers", NewCustomer());

        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
    }

    [Theory, MemberData(nameof(DeniedRoles))]
    public async Task UpdateCustomer_DeniedRole_Is403_AndNotModified(string role)
    {
        var h = await GarageHarness.CreateAsync(fixture);
        var customer = await h.SeedCustomerAsync();

        var response = await h.SendAsync(role, HttpMethod.Put, $"/api/v1/customers/{customer.Id}",
            new UpdateCustomerRequest("Changed", null, "123", null, null, null, false));

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        await using var db = h.Db();
        Assert.Equal("Seed", (await db.Customers.SingleAsync()).FirstName);
    }

    [Theory, MemberData(nameof(AllowedRoles))]
    public async Task UpdateCustomer_AllowedRole_Succeeds(string role)
    {
        var h = await GarageHarness.CreateAsync(fixture);
        var customer = await h.SeedCustomerAsync();

        var response = await h.SendAsync(role, HttpMethod.Put, $"/api/v1/customers/{customer.Id}",
            new UpdateCustomerRequest("Changed", null, "123", null, null, null, false));

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    // ---- Vehicles --------------------------------------------------------------------

    [Theory, MemberData(nameof(DeniedRoles))]
    public async Task CreateVehicle_DeniedRole_Is403_AndNothingPersisted(string role)
    {
        var h = await GarageHarness.CreateAsync(fixture);
        var customer = await h.SeedCustomerAsync();

        var response = await h.SendAsync(role, HttpMethod.Post, "/api/v1/vehicles", NewVehicle(customer.Id));

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        await using var db = h.Db();
        Assert.Equal(0, await db.Vehicles.CountAsync());
    }

    [Theory, MemberData(nameof(AllowedRoles))]
    public async Task CreateVehicle_AllowedRole_Succeeds(string role)
    {
        var h = await GarageHarness.CreateAsync(fixture);
        var customer = await h.SeedCustomerAsync();

        var response = await h.SendAsync(role, HttpMethod.Post, "/api/v1/vehicles", NewVehicle(customer.Id));

        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
    }

    [Theory, MemberData(nameof(DeniedRoles))]
    public async Task UpdateVehicle_DeniedRole_Is403_AndNotModified(string role)
    {
        var h = await GarageHarness.CreateAsync(fixture);
        var customer = await h.SeedCustomerAsync();
        var vehicle = await h.SeedVehicleAsync(customer.Id);

        var response = await h.SendAsync(role, HttpMethod.Put, $"/api/v1/vehicles/{vehicle.Id}",
            new UpdateVehicleRequest("ZZZ999", "LB", "Changed", "Model", 2010, null, null, null, null, null, null, null, 5));

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        await using var db = h.Db();
        Assert.Equal("Seed", (await db.Vehicles.SingleAsync()).Make);
    }

    [Theory, MemberData(nameof(AllowedRoles))]
    public async Task UpdateVehicle_AllowedRole_Succeeds(string role)
    {
        var h = await GarageHarness.CreateAsync(fixture);
        var customer = await h.SeedCustomerAsync();
        var vehicle = await h.SeedVehicleAsync(customer.Id);

        var response = await h.SendAsync(role, HttpMethod.Put, $"/api/v1/vehicles/{vehicle.Id}",
            new UpdateVehicleRequest("ZZZ999", "LB", "Changed", "Model", 2010, null, null, null, null, null, null, null, 5));

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    // ---- Jobs ------------------------------------------------------------------------

    [Theory, MemberData(nameof(DeniedRoles))]
    public async Task CreateJob_DeniedRole_Is403_AndNothingPersisted(string role)
    {
        var h = await GarageHarness.CreateAsync(fixture);
        var customer = await h.SeedCustomerAsync();
        var vehicle = await h.SeedVehicleAsync(customer.Id);

        var response = await h.SendAsync(role, HttpMethod.Post, "/api/v1/jobs", NewJob(customer.Id, vehicle.Id));

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        await using var db = h.Db();
        Assert.Equal(0, await db.Jobs.CountAsync());
    }

    [Theory, MemberData(nameof(AllowedRoles))]
    public async Task CreateJob_AllowedRole_Succeeds(string role)
    {
        var h = await GarageHarness.CreateAsync(fixture);
        var customer = await h.SeedCustomerAsync();
        var vehicle = await h.SeedVehicleAsync(customer.Id);

        var response = await h.SendAsync(role, HttpMethod.Post, "/api/v1/jobs", NewJob(customer.Id, vehicle.Id));

        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
    }

    [Theory, MemberData(nameof(DeniedRoles))]
    public async Task UpdateJobIntake_DeniedRole_Is403_AndNotModified(string role)
    {
        var h = await GarageHarness.CreateAsync(fixture);
        var job = await h.SeedJobAsync();

        var response = await h.SendAsync(role, HttpMethod.Put, $"/api/v1/jobs/{job.Id}",
            new UpdateJobIntakeRequest(null, null, 99, "Changed", null, null, false, false, null));

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        await using var db = h.Db();
        Assert.Null((await db.Jobs.SingleAsync()).CustomerComplaint);
    }

    [Theory, MemberData(nameof(AllowedRoles))]
    public async Task UpdateJobIntake_AllowedRole_Succeeds(string role)
    {
        var h = await GarageHarness.CreateAsync(fixture);
        var job = await h.SeedJobAsync();

        var response = await h.SendAsync(role, HttpMethod.Put, $"/api/v1/jobs/{job.Id}",
            new UpdateJobIntakeRequest(null, null, 99, "Changed", null, null, false, false, null));

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    // ---- Estimates -------------------------------------------------------------------

    [Theory, MemberData(nameof(DeniedRoles))]
    public async Task CreateEstimate_DeniedRole_Is403_AndNothingPersisted(string role)
    {
        var h = await GarageHarness.CreateAsync(fixture);
        var job = await h.SeedJobAsync();

        var response = await h.SendAsync(role, HttpMethod.Post, "/api/v1/estimates",
            new CreateEstimateRequest(job.Id, "standard", null, [Item()]));

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        await using var db = h.Db();
        Assert.Equal(0, await db.Estimates.CountAsync());
        Assert.Equal(0, await db.EstimateItems.CountAsync());
    }

    [Theory, MemberData(nameof(AllowedRoles))]
    public async Task CreateEstimate_AllowedRole_Succeeds(string role)
    {
        var h = await GarageHarness.CreateAsync(fixture);
        var job = await h.SeedJobAsync();

        var response = await h.SendAsync(role, HttpMethod.Post, "/api/v1/estimates",
            new CreateEstimateRequest(job.Id, "standard", null, [Item()]));

        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
    }

    [Theory, MemberData(nameof(DeniedRoles))]
    public async Task ReplaceEstimateItems_DeniedRole_Is403_AndItemsUntouched(string role)
    {
        var h = await GarageHarness.CreateAsync(fixture);
        var job = await h.SeedJobAsync();
        var created = await (await h.SendAsync("owner", HttpMethod.Post, "/api/v1/estimates",
            new CreateEstimateRequest(job.Id, "standard", null, [Item(100m)]))).Content.ReadFromJsonAsync<EstimateDto>();

        var response = await h.SendAsync(role, HttpMethod.Put, $"/api/v1/estimates/{created!.Id}/items",
            new ReplaceEstimateItemsRequest([Item(999m)]));

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        await using var db = h.Db();
        Assert.Equal(100m, (await db.Estimates.SingleAsync()).Subtotal);
    }

    [Theory, MemberData(nameof(AllowedRoles))]
    public async Task ReplaceEstimateItems_AllowedRole_Succeeds(string role)
    {
        var h = await GarageHarness.CreateAsync(fixture);
        var job = await h.SeedJobAsync();
        var estimate = await h.SeedEstimateAsync(job.Id, "draft");

        var response = await h.SendAsync(role, HttpMethod.Put, $"/api/v1/estimates/{estimate.Id}/items",
            new ReplaceEstimateItemsRequest([Item(250m)]));

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    [Theory, MemberData(nameof(DeniedRoles))]
    public async Task SubmitEstimate_DeniedRole_Is403_AndStatusUnchanged(string role)
    {
        var h = await GarageHarness.CreateAsync(fixture);
        var job = await h.SeedJobAsync();
        var estimate = await h.SeedEstimateAsync(job.Id, "draft");

        var response = await h.SendAsync(role, HttpMethod.Post, $"/api/v1/estimates/{estimate.Id}/submit");

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        await using var db = h.Db();
        var stored = await db.Estimates.SingleAsync();
        Assert.Equal("draft", stored.Status);
        Assert.Null(stored.SentAt);
    }

    [Theory, MemberData(nameof(AllowedRoles))]
    public async Task SubmitEstimate_AllowedRole_Succeeds(string role)
    {
        var h = await GarageHarness.CreateAsync(fixture);
        var job = await h.SeedJobAsync();
        var estimate = await h.SeedEstimateAsync(job.Id, "draft");

        var response = await h.SendAsync(role, HttpMethod.Post, $"/api/v1/estimates/{estimate.Id}/submit");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    [Theory, MemberData(nameof(DeniedRoles))]
    public async Task RecordCustomerApproval_DeniedRole_Is403_AndStatusUnchanged(string role)
    {
        var h = await GarageHarness.CreateAsync(fixture);
        var job = await h.SeedJobAsync();
        var estimate = await h.SeedEstimateAsync(job.Id, "sent");

        var response = await h.SendAsync(role, HttpMethod.Post, $"/api/v1/estimates/{estimate.Id}/customer-approval",
            new RecordCustomerApprovalRequest("approved", "verbal", "Jane"));

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        await using var db = h.Db();
        Assert.Equal("sent", (await db.Estimates.SingleAsync()).Status);
    }

    [Theory, MemberData(nameof(AllowedRoles))]
    public async Task RecordCustomerApproval_AllowedRole_Succeeds(string role)
    {
        var h = await GarageHarness.CreateAsync(fixture);
        var job = await h.SeedJobAsync();
        var estimate = await h.SeedEstimateAsync(job.Id, "sent");

        var response = await h.SendAsync(role, HttpMethod.Post, $"/api/v1/estimates/{estimate.Id}/customer-approval",
            new RecordCustomerApprovalRequest("approved", "verbal", "Jane"));

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    [Theory, MemberData(nameof(DeniedRoles))]
    public async Task CreateRevision_DeniedRole_Is403_AndParentNotSuperseded(string role)
    {
        var h = await GarageHarness.CreateAsync(fixture);
        var job = await h.SeedJobAsync();
        var estimate = await h.SeedEstimateAsync(job.Id, "sent");

        var response = await h.SendAsync(role, HttpMethod.Post, $"/api/v1/estimates/{estimate.Id}/revisions");

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        await using var db = h.Db();
        var all = await db.Estimates.ToListAsync();
        Assert.Single(all);
        Assert.Equal("sent", all[0].Status);
    }

    [Theory, MemberData(nameof(AllowedRoles))]
    public async Task CreateRevision_AllowedRole_Succeeds(string role)
    {
        var h = await GarageHarness.CreateAsync(fixture);
        var job = await h.SeedJobAsync();
        var estimate = await h.SeedEstimateAsync(job.Id, "sent");

        var response = await h.SendAsync(role, HttpMethod.Post, $"/api/v1/estimates/{estimate.Id}/revisions");

        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
    }

    // ---- Reads stay open to every role -------------------------------------------------

    // D9: the accountant keeps every listed read.
    [Fact]
    public async Task Reads_RemainOpenToTheAccountant()
    {
        var h = await GarageHarness.CreateAsync(fixture);
        var customer = await h.SeedCustomerAsync();
        var vehicle = await h.SeedVehicleAsync(customer.Id);
        var job = await h.SeedJobAsync();
        var estimate = await h.SeedEstimateAsync(job.Id, "draft");

        foreach (var url in new[]
        {
            "/api/v1/customers", $"/api/v1/customers/{customer.Id}", $"/api/v1/vehicles/{vehicle.Id}",
            $"/api/v1/jobs/{job.Id}", $"/api/v1/estimates/{estimate.Id}", $"/api/v1/jobs/{job.Id}/estimates",
        })
        {
            var response = await h.SendAsync("accountant", HttpMethod.Get, url);
            Assert.True(response.StatusCode == HttpStatusCode.OK, $"accountant GET {url} -> {response.StatusCode}");
        }
    }

    // D3/D4 (replaces the mechanic half of "Reads_RemainOpenToMechanicAndAccountant"): even on
    // a job assigned to them, a mechanic reads the job and its vehicle but gets 403 on customer
    // records and estimates.
    [Fact]
    public async Task Reads_Mechanic_AssignedJobAndVehicleOpen_CustomersAndEstimatesForbidden()
    {
        var h = await GarageHarness.CreateAsync(fixture);
        var job = await h.SeedJobAsync();
        await h.AssignPrimaryMechanicAsync(job.Id);
        var estimate = await h.SeedEstimateAsync(job.Id, "draft");

        foreach (var url in new[] { $"/api/v1/jobs/{job.Id}", $"/api/v1/vehicles/{job.VehicleId}" })
        {
            var response = await h.SendAsync("mechanic", HttpMethod.Get, url);
            Assert.True(response.StatusCode == HttpStatusCode.OK, $"mechanic GET {url} -> {response.StatusCode}");
        }
        foreach (var url in new[]
        {
            "/api/v1/customers", $"/api/v1/customers/{job.CustomerId}", $"/api/v1/customers/{job.CustomerId}/vehicles",
            $"/api/v1/estimates/{estimate.Id}", $"/api/v1/jobs/{job.Id}/estimates",
        })
        {
            var response = await h.SendAsync("mechanic", HttpMethod.Get, url);
            Assert.True(response.StatusCode == HttpStatusCode.Forbidden, $"mechanic GET {url} -> {response.StatusCode}");
        }
    }
}
