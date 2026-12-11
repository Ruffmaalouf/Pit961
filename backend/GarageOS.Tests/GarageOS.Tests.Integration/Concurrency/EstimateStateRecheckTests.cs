using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Reflection;
using System.Text.Json;
using GarageOS.Api.Contracts;
using GarageOS.Application.Abstractions;
using GarageOS.Tests.Integration.Invoices;
using GarageOS.Tests.Integration.TestSupport;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace GarageOS.Tests.Integration.Concurrency;

/// <summary>
/// Security re-verification (MEDIUM, check-then-write race on estimate writes). Each service
/// validates business state on an untracked read; the sole-writer repository then re-reads the
/// row. These tests prove the repository re-verifies that state on its tracked re-read:
///  * deterministic: a concurrent, committed change lands between the service's read and the
///    repository's write (via a proxy that runs it right before the write method) -> 409,
///    nothing written, for every one of the four write methods;
///  * the exploit end to end: parallel submit + replace-items (and submit + discount) on a
///    just-under-threshold draft, repeated, both gated so they validate against the same state
///    and then write together, and ungated -- never a 500, never a &gt; 500.00 estimate in "sent".
/// </summary>
[Collection("Integration")]
public class EstimateStateRecheckTests(IntegrationTestFixture fixture)
{
    private const string ConflictMessage = "This estimate was updated by someone else. Please refresh and try again.";

    // ---- helpers -------------------------------------------------------------------------

    private static async Task<HttpResponseMessage> SendAsync(
        HttpClient client, string token, HttpMethod method, string url, object? body = null)
    {
        var request = new HttpRequestMessage(method, url);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        if (body is not null)
        {
            request.Content = JsonContent.Create(body);
        }
        var response = await client.SendAsync(request);
        await response.Content.LoadIntoBufferAsync();
        return response;
    }

    private static async Task<string?> ErrorAsync(HttpResponseMessage response)
    {
        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        return doc.RootElement.TryGetProperty("error", out var e) ? e.GetString() : null;
    }

    private static EstimateItemRequest Line(decimal unitPrice, string description = "Work") =>
        new("labor", description, null, 1, 0m, unitPrice, 0);

    private static async Task<EstimateDto> CreateDraftAsync(GarageHarness h, decimal unitPrice)
    {
        var job = await h.SeedJobAsync();
        var created = await h.SendAsync("owner", HttpMethod.Post, "/api/v1/estimates",
            new CreateEstimateRequest(job.Id, "standard", null, new[] { Line(unitPrice) }));
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        return (await created.Content.ReadFromJsonAsync<EstimateDto>())!;
    }

    private static async Task<EstimateDto> SubmitAsync(GarageHarness h, Guid estimateId)
    {
        var submit = await h.SendAsync("owner", HttpMethod.Post, $"/api/v1/estimates/{estimateId}/submit");
        Assert.Equal(HttpStatusCode.OK, submit.StatusCode);
        return (await submit.Content.ReadFromJsonAsync<EstimateDto>())!;
    }

    /// <summary>A host whose IEstimateMutationRepository runs <paramref name="concurrentChange"/>
    /// (a separate, committed connection) right before <paramref name="method"/> -- i.e. after
    /// the service's validation read, before the repository's tracked re-read and write.</summary>
    private WebApplicationFactory<Program> HostWithChangeBeforeWrite(string method, Func<Task> concurrentChange) =>
        fixture.WithWebHostBuilder(builder => builder.ConfigureTestServices(services =>
        {
            var original = services.Single(d => d.ServiceType == typeof(IEstimateMutationRepository));
            services.Remove(original);
            services.Add(new ServiceDescriptor(typeof(IEstimateMutationRepository), sp =>
                InvoiceApprovedLinesApiTests.BeforeCallProxy<IEstimateMutationRepository>.Create(
                    (IEstimateMutationRepository)ActivatorUtilities.CreateInstance(sp, original.ImplementationType!),
                    method, concurrentChange),
                original.Lifetime));
        }));

