using GarageOS.Application.Abstractions;
using GarageOS.Application.Common;
using GarageOS.Application.Invoices;
using GarageOS.Domain.Common;
using GarageOS.Domain.Entities;

namespace GarageOS.Tests.Unit.Invoices;

/// <summary>P2-WP6. PaymentService validation, idempotency-key binding, replay and role
/// matrix against hand-rolled fakes. Reconciliation itself is covered by
/// PaymentReconciliationTests and, under real row locks, by the integration suite.</summary>
public class PaymentServiceTests
{
    private sealed class Tenant : ICurrentTenant
    {
        public Guid GarageId { get; init; } = Guid.NewGuid();
        public Guid UserId { get; init; } = Guid.NewGuid();
        public string Role { get; set; } = "owner";
    }

    private sealed class Payments : IPaymentMutationRepository
    {
        public Dictionary<Guid, PaymentIntent> Intents { get; } = [];
        public Dictionary<Guid, Payment> ByKey { get; } = [];
        public int RecordCalls { get; private set; }
        public PaymentWriteResult? Forced { get; set; }

        /// <summary>Test helper: always mints a fresh intent (bypasses the reuse rule).</summary>
        public Task<PaymentIntent> CreateIntentAsync(Guid garageId, Guid invoiceId, Guid createdBy, CancellationToken ct = default)
        {
            var intent = new PaymentIntent { GarageId = garageId, InvoiceId = invoiceId, CreatedBy = createdBy };
            Intents[intent.IdempotencyKey] = intent;
            return Task.FromResult(intent);
        }

        public async Task<OpenIntentResult> GetOrCreateOpenIntentAsync(Guid garageId, Guid invoiceId, Guid createdBy, CancellationToken ct = default)
        {
            var open = Intents.Values.FirstOrDefault(i =>
                i.GarageId == garageId && i.InvoiceId == invoiceId && i.CreatedBy == createdBy && i.ConsumedAt is null);
            return open is not null
                ? new OpenIntentResult(open, Created: false)
                : new OpenIntentResult(await CreateIntentAsync(garageId, invoiceId, createdBy, ct), Created: true);
        }

        public Task<PaymentIntent?> FindIntentAsync(Guid idempotencyKey, CancellationToken ct = default) =>
            Task.FromResult(Intents.GetValueOrDefault(idempotencyKey));

        public Task<Payment?> FindPaymentByKeyAsync(Guid idempotencyKey, CancellationToken ct = default) =>
            Task.FromResult(ByKey.GetValueOrDefault(idempotencyKey));

        public Task<PaymentWriteResult> RecordAsync(NewPaymentFields fields, CancellationToken ct = default)
        {
            RecordCalls++;
            if (Forced is not null) return Task.FromResult(Forced);
            var payment = new Payment
            {
                InvoiceId = fields.InvoiceId, Amount = fields.Amount, Method = fields.Method,
                Reference = fields.Reference, Notes = fields.Notes, IdempotencyKey = fields.IdempotencyKey,
                RecordedBy = fields.RecordedBy,
            };
            ByKey[fields.IdempotencyKey] = payment;
            Intents[fields.IdempotencyKey].ConsumedAt = DateTimeOffset.UtcNow;
            return Task.FromResult(new PaymentWriteResult(PaymentWriteOutcome.Recorded, payment, 0m));
        }
    }

    private sealed record Harness(PaymentService Service, Tenant Tenant, Payments Payments, FakeInvoiceQueryRepository Read, Invoice Invoice);

    private static Harness Build(string role = "owner", string status = InvoiceStatuses.Unpaid)
    {
        var tenant = new Tenant { Role = role };
        var invoice = new Invoice { GarageId = tenant.GarageId, Status = status, Total = 100m, InvoiceNumber = "INV-000001" };
        var read = new FakeInvoiceQueryRepository { Invoice = invoice };
        var payments = new Payments();
        return new Harness(new PaymentService(payments, read, tenant), tenant, payments, read, invoice);
    }

    private static async Task<Guid> IntentAsync(Harness h) =>
        (await h.Service.CreateIntentAsync(h.Invoice.Id)).Intent!.IdempotencyKey;

    private static RecordPaymentFields Fields(Guid? key, decimal? amount = 40m, string? method = "cash",
        string? reference = null, string? notes = null) => new(key, amount, method, reference, notes);

    [Fact]
    public async Task Record_WithIssuedKey_Records()
    {
        var h = Build();
        var key = await IntentAsync(h);

        var result = await h.Service.RecordAsync(h.Invoice.Id, Fields(key, 40m, " card ", " ref-1 ", "  "));

        Assert.Equal(PaymentOutcome.Recorded, result.Outcome);
        Assert.Equal(40m, result.Payment!.Amount);
        Assert.Equal("card", result.Payment.Method);
        Assert.Equal("ref-1", result.Payment.Reference);
        Assert.Null(result.Payment.Notes);
        Assert.Equal(h.Tenant.UserId, result.Payment.RecordedBy);
    }

