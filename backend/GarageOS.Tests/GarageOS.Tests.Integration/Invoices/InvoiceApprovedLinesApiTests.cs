using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Reflection;
using System.Text.Json;
using GarageOS.Api.Contracts;
using GarageOS.Application.Abstractions;
using GarageOS.Domain.Common;
using GarageOS.Domain.Entities;
using GarageOS.Tests.Integration.TestSupport;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using static GarageOS.Tests.Integration.Invoices.InvoiceTestSupport;

namespace GarageOS.Tests.Integration.Invoices;

/// <summary>
/// Fix round (Security M-1 / QA M1, QA M4, Security L "re-read under lock", small items):
/// per-line customer approval end to end, invoices billed from the APPROVED lines only, the
/// one shared rounding rule, the >1-approved-estimate guard, the zero-total and
/// legacy-recovery paths, and the locked re-verification of the estimate at invoicing time.
/// </summary>
[Collection("Integration")]
public class InvoiceApprovedLinesApiTests(IntegrationTestFixture fixture)
{
    private static EstimateItemRequest Line(string description, decimal quantity, decimal unitPrice, int sort) =>
        new("labor", description, null, quantity, 0m, unitPrice, sort);

    private static async Task<JsonElement> JsonAsync(HttpResponseMessage response)
    {
        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        return doc.RootElement.Clone();
    }

    /// <summary>Creates (owner), optionally discounts and submits an estimate through the API
    /// on a fresh job, returning the job id and the submitted estimate.</summary>
    private static async Task<(Guid JobId, EstimateDto Estimate)> SentEstimateAsync(
        GarageHarness h, decimal? discountPercent, params EstimateItemRequest[] items)
    {
        var job = await h.SeedJobAsync(JobStatuses.EstimatePending);
        var created = await h.SendAsync("owner", HttpMethod.Post, "/api/v1/estimates",
            new CreateEstimateRequest(job.Id, "standard", null, items));
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        var estimate = (await created.Content.ReadFromJsonAsync<EstimateDto>())!;
        if (discountPercent is { } percent)
        {
            var discount = await h.SendAsync("owner", HttpMethod.Post, $"/api/v1/estimates/{estimate.Id}/discount",
                new ApplyDiscountRequest(percent));
            Assert.Equal(HttpStatusCode.OK, discount.StatusCode);
        }
        var submit = await h.SendAsync("owner", HttpMethod.Post, $"/api/v1/estimates/{estimate.Id}/submit");
        Assert.Equal(HttpStatusCode.OK, submit.StatusCode);
        return (job.Id, (await submit.Content.ReadFromJsonAsync<EstimateDto>())!);
    }

    private static Task<HttpResponseMessage> DecideAsync(
        GarageHarness h, Guid estimateId, string decision, IReadOnlyList<Guid>? approvedIds = null, string role = "advisor") =>
        h.SendAsync(role, HttpMethod.Post, $"/api/v1/estimates/{estimateId}/customer-approval",
            new RecordCustomerApprovalRequest(decision, "in_person", "Jane", approvedIds));

    private static async Task CompleteJobAsync(GarageHarness h, Guid jobId)
    {
        await using var db = h.Db();
        var job = await db.Jobs.SingleAsync(j => j.Id == jobId);
        job.Status = JobStatuses.Completed;
        await db.SaveChangesAsync();
    }

    // ---- per-line customer approval --------------------------------------------------

