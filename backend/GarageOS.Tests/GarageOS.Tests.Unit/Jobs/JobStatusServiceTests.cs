using GarageOS.Application.Abstractions;
using GarageOS.Application.Common;
using GarageOS.Application.Jobs;
using GarageOS.Domain.Common;
using GarageOS.Domain.Entities;

namespace GarageOS.Tests.Unit.Jobs;

/// <summary>
/// P2-WP3. Pure unit tests for JobStatusService's transition table + role gating + check
/// ordering, against a hand-rolled in-memory fake IJobMutationRepository (this codebase has
/// no mocking library -- CustomerManagementService/EstimateApprovalService's own equivalents
/// are instead covered end-to-end via GarageOS.Tests.Integration; this file adds the cheaper,
/// faster pure-logic layer specifically because JobStatusService's AllowedTransitions/RolesFor
/// tables are exactly the kind of pure data-driven logic a unit test suits best).
/// </summary>
public class JobStatusServiceTests
{
    private sealed class FakeCurrentTenant : ICurrentTenant
    {
        public Guid GarageId { get; init; } = Guid.NewGuid();
        public Guid UserId { get; init; } = Guid.NewGuid();
        public string Role { get; set; } = "owner";
    }

    private sealed class FakeJobMutationRepository : IJobMutationRepository
    {
        public Job? Job { get; set; }
        public bool ThrowConcurrencyConflict { get; set; }
        public int TransitionCallCount { get; private set; }
        public string? LastReason { get; private set; }

        public Task<Job?> FindByIdAsync(Guid jobId, CancellationToken ct = default) =>
            Task.FromResult(Job is not null && Job.Id == jobId ? Job : null);

        public Task<string> AllocateNextJobNumberAsync(Guid garageId, CancellationToken ct = default) =>
            throw new NotSupportedException("Not exercised by JobStatusServiceTests.");

        public Task<Job> InsertAsync(Job job, CancellationToken ct = default) =>
            throw new NotSupportedException("Not exercised by JobStatusServiceTests.");

        public Task UpdateIntakeDetailsAsync(Guid jobId, UpdateJobIntakeFields fields, CancellationToken ct = default) =>
            throw new NotSupportedException("Not exercised by JobStatusServiceTests.");

        public Task<Job> TransitionStatusAsync(
            Guid jobId, string fromStatus, string toStatus, Guid actorId, string actorRole,
            string? reason, CancellationToken ct = default)
        {
            TransitionCallCount++;
            LastReason = reason;
            if (ThrowConcurrencyConflict)
            {
                throw new JobConcurrencyConflictException(jobId);
            }

            Job!.Status = toStatus;
            return Task.FromResult(Job);
        }
    }

    private static Job MakeJob(Guid garageId, string status) => new()
    {
        GarageId = garageId,
        Status = status,
        JobNumber = "J-000001",
        CustomerId = Guid.NewGuid(),
        VehicleId = Guid.NewGuid(),
        CreatedBy = Guid.NewGuid(),
    };

    [Fact]
    public async Task TransitionAsync_NotFound_ReturnsNotFoundOutcome_AndNeverCallsRepositoryWrite()
    {
        var repo = new FakeJobMutationRepository { Job = null };
        var tenant = new FakeCurrentTenant();
        var service = new JobStatusService(repo, new FakeEstimateQueryRepository(), new FakeInvoiceQueryRepository(), new FakeRepairTaskQueryRepository(), tenant, TestScopes.AllAssigned(tenant));

        var result = await service.TransitionAsync(Guid.NewGuid(), JobStatuses.EstimatePending);

        Assert.Equal(JobTransitionOutcome.NotFound, result.Outcome);
        Assert.Equal(0, repo.TransitionCallCount);
    }

