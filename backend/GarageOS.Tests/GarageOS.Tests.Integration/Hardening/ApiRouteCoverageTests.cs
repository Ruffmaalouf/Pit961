using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using GarageOS.Api.Contracts;
using GarageOS.Domain.Common;
using GarageOS.Domain.Entities;
using GarageOS.Tests.Integration.TenantIsolation;
using GarageOS.Tests.Integration.TestSupport;
using Microsoft.EntityFrameworkCore;

namespace GarageOS.Tests.Integration.Hardening;

/// <summary>
/// HTTP-level coverage for routes that previously had no test through the controller:
/// GET/PUT /jobs/{id}, GET /jobs/{id}/history, GET/PUT /vehicles/{id}, GET
/// /jobs/{jobId}/estimates, GET /jobs/{jobId}/parts and the customer list search/paging.
/// Each uses a real garage (via <see cref="GarageHarness"/>) plus a second, independent tenant
/// where cross-tenant behaviour matters.
/// </summary>
[Collection("Integration")]
public class ApiRouteCoverageTests(IntegrationTestFixture fixture)
{
    private async Task<(GarageHarness H, TwoTenantFixture Others)> HarnessWithOtherTenantAsync()
    {
        var h = await GarageHarness.CreateAsync(fixture);
        var others = new TwoTenantFixture();
        await others.SeedAsync(fixture); // does not reset the database
        return (h, others);
    }

    // ---- GET /api/v1/jobs/{id} --------------------------------------------------------

    [Fact]
    public async Task Job_GetById_SameTenant_Returns200_WithStoredFields()
    {
        var h = await GarageHarness.CreateAsync(fixture);
        var job = await h.SeedJobAsync(JobStatuses.Approved);
        await h.AssignPrimaryMechanicAsync(job.Id); // D3: a mechanic reads only assigned jobs

        var response = await h.SendAsync("mechanic", HttpMethod.Get, $"/api/v1/jobs/{job.Id}");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var dto = await response.Content.ReadFromJsonAsync<JobDto>();
        Assert.Equal(job.Id, dto!.Id);
        Assert.Equal(job.JobNumber, dto.JobNumber);
        Assert.Equal(job.CustomerId, dto.CustomerId);
        Assert.Equal(job.VehicleId, dto.VehicleId);
        Assert.Equal(JobStatuses.Approved, dto.Status);
    }

    [Fact]
    public async Task Job_GetById_CrossTenant_Returns404()
    {
        var (h, others) = await HarnessWithOtherTenantAsync();
        var otherJob = await ResourceSeedHelpers.SeedJobAsync(fixture, others.TenantB.Garage.Id);

        var response = await h.SendAsync("owner", HttpMethod.Get, $"/api/v1/jobs/{otherJob.Id}");

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
    }

    [Fact]
    public async Task Job_GetById_UnknownId_Returns404()
    {
        var h = await GarageHarness.CreateAsync(fixture);

        var response = await h.SendAsync("owner", HttpMethod.Get, $"/api/v1/jobs/{Guid.NewGuid()}");

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
    }

    // ---- PUT /api/v1/jobs/{id} (intake update) -----------------------------------------

