/* In the name of God, the Merciful, the Compassionate */

#nullable enable

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.Extensions.Logging.Abstractions;
using SQLTriage.Data;
using SQLTriage.Data.Models;
using SQLTriage.Data.Services;
using SQLTriage.Tests.Licensing;
using Xunit;
using Xunit.Abstractions;

namespace SQLTriage.Tests
{
    /// <summary>
    /// INVARIANT (K1, lane antigravity-waves-1-7-land; I4 of bundle-app-review-verified-fixes): in every CSV a person
    /// opens in Excel, each value the code appends is a <see cref="PageCsv.Cell"/> or a <c>PageCsv.Number</c> call, so a
    /// cell that starts with <c>=</c>, <c>+</c>, <c>-</c>, <c>@</c>, TAB or CR is neutralised, a cell holding CR or LF
    /// is quoted, and a number the code formats stays a number in every culture. A CSV a MACHINE reads keeps its bytes
    /// and is exempt by name, with its consumer (Adrian 2026-12-01,
    /// ruling 2026-12-01-0911).
    ///
    /// <para><b>HOW THE SET IS FOUND: FROM SYNTAX TREES, with no pinned count.</b> <see cref="CsvWriterCensus"/> parses
    /// every product <c>.cs</c> file from disk and the C# the Razor generator wrote for every page (through
    /// <see cref="RazorGeneratedSources"/>; no <c>.razor</c> text is read). A method is a CSV WRITER when it appends a
    /// non-literal value inside a loop (rule b) AND one of: (a) it names <c>.csv</c>, <c>text/csv</c> or the bare
    /// extension <c>csv</c> in a string literal, or it takes a StringBuilder or TextWriter from such a method; (c) a
    /// method matched by (a), or a writer already found, calls it and it returns a string; (d) its own identifier
    /// contains <c>Csv</c>, in any case (brief ruling SR3: a symbol-name test on the method declaration in the syntax
    /// tree, not a text scan). Every writer must have a row in <see cref="Writers"/>; every row must still be found;
    /// every Excel row is then checked cell by cell. A machine writer no rule finds is pinned by name in
    /// <see cref="PinnedMachineWriters"/>, and the census asserts each pinned member is still declared.</para>
    ///
    /// <para><b>WHAT IT CANNOT SEE, stated plainly.</b> It reads SYNTAX, it does not bind symbols. A call is matched
    /// to a method BY NAME (same type for a bare call, the named type for <c>Type.M()</c>, every product method of that
    /// name for a call on an instance), so a name collision can add a row and can never remove one. A writer that
    /// builds its rows with no Append, Write or Add call at all (it returns a <c>string.Join</c> over a <c>Select</c>),
    /// or that names the extension only through a variable, is outside rules (a) to (c). A cell is accepted only in
    /// the shapes <see cref="CsvWriterCensus.Safe"/> lists; any other shape is reported, which is the safe direction.
    /// Three more shapes it cannot see (small gate K1-G09): a writer inside a PROPERTY, a CONSTRUCTOR or an ACCESSOR
    /// (only method declarations are indexed); rows built with <c>list.Add(local)</c> and written later with
    /// <c>WriteAllLines</c> (the Add of a bare local is not an append here); and a row grown with <c>s += row</c>
    /// with no builder at all.</para>
    ///
    /// <para><b>TWO MORE ARMS (small gate K1-G03, K1-G06).</b> In an Excel writer, <c>x.ToString()</c> or
    /// <c>x?.ToString()</c> where x is an element access (<c>row[c]</c>) or an <c>out</c> local is an OBJECT cell and
    /// is reported: it must go through <c>PageCsv.Value</c>, which writes a number with the invariant culture
    /// (<see cref="CsvWriterCensus.ObjectCells"/>). And <c>PageCsv.Number(x, "N0")</c> joined to text
    /// (<c>+ "%"</c>) is reported: above 999 the grouped number is quoted and the text lands after the closing quote
    /// (<see cref="CsvWriterCensus.GroupedNumbersJoinedToText"/>).</para>
    ///
    /// <para><b>THE REMAINING LIMIT (brief ruling SR3):</b> an Excel writer whose method name has no 'Csv' and whose
    /// callers name no .csv literal is not enumerated; this is a TRIPWIRE limit, not a guarantee.</para>
    /// </summary>
    public sealed class PageCsvCellCensusTests
    {
        private const string Ruling =
            "ruling 2026-12-01-0911 (audit CSVs stay unguarded, risk accepted)";

        /// <summary>Adrian 2026-12-01 12:23: the Vulnerability Assessment CSV is machine-ingested like the audit CSVs.</summary>
        private const string VaRuling =
            "ruling 2026-12-01-1223 (VA CSV matches the audit CSVs)";

        private static bool CitesARuling(string why) =>
            why.Contains(Ruling, StringComparison.Ordinal) || why.Contains(VaRuling, StringComparison.Ordinal);

        private readonly ITestOutputHelper _out;

        public PageCsvCellCensusTests(ITestOutputHelper output) => _out = output;

        internal enum Consumer
        {
            /// <summary>A person opens it in Excel: every cell is a PageCsv.Cell or PageCsv.Number call.</summary>
            Excel,

            /// <summary>A program reads it back: bytes unchanged, exempt, consumer named.</summary>
            Machine,

            /// <summary>The enumerator matched it and it writes no CSV cell: exempt with the reason.</summary>
            NotCsv,
        }

        internal sealed record WriterRow(Consumer Consumer, string Why);

        /// <summary>
        /// ONE ROW PER WRITER the enumerator finds, keyed <c>path::Type.Method</c> (a Razor page by its <c>.razor</c>
        /// path). A new writer with no row fails the census; so does a row the enumerator no longer finds.
        /// </summary>
        internal static readonly IReadOnlyDictionary<string, WriterRow> Writers = new Dictionary<string, WriterRow>(StringComparer.Ordinal)
        {
            // ── Excel-opened: page downloads and files saved for a person ──
            ["Pages/AuditLogViewer.razor::AuditLogViewer.ExportCsv"] = new(Consumer.Excel, "audit log export, saved for a person"),
            ["Pages/BlockingForensics.razor::BlockingForensics.ExportCsv"] = new(Consumer.Excel, "page download"),
            ["Pages/DbaTools.razor::DbaTools.ExportCsv"] = new(Consumer.Excel, "page download and clipboard"),
            ["Pages/DiagnosticsRoadmap.razor::DiagnosticsRoadmap.ExportCsv"] = new(Consumer.Excel, "action plan, saved for a person"),
            ["Pages/FullAudit.razor::FullAudit.AutoExportAuditResults"] = new(Consumer.Excel, "FullAudit_*.csv summary and per-script files, saved for a person"),
            ["Pages/FullAudit.razor::FullAudit.ExportSummaryCsvAsync"] = new(Consumer.Excel, "summary saved to Downloads"),
            ["Pages/ServerConfigDiff.razor::ServerConfigDiff.ExportCsvAsync"] = new(Consumer.Excel, "page download"),
            ["Pages/Sessions.razor::Sessions.ExportToCsv"] = new(Consumer.Excel, "page download"),
            ["Pages/Settings.razor.cs::Settings.ExportAccessReviewReport"] = new(Consumer.Excel, "access review report saved to Downloads"),
            ["Data/Services/BenchmarkCsv.cs::BenchmarkCsv.Build"] = new(Consumer.Excel, "the Benchmark page download (rule c: Pages/Benchmark.razor ExportCsv)"),
            ["Cli/CsvResultWriter.cs::CsvResultWriter.BuildQuickCheckPageCsv"] =
                new(Consumer.Excel, "QuickCheck_*.csv written by Pages/QuickCheck.razor AutoExportQuickCheckResults (brief R14)"),

            // ── Machine-ingested: bytes unchanged (Adrian 2026-12-01 09:11) ──
            // Small gate K1-G02: four readers, three of them programs, so the file keeps dev main's bytes.
            ["Data/Services/SqlAssessmentService.cs::SqlAssessmentService.ExportToCsv"] =
                new(Consumer.Machine, "VulnerabilityAssessment_*.csv: read by a person in Excel, by the app's own Import "
                    + "(Pages/VulnerabilityAssessment.razor.cs ImportFromCsv), by the app's auto-upload (UploadLocalCsvAsync) and by "
                    + "the SQLDBA chain's VA import, which routes by the file name; " + VaRuling),
            ["Cli/CsvResultWriter.cs::CsvResultWriter.Write"] =
                new(Consumer.Machine, "the CLI's audit_*.csv, read by the operator's scripts; " + Ruling),
            ["Data/DiagnosticScriptRunner.cs::DiagnosticScriptRunner.ExportToCsv"] =
                new(Consumer.Machine, "output/*.csv read back by AuditOutputScanner, SpBlitzDataset, SpTriageDataset and PortalPublishRunner, "
                    + "uploaded by AzureBlobExportService to the SQLDBA chain; " + Ruling),
            ["Data/Services/ScheduledTaskEngine.cs::ScheduledTaskEngine.ExportToCsv"] =
                new(Consumer.Machine, "scheduled-task output/*.csv, read back and uploaded like the audit CSVs; " + Ruling),
            // Found by rule (d) only (brief ruling SR3): the method name holds Csv, no caller names a .csv literal.
            ["Data/Services/AzureBlobExportService.cs::AzureBlobExportService.DataTableToCsv"] =
                new(Consumer.Machine, "the query-result CSV ExportRawCsvAsync uploads to the blob container for the SQLDBA chain's loader "
                    + "(brief R11); " + Ruling),
            ["Data/Services/Portal/Export/ExportPackBuilder.cs::ExportPackBuilder.WriteCsv"] =
                new(Consumer.Machine, "every dataset CSV inside the portal export pack, read by the portal's ingest (brief R11); " + Ruling),

            // ── Matched by the rule, writes no CSV cell ──
            ["Data/Services/AzureBlobExportService.cs::AzureBlobExportService.SanitizeBlobName"] =
                new(Consumer.NotCsv, "builds a blob NAME one character at a time for BuildBlobName (which names the .csv); it writes no cell"),
            // Found by rule (d) only: the name holds Csv and the method appends in a loop, and no CSV cell is written.
            ["Data/Services/AzureBlobExportService.cs::AzureBlobExportService.UploadOutputFolderCsvsAsync"] =
                new(Consumer.NotCsv, "uploads CSV files that already exist; its loop appends upload error messages to a list, never a cell"),
            ["Data/Services/Portal/Export/SpBlitzDataset.cs::SpBlitzDataset.ReadCsv"] =
                new(Consumer.NotCsv, "a CSV READER: it appends the characters of the field it is parsing; it writes no file"),
            ["Data/Services/Portal/Export/SpTriageDataset.cs::SpTriageDataset.ReadCsv"] =
                new(Consumer.NotCsv, "a CSV READER: it appends the characters of the field it is parsing; it writes no file"),
        };

