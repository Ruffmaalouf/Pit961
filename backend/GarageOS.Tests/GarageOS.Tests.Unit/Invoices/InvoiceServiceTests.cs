using GarageOS.Application.Abstractions;
using GarageOS.Application.Common;
using GarageOS.Application.Invoices;
using GarageOS.Application.Jobs;
using GarageOS.Domain.Common;
using GarageOS.Domain.Entities;

namespace GarageOS.Tests.Unit.Invoices;

/// <summary>P2-WP6. InvoiceService precondition matrix, void rules and role matrices against
/// hand-rolled fakes (no mocking library in this codebase). The real JobStatusService is used
/// so the job side-effects (completed -> invoiced, invoiced -> completed) are observed.</summary>
public class InvoiceServiceTests
{
    private sealed class Tenant : ICurrentTenant
    {
        public Guid GarageId { get; init; } = Guid.NewGuid();
        public Guid UserId { get; init; } = Guid.NewGuid();
        public string Role { get; set; } = "owner";
    }

    private sealed class Jobs : IJobQueryRepository, IJobMutationRepository
    {
        public Job? Job { get; set; }
        public List<(string From, string To, string? Reason)> Transitions { get; } = [];

        public Task<Job?> FindByIdAsync(Guid jobId, CancellationToken ct = default) =>
            Task.FromResult(Job is not null && Job.Id == jobId ? Job : null);
        public Task<IReadOnlyList<JobHistoryEntry>> GetHistoryAsync(Guid jobId, CancellationToken ct = default) =>
            throw new NotSupportedException();
        public Task<FloorBoardResult> GetFloorBoardAsync(Guid? assignedToMechanicId, bool customerFirstNameOnly, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<JobDisplayNames> GetDisplayNamesAsync(Guid garageId, Guid customerId, Guid vehicleId, Guid? primaryMechanicId, Guid? secondaryMechanicId, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<string> AllocateNextJobNumberAsync(Guid garageId, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<Job> InsertAsync(Job job, CancellationToken ct = default) => throw new NotSupportedException();
        public Task UpdateIntakeDetailsAsync(Guid jobId, UpdateJobIntakeFields fields, CancellationToken ct = default) =>
            throw new NotSupportedException();

        public Task<Job> TransitionStatusAsync(Guid jobId, string fromStatus, string toStatus, Guid actorId,
            string actorRole, string? reason, CancellationToken ct = default)
        {
            Assert.Equal(Job!.Status, fromStatus);
            Transitions.Add((fromStatus, toStatus, reason));
            Job.Status = toStatus;
            return Task.FromResult(Job);
        }
    }

    private sealed class Invoices : IInvoiceMutationRepository
    {
        public Invoice? Stored { get; set; }
        public NewInvoiceFields? Inserted { get; private set; }
        public int VoidCalls { get; private set; }
        public bool ThrowDuplicate { get; set; }
        public InvoiceVoidWriteOutcome? ForceVoidOutcome { get; set; }

        public Task<Invoice?> FindByIdAsync(Guid invoiceId, CancellationToken ct = default) =>
            Task.FromResult(Stored is not null && Stored.Id == invoiceId ? Stored : null);
        public Task<string> AllocateNextInvoiceNumberAsync(Guid garageId, string prefix, CancellationToken ct = default) =>
            Task.FromResult(prefix + "000001");

        public Task<Invoice> InsertAsync(NewInvoiceFields fields, CancellationToken ct = default)
        {
            if (ThrowDuplicate) throw new DuplicateActiveInvoiceException(fields.JobId);
            Inserted = fields;
            Stored = new Invoice
            {
                GarageId = fields.GarageId, JobId = fields.JobId, EstimateId = fields.EstimateId,
                InvoiceNumber = fields.InvoicePrefix + "000001", Status = InvoiceStatuses.Unpaid,
                Subtotal = fields.Subtotal, DiscountAmount = fields.DiscountAmount, TaxAmount = fields.TaxAmount,
                Total = fields.Total, CreatedBy = fields.CreatedBy,
            };
            return Task.FromResult(Stored);
        }

        public Task<InvoiceVoidWriteOutcome> VoidAsync(Guid invoiceId, Guid voidedBy, string reason, CancellationToken ct = default)
        {
            VoidCalls++;
            if (ForceVoidOutcome is { } forced) return Task.FromResult(forced);
            Stored!.Status = InvoiceStatuses.Voided;
            Stored.VoidedBy = voidedBy;
            Stored.VoidReason = reason;
            Stored.VoidedAt = DateTimeOffset.UtcNow;
            return Task.FromResult(InvoiceVoidWriteOutcome.Ok);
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

    private sealed record Harness(
        InvoiceService Service, Tenant Tenant, Jobs Jobs, Invoices Invoices,
        FakeInvoiceQueryRepository Read, FakeEstimateQueryRepository Estimates, InlineUnitOfWork Uow,
        FakeRepairTaskQueryRepository Tasks);

    private static Harness Build(string role = "owner", string jobStatus = JobStatuses.Completed, bool approvedEstimate = true)
    {
        var tenant = new Tenant { Role = role };
        var jobs = new Jobs
        {
            Job = new Job
            {
                GarageId = tenant.GarageId, Status = jobStatus, JobNumber = "J-000001",
                CustomerId = Guid.NewGuid(), VehicleId = Guid.NewGuid(), CreatedBy = Guid.NewGuid(),
            },
        };
        var estimates = new FakeEstimateQueryRepository
        {
            ApprovedEstimate = approvedEstimate
                ? new Estimate
                {
                    GarageId = tenant.GarageId, JobId = jobs.Job.Id, Status = "approved",
                    Subtotal = 120m, DiscountAmount = 20m, TaxAmount = 0m, Total = 100m,
                }
                : null,
        };
        if (estimates.ApprovedEstimate is { } approved)
        {
            // Fix round: invoices bill the approved LINES; one approved 120.00 line matches the
            // estimate's 120.00 subtotal (DiscountAmount 20 -> total 100).
            estimates.Items.Add(new EstimateItem
            {
                GarageId = tenant.GarageId, EstimateId = approved.Id, Type = "labor", Description = "Work",
                Quantity = 1m, UnitPrice = 120m, ApprovalStatus = "approved",
            });
        }
        var invoices = new Invoices();
        var read = new FakeInvoiceQueryRepository();
        var uow = new InlineUnitOfWork();
        var tasks = new FakeRepairTaskQueryRepository();
        var jobStatusService = new JobStatusService(jobs, estimates, read, tasks, tenant, TestScopes.AllAssigned(tenant));
        var service = new InvoiceService(invoices, read, jobs, estimates, tasks, jobStatusService, uow, tenant);
        return new Harness(service, tenant, jobs, invoices, read, estimates, uow, tasks);
    }

    private static Invoice SeedInvoice(Harness h, string status = InvoiceStatuses.Unpaid, decimal totalPaid = 0m)
    {
        h.Jobs.Job!.Status = JobStatuses.Invoiced;
        h.Invoices.Stored = new Invoice
        {
            GarageId = h.Tenant.GarageId, JobId = h.Jobs.Job.Id, InvoiceNumber = "INV-000007",
            Status = status, Total = 100m, Subtotal = 100m, TotalPaid = totalPaid,
        };
        return h.Invoices.Stored;
    }

    // ---- Generate: happy path -----------------------------------------------------------

    [Fact]
    public async Task Generate_CopiesAmountsFromApprovedEstimate_AndMarksJobInvoicedInSameUnitOfWork()
    {
        var h = Build();

        var result = await h.Service.GenerateAsync(h.Jobs.Job!.Id);

        Assert.Equal(InvoiceOutcome.Ok, result.Outcome);
        var f = h.Invoices.Inserted!;
        Assert.Equal(h.Estimates.ApprovedEstimate!.Id, f.EstimateId);
        Assert.Equal((120m, 20m, 0m, 100m), (f.Subtotal, f.DiscountAmount, f.TaxAmount, f.Total));
        Assert.Equal(h.Tenant.GarageId, f.GarageId);
        Assert.Equal(h.Tenant.UserId, f.CreatedBy);
        Assert.Equal("INV-", f.InvoicePrefix);
        Assert.Equal(1, h.Uow.Calls);
        Assert.Equal(JobStatuses.Invoiced, h.Jobs.Job.Status);
        var t = Assert.Single(h.Jobs.Transitions);
        Assert.Equal((JobStatuses.Completed, JobStatuses.Invoiced), (t.From, t.To));
        Assert.Contains("INV-000001", t.Reason);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("   ")]
    public async Task Generate_BlankPrefix_FallsBackToINV(string? prefix)
    {
        var h = Build();
        h.Read.InvoicePrefix = prefix;
        await h.Service.GenerateAsync(h.Jobs.Job!.Id);
        Assert.Equal("INV-", h.Invoices.Inserted!.InvoicePrefix);
    }

    [Fact]
    public async Task Generate_UsesConfiguredPrefix_Trimmed()
    {
        var h = Build();
        h.Read.InvoicePrefix = " GAR- ";
        await h.Service.GenerateAsync(h.Jobs.Job!.Id);
        Assert.Equal("GAR-", h.Invoices.Inserted!.InvoicePrefix);
    }

    // ---- Generate: fix round (approved lines, guards, recovery) -------------------------

    [Fact]
    public async Task Generate_PartialApproval_BillsOnlyTheApprovedLines_WithTheStoredPercent()
    {
        var h = Build();
        var e = h.Estimates.ApprovedEstimate!;
        e.Status = "partially_approved";
        e.Subtotal = 150m; e.DiscountPercent = 10m; e.DiscountAmount = 15m; e.Total = 135m;
        h.Estimates.Items.Clear();
        h.Estimates.Items.Add(new EstimateItem { EstimateId = e.Id, Quantity = 1m, UnitPrice = 100m, ApprovalStatus = "approved" });
        h.Estimates.Items.Add(new EstimateItem { EstimateId = e.Id, Quantity = 1m, UnitPrice = 50m, ApprovalStatus = "rejected" });

        var result = await h.Service.GenerateAsync(h.Jobs.Job!.Id);

        Assert.Equal(InvoiceOutcome.Ok, result.Outcome);
        var f = h.Invoices.Inserted!;
        Assert.Equal((100m, 10m, 0m, 90m), (f.Subtotal, f.DiscountAmount, f.TaxAmount, f.Total));
    }

    [Fact]
    public async Task Generate_MoreThanOneApprovedEstimate_IsRejected_NothingWritten()
    {
        var h = Build();
        h.Estimates.ApprovedCount = 2;

        var result = await h.Service.GenerateAsync(h.Jobs.Job!.Id);

        Assert.Equal(InvoiceOutcome.MultipleApprovedEstimates, result.Outcome);
        Assert.Null(h.Invoices.Inserted);
        Assert.Empty(h.Jobs.Transitions);
    }

    [Fact]
    public async Task Generate_ApprovedLinesUnknown_IsRejected()
    {
        var h = Build();
        h.Estimates.ApprovedEstimate!.Status = "partially_approved";
        foreach (var i in h.Estimates.Items) i.ApprovalStatus = "pending";

        var result = await h.Service.GenerateAsync(h.Jobs.Job!.Id);

        Assert.Equal(InvoiceOutcome.ApprovedLinesUnknown, result.Outcome);
        Assert.Null(h.Invoices.Inserted);
    }

    [Theory]
    [InlineData("superseded", 120, 20)]
    [InlineData("approved", 125, 20)]   // re-quoted subtotal
    [InlineData("approved", 120, 25)]   // re-discounted
    public async Task Generate_EstimateChangedBeforeTheLockedReread_IsRejected_NothingWritten(string status, decimal subtotal, decimal discount)
    {
        var h = Build();
        var e = h.Estimates.ApprovedEstimate!;
        h.Estimates.LockedReread = () => new Estimate
        {
            Id = e.Id, GarageId = e.GarageId, JobId = e.JobId, Status = status,
            Subtotal = subtotal, DiscountAmount = discount, TaxAmount = e.TaxAmount, Total = subtotal - discount,
        };

        var result = await h.Service.GenerateAsync(h.Jobs.Job!.Id);

        Assert.Equal(InvoiceOutcome.EstimateChanged, result.Outcome);
        Assert.Null(h.Invoices.Inserted);
        Assert.Empty(h.Jobs.Transitions);
    }

    [Fact]
    public async Task Generate_EstimateGoneAtTheLockedReread_IsRejected()
    {
        var h = Build();
        h.Estimates.LockedReread = () => null;

        var result = await h.Service.GenerateAsync(h.Jobs.Job!.Id);

        Assert.Equal(InvoiceOutcome.EstimateChanged, result.Outcome);
        Assert.Null(h.Invoices.Inserted);
    }

    [Theory]
    [InlineData(JobStatuses.Completed)]
    [InlineData(JobStatuses.Invoiced)] // legacy recovery path is guarded too
    public async Task Generate_JobWithAnOpenRepairTask_IsRejected_NothingWrittenNoTransaction(string jobStatus)
    {
        var h = Build(jobStatus: jobStatus);
        h.Tasks.HasOpenTasks = true;

        var result = await h.Service.GenerateAsync(h.Jobs.Job!.Id);

        Assert.Equal(InvoiceOutcome.OpenRepairTasks, result.Outcome);
        Assert.Null(h.Invoices.Inserted);
        Assert.Equal(0, h.Uow.Calls); // no transaction opened, so no invoice number allocated
        Assert.Empty(h.Jobs.Transitions);
        Assert.Equal(jobStatus, h.Jobs.Job.Status);
    }

    /// <summary>R1: a task opened after the pre-check but before the invoice transaction is
    /// caught by the re-check INSIDE the transaction -- nothing is inserted, the job is not
    /// advanced.</summary>
    [Fact]
    public async Task Generate_TaskOpenedAfterThePreCheck_IsCaughtInsideTheTransaction_NothingWritten()
    {
        var h = Build();
        h.Tasks.Sequence.Enqueue(false); // pre-check: no open task
        h.Tasks.Sequence.Enqueue(true);  // in-transaction re-check: a task appeared

        var result = await h.Service.GenerateAsync(h.Jobs.Job!.Id);

        Assert.Equal(InvoiceOutcome.OpenRepairTasks, result.Outcome);
        Assert.Equal(2, h.Tasks.CallCount);
        Assert.Null(h.Invoices.Inserted);
        Assert.Empty(h.Jobs.Transitions);
        Assert.Equal(JobStatuses.Completed, h.Jobs.Job.Status);
    }

    [Theory]
    [InlineData("approved")]
    [InlineData("partially_approved")]
    public async Task Generate_NegativeStoredDiscount_IsDiscountExceedsTotal_NothingWritten(string status)
    {
        var h = Build();
        var e = h.Estimates.ApprovedEstimate!;
        e.Status = status;
        // Hand-edited legacy data: approved -> the stored amount is reused; partially_approved
        // -> the amount is recomputed from the (negative) stored percent.
        e.DiscountAmount = -5m; e.DiscountPercent = -5m; e.Total = 125m;

        var result = await h.Service.GenerateAsync(h.Jobs.Job!.Id);

        Assert.Equal(InvoiceOutcome.DiscountExceedsTotal, result.Outcome);
        Assert.Null(h.Invoices.Inserted);
        Assert.Equal(0, h.Uow.Calls);
        Assert.Empty(h.Jobs.Transitions);
    }

    [Fact]
    public async Task Generate_LegacyInvoicedJobWithoutActiveInvoice_IsRecovered_JobNotTransitionedAgain()
    {
        var h = Build(jobStatus: JobStatuses.Invoiced);

        var result = await h.Service.GenerateAsync(h.Jobs.Job!.Id);

        Assert.Equal(InvoiceOutcome.Ok, result.Outcome);
        Assert.NotNull(h.Invoices.Inserted);
        Assert.Empty(h.Jobs.Transitions);
        Assert.Equal(JobStatuses.Invoiced, h.Jobs.Job.Status);
    }

    [Fact]
    public async Task Generate_InvoicedJobThatHasAnActiveInvoice_IsStillAlreadyInvoiced()
    {
        var h = Build(jobStatus: JobStatuses.Invoiced);
        h.Read.HasActive = true;

        var result = await h.Service.GenerateAsync(h.Jobs.Job!.Id);

        Assert.Equal(InvoiceOutcome.AlreadyInvoiced, result.Outcome);
    }

    // ---- Generate: precondition matrix --------------------------------------------------

    [Theory]
    [InlineData(JobStatuses.CheckedIn)]
    [InlineData(JobStatuses.EstimatePending)]
    [InlineData(JobStatuses.AwaitingApproval)]
    [InlineData(JobStatuses.Approved)]
    [InlineData(JobStatuses.InProgress)]
    [InlineData(JobStatuses.Closed)]
    [InlineData(JobStatuses.Cancelled)]
    public async Task Generate_JobNotCompleted_IsRejected_NothingWritten(string status)
    {
        var h = Build(jobStatus: status);
        var result = await h.Service.GenerateAsync(h.Jobs.Job!.Id);
        Assert.Equal(InvoiceOutcome.JobNotCompleted, result.Outcome);
        Assert.Null(h.Invoices.Inserted);
        Assert.Empty(h.Jobs.Transitions);
    }

    [Fact]
    public async Task Generate_NoApprovedActiveEstimate_IsRejected()
    {
        var h = Build(approvedEstimate: false);
        var result = await h.Service.GenerateAsync(h.Jobs.Job!.Id);
        Assert.Equal(InvoiceOutcome.NoApprovedEstimate, result.Outcome);
        Assert.Null(h.Invoices.Inserted);
        Assert.Empty(h.Jobs.Transitions);
    }

    [Fact]
    public async Task Generate_ActiveInvoiceExists_IsRejected()
    {
        var h = Build();
        h.Read.HasActive = true;
        var result = await h.Service.GenerateAsync(h.Jobs.Job!.Id);
        Assert.Equal(InvoiceOutcome.AlreadyInvoiced, result.Outcome);
        Assert.Null(h.Invoices.Inserted);
    }

    [Fact]
    public async Task Generate_UniqueIndexRace_MapsToAlreadyInvoiced_JobUntouched()
    {
        var h = Build();
        h.Invoices.ThrowDuplicate = true;
        var result = await h.Service.GenerateAsync(h.Jobs.Job!.Id);
        Assert.Equal(InvoiceOutcome.AlreadyInvoiced, result.Outcome);
        Assert.Empty(h.Jobs.Transitions);
        Assert.Equal(JobStatuses.Completed, h.Jobs.Job!.Status);
    }

    [Fact]
    public async Task Generate_UnknownJob_IsNotFound()
    {
        var h = Build();
        Assert.Equal(InvoiceOutcome.NotFound, (await h.Service.GenerateAsync(Guid.NewGuid())).Outcome);
    }

    [Fact]
    public async Task Generate_OtherTenantsJob_ThrowsTenantOwnership()
    {
        var h = Build();
        h.Jobs.Job!.GarageId = Guid.NewGuid();
        await Assert.ThrowsAsync<TenantOwnershipException>(() => h.Service.GenerateAsync(h.Jobs.Job.Id));
        Assert.Null(h.Invoices.Inserted);
    }

    [Theory]
    [InlineData("owner", true)]
    [InlineData("manager", true)]
    [InlineData("advisor", true)]
    [InlineData("accountant", false)]
    [InlineData("mechanic", false)]
    public async Task Generate_RoleMatrix(string role, bool allowed)
    {
        var h = Build(role);
        if (allowed)
        {
            Assert.Equal(InvoiceOutcome.Ok, (await h.Service.GenerateAsync(h.Jobs.Job!.Id)).Outcome);
        }
        else
        {
            await Assert.ThrowsAsync<RolePermissionException>(() => h.Service.GenerateAsync(h.Jobs.Job!.Id));
            Assert.Null(h.Invoices.Inserted);
        }
    }

    // ---- Void ---------------------------------------------------------------------------

    [Fact]
    public async Task Void_Unpaid_SetsVoidFields_AndRevertsJobToCompleted()
    {
        var h = Build();
        var invoice = SeedInvoice(h);

        var result = await h.Service.VoidAsync(invoice.Id, "  Wrong customer  ");

        Assert.Equal(InvoiceOutcome.Ok, result.Outcome);
        Assert.Equal(InvoiceStatuses.Voided, invoice.Status);
        Assert.Equal("Wrong customer", invoice.VoidReason);
        Assert.Equal(h.Tenant.UserId, invoice.VoidedBy);
        Assert.Equal(JobStatuses.Completed, h.Jobs.Job!.Status);
        var t = Assert.Single(h.Jobs.Transitions);
        Assert.Equal((JobStatuses.Invoiced, JobStatuses.Completed), (t.From, t.To));
        Assert.Contains("INV-000007", t.Reason);
        // Fix round: the free-text void reason stays on the invoice, never in the job history.
        Assert.DoesNotContain("Wrong customer", t.Reason);
    }

    [Theory]
    [InlineData("manager")]
    [InlineData("advisor")]
    [InlineData("accountant")]
    [InlineData("mechanic")]
    public async Task Void_IsOwnerOnly(string role)
    {
        var h = Build(role);
        var invoice = SeedInvoice(h);
        await Assert.ThrowsAsync<RolePermissionException>(() => h.Service.VoidAsync(invoice.Id, "reason"));
        Assert.Equal(0, h.Invoices.VoidCalls);
        Assert.Equal(InvoiceStatuses.Unpaid, invoice.Status);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public async Task Void_ReasonRequired(string? reason)
    {
        var h = Build();
        var invoice = SeedInvoice(h);
        var ex = await Assert.ThrowsAsync<RequestValidationException>(() => h.Service.VoidAsync(invoice.Id, reason));
        Assert.Equal(InvoiceMessages.VoidReasonRequired, ex.Title);
        Assert.Equal(0, h.Invoices.VoidCalls);
    }

    [Fact]
    public async Task Void_ReasonTooLong_IsRejected()
    {
        var h = Build();
        var invoice = SeedInvoice(h);
        var ex = await Assert.ThrowsAsync<RequestValidationException>(
            () => h.Service.VoidAsync(invoice.Id, new string('x', InvoiceService.MaxVoidReasonLength + 1)));
        Assert.Equal(InvoiceMessages.VoidReasonTooLong, ex.Title);
    }

    [Fact]
    public async Task Void_WithTotalPaid_IsRejected_NothingChanged()
    {
        var h = Build();
        var invoice = SeedInvoice(h, InvoiceStatuses.Partial, 10m);
        Assert.Equal(InvoiceOutcome.HasPayments, (await h.Service.VoidAsync(invoice.Id, "r")).Outcome);
        Assert.Equal(0, h.Invoices.VoidCalls);
        Assert.Equal(JobStatuses.Invoiced, h.Jobs.Job!.Status);
    }

    [Fact]
    public async Task Void_WithAnyPaymentRow_IsRejected_EvenIfTotalPaidIsZero()
    {
        var h = Build();
        var invoice = SeedInvoice(h);
        h.Read.HasPayment = true;
        Assert.Equal(InvoiceOutcome.HasPayments, (await h.Service.VoidAsync(invoice.Id, "r")).Outcome);
        Assert.Equal(0, h.Invoices.VoidCalls);
    }

    [Fact]
    public async Task Void_PaymentRacesInUnderLock_RepositoryVerdictWins_JobUntouched()
    {
        var h = Build();
        var invoice = SeedInvoice(h);
        h.Invoices.ForceVoidOutcome = InvoiceVoidWriteOutcome.HasPayments;
        Assert.Equal(InvoiceOutcome.HasPayments, (await h.Service.VoidAsync(invoice.Id, "r")).Outcome);
        Assert.Empty(h.Jobs.Transitions);
    }

    [Fact]
    public async Task Void_AlreadyVoided_IsRejected()
    {
        var h = Build();
        var invoice = SeedInvoice(h, InvoiceStatuses.Voided);
        Assert.Equal(InvoiceOutcome.AlreadyVoided, (await h.Service.VoidAsync(invoice.Id, "r")).Outcome);
        Assert.Equal(0, h.Invoices.VoidCalls);
    }

    [Fact]
    public async Task Void_JobNoLongerInvoiced_IsRejected()
    {
        var h = Build();
        var invoice = SeedInvoice(h);
        h.Jobs.Job!.Status = JobStatuses.Closed;
        Assert.Equal(InvoiceOutcome.JobNotInvoiced, (await h.Service.VoidAsync(invoice.Id, "r")).Outcome);
        Assert.Equal(0, h.Invoices.VoidCalls);
    }

    [Fact]
    public async Task Void_UnknownInvoice_IsNotFound()
    {
        var h = Build();
        Assert.Equal(InvoiceOutcome.NotFound, (await h.Service.VoidAsync(Guid.NewGuid(), "r")).Outcome);
    }

    // ---- Reads ----------------------------------------------------------------------------

    [Theory]
    [InlineData("owner", true)]
    [InlineData("manager", true)]
    [InlineData("advisor", true)]
    [InlineData("accountant", true)]
    [InlineData("mechanic", false)]
    public async Task Reads_RoleMatrix(string role, bool allowed)
    {
        var h = Build(role);
        if (allowed)
        {
            await h.Service.ListAsync(null, 1, 25);
            Assert.NotNull(await h.Service.ListByJobAsync(h.Jobs.Job!.Id));
            Assert.Null(await h.Service.GetDetailAsync(Guid.NewGuid()));
        }
        else
        {
            await Assert.ThrowsAsync<RolePermissionException>(() => h.Service.ListAsync(null, 1, 25));
            await Assert.ThrowsAsync<RolePermissionException>(() => h.Service.ListByJobAsync(h.Jobs.Job!.Id));
            await Assert.ThrowsAsync<RolePermissionException>(() => h.Service.GetDetailAsync(Guid.NewGuid()));
        }
    }

    [Fact]
    public async Task List_InvalidStatusFilter_Is400()
    {
        var h = Build();
        var ex = await Assert.ThrowsAsync<RequestValidationException>(() => h.Service.ListAsync("open", 1, 25));
        Assert.Equal(InvoiceMessages.InvalidStatusFilter, ex.Title);
    }

    [Fact]
    public async Task ListByJob_UnknownJob_ReturnsNull()
    {
        var h = Build();
        Assert.Null(await h.Service.ListByJobAsync(Guid.NewGuid()));
    }
}