    [Theory]
    [InlineData("owner")]
    [InlineData("manager")]
    [InlineData("advisor")]
    public async Task Job_UpdateIntake_AllowedRole_PersistsFields_AndNeverTouchesStatus(string role)
    {
        var h = await GarageHarness.CreateAsync(fixture);
        var job = await h.SeedJobAsync(JobStatuses.InProgress);
        var mechanicId = await h.UserIdAsync("mechanic");
        var promised = new DateTimeOffset(2030, 5, 1, 9, 30, 0, TimeSpan.Zero);

        var response = await h.SendAsync(role, HttpMethod.Put, $"/api/v1/jobs/{job.Id}",
            new UpdateJobIntakeRequest(mechanicId, null, 54321, "Grinding noise", "Call before work", promised, true, true, "Left keys"));

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var dto = await response.Content.ReadFromJsonAsync<JobDto>();
        Assert.Equal(JobStatuses.InProgress, dto!.Status);
        await using var db = h.Db();
        var stored = await db.Jobs.SingleAsync();
        Assert.Equal(mechanicId, stored.PrimaryMechanicId);
        Assert.Equal(54321, stored.MileageAtIntake);
        Assert.Equal("Grinding noise", stored.CustomerComplaint);
        Assert.Equal("Call before work", stored.AdvisorNotes);
        Assert.Equal(promised, stored.PromisedAt);
        Assert.True(stored.CustomerWaiting);
        Assert.True(stored.Overnight);
        Assert.Equal("Left keys", stored.OvernightNote);
        Assert.Equal(JobStatuses.InProgress, stored.Status);
        Assert.Equal(0, await db.JobHistory.CountAsync()); // an intake edit is not a status transition
    }

    [Fact]
    public async Task Job_UpdateIntake_CrossTenant_Returns404_AndNothingChanges()
    {
        var (h, others) = await HarnessWithOtherTenantAsync();
        var otherJob = await ResourceSeedHelpers.SeedJobAsync(fixture, others.TenantB.Garage.Id);

        var response = await h.SendAsync("owner", HttpMethod.Put, $"/api/v1/jobs/{otherJob.Id}",
            new UpdateJobIntakeRequest(null, null, 1, "Hacked", null, null, false, false, null));

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        await using var db = fixture.CreateAppDbContext(new FakeCurrentTenant { GarageId = others.TenantB.Garage.Id });
        Assert.Null((await db.Jobs.SingleAsync()).CustomerComplaint);
    }

    [Theory]
    [InlineData("mechanic")]
    [InlineData("accountant")]
    public async Task Job_UpdateIntake_DeniedRole_Returns403_AndNothingChanges(string role)
    {
        var h = await GarageHarness.CreateAsync(fixture);
        var job = await h.SeedJobAsync();

        var response = await h.SendAsync(role, HttpMethod.Put, $"/api/v1/jobs/{job.Id}",
            new UpdateJobIntakeRequest(null, null, 99, "Changed", null, null, false, false, null));

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        await using var db = h.Db();
        Assert.Null((await db.Jobs.SingleAsync()).CustomerComplaint);
    }

    [Fact]
    public async Task Job_UpdateIntake_StatusSuppliedInBody_IsIgnored()
    {
        var h = await GarageHarness.CreateAsync(fixture);
        var job = await h.SeedJobAsync(JobStatuses.CheckedIn);

        var response = await h.SendAsync("owner", HttpMethod.Put, $"/api/v1/jobs/{job.Id}", new
        {
            customerComplaint = "Noise",
            customerWaiting = false,
            overnight = false,
            status = JobStatuses.Closed,
        });

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        await using var db = h.Db();
        var stored = await db.Jobs.SingleAsync();
        Assert.Equal(JobStatuses.CheckedIn, stored.Status);
        Assert.Equal("Noise", stored.CustomerComplaint);
    }

    // ---- GET /api/v1/jobs/{id}/history ---------------------------------------------------

    [Fact]
    public async Task JobHistory_NewJob_ReturnsEmptyList()
    {
        var h = await GarageHarness.CreateAsync(fixture);
        var job = await h.SeedJobAsync();

        var response = await h.SendAsync("owner", HttpMethod.Get, $"/api/v1/jobs/{job.Id}/history");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Empty((await response.Content.ReadFromJsonAsync<List<JobHistoryEntryDto>>())!);
    }