    [Fact]
    public async Task TransitionAsync_CrossTenantJob_ThrowsTenantOwnershipException()
    {
        var tenant = new FakeCurrentTenant();
        var job = MakeJob(Guid.NewGuid(), JobStatuses.CheckedIn); // different GarageId than tenant
        var repo = new FakeJobMutationRepository { Job = job };
        var service = new JobStatusService(repo, new FakeEstimateQueryRepository(), new FakeInvoiceQueryRepository(), new FakeRepairTaskQueryRepository(), tenant, TestScopes.AllAssigned(tenant));

        await Assert.ThrowsAsync<TenantOwnershipException>(
            () => service.TransitionAsync(job.Id, JobStatuses.EstimatePending));
        Assert.Equal(0, repo.TransitionCallCount);
    }

    [Fact]
    public async Task TransitionAsync_SkipAheadTransition_ThrowsInvalidJobStatusTransitionException_BeforeRoleCheck()
    {
        var tenant = new FakeCurrentTenant { Role = "mechanic" }; // would ALSO fail the role check for this edge
        var job = MakeJob(tenant.GarageId, JobStatuses.CheckedIn);
        var repo = new FakeJobMutationRepository { Job = job };
        var service = new JobStatusService(repo, new FakeEstimateQueryRepository(), new FakeInvoiceQueryRepository(), new FakeRepairTaskQueryRepository(), tenant, TestScopes.AllAssigned(tenant));

        // checked_in -> in_progress is a skip-ahead, never a member of AllowedTransitions --
        // must surface as 400-mapped InvalidJobStatusTransitionException, not a 403
        // RolePermissionException, per §3.2's check-ordering requirement (transition-validity
        // before role).
        var ex = await Assert.ThrowsAsync<InvalidJobStatusTransitionException>(
            () => service.TransitionAsync(job.Id, JobStatuses.InProgress));

        Assert.Equal(JobStatuses.CheckedIn, ex.FromStatus);
        Assert.Equal(JobStatuses.InProgress, ex.AttemptedStatus);
        Assert.Equal(0, repo.TransitionCallCount);
    }

    [Fact]
    public async Task TransitionAsync_TerminalState_RejectsAnyOutboundTransition()
    {
        var tenant = new FakeCurrentTenant();
        var job = MakeJob(tenant.GarageId, JobStatuses.Closed);
        var repo = new FakeJobMutationRepository { Job = job };
        var service = new JobStatusService(repo, new FakeEstimateQueryRepository(), new FakeInvoiceQueryRepository(), new FakeRepairTaskQueryRepository(), tenant, TestScopes.AllAssigned(tenant));

        await Assert.ThrowsAsync<InvalidJobStatusTransitionException>(
            () => service.TransitionAsync(job.Id, JobStatuses.Cancelled));
    }

    [Fact]
    public async Task TransitionAsync_CancelFromCompleted_IsAllowed_BecauseNoInvoiceExistsYet()
    {
        // completed -> cancelled IS allowed (pre-invoice); invoiced is the cutoff (next test).
        var tenant = new FakeCurrentTenant { Role = "owner" };
        var job = MakeJob(tenant.GarageId, JobStatuses.Completed);
        var repo = new FakeJobMutationRepository { Job = job };
        var service = new JobStatusService(repo, new FakeEstimateQueryRepository(), new FakeInvoiceQueryRepository(), new FakeRepairTaskQueryRepository(), tenant, TestScopes.AllAssigned(tenant));

        var result = await service.TransitionAsync(job.Id, JobStatuses.Cancelled, "customer declined");

        Assert.Equal(JobTransitionOutcome.Ok, result.Outcome);
        Assert.Equal(1, repo.TransitionCallCount);
    }

    [Theory]
    [InlineData(JobStatuses.Invoiced, JobStatuses.Cancelled)]
    [InlineData(JobStatuses.Invoiced, JobStatuses.Deleted)]
    public async Task TransitionAsync_CancelOrDeleteOnceInvoiced_IsRejected(string from, string to)
    {
        var tenant = new FakeCurrentTenant { Role = "owner" };
        var job = MakeJob(tenant.GarageId, from);
        var repo = new FakeJobMutationRepository { Job = job };
        var service = new JobStatusService(repo, new FakeEstimateQueryRepository(), new FakeInvoiceQueryRepository(), new FakeRepairTaskQueryRepository(), tenant, TestScopes.AllAssigned(tenant));

        await Assert.ThrowsAsync<InvalidJobStatusTransitionException>(() => service.TransitionAsync(job.Id, to));
        Assert.Equal(0, repo.TransitionCallCount); // nothing was written
    }

