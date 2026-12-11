namespace GarageOS.Tests.Unit.Architecture;

using System.Text.RegularExpressions;

/// <summary>
/// P2-WP6 / P2-WP7. Payment sole-writer boundary: PaymentMutationRepository is the ONLY
/// production file that may create, mutate or hold a tracked reference to Payment and
/// PaymentIntent rows (stronger than the creation-unrestricted Customer/Job suites,
/// because the plan names the payment reconciliation path as the sole writer of payment
/// state). It must never write void state, and PaymentService must never depend on the
/// invoice generation/void writer. Same masking discipline as the other suites.
/// </summary>
public class PaymentMutationBoundaryTests
{
    private const string PaymentRepositoryPath = "GarageOS.Infrastructure/Data/Payments/PaymentMutationRepository.cs";
    private const string PaymentServicePath = "GarageOS.Application/Invoices/PaymentService.cs";

    private static readonly Regex[] BypassPatterns =
    {
        new(@"\b(Payments|PaymentIntents)\s*\.\s*(Update|Attach)(Range)?\s*\(", RegexOptions.Compiled),
        new(@"Set<\s*(Payment|PaymentIntent)\s*>\s*\(\s*\)\s*\.\s*(Update|Attach|Add)", RegexOptions.Compiled),
        new(@"\b(Payments|PaymentIntents)\s*\.\s*Add(Range)?(Async)?\s*\(", RegexOptions.Compiled),
        new(@"\bnew\s+(Payment|PaymentIntent)\s*(\(\s*\))?\s*\{", RegexOptions.Compiled),
        // Unanchored, same rationale as EstimateMutationBoundaryTests (KI-16).
        new(@"\.\s*Update(Range)?\s*\(", RegexOptions.Compiled),
        new(@"\.\s*Attach(Range)?\s*\(", RegexOptions.Compiled),
    };

    private static readonly Regex[] RawSqlPatterns = SourceScanUtilities.RawSqlWritePatterns("payments", "payment_intents")
        .Append(SourceScanUtilities.RawSqlInsertPattern("payments", "payment_intents"))
        .ToArray();

    private static readonly Regex PaymentsRootPattern =
        new(@"\b_?(db|dbContext|context|appDbContext)\s*\.\s*(Payments|PaymentIntents)\b|\bDb\s*\(\s*\)\s*\.\s*(Payments|PaymentIntents)\b|\bSet<\s*(Payment|PaymentIntent)\s*>\s*\(\s*\)", RegexOptions.Compiled | RegexOptions.IgnoreCase);

    private static readonly Regex PaymentsDbSetDeclarationPattern =
        new(@"DbSet<\s*(Payment|PaymentIntent)\s*>\s*(Payments|PaymentIntents)", RegexOptions.Compiled);

    private static readonly Regex ExecuteUpdateOrDeletePattern =
        new(@"\.\s*Execute(Update|Delete)Async\s*\(", RegexOptions.Compiled);

    [Fact]
    public void OnlyPaymentMutationRepository_MayCreateOrMutatePaymentRows()
    {
        var violations = new List<string>();

        foreach (var (normalized, text) in BoundaryScanFiles.All(PaymentRepositoryPath))
        {
            var masked = SourceScanUtilities.MaskLiteralsAndComments(text);

            if (BypassPatterns.Any(p => p.IsMatch(masked)))
            {
                violations.Add($"{normalized} (mutation/creation bypass pattern)");
            }
            if (RawSqlPatterns.Any(p => p.IsMatch(SourceScanUtilities.MaskCommentsOnly(text))))
            {
                violations.Add($"{normalized} (raw SQL write against payments/payment_intents)");
            }
            foreach (var statement in masked.Split(';'))
            {
                if (PaymentsRootPattern.IsMatch(statement) && ExecuteUpdateOrDeletePattern.IsMatch(statement))
                {
                    violations.Add($"{normalized} (Payments-rooted ExecuteUpdate/ExecuteDelete)");
                }
            }
        }

        Assert.True(violations.Count == 0,
            "Only PaymentMutationRepository may create or mutate Payment/PaymentIntent rows. Violations: "
            + string.Join(", ", violations));
    }

    [Fact]
    public void OnlyPaymentMutationRepository_MayHoldATrackedPaymentsReference()
    {
        var violations = new List<string>();

        foreach (var (normalized, text) in BoundaryScanFiles.All(PaymentRepositoryPath))
        {
            var masked = SourceScanUtilities.MaskLiteralsAndComments(text);
            BoundaryScanFiles.CheckTrackedAccess(
                masked, normalized, PaymentsRootPattern, PaymentsDbSetDeclarationPattern, null, violations);
        }

        Assert.True(violations.Count == 0,
            "Only PaymentMutationRepository may hold a tracked Payments/PaymentIntents reference. "
            + "Violating location(s): " + string.Join(", ", violations));

        // Positive controls: live against the real writer and a synthetic tracked read; the
        // read-model list `d.Payments` (InvoicesController) is not a DbSet and is ignored.
        Assert.Matches(PaymentsRootPattern, SourceScanUtilities.MaskLiteralsAndComments(BoundaryScanFiles.Read(PaymentRepositoryPath)));
        var synthetic = new List<string>();
        BoundaryScanFiles.CheckTrackedAccess(
            "var p = await _db.PaymentIntents.SingleAsync(x => x.Id == id);\nvar q = d.Payments.Select(x => x.Id).ToList();",
            "synthetic.cs", PaymentsRootPattern, PaymentsDbSetDeclarationPattern, null, synthetic);
        Assert.Equal(new[] { "synthetic.cs:1" }, synthetic);
    }

    [Fact]
    public void PaymentMutationRepository_NeverWritesVoidState()
    {
        var masked = SourceScanUtilities.MaskLiteralsAndComments(BoundaryScanFiles.Read(PaymentRepositoryPath));

        Assert.DoesNotMatch(new Regex(@"\b(VoidedAt|VoidedBy|VoidReason)\b"), masked);
        Assert.DoesNotMatch(new Regex(@"\.\s*Status\s*=\s*InvoiceStatuses\s*\.\s*(Voided|Unpaid|WrittenOff)\b"), masked);
        // Payment-driven status is decided only by PaymentReconciliation, never hard-coded.
        Assert.DoesNotMatch(new Regex(@"\.\s*Status\s*=\s*InvoiceStatuses\s*\."), masked);
        Assert.Matches(new Regex(@"\bPaymentReconciliation\s*\.\s*Apply\s*\("), masked);
    }

    [Fact]
    public void PaymentService_NeverDependsOnTheInvoiceGenerationOrVoidWriter()
    {
        var masked = SourceScanUtilities.MaskLiteralsAndComments(BoundaryScanFiles.Read(PaymentServicePath));

        Assert.DoesNotMatch(new Regex(@"\bIInvoiceMutationRepository\b"), masked);
        Assert.DoesNotMatch(new Regex(@"\b(VoidedAt|VoidedBy|VoidReason)\b"), masked);
        Assert.DoesNotMatch(new Regex(@"\bJobStatusService\b"), masked);
    }
}