        /// <summary>
        /// MACHINE WRITERS THE BRIEF NAMES (R11) THAT RULES (a) TO (d) DO NOT FIND, PINNED BY NAME (brief ruling SR3).
        /// Each builds its rows in a method whose name holds no Csv and whose callers name no .csv literal, or builds
        /// them with no Append call at all. They are machine-read and unchanged (the ruling above), so no cell of
        /// theirs is owed a guard. The census asserts each member is still DECLARED (a rename or a move goes red) and
        /// that the enumerator still does not find it (a pinned member it starts to find belongs in
        /// <see cref="Writers"/>). It does not check their cells.
        /// </summary>
        internal static readonly IReadOnlyDictionary<string, string> PinnedMachineWriters = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["Data/Services/Portal/Export/CheckResultsDataset.cs::CheckResultsDataset.Project"] =
                "one check_results row as a string[] for ExportPackBuilder.WriteCsv; read by the portal's ingest (brief R11); " + Ruling,
            ["Data/Services/Portal/Export/SpBlitzDataset.cs::SpBlitzDataset.CollectAsync"] =
                "the sp_Blitz dataset rows, read back from the audit CSV and handed to ExportPackBuilder.WriteCsv; read by the portal's ingest (brief R11); " + Ruling,
            ["Data/Services/Portal/Export/SpTriageDataset.cs::SpTriageDataset.Reshape"] =
                "the sp_triage dataset rows as string[] for ExportPackBuilder.WriteCsv; read by the portal's ingest (brief R11); " + Ruling,
            ["Data/Services/Portal/Export/Datasets/ChecksInventoryDataset.cs::ChecksInventoryDataset.BuildInventory"] =
                "the checks inventory rows as string[] for ExportPackBuilder.WriteCsv; read by the portal's ingest (brief R11); " + Ruling,
            ["Data/Services/Portal/IdentityManifestExporter.cs::IdentityManifestExporter.SerializeManifest"] =
                "the pipe-separated identity manifest written beside the audit CSV (a .psv, not a CSV), read by portal-ingest.ps1 (brief R11); " + Ruling,
            ["Data/Services/Portal/PortalPublishRunner.cs::PortalPublishRunner.BuildArgs"] =
                "named by brief R11; as read on 2026-12-01 this type writes no CSV cell: it hands an existing CSV path to portal-ingest.ps1; " + Ruling,
        };

        // ── BEHAVIOUR: the shared cell helper ────────────────────────────────────────────────────────────

        [Theory]
        [InlineData("abc", false, "abc")]
        [InlineData("-1", false, "-1")]
        [InlineData("-0.5", false, "-0.5")]
        [InlineData("+3", false, "+3")]
        [InlineData("+1.5e2", false, "+1.5e2")]
        [InlineData("=HYPERLINK(\"x\")", false, "\"'=HYPERLINK(\"\"x\"\")\"")]
        [InlineData("@SUM(A1)", false, "'@SUM(A1)")]
        [InlineData("+cmd", false, "'+cmd")]
        [InlineData("-cmd", false, "'-cmd")]
        [InlineData("\tcmd", false, "'\tcmd")]
        [InlineData("\rcmd", false, "\"'\rcmd\"")]
        [InlineData("a,b", false, "\"a,b\"")]
        [InlineData("line1\rline2", false, "\"line1\rline2\"")]
        [InlineData("line1\nline2", false, "\"line1\nline2\"")]
        [InlineData(null, false, "")]
        [InlineData("", false, "")]
        [InlineData(null, true, "\"\"")]
        [InlineData("", true, "\"\"")]
        [InlineData("-1", true, "\"-1\"")]
        [InlineData("=1+1", true, "\"'=1+1\"")]
        // K1 shape rows (brief): a decimal comma from SQL is TEXT, a phone number is text, a SQL comment is text.
        [InlineData("-0,5", false, "\"'-0,5\"")]
        [InlineData("-1,234", false, "\"'-1,234\"")]
        [InlineData("+64 21 555", false, "'+64 21 555")]
        [InlineData("-- comment", false, "'-- comment")]
        [InlineData("a\r\nb", false, "\"a\r\nb\"")]
        [InlineData("\"q\"", false, "\"\"\"q\"\"\"")]
        // Small gate K1-G04: the signed-number exemption is for a FINITE number. Red at 1e948d59: these passed unguarded.
        [InlineData("-Infinity", false, "'-Infinity")]
        [InlineData("+Infinity", false, "'+Infinity")]
        [InlineData("-NaN", false, "'-NaN")]
        [InlineData("+NaN", false, "'+NaN")]
        [InlineData("+1e400", false, "'+1e400")]
        [InlineData("-1e308", false, "-1e308")]
        public void PageCsvCell_MatchesInvariantExpectations(string? input, bool alwaysQuote, string expected)
        {
            Assert.Equal(expected, PageCsv.Cell(input, alwaysQuote));
        }

        [Fact]
        public void BenchmarkCsv_neutralises_formula_payloads()
        {
            var benchRow = new BenchmarkCsv.BenchmarkCsvRow(
                MetricLabel: "=HYPERLINK(\"http://evil\")",
                Unit: "ms",
                Values: new Dictionary<string, double> { { "=srv", 1.25 } });
            var benchCsv = BenchmarkCsv.Build(new[] { "=srv" }, new[] { benchRow });
            Assert.Contains("\"'=srv\"", benchCsv);
            Assert.Contains("\"'=HYPERLINK(\"\"http://evil\"\") (ms)\"", benchCsv);
            // The Vulnerability Assessment file is machine-read since 2026-12-01 12:23 (small gate K1-G02): its bytes are
            // pinned by PageCsvExcelWriterTests.Vulnerability_assessment_csv_is_machine_read_and_keeps_dev_mains_bytes.
        }

        // ── THE CENSUS ───────────────────────────────────────────────────────────────────────────────

        private CsvWriterCensus ReadProduct(out HashSet<string> razorPaths) =>
            CsvWriterCensus.Over(ProductSources(_out, out razorPaths));