    [Fact]
    public async Task TransitionAsync_MechanicRole_CannotDispatchFromCheckedIn()
    {
        var tenant = new FakeCurrentTenant { Role = "mechanic" };
        var job = MakeJob(tenant.GarageId, JobStatuses.CheckedIn);
        var repo = new FakeJobMutationRepository { Job = job };
        var service = new JobStatusService(repo, new FakeEstimateQueryRepository(), new FakeInvoiceQueryRepository(), new FakeRepairTaskQueryRepository(), tenant, TestScopes.AllAssigned(tenant));

        // checked_in -> estimate_pending IS a valid transition, but mechanic isn't in
        // DispatchRoles -- must be RolePermissionException (403), not silently allowed.
        await Assert.ThrowsAsync<RolePermissionException>(
            () => service.TransitionAsync(job.Id, JobStatuses.EstimatePending));
        Assert.Equal(0, repo.TransitionCallCount);
    }

    [Fact]
    public async Task TransitionAsync_MechanicRole_CanStartAnApprovedJob()
    {
        var tenant = new FakeCurrentTenant { Role = "mechanic" };
        var job = MakeJob(tenant.GarageId, JobStatuses.Approved);
        var repo = new FakeJobMutationRepository { Job = job };
        var service = new JobStatusService(repo, new FakeEstimateQueryRepository(), new FakeInvoiceQueryRepository(), new FakeRepairTaskQueryRepository(), tenant, TestScopes.AllAssigned(tenant));

        // approved -> in_progress is the one place a mechanic needs write access --
        // the actual Floor Board "I'm starting this job" action (§3.5).
        var result = await service.TransitionAsync(job.Id, JobStatuses.InProgress);

        Assert.Equal(JobTransitionOutcome.Ok, result.Outcome);
        Assert.Equal(1, repo.TransitionCallCount);
    }

    [Fact]
    public async Task TransitionAsync_MechanicRole_CannotInvoice()
    {
        var tenant = new FakeCurrentTenant { Role = "mechanic" };
        var job = MakeJob(tenant.GarageId, JobStatuses.Completed);
        var repo = new FakeJobMutationRepository { Job = job };
        var service = new JobStatusService(repo, new FakeEstimateQueryRepository(), new FakeInvoiceQueryRepository(), new FakeRepairTaskQueryRepository(), tenant, TestScopes.AllAssigned(tenant));

        // completed -> invoiced is a billing action that deliberately excludes mechanic.
        await Assert.ThrowsAsync<RolePermissionException>(
            () => service.TransitionAsync(job.Id, JobStatuses.Invoiced));
    }

    [Fact]
    public async Task TransitionAsync_AdvisorRole_CannotCancel()
    {
        var tenant = new FakeCurrentTenant { Role = "advisor" };
        var job = MakeJob(tenant.GarageId, JobStatuses.CheckedIn);
        var repo = new FakeJobMutationRepository { Job = job };
        var service = new JobStatusService(repo, new FakeEstimateQueryRepository(), new FakeInvoiceQueryRepository(), new FakeRepairTaskQueryRepository(), tenant, TestScopes.AllAssigned(tenant));

        // * -> cancelled/deleted is manager/owner only, reusing the exact
        // SoftDeleteAllowedRoles set established for Customer/Vehicle -- advisor must be
        // rejected even though advisor can dispatch checked_in -> estimate_pending.
        await Assert.ThrowsAsync<RolePermissionException>(
            () => service.TransitionAsync(job.Id, JobStatuses.Cancelled));
    }

