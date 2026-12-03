/* In the name of God, the Merciful, the Compassionate */

// Compiles in BOTH profiles: it binds only the unfenced bundle builders (BuildAuditEvidenceBundle,
// BuildRiskRegisterBundle), AssessmentPdf.ComplimentsLine and the DTOs. The community build that
// lane-check runs is the proof that it compiles there; ProfileGatedTestSyncTests is a lint that
// catches most violations earlier. Its full-only twin is Gated/PdfPageIntegrityGatedTests.cs.
//
// Every assertion here reads the RENDERED BYTES, page by page (PdfTextExtractor.ExtractPages),
// because a does-not-throw render proves nothing about where a row landed.

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using SQLTriage.Data.Services;
using Xunit;
using Xunit.Abstractions;

namespace SQLTriage.Tests
{
    /// <summary>
    /// Shared page-level assertions for the PDF page-integrity tests (this file and
    /// Gated/PdfPageIntegrityGatedTests.cs). A row or card carries a begin sentinel QQB#### at its
    /// top and an end sentinel QQE#### at its bottom (letters and digits only, so a sentinel never
    /// breaks across a line); "kept whole" means both sentinels sit on the same page.
    /// </summary>
    internal static class PdfPageAssert
    {
        /// <summary>The three longest corpus check IDs at corpus master 3ecba707 (72, 66, 66 chars),
        /// verbatim, plus one 29-character ID (one past the old 28-character clamp).</summary>
        internal const string Id72 = "SQLT-BPCHK-00690-DEPRECATED-DISCONTINUED-FEATURES-USAGE-IN-SQLAGENT-JOBS";
        internal const string Id66a = "SQLT-BPCHK-00750-XEVENT-SESSION-SYSTEMHEALTH-SP-SERVER-DIAGNOSTICS";
        internal const string Id66b = "SQLT-BPCHK-00680-DEPRECATED-DISCONTINUED-FEATURES-USAGE-IN-OBJECTS";
        internal const string Id29 = "SQLT-BPCHK-00001-TWENTYNINE-X";
        internal static readonly string[] LongIds = { Id72, Id66a, Id66b, Id29 };

        private static readonly string[] Words =
        {
            "alpha", "bravo", "charlie", "delta", "echo", "foxtrot", "golf", "hotel", "india",
            "juliet", "kilo", "lima", "mike", "november", "oscar", "papa", "romeo", "sierra",
            "tango", "uniform", "victor", "whiskey", "xray", "yankee", "zulu",
        };

        /// <summary>Deterministic lowercase prose of at least <paramref name="chars"/> characters.
        /// Contains no "qq", so it can never forge a sentinel.</summary>
        internal static string Filler(int chars, int seed = 0)
        {
            var sb = new StringBuilder();
            for (var i = seed; sb.Length < chars; i++)
            {
                if (sb.Length > 0) sb.Append(' ');
                sb.Append(Words[i % Words.Length]);
            }
            return sb.ToString();
        }

        internal static string Begin(int i) => $"QQB{i:D4}";
        internal static string End(int i) => $"QQE{i:D4}";

        internal static string Strip(string s) => Regex.Replace(s, @"\s+", "");
        internal static string Norm(string s) => Regex.Replace(s, @"\s+", " ");

        internal static AssessmentMeta Meta(string title) => new()
        {
            Title = title,
            GeneratedUtc = "2026-10-07T00:00Z",
            TimezoneId = "UTC",
            RunId = "gpdf0001",
            FooterMeta = "gemini-pdf page integrity",
        };

