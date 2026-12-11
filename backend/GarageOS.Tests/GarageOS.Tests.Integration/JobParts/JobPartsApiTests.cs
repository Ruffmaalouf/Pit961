using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using GarageOS.Api.Contracts;
using GarageOS.Application.Abstractions;
using GarageOS.Domain.Common;
using GarageOS.Domain.Entities;
using GarageOS.Tests.Integration.TenantIsolation;
using GarageOS.Tests.Integration.TestSupport;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace GarageOS.Tests.Integration.JobParts;

/// <summary>
/// P2-WP5. HTTP-level tests for JobPartsController against real PostgreSQL and the real
/// JobPartService -- mirrors RepairTasksApiTests'/EstimatesApiTests' shape. Covers the full
/// permission matrix (QA-remediation CRITICAL C1: Advisor/Manager/Owner add/edit,
/// Mechanic/Manager/Owner ordinary status-transition, Manager/Owner-only "returned"/
/// issue-resolution branches, Accountant read-only throughout), the legal/illegal transition
/// graph, the mandatory ReturnReason, the Job.Status activation gate (QA-remediation BLOCKER
/// B1), tenant isolation, and same-row concurrency using the real Postgres xmin
/// compare-and-swap.
/// </summary>
[Collection("Integration")]
public class JobPartsApiTests(IntegrationTestFixture fixture)
{
    private async Task<(string Token, Guid GarageId, Guid UserId)> SeedAuthenticatedUserAsync(string role = "owner")
    {
        var (_, garage, user) = await AuthTestFixtures.SeedActiveUserAsync(fixture, role: role);
        var tokenService = fixture.Services.GetRequiredService<ITokenService>();
        var token = TestJwtTokenFactory.CreateGarageTenantToken(tokenService, user, garage.Name);
        return (token, garage.Id, user.Id);
    }

    /// <param name="onJobId">D3: when the role is mechanic, assign the new user to this job as
    /// primary mechanic, so the role rule -- not job scoping -- decides the outcome.</param>
    private async Task<string> SeedUserTokenAsync(Guid garageId, string role, Guid? onJobId = null)
    {
        var user = await ResourceSeedHelpers.SeedUserAsync(fixture, garageId, role);
        if (onJobId is { } jobId && role == "mechanic")
        {
            await ResourceSeedHelpers.AssignMechanicAsync(fixture, garageId, jobId, user.Id);
        }
        var tokenService = fixture.Services.GetRequiredService<ITokenService>();
        return TestJwtTokenFactory.CreateGarageTenantToken(tokenService, user, "Test Garage");
    }

    private static HttpRequestMessage Authorized(HttpMethod method, string url, string token)
    {
        var request = new HttpRequestMessage(method, url);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return request;
    }

    private async Task<JobPartDto> CreatePartViaApiAsync(HttpClient client, string token, Guid jobId)
    {
        var request = Authorized(HttpMethod.Post, "/api/v1/parts", token);
        request.Content = JsonContent.Create(new CreateJobPartRequest(
            jobId, "Brake pad set", "BP-100", null, null, 1, 10m, 20m, "garage"));
        var response = await client.SendAsync(request);
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        var dto = await response.Content.ReadFromJsonAsync<JobPartDto>();
        Assert.NotNull(dto);
        return dto!;
    }

    private async Task<JobPartDto> AdvancePartToAsync(HttpClient client, string token, Guid partId, params string[] chain)
    {
        JobPartDto? dto = null;
        foreach (var status in chain)
        {
            var request = Authorized(HttpMethod.Post, $"/api/v1/parts/{partId}/status-transitions", token);
            request.Content = JsonContent.Create(new TransitionJobPartStatusRequest(status, null, null));
            var response = await client.SendAsync(request);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            dto = await response.Content.ReadFromJsonAsync<JobPartDto>();
        }
        return dto!;
    }

    // ---- Create: Advisor/Manager/Owner may add; Mechanic/Accountant may not (C1) --------

    [Fact]
    public async Task Create_OwnerRole_Succeeds_StatusDefaultsToNeeded()
    {
        await fixture.ResetDatabaseAsync();
        var (token, garageId, _) = await SeedAuthenticatedUserAsync(role: "owner");
        // QA-remediation (BLOCKER B1): pre-activate the Job (see JobActivationGate tests
        // below for the gate itself) so every OTHER test here isolates its own concern.
        var job = await ResourceSeedHelpers.SeedJobAsync(fixture, garageId, JobStatuses.InProgress);
        var client = fixture.CreateClient();

        var part = await CreatePartViaApiAsync(client, token, job.Id);

        Assert.Equal("needed", part.Status);
        Assert.Equal(job.Id, part.JobId);
        Assert.Equal(20m, part.UnitPrice);
    }