        /// <summary>
        /// THE PRODUCT'S SOURCE, AS EVERY SYNTAX CENSUS OF THIS LANE READS IT: each product <c>.cs</c> file from disk
        /// (null symbols: parsed both ways, see <see cref="SyntaxRoots"/>) and the C# the Razor generator wrote for
        /// each page, keyed by its <c>.razor</c> path, with the symbols the build used. No <c>.razor</c> text is read.
        /// Fails, never skips, when the Razor half cannot be read (a Debug build has no embedded PDB).
        /// </summary>
        internal static List<(string Path, string Text, IReadOnlyList<string>? Symbols)> ProductSources(
            ITestOutputHelper output, out HashSet<string> razorPaths)
        {
            ProductAssemblyBuildConfiguration.RequireTheBuildConfigurationTheseNumbersWereFrozenIn(
                typeof(PageCsv).Assembly, output,
                "the Razor-generated documents a syntax census parses (embedded in a Release build only)");

            var sources = new List<(string Path, string Text, IReadOnlyList<string>? Symbols)>();
            var root = RawPassedScan.RepoRoot().FullName;
            foreach (var file in ProductCsFiles(root))
                sources.Add((Path.GetRelativePath(root, file).Replace('\\', '/'), File.ReadAllText(file), null));
            var diskCount = sources.Count;

            // Generated Razor text is parsed with the symbols the build used: between markup, an #if region the build
            // did not compile is not valid C# (RazorGeneratedSources.PreprocessorSymbols).
            var assembly = typeof(PageCsv).Assembly.Location;
            var symbols = RazorGeneratedSources.PreprocessorSymbols(assembly);
            razorPaths = new HashSet<string>(StringComparer.Ordinal);
            foreach (var doc in RazorGeneratedSources.Read(assembly))
            {
                razorPaths.Add(doc.RazorPath);
                sources.Add((doc.RazorPath, doc.Text, symbols));
            }

            output.WriteLine($"sources parsed: {diskCount} .cs files from disk, {razorPaths.Count} Razor pages from the embedded PDB");
            Assert.True(diskCount > 100, $"liveness: only {diskCount} product .cs files were found under {root}");
            Assert.True(razorPaths.Count > 0, "liveness: no Razor-generated document was read");
            return sources;
        }

        /// <summary>The syntax roots of one source: one parse with the given symbols (generated Razor text), or, for a
        /// <c>.cs</c> file with conditional compilation, one parse with no symbol and one with every symbol its #if
        /// lines name. A census that walks both roots of a file reports a site once (it keys on path and line).</summary>
        internal static IEnumerable<SyntaxNode> SyntaxRoots(string path, string text, IReadOnlyList<string>? symbols) =>
            CsvWriterCensus.Parse(path, text, symbols);

        /// <summary>The product's own .cs files: the folders the product compiles from, never Tests, bin or obj.
        /// Data/Services/Analysis is removed from the compile (SQLTriage.csproj, Compile Remove), so it is not read.</summary>
        private static IEnumerable<string> ProductCsFiles(string root)
        {
            var sep = Path.DirectorySeparatorChar;
            var files = new List<string>(Directory.EnumerateFiles(root, "*.cs", SearchOption.TopDirectoryOnly));
            foreach (var folder in new[] { "Data", "Pages", "Components", "Cli", "Mcp" })
            {
                var dir = Path.Combine(root, folder);
                if (Directory.Exists(dir)) files.AddRange(Directory.EnumerateFiles(dir, "*.cs", SearchOption.AllDirectories));
            }

            return files
                .Where(f => !f.Contains($"{sep}obj{sep}", StringComparison.OrdinalIgnoreCase)
                         && !f.Contains($"{sep}bin{sep}", StringComparison.OrdinalIgnoreCase)
                         && !f.Contains($"{sep}Data{sep}Services{sep}Analysis{sep}", StringComparison.OrdinalIgnoreCase))
                .OrderBy(f => f, StringComparer.Ordinal);
        }

        [Fact]
        public void Every_csv_writer_is_registered_and_every_Excel_writer_guards_every_cell()
        {
            var census = ReadProduct(out var razorPaths);

            foreach (var w in census.Writers.Values.OrderBy(w => w.Key, StringComparer.Ordinal))
                _out.WriteLine($"WRITER {w.Key}  [{string.Join("; ", w.Why)}]  "
                    + (Writers.TryGetValue(w.Key, out var row) ? row.Consumer + ": " + row.Why : "UNREGISTERED"));

            var problems = new List<string>();

            // 1. Every writer found has a row.
            problems.AddRange(census.Writers.Keys.Where(k => !Writers.ContainsKey(k)).OrderBy(k => k, StringComparer.Ordinal)
                .Select(k => $"UNREGISTERED CSV WRITER {k} (found by: {string.Join("; ", census.Writers[k].Why)}). Add a row to "
                           + "PageCsvCellCensusTests.Writers: Excel if a person opens the file (then every cell is PageCsv.Cell or "
                           + "PageCsv.Number), Machine with the consumer named, or NotCsv with the reason."));

            // 2. Every row is still found. A Razor page the community build removes has no generated document in
            //    that assembly: its row is excused ONLY on the community leg and only when THE ONE RULE
            //    (CommunityCompiledOut) proves the page removed (round A3-6, ruling A36C-3); a full build has every page.
            foreach (var key in Writers.Keys.OrderBy(k => k, StringComparer.Ordinal))
            {
                if (census.Writers.ContainsKey(key)) continue;
                var path = key.Substring(0, key.IndexOf("::", StringComparison.Ordinal));
                var isRazor = path.EndsWith(".razor", StringComparison.Ordinal);
                if (isRazor && !razorPaths.Contains(path) && BuildModules.Community && SQLTriage.Tests.Build.CommunityCompiledOut.ExcuseRazorPath(path, _out))
                {
                    _out.WriteLine($"row {key}: the page is not in this build profile; checked on the full profile");
                    continue;
                }
                problems.Add($"STALE ROW {key}: the enumerator no longer finds this writer. Remove the row, or find out why "
                           + "the method stopped matching (renamed, moved, or it no longer appends in a loop).");
            }

            // 3. Every Excel writer guards every cell.
            foreach (var kv in Writers.Where(kv => kv.Value.Consumer == Consumer.Excel).OrderBy(kv => kv.Key, StringComparer.Ordinal))
                if (census.Writers.TryGetValue(kv.Key, out var writer))
                    problems.AddRange(census.UnguardedCells(writer)
                        .Select(v => $"UNGUARDED CELL in {kv.Key} at {v.Where}: `{v.Text}` is appended to a CSV a person opens in Excel "
                                   + "and is not a PageCsv.Cell or PageCsv.Number call."));

            // 3b. No Excel writer turns an object cell into text itself (small gate K1-G03).
            foreach (var kv in Writers.Where(kv => kv.Value.Consumer == Consumer.Excel).OrderBy(kv => kv.Key, StringComparer.Ordinal))
                if (census.Writers.TryGetValue(kv.Key, out var writer))
                    problems.AddRange(census.ObjectCells(writer)
                        .Select(v => $"OBJECT CELL in {kv.Key} at {v.Where}: `{v.Text}` is an object cell: use PageCsv.Value "
                                   + "(a boxed number must be written with the invariant culture, not as text)."));

            // 4. An exemption says who reads the file; a machine exemption cites the ruling.
            problems.AddRange(Writers.Where(kv => kv.Value.Consumer == Consumer.Machine && !CitesARuling(kv.Value.Why))
                .Select(kv => $"ROW {kv.Key}: a Machine exemption must cite {Ruling} or {VaRuling}"));
            problems.AddRange(Writers.Where(kv => kv.Value.Why.Trim().Length < 10).Select(kv => $"ROW {kv.Key}: name the consumer or the reason"));

            // 5. A machine writer pinned by name (no rule finds it) is still declared, is not also a found writer, and
            //    cites the ruling.
            foreach (var kv in PinnedMachineWriters.OrderBy(kv => kv.Key, StringComparer.Ordinal))
            {
                _out.WriteLine($"PINNED {kv.Key}  {kv.Value}");
                if (!census.Declares(kv.Key))
                    problems.Add($"PINNED MACHINE WRITER {kv.Key} is no longer declared (renamed, moved or removed). Find where the rows "
                               + "are built now and pin that member, or give it a row in Writers if the enumerator finds it.");
                if (census.Writers.ContainsKey(kv.Key) || Writers.ContainsKey(kv.Key))
                    problems.Add($"PINNED MACHINE WRITER {kv.Key} is found by the enumerator now: move it from PinnedMachineWriters to Writers.");
                if (!kv.Value.Contains(Ruling, StringComparison.Ordinal))
                    problems.Add($"PINNED MACHINE WRITER {kv.Key}: a machine exemption must cite {Ruling}");
            }

            Assert.True(problems.Count == 0, "CSV writer census (K1):\n" + string.Join("\n", problems));
        }

