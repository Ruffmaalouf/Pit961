using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using GarageOS.Api.Contracts;
using GarageOS.Application.Abstractions;
using GarageOS.Domain.Common;
using GarageOS.Tests.Integration.TestSupport;
using Microsoft.EntityFrameworkCore;

namespace GarageOS.Tests.Integration.Concurrency;

/// <summary>
/// HTTP-level proof that a concurrency conflict surfaces as a clean 409 (never a 500). Two real
/// requests go through the full pipeline (controller -> service -> real repository -> real
/// PostgreSQL xmin / compare-and-swap). The only test-side intervention is a
/// <see cref="RaceBarrier"/> placed immediately before the repository's write method, which
/// forces BOTH requests to complete their service-level validation against the same pre-race
/// state before either may write -- so exactly one wins and the other deterministically hits
/// the real guard.
/// </summary>
[Collection("Integration")]
public class HttpConcurrencyConflictTests(IntegrationTestFixture fixture)
{
    private static async Task<HttpResponseMessage> SendAsync(
        HttpClient client, string token, HttpMethod method, string url, object? body = null)
    {
        var request = new HttpRequestMessage(method, url);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        if (body is not null)
        {
            request.Content = JsonContent.Create(body);
        }
        var response = await client.SendAsync(request);
        await response.Content.LoadIntoBufferAsync();
        return response;
    }

    private static async Task<HttpStatusCode[]> RaceAsync(
        HttpClient client, string token, HttpMethod method, string url, object? body, int count = 2)
    {
        var responses = await Task.WhenAll(Enumerable.Range(0, count).Select(_ => SendAsync(client, token, method, url, body)));
        return responses.Select(r => r.StatusCode).ToArray();
    }

    private static void AssertOneWinnerRestConflict(HttpStatusCode[] statuses, HttpStatusCode winner)
    {
        Assert.DoesNotContain(HttpStatusCode.InternalServerError, statuses);
        Assert.Equal(1, statuses.Count(s => s == winner));
        Assert.Equal(statuses.Length - 1, statuses.Count(s => s == HttpStatusCode.Conflict));
    }

    [Fact]
    public async Task JobStatusTransition_TwoParallelIdenticalRequests_OneSucceeds_OtherGets409()
    {
        var h = await GarageHarness.CreateAsync(fixture);
        var job = await h.SeedJobAsync(JobStatuses.CheckedIn);
        var token = await h.TokenAsync("owner");
        using var racingHost = fixture.WithBarrier<IJobMutationRepository>(
            nameof(IJobMutationRepository.TransitionStatusAsync), new RaceBarrier(2));
        using var client = racingHost.CreateClient();

        var statuses = await RaceAsync(client, token, HttpMethod.Post,
            $"/api/v1/jobs/{job.Id}/status-transitions", new TransitionJobStatusRequest(JobStatuses.EstimatePending, null));

        AssertOneWinnerRestConflict(statuses, HttpStatusCode.OK);
        await using var db = h.Db();
        Assert.Equal(JobStatuses.EstimatePending, (await db.Jobs.SingleAsync()).Status);
        Assert.Equal(1, await db.JobHistory.CountAsync()); // only the winner wrote history
    }

    [Fact]
    public async Task JobStatusTransition_TwoParallelConflictingTargets_OneSucceeds_OtherGets409_StateIsTheWinners()
    {
        var h = await GarageHarness.CreateAsync(fixture);
        var job = await h.SeedJobAsync(JobStatuses.CheckedIn);
        var token = await h.TokenAsync("owner");
        using var racingHost = fixture.WithBarrier<IJobMutationRepository>(
            nameof(IJobMutationRepository.TransitionStatusAsync), new RaceBarrier(2));
        using var client = racingHost.CreateClient();

        var responses = await Task.WhenAll(
            SendAsync(client, token, HttpMethod.Post, $"/api/v1/jobs/{job.Id}/status-transitions",
                new TransitionJobStatusRequest(JobStatuses.EstimatePending, null)),
            SendAsync(client, token, HttpMethod.Post, $"/api/v1/jobs/{job.Id}/status-transitions",
                new TransitionJobStatusRequest(JobStatuses.Cancelled, "customer left")));

        AssertOneWinnerRestConflict(responses.Select(r => r.StatusCode).ToArray(), HttpStatusCode.OK);
        var winnerTarget = responses[0].StatusCode == HttpStatusCode.OK ? JobStatuses.EstimatePending : JobStatuses.Cancelled;
        await using var db = h.Db();
        Assert.Equal(winnerTarget, (await db.Jobs.IgnoreQueryFilters().SingleAsync()).Status);
    }

