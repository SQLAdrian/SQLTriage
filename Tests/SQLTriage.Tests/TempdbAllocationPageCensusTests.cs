/* In the name of God, the Merciful, the Compassionate */
/*
 * TempdbAllocationPageCensusTests - every shipped copy of the tempdb allocation-page predicate
 * (lane tempdb-page-twins, 2026-10-08; what a CASE returns, lane tempdb-census-case-output, 2026-10-08).
 *
 * THE INVARIANT. Every copy of the PFS / GAM / SGAM page predicate that SQLTriage ships (a shipped .sql,
 * a SQL string in a shipped Config JSON file, SQL inline in product C# or Razor) SELECTS the measured
 * pages exactly as sys.dm_db_page_info classified them (each condition that holds a modulo node), and a
 * CASE that holds one RETURNS one value per class (INV-C below): page 0 (the file header) and the
 * ordinary pages are NOT allocation pages; 1, 8088 and 16176 are PFS; 2 and 511232 are GAM; 3 and 511233
 * are SGAM. The shape is the tempdb_contention alert's:
 *     p.pg > 0 AND (p.pg = 1 OR p.pg % 8088 = 0 OR p.pg = 2 OR p.pg % 511232 = 0 OR p.pg = 3 OR p.pg % 511232 = 1)
 * or that predicate split per class (p.pg > 0 AND (p.pg = 1 OR p.pg % 8088 = 0) for PFS, and so on).
 *
 * WHAT WAS WRONG, measured 2026-10-08 on .\NEW2022 (16.0.4275.2), read-only, with both CASE blocks
 * spliced byte for byte from git (meta evidence/tempdb-page-twins-2026-10-08/probe/probe.out):
 *   - scripts\SQLDBA.ORG.sp_triage.sql, section "Latches in TempDB", read "<page> - 1 % 8088 = 0".
 *     % binds tighter than -, so that is "<page> - (1 % 8088) = 0": SELECT 8089 - 1 % 8088 returned
 *     8088. It flagged pages 1, 2 and 3 only; pages 8088, 16176, 511232 and 511233 came out severity
 *     1 (Good) and "Is Not PFS, GAM, or SGAM page". Fixed in the same change as this class.
 *   - scripts\Check_BP_Servers.sql (Microsoft's BPCheck, vendored, never edited in this repository,
 *     shipped with "Enabled": false) labels page 0 Is_PFS_Page, because 0 % 8088 = 0. Its SGAM test is
 *     also the offset form "(owt.pageid - 1) % 511232 = 0". It is this class's ONE exemption: recorded,
 *     not fixed.
 *   The alert's own copy was right on all 13 pages of that probe.
 *
 * HOW THE COPIES ARE FOUND (generation rule 2b: the enumerators read STRUCTURE):
 *   (a) the shipped .sql set comes from the MSBuild item tree of SQLTriage.csproj
 *       (ShippedSqlOperatorCensusTests.ShippedSqlFiles), each file parsed by ScriptDom's TSql160Parser
 *       with zero errors required;
 *   (b) every string value in every Config\**\*.json file, walked as a JSON tree, is parsed by ScriptDom
 *       when it holds '%' or the digit string 8088 or 511232 (INV-J: a modulo cannot be written without
 *       '%', nor any other use of either constant without its digits, so the filter hides no site and no
 *       orphan constant);
 *   then, in each syntax tree, every Modulo whose divisor is the literal 8088 or 511232 is a "modulo node".
 *   Any other occurrence of either literal FAILS as an orphan constant. A node's SITE is the first root met
 *   walking up: a CASE WHEN condition (evaluated first-match over the CASE), or a WHERE, ON, HAVING, IF,
 *   WHILE or IIF condition (evaluated as a predicate). No root FAILS as an unsupported context.
 *   Each site is EVALUATED in-process over the measured pages (a small evaluator over the syntax tree), so
 *   the precedence trap, the page-0 trap and the 2026-08-28 off-by-two trap all fail the same way: wrong
 *   pages selected. Separately, a modulo's left operand must BE the page expression: a literal there is the
 *   precedence trap, arithmetic there is the offset form, refused even where it happens to be right.
 *
 * THE TRIPWIRE (CHARACTERS, not structure, and so not the guarantee): an unparsed shipped .sql (the
 * Unparseable list), a %-string in Config JSON that does not parse as T-SQL, and every product .cs and
 * .razor file are scanned for \b(8088|511232)\b. A hit FAILS unless allow-listed; the allow-list was
 * measured EMPTY on 2026-10-08 and its size is asserted.
 *
 * WHAT A CASE RETURNS (INV-C). A CASE site is also evaluated AS A WHOLE: for each measured page, the first
 * WHEN that tests the page and holds wins, else the ELSE, else NULL. A result is its THEN or ELSE expression
 * as written (its Norm text, never resolved: @Result_Warning is that name, not its value; an absent ELSE,
 * ELSE NULL and THEN NULL are one value, NULL). Then:
 *   (a) the pages of each class get ONE value;
 *   (b) no non-allocation page gets a value that an allocation page gets;
 *   (c) the allocation pages get one value between them (a grade CASE) or one distinct value per class
 *       (a label CASE);
 *   (d) a string literal naming exactly one of PFS, GAM and SGAM goes only to that class's pages, so a
 *       single-name negated label such as 'Is Not PFS page' is refused (it fails safe: reword the label);
 *   (e) a NAME TRIPWIRE (it reads words, not structure, and so is not the guarantee): a result whose text
 *       holds a "clear" word (good, ok, pass, clear, normal, na) never goes to an allocation page, and one
 *       holding a "flag" word (warn, warning, crit, critical, bad, fail, high, alert, dead) never to any
 *       other page. Words are split on '_', '@', case changes and non-letters (ReallyBad is really, bad).
 *   Every INV-C problem carries its clause tag, INV-C(a) to INV-C(e).
 *
 * CONTEXT POLARITY (INV-N). A context leaf is the largest condition that does not read the page (a
 * wait-type LIKE, a NOT EXISTS (...)), and the evaluator counts it TRUE. That is safe only where the
 * context can do nothing but narrow what the page test selects, so the census refuses, as "cannot
 * evaluate": (1) a context leaf with a NOT anywhere between it and the site's root, a double NOT included;
 * (2) a context leaf in a CASE WHEN that tests the page and is followed by another WHEN that tests the
 * page: first match wins, so that later WHEN and the ELSE see the context negated.
 *
 * THE EXEMPTION is asserted by VALUE (INV-E): The_one_vendored_exemption_is_the_only_one_and_still_fails
 * writes the ruled entry out a second time, never through a constant shared with the list.
 *
 * WHAT THIS CLASS DOES NOT CHECK (2026-10-08):
 *   - a CASE WHEN that does not test the page expression is skipped and noted, never evaluated, so it counts
 *     as never matching: placed first, such a WHEN can shadow every page and the CASE still passes;
 *   - an IIF is judged only as a predicate (which pages its condition selects), never by what its two results
 *     return, so a swapped IIF(<alloc>, @Result_Good, @Result_Warning) passes;
 *   - a context leaf at positive polarity is assumed TRUE, so a predicate whose context never holds is not
 *     detected;
 *   - INV-C(e) reads names: a grade written as numbers (THEN 3 ELSE 1), or as a name holding none of the
 *     listed words, is not checked for direction;
 *   - corpus check queries ship in the licence bundle, another repository: this class cannot see them.
 *   The gaps this list named before lane tempdb-census-case-output (what a CASE returns, a context leaf
 *   under NOT, a Config JSON string without '%') are each a lane-check mutation that goes RED (meta
 *   evidence/tempdb-census-case-output-2026-10-08/builder/lc-1).
 *
 * THE TRUTH TABLE is TempdbAllocationPagePredicateTests.MeasuredPages: one copy, read by both classes.
 * Evaluator_matches_the_live_probe holds this evaluator to what SQL Server returned for the same CASEs.
 *
 * Reads SOURCE files only, so it runs in BOTH profiles and needs no SQL Server.
 */

using System;
using System.Collections;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.SqlServer.TransactSql.ScriptDom;
using Xunit;
using Xunit.Abstractions;
using static SQLTriage.Tests.TempdbAllocationPagePredicateTests;

namespace SQLTriage.Tests;

public sealed class TempdbAllocationPageCensusTests
{
    private readonly ITestOutputHelper _out;

    public TempdbAllocationPageCensusTests(ITestOutputHelper output) => _out = output;