    [Fact]
    public async Task PartialApproval_SetsItemStatuses_ApprovedTotal_AndTheInvoiceBillsOnlyTheApprovedLines_WithTheDiscountPercent()
    {
        var h = await GarageHarness.CreateAsync(fixture);
        // 2 x 50.00 + 1 x 33.25 + 1 x 20.00 = 153.25; 10% discount.
        var (jobId, estimate) = await SentEstimateAsync(h, 10m,
            Line("Pads", 2m, 50m, 0), Line("Rotor skim", 1m, 33.25m, 1), Line("Wipers", 1m, 20m, 2));
        var approvedIds = estimate.Items.Where(i => i.Description != "Wipers").Select(i => i.Id).ToList();

        var decision = await DecideAsync(h, estimate.Id, "partially_approved", approvedIds);

        Assert.Equal(HttpStatusCode.OK, decision.StatusCode);
        var dto = (await decision.Content.ReadFromJsonAsync<EstimateDto>())!;
        Assert.Equal("partially_approved", dto.Status);
        Assert.All(dto.Items, i => Assert.Equal(i.Description == "Wipers" ? "rejected" : "approved", i.ApprovalStatus));
        // approved subtotal 133.25; 10% = 13.325 -> 13.33 (away from zero) -> 119.92
        Assert.Equal(119.92m, dto.ApprovedTotal);
        Assert.Equal(137.92m, dto.Total); // full estimate: 153.25 - 15.33 (15.325 rounded away from zero)

        await CompleteJobAsync(h, jobId);
        var invoice = await GenerateAsync(h, jobId);

        Assert.Equal((133.25m, 13.33m, 0m, 119.92m), (invoice.Subtotal, invoice.DiscountAmount, invoice.TaxAmount, invoice.Total));
        Assert.Equal(InvoiceStatuses.Unpaid, invoice.Status);
        Assert.Equal(2, invoice.LineItems.Count);
        Assert.DoesNotContain(invoice.LineItems, l => l.Description == "Wipers");
        Assert.Equal(invoice.Subtotal, invoice.LineItems.Sum(l => l.LineTotal));
        Assert.Equal(dto.ApprovedTotal, invoice.Total);
    }

    [Fact]
    public async Task FullApproval_InvoiceEqualsTheEstimateTotals()
    {
        var h = await GarageHarness.CreateAsync(fixture);
        var (jobId, estimate) = await SentEstimateAsync(h, 10m,
            Line("Pads", 2m, 50m, 0), Line("Rotor skim", 1m, 33.25m, 1), Line("Wipers", 1m, 20m, 2));

        var decision = await DecideAsync(h, estimate.Id, "approved");
        var dto = (await decision.Content.ReadFromJsonAsync<EstimateDto>())!;
        Assert.All(dto.Items, i => Assert.Equal("approved", i.ApprovalStatus));
        Assert.Equal(dto.Total, dto.ApprovedTotal);

        await CompleteJobAsync(h, jobId);
        var invoice = await GenerateAsync(h, jobId);

        Assert.Equal((dto.Subtotal, dto.DiscountAmount, dto.TaxAmount, dto.Total),
            (invoice.Subtotal, invoice.DiscountAmount, invoice.TaxAmount, invoice.Total));
        Assert.Equal(3, invoice.LineItems.Count);
    }

    [Fact]
    public async Task Rejection_MarksEveryLineRejected_ApprovedTotalZero_AndTheJobCannotBeInvoiced()
    {
        var h = await GarageHarness.CreateAsync(fixture);
        var (jobId, estimate) = await SentEstimateAsync(h, null, Line("Pads", 1m, 80m, 0), Line("Wipers", 1m, 20m, 1));

        var decision = await DecideAsync(h, estimate.Id, "rejected");

        var dto = (await decision.Content.ReadFromJsonAsync<EstimateDto>())!;
        Assert.All(dto.Items, i => Assert.Equal("rejected", i.ApprovalStatus));
        Assert.Equal(0m, dto.ApprovedTotal);

        await CompleteJobAsync(h, jobId);
        var response = await h.SendAsync("owner", HttpMethod.Post, $"/api/v1/jobs/{jobId}/invoices");
        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        Assert.Equal("An invoice can only be generated from an approved estimate.", await ErrorAsync(response));
        await using var db = h.Db();
        Assert.Equal(0, await db.Invoices.CountAsync());
    }

