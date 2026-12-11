using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using GarageOS.Api.Contracts;
using GarageOS.Domain.Common;
using GarageOS.Tests.Integration.TestSupport;
using Microsoft.EntityFrameworkCore;
using static GarageOS.Tests.Integration.Invoices.InvoiceTestSupport;

namespace GarageOS.Tests.Integration.Invoices;

/// <summary>P2-WP6 concurrency proofs against real PostgreSQL: atomic invoice numbering, a
/// single active invoice per job, and payment reconciliation under the invoice row lock.
/// Each parallel request uses its own HttpClient (and so its own DI scope/DbContext).</summary>
[Collection("Integration")]
public class InvoiceConcurrencyTests(IntegrationTestFixture fixture)
{
    private async Task<HttpResponseMessage> SendParallelAsync(GarageHarness h, string role, HttpMethod method, string url, object? body = null)
    {
        var token = await h.TokenAsync(role);
        using var client = fixture.CreateClient();
        var request = new HttpRequestMessage(method, url);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        if (body is not null) request.Content = JsonContent.Create(body);
        var response = await client.SendAsync(request);
        await response.Content.LoadIntoBufferAsync();
        return response;
    }

    [Fact]
    public async Task ParallelGeneration_ForDifferentJobs_AllocatesDistinctConsecutiveNumbers()
    {
        var h = await GarageHarness.CreateAsync(fixture);
        const int n = 8;
        var jobs = new List<Guid>();
        for (var i = 0; i < n; i++) jobs.Add((await CompletedJobWithApprovedEstimateAsync(h)).Job.Id);
        await h.TokenAsync("owner");

        var responses = await Task.WhenAll(jobs.Select(id =>
            SendParallelAsync(h, "owner", HttpMethod.Post, $"/api/v1/jobs/{id}/invoices")));

        Assert.All(responses, r => Assert.Equal(HttpStatusCode.Created, r.StatusCode));
        var numbers = new List<string>();
        foreach (var r in responses) numbers.Add((await r.Content.ReadFromJsonAsync<InvoiceDetailDto>())!.InvoiceNumber);
        Assert.Equal(Enumerable.Range(1, n).Select(i => $"INV-{i:D6}"), numbers.OrderBy(x => x, StringComparer.Ordinal));
    }

    [Fact]
    public async Task ParallelGeneration_ForTheSameJob_ProducesExactlyOneInvoice()
    {
        var h = await GarageHarness.CreateAsync(fixture);
        var (job, _) = await CompletedJobWithApprovedEstimateAsync(h);
        await h.TokenAsync("owner");

        var responses = await Task.WhenAll(Enumerable.Range(0, 4).Select(_ =>
            SendParallelAsync(h, "owner", HttpMethod.Post, $"/api/v1/jobs/{job.Id}/invoices")));

        Assert.Equal(1, responses.Count(r => r.StatusCode == HttpStatusCode.Created));
        Assert.All(responses.Where(r => r.StatusCode != HttpStatusCode.Created),
            r => Assert.Equal(HttpStatusCode.Conflict, r.StatusCode));
        await using var db = h.Db();
        Assert.Equal(1, await db.Invoices.CountAsync());
        Assert.Equal(JobStatuses.Invoiced, (await db.Jobs.SingleAsync()).Status);
        Assert.Equal(1, await db.JobHistory.CountAsync());
    }

