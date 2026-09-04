using GarageOS.Application.Abstractions;
using GarageOS.Application.Common;
using GarageOS.Application.JobParts;
using GarageOS.Domain.Common;
using GarageOS.Domain.Entities;

namespace GarageOS.Tests.Unit.JobParts;

/// <summary>
/// P2-WP5. Pure unit tests for JobPartService's transition table + role gating + check
/// ordering, against hand-rolled in-memory fakes -- mirrors RepairTaskServiceTests'/
/// JobStatusServiceTests' exact style/rationale.
///
/// QA-remediation (BLOCKER B1): every test that exercises TransitionStatusAsync now seeds a
/// matching, activated (JobStatuses.InProgress by default) Job into FakeJobQueryRepository --
/// see RepairTaskServiceTests' identical remediation note for the full rationale.
///
/// QA-remediation (CRITICAL C1): Create/UpdateFields role coverage below now matches the
/// approved permission matrix exactly -- Advisor/Manager/Owner may add/edit; Mechanic and
/// Accountant may not. The previously-wrong "Advisor is forbidden, Mechanic is allowed" tests
/// have been rewritten (not merely renamed) to their correct expectations.
/// </summary>
public class JobPartServiceTests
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
            throw new NotSupportedException("Not exercised by JobPartServiceTests.");

        public Task<FloorBoardResult> GetFloorBoardAsync(CancellationToken ct = default) =>
            throw new NotSupportedException("Not exercised by JobPartServiceTests.");
    }

    private sealed class FakeJobPartMutationRepository : IJobPartMutationRepository
    {
        public JobPart? JobPart { get; set; }
        public bool ThrowConcurrencyConflict { get; set; }
        public int TransitionCallCount { get; private set; }
        public int UpdateFieldsCallCount { get; private set; }
        public int InsertCallCount { get; private set; }
        public string? LastReturnReason { get; private set; }

        public Task<JobPart?> FindByIdAsync(Guid jobPartId, CancellationToken ct = default) =>
            Task.FromResult(JobPart is not null && JobPart.Id == jobPartId ? JobPart : null);

        public Task<IReadOnlyList<JobPart>> ListByJobIdAsync(Guid jobId, CancellationToken ct = default) =>
            throw new NotSupportedException("Not exercised by JobPartServiceTests.");

        public Task<JobPart> InsertAsync(JobPart jobPart, CancellationToken ct = default)
        {
            InsertCallCount++;
            JobPart = jobPart;
            return Task.FromResult(jobPart);
        }

        public Task<JobPart> UpdateFieldsAsync(Guid jobPartId, UpdateJobPartFields fields, CancellationToken ct = default)
        {
            UpdateFieldsCallCount++;
            if (ThrowConcurrencyConflict)
            {
                throw new JobPartConcurrencyConflictException(jobPartId);
            }

            JobPart!.Name = fields.Name;
            JobPart.Quantity = fields.Quantity;
            return Task.FromResult(JobPart);
        }

        public Task<JobPart> TransitionStatusAsync(
            Guid jobPartId, string fromStatus, string toStatus, string? returnReason, string? issueNote,
            CancellationToken ct = default)
        {
            TransitionCallCount++;
            LastReturnReason = returnReason;
            if (ThrowConcurrencyConflict)
            {
                throw new JobPartConcurrencyConflictException(jobPartId);
            }

            JobPart!.Status = toStatus;
            return Task.FromResult(JobPart);
        }
    }

    private static JobPart MakePart(Guid garageId, string status, Guid? jobId = null) => new()
    {
        GarageId = garageId,
        JobId = jobId ?? Guid.NewGuid(),
        Name = "Brake pad set",
        Status = status,
        Quantity = 1,
        UnitCost = 10m,
        UnitPrice = 20m,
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

    private static CreateJobPartFields ValidCreateFields(Guid jobId) =>
        new(jobId, "Brake pad set", "BP-100", null, null, 1, 10m, 20m, "garage");

    // ---- Create: Advisor/Manager/Owner may add; Mechanic/Accountant may not (C1) --------

    [Fact]
    public async Task CreateAsync_JobNotFound_ReturnsJobNotFoundOutcome_NeverInserts()
    {
        var tenant = new FakeCurrentTenant { Role = "owner" };
        var jobsRead = new FakeJobQueryRepository { Job = null };
        var repo = new FakeJobPartMutationRepository();
        var service = new JobPartService(repo, jobsRead, tenant);

        var result = await service.CreateAsync(ValidCreateFields(Guid.NewGuid()));

        Assert.Equal(JobPartMutationOutcome.JobNotFound, result.Outcome);
        Assert.Equal(0, repo.InsertCallCount);
    }

    [Fact]
    public async Task CreateAsync_CrossTenantJob_ThrowsTenantOwnershipException()
    {
        var tenant = new FakeCurrentTenant();
        var job = MakeJob(Guid.NewGuid());
        var jobsRead = new FakeJobQueryRepository { Job = job };
        var repo = new FakeJobPartMutationRepository();
        var service = new JobPartService(repo, jobsRead, tenant);

        await Assert.ThrowsAsync<TenantOwnershipException>(
            () => service.CreateAsync(ValidCreateFields(job.Id)));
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
        var repo = new FakeJobPartMutationRepository();
        var service = new JobPartService(repo, jobsRead, tenant);

        var result = await service.CreateAsync(ValidCreateFields(job.Id));

        Assert.Equal(JobPartMutationOutcome.JobNotApproved, result.Outcome);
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
        var repo = new FakeJobPartMutationRepository();
        var service = new JobPartService(repo, jobsRead, tenant);

        var result = await service.CreateAsync(ValidCreateFields(job.Id));

        Assert.Equal(JobPartMutationOutcome.Ok, result.Outcome);
        Assert.Equal(1, repo.InsertCallCount);
    }

    [Theory]
    [InlineData("mechanic")]
    [InlineData("accountant")]
    public async Task CreateAsync_MechanicOrAccountant_ThrowsRolePermissionException_NeverInserts(string role)
    {
        var tenant = new FakeCurrentTenant { Role = role };
        var job = MakeJob(tenant.GarageId);
        var jobsRead = new FakeJobQueryRepository { Job = job };
        var repo = new FakeJobPartMutationRepository();
        var service = new JobPartService(repo, jobsRead, tenant);

        await Assert.ThrowsAsync<RolePermissionException>(
            () => service.CreateAsync(ValidCreateFields(job.Id)));
        Assert.Equal(0, repo.InsertCallCount);
    }

    [Theory]
    [InlineData("advisor")]
    [InlineData("manager")]
    [InlineData("owner")]
    public async Task CreateAsync_AdvisorManagerOrOwner_Succeeds_StatusDefaultsToNeeded(string role)
    {
        var tenant = new FakeCurrentTenant { Role = role };
        var job = MakeJob(tenant.GarageId);
        var jobsRead = new FakeJobQueryRepository { Job = job };
        var repo = new FakeJobPartMutationRepository();
        var service = new JobPartService(repo, jobsRead, tenant);

        var result = await service.CreateAsync(ValidCreateFields(job.Id));

        Assert.Equal(JobPartMutationOutcome.Ok, result.Outcome);
        Assert.Equal(JobPartStatuses.Needed, result.JobPart!.Status);
    }

    [Fact]
    public async Task CreateAsync_ZeroQuantity_ReturnsInvalidFields_NeverInserts()
    {
        var tenant = new FakeCurrentTenant { Role = "owner" };
        var job = MakeJob(tenant.GarageId);
        var jobsRead = new FakeJobQueryRepository { Job = job };
        var repo = new FakeJobPartMutationRepository();
        var service = new JobPartService(repo, jobsRead, tenant);

        var result = await service.CreateAsync(new CreateJobPartFields(
            job.Id, "Brake pad set", null, null, null, 0, 10m, 20m, "garage"));

        Assert.Equal(JobPartMutationOutcome.InvalidFields, result.Outcome);
        Assert.Equal(0, repo.InsertCallCount);
    }

    // ---- UpdateFields: same CreateEditRoles as Create (C1) ------------------------------

    [Theory]
    [InlineData("mechanic")]
    [InlineData("accountant")]
    public async Task UpdateFieldsAsync_MechanicOrAccountantRole_ThrowsRolePermissionException(string role)
    {
        var tenant = new FakeCurrentTenant { Role = role };
        var part = MakePart(tenant.GarageId, JobPartStatuses.Needed);
        var repo = new FakeJobPartMutationRepository { JobPart = part };
        var service = new JobPartService(repo, new FakeJobQueryRepository(), tenant);

        await Assert.ThrowsAsync<RolePermissionException>(() => service.UpdateFieldsAsync(
            part.Id, new UpdateJobPartFields("New name", null, 1, 10m, 20m)));
        Assert.Equal(0, repo.UpdateFieldsCallCount);
    }

    [Fact]
    public async Task UpdateFieldsAsync_AdvisorRole_Succeeds()
    {
        var tenant = new FakeCurrentTenant { Role = "advisor" };
        var part = MakePart(tenant.GarageId, JobPartStatuses.Needed);
        var repo = new FakeJobPartMutationRepository { JobPart = part };
        var service = new JobPartService(repo, new FakeJobQueryRepository(), tenant);

        var result = await service.UpdateFieldsAsync(
            part.Id, new UpdateJobPartFields("New name", null, 2, 10m, 20m));

        Assert.Equal(JobPartMutationOutcome.Ok, result.Outcome);
        Assert.Equal("New name", result.JobPart!.Name);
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
        var part = MakePart(tenant.GarageId, JobPartStatuses.Needed, job.Id);
        var repo = new FakeJobPartMutationRepository { JobPart = part };
        var service = new JobPartService(repo, jobsRead, tenant);

        var result = await service.TransitionStatusAsync(part.Id, JobPartStatuses.Ordered, null, null);

        Assert.Equal(JobPartMutationOutcome.JobNotApproved, result.Outcome);
        Assert.Equal(0, repo.TransitionCallCount);
    }

    [Fact]
    public async Task TransitionStatusAsync_ParentJobRowMissing_ReturnsJobNotApprovedOutcome_FailsClosed()
    {
        var tenant = new FakeCurrentTenant { Role = "owner" };
        var part = MakePart(tenant.GarageId, JobPartStatuses.Needed);
        var repo = new FakeJobPartMutationRepository { JobPart = part };
        var service = new JobPartService(repo, new FakeJobQueryRepository { Job = null }, tenant);

        var result = await service.TransitionStatusAsync(part.Id, JobPartStatuses.Ordered, null, null);

        Assert.Equal(JobPartMutationOutcome.JobNotApproved, result.Outcome);
        Assert.Equal(0, repo.TransitionCallCount);
    }

    // ---- Transition table ---------------------------------------------------------------

    [Theory]
    [InlineData(JobPartStatuses.Needed, JobPartStatuses.Installed)] // skip-ahead
    [InlineData(JobPartStatuses.Installed, JobPartStatuses.Needed)] // backwards, not via issue/return
    [InlineData(JobPartStatuses.Returned, JobPartStatuses.Ordered)] // terminal
    public async Task TransitionStatusAsync_IllegalTransition_ThrowsInvalidTransitionException(string from, string to)
    {
        var tenant = new FakeCurrentTenant { Role = "owner" };
        var (jobsRead, job) = MakeActivatedJobsRead(tenant.GarageId);
        var part = MakePart(tenant.GarageId, from, job.Id);
        var repo = new FakeJobPartMutationRepository { JobPart = part };
        var service = new JobPartService(repo, jobsRead, tenant);

        var ex = await Assert.ThrowsAsync<InvalidJobPartStatusTransitionException>(
            () => service.TransitionStatusAsync(part.Id, to, null, null));

        Assert.Equal(from, ex.FromStatus);
        Assert.Equal(to, ex.AttemptedStatus);
        Assert.Equal(0, repo.TransitionCallCount);
    }

    [Theory]
    [InlineData("mechanic")]
    [InlineData("manager")]
    [InlineData("owner")]
    public async Task TransitionStatusAsync_OrdinaryTransition_MechanicManagerOwnerAllowed(string role)
    {
        var tenant = new FakeCurrentTenant { Role = role };
        var (jobsRead, job) = MakeActivatedJobsRead(tenant.GarageId);
        var part = MakePart(tenant.GarageId, JobPartStatuses.Needed, job.Id);
        var repo = new FakeJobPartMutationRepository { JobPart = part };
        var service = new JobPartService(repo, jobsRead, tenant);

        var result = await service.TransitionStatusAsync(part.Id, JobPartStatuses.Ordered, null, null);

        Assert.Equal(JobPartMutationOutcome.Ok, result.Outcome);
    }

    [Theory]
    [InlineData("advisor")]
    [InlineData("accountant")]
    public async Task TransitionStatusAsync_AdvisorOrAccountant_NeverAuthorizedToMutate(string role)
    {
        var tenant = new FakeCurrentTenant { Role = role };
        var (jobsRead, job) = MakeActivatedJobsRead(tenant.GarageId);
        var part = MakePart(tenant.GarageId, JobPartStatuses.Needed, job.Id);
        var repo = new FakeJobPartMutationRepository { JobPart = part };
        var service = new JobPartService(repo, jobsRead, tenant);

        await Assert.ThrowsAsync<RolePermissionException>(
            () => service.TransitionStatusAsync(part.Id, JobPartStatuses.Ordered, null, null));
        Assert.Equal(0, repo.TransitionCallCount);
    }

    [Fact]
    public async Task TransitionStatusAsync_ToReturned_WithoutReturnReason_ReturnsMissingReturnReasonOutcome()
    {
        var tenant = new FakeCurrentTenant { Role = "owner" };
        var (jobsRead, job) = MakeActivatedJobsRead(tenant.GarageId);
        var part = MakePart(tenant.GarageId, JobPartStatuses.Arrived, job.Id);
        var repo = new FakeJobPartMutationRepository { JobPart = part };
        var service = new JobPartService(repo, jobsRead, tenant);

        var result = await service.TransitionStatusAsync(part.Id, JobPartStatuses.Returned, null, null);

        Assert.Equal(JobPartMutationOutcome.MissingReturnReason, result.Outcome);
        Assert.Equal(0, repo.TransitionCallCount);
    }

    [Fact]
    public async Task TransitionStatusAsync_ToReturned_WithReturnReason_ByOwner_Succeeds()
    {
        var tenant = new FakeCurrentTenant { Role = "owner" };
        var (jobsRead, job) = MakeActivatedJobsRead(tenant.GarageId);
        var part = MakePart(tenant.GarageId, JobPartStatuses.Arrived, job.Id);
        var repo = new FakeJobPartMutationRepository { JobPart = part };
        var service = new JobPartService(repo, jobsRead, tenant);

        var result = await service.TransitionStatusAsync(part.Id, JobPartStatuses.Returned, "Wrong size", null);

        Assert.Equal(JobPartMutationOutcome.Ok, result.Outcome);
        Assert.Equal("Wrong size", repo.LastReturnReason);
    }

    [Fact]
    public async Task TransitionStatusAsync_ToReturned_ByMechanic_IsDenied_EvenWithReturnReason()
    {
        // The "approved returned branch" (P2-WP5 brief) -- Manager/Owner only.
        var tenant = new FakeCurrentTenant { Role = "mechanic" };
        var (jobsRead, job) = MakeActivatedJobsRead(tenant.GarageId);
        var part = MakePart(tenant.GarageId, JobPartStatuses.Arrived, job.Id);
        var repo = new FakeJobPartMutationRepository { JobPart = part };
        var service = new JobPartService(repo, jobsRead, tenant);

        await Assert.ThrowsAsync<RolePermissionException>(
            () => service.TransitionStatusAsync(part.Id, JobPartStatuses.Returned, "Wrong size", null));
        Assert.Equal(0, repo.TransitionCallCount);
    }

    [Theory]
    [InlineData(JobPartStatuses.Ordered, JobPartStatuses.IssueWrongPart)]
    [InlineData(JobPartStatuses.Arrived, JobPartStatuses.IssueDamaged)]
    public async Task TransitionStatusAsync_FlagIssue_MechanicAllowed(string from, string to)
    {
        var tenant = new FakeCurrentTenant { Role = "mechanic" };
        var (jobsRead, job) = MakeActivatedJobsRead(tenant.GarageId);
        var part = MakePart(tenant.GarageId, from, job.Id);
        var repo = new FakeJobPartMutationRepository { JobPart = part };
        var service = new JobPartService(repo, jobsRead, tenant);

        var result = await service.TransitionStatusAsync(part.Id, to, null, "Received the wrong bracket");

        Assert.Equal(JobPartMutationOutcome.Ok, result.Outcome);
    }

    [Theory]
    [InlineData(JobPartStatuses.IssueWrongPart, JobPartStatuses.Searching)]
    [InlineData(JobPartStatuses.IssueDamaged, JobPartStatuses.Ordered)]
    public async Task TransitionStatusAsync_ResolveIssue_MechanicDenied_ManagerOwnerAllowed(string from, string to)
    {
        var mechanic = new FakeCurrentTenant { Role = "mechanic" };
        var (mechanicJobsRead, mechanicJob) = MakeActivatedJobsRead(mechanic.GarageId);
        var mechanicPart = MakePart(mechanic.GarageId, from, mechanicJob.Id);
        var mechanicRepo = new FakeJobPartMutationRepository { JobPart = mechanicPart };
        var mechanicService = new JobPartService(mechanicRepo, mechanicJobsRead, mechanic);

        await Assert.ThrowsAsync<RolePermissionException>(
            () => mechanicService.TransitionStatusAsync(mechanicPart.Id, to, null, null));
        Assert.Equal(0, mechanicRepo.TransitionCallCount);

        var owner = new FakeCurrentTenant { Role = "owner" };
        var (ownerJobsRead, ownerJob) = MakeActivatedJobsRead(owner.GarageId);
        var ownerPart = MakePart(owner.GarageId, from, ownerJob.Id);
        var ownerRepo = new FakeJobPartMutationRepository { JobPart = ownerPart };
        var ownerService = new JobPartService(ownerRepo, ownerJobsRead, owner);

        var result = await ownerService.TransitionStatusAsync(ownerPart.Id, to, null, null);
        Assert.Equal(JobPartMutationOutcome.Ok, result.Outcome);
    }

    [Fact]
    public async Task TransitionStatusAsync_ConcurrencyConflict_ReturnsConflictOutcome_NotAnException()
    {
        var tenant = new FakeCurrentTenant { Role = "owner" };
        var (jobsRead, job) = MakeActivatedJobsRead(tenant.GarageId);
        var part = MakePart(tenant.GarageId, JobPartStatuses.Needed, job.Id);
        var repo = new FakeJobPartMutationRepository { JobPart = part, ThrowConcurrencyConflict = true };
        var service = new JobPartService(repo, jobsRead, tenant);

        var result = await service.TransitionStatusAsync(part.Id, JobPartStatuses.Ordered, null, null);

        Assert.Equal(JobPartMutationOutcome.Conflict, result.Outcome);
    }

    [Fact]
    public async Task TransitionStatusAsync_NotFound_ReturnsNotFoundOutcome_NeverCallsRepositoryWrite()
    {
        var tenant = new FakeCurrentTenant();
        var repo = new FakeJobPartMutationRepository { JobPart = null };
        var service = new JobPartService(repo, new FakeJobQueryRepository(), tenant);

        var result = await service.TransitionStatusAsync(Guid.NewGuid(), JobPartStatuses.Ordered, null, null);

        Assert.Equal(JobPartMutationOutcome.NotFound, result.Outcome);
        Assert.Equal(0, repo.TransitionCallCount);
    }

    [Fact]
    public async Task TransitionStatusAsync_FullForwardChain_EachStepAllowed_ForOwner()
    {
        var tenant = new FakeCurrentTenant { Role = "owner" };
        var (jobsRead, job) = MakeActivatedJobsRead(tenant.GarageId);
        var chain = new[]
        {
            JobPartStatuses.Needed, JobPartStatuses.Searching, JobPartStatuses.Ordered,
            JobPartStatuses.Arrived, JobPartStatuses.Installed, JobPartStatuses.Returned,
        };

        for (var i = 0; i < chain.Length - 1; i++)
        {
            var part = MakePart(tenant.GarageId, chain[i], job.Id);
            var repo = new FakeJobPartMutationRepository { JobPart = part };
            var service = new JobPartService(repo, jobsRead, tenant);

            var returnReason = chain[i + 1] == JobPartStatuses.Returned ? "End of chain test" : null;
            var result = await service.TransitionStatusAsync(part.Id, chain[i + 1], returnReason, null);

            Assert.Equal(JobPartMutationOutcome.Ok, result.Outcome);
        }
    }
}
