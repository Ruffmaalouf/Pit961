namespace GarageOS.Tests.Unit.Architecture;

using System;
using System.Linq;
using System.Text.RegularExpressions;
using Xunit;

/// <summary>
/// KI-20 (Security Reviewer, 2026-09-04, MEDIUM, non-blocking): dedicated unit coverage
/// for SourceScanUtilities.MaskLiteralsAndComments. Before this file, MaskLiteralsAndComments
/// only had INDIRECT coverage via the four production-file boundary tests
/// (EstimateMutationBoundaryTests, JobMutationBoundaryTests, CustomerMutationBoundaryTests,
/// VehicleMutationBoundaryTests), which never happened to scan a file containing a raw
/// string literal (`"""..."""` / `$"""..."""`) -- so the masking gap those tests all
/// silently depend on this helper to close went unexercised by any executed test.
///
/// This file adds direct, adversarial coverage of the raw-string masking KI-20 fixed,
/// AND a regression proof (right alongside it, in the same file, per the KI-20 writeup)
/// that KI-17's ordinary-interpolated-string hole-awareness fix still works -- so a future
/// change cannot silently regress one property while "fixing" the other.
///
/// The same real bypass-detection regex shape the boundary tests use
/// (`\bEstimates\s*\.\s*Update(Range)?\s*\(`, from EstimateMutationBoundaryTests'
/// BypassPatterns) is reused here (as EstimatesUpdateBypassPattern) so the "no
/// false-positive match after masking" / "still matches inside a live hole" proofs are
/// checked against the actual pattern a boundary test would run, not just against
/// hand-rolled structural assertions.
/// </summary>
public class SourceScanUtilitiesTests
{
    // Mirrors EstimateMutationBoundaryTests.BypassPatterns' first entry exactly, so proofs
    // here are checked against the real downstream detection pattern, not just a stand-in.
    private static readonly Regex EstimatesUpdateBypassPattern =
        new(@"\bEstimates\s*\.\s*Update(Range)?\s*\(", RegexOptions.Compiled);

    // ---------------------------------------------------------------------------------
    // Proof 1 & 2: a plain (non-interpolated) raw string literal whose VALUE looks like a
    // real mutation call must be masked -- both structurally (all spaces at that position,
    // same as an ordinary string literal) and functionally (no match from the real
    // boundary-test bypass regex against the masked output).
    // ---------------------------------------------------------------------------------
    [Fact]
    public void PlainRawStringLiteral_FakeMutationTextInsideIsMasked_NoRegexMatch()
    {
        var source =
            "class C { void M() { var s = \"\"\"\n" +
            "        Estimates.Update(e)\n" +
            "        \"\"\"; } }";

        var masked = SourceScanUtilities.MaskLiteralsAndComments(source);

        Assert.Equal(source.Length, masked.Length);
        Assert.False(EstimatesUpdateBypassPattern.IsMatch(masked),
            "Fake mutation-call text inside a plain raw string literal must not survive masking.");

        // Structural proof: everything strictly between the opening and closing `"""`
        // delimiters must be blank (spaces) or a preserved newline -- exactly the same
        // masking contract as an ordinary string literal, just applied to a raw string's
        // (longer, multi-line) extent.
        var openDelim = source.IndexOf("\"\"\"", System.StringComparison.Ordinal);
        var closeDelim = source.IndexOf("\"\"\"", openDelim + 3, System.StringComparison.Ordinal);
        var bodyMasked = masked.Substring(openDelim + 3, closeDelim - (openDelim + 3));
        Assert.True(bodyMasked.ToCharArray().All(c => c == ' ' || c == '\n'),
            "Raw string literal body must be fully masked (spaces/newlines only): " + bodyMasked);
    }

    // ---------------------------------------------------------------------------------
    // Proof 3: executable mutation code inside an INTERPOLATED raw-string hole remains
    // fully visible (unmasked) after masking -- the whole point of hole-aware masking.
    // ---------------------------------------------------------------------------------
    [Fact]
    public void InterpolatedRawStringLiteral_HoleContentStaysUnmasked_RegexStillMatches()
    {
        var source =
            "class C { void M() { var s = $\"\"\"\n" +
            "        prefix {db.Estimates.Update(e)} suffix\n" +
            "        \"\"\"; } }";

        var masked = SourceScanUtilities.MaskLiteralsAndComments(source);

        Assert.Equal(source.Length, masked.Length);
        Assert.Contains(".Update(", masked);
        Assert.True(EstimatesUpdateBypassPattern.IsMatch(masked),
            "Live mutation code inside a raw-string interpolation hole must remain visible to the real bypass regex.");

        // The hole's exact source substring must appear byte-for-byte, at the same
        // position, in the masked output.
        var holeText = "db.Estimates.Update(e)";
        var holeIndexInSource = source.IndexOf(holeText, System.StringComparison.Ordinal);
        var holeIndexInMasked = masked.IndexOf(holeText, System.StringComparison.Ordinal);
        Assert.Equal(holeIndexInSource, holeIndexInMasked);
    }

