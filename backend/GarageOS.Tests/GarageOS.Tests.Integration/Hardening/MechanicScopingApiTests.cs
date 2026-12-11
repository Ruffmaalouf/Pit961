using System.Net;
using System.Text.Json;
using GarageOS.Api.Contracts;
using GarageOS.Application.Abstractions;
using GarageOS.Domain.Common;
using GarageOS.Domain.Entities;
using GarageOS.Infrastructure.Data.Jobs;
using GarageOS.Tests.Integration.TestSupport;
using Microsoft.EntityFrameworkCore;

namespace GarageOS.Tests.Integration.Hardening;

/// <summary>
/// Final decisions contract D3 (mechanic scoping) and D4 (customer privacy), through HTTP.
/// A job is "assigned" to a mechanic when they are its primary or secondary mechanic or hold a
/// non-cancelled repair task on it. Non-assigned job data is 404 (never 403) and lists are
/// filtered in SQL; customer records are 403; a mechanic's serialized JSON never carries the
/// customer's last name or phone.
/// </summary>
[Collection("Integration")]
public class MechanicScopingApiTests(IntegrationTestFixture fixture)
{
    private const string FirstName = "Rania Maria";
    private const string LastName = "Zarqawi-Lastname";
    private const string Phone = "+961 71 555 123";

    private sealed record Scene(GarageHarness H, Job Job, JobPart Part, RepairTask Task, Guid MechanicId, Guid OtherMechanicId);

    /// <summary>Seeds an in-progress job (customer with a two-token first name, distinctive
    /// last name and phone), an arrived part, and one repair task. <paramref name="mode"/>
    /// decides how -- or whether -- the harness mechanic is assigned.</summary>
    private async Task<Scene> SeedAsync(string mode)
    {
        var h = await GarageHarness.CreateAsync(fixture);
        var job = await h.SeedJobAsync(JobStatuses.InProgress);
        var mechanicId = await h.UserIdAsync("mechanic");
        var otherMechanicId = (await ResourceSeedHelpers.SeedUserAsync(fixture, h.GarageId, "mechanic")).Id;
        await using (var db = h.Db())
        {
            var customer = await db.Customers.SingleAsync(c => c.Id == job.CustomerId);
            customer.FirstName = FirstName;
            customer.LastName = LastName;
            customer.Phone = Phone;
            customer.Whatsapp = Phone;
            await db.SaveChangesAsync();
        }
        var part = await ResourceSeedHelpers.SeedJobPartAsync(fixture, h.GarageId, job.Id, JobPartStatuses.Arrived);
        var taskMechanic = mode is "task" or "cancelled_task" ? mechanicId : otherMechanicId;
        var taskStatus = mode == "cancelled_task" ? RepairTaskStatuses.Cancelled : RepairTaskStatuses.Pending;
        var task = await ResourceSeedHelpers.SeedRepairTaskAsync(fixture, h.GarageId, job.Id, taskMechanic, taskStatus);
        if (mode == "primary") await ResourceSeedHelpers.AssignMechanicAsync(fixture, h.GarageId, job.Id, mechanicId);
        if (mode == "secondary") await ResourceSeedHelpers.AssignMechanicAsync(fixture, h.GarageId, job.Id, mechanicId, secondary: true);
        return new Scene(h, job, part, task, mechanicId, otherMechanicId);
    }

    private static string[] ReadUrls(Scene s) =>
    [
        $"/api/v1/jobs/{s.Job.Id}",
        $"/api/v1/jobs/{s.Job.Id}/history",
        $"/api/v1/jobs/{s.Job.Id}/repair-tasks",
        $"/api/v1/repair-tasks/{s.Task.Id}",
        $"/api/v1/jobs/{s.Job.Id}/parts",
        $"/api/v1/parts/{s.Part.Id}",
        $"/api/v1/vehicles/{s.Job.VehicleId}",
    ];

