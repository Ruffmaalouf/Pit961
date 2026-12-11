namespace GarageOS.Tests.Unit.Architecture;

using System.Text.RegularExpressions;

/// <summary>
/// P2-WP5 -- proves no production code path other than
/// GarageOS.Infrastructure/Data/RepairTasks/RepairTaskMutationRepository.cs can mutate a
/// RepairTask row via an EF-tracked update, a bulk update, Attach() plus in-memory mutation,
/// or raw SQL, AND that no other file holds a tracked (non-AsNoTracking) reference to a
/// RepairTask/RepairTasks query at all. Mirrors EstimateMutationBoundaryTests exactly,
/// including its two QA-review-driven fixes (the unanchored Update(/Attach( bypass check,
/// and scanning SourceScanUtilities.MaskLiteralsAndComments's output rather than raw text so
/// a ';' or "RepairTasks." inside a string literal/comment can never be mistaken for real
/// code) -- see that file's class doc comment for the full rationale/history of each fix.
/// This file is built directly against the already-fixed SourceScanUtilities masker
/// (KI-20 closed), so both fixes are already in place from the start here.
/// </summary>
public class RepairTaskMutationBoundaryTests
{
    // P2-WP7 fix: raw SQL only ever appears INSIDE a string literal, so these run against
    // SourceScanUtilities.MaskCommentsOnly (literal content kept), not the fully masked text
    // where they could never match -- see RawSqlScanRegressionTests.
    private static readonly Regex[] RawSqlPatterns = SourceScanUtilities.RawSqlWritePatterns("repair_tasks");

    private static readonly Regex[] BypassPatterns =
    {
        // AppDbContext.RepairTasks.Update(...) / UpdateRange(...)
        new(@"\bRepairTasks\s*\.\s*Update(Range)?\s*\(", RegexOptions.Compiled),
        // db.Set<RepairTask>().Update(...)
        new(@"Set<\s*RepairTask\s*>\s*\(\s*\)\s*\.\s*Update", RegexOptions.Compiled),
        // Raw/interpolated SQL bypass vector.
        // Raw-SQL write patterns moved to RawSqlPatterns above (scanned against comment-only-masked text).
        // Attach() puts an entity into the Unchanged tracked state; EF's snapshot change
        // detection then marks any subsequently-set property Modified WITHOUT any call
        // ever containing the text "Update(".
        new(@"\bRepairTasks\s*\.\s*Attach(Range)?\s*\(", RegexOptions.Compiled),
        new(@"Set<\s*RepairTask\s*>\s*\(\s*\)\s*\.\s*Attach", RegexOptions.Compiled),
        // DbContext's non-generic Update(entity)/Attach(entity)/UpdateRange(entities)/
        // AttachRange(entities) overloads operate on whatever object is passed in -- no
        // "RepairTasks."/"Set<RepairTask>()" text is required to trigger them. Unanchored,
        // matching regardless of the receiver's variable name (EstimateMutationBoundaryTests'
        // KI-16 fix) -- zero false-positive risk, since this codebase has no legitimate
        // .Update(/.Attach( call anywhere (every write path re-fetches a tracked instance
        // and sets properties directly instead).
        new(@"\.\s*Update(Range)?\s*\(", RegexOptions.Compiled),
        new(@"\.\s*Attach(Range)?\s*\(", RegexOptions.Compiled),
    };

    private static readonly Regex RepairTasksOrSetRepairTaskRootPattern =
        new(@"\bRepairTasks\s*\.|\bSet<\s*RepairTask\s*>\s*\(\s*\)", RegexOptions.Compiled);

    private static readonly Regex ExecuteUpdateAsyncPattern =
        new(@"\.\s*ExecuteUpdateAsync\s*\(", RegexOptions.Compiled);

    private static readonly Regex RepairTasksAccessPattern =
        new(@"\bRepairTasks\s*\.|\bSet<\s*RepairTask\s*>\s*\(\s*\)", RegexOptions.Compiled);

    private static readonly Regex DbSetDeclarationPattern =
        new(@"DbSet<\s*RepairTask\s*>\s*RepairTasks", RegexOptions.Compiled);