    [Fact]
    public async Task ApprovedTotal_IsNullBeforeADecision_AndForbiddenToAMechanic()
    {
        var h = await GarageHarness.CreateAsync(fixture);
        var (_, estimate) = await SentEstimateAsync(h, null, Line("Pads", 1m, 80m, 0), Line("Wipers", 1m, 20m, 1));
        Assert.Null(estimate.ApprovedTotal);

        await DecideAsync(h, estimate.Id, "partially_approved", [estimate.Items[0].Id]);

        // D3: a mechanic no longer reads estimates at all (403, no body) -- stronger than the
        // previous "approvedTotal is null for a mechanic".
        var mechanic = await h.SendAsync("mechanic", HttpMethod.Get, $"/api/v1/estimates/{estimate.Id}");
        Assert.Equal(System.Net.HttpStatusCode.Forbidden, mechanic.StatusCode);
        Assert.DoesNotContain("approvedTotal", await mechanic.Content.ReadAsStringAsync(), StringComparison.OrdinalIgnoreCase);
        var owner = await JsonAsync(await h.SendAsync("owner", HttpMethod.Get, $"/api/v1/estimates/{estimate.Id}"));
        Assert.Equal(80m, owner.GetProperty("approvedTotal").GetDecimal());
    }

    [Fact]
    public async Task PartialApproval_Validation_ThreeCases_Are400_AndNothingChanges()
    {
        var h = await GarageHarness.CreateAsync(fixture);
        var (jobId, estimate) = await SentEstimateAsync(h, null, Line("Pads", 1m, 80m, 0), Line("Wipers", 1m, 20m, 1));
        var (_, other) = await SentEstimateAsync(h, null, Line("Other", 1m, 10m, 0));

        var none = await DecideAsync(h, estimate.Id, "partially_approved", []);
        var missing = await DecideAsync(h, estimate.Id, "partially_approved", null);
        var foreign = await DecideAsync(h, estimate.Id, "partially_approved", [other.Items[0].Id]);
        var everything = await DecideAsync(h, estimate.Id, "partially_approved", estimate.Items.Select(i => i.Id).ToList());

        foreach (var r in new[] { none, missing, foreign, everything })
        {
            Assert.Equal(HttpStatusCode.BadRequest, r.StatusCode);
        }
        Assert.Equal("Select the lines the customer approved.", await ProblemAssert.TitleAsync(none));
        Assert.Equal("Select the lines the customer approved.", await ProblemAssert.TitleAsync(missing));
        Assert.Equal("An approved line is not part of this estimate.", await ProblemAssert.TitleAsync(foreign));
        Assert.Equal("A partial approval must leave at least one line declined — record a full approval instead.",
            await ProblemAssert.TitleAsync(everything));
        await using var db = h.Db();
        Assert.Equal("sent", (await db.Estimates.SingleAsync(e => e.Id == estimate.Id)).Status);
        Assert.All(await db.EstimateItems.Where(i => i.EstimateId == estimate.Id).ToListAsync(),
            i => Assert.Equal("pending", i.ApprovalStatus));
        _ = jobId;
    }

    [Fact]
    public async Task NewRevision_ResetsEveryLineToPending_AndApprovedTotalToNull()
    {
        var h = await GarageHarness.CreateAsync(fixture);
        var (_, estimate) = await SentEstimateAsync(h, null, Line("Pads", 1m, 80m, 0), Line("Wipers", 1m, 20m, 1));
        await DecideAsync(h, estimate.Id, "partially_approved", [estimate.Items[0].Id]);

        var revision = await h.SendAsync("owner", HttpMethod.Post, $"/api/v1/estimates/{estimate.Id}/revisions");

        Assert.Equal(HttpStatusCode.Created, revision.StatusCode);
        var dto = (await revision.Content.ReadFromJsonAsync<EstimateDto>())!;
        Assert.Equal(2, dto.Items.Count);
        Assert.All(dto.Items, i => Assert.Equal("pending", i.ApprovalStatus));
        Assert.Null(dto.ApprovedTotal);
    }

    // ---- invoice generation guards ---------------------------------------------------