    [Fact]
    public async Task TransitionAsync_ConcurrencyConflict_ReturnsConflictOutcome_NotAnException()
    {
        var tenant = new FakeCurrentTenant { Role = "owner" };
        var job = MakeJob(tenant.GarageId, JobStatuses.CheckedIn);
        var repo = new FakeJobMutationRepository { Job = job, ThrowConcurrencyConflict = true };
        var service = new JobStatusService(repo, new FakeEstimateQueryRepository(), new FakeInvoiceQueryRepository(), new FakeRepairTaskQueryRepository(), tenant, TestScopes.AllAssigned(tenant));

        var result = await service.TransitionAsync(job.Id, JobStatuses.EstimatePending);

        Assert.Equal(JobTransitionOutcome.Conflict, result.Outcome);
    }

    [Fact]
    public async Task TransitionAsync_CancelledToDeleted_IsAllowed_ForOwner()
    {
        var tenant = new FakeCurrentTenant { Role = "owner" };
        var job = MakeJob(tenant.GarageId, JobStatuses.Cancelled);
        var repo = new FakeJobMutationRepository { Job = job };
        var service = new JobStatusService(repo, new FakeEstimateQueryRepository(), new FakeInvoiceQueryRepository(), new FakeRepairTaskQueryRepository(), tenant, TestScopes.AllAssigned(tenant));

        // Correcting a mistaken cancellation (§2.2 notes) -- the one non-forward-chain edge.
        var result = await service.TransitionAsync(job.Id, JobStatuses.Deleted, "entered by mistake");

        Assert.Equal(JobTransitionOutcome.Ok, result.Outcome);
    }

    [Fact]
    public async Task TransitionAsync_FullForwardChain_EachStepAllowed_ForOwner()
    {
        var tenant = new FakeCurrentTenant { Role = "owner" };
        var chain = new[]
        {
            JobStatuses.CheckedIn, JobStatuses.EstimatePending, JobStatuses.AwaitingApproval,
            JobStatuses.Approved, JobStatuses.InProgress, JobStatuses.Completed,
            JobStatuses.Invoiced, JobStatuses.Closed,
        };

        for (var i = 0; i < chain.Length - 1; i++)
        {
            var job = MakeJob(tenant.GarageId, chain[i]);
            var repo = new FakeJobMutationRepository { Job = job };
            var service = new JobStatusService(
                repo,
                new FakeEstimateQueryRepository { HasApproved = true } /* awaiting_approval -> approved is gated on an approved estimate */,
                new FakeInvoiceQueryRepository { HasSettled = true } /* invoiced -> closed is gated on a settled invoice */,
                new FakeRepairTaskQueryRepository(),
                tenant, TestScopes.AllAssigned(tenant));

            if (chain[i] == JobStatuses.Completed)
            {
                // P2-WP6: completed -> invoiced is legal for the state machine but only
                // reachable through invoice generation, never through this public entry point.
                var ex = await Assert.ThrowsAsync<RequestValidationException>(
                    () => service.TransitionAsync(job.Id, chain[i + 1]));
                Assert.Equal(JobStatusService.InvoiceRequiredMessage, ex.Title);
                Assert.Equal(0, repo.TransitionCallCount);
                continue;
            }

            var result = await service.TransitionAsync(job.Id, chain[i + 1]);

            Assert.Equal(JobTransitionOutcome.Ok, result.Outcome);
        }
    }

    // ---- P2-WP6: invoiced is reachable only via invoice generation; closing needs payment ----

    [Theory]
    [InlineData("owner")]
    [InlineData("manager")]
    [InlineData("advisor")] // D2: the accountant is no longer a billing role (see the 403 test below)
    public async Task TransitionAsync_ManualCompletedToInvoiced_IsRejectedWith400_ForEveryBillingRole(string role)
    {
        var tenant = new FakeCurrentTenant { Role = role };
        var job = MakeJob(tenant.GarageId, JobStatuses.Completed);
        var repo = new FakeJobMutationRepository { Job = job };
        var service = new JobStatusService(repo, new FakeEstimateQueryRepository(), new FakeInvoiceQueryRepository(), new FakeRepairTaskQueryRepository(), tenant, TestScopes.AllAssigned(tenant));

        var ex = await Assert.ThrowsAsync<RequestValidationException>(
            () => service.TransitionAsync(job.Id, JobStatuses.Invoiced));

        Assert.Equal("Create the invoice to mark this job invoiced.", ex.Title);
        Assert.Equal(0, repo.TransitionCallCount);
        Assert.Equal(JobStatuses.Completed, job.Status);
    }