    // ---------------------------------------------------------------------------------
    // Proof 4: multiline raw strings must have their TRUE closing delimiter found across
    // line breaks, not stop-masking at the first newline the way ordinary (non-verbatim)
    // strings' "unterminated on this line" fallback does. Prove this by putting a second,
    // real (should-be-detected) violation AFTER a multi-line raw string in the same file
    // and confirming it is still found -- if the raw string were mis-closed early, the
    // rest of the file's mask would be corrupted and this second violation could be
    // spuriously masked away or the scan state left wrong.
    // ---------------------------------------------------------------------------------
    [Fact]
    public void MultilineRawStringLiteral_ClosingDelimiterFoundAcrossLines_TrailingCodeStillScannedCorrectly()
    {
        var source =
            "class C {\n" +
            "    string Sql = \"\"\"\n" +
            "        line one\n" +
            "        line two\n" +
            "        line three\n" +
            "        \"\"\";\n" +
            "\n" +
            "    void M() { Estimates.Update(e); }\n" +
            "}\n";

        var masked = SourceScanUtilities.MaskLiteralsAndComments(source);

        Assert.Equal(source.Length, masked.Length);
        // Line count (newline count) must be identical -- proves the raw string's masked
        // region preserved every embedded newline rather than corrupting/consuming them.
        Assert.Equal(source.Count(c => c == '\n'), masked.Count(c => c == '\n'));

        // The real violation AFTER the multi-line raw string must still be detected --
        // this is only possible if the scanner correctly found the raw string's true
        // closing delimiter several lines later, rather than stopping at the first
        // embedded newline and leaving the rest of the file's scan state corrupted.
        Assert.True(EstimatesUpdateBypassPattern.IsMatch(masked),
            "A real violation after a multi-line raw string must still be detected -- the raw string's true closing delimiter must be found across line breaks.");

        // And the raw string's own multi-line body content must still be fully masked.
        var openDelim = source.IndexOf("\"\"\"", System.StringComparison.Ordinal);
        var closeDelim = source.IndexOf("\"\"\"", openDelim + 3, System.StringComparison.Ordinal);
        var bodyMasked = masked.Substring(openDelim + 3, closeDelim - (openDelim + 3));
        Assert.True(bodyMasked.ToCharArray().All(c => c == ' ' || c == '\n'),
            "Multi-line raw string body must be fully masked across every line: " + bodyMasked);
    }

    // ---------------------------------------------------------------------------------
    // Requirement 1 extra proof: a longer (4-quote) opening delimiter is not prematurely
    // closed by a shorter (3-quote) run inside the body, and the real closing 4-quote run
    // is what actually ends the literal. Also proves ordinary embedded double-quote
    // characters (not part of a closing-length run) don't end the literal early -- the
    // real shape used in ResendEmailService.cs (href="{...}" inside a raw string body).
    // ---------------------------------------------------------------------------------
    [Fact]
    public void RawStringLiteral_LongerDelimiter_NotPrematurelyClosedByShorterQuoteRunOrEmbeddedQuotes()
    {
        var source =
            "class C { void M() { var s = $\"\"\"\"\n" +
            "        has a \"\"\" triple-quote run that must not close it\n" +
            "        <a href=\"{link}\">click</a>\n" +
            "        Estimates.Update(should_stay_masked)\n" +
            "        \"\"\"\"; Estimates.Update(real_violation); } }";

        var masked = SourceScanUtilities.MaskLiteralsAndComments(source);

        Assert.Equal(source.Length, masked.Length);

        // Only ONE match: the real violation after the raw string's true (4-quote)
        // closing delimiter. The fake one inside the raw string's masked body, and the
        // href="..." quote characters, must not produce any match or corrupt the scan.
        var matches = EstimatesUpdateBypassPattern.Matches(masked);
        Assert.Single(matches);
        Assert.Contains("real_violation", masked.Substring(matches[0].Index, System.Math.Min(60, masked.Length - matches[0].Index)));
    }

