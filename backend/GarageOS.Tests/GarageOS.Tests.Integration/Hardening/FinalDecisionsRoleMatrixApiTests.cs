using System.Net;
using GarageOS.Api.Contracts;
using GarageOS.Domain.Common;
using GarageOS.Tests.Integration.TestSupport;
using Microsoft.EntityFrameworkCore;

namespace GarageOS.Tests.Integration.Hardening;

/// <summary>
/// Final decisions contract role matrices, every role x every action, through HTTP:
/// D1 (deletes and cancels), D2 (job status transitions), D9 (the accountant is view-only:
/// 403 on every mutating endpoint, reads intact) and D10 (per-action part transitions).
/// A mechanic is always ASSIGNED to the job here, so a 403 proves the role rule -- the
/// non-assigned 404 is covered by <see cref="MechanicScopingApiTests"/>.
/// </summary>
[Collection("Integration")]
public class FinalDecisionsRoleMatrixApiTests(IntegrationTestFixture fixture)
{
    private static readonly string[] AllRoles = ["owner", "manager", "advisor", "mechanic", "accountant"];

    private static bool Allowed(string role, string allowedCsv) => allowedCsv.Split(',').Contains(role);

    // ---- D1: customer and vehicle soft-delete are owner-only ---------------------------

    [Theory]
    [InlineData("owner", true)]
    [InlineData("manager", false)]
    [InlineData("advisor", false)]
    [InlineData("mechanic", false)]
    [InlineData("accountant", false)]
    public async Task D1_CustomerSoftDelete_IsOwnerOnly(string role, bool allowed)
    {
        var h = await GarageHarness.CreateAsync(fixture);
        var customer = await h.SeedCustomerAsync();

        var response = await h.SendAsync(role, HttpMethod.Delete, $"/api/v1/customers/{customer.Id}");

        Assert.Equal(allowed ? HttpStatusCode.OK : HttpStatusCode.Forbidden, response.StatusCode);
        await using var db = h.Db();
        var stored = await db.Customers.IgnoreQueryFilters().SingleAsync(c => c.Id == customer.Id);
        Assert.Equal(allowed, stored.DeletedAt is not null);
    }

    [Theory]
    [InlineData("owner", true)]
    [InlineData("manager", false)]
    [InlineData("advisor", false)]
    [InlineData("mechanic", false)]
    [InlineData("accountant", false)]
    public async Task D1_VehicleSoftDelete_IsOwnerOnly(string role, bool allowed)
    {
        var h = await GarageHarness.CreateAsync(fixture);
        var customer = await h.SeedCustomerAsync();
        var vehicle = await h.SeedVehicleAsync(customer.Id);

        var response = await h.SendAsync(role, HttpMethod.Delete, $"/api/v1/vehicles/{vehicle.Id}");

        Assert.Equal(allowed ? HttpStatusCode.OK : HttpStatusCode.Forbidden, response.StatusCode);
        await using var db = h.Db();
        var stored = await db.Vehicles.IgnoreQueryFilters().SingleAsync(v => v.Id == vehicle.Id);
        Assert.Equal(allowed, stored.DeletedAt is not null);
    }

    // D1: job -> cancelled is owner + manager; job -> deleted is owner only.
    [Theory]
    [InlineData(JobStatuses.Cancelled, "owner,manager")]
    [InlineData(JobStatuses.Deleted, "owner")]
    public async Task D1_JobCancelAndDelete_RoleMatrix(string target, string allowedCsv)
    {
        foreach (var role in AllRoles)
        {
            var h = await GarageHarness.CreateAsync(fixture);
            var job = await h.SeedJobAsync(JobStatuses.CheckedIn);
            await h.AssignPrimaryMechanicAsync(job.Id);

            var response = await h.SendAsync(role, HttpMethod.Post, $"/api/v1/jobs/{job.Id}/status-transitions",
                new TransitionJobStatusRequest(target, "Customer withdrew"));

            var allowed = Allowed(role, allowedCsv);
            Assert.True((allowed ? HttpStatusCode.OK : HttpStatusCode.Forbidden) == response.StatusCode,
                $"{role} -> {target}: {response.StatusCode}");
            await using var db = h.Db();
            var stored = await db.Jobs.IgnoreQueryFilters().SingleAsync(j => j.Id == job.Id);
            Assert.Equal(allowed ? target : JobStatuses.CheckedIn, stored.Status);
        }
    }

    // ---- D2: job status transitions -------------------------------------------------------