    private static Func<Task> ChangeRow(GarageHarness h, Guid estimateId, Action<GarageOS.Domain.Entities.Estimate> change) =>
        async () =>
        {
            await using var db = h.Db();
            change(await db.Estimates.SingleAsync(e => e.Id == estimateId));
            await db.SaveChangesAsync();
        };

    // ---- deterministic: state changed between the service read and the repository write ----

    [Fact]
    public async Task Submit_SubtotalRaisedAboveThresholdBeforeTheWrite_Is409_StaysDraft()
    {
        var h = await GarageHarness.CreateAsync(fixture);
        var estimate = await CreateDraftAsync(h, 400m);
        await using var host = HostWithChangeBeforeWrite(
            nameof(IEstimateMutationRepository.UpdateApprovalRoutingStatusAsync),
            ChangeRow(h, estimate.Id, e => { e.Subtotal = 5000m; e.Total = 5000m; }));
        using var client = host.CreateClient();

        var response = await SendAsync(client, await h.TokenAsync("advisor"), HttpMethod.Post,
            $"/api/v1/estimates/{estimate.Id}/submit");

        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        Assert.Equal(ConflictMessage, await ErrorAsync(response));
        await using var db = h.Db();
        var stored = await db.Estimates.SingleAsync();
        Assert.Equal("draft", stored.Status);
        Assert.Null(stored.SentAt);
    }

    [Fact]
    public async Task Submit_DiscountChangedBeforeTheWrite_Is409_StaysDraft()
    {
        var h = await GarageHarness.CreateAsync(fixture);
        var estimate = await CreateDraftAsync(h, 400m);
        await using var host = HostWithChangeBeforeWrite(
            nameof(IEstimateMutationRepository.UpdateApprovalRoutingStatusAsync),
            ChangeRow(h, estimate.Id, e => { e.DiscountPercent = 50m; e.DiscountAmount = 200m; e.Total = 200m; }));
        using var client = host.CreateClient();

        var response = await SendAsync(client, await h.TokenAsync("advisor"), HttpMethod.Post,
            $"/api/v1/estimates/{estimate.Id}/submit");

        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        await using var db = h.Db();
        Assert.Equal("draft", (await db.Estimates.SingleAsync()).Status);
    }

    [Fact]
    public async Task Submit_AlreadySubmittedBeforeTheWrite_Is409_NotReRouted()
    {
        var h = await GarageHarness.CreateAsync(fixture);
        var estimate = await CreateDraftAsync(h, 400m);
        await using var host = HostWithChangeBeforeWrite(
            nameof(IEstimateMutationRepository.UpdateApprovalRoutingStatusAsync),
            ChangeRow(h, estimate.Id, e => e.Status = "pending_owner_approval"));
        using var client = host.CreateClient();

        var response = await SendAsync(client, await h.TokenAsync("advisor"), HttpMethod.Post,
            $"/api/v1/estimates/{estimate.Id}/submit");

        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        await using var db = h.Db();
        Assert.Equal("pending_owner_approval", (await db.Estimates.SingleAsync()).Status);
    }

    [Fact]
    public async Task OwnerClear_NoLongerPendingBeforeTheWrite_Is409()
    {
        var h = await GarageHarness.CreateAsync(fixture);
        var estimate = await CreateDraftAsync(h, 900m);
        Assert.Equal("pending_owner_approval", (await SubmitAsync(h, estimate.Id)).Status);
        await using var host = HostWithChangeBeforeWrite(
            nameof(IEstimateMutationRepository.UpdateApprovalRoutingStatusAsync),
            ChangeRow(h, estimate.Id, e => e.Status = "superseded"));
        using var client = host.CreateClient();

        var response = await SendAsync(client, await h.TokenAsync("owner"), HttpMethod.Post,
            $"/api/v1/estimates/{estimate.Id}/clear-owner-approval");

        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        Assert.Equal(ConflictMessage, await ErrorAsync(response));
        await using var db = h.Db();
        var stored = await db.Estimates.SingleAsync();
        Assert.Equal("superseded", stored.Status);
        Assert.Null(stored.SentAt);
    }

