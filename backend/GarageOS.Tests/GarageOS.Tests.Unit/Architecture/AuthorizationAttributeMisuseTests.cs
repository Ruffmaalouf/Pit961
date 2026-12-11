namespace GarageOS.Tests.Unit.Architecture;

using System.Text.RegularExpressions;

/// <summary>
/// WP-5 brief §3/§9 test 22 (Technical Architect required change). "DiscountLimit" and
/// "EstimateApprovalThreshold" are resource-based policies that must only ever be invoked
/// explicitly via IBusinessRuleAuthorizer -- see DiscountLimitRequirement.cs's and
/// EstimateApprovalThresholdRequirement.cs's doc comments for why a bare
/// [Authorize(Policy = "...")] attribute would silently break each policy in a different,
/// dangerous way (fail-closed for DiscountLimit; a misleading 403 instead of a reroute for
/// EstimateApprovalThreshold). No allow-listed exception -- there is no file where
/// attaching either policy this way is ever correct.
///
/// QA Automation review (post-implementation) found that an earlier version of this test
/// -- a block-list matching the two literal policy-name strings -- is bypassed by a level
/// of indirection (e.g. a named constant: `[Authorize(Policy = SomePolicyNames.DiscountLimit)]`),
/// since the literal text "DiscountLimit" never appears inside the attribute itself. Fixed
/// by inverting the design to an ALLOW-list: every [Authorize(Policy = ...)] attribute in
/// GarageOS.Api must reference one of the two known-safe, already-reviewed WP-4 literal
/// policy names ("GarageTenant", "PlatformAdminOnly"); anything else -- a different
/// literal, a non-literal expression, a constant reference -- is flagged for manual
/// review. This closes the constant-indirection gap without needing semantic/Roslyn
/// analysis, because it no longer matters what a non-literal expression's value resolves
/// to -- only whether the attribute uses one of the two pre-approved literals at all.
///
/// QA Automation round-2 review then found that the real-attribute-usage guard used at
/// that point -- "the match's own line, trimmed, must start with [Authorize" -- is
/// bypassed by C#'s legal attribute-stacking syntax, e.g.
/// `[HttpPost("approve"), Authorize(Policy = "EstimateApprovalThreshold")]`, where
/// Authorize is a real, live attribute application but is not the first attribute on its
/// line/bracket -- confirmed by execution to produce zero violations. Fixed by dropping
/// the line-start heuristic entirely and instead searching for the pattern in the output
/// of SourceScanUtilities.MaskLiteralsAndComments rather than the raw file text: that
/// helper blanks the CONTENT of every string literal and comment (preserving length/line
/// breaks), so an "Authorize(Policy = ...)" that exists only inside a `//` comment or a
/// string literal (e.g. GlobalExceptionHandler.cs's log message spelling out the expected
/// attribute for a human reader) simply is not present in the masked text at all and can
/// no longer produce a match -- while a real attribute application, wherever it sits
/// inside its `[...]` bracket, is untouched by masking and still matches. This is a more
/// accurate (lexical-position-based) real-usage test than the old line-start heuristic,
/// not merely a patch for the one reported stacking shape.
/// </summary>
public class AuthorizationAttributeMisuseTests
{
    // Matches the START of an authorization attribute/option application in MASKED text:
    //   [Authorize(...)], [Authorize(Policy = "x")], [HttpPost, Authorize("x")] (stacked),
    //   new AuthorizeAttribute("x"). The lookbehind ([ or , before the name, or "new ") keeps
    //   ordinary method declarations/calls that merely contain the word out of scope. Matching on
    //   the masked text is what separates a real application from the same words in a comment or
    //   string literal (see the class doc comment).
    private static readonly Regex AuthorizeApplicationPattern =
        new(@"(?:(?<=[\[,]\s*)|(?<=\bnew\s+))Authorize(?:Attribute)?\s*\(", RegexOptions.Compiled);

    // The minimal-API form: endpoint.RequireAuthorization(...).
    private static readonly Regex RequireAuthorizationCallPattern =
        new(@"\.\s*RequireAuthorization\s*\(", RegexOptions.Compiled);

    private static readonly Regex NamedArgumentPattern =
        new(@"^\s*(?<name>[A-Za-z_]\w*)\s*=(?!=)\s*(?<value>.*)$", RegexOptions.Compiled | RegexOptions.Singleline);

