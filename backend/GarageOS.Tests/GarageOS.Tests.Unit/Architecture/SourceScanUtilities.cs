namespace GarageOS.Tests.Unit.Architecture;

/// <summary>
/// Shared source-text-scanning helper for the WP-5 regex-based architecture tests
/// (EstimateMutationBoundaryTests, AuthorizationAttributeMisuseTests).
///
/// QA Automation round-2 review found that both tests' statement/line-based text
/// splitting was naive about C# string/char literal and comment CONTENT: a ';' embedded
/// inside a string literal value (round-2 Finding 1) fooled
/// EstimateMutationBoundaryTests' statement-scoping into cutting a real violating
/// statement short, and AuthorizationAttributeMisuseTests' "line must start with
/// [Authorize" real-usage guard (round-2 Finding 2) never accounted for C#'s legal
/// attribute-stacking syntax ([HttpPost(...), Authorize(Policy = "...")]), where
/// Authorize is not the first attribute in its bracket/on its line.
///
/// MaskLiteralsAndComments fixes both at the root: it walks the raw source text and
/// replaces the CONTENT of every string literal (regular "...", verbatim @"...") and char
/// literal ('...'), plus every // line comment and /* */ block comment, with blank space
/// -- character-for-character, so the masked text is EXACTLY the same length as the
/// original and every index into one is a valid index into the other. Only the delimiters
/// themselves (opening/closing quotes, comment markers) survive unmasked, so code
/// structure (where statements/attributes/brackets actually start and end) is preserved
/// while any ';', '[', ']', or keyword TEXT that only exists inside a literal or comment
/// can no longer be mistaken for real code by a downstream regex or Split(';').
///
/// QA LEAD review (WP-5 independent QA gate) then found and this file now closes a third,
/// more serious bypass than either round-2 finding: an INTERPOLATED string ($"...",
/// $@"...") is not just a literal -- the content inside each `{ }` interpolation hole is
/// live, executing C# code (e.g. `$"{db.Estimates.Update(e)}"` really does call
/// `.Update(` when that line runs), not string data. The first version of this masking
/// fix blanked interpolated strings exactly like plain string literals -- content and all
/// -- which hid real, compiling, executing mutation/attribute code from every downstream
/// check as a side effect, a strictly worse outcome than either round-2 finding (it
/// defeated the UNQUALIFIED "Estimates.Update(" pattern itself, not just a narrower
/// variable-naming-convention gap). Confirmed by QA Lead via an executed PoC
/// (`$"{db.Estimates.Update(e)}"` outside the allow-listed file; both EstimateMutationBoundaryTests
/// passed when they should have failed) before this fix.
///
/// Fixed by giving interpolated strings hole-aware handling: text OUTSIDE `{ }` holes
/// (the literal template segments) is masked exactly like a plain string's content always
/// was; text INSIDE a hole is left completely unmasked -- it is real code and must stay
/// visible to every downstream regex/statement-scan, which is exactly what closes the
/// bypass. A nested string or char literal declared INSIDE a hole (e.g.
/// `$"{(x == "y" ? 1 : 2)}"`) still has its own content masked by recursing into the same
/// literal-masking logic, so a ';' or "Estimates." hidden inside THAT nested literal is
/// still safely neutralized -- only genuine code stays visible, never re-opening either
/// round-2 finding. Doubled braces ("{{"/"}}", C#'s escape for a literal brace character
/// in an interpolated string's template text) are recognized and masked as literal text,
/// not mistaken for hole delimiters.
///
/// Security Reviewer (WP-5 security gate) found and this now closes a fourth, more
/// serious bypass than any round-2 finding: the nested-string branch inside a hole used
/// to assume every nested literal was a PLAIN string, ignoring any '@'/'$' prefix the
/// nested literal actually had. A nested interpolated string's own hole was wrongly
/// blanked as literal content (hiding a real call inside it), and a nested verbatim
/// string's backslash was wrongly treated as a regular-string escape, running the mask
/// past the literal's real terminating quote and corrupting everything scanned after it.
/// Fixed by detecting the same four prefix shapes inside a hole that the top-level
/// dispatcher already detects, and propagating the correct verbatim/interpolated flags
/// into the recursive call. This recursion is NOT depth-limited -- Security Reviewer
/// independently traced and PoC-verified arbitrary nesting depth (a hole containing a
/// nested interpolated string containing ITS OWN hole with the real call, three levels
/// deep) and mixed prefix ordering (@$"..." vs $@"...) both close correctly; a nested
/// interpolation hole containing another interpolated string with its own holes is
/// therefore already handled, not an open gap.
///
/// Security Reviewer (independent security gate, 2026-09-04) filed KI-20, a MEDIUM,
/// non-blocking finding: this file's own doc comment (above, prior revision) flagged raw
/// string literals (`"""..."""`, `$"""..."""`) as an unhandled corner of the grammar, and
/// by then the codebase HAD started using them (`JobMutationRepository.cs`'s
/// `$"""UPDATE garage_sequences..."""`, `ResendEmailService.cs`'s multi-line
/// `$"""&lt;p&gt;...{encodedLink}...&lt;/p&gt;"""`). Without a dedicated case, the opening `"""` was
/// misread as an ordinary (already-closed) empty/near-empty interpolated string followed
/// by a second string starting at the third `"`, which then ran unmasked to the next
/// newline (or beyond) -- corrupting the mask for the rest of the file's scan and creating
/// a forward-looking false-negative/false-positive risk for every downstream boundary
/// test built on this helper. No live bypass was found (confirmed by direct review of
/// every file containing a raw string literal at the time), but the gap was real and
/// exploitable by a future change. Fixed by giving raw string literals (plain `"""..."""`
/// and single-`$` interpolated `$"""..."""`, including the delimiter-length rule --
/// closing requires a run of `"` at least as long as the opening run, so e.g. an opening
/// `""""` is not prematurely closed by a `"""` inside the body) their own detection and
/// consumption path (TryDetectRawStringStart / ConsumeRawStringBody), reusing the same
/// hole-aware masking principle KI-17 established for ordinary interpolated strings:
/// template text is masked, interpolation-hole code stays visible, and nested literals
/// inside a hole (now including nested raw strings) recurse through the same masking
/// logic via the shared TryConsumeNestedLiteralInHole helper (extracted from the
/// hole-dispatch code KI-17/the two security-reviewer bypasses hardened, rather than
/// duplicated). Unlike ordinary (non-verbatim) strings, a raw string's "unterminated on
/// this line" fallback does NOT apply -- raw strings are routinely, legitimately
/// multi-line, and the scan must find the true closing delimiter across line breaks.
/// Raw strings with a multi-'$' custom hole-delimiter (e.g. `$$"""...{{expr}}..."""`,
/// which frees a literal single `{`/`}` inside the body) are a real but rare C# 11+ shape;
/// rather than silently mis-scan that shape, this scanner deliberately FAILS LOUD
/// (throws `NotSupportedException` naming the construct and its position) the moment it
/// detects a 2-or-more-'$' raw string prefix, both at the top level and nested inside a
/// hole -- consistent with this file's existing philosophy that an unhandled construct
/// must never produce a silent false sense of safety in a downstream boundary test.
///
/// Deliberately still a text-based heuristic, not a real C# lexer/parser -- it does not
/// handle every corner of the C# grammar (e.g. raw string interpolation with a
/// multi-'$' custom hole delimiter, explicitly fail-loud above rather than silently
/// mis-scanned). If a future WP introduces that shape near estimate-mutation or
/// authorization-attribute code, this masker will need a corresponding case added -- the
/// same kind of visible, intentional speed bump as EstimateMutationBoundaryTests' existing
/// Update()/Attach() allow-list note.
/// </summary>
internal static class SourceScanUtilities
{
    /// <summary>Minimum number of production source files each scanned project must contribute
    /// (Migrations/obj/bin excluded, the suite's own allowed file included in the count).
    /// Deliberately well below the real counts (22/65/25/56 when written) so ordinary growth or
    /// small refactors never trip it, but a renamed/moved/missing project folder -- which would
    /// make a scan pass vacuously -- always does.</summary>
    private static readonly IReadOnlyDictionary<string, int> MinimumFilesPerProject = new Dictionary<string, int>
    {
        ["GarageOS.Api"] = 15,
        ["GarageOS.Application"] = 40,
        ["GarageOS.Domain"] = 15,
        ["GarageOS.Infrastructure"] = 35,
    };