    [Fact]
    public async Task Create_AdvisorRole_Succeeds_StatusDefaultsToNeeded()
    {
        // QA-remediation (CRITICAL C1): Advisor is explicitly granted add/edit per
        // `14_phase2_execution_plan.md`'s P2-WP5 Authorization section ("parts add/edit:
        // Advisor/Manager/Owner") -- this test replaces the previously-wrong assertion that
        // Advisor was forbidden.
        await fixture.ResetDatabaseAsync();
        var (_, garageId, _) = await SeedAuthenticatedUserAsync(role: "owner");
        var job = await ResourceSeedHelpers.SeedJobAsync(fixture, garageId, JobStatuses.InProgress);
        var advisorToken = await SeedUserTokenAsync(garageId, "advisor");
        var client = fixture.CreateClient();

        var part = await CreatePartViaApiAsync(client, advisorToken, job.Id);

        Assert.Equal("needed", part.Status);

        await using var db = fixture.CreateAppDbContext(new FakeCurrentTenant { GarageId = garageId });
        Assert.Equal(1, await db.JobParts.CountAsync());
    }

    [Theory]
    [InlineData("mechanic")]
    [InlineData("accountant")]
    public async Task Create_MechanicOrAccountant_IsForbidden_NoRowPersisted(string role)
    {
        // QA-remediation (CRITICAL C1): Mechanic is explicitly NOT granted add/edit per the
        // approved matrix (Mechanic's only JobPart capability is working an already-created
        // part through its ordinary status lifecycle) -- this replaces the previously-wrong
        // assertion that Mechanic was allowed to create/edit a JobPart.
        await fixture.ResetDatabaseAsync();
        var (ownerToken, garageId, _) = await SeedAuthenticatedUserAsync(role: "owner");
        // QA-remediation (BLOCKER B1): pre-activate the Job (see JobActivationGate tests
        // below for the gate itself) so every OTHER test here isolates its own concern.
        var job = await ResourceSeedHelpers.SeedJobAsync(fixture, garageId, JobStatuses.InProgress);
        var token = await SeedUserTokenAsync(garageId, role, job.Id); // D3: assigned mechanic
        var client = fixture.CreateClient();

        var request = Authorized(HttpMethod.Post, "/api/v1/parts", token);
        request.Content = JsonContent.Create(new CreateJobPartRequest(
            job.Id, "Brake pad set", null, null, null, 1, 10m, 20m, "garage"));
        var response = await client.SendAsync(request);

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);