    // ── The expected sets, derived from THE truth table ─────────────────────────────────────────────

    private static readonly int[] Pages = MeasuredPages.Keys.OrderBy(p => p).ToArray();

    private static SortedSet<int> PagesOf(Func<MeasuredPageType, bool> keep) =>
        new(MeasuredPages.Where(kv => keep(kv.Value)).Select(kv => kv.Key));

    private static readonly (string Name, SortedSet<int> Set)[] Classes =
    {
        ("ALL", PagesOf(IsAllocationPage)),
        ("PFS", PagesOf(t => t == MeasuredPageType.Pfs)),
        ("GAM", PagesOf(t => t == MeasuredPageType.Gam)),
        ("SGAM", PagesOf(t => t == MeasuredPageType.Sgam)),
    };

    private static SortedSet<int> All => Classes[0].Set;

    private const string BpFile = @"scripts\Check_BP_Servers.sql";
    private const string SpTriageFile = @"scripts\SQLDBA.ORG.sp_triage.sql";
    private const string AlertFile = @"Config\alert-definitions.json";

    /// <summary>
    /// THE EXEMPTION (ruling R1 of lane tempdb-page-twins): one entry, and the size is asserted. The exempted
    /// file must keep at least one FAILING site, so an upstream BPCheck that fixes it forces the entry out.
    /// </summary>
    private static readonly (string File, string Reason)[] Exempt =
    {
        (BpFile, "vendored Microsoft BPCheck, unmodified since import c3e91cd2, Enabled false; recorded by lane tempdb-page-twins, not fixed"),
    };

    /// <summary>
    /// The TRIPWIRE allow-list: (file, why). Measured EMPTY on 2026-10-08 (no product .cs or .razor file, no
    /// unparsed shipped .sql and no unparsable Config string holds either constant). Its size is asserted, so
    /// an entry is a ruling, never a silent widening.
    /// </summary>
    private static readonly (string File, string Reason)[] TripwireAllowed = Array.Empty<(string, string)>();

    // ── 1. Every shipped copy ───────────────────────────────────────────────────────────────────────

    [Fact]
    public void Every_shipped_copy_classifies_the_measured_pages_as_sys_dm_db_page_info_did()
    {
        var r = Scan.Value;
        Print(r);
        var offenders = r.Sites.Where(s => s.Problems.Count > 0 && !IsExempt(s.File)).Select(Describe)
            .Concat(r.Structural.Where(f => !IsExempt(f.File)).Select(f => $"{f.File} {f.Where}: {f.Message}"))
            .ToList();
        Assert.True(offenders.Count == 0,
            "A shipped copy of the tempdb allocation-page predicate does not classify the measured pages as "
            + $"sys.dm_db_page_info did. Expected {Expected()}; page 0 is the file header, 4, 8089, 16177 and "
            + "511230-511236 are ordinary pages:\n  " + string.Join("\n  ", offenders));
    }

    // ── 2. Non-vacuity: the census sees the copies it was written for ───────────────────────────────

    [Fact]
    public void The_census_finds_the_alert_the_two_sp_triage_cases_and_the_BPCheck_case()
    {
        var r = Scan.Value;
        Print(r);
        Assert.Equal(ShippedSqlOperatorCensusTests.ShippedSqlFiles().Count - ShippedSqlOperatorCensusTests.Unparseable.Length, r.SqlParsed);
        Assert.True(r.JsonFiles > 0 && r.JsonParsed > 0 && r.SourceFiles > 0,
            $"the census read {r.JsonFiles} JSON files, parsed {r.JsonParsed} strings and scanned {r.SourceFiles} product sources");

        var alertPath = AlertQueryPath();
        var alert = r.Sites.Where(s => s.File == AlertFile && s.Where.StartsWith(alertPath + " ", StringComparison.Ordinal)).ToList();
        Assert.True(alert.Count == 1 && alert[0].Kind == "predicate",
            $"expected ONE predicate site at {AlertFile} {alertPath} (tempdb_contention), found {alert.Count}");
        Assert.True(alert[0].Selected is { } sel && sel.SetEquals(All),
            $"tempdb_contention must select ALL {Show(All)}; it selects {(alert[0].Selected is null ? "(not evaluated)" : Show(alert[0].Selected!))}: "
            + string.Join("; ", alert[0].Problems));

        var lines = File.ReadAllLines(Path.Combine(FrkContractTests.RepoRoot(), SpTriageFile));
        var latches = Enumerable.Range(0, lines.Length).Where(i => lines[i].Contains("'Latches in TempDB'", StringComparison.Ordinal)).ToList();
        Assert.True(latches.Count == 1, $"{SpTriageFile}: expected one 'Latches in TempDB' line, found {latches.Count}");
        var at = latches[0] + 1;
        var spt = r.Sites.Where(s => s.File == SpTriageFile).ToList();
        Assert.True(spt.Count == 2 && spt.All(s => s.Kind == "CASE" && s.Line > at && s.Line < at + 40),
            $"{SpTriageFile}: expected the severity CASE and the label CASE of the 'Latches in TempDB' section (line {at}), found: "
            + string.Join("; ", spt.Select(s => $"{s.Kind} at line {s.Line}")));

        var bp = r.Sites.Where(s => s.File == BpFile).ToList();
        Assert.True(bp.Count == 1 && bp[0].Kind == "CASE", $"{BpFile}: expected one CASE site, found {bp.Count}");
    }

    // ── 3. The exemption ────────────────────────────────────────────────────────────────────────────

    [Fact]
    public void The_one_vendored_exemption_is_the_only_one_and_still_fails()
    {
        // INV-E: the exemption by VALUE. The ruled entry is written out here a SECOND time, on purpose: it must never
        // share a constant with Exempt, or an edit to the entry would edit this check with it.
        var ruled = (File: @"scripts\Check_BP_Servers.sql",
                     Reason: "vendored Microsoft BPCheck, unmodified since import c3e91cd2, Enabled false; recorded by lane tempdb-page-twins, not fixed");
        Assert.True(Exempt.Length == 1 && Exempt[0] == ruled,
            $"INV-E: the exemption list must be exactly the ruled entry ({ruled.File}, \"{ruled.Reason}\"); it holds "
            + $"{Exempt.Length}: " + string.Join("; ", Exempt.Select(e => $"({e.File}, \"{e.Reason}\")"))
            + ". An entry is a ruling, never a silent edit.");
        Assert.True(Exempt.Length == 1,
            $"the exemption list holds {Exempt.Length} entries, not the one ruled (R1: the vendored BPCheck). An entry is a "
            + "ruling, never a silent edit.");
        var r = Scan.Value;
        foreach (var (file, reason) in Exempt)
        {
            var failing = r.Sites.Count(s => s.File.Equals(file, StringComparison.OrdinalIgnoreCase) && s.Problems.Count > 0)
                          + r.Structural.Count(f => f.File.Equals(file, StringComparison.OrdinalIgnoreCase));
            Assert.True(failing > 0, $"{file} is exempt ({reason}) but has no failing site any more: remove the exemption.");
        }
    }

    // ── 4. The tripwire (characters) ────────────────────────────────────────────────────────────────

    [Fact]
    public void No_unparsed_text_or_product_source_holds_an_allocation_constant()
    {
        Assert.True(TripwireAllowed.Length == 0,
            $"the tripwire allow-list holds {TripwireAllowed.Length} entries; it was measured empty on 2026-10-08. An entry is a ruling.");
        var r = Scan.Value;
        Assert.True(r.SourceFiles > 0, "the tripwire scanned no product source file");
        Assert.True(r.Tripwire.Count == 0,
            "TRIPWIRE (a CHARACTER match, not structure): 8088 or 511232 appears where the census cannot parse it. Put the SQL "
            + "in a shipped .sql or a Config string the census parses, or allow-list it with a reason:\n  "
            + string.Join("\n  ", r.Tripwire.Select(f => $"{f.File} {f.Where}: {f.Message}")));
    }

    // ── 5. The evaluator against SQL Server (P6) ────────────────────────────────────────────────────

