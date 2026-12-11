using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using GarageOS.Api.Contracts;
using GarageOS.Domain.Common;
using GarageOS.Tests.Integration.TestSupport;
using Microsoft.EntityFrameworkCore;

namespace GarageOS.Tests.Integration.RepairTasks;

/// <summary>
/// Fix round (QA M3): repair tasks / job parts are coupled to the job status --
/// starting a task auto-advances an approved job to in_progress (one transaction, history
/// entry by the acting user), a job with open tasks cannot be completed, invoiced/closed
/// jobs freeze their tasks and parts (except returning a part), completed/cancelled tasks
/// cannot be edited, plus the new text-length / SuppliedBy validation.
/// </summary>
[Collection("Integration")]
public class WorkItemJobCouplingApiTests(IntegrationTestFixture fixture)
{
    private static async Task<string?> ErrorAsync(HttpResponseMessage response)
    {
        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        return doc.RootElement.TryGetProperty("error", out var e) ? e.GetString() : null;
    }

    private static UpdateRepairTaskRequest TaskEdit(string name = "Renamed") => new(name, null, null, false, null, null, 0);

    [Fact]
    public async Task StartingATask_OnAnApprovedJob_AdvancesTheJobToInProgress_WithAHistoryEntryByTheActor()
    {
        var h = await GarageHarness.CreateAsync(fixture);
        var job = await h.SeedJobAsync(JobStatuses.Approved);
        var mechanicId = await h.UserIdAsync("mechanic");
        var task = await ResourceSeedHelpers.SeedRepairTaskAsync(fixture, h.GarageId, job.Id, mechanicId);

        var response = await h.SendAsync("mechanic", HttpMethod.Post, $"/api/v1/repair-tasks/{task.Id}/status-transitions",
            new TransitionRepairTaskStatusRequest(RepairTaskStatuses.InProgress));

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        await using var db = h.Db();
        Assert.Equal(JobStatuses.InProgress, (await db.Jobs.SingleAsync()).Status);
        Assert.Equal(RepairTaskStatuses.InProgress, (await db.RepairTasks.SingleAsync()).Status);
        var entry = Assert.Single(await db.JobHistory.Where(e => e.JobId == job.Id).ToListAsync());
        Assert.Equal(mechanicId, entry.ActorId);
        Assert.Equal("mechanic", entry.ActorRole);
        Assert.Contains("approved to in_progress", entry.Summary.Replace(" ", " "));
        Assert.Contains("Seed repair task", entry.Detail);
    }

    [Fact]
    public async Task StartingASecondTask_OnAnInProgressJob_WritesNoFurtherJobHistory()
    {
        var h = await GarageHarness.CreateAsync(fixture);
        var job = await h.SeedJobAsync(JobStatuses.InProgress);
        var task = await ResourceSeedHelpers.SeedRepairTaskAsync(fixture, h.GarageId, job.Id);

        var response = await h.SendAsync("owner", HttpMethod.Post, $"/api/v1/repair-tasks/{task.Id}/status-transitions",
            new TransitionRepairTaskStatusRequest(RepairTaskStatuses.InProgress));

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        await using var db = h.Db();
        Assert.Equal(0, await db.JobHistory.CountAsync(e => e.JobId == job.Id));
    }

    [Theory]
    [InlineData(RepairTaskStatuses.Pending)]
    [InlineData(RepairTaskStatuses.InProgress)]
    [InlineData(RepairTaskStatuses.Paused)]
    public async Task CompletingAJob_WithAnOpenTask_Is400_JobUnchanged(string openStatus)
    {
        var h = await GarageHarness.CreateAsync(fixture);
        var job = await h.SeedJobAsync(JobStatuses.InProgress);
        await ResourceSeedHelpers.SeedRepairTaskAsync(fixture, h.GarageId, job.Id, status: openStatus);

        var response = await h.SendAsync("owner", HttpMethod.Post, $"/api/v1/jobs/{job.Id}/status-transitions",
            new TransitionJobStatusRequest(JobStatuses.Completed, null));

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal("Finish or cancel the open repair tasks before completing the job.", await ProblemAssert.TitleAsync(response));
        await using var db = h.Db();
        Assert.Equal(JobStatuses.InProgress, (await db.Jobs.SingleAsync()).Status);
    }

