using GarageOS.Application.Abstractions;
using GarageOS.Domain.Entities;

namespace GarageOS.Tests.Unit;

/// <summary>Shared hand-rolled doubles (the codebase uses no mocking library) for the
/// read-only ports added with the server-side validation/approval-gate work.</summary>
public sealed class FakeUserQueryRepository : IUserQueryRepository
{
    /// <summary>User ids this fake treats as active mechanics of the caller's garage;
    /// anything else (unknown, other-tenant, non-mechanic, inactive) is rejected alike.</summary>
    public HashSet<Guid> ActiveMechanicIds { get; } = [];

    public Task<bool> IsActiveMechanicAsync(Guid userId, CancellationToken ct = default) =>
        Task.FromResult(ActiveMechanicIds.Contains(userId));

    public Task<IReadOnlyList<StaffMemberSummary>> ListActiveMechanicsAsync(CancellationToken ct = default) =>
        Task.FromResult<IReadOnlyList<StaffMemberSummary>>(
            ActiveMechanicIds.Select(id => new StaffMemberSummary(id, "Mechanic")).ToList());
}

public sealed class FakeEstimateQueryRepository : IEstimateQueryRepository
{
    public bool HasApproved { get; set; }
    public int CallCount { get; private set; }

    /// <summary>Returned by FindApprovedActiveEstimateAsync (P2-WP6 invoice generation).</summary>
    public Estimate? ApprovedEstimate { get; set; }

    public Task<bool> HasApprovedActiveEstimateAsync(Guid jobId, CancellationToken ct = default)
    {
        CallCount++;
        return Task.FromResult(HasApproved);
    }

    public Task<Estimate?> FindApprovedActiveEstimateAsync(Guid jobId, CancellationToken ct = default) =>
        Task.FromResult(ApprovedEstimate is not null && ApprovedEstimate.JobId == jobId ? ApprovedEstimate : null);

    /// <summary>Fix round: lines of <see cref="ApprovedEstimate"/> (invoice generation).</summary>
    public List<EstimateItem> Items { get; } = [];

    /// <summary>Fix round: overrides the approved-estimate count (default: 1 when
    /// <see cref="ApprovedEstimate"/> is set, else 0).</summary>
    public int? ApprovedCount { get; set; }

    /// <summary>Fix round: what the locked re-read inside the generation transaction returns
    /// (default: <see cref="ApprovedEstimate"/> unchanged).</summary>
    public Func<Estimate?>? LockedReread { get; set; }

    public Task<int> CountApprovedActiveEstimatesAsync(Guid jobId, CancellationToken ct = default) =>
        Task.FromResult(ApprovedCount ?? (ApprovedEstimate is not null && ApprovedEstimate.JobId == jobId ? 1 : 0));

    public Task<IReadOnlyList<EstimateItem>> GetItemsAsync(Guid estimateId, CancellationToken ct = default) =>
        Task.FromResult<IReadOnlyList<EstimateItem>>(Items.Where(i => i.EstimateId == estimateId).ToList());

    public Task<Estimate?> FindForInvoicingWithShareLockAsync(Guid estimateId, CancellationToken ct = default) =>
        Task.FromResult(LockedReread is not null ? LockedReread() : ApprovedEstimate);
}

/// <summary>Fix round: repair-task read port double (JobStatusService's completion gate).</summary>
public sealed class FakeRepairTaskQueryRepository : IRepairTaskQueryRepository
{
    public bool HasOpenTasks { get; set; }

    /// <summary>R1: when set, answers each successive call from this queue (then falls back to
    /// <see cref="HasOpenTasks"/>) -- lets a test open a task "between" the pre-check and the
    /// in-transaction re-check.</summary>
    public Queue<bool> Sequence { get; } = new();

    public int CallCount { get; private set; }

    public Task<bool> HasOpenTasksAsync(Guid jobId, CancellationToken ct = default)
    {
        CallCount++;
        return Task.FromResult(Sequence.Count > 0 ? Sequence.Dequeue() : HasOpenTasks);
    }
}

/// <summary>P2-WP6 read port double. Only the members the unit-tested services consult carry
/// state; the projection reads are integration-tested against Postgres.</summary>
public sealed class FakeInvoiceQueryRepository : IInvoiceQueryRepository
{
    public bool HasSettled { get; set; }
    public int SettledCallCount { get; private set; }
    public bool HasActive { get; set; }
    public bool HasPayment { get; set; }
    public string? InvoicePrefix { get; set; } = "INV-";
    public Invoice? Invoice { get; set; }