    [Fact]
    public async Task JobHistory_AfterTransitions_ListsEntriesNewestFirst_WithActorAndDetail()
    {
        var h = await GarageHarness.CreateAsync(fixture);
        var job = await h.SeedJobAsync(JobStatuses.CheckedIn);
        await h.AssignPrimaryMechanicAsync(job.Id); // D3: a mechanic reads only assigned jobs' history
        var ownerId = await h.UserIdAsync("owner");
        var first = await h.SendAsync("owner", HttpMethod.Post, $"/api/v1/jobs/{job.Id}/status-transitions",
            new TransitionJobStatusRequest(JobStatuses.EstimatePending, null));
        Assert.Equal(HttpStatusCode.OK, first.StatusCode);
        // R5: deterministic ordering instead of a fixed sleep -- push the first entry's
        // timestamp a minute into the past so the two CreatedAt values can never tie.
        await using (var db = h.Db())
        {
            var firstEntry = await db.JobHistory.SingleAsync(e => e.JobId == job.Id);
            firstEntry.CreatedAt = firstEntry.CreatedAt.AddMinutes(-1);
            await db.SaveChangesAsync();
        }
        var second = await h.SendAsync("manager", HttpMethod.Post, $"/api/v1/jobs/{job.Id}/status-transitions",
            new TransitionJobStatusRequest(JobStatuses.Cancelled, "Customer declined"));
        Assert.Equal(HttpStatusCode.OK, second.StatusCode);

        var response = await h.SendAsync("mechanic", HttpMethod.Get, $"/api/v1/jobs/{job.Id}/history");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var entries = await response.Content.ReadFromJsonAsync<List<JobHistoryEntryDto>>();
        Assert.Equal(2, entries!.Count);
        Assert.Equal($"Status changed from {JobStatuses.EstimatePending} to {JobStatuses.Cancelled}", entries[0].Summary);
        Assert.Equal("manager", entries[0].ActorRole);
        Assert.Equal($"Status changed from {JobStatuses.CheckedIn} to {JobStatuses.EstimatePending}", entries[1].Summary);
        Assert.Equal("owner", entries[1].ActorRole);
        Assert.Equal(ownerId, entries[1].ActorId);
        Assert.All(entries, e => Assert.Equal("status_transition", e.EventType));
        Assert.True(entries[0].CreatedAt > entries[1].CreatedAt);
        using var detail = JsonDocument.Parse(entries[0].Detail!);
        Assert.Equal("Customer declined", detail.RootElement.GetProperty("reason").GetString());
        Assert.Equal(JobStatuses.Cancelled, detail.RootElement.GetProperty("toStatus").GetString());
    }

    [Fact]
    public async Task JobHistory_CrossTenantJob_Returns404()
    {
        var (h, others) = await HarnessWithOtherTenantAsync();
        var otherJob = await ResourceSeedHelpers.SeedJobAsync(fixture, others.TenantB.Garage.Id);

        var response = await h.SendAsync("owner", HttpMethod.Get, $"/api/v1/jobs/{otherJob.Id}/history");

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
    }

    [Fact]
    public async Task JobHistory_UnknownJob_Returns404()
    {
        var h = await GarageHarness.CreateAsync(fixture);

        var response = await h.SendAsync("owner", HttpMethod.Get, $"/api/v1/jobs/{Guid.NewGuid()}/history");

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
    }

    // ---- Vehicles: GET + PUT /api/v1/vehicles/{id} ---------------------------------------

    private static async Task<Vehicle> SeedVehicleWithPlateAsync(
        IntegrationTestFixture fixture, Guid garageId, Guid customerId, string plate, string country = "LB")
    {
        await using var db = fixture.CreateAppDbContext(new FakeCurrentTenant { GarageId = garageId });
        var vehicle = new Vehicle
        {
            GarageId = garageId, CustomerId = customerId, PlateNumber = plate, PlateCountry = country,
            Make = "Seed", Model = "Vehicle",
        };
        db.Vehicles.Add(vehicle);
        await db.SaveChangesAsync();
        return vehicle;
    }