    [Fact]
    public async Task TwoApprovedActiveEstimates_Is409_NothingWritten()
    {
        var h = await GarageHarness.CreateAsync(fixture);
        var (job, _) = await CompletedJobWithApprovedEstimateAsync(h);
        await h.SeedEstimateAsync(job.Id, "approved", subtotal: 40m, revision: 2);

        var response = await h.SendAsync("owner", HttpMethod.Post, $"/api/v1/jobs/{job.Id}/invoices");

        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        Assert.Equal("This job has more than one approved estimate. Consolidate them into a single revision before invoicing.",
            await ErrorAsync(response));
        await using var db = h.Db();
        Assert.Equal(0, await db.Invoices.CountAsync());
        Assert.Equal(JobStatuses.Completed, (await db.Jobs.SingleAsync()).Status);
    }

    [Fact]
    public async Task ZeroTotalInvoice_IsCreatedPaid()
    {
        var h = await GarageHarness.CreateAsync(fixture);
        var job = await h.SeedJobAsync(JobStatuses.Completed);
        var estimate = await h.SeedEstimateAsync(job.Id, "approved", subtotal: 0m);
        await using (var db = h.Db())
        {
            db.EstimateItems.Add(new EstimateItem
            {
                GarageId = h.GarageId, EstimateId = estimate.Id, Type = "labor", Description = "Goodwill check",
                Quantity = 1m, UnitPrice = 0m, ApprovalStatus = "approved",
            });
            await db.SaveChangesAsync();
        }

        var invoice = await GenerateAsync(h, job.Id);

        Assert.Equal(0m, invoice.Total);
        Assert.Equal(InvoiceStatuses.Paid, invoice.Status);
        Assert.Equal(0m, invoice.BalanceDue);
        await using var check = h.Db();
        Assert.Equal(JobStatuses.Invoiced, (await check.Jobs.SingleAsync()).Status);
    }

    [Fact]
    public async Task LegacyRecovery_JobAlreadyInvoicedWithoutAnActiveInvoice_GetsAnInvoice_JobStaysInvoiced()
    {
        var h = await GarageHarness.CreateAsync(fixture);
        var (job, estimate) = await CompletedJobWithApprovedEstimateAsync(h);
        await using (var db = h.Db())
        {
            (await db.Jobs.SingleAsync()).Status = JobStatuses.Invoiced;
            await db.SaveChangesAsync();
        }

        var invoice = await GenerateAsync(h, job.Id);

        Assert.Equal(estimate.Id, invoice.EstimateId);
        Assert.Equal(150m, invoice.Total);
        await using var check = h.Db();
        Assert.Equal(JobStatuses.Invoiced, (await check.Jobs.SingleAsync()).Status);
        Assert.Equal(0, await check.JobHistory.CountAsync(e => e.JobId == job.Id)); // no fake transition recorded
        var again = await h.SendAsync("owner", HttpMethod.Post, $"/api/v1/jobs/{job.Id}/invoices");
        Assert.Equal(HttpStatusCode.Conflict, again.StatusCode); // now it has an active invoice
    }

    [Fact]
    public async Task LegacyApprovedEstimate_WithAllLinesStillPending_BillsEveryLine()
    {
        var h = await GarageHarness.CreateAsync(fixture);
        var (job, estimate) = await CompletedJobWithApprovedEstimateAsync(h);
        await using (var db = h.Db())
        {
            foreach (var item in await db.EstimateItems.ToListAsync()) item.ApprovalStatus = "pending";
            await db.SaveChangesAsync();
        }

        var invoice = await GenerateAsync(h, job.Id);

        Assert.Equal(150m, invoice.Total);
        Assert.Equal(2, invoice.LineItems.Count);
        _ = estimate;
    }

