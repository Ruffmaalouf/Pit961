using System.Net;
using System.Net.Http.Json;
using GarageOS.Api.Contracts;
using GarageOS.Domain.Entities;
using GarageOS.Tests.Integration.TenantIsolation;
using GarageOS.Tests.Integration.TestSupport;
using Microsoft.EntityFrameworkCore;

namespace GarageOS.Tests.Integration.Hardening;

/// <summary>
/// Cross-entity integrity on job creation/intake-edit and repair-task assignment: the
/// vehicle must belong to the customer; mechanic references must be active mechanics of the
/// caller's own garage, and another tenant's user must be indistinguishable from a missing
/// one (same 400, same title -- no existence oracle).
/// </summary>
[Collection("Integration")]
public class CrossEntityIntegrityApiTests(IntegrationTestFixture fixture)
{
    private const string PrimaryTitle = "Primary mechanic must be an active mechanic in this garage.";

    private static CreateJobRequest NewJob(Guid customerId, Guid vehicleId, Guid? primary = null, Guid? secondary = null) =>
        new(customerId, vehicleId, primary, secondary, null, "Noise", null, null, false, "walk_in", false, null, false, null);

    // ---- vehicle / customer ------------------------------------------------------------

    [Fact]
    public async Task CreateJob_VehicleOfAnotherCustomer_Is400_NothingPersisted()
    {
        var h = await GarageHarness.CreateAsync(fixture);
        var customerA = await h.SeedCustomerAsync();
        var customerB = await h.SeedCustomerAsync();
        var vehicleOfB = await h.SeedVehicleAsync(customerB.Id);

        var response = await h.SendAsync("owner", HttpMethod.Post, "/api/v1/jobs", NewJob(customerA.Id, vehicleOfB.Id));

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal("The vehicle does not belong to the selected customer.", await ProblemAssert.TitleAsync(response));
        await using var db = h.Db();
        Assert.Equal(0, await db.Jobs.CountAsync());
    }

    [Fact]
    public async Task CreateJob_VehicleOfSameCustomer_Succeeds()
    {
        var h = await GarageHarness.CreateAsync(fixture);
        var customer = await h.SeedCustomerAsync();
        var vehicle = await h.SeedVehicleAsync(customer.Id);

        var response = await h.SendAsync("owner", HttpMethod.Post, "/api/v1/jobs", NewJob(customer.Id, vehicle.Id));

        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
    }

    // ---- mechanics on job create -------------------------------------------------------

    [Fact]
    public async Task CreateJob_SameTenantMechanic_Accepted()
    {
        var h = await GarageHarness.CreateAsync(fixture);
        var customer = await h.SeedCustomerAsync();
        var vehicle = await h.SeedVehicleAsync(customer.Id);
        var mechanicId = await h.UserIdAsync("mechanic");

        var response = await h.SendAsync("owner", HttpMethod.Post, "/api/v1/jobs",
            NewJob(customer.Id, vehicle.Id, primary: mechanicId, secondary: mechanicId));

        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        var job = await response.Content.ReadFromJsonAsync<JobDto>();
        Assert.Equal(mechanicId, job!.PrimaryMechanicId);
    }

    [Theory]
    [InlineData("advisor")]
    [InlineData("owner")]
    [InlineData("accountant")]
    public async Task CreateJob_NonMechanicUser_Is400_NothingPersisted(string role)
    {
        var h = await GarageHarness.CreateAsync(fixture);
        var customer = await h.SeedCustomerAsync();
        var vehicle = await h.SeedVehicleAsync(customer.Id);
        var nonMechanic = await h.UserIdAsync(role);

        var primary = await h.SendAsync("owner", HttpMethod.Post, "/api/v1/jobs",
            NewJob(customer.Id, vehicle.Id, primary: nonMechanic));
        var secondary = await h.SendAsync("owner", HttpMethod.Post, "/api/v1/jobs",
            NewJob(customer.Id, vehicle.Id, secondary: nonMechanic));

        Assert.Equal(HttpStatusCode.BadRequest, primary.StatusCode);
        Assert.Equal(PrimaryTitle, await ProblemAssert.TitleAsync(primary));
        Assert.Equal(HttpStatusCode.BadRequest, secondary.StatusCode);
        Assert.Equal("Secondary mechanic must be an active mechanic in this garage.", await ProblemAssert.TitleAsync(secondary));
        await using var db = h.Db();
        Assert.Equal(0, await db.Jobs.CountAsync());
    }