    [Fact]
    public async Task Vehicle_GetById_SameTenant_Returns200_WithAllFields()
    {
        var h = await GarageHarness.CreateAsync(fixture);
        // D4: a mechanic reads a vehicle only when it is on a job assigned to them -- so read
        // the vehicle of an assigned job.
        var job = await h.SeedJobAsync(JobStatuses.Approved);
        await h.AssignPrimaryMechanicAsync(job.Id);
        await using var db = h.Db();
        var vehicle = await db.Vehicles.SingleAsync(v => v.Id == job.VehicleId);

        var response = await h.SendAsync("mechanic", HttpMethod.Get, $"/api/v1/vehicles/{vehicle.Id}");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var dto = await response.Content.ReadFromJsonAsync<VehicleDto>();
        Assert.Equal(vehicle.Id, dto!.Id);
        Assert.Equal(job.CustomerId, dto.CustomerId);
        Assert.Equal(vehicle.PlateNumber, dto.PlateNumber);
        Assert.Equal("Seed", dto.Make);
    }

    [Fact]
    public async Task Vehicle_Update_PersistsEveryField_IncludingEngineDetails_AndRoundTripsThroughGet()
    {
        var h = await GarageHarness.CreateAsync(fixture);
        var customer = await h.SeedCustomerAsync();
        var vehicle = await h.SeedVehicleAsync(customer.Id);

        var response = await h.SendAsync("advisor", HttpMethod.Put, $"/api/v1/vehicles/{vehicle.Id}",
            new UpdateVehicleRequest(
                " ab 1234 ", "lb", "Toyota", "Hilux", 2018, "White", "VIN12345678901234",
                "2.8L diesel", "1GD-FTV", "Automatic", "4WD", "Diesel", 87654));

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var body = await response.Content.ReadFromJsonAsync<VehicleMutationResponse>();
        Assert.False(body!.DuplicateWarning.HasDuplicates);

        // Round trip through a fresh GET, not just the PUT response body.
        var get = await h.SendAsync("owner", HttpMethod.Get, $"/api/v1/vehicles/{vehicle.Id}");
        var dto = await get.Content.ReadFromJsonAsync<VehicleDto>();
        Assert.Equal("AB1234", dto!.PlateNumber); // normalized
        Assert.Equal("LB", dto.PlateCountry);
        Assert.Equal("Toyota", dto.Make);
        Assert.Equal("Hilux", dto.Model);
        Assert.Equal(2018, dto.Year);
        Assert.Equal("White", dto.Color);
        Assert.Equal("VIN12345678901234", dto.Vin);
        Assert.Equal("2.8L diesel", dto.Engine);
        Assert.Equal("1GD-FTV", dto.EngineCode);
        Assert.Equal("Automatic", dto.Transmission);
        Assert.Equal("4WD", dto.Drivetrain);
        Assert.Equal("Diesel", dto.FuelType);
        Assert.Equal(87654, dto.CurrentMileage);
        Assert.Equal(customer.Id, dto.CustomerId); // ownership never changes through PUT
    }

    [Fact]
    public async Task Vehicle_Update_DuplicatePlateOfAnotherVehicle_WarnsButSucceeds()
    {
        var h = await GarageHarness.CreateAsync(fixture);
        var customer = await h.SeedCustomerAsync();
        var existing = await SeedVehicleWithPlateAsync(fixture, h.GarageId, customer.Id, "DUPE55");
        var editing = await h.SeedVehicleAsync(customer.Id);

        var response = await h.SendAsync("owner", HttpMethod.Put, $"/api/v1/vehicles/{editing.Id}",
            new UpdateVehicleRequest("dupe 55", "LB", "Kia", "Rio", null, null, null, null, null, null, null, null, null));

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var body = await response.Content.ReadFromJsonAsync<VehicleMutationResponse>();
        Assert.True(body!.DuplicateWarning.HasDuplicates);
        var match = Assert.Single(body.DuplicateWarning.Matches);
        Assert.Equal(existing.Id, match.VehicleId);
        await using var db = h.Db();
        Assert.Equal("DUPE55", (await db.Vehicles.SingleAsync(v => v.Id == editing.Id)).PlateNumber); // warn, never block
    }