    private static readonly HashSet<string> AllowedLiteralPolicyNames =
        new(StringComparer.Ordinal) { "\"GarageTenant\"", "\"PlatformAdminOnly\"" };

    /// <summary>A scan of the real API project must see at least this many policy-bearing
    /// applications (8 controllers + AuthController.Me today); fewer means the scan is not really
    /// looking at the code.</summary>
    private const int MinimumPolicyApplicationsInApi = 8;

    [Fact]
    public void EveryAuthorizePolicyAttributeUsesOnlyAnAlreadyApprovedLiteralPolicyName()
    {
        var backendDir = FindBackendDirectory();
        var dir = Path.Combine(backendDir, "GarageOS.Api");
        SourceScanUtilities.RequireProjectDirectory(dir);

        var violations = new List<string>();
        var filesVisited = 0;
        var policyApplications = 0;

        foreach (var file in Directory.EnumerateFiles(dir, "*.cs", SearchOption.AllDirectories))
        {
            var normalized = file.Replace('\\', '/');
            if (normalized.Contains("/obj/") || normalized.Contains("/bin/"))
                continue;

            filesVisited++;
            var result = Analyze(File.ReadAllText(file));
            policyApplications += result.PolicyApplications;
            violations.AddRange(result.Violations.Select(v => $"{normalized}:{v}"));
        }

        Assert.True(filesVisited >= 15, $"Only {filesVisited} file(s) were scanned in GarageOS.Api; the scan proves nothing.");
        Assert.True(policyApplications >= MinimumPolicyApplicationsInApi,
            $"Only {policyApplications} policy-bearing authorization application(s) were found in GarageOS.Api " +
            $"(expected at least {MinimumPolicyApplicationsInApi}); the scan is not seeing the real attributes.");
        Assert.True(violations.Count == 0,
            "Every authorization policy reference in GarageOS.Api -- [Authorize(\"X\")], "
            + "[Authorize(Policy = \"X\")] in any argument position, new AuthorizeAttribute(...), and "
            + ".RequireAuthorization(...) -- must use one of the two already-approved WP-4 literal policy "
            + "names (\"GarageTenant\", \"PlatformAdminOnly\") directly. \"DiscountLimit\"/"
            + "\"EstimateApprovalThreshold\" must only be invoked via IBusinessRuleAuthorizer, never "
            + "attached to a controller action or endpoint, however indirectly referenced or stacked. "
            + "Violating usage(s): " + string.Join(", ", violations));
    }

    // ---- The analyzer itself, proven against synthetic source -------------------------------

    [Theory]
    [InlineData("[Authorize(Policy = \"GarageTenant\")]")]
    [InlineData("[Authorize(Policy = \"PlatformAdminOnly\")]")]
    [InlineData("[Authorize(\"GarageTenant\")]")]
    [InlineData("[Authorize(Roles = \"owner\", Policy = \"GarageTenant\")]")]
    [InlineData("[Authorize]")]
    [InlineData("[Authorize(Roles = \"owner\")]")]
    [InlineData("[HttpPost(\"a\"), Authorize(Policy = \"GarageTenant\")]")]
    [InlineData("app.MapGet(\"/x\", () => 1).RequireAuthorization();")]
    [InlineData("app.MapGet(\"/x\", () => 1).RequireAuthorization(\"GarageTenant\");")]
    [InlineData("// [Authorize(Policy = \"DiscountLimit\")]")]
    [InlineData("var s = \"[Authorize(\\\"DiscountLimit\\\")]\";")]
    [InlineData("/* app.MapGet().RequireAuthorization(\"DiscountLimit\") */")]
    public void Analyzer_AcceptsApprovedOrIrrelevantUsages(string source)
    {
        Assert.Empty(Analyze(source).Violations);
    }