    [Fact]
    public async Task CreateJob_InactiveMechanic_Is400()
    {
        var h = await GarageHarness.CreateAsync(fixture);
        var customer = await h.SeedCustomerAsync();
        var vehicle = await h.SeedVehicleAsync(customer.Id);
        var mechanicId = await h.UserIdAsync("mechanic");
        await using (var db = h.Db())
        {
            (await db.Users.SingleAsync(u => u.Id == mechanicId)).IsActive = false;
            await db.SaveChangesAsync();
        }

        var response = await h.SendAsync("owner", HttpMethod.Post, "/api/v1/jobs",
            NewJob(customer.Id, vehicle.Id, primary: mechanicId));

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [Fact]
    public async Task CreateJob_OtherTenantMechanic_BehavesExactlyLikeNonExistentUser()
    {
        var h = await GarageHarness.CreateAsync(fixture);
        var customer = await h.SeedCustomerAsync();
        var vehicle = await h.SeedVehicleAsync(customer.Id);
        var tenants = new TwoTenantFixture();
        await tenants.SeedAsync(fixture);
        var foreignMechanic = await ResourceSeedHelpers.SeedUserAsync(fixture, tenants.TenantB.Garage.Id, "mechanic");

        var foreign = await h.SendAsync("owner", HttpMethod.Post, "/api/v1/jobs",
            NewJob(customer.Id, vehicle.Id, primary: foreignMechanic.Id));
        var missing = await h.SendAsync("owner", HttpMethod.Post, "/api/v1/jobs",
            NewJob(customer.Id, vehicle.Id, primary: Guid.NewGuid()));

        Assert.Equal(HttpStatusCode.BadRequest, foreign.StatusCode);
        Assert.Equal(missing.StatusCode, foreign.StatusCode);
        Assert.Equal(PrimaryTitle, await ProblemAssert.TitleAsync(foreign));
        Assert.Equal(await ProblemAssert.TitleAsync(missing), await ProblemAssert.TitleAsync(foreign));
        await using var db = h.Db();
        Assert.Equal(0, await db.Jobs.CountAsync());
    }

    // ---- mechanics on intake update ----------------------------------------------------

    [Fact]
    public async Task UpdateIntake_MechanicRules_AcceptedRejectedAndUnchangedAssignmentTolerated()
    {
        var h = await GarageHarness.CreateAsync(fixture);
        var job = await h.SeedJobAsync();
        var mechanicId = await h.UserIdAsync("mechanic");
        var advisorId = await h.UserIdAsync("advisor");
        var tenants = new TwoTenantFixture();
        await tenants.SeedAsync(fixture);
        var foreignMechanic = await ResourceSeedHelpers.SeedUserAsync(fixture, tenants.TenantB.Garage.Id, "mechanic");

        UpdateJobIntakeRequest Req(Guid? primary, string complaint = "x") =>
            new(primary, null, null, complaint, null, null, false, false, null);

        var ok = await h.SendAsync("owner", HttpMethod.Put, $"/api/v1/jobs/{job.Id}", Req(mechanicId));
        Assert.Equal(HttpStatusCode.OK, ok.StatusCode);

        var nonMechanic = await h.SendAsync("owner", HttpMethod.Put, $"/api/v1/jobs/{job.Id}", Req(advisorId));
        Assert.Equal(HttpStatusCode.BadRequest, nonMechanic.StatusCode);

        var foreign = await h.SendAsync("owner", HttpMethod.Put, $"/api/v1/jobs/{job.Id}", Req(foreignMechanic.Id));
        Assert.Equal(HttpStatusCode.BadRequest, foreign.StatusCode);

        // The mechanic is later deactivated: editing OTHER intake fields while leaving the
        // existing assignment untouched must keep working.
        await using (var db = h.Db())
        {
            (await db.Users.SingleAsync(u => u.Id == mechanicId)).IsActive = false;
            await db.SaveChangesAsync();
        }
        var unchanged = await h.SendAsync("owner", HttpMethod.Put, $"/api/v1/jobs/{job.Id}", Req(mechanicId, "new complaint"));
        Assert.Equal(HttpStatusCode.OK, unchanged.StatusCode);

        await using var verify = h.Db();
        var stored = await verify.Jobs.SingleAsync();
        Assert.Equal(mechanicId, stored.PrimaryMechanicId);
        Assert.Equal("new complaint", stored.CustomerComplaint);
    }

    // ---- repair task assignee ----------------------------------------------------------

    [Fact]
    public async Task RepairTask_AssignedMechanic_SameTenantMechanicAccepted_OthersRejected_OnCreateAndUpdate()
    {
        var h = await GarageHarness.CreateAsync(fixture);
        var job = await h.SeedJobAsync("approved");
        var mechanicId = await h.UserIdAsync("mechanic");
        var advisorId = await h.UserIdAsync("advisor");
        var tenants = new TwoTenantFixture();
        await tenants.SeedAsync(fixture);
        var foreignMechanic = await ResourceSeedHelpers.SeedUserAsync(fixture, tenants.TenantB.Garage.Id, "mechanic");

        CreateRepairTaskRequest Create(Guid? assignee) => new(job.Id, "Brakes", null, assignee, false, null, null, 0);

        var accepted = await h.SendAsync("owner", HttpMethod.Post, "/api/v1/repair-tasks", Create(mechanicId));
        Assert.Equal(HttpStatusCode.Created, accepted.StatusCode);
        var task = await accepted.Content.ReadFromJsonAsync<RepairTaskDto>();

        foreach (var bad in new[] { advisorId, foreignMechanic.Id, Guid.NewGuid() })
        {
            var create = await h.SendAsync("owner", HttpMethod.Post, "/api/v1/repair-tasks", Create(bad));
            Assert.Equal(HttpStatusCode.BadRequest, create.StatusCode);
            Assert.Equal("Assigned mechanic must be an active mechanic in this garage.", await ProblemAssert.TitleAsync(create));

            var update = await h.SendAsync("owner", HttpMethod.Put, $"/api/v1/repair-tasks/{task!.Id}",
                new UpdateRepairTaskRequest("Brakes", null, bad, false, null, null, 0));
            Assert.Equal(HttpStatusCode.BadRequest, update.StatusCode);
        }

        await using var db = h.Db();
        var stored = await db.RepairTasks.ToListAsync();
        Assert.Single(stored); // only the accepted one
        Assert.Equal(mechanicId, stored[0].AssignedMechanicId);
    }
}
