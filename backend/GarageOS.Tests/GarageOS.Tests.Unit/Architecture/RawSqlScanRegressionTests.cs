namespace GarageOS.Tests.Unit.Architecture;

using System.Reflection;
using System.Text.RegularExpressions;

/// <summary>
/// P2-WP7 fix regression suite. Before this fix every boundary test ran its raw-SQL bypass
/// patterns (<c>UPDATE customers SET</c>, <c>INSERT INTO garages</c>, ...) against
/// SourceScanUtilities.MaskLiteralsAndComments' output -- which blanks string-literal
/// CONTENT, the only place raw SQL can ever appear -- so those patterns could never match
/// (proven by the first test below). The fix runs raw-SQL patterns against
/// MaskCommentsOnly (literal content kept, comments still blanked) and adds DELETE FROM.
/// These tests prove, for EVERY boundary suite's real pattern set (read by reflection, so a
/// suite cannot silently drop back to the dead configuration), that:
///  - a real ExecuteSqlRaw/FromSql/SqlQuery bypass against each guarded table IS caught;
///  - the same SQL inside a comment is NOT caught (no false positive);
///  - the legitimate garage_sequences allocation SQL in JobMutationRepository and
///    InvoiceMutationRepository is NOT caught by any suite.
/// </summary>
public class RawSqlScanRegressionTests
{
    private static readonly Regex CustomersRawUpdate =
        new(@"UPDATE\s+customers\s+SET", RegexOptions.Compiled | RegexOptions.IgnoreCase);

    /// <summary>(Boundary suite type, guarded tables, also guards INSERT INTO?)</summary>
    public static IEnumerable<object[]> Suites() =>
    [
        [typeof(CustomerMutationBoundaryTests), new[] { "customers" }, false],
        [typeof(VehicleMutationBoundaryTests), new[] { "vehicles" }, false],
        [typeof(EstimateMutationBoundaryTests), new[] { "estimates" }, false],
        [typeof(JobMutationBoundaryTests), new[] { "jobs", "job_history" }, false],
        [typeof(RepairTaskMutationBoundaryTests), new[] { "repair_tasks" }, false],
        [typeof(JobPartMutationBoundaryTests), new[] { "job_parts" }, false],
        [typeof(InvoiceMutationBoundaryTests), new[] { "invoices" }, true],
        [typeof(PaymentMutationBoundaryTests), new[] { "payments", "payment_intents" }, true],
    ];

    private static Regex[] RawSqlPatternsOf(Type suite) =>
        (Regex[])suite.GetField("RawSqlPatterns", BindingFlags.NonPublic | BindingFlags.Static)!.GetValue(null)!;

    private static bool Caught(Regex[] patterns, string source) =>
        patterns.Any(p => p.IsMatch(SourceScanUtilities.MaskCommentsOnly(source)));

    [Fact]
    public void Proof_FullMask_BlanksSqlInsideStringLiterals_SoRawSqlPatternsCanNeverMatch()
    {
        const string source =
            "class C { async Task M(AppDbContext db) {\n" +
            "    await db.Database.ExecuteSqlRawAsync(\"UPDATE customers SET first_name = 'x'\");\n" +
            "} }";

        Assert.Matches(CustomersRawUpdate, source); // the raw text DOES contain the bypass
        var masked = SourceScanUtilities.MaskLiteralsAndComments(source);
        Assert.DoesNotMatch(CustomersRawUpdate, masked); // ...the fully masked text never does
        Assert.Matches(CustomersRawUpdate, SourceScanUtilities.MaskCommentsOnly(source)); // the fix
    }

