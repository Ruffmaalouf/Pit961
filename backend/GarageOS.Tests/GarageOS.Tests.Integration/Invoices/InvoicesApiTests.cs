using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using GarageOS.Api.Contracts;
using GarageOS.Domain.Common;
using GarageOS.Domain.Entities;
using GarageOS.Tests.Integration.TestSupport;
using Microsoft.EntityFrameworkCore;
using static GarageOS.Tests.Integration.Invoices.InvoiceTestSupport;

namespace GarageOS.Tests.Integration.Invoices;

/// <summary>
/// P2-WP6 end-to-end HTTP coverage of invoice generation, reads, void and payments against
/// real PostgreSQL: happy path, every precondition rejection, role matrices, idempotency,
/// cross-tenant 404s (with nothing changed) and client-supplied money/status being ignored.
/// </summary>
[Collection("Integration")]
public class InvoicesApiTests(IntegrationTestFixture fixture)
{
    // ---- Happy path ---------------------------------------------------------------------

    [Fact]
    public async Task HappyPath_Generate_PartialPayment_FinalPayment_Paid_JobClosable()
    {
        var h = await GarageHarness.CreateAsync(fixture);
        var (job, estimate) = await CompletedJobWithApprovedEstimateAsync(h);

        var invoice = await GenerateAsync(h, job.Id);

        Assert.Equal("INV-000001", invoice.InvoiceNumber);
        Assert.Equal(InvoiceStatuses.Unpaid, invoice.Status);
        Assert.Equal(estimate.Id, invoice.EstimateId);
        Assert.Equal((150m, 0m, 0m, 150m, 0m, 150m),
            (invoice.Subtotal, invoice.DiscountAmount, invoice.TaxAmount, invoice.Total, invoice.TotalPaid, invoice.BalanceDue));
        Assert.Equal(job.JobNumber, invoice.JobNumber);
        Assert.Equal("USD", invoice.Currency);
        Assert.Equal(await h.UserIdAsync("owner"), invoice.CreatedBy);
        Assert.Equal(2, invoice.LineItems.Count);
        Assert.Equal(100m, invoice.LineItems[0].LineTotal);
        Assert.Equal("BP-1", invoice.LineItems[1].PartNumber);
        Assert.Empty(invoice.Payments);

        await using (var db = h.Db())
        {
            Assert.Equal(JobStatuses.Invoiced, (await db.Jobs.SingleAsync(j => j.Id == job.Id)).Status);
            var history = await db.JobHistory.Where(e => e.JobId == job.Id).ToListAsync();
            var entry = Assert.Single(history);
            Assert.Contains("completed to invoiced", entry.Summary);
            Assert.Contains("INV-000001", entry.Detail);
        }

        // Not closable while unpaid.
        var earlyClose = await h.SendAsync("owner", HttpMethod.Post, $"/api/v1/jobs/{job.Id}/status-transitions",
            new TransitionJobStatusRequest(JobStatuses.Closed, null));
        Assert.Equal(HttpStatusCode.BadRequest, earlyClose.StatusCode);
        Assert.Equal("The job cannot be closed until its invoice is fully paid.", await ProblemAssert.TitleAsync(earlyClose));

        var partial = await PayOkAsync(h, invoice.Id, 50m, role: "advisor");
        Assert.Equal(InvoiceStatuses.Partial, partial.Status);
        Assert.Equal((50m, 100m), (partial.TotalPaid, partial.BalanceDue));
        var p = Assert.Single(partial.Payments);
        Assert.Equal((50m, "cash"), (p.Amount, p.Method));
        Assert.Equal(await h.UserIdAsync("advisor"), p.RecordedBy);

        var paid = await PayOkAsync(h, invoice.Id, 100m, role: "manager");
        Assert.Equal(InvoiceStatuses.Paid, paid.Status);
        Assert.Equal((150m, 0m), (paid.TotalPaid, paid.BalanceDue));
        Assert.Equal(2, paid.Payments.Count);
        Assert.True(paid.Payments[0].RecordedAt <= paid.Payments[1].RecordedAt);

        var close = await h.SendAsync("owner", HttpMethod.Post, $"/api/v1/jobs/{job.Id}/status-transitions",
            new TransitionJobStatusRequest(JobStatuses.Closed, null));
        Assert.Equal(HttpStatusCode.OK, close.StatusCode);

        // A fully paid invoice cannot take more.
        var intentOnPaid = await h.SendAsync("owner", HttpMethod.Post, $"/api/v1/invoices/{invoice.Id}/payment-intents");
        Assert.Equal(HttpStatusCode.Conflict, intentOnPaid.StatusCode);
        Assert.Equal("This invoice is already fully paid.", await ErrorAsync(intentOnPaid));
    }