    [Fact]
    public async Task ReplaceItems_SubmittedBeforeTheWrite_Is409_ItemsUnchanged()
    {
        var h = await GarageHarness.CreateAsync(fixture);
        var estimate = await CreateDraftAsync(h, 400m);
        await using var host = HostWithChangeBeforeWrite(
            nameof(IEstimateMutationRepository.ReplaceItemsAsync),
            ChangeRow(h, estimate.Id, e => e.Status = "sent"));
        using var client = host.CreateClient();

        var response = await SendAsync(client, await h.TokenAsync("advisor"), HttpMethod.Put,
            $"/api/v1/estimates/{estimate.Id}/items", new ReplaceEstimateItemsRequest(new[] { Line(5000m, "Big job") }));

        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        Assert.Equal(ConflictMessage, await ErrorAsync(response));
        await using var db = h.Db();
        var stored = await db.Estimates.SingleAsync();
        Assert.Equal(("sent", 400m), (stored.Status, stored.Subtotal));
        var item = await db.EstimateItems.SingleAsync();
        Assert.Equal(("Work", 400m), (item.Description, item.UnitPrice));
    }

    [Fact]
    public async Task Discount_SubmittedBeforeTheWrite_Is409_NoDiscount()
    {
        var h = await GarageHarness.CreateAsync(fixture);
        var estimate = await CreateDraftAsync(h, 400m);
        await using var host = HostWithChangeBeforeWrite(
            nameof(IEstimateMutationRepository.UpdateDiscountAsync),
            ChangeRow(h, estimate.Id, e => e.Status = "sent"));
        using var client = host.CreateClient();

        var response = await SendAsync(client, await h.TokenAsync("owner"), HttpMethod.Post,
            $"/api/v1/estimates/{estimate.Id}/discount", new ApplyDiscountRequest(10m));

        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        Assert.Equal(ConflictMessage, await ErrorAsync(response));
        await using var db = h.Db();
        var stored = await db.Estimates.SingleAsync();
        Assert.Equal(("sent", 0m, 400m), (stored.Status, stored.DiscountAmount, stored.Total));
    }

    [Fact]
    public async Task Discount_SubtotalChangedBeforeTheWrite_Is409_NoStaleDiscount()
    {
        var h = await GarageHarness.CreateAsync(fixture);
        var estimate = await CreateDraftAsync(h, 400m);
        await using var host = HostWithChangeBeforeWrite(
            nameof(IEstimateMutationRepository.UpdateDiscountAsync),
            ChangeRow(h, estimate.Id, e => { e.Subtotal = 1000m; e.Total = 1000m; }));
        using var client = host.CreateClient();

        var response = await SendAsync(client, await h.TokenAsync("owner"), HttpMethod.Post,
            $"/api/v1/estimates/{estimate.Id}/discount", new ApplyDiscountRequest(10m));

        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        await using var db = h.Db();
        var stored = await db.Estimates.SingleAsync();
        Assert.Equal((0m, 1000m), (stored.DiscountAmount, stored.Total)); // not 40.00 off a 1000.00 estimate
    }