    [Fact]
    public async Task Vehicle_Update_KeepingItsOwnPlate_DoesNotWarnAgainstItself()
    {
        var h = await GarageHarness.CreateAsync(fixture);
        var customer = await h.SeedCustomerAsync();
        var vehicle = await SeedVehicleWithPlateAsync(fixture, h.GarageId, customer.Id, "SELF99");

        var response = await h.SendAsync("owner", HttpMethod.Put, $"/api/v1/vehicles/{vehicle.Id}",
            new UpdateVehicleRequest("self99", "LB", "Kia", "Rio", 2020, null, null, null, null, null, null, null, 10));

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var body = await response.Content.ReadFromJsonAsync<VehicleMutationResponse>();
        Assert.False(body!.DuplicateWarning.HasDuplicates);
        Assert.Empty(body.DuplicateWarning.Matches);
    }

    [Fact]
    public async Task Vehicle_Update_CrossTenant_Returns404_AndNothingChanges()
    {
        var (h, others) = await HarnessWithOtherTenantAsync();
        var otherCustomer = await ResourceSeedHelpers.SeedCustomerAsync(fixture, others.TenantB.Garage.Id);
        var otherVehicle = await ResourceSeedHelpers.SeedVehicleAsync(fixture, others.TenantB.Garage.Id, otherCustomer.Id);

        var response = await h.SendAsync("owner", HttpMethod.Put, $"/api/v1/vehicles/{otherVehicle.Id}",
            new UpdateVehicleRequest("HACKED1", "LB", "Evil", "Car", null, null, null, null, null, null, null, null, null));

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        await using var db = fixture.CreateAppDbContext(new FakeCurrentTenant { GarageId = others.TenantB.Garage.Id });
        Assert.Equal("Seed", (await db.Vehicles.SingleAsync()).Make);
    }

    [Theory]
    [InlineData("mechanic")]
    [InlineData("accountant")]
    public async Task Vehicle_Update_DeniedRole_Returns403(string role)
    {
        var h = await GarageHarness.CreateAsync(fixture);
        var customer = await h.SeedCustomerAsync();
        var vehicle = await h.SeedVehicleAsync(customer.Id);

        var response = await h.SendAsync(role, HttpMethod.Put, $"/api/v1/vehicles/{vehicle.Id}",
            new UpdateVehicleRequest("NEWPLATE", "LB", "Kia", "Rio", null, null, null, null, null, null, null, null, null));

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
    }

    // ---- GET /api/v1/jobs/{jobId}/estimates and /parts -----------------------------------

    [Fact]
    public async Task Estimates_ListByJob_ReturnsOnlyThatJobsRevisions_InRevisionOrder_WithItems()
    {
        var h = await GarageHarness.CreateAsync(fixture);
        var job = await h.SeedJobAsync();
        var otherJob = await h.SeedJobAsync();
        var created = await h.SendAsync("owner", HttpMethod.Post, "/api/v1/estimates",
            new CreateEstimateRequest(job.Id, "standard", null, new[] { new EstimateItemRequest("part", "Pads", null, 1, 0m, 100m, 0) }));
        var estimateId = (await created.Content.ReadFromJsonAsync<EstimateDto>())!.Id;
        Assert.Equal(HttpStatusCode.Created, (await h.SendAsync("owner", HttpMethod.Post, $"/api/v1/estimates/{estimateId}/revisions")).StatusCode);
        Assert.Equal(HttpStatusCode.Created, (await h.SendAsync("owner", HttpMethod.Post, "/api/v1/estimates",
            new CreateEstimateRequest(otherJob.Id, "standard", null, Array.Empty<EstimateItemRequest>()))).StatusCode);

        var response = await h.SendAsync("advisor", HttpMethod.Get, $"/api/v1/jobs/{job.Id}/estimates");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var list = await response.Content.ReadFromJsonAsync<List<EstimateDto>>();
        Assert.Equal(new[] { 1, 2 }, list!.Select(e => e.RevisionNumber).ToArray());
        Assert.All(list!, e => Assert.Equal(job.Id, e.JobId));
        Assert.Equal("superseded", list![0].Status);
        Assert.Single(list![0].Items);
        Assert.Single(list![1].Items); // items carried onto the revision
    }

