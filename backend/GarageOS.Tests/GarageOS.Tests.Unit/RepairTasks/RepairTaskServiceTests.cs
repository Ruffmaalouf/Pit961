using GarageOS.Application.Abstractions;
using GarageOS.Application.Common;
using GarageOS.Application.RepairTasks;
using GarageOS.Domain.Common;
using GarageOS.Domain.Entities;

namespace GarageOS.Tests.Unit.RepairTasks;

/// <summary>
/// P2-WP5. Pure unit tests for RepairTaskService's transition table + role/ownership gating
/// + check ordering, against hand-rolled in-memory fakes -- mirrors JobStatusServiceTests'
/// exact style/rationale.
///
/// QA-remediation (BLOCKER B1): every test that exercises TransitionStatusAsync now seeds a
/// matching, activated (JobStatuses.InProgress by default) Job into FakeJobQueryRepository --
/// CreateAsync already needed a Job via jobsRead, but TransitionStatusAsync previously did
/// not read Job.Status at all, so every pre-existing TransitionStatusAsync test here used an
/// empty FakeJobQueryRepository. Now that TransitionStatusAsync re-reads the parent Job on
/// every call, an unseeded jobsRead would make every one of those tests fail with
/// JobNotApproved instead of exercising the transition-table/role behavior they actually
/// test -- MakeJob's activated default keeps their original intent unchanged.
/// </summary>
public class RepairTaskServiceTests
{
    private sealed class FakeCurrentTenant : ICurrentTenant
    {
        public Guid GarageId { get; init; } = Guid.NewGuid();
        public Guid UserId { get; init; } = Guid.NewGuid();
        public string Role { get; set; } = "owner";
    }

    private sealed class FakeJobQueryRepository : IJobQueryRepository
    {
        public Job? Job { get; set; }

        public Task<Job?> FindByIdAsync(Guid jobId, CancellationToken ct = default) =>
            Task.FromResult(Job is not null && Job.Id == jobId ? Job : null);

        public Task<IReadOnlyList<JobHistoryEntry>> GetHistoryAsync(Guid jobId, CancellationToken ct = default) =>
            throw new NotSupportedException("Not exercised by RepairTaskServiceTests.");

        public Task<FloorBoardResult> GetFloorBoardAsync(CancellationToken ct = default) =>
            throw new NotSupportedException("Not exercised by RepairTaskServiceTests.");
    }

    private sealed class FakeRepairTaskMutationRepository : IRepairTaskMutationRepository
    {
        public RepairTask? RepairTask { get; set; }
        public bool ThrowConcurrencyConflict { get; set; }
        public int TransitionCallCount { get; private set; }
        public int UpdateFieldsCallCount { get; private set; }
        public int InsertCallCount { get; private set; }

        public Task<RepairTask?> FindByIdAsync(Guid repairTaskId, CancellationToken ct = default) =>
            Task.FromResult(RepairTask is not null && RepairTask.Id == repairTaskId ? RepairTask : null);

        public Task<IReadOnlyList<RepairTask>> ListByJobIdAsync(Guid jobId, CancellationToken ct = default) =>
            throw new NotSupportedException("Not exercised by RepairTaskServiceTests.");

        public Task<RepairTask> InsertAsync(RepairTask repairTask, CancellationToken ct = default)
        {
            InsertCallCount++;
            RepairTask = repairTask;
            return Task.FromResult(repairTask);
        }

        public Task<RepairTask> UpdateFieldsAsync(Guid repairTaskId, UpdateRepairTaskFields fields, CancellationToken ct = default)
        {
            UpdateFieldsCallCount++;
            if (ThrowConcurrencyConflict)
            {
                throw new RepairTaskConcurrencyConflictException(repairTaskId);
            }

            RepairTask!.Name = fields.Name;
            RepairTask.AssignedMechanicId = fields.AssignedMechanicId;
            return Task.FromResult(RepairTask);
        }