    /// <summary>A scanned project directory that does not exist is a broken test, never "nothing
    /// to scan".</summary>
    public static void RequireProjectDirectory(string dir)
    {
        if (!Directory.Exists(dir))
        {
            throw new InvalidOperationException(
                $"Architecture scan expected the source folder '{dir}' to exist but it does not. " +
                "The scan would have passed vacuously; fix the folder path rather than skipping it.");
        }
    }

    /// <summary>
    /// Guards an architecture scan against passing vacuously: every scanned project must have
    /// contributed a sane minimum number of files, and each file the suite itself allows to hold
    /// the guarded behaviour (its sole-writer repository, etc.) must exist on disk -- otherwise a
    /// rename would turn "only X may write" into "nobody was checked". Returns the same list.
    /// </summary>
    public static IReadOnlyList<(string Normalized, string Text)> RequireSaneScan(
        IReadOnlyList<(string Normalized, string Text)> scanned, string backendDir, params string[] allowedRelativePaths)
    {
        foreach (var (project, minimum) in MinimumFilesPerProject)
        {
            var count = scanned.Count(f => f.Normalized.Contains($"/{project}/", StringComparison.Ordinal));
            Assert.True(count >= minimum,
                $"Architecture scan visited only {count} file(s) in {project} (expected at least {minimum}); " +
                "the scanned folder moved or was emptied, so this scan proves nothing.");
        }

        foreach (var allowed in allowedRelativePaths)
        {
            Assert.True(File.Exists(Path.Combine(backendDir, allowed)),
                $"The suite's allowed file '{allowed}' does not exist; the scan would trivially pass. " +
                "Update the suite's AllowedRelativePath if the file was moved or renamed.");
        }

        return scanned;
    }