    [Fact]
    public async Task TransitionAsync_InvoicedToClosed_WithoutSettledInvoice_IsRejected_NeverWrites()
    {
        var tenant = new FakeCurrentTenant { Role = "owner" };
        var job = MakeJob(tenant.GarageId, JobStatuses.Invoiced);
        var repo = new FakeJobMutationRepository { Job = job };
        var invoices = new FakeInvoiceQueryRepository { HasSettled = false };
        var service = new JobStatusService(repo, new FakeEstimateQueryRepository(), invoices, new FakeRepairTaskQueryRepository(), tenant, TestScopes.AllAssigned(tenant));

        var ex = await Assert.ThrowsAsync<RequestValidationException>(
            () => service.TransitionAsync(job.Id, JobStatuses.Closed));

        Assert.Equal("The job cannot be closed until its invoice is fully paid.", ex.Title);
        Assert.Equal(0, repo.TransitionCallCount);
        Assert.Equal(1, invoices.SettledCallCount);
    }

    [Fact]
    public async Task TransitionAsync_InvoicedToClosed_WithSettledInvoice_IsAllowed()
    {
        // D2: invoiced->closed is owner/manager/advisor; the accountant was removed.
        var tenant = new FakeCurrentTenant { Role = "advisor" };
        var job = MakeJob(tenant.GarageId, JobStatuses.Invoiced);
        var repo = new FakeJobMutationRepository { Job = job };
        var service = new JobStatusService(
            repo, new FakeEstimateQueryRepository(), new FakeInvoiceQueryRepository { HasSettled = true }, new FakeRepairTaskQueryRepository(), tenant, TestScopes.AllAssigned(tenant));

        var result = await service.TransitionAsync(job.Id, JobStatuses.Closed);

        Assert.Equal(JobTransitionOutcome.Ok, result.Outcome);
        Assert.Equal(JobStatuses.Closed, job.Status);
    }

    // D2 + D9: the accountant is view-only -- closing and manually invoicing are both 403
    // (role check before any gate), and nothing is written.
    [Theory]
    [InlineData(JobStatuses.Invoiced, JobStatuses.Closed)]
    [InlineData(JobStatuses.Completed, JobStatuses.Invoiced)]
    public async Task TransitionAsync_Accountant_BillingTransitions_AreForbidden(string from, string to)
    {
        var tenant = new FakeCurrentTenant { Role = "accountant" };
        var job = MakeJob(tenant.GarageId, from);
        var repo = new FakeJobMutationRepository { Job = job };
        var service = new JobStatusService(
            repo, new FakeEstimateQueryRepository(), new FakeInvoiceQueryRepository { HasSettled = true }, new FakeRepairTaskQueryRepository(), tenant, TestScopes.AllAssigned(tenant));

        await Assert.ThrowsAsync<RolePermissionException>(() => service.TransitionAsync(job.Id, to));

        Assert.Equal(0, repo.TransitionCallCount);
        Assert.Equal(from, job.Status);
    }

    [Fact]
    public async Task TransitionAsync_CloseGate_RunsAfterRoleCheck_SoMechanicGets403()
    {
        var tenant = new FakeCurrentTenant { Role = "mechanic" };
        var job = MakeJob(tenant.GarageId, JobStatuses.Invoiced);
        var invoices = new FakeInvoiceQueryRepository { HasSettled = false };
        var service = new JobStatusService(
            new FakeJobMutationRepository { Job = job }, new FakeEstimateQueryRepository(), invoices, new FakeRepairTaskQueryRepository(), tenant, TestScopes.AllAssigned(tenant));

        await Assert.ThrowsAsync<RolePermissionException>(() => service.TransitionAsync(job.Id, JobStatuses.Closed));
        Assert.Equal(0, invoices.SettledCallCount);
    }

