namespace GarageOS.Tests.Unit.Architecture;

using System.Reflection;
using System.Text.RegularExpressions;
using GarageOS.Application.Jobs;

/// <summary>Production-source enumeration shared by the P2-WP6 boundary suites (same scan
/// scope and exclusions as every other *MutationBoundaryTests file).</summary>
internal static class BoundaryScanFiles
{
    private static readonly string[] ScannedProjectDirs =
        { "GarageOS.Api", "GarageOS.Application", "GarageOS.Domain", "GarageOS.Infrastructure" };

    /// <summary>Eagerly enumerates production source (excluding the given allowed files) and fails
    /// loudly if a scanned folder is missing, too small, or an excluded file no longer exists.</summary>
    public static IReadOnlyList<(string Normalized, string Text)> All(params string[] excludedRelativePaths)
    {
        var backendDir = FindBackendDirectory();
        return SourceScanUtilities.RequireSaneScan(Enumerate(backendDir, excludedRelativePaths).ToList(), backendDir, excludedRelativePaths);
    }

    private static IEnumerable<(string Normalized, string Text)> Enumerate(string backendDir, string[] excludedRelativePaths)
    {
        foreach (var projectDir in ScannedProjectDirs)
        {
            var dir = Path.Combine(backendDir, projectDir);
            SourceScanUtilities.RequireProjectDirectory(dir);

            foreach (var file in Directory.EnumerateFiles(dir, "*.cs", SearchOption.AllDirectories))
            {
                var normalized = file.Replace('\\', '/');
                if (normalized.Contains("/obj/") || normalized.Contains("/bin/") || normalized.Contains("/Migrations/"))
                    continue;
                if (excludedRelativePaths.Any(p => normalized.EndsWith(p, StringComparison.Ordinal)))
                    continue;

                yield return (normalized, File.ReadAllText(file));
            }
        }
    }

    public static string Read(string relativePath) =>
        File.ReadAllText(Path.Combine(FindBackendDirectory(), relativePath));

    public static string StatementContaining(string maskedText, int index)
    {
        var start = maskedText.LastIndexOf(';', Math.Max(0, index - 1)) + 1;
        var end = maskedText.IndexOf(';', index);
        if (end < 0) end = maskedText.Length;
        return maskedText[start..end];
    }

    public static int LineOf(string text, int index) => text[..index].Count(c => c == '\n') + 1;

    /// <summary>Every access matching <paramref name="accessPattern"/> must have AsNoTracking in
    /// the same statement (DbSet declarations and creation calls excepted).</summary>
    public static void CheckTrackedAccess(
        string masked, string normalized, Regex accessPattern, Regex dbSetDeclarationPattern,
        Regex? exemptStatementPattern, List<string> violations)
    {
        foreach (Match match in accessPattern.Matches(masked))
        {
            var lineStart = masked.LastIndexOf('\n', Math.Max(0, match.Index - 1)) + 1;
            var lineEnd = masked.IndexOf('\n', match.Index);
            if (lineEnd < 0) lineEnd = masked.Length;
            if (dbSetDeclarationPattern.IsMatch(masked[lineStart..lineEnd])) continue;

            var statement = StatementContaining(masked, match.Index);
            if (exemptStatementPattern is not null && exemptStatementPattern.IsMatch(statement)) continue;
            if (!AsNoTrackingPattern.IsMatch(statement))
            {
                violations.Add($"{normalized}:{LineOf(masked, match.Index)}");
            }
        }
    }

    private static readonly Regex AsNoTrackingPattern =
        new(@"\.AsNoTracking(WithIdentityResolution)?\s*\(", RegexOptions.Compiled);

    private static string FindBackendDirectory()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "GarageOS.sln")))
            dir = dir.Parent;
        if (dir is null)
            throw new InvalidOperationException("Could not locate GarageOS.sln from the test output directory.");
        return dir.FullName;
    }
}