    private static async Task<bool> BoardContainsAsync(GarageHarness h, string role, Guid jobId)
    {
        var response = await h.SendAsync(role, HttpMethod.Get, "/api/v1/jobs/floor-board");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var board = JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement;
        return board.GetProperty("columns").EnumerateArray()
            .SelectMany(c => c.GetProperty("cards").EnumerateArray())
            .Any(card => card.GetProperty("jobId").GetGuid() == jobId);
    }

    // ---- D3: every job-scoped read, by assignment mode ----------------------------------

    [Theory]
    [InlineData("primary", true)]
    [InlineData("secondary", true)]
    [InlineData("task", true)]
    [InlineData("none", false)]
    [InlineData("cancelled_task", false)] // a cancelled task grants nothing
    public async Task Reads_FollowTheAssignmentRule(string mode, bool assigned)
    {
        var s = await SeedAsync(mode);

        foreach (var url in ReadUrls(s))
        {
            var response = await s.H.SendAsync("mechanic", HttpMethod.Get, url);
            var expected = assigned ? HttpStatusCode.OK : HttpStatusCode.NotFound;
            Assert.True(response.StatusCode == expected, $"{mode}: mechanic GET {url} -> {response.StatusCode}, expected {expected}");
        }
        Assert.Equal(assigned, await BoardContainsAsync(s.H, "mechanic", s.Job.Id));
        // The board is only filtered for the mechanic.
        Assert.True(await BoardContainsAsync(s.H, "advisor", s.Job.Id));
    }

    [Theory]
    [InlineData("primary", true)]
    [InlineData("secondary", true)]
    [InlineData("task", true)]
    [InlineData("none", false)]
    [InlineData("cancelled_task", false)]
    public async Task PartInstall_FollowsTheAssignmentRule(string mode, bool assigned)
    {
        var s = await SeedAsync(mode);

        var response = await s.H.SendAsync("mechanic", HttpMethod.Post, $"/api/v1/parts/{s.Part.Id}/status-transitions",
            new TransitionJobPartStatusRequest(JobPartStatuses.Installed, null, null));

        Assert.Equal(assigned ? HttpStatusCode.OK : HttpStatusCode.NotFound, response.StatusCode);
        await using var db = s.H.Db();
        Assert.Equal(assigned ? JobPartStatuses.Installed : JobPartStatuses.Arrived, (await db.JobParts.SingleAsync()).Status);
    }

    [Theory]
    [InlineData("primary", true)]
    [InlineData("secondary", true)]
    [InlineData("none", false)]
    public async Task JobWorkTransition_FollowsTheAssignmentRule(string mode, bool assigned)
    {
        var h = await GarageHarness.CreateAsync(fixture);
        var job = await h.SeedJobAsync(JobStatuses.Approved);
        if (mode != "none")
        {
            await ResourceSeedHelpers.AssignMechanicAsync(fixture, h.GarageId, job.Id, await h.UserIdAsync("mechanic"), secondary: mode == "secondary");
        }

        var response = await h.SendAsync("mechanic", HttpMethod.Post, $"/api/v1/jobs/{job.Id}/status-transitions",
            new TransitionJobStatusRequest(JobStatuses.InProgress, null));

        Assert.Equal(assigned ? HttpStatusCode.OK : HttpStatusCode.NotFound, response.StatusCode);
        await using var db = h.Db();
        Assert.Equal(assigned ? JobStatuses.InProgress : JobStatuses.Approved, (await db.Jobs.SingleAsync()).Status);
        Assert.Equal(assigned ? 1 : 0, await db.JobHistory.CountAsync());
    }