    [Fact]
    public async Task Generate_FromPartiallyApprovedEstimate_Succeeds()
    {
        var h = await GarageHarness.CreateAsync(fixture);
        var (job, _) = await CompletedJobWithApprovedEstimateAsync(h, "partially_approved");
        var invoice = await GenerateAsync(h, job.Id, role: "manager");
        Assert.Equal(150m, invoice.Total);
    }

    [Fact]
    public async Task Generate_UsesConfiguredInvoicePrefix()
    {
        var h = await GarageHarness.CreateAsync(fixture);
        await using (var db = h.Db())
        {
            var settings = await db.GarageSettings.SingleAsync();
            settings.InvoicePrefix = "GAR-";
            await db.SaveChangesAsync();
        }
        var (job, _) = await CompletedJobWithApprovedEstimateAsync(h);

        Assert.Equal("GAR-000001", (await GenerateAsync(h, job.Id)).InvoiceNumber);
    }

    // ---- Generate: rejections -----------------------------------------------------------

    [Theory]
    [InlineData(JobStatuses.InProgress)]
    [InlineData(JobStatuses.Approved)]
    [InlineData(JobStatuses.CheckedIn)]
    public async Task Generate_JobNotCompleted_Is409_NothingPersisted(string status)
    {
        var h = await GarageHarness.CreateAsync(fixture);
        var job = await h.SeedJobAsync(status);
        await h.SeedEstimateAsync(job.Id, "approved");

        var response = await h.SendAsync("owner", HttpMethod.Post, $"/api/v1/jobs/{job.Id}/invoices");

        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        Assert.Equal("Only a completed job can be invoiced.", await ErrorAsync(response));
        await AssertNoInvoiceAndJobStatusAsync(h, job.Id, status);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("draft")]
    [InlineData("sent")]
    [InlineData("rejected")]
    [InlineData("pending_owner_approval")]
    public async Task Generate_NoApprovedEstimate_Is409(string? estimateStatus)
    {
        var h = await GarageHarness.CreateAsync(fixture);
        var job = await h.SeedJobAsync(JobStatuses.Completed);
        if (estimateStatus is not null) await h.SeedEstimateAsync(job.Id, estimateStatus);

        var response = await h.SendAsync("owner", HttpMethod.Post, $"/api/v1/jobs/{job.Id}/invoices");

        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        Assert.Equal("An invoice can only be generated from an approved estimate.", await ErrorAsync(response));
        await AssertNoInvoiceAndJobStatusAsync(h, job.Id, JobStatuses.Completed);
    }

    [Fact]
    public async Task Generate_SupersededApprovedRevisionOnly_Is409()
    {
        var h = await GarageHarness.CreateAsync(fixture);
        var job = await h.SeedJobAsync(JobStatuses.Completed);
        await h.SeedEstimateAsync(job.Id, "superseded", revision: 1);
        await h.SeedEstimateAsync(job.Id, "draft", revision: 2);

        var response = await h.SendAsync("owner", HttpMethod.Post, $"/api/v1/jobs/{job.Id}/invoices");

        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        Assert.Equal("An invoice can only be generated from an approved estimate.", await ErrorAsync(response));
    }

    [Fact]
    public async Task Generate_Duplicate_Is409_OnlyOneInvoice()
    {
        var h = await GarageHarness.CreateAsync(fixture);
        var (job, _) = await CompletedJobWithApprovedEstimateAsync(h);
        await GenerateAsync(h, job.Id);

        var again = await h.SendAsync("owner", HttpMethod.Post, $"/api/v1/jobs/{job.Id}/invoices");

        Assert.Equal(HttpStatusCode.Conflict, again.StatusCode);
        Assert.Equal("This job already has an active invoice. Void it before issuing a new one.", await ErrorAsync(again));
        await using var db = h.Db();
        Assert.Equal(1, await db.Invoices.CountAsync());
    }

    [Fact]
    public async Task Generate_UnknownJob_Is404()
    {
        var h = await GarageHarness.CreateAsync(fixture);
        var response = await h.SendAsync("owner", HttpMethod.Post, $"/api/v1/jobs/{Guid.NewGuid()}/invoices");
        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
    }

    [Theory]
    [InlineData("accountant")]
    [InlineData("mechanic")]
    public async Task Generate_DeniedRole_Is403_NothingPersisted(string role)
    {
        var h = await GarageHarness.CreateAsync(fixture);
        var (job, _) = await CompletedJobWithApprovedEstimateAsync(h);

        var response = await h.SendAsync(role, HttpMethod.Post, $"/api/v1/jobs/{job.Id}/invoices");

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        await AssertNoInvoiceAndJobStatusAsync(h, job.Id, JobStatuses.Completed);
    }

