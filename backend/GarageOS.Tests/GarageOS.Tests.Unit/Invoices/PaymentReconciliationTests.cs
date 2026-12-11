using GarageOS.Application.Invoices;
using GarageOS.Domain.Common;

namespace GarageOS.Tests.Unit.Invoices;

/// <summary>P2-WP6. Pure reconciliation math: status derivation, exact-balance, overpayment
/// and 2-decimal boundaries.</summary>
public class PaymentReconciliationTests
{
    [Fact]
    public void Apply_UnpaidToPartialToPaid()
    {
        var first = PaymentReconciliation.Apply(100m, 0m, 40m);
        Assert.Equal(ReconciliationOutcome.Ok, first.Outcome);
        Assert.Equal(40m, first.TotalPaid);
        Assert.Equal(InvoiceStatuses.Partial, first.Status);
        Assert.Equal(60m, first.BalanceDue);

        var second = PaymentReconciliation.Apply(100m, first.TotalPaid, 60m);
        Assert.Equal(ReconciliationOutcome.Ok, second.Outcome);
        Assert.Equal(100m, second.TotalPaid);
        Assert.Equal(InvoiceStatuses.Paid, second.Status);
        Assert.Equal(0m, second.BalanceDue);
    }

    [Fact]
    public void Apply_ExactBalanceInOnePayment_IsPaid()
    {
        var r = PaymentReconciliation.Apply(250.75m, 0m, 250.75m);
        Assert.Equal(ReconciliationOutcome.Ok, r.Outcome);
        Assert.Equal(InvoiceStatuses.Paid, r.Status);
        Assert.Equal(0m, r.BalanceDue);
    }

    [Theory]
    [InlineData(100, 0, 100.01)]
    [InlineData(100, 99.99, 0.02)]
    [InlineData(100, 50, 1000)]
    public void Apply_Overpayment_IsRejected_StateUnchanged(decimal total, decimal paid, decimal amount)
    {
        var r = PaymentReconciliation.Apply(total, paid, amount);
        Assert.Equal(ReconciliationOutcome.Overpayment, r.Outcome);
        Assert.Equal(paid, r.TotalPaid);
        Assert.Equal(total - paid, r.BalanceDue);
    }

    [Fact]
    public void Apply_OneCentShortOfBalance_IsPartial_LastCentPays()
    {
        var r = PaymentReconciliation.Apply(100m, 0m, 99.99m);
        Assert.Equal(InvoiceStatuses.Partial, r.Status);
        Assert.Equal(0.01m, r.BalanceDue);

        var last = PaymentReconciliation.Apply(100m, r.TotalPaid, 0.01m);
        Assert.Equal(InvoiceStatuses.Paid, last.Status);
    }

    [Fact]
    public void Apply_ThirdsThatSumExactly_EndPaidWithNoDrift()
    {
        var a = PaymentReconciliation.Apply(100m, 0m, 33.33m);
        var b = PaymentReconciliation.Apply(100m, a.TotalPaid, 33.33m);
        var c = PaymentReconciliation.Apply(100m, b.TotalPaid, 33.34m);

        Assert.Equal(66.66m, b.TotalPaid);
        Assert.Equal(InvoiceStatuses.Partial, b.Status);
        Assert.Equal(100.00m, c.TotalPaid);
        Assert.Equal(InvoiceStatuses.Paid, c.Status);
        Assert.Equal(0m, c.BalanceDue);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-0.01)]
    [InlineData(-50)]
    public void Apply_NonPositiveAmount_IsRejected(decimal amount)
    {
        Assert.Equal(ReconciliationOutcome.NonPositiveAmount, PaymentReconciliation.Apply(100m, 0m, amount).Outcome);
    }

    [Theory]
    [InlineData(10.005)]
    [InlineData(0.001)]
    [InlineData(33.333)]
    public void Apply_MoreThanTwoDecimals_IsRejected_NotRounded(decimal amount)
    {
        Assert.Equal(ReconciliationOutcome.TooManyDecimals, PaymentReconciliation.Apply(100m, 0m, amount).Outcome);
    }

    [Theory]
    [InlineData(10, true)]
    [InlineData(10.5, true)]
    [InlineData(10.55, true)]
    [InlineData(10.555, false)]
    public void HasAtMostTwoDecimals(decimal value, bool expected) =>
        Assert.Equal(expected, PaymentReconciliation.HasAtMostTwoDecimals(value));

    [Theory]
    [InlineData(100, 0, "unpaid")]
    [InlineData(100, 0.01, "partial")]
    [InlineData(100, 99.99, "partial")]
    [InlineData(100, 100, "paid")]
    [InlineData(0, 0, "unpaid")]
    public void StatusFor(decimal total, decimal paid, string expected) =>
        Assert.Equal(expected, PaymentReconciliation.StatusFor(total, paid));
}
