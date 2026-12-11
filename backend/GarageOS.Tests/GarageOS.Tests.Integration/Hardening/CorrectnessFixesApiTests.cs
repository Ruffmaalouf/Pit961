using System.Net;
using System.Net.Http.Json;
using GarageOS.Api.Contracts;
using GarageOS.Domain.Common;
using GarageOS.Tests.Integration.TestSupport;
using Microsoft.EntityFrameworkCore;

namespace GarageOS.Tests.Integration.Hardening;

/// <summary>Small correctness fixes: Estimate.SentAt, revision CreatedBy, literal LIKE
/// search, JobPart edit activation gate, cancel/delete reason persistence.</summary>
[Collection("Integration")]
public class CorrectnessFixesApiTests(IntegrationTestFixture fixture)
{
    // ---- Estimate.SentAt ---------------------------------------------------------------

    [Fact]
    public async Task Submit_BelowThreshold_SetsSentAt()
    {
        var h = await GarageHarness.CreateAsync(fixture);
        var job = await h.SeedJobAsync();
        var estimate = await h.SeedEstimateAsync(job.Id, "draft", subtotal: 100m);
        var before = DateTimeOffset.UtcNow.AddSeconds(-5);

        var response = await h.SendAsync("advisor", HttpMethod.Post, $"/api/v1/estimates/{estimate.Id}/submit");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var dto = await response.Content.ReadFromJsonAsync<EstimateDto>();
        Assert.Equal("sent", dto!.Status);
        Assert.NotNull(dto.SentAt);
        Assert.True(dto.SentAt >= before);
        await using var db = h.Db();
        Assert.NotNull((await db.Estimates.SingleAsync()).SentAt);
    }

    [Fact]
    public async Task Submit_AboveThreshold_LeavesSentAtNull_UntilOwnerClears_ThenSetsIt()
    {
        var h = await GarageHarness.CreateAsync(fixture);
        var job = await h.SeedJobAsync();
        var estimate = await h.SeedEstimateAsync(job.Id, "draft", subtotal: 800m);

        var submitted = await h.SendAsync("advisor", HttpMethod.Post, $"/api/v1/estimates/{estimate.Id}/submit");
        var pending = await submitted.Content.ReadFromJsonAsync<EstimateDto>();
        Assert.Equal("pending_owner_approval", pending!.Status);
        Assert.Null(pending.SentAt); // not sent to the customer yet

        var cleared = await h.SendAsync("owner", HttpMethod.Post, $"/api/v1/estimates/{estimate.Id}/clear-owner-approval");
        var sent = await cleared.Content.ReadFromJsonAsync<EstimateDto>();
        Assert.Equal("sent", sent!.Status);
        Assert.NotNull(sent.SentAt);
    }

    // ---- revision CreatedBy ------------------------------------------------------------

    [Fact]
    public async Task CreateRevision_RecordsCurrentUserAsCreator_NotTheParentsAuthor()
    {
        var h = await GarageHarness.CreateAsync(fixture);
        var job = await h.SeedJobAsync();
        var ownerId = await h.UserIdAsync("owner");
        var advisorId = await h.UserIdAsync("advisor");
        var parent = await h.SeedEstimateAsync(job.Id, "sent", createdBy: ownerId);

        var response = await h.SendAsync("advisor", HttpMethod.Post, $"/api/v1/estimates/{parent.Id}/revisions");

        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        var revision = await response.Content.ReadFromJsonAsync<EstimateDto>();
        await using var db = h.Db();
        Assert.Equal(advisorId, (await db.Estimates.SingleAsync(e => e.Id == revision!.Id)).CreatedBy);
        Assert.Equal(ownerId, (await db.Estimates.SingleAsync(e => e.Id == parent.Id)).CreatedBy);
    }

    // ---- customer search ---------------------------------------------------------------