    [Fact]
    public async Task Record_SameKeyTwice_ReplaysOriginal_WithoutSecondWrite()
    {
        var h = Build();
        var key = await IntentAsync(h);
        var first = await h.Service.RecordAsync(h.Invoice.Id, Fields(key));

        var second = await h.Service.RecordAsync(h.Invoice.Id, Fields(key));

        Assert.Equal(PaymentOutcome.Replayed, second.Outcome);
        Assert.Same(first.Payment, second.Payment);
        Assert.Equal(1, h.Payments.RecordCalls);
    }

    [Theory]
    [InlineData(41, "cash")]
    [InlineData(40, "card")]
    public async Task Record_SameKey_DifferentPayment_IsKeyReused(decimal amount, string method)
    {
        var h = Build();
        var key = await IntentAsync(h);
        await h.Service.RecordAsync(h.Invoice.Id, Fields(key));

        var second = await h.Service.RecordAsync(h.Invoice.Id, Fields(key, amount, method));

        Assert.Equal(PaymentOutcome.KeyReused, second.Outcome);
        Assert.Equal(1, h.Payments.RecordCalls);
    }

    [Fact]
    public async Task Record_RaceLostAtUniqueIndex_RepositoryReplay_ReturnsReplayed()
    {
        var h = Build();
        var key = await IntentAsync(h);
        var original = new Payment { Amount = 40m, Method = "cash", IdempotencyKey = key };
        h.Payments.Forced = new PaymentWriteResult(PaymentWriteOutcome.Replayed, original, 0m);

        var result = await h.Service.RecordAsync(h.Invoice.Id, Fields(key));

        Assert.Equal(PaymentOutcome.Replayed, result.Outcome);
        Assert.Same(original, result.Payment);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("00000000-0000-0000-0000-000000000000")]
    public async Task Record_MissingKey_Is400(string? key)
    {
        var h = Build();
        var ex = await Assert.ThrowsAsync<RequestValidationException>(
            () => h.Service.RecordAsync(h.Invoice.Id, Fields(key is null ? null : Guid.Parse(key))));
        Assert.Equal(InvoiceMessages.IdempotencyKeyRequired, ex.Title);
    }

    [Fact]
    public async Task Record_UnknownKey_Is400()
    {
        var h = Build();
        var ex = await Assert.ThrowsAsync<RequestValidationException>(
            () => h.Service.RecordAsync(h.Invoice.Id, Fields(Guid.NewGuid())));
        Assert.Equal(InvoiceMessages.IdempotencyKeyInvalid, ex.Title);
        Assert.Equal(0, h.Payments.RecordCalls);
    }

    [Fact]
    public async Task Record_KeyIssuedForAnotherInvoice_Is400()
    {
        var h = Build();
        var other = await h.Payments.CreateIntentAsync(h.Tenant.GarageId, Guid.NewGuid(), h.Tenant.UserId);
        var ex = await Assert.ThrowsAsync<RequestValidationException>(
            () => h.Service.RecordAsync(h.Invoice.Id, Fields(other.IdempotencyKey)));
        Assert.Equal(InvoiceMessages.IdempotencyKeyInvalid, ex.Title);
    }

    [Fact]
    public async Task Record_KeyIssuedToAnotherUser_Is400()
    {
        var h = Build();
        var colleagues = await h.Payments.CreateIntentAsync(h.Tenant.GarageId, h.Invoice.Id, Guid.NewGuid());
        var ex = await Assert.ThrowsAsync<RequestValidationException>(
            () => h.Service.RecordAsync(h.Invoice.Id, Fields(colleagues.IdempotencyKey)));
        Assert.Equal(InvoiceMessages.IdempotencyKeyInvalid, ex.Title);
    }

    [Theory]
    [InlineData(null, InvoiceMessages.AmountNotPositive)]
    [InlineData(0.0, InvoiceMessages.AmountNotPositive)]
    [InlineData(-5.0, InvoiceMessages.AmountNotPositive)]
    [InlineData(10.005, InvoiceMessages.AmountTooManyDecimals)]
    public async Task Record_InvalidAmount_Is400(double? amount, string message)
    {
        var h = Build();
        var key = await IntentAsync(h);
        var ex = await Assert.ThrowsAsync<RequestValidationException>(
            () => h.Service.RecordAsync(h.Invoice.Id, Fields(key, amount is null ? null : (decimal)amount.Value)));
        Assert.Equal(message, ex.Title);
        Assert.Equal(0, h.Payments.RecordCalls);
    }

    [Fact]
    public async Task Record_AmountAboveMaxMoney_Is400()
    {
        var h = Build();
        var key = await IntentAsync(h);
        var ex = await Assert.ThrowsAsync<RequestValidationException>(
            () => h.Service.RecordAsync(h.Invoice.Id, Fields(key, RequestValidation.MaxMoney + 1m)));
        Assert.Equal(InvoiceMessages.AmountTooLarge, ex.Title);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("bitcoin")]
    [InlineData("CASH")]
    public async Task Record_InvalidMethod_Is400(string? method)
    {
        var h = Build();
        var key = await IntentAsync(h);
        var ex = await Assert.ThrowsAsync<RequestValidationException>(
            () => h.Service.RecordAsync(h.Invoice.Id, Fields(key, 10m, method)));
        Assert.Equal(InvoiceMessages.MethodInvalid, ex.Title);
    }