    [Fact]
    public async Task LegacyPartiallyApprovedEstimate_WithNoRecordedLines_Is409()
    {
        var h = await GarageHarness.CreateAsync(fixture);
        var (job, _) = await CompletedJobWithApprovedEstimateAsync(h, estimateStatus: "partially_approved");
        await using (var db = h.Db())
        {
            foreach (var item in await db.EstimateItems.ToListAsync()) item.ApprovalStatus = "pending";
            await db.SaveChangesAsync();
        }

        var response = await h.SendAsync("owner", HttpMethod.Post, $"/api/v1/jobs/{job.Id}/invoices");

        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        Assert.Equal("The approved lines of this estimate were not recorded. Create a new revision and record the customer's decision again before invoicing.",
            await ErrorAsync(response));
    }

    [Fact]
    public async Task LegacyApprovedEstimate_WithAStoredDiscountLargerThanTheSubtotal_Is409_NothingWritten()
    {
        // Security re-verification (LOW): rows written before the 100% cap may carry a
        // DiscountAmount above the subtotal; full approval reuses it, which would bill a
        // negative invoice.
        var h = await GarageHarness.CreateAsync(fixture);
        var (job, estimate) = await CompletedJobWithApprovedEstimateAsync(h); // subtotal 150
        await using (var db = h.Db())
        {
            var row = await db.Estimates.SingleAsync(e => e.Id == estimate.Id);
            row.DiscountAmount = 200m;
            row.Total = -50m;
            await db.SaveChangesAsync();
        }

        var response = await h.SendAsync("owner", HttpMethod.Post, $"/api/v1/jobs/{job.Id}/invoices");

        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        Assert.Equal("The estimate's discount is larger than its total. Create a new revision before invoicing.",
            await ErrorAsync(response));
        await using var check = h.Db();
        Assert.Equal(0, await check.Invoices.CountAsync());
        Assert.Equal(JobStatuses.Completed, (await check.Jobs.SingleAsync()).Status);
    }

    [Fact]
    public async Task LegacyApprovedEstimate_WithANegativeStoredDiscount_Is409_NotA500_NothingWritten()
    {
        // Residual Security finding: a hand-edited negative discount_amount (estimates has no
        // CHECK on it) used to reach ck_invoices_discount_nonnegative and surface as a 500.
        var h = await GarageHarness.CreateAsync(fixture);
        var (job, estimate) = await CompletedJobWithApprovedEstimateAsync(h); // subtotal 150
        await using (var db = h.Db())
        {
            var row = await db.Estimates.SingleAsync(e => e.Id == estimate.Id);
            row.DiscountAmount = -5m;
            row.Total = 155m;
            await db.SaveChangesAsync();
        }

        var response = await h.SendAsync("owner", HttpMethod.Post, $"/api/v1/jobs/{job.Id}/invoices");

        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        Assert.Equal("The estimate's discount is larger than its total. Create a new revision before invoicing.",
            await ErrorAsync(response));
        await using var check = h.Db();
        Assert.Equal(0, await check.Invoices.CountAsync());
        Assert.Equal(JobStatuses.Completed, (await check.Jobs.SingleAsync()).Status);
    }

    [Theory]
    [InlineData(RepairTaskStatuses.Pending)]
    [InlineData(RepairTaskStatuses.InProgress)]
    [InlineData(RepairTaskStatuses.Paused)]
    public async Task CompletedJobWithAnOpenRepairTask_Is409_NothingWritten_NoNumberAllocated(string openStatus)
    {
        var h = await GarageHarness.CreateAsync(fixture);
        var (job, _) = await CompletedJobWithApprovedEstimateAsync(h);
        await ResourceSeedHelpers.SeedRepairTaskAsync(fixture, h.GarageId, job.Id, status: openStatus);

        var response = await h.SendAsync("owner", HttpMethod.Post, $"/api/v1/jobs/{job.Id}/invoices");

        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        Assert.Equal("Finish or cancel the open repair tasks before invoicing the job.", await ErrorAsync(response));
        await using var check = h.Db();
        Assert.Equal(0, await check.Invoices.CountAsync());
        Assert.Equal(JobStatuses.Completed, (await check.Jobs.SingleAsync()).Status);
        Assert.Equal(0, await check.JobHistory.CountAsync(e => e.JobId == job.Id));
    }