/// <summary>
/// P2-WP6 / P2-WP7. Invoice sole-writer boundary. Plan (P2-WP7 Sole-Writer Confirmation):
/// "InvoiceService owns generation/void only; TotalPaid and payment-driven status
/// transitions are written solely by PaymentService's reconciliation method, never
/// independently by InvoiceService." Concretely enforced here:
///  - no file other than InvoiceMutationRepository may mutate invoices through
///    Update/Attach, Invoices-rooted ExecuteUpdate/ExecuteDelete, raw SQL
///    (UPDATE invoices SET / DELETE FROM invoices), or create invoice rows;
///  - only InvoiceMutationRepository and PaymentMutationRepository may hold a TRACKED
///    Invoices reference (the two writers of disjoint column sets);
///  - VoidedAt/VoidedBy/VoidReason are assigned ONLY in InvoiceMutationRepository;
///  - Invoice.TotalPaid is assigned ONLY in PaymentMutationRepository, and
///    InvoiceMutationRepository never names the payment-driven partial/paid statuses;
///  - InvoiceService never depends on IPaymentMutationRepository;
///  - JobStatusService's two invoice-only transitions are internal and called only by
///    InvoiceService.
/// Same masking discipline as the other suites: code patterns on fully masked text, raw SQL
/// patterns on comment-only-masked text.
/// </summary>
public class InvoiceMutationBoundaryTests
{
    private const string InvoiceRepositoryPath = "GarageOS.Infrastructure/Data/Invoices/InvoiceMutationRepository.cs";
    private const string PaymentRepositoryPath = "GarageOS.Infrastructure/Data/Payments/PaymentMutationRepository.cs";
    private const string InvoiceServicePath = "GarageOS.Application/Invoices/InvoiceService.cs";
    private const string JobStatusServicePath = "GarageOS.Application/Jobs/JobStatusService.cs";

    private static readonly Regex[] BypassPatterns =
    {
        new(@"\bInvoices\s*\.\s*Update(Range)?\s*\(", RegexOptions.Compiled),
        new(@"Set<\s*Invoice\s*>\s*\(\s*\)\s*\.\s*Update", RegexOptions.Compiled),
        new(@"\bInvoices\s*\.\s*Attach(Range)?\s*\(", RegexOptions.Compiled),
        new(@"Set<\s*Invoice\s*>\s*\(\s*\)\s*\.\s*Attach", RegexOptions.Compiled),
        // Unanchored, same rationale as EstimateMutationBoundaryTests (KI-16).
        new(@"\.\s*Update(Range)?\s*\(", RegexOptions.Compiled),
        new(@"\.\s*Attach(Range)?\s*\(", RegexOptions.Compiled),
    };

    private static readonly Regex[] RawSqlPatterns = SourceScanUtilities.RawSqlWritePatterns("invoices")
        .Append(SourceScanUtilities.RawSqlInsertPattern("invoices"))
        .ToArray();

    private static readonly Regex InvoicesRootPattern =
        new(@"\b_?(db|dbContext|context|appDbContext)\s*\.\s*Invoices\b|\bDb\s*\(\s*\)\s*\.\s*Invoices\b|\bSet<\s*Invoice\s*>\s*\(\s*\)", RegexOptions.Compiled | RegexOptions.IgnoreCase);

    private static readonly Regex ExecuteUpdateOrDeletePattern =
        new(@"\.\s*Execute(Update|Delete)Async\s*\(", RegexOptions.Compiled);

    private static readonly Regex InvoicesAddPattern =
        new(@"\bInvoices\s*\.\s*Add(Range)?(Async)?\s*\(|\bSet<\s*Invoice\s*>\s*\(\s*\)\s*\.\s*Add", RegexOptions.Compiled);

    private static readonly Regex InvoicesDbSetDeclarationPattern =
        new(@"DbSet<\s*Invoice\s*>\s*Invoices", RegexOptions.Compiled);