    // ---------------------------------------------------------------------------------
    // Proof 5: nested string content inside a raw-string interpolation hole is itself
    // masked, without corrupting the rest of the scan (the raw string's own closing
    // delimiter and any real code after it must still be found correctly).
    // ---------------------------------------------------------------------------------
    [Fact]
    public void InterpolatedRawStringLiteral_NestedStringInHole_MaskedWithoutCorruptingRestOfScan()
    {
        var source =
            "class C { void M() {\n" +
            "        var s = $\"\"\"\n" +
            "        {Foo(\"y\")}\n" +
            "        \"\"\";\n" +
            "        Estimates.Update(real_violation);\n" +
            "    } }";

        var masked = SourceScanUtilities.MaskLiteralsAndComments(source);

        Assert.Equal(source.Length, masked.Length);

        // The nested string's own content ("y") must be masked (blank), while the call
        // Foo(...) around it -- real code inside the hole -- stays visible.
        Assert.Contains("Foo(", masked);
        var yIndex = source.IndexOf("\"y\"", System.StringComparison.Ordinal);
        Assert.Equal(' ', masked[yIndex + 1]); // the 'y' character itself is masked

        // The real violation after the whole raw-string statement must still be detected,
        // proving the nested literal inside the hole didn't desynchronize the scan.
        Assert.Matches(EstimatesUpdateBypassPattern, masked);
    }

    // ---------------------------------------------------------------------------------
    // Proof 6 (regression guard): KI-17's ordinary (non-raw) interpolated-string
    // hole-awareness fix must still work correctly -- live code inside a `$"{ ... }"` hole
    // stays visible/unmasked, run alongside the new raw-string proofs above so a future
    // change can't silently regress one while "fixing" the other.
    // ---------------------------------------------------------------------------------
    [Fact]
    public void OrdinaryInterpolatedString_HoleContentStaysUnmasked_KI17RegressionGuard()
    {
        var source = "class C { void M() { var s = $\"{db.Estimates.Update(e)}\"; } }";

        var masked = SourceScanUtilities.MaskLiteralsAndComments(source);

        Assert.Equal(source.Length, masked.Length);
        Assert.True(EstimatesUpdateBypassPattern.IsMatch(masked),
            "KI-17 regression: live code inside an ordinary interpolated string's hole must remain visible after masking.");
    }

    // ---------------------------------------------------------------------------------
    // Requirement 5/6 proof: a multi-'$' custom hole-delimiter raw string (a real but rare
    // C# 11+ shape this scanner deliberately does not support) must fail loud rather than
    // silently mis-scan.
    // ---------------------------------------------------------------------------------
    [Fact]
    public void RawStringLiteral_MultiDollarCustomHoleDelimiter_FailsLoudInsteadOfMisScanning()
    {
        var source = "class C { void M() { var s = $$\"\"\"{{expr}}\"\"\"; } }";

        Assert.Throws<NotSupportedException>(() => SourceScanUtilities.MaskLiteralsAndComments(source));
    }

    [Fact]
    public void RawStringLiteral_MultiDollarCustomHoleDelimiter_NestedInsideHole_FailsLoudInsteadOfMisScanning()
    {
        var source = "class C { void M() { var s = $\"{Foo($$\"\"\"{{expr}}\"\"\")}\"; } }";

        Assert.Throws<NotSupportedException>(() => SourceScanUtilities.MaskLiteralsAndComments(source));
    }

    // ---------------------------------------------------------------------------------
    // Sanity: ordinary (non-raw) strings/verbatim strings/char literals/comments are all
    // completely unaffected by the raw-string detection added for KI-20.
    // ---------------------------------------------------------------------------------
    [Fact]
    public void NonRawLiterals_And_Comments_StillMaskedCorrectly()
    {
        var source =
            "class C { // Estimates.Update(x)\n" +
            "    /* Estimates.Update(y) */\n" +
            "    void M() {\n" +
            "        var s1 = \"Estimates.Update(z)\";\n" +
            "        var s2 = @\"Estimates.Update(w)\";\n" +
            "        var s3 = $\"literal {code} Estimates.Update(v)\";\n" +
            "        var c = 'x';\n" +
            "        Estimates.Update(real);\n" +
            "    }\n" +
            "}\n";

        var masked = SourceScanUtilities.MaskLiteralsAndComments(source);

        Assert.Equal(source.Length, masked.Length);
        var matches = EstimatesUpdateBypassPattern.Matches(masked);
        Assert.Single(matches);
        Assert.Contains("real", masked.Substring(matches[0].Index, System.Math.Min(30, masked.Length - matches[0].Index)));
    }
}
