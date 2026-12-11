using GarageOS.Application.Abstractions;
using GarageOS.Application.Common;
using GarageOS.Application.Jobs;
using GarageOS.Domain.Common;
using GarageOS.Domain.Entities;

namespace GarageOS.Tests.Unit.Jobs;

/// <summary>Unit tests for JobManagementService.UpdateIntakeAsync's concurrency mapping.</summary>
public class JobManagementServiceTests
{
    private sealed class FakeCurrentTenant : ICurrentTenant
    {
        public Guid GarageId { get; init; } = Guid.NewGuid();
        public Guid UserId { get; init; } = Guid.NewGuid();
        public string Role { get; set; } = "owner";
    }

    private sealed class FakeJobMutationRepository(Job? job) : IJobMutationRepository
    {
        public bool ThrowConcurrencyConflict { get; set; }
        public int UpdateCallCount { get; private set; }

        public Task<Job?> FindByIdAsync(Guid jobId, CancellationToken ct = default) =>
            Task.FromResult(job is not null && job.Id == jobId ? job : null);

        public Task<string> AllocateNextJobNumberAsync(Guid garageId, CancellationToken ct = default) =>
            throw new NotSupportedException();

        public Task<Job> InsertAsync(Job j, CancellationToken ct = default) => throw new NotSupportedException();

        public Task UpdateIntakeDetailsAsync(Guid jobId, UpdateJobIntakeFields fields, CancellationToken ct = default)
        {
            UpdateCallCount++;
            if (ThrowConcurrencyConflict)
            {
                throw new JobConcurrencyConflictException(jobId);
            }

            return Task.CompletedTask;
        }

        public Task<Job> TransitionStatusAsync(
            Guid jobId, string fromStatus, string toStatus, Guid actorId, string actorRole,
            string? reason, CancellationToken ct = default) => throw new NotSupportedException();
    }

    private static readonly UpdateJobIntakeFields Fields = new(null, null, 10, "c", null, null, false, false, null);

    private static Job MakeJob(Guid garageId) => new()
    {
        GarageId = garageId,
        Status = JobStatuses.InProgress,
        JobNumber = "J-000001",
        CustomerId = Guid.NewGuid(),
        VehicleId = Guid.NewGuid(),
        CreatedBy = Guid.NewGuid(),
    };

    // jobsRead/customersRead/vehiclesRead/usersRead are never reached on this path
    // (mechanic assignments are unchanged), so null is safe here.
    private static JobManagementService Service(FakeJobMutationRepository repo, ICurrentTenant tenant) =>
        new(repo, null!, null!, null!, null!, tenant, TestScopes.AllAssigned(tenant));

    [Fact]
    public async Task UpdateIntakeAsync_RepositoryConcurrencyConflict_ReturnsConflictOutcome()
    {
        var tenant = new FakeCurrentTenant();
        var job = MakeJob(tenant.GarageId);
        var repo = new FakeJobMutationRepository(job) { ThrowConcurrencyConflict = true };

        var result = await Service(repo, tenant).UpdateIntakeAsync(job.Id, Fields);

        Assert.Equal(JobMutationOutcome.Conflict, result.Outcome);
        Assert.Null(result.Job);
        Assert.Equal(1, repo.UpdateCallCount);
    }

    [Fact]
    public async Task UpdateIntakeAsync_Success_ReturnsOkWithJob()
    {
        var tenant = new FakeCurrentTenant();
        var job = MakeJob(tenant.GarageId);
        var repo = new FakeJobMutationRepository(job);

        var result = await Service(repo, tenant).UpdateIntakeAsync(job.Id, Fields);

        Assert.Equal(JobMutationOutcome.Ok, result.Outcome);
        Assert.Same(job, result.Job);
    }

    [Fact]
    public async Task UpdateIntakeAsync_UnknownJob_ReturnsNotFound_AndNeverWrites()
    {
        var tenant = new FakeCurrentTenant();
        var repo = new FakeJobMutationRepository(null);

        var result = await Service(repo, tenant).UpdateIntakeAsync(Guid.NewGuid(), Fields);

        Assert.Equal(JobMutationOutcome.NotFound, result.Outcome);
        Assert.Equal(0, repo.UpdateCallCount);
    }
}