    [Fact]
    public async Task Estimates_ListByJob_CrossTenantJob_ReturnsEmptyList_NeverAnotherGaragesRows()
    {
        var (h, others) = await HarnessWithOtherTenantAsync();
        var otherJob = await ResourceSeedHelpers.SeedJobAsync(fixture, others.TenantB.Garage.Id);
        await ResourceSeedHelpers.SeedEstimateAsync(fixture, others.TenantB.Garage.Id, otherJob.Id);

        var response = await h.SendAsync("owner", HttpMethod.Get, $"/api/v1/jobs/{otherJob.Id}/estimates");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Empty((await response.Content.ReadFromJsonAsync<List<EstimateDto>>())!);
    }

    [Fact]
    public async Task Parts_ListByJob_ReturnsOnlyThatJobsParts_OldestFirst()
    {
        var h = await GarageHarness.CreateAsync(fixture);
        var job = await h.SeedJobAsync(JobStatuses.InProgress);
        var otherJob = await h.SeedJobAsync(JobStatuses.InProgress);
        var first = await ResourceSeedHelpers.SeedJobPartAsync(fixture, h.GarageId, job.Id);
        var second = await ResourceSeedHelpers.SeedJobPartAsync(fixture, h.GarageId, job.Id);
        await ResourceSeedHelpers.SeedJobPartAsync(fixture, h.GarageId, otherJob.Id);
        // R5: deterministic ordering instead of a fixed sleep -- explicit, distinct timestamps.
        await using (var db = h.Db())
        {
            var anchor = DateTimeOffset.UtcNow;
            (await db.JobParts.SingleAsync(p => p.Id == first.Id)).CreatedAt = anchor.AddMinutes(-2);
            (await db.JobParts.SingleAsync(p => p.Id == second.Id)).CreatedAt = anchor.AddMinutes(-1);
            await db.SaveChangesAsync();
        }

        var response = await h.SendAsync("owner", HttpMethod.Get, $"/api/v1/jobs/{job.Id}/parts");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var list = await response.Content.ReadFromJsonAsync<List<JobPartDto>>();
        Assert.Equal(new[] { first.Id, second.Id }, list!.Select(p => p.Id).ToArray());
        Assert.All(list!, p => Assert.Equal(job.Id, p.JobId));
    }

    [Fact]
    public async Task Parts_ListByJob_CrossTenantJob_ReturnsEmptyList()
    {
        var (h, others) = await HarnessWithOtherTenantAsync();
        var otherJob = await ResourceSeedHelpers.SeedJobAsync(fixture, others.TenantB.Garage.Id);
        await ResourceSeedHelpers.SeedJobPartAsync(fixture, others.TenantB.Garage.Id, otherJob.Id);

        var response = await h.SendAsync("owner", HttpMethod.Get, $"/api/v1/jobs/{otherJob.Id}/parts");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Empty((await response.Content.ReadFromJsonAsync<List<JobPartDto>>())!);
    }

    // ---- GET /api/v1/customers (search / paging / ordering) ------------------------------