    private static UpdateJobIntakeRequest Intake(string complaint) =>
        new(null, null, 100, complaint, null, null, false, false, null);

    [Fact]
    public async Task JobUpdateIntake_TwoParallelRequests_NeverA500_AndFinalStateIsOneWholePayload()
    {
        // The repository re-reads the row, so the second writer may legitimately apply cleanly
        // after the first (last-write-wins) or hit the xmin guard (409). A 500 is the bug.
        var h = await GarageHarness.CreateAsync(fixture);
        var job = await h.SeedJobAsync(JobStatuses.InProgress);
        var token = await h.TokenAsync("owner");
        using var racingHost = fixture.WithBarrier<IJobMutationRepository>(
            nameof(IJobMutationRepository.UpdateIntakeDetailsAsync), new RaceBarrier(2));
        using var client = racingHost.CreateClient();

        var responses = await Task.WhenAll(
            SendAsync(client, token, HttpMethod.Put, $"/api/v1/jobs/{job.Id}", Intake("complaint A")),
            SendAsync(client, token, HttpMethod.Put, $"/api/v1/jobs/{job.Id}", Intake("complaint B")));

        var statuses = responses.Select(r => r.StatusCode).ToArray();
        Assert.DoesNotContain(HttpStatusCode.InternalServerError, statuses);
        Assert.All(statuses, s => Assert.True(s is HttpStatusCode.OK or HttpStatusCode.Conflict, $"Unexpected status {s}."));
        Assert.Contains(HttpStatusCode.OK, statuses);

        await using var db = h.Db();
        var stored = await db.Jobs.SingleAsync();
        Assert.Contains(stored.CustomerComplaint, new[] { "complaint A", "complaint B" });
        Assert.Equal(JobStatuses.InProgress, stored.Status);
    }

    [Fact]
    public async Task JobUpdateIntake_RacingAStatusTransition_NeverA500_AndStatusIsNeverClobbered()
    {
        var h = await GarageHarness.CreateAsync(fixture);
        var job = await h.SeedJobAsync(JobStatuses.CheckedIn);
        var token = await h.TokenAsync("owner");
        using var client = fixture.CreateClient();

        var responses = await Task.WhenAll(
            SendAsync(client, token, HttpMethod.Put, $"/api/v1/jobs/{job.Id}", Intake("racing edit")),
            SendAsync(client, token, HttpMethod.Post, $"/api/v1/jobs/{job.Id}/status-transitions",
                new TransitionJobStatusRequest(JobStatuses.EstimatePending, null)));

        var statuses = responses.Select(r => r.StatusCode).ToArray();
        Assert.DoesNotContain(HttpStatusCode.InternalServerError, statuses);
        Assert.All(statuses, s => Assert.True(s is HttpStatusCode.OK or HttpStatusCode.Conflict, $"Unexpected status {s}."));

        await using var db = h.Db();
        var stored = await db.Jobs.SingleAsync();
        if (responses[1].StatusCode == HttpStatusCode.OK)
        {
            Assert.Equal(JobStatuses.EstimatePending, stored.Status);
        }
        if (responses[0].StatusCode == HttpStatusCode.OK)
        {
            Assert.Equal("racing edit", stored.CustomerComplaint);
        }
    }

    [Fact]
    public async Task JobUpdateIntake_RepositoryOnSoftDeletedRow_ThrowsConflict_NotInvalidOperation()
    {
        var h = await GarageHarness.CreateAsync(fixture);
        var job = await h.SeedJobAsync(JobStatuses.CheckedIn);
        await using (var db = h.Db())
        {
            var row = await db.Jobs.SingleAsync();
            row.Status = JobStatuses.Deleted;
            row.DeletedAt = DateTimeOffset.UtcNow;
            await db.SaveChangesAsync();
        }

        await using var staleDb = fixture.CreateAppDbContext(new FakeCurrentTenant { GarageId = h.GarageId });
        var repo = new GarageOS.Infrastructure.Data.Jobs.JobMutationRepository(staleDb);
        await Assert.ThrowsAsync<GarageOS.Application.Common.JobConcurrencyConflictException>(() =>
            repo.UpdateIntakeDetailsAsync(job.Id, new GarageOS.Application.Jobs.UpdateJobIntakeFields(
                null, null, 1, "x", null, null, false, false, null)));
    }

