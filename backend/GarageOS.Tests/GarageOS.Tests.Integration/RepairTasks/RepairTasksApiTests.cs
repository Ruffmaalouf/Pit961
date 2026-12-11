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

namespace GarageOS.Tests.Integration.RepairTasks;

/// <summary>
/// P2-WP5. HTTP-level tests for RepairTasksController against real PostgreSQL and the real
/// RepairTaskService -- mirrors EstimatesApiTests'/JobsApiTests' shape. Covers the full
/// permission matrix (Manager/Owner full control, Mechanic own-task-only status writes,
/// Advisor/Accountant read-only), the legal/illegal transition graph, tenant isolation, and
/// same-row concurrency using the real Postgres xmin compare-and-swap.
/// </summary>
[Collection("Integration")]
public class RepairTasksApiTests(IntegrationTestFixture fixture)
{
    private async Task<(string Token, Guid GarageId, Guid UserId)> SeedAuthenticatedUserAsync(string role = "owner")
    {
        var (_, garage, user) = await AuthTestFixtures.SeedActiveUserAsync(fixture, role: role);
        var tokenService = fixture.Services.GetRequiredService<ITokenService>();
        var token = TestJwtTokenFactory.CreateGarageTenantToken(tokenService, user, garage.Name);
        return (token, garage.Id, user.Id);
    }

    private async Task<(string Token, Guid UserId)> SeedUserTokenAsync(Guid garageId, string role)
    {
        var user = await ResourceSeedHelpers.SeedUserAsync(fixture, garageId, role);
        var tokenService = fixture.Services.GetRequiredService<ITokenService>();
        var token = TestJwtTokenFactory.CreateGarageTenantToken(tokenService, user, "Test Garage");
        return (token, user.Id);
    }

    private static HttpRequestMessage Authorized(HttpMethod method, string url, string token)
    {
        var request = new HttpRequestMessage(method, url);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return request;
    }

    private async Task<RepairTaskDto> CreateTaskViaApiAsync(
        HttpClient client, string token, Guid jobId, Guid? assignedMechanicId = null)
    {
        var request = Authorized(HttpMethod.Post, "/api/v1/repair-tasks", token);
        request.Content = JsonContent.Create(new CreateRepairTaskRequest(
            jobId, "Replace brake pads", "Front left and right", assignedMechanicId, false, null, null, 0));
        var response = await client.SendAsync(request);
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        var dto = await response.Content.ReadFromJsonAsync<RepairTaskDto>();
        Assert.NotNull(dto);
        return dto!;
    }

    // ---- Create: Manager/Owner only -----------------------------------------------------

    [Fact]
    public async Task Create_OwnerRole_Succeeds_StatusDefaultsToPending()
    {
        await fixture.ResetDatabaseAsync();
        var (token, garageId, _) = await SeedAuthenticatedUserAsync(role: "owner");
        // QA-remediation (BLOCKER B1): pre-activate the Job (see JobActivationGate tests
        // below for the gate itself) so every OTHER test here isolates its own concern.
        var job = await ResourceSeedHelpers.SeedJobAsync(fixture, garageId, JobStatuses.InProgress);
        var client = fixture.CreateClient();

        var task = await CreateTaskViaApiAsync(client, token, job.Id);

        Assert.Equal("pending", task.Status);
        Assert.Equal(job.Id, task.JobId);
    }