        /// <summary>
        /// The pages in PAGE ORDER, with the order PROVED from the bytes: every page that carries
        /// the shared footer prints "Page i of n", and i must equal its position. Pages listed in
        /// <paramref name="noFooterPages"/> (1-based; e.g. the Executive Briefing's dark cover) must
        /// carry no page number at all.
        /// </summary>
        internal static IReadOnlyList<string> PagesInOrder(byte[] pdf, ITestOutputHelper output, params int[] noFooterPages)
        {
            Assert.True(pdf.Length > 4 && Encoding.ASCII.GetString(pdf, 0, 4) == "%PDF", "not a PDF");
            var pages = PdfTextExtractor.ExtractPages(pdf);
            Assert.NotEmpty(pages);
            var n = pages.Count;
            for (var i = 0; i < n; i++)
            {
                var nums = Regex.Matches(Norm(pages[i]), @"Page\s*(\d+)\s*of\s*(\d+)")
                                .Select(m => (m.Groups[1].Value, m.Groups[2].Value)).ToList();
                if (noFooterPages.Contains(i + 1))
                    Assert.True(nums.Count == 0, $"page {i + 1} should carry no page number; found {nums.Count}");
                else
                    Assert.True(nums.Count == 1 && nums[0] == ((i + 1).ToString(), n.ToString()),
                        $"page {i + 1} of {n}: expected exactly one 'Page {i + 1} of {n}', found [{string.Join("; ", nums)}]");
            }
            output.WriteLine($"pages={n} (order proved from the footers)");
            return pages;
        }

        /// <summary>1-based page of every sentinel with the given prefix; a sentinel printed twice fails.</summary>
        internal static Dictionary<int, int> PageOf(IReadOnlyList<string> pages, string prefix)
        {
            var at = new Dictionary<int, int>();
            for (var p = 0; p < pages.Count; p++)
                foreach (Match m in Regex.Matches(Strip(pages[p]), prefix + @"(\d{4})"))
                {
                    var id = int.Parse(m.Groups[1].Value);
                    Assert.False(at.ContainsKey(id), $"{prefix}{id:D4} printed more than once");
                    at[id] = p + 1;
                }
            return at;
        }

        /// <summary>
        /// Asserts a page boundary fell inside the sentinelled run (rows on at least two pages) and
        /// that every row's QQB and QQE sit on the same page. Prints every row's pages first, so a
        /// RED run shows WHICH row split and where.
        /// </summary>
        internal static void AssertEveryRowWhole(IReadOnlyList<string> pages, IEnumerable<int> ids, ITestOutputHelper output, string what)
        {
            var b = PageOf(pages, "QQB");
            var e = PageOf(pages, "QQE");
            var idList = ids.ToList();
            var split = new List<string>();
            foreach (var i in idList)
            {
                Assert.True(b.ContainsKey(i), $"{what}: {Begin(i)} not printed");
                Assert.True(e.ContainsKey(i), $"{what}: {End(i)} not printed");
                output.WriteLine($"{what} row {i:D4}: begins page {b[i]}, ends page {e[i]}{(b[i] == e[i] ? "" : "  <-- SPLIT")}");
                if (b[i] != e[i]) split.Add($"{i:D4} (pages {b[i]}-{e[i]})");
            }
            var pagesUsed = idList.Select(i => b[i]).Distinct().Count();
            Assert.True(pages.Count >= 2 && pagesUsed >= 2,
                $"{what}: no page boundary fell inside the rows (pages={pages.Count}, row pages={pagesUsed}); the test proves nothing");
            Assert.True(idList.Any(i => b[i] == 2), $"{what}: no row starts on page 2");
            Assert.True(split.Count == 0, $"{what}: {split.Count} row(s) split across a page: {string.Join(", ", split)}");
        }

        /// <summary>Every text line of the document (one per Skia text object, show operations joined
        /// with nothing between them). See PdfTextExtractor.ExtractPages(linePerTextObject).</summary>
        internal static List<string> Lines(byte[] pdf) =>
            PdfTextExtractor.ExtractPages(pdf, linePerTextObject: true)
                .SelectMany(p => p.Split('\n')).Where(l => l.Length > 0).ToList();