    // The CASE blocks the 2026-10-08 probe ran on .\NEW2022, as string constants: BPCheck lines 8262-8266
    // (the alias comma dropped) and sp_triage lines 2571-2583, both at dev d2565b74 (sp_triage BEFORE this
    // lane's fix), and the alert's shape as the probe wrote it. Whitespace differs; tokens do not.
    private const string ProbeBpCase =
        "CASE WHEN owt.pageid = 1 OR owt.pageid % 8088 = 0 THEN 'Is_PFS_Page'\n"
        + "  WHEN owt.pageid = 2 OR owt.pageid % 511232 = 0 THEN 'Is_GAM_Page'\n"
        + "  WHEN owt.pageid = 3 OR (owt.pageid - 1) % 511232 = 0 THEN 'Is_SGAM_Page'\n"
        + "  WHEN owt.pageid IS NULL THEN NULL\n"
        + "  ELSE 'Is_not_PFS_GAM_SGAM_page' END";

    private const string ProbePage =
        "Cast(Right(resource_description, Len(resource_description) - Charindex(':', resource_description, 3)) As Int)";

    private const string ProbeSptSeverity =
        "Case\n"
        + "  WHEN " + ProbePage + " - 1 % 8088 = 0 Then @Result_Warning\n"
        + "  WHEN " + ProbePage + " - 2 % 511232 = 0 Then @Result_Warning\n"
        + "  WHEN " + ProbePage + " - 3 % 511232 = 0 Then @Result_Warning\n"
        + "  ELSE @Result_Good\n"
        + "  End";

    private const string ProbeSptLabel =
        "CONVERT([VARCHAR](200), Case\n"
        + "  WHEN " + ProbePage + " - 1 % 8088 = 0 Then 'Is PFS Page'\n"
        + "  WHEN " + ProbePage + " - 2 % 511232 = 0 Then 'Is GAM Page'\n"
        + "  WHEN " + ProbePage + " - 3 % 511232 = 0 Then 'Is SGAM Page'\n"
        + "  ELSE 'Is Not PFS, GAM, or SGAM page'\n"
        + "  End\n"
        + "  )";

    private const string ProbeAlertShape =
        "CASE WHEN (p.pg > 0 AND (p.pg = 1 OR p.pg % 8088 = 0 OR p.pg = 2 OR p.pg % 511232 = 0 OR p.pg = 3 OR p.pg % 511232 = 1)) THEN 1 ELSE 0 END";

    // probe.out's 13 data rows, verbatim: pg|measured|rd|blocked_spid_res_type|spt_severity|spt_label|alert_shape
    private static readonly string[] ProbeRows =
    {
        "0|FILEHEADER|2:1:0|Is_PFS_Page|1|Is Not PFS, GAM, or SGAM page|0",
        "1|PFS|2:1:1|Is_PFS_Page|3|Is PFS Page|1",
        "2|GAM|2:1:2|Is_GAM_Page|3|Is GAM Page|1",
        "3|SGAM|2:1:3|Is_SGAM_Page|3|Is SGAM Page|1",
        "8088|PFS|2:1:8088|Is_PFS_Page|1|Is Not PFS, GAM, or SGAM page|1",
        "16176|PFS|2:1:16176|Is_PFS_Page|1|Is Not PFS, GAM, or SGAM page|1",
        "511230|-|2:1:511230|Is_not_PFS_GAM_SGAM_page|1|Is Not PFS, GAM, or SGAM page|0",
        "511231|-|2:1:511231|Is_not_PFS_GAM_SGAM_page|1|Is Not PFS, GAM, or SGAM page|0",
        "511232|GAM|2:1:511232|Is_GAM_Page|1|Is Not PFS, GAM, or SGAM page|1",
        "511233|SGAM|2:1:511233|Is_SGAM_Page|1|Is Not PFS, GAM, or SGAM page|1",
        "511234|-|2:1:511234|Is_not_PFS_GAM_SGAM_page|1|Is Not PFS, GAM, or SGAM page|0",
        "511235|-|2:1:511235|Is_not_PFS_GAM_SGAM_page|1|Is Not PFS, GAM, or SGAM page|0",
        "511236|-|2:1:511236|Is_not_PFS_GAM_SGAM_page|1|Is Not PFS, GAM, or SGAM page|0",
    };

    [Fact]
    public void Evaluator_matches_the_live_probe()
    {
        // the probe declared these as sp_triage lines 222-234 set them
        var vars = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["@Result_Good"] = "1", ["@Result_Warning"] = "3" };
        var columns = new[] { ProbeBpCase, ProbeSptSeverity, ProbeSptLabel, ProbeAlertShape }
            .Select(c => SingleCaseSite("SELECT " + c + " AS x FROM t;")).ToArray();

        Assert.Equal(13, ProbeRows.Length);
        foreach (var row in ProbeRows)
        {
            var f = row.Split('|');
            var pg = int.Parse(f[0], CultureInfo.InvariantCulture);
            var got = columns.Select(s => CaseValue((SearchedCaseExpression)s.Node, s.PageExpr!, pg, vars) ?? "NULL").ToArray();
            Assert.Equal(new[] { f[3], f[4], f[5], f[6] }, got);
        }