    [Fact]
    public async Task CompletingAJob_WhoseTasksAreAllCompletedOrCancelled_Succeeds()
    {
        var h = await GarageHarness.CreateAsync(fixture);
        var job = await h.SeedJobAsync(JobStatuses.InProgress);
        await ResourceSeedHelpers.SeedRepairTaskAsync(fixture, h.GarageId, job.Id, status: RepairTaskStatuses.Completed);
        await ResourceSeedHelpers.SeedRepairTaskAsync(fixture, h.GarageId, job.Id, status: RepairTaskStatuses.Cancelled);

        var response = await h.SendAsync("owner", HttpMethod.Post, $"/api/v1/jobs/{job.Id}/status-transitions",
            new TransitionJobStatusRequest(JobStatuses.Completed, null));

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    [Theory]
    [InlineData(JobStatuses.Invoiced)]
    [InlineData(JobStatuses.Closed)]
    public async Task OnAnInvoicedOrClosedJob_TaskCreateEditAndTransition_Are409(string jobStatus)
    {
        var h = await GarageHarness.CreateAsync(fixture);
        var job = await h.SeedJobAsync(jobStatus);
        var task = await ResourceSeedHelpers.SeedRepairTaskAsync(fixture, h.GarageId, job.Id, status: RepairTaskStatuses.InProgress);

        var create = await h.SendAsync("owner", HttpMethod.Post, "/api/v1/repair-tasks",
            new CreateRepairTaskRequest(job.Id, "Late task", null, null, false, null, null, 0));
        var edit = await h.SendAsync("owner", HttpMethod.Put, $"/api/v1/repair-tasks/{task.Id}", TaskEdit());
        var move = await h.SendAsync("owner", HttpMethod.Post, $"/api/v1/repair-tasks/{task.Id}/status-transitions",
            new TransitionRepairTaskStatusRequest(RepairTaskStatuses.Completed));

        const string message = "This job has been invoiced, so its tasks and parts can no longer be changed.";
        foreach (var r in new[] { create, edit, move })
        {
            Assert.Equal(HttpStatusCode.Conflict, r.StatusCode);
            Assert.Equal(message, await ErrorAsync(r));
        }
        await using var db = h.Db();
        var stored = await db.RepairTasks.SingleAsync();
        Assert.Equal(RepairTaskStatuses.InProgress, stored.Status);
        Assert.Equal("Seed repair task", stored.Name);
    }

    [Theory]
    [InlineData(JobStatuses.Invoiced)]
    [InlineData(JobStatuses.Closed)]
    public async Task OnAnInvoicedOrClosedJob_PartCreateEditAndOrdinaryTransition_Are409_ButReturnIsAllowed(string jobStatus)
    {
        var h = await GarageHarness.CreateAsync(fixture);
        var job = await h.SeedJobAsync(jobStatus);
        var part = await ResourceSeedHelpers.SeedJobPartAsync(fixture, h.GarageId, job.Id, JobPartStatuses.Installed);

        var create = await h.SendAsync("owner", HttpMethod.Post, "/api/v1/parts",
            new CreateJobPartRequest(job.Id, "Filter", null, null, null, 1, 5m, 10m, "garage"));
        var edit = await h.SendAsync("owner", HttpMethod.Put, $"/api/v1/parts/{part.Id}",
            new UpdateJobPartRequest("Renamed", null, 1, 10m, 20m));
        var giveBack = await h.SendAsync("manager", HttpMethod.Post, $"/api/v1/parts/{part.Id}/status-transitions",
            new TransitionJobPartStatusRequest(JobPartStatuses.Returned, "Customer declined", null));

        Assert.Equal(HttpStatusCode.Conflict, create.StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, edit.StatusCode);
        Assert.Equal("This job has been invoiced, so its tasks and parts can no longer be changed.", await ErrorAsync(edit));
        Assert.Equal(HttpStatusCode.OK, giveBack.StatusCode);
        await using var db = h.Db();
        var stored = await db.JobParts.SingleAsync();
        Assert.Equal(JobPartStatuses.Returned, stored.Status);
        Assert.Equal("Seed job part", stored.Name);
    }

    [Theory]
    [InlineData(RepairTaskStatuses.Completed)]
    [InlineData(RepairTaskStatuses.Cancelled)]
    public async Task EditingACompletedOrCancelledTask_Is409(string taskStatus)
    {
        var h = await GarageHarness.CreateAsync(fixture);
        var job = await h.SeedJobAsync(JobStatuses.InProgress);
        var task = await ResourceSeedHelpers.SeedRepairTaskAsync(fixture, h.GarageId, job.Id, status: taskStatus);

        var response = await h.SendAsync("manager", HttpMethod.Put, $"/api/v1/repair-tasks/{task.Id}", TaskEdit());

        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        Assert.Equal("A completed or cancelled task can no longer be edited.", await ErrorAsync(response));
    }

    [Fact]
    public async Task OverlongTaskAndPartText_AndAnUnknownSuppliedBy_Are400WithAClearTitle()
    {
        var h = await GarageHarness.CreateAsync(fixture);
        var job = await h.SeedJobAsync(JobStatuses.InProgress);

        var task = await h.SendAsync("owner", HttpMethod.Post, "/api/v1/repair-tasks",
            new CreateRepairTaskRequest(job.Id, new string('t', 201), null, null, false, null, null, 0));
        var partName = await h.SendAsync("owner", HttpMethod.Post, "/api/v1/parts",
            new CreateJobPartRequest(job.Id, new string('p', 201), null, null, null, 1, 5m, 10m, "garage"));
        var partNumber = await h.SendAsync("owner", HttpMethod.Post, "/api/v1/parts",
            new CreateJobPartRequest(job.Id, "Filter", new string('n', 101), null, null, 1, 5m, 10m, "garage"));
        var supplier = await h.SendAsync("owner", HttpMethod.Post, "/api/v1/parts",
            new CreateJobPartRequest(job.Id, "Filter", null, null, new string('s', 201), 1, 5m, 10m, "garage"));
        var suppliedBy = await h.SendAsync("owner", HttpMethod.Post, "/api/v1/parts",
            new CreateJobPartRequest(job.Id, "Filter", null, null, null, 1, 5m, 10m, "vendor"));

        Assert.Equal("Task name must be 200 characters or fewer.", await ProblemAssert.TitleAsync(task));
        Assert.Equal("Part name must be 200 characters or fewer.", await ProblemAssert.TitleAsync(partName));
        Assert.Equal("Part number must be 100 characters or fewer.", await ProblemAssert.TitleAsync(partNumber));
        Assert.Equal("Supplier name must be 200 characters or fewer.", await ProblemAssert.TitleAsync(supplier));
        Assert.Equal("Supplied by must be one of: garage, customer.", await ProblemAssert.TitleAsync(suppliedBy));
        foreach (var r in new[] { task, partName, partNumber, supplier, suppliedBy })
        {
            Assert.Equal(HttpStatusCode.BadRequest, r.StatusCode);
        }
        await using var db = h.Db();
        Assert.Equal(0, await db.RepairTasks.CountAsync());
        Assert.Equal(0, await db.JobParts.CountAsync());
    }
}