    public static string MaskLiteralsAndComments(string text) => Mask(text, keepLiteralContent: false);

    /// <summary>
    /// P2-WP6/WP7 fix: masks ONLY comments (same literal-aware walk, so a "//" inside a string
    /// such as a URL is never mistaken for a comment), leaving string/char literal CONTENT
    /// intact. Raw-SQL bypass patterns (e.g. <c>UPDATE customers SET</c>,
    /// <c>DELETE FROM jobs</c>, <c>INSERT INTO garages</c>) only ever occur INSIDE a string
    /// literal passed to ExecuteSqlRaw/FromSql/SqlQuery -- so scanning them against
    /// <see cref="MaskLiteralsAndComments"/>'s output (where literal content is blanked) could
    /// never match anything. Proven by RawSqlScanRegressionTests before this method existed.
    /// Boundary tests run their raw-SQL patterns against this output and keep running their
    /// code-shape patterns against the fully masked text. Same length as the input.
    /// </summary>
    public static string MaskCommentsOnly(string text) => Mask(text, keepLiteralContent: true);

    /// <summary>
    /// Raw-SQL write patterns for the given snake_case table names: <c>UPDATE t SET</c>
    /// (optionally quoted / aliased) and <c>DELETE FROM t</c>. Run these against
    /// <see cref="MaskCommentsOnly"/>'s output -- never against the fully masked text, where
    /// they can never match. <c>\b</c> after the table name keeps e.g. <c>jobs</c> from
    /// matching <c>job_parts</c>/<c>job_history</c> and <c>garage_sequences</c> from matching
    /// anything guarded.
    /// </summary>
    public static System.Text.RegularExpressions.Regex[] RawSqlWritePatterns(params string[] tables) =>
        tables.SelectMany(t => new[]
        {
            SqlRegex($@"\bUPDATE\s+(ONLY\s+)?{Table(t)}(\s+(AS\s+)?\w+)?\s+SET\b"),
            SqlRegex($@"\bDELETE\s+FROM\s+(ONLY\s+)?{Table(t)}"),
            // Fix round (Security L): MERGE INTO t ... and TRUNCATE [TABLE] [ONLY] a, t, ...
            SqlRegex($@"\bMERGE\s+INTO\s+(ONLY\s+)?{Table(t)}"),
            SqlRegex($@"\bTRUNCATE\s+(TABLE\s+)?(ONLY\s+)?([\w""\\.]+\s*,\s*)*{Table(t)}"),
        }).ToArray();

    /// <summary>Fix round: the raw-SQL <c>INSERT INTO t</c> pattern (same table shape rules as
    /// <see cref="RawSqlWritePatterns"/>), shared by the suites that guard row creation.</summary>
    public static System.Text.RegularExpressions.Regex RawSqlInsertPattern(params string[] tables) =>
        SqlRegex($@"\bINSERT\s+INTO\s+(ONLY\s+)?{Table("(" + string.Join("|", tables) + ")")}");