    [Fact]
    public async Task CustomerApproval_AlreadyDecidedBeforeTheWrite_Is409_FirstDecisionKept()
    {
        var h = await GarageHarness.CreateAsync(fixture);
        var estimate = await CreateDraftAsync(h, 400m);
        Assert.Equal("sent", (await SubmitAsync(h, estimate.Id)).Status);
        await using var host = HostWithChangeBeforeWrite(
            nameof(IEstimateMutationRepository.RecordCustomerApprovalAsync),
            ChangeRow(h, estimate.Id, e => { e.Status = "rejected"; e.ApprovalMethod = "phone"; }));
        using var client = host.CreateClient();

        var response = await SendAsync(client, await h.TokenAsync("advisor"), HttpMethod.Post,
            $"/api/v1/estimates/{estimate.Id}/customer-approval",
            new RecordCustomerApprovalRequest("approved", "in_person", "Jane", null));

        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        Assert.Equal(ConflictMessage, await ErrorAsync(response));
        await using var db = h.Db();
        var stored = await db.Estimates.SingleAsync();
        Assert.Equal(("rejected", "phone"), (stored.Status, stored.ApprovalMethod));
        Assert.Equal("pending", (await db.EstimateItems.SingleAsync()).ApprovalStatus);
    }

    [Fact]
    public async Task CreateRevision_ItemsReplacedBetweenTheServiceReadAndTheRepositoryWrite_CarriesTheNewLines_NeverTheStaleOnes()
    {
        // Residual QA finding (revision lost update): the revision request validates the parent
        // on its untracked read; a replace-items request then commits lines B (200); only then
        // does the revision reach the repository. The revision must carry B (or be a 409) --
        // it used to carry the lines read by the service (A), silently losing B.
        var h = await GarageHarness.CreateAsync(fixture);
        var estimate = await CreateDraftAsync(h, 400m); // line A: "Work", 1 x 400.00
        var replaceStatus = HttpStatusCode.InternalServerError;
        Func<Task> concurrentReplace = async () =>
        {
            var replace = await h.SendAsync("owner", HttpMethod.Put, $"/api/v1/estimates/{estimate.Id}/items",
                new ReplaceEstimateItemsRequest(new[]
                {
                    new EstimateItemRequest("part", "Replaced pads", "P-1", 2m, 30m, 125m, 0),
                    new EstimateItemRequest("labor", "Fitting", null, 1.5m, 0m, 0.35m, 1),
                }));
            replaceStatus = replace.StatusCode;
        };
        await using var host = HostWithChangeBeforeWrite(
            nameof(IEstimateMutationRepository.CreateRevisionAsync), concurrentReplace);
        using var client = host.CreateClient();

        var response = await SendAsync(client, await h.TokenAsync("owner"), HttpMethod.Post,
            $"/api/v1/estimates/{estimate.Id}/revisions");

        Assert.Equal(HttpStatusCode.OK, replaceStatus); // the concurrent replace really committed
        await using var db = h.Db();
        if (response.StatusCode == HttpStatusCode.Conflict)
        {
            // Acceptable outcome: refused, nothing superseded, the replaced lines intact.
            Assert.Equal("draft", (await db.Estimates.SingleAsync(e => e.Id == estimate.Id)).Status);
            Assert.Equal(1, await db.Estimates.CountAsync());
            return;
        }

        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        var revision = (await response.Content.ReadFromJsonAsync<EstimateDto>())!;
        Assert.Equal(2, revision.RevisionNumber);
        Assert.Equal(new[] { "Replaced pads", "Fitting" }, revision.Items.Select(i => i.Description).ToArray());
        Assert.DoesNotContain(revision.Items, i => i.Description == "Work");
        // 2 x 125.00 = 250.00; 1.5 x 0.35 = 0.525 -> 0.53 (away from zero); subtotal 250.53.
        Assert.Equal(250.53m, revision.Subtotal);
        Assert.Equal(revision.Subtotal, revision.Items.Sum(i => i.LineTotal));
        Assert.Equal(30m, revision.Items.Single(i => i.Description == "Replaced pads").UnitCost); // cost carried too
        var storedItems = await db.EstimateItems.Where(i => i.EstimateId == revision.Id).OrderBy(i => i.SortOrder).ToListAsync();
        Assert.Equal(new[] { "Replaced pads", "Fitting" }, storedItems.Select(i => i.Description).ToArray());
        Assert.All(storedItems, i => Assert.Equal("pending", i.ApprovalStatus));
        Assert.Equal("superseded", (await db.Estimates.SingleAsync(e => e.Id == estimate.Id)).Status);
    }