    private static readonly Regex VoidFieldAssignmentPattern =
        new(@"\b(VoidedAt|VoidedBy|VoidReason)\s*=(?![=>])", RegexOptions.Compiled);

    private static readonly Regex TotalPaidMemberAssignmentPattern =
        new(@"\.\s*TotalPaid\s*[+\-]?=(?![=>])", RegexOptions.Compiled);

    private static readonly Regex TotalPaidInitializerPattern =
        new(@"\bnew\s+Invoice\s*(\(\s*\))?\s*\{[^}]*\bTotalPaid\s*=(?![=>])", RegexOptions.Compiled | RegexOptions.Singleline);

    [Fact]
    public void OnlyInvoiceMutationRepository_MayMutateInvoiceRows_ViaUpdateAttachBulkOrRawSql()
    {
        var violations = new List<string>();

        foreach (var (normalized, text) in BoundaryScanFiles.All(InvoiceRepositoryPath))
        {
            var masked = SourceScanUtilities.MaskLiteralsAndComments(text);

            if (BypassPatterns.Any(p => p.IsMatch(masked)))
            {
                violations.Add($"{normalized} (mutation bypass pattern)");
            }
            if (RawSqlPatterns.Any(p => p.IsMatch(SourceScanUtilities.MaskCommentsOnly(text))))
            {
                violations.Add($"{normalized} (raw SQL write against invoices)");
            }
            foreach (var statement in masked.Split(';'))
            {
                if (InvoicesRootPattern.IsMatch(statement) && ExecuteUpdateOrDeletePattern.IsMatch(statement))
                {
                    violations.Add($"{normalized} (Invoices-rooted ExecuteUpdate/ExecuteDelete)");
                }
            }
            if (InvoicesAddPattern.IsMatch(masked))
            {
                violations.Add($"{normalized} (creates invoice rows -- only InvoiceMutationRepository may)");
            }
        }

        Assert.True(violations.Count == 0,
            "Only InvoiceMutationRepository may create or bulk/raw-mutate invoices. Violations: " + string.Join(", ", violations));
    }

    [Fact]
    public void OnlyTheTwoInvoiceWriters_MayHoldATrackedInvoicesReference()
    {
        var violations = new List<string>();

        foreach (var (normalized, text) in BoundaryScanFiles.All(InvoiceRepositoryPath, PaymentRepositoryPath))
        {
            var masked = SourceScanUtilities.MaskLiteralsAndComments(text);
            BoundaryScanFiles.CheckTrackedAccess(
                masked, normalized, InvoicesRootPattern, InvoicesDbSetDeclarationPattern, InvoicesAddPattern, violations);
        }

        Assert.True(violations.Count == 0,
            "Only InvoiceMutationRepository/PaymentMutationRepository may hold a tracked Invoices reference. "
            + "Violating location(s): " + string.Join(", ", violations));

        // Positive controls: the rule is live (it sees the real writers' access and a synthetic
        // tracked read) and ignores read-model members such as `detail.Invoices`.
        Assert.Matches(InvoicesRootPattern, SourceScanUtilities.MaskLiteralsAndComments(BoundaryScanFiles.Read(InvoiceRepositoryPath)));
        var synthetic = new List<string>();
        BoundaryScanFiles.CheckTrackedAccess(
            "var i = await db.Invoices.FirstAsync(x => x.Id == id);\nvar r = await db.Invoices.AsNoTracking().ToListAsync();\nvar l = detail.Invoices.Count;",
            "synthetic.cs", InvoicesRootPattern, InvoicesDbSetDeclarationPattern, InvoicesAddPattern, synthetic);
        Assert.Equal(new[] { "synthetic.cs:1" }, synthetic);
    }

