namespace GarageOS.Tests.Unit.Architecture;

/// <summary>
/// Fix round (Security L, source-scan hardening). Two write vectors the per-entity boundary
/// suites could not see, now guarded across ALL production code:
///  - writing EF change-tracker state directly (<c>Entry(x).State =</c>,
///    <c>Entry(x).Property(p).CurrentValue =</c>, <c>.IsModified =</c>) -- allowed only in
///    <see cref="EntryStateAllowList"/>;
///  - EF bulk writes (<c>ExecuteUpdate[Async]</c> / <c>ExecuteDelete[Async]</c>) -- allowed only
///    in <see cref="BulkWriteAllowList"/>.
/// Each allow-list holds exactly the files that use the construct today; a new use is a
/// deliberate, reviewed addition here. Positive controls prove each rule really fires.
/// </summary>
public class TrackerStateAndBulkWriteBoundaryTests
{
    /// <summary>PaymentMutationRepository detaches a losing insert after a unique-index race
    /// (<c>Entry(entity).State = EntityState.Detached</c>) so the next read returns the winner.</summary>
    private static readonly string[] EntryStateAllowList =
    [
        "GarageOS.Infrastructure/Data/Payments/PaymentMutationRepository.cs",
    ];

    /// <summary>RefreshTokenRepository revokes a token family with one atomic ExecuteUpdateAsync.</summary>
    private static readonly string[] BulkWriteAllowList =
    [
        "GarageOS.Infrastructure/Data/Auth/RefreshTokenRepository.cs",
    ];

    [Fact]
    public void OnlyAllowListedFiles_WriteChangeTrackerState()
    {
        var violations = BoundaryScanFiles.All(EntryStateAllowList)
            .Where(f => SourceScanUtilities.WritesChangeTrackerState(SourceScanUtilities.MaskLiteralsAndComments(f.Text)))
            .Select(f => f.Normalized)
            .ToList();

        Assert.True(violations.Count == 0,
            "Change-tracker state (Entry(..).State / CurrentValue / IsModified) is written outside the allow-list:\n"
            + string.Join("\n", violations));
    }

    [Fact]
    public void OnlyAllowListedFiles_UseExecuteUpdateOrExecuteDelete()
    {
        var violations = new List<string>();
        foreach (var (normalized, text) in BoundaryScanFiles.All(BulkWriteAllowList))
        {
            var masked = SourceScanUtilities.MaskLiteralsAndComments(text);
            foreach (System.Text.RegularExpressions.Match m in SourceScanUtilities.BulkWritePattern.Matches(masked))
            {
                violations.Add($"{normalized}:{BoundaryScanFiles.LineOf(masked, m.Index)}");
            }
        }

        Assert.True(violations.Count == 0,
            "ExecuteUpdate/ExecuteDelete used outside the allow-list:\n" + string.Join("\n", violations));
    }

    [Fact]
    public void AllowListedFiles_StillUseTheirConstruct_SoTheListCannotGoStale()
    {
        foreach (var path in EntryStateAllowList)
        {
            Assert.True(SourceScanUtilities.WritesChangeTrackerState(
                SourceScanUtilities.MaskLiteralsAndComments(BoundaryScanFiles.Read(path))), path);
        }
        foreach (var path in BulkWriteAllowList)
        {
            Assert.Matches(SourceScanUtilities.BulkWritePattern,
                SourceScanUtilities.MaskLiteralsAndComments(BoundaryScanFiles.Read(path)));
        }
    }

    // ---- positive / negative controls -------------------------------------------------

    [Theory]
    [InlineData("db.Entry(job).State = EntityState.Modified;")]
    [InlineData("db.Entry<Job>(job).State=EntityState.Modified;")]
    [InlineData("db.Entry(job).Property(j => j.Status).CurrentValue = \"closed\";")]
    [InlineData("db.Entry(job).Property(nameof(Job.Status)).IsModified = true;")]
    [InlineData("var entry = db.Entry(invoice);\nentry.Property(i => i.Total).CurrentValue = 0m;")]
    [InlineData("var e = context.Entry(x);\n e.State = EntityState.Added;")]
    public void EntryStateRule_CatchesEveryWriteShape(string code)
    {
        var masked = SourceScanUtilities.MaskLiteralsAndComments("class C { void M() { " + code + " } }");
        Assert.True(SourceScanUtilities.WritesChangeTrackerState(masked), code);
    }

    [Theory]
    [InlineData("if (db.Entry(job).State == EntityState.Detached) { }")]          // comparison, not a write
    [InlineData("var tracked = db.Entry(job).State;")]                              // read
    [InlineData("// db.Entry(job).State = EntityState.Modified;")]                  // comment
    [InlineData("var s = \"db.Entry(job).State = EntityState.Modified\";")]          // string literal
    [InlineData("order.State = OrderState.Open;")]                                  // a State property, no Entry( call
    public void EntryStateRule_HasNoFalsePositives(string code)
    {
        var masked = SourceScanUtilities.MaskLiteralsAndComments("class C { void M() { " + code + " } }");
        Assert.False(SourceScanUtilities.WritesChangeTrackerState(masked), code);
    }

    [Theory]
    [InlineData("await db.Jobs.Where(j => j.Id == id).ExecuteUpdateAsync(s => s.SetProperty(j => j.Status, \"x\"));", true)]
    [InlineData("db.Invoices.Where(i => i.Total == 0).ExecuteDelete();", true)]
    [InlineData("await db.Payments . ExecuteDeleteAsync(ct);", true)]
    [InlineData("// await db.Jobs.ExecuteUpdateAsync(...)", false)]
    [InlineData("var note = \"ExecuteDeleteAsync(\";", false)]
    [InlineData("await db.Database.ExecuteSqlAsync($\"SELECT 1\");", false)]
    public void BulkWriteRule_Controls(string code, bool expected)
    {
        var masked = SourceScanUtilities.MaskLiteralsAndComments("class C { async Task M() { " + code + " } }");
        Assert.Equal(expected, SourceScanUtilities.BulkWritePattern.IsMatch(masked));
    }
}