    // ---- the exploit, end to end ---------------------------------------------------------

    private const int Iterations = 15;

    /// <summary>Gates every named method on the CURRENT barrier of <paramref name="barriers"/>,
    /// so two different write methods (e.g. submit's and replace-items') both finish their
    /// service validation against the same state before either may write.</summary>
    private WebApplicationFactory<Program> HostWithGatedWrites(BarrierBox barriers, params string[] methods) =>
        fixture.WithWebHostBuilder(builder => builder.ConfigureTestServices(services =>
        {
            var original = services.Single(d => d.ServiceType == typeof(IEstimateMutationRepository));
            services.Remove(original);
            services.Add(new ServiceDescriptor(typeof(IEstimateMutationRepository), sp =>
                MultiGateProxy<IEstimateMutationRepository>.Create(
                    (IEstimateMutationRepository)ActivatorUtilities.CreateInstance(sp, original.ImplementationType!),
                    methods, barriers),
                original.Lifetime));
        }));

    [Fact]
    public async Task Exploit_ParallelSubmitAndReplaceItems_OnAJustUnderThresholdDraft_NeverSendsAnOverThresholdEstimate()
    {
        var barriers = new BarrierBox();
        await using var gated = HostWithGatedWrites(barriers,
            nameof(IEstimateMutationRepository.UpdateApprovalRoutingStatusAsync),
            nameof(IEstimateMutationRepository.ReplaceItemsAsync));
        using var gatedClient = gated.CreateClient();
        using var plainClient = fixture.CreateClient();

        for (var i = 0; i < Iterations * 2; i++)
        {
            var isGated = i % 2 == 0;
            var client = isGated ? gatedClient : plainClient;
            barriers.Current = new RaceBarrier(2);
            var h = await GarageHarness.CreateAsync(fixture);
            var estimate = await CreateDraftAsync(h, 499.99m);
            var token = await h.TokenAsync("advisor");

            var responses = await Task.WhenAll(
                SendAsync(client, token, HttpMethod.Post, $"/api/v1/estimates/{estimate.Id}/submit"),
                SendAsync(client, token, HttpMethod.Put, $"/api/v1/estimates/{estimate.Id}/items",
                    new ReplaceEstimateItemsRequest(new[] { Line(5000m, "Big job") })));
            var (submit, replace) = (responses[0], responses[1]);

            var statuses = responses.Select(r => r.StatusCode).ToArray();
            Assert.DoesNotContain(HttpStatusCode.InternalServerError, statuses);
            Assert.All(statuses, s => Assert.True(s is HttpStatusCode.OK or HttpStatusCode.Conflict, $"Unexpected status {s}."));
            if (isGated)
            {
                // Both validated against the same draft: exactly one may win.
                Assert.Equal(1, statuses.Count(s => s == HttpStatusCode.OK));
            }

            await using var db = h.Db();
            var stored = await db.Estimates.SingleAsync();
            var itemsSum = (await db.EstimateItems.ToListAsync()).Sum(x => x.Quantity * x.UnitPrice);
            Assert.Equal(itemsSum, stored.Subtotal); // never a half-applied write
            // The invariant (Owner Decision #2): no estimate over 500.00 is ever "sent" without
            // an owner clear -- and no owner clear happens in this test.
            Assert.False(stored.Status == "sent" && stored.Subtotal > 500m,
                $"Iteration {i} (gated={isGated}): a {stored.Subtotal} estimate reached \"sent\" without owner approval.");
            if (submit.StatusCode == HttpStatusCode.OK)
            {
                var routed = (await submit.Content.ReadFromJsonAsync<EstimateDto>())!;
                // The submitted figures are exactly what is stored -- nothing changed after submit.
                Assert.Equal((routed.Status, routed.Subtotal), (stored.Status, (decimal?)stored.Subtotal));
                Assert.Equal(routed.Subtotal > 500m ? "pending_owner_approval" : "sent", stored.Status);
            }
            if (replace.StatusCode == HttpStatusCode.OK && submit.StatusCode == HttpStatusCode.OK)
            {
                // Only legitimate when the replace landed fully before the submit's read.
                Assert.Equal(("pending_owner_approval", 5000m), (stored.Status, stored.Subtotal));
            }
        }
    }