        /// <summary>The token is NOT on any single line, so it wrapped onto at least two (it is
        /// printed whole: <see cref="AssertIdsWhole"/>). Meaningful only while
        /// Extractor_separates_two_lines_of_one_cell is green.</summary>
        internal static void AssertWrapped(byte[] pdf, string token, string what)
        {
            var on = Lines(pdf).Where(l => l.Contains(token, StringComparison.Ordinal)).ToList();
            Assert.True(on.Count == 0, $"{what}: '{token}' sits on one line, so it did not wrap inside its column: [{string.Join(" | ", on)}]");
        }

        /// <summary>A ~300-character centre footer meta of ordinary space-separated words, shaped like
        /// the real one ("SQLTriage — report — scope — time (zone) — Run id"), for the "whatever the
        /// centre meta text" half of the footer invariant (lane pdf-portrait-footer, critic PPF-C9).</summary>
        internal static string LongFooterMeta(string report)
        {
            var s = $"SQLTriage — {report} — {Filler(200, 7)} — 2026-10-09T08:30Z (New Zealand Standard Time) — Run ppf00001";
            Assert.True(s.Length >= 280, $"long footer meta fixture is only {s.Length} chars");
            return s;
        }

        /// <summary>
        /// THE footer invariant of lane pdf-portrait-footer: on EVERY page of <paramref name="pdf"/>
        /// at least one extracted line (one Skia text object; <see cref="Lines"/>) carries
        /// <see cref="AssessmentPdf.ComplimentsLine"/>, compared with ALL whitespace stripped (in
        /// line-per-object mode undrawn spaces may vanish, PdfTextExtractor.cs). A lockup that wraps
        /// prints "sqldba.org" as its own line, so no line carries the whole needle and this fails.
        /// Every footer fact in PdfPageIntegrityTests and PdfPageIntegrityGatedTests calls this ONE
        /// loop. Meaningful only while Extractor_separates_two_lines_of_one_cell is green.
        /// </summary>
        internal static void AssertComplimentsOnOneLinePerPage(byte[] pdf, string what, ITestOutputHelper output)
        {
            Assert.True(pdf.Length > 4 && Encoding.ASCII.GetString(pdf, 0, 4) == "%PDF", $"{what}: not a PDF");
            var needle = Strip(AssessmentPdf.ComplimentsLine);
            var pages = PdfTextExtractor.ExtractPages(pdf, linePerTextObject: true);
            Assert.NotEmpty(pages);
            var bad = new List<string>();
            for (var p = 0; p < pages.Count; p++)
            {
                var lines = pages[p].Split('\n').Where(l => l.Length > 0).ToList();
                if (lines.Any(l => Strip(l).Contains(needle, StringComparison.Ordinal))) continue;
                var near = lines.Where(l => l.Contains("Compliments", StringComparison.Ordinal) || l.Contains("sqldba", StringComparison.Ordinal));
                bad.Add($"page {p + 1}: [{string.Join(" | ", near)}]");
            }
            output.WriteLine($"{what}: {pages.Count} page(s), {bad.Count} without '{AssessmentPdf.ComplimentsLine}' on one line");
            foreach (var b in bad) output.WriteLine("  " + b);
            Assert.True(bad.Count == 0,
                $"{what}: {bad.Count} of {pages.Count} page(s) do not print '{AssessmentPdf.ComplimentsLine}' on one line: {string.Join("; ", bad)}");
        }

        /// <summary>
        /// Every ID is printed whole: present with all whitespace removed, never followed by the
        /// ellipsis the old 28-character clamp appended to its 27-character prefix.
        /// </summary>
        internal static void AssertIdsWhole(IReadOnlyList<string> pages, IEnumerable<string> ids, string what)
        {
            var all = Strip(string.Concat(pages));
            foreach (var id in ids)
            {
                Assert.True(all.Contains(id, StringComparison.Ordinal), $"{what}: check ID '{id}' ({id.Length} chars) is not printed whole");
                if (id.Length > 28)
                    Assert.False(all.Contains(id.Substring(0, 27).TrimEnd() + "…", StringComparison.Ordinal),
                        $"{what}: check ID '{id}' is printed clamped (27-char prefix + ellipsis)");
            }
        }
    }