    /// <summary>
    /// A guarded table reference inside SQL text: an optional <c>public.</c> schema prefix
    /// (fix round, Security L -- previously <c>UPDATE public.jobs SET</c> slipped through), each
    /// part optionally double-quoted (<c>"public"."jobs"</c>; written <c>\"</c> in a regular C#
    /// string or doubled <c>""</c> inside
    /// a C# verbatim string), and a negative look-ahead so <c>jobs</c> never matches
    /// <c>job_parts</c>/<c>jobs_archive</c>.
    /// </summary>
    private static string Table(string table) =>
        $@"((\\?""){{0,2}}public(\\?""){{0,2}}\s*\.\s*)?(\\?""){{0,2}}{table}(\\?""){{0,2}}(?!\w)";

    private static System.Text.RegularExpressions.Regex SqlRegex(string pattern) =>
        new(pattern, System.Text.RegularExpressions.RegexOptions.Compiled | System.Text.RegularExpressions.RegexOptions.IgnoreCase);

    /// <summary>
    /// Fix round (Security L): EF change-tracker state written directly -- <c>Entry(x).State =</c>,
    /// <c>Entry(x).Property(...).CurrentValue =</c> / <c>.IsModified =</c> (also through an
    /// <c>var entry = db.Entry(x)</c> variable). Any of these turns an untracked/foreign object
    /// into a tracked write without an <c>Update(</c>/<c>Attach(</c> call, so the per-entity
    /// boundary scans could not see it. Detected per file on the FULLY masked text: the file
    /// calls <c>Entry(</c>/<c>Entry&lt;T&gt;(</c> AND assigns State/CurrentValue/IsModified
    /// (<c>==</c> comparisons are not assignments).
    /// </summary>
    public static bool WritesChangeTrackerState(string maskedText) =>
        EntryCallPattern.IsMatch(maskedText) && TrackerStateAssignmentPattern.IsMatch(maskedText);

    private static readonly System.Text.RegularExpressions.Regex EntryCallPattern =
        new(@"\bEntry\s*(<[^;()]*>)?\s*\(", System.Text.RegularExpressions.RegexOptions.Compiled);

    private static readonly System.Text.RegularExpressions.Regex TrackerStateAssignmentPattern =
        new(@"\.\s*(State|CurrentValue|IsModified)\s*=(?!=)", System.Text.RegularExpressions.RegexOptions.Compiled);

    /// <summary>Fix round (Security L): EF bulk writes (<c>ExecuteUpdate[Async]</c> /
    /// <c>ExecuteDelete[Async]</c>) bypass the change tracker, xmin and every repository rule.
    /// Run against the fully masked text.</summary>
    public static readonly System.Text.RegularExpressions.Regex BulkWritePattern =
        new(@"\.\s*Execute(Update|Delete)(Async)?\s*\(", System.Text.RegularExpressions.RegexOptions.Compiled);

    // Appends one character of literal CONTENT: blanked (newlines kept) when masking
    // literals, verbatim when only comments are being masked.
    private static void AppendLiteral(System.Text.StringBuilder sb, char original, bool keep) =>
        sb.Append(keep || original == '\n' ? original : ' ');