    [Fact]
    public async Task TaskAddedToACompletedJobViaTheApi_BlocksInvoicing_UntilItIsCancelled()
    {
        var h = await GarageHarness.CreateAsync(fixture);
        var (job, _) = await CompletedJobWithApprovedEstimateAsync(h);

        var create = await h.SendAsync("owner", HttpMethod.Post, "/api/v1/repair-tasks",
            new CreateRepairTaskRequest(job.Id, "Late task", null, null, false, null, null, 0));
        Assert.Equal(HttpStatusCode.Created, create.StatusCode);
        Guid taskId;
        using (var doc = JsonDocument.Parse(await create.Content.ReadAsStringAsync()))
        {
            taskId = doc.RootElement.GetProperty("id").GetGuid();
        }

        var blocked = await h.SendAsync("owner", HttpMethod.Post, $"/api/v1/jobs/{job.Id}/invoices");
        Assert.Equal(HttpStatusCode.Conflict, blocked.StatusCode);
        Assert.Equal("Finish or cancel the open repair tasks before invoicing the job.", await ErrorAsync(blocked));

        var cancel = await h.SendAsync("owner", HttpMethod.Post, $"/api/v1/repair-tasks/{taskId}/status-transitions",
            new TransitionRepairTaskStatusRequest(RepairTaskStatuses.Cancelled));
        Assert.Equal(HttpStatusCode.OK, cancel.StatusCode);

        var invoice = await GenerateAsync(h, job.Id);
        Assert.Equal(150m, invoice.Total);
    }

    [Fact]
    public async Task LegacyApprovedEstimate_WithADiscountEqualToTheSubtotal_IsAZeroInvoice()
    {
        // Boundary: a 100% discount is legitimate and yields a 0.00 (paid) invoice.
        var h = await GarageHarness.CreateAsync(fixture);
        var (job, estimate) = await CompletedJobWithApprovedEstimateAsync(h);
        await using (var db = h.Db())
        {
            var row = await db.Estimates.SingleAsync(e => e.Id == estimate.Id);
            row.DiscountAmount = 150m;
            row.Total = 0m;
            await db.SaveChangesAsync();
        }

        var invoice = await GenerateAsync(h, job.Id);

        Assert.Equal((150m, 150m, 0m), (invoice.Subtotal, invoice.DiscountAmount, invoice.Total));
    }

    [Theory]
    [InlineData("total", "ck_invoices_total_nonnegative")]
    [InlineData("subtotal", "ck_invoices_subtotal_nonnegative")]
    [InlineData("discount_amount", "ck_invoices_discount_nonnegative")]
    [InlineData("total_paid", "ck_invoices_total_paid_nonnegative")]
    public async Task InvoiceAmountCheckConstraints_RejectNegativeAmounts_AtTheDatabase(string column, string constraint)
    {
        var h = await GarageHarness.CreateAsync(fixture);
        var (job, _) = await CompletedJobWithApprovedEstimateAsync(h);
        var invoice = await GenerateAsync(h, job.Id);

        await using var db = h.Db();
        // The column name comes from the InlineData above (never user input); the value is a parameter.
#pragma warning disable EF1002
        var ex = await Assert.ThrowsAnyAsync<Exception>(() => db.Database.ExecuteSqlRawAsync(
            $"UPDATE invoices SET {column} = -0.01 WHERE id = {{0}}", invoice.Id));
#pragma warning restore EF1002
        Assert.Contains(constraint, ex.ToString());
    }

    // ---- QA M4: one rounding rule ----------------------------------------------------

