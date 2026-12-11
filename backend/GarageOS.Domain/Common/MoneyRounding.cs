namespace GarageOS.Domain.Common;

/// <summary>
/// The ONE rounding rule for customer-facing money (QA finding M4 / fix-round contract §3),
/// shared by estimate totals, the discount computation, invoice generation and the invoice
/// line projection so every displayed figure agrees:
///  - each line total = round(quantity x unitPrice, 2, away-from-zero);
///  - a subtotal = the sum of the ROUNDED line totals (so displayed lines always add up to
///    the displayed subtotal);
///  - a discount amount = round(subtotal x percent / 100, 2, away-from-zero);
///  - total = subtotal - discount + tax.
/// Do not round money anywhere else with a different mode.
/// </summary>
public static class MoneyRounding
{
    public static decimal Round(decimal value) => decimal.Round(value, 2, MidpointRounding.AwayFromZero);

    public static decimal LineTotal(decimal quantity, decimal unitPrice) => Round(quantity * unitPrice);

    public static decimal Subtotal(IEnumerable<(decimal Quantity, decimal UnitPrice)> lines) =>
        lines.Sum(l => LineTotal(l.Quantity, l.UnitPrice));

    public static decimal Discount(decimal subtotal, decimal percent) => Round(subtotal * percent / 100m);

    public static decimal Total(decimal subtotal, decimal discount, decimal tax) => subtotal - discount + tax;
}