    /// <summary>
    /// INV-PDF-1..4 of lane gemini-pdf on the community-reachable bundles (Audit Evidence, Risk
    /// Register): rows stay whole across a forced page boundary, an over-tall row splits without
    /// throwing, long check IDs print whole and wrap, and every page prints
    /// <see cref="AssessmentPdf.ComplimentsLine"/>.
    /// </summary>
    public sealed class PdfPageIntegrityTests
    {
        private readonly ITestOutputHelper _out;

        public PdfPageIntegrityTests(ITestOutputHelper output)
        {
            _out = output;
            // The hosts set this at startup; the test host has none.
            QuestPDF.Settings.License = QuestPDF.Infrastructure.LicenseType.Community;
        }

        private const int RowCount = 30;

        internal static AuditEvidenceBundle AuditBundle(IEnumerable<BundleFinding> findings) => new()
        {
            Meta = PdfPageAssert.Meta("Audit Evidence page integrity"),
            Findings = findings.ToList(),
            AuditEventCountAssessed = true,
            AuditEventCount = 12,
            ChainStatus = "Verified",
            Sha256 = new string('a', 64),
            ScanDataSha256 = new string('b', 64),
        };

        internal static RiskRegisterBundle RiskBundle(IEnumerable<RiskRegisterRow> rows)
        {
            var list = rows.ToList();
            return new RiskRegisterBundle
            {
                Meta = PdfPageAssert.Meta("Risk Register page integrity"),
                Rows = list,
                HighCount = list.Count,
                Acknowledgement = false,
            };
        }

        private static IEnumerable<BundleFinding> SentinelFindings() =>
            Enumerable.Range(1, RowCount).Select(i => new BundleFinding
            {
                Id = $"T-{i:D4}",
                Severity = "High",
                Name = $"Check {i}",
                Category = "Security",
                Framework = "CIS",
                Message = $"{PdfPageAssert.Begin(i)} {PdfPageAssert.Filler(420, i)} {PdfPageAssert.End(i)}",
            });

        private static RiskRegisterRow RiskRow(int i, string risk, string impact, string? id = null) => new()
        {
            Id = id ?? $"T-{i:D4}",
            Severity = "High",
            Risk = risk,
            Category = "Security",
            BusinessImpact = impact,
            Owner = "dba",
            ReviewByUtc = new DateTime(2026, 11, 7),
        };

        private static IEnumerable<RiskRegisterRow> SentinelRiskRows() =>
            Enumerable.Range(1, RowCount).Select(i =>
                RiskRow(i, $"Risk {i}", $"{PdfPageAssert.Begin(i)} {PdfPageAssert.Filler(420, i)} {PdfPageAssert.End(i)}"));

        // ── 1. Rows stay whole across a forced page boundary ────────────────────────────────

        [Fact]
        public void Audit_evidence_rows_stay_whole_across_a_forced_page_boundary()
        {
            var pdf = AssessmentPdf.BuildAuditEvidenceBundle(AuditBundle(SentinelFindings()));
            var pages = PdfPageAssert.PagesInOrder(pdf, _out);
            Assert.True(pages.Count >= 3, $"the fixture must span at least 3 pages; it spans {pages.Count}");
            PdfPageAssert.AssertEveryRowWhole(pages, Enumerable.Range(1, RowCount), _out, "Audit Evidence");
        }

        [Fact]
        public void Risk_register_rows_stay_whole_across_a_forced_page_boundary()
        {
            // BusinessImpact is clamped at 500 by the table: the sentinelled text must fit under it,
            // or the clamp (not a page break) would eat the end sentinel.
            foreach (var r in SentinelRiskRows())
                Assert.True(r.BusinessImpact.Length < 500, $"fixture row {r.Id} is {r.BusinessImpact.Length} chars, over the 500 clamp");
            var pdf = AssessmentPdf.BuildRiskRegisterBundle(RiskBundle(SentinelRiskRows()));
            var pages = PdfPageAssert.PagesInOrder(pdf, _out);
            Assert.True(pages.Count >= 3, $"the fixture must span at least 3 pages; it spans {pages.Count}");
            PdfPageAssert.AssertEveryRowWhole(pages, Enumerable.Range(1, RowCount), _out, "Risk Register");
        }