    [Theory]
    [InlineData("mechanic")]
    [InlineData("advisor")]
    [InlineData("accountant")]
    public async Task Create_NonManagerRole_IsForbidden_NoRowPersisted(string role)
    {
        await fixture.ResetDatabaseAsync();
        var (ownerToken, garageId, _) = await SeedAuthenticatedUserAsync(role: "owner");
        // QA-remediation (BLOCKER B1): pre-activate the Job (see JobActivationGate tests
        // below for the gate itself) so every OTHER test here isolates its own concern.
        var job = await ResourceSeedHelpers.SeedJobAsync(fixture, garageId, JobStatuses.InProgress);
        var (token, userId) = await SeedUserTokenAsync(garageId, role);
        // D3: put the user on the job, so for a mechanic the ROLE rule (task creation is a
        // management action) -- not job scoping -- is what refuses.
        await ResourceSeedHelpers.AssignMechanicAsync(fixture, garageId, job.Id, userId);
        var client = fixture.CreateClient();

        var request = Authorized(HttpMethod.Post, "/api/v1/repair-tasks", token);
        request.Content = JsonContent.Create(new CreateRepairTaskRequest(
            job.Id, "Replace brake pads", null, null, false, null, null, 0));
        var response = await client.SendAsync(request);

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);

        await using var db = fixture.CreateAppDbContext(new FakeCurrentTenant { GarageId = garageId });
        Assert.Equal(0, await db.RepairTasks.CountAsync());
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