    [Theory]
    [InlineData(JobStatuses.Cancelled)]
    [InlineData(JobStatuses.Closed)]
    [InlineData(JobStatuses.Deleted)]
    public async Task JobUpdateIntake_OnCancelledClosedOrDeletedJob_Is409_NothingChanges(string status)
    {
        // Fix round (QA M3): intake details are frozen once a job is closed, cancelled or deleted
        // (was: allowed, status kept). A soft-deleted row (deleted_at set) stays 404 -- see below.
        var h = await GarageHarness.CreateAsync(fixture);
        var job = await h.SeedJobAsync(status);

        var response = await h.SendAsync("owner", HttpMethod.Put, $"/api/v1/jobs/{job.Id}", Intake("late note"));

        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        using (var doc = System.Text.Json.JsonDocument.Parse(await response.Content.ReadAsStringAsync()))
        {
            Assert.Equal("This job is closed and its intake details can no longer be edited.",
                doc.RootElement.GetProperty("error").GetString());
        }
        await using var db = h.Db();
        var stored = await db.Jobs.SingleAsync();
        Assert.NotEqual("late note", stored.CustomerComplaint);
        Assert.Equal(status, stored.Status);
    }

    [Fact]
    public async Task JobUpdateIntake_OnSoftDeletedJob_Returns404()
    {
        var h = await GarageHarness.CreateAsync(fixture);
        var job = await h.SeedJobAsync(JobStatuses.CheckedIn);
        await using (var db = h.Db())
        {
            var row = await db.Jobs.SingleAsync();
            row.Status = JobStatuses.Deleted;
            row.DeletedAt = DateTimeOffset.UtcNow;
            await db.SaveChangesAsync();
        }

        var response = await h.SendAsync("owner", HttpMethod.Put, $"/api/v1/jobs/{job.Id}", Intake("x"));

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
    }

    [Fact]
    public async Task RepairTaskTransition_TwoParallelRequests_OneSucceeds_OtherGets409()
    {
        var h = await GarageHarness.CreateAsync(fixture);
        var job = await h.SeedJobAsync(JobStatuses.InProgress);
        var task = await ResourceSeedHelpers.SeedRepairTaskAsync(fixture, h.GarageId, job.Id);
        var token = await h.TokenAsync("owner");
        using var racingHost = fixture.WithBarrier<IRepairTaskMutationRepository>(
            nameof(IRepairTaskMutationRepository.TransitionStatusAsync), new RaceBarrier(2));
        using var client = racingHost.CreateClient();

        var statuses = await RaceAsync(client, token, HttpMethod.Post,
            $"/api/v1/repair-tasks/{task.Id}/status-transitions", new TransitionRepairTaskStatusRequest("in_progress"));

        AssertOneWinnerRestConflict(statuses, HttpStatusCode.OK);
        await using var db = h.Db();
        Assert.Equal("in_progress", (await db.RepairTasks.SingleAsync()).Status);
    }

    [Fact]
    public async Task JobPartTransition_TwoParallelRequests_OneSucceeds_OtherGets409()
    {
        var h = await GarageHarness.CreateAsync(fixture);
        var job = await h.SeedJobAsync(JobStatuses.InProgress);
        var part = await ResourceSeedHelpers.SeedJobPartAsync(fixture, h.GarageId, job.Id);
        var token = await h.TokenAsync("owner");
        using var racingHost = fixture.WithBarrier<IJobPartMutationRepository>(
            nameof(IJobPartMutationRepository.TransitionStatusAsync), new RaceBarrier(2));
        using var client = racingHost.CreateClient();

        var statuses = await RaceAsync(client, token, HttpMethod.Post,
            $"/api/v1/parts/{part.Id}/status-transitions", new TransitionJobPartStatusRequest("ordered", null, null));

        AssertOneWinnerRestConflict(statuses, HttpStatusCode.OK);
        await using var db = h.Db();
        Assert.Equal("ordered", (await db.JobParts.SingleAsync()).Status);
    }

