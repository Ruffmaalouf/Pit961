using System.Net;
using System.Net.Http.Json;
using GarageOS.Api.Contracts;
using GarageOS.Domain.Common;
using GarageOS.Tests.Integration.TestSupport;
using Microsoft.EntityFrameworkCore;

namespace GarageOS.Tests.Integration.Hardening;

/// <summary>
/// awaiting_approval -> approved is gated on an active (non-superseded) estimate whose
/// status is approved/partially_approved, enforced by JobStatusService through a read-only
/// estimate port. Rejection is a 400 (NOT 409 -- the frontend treats 409 on a job
/// transition as a concurrency conflict).
/// </summary>
[Collection("Integration")]
public class JobApprovalGateApiTests(IntegrationTestFixture fixture)
{
    private const string GateTitle = "The job cannot be approved until the customer has approved its estimate.";

    private static TransitionJobStatusRequest ToApproved => new(JobStatuses.Approved, null);

    [Fact]
    public async Task Approve_WithNoEstimate_Is400_JobStaysAwaitingApproval_NoHistoryRow()
    {
        var h = await GarageHarness.CreateAsync(fixture);
        var job = await h.SeedJobAsync(JobStatuses.AwaitingApproval);

        var response = await h.SendAsync("owner", HttpMethod.Post, $"/api/v1/jobs/{job.Id}/status-transitions", ToApproved);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal(GateTitle, await ProblemAssert.TitleAsync(response));
        await using var db = h.Db();
        Assert.Equal(JobStatuses.AwaitingApproval, (await db.Jobs.SingleAsync()).Status);
        Assert.Equal(0, await db.JobHistory.CountAsync());
    }

    [Theory]
    [InlineData("draft")]
    [InlineData("sent")]
    [InlineData("pending_owner_approval")]
    [InlineData("rejected")]
    [InlineData("superseded")]
    public async Task Approve_WithOnlyNonApprovedEstimate_Is400(string estimateStatus)
    {
        var h = await GarageHarness.CreateAsync(fixture);
        var job = await h.SeedJobAsync(JobStatuses.AwaitingApproval);
        await h.SeedEstimateAsync(job.Id, estimateStatus);

        var response = await h.SendAsync("owner", HttpMethod.Post, $"/api/v1/jobs/{job.Id}/status-transitions", ToApproved);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal(GateTitle, await ProblemAssert.TitleAsync(response));
    }

    [Fact]
    public async Task Approve_WhenOnlyApprovedEstimateWasSuperseded_BySubsequentDraftRevision_Is400()
    {
        var h = await GarageHarness.CreateAsync(fixture);
        var job = await h.SeedJobAsync(JobStatuses.AwaitingApproval);
        // revision 1 was approved but then superseded by a fresh draft re-quote
        await h.SeedEstimateAsync(job.Id, "superseded", revision: 1);
        await h.SeedEstimateAsync(job.Id, "draft", revision: 2);

        var response = await h.SendAsync("owner", HttpMethod.Post, $"/api/v1/jobs/{job.Id}/status-transitions", ToApproved);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [Theory]
    [InlineData("approved")]
    [InlineData("partially_approved")]
    public async Task Approve_WithApprovedOrPartiallyApprovedEstimate_Succeeds(string estimateStatus)
    {
        var h = await GarageHarness.CreateAsync(fixture);
        var job = await h.SeedJobAsync(JobStatuses.AwaitingApproval);
        await h.SeedEstimateAsync(job.Id, estimateStatus);

        var response = await h.SendAsync("advisor", HttpMethod.Post, $"/api/v1/jobs/{job.Id}/status-transitions", ToApproved);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(JobStatuses.Approved, (await response.Content.ReadFromJsonAsync<JobDto>())!.Status);
    }

    [Fact]
    public async Task Approve_EstimateOfAnotherJob_DoesNotSatisfyTheGate()
    {
        var h = await GarageHarness.CreateAsync(fixture);
        var job = await h.SeedJobAsync(JobStatuses.AwaitingApproval);
        var otherJob = await h.SeedJobAsync(JobStatuses.AwaitingApproval);
        await h.SeedEstimateAsync(otherJob.Id, "approved");

        var response = await h.SendAsync("owner", HttpMethod.Post, $"/api/v1/jobs/{job.Id}/status-transitions", ToApproved);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [Fact]
    public async Task Approve_MechanicWithoutEstimate_Is403_NotTheGate()
    {
        var h = await GarageHarness.CreateAsync(fixture);
        var job = await h.SeedJobAsync(JobStatuses.AwaitingApproval);
        await h.AssignPrimaryMechanicAsync(job.Id); // D3: assigned, so the ROLE rule (not scoping) is what refuses

        var response = await h.SendAsync("mechanic", HttpMethod.Post, $"/api/v1/jobs/{job.Id}/status-transitions", ToApproved);

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
    }

    [Fact]
    public async Task EndToEnd_CreateSubmitCustomerApproves_ThenJobCanBeApproved()
    {
        var h = await GarageHarness.CreateAsync(fixture);
        var customer = await h.SeedCustomerAsync();
        var vehicle = await h.SeedVehicleAsync(customer.Id);
        var jobResponse = await h.SendAsync("advisor", HttpMethod.Post, "/api/v1/jobs",
            new CreateJobRequest(customer.Id, vehicle.Id, null, null, null, "Noise", null, null, false, "walk_in", false, null, false, null));
        var job = (await jobResponse.Content.ReadFromJsonAsync<JobDto>())!;
        foreach (var next in new[] { JobStatuses.EstimatePending, JobStatuses.AwaitingApproval })
        {
            var step = await h.SendAsync("advisor", HttpMethod.Post, $"/api/v1/jobs/{job.Id}/status-transitions",
                new TransitionJobStatusRequest(next, null));
            Assert.Equal(HttpStatusCode.OK, step.StatusCode);
        }

        var blocked = await h.SendAsync("advisor", HttpMethod.Post, $"/api/v1/jobs/{job.Id}/status-transitions", ToApproved);
        Assert.Equal(HttpStatusCode.BadRequest, blocked.StatusCode);

        var estimate = (await (await h.SendAsync("advisor", HttpMethod.Post, "/api/v1/estimates",
            new CreateEstimateRequest(job.Id, "standard", null, [new EstimateItemRequest("labor", "Diagnose", null, 1, 0m, 100m, 0)])))
            .Content.ReadFromJsonAsync<EstimateDto>())!;
        Assert.Equal(HttpStatusCode.OK, (await h.SendAsync("advisor", HttpMethod.Post, $"/api/v1/estimates/{estimate.Id}/submit")).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await h.SendAsync("advisor", HttpMethod.Post,
            $"/api/v1/jobs/{job.Id}/status-transitions", ToApproved)).StatusCode); // sent is not approved yet

        var decided = await h.SendAsync("advisor", HttpMethod.Post, $"/api/v1/estimates/{estimate.Id}/customer-approval",
            new RecordCustomerApprovalRequest("approved", "verbal", "Jane"));
        Assert.Equal(HttpStatusCode.OK, decided.StatusCode);

        var approved = await h.SendAsync("advisor", HttpMethod.Post, $"/api/v1/jobs/{job.Id}/status-transitions", ToApproved);
        Assert.Equal(HttpStatusCode.OK, approved.StatusCode);
    }
}