    [Theory]
    [MemberData(nameof(Suites))]
    public void EverySuite_CatchesRawSqlUpdateAndDelete_InEveryLiteralShape(Type suite, string[] tables, bool guardsInsert)
    {
        var patterns = RawSqlPatternsOf(suite);

        foreach (var t in tables)
        {
            var shapes = new List<string>
            {
                $"await db.Database.ExecuteSqlRawAsync(\"UPDATE {t} SET status = 'x' WHERE id = @p0\", id);",
                $"await db.Database.ExecuteSqlAsync($\"update {t} set status = {{s}} where id = {{id}}\");",
                $"await db.Database.ExecuteSqlRawAsync(@\"UPDATE \"\"{t}\"\" AS x SET status = 'x'\");",
                $"await db.Database.ExecuteSqlAsync($\"\"\"\n    UPDATE {t}\n    SET status = 'x'\n    \"\"\");",
                $"await db.Database.ExecuteSqlRawAsync(\"DELETE FROM {t} WHERE id = @p0\", id);",
                $"await db.Database.ExecuteSqlAsync($\"\"\"\n    delete from {t} where id = {{id}}\n    \"\"\");",
            };
            if (guardsInsert)
            {
                shapes.Add($"await db.Database.ExecuteSqlRawAsync(\"INSERT INTO {t} (id) VALUES (@p0)\", id);");
            }

            foreach (var shape in shapes)
            {
                Assert.True(Caught(patterns, shape), $"{suite.Name} failed to catch: {shape}");
                // ...and the old, fully masked scan really could not see it.
                Assert.False(patterns.Any(p => p.IsMatch(SourceScanUtilities.MaskLiteralsAndComments(shape))),
                    $"Expected the literal content to be invisible to the fully masked scan: {shape}");
            }
        }
    }

    /// <summary>Fix round (Security L): schema-qualified / quoted identifiers, MERGE INTO and
    /// TRUNCATE are caught by every suite for every guarded table.</summary>
    [Theory]
    [MemberData(nameof(Suites))]
    public void EverySuite_CatchesSchemaQualifiedQuotedMergeAndTruncate(Type suite, string[] tables, bool guardsInsert)
    {
        var patterns = RawSqlPatternsOf(suite);

        foreach (var t in tables)
        {
            var shapes = new List<string>
            {
                $"await db.Database.ExecuteSqlRawAsync(\"UPDATE public.{t} SET status = 'x'\");",
                $"await db.Database.ExecuteSqlRawAsync(\"UPDATE \\\"public\\\".\\\"{t}\\\" SET status = 'x'\");",
                $"await db.Database.ExecuteSqlRawAsync(\"UPDATE public . {t} AS x SET status = 'x'\");",
                $"await db.Database.ExecuteSqlRawAsync(@\"UPDATE \"\"public\"\".\"\"{t}\"\" SET status = 'x'\");",
                $"await db.Database.ExecuteSqlRawAsync(\"DELETE FROM ONLY public.{t} WHERE id = @p0\", id);",
                $"await db.Database.ExecuteSqlAsync($\"\"\"\n    delete from \"public\".\"{t}\" where id = {{id}}\n    \"\"\");",
                $"await db.Database.ExecuteSqlRawAsync(\"MERGE INTO {t} AS d USING src s ON d.id = s.id WHEN MATCHED THEN DELETE\");",
                $"await db.Database.ExecuteSqlRawAsync(\"merge into public.{t} d using src s on true when matched then do nothing\");",
                $"await db.Database.ExecuteSqlRawAsync(\"TRUNCATE {t}\");",
                $"await db.Database.ExecuteSqlRawAsync(\"TRUNCATE TABLE ONLY public.{t} CASCADE\");",
                $"await db.Database.ExecuteSqlRawAsync(\"truncate table customers_archive, \\\"{t}\\\" restart identity\");",
            };
            if (guardsInsert)
            {
                shapes.Add($"await db.Database.ExecuteSqlRawAsync(\"INSERT INTO public.{t} (id) VALUES (@p0)\", id);");
                shapes.Add($"await db.Database.ExecuteSqlRawAsync(@\"INSERT INTO \"\"public\"\".\"\"{t}\"\" (id) VALUES (1)\");");
            }

            foreach (var shape in shapes)
            {
                Assert.True(Caught(patterns, shape), $"{suite.Name} failed to catch: {shape}");
            }
        }
    }

    [Theory]
    [MemberData(nameof(Suites))]
    public void EverySuite_DoesNotFlagSimilarlyNamedTablesOrOtherSchemas(Type suite, string[] tables, bool guardsInsert)
    {
        var patterns = RawSqlPatternsOf(suite);
        _ = guardsInsert;

        foreach (var t in tables)
        {
            foreach (var shape in new[]
            {
                $"await db.Database.ExecuteSqlRawAsync(\"UPDATE public.{t}_archive SET x = 1\");",
                $"await db.Database.ExecuteSqlRawAsync(\"TRUNCATE {t}_archive\");",
                $"await db.Database.ExecuteSqlRawAsync(\"MERGE INTO {t}_staging d USING s ON true WHEN MATCHED THEN DO NOTHING\");",
                $"// MERGE INTO {t} ... and TRUNCATE public.{t}\n",
            })
            {
                Assert.False(Caught(patterns, shape), $"{suite.Name} false-positived on: {shape}");
            }
        }
    }