    // from, to, roles allowed (mechanic always assigned).
    public static TheoryData<string, string, string> D2Transitions => new()
    {
        // Dispatch: owner, manager, advisor.
        { JobStatuses.CheckedIn, JobStatuses.EstimatePending, "owner,manager,advisor" },
        { JobStatuses.EstimatePending, JobStatuses.AwaitingApproval, "owner,manager,advisor" },
        // Work stages: owner, manager, assigned mechanic (advisor removed).
        { JobStatuses.Approved, JobStatuses.InProgress, "owner,manager,mechanic" },
        { JobStatuses.InProgress, JobStatuses.Completed, "owner,manager,mechanic" },
        // Close: owner, manager, advisor (accountant removed).
        { JobStatuses.Invoiced, JobStatuses.Closed, "owner,manager,advisor" },
    };

    [Theory, MemberData(nameof(D2Transitions))]
    public async Task D2_JobTransitions_RoleMatrix(string from, string to, string allowedCsv)
    {
        foreach (var role in AllRoles)
        {
            var h = await GarageHarness.CreateAsync(fixture);
            var job = await h.SeedJobAsync(from);
            await h.AssignPrimaryMechanicAsync(job.Id);
            if (to == JobStatuses.Closed)
            {
                var invoice = await ResourceSeedHelpers.SeedInvoiceAsync(fixture, h.GarageId, job.Id);
                await using var seed = h.Db();
                var tracked = await seed.Invoices.SingleAsync(i => i.Id == invoice.Id);
                tracked.Status = "paid";
                tracked.TotalPaid = tracked.Total;
                await seed.SaveChangesAsync();
            }

            var response = await h.SendAsync(role, HttpMethod.Post, $"/api/v1/jobs/{job.Id}/status-transitions",
                new TransitionJobStatusRequest(to, null));

            var allowed = Allowed(role, allowedCsv);
            Assert.True((allowed ? HttpStatusCode.OK : HttpStatusCode.Forbidden) == response.StatusCode,
                $"{role}: {from}->{to} expected {(allowed ? "200" : "403")}, got {(int)response.StatusCode} {await response.Content.ReadAsStringAsync()}");
            await using var db = h.Db();
            Assert.Equal(allowed ? to : from, (await db.Jobs.SingleAsync(j => j.Id == job.Id)).Status);
        }
    }

    // D2: completed -> invoiced is internal only -- the dispatch/billing roles get the 400
    // that points at invoice generation; everyone else is refused by role first.
    [Theory]
    [InlineData("owner", HttpStatusCode.BadRequest)]
    [InlineData("manager", HttpStatusCode.BadRequest)]
    [InlineData("advisor", HttpStatusCode.BadRequest)]
    [InlineData("mechanic", HttpStatusCode.Forbidden)]
    [InlineData("accountant", HttpStatusCode.Forbidden)]
    public async Task D2_ManualCompletedToInvoiced_IsNeverAllowed(string role, HttpStatusCode expected)
    {
        var h = await GarageHarness.CreateAsync(fixture);
        var job = await h.SeedJobAsync(JobStatuses.Completed);
        await h.AssignPrimaryMechanicAsync(job.Id);

        var response = await h.SendAsync(role, HttpMethod.Post, $"/api/v1/jobs/{job.Id}/status-transitions",
            new TransitionJobStatusRequest(JobStatuses.Invoiced, null));

        Assert.Equal(expected, response.StatusCode);
        await using var db = h.Db();
        Assert.Equal(JobStatuses.Completed, (await db.Jobs.SingleAsync(j => j.Id == job.Id)).Status);
    }

    // D2: the task-start auto-advance (approved -> in_progress) uses the same role set -- an
    // assigned mechanic starting their task advances the job.
    [Fact]
    public async Task D2_AssignedMechanicStartingTheirTask_AutoAdvancesAnApprovedJob()
    {
        var h = await GarageHarness.CreateAsync(fixture);
        var job = await h.SeedJobAsync(JobStatuses.Approved);
        var mechanicId = await h.UserIdAsync("mechanic");
        var task = await ResourceSeedHelpers.SeedRepairTaskAsync(fixture, h.GarageId, job.Id, mechanicId);

        var response = await h.SendAsync("mechanic", HttpMethod.Post, $"/api/v1/repair-tasks/{task.Id}/status-transitions",
            new TransitionRepairTaskStatusRequest("in_progress"));

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        await using var db = h.Db();
        Assert.Equal(JobStatuses.InProgress, (await db.Jobs.SingleAsync(j => j.Id == job.Id)).Status);
    }

