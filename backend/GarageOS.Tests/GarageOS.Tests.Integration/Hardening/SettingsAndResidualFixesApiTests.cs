using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using GarageOS.Api.Contracts;
using GarageOS.Domain.Common;
using GarageOS.Tests.Integration.TestSupport;
using Microsoft.EntityFrameworkCore;

namespace GarageOS.Tests.Integration.Hardening;

/// <summary>
/// Final decisions contract D6 (cap and threshold come from the garage's settings; messages
/// name the actual value) and the residual fixes R2 (decimal places), R3 (length limits) and
/// R4 (clear-owner-approval checks the role before the state), through HTTP.
/// </summary>
[Collection("Integration")]
public class SettingsAndResidualFixesApiTests(IntegrationTestFixture fixture)
{
    private static async Task<string?> ErrorAsync(HttpResponseMessage response) =>
        JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement.GetProperty("error").GetString();

    private static async Task SetRulesAsync(GarageHarness h, decimal cap, decimal threshold)
    {
        await using var db = h.Db();
        var settings = await db.GarageSettings.SingleAsync();
        settings.DiscountLimitPercent = cap;
        settings.EstimateApprovalThreshold = threshold;
        await db.SaveChangesAsync();
    }

    private static async Task<Guid> CreateEstimateAsync(GarageHarness h, Guid jobId, decimal unitPrice)
    {
        var response = await h.SendAsync("owner", HttpMethod.Post, "/api/v1/estimates",
            new CreateEstimateRequest(jobId, "standard", null, new[] { new EstimateItemRequest("labor", "Work", null, 1, 0m, unitPrice, 0) }));
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        return JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement.GetProperty("id").GetGuid();
    }

    // ---- D6: discount cap -------------------------------------------------------------------

    [Theory]
    [InlineData(10.00, HttpStatusCode.OK)]
    [InlineData(10.01, HttpStatusCode.Forbidden)]
    [InlineData(15.00, HttpStatusCode.Forbidden)] // the old fixed cap no longer applies
    public async Task ManagerDiscount_NonDefaultCap10_IsEnforced_AndTheMessageNamesTheCap(decimal percent, HttpStatusCode expected)
    {
        var h = await GarageHarness.CreateAsync(fixture);
        await SetRulesAsync(h, 10.00m, 300.00m);
        var job = await h.SeedJobAsync();
        var estimateId = await CreateEstimateAsync(h, job.Id, 200m);

        var response = await h.SendAsync("manager", HttpMethod.Post, $"/api/v1/estimates/{estimateId}/discount", new ApplyDiscountRequest(percent));

        Assert.Equal(expected, response.StatusCode);
        await using var db = h.Db();
        var stored = await db.Estimates.SingleAsync();
        if (expected == HttpStatusCode.Forbidden)
        {
            Assert.Equal("Managers can apply a discount of at most 10%.", await ErrorAsync(response));
            Assert.Equal(0m, stored.DiscountAmount);
        }
        else
        {
            Assert.Equal(20m, stored.DiscountAmount); // 10% of 200.00
        }
    }

    [Theory]
    [InlineData(15.00, HttpStatusCode.OK)]
    [InlineData(15.01, HttpStatusCode.Forbidden)]
    public async Task ManagerDiscount_DefaultCap15_StillHolds_WithTheDefaultInTheMessage(decimal percent, HttpStatusCode expected)
    {
        var h = await GarageHarness.CreateAsync(fixture);
        var job = await h.SeedJobAsync();
        var estimateId = await CreateEstimateAsync(h, job.Id, 200m);

        var response = await h.SendAsync("manager", HttpMethod.Post, $"/api/v1/estimates/{estimateId}/discount", new ApplyDiscountRequest(percent));

        Assert.Equal(expected, response.StatusCode);
        if (expected == HttpStatusCode.Forbidden)
        {
            Assert.Equal("Managers can apply a discount of at most 15%.", await ErrorAsync(response));
        }
    }