        /// <summary>
        /// Pins the LOWER bound of AssessmentPdf.KeepTogetherPt: the tallest clamped row that must
        /// stay whole is a message at BundleFindingsTable's 1500-character clamp in its narrowest
        /// column (Audit Evidence; about 293pt of text and a 300pt row pitch in the gemini-pdf re-gate's
        /// 1,486-character render; the round-1 verifier measured 310-319pt on its own fixture). A row splits only when the room left at a page
        /// boundary is at least KeepTogetherPt and less than the row's height, so ONE fixture proves
        /// nothing: it samples one boundary position (lane gemini-pdf fix round 1). This SWEEPS the
        /// boundary: a lead row grows about one line per step (40 steps, about 340pt), with and
        /// without an extra short row (about 20pt more), so the room left before a clamp-height row
        /// changes by about one line per step. PROVED by the re-gate: RED at KeepTogetherPt = 300, GREEN
        /// at 310 and 320 and at 400, so this catches a drop to about the row's own height, not every
        /// value in between. The UPPER bound ("fits on a fresh page") is pinned by
        /// PdfPageIntegrityGatedTests.HaDr_over_tall_row_in_the_bordered_section_renders_without_throwing.
        /// </summary>
        [Fact]
        public void Audit_evidence_rows_at_the_1500_character_clamp_stay_whole()
        {
            const int clampRows = 4;
            const int leadSteps = 40;
            var splits = new List<string>();
            var renders = 0;
            foreach (var extraRow in new[] { false, true })
            for (var j = 0; j < leadSteps; j++)
            {
                // Sentinel ids: 1 the growing lead row, 2 the optional short row, 3.. the clamp rows.
                var findings = new List<BundleFinding>
                {
                    ClampFinding(1, PdfPageAssert.Filler(10 + 37 * j, 1)),
                };
                if (extraRow) findings.Add(ClampFinding(2, PdfPageAssert.Filler(60, 2)));
                findings.AddRange(Enumerable.Range(3, clampRows).Select(i => ClampFinding(i, PdfPageAssert.Filler(1470, i))));
                foreach (var f in findings)
                    Assert.True(f.Message.Length < 1500, $"fixture body {f.Id} is {f.Message.Length} chars; it must sit under the 1500 clamp");
                foreach (var f in findings.Skip(extraRow ? 2 : 1))
                    Assert.True(f.Message.Length > 1450, $"fixture body {f.Id} is {f.Message.Length} chars; it must sit just under the 1500 clamp");

                var pdf = AssessmentPdf.BuildAuditEvidenceBundle(AuditBundle(findings));
                renders++;
                var pages = PdfTextExtractor.ExtractPages(pdf);
                var b = PdfPageAssert.PageOf(pages, "QQB");
                var e = PdfPageAssert.PageOf(pages, "QQE");
                var ids = findings.Select(f => int.Parse(f.Id.Substring(2))).ToList();
                foreach (var i in ids)
                    Assert.True(b.ContainsKey(i) && e.ContainsKey(i), $"step {j} extra={extraRow}: row {i:D4} sentinel missing");
                Assert.True(ids.Select(i => b[i]).Distinct().Count() >= 2, $"step {j} extra={extraRow}: the rows did not cross a page boundary");
                var bad = ids.Where(i => b[i] != e[i]).Select(i => $"step {j} extra={extraRow} row {i:D4} (pages {b[i]}-{e[i]})").ToList();
                if (bad.Count > 0) _out.WriteLine("SPLIT " + string.Join("; ", bad));
                splits.AddRange(bad);
            }
            _out.WriteLine($"lead-row sweep: {renders} renders, {splits.Count} split row(s)");
            Assert.True(splits.Count == 0, $"{splits.Count} clamp-height row(s) split across a page: {string.Join(", ", splits)}");

            static BundleFinding ClampFinding(int i, string filler) => new()
            {
                Id = $"T-{i:D4}", Severity = "High", Name = $"Check {i}", Category = "Security", Framework = "CIS",
                Message = $"{PdfPageAssert.Begin(i)} {filler} {PdfPageAssert.End(i)}",
            };
        }