    [Fact]
    public async Task ParallelPartialPayments_AreAllRecorded_AndSum()
    {
        var h = await GarageHarness.CreateAsync(fixture);
        var (job, _) = await CompletedJobWithApprovedEstimateAsync(h);
        var invoice = await GenerateAsync(h, job.Id);
        // Fix round (Security L): a user holds at most ONE open intent per invoice (a second
        // request returns the same key), so three concurrent distinct-key payments come from
        // three front-desk users, each paying with the key they were issued.
        var k1 = await IntentAsync(h, invoice.Id, "owner");
        var k2 = await IntentAsync(h, invoice.Id, "manager");
        var k3 = await IntentAsync(h, invoice.Id, "advisor");

        var responses = await Task.WhenAll(
            SendParallelAsync(h, "owner", HttpMethod.Post, $"/api/v1/invoices/{invoice.Id}/payments", new RecordPaymentRequest(k1, 30m, "cash", null, null)),
            SendParallelAsync(h, "manager", HttpMethod.Post, $"/api/v1/invoices/{invoice.Id}/payments", new RecordPaymentRequest(k2, 40m, "card", null, null)),
            SendParallelAsync(h, "advisor", HttpMethod.Post, $"/api/v1/invoices/{invoice.Id}/payments", new RecordPaymentRequest(k3, 25.5m, "cash", null, null)));

        Assert.All(responses, r => Assert.Equal(HttpStatusCode.Created, r.StatusCode));
        await using var db = h.Db();
        var stored = await db.Invoices.SingleAsync();
        Assert.Equal(95.5m, stored.TotalPaid);
        Assert.Equal(InvoiceStatuses.Partial, stored.Status);
        Assert.Equal(95.5m, await db.Payments.SumAsync(p => p.Amount));
    }

    [Fact]
    public async Task ParallelPaymentsExceedingTheBalance_NotAllSucceed_TotalPaidNeverExceedsTotal()
    {
        var h = await GarageHarness.CreateAsync(fixture);
        var (job, _) = await CompletedJobWithApprovedEstimateAsync(h);
        var invoice = await GenerateAsync(h, job.Id); // total 150
        // Fix round: one open intent per user, so each concurrent payer is a different user.
        string[] roles = ["owner", "manager", "advisor"];
        var keys = new List<(string Role, Guid Key)>();
        foreach (var role in roles) keys.Add((role, await IntentAsync(h, invoice.Id, role)));

        var responses = await Task.WhenAll(keys.Select(k =>
            SendParallelAsync(h, k.Role, HttpMethod.Post, $"/api/v1/invoices/{invoice.Id}/payments",
                new RecordPaymentRequest(k.Key, 60m, "cash", null, null))));

        var succeeded = responses.Count(r => r.StatusCode == HttpStatusCode.Created);
        Assert.Equal(2, succeeded); // 60 + 60 = 120 fits; a third 60 would exceed 150
        Assert.All(responses.Where(r => r.StatusCode != HttpStatusCode.Created),
            r => Assert.Equal(HttpStatusCode.Conflict, r.StatusCode));
        await using var db = h.Db();
        var stored = await db.Invoices.SingleAsync();
        Assert.True(stored.TotalPaid <= stored.Total);
        Assert.Equal(120m, stored.TotalPaid);
        Assert.Equal(stored.TotalPaid, await db.Payments.SumAsync(p => p.Amount));
    }

    [Fact]
    public async Task ParallelReplaysOfOneKey_RecordExactlyOnePayment()
    {
        var h = await GarageHarness.CreateAsync(fixture);
        var (job, _) = await CompletedJobWithApprovedEstimateAsync(h);
        var invoice = await GenerateAsync(h, job.Id);
        var key = await IntentAsync(h, invoice.Id);

        var responses = await Task.WhenAll(Enumerable.Range(0, 4).Select(_ =>
            SendParallelAsync(h, "owner", HttpMethod.Post, $"/api/v1/invoices/{invoice.Id}/payments",
                new RecordPaymentRequest(key, 20m, "cash", null, null))));

        Assert.Equal(1, responses.Count(r => r.StatusCode == HttpStatusCode.Created));
        Assert.All(responses.Where(r => r.StatusCode != HttpStatusCode.Created),
            r => Assert.Equal(HttpStatusCode.OK, r.StatusCode));
        await using var db = h.Db();
        Assert.Equal(1, await db.Payments.CountAsync());
        Assert.Equal(20m, (await db.Invoices.SingleAsync()).TotalPaid);
    }