    [Fact]
    public void GarageInsertSuite_CatchesSchemaQualifiedInsert()
    {
        var patterns = RawSqlPatternsOf(typeof(GarageInsertBoundaryTests));

        Assert.True(Caught(patterns, "await db.Database.ExecuteSqlRawAsync(\"INSERT INTO public.garages (id) VALUES (@p0)\", id);"));
        Assert.True(Caught(patterns, "await db.Database.ExecuteSqlRawAsync(@\"insert into \"\"public\"\".\"\"garages\"\" (id) values (1)\");"));
        Assert.False(Caught(patterns, "await db.Database.ExecuteSqlRawAsync(\"INSERT INTO public.garages_archive (id) VALUES (1)\");"));
    }

    [Theory]
    [MemberData(nameof(Suites))]
    public void EverySuite_IgnoresRawSqlThatOnlyAppearsInComments(Type suite, string[] tables, bool guardsInsert)
    {
        var patterns = RawSqlPatternsOf(suite);
        _ = guardsInsert;

        foreach (var t in tables)
        {
            var source =
                $"// we never run: UPDATE {t} SET status = 'x'\n" +
                $"/* nor DELETE FROM {t} WHERE 1 = 1, nor INSERT INTO {t} (id) VALUES (1) */\n" +
                "var url = \"https://example.test/not-a-comment\"; // trailing comment\n";
            Assert.False(Caught(patterns, source), $"{suite.Name} false-positived on SQL inside comments.");
        }
    }

    [Fact]
    public void GarageInsertSuite_CatchesRawInsertIntoGarages_ButNotComments()
    {
        var patterns = RawSqlPatternsOf(typeof(GarageInsertBoundaryTests));

        Assert.True(Caught(patterns, "await db.Database.ExecuteSqlRawAsync(\"INSERT INTO garages (id) VALUES (@p0)\", id);"));
        Assert.True(Caught(patterns, "await db.Database.ExecuteSqlAsync($\"\"\"\n insert into \"garages\" (id) values ({id})\n \"\"\");"));
        Assert.False(Caught(patterns, "// INSERT INTO garages (id) VALUES (1)\n"));
        Assert.False(Caught(patterns, "await db.Database.ExecuteSqlRawAsync(\"INSERT INTO garages_archive (id) VALUES (1)\");"));
    }

    [Theory]
    [InlineData("GarageOS.Infrastructure/Data/Jobs/JobMutationRepository.cs")]
    [InlineData("GarageOS.Infrastructure/Data/Invoices/InvoiceMutationRepository.cs")]
    public void LegitimateSequenceAllocationSql_IsNotFlaggedByAnySuite(string relativePath)
    {
        var text = BoundaryScanFiles.Read(relativePath);
        Assert.Contains("UPDATE garage_sequences", text); // the real allocation SQL is present...

        var all = Suites().Select(s => (Type)s[0]).Append(typeof(GarageInsertBoundaryTests));
        foreach (var suite in all)
        {
            Assert.False(Caught(RawSqlPatternsOf(suite), text), $"{suite.Name} false-positived on {relativePath}.");
        }
    }

    [Fact]
    public void MaskCommentsOnly_KeepsLiteralContent_BlanksComments_PreservesLength()
    {
        const string source =
            "var a = \"keep // this\"; // drop this\n" +
            "var b = @\"keep \"\"q\"\"\"; /* drop\n that */ var c = 'x';\n" +
            "var d = $\"keep {x} too\";";

        var masked = SourceScanUtilities.MaskCommentsOnly(source);

        Assert.Equal(source.Length, masked.Length);
        Assert.Contains("\"keep // this\"", masked);
        Assert.Contains("@\"keep \"\"q\"\"\"", masked);
        Assert.Contains("'x'", masked);
        Assert.Contains("$\"keep {x} too\"", masked);
        Assert.DoesNotContain("drop", masked);
        Assert.Equal(source.Count(ch => ch == '\n'), masked.Count(ch => ch == '\n'));
    }
}
