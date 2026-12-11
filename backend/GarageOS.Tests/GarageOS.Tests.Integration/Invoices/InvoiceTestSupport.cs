using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using GarageOS.Api.Contracts;
using GarageOS.Application.Abstractions;
using GarageOS.Domain.Common;
using GarageOS.Domain.Entities;
using GarageOS.Tests.Integration.TestSupport;
using Microsoft.Extensions.DependencyInjection;

namespace GarageOS.Tests.Integration.Invoices;

/// <summary>Shared seeding/HTTP helpers for the P2-WP6 invoice and payment suites.</summary>
internal static class InvoiceTestSupport
{
    /// <summary>A completed job whose active estimate revision is approved, with two line
    /// items (2 x 50.00 labor + 1 x 50.00 part = 150.00).</summary>
    public static async Task<(Job Job, Estimate Estimate)> CompletedJobWithApprovedEstimateAsync(
        GarageHarness h, string estimateStatus = "approved")
    {
        var job = await h.SeedJobAsync(JobStatuses.Completed);
        var estimate = await h.SeedEstimateAsync(job.Id, estimateStatus, subtotal: 150m);
        await using var db = h.Db();
        db.EstimateItems.AddRange(
            new EstimateItem
            {
                GarageId = h.GarageId, EstimateId = estimate.Id, Type = "labor", Description = "Brake job",
                Quantity = 2m, UnitCost = 20m, UnitPrice = 50m, ApprovalStatus = "approved", SortOrder = 0,
            },
            new EstimateItem
            {
                GarageId = h.GarageId, EstimateId = estimate.Id, Type = "part", Description = "Brake pads",
                PartNumber = "BP-1", Quantity = 1m, UnitPrice = 50m, ApprovalStatus = "approved", SortOrder = 1,
            });
        await db.SaveChangesAsync();
        return (job, estimate);
    }

    public static async Task<InvoiceDetailDto> GenerateAsync(GarageHarness h, Guid jobId, string role = "owner")
    {
        var response = await h.SendAsync(role, HttpMethod.Post, $"/api/v1/jobs/{jobId}/invoices");
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        return (await response.Content.ReadFromJsonAsync<InvoiceDetailDto>())!;
    }

    public static async Task<Guid> IntentAsync(GarageHarness h, Guid invoiceId, string role = "owner")
    {
        var response = await h.SendAsync(role, HttpMethod.Post, $"/api/v1/invoices/{invoiceId}/payment-intents");
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        return (await response.Content.ReadFromJsonAsync<PaymentIntentDto>())!.IdempotencyKey;
    }

    public static Task<HttpResponseMessage> PayAsync(
        GarageHarness h, Guid invoiceId, Guid key, decimal amount, string method = "cash", string role = "owner") =>
        h.SendAsync(role, HttpMethod.Post, $"/api/v1/invoices/{invoiceId}/payments",
            new RecordPaymentRequest(key, amount, method, null, null));

    public static async Task<InvoiceDetailDto> PayOkAsync(GarageHarness h, Guid invoiceId, decimal amount, string role = "owner")
    {
        var key = await IntentAsync(h, invoiceId, role);
        var response = await PayAsync(h, invoiceId, key, amount, role: role);
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        return (await response.Content.ReadFromJsonAsync<InvoiceDetailDto>())!;
    }

    public static async Task<string?> ErrorAsync(HttpResponseMessage response)
    {
        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        return doc.RootElement.TryGetProperty("error", out var e) ? e.GetString() : null;
    }

    /// <summary>A second, independent garage with an owner token minted through the real
    /// token service, for cross-tenant tests.</summary>
    public static async Task<(Garage Garage, User Owner, string Token)> SecondGarageAsync(IntegrationTestFixture fixture)
    {
        var (_, garage, owner) = await AuthTestFixtures.SeedActiveUserAsync(fixture, role: "owner", garageName: "Other Garage");
        var token = TestJwtTokenFactory.CreateGarageTenantToken(
            fixture.Services.GetRequiredService<ITokenService>(), owner, garage.Name);
        return (garage, owner, token);
    }
}