    private static readonly Regex AsNoTrackingPattern =
        new(@"\.AsNoTracking(WithIdentityResolution)?\s*\(", RegexOptions.Compiled);

    private const string AllowedRelativePath =
        "GarageOS.Infrastructure/Data/RepairTasks/RepairTaskMutationRepository.cs";

    private static readonly string[] ScannedProjectDirs =
        { "GarageOS.Api", "GarageOS.Application", "GarageOS.Domain", "GarageOS.Infrastructure" };

    [Fact]
    public void OnlyRepairTaskMutationRepository_MayMutateRepairTasksRows()
    {
        var backendDir = FindBackendDirectory();
        var violations = new List<string>();

        foreach (var (normalized, text) in SourceScanUtilities.RequireSaneScan(ScanFiles(backendDir).ToList(), backendDir, AllowedRelativePath))
        {
            var masked = SourceScanUtilities.MaskLiteralsAndComments(text);

            if (BypassPatterns.Any(p => p.IsMatch(masked))
                || RawSqlPatterns.Any(p => p.IsMatch(SourceScanUtilities.MaskCommentsOnly(text))))
            {
                violations.Add($"{normalized} (mutation bypass pattern)");
            }

            foreach (var statement in masked.Split(';'))
            {
                if (RepairTasksOrSetRepairTaskRootPattern.IsMatch(statement)
                    && ExecuteUpdateAsyncPattern.IsMatch(statement))
                {
                    violations.Add($"{normalized} (RepairTasks-rooted ExecuteUpdateAsync bulk update)");
                }
            }
        }

        Assert.True(violations.Count == 0,
            "Only RepairTaskMutationRepository may mutate RepairTasks rows. Violating file(s): "
            + string.Join(", ", violations));
    }

    [Fact]
    public void OnlyRepairTaskMutationRepository_MayHoldATrackedRepairTasksReference()
    {
        var backendDir = FindBackendDirectory();
        var violations = new List<string>();

        foreach (var (normalized, text) in SourceScanUtilities.RequireSaneScan(ScanFiles(backendDir).ToList(), backendDir, AllowedRelativePath))
        {
            var masked = SourceScanUtilities.MaskLiteralsAndComments(text);

            foreach (Match match in RepairTasksAccessPattern.Matches(masked))
            {
                var lineStart = masked.LastIndexOf('\n', Math.Max(0, match.Index - 1)) + 1;
                var lineEnd = masked.IndexOf('\n', match.Index);
                if (lineEnd < 0) lineEnd = masked.Length;
                var line = masked[lineStart..lineEnd];
                if (DbSetDeclarationPattern.IsMatch(line)) continue;

                var statement = StatementContaining(masked, match.Index);
                if (!AsNoTrackingPattern.IsMatch(statement))
                {
                    violations.Add($"{normalized}:{CountLines(masked, match.Index)}");
                }
            }
        }

        Assert.True(violations.Count == 0,
            "Only RepairTaskMutationRepository may hold a tracked (non-AsNoTracking) "
            + "reference to a RepairTasks query. Violating location(s): "
            + string.Join(", ", violations));
    }

    private static IEnumerable<(string Normalized, string Text)> ScanFiles(string backendDir)
    {
        foreach (var projectDir in ScannedProjectDirs)
        {
            var dir = Path.Combine(backendDir, projectDir);
            SourceScanUtilities.RequireProjectDirectory(dir);

            foreach (var file in Directory.EnumerateFiles(dir, "*.cs", SearchOption.AllDirectories))
            {
                var normalized = file.Replace('\\', '/');
                if (normalized.Contains("/obj/") || normalized.Contains("/bin/")
                    || normalized.Contains("/Migrations/"))
                    continue;
                if (normalized.EndsWith(AllowedRelativePath, StringComparison.Ordinal))
                    continue;

                yield return (normalized, File.ReadAllText(file));
            }
        }
    }

    private static string StatementContaining(string maskedText, int index)
    {
        var start = maskedText.LastIndexOf(';', Math.Max(0, index - 1)) + 1;
        var end = maskedText.IndexOf(';', index);
        if (end < 0) end = maskedText.Length;
        return maskedText[start..end];
    }

    private static int CountLines(string text, int index) =>
        text[..index].Count(c => c == '\n') + 1;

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