    private static async Task<Customer> AddCustomerAsync(
        IntegrationTestFixture fixture, Guid garageId, string first, string? last, string phone, string? email, bool fleet, DateTimeOffset createdAt)
    {
        await using var db = fixture.CreateAppDbContext(new FakeCurrentTenant { GarageId = garageId });
        var customer = new Customer
        {
            GarageId = garageId, FirstName = first, LastName = last, Phone = phone, Email = email,
            IsFleet = fleet, CreatedAt = createdAt, UpdatedAt = createdAt,
        };
        db.Customers.Add(customer);
        await db.SaveChangesAsync();
        return customer;
    }

    private async Task<CustomerListResponse> ListCustomersAsync(GarageHarness h, string query, string role = "owner")
    {
        var response = await h.SendAsync(role, HttpMethod.Get, "/api/v1/customers" + query);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return (await response.Content.ReadFromJsonAsync<CustomerListResponse>())!;
    }

    [Fact]
    public async Task CustomerList_Search_MatchesNamePhoneAndEmail_CaseInsensitively_AndTreatsWildcardsLiterally()
    {
        var (h, others) = await HarnessWithOtherTenantAsync();
        var now = DateTimeOffset.UtcNow;
        await AddCustomerAsync(fixture, h.GarageId, "Alice", "Zeta", "+961 70 111 111", "alice@mail.test", false, now.AddMinutes(-5));
        await AddCustomerAsync(fixture, h.GarageId, "Bob", "Marley", "+961 71 222 222", null, true, now.AddMinutes(-4));
        await AddCustomerAsync(fixture, h.GarageId, "Carl", null, "+961 03 333 333", "carl@fleet.test", true, now.AddMinutes(-3));
        await AddCustomerAsync(fixture, h.GarageId, "100%", "Real", "+961 76 444 444", null, false, now.AddMinutes(-2));
        await AddCustomerAsync(fixture, others.TenantB.Garage.Id, "Alice", "Other", "+961 70 999 999", null, false, now);

        Assert.Equal(new[] { "Alice" }, (await ListCustomersAsync(h, "?search=ALICE")).Items.Select(i => i.FirstName)); // case-insensitive, own tenant only
        Assert.Equal(new[] { "Bob" }, (await ListCustomersAsync(h, "?search=marley")).Items.Select(i => i.FirstName)); // last name
        Assert.Equal(new[] { "Bob" }, (await ListCustomersAsync(h, "?search=71%20222")).Items.Select(i => i.FirstName)); // phone
        Assert.Equal(new[] { "Carl" }, (await ListCustomersAsync(h, "?search=FLEET.TEST")).Items.Select(i => i.FirstName)); // email
        Assert.Equal(new[] { "100%" }, (await ListCustomersAsync(h, "?search=100%25")).Items.Select(i => i.FirstName)); // % is literal
        Assert.Empty((await ListCustomersAsync(h, "?search=%25")).Items.Where(i => i.FirstName != "100%")); // a lone % does not match everything
        Assert.Empty((await ListCustomersAsync(h, "?search=nomatch")).Items);
        var none = await ListCustomersAsync(h, "?search=nomatch");
        Assert.Equal(0, none.TotalCount);
    }

    [Fact]
    public async Task CustomerList_DefaultOrder_IsNewestFirst_AndFleetFilterCombinesWithSearch()
    {
        var h = await GarageHarness.CreateAsync(fixture);
        var now = DateTimeOffset.UtcNow;
        await AddCustomerAsync(fixture, h.GarageId, "Old", null, "1", null, true, now.AddHours(-3));
        await AddCustomerAsync(fixture, h.GarageId, "Mid", null, "2", null, false, now.AddHours(-2));
        await AddCustomerAsync(fixture, h.GarageId, "New", null, "3", null, true, now.AddHours(-1));

        var all = await ListCustomersAsync(h, "");
        Assert.Equal(new[] { "New", "Mid", "Old" }, all.Items.Select(i => i.FirstName));
        Assert.Equal(3, all.TotalCount);

        var fleet = await ListCustomersAsync(h, "?isFleet=true");
        Assert.Equal(new[] { "New", "Old" }, fleet.Items.Select(i => i.FirstName));
        var fleetAndSearch = await ListCustomersAsync(h, "?isFleet=true&search=old");
        Assert.Equal(new[] { "Old" }, fleetAndSearch.Items.Select(i => i.FirstName));
        var nonFleet = await ListCustomersAsync(h, "?isFleet=false");
        Assert.Equal(new[] { "Mid" }, nonFleet.Items.Select(i => i.FirstName));
    }