    [Fact]
    public async Task VoidRacingAPayment_NeverLeavesAVoidedInvoiceWithPayments()
    {
        var h = await GarageHarness.CreateAsync(fixture);
        var (job, _) = await CompletedJobWithApprovedEstimateAsync(h);
        var invoice = await GenerateAsync(h, job.Id);
        var key = await IntentAsync(h, invoice.Id);

        await Task.WhenAll(
            SendParallelAsync(h, "owner", HttpMethod.Post, $"/api/v1/invoices/{invoice.Id}/void", new VoidInvoiceRequest("race")),
            SendParallelAsync(h, "owner", HttpMethod.Post, $"/api/v1/invoices/{invoice.Id}/payments", new RecordPaymentRequest(key, 20m, "cash", null, null)));

        await using var db = h.Db();
        var stored = await db.Invoices.SingleAsync();
        var payments = await db.Payments.CountAsync();
        if (stored.Status == InvoiceStatuses.Voided)
        {
            Assert.Equal(0, payments);
            Assert.Equal(0m, stored.TotalPaid);
            Assert.Equal(JobStatuses.Completed, (await db.Jobs.SingleAsync()).Status);
        }
        else
        {
            Assert.Equal(1, payments);
            Assert.Equal(20m, stored.TotalPaid);
            Assert.Equal(JobStatuses.Invoiced, (await db.Jobs.SingleAsync()).Status);
        }
    }

    // ---- Fix round (Security L): one open payment intent per (garage, invoice, user) -----

    [Fact]
    public async Task PaymentIntent_SecondRequestBySameUser_ReturnsTheSameKeyWith200_OtherUserGetsTheirOwn()
    {
        var h = await GarageHarness.CreateAsync(fixture);
        var (job, _) = await CompletedJobWithApprovedEstimateAsync(h);
        var invoice = await GenerateAsync(h, job.Id);
        var url = $"/api/v1/invoices/{invoice.Id}/payment-intents";

        var first = await h.SendAsync("owner", HttpMethod.Post, url);
        var second = await h.SendAsync("owner", HttpMethod.Post, url);
        var manager = await h.SendAsync("manager", HttpMethod.Post, url);

        Assert.Equal(HttpStatusCode.Created, first.StatusCode);
        Assert.Equal(HttpStatusCode.OK, second.StatusCode);
        Assert.Equal(HttpStatusCode.Created, manager.StatusCode);
        var k1 = (await first.Content.ReadFromJsonAsync<PaymentIntentDto>())!.IdempotencyKey;
        var k2 = (await second.Content.ReadFromJsonAsync<PaymentIntentDto>())!.IdempotencyKey;
        var k3 = (await manager.Content.ReadFromJsonAsync<PaymentIntentDto>())!.IdempotencyKey;
        Assert.Equal(k1, k2);
        Assert.NotEqual(k1, k3);
        await using var db = h.Db();
        Assert.Equal(2, await db.PaymentIntents.CountAsync());
    }

    [Fact]
    public async Task PaymentIntent_AfterTheKeyIsConsumed_ANewKeyIsCreated()
    {
        var h = await GarageHarness.CreateAsync(fixture);
        var (job, _) = await CompletedJobWithApprovedEstimateAsync(h);
        var invoice = await GenerateAsync(h, job.Id);
        var used = await IntentAsync(h, invoice.Id);
        Assert.Equal(HttpStatusCode.Created, (await PayAsync(h, invoice.Id, used, 10m)).StatusCode);

        var next = await IntentAsync(h, invoice.Id); // asserts 201

        Assert.NotEqual(used, next);
    }

    [Fact]
    public async Task PaymentIntent_ParallelRequestsBySameUser_CreateExactlyOneRow_AllGetTheSameKey()
    {
        var h = await GarageHarness.CreateAsync(fixture);
        var (job, _) = await CompletedJobWithApprovedEstimateAsync(h);
        var invoice = await GenerateAsync(h, job.Id);

        var responses = await Task.WhenAll(Enumerable.Range(0, 8).Select(_ =>
            SendParallelAsync(h, "owner", HttpMethod.Post, $"/api/v1/invoices/{invoice.Id}/payment-intents")));

        Assert.All(responses, r => Assert.True(
            r.StatusCode is HttpStatusCode.Created or HttpStatusCode.OK, $"unexpected {(int)r.StatusCode}"));
        Assert.Single(responses, r => r.StatusCode == HttpStatusCode.Created);
        var keys = new HashSet<Guid>();
        foreach (var r in responses) keys.Add((await r.Content.ReadFromJsonAsync<PaymentIntentDto>())!.IdempotencyKey);
        Assert.Single(keys);
        await using var db = h.Db();
        Assert.Equal(1, await db.PaymentIntents.CountAsync());
    }
}