    [Fact]
    public async Task TaskTransition_ViaOwnTask_IsAllowed_OnANonAssignedJob_Is404()
    {
        var mine = await SeedAsync("task");
        var ok = await mine.H.SendAsync("mechanic", HttpMethod.Post, $"/api/v1/repair-tasks/{mine.Task.Id}/status-transitions",
            new TransitionRepairTaskStatusRequest("in_progress"));
        Assert.Equal(HttpStatusCode.OK, ok.StatusCode);

        var other = await SeedAsync("none");
        var notFound = await other.H.SendAsync("mechanic", HttpMethod.Post, $"/api/v1/repair-tasks/{other.Task.Id}/status-transitions",
            new TransitionRepairTaskStatusRequest("in_progress"));
        Assert.Equal(HttpStatusCode.NotFound, notFound.StatusCode);
        await using var db = other.H.Db();
        Assert.Equal(RepairTaskStatuses.Pending, (await db.RepairTasks.SingleAsync()).Status);
    }

    [Fact]
    public async Task NonAssignedJob_PartCreateAndEdit_And_TaskCreateAndEdit_Are404ForAMechanic()
    {
        var s = await SeedAsync("none");

        var responses = new[]
        {
            await s.H.SendAsync("mechanic", HttpMethod.Put, $"/api/v1/parts/{s.Part.Id}", new UpdateJobPartRequest("x", null, 1, 1m, 1m)),
            await s.H.SendAsync("mechanic", HttpMethod.Put, $"/api/v1/repair-tasks/{s.Task.Id}", new UpdateRepairTaskRequest("x", null, null, false, null, null, 0)),
            await s.H.SendAsync("mechanic", HttpMethod.Post, "/api/v1/parts", new CreateJobPartRequest(s.Job.Id, "x", null, null, null, 1, 1m, 1m, "garage")),
            await s.H.SendAsync("mechanic", HttpMethod.Post, "/api/v1/repair-tasks", new CreateRepairTaskRequest(s.Job.Id, "x", null, null, false, null, null, 0)),
        };

        Assert.All(responses, r => Assert.Equal(HttpStatusCode.NotFound, r.StatusCode));
        await using var db = s.H.Db();
        Assert.Equal(1, await db.JobParts.CountAsync());
        Assert.Equal(1, await db.RepairTasks.CountAsync());
    }

    // ---- D3: reassignment removes access ---------------------------------------------------

    [Fact]
    public async Task ReassigningThePrimaryMechanic_RemovesAccess()
    {
        var s = await SeedAsync("primary");
        Assert.Equal(HttpStatusCode.OK, (await s.H.SendAsync("mechanic", HttpMethod.Get, $"/api/v1/jobs/{s.Job.Id}")).StatusCode);

        var reassign = await s.H.SendAsync("owner", HttpMethod.Put, $"/api/v1/jobs/{s.Job.Id}",
            new UpdateJobIntakeRequest(s.OtherMechanicId, null, null, "Noise", null, null, false, false, null));
        Assert.Equal(HttpStatusCode.OK, reassign.StatusCode);

        foreach (var url in ReadUrls(s))
        {
            Assert.Equal(HttpStatusCode.NotFound, (await s.H.SendAsync("mechanic", HttpMethod.Get, url)).StatusCode);
        }
        Assert.False(await BoardContainsAsync(s.H, "mechanic", s.Job.Id));
    }

    [Fact]
    public async Task ReassigningTheTask_RemovesAccess()
    {
        var s = await SeedAsync("task");
        Assert.True(await BoardContainsAsync(s.H, "mechanic", s.Job.Id));

        var reassign = await s.H.SendAsync("owner", HttpMethod.Put, $"/api/v1/repair-tasks/{s.Task.Id}",
            new UpdateRepairTaskRequest("Seed repair task", null, s.OtherMechanicId, false, null, null, 0));
        Assert.Equal(HttpStatusCode.OK, reassign.StatusCode);

        Assert.False(await BoardContainsAsync(s.H, "mechanic", s.Job.Id));
        Assert.Equal(HttpStatusCode.NotFound, (await s.H.SendAsync("mechanic", HttpMethod.Get, $"/api/v1/jobs/{s.Job.Id}")).StatusCode);
    }