    // ---- D9: the accountant is view-only ----------------------------------------------------

    [Fact]
    public async Task D9_Accountant_Gets403_OnEveryMutatingEndpoint_AndNothingChanges()
    {
        var h = await GarageHarness.CreateAsync(fixture);
        var customer = await h.SeedCustomerAsync();
        var vehicle = await h.SeedVehicleAsync(customer.Id);
        var job = await h.SeedJobAsync(JobStatuses.InProgress);
        var estimate = await h.SeedEstimateAsync(job.Id, "draft");
        var pending = await h.SeedEstimateAsync(job.Id, "pending_owner_approval", subtotal: 900m, revision: 2);
        var sent = await h.SeedEstimateAsync(job.Id, "sent", revision: 3);
        var part = await ResourceSeedHelpers.SeedJobPartAsync(fixture, h.GarageId, job.Id);
        var task = await ResourceSeedHelpers.SeedRepairTaskAsync(fixture, h.GarageId, job.Id);
        var invoice = await ResourceSeedHelpers.SeedInvoiceAsync(fixture, h.GarageId, job.Id);
        var completedJob = await h.SeedJobAsync(JobStatuses.Completed);

        var item = new EstimateItemRequest("part", "Pads", null, 1, 5m, 20m, 0);
        var calls = new (HttpMethod Method, string Url, object? Body)[]
        {
            (HttpMethod.Post, "/api/v1/customers", new CreateCustomerRequest("Ann", "Lee", "+961 1", null, null, null, false)),
            (HttpMethod.Put, $"/api/v1/customers/{customer.Id}", new UpdateCustomerRequest("Ann", "Lee", "+961 1", null, null, null, false)),
            (HttpMethod.Delete, $"/api/v1/customers/{customer.Id}", null),
            (HttpMethod.Post, "/api/v1/vehicles", new CreateVehicleRequest(customer.Id, "ACC1", "LB", "Kia", "Rio", null, null, null, null, null, null, null, null, null)),
            (HttpMethod.Put, $"/api/v1/vehicles/{vehicle.Id}", new UpdateVehicleRequest("ACC2", "LB", "Kia", "Rio", null, null, null, null, null, null, null, null, null)),
            (HttpMethod.Delete, $"/api/v1/vehicles/{vehicle.Id}", null),
            (HttpMethod.Post, "/api/v1/jobs", new CreateJobRequest(customer.Id, vehicle.Id, null, null, null, "Noise", null, null, false, "walk_in", false, null, false, null)),
            (HttpMethod.Put, $"/api/v1/jobs/{job.Id}", new UpdateJobIntakeRequest(null, null, 10, "Changed", null, null, false, false, null)),
            (HttpMethod.Post, $"/api/v1/jobs/{job.Id}/status-transitions", new TransitionJobStatusRequest(JobStatuses.Completed, null)),
            (HttpMethod.Post, $"/api/v1/jobs/{job.Id}/status-transitions", new TransitionJobStatusRequest(JobStatuses.Cancelled, "x")),
            (HttpMethod.Post, "/api/v1/estimates", new CreateEstimateRequest(job.Id, "standard", null, new[] { item })),
            (HttpMethod.Put, $"/api/v1/estimates/{estimate.Id}/items", new ReplaceEstimateItemsRequest(new[] { item })),
            (HttpMethod.Post, $"/api/v1/estimates/{estimate.Id}/discount", new ApplyDiscountRequest(5m)),
            (HttpMethod.Post, $"/api/v1/estimates/{estimate.Id}/submit", null),
            (HttpMethod.Post, $"/api/v1/estimates/{pending.Id}/clear-owner-approval", null),
            (HttpMethod.Post, $"/api/v1/estimates/{sent.Id}/customer-approval", new RecordCustomerApprovalRequest("approved", "in_person", "Ann")),
            (HttpMethod.Post, $"/api/v1/estimates/{sent.Id}/revisions", null),
            (HttpMethod.Post, $"/api/v1/jobs/{completedJob.Id}/invoices", null),
            (HttpMethod.Post, $"/api/v1/invoices/{invoice.Id}/void", new VoidInvoiceRequest("x")),
            (HttpMethod.Post, $"/api/v1/invoices/{invoice.Id}/payment-intents", null),
            (HttpMethod.Post, $"/api/v1/invoices/{invoice.Id}/payments", new RecordPaymentRequest(Guid.NewGuid(), 10m, "cash", null, null)),
            (HttpMethod.Post, "/api/v1/parts", new CreateJobPartRequest(job.Id, "Pads", null, null, null, 1, 10m, 20m, "garage")),
            (HttpMethod.Put, $"/api/v1/parts/{part.Id}", new UpdateJobPartRequest("Renamed", null, 1, 10m, 20m)),
            (HttpMethod.Post, $"/api/v1/parts/{part.Id}/status-transitions", new TransitionJobPartStatusRequest("searching", null, null)),
            (HttpMethod.Post, "/api/v1/repair-tasks", new CreateRepairTaskRequest(job.Id, "Fit", null, null, false, null, null, 0)),
            (HttpMethod.Put, $"/api/v1/repair-tasks/{task.Id}", new UpdateRepairTaskRequest("Renamed", null, null, false, null, null, 0)),
            (HttpMethod.Post, $"/api/v1/repair-tasks/{task.Id}/status-transitions", new TransitionRepairTaskStatusRequest("in_progress")),
        };

        foreach (var (method, url, body) in calls)
        {
            var response = await h.SendAsync("accountant", method, url, body);
            Assert.True(response.StatusCode == HttpStatusCode.Forbidden,
                $"accountant {method} {url} -> {(int)response.StatusCode} (expected 403)");
        }

        await using var db = h.Db();
        Assert.Equal(3, await db.Customers.CountAsync()); // the seeded one + one per seeded job; none created
        Assert.Equal("Seed", (await db.Customers.SingleAsync(c => c.Id == customer.Id)).FirstName);
        Assert.Null((await db.Customers.SingleAsync(c => c.Id == customer.Id)).DeletedAt);
        Assert.Null((await db.Vehicles.SingleAsync(v => v.Id == vehicle.Id)).DeletedAt);
        Assert.Equal(2, await db.Jobs.CountAsync());
        Assert.Equal(vehicle.PlateNumber, (await db.Vehicles.SingleAsync(v => v.Id == vehicle.Id)).PlateNumber);
        Assert.Equal(JobStatuses.InProgress, (await db.Jobs.SingleAsync(j => j.Id == job.Id)).Status);
        Assert.Equal(3, await db.Estimates.CountAsync());
        Assert.Equal("pending_owner_approval", (await db.Estimates.SingleAsync(e => e.Id == pending.Id)).Status);
        Assert.Equal("sent", (await db.Estimates.SingleAsync(e => e.Id == sent.Id)).Status);
        Assert.Equal("needed", (await db.JobParts.SingleAsync()).Status);
        Assert.Equal("pending", (await db.RepairTasks.SingleAsync()).Status);
        Assert.Equal(1, await db.Invoices.CountAsync());
        Assert.Equal(0, await db.Payments.CountAsync());
    }