        // ── 2. A row taller than a page renders (splits) and never throws ────────────────────

        [Fact]
        public void Over_tall_risk_row_renders_across_pages_without_throwing()
        {
            // The Risk column is unclamped, so ~10,000 characters make one row taller than a page.
            var shortPdf = AssessmentPdf.BuildRiskRegisterBundle(RiskBundle(new[] { RiskRow(1, "short risk", "impact") }));
            var tall = $"{PdfPageAssert.Begin(9000)} {PdfPageAssert.Filler(10_000)} {PdfPageAssert.End(9000)}";
            var tallPdf = AssessmentPdf.BuildRiskRegisterBundle(RiskBundle(new[]
            {
                RiskRow(1, "short risk", "impact"),
                RiskRow(2, tall, "impact"),
                RiskRow(3, "after the tall row", "impact"),
            }));
            var shortPages = PdfPageAssert.PagesInOrder(shortPdf, _out);
            var pages = PdfPageAssert.PagesInOrder(tallPdf, _out);
            Assert.True(pages.Count > shortPages.Count, $"over-tall render has {pages.Count} page(s), the short one {shortPages.Count}");
            var all = PdfPageAssert.Strip(string.Concat(pages));
            Assert.Contains(PdfPageAssert.Begin(9000), all);
            Assert.Contains(PdfPageAssert.End(9000), all);
            Assert.Contains("afterthetallrow", all);
        }

        // ── 3. Check IDs print whole and wrap ────────────────────────────────────────────────

        /// <summary>
        /// The control for the wrap assertions below (critic finding PDF-6). The brief's form, "the
        /// ID is not contiguous in the un-stripped text", is REFUTED as evidence: the default
        /// extractor join puts a space after every show operation, and Skia splits one line into
        /// several (the lc-1b render wrote "SQLTriage" as three Tj), so a token that never wrapped
        /// also comes back non-contiguous. The wrap assertions therefore read lines
        /// (ExtractPages linePerTextObject). This control proves both directions of that reading on
        /// ONE token, "CTLWORDONE-CTLWORDTWO" (21 characters, under the old 28-character clamp, so it
        /// is a control on both sides of the fix): in the wide Message column (about 142pt) it fits
        /// on one line and must come back CONTIGUOUS on one line; in the 74pt ID column (about 95pt
        /// of capitals) it cannot, QuestPDF breaks it after the hyphen (as it breaks the long check
        /// IDs, seen in the lc-1 render), and it must come back on two lines and on no single line.
        /// </summary>
        [Fact]
        public void Extractor_separates_two_lines_of_one_cell()
        {
            const string token = "CTLWORDONE-CTLWORDTWO";
            var pdf = AssessmentPdf.BuildAuditEvidenceBundle(AuditBundle(new[]
            {
                new BundleFinding { Id = token, Severity = "High", Name = "control", Category = "Security", Message = token },
            }));
            PdfPageAssert.PagesInOrder(pdf, _out);
            var lines = PdfPageAssert.Lines(pdf);
            foreach (var l in lines.Where(l => l.Contains("CTLWORD", StringComparison.Ordinal)))
                _out.WriteLine("line: " + l);
            Assert.Equal(1, lines.Count(l => l.Contains(token, StringComparison.Ordinal)));      // the Message cell, one line
            Assert.Equal(2, lines.Count(l => l.Contains("CTLWORDONE-", StringComparison.Ordinal)));  // Message line + ID line 1
            Assert.Equal(2, lines.Count(l => l.Contains("CTLWORDTWO", StringComparison.Ordinal)));   // Message line + ID line 2
            Assert.Contains(lines, l => l.Contains("CTLWORDONE-", StringComparison.Ordinal) && !l.Contains("CTLWORDTWO", StringComparison.Ordinal));
        }