        public Task<RepairTask> TransitionStatusAsync(
            Guid repairTaskId, string fromStatus, string toStatus, CancellationToken ct = default)
        {
            TransitionCallCount++;
            if (ThrowConcurrencyConflict)
            {
                throw new RepairTaskConcurrencyConflictException(repairTaskId);
            }

            RepairTask!.Status = toStatus;
            return Task.FromResult(RepairTask);
        }
    }

    private static RepairTask MakeTask(Guid garageId, string status, Guid? assignedMechanicId = null, Guid? jobId = null) => new()
    {
        GarageId = garageId,
        JobId = jobId ?? Guid.NewGuid(),
        Name = "Replace brake pads",
        Status = status,
        AssignedMechanicId = assignedMechanicId,
    };

    private static Job MakeJob(Guid garageId, string status = JobStatuses.InProgress) => new()
    {
        GarageId = garageId,
        Status = status,
        JobNumber = "J-000001",
        CustomerId = Guid.NewGuid(),
        VehicleId = Guid.NewGuid(),
        CreatedBy = Guid.NewGuid(),
    };

    /// <summary>Builds an activated Job (JobStatuses.InProgress by default) plus a
    /// FakeJobQueryRepository seeded with it -- the standard setup for a
    /// TransitionStatusAsync test that isn't itself testing the job-activation gate.</summary>
    private static (FakeJobQueryRepository JobsRead, Job Job) MakeActivatedJobsRead(
        Guid garageId, string jobStatus = JobStatuses.InProgress)
    {
        var job = MakeJob(garageId, jobStatus);
        return (new FakeJobQueryRepository { Job = job }, job);
    }

    // ---- Create: Manager/Owner only ---------------------------------------------------

    [Fact]
    public async Task CreateAsync_JobNotFound_ReturnsJobNotFoundOutcome_NeverInserts()
    {
        var tenant = new FakeCurrentTenant { Role = "owner" };
        var jobsRead = new FakeJobQueryRepository { Job = null };
        var repo = new FakeRepairTaskMutationRepository();
        var service = new RepairTaskService(repo, jobsRead, tenant);

        var result = await service.CreateAsync(new CreateRepairTaskFields(
            Guid.NewGuid(), "Replace pads", null, null, false, null, null, 0));

        Assert.Equal(RepairTaskMutationOutcome.JobNotFound, result.Outcome);
        Assert.Equal(0, repo.InsertCallCount);
    }

    [Fact]
    public async Task CreateAsync_CrossTenantJob_ThrowsTenantOwnershipException()
    {
        var tenant = new FakeCurrentTenant();
        var job = MakeJob(Guid.NewGuid()); // different GarageId than tenant
        var jobsRead = new FakeJobQueryRepository { Job = job };
        var repo = new FakeRepairTaskMutationRepository();
        var service = new RepairTaskService(repo, jobsRead, tenant);

        await Assert.ThrowsAsync<TenantOwnershipException>(() => service.CreateAsync(
            new CreateRepairTaskFields(job.Id, "Replace pads", null, null, false, null, null, 0)));
        Assert.Equal(0, repo.InsertCallCount);
    }

    // ---- Create: BLOCKER B1 -- job-activation gate --------------------------------------

    [Theory]
    [InlineData(JobStatuses.CheckedIn)]
    [InlineData(JobStatuses.EstimatePending)]
    [InlineData(JobStatuses.AwaitingApproval)]
    [InlineData(JobStatuses.Cancelled)]
    [InlineData(JobStatuses.Deleted)]
    public async Task CreateAsync_JobNotYetApprovedOrAbandoned_ReturnsJobNotApprovedOutcome_NeverInserts(string jobStatus)
    {
        var tenant = new FakeCurrentTenant { Role = "owner" };
        var job = MakeJob(tenant.GarageId, jobStatus);
        var jobsRead = new FakeJobQueryRepository { Job = job };
        var repo = new FakeRepairTaskMutationRepository();
        var service = new RepairTaskService(repo, jobsRead, tenant);

        var result = await service.CreateAsync(
            new CreateRepairTaskFields(job.Id, "Replace pads", null, null, false, null, null, 0));

        Assert.Equal(RepairTaskMutationOutcome.JobNotApproved, result.Outcome);
        Assert.Equal(0, repo.InsertCallCount);
    }