    private static string Mask(string text, bool keepLiteralContent)
    {
        var sb = new System.Text.StringBuilder(text.Length);
        var i = 0;
        var n = text.Length;

        while (i < n)
        {
            var c = text[i];

            // // line comment
            if (c == '/' && i + 1 < n && text[i + 1] == '/')
            {
                while (i < n && text[i] != '\n')
                {
                    sb.Append(' ');
                    i++;
                }
                continue;
            }

            // /* block comment */
            if (c == '/' && i + 1 < n && text[i + 1] == '*')
            {
                sb.Append(' ').Append(' ');
                i += 2;
                while (i < n && !(text[i] == '*' && i + 1 < n && text[i + 1] == '/'))
                {
                    sb.Append(text[i] == '\n' ? '\n' : ' ');
                    i++;
                }
                if (i < n)
                {
                    sb.Append(' ').Append(' ');
                    i += 2;
                }
                continue;
            }

            // Raw string literal (C# 11+), plain or interpolated: """...""", $"""...""",
            // """"...""""  (4+-quote delimiter), etc. Must be checked BEFORE the verbatim/
            // interpolated/plain-string checks below: a naive check would see `$"""` and
            // treat the first `"` after the `$` as an ordinary interpolated string's
            // opening (and only) quote -- exactly the KI-20 bug. TryDetectRawStringStart
            // requires >= 3 consecutive '"' characters (optionally preceded by one or more
            // '$'), matching the real C# grammar rule that the opening delimiter is a
            // greedy run of 3-or-more quotes.
            if ((c == '"' || c == '$')
                && TryDetectRawStringStart(text, i, n, out var rawDollarCount, out var rawQuoteCount))
            {
                if (rawDollarCount >= 2)
                {
                    throw new NotSupportedException(
                        $"SourceScanUtilities.MaskLiteralsAndComments: encountered a raw string literal " +
                        $"with a {rawDollarCount}-'$' custom interpolation-hole delimiter (e.g. " +
                        "$$\"\"\"...{{expr}}...\"\"\") at index " + i + ". This scanner only supports 0 " +
                        "('\"\"\"...\"\"\"') or 1 ('$\"\"\"...\"\"\"') leading '$' on a raw string literal " +
                        "-- extend TryDetectRawStringStart/ConsumeRawStringBody before scanning a file " +
                        "containing this construct, rather than risk a silently corrupted mask.");
                }

                var rawInterpolated = rawDollarCount == 1;
                var delimEnd = i + rawDollarCount + rawQuoteCount;
                for (var k = i; k < delimEnd; k++) sb.Append(text[k]);
                i = delimEnd;
                i = ConsumeRawStringBody(text, sb, i, n, interpolated: rawInterpolated, rawQuoteCount, keepLiteralContent);
                continue;
            }

            // Verbatim string, plain or interpolated: @"...", $@"...", @$"..."
            var isVerbatim = c == '@' && i + 1 < n && text[i + 1] == '"';
            var isInterpVerbatimA = c == '$' && i + 1 < n && text[i + 1] == '@' && i + 2 < n && text[i + 2] == '"';
            var isInterpVerbatimB = c == '@' && i + 1 < n && text[i + 1] == '$' && i + 2 < n && text[i + 2] == '"';
            if (isVerbatim || isInterpVerbatimA || isInterpVerbatimB)
            {
                var interpolated = isInterpVerbatimA || isInterpVerbatimB;
                var quoteIndex = isVerbatim ? i + 1 : i + 2;
                for (var k = i; k <= quoteIndex; k++) sb.Append(text[k]);
                i = quoteIndex + 1;
                i = ConsumeStringBody(text, sb, i, n, verbatim: true, interpolated: interpolated, keepLiteralContent);
                continue;
            }

            // Regular or interpolated non-verbatim string: "...", $"..."
            var isInterp = c == '$' && i + 1 < n && text[i + 1] == '"';
            if (c == '"' || isInterp)
            {
                var quoteIndex = isInterp ? i + 1 : i;
                for (var k = i; k <= quoteIndex; k++) sb.Append(text[k]);
                i = quoteIndex + 1;
                i = ConsumeStringBody(text, sb, i, n, verbatim: false, interpolated: isInterp, keepLiteralContent);
                continue;
            }

            // Char literal: '...'
            if (c == '\'')
            {
                sb.Append('\'');
                i++;
                i = ConsumeCharBody(text, sb, i, n, keepLiteralContent);
                continue;
            }

            sb.Append(c);
            i++;
        }

        return sb.ToString();
    }