    [Fact]
    public async Task Exploit_ParallelSubmitAndDiscount_OnAJustUnderThresholdDraft_PriceNeverChangesAfterSubmit()
    {
        var barriers = new BarrierBox();
        await using var gated = HostWithGatedWrites(barriers,
            nameof(IEstimateMutationRepository.UpdateApprovalRoutingStatusAsync),
            nameof(IEstimateMutationRepository.UpdateDiscountAsync));
        using var gatedClient = gated.CreateClient();
        using var plainClient = fixture.CreateClient();

        for (var i = 0; i < Iterations * 2; i++)
        {
            var isGated = i % 2 == 0;
            var client = isGated ? gatedClient : plainClient;
            barriers.Current = new RaceBarrier(2);
            var h = await GarageHarness.CreateAsync(fixture);
            var estimate = await CreateDraftAsync(h, 499.99m);
            var advisor = await h.TokenAsync("advisor");
            var owner = await h.TokenAsync("owner");

            var responses = await Task.WhenAll(
                SendAsync(client, advisor, HttpMethod.Post, $"/api/v1/estimates/{estimate.Id}/submit"),
                SendAsync(client, owner, HttpMethod.Post, $"/api/v1/estimates/{estimate.Id}/discount",
                    new ApplyDiscountRequest(20m)));
            var (submit, discount) = (responses[0], responses[1]);

            var statuses = responses.Select(r => r.StatusCode).ToArray();
            Assert.DoesNotContain(HttpStatusCode.InternalServerError, statuses);
            Assert.True(submit.StatusCode is HttpStatusCode.OK or HttpStatusCode.Conflict, $"Unexpected submit status {submit.StatusCode}.");
            if (isGated)
            {
                // Both validated against the same draft: exactly one may win, the other is a 409.
                Assert.True(discount.StatusCode is HttpStatusCode.OK or HttpStatusCode.Conflict, $"Unexpected discount status {discount.StatusCode}.");
                Assert.Equal(1, statuses.Count(s => s == HttpStatusCode.OK));
            }
            else
            {
                // Ungated, the submit may commit entirely before the discount's own first read.
                // That is the ordinary sequential case, refused with the long-standing 400
                // ("already submitted") -- legitimate only when the submit really won.
                Assert.True(
                    discount.StatusCode is HttpStatusCode.OK or HttpStatusCode.Conflict or HttpStatusCode.BadRequest,
                    $"Unexpected discount status {discount.StatusCode}.");
                if (discount.StatusCode == HttpStatusCode.BadRequest)
                {
                    Assert.Equal(HttpStatusCode.OK, submit.StatusCode);
                }
            }

            await using var db = h.Db();
            var stored = await db.Estimates.SingleAsync();
            Assert.False(stored.Status == "sent" && stored.Subtotal > 500m);
            Assert.Equal(stored.Subtotal - stored.DiscountAmount + stored.TaxAmount, stored.Total);
            if (submit.StatusCode == HttpStatusCode.OK)
            {
                // What the customer was sent is what is stored: no discount landed afterwards.
                var routed = (await submit.Content.ReadFromJsonAsync<EstimateDto>())!;
                Assert.Equal((routed.DiscountAmount, routed.Total), ((decimal?)stored.DiscountAmount, (decimal?)stored.Total));
                Assert.Equal("sent", stored.Status);
            }
            else
            {
                Assert.Equal(("draft", 100m), (stored.Status, stored.DiscountAmount)); // 20% of 499.99 = 100.00
            }
            _ = discount;
        }
    }