    [Theory]
    [InlineData(JobStatuses.Approved)]
    [InlineData(JobStatuses.InProgress)]
    [InlineData(JobStatuses.Completed)]
    [InlineData(JobStatuses.Invoiced)]
    [InlineData(JobStatuses.Closed)]
    public async Task CreateAsync_JobApprovedOrLater_Succeeds(string jobStatus)
    {
        var tenant = new FakeCurrentTenant { Role = "owner" };
        var job = MakeJob(tenant.GarageId, jobStatus);
        var jobsRead = new FakeJobQueryRepository { Job = job };
        var repo = new FakeRepairTaskMutationRepository();
        var service = new RepairTaskService(repo, jobsRead, tenant);

        var result = await service.CreateAsync(
            new CreateRepairTaskFields(job.Id, "Replace pads", null, null, false, null, null, 0));

        Assert.Equal(RepairTaskMutationOutcome.Ok, result.Outcome);
        Assert.Equal(1, repo.InsertCallCount);
    }

    [Theory]
    [InlineData("mechanic")]
    [InlineData("advisor")]
    [InlineData("accountant")]
    public async Task CreateAsync_NonManagerRole_ThrowsRolePermissionException(string role)
    {
        var tenant = new FakeCurrentTenant { Role = role };
        var job = MakeJob(tenant.GarageId);
        var jobsRead = new FakeJobQueryRepository { Job = job };
        var repo = new FakeRepairTaskMutationRepository();
        var service = new RepairTaskService(repo, jobsRead, tenant);

        await Assert.ThrowsAsync<RolePermissionException>(() => service.CreateAsync(
            new CreateRepairTaskFields(job.Id, "Replace pads", null, null, false, null, null, 0)));
        Assert.Equal(0, repo.InsertCallCount);
    }

    [Theory]
    [InlineData("manager")]
    [InlineData("owner")]
    public async Task CreateAsync_ManagerOrOwner_Succeeds_StatusDefaultsToPending(string role)
    {
        var tenant = new FakeCurrentTenant { Role = role };
        var job = MakeJob(tenant.GarageId);
        var jobsRead = new FakeJobQueryRepository { Job = job };
        var repo = new FakeRepairTaskMutationRepository();
        var service = new RepairTaskService(repo, jobsRead, tenant);

        var result = await service.CreateAsync(
            new CreateRepairTaskFields(job.Id, "Replace pads", null, null, false, null, null, 0));

        Assert.Equal(RepairTaskMutationOutcome.Ok, result.Outcome);
        Assert.Equal(RepairTaskStatuses.Pending, result.RepairTask!.Status);
        Assert.Equal(1, repo.InsertCallCount);
    }

    // ---- UpdateFields: Manager/Owner only, never touches Status ------------------------

    [Fact]
    public async Task UpdateFieldsAsync_MechanicRole_ThrowsRolePermissionException()
    {
        var tenant = new FakeCurrentTenant { Role = "mechanic" };
        var task = MakeTask(tenant.GarageId, RepairTaskStatuses.Pending, tenant.UserId);
        var repo = new FakeRepairTaskMutationRepository { RepairTask = task };
        var service = new RepairTaskService(repo, new FakeJobQueryRepository(), tenant);

        await Assert.ThrowsAsync<RolePermissionException>(() => service.UpdateFieldsAsync(
            task.Id, new UpdateRepairTaskFields("New name", null, tenant.UserId, false, null, null, 0)));
        Assert.Equal(0, repo.UpdateFieldsCallCount);
    }