    [Fact]
    public async Task CancellingTheOnlyTask_RemovesAccess()
    {
        var s = await SeedAsync("task");
        var cancel = await s.H.SendAsync("owner", HttpMethod.Post, $"/api/v1/repair-tasks/{s.Task.Id}/status-transitions",
            new TransitionRepairTaskStatusRequest("cancelled"));
        Assert.Equal(HttpStatusCode.OK, cancel.StatusCode);

        Assert.Equal(HttpStatusCode.NotFound, (await s.H.SendAsync("mechanic", HttpMethod.Get, $"/api/v1/jobs/{s.Job.Id}")).StatusCode);
        Assert.False(await BoardContainsAsync(s.H, "mechanic", s.Job.Id));
    }

    [Fact]
    public async Task Board_ForAMechanic_ListsOnlyAssignedJobs_AmongSeveral()
    {
        var h = await GarageHarness.CreateAsync(fixture);
        var mechanicId = await h.UserIdAsync("mechanic");
        var primary = await h.SeedJobAsync(JobStatuses.InProgress);
        var viaTask = await h.SeedJobAsync(JobStatuses.Approved);
        var other = await h.SeedJobAsync(JobStatuses.InProgress);
        var cancelledOnly = await h.SeedJobAsync(JobStatuses.InProgress);
        await ResourceSeedHelpers.AssignMechanicAsync(fixture, h.GarageId, primary.Id, mechanicId);
        await ResourceSeedHelpers.SeedRepairTaskAsync(fixture, h.GarageId, viaTask.Id, mechanicId);
        await ResourceSeedHelpers.SeedRepairTaskAsync(fixture, h.GarageId, cancelledOnly.Id, mechanicId, RepairTaskStatuses.Cancelled);

        Assert.True(await BoardContainsAsync(h, "mechanic", primary.Id));
        Assert.True(await BoardContainsAsync(h, "mechanic", viaTask.Id));
        Assert.False(await BoardContainsAsync(h, "mechanic", other.Id));
        Assert.False(await BoardContainsAsync(h, "mechanic", cancelledOnly.Id));
        foreach (var id in new[] { primary.Id, viaTask.Id, other.Id, cancelledOnly.Id })
        {
            Assert.True(await BoardContainsAsync(h, "owner", id));
        }
    }

    // ---- The single predicate, against real PostgreSQL --------------------------------------

    [Fact]
    public async Task AssignmentRepository_EncodesPrimarySecondaryAndNonCancelledTask_TenantFiltered()
    {
        var h = await GarageHarness.CreateAsync(fixture);
        var me = await h.UserIdAsync("mechanic");
        var jobs = new List<Job>();
        for (var i = 0; i < 5; i++) jobs.Add(await h.SeedJobAsync(JobStatuses.InProgress));
        await ResourceSeedHelpers.AssignMechanicAsync(fixture, h.GarageId, jobs[0].Id, me);
        await ResourceSeedHelpers.AssignMechanicAsync(fixture, h.GarageId, jobs[1].Id, me, secondary: true);
        await ResourceSeedHelpers.SeedRepairTaskAsync(fixture, h.GarageId, jobs[2].Id, me, RepairTaskStatuses.Completed);
        await ResourceSeedHelpers.SeedRepairTaskAsync(fixture, h.GarageId, jobs[3].Id, me, RepairTaskStatuses.Cancelled);

        await using var db = h.Db();
        IJobAssignmentQueryRepository repo = new JobAssignmentQueryRepository(db);
        Assert.True(await repo.IsJobAssignedAsync(jobs[0].Id, me));
        Assert.True(await repo.IsJobAssignedAsync(jobs[1].Id, me));
        Assert.True(await repo.IsJobAssignedAsync(jobs[2].Id, me)); // a completed task still counts (only cancelled is excluded)
        Assert.False(await repo.IsJobAssignedAsync(jobs[3].Id, me));
        Assert.False(await repo.IsJobAssignedAsync(jobs[4].Id, me));
        Assert.True(await repo.IsVehicleOnAssignedJobAsync(jobs[0].VehicleId, me));
        Assert.False(await repo.IsVehicleOnAssignedJobAsync(jobs[4].VehicleId, me));

        // Another garage's context never sees this garage's jobs.
        var (otherGarage, _, _) = await Invoices.InvoiceTestSupport.SecondGarageAsync(fixture);
        await using var otherDb = fixture.CreateAppDbContext(new FakeCurrentTenant { GarageId = otherGarage.Id });
        Assert.False(await new JobAssignmentQueryRepository(otherDb).IsJobAssignedAsync(jobs[0].Id, me));
    }