    [Fact]
    public async Task ThreeLinesOfAnEighth_EachRoundsAwayFromZero_AndTheLinesSumToTheSubtotal_OnEstimateAndInvoice()
    {
        var h = await GarageHarness.CreateAsync(fixture);
        // 0.125 x 1.00 = 0.125 -> 0.13 per line (banker's would give 0.12); subtotal = 0.39,
        // NOT round(0.375) = 0.38.
        var (jobId, estimate) = await SentEstimateAsync(h, null,
            Line("A", 0.125m, 1m, 0), Line("B", 0.125m, 1m, 1), Line("C", 0.125m, 1m, 2));
        Assert.Equal(0.39m, estimate.Subtotal);

        await DecideAsync(h, estimate.Id, "approved");
        await CompleteJobAsync(h, jobId);
        var invoice = await GenerateAsync(h, jobId);

        Assert.All(invoice.LineItems, l => Assert.Equal(0.13m, l.LineTotal));
        Assert.Equal(0.39m, invoice.Subtotal);
        Assert.Equal(invoice.Subtotal, invoice.LineItems.Sum(l => l.LineTotal));
        Assert.Equal(0.39m, invoice.Total);
    }

    // ---- Security L: locked re-verification of the estimate at invoicing time --------

    [Fact]
    public async Task EstimateChangedBetweenTheCheckAndTheLockedReread_Is409_NothingWritten()
    {
        var h = await GarageHarness.CreateAsync(fixture);
        var (job, estimate) = await CompletedJobWithApprovedEstimateAsync(h);
        var token = await h.TokenAsync("owner");

        // Runs inside the generation request, immediately BEFORE its locked re-read: a
        // concurrent writer (separate connection, committed) supersedes the approved estimate.
        Func<Task> concurrentRequote = async () =>
        {
            await using var db = h.Db();
            (await db.Estimates.SingleAsync(e => e.Id == estimate.Id)).Status = "superseded";
            await db.SaveChangesAsync();
        };
        await using var factory = fixture.WithWebHostBuilder(builder => builder.ConfigureTestServices(services =>
        {
            var original = services.Single(d => d.ServiceType == typeof(IEstimateQueryRepository));
            services.Remove(original);
            services.Add(new ServiceDescriptor(typeof(IEstimateQueryRepository), sp =>
                BeforeCallProxy<IEstimateQueryRepository>.Create(
                    (IEstimateQueryRepository)ActivatorUtilities.CreateInstance(sp, original.ImplementationType!),
                    nameof(IEstimateQueryRepository.FindForInvoicingWithShareLockAsync), concurrentRequote),
                original.Lifetime));
        }));
        using var client = factory.CreateClient();
        var request = new HttpRequestMessage(HttpMethod.Post, $"/api/v1/jobs/{job.Id}/invoices");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);

        var response = await client.SendAsync(request);

        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        Assert.Equal("The approved estimate changed while the invoice was being created. Please refresh and try again.",
            await ErrorAsync(response));
        await using var check = h.Db();
        Assert.Equal(0, await check.Invoices.CountAsync());
        Assert.Equal(JobStatuses.Completed, (await check.Jobs.SingleAsync()).Status);
        Assert.Equal(0, await check.JobHistory.CountAsync(e => e.JobId == job.Id));
    }

    /// <summary>Runs <c>before</c> once, right before the named async method is called.</summary>
    public class BeforeCallProxy<T> : DispatchProxy where T : class
    {
        private T _inner = null!;
        private string _method = string.Empty;
        private Func<Task> _before = null!;
        private int _fired;

        public static T Create(T inner, string method, Func<Task> before)
        {
            var proxy = Create<T, BeforeCallProxy<T>>();
            var self = (BeforeCallProxy<T>)(object)proxy;
            self._inner = inner;
            self._method = method;
            self._before = before;
            return proxy;
        }

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            ArgumentNullException.ThrowIfNull(targetMethod);
            if (targetMethod.Name == _method && Interlocked.Exchange(ref _fired, 1) == 0)
            {
                _before().GetAwaiter().GetResult();
            }
            try
            {
                return targetMethod.Invoke(_inner, args);
            }
            catch (TargetInvocationException ex) when (ex.InnerException is not null)
            {
                throw ex.InnerException;
            }
        }
    }
}