    // Consumes a string body starting just after the opening quote, appending masked
    // (space, for literal template text) or unmasked (for live code inside interpolation
    // holes) characters to sb, up to and including the closing quote. Returns the index
    // just past the closing quote (or end-of-text/end-of-line for an unterminated
    // literal). depth 0 == literal text (mask); depth > 0 == inside a `{ }` interpolation
    // hole (real code -- leave unmasked, but still recurse into any nested string/char
    // literal so ITS content is masked).
    private static int ConsumeStringBody(string text, System.Text.StringBuilder sb, int i, int n, bool verbatim, bool interpolated, bool keep)
    {
        var depth = 0;

        while (i < n)
        {
            var ch = text[i];

            if (depth == 0)
            {
                if (interpolated && ch == '{' && i + 1 < n && text[i + 1] == '{')
                {
                    // Literal "{{" -- an escaped brace in the template text, not a hole.
                    AppendLiteral(sb, text[i], keep);
                    AppendLiteral(sb, text[i + 1], keep);
                    i += 2;
                    continue;
                }
                if (interpolated && ch == '}' && i + 1 < n && text[i + 1] == '}')
                {
                    // Literal "}}" -- an escaped brace in the template text.
                    AppendLiteral(sb, text[i], keep);
                    AppendLiteral(sb, text[i + 1], keep);
                    i += 2;
                    continue;
                }
                if (interpolated && ch == '{')
                {
                    // Start of a real interpolation hole -- its content is live code and
                    // must NOT be masked.
                    sb.Append('{');
                    depth = 1;
                    i++;
                    continue;
                }
                if (!verbatim && ch == '\\' && i + 1 < n)
                {
                    AppendLiteral(sb, text[i], keep);
                    AppendLiteral(sb, text[i + 1], keep);
                    i += 2;
                    continue;
                }
                if (ch == '"')
                {
                    if (verbatim && i + 1 < n && text[i + 1] == '"')
                    {
                        AppendLiteral(sb, text[i], keep);
                        AppendLiteral(sb, text[i + 1], keep);
                        i += 2;
                        continue;
                    }
                    sb.Append('"');
                    return i + 1;
                }
                if (!verbatim && ch == '\n')
                {
                    // Unterminated on this line (shouldn't happen in valid C#) -- stop
                    // masking rather than eat the rest of the file.
                    sb.Append('\n');
                    return i + 1;
                }
                AppendLiteral(sb, ch, keep);
                i++;
                continue;
            }

            // depth > 0: inside a live interpolation hole. Real code stays unmasked, but
            // a nested string/char literal's CONTENT still gets masked (recursing keeps
            // closing the same class of bypass this whole helper exists to close, even
            // when it's nested inside a hole).
            //
            // Security Reviewer (WP-5 security gate) found and this now closes a fourth
            // real, execution-confirmed bypass: the nested-string branch below used to
            // unconditionally recurse with verbatim:false, interpolated:false, regardless
            // of whether the nested literal actually had an '@'/'$' prefix. Two confirmed
            // consequences: (1) a nested INTERPOLATED string's own hole (e.g.
            // `$"{Foo($"{db.Estimates.Update(e)}")}"`) was wrongly treated as plain
            // literal content and blanked whole -- hiding a real, live nested call; (2) a
            // nested VERBATIM string (e.g. `$"{Foo(@"\")}"`) had its backslash wrongly
            // treated as a regular-string escape character, consuming one extra character
            // and running the mask past the literal's real terminating quote, corrupting
            // everything scanned after it. Fixed by detecting the same four prefix shapes
            // (@"..., $"..., $@"..., @$"...) here that the top-level dispatch already
            // detects, and propagating the correct verbatim/interpolated flags into the
            // recursive call instead of assuming plain-string semantics.
            if (ch == '{')
            {
                depth++;
                sb.Append('{');
                i++;
                continue;
            }
            if (ch == '}')
            {
                depth--;
                sb.Append('}');
                i++;
                continue;
            }
            if (TryConsumeNestedLiteralInHole(text, sb, ref i, n, ch, keep))
            {
                continue;
            }
            // Real, live code character inside the hole -- keep it exactly as written.
            sb.Append(ch);
            i++;
        }

        return i;
    }

    // KI-20: detects whether a raw string literal (plain or 1-'$' interpolated) begins at
    // index i, greedily counting a leading run of '$' characters followed by a run of '"'
    // characters -- the real C# grammar rule for a raw string's opening delimiter is ANY
    // run of 3-or-more consecutive double-quote characters (optionally '$'-prefixed for
    // interpolation), not a fixed 3-quote sequence, because a longer opening run (e.g.
    // """") is a legal, sometimes-necessary way to let the body safely contain a shorter
    // run of literal quote characters (e.g. """) without prematurely closing the literal.
    // Returns false (leaving dollarCount/quoteCount as the partial counts observed, which
    // callers must not act on) when fewer than 3 quote characters follow the '$' run --
    // that shape is not a raw string at all (e.g. plain `"..."`, `$"..."`), and callers
    // must fall through to the existing non-raw string handling for it.
    private static bool TryDetectRawStringStart(string text, int i, int n, out int dollarCount, out int quoteCount)
    {
        dollarCount = 0;
        var j = i;
        while (j < n && text[j] == '$')
        {
            dollarCount++;
            j++;
        }

        var quoteStart = j;
        while (j < n && text[j] == '"')
        {
            j++;
        }
        quoteCount = j - quoteStart;

        return quoteCount >= 3;
    }