    [Fact]
    public async Task Record_ReferenceAndNotesLength_Are400()
    {
        var h = Build();
        var key = await IntentAsync(h);
        var r = await Assert.ThrowsAsync<RequestValidationException>(() => h.Service.RecordAsync(
            h.Invoice.Id, Fields(key, reference: new string('r', PaymentService.MaxReferenceLength + 1))));
        Assert.Equal(InvoiceMessages.ReferenceTooLong, r.Title);
        var n = await Assert.ThrowsAsync<RequestValidationException>(() => h.Service.RecordAsync(
            h.Invoice.Id, Fields(key, notes: new string('n', PaymentService.MaxNotesLength + 1))));
        Assert.Equal(InvoiceMessages.NotesTooLong, n.Title);
    }

    [Theory]
    [InlineData(PaymentWriteOutcome.InvoiceVoided, PaymentOutcome.InvoiceVoided)]
    [InlineData(PaymentWriteOutcome.InvoiceAlreadyPaid, PaymentOutcome.InvoiceAlreadyPaid)]
    [InlineData(PaymentWriteOutcome.InvoiceNotPayable, PaymentOutcome.InvoiceNotPayable)]
    [InlineData(PaymentWriteOutcome.InvoiceNotFound, PaymentOutcome.NotFound)]
    public async Task Record_RepositoryVerdicts_AreMapped(PaymentWriteOutcome written, PaymentOutcome expected)
    {
        var h = Build();
        var key = await IntentAsync(h);
        h.Payments.Forced = new PaymentWriteResult(written, null, 0m);
        Assert.Equal(expected, (await h.Service.RecordAsync(h.Invoice.Id, Fields(key))).Outcome);
    }

    [Fact]
    public async Task Record_Overpayment_CarriesBalanceDue()
    {
        var h = Build();
        var key = await IntentAsync(h);
        h.Payments.Forced = new PaymentWriteResult(PaymentWriteOutcome.Overpayment, null, 12.5m);
        var result = await h.Service.RecordAsync(h.Invoice.Id, Fields(key));
        Assert.Equal(PaymentOutcome.Overpayment, result.Outcome);
        Assert.Equal(12.5m, result.BalanceDue);
        Assert.Equal("The payment exceeds the balance due (12.50).", InvoiceMessages.Overpayment(result.BalanceDue));
    }

    [Fact]
    public async Task Record_OtherTenantsInvoice_ThrowsTenantOwnership()
    {
        var h = Build();
        h.Invoice.GarageId = Guid.NewGuid();
        await Assert.ThrowsAsync<TenantOwnershipException>(
            () => h.Service.RecordAsync(h.Invoice.Id, Fields(Guid.NewGuid())));
    }

    [Theory]
    [InlineData(InvoiceStatuses.Voided, PaymentOutcome.InvoiceVoided)]
    [InlineData(InvoiceStatuses.Paid, PaymentOutcome.InvoiceAlreadyPaid)]
    [InlineData(InvoiceStatuses.WrittenOff, PaymentOutcome.InvoiceNotPayable)]
    public async Task CreateIntent_NonPayableInvoice_IsRejected(string status, PaymentOutcome expected)
    {
        var h = Build(status: status);
        Assert.Equal(expected, (await h.Service.CreateIntentAsync(h.Invoice.Id)).Outcome);
        Assert.Empty(h.Payments.Intents);
    }

    [Fact]
    public async Task CreateIntent_BindsKeyToTenantInvoiceAndUser()
    {
        var h = Build(status: InvoiceStatuses.Partial);
        var intent = (await h.Service.CreateIntentAsync(h.Invoice.Id)).Intent!;
        Assert.Equal((h.Tenant.GarageId, h.Invoice.Id, h.Tenant.UserId), (intent.GarageId, intent.InvoiceId, intent.CreatedBy));
        Assert.NotEqual(Guid.Empty, intent.IdempotencyKey);
    }

    [Theory]
    [InlineData("owner", true)]
    [InlineData("manager", true)]
    [InlineData("advisor", true)]
    [InlineData("accountant", false)]
    [InlineData("mechanic", false)]
    public async Task RoleMatrix_ForIntentsAndPayments(string role, bool allowed)
    {
        var h = Build(role);
        if (allowed)
        {
            var key = await IntentAsync(h);
            Assert.Equal(PaymentOutcome.Recorded, (await h.Service.RecordAsync(h.Invoice.Id, Fields(key))).Outcome);
        }
        else
        {
            await Assert.ThrowsAsync<RolePermissionException>(() => h.Service.CreateIntentAsync(h.Invoice.Id));
            await Assert.ThrowsAsync<RolePermissionException>(() => h.Service.RecordAsync(h.Invoice.Id, Fields(Guid.NewGuid())));
            Assert.Empty(h.Payments.Intents);
        }
    }
}