        [Fact]
        public void Liveness_the_enumerator_finds_page_writers_and_the_exempt_machine_writers_by_structure()
        {
            var census = ReadProduct(out var razorPaths);

            // A page writer in Razor-generated source (rule a + b), one in a code-behind .cs, one reached only by rule (c),
            // and the audit runner's machine writer (exempt; reached by rule c from ExportScriptToCsv).
            var razorWriters = census.Writers.Keys.Where(k => razorPaths.Contains(k.Substring(0, k.IndexOf("::", StringComparison.Ordinal)))).ToList();
            Assert.True(razorWriters.Count > 0, "the enumerator found no CSV writer in any Razor-generated document");
            // Required wherever the page is compiled (round A3-6): not asked only when THE ONE RULE proves the
            // community build removes Pages/DbaTools.razor. Measured 2026-12-02: the community build keeps it.
            if (!(BuildModules.Community && SQLTriage.Tests.Build.CommunityCompiledOut.ExcuseRazorPath("Pages/DbaTools.razor", _out)))
                Assert.Contains("Pages/DbaTools.razor::DbaTools.ExportCsv", census.Writers.Keys);
            Assert.Contains("Pages/Settings.razor.cs::Settings.ExportAccessReviewReport", census.Writers.Keys);
            Assert.Contains("Data/Services/BenchmarkCsv.cs::BenchmarkCsv.Build", census.Writers.Keys);
            Assert.Contains("Data/DiagnosticScriptRunner.cs::DiagnosticScriptRunner.ExportToCsv", census.Writers.Keys);
            Assert.Equal(Consumer.Machine, Writers["Data/DiagnosticScriptRunner.cs::DiagnosticScriptRunner.ExportToCsv"].Consumer);
            // Rule (d) alone finds this one: no caller of it names a .csv literal.
            Assert.Contains("Data/Services/Portal/Export/ExportPackBuilder.cs::ExportPackBuilder.WriteCsv", census.Writers.Keys);
            Assert.Contains(census.Writers["Data/Services/Portal/Export/ExportPackBuilder.cs::ExportPackBuilder.WriteCsv"].Why, w => w.StartsWith("(d)", StringComparison.Ordinal));

            // The machine writer really is unguarded source: the checker reports cells in it, so "exempt" is a decision
            // recorded in the table and not a blind spot of the checker.
            var runner = census.Writers["Data/DiagnosticScriptRunner.cs::DiagnosticScriptRunner.ExportToCsv"];
            Assert.NotEmpty(census.UnguardedCells(runner));
        }

        // ── THE CHECKER'S OWN CONTROLS (fixtures: the shapes the product's writers really have) ────────────────────

        private const string FixtureHead = @"
using System.Text;
namespace Fx
{
    internal static class PageCsv { internal static string Cell(string v, bool alwaysQuote = false) => v; internal static string Number(System.IFormattable v, string f = null) => """"; internal static string Value(object v, bool alwaysQuote = false) => """"; }
";

        private static CsvWriterCensus Fixture(string members) =>
            CsvWriterCensus.Over(new (string, string, IReadOnlyList<string>?)[]
            {
                ("Fx/Page.cs", FixtureHead + "    public class Page\n    {\n" + members + "\n    }\n}\n", null),
            });

