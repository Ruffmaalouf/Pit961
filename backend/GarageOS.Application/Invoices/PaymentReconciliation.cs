using GarageOS.Domain.Common;

namespace GarageOS.Application.Invoices;

public enum ReconciliationOutcome { Ok, NonPositiveAmount, TooManyDecimals, Overpayment }

public sealed record ReconciliationResult(
    ReconciliationOutcome Outcome, decimal TotalPaid, string Status, decimal BalanceDue);

/// <summary>
/// P2-WP6. The pure reconciliation math -- the ONLY place that decides an invoice's
/// payment-driven status. Called exclusively from PaymentMutationRepository.RecordAsync
/// (inside its row lock), so TotalPaid/Status always move together.
///
/// Money rules: amounts must be &gt; 0 and carry at most two decimal places (an amount like
/// 10.005 is REJECTED, never silently rounded -- money must not change between what the
/// user typed and what is recorded). Overpayment is rejected: TotalPaid may never exceed
/// Total. Status: TotalPaid == 0 -> unpaid, 0 &lt; TotalPaid &lt; Total -> partial,
/// TotalPaid == Total -> paid.
/// </summary>
public static class PaymentReconciliation
{
    public static bool HasAtMostTwoDecimals(decimal value) => decimal.Round(value, 2) == value;

    public static string StatusFor(decimal total, decimal totalPaid)
    {
        if (totalPaid <= 0m)
        {
            return InvoiceStatuses.Unpaid;
        }
        return totalPaid >= total ? InvoiceStatuses.Paid : InvoiceStatuses.Partial;
    }

    public static ReconciliationResult Apply(decimal total, decimal totalPaid, decimal amount)
    {
        var currentBalance = total - totalPaid;
        var currentStatus = StatusFor(total, totalPaid);

        if (amount <= 0m)
        {
            return new ReconciliationResult(ReconciliationOutcome.NonPositiveAmount, totalPaid, currentStatus, currentBalance);
        }
        if (!HasAtMostTwoDecimals(amount))
        {
            return new ReconciliationResult(ReconciliationOutcome.TooManyDecimals, totalPaid, currentStatus, currentBalance);
        }

        var newTotalPaid = totalPaid + amount;
        if (newTotalPaid > total)
        {
            return new ReconciliationResult(ReconciliationOutcome.Overpayment, totalPaid, currentStatus, currentBalance);
        }

        return new ReconciliationResult(
            ReconciliationOutcome.Ok, newTotalPaid, StatusFor(total, newTotalPaid), total - newTotalPaid);
    }
}