    [Fact]
    public async Task Generate_ClientSuppliedMoneyAndStatus_AreIgnored()
    {
        var h = await GarageHarness.CreateAsync(fixture);
        var (job, _) = await CompletedJobWithApprovedEstimateAsync(h);

        var response = await h.SendAsync("owner", HttpMethod.Post, $"/api/v1/jobs/{job.Id}/invoices",
            new { total = 1m, subtotal = 1m, totalPaid = 1m, discountAmount = 99m, status = "paid", invoiceNumber = "HACK-1" });

        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        var dto = (await response.Content.ReadFromJsonAsync<InvoiceDetailDto>())!;
        Assert.Equal((150m, 0m, 0m, InvoiceStatuses.Unpaid, "INV-000001"),
            (dto.Total, dto.TotalPaid, dto.DiscountAmount, dto.Status, dto.InvoiceNumber));
    }

    // ---- Manual job transitions ---------------------------------------------------------

    [Fact]
    public async Task ManualCompletedToInvoiced_Is400_JobUnchanged()
    {
        var h = await GarageHarness.CreateAsync(fixture);
        var job = await h.SeedJobAsync(JobStatuses.Completed);

        var response = await h.SendAsync("owner", HttpMethod.Post, $"/api/v1/jobs/{job.Id}/status-transitions",
            new TransitionJobStatusRequest(JobStatuses.Invoiced, null));

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal("Create the invoice to mark this job invoiced.", await ProblemAssert.TitleAsync(response));
        await AssertNoInvoiceAndJobStatusAsync(h, job.Id, JobStatuses.Completed);
    }

    [Fact]
    public async Task ManualInvoicedToCompleted_IsNotAllowed()
    {
        var h = await GarageHarness.CreateAsync(fixture);
        var (job, _) = await CompletedJobWithApprovedEstimateAsync(h);
        await GenerateAsync(h, job.Id);

        var response = await h.SendAsync("owner", HttpMethod.Post, $"/api/v1/jobs/{job.Id}/status-transitions",
            new TransitionJobStatusRequest(JobStatuses.Completed, null));

        Assert.False(response.IsSuccessStatusCode);
        await using var db = h.Db();
        Assert.Equal(JobStatuses.Invoiced, (await db.Jobs.SingleAsync(j => j.Id == job.Id)).Status);
    }

    // ---- Reads --------------------------------------------------------------------------

    [Theory]
    [InlineData("owner")]
    [InlineData("manager")]
    [InlineData("advisor")]
    [InlineData("accountant")]
    public async Task Reads_AllowedRoles_Succeed(string role)
    {
        var h = await GarageHarness.CreateAsync(fixture);
        var (job, _) = await CompletedJobWithApprovedEstimateAsync(h);
        var invoice = await GenerateAsync(h, job.Id);

        Assert.Equal(HttpStatusCode.OK, (await h.SendAsync(role, HttpMethod.Get, $"/api/v1/invoices/{invoice.Id}")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await h.SendAsync(role, HttpMethod.Get, $"/api/v1/jobs/{job.Id}/invoices")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await h.SendAsync(role, HttpMethod.Get, "/api/v1/invoices")).StatusCode);
    }

    [Fact]
    public async Task Reads_Mechanic_Is403()
    {
        var h = await GarageHarness.CreateAsync(fixture);
        var (job, _) = await CompletedJobWithApprovedEstimateAsync(h);
        var invoice = await GenerateAsync(h, job.Id);

        Assert.Equal(HttpStatusCode.Forbidden, (await h.SendAsync("mechanic", HttpMethod.Get, $"/api/v1/invoices/{invoice.Id}")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await h.SendAsync("mechanic", HttpMethod.Get, $"/api/v1/jobs/{job.Id}/invoices")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await h.SendAsync("mechanic", HttpMethod.Get, "/api/v1/invoices")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await h.SendAsync("mechanic", HttpMethod.Post, $"/api/v1/invoices/{invoice.Id}/payment-intents")).StatusCode);
    }

    [Fact]
    public async Task List_FiltersByStatus_Pages_AndRejectsUnknownStatus()
    {
        var h = await GarageHarness.CreateAsync(fixture);
        var ids = new List<Guid>();
        for (var i = 0; i < 3; i++)
        {
            var (job, _) = await CompletedJobWithApprovedEstimateAsync(h);
            ids.Add((await GenerateAsync(h, job.Id)).Id);
        }
        await PayOkAsync(h, ids[0], 10m);

        var unpaid = await (await h.SendAsync("owner", HttpMethod.Get, "/api/v1/invoices?status=unpaid"))
            .Content.ReadFromJsonAsync<InvoiceListResponse>();
        Assert.Equal(2, unpaid!.TotalCount);
        Assert.All(unpaid.Items, i => Assert.Equal(InvoiceStatuses.Unpaid, i.Status));
        Assert.All(unpaid.Items, i => Assert.Equal("USD", i.Currency));

        var page2 = await (await h.SendAsync("owner", HttpMethod.Get, "/api/v1/invoices?page=2&pageSize=2"))
            .Content.ReadFromJsonAsync<InvoiceListResponse>();
        Assert.Equal((3, 2, 2), (page2!.TotalCount, page2.Page, page2.PageSize));
        Assert.Single(page2.Items);

        var partial = await (await h.SendAsync("owner", HttpMethod.Get, "/api/v1/invoices?status=partial"))
            .Content.ReadFromJsonAsync<InvoiceListResponse>();
        var item = Assert.Single(partial!.Items);
        Assert.Equal((ids[0], 140m), (item.Id, item.BalanceDue));

        var bad = await h.SendAsync("owner", HttpMethod.Get, "/api/v1/invoices?status=open");
        Assert.Equal(HttpStatusCode.BadRequest, bad.StatusCode);
        Assert.Equal("Status must be one of: unpaid, partial, paid, voided, written_off.", await ProblemAssert.TitleAsync(bad));
    }