    [Fact]
    public async Task TransitionAsync_InvoicedToCompleted_IsNotAPublicTransition()
    {
        // The void path's revert edge must never be reachable from the public endpoint.
        var tenant = new FakeCurrentTenant { Role = "owner" };
        var job = MakeJob(tenant.GarageId, JobStatuses.Invoiced);
        var repo = new FakeJobMutationRepository { Job = job };
        var service = new JobStatusService(repo, new FakeEstimateQueryRepository(), new FakeInvoiceQueryRepository(), new FakeRepairTaskQueryRepository(), tenant, TestScopes.AllAssigned(tenant));

        await Assert.ThrowsAsync<InvalidJobStatusTransitionException>(
            () => service.TransitionAsync(job.Id, JobStatuses.Completed));
        Assert.Equal(0, repo.TransitionCallCount);
    }

    // ---- Estimate-approval gate: awaiting_approval -> approved ---------------------------

    [Fact]
    public async Task TransitionAsync_ApproveWithoutApprovedEstimate_IsRejected_NeverWrites()
    {
        var tenant = new FakeCurrentTenant { Role = "owner" };
        var job = MakeJob(tenant.GarageId, JobStatuses.AwaitingApproval);
        var repo = new FakeJobMutationRepository { Job = job };
        var estimates = new FakeEstimateQueryRepository { HasApproved = false }; // none / draft / sent / rejected / superseded-only
        var service = new JobStatusService(repo, estimates, new FakeInvoiceQueryRepository(), new FakeRepairTaskQueryRepository(), tenant, TestScopes.AllAssigned(tenant));

        var ex = await Assert.ThrowsAsync<RequestValidationException>(
            () => service.TransitionAsync(job.Id, JobStatuses.Approved));

        Assert.Equal("The job cannot be approved until the customer has approved its estimate.", ex.Title);
        Assert.Equal(0, repo.TransitionCallCount);
        Assert.Equal(JobStatuses.AwaitingApproval, job.Status);
    }

    [Fact]
    public async Task TransitionAsync_ApproveWithApprovedOrPartiallyApprovedEstimate_IsAllowed()
    {
        // The port collapses "active estimate with status approved or partially_approved"
        // into one boolean (its real query is integration-tested), so this proves the
        // service lets the transition through whenever the port says yes.
        var tenant = new FakeCurrentTenant { Role = "advisor" };
        var job = MakeJob(tenant.GarageId, JobStatuses.AwaitingApproval);
        var repo = new FakeJobMutationRepository { Job = job };
        var service = new JobStatusService(repo, new FakeEstimateQueryRepository { HasApproved = true }, new FakeInvoiceQueryRepository(), new FakeRepairTaskQueryRepository(), tenant, TestScopes.AllAssigned(tenant));

        var result = await service.TransitionAsync(job.Id, JobStatuses.Approved);

        Assert.Equal(JobTransitionOutcome.Ok, result.Outcome);
        Assert.Equal(JobStatuses.Approved, job.Status);
    }

    [Fact]
    public async Task TransitionAsync_ApproveGate_RunsAfterRoleCheck_SoMechanicGets403NotThe400()
    {
        var tenant = new FakeCurrentTenant { Role = "mechanic" };
        var job = MakeJob(tenant.GarageId, JobStatuses.AwaitingApproval);
        var estimates = new FakeEstimateQueryRepository { HasApproved = false };
        var service = new JobStatusService(new FakeJobMutationRepository { Job = job }, estimates, new FakeInvoiceQueryRepository(), new FakeRepairTaskQueryRepository(), tenant, TestScopes.AllAssigned(tenant));

        await Assert.ThrowsAsync<RolePermissionException>(
            () => service.TransitionAsync(job.Id, JobStatuses.Approved));
        Assert.Equal(0, estimates.CallCount);
    }