    [Fact]
    public async Task UpdateFieldsAsync_ManagerRole_Succeeds()
    {
        var tenant = new FakeCurrentTenant { Role = "manager" };
        var task = MakeTask(tenant.GarageId, RepairTaskStatuses.Pending);
        var repo = new FakeRepairTaskMutationRepository { RepairTask = task };
        var service = new RepairTaskService(repo, new FakeJobQueryRepository(), tenant);

        var result = await service.UpdateFieldsAsync(
            task.Id, new UpdateRepairTaskFields("New name", null, null, false, null, null, 0));

        Assert.Equal(RepairTaskMutationOutcome.Ok, result.Outcome);
        Assert.Equal("New name", result.RepairTask!.Name);
    }

    // ---- Transition: BLOCKER B1 -- job-activation gate ----------------------------------

    [Theory]
    [InlineData(JobStatuses.CheckedIn)]
    [InlineData(JobStatuses.EstimatePending)]
    [InlineData(JobStatuses.AwaitingApproval)]
    [InlineData(JobStatuses.Cancelled)]
    [InlineData(JobStatuses.Deleted)]
    public async Task TransitionStatusAsync_JobNotYetApprovedOrAbandoned_ReturnsJobNotApprovedOutcome_NeverTransitions(string jobStatus)
    {
        var tenant = new FakeCurrentTenant { Role = "owner" };
        var (jobsRead, job) = MakeActivatedJobsRead(tenant.GarageId, jobStatus);
        var task = MakeTask(tenant.GarageId, RepairTaskStatuses.Pending, jobId: job.Id);
        var repo = new FakeRepairTaskMutationRepository { RepairTask = task };
        var service = new RepairTaskService(repo, jobsRead, tenant);

        var result = await service.TransitionStatusAsync(task.Id, RepairTaskStatuses.InProgress);

        Assert.Equal(RepairTaskMutationOutcome.JobNotApproved, result.Outcome);
        Assert.Equal(0, repo.TransitionCallCount);
    }

    [Fact]
    public async Task TransitionStatusAsync_ParentJobRowMissing_ReturnsJobNotApprovedOutcome_FailsClosed()
    {
        // Defensive: the parent Job row cannot legitimately disappear (FK-enforced), but the
        // gate must fail closed, not throw an unhandled null-reference, if it ever did.
        var tenant = new FakeCurrentTenant { Role = "owner" };
        var task = MakeTask(tenant.GarageId, RepairTaskStatuses.Pending);
        var repo = new FakeRepairTaskMutationRepository { RepairTask = task };
        var service = new RepairTaskService(repo, new FakeJobQueryRepository { Job = null }, tenant);

        var result = await service.TransitionStatusAsync(task.Id, RepairTaskStatuses.InProgress);

        Assert.Equal(RepairTaskMutationOutcome.JobNotApproved, result.Outcome);
        Assert.Equal(0, repo.TransitionCallCount);
    }

    // ---- Transition table + role/ownership gating --------------------------------------

    [Theory]
    [InlineData(RepairTaskStatuses.Pending, RepairTaskStatuses.Completed)] // skip-ahead
    [InlineData(RepairTaskStatuses.Completed, RepairTaskStatuses.InProgress)] // terminal
    [InlineData(RepairTaskStatuses.Cancelled, RepairTaskStatuses.InProgress)] // terminal
    public async Task TransitionStatusAsync_IllegalTransition_ThrowsInvalidTransitionException_BeforeRoleCheck(
        string from, string to)
    {
        var tenant = new FakeCurrentTenant { Role = "mechanic" }; // would ALSO fail the role check for some of these
        var (jobsRead, job) = MakeActivatedJobsRead(tenant.GarageId);
        var task = MakeTask(tenant.GarageId, from, tenant.UserId, job.Id);
        var repo = new FakeRepairTaskMutationRepository { RepairTask = task };
        var service = new RepairTaskService(repo, jobsRead, tenant);

        var ex = await Assert.ThrowsAsync<InvalidRepairTaskStatusTransitionException>(
            () => service.TransitionStatusAsync(task.Id, to));

        Assert.Equal(from, ex.FromStatus);
        Assert.Equal(to, ex.AttemptedStatus);
        Assert.Equal(0, repo.TransitionCallCount);
    }