        // and the census's verdict on the three pre-fix copies: each fails, for the reason the probe showed
        Assert.Contains(columns[0].Problems, p => p.Contains("first-matches {0, 1, 8088, 16176}", StringComparison.Ordinal));
        Assert.Contains(columns[0].Problems, p => p.Contains("offset form", StringComparison.Ordinal));
        Assert.Contains(columns[1].Problems, p => p.Contains("precedence trap", StringComparison.Ordinal));
        Assert.Contains(columns[2].Problems, p => p.Contains("precedence trap", StringComparison.Ordinal));
        Assert.Empty(columns[3].Problems);   // the alert's shape: one WHEN, selects ALL
    }

    private static Site SingleCaseSite(string sql)
    {
        var fragment = Parse(sql, out var errors);
        Assert.True(errors.Count == 0, $"the probe snippet does not parse: {errors.FirstOrDefault()?.Message}\n{sql}");
        var sites = new List<Site>();
        var findings = new List<Finding>();
        Analyze("probe", "", fragment, sites, findings);
        Assert.Empty(findings);
        Assert.True(sites.Count == 1 && sites[0].Kind == "CASE" && sites[0].PageExpr is not null, $"expected one CASE site in:\n{sql}");
        return sites[0];
    }

    // ── 6. The census refuses each known wrong shape, and passes the right ones ─────────────────────

    [Theory]
    [InlineData("SELECT 1 FROM p WHERE p.pg % 8088 = 0", "selects {0, 8088, 16176}")]                                   // page 0
    [InlineData("SELECT 1 FROM p WHERE p.pg > 0 AND (p.pg = 1 OR p.pg % 8088 = 1)", "selects {1, 8089, 16177}")]         // the over-match
    [InlineData("SELECT CASE WHEN p.pg - 1 % 8088 = 0 THEN 'Is PFS Page' END FROM p", "precedence trap")]
    [InlineData("SELECT 1 FROM p WHERE p.pg > 0 AND (p.pg = 3 OR (p.pg - 1) % 511232 = 0)", "offset form")]
    [InlineData("SELECT 1 FROM p WHERE p.pg > 0 AND (p.pg = 2 OR (p.pg - 2) % 511232 = 0)", "selects {2, 511234}")]    // 2026-08-28
    [InlineData("SELECT p.pg % 8088 AS x FROM p", "unsupported context")]
    [InlineData("SET @x = @pg % 511232", "unsupported context")]
    [InlineData("SELECT 1 FROM p WHERE p.pg = 8088", "orphan allocation constant")]
    [InlineData("SELECT 1 FROM p WHERE p.pg > 0 AND (p.pg IN (1, 2) OR p.pg % 8088 = 0)", "cannot evaluate")]
    [InlineData("SELECT 1 FROM p WHERE p.pg > 0 AND (q.pg = 1 OR p.pg % 8088 = 0 OR q.pg % 8088 = 0)", "different page expressions")]
    [InlineData("SELECT CASE WHEN p.pg > 0 AND (p.pg = 2 OR p.pg % 511232 = 0) THEN 'Is SGAM Page' END FROM p", "is labelled SGAM")]
    [InlineData("SELECT 1 FROM p WHERE CASE WHEN p.pg > 0 AND (p.pg = 1 OR p.pg % 8088 = 0) THEN 1 ELSE 0 END = 1", "together select {1, 8088, 16176}")]
    [InlineData("SELECT 1 FROM p WHERE w.x LIKE '2:%' AND p.pg IS NOT NULL AND (p.pg > 0 AND (p.pg = 1 OR p.pg % 8088 = 0 OR p.pg = 2 OR p.pg % 511232 = 0 OR p.pg = 3 OR p.pg % 511232 = 1))", "")]
    [InlineData("SELECT CASE WHEN p.pg > 0 AND (p.pg = 1 OR p.pg % 8088 = 0) THEN 'Is PFS Page' WHEN p.pg > 0 AND (p.pg = 2 OR p.pg % 511232 = 0) THEN 'Is GAM Page' WHEN p.pg > 0 AND (p.pg = 3 OR p.pg % 511232 = 1) THEN 'Is SGAM Page' ELSE 'Is Not PFS, GAM, or SGAM page' END FROM p", "")]
    [InlineData("IF EXISTS (SELECT 1 FROM p WHERE p.pg > 0 AND (p.pg = 2 OR p.pg % (511232) = 0)) PRINT 'gam'", "")]
    // INV-C, what a CASE returns (one row per clause; (a) cannot fail alone, because (c) then fails too)
    [InlineData("SELECT CASE WHEN p.pg = 1 THEN 'X' WHEN p.pg > 0 AND (p.pg = 1 OR p.pg % 8088 = 0) THEN 'Y' WHEN p.pg > 0 AND (p.pg = 2 OR p.pg % 511232 = 0) THEN 'Z' WHEN p.pg > 0 AND (p.pg = 3 OR p.pg % 511232 = 1) THEN 'W' ELSE 'N' END FROM p", "INV-C(a)")]
    [InlineData("SELECT CASE WHEN p.pg = 0 THEN 'X' WHEN p.pg > 0 AND (p.pg = 1 OR p.pg % 8088 = 0 OR p.pg = 2 OR p.pg % 511232 = 0 OR p.pg = 3 OR p.pg % 511232 = 1) THEN 'X' ELSE 'Y' END FROM p", "INV-C(b)")]
    [InlineData("SELECT CASE WHEN p.pg > 0 AND (p.pg = 1 OR p.pg % 8088 = 0) THEN 'X' WHEN p.pg > 0 AND (p.pg = 2 OR p.pg % 511232 = 0) THEN 'X' WHEN p.pg > 0 AND (p.pg = 3 OR p.pg % 511232 = 1) THEN 'Y' ELSE 'N' END FROM p", "INV-C(c)")]
    [InlineData("SELECT CASE WHEN p.pg > 0 AND (p.pg = 1 OR p.pg % 8088 = 0) THEN 'Is PFS Page' WHEN p.pg > 0 AND (p.pg = 2 OR p.pg % 511232 = 0) THEN 'Is GAM Page' WHEN p.pg > 0 AND (p.pg = 3 OR p.pg % 511232 = 1) THEN 'Is SGAM Page' ELSE 'Is Not PFS page' END FROM p", "INV-C(d)")]   // fails safe, by design
    [InlineData("SELECT CASE WHEN p.pg > 0 AND (p.pg = 1 OR p.pg % 8088 = 0 OR p.pg = 2 OR p.pg % 511232 = 0 OR p.pg = 3 OR p.pg % 511232 = 1) THEN @Result_Good ELSE @Result_Warning END FROM p", "INV-C(e)")]   // the swap
    [InlineData("SELECT CASE WHEN p.pg > 0 AND (p.pg = 1 OR p.pg % 8088 = 0 OR p.pg = 2 OR p.pg % 511232 = 0 OR p.pg = 3 OR p.pg % 511232 = 1) THEN @Result_Warning ELSE @Result_ReallyBad END FROM p", "flag word 'bad'")]
    [InlineData("SELECT CASE WHEN p.pg > 0 AND (p.pg = 1 OR p.pg % 8088 = 0 OR p.pg = 2 OR p.pg % 511232 = 0 OR p.pg = 3 OR p.pg % 511232 = 1) THEN @Result_Warning ELSE @Result_Good END FROM p", "")]   // a right grade CASE
    [InlineData("SELECT CASE WHEN p.pg > 0 AND (p.pg = 1 OR p.pg % 8088 = 0) THEN 'Is PFS Page' WHEN p.pg > 0 AND (p.pg = 2 OR p.pg % 511232 = 0) THEN 'Is GAM Page' WHEN p.pg > 0 AND (p.pg = 3 OR p.pg % 511232 = 1) THEN 'Is SGAM Page' END FROM p", "")]   // no ELSE: NULL
    // INV-N, context polarity
    [InlineData("SELECT 1 FROM p WHERE p.pg > 0 AND (p.pg = 1 OR p.pg % 8088 = 0) OR NOT (w.x NOT LIKE 'PAGE%' OR p.pg <> 0)", "cannot evaluate: a context condition under NOT")]
    [InlineData("SELECT 1 FROM p WHERE p.pg > 0 AND (p.pg = 1 OR p.pg % 8088 = 0) AND NOT (NOT (w.x LIKE 'A%' OR p.pg = 0))", "cannot evaluate: a context condition under NOT")]   // a double NOT
    [InlineData("SELECT CASE WHEN w.x LIKE 'PAGEIOLATCH%' AND p.pg = 0 THEN @Result_Good WHEN p.pg = 1 OR p.pg % 8088 = 0 OR p.pg = 2 OR p.pg % 511232 = 0 OR p.pg = 3 OR p.pg % 511232 = 1 THEN @Result_Warning ELSE @Result_Good END FROM p", "cannot evaluate: a context condition in a WHEN that a later WHEN depends on")]
    [InlineData("SELECT 1 FROM p WHERE NOT EXISTS (SELECT 1 FROM q) AND w.x NOT LIKE 'A%' AND p.pg > 0 AND (p.pg = 1 OR p.pg % 8088 = 0)", "")]   // NOT inside the leaf is positive
    public void The_census_refuses_each_known_wrong_shape_and_passes_the_right_ones(string sql, string expected)
    {
        var fragment = Parse(sql, out var errors);
        Assert.True(errors.Count == 0, $"the snippet does not parse: {errors.FirstOrDefault()?.Message}");
        var sites = new List<Site>();
        var findings = new List<Finding>();
        Analyze("snippet", "", fragment, sites, findings);
        var problems = sites.SelectMany(s => s.Problems).Concat(findings.Select(f => f.Message)).ToList();
        foreach (var s in sites) _out.WriteLine(Describe(s));
        foreach (var f in findings) _out.WriteLine(f.Message);
        if (expected.Length == 0)
            Assert.True(problems.Count == 0 && sites.Count == 1, $"expected one passing site, got {sites.Count} sites:\n  " + string.Join("\n  ", problems));
        else
            Assert.True(problems.Any(p => p.Contains(expected, StringComparison.Ordinal)),
                $"expected a problem containing '{expected}', got:\n  " + string.Join("\n  ", problems));

        // a row written for one INV-C clause fires no other INV-C clause, except (c) beside (a): a failing (a) fails (c)
        if (expected.StartsWith("INV-C(", StringComparison.Ordinal))
        {
            var others = problems.Select(p => Regex.Match(p, @"INV-C\([a-e]\)").Value)
                .Where(tag => tag.Length > 0 && tag != expected && !(expected == "INV-C(a)" && tag == "INV-C(c)")).Distinct().ToList();
            Assert.True(others.Count == 0, $"the row for {expected} also fires {string.Join(", ", others)}:\n  " + string.Join("\n  ", problems));
        }
    }

    // ════════════════════════════════════════════════════════════════════════════════════════════════
    // THE SCAN
    // ════════════════════════════════════════════════════════════════════════════════════════════════

    internal sealed class Site
    {
        public string File = "";
        public string Where = "";
        public int Line;
        public string Kind = "";                // "CASE" or "predicate"
        public TSqlFragment Node = null!;       // the SearchedCaseExpression, or the predicate's condition
        public string Text = "";
        public string? PageExpr;
        public SortedSet<int>? Selected;        // a predicate site's selection
        public readonly List<string> Problems = new();
        public readonly List<string> Notes = new();
    }

    internal sealed record Finding(string File, string Where, string Message);

    private sealed class ScanResult
    {
        public readonly List<Site> Sites = new();
        public readonly List<Finding> Structural = new();   // orphan constants, unsupported contexts, parse failures
        public readonly List<Finding> Tripwire = new();
        public int SqlFiles, SqlParsed, SqlWalked, JsonFiles, JsonPercentStrings, JsonDigitStrings, JsonParsed, SourceFiles;
    }

    private static readonly Lazy<ScanResult> Scan = new(RunScan);

    private static readonly Regex Constant = new(@"\b(8088|511232)\b", RegexOptions.CultureInvariant);

    private static bool MayHoldConstant(string text) =>
        text.Contains("8088", StringComparison.Ordinal) || text.Contains("511232", StringComparison.Ordinal);

    private static bool IsExempt(string file) => Exempt.Any(e => e.File.Equals(file, StringComparison.OrdinalIgnoreCase));

    private static ScanResult RunScan()
    {
        var r = new ScanResult();
        var repo = FrkContractTests.RepoRoot();

        // (a) every shipped .sql, from the MSBuild item tree
        foreach (var file in ShippedSqlOperatorCensusTests.ShippedSqlFiles())
        {
            r.SqlFiles++;
            var text = File.ReadAllText(Path.Combine(repo, file));
            if (ShippedSqlOperatorCensusTests.Unparseable.Any(u => u.File.Equals(file, StringComparison.OrdinalIgnoreCase)))
            {
                Tripwire(r, file, "unparsed shipped .sql", text);
                continue;
            }
            var fragment = Parse(text, out var errors);
            if (errors.Count > 0)
            {
                r.Structural.Add(new(file, $"line {errors[0].Line}", $"does not parse ({errors.Count} errors: {errors[0].Message})"));
                continue;
            }
            r.SqlParsed++;
            // A text holding neither digit string cannot hold the literal 8088 or 511232, so its tree has no
            // modulo node and no orphan. It was parsed all the same (zero errors required, above).
            if (!MayHoldConstant(text)) continue;
            r.SqlWalked++;
            Analyze(file, "", fragment, r.Sites, r.Structural);
        }

        // (b) every string in every Config JSON file, walked as a JSON tree
        var options = new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true };
        foreach (var path in Directory.EnumerateFiles(Path.Combine(repo, "Config"), "*.json", SearchOption.AllDirectories)
                     .OrderBy(p => p, StringComparer.OrdinalIgnoreCase))
        {
            var rel = Path.GetRelativePath(repo, path);
            r.JsonFiles++;
            using var doc = JsonDocument.Parse(File.ReadAllText(path), options);
            foreach (var (jsonPath, value) in Strings(doc.RootElement, "$"))
            {
                // INV-J: a modulo cannot be written without '%', nor any other use of 8088 or 511232 without the
                // digits, so a string holding neither is the only kind skipped.
                var percent = value.Contains('%');
                if (!percent && !MayHoldConstant(value)) continue;
                if (percent) r.JsonPercentStrings++; else r.JsonDigitStrings++;
                var at = jsonPath + (percent ? "" : " (no '%', parsed by INV-J)");
                var fragment = Parse(value, out var errors);
                if (errors.Count > 0)
                {
                    Tripwire(r, rel, at + " (not T-SQL)", value);
                    continue;
                }
                r.JsonParsed++;
                if (MayHoldConstant(value)) Analyze(rel, at + " ", fragment, r.Sites, r.Structural);
            }
        }

        // (c) product C# and Razor: the tripwire only
        foreach (var path in ProductSources(repo, repo))
        {
            r.SourceFiles++;
            Tripwire(r, Path.GetRelativePath(repo, path), "product source", File.ReadAllText(path));
        }

        r.Sites.Sort((a, b) => string.CompareOrdinal(a.File + "|" + a.Where.PadLeft(40), b.File + "|" + b.Where.PadLeft(40)));
        return r;
    }

    private static void Tripwire(ScanResult r, string file, string what, string text)
    {
        if (!MayHoldConstant(text) || TripwireAllowed.Any(a => a.File.Equals(file, StringComparison.OrdinalIgnoreCase))) return;
        var lines = text.Split('\n');
        for (var i = 0; i < lines.Length; i++)
            if (Constant.IsMatch(lines[i]))
                r.Tripwire.Add(new(file, $"{what} line {i + 1}", Clip(lines[i].Trim())));
    }

    private static IEnumerable<string> ProductSources(string repo, string dir)
    {
        foreach (var f in Directory.EnumerateFiles(dir))
            if (f.EndsWith(".cs", StringComparison.OrdinalIgnoreCase) || f.EndsWith(".razor", StringComparison.OrdinalIgnoreCase))
                yield return f;
        foreach (var d in Directory.EnumerateDirectories(dir))
        {
            var name = Path.GetFileName(d);
            if (name.StartsWith('.') || name.Equals("bin", StringComparison.OrdinalIgnoreCase) || name.Equals("obj", StringComparison.OrdinalIgnoreCase)) continue;
            if (string.Equals(Path.GetFullPath(dir).TrimEnd('\\', '/'), Path.GetFullPath(repo).TrimEnd('\\', '/'), StringComparison.OrdinalIgnoreCase)
                && name.Equals("Tests", StringComparison.OrdinalIgnoreCase)) continue;
            foreach (var f in ProductSources(repo, d)) yield return f;
        }
    }

    private static IEnumerable<(string Path, string Value)> Strings(JsonElement e, string path)
    {
        switch (e.ValueKind)
        {
            case JsonValueKind.Object:
                foreach (var p in e.EnumerateObject())
                    foreach (var x in Strings(p.Value, path + "." + p.Name)) yield return x;
                break;
            case JsonValueKind.Array:
                var i = 0;
                foreach (var item in e.EnumerateArray())
                    foreach (var x in Strings(item, $"{path}[{i++}]")) yield return x;
                break;
            case JsonValueKind.String:
                yield return (path, e.GetString()!);
                break;
        }
    }

    private static string AlertQueryPath()
    {
        using var doc = JsonDocument.Parse(File.ReadAllText(Path.Combine(FrkContractTests.RepoRoot(), AlertFile)));
        var alerts = doc.RootElement.EnumerateObject().Single(p => p.Name.Equals("alerts", StringComparison.OrdinalIgnoreCase));
        var i = 0;
        foreach (var a in alerts.Value.EnumerateArray())
        {
            var id = a.EnumerateObject().FirstOrDefault(p => p.Name.Equals("id", StringComparison.OrdinalIgnoreCase));
            if (id.Value.ValueKind == JsonValueKind.String && id.Value.GetString() == "tempdb_contention")
            {
                var q = a.EnumerateObject().Single(p => p.Name.Equals("query", StringComparison.OrdinalIgnoreCase));
                return $"$.{alerts.Name}[{i}].{q.Name}";
            }
            i++;
        }
        throw new InvalidOperationException("no tempdb_contention alert in " + AlertFile);
    }

    private static TSqlFragment Parse(string text, out IList<ParseError> errors) =>
        new TSql160Parser(initialQuotedIdentifiers: true).Parse(new StringReader(text), out errors);

    // ════════════════════════════════════════════════════════════════════════════════════════════════
    // THE ANALYSIS: sites from the syntax tree, then the evaluator
    // ════════════════════════════════════════════════════════════════════════════════════════════════

    /// <summary>The syntax tree with parent links: ScriptDom keeps none, so children are read from every public
    /// property whose type is a fragment or a list of fragments (the property name is kept, so a WHEN condition
    /// is told from a THEN value, and an IF's predicate from its body).</summary>
    private sealed class Tree
    {
        public readonly List<TSqlFragment> Nodes = new();
        public readonly List<int> Parent = new();
        public readonly List<string> Prop = new();
        public readonly List<int> Constants = new();

        public Tree(TSqlFragment root)
        {
            var seen = new HashSet<TSqlFragment>(ReferenceEqualityComparer.Instance);
            var stack = new Stack<(TSqlFragment F, int Parent, string Prop)>();
            stack.Push((root, -1, ""));
            while (stack.Count > 0)
            {
                var (f, parent, prop) = stack.Pop();
                if (!seen.Add(f)) continue;
                var i = Nodes.Count;
                Nodes.Add(f); Parent.Add(parent); Prop.Add(prop);
                if (IsAllocationConstant(f)) Constants.Add(i);
                foreach (var (name, child) in Children(f)) stack.Push((child, i, name));
            }
        }
    }

    private static readonly ConcurrentDictionary<Type, PropertyInfo[]> ChildProperties = new();

    private static IEnumerable<(string Prop, TSqlFragment Child)> Children(TSqlFragment f)
    {
        var props = ChildProperties.GetOrAdd(f.GetType(), t => t.GetProperties(BindingFlags.Public | BindingFlags.Instance)
            .Where(p => p.GetIndexParameters().Length == 0 && p.Name != nameof(TSqlFragment.ScriptTokenStream)
                        && (typeof(TSqlFragment).IsAssignableFrom(p.PropertyType)
                            || (p.PropertyType.IsGenericType && p.PropertyType.GetGenericArguments().Length == 1
                                && typeof(TSqlFragment).IsAssignableFrom(p.PropertyType.GetGenericArguments()[0])
                                && typeof(IEnumerable).IsAssignableFrom(p.PropertyType))))
            .ToArray());
        foreach (var p in props)
        {
            var v = p.GetValue(f);
            if (v is TSqlFragment one) yield return (p.Name, one);
            else if (v is IEnumerable many)
                foreach (var x in many)
                    if (x is TSqlFragment c) yield return (p.Name, c);
        }
    }

    private static bool IsAllocationConstant(TSqlFragment f) => f is IntegerLiteral or NumericLiteral
        && decimal.TryParse(((Literal)f).Value, NumberStyles.Number, CultureInfo.InvariantCulture, out var d) && (d == 8088m || d == 511232m);

    internal static void Analyze(string file, string where, TSqlFragment root, List<Site> sites, List<Finding> findings)
    {
        var tree = new Tree(root);
        var bySite = new Dictionary<TSqlFragment, (Site Site, List<int> Mods)>(ReferenceEqualityComparer.Instance);
        foreach (var i in tree.Constants.OrderBy(i => tree.Nodes[i].StartOffset))
        {
            var literal = tree.Nodes[i];
            var up = i;
            while (tree.Parent[up] >= 0 && tree.Nodes[tree.Parent[up]] is ParenthesisExpression) up = tree.Parent[up];
            var p = tree.Parent[up];
            if (p < 0 || tree.Nodes[p] is not BinaryExpression { BinaryExpressionType: BinaryExpressionType.Modulo } mod
                || tree.Prop[up] != nameof(BinaryExpression.SecondExpression))
            {
                findings.Add(new(file, $"{where}line {literal.StartLine}",
                    $"orphan allocation constant {Display(literal)} in '{Display(p < 0 ? literal : tree.Nodes[p])}': 8088 and 511232 may "
                    + "appear only as the divisor of a modulo, so that every use is a site this census evaluates"));
                continue;
            }
            var (kind, key) = RootOf(tree, p);
            if (kind is null)
            {
                findings.Add(new(file, $"{where}line {mod.StartLine}",
                    $"unsupported context: '{Display(mod)}' is not inside a CASE WHEN, WHERE, ON, HAVING, IF, WHILE or IIF condition, "
                    + "so the census cannot tell which pages it selects. Test the page inside a condition."));
                continue;
            }
            if (!bySite.TryGetValue(key!, out var entry))
            {
                entry = (new Site
                {
                    File = file, Where = $"{where}line {key!.StartLine}", Line = key.StartLine, Kind = kind, Node = key, Text = Clip(Display(key)),
                }, new List<int>());
                bySite[key] = entry;
                sites.Add(entry.Site);
            }
            entry.Mods.Add(p);
        }
        foreach (var (site, mods) in bySite.Values) Judge(tree, site, mods);
    }

    /// <summary>The FIRST root met walking up from a modulo node decides its site.</summary>
    private static (string? Kind, TSqlFragment? Key) RootOf(Tree t, int i)
    {
        for (var c = i; t.Parent[c] >= 0; c = t.Parent[c])
        {
            var parent = t.Nodes[t.Parent[c]];
            var prop = t.Prop[c];
            if (parent is SearchedWhenClause && prop == nameof(SearchedWhenClause.WhenExpression))
                return ("CASE", t.Nodes[t.Parent[t.Parent[c]]]);
            if ((parent is WhereClause && prop == nameof(WhereClause.SearchCondition))
                || (parent is QualifiedJoin && prop == nameof(QualifiedJoin.SearchCondition))
                || (parent is HavingClause && prop == nameof(HavingClause.SearchCondition))
                || (parent is IfStatement && prop == nameof(IfStatement.Predicate))
                || (parent is WhileStatement && prop == nameof(WhileStatement.Predicate))
                || (parent is IIfCall && prop == nameof(IIfCall.Predicate)))
                return ("predicate", t.Nodes[c]);
        }
        return (null, null);
    }

    private static void Judge(Tree t, Site site, List<int> mods)
    {
        var expressions = new List<string>();
        foreach (var i in mods)
        {
            var mod = (BinaryExpression)t.Nodes[i];
            var divisor = Display(Strip(mod.SecondExpression));

            // the page expression: the one non-literal leaf of the comparison operand that holds the modulo
            var top = i;
            while (t.Parent[top] >= 0 && t.Nodes[t.Parent[top]] is BinaryExpression or UnaryExpression or ParenthesisExpression) top = t.Parent[top];
            var leaves = new List<ScalarExpression>();
            Leaves((ScalarExpression)t.Nodes[top], leaves);
            var distinct = leaves.Select(Norm).Distinct().ToList();
            if (distinct.Count != 1)
            {
                site.Problems.Add($"line {mod.StartLine}: '{Display(t.Nodes[top])}' has {distinct.Count} page expressions"
                                  + (distinct.Count == 0 ? " (every operand is a literal)" : ": " + string.Join(" | ", distinct)));
                continue;
            }
            var page = distinct[0];
            expressions.Add(page);

            // the shape, checked separately: the modulo's own left operand must BE the page expression
            var left = Strip(mod.FirstExpression);
            if (Norm(left) != page)
                site.Problems.Add(IsLiteral(left)
                    ? $"line {mod.StartLine}: precedence trap: in '{Display(t.Nodes[top])}' the modulo's left operand is the literal "
                      + $"{Display(left)}, because % binds tighter than + and -. Write '<page> % {divisor}'."
                    : $"line {mod.StartLine}: offset form (refused even where it is right): the modulo's left operand is "
                      + $"'{Display(left)}', not the page expression. Write '<page> % {divisor} = k'.");
        }

        var pages = expressions.Distinct().ToList();
        if (pages.Count > 1) site.Problems.Add($"{pages.Count} different page expressions in one site: {string.Join(" | ", pages)}");
        if (pages.Count == 0) { site.Problems.Add("no page expression could be bound, so the site was not evaluated"); return; }
        site.PageExpr = pages[0];

        try
        {
            if (site.Kind == "predicate") JudgePredicate(site, (BooleanExpression)site.Node);
            else JudgeCase(t, site, (SearchedCaseExpression)site.Node, mods);
        }
        catch (CannotEvaluate e)
        {
            site.Problems.Add("cannot evaluate: " + e.Message);
        }
    }

    private static void JudgePredicate(Site site, BooleanExpression condition)
    {
        var selected = new SortedSet<int>(Pages.Where(pg => Bool(condition, site.PageExpr!, pg)));
        site.Selected = selected;
        var cls = ClassOf(selected);
        site.Notes.Add($"selects {Show(selected)}" + (cls is null ? "" : " = " + cls));
        if (cls is null) site.Problems.Add($"selects {Show(selected)}; expected exactly one of {Expected()}");
    }

    private static void JudgeCase(Tree t, Site site, SearchedCaseExpression c, List<int> mods)
    {
        var page = site.PageExpr!;
        var whens = c.WhenClauses;
        // which WHENs hold a modulo node: the clause is the node just below the CASE on the way up
        var holding = new HashSet<TSqlFragment>(ReferenceEqualityComparer.Instance);
        foreach (var i in mods)
        {
            var x = i;
            while (t.Parent[x] >= 0 && !ReferenceEquals(t.Nodes[t.Parent[x]], c)) x = t.Parent[x];
            holding.Add(t.Nodes[x]);
        }
        var tests = whens.Select(w => References(w.WhenExpression, page)).ToArray();
        for (var i = 0; i < whens.Count; i++)
            if (!tests[i]) site.Notes.Add($"WHEN at line {whens[i].StartLine} does not test the page expression: skipped");

        // INV-N(2): first match wins, so a context leaf in a WHEN that tests the page is NEGATED for every later WHEN
        // that tests the page, and for the ELSE. Counting it TRUE would hide what those return when it is FALSE.
        var last = Array.LastIndexOf(tests, true);
        for (var i = 0; i < last; i++)
        {
            if (!tests[i]) continue;
            var context = new List<BooleanExpression>();
            Bool(whens[i].WhenExpression, page, Pages[0], false, context);   // Bool walks every branch, so this finds every leaf
            if (context.Count > 0)
                throw new CannotEvaluate($"a context condition in a WHEN that a later WHEN depends on (INV-N(2)): '{Clip(Display(context[0]))}' "
                                         + $"in the WHEN at line {whens[i].StartLine}, which the WHEN at line {whens[last].StartLine} follows");
        }

        var sets = whens.Select(_ => new SortedSet<int>()).ToArray();
        var result = new Dictionary<int, ScalarExpression?>();
        foreach (var pg in Pages)
        {
            var m = FirstMatch(c, page, pg, refuseUntestedWhen: false);
            if (m >= 0) sets[m].Add(pg);
            result[pg] = m >= 0 ? whens[m].ThenExpression : c.ElseExpression;
        }

        var union = new SortedSet<int>();
        for (var i = 0; i < whens.Count; i++)
        {
            if (!holding.Contains(whens[i])) continue;
            union.UnionWith(sets[i]);
            var cls = ClassOf(sets[i]);
            var label = whens[i].ThenExpression is StringLiteral s ? LabelOf(s.Value) : null;
            site.Notes.Add($"WHEN at line {whens[i].StartLine} first-matches {Show(sets[i])}" + (cls is null ? "" : " = " + cls)
                           + (label is null ? "" : ", labelled " + label));
            if (cls is null)
                site.Problems.Add($"the WHEN at line {whens[i].StartLine} first-matches {Show(sets[i])}; expected exactly one of {Expected()}");
            else if (label is not null && label != cls)
                site.Problems.Add($"the WHEN at line {whens[i].StartLine} is labelled {label} but first-matches the {cls} pages {Show(sets[i])}");
        }
        if (!union.SetEquals(All))
            site.Problems.Add($"the CASE's page WHENs together select {Show(union)}, not ALL {Show(All)}");

        JudgeResults(site, result);
    }

    // ── INV-C: what the CASE returns, as a whole function of the page ───────────────────────────────

    private static readonly string[] ClearWords = { "good", "ok", "pass", "clear", "normal", "na" };
    private static readonly string[] FlagWords = { "warn", "warning", "crit", "critical", "bad", "fail", "high", "alert", "dead" };

    /// <summary>A word: a run of capitals not followed by a lower-case letter (NA, PFS), or one optional capital and
    /// its lower-case run (Really, Bad). Everything else ('_', '@', digits, spaces, quotes) separates words.</summary>
    private static readonly Regex Word = new(@"[A-Z]+(?![a-z])|[A-Z]?[a-z]+", RegexOptions.CultureInvariant);

    /// <summary>A result's identity: its expression's Norm text, outer parentheses stripped. An absent ELSE, ELSE NULL
    /// and THEN NULL are one value, NULL. Never resolved: a variable is its name.</summary>
    private static string ResultKey(ScalarExpression? e) => e is null || Strip(e) is NullLiteral ? "NULL" : Norm(Strip(e));

    private static string ShowResult(ScalarExpression? e) => e is null || Strip(e) is NullLiteral ? "NULL" : Clip(Display(Strip(e)));

    private static void JudgeResults(Site site, IReadOnlyDictionary<int, ScalarExpression?> result)
    {
        var key = Pages.ToDictionary(pg => pg, pg => ResultKey(result[pg]));
        var shown = new Dictionary<string, ScalarExpression?>();
        foreach (var pg in Pages) shown.TryAdd(key[pg], result[pg]);
        string Of(IEnumerable<IGrouping<string, int>> groups) => string.Join("; ", groups.Select(g => $"{ShowResult(shown[g.Key])} for {Show(g)}"));
        var classOf = Pages.ToDictionary(pg => pg, pg => Classes.Skip(1).FirstOrDefault(c => c.Set.Contains(pg)).Name);
        var byValue = Pages.GroupBy(pg => key[pg]).ToList();
        var allocValues = All.Select(pg => key[pg]).Distinct().ToList();
        var perClass = Classes.Skip(1).Select(c => (c.Name, c.Set, Values: c.Set.Select(pg => key[pg]).Distinct().ToList())).ToList();
        var grade = allocValues.Count == 1;
        var label = perClass.All(c => c.Values.Count == 1) && perClass.Select(c => c.Values[0]).Distinct().Count() == perClass.Count;
        site.Notes.Add("returns " + Of(byValue) + (grade ? " (a grade CASE)" : label ? " (a label CASE)" : ""));

        foreach (var (name, set, values) in perClass)                                                              // (a)
            if (values.Count > 1)
                site.Problems.Add($"INV-C(a): the {name} pages {Show(set)} get {values.Count} values: " + Of(set.GroupBy(pg => key[pg])));
        foreach (var g in Pages.Where(pg => !All.Contains(pg)).GroupBy(pg => key[pg]).Where(g => allocValues.Contains(g.Key)))   // (b)
            site.Problems.Add($"INV-C(b): the non-allocation page(s) {Show(g)} get {ShowResult(shown[g.Key])}, which the allocation "
                              + $"page(s) {Show(All.Where(pg => key[pg] == g.Key))} also get");
        if (!grade && !label)                                                                                      // (c)
            site.Problems.Add($"INV-C(c): the allocation pages get {allocValues.Count} values, neither one value for all of them "
                              + "(a grade CASE) nor one distinct value per class (a label CASE): " + Of(All.GroupBy(pg => key[pg])));
        foreach (var g in byValue)
        {
            var e = shown[g.Key] is null ? null : Strip(shown[g.Key]!);
            var named = e is StringLiteral s ? LabelOf(s.Value) : null;                                              // (d)
            var wrong = g.Where(pg => classOf[pg] != named).ToList();
            if (named is not null && wrong.Count > 0)
                site.Problems.Add($"INV-C(d): {ShowResult(e)} names {named} but goes to {Show(wrong)}, which are not {named} pages");
            if (e is null || e is NullLiteral) continue;                                                           // (e)
            var words = Word.Matches(Display(e)).Select(m => m.Value.ToLowerInvariant()).ToHashSet();
            var clear = ClearWords.FirstOrDefault(words.Contains);
            var flag = FlagWords.FirstOrDefault(words.Contains);
            var alloc = g.Where(All.Contains).ToList();
            var other = g.Where(pg => !All.Contains(pg)).ToList();
            if (clear is not null && alloc.Count > 0)
                site.Problems.Add($"INV-C(e) (a NAME tripwire): {ShowResult(e)} holds the clear word '{clear}' but goes to the allocation page(s) {Show(alloc)}");
            if (flag is not null && other.Count > 0)
                site.Problems.Add($"INV-C(e) (a NAME tripwire): {ShowResult(e)} holds the flag word '{flag}' but goes to the non-allocation page(s) {Show(other)}");
        }
    }

    private static readonly Regex ClassName = new(@"(?<![A-Za-z])(PFS|GAM|SGAM)(?![A-Za-z])", RegexOptions.CultureInvariant);

    private static string? LabelOf(string text)
    {
        var names = ClassName.Matches(text).Select(m => m.Value).Distinct().ToList();
        return names.Count == 1 ? names[0] : null;
    }

    private static string? ClassOf(SortedSet<int> set) => Classes.FirstOrDefault(c => c.Set.SetEquals(set)).Name;

    // ── the evaluator ───────────────────────────────────────────────────────────────────────────────

    private sealed class CannotEvaluate : Exception
    {
        public CannotEvaluate(string message) : base(message) { }
    }

    /// <summary>A boolean over the page. A subtree that does not touch the page expression is the context
    /// (a wait-type LIKE, a database filter) and counts as TRUE: the LARGEST such subtree, so a NOT inside it
    /// (NOT EXISTS) is part of the leaf. A leaf with a NOT above it is refused (INV-N(1)), and every leaf met is
    /// added to <paramref name="context"/> when one is given (INV-N(2)). Both sides of AND / OR are always
    /// evaluated, so a construct the evaluator cannot read is never hidden by a short circuit.</summary>
    private static bool Bool(BooleanExpression e, string page, int pg, bool underNot = false, List<BooleanExpression>? context = null)
    {
        if (!References(e, page))
        {
            if (underNot) throw new CannotEvaluate($"a context condition under NOT (INV-N(1)): '{Clip(Display(e))}'");
            context?.Add(e);
            return true;
        }
        switch (e)
        {
            case BooleanParenthesisExpression p:
                return Bool(p.Expression, page, pg, underNot, context);
            case BooleanNotExpression n:
                return !Bool(n.Expression, page, pg, true, context);
            case BooleanBinaryExpression b:
                var x = Bool(b.FirstExpression, page, pg, underNot, context);
                var y = Bool(b.SecondExpression, page, pg, underNot, context);
                return b.BinaryExpressionType == BooleanBinaryExpressionType.And ? x & y : x | y;
            case BooleanIsNullExpression n:
                Scalar(n.Expression, page, pg);   // must evaluate; the page is never NULL
                return n.IsNot;
            case BooleanComparisonExpression c:
                var l = Scalar(c.FirstExpression, page, pg);
                var r = Scalar(c.SecondExpression, page, pg);
                return c.ComparisonType switch
                {
                    BooleanComparisonType.Equals => l == r,
                    BooleanComparisonType.NotEqualToBrackets or BooleanComparisonType.NotEqualToExclamation => l != r,
                    BooleanComparisonType.LessThan => l < r,
                    BooleanComparisonType.LessThanOrEqualTo or BooleanComparisonType.NotGreaterThan => l <= r,
                    BooleanComparisonType.GreaterThan => l > r,
                    BooleanComparisonType.GreaterThanOrEqualTo or BooleanComparisonType.NotLessThan => l >= r,
                    _ => throw new CannotEvaluate($"comparison {c.ComparisonType} in '{Display(c)}'"),
                };
            default:
                throw new CannotEvaluate($"{e.GetType().Name} '{Clip(Display(e))}' tests the page");
        }
    }

    private static long Scalar(ScalarExpression e, string page, int pg)
    {
        if (Norm(e) == page) return pg;
        switch (e)
        {
            case IntegerLiteral i:
                return long.Parse(i.Value, CultureInfo.InvariantCulture);
            case ParenthesisExpression p:
                return Scalar(p.Expression, page, pg);
            case UnaryExpression u:
                var v = Scalar(u.Expression, page, pg);
                return u.UnaryExpressionType switch
                {
                    UnaryExpressionType.Negative => -v,
                    UnaryExpressionType.Positive => v,
                    _ => throw new CannotEvaluate($"{u.UnaryExpressionType} in '{Display(u)}'"),
                };
            case BinaryExpression b:
                var x = Scalar(b.FirstExpression, page, pg);
                var y = Scalar(b.SecondExpression, page, pg);
                return b.BinaryExpressionType switch
                {
                    BinaryExpressionType.Add => x + y,
                    BinaryExpressionType.Subtract => x - y,
                    BinaryExpressionType.Multiply => x * y,
                    BinaryExpressionType.Divide when y != 0 => x / y,       // T-SQL integer division truncates, as C# does
                    BinaryExpressionType.Modulo when y != 0 => x % y,       // and the remainder takes the dividend's sign
                    _ => throw new CannotEvaluate($"{b.BinaryExpressionType} in '{Display(b)}'"),
                };
            default:
                throw new CannotEvaluate($"{e.GetType().Name} '{Clip(Display(e))}'");
        }
    }

    /// <summary>THE CASE walker, one for the census (JudgeCase) and the probe comparison (CaseValue): the index of
    /// the first WHEN that holds for one page, or -1 for the ELSE. A WHEN that does not test the page is skipped,
    /// as JudgeCase notes, or refused when <paramref name="refuseUntestedWhen"/> is set.</summary>
    private static int FirstMatch(SearchedCaseExpression c, string page, int pg, bool refuseUntestedWhen)
    {
        for (var i = 0; i < c.WhenClauses.Count; i++)
        {
            var w = c.WhenClauses[i].WhenExpression;
            if (!References(w, page))
            {
                if (refuseUntestedWhen) throw new CannotEvaluate($"WHEN '{Display(w)}' does not test the page");
                continue;
            }
            if (Bool(w, page, pg)) return i;
        }
        return -1;
    }

    /// <summary>A CASE's value for one page, for the probe comparison: first WHEN that holds, else the ELSE.</summary>
    private static string? CaseValue(SearchedCaseExpression c, string page, int pg, IReadOnlyDictionary<string, string> vars)
    {
        var m = FirstMatch(c, page, pg, refuseUntestedWhen: true);
        var e = m >= 0 ? c.WhenClauses[m].ThenExpression : c.ElseExpression;
        return e is null ? null : Value(e, vars);
    }

    private static string? Value(ScalarExpression e, IReadOnlyDictionary<string, string> vars) => e switch
    {
        StringLiteral s => s.Value,
        IntegerLiteral i => i.Value,
        NullLiteral => null,
        VariableReference v when vars.TryGetValue(v.Name, out var x) => x,
        _ => throw new CannotEvaluate($"THEN value {e.GetType().Name} '{Display(e)}'"),
    };

    private static bool References(TSqlFragment f, string page)
    {
        if (f is ScalarExpression s && Norm(s) == page) return true;
        foreach (var (_, child) in Children(f))
            if (References(child, page)) return true;
        return false;
    }

    private static void Leaves(ScalarExpression e, List<ScalarExpression> into)
    {
        switch (e)
        {
            case ParenthesisExpression p: Leaves(p.Expression, into); break;
            case BinaryExpression b: Leaves(b.FirstExpression, into); Leaves(b.SecondExpression, into); break;
            case UnaryExpression u when IsLiteral(u): break;
            case UnaryExpression u: Leaves(u.Expression, into); break;
            case IntegerLiteral or NumericLiteral: break;
            default: into.Add(e); break;
        }
    }

    private static bool IsLiteral(ScalarExpression e) => Strip(e) switch
    {
        IntegerLiteral or NumericLiteral => true,
        UnaryExpression u => IsLiteral(u.Expression),
        _ => false,
    };

    private static ScalarExpression Strip(ScalarExpression e)
    {
        while (e is ParenthesisExpression p) e = p.Expression;
        return e;
    }

    // ── text ────────────────────────────────────────────────────────────────────────────────────────

    private static readonly ConditionalWeakTable<TSqlFragment, string> NormCache = new();

    /// <summary>The fragment's tokens without whitespace or comments, lower-cased: how two copies of the page
    /// expression are recognised as the same expression.</summary>
    private static string Norm(TSqlFragment f) => NormCache.GetValue(f, x =>
    {
        if (x.ScriptTokenStream is null || x.FirstTokenIndex < 0) return "";
        var sb = new StringBuilder();
        for (var i = x.FirstTokenIndex; i <= x.LastTokenIndex; i++)
        {
            var token = x.ScriptTokenStream[i];
            if (token.TokenType is TSqlTokenType.WhiteSpace or TSqlTokenType.SingleLineComment or TSqlTokenType.MultilineComment) continue;
            sb.Append(token.Text);
        }
        return sb.ToString().ToLowerInvariant();
    });

    private static string Display(TSqlFragment f)
    {
        if (f.ScriptTokenStream is null || f.FirstTokenIndex < 0) return f.GetType().Name;
        var sb = new StringBuilder();
        for (var i = f.FirstTokenIndex; i <= f.LastTokenIndex; i++) sb.Append(f.ScriptTokenStream[i].Text);
        return Regex.Replace(sb.ToString(), @"\s+", " ").Trim();
    }

    private static string Clip(string s) => s.Length <= 240 ? s : s[..237] + "...";

    private static string Show(IEnumerable<int> set) => "{" + string.Join(", ", set) + "}";

    private static string Expected() => string.Join(", ", Classes.Select(c => c.Name + " " + Show(c.Set)));

    private static string Describe(Site s) =>
        $"{(s.Problems.Count == 0 ? "PASS" : "FAIL")}{(IsExempt(s.File) ? " (exempt)" : "")} {s.File} {s.Where} [{s.Kind}] page={s.PageExpr ?? "?"}"
        + $"\n      site: {s.Text}"
        + string.Concat(s.Notes.Select(n => "\n      " + n))
        + string.Concat(s.Problems.Select(p => "\n      PROBLEM " + p));

    private void Print(ScanResult r)
    {
        _out.WriteLine($"shipped .sql {r.SqlFiles} (parsed {r.SqlParsed}, walked {r.SqlWalked}); Config JSON files {r.JsonFiles}, "
                       + $"%-strings {r.JsonPercentStrings} (parsed as T-SQL {r.JsonParsed}); product .cs/.razor {r.SourceFiles}");
        _out.WriteLine($"INV-J: Config JSON strings without '%' that hold 8088 or 511232, also parsed: {r.JsonDigitStrings}");
        _out.WriteLine($"expected: {Expected()}");
        foreach (var s in r.Sites) _out.WriteLine(Describe(s));
        foreach (var f in r.Structural) _out.WriteLine($"FINDING{(IsExempt(f.File) ? " (exempt)" : "")} {f.File} {f.Where}: {f.Message}");
        foreach (var f in r.Tripwire) _out.WriteLine($"TRIPWIRE {f.File} {f.Where}: {f.Message}");
    }
}