        [Fact]
        public void Control_a_raw_cell_in_each_shape_the_writers_use_is_reported()
        {
            var census = Fixture(@"
        private const string Header = ""a,b"";
        private static string Esc(string v) => PageCsv.Cell(v);
        private static string Bare(string v) => v.Replace(""x"", ""y"");
        public string Interpolated(System.Collections.Generic.List<Row> rows)
        {
            var sb = new StringBuilder(); var name = ""f.csv"";
            foreach (var r in rows) sb.AppendLine($""{Esc(r.A)},{r.B}"");
            return sb.ToString();
        }
        public string Joined(System.Collections.Generic.List<Row> rows)
        {
            var sb = new StringBuilder(); var name = ""f.csv"";
            foreach (var r in rows) sb.AppendLine(string.Join("","", Esc(r.A), r.N));
            return sb.ToString();
        }
        public string Chained(System.Collections.Generic.List<Row> rows)
        {
            var sb = new StringBuilder(); var name = ""text/csv"";
            foreach (var r in rows) sb.Append(Esc(r.A)).Append(',').Append(r.N).AppendLine();
            return sb.ToString();
        }
        public string ThroughALocal(System.Collections.Generic.List<Row> rows)
        {
            var sb = new StringBuilder(); var name = ""f.csv"";
            foreach (var r in rows) { var line = Esc(r.A); line += "","" + r.B; sb.AppendLine(line); }
            return sb.ToString();
        }
        public string ThroughABareWrapper(System.Collections.Generic.List<Row> rows)
        {
            var sb = new StringBuilder(); var name = ""f.csv"";
            foreach (var r in rows) sb.AppendLine(Bare(r.A));
            return sb.ToString();
        }
        public string ThroughASelect(System.Collections.Generic.List<Row> rows, string[] cols)
        {
            var sb = new StringBuilder(); var name = ""f.csv"";
            foreach (var r in rows) sb.AppendLine(string.Join("","", System.Linq.Enumerable.Select(cols, c => r.A)));
            return sb.ToString();
        }
        public string ExtensionOnly(System.Collections.Generic.List<Row> rows)
        {
            var sb = new StringBuilder();
            foreach (var r in rows) sb.AppendLine(r.A);
            return Save(sb.ToString(), ""csv"");
        }
        private static string Save(string text, string ext) => text;
        public class Row { public string A; public string B; public int N; }");

            foreach (var name in new[] { "Interpolated", "Joined", "Chained", "ThroughALocal", "ThroughABareWrapper", "ThroughASelect", "ExtensionOnly" })
            {
                Assert.True(census.Writers.TryGetValue("Fx/Page.cs::Page." + name, out var w), name + " was not enumerated as a CSV writer");
                var cells = census.UnguardedCells(w!);
                Assert.True(cells.Count == 1, $"{name}: expected exactly one unguarded cell, got {cells.Count}: {string.Join(" | ", cells.Select(c => c.Text))}");
            }
        }

        [Fact]
        public void Control_guarded_cells_in_every_accepted_shape_pass_and_rule_c_and_the_builder_rule_enumerate()
        {
            var census = Fixture(@"
        private const string Header = ""a,b"";
        private static string Esc(string v) => PageCsv.Cell(v);
        private static string Tail(Row r) => string.Join("","", PageCsv.Cell(r.A), PageCsv.Number(r.N));
        public string Guarded(System.Collections.Generic.List<Row> rows, string[] cols)
        {
            static string Q(string s) => PageCsv.Cell(s, alwaysQuote: true);
            var sb = new StringBuilder(); var name = $""f_{rows.Count}.csv"";
            sb.AppendLine(Header);
            sb.AppendLine(string.Join("","", System.Linq.Enumerable.Select(cols, c => PageCsv.Cell(c))));
            foreach (var r in rows)
            {
                var n = r.N > 0 ? PageCsv.Number(r.N) : string.Empty;
                var line = string.Join("","", Esc(r.A), Q(r.B), n, PageCsv.Number(r.N, ""0"") + ""%"", PageCsv.Value(r.O), PageCsv.Value(r.Map[""k""], alwaysQuote: true));
                line += "","" + Esc(r.B);
                sb.AppendLine(line);
                sb.Append(Q(r.A)).Append(',').Append(n).Append(',').Append(Tail(r)).AppendLine();
                sb.AppendLine($""{Esc(r.A)},{PageCsv.Number(r.N)},{(r.N > 0 ? ""1"" : ""0"")}"");
                var vals = System.Linq.Enumerable.Select(cols, c => { var v = r.A; return PageCsv.Cell(v); });
                sb.AppendLine(string.Join("","", vals));
            }
            return sb.ToString();
        }
        public void Page(System.Collections.Generic.List<Row> rows)
        {
            var csv = Service.Build(rows);
            var sb = new StringBuilder();
            Fill(sb, rows);
            System.IO.File.WriteAllText(""out.csv"", csv + sb);
        }
        private static void Fill(StringBuilder sb, System.Collections.Generic.List<Row> rows)
        {
            foreach (var r in rows) sb.AppendLine(r.A);
        }
        public string NotAWriter(System.Collections.Generic.List<Row> rows)
        {
            var sb = new StringBuilder();
            foreach (var r in rows) sb.AppendLine(r.A);
            return sb.ToString();
        }
        public string RowsToCSV(System.Collections.Generic.List<Row> rows)
        {
            var sb = new StringBuilder();
            foreach (var r in rows) sb.AppendLine(r.A);
            return sb.ToString();
        }
        private static string CsvNoLoop(string v) => v;
        public class Row { public string A; public string B; public int N; public object O; public System.Collections.Generic.Dictionary<string, object> Map; }
    }
    public static class Service
    {
        public static string Build(System.Collections.Generic.List<Page.Row> rows)
        {
            var sb = new StringBuilder();
            foreach (var r in rows) sb.AppendLine(r.A);
            return sb.ToString();
        }");

            Assert.True(census.Writers.TryGetValue("Fx/Page.cs::Page.Guarded", out var guarded), "Guarded was not enumerated");
            var cells = census.UnguardedCells(guarded!);
            Assert.True(cells.Count == 0, "a guarded shape was reported: " + string.Join(" | ", cells.Select(c => c.Where + " " + c.Text)));
            Assert.Empty(census.ObjectCells(guarded!));
            Assert.Empty(census.GroupedNumbersJoinedToText(guarded!));

            // Rule (c): Service.Build names no .csv; the page that does calls it. The builder rule: Fill takes the page's StringBuilder.
            Assert.Contains("Fx/Page.cs::Service.Build", census.Writers.Keys);
            Assert.Contains("Fx/Page.cs::Page.Fill", census.Writers.Keys);
            Assert.Single(census.UnguardedCells(census.Writers["Fx/Page.cs::Service.Build"]));
            // A method that appends in a loop and has nothing to do with a CSV is not a writer; nor is Page (no loop).
            Assert.DoesNotContain("Fx/Page.cs::Page.NotAWriter", census.Writers.Keys);
            Assert.DoesNotContain("Fx/Page.cs::Page.Page", census.Writers.Keys);
            // Rule (d): the same body under a name that holds Csv (any case) is a writer, with no .csv literal anywhere
            // near it; a Csv-named method that appends nothing in a loop is not.
            Assert.Contains("Fx/Page.cs::Page.RowsToCSV", census.Writers.Keys);
            Assert.Single(census.UnguardedCells(census.Writers["Fx/Page.cs::Page.RowsToCSV"]));
            Assert.DoesNotContain("Fx/Page.cs::Page.CsvNoLoop", census.Writers.Keys);
            Assert.True(census.Declares("Fx/Page.cs::Page.CsvNoLoop"));
            Assert.False(census.Declares("Fx/Page.cs::Page.NoSuchMember"));
        }

        [Fact]
        public void Control_an_object_cell_turned_to_text_and_a_grouped_number_joined_to_text_are_reported()
        {
            var census = Fixture(@"
        public string Objects(System.Collections.Generic.List<Row> rows, string[] cols)
        {
            var sb = new StringBuilder(); var name = ""f.csv"";
            foreach (var r in rows)
            {
                sb.AppendLine(string.Join("","", System.Linq.Enumerable.Select(cols, c => PageCsv.Cell(r.Map[c]?.ToString(), alwaysQuote: true))));
                var v = r.Map.TryGetValue(""k"", out var val) ? val?.ToString() ?? """" : """";
                sb.AppendLine(PageCsv.Cell(v));
                sb.AppendLine(PageCsv.Cell(r.Map[""k""].ToString()));
                sb.AppendLine(PageCsv.Cell(r.N.ToString()));
            }
            return sb.ToString();
        }
        public string Grouped(System.Collections.Generic.List<Row> rows)
        {
            var sb = new StringBuilder(); var name = ""f.csv"";
            foreach (var r in rows)
            {
                sb.AppendLine(PageCsv.Number(r.N, ""N0"") + ""%"");
                sb.AppendLine(PageCsv.Number(r.N, ""#,##0"") + ""%"");
                sb.AppendLine(PageCsv.Number(r.N, ""N0""));
                sb.AppendLine(PageCsv.Number(r.N, ""0"") + ""%"");
            }
            return sb.ToString();
        }
        public class Row { public string A; public int N; public System.Collections.Generic.Dictionary<string, object> Map; }");

            var objects = census.ObjectCells(census.Writers["Fx/Page.cs::Page.Objects"]);
            Assert.True(objects.Count == 3, "expected the three object cells (element access twice, the out local once), got "
                + objects.Count + ": " + string.Join(" | ", objects.Select(c => c.Text)));
            var grouped = census.GroupedNumbersJoinedToText(census.Writers["Fx/Page.cs::Page.Grouped"]);
            Assert.True(grouped.Count == 2, "expected the two grouped formats joined to text, got "
                + grouped.Count + ": " + string.Join(" | ", grouped.Select(c => c.Text)));
        }

        // ── THE ENUMERATOR AND THE CELL CHECKER ──────────────────────────────────────────────────────────

        /// <summary>Syntax-tree census of CSV writers. See the class comment for the rule and its stated limits.
        /// It reads STRUCTURE: Roslyn syntax trees of the product sources.</summary>
        internal sealed class CsvWriterCensus
        {
            internal sealed record Unguarded(string Where, string Text);

            internal sealed class Method
            {
                public string Key = "";
                public string TypeName = "";
                public string Name = "";
                public List<MethodDeclarationSyntax> Decls = new();
                public HashSet<string> Why = new(StringComparer.Ordinal);
                public bool NamesCsv, NameHoldsCsv, AppendsInLoop, ReturnsString;
            }

            private static readonly HashSet<string> AppendNames = new(StringComparer.Ordinal)
            {
                "Append", "AppendLine", "AppendJoin", "AppendFormat", "Write", "WriteLine", "WriteAsync", "WriteLineAsync",
            };

            private static readonly HashSet<string> BuilderTypes = new(StringComparer.Ordinal)
            {
                "StringBuilder", "StreamWriter", "TextWriter", "StringWriter",
            };

            // Receivers that are never a CSV: the console and the debugger.
            private static readonly HashSet<string> NotACsvReceiver = new(StringComparer.Ordinal) { "Console", "Debug", "Trace" };

            private readonly Dictionary<string, Method> _all = new(StringComparer.Ordinal);
            private readonly Dictionary<string, List<Method>> _byTypeAndName = new(StringComparer.Ordinal);
            private readonly Dictionary<string, List<Method>> _byName = new(StringComparer.Ordinal);
            private readonly HashSet<string> _typeNames = new(StringComparer.Ordinal);
            private readonly HashSet<string> _constFields = new(StringComparer.Ordinal);   // Type.Name

            /// <summary>The CSV writers found, by key.</summary>
            public Dictionary<string, Method> Writers { get; } = new(StringComparer.Ordinal);

            /// <summary>True when a method with this key (<c>path::Type.Method</c>) is declared in the parsed sources,
            /// writer or not. The pinned machine writers are checked through it.</summary>
            public bool Declares(string key) => _all.ContainsKey(key);

            /// <summary><paramref name="sources"/>: path, text, and the preprocessor symbols to parse with. Null symbols
            /// (a .cs file from disk) means "both ways", see <see cref="Parse"/>.</summary>
            internal static CsvWriterCensus Over(IEnumerable<(string Path, string Text, IReadOnlyList<string>? Symbols)> sources)
            {
                var c = new CsvWriterCensus();
                foreach (var (path, text, symbols) in sources)
                    foreach (var root in Parse(path, text, symbols))
                        c.Index(path, root);
                c.Enumerate();
                return c;
            }

            /// <summary>With symbols given, one parse with exactly those (generated Razor text, the build's own). With
            /// none, a file with conditional compilation is parsed twice, with no symbol and with every symbol its
            /// active #if lines name, so a writer in either branch is seen.</summary>
            internal static IEnumerable<SyntaxNode> Parse(string path, string text, IReadOnlyList<string>? given)
            {
                if (given != null)
                {
                    yield return CSharpSyntaxTree.ParseText(text, new CSharpParseOptions(preprocessorSymbols: given), path: path).GetRoot();
                    yield break;
                }

                var plain = CSharpSyntaxTree.ParseText(text, path: path).GetRoot();
                yield return plain;

                var symbols = plain.DescendantTrivia(descendIntoTrivia: true)
                    .Select(t => t.GetStructure())
                    .Where(s => s is IfDirectiveTriviaSyntax || s is ElifDirectiveTriviaSyntax)
                    .SelectMany(s => s!.DescendantNodes().OfType<IdentifierNameSyntax>())
                    .Select(i => i.Identifier.ValueText).Distinct(StringComparer.Ordinal).ToList();
                if (symbols.Count > 0)
                    yield return CSharpSyntaxTree.ParseText(text, new CSharpParseOptions(preprocessorSymbols: symbols), path: path).GetRoot();
            }

            private static string TypeNameOf(SyntaxNode node) =>
                node.Ancestors().OfType<TypeDeclarationSyntax>().FirstOrDefault()?.Identifier.ValueText ?? "";

            private void Index(string path, SyntaxNode root)
            {
                foreach (var type in root.DescendantNodes().OfType<TypeDeclarationSyntax>())
                {
                    _typeNames.Add(type.Identifier.ValueText);
                    foreach (var field in type.Members.OfType<FieldDeclarationSyntax>().Where(f => f.Modifiers.Any(SyntaxKind.ConstKeyword)))
                        foreach (var v in field.Declaration.Variables)
                            _constFields.Add(type.Identifier.ValueText + "." + v.Identifier.ValueText);
                }

                foreach (var decl in root.DescendantNodes().OfType<MethodDeclarationSyntax>())
                {
                    var typeName = TypeNameOf(decl);
                    var name = decl.Identifier.ValueText;
                    var key = path + "::" + typeName + "." + name;
                    if (!_all.TryGetValue(key, out var m))
                    {
                        // Rule (d): the declared identifier itself, read from the syntax tree.
                        m = new Method { Key = key, TypeName = typeName, Name = name, NameHoldsCsv = name.Contains("Csv", StringComparison.OrdinalIgnoreCase) };
                        _all[key] = m;
                        Bucket(_byTypeAndName, typeName + "." + name).Add(m);
                        Bucket(_byName, name).Add(m);
                    }
                    m.Decls.Add(decl);
                    m.NamesCsv |= NamesCsv(decl);
                    m.AppendsInLoop |= AppendsInLoop(decl);
                    m.ReturnsString |= ReturnsString(decl.ReturnType);
                }
            }

            private static List<Method> Bucket(Dictionary<string, List<Method>> d, string k) =>
                d.TryGetValue(k, out var l) ? l : d[k] = new List<Method>();

            private static bool ReturnsString(TypeSyntax t)
            {
                var s = t.ToString().Replace(" ", "").Replace("?", "");
                return s is "string" or "String" or "System.String" or "Task<string>" or "ValueTask<string>"
                    or "System.Threading.Tasks.Task<string>";
            }

            // Rule (a): a string literal (plain, interpolated or raw; never a comment) that names the CSV.
            private static bool NamesCsv(SyntaxNode method) =>
                method.DescendantTokens().Any(t =>
                    (t.IsKind(SyntaxKind.StringLiteralToken) || t.IsKind(SyntaxKind.InterpolatedStringTextToken)
                     || t.IsKind(SyntaxKind.SingleLineRawStringLiteralToken) || t.IsKind(SyntaxKind.MultiLineRawStringLiteralToken))
                    && (t.ValueText.Contains(".csv", StringComparison.OrdinalIgnoreCase)
                        || t.ValueText.Contains("text/csv", StringComparison.OrdinalIgnoreCase)
                        || string.Equals(t.ValueText, "csv", StringComparison.OrdinalIgnoreCase)));

            private static string? RootReceiver(ExpressionSyntax e)
            {
                while (true)
                {
                    switch (e)
                    {
                        case InvocationExpressionSyntax inv: e = inv.Expression; continue;
                        case MemberAccessExpressionSyntax ma: e = ma.Expression; continue;
                        case ConditionalAccessExpressionSyntax ca: e = ca.Expression; continue;
                        case ParenthesizedExpressionSyntax p: e = p.Expression; continue;
                        case AwaitExpressionSyntax aw: e = aw.Expression; continue;
                        case IdentifierNameSyntax id: return id.Identifier.ValueText;
                        default: return null;
                    }
                }
            }

            /// <summary>An append to a text builder: Append/AppendLine/Write/... on a receiver that is not the console
            /// and not a product type (a static call such as CsvResultWriter.Write), or list.Add of a joined or
            /// interpolated row.</summary>
            private bool IsAppend(InvocationExpressionSyntax inv)
            {
                string name;
                ExpressionSyntax? receiver;
                switch (inv.Expression)
                {
                    case MemberAccessExpressionSyntax ma: name = ma.Name.Identifier.ValueText; receiver = ma.Expression; break;
                    case MemberBindingExpressionSyntax mb: name = mb.Name.Identifier.ValueText; receiver = null; break;
                    default: return false;
                }

                if (receiver != null)
                {
                    var rootName = RootReceiver(receiver);
                    if (rootName != null && (NotACsvReceiver.Contains(rootName) || (receiver is IdentifierNameSyntax && _typeNames.Contains(rootName))))
                        return false;
                }

                if (AppendNames.Contains(name)) return true;
                if (name == "Add" && inv.ArgumentList.Arguments.Count == 1)
                {
                    var arg = inv.ArgumentList.Arguments[0].Expression;
                    return arg is InterpolatedStringExpressionSyntax || IsStringJoin(arg);
                }
                return false;
            }

            private static bool IsLiteral(ExpressionSyntax e) => e switch
            {
                LiteralExpressionSyntax => true,
                ParenthesizedExpressionSyntax p => IsLiteral(p.Expression),
                InterpolatedStringExpressionSyntax s => !s.Contents.OfType<InterpolationSyntax>().Any(),
                MemberAccessExpressionSyntax ma => IsStringEmptyOrNewLine(ma),
                _ => false,
            };

            private static bool IsStringEmptyOrNewLine(MemberAccessExpressionSyntax ma)
            {
                var text = ma.ToString().Replace(" ", "");
                return text is "string.Empty" or "String.Empty" or "System.String.Empty" or "Environment.NewLine" or "System.Environment.NewLine";
            }

            private static bool InLoop(SyntaxNode node, SyntaxNode method) =>
                node.Ancestors().TakeWhile(a => a != method).Any(a =>
                    a is ForStatementSyntax || a is CommonForEachStatementSyntax || a is WhileStatementSyntax
                    || a is DoStatementSyntax || a is LambdaExpressionSyntax);

            // Rule (b): an append of a non-literal value inside a loop (a lambda body counts: Select and ForEach are loops).
            private bool AppendsInLoop(MethodDeclarationSyntax method) =>
                method.DescendantNodes().OfType<InvocationExpressionSyntax>().Any(inv =>
                    IsAppend(inv) && InLoop(inv, method) && inv.ArgumentList.Arguments.Any(a => !IsLiteral(a.Expression)));

            private static bool IsStringJoin(ExpressionSyntax e) =>
                e is InvocationExpressionSyntax { Expression: MemberAccessExpressionSyntax ma }
                && ma.Name.Identifier.ValueText == "Join"
                && ma.Expression.ToString().Replace(" ", "") is "string" or "String" or "System.String";

            private static bool IsPageCsvCall(InvocationExpressionSyntax inv) =>
                inv.Expression is MemberAccessExpressionSyntax ma
                && ma.Name.Identifier.ValueText is "Cell" or "Number" or "Value"
                && (ma.Expression is IdentifierNameSyntax { Identifier.ValueText: "PageCsv" }
                    || ma.Expression is MemberAccessExpressionSyntax { Name.Identifier.ValueText: "PageCsv" });

            /// <summary>The product methods a call may reach, BY NAME: the same type for a bare call, the named type
            /// for Type.M(), and every method of that name for a call on an instance (ToString excluded).</summary>
            private List<Method> Resolve(InvocationExpressionSyntax inv, string callerType)
            {
                List<Method>? found = null;
                var args = inv.ArgumentList.Arguments.Count;
                switch (inv.Expression)
                {
                    case SimpleNameSyntax bare:
                        _byTypeAndName.TryGetValue(callerType + "." + bare.Identifier.ValueText, out found);
                        break;
                    case MemberAccessExpressionSyntax ma:
                    {
                        var name = ma.Name.Identifier.ValueText;
                        if (name == "ToString") break;
                        var left = ma.Expression switch
                        {
                            ThisExpressionSyntax => callerType,
                            IdentifierNameSyntax id => id.Identifier.ValueText,
                            MemberAccessExpressionSyntax inner => inner.Name.Identifier.ValueText,
                            _ => null,
                        };
                        if (left != null && _byTypeAndName.TryGetValue(left + "." + name, out found)) break;
                        if (left != null && _typeNames.Contains(left)) break;   // a product type with no such method
                        _byName.TryGetValue(name, out found);
                        break;
                    }
                }

                if (found == null) return new List<Method>();
                return found.Where(m => m.Decls.Any(d =>
                    args <= d.ParameterList.Parameters.Count
                    && args >= d.ParameterList.Parameters.Count(p => p.Default == null && !p.Modifiers.Any(SyntaxKind.ParamsKeyword)))).ToList();
            }

            private static bool IsBuilderLocalOrParameter(MethodDeclarationSyntax method, string name)
            {
                foreach (var p in method.DescendantNodes().OfType<ParameterSyntax>())
                    if (p.Identifier.ValueText == name && p.Type != null && BuilderTypes.Any(b => p.Type.ToString().EndsWith(b, StringComparison.Ordinal)))
                        return true;
                foreach (var v in method.DescendantNodes().OfType<VariableDeclaratorSyntax>().Where(v => v.Identifier.ValueText == name))
                {
                    if (v.Parent is VariableDeclarationSyntax vd && BuilderTypes.Any(b => vd.Type.ToString().EndsWith(b, StringComparison.Ordinal))) return true;
                    if (v.Initializer?.Value is BaseObjectCreationExpressionSyntax oc)
                    {
                        var created = (oc as ObjectCreationExpressionSyntax)?.Type.ToString() ?? "";
                        if (BuilderTypes.Any(b => created.EndsWith(b, StringComparison.Ordinal))) return true;
                    }
                }
                return false;
            }

            private void Enumerate()
            {
                var queue = new Queue<Method>();
                var seeded = new HashSet<string>(StringComparer.Ordinal);

                void Admit(Method m, string why)
                {
                    if (!m.AppendsInLoop) return;
                    m.Why.Add(why);
                    if (Writers.TryAdd(m.Key, m) && seeded.Add(m.Key)) queue.Enqueue(m);
                }

                foreach (var m in _all.Values.Where(m => m.NamesCsv))
                {
                    Admit(m, "(a) names the CSV in a literal");
                    if (seeded.Add(m.Key)) queue.Enqueue(m);
                }

                // Rule (d): the method's own name holds Csv. Rule (b) still applies (Admit), and a writer admitted here
                // is "a writer already found" for rule (c).
                foreach (var m in _all.Values.Where(m => m.NameHoldsCsv))
                    Admit(m, "(d) its name contains Csv");

                while (queue.Count > 0)
                {
                    var caller = queue.Dequeue();
                    foreach (var decl in caller.Decls)
                        foreach (var inv in decl.DescendantNodes().OfType<InvocationExpressionSyntax>())
                        {
                            if (IsAppend(inv) || IsPageCsvCall(inv)) continue;
                            var passesBuilder = inv.ArgumentList.Arguments.Any(a =>
                                a.Expression is IdentifierNameSyntax id && IsBuilderLocalOrParameter(decl, id.Identifier.ValueText));
                            foreach (var callee in Resolve(inv, caller.TypeName))
                            {
                                if (callee == caller) continue;
                                if (callee.ReturnsString) Admit(callee, "(c) its string goes to " + caller.Key);
                                else if (passesBuilder) Admit(callee, "(a) writes to the builder of " + caller.Key);
                            }
                        }
                }
            }

            // ── the cell check ──

            /// <summary>Every value this writer appends that is not a guarded cell.</summary>
            public List<Unguarded> UnguardedCells(Method writer)
            {
                var result = new List<Unguarded>();
                var seen = new HashSet<string>(StringComparer.Ordinal);
                foreach (var decl in writer.Decls)
                    foreach (var inv in decl.DescendantNodes().OfType<InvocationExpressionSyntax>().Where(IsAppend))
                    {
                        // An append that sits inside a PageCsv call's own arguments is that cell's raw material.
                        if (inv.Ancestors().TakeWhile(a => a != decl).OfType<InvocationExpressionSyntax>().Any(IsPageCsvCall)) continue;
                        foreach (var arg in inv.ArgumentList.Arguments)
                        {
                            if (Safe(arg.Expression, decl, writer.TypeName, new HashSet<string>(StringComparer.Ordinal))) continue;
                            var span = arg.SyntaxTree.GetMappedLineSpan(arg.Span);
                            var text = string.Join(" ", arg.ToString().Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
                            if (text.Length > 160) text = text.Substring(0, 160) + "...";
                            if (seen.Add(text))
                                result.Add(new Unguarded("line " + (span.StartLinePosition.Line + 1), text));
                        }
                    }
                return result;
            }

            private static Unguarded Site(SyntaxNode node)
            {
                var span = node.SyntaxTree.GetMappedLineSpan(node.Span);
                var text = string.Join(" ", node.ToString().Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
                if (text.Length > 160) text = text.Substring(0, 160) + "...";
                return new Unguarded("line " + (span.StartLinePosition.Line + 1), text);
            }

            /// <summary>
            /// Small gate K1-G03: every <c>x.ToString()</c> or <c>x?.ToString()</c> (no argument) in this writer whose
            /// receiver is an element access (<c>row[c]</c>) or a local declared by an <c>out</c> argument
            /// (<c>TryGetValue(h, out var val)</c>). Such a value is an object whose runtime type may be a number:
            /// PageCsv.Value is its path.
            /// </summary>
            public List<Unguarded> ObjectCells(Method writer)
            {
                var result = new List<Unguarded>();
                var seen = new HashSet<string>(StringComparer.Ordinal);
                foreach (var decl in writer.Decls)
                {
                    var outLocals = new HashSet<string>(StringComparer.Ordinal);
                    foreach (var arg in decl.DescendantNodes().OfType<ArgumentSyntax>().Where(a => a.RefKindKeyword.IsKind(SyntaxKind.OutKeyword)))
                    {
                        if (arg.Expression is DeclarationExpressionSyntax { Designation: SingleVariableDesignationSyntax designation })
                            outLocals.Add(designation.Identifier.ValueText);
                        else if (arg.Expression is IdentifierNameSyntax named)
                            outLocals.Add(named.Identifier.ValueText);
                    }

                    foreach (var inv in decl.DescendantNodes().OfType<InvocationExpressionSyntax>().Where(i => i.ArgumentList.Arguments.Count == 0))
                    {
                        ExpressionSyntax? receiver = null;
                        if (inv.Expression is MemberAccessExpressionSyntax { Name.Identifier.ValueText: "ToString" } ma)
                            receiver = ma.Expression;
                        else if (inv.Expression is MemberBindingExpressionSyntax { Name.Identifier.ValueText: "ToString" }
                                 && inv.Parent is ConditionalAccessExpressionSyntax ca && ca.WhenNotNull == inv)
                            receiver = ca.Expression;

                        while (receiver is ParenthesizedExpressionSyntax paren) receiver = paren.Expression;
                        var isObject = receiver is ElementAccessExpressionSyntax
                            || (receiver is IdentifierNameSyntax local && outLocals.Contains(local.Identifier.ValueText));
                        if (!isObject) continue;

                        var site = Site(inv.Parent is ConditionalAccessExpressionSyntax whole ? (SyntaxNode)whole : inv);
                        if (seen.Add(site.Where + "|" + site.Text)) result.Add(site);
                    }
                }
                return result;
            }

            /// <summary>
            /// Small gate K1-G06: every <c>PageCsv.Number(x, "N0")</c> (a format that groups: it starts with N or holds a
            /// comma) that is an operand of <c>+</c> or sits in an interpolated string beside other content.
            /// </summary>
            public List<Unguarded> GroupedNumbersJoinedToText(Method writer)
            {
                var result = new List<Unguarded>();
                var seen = new HashSet<string>(StringComparer.Ordinal);
                foreach (var decl in writer.Decls)
                    foreach (var inv in decl.DescendantNodes().OfType<InvocationExpressionSyntax>().Where(IsPageCsvCall))
                    {
                        if (((MemberAccessExpressionSyntax)inv.Expression).Name.Identifier.ValueText != "Number") continue;
                        var args = inv.ArgumentList.Arguments;
                        if (args.Count < 2 || args[1].Expression is not LiteralExpressionSyntax format) continue;
                        var text = format.Token.ValueText ?? "";
                        if (!text.StartsWith("N", StringComparison.OrdinalIgnoreCase) && !text.Contains(',')) continue;

                        SyntaxNode node = inv;
                        while (node.Parent is ParenthesizedExpressionSyntax) node = node.Parent;
                        var joined = (node.Parent is BinaryExpressionSyntax plus && plus.IsKind(SyntaxKind.AddExpression))
                            || (node.Parent is InterpolationSyntax hole && hole.Parent is InterpolatedStringExpressionSyntax s && s.Contents.Count > 1);
                        if (!joined) continue;

                        var site = Site(node.Parent!);
                        if (seen.Add(site.Where + "|" + site.Text)) result.Add(site);
                    }
                return result;
            }

            /// <summary>
            /// THE ACCEPTED SHAPES of an appended value: a literal (or string.Empty, Environment.NewLine, a const field);
            /// a PageCsv.Cell or PageCsv.Number call; <c>+</c>, <c>??</c>, <c>?:</c> and an interpolated string over
            /// accepted parts; <c>string.Join(literal, accepted...)</c>, also over a <c>Select</c> whose lambda returns an
            /// accepted value; a local whose every assigned value is accepted; and a call to a method or local function
            /// of the same type (or of a named product type) whose every returned value is accepted. Anything else is
            /// reported.
            /// </summary>
            internal bool Safe(ExpressionSyntax e, SyntaxNode scope, string typeName, HashSet<string> visiting)
            {
                switch (e)
                {
                    case LiteralExpressionSyntax:
                        return true;
                    case ParenthesizedExpressionSyntax p:
                        return Safe(p.Expression, scope, typeName, visiting);
                    case PostfixUnaryExpressionSyntax bang when bang.IsKind(SyntaxKind.SuppressNullableWarningExpression):
                        return Safe(bang.Operand, scope, typeName, visiting);
                    case InterpolatedStringExpressionSyntax s:
                        return s.Contents.OfType<InterpolationSyntax>().All(i => Safe(i.Expression, scope, typeName, visiting));
                    case BinaryExpressionSyntax b when b.IsKind(SyntaxKind.AddExpression) || b.IsKind(SyntaxKind.CoalesceExpression):
                        return Safe(b.Left, scope, typeName, visiting) && Safe(b.Right, scope, typeName, visiting);
                    case ConditionalExpressionSyntax t:
                        return Safe(t.WhenTrue, scope, typeName, visiting) && Safe(t.WhenFalse, scope, typeName, visiting);
                    case MemberAccessExpressionSyntax ma:
                        return IsStringEmptyOrNewLine(ma)
                            || (ma.Expression is IdentifierNameSyntax owner && _constFields.Contains(owner.Identifier.ValueText + "." + ma.Name.Identifier.ValueText));
                    case IdentifierNameSyntax id:
                        return SafeName(id.Identifier.ValueText, scope, typeName, visiting);
                    case InvocationExpressionSyntax inv:
                        return SafeCall(inv, scope, typeName, visiting);
                    default:
                        return false;
                }
            }

            private bool SafeCall(InvocationExpressionSyntax inv, SyntaxNode scope, string typeName, HashSet<string> visiting)
            {
                if (IsPageCsvCall(inv)) return true;

                var args = inv.ArgumentList.Arguments;
                if (IsStringJoin(inv))
                    return args.Count >= 2 && IsLiteral(args[0].Expression)
                        && args.Skip(1).All(a => Safe(a.Expression, scope, typeName, visiting) || SafeSequence(a.Expression, scope, typeName, visiting));

                // A wrapper: every value it returns is itself an accepted shape.
                string? name = null, owner = null;
                switch (inv.Expression)
                {
                    case IdentifierNameSyntax bare: name = bare.Identifier.ValueText; owner = typeName; break;
                    case MemberAccessExpressionSyntax { Expression: ThisExpressionSyntax } own: name = own.Name.Identifier.ValueText; owner = typeName; break;
                    case MemberAccessExpressionSyntax { Expression: IdentifierNameSyntax t } stat when _typeNames.Contains(t.Identifier.ValueText):
                        name = stat.Name.Identifier.ValueText; owner = t.Identifier.ValueText; break;
                    case MemberAccessExpressionSyntax { Expression: MemberAccessExpressionSyntax q } qualified when _typeNames.Contains(q.Name.Identifier.ValueText):
                        name = qualified.Name.Identifier.ValueText; owner = q.Name.Identifier.ValueText; break;
                }
                if (name == null || owner == null) return false;

                var bodies = new List<(SyntaxNode Scope, string Type, IEnumerable<ExpressionSyntax?> Returns)>();
                if (owner == typeName)
                    foreach (var local in scope.DescendantNodesAndSelf().OfType<LocalFunctionStatementSyntax>().Where(l => l.Identifier.ValueText == name))
                        bodies.Add((local, typeName, Returns(local.ExpressionBody, local.Body)));
                if (bodies.Count == 0 && _byTypeAndName.TryGetValue(owner + "." + name, out var methods))
                    foreach (var decl in methods.SelectMany(m => m.Decls))
                        bodies.Add((decl, owner, Returns(decl.ExpressionBody, decl.Body)));
                if (bodies.Count == 0) return false;

                var mark = "call:" + owner + "." + name;
                if (!visiting.Add(mark)) return false;
                try
                {
                    return bodies.All(b =>
                    {
                        var returns = b.Returns.ToList();
                        return returns.Count > 0 && returns.All(r => r != null && Safe(r, b.Scope, b.Type, visiting));
                    });
                }
                finally { visiting.Remove(mark); }
            }

            private static IEnumerable<ExpressionSyntax?> Returns(ArrowExpressionClauseSyntax? arrow, BlockSyntax? body)
            {
                if (arrow != null) return new ExpressionSyntax?[] { arrow.Expression };
                if (body == null) return Array.Empty<ExpressionSyntax?>();
                return body.DescendantNodes(n => n is not LambdaExpressionSyntax && n is not LocalFunctionStatementSyntax)
                    .OfType<ReturnStatementSyntax>().Select(r => r.Expression);
            }

            /// <summary>A sequence of accepted cells: <c>x.Select(lambda returning an accepted value)</c>, optionally
            /// materialised, or a local holding one.</summary>
            private bool SafeSequence(ExpressionSyntax e, SyntaxNode scope, string typeName, HashSet<string> visiting)
            {
                switch (e)
                {
                    case ParenthesizedExpressionSyntax p:
                        return SafeSequence(p.Expression, scope, typeName, visiting);
                    case IdentifierNameSyntax id:
                        return SafeName(id.Identifier.ValueText, scope, typeName, visiting);
                    case InvocationExpressionSyntax { Expression: MemberAccessExpressionSyntax ma } inv:
                    {
                        var name = ma.Name.Identifier.ValueText;
                        if (name is "ToList" or "ToArray") return SafeSequence(ma.Expression, scope, typeName, visiting);
                        if (name != "Select") return false;
                        var lambda = inv.ArgumentList.Arguments.Select(a => a.Expression).OfType<LambdaExpressionSyntax>().LastOrDefault();
                        if (lambda == null) return false;
                        if (lambda.ExpressionBody != null) return Safe(lambda.ExpressionBody, scope, typeName, visiting);
                        var returns = Returns(null, lambda.Block).ToList();
                        return returns.Count > 0 && returns.All(r => r != null && Safe(r, scope, typeName, visiting));
                    }
                    default:
                        return false;
                }
            }

            /// <summary>A local whose initialiser and every later assignment are accepted, or a const field of the type.
            /// A parameter or a loop variable is data: never accepted bare.</summary>
            private bool SafeName(string name, SyntaxNode scope, string typeName, HashSet<string> visiting)
            {
                var declarators = scope.DescendantNodes().OfType<VariableDeclaratorSyntax>()
                    .Where(v => v.Identifier.ValueText == name && v.Parent?.Parent is LocalDeclarationStatementSyntax).ToList();
                if (declarators.Count == 0)
                    return !scope.DescendantNodesAndSelf().OfType<ParameterSyntax>().Any(p => p.Identifier.ValueText == name)
                        && _constFields.Contains(typeName + "." + name);

                var mark = "local:" + name;
                if (!visiting.Add(mark)) return false;
                try
                {
                    foreach (var d in declarators)
                    {
                        var init = d.Initializer?.Value;
                        if (init == null) return false;
                        if (!Safe(init, scope, typeName, visiting) && !SafeSequence(init, scope, typeName, visiting)) return false;
                    }
                    foreach (var assign in scope.DescendantNodes().OfType<AssignmentExpressionSyntax>()
                                 .Where(a => a.Left is IdentifierNameSyntax l && l.Identifier.ValueText == name))
                        if (!Safe(assign.Right, scope, typeName, visiting)) return false;
                    return true;
                }
                finally { visiting.Remove(mark); }
            }
        }
    }

    /// <summary>
    /// Small gate K1-G06, an arm of the K1 census (<see cref="PageCsvCellCensusTests"/>) kept in its own class so the
    /// main census stays green: <c>PageCsv.Number(x, "N0") + "%"</c> gives a malformed cell at 1000 or more (the
    /// grouped number is quoted and the percent sign lands after the closing quote). STRUCTURE: the same syntax-tree
    /// enumerator, <see cref="PageCsvCellCensusTests.CsvWriterCensus.GroupedNumbersJoinedToText"/>.
    /// <para>EXPECTED RED until stage A2 edits Pages/DiagnosticsRoadmap.razor ExportCsv (two sites,
    /// <c>PageCsv.Number(level.PassRate, "N0") + "%"</c> and <c>PageCsv.Number(cat.PassRate, "N0") + "%"</c>): the fix
    /// is format <c>"0"</c>. That file belongs to another builder group in stage A1.</para>
    /// </summary>
    public sealed class PageCsvGroupedNumberCensusTests
    {
        private readonly ITestOutputHelper _out;

        public PageCsvGroupedNumberCensusTests(ITestOutputHelper output) => _out = output;

        [Fact]
        public void No_Excel_writer_joins_a_grouped_number_to_text()
        {
            var census = PageCsvCellCensusTests.CsvWriterCensus.Over(PageCsvCellCensusTests.ProductSources(_out, out _));
            var problems = new List<string>();
            foreach (var kv in PageCsvCellCensusTests.Writers.Where(kv => kv.Value.Consumer == PageCsvCellCensusTests.Consumer.Excel)
                         .OrderBy(kv => kv.Key, StringComparer.Ordinal))
                if (census.Writers.TryGetValue(kv.Key, out var writer))
                    problems.AddRange(census.GroupedNumbersJoinedToText(writer)
                        .Select(v => $"GROUPED NUMBER JOINED TO TEXT in {kv.Key} at {v.Where}: `{v.Text}`. At 1000 the cell is "
                                   + "\"1,000\"% (the text lands after the closing quote). Use an ungrouped format such as \"0\"."));
            Assert.True(problems.Count == 0, "CSV writer census (K1-G06):\n" + string.Join("\n", problems));
        }
    }
}