    [Fact]
    public async Task ListByJob_UnknownJob_Is404()
    {
        var h = await GarageHarness.CreateAsync(fixture);
        Assert.Equal(HttpStatusCode.NotFound,
            (await h.SendAsync("owner", HttpMethod.Get, $"/api/v1/jobs/{Guid.NewGuid()}/invoices")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound,
            (await h.SendAsync("owner", HttpMethod.Get, $"/api/v1/invoices/{Guid.NewGuid()}")).StatusCode);
    }

    // ---- Void ---------------------------------------------------------------------------

    [Fact]
    public async Task Void_Owner_RevertsJobToCompleted_NextInvoiceGetsNextNumber_VoidedStillListed()
    {
        var h = await GarageHarness.CreateAsync(fixture);
        var (job, _) = await CompletedJobWithApprovedEstimateAsync(h);
        var first = await GenerateAsync(h, job.Id);

        var response = await h.SendAsync("owner", HttpMethod.Post, $"/api/v1/invoices/{first.Id}/void",
            new VoidInvoiceRequest("  Issued against the wrong estimate  "));

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var voided = (await response.Content.ReadFromJsonAsync<InvoiceDetailDto>())!;
        Assert.Equal(InvoiceStatuses.Voided, voided.Status);
        Assert.Equal("Issued against the wrong estimate", voided.VoidReason);
        Assert.Equal(await h.UserIdAsync("owner"), voided.VoidedBy);
        Assert.NotNull(voided.VoidedAt);
        Assert.Equal(0m, voided.BalanceDue);

        await using (var db = h.Db())
        {
            Assert.Equal(JobStatuses.Completed, (await db.Jobs.SingleAsync(j => j.Id == job.Id)).Status);
            var history = await db.JobHistory.Where(e => e.JobId == job.Id).OrderBy(e => e.CreatedAt).ToListAsync();
            Assert.Equal(2, history.Count);
            Assert.Contains("invoiced to completed", history[1].Summary);
            // Fix round: the free-text void reason stays on the invoice; the job history only
            // names the voided invoice.
            Assert.Contains("INV-000001", history[1].Detail);
            Assert.DoesNotContain("Issued against the wrong estimate", history[1].Detail);
        }

        var second = await GenerateAsync(h, job.Id);
        Assert.Equal("INV-000002", second.InvoiceNumber);

        var list = await (await h.SendAsync("owner", HttpMethod.Get, $"/api/v1/jobs/{job.Id}/invoices"))
            .Content.ReadFromJsonAsync<List<InvoiceListItemDto>>();
        Assert.Equal(new[] { second.Id, first.Id }, list!.Select(i => i.Id).ToArray());
        Assert.Equal(InvoiceStatuses.Voided, list![1].Status);
        Assert.All(list, i => Assert.Equal("USD", i.Currency));
    }

    [Fact]
    public async Task Lists_UseTheGarageSettingsCurrency()
    {
        var h = await GarageHarness.CreateAsync(fixture);
        var (job, _) = await CompletedJobWithApprovedEstimateAsync(h);
        await GenerateAsync(h, job.Id);
        await using (var db = h.Db())
        {
            var settings = await db.GarageSettings.SingleAsync();
            settings.Currency = "EUR";
            await db.SaveChangesAsync();
        }

        var all = await (await h.SendAsync("owner", HttpMethod.Get, "/api/v1/invoices"))
            .Content.ReadFromJsonAsync<InvoiceListResponse>();
        var byJob = await (await h.SendAsync("owner", HttpMethod.Get, $"/api/v1/jobs/{job.Id}/invoices"))
            .Content.ReadFromJsonAsync<List<InvoiceListItemDto>>();

        Assert.Equal("EUR", Assert.Single(all!.Items).Currency);
        Assert.Equal("EUR", Assert.Single(byJob!).Currency);
    }

    [Theory]
    [InlineData("manager")]
    [InlineData("advisor")]
    [InlineData("accountant")]
    [InlineData("mechanic")]
    public async Task Void_NonOwner_Is403_NothingChanged(string role)
    {
        var h = await GarageHarness.CreateAsync(fixture);
        var (job, _) = await CompletedJobWithApprovedEstimateAsync(h);
        var invoice = await GenerateAsync(h, job.Id);

        var response = await h.SendAsync(role, HttpMethod.Post, $"/api/v1/invoices/{invoice.Id}/void", new VoidInvoiceRequest("x"));

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        await AssertInvoiceAsync(h, invoice.Id, InvoiceStatuses.Unpaid, 0m, job.Id, JobStatuses.Invoiced);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public async Task Void_WithoutReason_Is400(string? reason)
    {
        var h = await GarageHarness.CreateAsync(fixture);
        var (job, _) = await CompletedJobWithApprovedEstimateAsync(h);
        var invoice = await GenerateAsync(h, job.Id);

        var response = await h.SendAsync("owner", HttpMethod.Post, $"/api/v1/invoices/{invoice.Id}/void", new VoidInvoiceRequest(reason));

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal("A void reason is required.", await ProblemAssert.TitleAsync(response));
        await AssertInvoiceAsync(h, invoice.Id, InvoiceStatuses.Unpaid, 0m, job.Id, JobStatuses.Invoiced);
    }

    [Fact]
    public async Task Void_EmptyBody_Is400()
    {
        var h = await GarageHarness.CreateAsync(fixture);
        var (job, _) = await CompletedJobWithApprovedEstimateAsync(h);
        var invoice = await GenerateAsync(h, job.Id);

        var response = await h.SendAsync("owner", HttpMethod.Post, $"/api/v1/invoices/{invoice.Id}/void");

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [Fact]
    public async Task Void_WithPayment_Is409_NothingChanged()
    {
        var h = await GarageHarness.CreateAsync(fixture);
        var (job, _) = await CompletedJobWithApprovedEstimateAsync(h);
        var invoice = await GenerateAsync(h, job.Id);
        await PayOkAsync(h, invoice.Id, 20m);

        var response = await h.SendAsync("owner", HttpMethod.Post, $"/api/v1/invoices/{invoice.Id}/void", new VoidInvoiceRequest("x"));

        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        Assert.Equal("An invoice with recorded payments cannot be voided.", await ErrorAsync(response));
        await AssertInvoiceAsync(h, invoice.Id, InvoiceStatuses.Partial, 20m, job.Id, JobStatuses.Invoiced);
        await using var db = h.Db();
        Assert.Equal(1, await db.Payments.CountAsync());
    }

    [Fact]
    public async Task Void_AlreadyVoided_Is409()
    {
        var h = await GarageHarness.CreateAsync(fixture);
        var (job, _) = await CompletedJobWithApprovedEstimateAsync(h);
        var invoice = await GenerateAsync(h, job.Id);
        await h.SendAsync("owner", HttpMethod.Post, $"/api/v1/invoices/{invoice.Id}/void", new VoidInvoiceRequest("x"));

        var again = await h.SendAsync("owner", HttpMethod.Post, $"/api/v1/invoices/{invoice.Id}/void", new VoidInvoiceRequest("y"));

        Assert.Equal(HttpStatusCode.Conflict, again.StatusCode);
        Assert.Equal("This invoice has already been voided.", await ErrorAsync(again));
    }

    [Fact]
    public async Task Payments_OnVoidedInvoice_Are409()
    {
        var h = await GarageHarness.CreateAsync(fixture);
        var (job, _) = await CompletedJobWithApprovedEstimateAsync(h);
        var invoice = await GenerateAsync(h, job.Id);
        var key = await IntentAsync(h, invoice.Id);
        await h.SendAsync("owner", HttpMethod.Post, $"/api/v1/invoices/{invoice.Id}/void", new VoidInvoiceRequest("x"));

        var intent = await h.SendAsync("owner", HttpMethod.Post, $"/api/v1/invoices/{invoice.Id}/payment-intents");
        var pay = await PayAsync(h, invoice.Id, key, 10m);

        Assert.Equal(HttpStatusCode.Conflict, intent.StatusCode);
        Assert.Equal("A voided invoice cannot take payments.", await ErrorAsync(intent));
        Assert.Equal(HttpStatusCode.Conflict, pay.StatusCode);
        Assert.Equal("A voided invoice cannot take payments.", await ErrorAsync(pay));
    }

    [Fact]
    public async Task VoidReasonCheckConstraint_RejectsVoidedAtWithoutReason_AtTheDatabase()
    {
        var h = await GarageHarness.CreateAsync(fixture);
        var (job, _) = await CompletedJobWithApprovedEstimateAsync(h);
        var invoice = await GenerateAsync(h, job.Id);

        await using var db = h.Db();
        var ex = await Assert.ThrowsAnyAsync<Exception>(() => db.Database.ExecuteSqlAsync(
            $"UPDATE invoices SET voided_at = now(), void_reason = NULL WHERE id = {invoice.Id}"));
        Assert.Contains("ck_invoices_void_reason", ex.ToString());
    }

    // ---- Payments -----------------------------------------------------------------------

    [Fact]
    public async Task Payment_SameKeyTwice_OneRow_ReplayReturns200WithSameState()
    {
        var h = await GarageHarness.CreateAsync(fixture);
        var (job, _) = await CompletedJobWithApprovedEstimateAsync(h);
        var invoice = await GenerateAsync(h, job.Id);
        var key = await IntentAsync(h, invoice.Id);

        var first = await PayAsync(h, invoice.Id, key, 40m);
        var second = await PayAsync(h, invoice.Id, key, 40m);

        Assert.Equal(HttpStatusCode.Created, first.StatusCode);
        Assert.Equal(HttpStatusCode.OK, second.StatusCode);
        var replay = (await second.Content.ReadFromJsonAsync<InvoiceDetailDto>())!;
        Assert.Equal(40m, replay.TotalPaid);
        Assert.Single(replay.Payments);
        await using var db = h.Db();
        Assert.Equal(1, await db.Payments.CountAsync());
        Assert.Equal(40m, (await db.Invoices.SingleAsync()).TotalPaid);
    }

    [Fact]
    public async Task Payment_SameKey_DifferentAmount_Is409()
    {
        var h = await GarageHarness.CreateAsync(fixture);
        var (job, _) = await CompletedJobWithApprovedEstimateAsync(h);
        var invoice = await GenerateAsync(h, job.Id);
        var key = await IntentAsync(h, invoice.Id);
        await PayAsync(h, invoice.Id, key, 40m);

        var reused = await PayAsync(h, invoice.Id, key, 41m);

        Assert.Equal(HttpStatusCode.Conflict, reused.StatusCode);
        Assert.Equal("This idempotency key was already used for a different payment.", await ErrorAsync(reused));
        await using var db = h.Db();
        Assert.Equal(1, await db.Payments.CountAsync());
    }

    [Fact]
    public async Task Payment_UnknownKey_Is400_NothingWritten()
    {
        var h = await GarageHarness.CreateAsync(fixture);
        var (job, _) = await CompletedJobWithApprovedEstimateAsync(h);
        var invoice = await GenerateAsync(h, job.Id);

        var response = await PayAsync(h, invoice.Id, Guid.NewGuid(), 10m);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal("The idempotency key is not valid for this invoice.", await ProblemAssert.TitleAsync(response));
        await AssertInvoiceAsync(h, invoice.Id, InvoiceStatuses.Unpaid, 0m, job.Id, JobStatuses.Invoiced);
    }

    [Fact]
    public async Task Payment_MissingKey_Is400()
    {
        var h = await GarageHarness.CreateAsync(fixture);
        var (job, _) = await CompletedJobWithApprovedEstimateAsync(h);
        var invoice = await GenerateAsync(h, job.Id);

        var response = await h.SendAsync("owner", HttpMethod.Post, $"/api/v1/invoices/{invoice.Id}/payments",
            new { amount = 10m, method = "cash" });

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal("An idempotency key is required. Request one from the payment-intents endpoint first.",
            await ProblemAssert.TitleAsync(response));
    }

    [Fact]
    public async Task Payment_KeyIssuedForAnotherInvoice_Is400()
    {
        var h = await GarageHarness.CreateAsync(fixture);
        var (jobA, _) = await CompletedJobWithApprovedEstimateAsync(h);
        var (jobB, _) = await CompletedJobWithApprovedEstimateAsync(h);
        var a = await GenerateAsync(h, jobA.Id);
        var b = await GenerateAsync(h, jobB.Id);
        var keyForB = await IntentAsync(h, b.Id);

        var response = await PayAsync(h, a.Id, keyForB, 10m);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal("The idempotency key is not valid for this invoice.", await ProblemAssert.TitleAsync(response));
        await using var db = h.Db();
        Assert.Equal(0, await db.Payments.CountAsync());
    }

    [Fact]
    public async Task Payment_KeyIssuedToAColleague_Is400()
    {
        var h = await GarageHarness.CreateAsync(fixture);
        var (job, _) = await CompletedJobWithApprovedEstimateAsync(h);
        var invoice = await GenerateAsync(h, job.Id);
        var managersKey = await IntentAsync(h, invoice.Id, role: "manager");

        var response = await PayAsync(h, invoice.Id, managersKey, 10m, role: "advisor");

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [Fact]
    public async Task Payment_KeyFromAnotherTenant_Is400_NothingWrittenAnywhere()
    {
        var h = await GarageHarness.CreateAsync(fixture);
        var (job, _) = await CompletedJobWithApprovedEstimateAsync(h);
        var invoice = await GenerateAsync(h, job.Id);
        var (other, otherInvoiceId, otherToken) = await OtherGarageWithInvoiceAsync();
        var otherIntent = await h.SendWithTokenAsync(otherToken, HttpMethod.Post, $"/api/v1/invoices/{otherInvoiceId}/payment-intents", null);
        Assert.Equal(HttpStatusCode.Created, otherIntent.StatusCode);
        var otherKey = (await otherIntent.Content.ReadFromJsonAsync<PaymentIntentDto>())!.IdempotencyKey;

        var response = await PayAsync(h, invoice.Id, otherKey, 10m);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal("The idempotency key is not valid for this invoice.", await ProblemAssert.TitleAsync(response));
        await AssertInvoiceAsync(h, invoice.Id, InvoiceStatuses.Unpaid, 0m, job.Id, JobStatuses.Invoiced);
        await using var otherDb = fixture.CreateAppDbContext(new FakeCurrentTenant { GarageId = other });
        Assert.Equal(0, await otherDb.Payments.CountAsync());
    }

    [Fact]
    public async Task Payment_Overpayment_Is409_WithBalance_NothingWritten()
    {
        var h = await GarageHarness.CreateAsync(fixture);
        var (job, _) = await CompletedJobWithApprovedEstimateAsync(h);
        var invoice = await GenerateAsync(h, job.Id);
        await PayOkAsync(h, invoice.Id, 100m);
        var key = await IntentAsync(h, invoice.Id);

        var response = await PayAsync(h, invoice.Id, key, 50.01m);

        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        Assert.Equal("The payment exceeds the balance due (50.00).", await ErrorAsync(response));
        await AssertInvoiceAsync(h, invoice.Id, InvoiceStatuses.Partial, 100m, job.Id, JobStatuses.Invoiced);
    }

    [Theory]
    [InlineData(0, "cash", "Amount must be greater than zero.")]
    [InlineData(-1, "cash", "Amount must be greater than zero.")]
    [InlineData(10.005, "cash", "Amount can have at most 2 decimal places.")] // R2 wording
    [InlineData(10, "bitcoin", "Method must be one of: cash, card, bank_transfer, cheque, other.")]
    public async Task Payment_InvalidInput_Is400(double amount, string method, string message)
    {
        var h = await GarageHarness.CreateAsync(fixture);
        var (job, _) = await CompletedJobWithApprovedEstimateAsync(h);
        var invoice = await GenerateAsync(h, job.Id);
        var key = await IntentAsync(h, invoice.Id);

        var response = await PayAsync(h, invoice.Id, key, (decimal)amount, method);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal(message, await ProblemAssert.TitleAsync(response));
    }

    [Fact]
    public async Task Payment_ClientSuppliedTotalPaidAndStatus_AreIgnored()
    {
        var h = await GarageHarness.CreateAsync(fixture);
        var (job, _) = await CompletedJobWithApprovedEstimateAsync(h);
        var invoice = await GenerateAsync(h, job.Id);
        var key = await IntentAsync(h, invoice.Id);

        var response = await h.SendAsync("owner", HttpMethod.Post, $"/api/v1/invoices/{invoice.Id}/payments",
            new { idempotencyKey = key, amount = 10m, method = "card", totalPaid = 150m, status = "paid", total = 10m });

        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        var dto = (await response.Content.ReadFromJsonAsync<InvoiceDetailDto>())!;
        Assert.Equal((10m, InvoiceStatuses.Partial, 150m, 140m), (dto.TotalPaid, dto.Status, dto.Total, dto.BalanceDue));
    }

    [Theory]
    [InlineData("accountant")]
    [InlineData("mechanic")]
    public async Task Payment_DeniedRole_Is403_NothingWritten(string role)
    {
        var h = await GarageHarness.CreateAsync(fixture);
        var (job, _) = await CompletedJobWithApprovedEstimateAsync(h);
        var invoice = await GenerateAsync(h, job.Id);
        var key = await IntentAsync(h, invoice.Id);

        Assert.Equal(HttpStatusCode.Forbidden,
            (await h.SendAsync(role, HttpMethod.Post, $"/api/v1/invoices/{invoice.Id}/payment-intents")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await PayAsync(h, invoice.Id, key, 10m, role: role)).StatusCode);
        await AssertInvoiceAsync(h, invoice.Id, InvoiceStatuses.Unpaid, 0m, job.Id, JobStatuses.Invoiced);
    }

    // ---- Cross-tenant: every route is 404 and nothing changes ----------------------------

    [Fact]
    public async Task CrossTenant_EveryRoute_Is404_AndNothingChanges()
    {
        var h = await GarageHarness.CreateAsync(fixture);
        var (otherGarageId, otherInvoiceId, otherToken) = await OtherGarageWithInvoiceAsync();
        Guid otherJobId, otherKey;
        await using (var odb = fixture.CreateAppDbContext(new FakeCurrentTenant { GarageId = otherGarageId }))
        {
            otherJobId = (await odb.Invoices.SingleAsync()).JobId;
        }
        var intent = await h.SendWithTokenAsync(otherToken, HttpMethod.Post, $"/api/v1/invoices/{otherInvoiceId}/payment-intents", null);
        otherKey = (await intent.Content.ReadFromJsonAsync<PaymentIntentDto>())!.IdempotencyKey;

        var requests = new (HttpMethod Method, string Url, object? Body)[]
        {
            (HttpMethod.Get, $"/api/v1/invoices/{otherInvoiceId}", null),
            (HttpMethod.Get, $"/api/v1/jobs/{otherJobId}/invoices", null),
            (HttpMethod.Post, $"/api/v1/jobs/{otherJobId}/invoices", null),
            (HttpMethod.Post, $"/api/v1/invoices/{otherInvoiceId}/void", new VoidInvoiceRequest("x")),
            (HttpMethod.Post, $"/api/v1/invoices/{otherInvoiceId}/payment-intents", null),
            (HttpMethod.Post, $"/api/v1/invoices/{otherInvoiceId}/payments", new RecordPaymentRequest(otherKey, 10m, "cash", null, null)),
        };

        foreach (var (method, url, body) in requests)
        {
            var response = await h.SendAsync("owner", method, url, body);
            Assert.True(response.StatusCode == HttpStatusCode.NotFound, $"{method} {url} returned {(int)response.StatusCode}");
        }

        var list = await (await h.SendAsync("owner", HttpMethod.Get, "/api/v1/invoices"))
            .Content.ReadFromJsonAsync<InvoiceListResponse>();
        Assert.Equal(0, list!.TotalCount);

        await using var db = fixture.CreateAppDbContext(new FakeCurrentTenant { GarageId = otherGarageId });
        var invoice = await db.Invoices.SingleAsync();
        Assert.Equal((InvoiceStatuses.Unpaid, 0m, (string?)null), (invoice.Status, invoice.TotalPaid, invoice.VoidReason));
        Assert.Equal(0, await db.Payments.CountAsync());
        Assert.Equal(1, await db.PaymentIntents.CountAsync());
        Assert.Equal(JobStatuses.Invoiced, (await db.Jobs.SingleAsync(j => j.Id == otherJobId)).Status);
    }

    // ---- helpers ------------------------------------------------------------------------

    /// <summary>A second garage with a real invoice generated through the API by its owner.</summary>
    private async Task<(Guid GarageId, Guid InvoiceId, string Token)> OtherGarageWithInvoiceAsync()
    {
        var (garage, _, token) = await SecondGarageAsync(fixture);
        var job = await ResourceSeedHelpers.SeedJobAsync(fixture, garage.Id, JobStatuses.Completed);
        await using (var db = fixture.CreateAppDbContext(new FakeCurrentTenant { GarageId = garage.Id }))
        {
            // Fix round: invoices bill the approved LINES, so the 80.00 estimate carries its line
            // (without one it would bill 0.00 and be created already paid).
            var estimate = new Estimate { GarageId = garage.Id, JobId = job.Id, Status = "approved", Subtotal = 80m, Total = 80m };
            db.Estimates.Add(estimate);
            db.EstimateItems.Add(new EstimateItem
            {
                GarageId = garage.Id, EstimateId = estimate.Id, Type = "labor", Description = "Work",
                Quantity = 1m, UnitPrice = 80m, ApprovalStatus = "approved",
            });
            await db.SaveChangesAsync();
        }

        using var client = fixture.CreateClient();
        var request = new HttpRequestMessage(HttpMethod.Post, $"/api/v1/jobs/{job.Id}/invoices");
        request.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", token);
        var response = await client.SendAsync(request);
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        var dto = (await response.Content.ReadFromJsonAsync<InvoiceDetailDto>())!;
        return (garage.Id, dto.Id, token);
    }

    private static async Task AssertNoInvoiceAndJobStatusAsync(GarageHarness h, Guid jobId, string jobStatus)
    {
        await using var db = h.Db();
        Assert.Equal(0, await db.Invoices.CountAsync());
        Assert.Equal(jobStatus, (await db.Jobs.SingleAsync(j => j.Id == jobId)).Status);
        Assert.Equal(0, await db.JobHistory.CountAsync(e => e.JobId == jobId));
    }

    private static async Task AssertInvoiceAsync(
        GarageHarness h, Guid invoiceId, string status, decimal totalPaid, Guid jobId, string jobStatus)
    {
        await using var db = h.Db();
        var invoice = await db.Invoices.AsNoTracking().SingleAsync(i => i.Id == invoiceId);
        Assert.Equal((status, totalPaid), (invoice.Status, invoice.TotalPaid));
        if (status != InvoiceStatuses.Voided)
        {
            Assert.Null(invoice.VoidedAt);
            Assert.Null(invoice.VoidReason);
        }
        Assert.Equal(jobStatus, (await db.Jobs.AsNoTracking().SingleAsync(j => j.Id == jobId)).Status);
    }
}