    [Fact]
    public void VoidFields_AreAssignedOnlyByInvoiceMutationRepository()
    {
        var violations = BoundaryScanFiles.All(InvoiceRepositoryPath)
            .Where(f => VoidFieldAssignmentPattern.IsMatch(SourceScanUtilities.MaskLiteralsAndComments(f.Text)))
            .Select(f => f.Normalized)
            .ToList();

        Assert.True(violations.Count == 0,
            "VoidedAt/VoidedBy/VoidReason may only be written by InvoiceMutationRepository. Violating file(s): "
            + string.Join(", ", violations));

        // Positive control: the allowed writer really does write them (the pattern is live).
        Assert.Matches(VoidFieldAssignmentPattern, SourceScanUtilities.MaskLiteralsAndComments(BoundaryScanFiles.Read(InvoiceRepositoryPath)));
    }

    [Fact]
    public void TotalPaid_IsAssignedOnlyByPaymentMutationRepository()
    {
        var violations = new List<string>();
        foreach (var (normalized, text) in BoundaryScanFiles.All(PaymentRepositoryPath))
        {
            var masked = SourceScanUtilities.MaskLiteralsAndComments(text);
            if (TotalPaidMemberAssignmentPattern.IsMatch(masked) || TotalPaidInitializerPattern.IsMatch(masked))
            {
                violations.Add(normalized);
            }
        }

        Assert.True(violations.Count == 0,
            "Invoice.TotalPaid may only be written by PaymentMutationRepository's reconciliation. Violating file(s): "
            + string.Join(", ", violations));

        Assert.Matches(TotalPaidMemberAssignmentPattern, SourceScanUtilities.MaskLiteralsAndComments(BoundaryScanFiles.Read(PaymentRepositoryPath)));
    }

    [Fact]
    public void InvoiceMutationRepository_NeverWritesPaymentDrivenState()
    {
        var masked = SourceScanUtilities.MaskLiteralsAndComments(BoundaryScanFiles.Read(InvoiceRepositoryPath));

        Assert.DoesNotMatch(new Regex(@"\bInvoiceStatuses\s*\.\s*(Partial|Paid)\b"), masked);
        Assert.DoesNotMatch(TotalPaidMemberAssignmentPattern, masked);
        Assert.DoesNotMatch(new Regex(@"\bPaymentReconciliation\b"), masked);
        Assert.DoesNotMatch(new Regex(@"\b(Payments|PaymentIntents)\s*\.\s*Add"), masked);
    }

    [Fact]
    public void InvoiceService_NeverDependsOnThePaymentWritePath()
    {
        var masked = SourceScanUtilities.MaskLiteralsAndComments(BoundaryScanFiles.Read(InvoiceServicePath));

        Assert.DoesNotMatch(new Regex(@"\bIPaymentMutationRepository\b"), masked);
        Assert.DoesNotMatch(new Regex(@"\bPaymentReconciliation\b"), masked);
        Assert.DoesNotMatch(new Regex(@"\bTotalPaid\s*[+\-]?=(?![=>])"), masked);
    }

    [Fact]
    public void JobStatusService_InvoiceOnlyTransitions_AreInternal_AndCalledOnlyByInvoiceService()
    {
        foreach (var name in new[] { "MarkInvoicedByInvoiceGenerationAsync", "RevertToCompletedForInvoiceVoidAsync" })
        {
            var method = typeof(JobStatusService).GetMethod(name, BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);
            Assert.NotNull(method);
            Assert.True(method!.IsAssembly, $"{name} must be internal so no controller/other assembly can reach it.");

            var callers = BoundaryScanFiles.All(JobStatusServicePath)
                .Where(f => Regex.IsMatch(SourceScanUtilities.MaskLiteralsAndComments(f.Text), $@"\b{name}\s*\("))
                .Select(f => f.Normalized)
                .ToList();

            Assert.True(callers.All(c => c.EndsWith(InvoiceServicePath, StringComparison.Ordinal)),
                $"{name} may only be called from InvoiceService. Callers: {string.Join(", ", callers)}");
            Assert.Single(callers);
        }
    }
}
