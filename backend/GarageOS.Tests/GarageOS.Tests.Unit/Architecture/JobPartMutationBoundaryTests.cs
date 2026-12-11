namespace GarageOS.Tests.Unit.Architecture;

using System.Text.RegularExpressions;

/// <summary>
/// P2-WP5 -- proves no production code path other than
/// GarageOS.Infrastructure/Data/JobParts/JobPartMutationRepository.cs can mutate a JobPart
/// row via an EF-tracked update, a bulk update, Attach() plus in-memory mutation, or raw
/// SQL, AND that no other file holds a tracked (non-AsNoTracking) reference to a
/// JobPart/JobParts query at all. Mirrors EstimateMutationBoundaryTests/
/// RepairTaskMutationBoundaryTests exactly -- see EstimateMutationBoundaryTests' class doc
/// comment for the full rationale/history of the two QA-review-driven fixes already baked
/// in here from the start (unanchored Update(/Attach( bypass check; masked-text-based
/// scanning via the already-fixed SourceScanUtilities, KI-20 closed).
/// </summary>
public class JobPartMutationBoundaryTests
{
    // P2-WP7 fix: raw SQL only ever appears INSIDE a string literal, so these run against
    // SourceScanUtilities.MaskCommentsOnly (literal content kept), not the fully masked text
    // where they could never match -- see RawSqlScanRegressionTests.
    private static readonly Regex[] RawSqlPatterns = SourceScanUtilities.RawSqlWritePatterns("job_parts");

    private static readonly Regex[] BypassPatterns =
    {
        // AppDbContext.JobParts.Update(...) / UpdateRange(...)
        new(@"\bJobParts\s*\.\s*Update(Range)?\s*\(", RegexOptions.Compiled),
        // db.Set<JobPart>().Update(...)
        new(@"Set<\s*JobPart\s*>\s*\(\s*\)\s*\.\s*Update", RegexOptions.Compiled),
        // Raw/interpolated SQL bypass vector.
        // Raw-SQL write patterns moved to RawSqlPatterns above (scanned against comment-only-masked text).
        new(@"\bJobParts\s*\.\s*Attach(Range)?\s*\(", RegexOptions.Compiled),
        new(@"Set<\s*JobPart\s*>\s*\(\s*\)\s*\.\s*Attach", RegexOptions.Compiled),
        // Unanchored non-generic Update(/Attach( overloads -- see
        // RepairTaskMutationBoundaryTests/EstimateMutationBoundaryTests' identical remark.
        new(@"\.\s*Update(Range)?\s*\(", RegexOptions.Compiled),
        new(@"\.\s*Attach(Range)?\s*\(", RegexOptions.Compiled),
    };

    private static readonly Regex JobPartsOrSetJobPartRootPattern =
        new(@"\bJobParts\s*\.|\bSet<\s*JobPart\s*>\s*\(\s*\)", RegexOptions.Compiled);

    private static readonly Regex ExecuteUpdateAsyncPattern =
        new(@"\.\s*ExecuteUpdateAsync\s*\(", RegexOptions.Compiled);

    private static readonly Regex JobPartsAccessPattern =
        new(@"\bJobParts\s*\.|\bSet<\s*JobPart\s*>\s*\(\s*\)", RegexOptions.Compiled);

    private static readonly Regex DbSetDeclarationPattern =
        new(@"DbSet<\s*JobPart\s*>\s*JobParts", RegexOptions.Compiled);

    private static readonly Regex AsNoTrackingPattern =
        new(@"\.AsNoTracking(WithIdentityResolution)?\s*\(", RegexOptions.Compiled);

    private const string AllowedRelativePath =
        "GarageOS.Infrastructure/Data/JobParts/JobPartMutationRepository.cs";

    private static readonly string[] ScannedProjectDirs =
        { "GarageOS.Api", "GarageOS.Application", "GarageOS.Domain", "GarageOS.Infrastructure" };

    [Fact]
    public void OnlyJobPartMutationRepository_MayMutateJobPartsRows()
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
                if (JobPartsOrSetJobPartRootPattern.IsMatch(statement)
                    && ExecuteUpdateAsyncPattern.IsMatch(statement))
                {
                    violations.Add($"{normalized} (JobParts-rooted ExecuteUpdateAsync bulk update)");
                }
            }
        }

        Assert.True(violations.Count == 0,
            "Only JobPartMutationRepository may mutate JobParts rows. Violating file(s): "
            + string.Join(", ", violations));
    }

    [Fact]
    public void OnlyJobPartMutationRepository_MayHoldATrackedJobPartsReference()
    {
        var backendDir = FindBackendDirectory();
        var violations = new List<string>();

        foreach (var (normalized, text) in SourceScanUtilities.RequireSaneScan(ScanFiles(backendDir).ToList(), backendDir, AllowedRelativePath))
        {
            var masked = SourceScanUtilities.MaskLiteralsAndComments(text);

            foreach (Match match in JobPartsAccessPattern.Matches(masked))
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
            "Only JobPartMutationRepository may hold a tracked (non-AsNoTracking) "
            + "reference to a JobParts query. Violating location(s): "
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