    public Task<Invoice?> FindInvoiceAsync(Guid invoiceId, CancellationToken ct = default) =>
        Task.FromResult(Invoice is not null && Invoice.Id == invoiceId ? Invoice : null);

    public Task<InvoiceDetail?> GetDetailAsync(Guid invoiceId, CancellationToken ct = default) =>
        Task.FromResult<InvoiceDetail?>(null);

    public Task<IReadOnlyList<InvoiceListItem>> ListByJobAsync(Guid jobId, CancellationToken ct = default) =>
        Task.FromResult<IReadOnlyList<InvoiceListItem>>([]);

    public Task<InvoiceListPage> ListAsync(string? status, int page, int pageSize, CancellationToken ct = default) =>
        Task.FromResult(new InvoiceListPage([], 0));

    public Task<bool> HasActiveInvoiceAsync(Guid jobId, CancellationToken ct = default) => Task.FromResult(HasActive);

    public Task<bool> HasSettledActiveInvoiceAsync(Guid jobId, CancellationToken ct = default)
    {
        SettledCallCount++;
        return Task.FromResult(HasSettled);
    }

    public Task<bool> HasAnyPaymentAsync(Guid invoiceId, CancellationToken ct = default) => Task.FromResult(HasPayment);

    public Task<string?> GetInvoicePrefixAsync(CancellationToken ct = default) => Task.FromResult(InvoicePrefix);
}

/// <summary>D3: assignment port double. By default every job/vehicle counts as assigned (so
/// the pre-existing mechanic tests keep exercising the role/transition logic they test);
/// set <see cref="AssignAll"/> false and list the assigned ids to test scoping.</summary>
public sealed class FakeJobAssignmentQueryRepository : IJobAssignmentQueryRepository
{
    public bool AssignAll { get; set; } = true;
    public HashSet<Guid> AssignedJobIds { get; } = [];
    public HashSet<Guid> AssignedVehicleIds { get; } = [];
    public int CallCount { get; private set; }

    public Task<bool> IsJobAssignedAsync(Guid jobId, Guid mechanicId, CancellationToken ct = default)
    {
        CallCount++;
        return Task.FromResult(AssignAll || AssignedJobIds.Contains(jobId));
    }

    public Task<bool> IsVehicleOnAssignedJobAsync(Guid vehicleId, Guid mechanicId, CancellationToken ct = default)
    {
        CallCount++;
        return Task.FromResult(AssignAll || AssignedVehicleIds.Contains(vehicleId));
    }
}

/// <summary>D6: garage settings double -- defaults 15.00 / 500.00 unless overridden.</summary>
public sealed class FakeGarageProfileQueryRepository : IGarageProfileQueryRepository
{
    public decimal DiscountLimitPercent { get; set; } = IGarageProfileQueryRepository.DefaultDiscountLimitPercent;
    public decimal EstimateApprovalThreshold { get; set; } = IGarageProfileQueryRepository.DefaultEstimateApprovalThreshold;

    public Task<GarageProfile?> GetAsync(Guid garageId, CancellationToken ct = default) =>
        Task.FromResult<GarageProfile?>(new GarageProfile(
            "Garage", IGarageProfileQueryRepository.DefaultCurrency, IGarageProfileQueryRepository.DefaultTimezone,
            DiscountLimitPercent, EstimateApprovalThreshold));

    public Task<GarageBusinessRules> GetBusinessRulesAsync(CancellationToken ct = default) =>
        Task.FromResult(new GarageBusinessRules(DiscountLimitPercent, EstimateApprovalThreshold));
}

public static class TestScopes
{
    /// <summary>A D3 access scope in which every job/vehicle counts as assigned.</summary>
    public static GarageOS.Application.Jobs.JobAccessScope AllAssigned(ICurrentTenant tenant) =>
        new(new FakeJobAssignmentQueryRepository(), tenant);

    public static GarageOS.Application.Jobs.JobAccessScope With(FakeJobAssignmentQueryRepository assignments, ICurrentTenant tenant) =>
        new(assignments, tenant);
}