    [Fact]
    public async Task TwoParallelSubmits_BothPassingTheRecheck_OnlyOneCommits()
    {
        // Both requests are released together and re-read the row concurrently: whichever
        // re-read lands first may pass the state re-check, and the other is then stopped by
        // either the re-check (its re-read saw "sent") or xmin (its re-read was the same
        // version) -- never both 200.
        var barriers = new BarrierBox();
        await using var gated = HostWithGatedWrites(barriers, nameof(IEstimateMutationRepository.UpdateApprovalRoutingStatusAsync));
        using var client = gated.CreateClient();

        for (var i = 0; i < Iterations; i++)
        {
            barriers.Current = new RaceBarrier(2);
            var h = await GarageHarness.CreateAsync(fixture);
            var estimate = await CreateDraftAsync(h, 100m);
            var token = await h.TokenAsync("advisor");

            var responses = await Task.WhenAll(
                SendAsync(client, token, HttpMethod.Post, $"/api/v1/estimates/{estimate.Id}/submit"),
                SendAsync(client, token, HttpMethod.Post, $"/api/v1/estimates/{estimate.Id}/submit"));

            var statuses = responses.Select(r => r.StatusCode).ToArray();
            Assert.Equal(1, statuses.Count(s => s == HttpStatusCode.OK));
            Assert.Equal(1, statuses.Count(s => s == HttpStatusCode.Conflict));
        }
    }

    // ---- test-only plumbing --------------------------------------------------------------

    public sealed class BarrierBox
    {
        private RaceBarrier _current = new(2);

        public RaceBarrier Current
        {
            get => Volatile.Read(ref _current);
            set => Volatile.Write(ref _current, value);
        }
    }

    /// <summary>Like <see cref="BarrierDecorator{T}"/>, but gates SEVERAL method names on one
    /// shared, swappable barrier.</summary>
    public class MultiGateProxy<T> : DispatchProxy where T : class
    {
        private T _inner = null!;
        private HashSet<string> _methods = [];
        private BarrierBox _barriers = null!;

        public static T Create(T inner, IEnumerable<string> methods, BarrierBox barriers)
        {
            var proxy = Create<T, MultiGateProxy<T>>();
            var self = (MultiGateProxy<T>)(object)proxy;
            self._inner = inner;
            self._methods = methods.ToHashSet(StringComparer.Ordinal);
            self._barriers = barriers;
            return proxy;
        }

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            ArgumentNullException.ThrowIfNull(targetMethod);
            if (!_methods.Contains(targetMethod.Name))
            {
                return Call(targetMethod, args);
            }

            var barrier = _barriers.Current;
            var returnType = targetMethod.ReturnType;
            if (returnType == typeof(Task))
            {
                return GateAsync(barrier, targetMethod, args);
            }
            return typeof(MultiGateProxy<T>)
                .GetMethod(nameof(GateAsyncOfT), BindingFlags.NonPublic | BindingFlags.Instance)!
                .MakeGenericMethod(returnType.GetGenericArguments()[0])
                .Invoke(this, [barrier, targetMethod, args]);
        }

        private object? Call(MethodInfo method, object?[]? args)
        {
            try
            {
                return method.Invoke(_inner, args);
            }
            catch (TargetInvocationException ex) when (ex.InnerException is not null)
            {
                throw ex.InnerException;
            }
        }

        private async Task GateAsync(RaceBarrier barrier, MethodInfo method, object?[]? args)
        {
            await barrier.ArriveAsync();
            await (Task)Call(method, args)!;
        }

        private async Task<TResult> GateAsyncOfT<TResult>(RaceBarrier barrier, MethodInfo method, object?[]? args)
        {
            await barrier.ArriveAsync();
            return await (Task<TResult>)Call(method, args)!;
        }
    }
}