    [Fact]
    public async Task TransitionStatusAsync_MechanicOwnTask_CanStart()
    {
        var tenant = new FakeCurrentTenant { Role = "mechanic" };
        var (jobsRead, job) = MakeActivatedJobsRead(tenant.GarageId);
        var task = MakeTask(tenant.GarageId, RepairTaskStatuses.Pending, tenant.UserId, job.Id);
        var repo = new FakeRepairTaskMutationRepository { RepairTask = task };
        var service = new RepairTaskService(repo, jobsRead, tenant);

        var result = await service.TransitionStatusAsync(task.Id, RepairTaskStatuses.InProgress);

        Assert.Equal(RepairTaskMutationOutcome.Ok, result.Outcome);
        Assert.Equal(1, repo.TransitionCallCount);
    }

    [Fact]
    public async Task TransitionStatusAsync_MechanicOwnTask_CanComplete()
    {
        var tenant = new FakeCurrentTenant { Role = "mechanic" };
        var (jobsRead, job) = MakeActivatedJobsRead(tenant.GarageId);
        var task = MakeTask(tenant.GarageId, RepairTaskStatuses.InProgress, tenant.UserId, job.Id);
        var repo = new FakeRepairTaskMutationRepository { RepairTask = task };
        var service = new RepairTaskService(repo, jobsRead, tenant);

        var result = await service.TransitionStatusAsync(task.Id, RepairTaskStatuses.Completed);

        Assert.Equal(RepairTaskMutationOutcome.Ok, result.Outcome);
    }

    [Fact]
    public async Task TransitionStatusAsync_MechanicNotOwnTask_ThrowsRolePermissionException_ServerSideCheck()
    {
        // The core server-authoritative check: AssignedMechanicId is compared against
        // ICurrentTenant.UserId -- a different mechanic (even with a valid mechanic-role
        // token) can never start/complete someone else's assigned task.
        var tenant = new FakeCurrentTenant { Role = "mechanic" };
        var someoneElse = Guid.NewGuid();
        var (jobsRead, job) = MakeActivatedJobsRead(tenant.GarageId);
        var task = MakeTask(tenant.GarageId, RepairTaskStatuses.Pending, someoneElse, job.Id);
        var repo = new FakeRepairTaskMutationRepository { RepairTask = task };
        var service = new RepairTaskService(repo, jobsRead, tenant);

        await Assert.ThrowsAsync<RolePermissionException>(
            () => service.TransitionStatusAsync(task.Id, RepairTaskStatuses.InProgress));
        Assert.Equal(0, repo.TransitionCallCount);
    }

    [Fact]
    public async Task TransitionStatusAsync_UnassignedTask_MechanicCannotStart()
    {
        var tenant = new FakeCurrentTenant { Role = "mechanic" };
        var (jobsRead, job) = MakeActivatedJobsRead(tenant.GarageId);
        var task = MakeTask(tenant.GarageId, RepairTaskStatuses.Pending, assignedMechanicId: null, jobId: job.Id);
        var repo = new FakeRepairTaskMutationRepository { RepairTask = task };
        var service = new RepairTaskService(repo, jobsRead, tenant);

        await Assert.ThrowsAsync<RolePermissionException>(
            () => service.TransitionStatusAsync(task.Id, RepairTaskStatuses.InProgress));
    }

    [Fact]
    public async Task TransitionStatusAsync_MechanicCannotCancel_EvenOwnTask()
    {
        var tenant = new FakeCurrentTenant { Role = "mechanic" };
        var (jobsRead, job) = MakeActivatedJobsRead(tenant.GarageId);
        var task = MakeTask(tenant.GarageId, RepairTaskStatuses.InProgress, tenant.UserId, job.Id);
        var repo = new FakeRepairTaskMutationRepository { RepairTask = task };
        var service = new RepairTaskService(repo, jobsRead, tenant);

        await Assert.ThrowsAsync<RolePermissionException>(
            () => service.TransitionStatusAsync(task.Id, RepairTaskStatuses.Cancelled));
    }