    [Theory]
    [InlineData("[Authorize(Policy = \"DiscountLimit\")]")]
    [InlineData("[Authorize(\"DiscountLimit\")]")]                                      // positional form
    [InlineData("[Authorize(\"EstimateApprovalThreshold\")]")]
    [InlineData("[Authorize(Roles = \"owner\", Policy = \"DiscountLimit\")]")]           // Policy not the first argument
    [InlineData("[Authorize(AuthenticationSchemes = \"Bearer\", Policy = SomeNames.X)]")]
    [InlineData("[Authorize(Policy = SomePolicyNames.DiscountLimit)]")]                  // constant indirection
    [InlineData("[HttpPost(\"approve\"), Authorize(\"DiscountLimit\")]")]                  // stacked + positional
    [InlineData("[Authorize(Policy=\"GarageTenant\"+\"X\")]")]                           // computed value
    [InlineData("var a = new AuthorizeAttribute(\"DiscountLimit\");")]
    [InlineData("app.MapPost(\"/x\", h).RequireAuthorization(\"DiscountLimit\");")]
    [InlineData("app.MapPost(\"/x\", h).RequireAuthorization(\"GarageTenant\", \"EstimateApprovalThreshold\");")]
    [InlineData("app.MapPost(\"/x\", h).RequireAuthorization(PolicyNames.Discount);")]
    [InlineData("app.MapPost(\"/x\", h).RequireAuthorization(p => p.RequireRole(\"owner\"));")] // cannot be verified, so flagged
    public void Analyzer_FlagsUnapprovedPolicyUsages(string source)
    {
        Assert.NotEmpty(Analyze(source).Violations);
    }

    [Fact]
    public void Analyzer_CountsPolicyBearingApplications()
    {
        const string source = "[Authorize(Policy = \"GarageTenant\")] class A {} [Authorize(\"GarageTenant\")] class B {} [Authorize] class C {}";

        Assert.Equal(2, Analyze(source).PolicyApplications);
    }

    private static (int PolicyApplications, List<string> Violations) Analyze(string text)
    {
        var masked = SourceScanUtilities.MaskLiteralsAndComments(text);
        var violations = new List<string>();
        var policyApplications = 0;

        foreach (Match match in AuthorizeApplicationPattern.Matches(masked))
        {
            var args = ReadArguments(text, masked, match.Index + match.Length - 1);
            var policyArgs = new List<string>();
            var positionalSeen = false;
            foreach (var (maskedArg, originalArg) in args)
            {
                var named = NamedArgumentPattern.Match(maskedArg);
                if (named.Success)
                {
                    if (named.Groups["name"].Value == "Policy")
                    {
                        policyArgs.Add(Normalize(originalArg[(originalArg.IndexOf('=') + 1)..]));
                    }
                }
                else if (!positionalSeen && !string.IsNullOrWhiteSpace(maskedArg))
                {
                    positionalSeen = true; // AuthorizeAttribute(string policy): the first positional is the policy
                    policyArgs.Add(Normalize(originalArg));
                }
            }

            policyApplications += policyArgs.Count;
            foreach (var arg in policyArgs.Where(a => !AllowedLiteralPolicyNames.Contains(a)))
            {
                violations.Add($"{CountLines(text, match.Index)}: Authorize policy {arg}");
            }
        }

        foreach (Match match in RequireAuthorizationCallPattern.Matches(masked))
        {
            var args = ReadArguments(text, masked, match.Index + match.Length - 1);
            foreach (var (_, originalArg) in args.Where(a => !string.IsNullOrWhiteSpace(a.Masked)))
            {
                policyApplications++;
                var arg = Normalize(originalArg);
                if (!AllowedLiteralPolicyNames.Contains(arg))
                {
                    violations.Add($"{CountLines(text, match.Index)}: RequireAuthorization({arg})");
                }
            }
        }

        return (policyApplications, violations);
    }

    /// <summary>Splits the balanced argument list that opens at <paramref name="openParen"/> into its
    /// top-level comma-separated arguments (masked + original text of each, same indices).</summary>
    private static List<(string Masked, string Original)> ReadArguments(string text, string masked, int openParen)
    {
        var args = new List<(string, string)>();
        var depth = 0;
        var argStart = openParen + 1;
        for (var i = openParen; i < masked.Length; i++)
        {
            var c = masked[i];
            if (c is '(' or '[' or '{')
            {
                depth++;
            }
            else if (c is ')' or ']' or '}')
            {
                depth--;
                if (depth == 0)
                {
                    args.Add((masked[argStart..i], text[argStart..i]));
                    return args;
                }
            }
            else if (c == ',' && depth == 1)
            {
                args.Add((masked[argStart..i], text[argStart..i]));
                argStart = i + 1;
            }
        }

        throw new InvalidOperationException("Unbalanced parentheses while reading an authorization argument list.");
    }

    private static string Normalize(string argument) => Regex.Replace(argument, @"\s+", " ").Trim();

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