        await using var db = fixture.CreateAppDbContext(new FakeCurrentTenant { GarageId = garageId });
        Assert.Equal(0, await db.JobParts.CountAsync());
    }

    [Fact]
    public async Task Create_CrossTenantJobId_IsRejected_NoRowPersisted()
    {
        await fixture.ResetDatabaseAsync();
        var (token, garageIdA, _) = await SeedAuthenticatedUserAsync(role: "owner");
        var tenants = new TwoTenantFixture();
        await tenants.SeedAsync(fixture);
        var jobB = await ResourceSeedHelpers.SeedJobAsync(fixture, tenants.TenantB.Garage.Id);
        var client = fixture.CreateClient();

        var request = Authorized(HttpMethod.Post, "/api/v1/parts", token);
        request.Content = JsonContent.Create(new CreateJobPartRequest(
            jobB.Id, "Brake pad set", null, null, null, 1, 10m, 20m, "garage"));
        var response = await client.SendAsync(request);

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);

        await using var db = fixture.CreateAppDbContext(new FakeCurrentTenant { GarageId = garageIdA });
        Assert.Equal(0, await db.JobParts.CountAsync());
    }

    [Fact]
    public async Task Create_ZeroQuantity_IsRejected_NoRowPersisted()
    {
        await fixture.ResetDatabaseAsync();
        var (token, garageId, _) = await SeedAuthenticatedUserAsync(role: "owner");
        // QA-remediation (BLOCKER B1): pre-activate the Job (see JobActivationGate tests
        // below for the gate itself) so every OTHER test here isolates its own concern.
        var job = await ResourceSeedHelpers.SeedJobAsync(fixture, garageId, JobStatuses.InProgress);
        var client = fixture.CreateClient();

        var request = Authorized(HttpMethod.Post, "/api/v1/parts", token);
        request.Content = JsonContent.Create(new CreateJobPartRequest(
            job.Id, "Brake pad set", null, null, null, 0, 10m, 20m, "garage"));
        var response = await client.SendAsync(request);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    // ---- QA-remediation (BLOCKER B1): Job.Status activation gate ------------------------

    [Fact]
    public async Task Create_JobNotYetApproved_DefaultCheckedInStatus_IsRejected_NoRowPersisted()
    {
        await fixture.ResetDatabaseAsync();
        var (ownerToken, garageId, _) = await SeedAuthenticatedUserAsync(role: "owner");
        // No status override -- exercises SeedJobAsync's real default, i.e. exactly what a
        // freshly-intaken Job looks like before any Estimate has ever been approved.
        var job = await ResourceSeedHelpers.SeedJobAsync(fixture, garageId);
        Assert.Equal(JobStatuses.CheckedIn, job.Status);
        var client = fixture.CreateClient();

        var request = Authorized(HttpMethod.Post, "/api/v1/parts", ownerToken);
        request.Content = JsonContent.Create(new CreateJobPartRequest(
            job.Id, "Brake pad set", null, null, null, 1, 10m, 20m, "garage"));
        var response = await client.SendAsync(request);

        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);

        await using var db = fixture.CreateAppDbContext(new FakeCurrentTenant { GarageId = garageId });
        Assert.Equal(0, await db.JobParts.CountAsync());
    }

    [Theory]
    [InlineData(JobStatuses.EstimatePending)]
    [InlineData(JobStatuses.AwaitingApproval)]
    public async Task Create_JobAwaitingApprovalOrEstimatePending_IsRejected_NoRowPersisted(string jobStatus)
    {
        await fixture.ResetDatabaseAsync();
        var (ownerToken, garageId, _) = await SeedAuthenticatedUserAsync(role: "owner");
        var job = await ResourceSeedHelpers.SeedJobAsync(fixture, garageId, jobStatus);
        var client = fixture.CreateClient();

        var request = Authorized(HttpMethod.Post, "/api/v1/parts", ownerToken);
        request.Content = JsonContent.Create(new CreateJobPartRequest(
            job.Id, "Brake pad set", null, null, null, 1, 10m, 20m, "garage"));
        var response = await client.SendAsync(request);

        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);

        await using var db = fixture.CreateAppDbContext(new FakeCurrentTenant { GarageId = garageId });
        Assert.Equal(0, await db.JobParts.CountAsync());
    }

    [Theory]
    [InlineData(JobStatuses.Approved)]
    [InlineData(JobStatuses.InProgress)]
    public async Task Create_JobApprovedOrInProgress_Succeeds(string jobStatus)
    {
        await fixture.ResetDatabaseAsync();
        var (ownerToken, garageId, _) = await SeedAuthenticatedUserAsync(role: "owner");
        var job = await ResourceSeedHelpers.SeedJobAsync(fixture, garageId, jobStatus);
        var client = fixture.CreateClient();

        var part = await CreatePartViaApiAsync(client, ownerToken, job.Id);

        Assert.Equal("needed", part.Status);

        await using var db = fixture.CreateAppDbContext(new FakeCurrentTenant { GarageId = garageId });
        Assert.Equal(1, await db.JobParts.CountAsync());
    }

    [Fact]
    public async Task StatusTransition_JobNoLongerApproved_IsRejected_NoWriteOccurs()
    {
        // A JobPart already exists (created while the Job was legitimately activated), but
        // the Job has since been cancelled -- Owner Decision #7 says the JobPart row itself
        // is not destroyed, but no FURTHER status activity may occur against it.
        await fixture.ResetDatabaseAsync();
        var (ownerToken, garageId, _) = await SeedAuthenticatedUserAsync(role: "owner");
        var job = await ResourceSeedHelpers.SeedJobAsync(fixture, garageId, JobStatuses.InProgress);
        var client = fixture.CreateClient();
        var part = await CreatePartViaApiAsync(client, ownerToken, job.Id);

        await using (var db = fixture.CreateAppDbContext(new FakeCurrentTenant { GarageId = garageId }))
        {
            var trackedJob = await db.Jobs.SingleAsync(j => j.Id == job.Id);
            trackedJob.Status = JobStatuses.Cancelled;
            await db.SaveChangesAsync();
        }

        var request = Authorized(HttpMethod.Post, $"/api/v1/parts/{part.Id}/status-transitions", ownerToken);
        request.Content = JsonContent.Create(new TransitionJobPartStatusRequest("searching", null, null));
        var response = await client.SendAsync(request);

        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);

        await using var verifyDb = fixture.CreateAppDbContext(new FakeCurrentTenant { GarageId = garageId });
        var stored = await verifyDb.JobParts.SingleAsync(p => p.Id == part.Id);
        Assert.Equal("needed", stored.Status);
    }

    // ---- View: unrestricted for any authenticated tenant role --------------------------

    [Fact]
    public async Task GetById_CrossTenantPart_ReturnsNotFound()
    {
        await fixture.ResetDatabaseAsync();
        var (token, _, _) = await SeedAuthenticatedUserAsync();
        var tenants = new TwoTenantFixture();
        await tenants.SeedAsync(fixture);
        var jobB = await ResourceSeedHelpers.SeedJobAsync(fixture, tenants.TenantB.Garage.Id);
        var partB = await ResourceSeedHelpers.SeedJobPartAsync(fixture, tenants.TenantB.Garage.Id, jobB.Id);
        var client = fixture.CreateClient();

        var response = await client.SendAsync(Authorized(HttpMethod.Get, $"/api/v1/parts/{partB.Id}", token));

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
    }

    [Fact]
    public async Task Update_CrossTenantPart_GuessedId_ReturnsNotFound_NoWriteOccurs()
    {
        await fixture.ResetDatabaseAsync();
        var (token, _, _) = await SeedAuthenticatedUserAsync(role: "owner");
        var tenants = new TwoTenantFixture();
        await tenants.SeedAsync(fixture);
        var jobB = await ResourceSeedHelpers.SeedJobAsync(fixture, tenants.TenantB.Garage.Id);
        var partB = await ResourceSeedHelpers.SeedJobPartAsync(fixture, tenants.TenantB.Garage.Id, jobB.Id);
        var client = fixture.CreateClient();

        var request = Authorized(HttpMethod.Put, $"/api/v1/parts/{partB.Id}", token);
        request.Content = JsonContent.Create(new UpdateJobPartRequest("Hijacked", null, 99, 0m, 0m));
        var response = await client.SendAsync(request);

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);

        await using var db = fixture.CreateAppDbContext(new FakeCurrentTenant { GarageId = tenants.TenantB.Garage.Id });
        var stored = await db.JobParts.SingleAsync(p => p.Id == partB.Id);
        Assert.Equal("Seed job part", stored.Name);
    }

    [Fact]
    public async Task StatusTransition_CrossTenantPart_GuessedId_ReturnsNotFound_NoWriteOccurs()
    {
        await fixture.ResetDatabaseAsync();
        var (token, _, _) = await SeedAuthenticatedUserAsync(role: "owner");
        var tenants = new TwoTenantFixture();
        await tenants.SeedAsync(fixture);
        var jobB = await ResourceSeedHelpers.SeedJobAsync(fixture, tenants.TenantB.Garage.Id);
        var partB = await ResourceSeedHelpers.SeedJobPartAsync(fixture, tenants.TenantB.Garage.Id, jobB.Id);
        var client = fixture.CreateClient();

        var request = Authorized(HttpMethod.Post, $"/api/v1/parts/{partB.Id}/status-transitions", token);
        request.Content = JsonContent.Create(new TransitionJobPartStatusRequest("searching", null, null));
        var response = await client.SendAsync(request);

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);

        await using var db = fixture.CreateAppDbContext(new FakeCurrentTenant { GarageId = tenants.TenantB.Garage.Id });
        var stored = await db.JobParts.SingleAsync(p => p.Id == partB.Id);
        Assert.Equal("needed", stored.Status);
    }

    // ---- Update (approved fields): Advisor/Manager/Owner, never Status (C1) ------------

    [Fact]
    public async Task Update_AdvisorRole_Succeeds_ChangesQuantity()
    {
        // QA-remediation (CRITICAL C1): replaces the previously-wrong
        // Update_MechanicRole_Succeeds_ChangesQuantity test -- Advisor, not Mechanic, is the
        // correct allowed non-Manager/Owner role for editing a JobPart's approved fields.
        await fixture.ResetDatabaseAsync();
        var (ownerToken, garageId, _) = await SeedAuthenticatedUserAsync(role: "owner");
        // QA-remediation (BLOCKER B1): pre-activate the Job (see JobActivationGate tests
        // below for the gate itself) so every OTHER test here isolates its own concern.
        var job = await ResourceSeedHelpers.SeedJobAsync(fixture, garageId, JobStatuses.InProgress);
        var client = fixture.CreateClient();
        var part = await CreatePartViaApiAsync(client, ownerToken, job.Id);
        var advisorToken = await SeedUserTokenAsync(garageId, "advisor");

        var request = Authorized(HttpMethod.Put, $"/api/v1/parts/{part.Id}", advisorToken);
        request.Content = JsonContent.Create(new UpdateJobPartRequest("Brake pad set (rear)", "BP-200", 2, 12m, 25m));
        var response = await client.SendAsync(request);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var updated = await response.Content.ReadFromJsonAsync<JobPartDto>();
        Assert.Equal(2, updated!.Quantity);
        Assert.Equal("needed", updated.Status); // Update never touches Status
    }

    [Fact]
    public async Task Update_MechanicRole_IsForbidden_FieldsUnchanged()
    {
        // QA-remediation (CRITICAL C1): the explicit "Mechanic is forbidden from JobPart
        // create/edit" test QA asked for -- the inverse of what the pre-remediation matrix
        // wrongly allowed.
        await fixture.ResetDatabaseAsync();
        var (ownerToken, garageId, _) = await SeedAuthenticatedUserAsync(role: "owner");
        var job = await ResourceSeedHelpers.SeedJobAsync(fixture, garageId, JobStatuses.InProgress);
        var client = fixture.CreateClient();
        var part = await CreatePartViaApiAsync(client, ownerToken, job.Id);
        var mechanicToken = await SeedUserTokenAsync(garageId, "mechanic", job.Id); // D3: assigned mechanic

        var request = Authorized(HttpMethod.Put, $"/api/v1/parts/{part.Id}", mechanicToken);
        request.Content = JsonContent.Create(new UpdateJobPartRequest("Sneaky rename", null, 99, 0m, 0m));
        var response = await client.SendAsync(request);

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);

        await using var db = fixture.CreateAppDbContext(new FakeCurrentTenant { GarageId = garageId });
        var stored = await db.JobParts.SingleAsync(p => p.Id == part.Id);
        Assert.Equal("Brake pad set", stored.Name);
    }

    [Fact]
    public async Task Update_AccountantRole_IsForbidden_FieldsUnchanged()
    {
        await fixture.ResetDatabaseAsync();
        var (ownerToken, garageId, _) = await SeedAuthenticatedUserAsync(role: "owner");
        // QA-remediation (BLOCKER B1): pre-activate the Job (see JobActivationGate tests
        // below for the gate itself) so every OTHER test here isolates its own concern.
        var job = await ResourceSeedHelpers.SeedJobAsync(fixture, garageId, JobStatuses.InProgress);
        var client = fixture.CreateClient();
        var part = await CreatePartViaApiAsync(client, ownerToken, job.Id);
        var accountantToken = await SeedUserTokenAsync(garageId, "accountant");

        var request = Authorized(HttpMethod.Put, $"/api/v1/parts/{part.Id}", accountantToken);
        request.Content = JsonContent.Create(new UpdateJobPartRequest("Sneaky rename", null, 99, 0m, 0m));
        var response = await client.SendAsync(request);

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);

        await using var db = fixture.CreateAppDbContext(new FakeCurrentTenant { GarageId = garageId });
        var stored = await db.JobParts.SingleAsync(p => p.Id == part.Id);
        Assert.Equal("Brake pad set", stored.Name);
    }

    // ---- Status transitions: legal/illegal graph, Manager/Owner-only elevated branches --

    /// <summary>D10 (replaces "StatusTransition_MechanicOrdinaryChain_NeededThroughInstalled"):
    /// procurement (needed -> searching -> ordered -> arrived) is owner/manager/advisor -- an
    /// assigned mechanic is refused -- and installing is the assigned mechanic's.</summary>
    [Fact]
    public async Task StatusTransition_D10Chain_AdvisorProcures_MechanicRefusedProcurement_MechanicInstalls()
    {
        await fixture.ResetDatabaseAsync();
        var (ownerToken, garageId, _) = await SeedAuthenticatedUserAsync(role: "owner");
        // QA-remediation (BLOCKER B1): pre-activate the Job (see JobActivationGate tests
        // below for the gate itself) so every OTHER test here isolates its own concern.
        var job = await ResourceSeedHelpers.SeedJobAsync(fixture, garageId, JobStatuses.InProgress);
        var client = fixture.CreateClient();
        var part = await CreatePartViaApiAsync(client, ownerToken, job.Id);
        var mechanicToken = await SeedUserTokenAsync(garageId, "mechanic", job.Id);
        var advisorToken = await SeedUserTokenAsync(garageId, "advisor");

        var mechanicProcure = Authorized(HttpMethod.Post, $"/api/v1/parts/{part.Id}/status-transitions", mechanicToken);
        mechanicProcure.Content = JsonContent.Create(new TransitionJobPartStatusRequest("searching", null, null));
        Assert.Equal(HttpStatusCode.Forbidden, (await client.SendAsync(mechanicProcure)).StatusCode);

        await AdvancePartToAsync(client, advisorToken, part.Id, "searching", "ordered", "arrived");
        var advisorInstall = Authorized(HttpMethod.Post, $"/api/v1/parts/{part.Id}/status-transitions", advisorToken);
        advisorInstall.Content = JsonContent.Create(new TransitionJobPartStatusRequest("installed", null, null));
        Assert.Equal(HttpStatusCode.Forbidden, (await client.SendAsync(advisorInstall)).StatusCode);

        var final = await AdvancePartToAsync(client, mechanicToken, part.Id, "installed");

        Assert.Equal("installed", final.Status);
        Assert.NotNull(final.OrderedAt);
        Assert.NotNull(final.ArrivedAt);
        Assert.NotNull(final.InstalledAt);
    }

    [Fact]
    public async Task StatusTransition_IllegalSkipAhead_ReturnsBadRequest()
    {
        await fixture.ResetDatabaseAsync();
        var (ownerToken, garageId, _) = await SeedAuthenticatedUserAsync(role: "owner");
        // QA-remediation (BLOCKER B1): pre-activate the Job (see JobActivationGate tests
        // below for the gate itself) so every OTHER test here isolates its own concern.
        var job = await ResourceSeedHelpers.SeedJobAsync(fixture, garageId, JobStatuses.InProgress);
        var client = fixture.CreateClient();
        var part = await CreatePartViaApiAsync(client, ownerToken, job.Id);

        var request = Authorized(HttpMethod.Post, $"/api/v1/parts/{part.Id}/status-transitions", ownerToken);
        request.Content = JsonContent.Create(new TransitionJobPartStatusRequest("installed", null, null)); // needed -> installed is illegal
        var response = await client.SendAsync(request);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [Fact]
    public async Task StatusTransition_ToReturned_WithoutReason_ReturnsBadRequest()
    {
        await fixture.ResetDatabaseAsync();
        var (ownerToken, garageId, _) = await SeedAuthenticatedUserAsync(role: "owner");
        // QA-remediation (BLOCKER B1): pre-activate the Job (see JobActivationGate tests
        // below for the gate itself) so every OTHER test here isolates its own concern.
        var job = await ResourceSeedHelpers.SeedJobAsync(fixture, garageId, JobStatuses.InProgress);
        var client = fixture.CreateClient();
        var part = await CreatePartViaApiAsync(client, ownerToken, job.Id);
        await AdvancePartToAsync(client, ownerToken, part.Id, "ordered", "arrived");

        var request = Authorized(HttpMethod.Post, $"/api/v1/parts/{part.Id}/status-transitions", ownerToken);
        request.Content = JsonContent.Create(new TransitionJobPartStatusRequest("returned", null, null));
        var response = await client.SendAsync(request);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);

        await using var db = fixture.CreateAppDbContext(new FakeCurrentTenant { GarageId = garageId });
        var stored = await db.JobParts.SingleAsync(p => p.Id == part.Id);
        Assert.Equal("arrived", stored.Status);
    }

    [Fact]
    public async Task StatusTransition_ToReturned_ByMechanic_IsForbidden_ByOwner_Succeeds()
    {
        await fixture.ResetDatabaseAsync();
        var (ownerToken, garageId, _) = await SeedAuthenticatedUserAsync(role: "owner");
        // QA-remediation (BLOCKER B1): pre-activate the Job (see JobActivationGate tests
        // below for the gate itself) so every OTHER test here isolates its own concern.
        var job = await ResourceSeedHelpers.SeedJobAsync(fixture, garageId, JobStatuses.InProgress);
        var client = fixture.CreateClient();
        var part = await CreatePartViaApiAsync(client, ownerToken, job.Id);
        await AdvancePartToAsync(client, ownerToken, part.Id, "ordered", "arrived");
        var mechanicToken = await SeedUserTokenAsync(garageId, "mechanic", job.Id); // D3: assigned mechanic

        var mechanicRequest = Authorized(HttpMethod.Post, $"/api/v1/parts/{part.Id}/status-transitions", mechanicToken);
        mechanicRequest.Content = JsonContent.Create(new TransitionJobPartStatusRequest("returned", "Wrong size", null));
        Assert.Equal(HttpStatusCode.Forbidden, (await client.SendAsync(mechanicRequest)).StatusCode);

        var ownerRequest = Authorized(HttpMethod.Post, $"/api/v1/parts/{part.Id}/status-transitions", ownerToken);
        ownerRequest.Content = JsonContent.Create(new TransitionJobPartStatusRequest("returned", "Wrong size", null));
        var ownerResponse = await client.SendAsync(ownerRequest);
        Assert.Equal(HttpStatusCode.OK, ownerResponse.StatusCode);
        var returned = await ownerResponse.Content.ReadFromJsonAsync<JobPartDto>();
        Assert.Equal("returned", returned!.Status);
        Assert.Equal("Wrong size", returned.ReturnReason);
    }

    [Fact]
    public async Task StatusTransition_FlagIssue_MechanicAllowed_ThenResolve_MechanicForbidden_ManagerAllowed()
    {
        await fixture.ResetDatabaseAsync();
        var (ownerToken, garageId, _) = await SeedAuthenticatedUserAsync(role: "owner");
        // QA-remediation (BLOCKER B1): pre-activate the Job (see JobActivationGate tests
        // below for the gate itself) so every OTHER test here isolates its own concern.
        var job = await ResourceSeedHelpers.SeedJobAsync(fixture, garageId, JobStatuses.InProgress);
        var client = fixture.CreateClient();
        var part = await CreatePartViaApiAsync(client, ownerToken, job.Id);
        await AdvancePartToAsync(client, ownerToken, part.Id, "ordered");
        var mechanicToken = await SeedUserTokenAsync(garageId, "mechanic", job.Id); // D3: assigned mechanic

        var flagRequest = Authorized(HttpMethod.Post, $"/api/v1/parts/{part.Id}/status-transitions", mechanicToken);
        flagRequest.Content = JsonContent.Create(new TransitionJobPartStatusRequest("issue_wrong_part", null, "Wrong bracket shipped"));
        var flagResponse = await client.SendAsync(flagRequest);
        Assert.Equal(HttpStatusCode.OK, flagResponse.StatusCode);
        var flagged = await flagResponse.Content.ReadFromJsonAsync<JobPartDto>();
        Assert.Equal("issue_wrong_part", flagged!.Status);
        Assert.Equal("Wrong bracket shipped", flagged.IssueNote);

        var mechanicResolveRequest = Authorized(HttpMethod.Post, $"/api/v1/parts/{part.Id}/status-transitions", mechanicToken);
        mechanicResolveRequest.Content = JsonContent.Create(new TransitionJobPartStatusRequest("searching", null, null));
        Assert.Equal(HttpStatusCode.Forbidden, (await client.SendAsync(mechanicResolveRequest)).StatusCode);

        var managerToken = await SeedUserTokenAsync(garageId, "manager");
        var managerResolveRequest = Authorized(HttpMethod.Post, $"/api/v1/parts/{part.Id}/status-transitions", managerToken);
        managerResolveRequest.Content = JsonContent.Create(new TransitionJobPartStatusRequest("searching", null, null));
        var managerResolveResponse = await client.SendAsync(managerResolveRequest);
        Assert.Equal(HttpStatusCode.OK, managerResolveResponse.StatusCode);
        var resolved = await managerResolveResponse.Content.ReadFromJsonAsync<JobPartDto>();
        Assert.Equal("searching", resolved!.Status);
    }

    // D10: the advisor now moves parts through procurement (see the D10 chain test above), so
    // only the read-only accountant remains here (was: advisor + accountant).
    [Theory]
    [InlineData("accountant")]
    public async Task StatusTransition_Accountant_IsForbidden_ReadOnlyEnforced(string role)
    {
        await fixture.ResetDatabaseAsync();
        var (ownerToken, garageId, _) = await SeedAuthenticatedUserAsync(role: "owner");
        // QA-remediation (BLOCKER B1): pre-activate the Job (see JobActivationGate tests
        // below for the gate itself) so every OTHER test here isolates its own concern.
        var job = await ResourceSeedHelpers.SeedJobAsync(fixture, garageId, JobStatuses.InProgress);
        var client = fixture.CreateClient();
        var part = await CreatePartViaApiAsync(client, ownerToken, job.Id);
        var token = await SeedUserTokenAsync(garageId, role);

        var request = Authorized(HttpMethod.Post, $"/api/v1/parts/{part.Id}/status-transitions", token);
        request.Content = JsonContent.Create(new TransitionJobPartStatusRequest("searching", null, null));
        var response = await client.SendAsync(request);

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);

        var getResponse = await client.SendAsync(Authorized(HttpMethod.Get, $"/api/v1/parts/{part.Id}", token));
        Assert.Equal(HttpStatusCode.OK, getResponse.StatusCode);
    }

    // ---- Concurrency: real Postgres, real xmin, real compare-and-swap ------------------

    [Fact]
    public async Task ConcurrentStatusTransition_TwoWritersRaceSameRow_SecondCommitThrowsConflict_FirstWriteNotLost()
    {
        await fixture.ResetDatabaseAsync();
        var (token, garageId, _) = await SeedAuthenticatedUserAsync(role: "owner");
        // QA-remediation (BLOCKER B1): pre-activate the Job (see JobActivationGate tests
        // below for the gate itself) so every OTHER test here isolates its own concern.
        var job = await ResourceSeedHelpers.SeedJobAsync(fixture, garageId, JobStatuses.InProgress);
        var client = fixture.CreateClient();
        var part = await CreatePartViaApiAsync(client, token, job.Id);

        await using var dbA = fixture.CreateAppDbContext(new FakeCurrentTenant { GarageId = garageId });
        await using var dbB = fixture.CreateAppDbContext(new FakeCurrentTenant { GarageId = garageId });
        var trackedA = await dbA.JobParts.SingleAsync(p => p.Id == part.Id);
        var trackedB = await dbB.JobParts.SingleAsync(p => p.Id == part.Id);

        trackedA.Status = "searching";
        await dbA.SaveChangesAsync();

        trackedB.Status = "ordered";
        await Assert.ThrowsAsync<DbUpdateConcurrencyException>(() => dbB.SaveChangesAsync());

        await using var verifyDb = fixture.CreateAppDbContext(new FakeCurrentTenant { GarageId = garageId });
        var stored = await verifyDb.JobParts.SingleAsync(p => p.Id == part.Id);
        Assert.Equal("searching", stored.Status);
    }

    [Fact]
    public async Task ConcurrentStatusTransition_StaleFromStatus_ThrowsConflict_NotUnhandled500()
    {
        await fixture.ResetDatabaseAsync();
        var (token, garageId, _) = await SeedAuthenticatedUserAsync(role: "owner");
        // QA-remediation (BLOCKER B1): pre-activate the Job (see JobActivationGate tests
        // below for the gate itself) so every OTHER test here isolates its own concern.
        var job = await ResourceSeedHelpers.SeedJobAsync(fixture, garageId, JobStatuses.InProgress);
        var client = fixture.CreateClient();
        var part = await CreatePartViaApiAsync(client, token, job.Id);

        await AdvancePartToAsync(client, token, part.Id, "searching"); // moves to "searching"

        await using var db = fixture.CreateAppDbContext(new FakeCurrentTenant { GarageId = garageId });
        var repo = new GarageOS.Infrastructure.Data.JobParts.JobPartMutationRepository(db);

        await Assert.ThrowsAsync<GarageOS.Application.Common.JobPartConcurrencyConflictException>(
            () => repo.TransitionStatusAsync(part.Id, "needed", "ordered", null, null)); // stale fromStatus
    }

    [Fact]
    public async Task NoBearerToken_ReturnsUnauthorized()
    {
        await fixture.ResetDatabaseAsync();
        var client = fixture.CreateClient();

        var response = await client.PostAsJsonAsync("/api/v1/parts", new { });

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }
}