    [Theory]
    [InlineData("manager")]
    [InlineData("owner")]
    public async Task TransitionStatusAsync_ManagerOrOwner_CanCancelAnyTask_RegardlessOfAssignment(string role)
    {
        var tenant = new FakeCurrentTenant { Role = role };
        var (jobsRead, job) = MakeActivatedJobsRead(tenant.GarageId);
        var task = MakeTask(tenant.GarageId, RepairTaskStatuses.InProgress, Guid.NewGuid(), job.Id);
        var repo = new FakeRepairTaskMutationRepository { RepairTask = task };
        var service = new RepairTaskService(repo, jobsRead, tenant);

        var result = await service.TransitionStatusAsync(task.Id, RepairTaskStatuses.Cancelled);

        Assert.Equal(RepairTaskMutationOutcome.Ok, result.Outcome);
    }

    [Theory]
    [InlineData("advisor")]
    [InlineData("accountant")]
    public async Task TransitionStatusAsync_AdvisorOrAccountant_NeverAuthorizedToMutate(string role)
    {
        var tenant = new FakeCurrentTenant { Role = role };
        var (jobsRead, job) = MakeActivatedJobsRead(tenant.GarageId);
        var task = MakeTask(tenant.GarageId, RepairTaskStatuses.Pending, jobId: job.Id);
        var repo = new FakeRepairTaskMutationRepository { RepairTask = task };
        var service = new RepairTaskService(repo, jobsRead, tenant);

        await Assert.ThrowsAsync<RolePermissionException>(
            () => service.TransitionStatusAsync(task.Id, RepairTaskStatuses.InProgress));
        Assert.Equal(0, repo.TransitionCallCount);
    }

    [Fact]
    public async Task TransitionStatusAsync_ConcurrencyConflict_ReturnsConflictOutcome_NotAnException()
    {
        var tenant = new FakeCurrentTenant { Role = "owner" };
        var (jobsRead, job) = MakeActivatedJobsRead(tenant.GarageId);
        var task = MakeTask(tenant.GarageId, RepairTaskStatuses.Pending, jobId: job.Id);
        var repo = new FakeRepairTaskMutationRepository { RepairTask = task, ThrowConcurrencyConflict = true };
        var service = new RepairTaskService(repo, jobsRead, tenant);

        var result = await service.TransitionStatusAsync(task.Id, RepairTaskStatuses.InProgress);

        Assert.Equal(RepairTaskMutationOutcome.Conflict, result.Outcome);
    }

    [Fact]
    public async Task TransitionStatusAsync_NotFound_ReturnsNotFoundOutcome_NeverCallsRepositoryWrite()
    {
        var tenant = new FakeCurrentTenant();
        var repo = new FakeRepairTaskMutationRepository { RepairTask = null };
        var service = new RepairTaskService(repo, new FakeJobQueryRepository(), tenant);

        var result = await service.TransitionStatusAsync(Guid.NewGuid(), RepairTaskStatuses.InProgress);

        Assert.Equal(RepairTaskMutationOutcome.NotFound, result.Outcome);
        Assert.Equal(0, repo.TransitionCallCount);
    }

    [Fact]
    public async Task TransitionStatusAsync_PauseThenResume_BothAllowed_ForOwner()
    {
        var tenant = new FakeCurrentTenant { Role = "owner" };
        var (jobsRead, job) = MakeActivatedJobsRead(tenant.GarageId);
        var task = MakeTask(tenant.GarageId, RepairTaskStatuses.InProgress, jobId: job.Id);
        var repo = new FakeRepairTaskMutationRepository { RepairTask = task };
        var service = new RepairTaskService(repo, jobsRead, tenant);

        var paused = await service.TransitionStatusAsync(task.Id, RepairTaskStatuses.Paused);
        Assert.Equal(RepairTaskMutationOutcome.Ok, paused.Outcome);

        var resumed = await service.TransitionStatusAsync(task.Id, RepairTaskStatuses.InProgress);
        Assert.Equal(RepairTaskMutationOutcome.Ok, resumed.Outcome);
    }
}
