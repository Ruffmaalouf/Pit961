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

        public Task<JobDisplayNames> GetDisplayNamesAsync(Guid garageId, Guid customerId, Guid vehicleId, Guid? primaryMechanicId, Guid? secondaryMechanicId, CancellationToken ct = default) =>
            throw new NotSupportedException("Not exercised.");

        public Task<FloorBoardResult> GetFloorBoardAsync(Guid? assignedToMechanicId, bool customerFirstNameOnly, CancellationToken ct = default) =>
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

        public Guid? LastRequiredAssignedMechanicId { get; private set; }

        public Task<RepairTask> TransitionStatusAsync(
            Guid repairTaskId, string fromStatus, string toStatus, CancellationToken ct = default,
            Guid? requiredAssignedMechanicId = null)
        {
            LastRequiredAssignedMechanicId = requiredAssignedMechanicId;
            TransitionCallCount++;
            if (ThrowConcurrencyConflict)
            {
                throw new RepairTaskConcurrencyConflictException(repairTaskId);
            }

            RepairTask!.Status = toStatus;
            return Task.FromResult(RepairTask);
        }
    }

    /// <summary>Fix round: the job-status write side used by the approved -> in_progress
    /// auto-advance (records every call; mirrors JobStatusServiceTests' fake).</summary>
    private sealed class FakeJobMutationRepository : IJobMutationRepository
    {
        public Job? Job { get; set; }
        public bool ThrowConcurrencyConflict { get; set; }
        public List<(string From, string To, string? Reason)> Transitions { get; } = [];

        public Task<Job?> FindByIdAsync(Guid jobId, CancellationToken ct = default) =>
            Task.FromResult(Job is not null && Job.Id == jobId ? Job : null);

        public Task<string> AllocateNextJobNumberAsync(Guid garageId, CancellationToken ct = default) =>
            throw new NotSupportedException();

        public Task<Job> InsertAsync(Job job, CancellationToken ct = default) => throw new NotSupportedException();

        public Task UpdateIntakeDetailsAsync(Guid jobId, GarageOS.Application.Jobs.UpdateJobIntakeFields fields, CancellationToken ct = default) =>
            throw new NotSupportedException();

        public Task<Job> TransitionStatusAsync(
            Guid jobId, string fromStatus, string toStatus, Guid actorId, string actorRole, string? reason, CancellationToken ct = default)
        {
            if (ThrowConcurrencyConflict)
            {
                throw new JobConcurrencyConflictException(jobId);
            }
            Transitions.Add((fromStatus, toStatus, reason));
            Job!.Status = toStatus;
            return Task.FromResult(Job);
        }
    }

    private sealed class InlineUnitOfWork : IUnitOfWork
    {
        public int Calls { get; private set; }

        public Task<T> ExecuteInTransactionAsync<T>(Func<CancellationToken, Task<T>> work, CancellationToken ct = default)
        {
            Calls++;
            return work(ct);
        }
    }

    private static RepairTaskService NewService(
        IRepairTaskMutationRepository repo, IJobQueryRepository jobsRead, IUserQueryRepository usersRead,
        ICurrentTenant tenant, FakeJobMutationRepository? jobsWrite = null, InlineUnitOfWork? uow = null,
        FakeJobAssignmentQueryRepository? assignments = null) =>
        new(repo, jobsRead, usersRead, tenant,
            new GarageOS.Application.Jobs.JobStatusService(
                jobsWrite ?? new FakeJobMutationRepository(), new FakeEstimateQueryRepository(),
                new FakeInvoiceQueryRepository(), new FakeRepairTaskQueryRepository(), tenant, TestScopes.AllAssigned(tenant)),
            uow ?? new InlineUnitOfWork(),
            TestScopes.With(assignments ?? new FakeJobAssignmentQueryRepository(), tenant));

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
        var service = NewService(repo, jobsRead, new FakeUserQueryRepository(), tenant);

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
        var service = NewService(repo, jobsRead, new FakeUserQueryRepository(), tenant);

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
        var service = NewService(repo, jobsRead, new FakeUserQueryRepository(), tenant);

        var result = await service.CreateAsync(
            new CreateRepairTaskFields(job.Id, "Replace pads", null, null, false, null, null, 0));

        Assert.Equal(RepairTaskMutationOutcome.JobNotApproved, result.Outcome);
        Assert.Equal(0, repo.InsertCallCount);
    }

    [Theory]
    [InlineData(JobStatuses.Approved)]
    [InlineData(JobStatuses.InProgress)]
    [InlineData(JobStatuses.Completed)]
    public async Task CreateAsync_JobApprovedOrLater_Succeeds(string jobStatus)
    {
        var tenant = new FakeCurrentTenant { Role = "owner" };
        var job = MakeJob(tenant.GarageId, jobStatus);
        var jobsRead = new FakeJobQueryRepository { Job = job };
        var repo = new FakeRepairTaskMutationRepository();
        var service = NewService(repo, jobsRead, new FakeUserQueryRepository(), tenant);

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
        var service = NewService(repo, jobsRead, new FakeUserQueryRepository(), tenant);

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
        var service = NewService(repo, jobsRead, new FakeUserQueryRepository(), tenant);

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
        var service = NewService(repo, new FakeJobQueryRepository(), new FakeUserQueryRepository(), tenant);

        await Assert.ThrowsAsync<RolePermissionException>(() => service.UpdateFieldsAsync(
            task.Id, new UpdateRepairTaskFields("New name", null, tenant.UserId, false, null, null, 0)));
        Assert.Equal(0, repo.UpdateFieldsCallCount);
    }

    [Fact]
    public async Task UpdateFieldsAsync_ManagerRole_Succeeds()
    {
        var tenant = new FakeCurrentTenant { Role = "manager" };
        // Fix round: UpdateFields now applies the job-state gate, so the parent job is seeded.
        var (jobsRead, job) = MakeActivatedJobsRead(tenant.GarageId);
        var task = MakeTask(tenant.GarageId, RepairTaskStatuses.Pending, jobId: job.Id);
        var repo = new FakeRepairTaskMutationRepository { RepairTask = task };
        var service = NewService(repo, jobsRead, new FakeUserQueryRepository(), tenant);

        var result = await service.UpdateFieldsAsync(
            task.Id, new UpdateRepairTaskFields("New name", null, null, false, null, null, 0));

        Assert.Equal(RepairTaskMutationOutcome.Ok, result.Outcome);
        Assert.Equal("New name", result.RepairTask!.Name);
    }

    // ---- Fix round (QA M3): task/part <-> job status coupling --------------------------

    [Theory]
    [InlineData(JobStatuses.Invoiced)]
    [InlineData(JobStatuses.Closed)]
    public async Task CreateAsync_OnInvoicedOrClosedJob_ReturnsJobInvoiced_NeverInserts(string jobStatus)
    {
        var tenant = new FakeCurrentTenant { Role = "owner" };
        var (jobsRead, job) = MakeActivatedJobsRead(tenant.GarageId, jobStatus);
        var repo = new FakeRepairTaskMutationRepository();
        var service = NewService(repo, jobsRead, new FakeUserQueryRepository(), tenant);

        var result = await service.CreateAsync(new CreateRepairTaskFields(job.Id, "Pads", null, null, false, null, null, 0));

        Assert.Equal(RepairTaskMutationOutcome.JobInvoiced, result.Outcome);
        Assert.Equal(0, repo.InsertCallCount);
    }

    [Theory]
    [InlineData(JobStatuses.Invoiced)]
    [InlineData(JobStatuses.Closed)]
    public async Task UpdateFieldsAndTransition_OnInvoicedOrClosedJob_ReturnJobInvoiced_NeverWrite(string jobStatus)
    {
        var tenant = new FakeCurrentTenant { Role = "owner" };
        var (jobsRead, job) = MakeActivatedJobsRead(tenant.GarageId, jobStatus);
        var task = MakeTask(tenant.GarageId, RepairTaskStatuses.InProgress, jobId: job.Id);
        var repo = new FakeRepairTaskMutationRepository { RepairTask = task };
        var service = NewService(repo, jobsRead, new FakeUserQueryRepository(), tenant);

        var edit = await service.UpdateFieldsAsync(task.Id, new UpdateRepairTaskFields("X", null, null, false, null, null, 0));
        var move = await service.TransitionStatusAsync(task.Id, RepairTaskStatuses.Completed);

        Assert.Equal(RepairTaskMutationOutcome.JobInvoiced, edit.Outcome);
        Assert.Equal(RepairTaskMutationOutcome.JobInvoiced, move.Outcome);
        Assert.Equal(0, repo.UpdateFieldsCallCount);
        Assert.Equal(0, repo.TransitionCallCount);
    }

    [Theory]
    [InlineData(RepairTaskStatuses.Completed)]
    [InlineData(RepairTaskStatuses.Cancelled)]
    public async Task UpdateFieldsAsync_CompletedOrCancelledTask_ReturnsTaskClosed_NeverWrites(string taskStatus)
    {
        var tenant = new FakeCurrentTenant { Role = "manager" };
        var (jobsRead, job) = MakeActivatedJobsRead(tenant.GarageId);
        var task = MakeTask(tenant.GarageId, taskStatus, jobId: job.Id);
        var repo = new FakeRepairTaskMutationRepository { RepairTask = task };
        var service = NewService(repo, jobsRead, new FakeUserQueryRepository(), tenant);

        var result = await service.UpdateFieldsAsync(task.Id, new UpdateRepairTaskFields("X", null, null, false, null, null, 0));

        Assert.Equal(RepairTaskMutationOutcome.TaskClosed, result.Outcome);
        Assert.Equal(0, repo.UpdateFieldsCallCount);
    }

    [Fact]
    public async Task UpdateFieldsAsync_NameTooLong_Throws400()
    {
        var tenant = new FakeCurrentTenant { Role = "manager" };
        var (jobsRead, job) = MakeActivatedJobsRead(tenant.GarageId);
        var task = MakeTask(tenant.GarageId, RepairTaskStatuses.Pending, jobId: job.Id);
        var repo = new FakeRepairTaskMutationRepository { RepairTask = task };
        var service = NewService(repo, jobsRead, new FakeUserQueryRepository(), tenant);

        var ex = await Assert.ThrowsAsync<RequestValidationException>(() => service.UpdateFieldsAsync(
            task.Id, new UpdateRepairTaskFields(new string('x', 201), null, null, false, null, null, 0)));

        Assert.Equal("Task name must be 200 characters or fewer.", ex.Title);
        Assert.Equal(0, repo.UpdateFieldsCallCount);
    }

    [Theory]
    [InlineData("owner", RepairTaskStatuses.Pending)]
    [InlineData("manager", RepairTaskStatuses.Paused)]
    public async Task TransitionStatusAsync_StartOnApprovedJob_AdvancesJobToInProgress_InOneUnitOfWork(string role, string from)
    {
        var tenant = new FakeCurrentTenant { Role = role };
        var (jobsRead, job) = MakeActivatedJobsRead(tenant.GarageId, JobStatuses.Approved);
        var jobsWrite = new FakeJobMutationRepository { Job = job };
        var uow = new InlineUnitOfWork();
        var task = MakeTask(tenant.GarageId, from, jobId: job.Id);
        var repo = new FakeRepairTaskMutationRepository { RepairTask = task };
        var service = NewService(repo, jobsRead, new FakeUserQueryRepository(), tenant, jobsWrite, uow);

        var result = await service.TransitionStatusAsync(task.Id, RepairTaskStatuses.InProgress);

        Assert.Equal(RepairTaskMutationOutcome.Ok, result.Outcome);
        Assert.Equal(1, uow.Calls);
        var t = Assert.Single(jobsWrite.Transitions);
        Assert.Equal((JobStatuses.Approved, JobStatuses.InProgress), (t.From, t.To));
        Assert.Contains("Replace brake pads", t.Reason);
    }

    [Theory]
    [InlineData("mechanic", true)]
    [InlineData("owner", false)]
    [InlineData("manager", false)]
    public async Task TransitionStatusAsync_OnlyAMechanicsWriteCarriesTheOwnTaskCheckToTheRepository(string role, bool expectsCheck)
    {
        var userId = Guid.NewGuid();
        var tenant = new FakeCurrentTenant { Role = role, UserId = userId };
        var (jobsRead, job) = MakeActivatedJobsRead(tenant.GarageId, JobStatuses.InProgress);
        var task = MakeTask(tenant.GarageId, RepairTaskStatuses.Pending, userId, job.Id);
        var repo = new FakeRepairTaskMutationRepository { RepairTask = task };
        var service = NewService(repo, jobsRead, new FakeUserQueryRepository(), tenant);

        var result = await service.TransitionStatusAsync(task.Id, RepairTaskStatuses.InProgress);

        Assert.Equal(RepairTaskMutationOutcome.Ok, result.Outcome);
        Assert.Equal(expectsCheck ? userId : null, repo.LastRequiredAssignedMechanicId);
    }

    [Fact]
    public async Task TransitionStatusAsync_MechanicStartsOwnTaskOnApprovedJob_AdvancesJob()
    {
        var mechanicId = Guid.NewGuid();
        var tenant = new FakeCurrentTenant { Role = "mechanic", UserId = mechanicId };
        var (jobsRead, job) = MakeActivatedJobsRead(tenant.GarageId, JobStatuses.Approved);
        var jobsWrite = new FakeJobMutationRepository { Job = job };
        var task = MakeTask(tenant.GarageId, RepairTaskStatuses.Pending, mechanicId, job.Id);
        var service = NewService(new FakeRepairTaskMutationRepository { RepairTask = task }, jobsRead,
            new FakeUserQueryRepository(), tenant, jobsWrite);

        var result = await service.TransitionStatusAsync(task.Id, RepairTaskStatuses.InProgress);

        Assert.Equal(RepairTaskMutationOutcome.Ok, result.Outcome);
        Assert.Equal(JobStatuses.InProgress, job.Status);
    }

    [Theory]
    [InlineData(JobStatuses.InProgress, RepairTaskStatuses.Pending, RepairTaskStatuses.InProgress)]
    [InlineData(JobStatuses.Approved, RepairTaskStatuses.Pending, RepairTaskStatuses.Cancelled)]
    [InlineData(JobStatuses.Completed, RepairTaskStatuses.Paused, RepairTaskStatuses.InProgress)]
    public async Task TransitionStatusAsync_NotAStartOnAnApprovedJob_LeavesJobAlone(string jobStatus, string from, string to)
    {
        var tenant = new FakeCurrentTenant { Role = "owner" };
        var (jobsRead, job) = MakeActivatedJobsRead(tenant.GarageId, jobStatus);
        var jobsWrite = new FakeJobMutationRepository { Job = job };
        var task = MakeTask(tenant.GarageId, from, jobId: job.Id);
        var service = NewService(new FakeRepairTaskMutationRepository { RepairTask = task }, jobsRead,
            new FakeUserQueryRepository(), tenant, jobsWrite);

        var result = await service.TransitionStatusAsync(task.Id, to);

        Assert.Equal(RepairTaskMutationOutcome.Ok, result.Outcome);
        Assert.Empty(jobsWrite.Transitions);
        Assert.Equal(jobStatus, job.Status);
    }

    [Fact]
    public async Task TransitionStatusAsync_StartOnApprovedJob_JobRaced_ReturnsConflict()
    {
        var tenant = new FakeCurrentTenant { Role = "owner" };
        var (jobsRead, job) = MakeActivatedJobsRead(tenant.GarageId, JobStatuses.Approved);
        var jobsWrite = new FakeJobMutationRepository { Job = job, ThrowConcurrencyConflict = true };
        var task = MakeTask(tenant.GarageId, RepairTaskStatuses.Pending, jobId: job.Id);
        var service = NewService(new FakeRepairTaskMutationRepository { RepairTask = task }, jobsRead,
            new FakeUserQueryRepository(), tenant, jobsWrite);

        var result = await service.TransitionStatusAsync(task.Id, RepairTaskStatuses.InProgress);

        Assert.Equal(RepairTaskMutationOutcome.Conflict, result.Outcome);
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
        var service = NewService(repo, jobsRead, new FakeUserQueryRepository(), tenant);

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
        var service = NewService(repo, new FakeJobQueryRepository { Job = null }, new FakeUserQueryRepository(), tenant);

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
        var service = NewService(repo, jobsRead, new FakeUserQueryRepository(), tenant);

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
        var service = NewService(repo, jobsRead, new FakeUserQueryRepository(), tenant);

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
        var service = NewService(repo, jobsRead, new FakeUserQueryRepository(), tenant);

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
        var service = NewService(repo, jobsRead, new FakeUserQueryRepository(), tenant);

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
        var service = NewService(repo, jobsRead, new FakeUserQueryRepository(), tenant);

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
        var service = NewService(repo, jobsRead, new FakeUserQueryRepository(), tenant);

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
        var service = NewService(repo, jobsRead, new FakeUserQueryRepository(), tenant);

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
        var service = NewService(repo, jobsRead, new FakeUserQueryRepository(), tenant);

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
        var service = NewService(repo, jobsRead, new FakeUserQueryRepository(), tenant);

        var result = await service.TransitionStatusAsync(task.Id, RepairTaskStatuses.InProgress);

        Assert.Equal(RepairTaskMutationOutcome.Conflict, result.Outcome);
    }

    [Fact]
    public async Task TransitionStatusAsync_NotFound_ReturnsNotFoundOutcome_NeverCallsRepositoryWrite()
    {
        var tenant = new FakeCurrentTenant();
        var repo = new FakeRepairTaskMutationRepository { RepairTask = null };
        var service = NewService(repo, new FakeJobQueryRepository(), new FakeUserQueryRepository(), tenant);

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
        var service = NewService(repo, jobsRead, new FakeUserQueryRepository(), tenant);

        var paused = await service.TransitionStatusAsync(task.Id, RepairTaskStatuses.Paused);
        Assert.Equal(RepairTaskMutationOutcome.Ok, paused.Outcome);

        var resumed = await service.TransitionStatusAsync(task.Id, RepairTaskStatuses.InProgress);
        Assert.Equal(RepairTaskMutationOutcome.Ok, resumed.Outcome);
    }
}