    [Fact]
    public async Task D9_Accountant_KeepsReadAccess_IncludingEstimateAndPartCost()
    {
        var h = await GarageHarness.CreateAsync(fixture);
        var job = await h.SeedJobAsync(JobStatuses.InProgress);
        var estimate = await h.SeedEstimateAsync(job.Id, "draft");
        var part = await ResourceSeedHelpers.SeedJobPartAsync(fixture, h.GarageId, job.Id);
        var task = await ResourceSeedHelpers.SeedRepairTaskAsync(fixture, h.GarageId, job.Id);
        var invoice = await ResourceSeedHelpers.SeedInvoiceAsync(fixture, h.GarageId, job.Id);

        foreach (var url in new[]
        {
            "/api/v1/customers", $"/api/v1/customers/{job.CustomerId}", $"/api/v1/customers/{job.CustomerId}/vehicles",
            $"/api/v1/vehicles/{job.VehicleId}", $"/api/v1/jobs/{job.Id}", $"/api/v1/jobs/{job.Id}/history",
            "/api/v1/jobs/floor-board", $"/api/v1/estimates/{estimate.Id}", $"/api/v1/jobs/{job.Id}/estimates",
            $"/api/v1/parts/{part.Id}", $"/api/v1/jobs/{job.Id}/parts", $"/api/v1/repair-tasks/{task.Id}",
            $"/api/v1/jobs/{job.Id}/repair-tasks", "/api/v1/invoices", $"/api/v1/invoices/{invoice.Id}",
            $"/api/v1/jobs/{job.Id}/invoices", "/api/v1/garage/profile", "/api/v1/users/mechanics",
        })
        {
            var response = await h.SendAsync("accountant", HttpMethod.Get, url);
            Assert.True(response.StatusCode == HttpStatusCode.OK, $"accountant GET {url} -> {response.StatusCode}");
        }

        var partJson = await (await h.SendAsync("accountant", HttpMethod.Get, $"/api/v1/parts/{part.Id}")).Content.ReadAsStringAsync();
        Assert.Contains("\"unitCost\":10", partJson);
    }