    // Consumes a raw string literal's body, starting immediately after its opening
    // delimiter (the openingQuoteCount '"' characters, optionally preceded by a single
    // '$' for an interpolated raw string -- multi-'$' custom hole delimiters are rejected
    // with a loud exception by the caller before this method is ever invoked). Mirrors
    // ConsumeStringBody's masking contract exactly: literal template content becomes
    // spaces, newlines are preserved as-is so index alignment and line numbers survive,
    // and (when interpolated) code inside a `{ }` hole stays fully unmasked.
    //
    // Two real differences from ordinary (non-raw) strings, both required by the C# 11+
    // raw string grammar:
    //  - No escape sequences exist in a raw string at all -- a '\' is just an ordinary
    //    literal content character, never a "consume the next character too" escape (this
    //    is why, unlike ConsumeStringBody, there is no '\\' special case here).
    //  - Raw strings are routinely, legitimately multi-line, so (unlike
    //    ConsumeStringBody's non-verbatim "unterminated on this line" safety fallback)
    //    hitting a newline never ends the literal early; scanning continues across lines
    //    to find the true closing delimiter.
    // The closing delimiter is the first run of '"' characters, from this point onward,
    // whose length is >= openingQuoteCount (the real C# rule: closing must have AT LEAST
    // as many quote characters as the opening delimiter had). A shorter run of '"'
    // characters encountered first is ordinary literal content and gets masked like any
    // other character, so e.g. a `"""`-delimited literal's `""""`-opened body is not
    // prematurely closed by an embedded run of only 3 quotes.
    //
    // When interpolated, raw string interpolation has no "{{"/"}}" doubling escape the way
    // ordinary interpolated strings do (a literal '{' can only be represented by choosing
    // a longer '$' run, which this scanner intentionally fails loud on rather than
    // mis-scans -- see the multi-'$' check at both call sites) -- so every unescaped '{'
    // at hole-depth 0 unconditionally opens a live interpolation hole, matched by a '}'
    // back down to depth 0. Nested string/char literals declared inside a hole -- including
    // nested raw string literals -- still get their own content masked, by recursing
    // through the same TryConsumeNestedLiteralInHole dispatch ConsumeStringBody's hole
    // branch uses, so this stays in lockstep with KI-17's hole-aware fix and the two
    // security-reviewer-found nested-literal bypasses it also closed.
    private static int ConsumeRawStringBody(string text, System.Text.StringBuilder sb, int i, int n, bool interpolated, int openingQuoteCount, bool keep)
    {
        var depth = 0;

        while (i < n)
        {
            var ch = text[i];

            if (depth == 0)
            {
                if (ch == '"')
                {
                    var runStart = i;
                    var runEnd = i;
                    while (runEnd < n && text[runEnd] == '"')
                    {
                        runEnd++;
                    }
                    var runLength = runEnd - runStart;

                    if (runLength >= openingQuoteCount)
                    {
                        // The true closing delimiter -- consume exactly openingQuoteCount
                        // quote characters (unmasked, like every other literal delimiter
                        // in this file); anything past that in the run is handled by the
                        // caller as ordinary subsequent text.
                        for (var k = 0; k < openingQuoteCount; k++)
                        {
                            sb.Append('"');
                        }
                        return runStart + openingQuoteCount;
                    }

                    // A run shorter than the closing delimiter requires -- literal quote
                    // content, mask it like anything else in the literal's body.
                    for (var k = 0; k < runLength; k++)
                    {
                        sb.Append(keep ? '"' : ' ');
                    }
                    i = runEnd;
                    continue;
                }
                if (interpolated && ch == '{')
                {
                    sb.Append('{');
                    depth = 1;
                    i++;
                    continue;
                }
                AppendLiteral(sb, ch, keep);
                i++;
                continue;
            }

            // depth > 0: inside a live interpolation hole -- identical real-code-stays-
            // visible, nested-literal-gets-masked handling as ConsumeStringBody's hole
            // branch, via the shared dispatcher.
            if (ch == '{')
            {
                depth++;
                sb.Append('{');
                i++;
                continue;
            }
            if (ch == '}')
            {
                depth--;
                sb.Append('}');
                i++;
                continue;
            }
            if (TryConsumeNestedLiteralInHole(text, sb, ref i, n, ch, keep))
            {
                continue;
            }
            // Real, live code character inside the hole -- keep it exactly as written.
            sb.Append(ch);
            i++;
        }

        return i;
    }