        [Fact]
        public void Audit_evidence_prints_long_check_ids_whole_and_wraps_them()
        {
            var pdf = AssessmentPdf.BuildAuditEvidenceBundle(AuditBundle(PdfPageAssert.LongIds.Select((id, i) => new BundleFinding
            {
                Id = id, Severity = "High", Name = $"Check {i}", Category = "Security", Message = "short",
            })));
            var pages = PdfPageAssert.PagesInOrder(pdf, _out);
            PdfPageAssert.AssertIdsWhole(pages, PdfPageAssert.LongIds, "Audit Evidence");
            PdfPageAssert.AssertWrapped(pdf, PdfPageAssert.Id72, "wrap");
        }

        [Fact]
        public void Risk_register_prints_long_check_ids_whole_and_wraps_them()
        {
            var pdf = AssessmentPdf.BuildRiskRegisterBundle(RiskBundle(
                PdfPageAssert.LongIds.Select((id, i) => RiskRow(i, $"Risk {i}", "impact", id))));
            var pages = PdfPageAssert.PagesInOrder(pdf, _out);
            PdfPageAssert.AssertIdsWhole(pages, PdfPageAssert.LongIds, "Risk Register");
            PdfPageAssert.AssertWrapped(pdf, PdfPageAssert.Id72, "wrap");
        }

        // ── 4. Every page prints the compliments line ────────────────────────────────────────

        [Fact]
        public void Every_page_of_both_bundles_prints_the_compliments_line()
        {
            Assert.Equal("Compliments of sqldba.org", AssessmentPdf.ComplimentsLine);
            var needle = PdfPageAssert.Strip(AssessmentPdf.ComplimentsLine);
            foreach (var (name, pdf) in new[]
            {
                ("Audit Evidence", AssessmentPdf.BuildAuditEvidenceBundle(AuditBundle(SentinelFindings()))),
                ("Risk Register", AssessmentPdf.BuildRiskRegisterBundle(RiskBundle(SentinelRiskRows()))),
            })
            {
                var pages = PdfPageAssert.PagesInOrder(pdf, _out);
                Assert.True(pages.Count >= 2, $"{name}: the footer check needs more than one page");
                for (var p = 0; p < pages.Count; p++)
                    Assert.True(PdfPageAssert.Strip(pages[p]).Contains(needle, StringComparison.Ordinal),
                        $"{name}: page {p + 1} of {pages.Count} does not print '{AssessmentPdf.ComplimentsLine}'");
            }
        }

        // ── 4b. ...on ONE line, portrait and landscape, whatever the centre meta (lane pdf-portrait-footer) ──
        // The fact above strips the whole page, so it stays green when the lockup wraps; these read
        // lines. Only the two bundles below compile in community; every other footer writer is in
        // Gated/PdfPageIntegrityGatedTests.cs.

        [Fact]
        public void Audit_evidence_portrait_prints_the_compliments_line_on_one_line_on_every_page() =>
            PdfPageAssert.AssertComplimentsOnOneLinePerPage(
                AssessmentPdf.BuildAuditEvidenceBundle(AuditBundle(SentinelFindings())), "Audit Evidence (portrait)", _out);

        [Fact]
        public void Risk_register_portrait_prints_the_compliments_line_on_one_line_on_every_page() =>
            PdfPageAssert.AssertComplimentsOnOneLinePerPage(
                AssessmentPdf.BuildRiskRegisterBundle(RiskBundle(SentinelRiskRows())), "Risk Register (portrait)", _out);

        [Fact]
        public void Audit_evidence_portrait_with_a_long_footer_meta_prints_the_compliments_line_on_one_line()
        {
            var b = AuditBundle(SentinelFindings());
            b.Meta.FooterMeta = PdfPageAssert.LongFooterMeta("Audit Evidence Bundle");
            var pdf = AssessmentPdf.BuildAuditEvidenceBundle(b);
            // The long meta really reached the footer (its tail is printed), so the fact tests it.
            Assert.Contains("Runppf00001", PdfPageAssert.Strip(string.Concat(PdfTextExtractor.ExtractPages(pdf))));
            PdfPageAssert.AssertComplimentsOnOneLinePerPage(pdf, "Audit Evidence (portrait, long footer meta)", _out);
        }