    [Fact]
    public async Task OwnerDiscount_IsNotCappedByTheGarageSetting()
    {
        var h = await GarageHarness.CreateAsync(fixture);
        await SetRulesAsync(h, 10.00m, 300.00m);
        var job = await h.SeedJobAsync();
        var estimateId = await CreateEstimateAsync(h, job.Id, 200m);

        var response = await h.SendAsync("owner", HttpMethod.Post, $"/api/v1/estimates/{estimateId}/discount", new ApplyDiscountRequest(40m));

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    // ---- D6: approval threshold (strictly greater routes to the owner) ------------------------

    [Theory]
    [InlineData(300.00, "sent")]
    [InlineData(300.01, "pending_owner_approval")]
    [InlineData(450.00, "pending_owner_approval")] // below the old 500 default, above the setting
    public async Task Submit_NonDefaultThreshold300_RoutesStrictlyAbove(decimal subtotal, string expectedStatus)
    {
        var h = await GarageHarness.CreateAsync(fixture);
        await SetRulesAsync(h, 10.00m, 300.00m);
        var job = await h.SeedJobAsync();
        var estimateId = await CreateEstimateAsync(h, job.Id, subtotal);

        var response = await h.SendAsync("advisor", HttpMethod.Post, $"/api/v1/estimates/{estimateId}/submit");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        await using var db = h.Db();
        Assert.Equal(expectedStatus, (await db.Estimates.SingleAsync()).Status);
    }

    [Theory]
    [InlineData(500.00, "sent")]
    [InlineData(500.01, "pending_owner_approval")]
    public async Task Submit_DefaultThreshold500_StillHolds(decimal subtotal, string expectedStatus)
    {
        var h = await GarageHarness.CreateAsync(fixture);
        var job = await h.SeedJobAsync();
        var estimateId = await CreateEstimateAsync(h, job.Id, subtotal);

        var response = await h.SendAsync("advisor", HttpMethod.Post, $"/api/v1/estimates/{estimateId}/submit");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        await using var db = h.Db();
        Assert.Equal(expectedStatus, (await db.Estimates.SingleAsync()).Status);
    }

    [Fact]
    public async Task GarageProfile_ExposesTheNonDefaultRules()
    {
        var h = await GarageHarness.CreateAsync(fixture);
        await SetRulesAsync(h, 10.00m, 300.00m);

        var profile = (await (await h.SendAsync("mechanic", HttpMethod.Get, "/api/v1/garage/profile")).Content.ReadFromJsonAsync<GarageProfileDto>())!;

        Assert.Equal((10.00m, 300.00m), (profile.DiscountLimitPercent, profile.EstimateApprovalThreshold));
    }

    // ---- R2: decimal places -----------------------------------------------------------------

    public static TheoryData<decimal, decimal, decimal, string> EstimateDecimalCases => new()
    {
        { 1m, 5m, 20.001m, "Unit price can have at most 2 decimal places." },
        { 1m, 5.001m, 20m, "Unit cost can have at most 2 decimal places." },
        { 1.0001m, 5m, 20m, "Quantity can have at most 3 decimal places." },
    };

    [Theory, MemberData(nameof(EstimateDecimalCases))]
    public async Task EstimateItems_TooManyDecimals_Are400_WithTheExactTitle(decimal quantity, decimal cost, decimal price, string title)
    {
        var h = await GarageHarness.CreateAsync(fixture);
        var job = await h.SeedJobAsync();
        var bad = new[] { new EstimateItemRequest("part", "Pads", null, quantity, cost, price, 0) };

        var create = await h.SendAsync("owner", HttpMethod.Post, "/api/v1/estimates", new CreateEstimateRequest(job.Id, "standard", null, bad));
        var estimateId = await CreateEstimateAsync(h, job.Id, 10m);
        var replace = await h.SendAsync("owner", HttpMethod.Put, $"/api/v1/estimates/{estimateId}/items", new ReplaceEstimateItemsRequest(bad));

        foreach (var response in new[] { create, replace })
        {
            Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
            Assert.Equal(title, await ProblemAssert.TitleAsync(response));
        }
        await using var db = h.Db();
        Assert.Equal(1, await db.Estimates.CountAsync());
        Assert.Equal(10m, (await db.EstimateItems.SingleAsync()).UnitPrice);
    }

    [Fact]
    public async Task EstimateItems_ExactlyTwoAndThreeDecimals_AreAccepted()
    {
        var h = await GarageHarness.CreateAsync(fixture);
        var job = await h.SeedJobAsync();

        var response = await h.SendAsync("owner", HttpMethod.Post, "/api/v1/estimates",
            new CreateEstimateRequest(job.Id, "standard", null, new[] { new EstimateItemRequest("part", "Pads", null, 1.125m, 5.25m, 20.99m, 0) }));

        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
    }

    public static TheoryData<decimal, decimal, decimal, string> PartDecimalCases => new()
    {
        { 1m, 10m, 20.001m, "Unit price can have at most 2 decimal places." },
        { 1m, 10.001m, 20m, "Unit cost can have at most 2 decimal places." },
        { 1.0001m, 10m, 20m, "Quantity can have at most 3 decimal places." },
    };

    [Theory, MemberData(nameof(PartDecimalCases))]
    public async Task Parts_TooManyDecimals_Are400_WithTheExactTitle(decimal quantity, decimal cost, decimal price, string title)
    {
        var h = await GarageHarness.CreateAsync(fixture);
        var job = await h.SeedJobAsync(JobStatuses.InProgress);
        var part = await ResourceSeedHelpers.SeedJobPartAsync(fixture, h.GarageId, job.Id);

        var create = await h.SendAsync("owner", HttpMethod.Post, "/api/v1/parts",
            new CreateJobPartRequest(job.Id, "Pads", null, null, null, quantity, cost, price, "garage"));
        var update = await h.SendAsync("owner", HttpMethod.Put, $"/api/v1/parts/{part.Id}",
            new UpdateJobPartRequest("Pads", null, quantity, cost, price));

        foreach (var response in new[] { create, update })
        {
            Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
            Assert.Equal(title, await ProblemAssert.TitleAsync(response));
        }
        await using var db = h.Db();
        var stored = await db.JobParts.SingleAsync();
        Assert.Equal((1m, 10m, 20m), (stored.Quantity, stored.UnitCost, stored.UnitPrice));
    }

    [Fact]
    public async Task RepairTask_OutsourceCostWithTooManyDecimals_Is400_WithTheTitle()
    {
        var h = await GarageHarness.CreateAsync(fixture);
        var job = await h.SeedJobAsync(JobStatuses.InProgress);

        var response = await h.SendAsync("owner", HttpMethod.Post, "/api/v1/repair-tasks",
            new CreateRepairTaskRequest(job.Id, "Turbo", null, null, true, "Turbo Ltd", 120.001m, 0));

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal("Outsource cost can have at most 2 decimal places.", await ProblemAssert.TitleAsync(response));
        await using var db = h.Db();
        Assert.Equal(0, await db.RepairTasks.CountAsync());
    }

    // ---- R3: length limits ------------------------------------------------------------------

    [Fact]
    public async Task EstimateText_OverTheLimit_Is400_WithTheTitle()
    {
        var h = await GarageHarness.CreateAsync(fixture);
        var job = await h.SeedJobAsync();
        async Task<string?> TitleFor(string type, string? notes, EstimateItemRequest item) =>
            await ProblemAssert.TitleAsync(await h.SendAsync("owner", HttpMethod.Post, "/api/v1/estimates",
                new CreateEstimateRequest(job.Id, type, notes, new[] { item })));
        var ok = new EstimateItemRequest("part", "Pads", null, 1, 1m, 2m, 0);

        Assert.Equal("Item description must be 500 characters or fewer.",
            await TitleFor("standard", null, ok with { Description = new string('d', 501) }));
        Assert.Equal("Item part number must be 100 characters or fewer.",
            await TitleFor("standard", null, ok with { PartNumber = new string('p', 101) }));
        Assert.Equal("Estimate notes must be 2000 characters or fewer.",
            await TitleFor("standard", new string('n', 2001), ok));
        await using var db = h.Db();
        Assert.Equal(0, await db.Estimates.CountAsync());
    }

    [Fact]
    public async Task CustomerVehicleAndJobText_OverTheLimit_Is400_WithTheTitle()
    {
        var h = await GarageHarness.CreateAsync(fixture);
        var customer = await h.SeedCustomerAsync();
        var vehicle = await h.SeedVehicleAsync(customer.Id);

        var customerResponse = await h.SendAsync("owner", HttpMethod.Post, "/api/v1/customers",
            new CreateCustomerRequest(new string('f', 101), null, "+961 1", null, null, null, false));
        var customerNotes = await h.SendAsync("owner", HttpMethod.Put, $"/api/v1/customers/{customer.Id}",
            new UpdateCustomerRequest("Seed", "Customer", "+961 1", null, null, new string('n', 2001), false));
        var vehicleResponse = await h.SendAsync("owner", HttpMethod.Post, "/api/v1/vehicles",
            new CreateVehicleRequest(customer.Id, "LEN1", "LB", new string('m', 101), "Rio", null, null, null, null, null, null, null, null, null));
        var vinResponse = await h.SendAsync("owner", HttpMethod.Put, $"/api/v1/vehicles/{vehicle.Id}",
            new UpdateVehicleRequest(vehicle.PlateNumber, "LB", "Seed", "Vehicle", null, null, new string('v', 51), null, null, null, null, null, null));
        var jobResponse = await h.SendAsync("owner", HttpMethod.Post, "/api/v1/jobs",
            new CreateJobRequest(customer.Id, vehicle.Id, null, null, null, new string('c', 2001), null, null, false, "walk_in", false, null, false, null));

        Assert.Equal("First name must be 100 characters or fewer.", await ProblemAssert.TitleAsync(customerResponse));
        Assert.Equal("Notes must be 2000 characters or fewer.", await ProblemAssert.TitleAsync(customerNotes));
        Assert.Equal("Make must be 100 characters or fewer.", await ProblemAssert.TitleAsync(vehicleResponse));
        Assert.Equal("VIN must be 50 characters or fewer.", await ProblemAssert.TitleAsync(vinResponse));
        Assert.Equal("Customer complaint must be 2000 characters or fewer.", await ProblemAssert.TitleAsync(jobResponse));
        await using var db = h.Db();
        Assert.Equal(1, await db.Customers.CountAsync());
        Assert.Equal(1, await db.Vehicles.CountAsync());
        Assert.Equal(0, await db.Jobs.CountAsync());
    }

    // ---- R4: clear-owner-approval checks the role before the state --------------------------

    [Theory]
    [InlineData("manager", "sent")]
    [InlineData("advisor", "draft")]
    [InlineData("accountant", "superseded")]
    public async Task ClearOwnerApproval_NonOwner_Is403_WhateverTheEstimateState(string role, string status)
    {
        var h = await GarageHarness.CreateAsync(fixture);
        var job = await h.SeedJobAsync();
        var estimate = await h.SeedEstimateAsync(job.Id, status);

        var response = await h.SendAsync(role, HttpMethod.Post, $"/api/v1/estimates/{estimate.Id}/clear-owner-approval");

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        await using var db = h.Db();
        Assert.Equal(status, (await db.Estimates.SingleAsync()).Status);
    }

    [Fact]
    public async Task ClearOwnerApproval_NonOwner_Is403_EvenForAnUnknownEstimate()
    {
        var h = await GarageHarness.CreateAsync(fixture);

        var response = await h.SendAsync("manager", HttpMethod.Post, $"/api/v1/estimates/{Guid.NewGuid()}/clear-owner-approval");

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
    }

    // ---- Final gate hardening (Security LOW-1..LOW-3) ---------------------------------------

    [Theory]
    [InlineData("advisor")]
    [InlineData("accountant")]
    [InlineData("mechanic")]
    public async Task Discount_ByARoleThatCannotDiscount_Is403_BeforeAnyLookupOrStateCheck(string role)
    {
        var h = await GarageHarness.CreateAsync(fixture);
        var job = await h.SeedJobAsync();
        var submitted = await h.SeedEstimateAsync(job.Id, "sent");

        var unknown = await h.SendAsync(role, HttpMethod.Post,
            $"/api/v1/estimates/{Guid.NewGuid()}/discount", new ApplyDiscountRequest(5m));
        var alreadySubmitted = await h.SendAsync(role, HttpMethod.Post,
            $"/api/v1/estimates/{submitted.Id}/discount", new ApplyDiscountRequest(5m));

        // Same answer whether the estimate exists, and whatever state it is in.
        Assert.Equal(HttpStatusCode.Forbidden, unknown.StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, alreadySubmitted.StatusCode);
    }

    [Fact]
    public async Task CustomerApproval_TextOverTheLimit_Is400_WithTheTitle_AndNothingIsRecorded()
    {
        var h = await GarageHarness.CreateAsync(fixture);
        var job = await h.SeedJobAsync();
        var estimate = await h.SeedEstimateAsync(job.Id, "sent");

        var longMethod = await h.SendAsync("advisor", HttpMethod.Post, $"/api/v1/estimates/{estimate.Id}/customer-approval",
            new RecordCustomerApprovalRequest("approved", new string('m', 51), "Sam"));
        var longName = await h.SendAsync("advisor", HttpMethod.Post, $"/api/v1/estimates/{estimate.Id}/customer-approval",
            new RecordCustomerApprovalRequest("approved", "in_person", new string('n', 201)));

        Assert.Equal(HttpStatusCode.BadRequest, longMethod.StatusCode);
        Assert.Equal("Approval method must be 50 characters or fewer.", await ProblemAssert.TitleAsync(longMethod));
        Assert.Equal(HttpStatusCode.BadRequest, longName.StatusCode);
        Assert.Equal("Approved by name must be 200 characters or fewer.", await ProblemAssert.TitleAsync(longName));
        await using var db = h.Db();
        var stored = await db.Estimates.SingleAsync();
        Assert.Equal("sent", stored.Status);
        Assert.Null(stored.ApprovalMethod);
    }

    [Fact]
    public async Task TaskTransition_ForAMechanic_IsRefusedWhenTheTaskWasReassignedBeforeTheWrite()
    {
        var h = await GarageHarness.CreateAsync(fixture);
        var job = await h.SeedJobAsync(JobStatuses.InProgress);
        var formerMechanic = await h.UserIdAsync("mechanic");
        var newMechanic = (await ResourceSeedHelpers.SeedUserAsync(fixture, h.GarageId, "mechanic")).Id;
        // The task now belongs to newMechanic; formerMechanic's request already passed the
        // service's own-task check against an older read.
        var task = await ResourceSeedHelpers.SeedRepairTaskAsync(fixture, h.GarageId, job.Id, newMechanic);

        await using (var db = h.Db())
        {
            var repo = new GarageOS.Infrastructure.Data.RepairTasks.RepairTaskMutationRepository(db);
            await Assert.ThrowsAsync<GarageOS.Application.Common.RepairTaskConcurrencyConflictException>(
                () => repo.TransitionStatusAsync(task.Id, "pending", "in_progress", default, formerMechanic));
        }

        await using (var db = h.Db())
        {
            Assert.Equal("pending", (await db.RepairTasks.SingleAsync()).Status);
            var repo = new GarageOS.Infrastructure.Data.RepairTasks.RepairTaskMutationRepository(db);
            var moved = await repo.TransitionStatusAsync(task.Id, "pending", "in_progress", default, newMechanic);
            Assert.Equal("in_progress", moved.Status);
        }
    }
}