    [Fact]
    public async Task CustomerList_Paging_SlicesConsistently_AndReportsTotalPageAndPageSize()
    {
        var h = await GarageHarness.CreateAsync(fixture);
        var now = DateTimeOffset.UtcNow;
        for (var i = 1; i <= 5; i++)
        {
            await AddCustomerAsync(fixture, h.GarageId, $"C{i}", null, i.ToString(), null, false, now.AddMinutes(-(10 - i))); // C5 newest
        }

        var page1 = await ListCustomersAsync(h, "?page=1&pageSize=2");
        var page2 = await ListCustomersAsync(h, "?page=2&pageSize=2");
        var page3 = await ListCustomersAsync(h, "?page=3&pageSize=2");
        var page4 = await ListCustomersAsync(h, "?page=4&pageSize=2");

        Assert.Equal(new[] { "C5", "C4" }, page1.Items.Select(i => i.FirstName));
        Assert.Equal(new[] { "C3", "C2" }, page2.Items.Select(i => i.FirstName));
        Assert.Equal(new[] { "C1" }, page3.Items.Select(i => i.FirstName));
        Assert.Empty(page4.Items);
        Assert.All(new[] { page1, page2, page3, page4 }, p => Assert.Equal(5, p.TotalCount));
        Assert.Equal(2, page2.Page);
        Assert.Equal(2, page2.PageSize);
    }

    [Fact]
    public async Task CustomerList_OutOfRangePageAndPageSize_AreClampedNotRejected()
    {
        var h = await GarageHarness.CreateAsync(fixture);
        var now = DateTimeOffset.UtcNow;
        for (var i = 1; i <= 3; i++)
        {
            await AddCustomerAsync(fixture, h.GarageId, $"C{i}", null, i.ToString(), null, false, now.AddMinutes(-i));
        }

        var zeroPage = await ListCustomersAsync(h, "?page=0&pageSize=2");
        var zeroSize = await ListCustomersAsync(h, "?page=1&pageSize=0");
        var hugeSize = await ListCustomersAsync(h, "?page=1&pageSize=100000");

        Assert.Equal(new[] { "C1", "C2" }, zeroPage.Items.Select(i => i.FirstName)); // page 0 behaves as page 1
        Assert.Single(zeroSize.Items); // pageSize 0 clamps to 1
        Assert.Equal(3, hugeSize.Items.Count); // pageSize clamps to 200, all 3 returned
    }

    [Fact]
    public async Task CustomerList_IncludesVehicleCount_AndExcludesSoftDeletedCustomers()
    {
        var h = await GarageHarness.CreateAsync(fixture);
        var withVehicles = await h.SeedCustomerAsync();
        await h.SeedVehicleAsync(withVehicles.Id);
        await h.SeedVehicleAsync(withVehicles.Id);
        var deleted = await h.SeedCustomerAsync();
        await using (var db = h.Db())
        {
            (await db.Customers.SingleAsync(c => c.Id == deleted.Id)).DeletedAt = DateTimeOffset.UtcNow;
            await db.SaveChangesAsync();
        }

        // D4: a mechanic has no access to customer records (403, see the scoping suite); the
        // read-only accountant proves the same list behaviour.
        var list = await ListCustomersAsync(h, "", role: "accountant");

        var item = Assert.Single(list.Items);
        Assert.Equal(withVehicles.Id, item.Id);
        Assert.Equal(2, item.VehicleCount);
        Assert.Equal(1, list.TotalCount);
    }
}