    // Shared by ConsumeStringBody's and ConsumeRawStringBody's interpolation-hole
    // branches (depth > 0): detects whether a nested string/char/raw-string literal
    // begins at index i, and if so, masks its content by recursing into the appropriate
    // Consume*Body method, advances i past it, and returns true. Returns false (i
    // unchanged) when ch does not start any recognized literal, so the caller treats ch as
    // an ordinary live code character. Extracted here (KI-20) so a future fix to how
    // nested literals are detected/dispatched cannot accidentally apply to only one of the
    // two hole-bearing literal kinds.
    private static bool TryConsumeNestedLiteralInHole(string text, System.Text.StringBuilder sb, ref int i, int n, char ch, bool keep)
    {
        if (TryDetectRawStringStart(text, i, n, out var nestedDollarCount, out var nestedQuoteCount))
        {
            if (nestedDollarCount >= 2)
            {
                throw new NotSupportedException(
                    $"SourceScanUtilities.MaskLiteralsAndComments: encountered a nested raw string " +
                    $"literal with a {nestedDollarCount}-'$' custom interpolation-hole delimiter inside an " +
                    "interpolation hole at index " + i + ". This scanner only supports 0 or 1 leading '$' " +
                    "on a raw string literal -- extend TryDetectRawStringStart/ConsumeRawStringBody before " +
                    "scanning a file containing this construct, rather than risk a silently corrupted mask.");
            }

            var nestedRawInterpolated = nestedDollarCount == 1;
            var delimEnd = i + nestedDollarCount + nestedQuoteCount;
            for (var k = i; k < delimEnd; k++) sb.Append(text[k]);
            i = delimEnd;
            i = ConsumeRawStringBody(text, sb, i, n, interpolated: nestedRawInterpolated, nestedQuoteCount, keep);
            return true;
        }

        var nestedVerbatim = ch == '@' && i + 1 < n && text[i + 1] == '"';
        var nestedInterpVerbatimA = ch == '$' && i + 1 < n && text[i + 1] == '@' && i + 2 < n && text[i + 2] == '"';
        var nestedInterpVerbatimB = ch == '@' && i + 1 < n && text[i + 1] == '$' && i + 2 < n && text[i + 2] == '"';
        if (nestedVerbatim || nestedInterpVerbatimA || nestedInterpVerbatimB)
        {
            var nestedInterpolated = nestedInterpVerbatimA || nestedInterpVerbatimB;
            var quoteIndex = nestedVerbatim ? i + 1 : i + 2;
            for (var k = i; k <= quoteIndex; k++) sb.Append(text[k]);
            i = quoteIndex + 1;
            i = ConsumeStringBody(text, sb, i, n, verbatim: true, interpolated: nestedInterpolated, keep);
            return true;
        }
        var nestedInterp = ch == '$' && i + 1 < n && text[i + 1] == '"';
        if (nestedInterp)
        {
            sb.Append(text[i]).Append(text[i + 1]);
            i += 2;
            i = ConsumeStringBody(text, sb, i, n, verbatim: false, interpolated: true, keep);
            return true;
        }
        if (ch == '"')
        {
            sb.Append('"');
            i++;
            i = ConsumeStringBody(text, sb, i, n, verbatim: false, interpolated: false, keep);
            return true;
        }
        if (ch == '\'')
        {
            sb.Append('\'');
            i++;
            i = ConsumeCharBody(text, sb, i, n, keep);
            return true;
        }

        return false;
    }

    private static int ConsumeCharBody(string text, System.Text.StringBuilder sb, int i, int n, bool keep)
    {
        while (i < n)
        {
            if (text[i] == '\\' && i + 1 < n)
            {
                AppendLiteral(sb, text[i], keep);
                AppendLiteral(sb, text[i + 1], keep);
                i += 2;
                continue;
            }
            if (text[i] == '\'')
            {
                sb.Append('\'');
                return i + 1;
            }
            if (text[i] == '\n')
            {
                sb.Append('\n');
                return i + 1;
            }
            AppendLiteral(sb, text[i], keep);
            i++;
        }
        return i;
    }
}
