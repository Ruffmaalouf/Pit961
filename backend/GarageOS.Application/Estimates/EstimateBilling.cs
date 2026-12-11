using GarageOS.Domain.Common;
using GarageOS.Domain.Entities;

namespace GarageOS.Application.Estimates;

/// <summary>The amounts a customer decision commits to: the approved lines and their
/// subtotal/discount/tax/total, computed with <see cref="MoneyRounding"/>.</summary>
public sealed record ApprovedAmounts(
    IReadOnlyList<EstimateItem> Lines, decimal Subtotal, decimal DiscountAmount, decimal TaxAmount, decimal Total);

/// <summary>
/// Fix round (Security M-1 / QA M1, contract §2). The ONE place that decides which estimate
/// lines a customer decision covers and what they cost -- used for <c>EstimateDto.approvedTotal</c>
/// and for invoice generation, so the figure the advisor sees is exactly what gets billed.
/// </summary>
public static class EstimateBilling
{
    public const string ItemApproved = "approved";
    public const string ItemRejected = "rejected";
    public const string ItemPending = "pending";

    /// <summary>
    /// The lines the customer approved, or null when that is unknown (no customer decision
    /// recorded yet). Per-line statuses are authoritative once any line carries one. Rows
    /// decided before per-line approval existed (every line still "pending") fall back to the
    /// estimate status: "approved" covers every line, "rejected" none, anything else
    /// (including a legacy "partially_approved") is unknown.
    /// </summary>
    public static IReadOnlyList<EstimateItem>? ApprovedLines(Estimate estimate, IReadOnlyList<EstimateItem> items)
    {
        if (items.Any(i => i.ApprovalStatus != ItemPending))
        {
            return items.Where(i => i.ApprovalStatus == ItemApproved).ToList();
        }

        return estimate.Status switch
        {
            "approved" => items,
            "rejected" => [],
            _ => null,
        };
    }

    /// <summary>Null when <see cref="ApprovedLines"/> is null.</summary>
    public static ApprovedAmounts? Compute(Estimate estimate, IReadOnlyList<EstimateItem> items)
    {
        var lines = ApprovedLines(estimate, items);
        if (lines is null)
        {
            return null;
        }

        var subtotal = MoneyRounding.Subtotal(lines.Select(l => (l.Quantity, l.UnitPrice)));
        decimal discount;
        decimal tax;
        if (lines.Count == items.Count && subtotal == estimate.Subtotal)
        {
            // Fully approved: exactly the estimate's own figures (also exact for rows whose
            // DiscountAmount predates the stored DiscountPercent).
            discount = estimate.DiscountAmount;
            tax = estimate.TaxAmount;
        }
        else
        {
            discount = MoneyRounding.Discount(subtotal, estimate.DiscountPercent);
            // Tax is carried unchanged from the estimate (0 today -- Phase 2 computes no tax);
            // nothing approved means nothing to tax.
            tax = lines.Count == 0 ? 0m : estimate.TaxAmount;
        }

        return new ApprovedAmounts(lines, subtotal, discount, tax, MoneyRounding.Total(subtotal, discount, tax));
    }
}