        var request = Authorized(HttpMethod.Post, "/api/v1/repair-tasks", token);
        request.Content = JsonContent.Create(new CreateRepairTaskRequest(
            jobB.Id, "Replace brake pads", null, null, false, null, null, 0));
        var response = await client.SendAsync(request);

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);

        await using var db = fixture.CreateAppDbContext(new FakeCurrentTenant { GarageId = garageIdA });
        Assert.Equal(0, await db.RepairTasks.CountAsync());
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

        var request = Authorized(HttpMethod.Post, "/api/v1/repair-tasks", ownerToken);
        request.Content = JsonContent.Create(new CreateRepairTaskRequest(
            job.Id, "Replace brake pads", null, null, false, null, null, 0));
        var response = await client.SendAsync(request);

        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);

        await using var db = fixture.CreateAppDbContext(new FakeCurrentTenant { GarageId = garageId });
        Assert.Equal(0, await db.RepairTasks.CountAsync());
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

        var request = Authorized(HttpMethod.Post, "/api/v1/repair-tasks", ownerToken);
        request.Content = JsonContent.Create(new CreateRepairTaskRequest(
            job.Id, "Replace brake pads", null, null, false, null, null, 0));
        var response = await client.SendAsync(request);

        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);

        await using var db = fixture.CreateAppDbContext(new FakeCurrentTenant { GarageId = garageId });
        Assert.Equal(0, await db.RepairTasks.CountAsync());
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

        var task = await CreateTaskViaApiAsync(client, ownerToken, job.Id);

        Assert.Equal("pending", task.Status);

        await using var db = fixture.CreateAppDbContext(new FakeCurrentTenant { GarageId = garageId });
        Assert.Equal(1, await db.RepairTasks.CountAsync());
    }

    [Fact]
    public async Task StatusTransition_JobNoLongerApproved_IsRejected_NoWriteOccurs()
    {
        // A RepairTask already exists (created while the Job was legitimately activated),
        // but the Job has since been cancelled -- Owner Decision #7 says the RepairTask row
        // itself is not destroyed, but no FURTHER status activity may occur against it.
        await fixture.ResetDatabaseAsync();
        var (ownerToken, garageId, _) = await SeedAuthenticatedUserAsync(role: "owner");
        var job = await ResourceSeedHelpers.SeedJobAsync(fixture, garageId, JobStatuses.InProgress);
        var client = fixture.CreateClient();
        var task = await CreateTaskViaApiAsync(client, ownerToken, job.Id);

        await using (var db = fixture.CreateAppDbContext(new FakeCurrentTenant { GarageId = garageId }))
        {
            var trackedJob = await db.Jobs.SingleAsync(j => j.Id == job.Id);
            trackedJob.Status = JobStatuses.Cancelled;
            await db.SaveChangesAsync();
        }

        var request = Authorized(HttpMethod.Post, $"/api/v1/repair-tasks/{task.Id}/status-transitions", ownerToken);
        request.Content = JsonContent.Create(new TransitionRepairTaskStatusRequest("in_progress"));
        var response = await client.SendAsync(request);

        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);

        await using var verifyDb = fixture.CreateAppDbContext(new FakeCurrentTenant { GarageId = garageId });
        var stored = await verifyDb.RepairTasks.SingleAsync(t => t.Id == task.Id);
        Assert.Equal("pending", stored.Status);
    }

    // ---- View: unrestricted for any authenticated tenant role --------------------------

    [Fact]
    public async Task GetById_CrossTenantTask_ReturnsNotFound()
    {
        await fixture.ResetDatabaseAsync();
        var (token, _, _) = await SeedAuthenticatedUserAsync();
        var tenants = new TwoTenantFixture();
        await tenants.SeedAsync(fixture);
        var jobB = await ResourceSeedHelpers.SeedJobAsync(fixture, tenants.TenantB.Garage.Id);
        var taskB = await ResourceSeedHelpers.SeedRepairTaskAsync(fixture, tenants.TenantB.Garage.Id, jobB.Id);
        var client = fixture.CreateClient();

        var response = await client.SendAsync(Authorized(HttpMethod.Get, $"/api/v1/repair-tasks/{taskB.Id}", token));

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
    }

    [Fact]
    public async Task Update_CrossTenantTask_GuessedId_ReturnsNotFound_NoWriteOccurs()
    {
        // Tenant isolation must hold for writes too, not just reads -- even an Owner token
        // from Tenant A can never mutate Tenant B's RepairTask, even with a real (guessed)
        // id.
        await fixture.ResetDatabaseAsync();
        var (token, _, _) = await SeedAuthenticatedUserAsync(role: "owner");
        var tenants = new TwoTenantFixture();
        await tenants.SeedAsync(fixture);
        var jobB = await ResourceSeedHelpers.SeedJobAsync(fixture, tenants.TenantB.Garage.Id);
        var taskB = await ResourceSeedHelpers.SeedRepairTaskAsync(fixture, tenants.TenantB.Garage.Id, jobB.Id);
        var client = fixture.CreateClient();

        var request = Authorized(HttpMethod.Put, $"/api/v1/repair-tasks/{taskB.Id}", token);
        request.Content = JsonContent.Create(new UpdateRepairTaskRequest("Hijacked", null, null, false, null, null, 0));
        var response = await client.SendAsync(request);

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);

        await using var db = fixture.CreateAppDbContext(new FakeCurrentTenant { GarageId = tenants.TenantB.Garage.Id });
        var stored = await db.RepairTasks.SingleAsync(t => t.Id == taskB.Id);
        Assert.Equal("Seed repair task", stored.Name);
    }

    [Fact]
    public async Task StatusTransition_CrossTenantTask_GuessedId_ReturnsNotFound_NoWriteOccurs()
    {
        await fixture.ResetDatabaseAsync();
        var (token, _, _) = await SeedAuthenticatedUserAsync(role: "owner");
        var tenants = new TwoTenantFixture();
        await tenants.SeedAsync(fixture);
        var jobB = await ResourceSeedHelpers.SeedJobAsync(fixture, tenants.TenantB.Garage.Id);
        var taskB = await ResourceSeedHelpers.SeedRepairTaskAsync(fixture, tenants.TenantB.Garage.Id, jobB.Id);
        var client = fixture.CreateClient();

        var request = Authorized(HttpMethod.Post, $"/api/v1/repair-tasks/{taskB.Id}/status-transitions", token);
        request.Content = JsonContent.Create(new TransitionRepairTaskStatusRequest("in_progress"));
        var response = await client.SendAsync(request);

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);

        await using var db = fixture.CreateAppDbContext(new FakeCurrentTenant { GarageId = tenants.TenantB.Garage.Id });
        var stored = await db.RepairTasks.SingleAsync(t => t.Id == taskB.Id);
        Assert.Equal("pending", stored.Status);
    }

    [Fact]
    public async Task ListByJob_MechanicRole_SeesAllTasksInJob_NotJustOwnAssignment()
    {
        await fixture.ResetDatabaseAsync();
        var (ownerToken, garageId, _) = await SeedAuthenticatedUserAsync(role: "owner");
        // QA-remediation (BLOCKER B1): pre-activate the Job (see JobActivationGate tests
        // below for the gate itself) so every OTHER test here isolates its own concern.
        var job = await ResourceSeedHelpers.SeedJobAsync(fixture, garageId, JobStatuses.InProgress);
        var (mechanicToken, mechanicId) = await SeedUserTokenAsync(garageId, "mechanic");
        var (_, otherMechanicId) = await SeedUserTokenAsync(garageId, "mechanic");
        var client = fixture.CreateClient();

        await CreateTaskViaApiAsync(client, ownerToken, job.Id, mechanicId);
        await CreateTaskViaApiAsync(client, ownerToken, job.Id, otherMechanicId); // assigned to someone else

        var response = await client.SendAsync(
            Authorized(HttpMethod.Get, $"/api/v1/jobs/{job.Id}/repair-tasks", mechanicToken));

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var tasks = await response.Content.ReadFromJsonAsync<List<RepairTaskDto>>();
        Assert.Equal(2, tasks!.Count);
    }

    // ---- Update (approved fields): Manager/Owner only, never Status --------------------

    [Fact]
    public async Task Update_ManagerRole_Succeeds_ChangesNameAndAssignment()
    {
        await fixture.ResetDatabaseAsync();
        var (ownerToken, garageId, _) = await SeedAuthenticatedUserAsync(role: "owner");
        // QA-remediation (BLOCKER B1): pre-activate the Job (see JobActivationGate tests
        // below for the gate itself) so every OTHER test here isolates its own concern.
        var job = await ResourceSeedHelpers.SeedJobAsync(fixture, garageId, JobStatuses.InProgress);
        var client = fixture.CreateClient();
        var task = await CreateTaskViaApiAsync(client, ownerToken, job.Id);
        var (managerToken, mechanicId) = await SeedUserTokenAsync(garageId, "manager");
        var newMechanic = await ResourceSeedHelpers.SeedUserAsync(fixture, garageId, "mechanic");

        var request = Authorized(HttpMethod.Put, $"/api/v1/repair-tasks/{task.Id}", managerToken);
        request.Content = JsonContent.Create(new UpdateRepairTaskRequest(
            "Replace all four pads", "Updated scope", newMechanic.Id, false, null, null, 1));
        var response = await client.SendAsync(request);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var updated = await response.Content.ReadFromJsonAsync<RepairTaskDto>();
        Assert.Equal("Replace all four pads", updated!.Name);
        Assert.Equal(newMechanic.Id, updated.AssignedMechanicId);
        Assert.Equal("pending", updated.Status); // Update never touches Status
    }

    [Fact]
    public async Task Update_MechanicRole_IsForbidden_FieldsUnchanged()
    {
        await fixture.ResetDatabaseAsync();
        var (ownerToken, garageId, _) = await SeedAuthenticatedUserAsync(role: "owner");
        // QA-remediation (BLOCKER B1): pre-activate the Job (see JobActivationGate tests
        // below for the gate itself) so every OTHER test here isolates its own concern.
        var job = await ResourceSeedHelpers.SeedJobAsync(fixture, garageId, JobStatuses.InProgress);
        var client = fixture.CreateClient();
        var task = await CreateTaskViaApiAsync(client, ownerToken, job.Id);
        var (mechanicToken, mechanicId) = await SeedUserTokenAsync(garageId, "mechanic");
        await ResourceSeedHelpers.AssignMechanicAsync(fixture, garageId, job.Id, mechanicId); // D3: role rule, not scoping

        var request = Authorized(HttpMethod.Put, $"/api/v1/repair-tasks/{task.Id}", mechanicToken);
        request.Content = JsonContent.Create(new UpdateRepairTaskRequest(
            "Sneaky rename", null, null, false, null, null, 0));
        var response = await client.SendAsync(request);

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);

        await using var db = fixture.CreateAppDbContext(new FakeCurrentTenant { GarageId = garageId });
        var stored = await db.RepairTasks.SingleAsync(t => t.Id == task.Id);
        Assert.Equal("Replace brake pads", stored.Name);
    }

    // ---- Status transitions: legal/illegal graph, Mechanic own-task-only, Manager/Owner override ----

    [Fact]
    public async Task StatusTransition_MechanicOwnTask_CanStartThenComplete()
    {
        await fixture.ResetDatabaseAsync();
        var (ownerToken, garageId, _) = await SeedAuthenticatedUserAsync(role: "owner");
        // QA-remediation (BLOCKER B1): pre-activate the Job (see JobActivationGate tests
        // below for the gate itself) so every OTHER test here isolates its own concern.
        var job = await ResourceSeedHelpers.SeedJobAsync(fixture, garageId, JobStatuses.InProgress);
        var (mechanicToken, mechanicId) = await SeedUserTokenAsync(garageId, "mechanic");
        var client = fixture.CreateClient();
        var task = await CreateTaskViaApiAsync(client, ownerToken, job.Id, mechanicId);

        var startRequest = Authorized(HttpMethod.Post, $"/api/v1/repair-tasks/{task.Id}/status-transitions", mechanicToken);
        startRequest.Content = JsonContent.Create(new TransitionRepairTaskStatusRequest("in_progress"));
        var startResponse = await client.SendAsync(startRequest);
        Assert.Equal(HttpStatusCode.OK, startResponse.StatusCode);
        var started = await startResponse.Content.ReadFromJsonAsync<RepairTaskDto>();
        Assert.Equal("in_progress", started!.Status);
        Assert.NotNull(started.StartedAt);

        var completeRequest = Authorized(HttpMethod.Post, $"/api/v1/repair-tasks/{task.Id}/status-transitions", mechanicToken);
        completeRequest.Content = JsonContent.Create(new TransitionRepairTaskStatusRequest("completed"));
        var completeResponse = await client.SendAsync(completeRequest);
        Assert.Equal(HttpStatusCode.OK, completeResponse.StatusCode);
        var completed = await completeResponse.Content.ReadFromJsonAsync<RepairTaskDto>();
        Assert.Equal("completed", completed!.Status);
        Assert.NotNull(completed.CompletedAt);
    }

    [Fact]
    public async Task StatusTransition_MechanicOnAnotherMechanicsTask_IsForbidden_StatusUnchanged()
    {
        await fixture.ResetDatabaseAsync();
        var (ownerToken, garageId, _) = await SeedAuthenticatedUserAsync(role: "owner");
        // QA-remediation (BLOCKER B1): pre-activate the Job (see JobActivationGate tests
        // below for the gate itself) so every OTHER test here isolates its own concern.
        var job = await ResourceSeedHelpers.SeedJobAsync(fixture, garageId, JobStatuses.InProgress);
        var (assignedToken, assignedMechanicId) = await SeedUserTokenAsync(garageId, "mechanic");
        var (otherToken, otherMechanicId) = await SeedUserTokenAsync(garageId, "mechanic");
        var client = fixture.CreateClient();
        var task = await CreateTaskViaApiAsync(client, ownerToken, job.Id, assignedMechanicId);
        // D3: the other mechanic is on the job (secondary), so the per-task rule -- not
        // job scoping -- is what refuses.
        await ResourceSeedHelpers.AssignMechanicAsync(fixture, garageId, job.Id, otherMechanicId, secondary: true);

        var request = Authorized(HttpMethod.Post, $"/api/v1/repair-tasks/{task.Id}/status-transitions", otherToken);
        request.Content = JsonContent.Create(new TransitionRepairTaskStatusRequest("in_progress"));
        var response = await client.SendAsync(request);

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);

        await using var db = fixture.CreateAppDbContext(new FakeCurrentTenant { GarageId = garageId });
        var stored = await db.RepairTasks.SingleAsync(t => t.Id == task.Id);
        Assert.Equal("pending", stored.Status);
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
        var task = await CreateTaskViaApiAsync(client, ownerToken, job.Id);

        var request = Authorized(HttpMethod.Post, $"/api/v1/repair-tasks/{task.Id}/status-transitions", ownerToken);
        request.Content = JsonContent.Create(new TransitionRepairTaskStatusRequest("completed")); // pending -> completed is illegal
        var response = await client.SendAsync(request);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [Fact]
    public async Task StatusTransition_MechanicCannotCancel_ManagerCan()
    {
        await fixture.ResetDatabaseAsync();
        var (ownerToken, garageId, _) = await SeedAuthenticatedUserAsync(role: "owner");
        // QA-remediation (BLOCKER B1): pre-activate the Job (see JobActivationGate tests
        // below for the gate itself) so every OTHER test here isolates its own concern.
        var job = await ResourceSeedHelpers.SeedJobAsync(fixture, garageId, JobStatuses.InProgress);
        var (mechanicToken, mechanicId) = await SeedUserTokenAsync(garageId, "mechanic");
        var client = fixture.CreateClient();
        var task = await CreateTaskViaApiAsync(client, ownerToken, job.Id, mechanicId);

        var mechanicRequest = Authorized(HttpMethod.Post, $"/api/v1/repair-tasks/{task.Id}/status-transitions", mechanicToken);
        mechanicRequest.Content = JsonContent.Create(new TransitionRepairTaskStatusRequest("cancelled"));
        Assert.Equal(HttpStatusCode.Forbidden, (await client.SendAsync(mechanicRequest)).StatusCode);

        var ownerRequest = Authorized(HttpMethod.Post, $"/api/v1/repair-tasks/{task.Id}/status-transitions", ownerToken);
        ownerRequest.Content = JsonContent.Create(new TransitionRepairTaskStatusRequest("cancelled"));
        var ownerResponse = await client.SendAsync(ownerRequest);
        Assert.Equal(HttpStatusCode.OK, ownerResponse.StatusCode);
        var cancelled = await ownerResponse.Content.ReadFromJsonAsync<RepairTaskDto>();
        Assert.Equal("cancelled", cancelled!.Status);
    }

    [Theory]
    [InlineData("advisor")]
    [InlineData("accountant")]
    public async Task StatusTransition_AdvisorOrAccountant_IsForbidden_ReadOnlyEnforced(string role)
    {
        await fixture.ResetDatabaseAsync();
        var (ownerToken, garageId, _) = await SeedAuthenticatedUserAsync(role: "owner");
        // QA-remediation (BLOCKER B1): pre-activate the Job (see JobActivationGate tests
        // below for the gate itself) so every OTHER test here isolates its own concern.
        var job = await ResourceSeedHelpers.SeedJobAsync(fixture, garageId, JobStatuses.InProgress);
        var client = fixture.CreateClient();
        var task = await CreateTaskViaApiAsync(client, ownerToken, job.Id);
        var (token, _) = await SeedUserTokenAsync(garageId, role);

        var request = Authorized(HttpMethod.Post, $"/api/v1/repair-tasks/{task.Id}/status-transitions", token);
        request.Content = JsonContent.Create(new TransitionRepairTaskStatusRequest("in_progress"));
        var response = await client.SendAsync(request);

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);

        // Confirms "read but not mutate": the same role can still view the task.
        var getResponse = await client.SendAsync(Authorized(HttpMethod.Get, $"/api/v1/repair-tasks/{task.Id}", token));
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
        var task = await CreateTaskViaApiAsync(client, token, job.Id);

        // Two independent DbContexts each load their OWN tracked copy of the SAME row
        // BEFORE either writer commits -- mirrors EstimatesApiTests'
        // ConcurrentDiscount_TwoWritersRaceSameRow test, exercising the real EF Core
        // "xmin" optimistic-concurrency token (RepairTaskConfiguration.IsRowVersion())
        // directly, the same mechanism RepairTaskMutationRepository.TransitionStatusAsync
        // relies on.
        await using var dbA = fixture.CreateAppDbContext(new FakeCurrentTenant { GarageId = garageId });
        await using var dbB = fixture.CreateAppDbContext(new FakeCurrentTenant { GarageId = garageId });
        var trackedA = await dbA.RepairTasks.SingleAsync(t => t.Id == task.Id);
        var trackedB = await dbB.RepairTasks.SingleAsync(t => t.Id == task.Id);

        // Writer A commits first -- a real status change, bumping the row's xmin.
        trackedA.Status = "in_progress";
        await dbA.SaveChangesAsync();

        // Writer B still holds the PRE-A xmin captured above. Its write must be rejected
        // outright, not silently overwrite A's already-committed status change.
        trackedB.Status = "cancelled";
        await Assert.ThrowsAsync<DbUpdateConcurrencyException>(() => dbB.SaveChangesAsync());

        await using var verifyDb = fixture.CreateAppDbContext(new FakeCurrentTenant { GarageId = garageId });
        var stored = await verifyDb.RepairTasks.SingleAsync(t => t.Id == task.Id);
        Assert.Equal("in_progress", stored.Status); // A's write survived; B's was rejected
    }

    [Fact]
    public async Task StaleFromStatus_AtRepositoryLevel_ThrowsConcurrencyConflictException()
    {
        // Repository-level only (the HTTP-level 409 proof lives in HttpConcurrencyConflictTests): a stale-fromStatus compare-and-swap
        // failure inside RepairTaskMutationRepository.TransitionStatusAsync raises the framework-free
        // RepairTaskConcurrencyConflictException that the service/controller map to 409.
        await fixture.ResetDatabaseAsync();
        var (token, garageId, _) = await SeedAuthenticatedUserAsync(role: "owner");
        // QA-remediation (BLOCKER B1): pre-activate the Job (see JobActivationGate tests
        // below for the gate itself) so every OTHER test here isolates its own concern.
        var job = await ResourceSeedHelpers.SeedJobAsync(fixture, garageId, JobStatuses.InProgress);
        var client = fixture.CreateClient();
        var task = await CreateTaskViaApiAsync(client, token, job.Id);

        // First transition succeeds and moves the row to "in_progress" underneath a second,
        // already-in-flight request that validated against the stale "pending" snapshot.
        var firstRequest = Authorized(HttpMethod.Post, $"/api/v1/repair-tasks/{task.Id}/status-transitions", token);
        firstRequest.Content = JsonContent.Create(new TransitionRepairTaskStatusRequest("in_progress"));
        Assert.Equal(HttpStatusCode.OK, (await client.SendAsync(firstRequest)).StatusCode);

        // Directly race the repository's compare-and-swap using two DbContexts that both
        // read the OLD ("pending") state, mirroring two concurrent HTTP requests that both
        // validated before either commit.
        await using var dbA = fixture.CreateAppDbContext(new FakeCurrentTenant { GarageId = garageId });
        var repo = new GarageOS.Infrastructure.Data.RepairTasks.RepairTaskMutationRepository(dbA);

        await Assert.ThrowsAsync<GarageOS.Application.Common.RepairTaskConcurrencyConflictException>(
            () => repo.TransitionStatusAsync(task.Id, "pending", "cancelled")); // stale fromStatus
    }

    [Fact]
    public async Task NoBearerToken_ReturnsUnauthorized()
    {
        await fixture.ResetDatabaseAsync();
        var client = fixture.CreateClient();

        var response = await client.PostAsJsonAsync("/api/v1/repair-tasks", new { });

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }
}