    [Fact]
    public async Task TransitionAsync_OtherTransitions_NeverConsultTheEstimatePort()
    {
        var tenant = new FakeCurrentTenant { Role = "owner" };
        var job = MakeJob(tenant.GarageId, JobStatuses.CheckedIn);
        var estimates = new FakeEstimateQueryRepository();
        var service = new JobStatusService(new FakeJobMutationRepository { Job = job }, estimates, new FakeInvoiceQueryRepository(), new FakeRepairTaskQueryRepository(), tenant, TestScopes.AllAssigned(tenant));

        await service.TransitionAsync(job.Id, JobStatuses.EstimatePending);

        Assert.Equal(0, estimates.CallCount);
    }

    [Fact]
    public async Task TransitionAsync_CancelOrDelete_ReasonIsTrimmedAndForwarded_AndIsRequired()
    {
        var tenant = new FakeCurrentTenant { Role = "owner" };

        var job = MakeJob(tenant.GarageId, JobStatuses.CheckedIn);
        var repo = new FakeJobMutationRepository { Job = job };
        var service = new JobStatusService(repo, new FakeEstimateQueryRepository(), new FakeInvoiceQueryRepository(), new FakeRepairTaskQueryRepository(), tenant, TestScopes.AllAssigned(tenant));
        await service.TransitionAsync(job.Id, JobStatuses.Cancelled, "  customer left  ");
        Assert.Equal("customer left", repo.LastReason);

        var job2 = MakeJob(tenant.GarageId, JobStatuses.CheckedIn);
        var repo2 = new FakeJobMutationRepository { Job = job2 };
        var service2 = new JobStatusService(repo2, new FakeEstimateQueryRepository(), new FakeInvoiceQueryRepository(), new FakeRepairTaskQueryRepository(), tenant, TestScopes.AllAssigned(tenant));
        // Decision D1 (permission matrix Special Rule 5): a blank or missing reason is refused
        // server-side, for both cancel and delete, and nothing is written.
        var blank = await Assert.ThrowsAsync<RequestValidationException>(
            () => service2.TransitionAsync(job2.Id, JobStatuses.Cancelled, "   "));
        Assert.Equal(JobStatusService.ReasonRequiredMessage, blank.Message);
        await Assert.ThrowsAsync<RequestValidationException>(
            () => service2.TransitionAsync(job2.Id, JobStatuses.Deleted));
        Assert.Equal(0, repo2.TransitionCallCount);
    }

    // ---- Fix round (QA M3): open repair tasks block completion -------------------------

    [Fact]
    public async Task TransitionAsync_ToCompleted_WithOpenRepairTasks_Throws400_NeverWrites()
    {
        var tenant = new FakeCurrentTenant { Role = "owner" };
        var job = MakeJob(tenant.GarageId, JobStatuses.InProgress);
        var repo = new FakeJobMutationRepository { Job = job };
        var service = new JobStatusService(repo, new FakeEstimateQueryRepository(), new FakeInvoiceQueryRepository(),
            new FakeRepairTaskQueryRepository { HasOpenTasks = true }, tenant, TestScopes.AllAssigned(tenant));

        var ex = await Assert.ThrowsAsync<RequestValidationException>(() => service.TransitionAsync(job.Id, JobStatuses.Completed));

        Assert.Equal(JobStatusService.OpenTasksBlockCompletionMessage, ex.Title);
        Assert.Equal(0, repo.TransitionCallCount);
        Assert.Equal(JobStatuses.InProgress, job.Status);
    }

    [Fact]
    public async Task TransitionAsync_ToCompleted_WithNoOpenRepairTasks_Succeeds()
    {
        var tenant = new FakeCurrentTenant { Role = "owner" };
        var job = MakeJob(tenant.GarageId, JobStatuses.InProgress);
        var service = new JobStatusService(new FakeJobMutationRepository { Job = job }, new FakeEstimateQueryRepository(),
            new FakeInvoiceQueryRepository(), new FakeRepairTaskQueryRepository { HasOpenTasks = false }, tenant, TestScopes.AllAssigned(tenant));

        var result = await service.TransitionAsync(job.Id, JobStatuses.Completed);

        Assert.Equal(JobTransitionOutcome.Ok, result.Outcome);
    }
}