    // ---- D10: per-action part transitions through HTTP ---------------------------------------

    public static TheoryData<string, string, string> D10Transitions => new()
    {
        { JobPartStatuses.Needed, JobPartStatuses.Searching, "owner,manager,advisor" },
        { JobPartStatuses.Searching, JobPartStatuses.Ordered, "owner,manager,advisor" },
        { JobPartStatuses.Ordered, JobPartStatuses.Arrived, "owner,manager,advisor" },
        { JobPartStatuses.Arrived, JobPartStatuses.Installed, "owner,manager,mechanic" },
        { JobPartStatuses.Arrived, JobPartStatuses.IssueDamaged, "owner,manager,advisor,mechanic" },
        { JobPartStatuses.Ordered, JobPartStatuses.IssueWrongPart, "owner,manager,advisor,mechanic" },
        { JobPartStatuses.Arrived, JobPartStatuses.Returned, "owner,manager" },
        { JobPartStatuses.IssueWrongPart, JobPartStatuses.Searching, "owner,manager" },
    };

    [Theory, MemberData(nameof(D10Transitions))]
    public async Task D10_PartTransitions_RoleMatrix(string from, string to, string allowedCsv)
    {
        var h = await GarageHarness.CreateAsync(fixture);
        var job = await h.SeedJobAsync(JobStatuses.InProgress);
        await h.AssignPrimaryMechanicAsync(job.Id);

        foreach (var role in AllRoles)
        {
            var part = await ResourceSeedHelpers.SeedJobPartAsync(fixture, h.GarageId, job.Id, from);

            var response = await h.SendAsync(role, HttpMethod.Post, $"/api/v1/parts/{part.Id}/status-transitions",
                new TransitionJobPartStatusRequest(to, "Wrong size", "Box damaged"));

            var allowed = Allowed(role, allowedCsv);
            Assert.True((allowed ? HttpStatusCode.OK : HttpStatusCode.Forbidden) == response.StatusCode,
                $"{role}: {from}->{to} expected {(allowed ? "200" : "403")}, got {(int)response.StatusCode}");
            await using var db = h.Db();
            Assert.Equal(allowed ? to : from, (await db.JobParts.SingleAsync(p => p.Id == part.Id)).Status);
        }
    }

    // D10 "add part / edit part fields": owner, manager, advisor (unchanged).
    [Theory]
    [InlineData("owner", true)]
    [InlineData("manager", true)]
    [InlineData("advisor", true)]
    [InlineData("mechanic", false)]
    [InlineData("accountant", false)]
    public async Task D10_AddAndEditPart_RoleMatrix(string role, bool allowed)
    {
        var h = await GarageHarness.CreateAsync(fixture);
        var job = await h.SeedJobAsync(JobStatuses.InProgress);
        await h.AssignPrimaryMechanicAsync(job.Id);
        var existing = await ResourceSeedHelpers.SeedJobPartAsync(fixture, h.GarageId, job.Id);

        var create = await h.SendAsync(role, HttpMethod.Post, "/api/v1/parts",
            new CreateJobPartRequest(job.Id, "Filter", null, null, null, 1, 3m, 9m, "garage"));
        var edit = await h.SendAsync(role, HttpMethod.Put, $"/api/v1/parts/{existing.Id}",
            new UpdateJobPartRequest("Renamed", null, 1, 10m, 20m));

        Assert.Equal(allowed ? HttpStatusCode.Created : HttpStatusCode.Forbidden, create.StatusCode);
        Assert.Equal(allowed ? HttpStatusCode.OK : HttpStatusCode.Forbidden, edit.StatusCode);
        await using var db = h.Db();
        Assert.Equal(allowed ? 2 : 1, await db.JobParts.CountAsync());
        Assert.Equal(allowed ? "Renamed" : "Seed job part", (await db.JobParts.SingleAsync(p => p.Id == existing.Id)).Name);
    }
}
