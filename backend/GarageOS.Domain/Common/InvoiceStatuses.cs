namespace GarageOS.Domain.Common;

/// <summary>
/// P2-WP6. Invoice.Status vocabulary -- mirrors the ck_invoices_status CHECK constraint
/// exactly ('unpaid','partial','paid','voided','written_off'). Sole-writer split (P2-WP7):
/// InvoiceMutationRepository writes only the generation status (<see cref="InitialFor"/>) and
/// Voided (void); PaymentMutationRepository writes only the payment-driven Partial/Paid values
/// (via PaymentReconciliation). WrittenOff is reserved by the schema and has no writer in
/// Phase 2.
/// </summary>
public static class InvoiceStatuses
{
    public const string Unpaid = "unpaid";
    public const string Partial = "partial";
    public const string Paid = "paid";
    public const string Voided = "voided";
    public const string WrittenOff = "written_off";

    public static readonly IReadOnlyList<string> All = [Unpaid, Partial, Paid, Voided, WrittenOff];

    /// <summary>Fix round (contract §6): the status an invoice is GENERATED with -- "paid" when
    /// there is nothing to collect (total 0), otherwise "unpaid". Not payment-driven: no
    /// payment row or TotalPaid is involved.</summary>
    public static string InitialFor(decimal total) => total == 0m ? Paid : Unpaid;
}

/// <summary>P2-WP6. Payment.Method vocabulary -- mirrors the ck_payments_method CHECK
/// constraint exactly.</summary>
public static class PaymentMethods
{
    public const string Cash = "cash";
    public const string Card = "card";
    public const string BankTransfer = "bank_transfer";
    public const string Cheque = "cheque";
    public const string Other = "other";

    public static readonly IReadOnlyList<string> All = [Cash, Card, BankTransfer, Cheque, Other];
}