    // ---- D4: customer privacy ---------------------------------------------------------------

    [Fact]
    public async Task MechanicJson_BoardAndDetail_CarryFirstNameOnly_NeverLastNameOrPhone()
    {
        var s = await SeedAsync("primary");

        var detail = await (await s.H.SendAsync("mechanic", HttpMethod.Get, $"/api/v1/jobs/{s.Job.Id}")).Content.ReadAsStringAsync();
        var board = await (await s.H.SendAsync("mechanic", HttpMethod.Get, "/api/v1/jobs/floor-board")).Content.ReadAsStringAsync();
        var vehicle = await (await s.H.SendAsync("mechanic", HttpMethod.Get, $"/api/v1/vehicles/{s.Job.VehicleId}")).Content.ReadAsStringAsync();

        foreach (var json in new[] { detail, board, vehicle })
        {
            Assert.DoesNotContain(LastName, json);
            Assert.DoesNotContain("Maria", json); // second token of the first-name field
            Assert.DoesNotContain("555", json);   // any fragment of the phone
            Assert.DoesNotContain("71 555", json);
        }
        var dto = JsonDocument.Parse(detail).RootElement;
        Assert.Equal("Rania", dto.GetProperty("customerDisplayName").GetString());
        Assert.Contains("Seed Vehicle", dto.GetProperty("vehicleDisplay").GetString());
        Assert.Equal("Seed User", dto.GetProperty("primaryMechanicName").GetString());
        Assert.Equal(JsonValueKind.Null, dto.GetProperty("secondaryMechanicName").ValueKind);
        Assert.Contains("\"customerDisplayName\":\"Rania\"", board);
    }

    [Theory]
    [InlineData("owner")]
    [InlineData("manager")]
    [InlineData("advisor")]
    [InlineData("accountant")]
    public async Task NonMechanicJson_CarriesTheFullCustomerName(string role)
    {
        var s = await SeedAsync("primary");

        var dto = JsonDocument.Parse(await (await s.H.SendAsync(role, HttpMethod.Get, $"/api/v1/jobs/{s.Job.Id}")).Content.ReadAsStringAsync()).RootElement;
        var board = await (await s.H.SendAsync(role, HttpMethod.Get, "/api/v1/jobs/floor-board")).Content.ReadAsStringAsync();

        Assert.Equal($"{FirstName} {LastName}", dto.GetProperty("customerDisplayName").GetString());
        Assert.Contains($"{FirstName} {LastName}", board);
        Assert.Equal("Seed User", dto.GetProperty("primaryMechanicName").GetString());
    }

