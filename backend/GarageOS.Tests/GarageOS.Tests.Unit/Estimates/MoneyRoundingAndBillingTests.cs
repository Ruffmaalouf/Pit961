using GarageOS.Application.Estimates;
using GarageOS.Domain.Common;
using GarageOS.Domain.Entities;

namespace GarageOS.Tests.Unit.Estimates;

/// <summary>Fix round (QA M4 + QA M1): the ONE rounding rule (MoneyRounding) and the approved-
/// line billing computation (EstimateBilling) that both approvedTotal and invoices use.</summary>
public class MoneyRoundingAndBillingTests
{
    [Theory]
    [InlineData(0.125, 1.00, 0.13)]  // midpoint rounds AWAY from zero (banker's: 0.12)
    [InlineData(0.135, 1.00, 0.14)]
    [InlineData(3, 33.335, 100.01)]  // 100.005 -> 100.01
    [InlineData(2, 50, 100.00)]
    public void LineTotal_RoundsHalfAwayFromZero(decimal quantity, decimal unitPrice, decimal expected) =>
        Assert.Equal(expected, MoneyRounding.LineTotal(quantity, unitPrice));

    [Fact]
    public void Subtotal_IsTheSumOfTheRoundedLines_SoLinesAlwaysAddUp()
    {
        (decimal, decimal)[] lines = [(0.125m, 1m), (0.125m, 1m), (0.125m, 1m)];

        var subtotal = MoneyRounding.Subtotal(lines);

        Assert.Equal(0.39m, subtotal);                       // 3 x 0.13
        Assert.NotEqual(MoneyRounding.Round(0.375m), subtotal); // NOT round(sum of raw) = 0.38
        Assert.Equal(subtotal, lines.Sum(l => MoneyRounding.LineTotal(l.Item1, l.Item2)));
    }

    [Theory]
    [InlineData(10.05, 50, 5.03)]   // 5.025 -> 5.03
    [InlineData(133.25, 10, 13.33)] // 13.325 -> 13.33
    [InlineData(100, 0, 0)]
    public void Discount_RoundsHalfAwayFromZero(decimal subtotal, decimal percent, decimal expected) =>
        Assert.Equal(expected, MoneyRounding.Discount(subtotal, percent));

    private static (Estimate Estimate, List<EstimateItem> Items) Estimate(string status, decimal percent, params (decimal Price, string Approval)[] lines)
    {
        var estimate = new Estimate { Status = status, DiscountPercent = percent };
        var items = lines.Select((l, i) => new EstimateItem
        {
            EstimateId = estimate.Id, Quantity = 1m, UnitPrice = l.Price, ApprovalStatus = l.Approval, SortOrder = i,
        }).ToList();
        estimate.Subtotal = MoneyRounding.Subtotal(items.Select(i => (i.Quantity, i.UnitPrice)));
        estimate.DiscountAmount = MoneyRounding.Discount(estimate.Subtotal, percent);
        estimate.Total = estimate.Subtotal - estimate.DiscountAmount;
        return (estimate, items);
    }

    [Fact]
    public void Compute_PartialApproval_BillsOnlyApprovedLines_WithTheStoredPercent()
    {
        var (estimate, items) = Estimate("partially_approved", 10m, (100m, "approved"), (33.25m, "approved"), (20m, "rejected"));

        var amounts = EstimateBilling.Compute(estimate, items)!;

        Assert.Equal(2, amounts.Lines.Count);
        Assert.Equal((133.25m, 13.33m, 0m, 119.92m), (amounts.Subtotal, amounts.DiscountAmount, amounts.TaxAmount, amounts.Total));
    }

    [Fact]
    public void Compute_FullApproval_ReturnsTheEstimatesOwnFigures()
    {
        var (estimate, items) = Estimate("approved", 0m, (100m, "approved"), (50m, "approved"));
        estimate.DiscountAmount = 7.5m; // e.g. a legacy row whose percent was never stored
        estimate.Total = 142.5m;

        var amounts = EstimateBilling.Compute(estimate, items)!;

        Assert.Equal((150m, 7.5m, 142.5m), (amounts.Subtotal, amounts.DiscountAmount, amounts.Total));
    }

    [Fact]
    public void Compute_Rejected_IsZero()
    {
        var (estimate, items) = Estimate("rejected", 10m, (100m, "rejected"), (50m, "rejected"));

        var amounts = EstimateBilling.Compute(estimate, items)!;

        Assert.Empty(amounts.Lines);
        Assert.Equal(0m, amounts.Total);
    }

    [Theory]
    [InlineData("approved", 2)]          // legacy full approval: every line
    [InlineData("rejected", 0)]          // legacy rejection: no line
    public void Compute_LegacyRowsWithAllLinesPending_FollowTheEstimateStatus(string status, int expectedLines)
    {
        var (estimate, items) = Estimate(status, 0m, (100m, "pending"), (50m, "pending"));

        Assert.Equal(expectedLines, EstimateBilling.Compute(estimate, items)!.Lines.Count);
    }

    [Theory]
    [InlineData("partially_approved")] // legacy partial approval: which lines is unknown
    [InlineData("sent")]               // no decision yet
    public void Compute_UnknownApprovedLines_IsNull(string status)
    {
        var (estimate, items) = Estimate(status, 0m, (100m, "pending"), (50m, "pending"));

        Assert.Null(EstimateBilling.Compute(estimate, items));
    }
}