    [Fact]
    public async Task CustomerSearch_PercentUnderscoreAndBackslash_MatchLiterally()
    {
        var h = await GarageHarness.CreateAsync(fixture);
        await using (var db = h.Db())
        {
            db.Customers.AddRange(
                new GarageOS.Domain.Entities.Customer { GarageId = h.GarageId, FirstName = "Plain", Phone = "111" },
                new GarageOS.Domain.Entities.Customer { GarageId = h.GarageId, FirstName = "Fifty%Off", Phone = "222" },
                new GarageOS.Domain.Entities.Customer { GarageId = h.GarageId, FirstName = "Under_score", Phone = "333" },
                new GarageOS.Domain.Entities.Customer { GarageId = h.GarageId, FirstName = "Back\\slash", Phone = "444" },
                new GarageOS.Domain.Entities.Customer { GarageId = h.GarageId, FirstName = "UnderXscore", Phone = "555" });
            await db.SaveChangesAsync();
        }

        async Task<List<string>> Search(string term)
        {
            var response = await h.SendAsync("owner", HttpMethod.Get, $"/api/v1/customers?search={Uri.EscapeDataString(term)}");
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            var list = await response.Content.ReadFromJsonAsync<CustomerListResponse>();
            return list!.Items.Select(i => i.FirstName).OrderBy(x => x).ToList();
        }

        Assert.Equal(["Fifty%Off"], await Search("%"));
        Assert.Equal(["Under_score"], await Search("_"));
        Assert.Equal(["Under_score"], await Search("er_sc"));
        Assert.Equal(["Back\\slash"], await Search("\\"));
        Assert.Equal(["Fifty%Off"], await Search("y%o"));
        // ordinary search still works, case-insensitively
        Assert.Equal(["Plain"], await Search("plAIN"));
    }

    // ---- JobPart edit gate -------------------------------------------------------------

    [Theory]
    [InlineData(JobStatuses.CheckedIn)]
    [InlineData(JobStatuses.AwaitingApproval)]
    [InlineData(JobStatuses.Cancelled)]
    public async Task JobPartUpdate_JobNotActivated_Is409_NothingChanged(string jobStatus)
    {
        var h = await GarageHarness.CreateAsync(fixture);
        var job = await h.SeedJobAsync(jobStatus);
        var part = await ResourceSeedHelpers.SeedJobPartAsync(fixture, h.GarageId, job.Id);

        var response = await h.SendAsync("advisor", HttpMethod.Put, $"/api/v1/parts/{part.Id}",
            new UpdateJobPartRequest("Renamed", null, 3, 1m, 2m));

        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode); // same outcome as create/transition
        await using var db = h.Db();
        Assert.Equal("Seed job part", (await db.JobParts.SingleAsync()).Name);
    }

    [Fact]
    public async Task JobPartUpdate_ActivatedJob_StillWorks()
    {
        var h = await GarageHarness.CreateAsync(fixture);
        var job = await h.SeedJobAsync(JobStatuses.InProgress);
        var part = await ResourceSeedHelpers.SeedJobPartAsync(fixture, h.GarageId, job.Id);

        var response = await h.SendAsync("advisor", HttpMethod.Put, $"/api/v1/parts/{part.Id}",
            new UpdateJobPartRequest("Renamed", null, 3, 1m, 2m));

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    // ---- cancel / delete reason --------------------------------------------------------

    [Theory]
    [InlineData(JobStatuses.Cancelled)]
    [InlineData(JobStatuses.Deleted)]
    public async Task CancelOrDelete_PersistsSuppliedReason_OnJobAndHistoryEntry(string target)
    {
        var h = await GarageHarness.CreateAsync(fixture);
        var job = await h.SeedJobAsync();
        // D1: cancel is owner+manager, delete is owner-only -- the owner can do both.
        var role = target == JobStatuses.Deleted ? "owner" : "manager";

        var response = await h.SendAsync(role, HttpMethod.Post, $"/api/v1/jobs/{job.Id}/status-transitions",
            new TransitionJobStatusRequest(target, "  Customer changed their mind  "));

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        await using var db = h.Db();
        var stored = await db.Jobs.IgnoreQueryFilters().SingleAsync(j => j.Id == job.Id);
        if (target == JobStatuses.Cancelled)
        {
            Assert.Equal("Customer changed their mind", stored.CancellationReason);
        }
        else
        {
            Assert.Equal("Customer changed their mind", stored.DeletionReason);
        }

        var history = await db.JobHistory.SingleAsync(x => x.JobId == job.Id);
        using var detail = System.Text.Json.JsonDocument.Parse(history.Detail!);
        Assert.Equal("Customer changed their mind", detail.RootElement.GetProperty("reason").GetString());
    }

    [Fact]
    public async Task Cancel_WithoutReason_IsRefused_ServerSide()
    {
        var h = await GarageHarness.CreateAsync(fixture);
        var job = await h.SeedJobAsync();

        var response = await h.SendAsync("manager", HttpMethod.Post, $"/api/v1/jobs/{job.Id}/status-transitions",
            new TransitionJobStatusRequest(JobStatuses.Cancelled, null));

        // Decision D1: the reason is required by the server, not only by the UI.
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Contains("A reason is required to cancel or delete a job.", await response.Content.ReadAsStringAsync());
        await using var db = h.Db();
        Assert.NotEqual(JobStatuses.Cancelled, (await db.Jobs.SingleAsync()).Status);
    }
}