    [Fact]
    public async Task Mechanic_CustomerEndpoints_DupPlateCheck_AndVehicleWrites_Are403()
    {
        var s = await SeedAsync("primary");
        var customerId = s.Job.CustomerId;

        var calls = new (HttpMethod Method, string Url, object? Body)[]
        {
            (HttpMethod.Get, "/api/v1/customers", null),
            (HttpMethod.Get, $"/api/v1/customers/{customerId}", null),
            (HttpMethod.Get, $"/api/v1/customers/{customerId}/vehicles", null),
            (HttpMethod.Post, "/api/v1/customers", new CreateCustomerRequest("A", null, "+1", null, null, null, false)),
            (HttpMethod.Put, $"/api/v1/customers/{customerId}", new UpdateCustomerRequest("A", null, "+1", null, null, null, false)),
            (HttpMethod.Delete, $"/api/v1/customers/{customerId}", null),
            (HttpMethod.Get, "/api/v1/vehicles/check-duplicate-plate?plateNumber=ABC&plateCountry=LB", null),
            (HttpMethod.Post, "/api/v1/vehicles", new CreateVehicleRequest(customerId, "MEC1", "LB", "Kia", "Rio", null, null, null, null, null, null, null, null, null)),
            (HttpMethod.Put, $"/api/v1/vehicles/{s.Job.VehicleId}", new UpdateVehicleRequest("MEC2", "LB", "Kia", "Rio", null, null, null, null, null, null, null, null, null)),
            (HttpMethod.Delete, $"/api/v1/vehicles/{s.Job.VehicleId}", null),
        };

        foreach (var (method, url, body) in calls)
        {
            var response = await s.H.SendAsync("mechanic", method, url, body);
            Assert.True(response.StatusCode == HttpStatusCode.Forbidden, $"mechanic {method} {url} -> {response.StatusCode}");
            var text = await response.Content.ReadAsStringAsync();
            Assert.DoesNotContain(LastName, text);
            Assert.DoesNotContain("555", text);
        }
        await using var db = s.H.Db();
        Assert.Equal(1, await db.Customers.CountAsync());
        Assert.Equal(1, await db.Vehicles.CountAsync());
    }

    [Fact]
    public async Task Mechanic_EveryEstimateEndpoint_Is403_EvenOnAnAssignedJob()
    {
        var s = await SeedAsync("primary");
        var estimate = await s.H.SeedEstimateAsync(s.Job.Id, "draft");
        var item = new EstimateItemRequest("part", "Pads", null, 1, 5m, 20m, 0);

        var calls = new (HttpMethod Method, string Url, object? Body)[]
        {
            (HttpMethod.Get, $"/api/v1/estimates/{estimate.Id}", null),
            (HttpMethod.Get, $"/api/v1/jobs/{s.Job.Id}/estimates", null),
            (HttpMethod.Post, "/api/v1/estimates", new CreateEstimateRequest(s.Job.Id, "standard", null, new[] { item })),
            (HttpMethod.Put, $"/api/v1/estimates/{estimate.Id}/items", new ReplaceEstimateItemsRequest(new[] { item })),
            (HttpMethod.Post, $"/api/v1/estimates/{estimate.Id}/discount", new ApplyDiscountRequest(5m)),
            (HttpMethod.Post, $"/api/v1/estimates/{estimate.Id}/submit", null),
            (HttpMethod.Post, $"/api/v1/estimates/{estimate.Id}/clear-owner-approval", null),
            (HttpMethod.Post, $"/api/v1/estimates/{estimate.Id}/customer-approval", new RecordCustomerApprovalRequest("approved", "in_person", "A")),
            (HttpMethod.Post, $"/api/v1/estimates/{estimate.Id}/revisions", null),
        };

        foreach (var (method, url, body) in calls)
        {
            var response = await s.H.SendAsync("mechanic", method, url, body);
            Assert.True(response.StatusCode == HttpStatusCode.Forbidden, $"mechanic {method} {url} -> {response.StatusCode}");
        }
    }

    [Fact]
    public async Task Mechanic_MechanicsListAndGarageProfile_StayAllowed()
    {
        var h = await GarageHarness.CreateAsync(fixture);

        Assert.Equal(HttpStatusCode.OK, (await h.SendAsync("mechanic", HttpMethod.Get, "/api/v1/users/mechanics")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await h.SendAsync("mechanic", HttpMethod.Get, "/api/v1/garage/profile")).StatusCode);
    }
}