        // ── 5. TRIPWIRE (a character scan, NOT the guarantee) ────────────────────────────────

        /// <summary>
        /// TRIPWIRE, not a guarantee: this scans CHARACTERS, so a comment, a line wrap or a string
        /// split across a concatenation can fool it either way. The guarantees are the render tests
        /// above (they read the rendered bytes). It catches three cheap regressions: a
        /// <c>ShowEntire(</c> in Data/Services (it throws DocumentLayoutException when its content is
        /// taller than a page), a second hand-typed copy of the compliments line in product code
        /// instead of a read of <see cref="AssessmentPdf.ComplimentsLine"/>, and a WebView2 print
        /// site (Pages/VulnerabilityAssessment.razor and .razor.cs) that stops reading the constant.
        /// </summary>
        [Fact]
        public void Tripwire_no_ShowEntire_in_services_and_one_compliments_literal_in_product_code()
        {
            var root = RawPassedScan.RepoRoot().FullName;
            static bool Product(string path)
            {
                var segs = path.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
                return !segs.Any(s => s is "bin" or "obj" or ".git" or "Tests" or "node_modules");
            }

            var services = Directory.EnumerateFiles(Path.Combine(root, "Data", "Services"), "*.cs", SearchOption.AllDirectories)
                .Where(f => Product(Path.GetRelativePath(root, f))).ToList();
            Assert.NotEmpty(services);
            var showEntire = services.Where(f => File.ReadAllText(f).Contains("ShowEntire(", StringComparison.Ordinal))
                .Select(f => Path.GetRelativePath(root, f)).ToList();
            _out.WriteLine($"ShowEntire( scan: {services.Count} files under Data/Services, {showEntire.Count} hit(s)");
            Assert.True(showEntire.Count == 0, "ShowEntire( found in: " + string.Join(", ", showEntire));

            var product = new[] { "*.cs", "*.razor" }
                .SelectMany(p => Directory.EnumerateFiles(root, p, SearchOption.AllDirectories))
                .Where(f => Product(Path.GetRelativePath(root, f))).ToList();
            var hits = product
                .SelectMany(f => Regex.Matches(File.ReadAllText(f), Regex.Escape("Compliments of sqldba.org"))
                    .Select(_ => Path.GetRelativePath(root, f)))
                .ToList();
            _out.WriteLine($"compliments literal scan: {product.Count} product .cs/.razor files, {hits.Count} hit(s): {string.Join(", ", hits)}");
            Assert.True(hits.Count == 1 && hits[0].Replace('\\', '/') == "Data/Services/AssessmentPdf.cs",
                "the compliments line must be typed once, in AssessmentPdf.ComplimentsLine; found: " + string.Join(", ", hits));

            // The two WebView2 print-path sites (the print cover and the print-to-PDF footer) render
            // outside QuestPDF, so no render test reaches them, and the exact-literal count above
            // cannot see a DIFFERENT hand-typed footer there (lane gemini-pdf round-1 finding F4).
            // Still a character scan: it proves the reference is in the file, not that it is used.
            foreach (var rel in new[] { "Pages/VulnerabilityAssessment.razor", "Pages/VulnerabilityAssessment.razor.cs" })
            {
                var text = File.ReadAllText(Path.Combine(root, rel));
                var refs = Regex.Matches(text, Regex.Escape("AssessmentPdf.ComplimentsLine")).Count;
                _out.WriteLine($"{rel}: {refs} reference(s) to AssessmentPdf.ComplimentsLine");
                Assert.True(refs >= 1, $"{rel} no longer reads AssessmentPdf.ComplimentsLine for its compliments line");
            }
        }
    }
}
