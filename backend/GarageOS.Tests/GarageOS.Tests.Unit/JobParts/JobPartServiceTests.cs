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

        public Task<JobDisplayNames> GetDisplayNamesAsync(Guid garageId, Guid customerId, Guid vehicleId, Guid? primaryMechanicId, Guid? secondaryMechanicId, CancellationToken ct = default) =>
            throw new NotSupportedException("Not exercised.");

        public Task<FloorBoardResult> GetFloorBoardAsync(Guid? assignedToMechanicId, bool customerFirstNameOnly, CancellationToken ct = default) =>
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
        var service = new JobPartService(repo, jobsRead, tenant, TestScopes.AllAssigned(tenant));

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
        var service = new JobPartService(repo, jobsRead, tenant, TestScopes.AllAssigned(tenant));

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
        var service = new JobPartService(repo, jobsRead, tenant, TestScopes.AllAssigned(tenant));

        var result = await service.CreateAsync(ValidCreateFields(job.Id));

        Assert.Equal(JobPartMutationOutcome.JobNotApproved, result.Outcome);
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
        var repo = new FakeJobPartMutationRepository();
        var service = new JobPartService(repo, jobsRead, tenant, TestScopes.AllAssigned(tenant));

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
        var service = new JobPartService(repo, jobsRead, tenant, TestScopes.AllAssigned(tenant));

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
        var service = new JobPartService(repo, jobsRead, tenant, TestScopes.AllAssigned(tenant));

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
        var service = new JobPartService(repo, jobsRead, tenant, TestScopes.AllAssigned(tenant));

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
        var (jobsRead, job) = MakeActivatedJobsRead(tenant.GarageId);
        var part = MakePart(tenant.GarageId, JobPartStatuses.Needed, job.Id);
        var repo = new FakeJobPartMutationRepository { JobPart = part };
        var service = new JobPartService(repo, jobsRead, tenant, TestScopes.AllAssigned(tenant));

        await Assert.ThrowsAsync<RolePermissionException>(() => service.UpdateFieldsAsync(
            part.Id, new UpdateJobPartFields("New name", null, 1, 10m, 20m)));
        Assert.Equal(0, repo.UpdateFieldsCallCount);
    }

    [Fact]
    public async Task UpdateFieldsAsync_AdvisorRole_Succeeds()
    {
        var tenant = new FakeCurrentTenant { Role = "advisor" };
        var (jobsRead, job) = MakeActivatedJobsRead(tenant.GarageId);
        var part = MakePart(tenant.GarageId, JobPartStatuses.Needed, job.Id);
        var repo = new FakeJobPartMutationRepository { JobPart = part };
        var service = new JobPartService(repo, jobsRead, tenant, TestScopes.AllAssigned(tenant));

        var result = await service.UpdateFieldsAsync(
            part.Id, new UpdateJobPartFields("New name", null, 2, 10m, 20m));

        Assert.Equal(JobPartMutationOutcome.Ok, result.Outcome);
        Assert.Equal("New name", result.JobPart!.Name);
    }

    [Theory]
    [InlineData(JobStatuses.CheckedIn)]
    [InlineData(JobStatuses.EstimatePending)]
    [InlineData(JobStatuses.AwaitingApproval)]
    [InlineData(JobStatuses.Cancelled)]
    [InlineData(JobStatuses.Deleted)]
    public async Task UpdateFieldsAsync_JobNotActivated_ReturnsJobNotApproved_NeverWrites(string jobStatus)
    {
        // Same gate/outcome CreateAsync and TransitionStatusAsync apply. (Fix round: the role
        // check now runs first; an owner passes it and is then stopped by the gate.)
        var tenant = new FakeCurrentTenant { Role = "owner" };
        var (jobsRead, job) = MakeActivatedJobsRead(tenant.GarageId, jobStatus);
        var part = MakePart(tenant.GarageId, JobPartStatuses.Needed, job.Id);
        var repo = new FakeJobPartMutationRepository { JobPart = part };
        var service = new JobPartService(repo, jobsRead, tenant, TestScopes.AllAssigned(tenant));

        var result = await service.UpdateFieldsAsync(
            part.Id, new UpdateJobPartFields("New name", null, 2, 10m, 20m));

        Assert.Equal(JobPartMutationOutcome.JobNotApproved, result.Outcome);
        Assert.Equal(0, repo.UpdateFieldsCallCount);
    }

    [Fact]
    public async Task UpdateFieldsAsync_ParentJobMissing_ReturnsJobNotApproved_NeverWrites()
    {
        var tenant = new FakeCurrentTenant { Role = "owner" };
        var part = MakePart(tenant.GarageId, JobPartStatuses.Needed);
        var repo = new FakeJobPartMutationRepository { JobPart = part };
        var service = new JobPartService(repo, new FakeJobQueryRepository { Job = null }, tenant, TestScopes.AllAssigned(tenant));

        var result = await service.UpdateFieldsAsync(
            part.Id, new UpdateJobPartFields("New name", null, 2, 10m, 20m));

        Assert.Equal(JobPartMutationOutcome.JobNotApproved, result.Outcome);
        Assert.Equal(0, repo.UpdateFieldsCallCount);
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
        var service = new JobPartService(repo, jobsRead, tenant, TestScopes.AllAssigned(tenant));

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
        var service = new JobPartService(repo, new FakeJobQueryRepository { Job = null }, tenant, TestScopes.AllAssigned(tenant));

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
        var service = new JobPartService(repo, jobsRead, tenant, TestScopes.AllAssigned(tenant));

        var ex = await Assert.ThrowsAsync<InvalidJobPartStatusTransitionException>(
            () => service.TransitionStatusAsync(part.Id, to, null, null));

        Assert.Equal(from, ex.FromStatus);
        Assert.Equal(to, ex.AttemptedStatus);
        Assert.Equal(0, repo.TransitionCallCount);
    }

    // ---- D10: per-action part transition role matrix (replaces the old "ordinary
    // transitions: mechanic/manager/owner" and "advisor never transitions" tests) ----------

    private static readonly string[] AllRoles = ["owner", "manager", "advisor", "mechanic", "accountant"];

    // from, to, roles allowed (every other role must get RolePermissionException).
    public static TheoryData<string, string, string> D10Transitions => new()
    {
        // Procurement needed -> searching -> ordered -> arrived: owner, manager, advisor.
        { JobPartStatuses.Needed, JobPartStatuses.Searching, "owner,manager,advisor" },
        { JobPartStatuses.Needed, JobPartStatuses.Ordered, "owner,manager,advisor" },
        { JobPartStatuses.Searching, JobPartStatuses.Ordered, "owner,manager,advisor" },
        { JobPartStatuses.Ordered, JobPartStatuses.Arrived, "owner,manager,advisor" },
        // Install: owner, manager, mechanic.
        { JobPartStatuses.Arrived, JobPartStatuses.Installed, "owner,manager,mechanic" },
        // Flag issue: owner, manager, advisor, mechanic.
        { JobPartStatuses.Ordered, JobPartStatuses.IssueWrongPart, "owner,manager,advisor,mechanic" },
        { JobPartStatuses.Arrived, JobPartStatuses.IssueDamaged, "owner,manager,advisor,mechanic" },
        // Return: owner, manager.
        { JobPartStatuses.Arrived, JobPartStatuses.Returned, "owner,manager" },
        { JobPartStatuses.Installed, JobPartStatuses.Returned, "owner,manager" },
        // Issue resolution (unchanged): owner, manager.
        { JobPartStatuses.IssueWrongPart, JobPartStatuses.Searching, "owner,manager" },
        { JobPartStatuses.IssueDamaged, JobPartStatuses.Ordered, "owner,manager" },
    };

    [Theory, MemberData(nameof(D10Transitions))]
    public async Task TransitionStatusAsync_D10RoleMatrix_EachRoleEachAction(string from, string to, string allowedCsv)
    {
        var allowed = allowedCsv.Split(',');
        foreach (var role in AllRoles)
        {
            var tenant = new FakeCurrentTenant { Role = role };
            var (jobsRead, job) = MakeActivatedJobsRead(tenant.GarageId);
            var part = MakePart(tenant.GarageId, from, job.Id);
            var repo = new FakeJobPartMutationRepository { JobPart = part };
            var service = new JobPartService(repo, jobsRead, tenant, TestScopes.AllAssigned(tenant));

            if (allowed.Contains(role))
            {
                var result = await service.TransitionStatusAsync(part.Id, to, "Wrong size", "Box damaged");
                Assert.True(JobPartMutationOutcome.Ok == result.Outcome, $"{role}: {from}->{to} should be allowed, got {result.Outcome}");
                Assert.Equal(1, repo.TransitionCallCount);
            }
            else
            {
                var ex = await Record.ExceptionAsync(() => service.TransitionStatusAsync(part.Id, to, "Wrong size", "Box damaged"));
                Assert.True(ex is RolePermissionException, $"{role}: {from}->{to} should be 403, got {ex?.GetType().Name ?? "no exception"}");
                Assert.Equal(0, repo.TransitionCallCount);
            }
        }
    }

    [Fact]
    public async Task TransitionStatusAsync_MechanicOnANonAssignedJob_IsNotFound_BeforeTheRoleCheck()
    {
        var tenant = new FakeCurrentTenant { Role = "mechanic" };
        var (jobsRead, job) = MakeActivatedJobsRead(tenant.GarageId);
        var part = MakePart(tenant.GarageId, JobPartStatuses.Arrived, job.Id);
        var repo = new FakeJobPartMutationRepository { JobPart = part };
        var assignments = new FakeJobAssignmentQueryRepository { AssignAll = false };
        var service = new JobPartService(repo, jobsRead, tenant, TestScopes.With(assignments, tenant));

        var result = await service.TransitionStatusAsync(part.Id, JobPartStatuses.Installed, null, null);

        Assert.Equal(JobPartMutationOutcome.NotFound, result.Outcome);
        Assert.Equal(0, repo.TransitionCallCount);
    }

    [Fact]
    public async Task TransitionStatusAsync_ToReturned_WithoutReturnReason_ReturnsMissingReturnReasonOutcome()
    {
        var tenant = new FakeCurrentTenant { Role = "owner" };
        var (jobsRead, job) = MakeActivatedJobsRead(tenant.GarageId);
        var part = MakePart(tenant.GarageId, JobPartStatuses.Arrived, job.Id);
        var repo = new FakeJobPartMutationRepository { JobPart = part };
        var service = new JobPartService(repo, jobsRead, tenant, TestScopes.AllAssigned(tenant));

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
        var service = new JobPartService(repo, jobsRead, tenant, TestScopes.AllAssigned(tenant));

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
        var service = new JobPartService(repo, jobsRead, tenant, TestScopes.AllAssigned(tenant));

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
        var service = new JobPartService(repo, jobsRead, tenant, TestScopes.AllAssigned(tenant));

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
        var mechanicService = new JobPartService(mechanicRepo, mechanicJobsRead, mechanic, TestScopes.AllAssigned(mechanic));

        await Assert.ThrowsAsync<RolePermissionException>(
            () => mechanicService.TransitionStatusAsync(mechanicPart.Id, to, null, null));
        Assert.Equal(0, mechanicRepo.TransitionCallCount);

        var owner = new FakeCurrentTenant { Role = "owner" };
        var (ownerJobsRead, ownerJob) = MakeActivatedJobsRead(owner.GarageId);
        var ownerPart = MakePart(owner.GarageId, from, ownerJob.Id);
        var ownerRepo = new FakeJobPartMutationRepository { JobPart = ownerPart };
        var ownerService = new JobPartService(ownerRepo, ownerJobsRead, owner, TestScopes.AllAssigned(owner));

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
        var service = new JobPartService(repo, jobsRead, tenant, TestScopes.AllAssigned(tenant));

        var result = await service.TransitionStatusAsync(part.Id, JobPartStatuses.Ordered, null, null);

        Assert.Equal(JobPartMutationOutcome.Conflict, result.Outcome);
    }

    [Fact]
    public async Task TransitionStatusAsync_NotFound_ReturnsNotFoundOutcome_NeverCallsRepositoryWrite()
    {
        var tenant = new FakeCurrentTenant();
        var repo = new FakeJobPartMutationRepository { JobPart = null };
        var service = new JobPartService(repo, new FakeJobQueryRepository(), tenant, TestScopes.AllAssigned(tenant));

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
            var service = new JobPartService(repo, jobsRead, tenant, TestScopes.AllAssigned(tenant));

            var returnReason = chain[i + 1] == JobPartStatuses.Returned ? "End of chain test" : null;
            var result = await service.TransitionStatusAsync(part.Id, chain[i + 1], returnReason, null);

            Assert.Equal(JobPartMutationOutcome.Ok, result.Outcome);
        }
    }

    // ---- Fix round (QA M3 + small items) ------------------------------------------------

    [Theory]
    [InlineData(JobStatuses.Invoiced)]
    [InlineData(JobStatuses.Closed)]
    public async Task CreateAndUpdate_OnInvoicedOrClosedJob_ReturnJobInvoiced_NeverWrite(string jobStatus)
    {
        var tenant = new FakeCurrentTenant { Role = "owner" };
        var (jobsRead, job) = MakeActivatedJobsRead(tenant.GarageId, jobStatus);
        var part = MakePart(tenant.GarageId, JobPartStatuses.Installed, job.Id);
        var repo = new FakeJobPartMutationRepository { JobPart = part };
        var service = new JobPartService(repo, jobsRead, tenant, TestScopes.AllAssigned(tenant));

        var create = await service.CreateAsync(ValidCreateFields(job.Id));
        var update = await service.UpdateFieldsAsync(part.Id, new UpdateJobPartFields("X", null, 1, 1m, 1m));

        Assert.Equal(JobPartMutationOutcome.JobInvoiced, create.Outcome);
        Assert.Equal(JobPartMutationOutcome.JobInvoiced, update.Outcome);
        Assert.Equal(0, repo.InsertCallCount);
        Assert.Equal(0, repo.UpdateFieldsCallCount);
    }

    [Theory]
    [InlineData(JobStatuses.Invoiced, JobPartStatuses.Needed, JobPartStatuses.Ordered)]
    [InlineData(JobStatuses.Closed, JobPartStatuses.Ordered, JobPartStatuses.IssueDamaged)]
    public async Task Transition_OnInvoicedOrClosedJob_OtherThanReturned_ReturnsJobInvoiced(string jobStatus, string from, string to)
    {
        var tenant = new FakeCurrentTenant { Role = "owner" };
        var (jobsRead, job) = MakeActivatedJobsRead(tenant.GarageId, jobStatus);
        var part = MakePart(tenant.GarageId, from, job.Id);
        var repo = new FakeJobPartMutationRepository { JobPart = part };
        var service = new JobPartService(repo, jobsRead, tenant, TestScopes.AllAssigned(tenant));

        var result = await service.TransitionStatusAsync(part.Id, to, null, null);

        Assert.Equal(JobPartMutationOutcome.JobInvoiced, result.Outcome);
        Assert.Equal(0, repo.TransitionCallCount);
    }

    [Theory]
    [InlineData(JobStatuses.Invoiced)]
    [InlineData(JobStatuses.Closed)]
    public async Task Transition_ToReturned_StaysAllowedOnInvoicedOrClosedJob_ForManager(string jobStatus)
    {
        var tenant = new FakeCurrentTenant { Role = "manager" };
        var (jobsRead, job) = MakeActivatedJobsRead(tenant.GarageId, jobStatus);
        var part = MakePart(tenant.GarageId, JobPartStatuses.Installed, job.Id);
        var repo = new FakeJobPartMutationRepository { JobPart = part };
        var service = new JobPartService(repo, jobsRead, tenant, TestScopes.AllAssigned(tenant));

        var result = await service.TransitionStatusAsync(part.Id, JobPartStatuses.Returned, "Wrong size", null);

        Assert.Equal(JobPartMutationOutcome.Ok, result.Outcome);
        Assert.Equal(JobPartStatuses.Returned, part.Status);
    }

    [Fact]
    public async Task Transition_ToReturned_OnInvoicedJob_ByMechanic_IsStill403()
    {
        var tenant = new FakeCurrentTenant { Role = "mechanic" };
        var (jobsRead, job) = MakeActivatedJobsRead(tenant.GarageId, JobStatuses.Invoiced);
        var part = MakePart(tenant.GarageId, JobPartStatuses.Installed, job.Id);
        var service = new JobPartService(new FakeJobPartMutationRepository { JobPart = part }, jobsRead, tenant, TestScopes.AllAssigned(tenant));

        await Assert.ThrowsAsync<RolePermissionException>(
            () => service.TransitionStatusAsync(part.Id, JobPartStatuses.Returned, "Wrong size", null));
    }

    [Theory]
    [InlineData("mechanic", JobStatuses.CheckedIn)]
    [InlineData("mechanic", JobStatuses.Invoiced)]
    [InlineData("accountant", JobStatuses.AwaitingApproval)]
    public async Task UpdateFieldsAsync_RoleIsCheckedBeforeTheJobGate(string role, string jobStatus)
    {
        var tenant = new FakeCurrentTenant { Role = role };
        var (jobsRead, job) = MakeActivatedJobsRead(tenant.GarageId, jobStatus);
        var part = MakePart(tenant.GarageId, JobPartStatuses.Needed, job.Id);
        var repo = new FakeJobPartMutationRepository { JobPart = part };
        var service = new JobPartService(repo, jobsRead, tenant, TestScopes.AllAssigned(tenant));

        await Assert.ThrowsAsync<RolePermissionException>(
            () => service.UpdateFieldsAsync(part.Id, new UpdateJobPartFields("X", null, 1, 1m, 1m)));
        Assert.Equal(0, repo.UpdateFieldsCallCount);
    }

    [Theory]
    [InlineData("vendor")]
    [InlineData("Garage")]
    [InlineData("")]
    public async Task CreateAsync_SuppliedByOutsideTheAllowList_Throws400(string suppliedBy)
    {
        var tenant = new FakeCurrentTenant { Role = "owner" };
        var (jobsRead, job) = MakeActivatedJobsRead(tenant.GarageId);
        var repo = new FakeJobPartMutationRepository();
        var service = new JobPartService(repo, jobsRead, tenant, TestScopes.AllAssigned(tenant));

        var ex = await Assert.ThrowsAsync<RequestValidationException>(
            () => service.CreateAsync(ValidCreateFields(job.Id) with { SuppliedBy = suppliedBy }));

        Assert.Equal("Supplied by must be one of: garage, customer.", ex.Title);
        Assert.Equal(0, repo.InsertCallCount);
    }

    [Fact]
    public async Task CreateAsync_CustomerSuppliedPart_Succeeds()
    {
        var tenant = new FakeCurrentTenant { Role = "owner" };
        var (jobsRead, job) = MakeActivatedJobsRead(tenant.GarageId);
        var service = new JobPartService(new FakeJobPartMutationRepository(), jobsRead, tenant, TestScopes.AllAssigned(tenant));

        var result = await service.CreateAsync(ValidCreateFields(job.Id) with { SuppliedBy = "customer" });

        Assert.Equal(JobPartMutationOutcome.Ok, result.Outcome);
        Assert.Equal("customer", result.JobPart!.SuppliedBy);
    }

    [Fact]
    public async Task CreateAndUpdate_TextOverTheLimits_Throw400()
    {
        var tenant = new FakeCurrentTenant { Role = "owner" };
        var (jobsRead, job) = MakeActivatedJobsRead(tenant.GarageId);
        var part = MakePart(tenant.GarageId, JobPartStatuses.Needed, job.Id);
        var repo = new FakeJobPartMutationRepository { JobPart = part };
        var service = new JobPartService(repo, jobsRead, tenant, TestScopes.AllAssigned(tenant));

        var name = await Assert.ThrowsAsync<RequestValidationException>(
            () => service.CreateAsync(ValidCreateFields(job.Id) with { Name = new string('n', 201) }));
        var number = await Assert.ThrowsAsync<RequestValidationException>(
            () => service.UpdateFieldsAsync(part.Id, new UpdateJobPartFields("ok", new string('p', 101), 1, 1m, 1m)));
        var supplier = await Assert.ThrowsAsync<RequestValidationException>(
            () => service.CreateAsync(ValidCreateFields(job.Id) with { SupplierNameSnapshot = new string('s', 201) }));
        var reason = await Assert.ThrowsAsync<RequestValidationException>(
            () => service.TransitionStatusAsync(part.Id, JobPartStatuses.Ordered, null, new string('i', 2001)));

        Assert.Equal("Part name must be 200 characters or fewer.", name.Title);
        Assert.Equal("Part number must be 100 characters or fewer.", number.Title);
        Assert.Equal("Supplier name must be 200 characters or fewer.", supplier.Title);
        Assert.Equal("Issue note must be 2000 characters or fewer.", reason.Title);
        Assert.Equal(0, repo.InsertCallCount);
        Assert.Equal(0, repo.UpdateFieldsCallCount);
        Assert.Equal(0, repo.TransitionCallCount);
    }
}