    private async Task<(GarageHarness H, Guid EstimateId, string Token)> SeedDraftEstimateAsync()
    {
        var h = await GarageHarness.CreateAsync(fixture);
        var job = await h.SeedJobAsync();
        var created = await h.SendAsync("owner", HttpMethod.Post, "/api/v1/estimates",
            new CreateEstimateRequest(job.Id, "standard", null, new[] { new EstimateItemRequest("part", "Pads", null, 1, 0m, 100m, 0) }));
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        var dto = await created.Content.ReadFromJsonAsync<EstimateDto>();
        return (h, dto!.Id, await h.TokenAsync("owner"));
    }

    [Fact]
    public async Task EstimateCreateRevision_TwoParallelRequests_OneSucceeds_OtherGets409_ExactlyOneRevisionTwo()
    {
        var (h, estimateId, token) = await SeedDraftEstimateAsync();
        using var racingHost = fixture.WithBarrier<IEstimateMutationRepository>(
            nameof(IEstimateMutationRepository.CreateRevisionAsync), new RaceBarrier(2));
        using var client = racingHost.CreateClient();

        var statuses = await RaceAsync(client, token, HttpMethod.Post, $"/api/v1/estimates/{estimateId}/revisions", null);

        AssertOneWinnerRestConflict(statuses, HttpStatusCode.Created);
        await using var db = h.Db();
        var estimates = await db.Estimates.ToListAsync();
        Assert.Equal(2, estimates.Count);
        Assert.Single(estimates, e => e.RevisionNumber == 2);
        Assert.Equal("superseded", estimates.Single(e => e.Id == estimateId).Status);
    }

    [Fact]
    public async Task EstimateReplaceItems_TwoParallelRequests_NeverA500_AndFinalStateIsOneWholePayload()
    {
        // ReplaceItems re-reads the row inside the repository, so unlike a stale-state transition
        // the second writer may legitimately apply cleanly after the first (serial last-write-wins)
        // or hit the xmin guard (409). Both are acceptable; a 500, a lost half-write or a merged
        // item list is not.
        var (h, estimateId, token) = await SeedDraftEstimateAsync();
        using var racingHost = fixture.WithBarrier<IEstimateMutationRepository>(
            nameof(IEstimateMutationRepository.ReplaceItemsAsync), new RaceBarrier(2));
        using var client = racingHost.CreateClient();

        var responses = await Task.WhenAll(
            SendAsync(client, token, HttpMethod.Put, $"/api/v1/estimates/{estimateId}/items",
                new ReplaceEstimateItemsRequest(new[] { new EstimateItemRequest("part", "A", null, 1, 0m, 10m, 0) })),
            SendAsync(client, token, HttpMethod.Put, $"/api/v1/estimates/{estimateId}/items",
                new ReplaceEstimateItemsRequest(new[]
                {
                    new EstimateItemRequest("part", "B1", null, 1, 0m, 20m, 0),
                    new EstimateItemRequest("part", "B2", null, 1, 0m, 30m, 1),
                })));

        var statuses = responses.Select(r => r.StatusCode).ToArray();
        Assert.DoesNotContain(HttpStatusCode.InternalServerError, statuses);
        Assert.All(statuses, s => Assert.True(s is HttpStatusCode.OK or HttpStatusCode.Conflict, $"Unexpected status {s}."));
        Assert.Contains(HttpStatusCode.OK, statuses);

        await using var db = h.Db();
        var estimate = await db.Estimates.SingleAsync();
        var descriptions = (await db.EstimateItems.Where(i => i.EstimateId == estimateId).ToListAsync())
            .Select(i => i.Description).OrderBy(d => d).ToArray();
        Assert.True(
            descriptions.SequenceEqual(new[] { "A" }) || descriptions.SequenceEqual(new[] { "B1", "B2" }),
            $"Items were merged or lost: [{string.Join(",", descriptions)}]");
        Assert.Equal(descriptions.SequenceEqual(new[] { "A" }) ? 10m : 50m, estimate.Subtotal); // total consistent with items
    }
}
