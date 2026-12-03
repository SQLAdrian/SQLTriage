/* In the name of God, the Merciful, the Compassionate */

// ── lane bundle-sp-triage-and-alerts, 2026-11-25 (member hand-kept-build-reference-sp-triage-support-table): the defect
//    class hand-kept-build-reference (meta defect-classes/hand-kept-build-reference.md) ──
//
// THE INVARIANT. Every surface or check that judges SQL Server patch level or support status reads ONE reference
// generated from Microsoft's published list, Config/sql-build-catalogue.json; no hand-kept build range or support date
// sits in a shipped .sql. sp_triage's section 0 ('Supported') reads the generated block between the markers
// "/* BEGIN GENERATED: sql-build-catalogue" and "/* END GENERATED: sql-build-catalogue", which
// scripts/generate-sp-triage-build-table.py writes (scripts/update-build-catalogue.py runs it after a refresh).
//
// THREE PARTS.
// (a) DRIFT: BuildBlock (a C# port of the generator's build_block) over the REAL catalogue must equal the block in
//     scripts/SQLDBA.ORG.sp_triage.sql, with CRLF normalised to LF on both sides (the checkout here is CRLF, the blob LF).
//     A catalogue refresh without the regenerated block, or a hand edit inside the block, goes red. Fix: run
//     python -I scripts/generate-sp-triage-build-table.py --catalogue Config/sql-build-catalogue.json --sp-triage scripts/SQLDBA.ORG.sp_triage.sql
// (b) PARITY: the port and the Python generator give the same block from the fixture catalogue
//     Fixtures/sql-build-catalogue-2026-11-10.json; the Python output is committed as
//     Fixtures/sp-triage-build-block-2026-11-10.sql, so this test needs no Python
//     (scripts/tests/test_generate_sp_triage_build_table.py holds the generator to the same file).
// (c) NO HAND-KEPT LITERAL: every shipped .sql (ShippedSqlOperatorCensusTests.ShippedSqlFiles(), the csproj item tree) is
//     parsed with ScriptDom; every StringLiteral whose value is a four-part build or an ISO date in 1995-2040, outside the
//     generated block's lines, is a FINDING, unless an allow-list below names it with a reason. Every allow entry must
//     still be hit (the stale check). The enumerator reads structure (ScriptDom literals); the classifier is a pattern on
//     the literal's value: a tripwire for the value, a guarantee for the set. A file on ShippedSqlOperatorCensusTests.Unparseable
//     (reused read-only) cannot be parsed, so its quoted text is scanned by a regex over characters (a tripwire).
//
// OUT OF THIS CENSUS, named (small-build gate row 7, finding GF7): surfaces that are not a shipped .sql
// (Config/ruleset.json, Config/sql-checks-*.json, Data/Services/AssessmentPdf.cs, Pages/DiagnosticsRoadmap.razor,
// Data/Services/ServerAddress.cs); the lane's report states, per surface, whether it ships and is hand-kept.

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Microsoft.SqlServer.TransactSql.ScriptDom;
using Xunit;
using Xunit.Abstractions;

namespace SQLTriage.Tests
{
    public sealed class SpTriageBuildTableCensusTests
    {
        private readonly ITestOutputHelper _out;
        public SpTriageBuildTableCensusTests(ITestOutputHelper output) => _out = output;

        internal const string SpTriageFile = @"scripts\SQLDBA.ORG.sp_triage.sql";
        internal const string BeginPrefix = "/* BEGIN GENERATED: sql-build-catalogue";
        internal const string EndPrefix = "/* END GENERATED: sql-build-catalogue";

        // The port of the generator's constants (scripts/generate-sp-triage-build-table.py: BEGIN, END, TABLE, INSERT).
        private const string Begin = BeginPrefix + " (scripts/generate-sp-triage-build-table.py, run by scripts/update-build-catalogue.py); do not edit by hand */";
        private const string End = EndPrefix + " */";
        private static readonly string[] Table =
        {
            "DECLARE @SupportList TABLE",
            "(",
            "\tVersionLabel [NVARCHAR] (20)",
            "\t, Major [INT]",
            "\t, Minor [INT]",
            "\t, MainstreamEnds [DATE]",
            "\t, ExtendedEnds [DATE]",
            "\t, CatalogueDate [DATE]",
            ");",
        };

        private static readonly Regex FourPartBuild = new(@"^\d{1,2}\.\d+\.\d+\.\d+$", RegexOptions.CultureInvariant);
        private static readonly Regex IsoDate = new(@"^(199[5-9]|20[0-3]\d|2040)-\d\d-\d\d", RegexOptions.CultureInvariant);

        /// <summary>Whole files allowed, with a reason. Every entry must still be a shipped file (the stale check).</summary>
        private static readonly (string File, string Reason)[] AllowedFiles =
        {
            (@"BPScripts\Install-All-Scripts.sql",
                "vendored First Responder Kit build (not ours to rewrite) with its own SQL Server versions table: a twin of the class, "
                + "named out of scope in meta defect-classes/hand-kept-build-reference.md (review 1, C1-18)"),
        };

        /// <summary>Literal values allowed in any shipped file, with a reason. Every entry must still be found (the stale check).</summary>
        private static readonly (string Value, string Reason)[] AllowedValues =
        {
            ("0.0.0.0", "an IP address, not a build: sp_triage's address placeholder and Data/Services/Portal/Export/identity_manifest.sql's"),
        };

        [Fact]
        public void The_sp_triage_support_list_equals_the_generated_block_from_the_catalogue()
        {
            var root = FrkContractTests.RepoRoot();
            var want = BuildBlock(File.ReadAllText(Path.Combine(root, "Config", "sql-build-catalogue.json")));
            var have = ScriptBlock(File.ReadAllText(Path.Combine(root, SpTriageFile))).Block;
            _out.WriteLine(have);
            Assert.True(string.Equals(want, have, StringComparison.Ordinal),
                "scripts/SQLDBA.ORG.sp_triage.sql's generated support list differs from Config/sql-build-catalogue.json (first "
                + $"difference: {FirstDifference(want, have)}). Do not edit the block by hand. Run: python -I "
                + "scripts/generate-sp-triage-build-table.py --catalogue Config/sql-build-catalogue.json --sp-triage scripts/SQLDBA.ORG.sp_triage.sql");
        }

        [Fact]
        public void The_csharp_port_and_the_python_generator_give_the_same_block_from_the_fixture()
        {
            var fixtures = Path.Combine(FrkContractTests.RepoRoot(), "Tests", "SQLTriage.Tests", "Fixtures");
            var python = File.ReadAllText(Path.Combine(fixtures, "sp-triage-build-block-2026-11-10.sql")).Replace("\r\n", "\n").TrimEnd('\n');
            var port = BuildBlock(File.ReadAllText(Path.Combine(fixtures, "sql-build-catalogue-2026-11-10.json")));
            Assert.True(string.Equals(python, port, StringComparison.Ordinal),
                $"the C# port and the committed Python output differ (first difference: {FirstDifference(python, port)}). Change "
                + "both, then regenerate the fixture: python -I scripts/generate-sp-triage-build-table.py --catalogue "
                + "Tests/SQLTriage.Tests/Fixtures/sql-build-catalogue-2026-11-10.json --print");
        }

        [Fact]
        public void No_shipped_sql_holds_a_hand_kept_build_or_support_date_literal()
        {
            var root = FrkContractTests.RepoRoot();
            var (_, blockFirst, blockLast) = ScriptBlock(File.ReadAllText(Path.Combine(root, SpTriageFile)));
            var findings = new List<string>();
            var hits = new HashSet<string>(StringComparer.Ordinal);
            var shipped = ShippedSqlOperatorCensusTests.ShippedSqlFiles();
            var parsed = 0;
            var literals = 0;
            foreach (var file in shipped)
            {
                if (AllowedFiles.Any(a => a.File.Equals(file, StringComparison.OrdinalIgnoreCase))) { hits.Add("file " + file); continue; }
                var text = File.ReadAllText(Path.Combine(root, file));
                if (ShippedSqlOperatorCensusTests.Unparseable.Any(u => u.File.Equals(file, StringComparison.OrdinalIgnoreCase)))
                {
                    // TRIPWIRE (characters): ScriptDom cannot parse this file, so its quoted text is matched by a regex.
                    foreach (Match m in Regex.Matches(text, @"'([^'\r\n]*)'"))
                        if (IsHandKept(m.Groups[1].Value) && !Allowed(m.Groups[1].Value, hits))
                            findings.Add($"{file} (unparsed): '{m.Groups[1].Value}' looks like a hand-kept build or support date");
                    continue;
                }
                var fragment = new TSql160Parser(initialQuotedIdentifiers: true).Parse(new StringReader(text), out var errors);
                Assert.True(errors.Count == 0, $"{file} does not parse ({errors.Count} errors, first at line {errors.FirstOrDefault()?.Line}: "
                    + $"{errors.FirstOrDefault()?.Message}); ShippedSqlOperatorCensusTests owns the exclusion list");
                parsed++;
                var isSpTriage = file.Equals(SpTriageFile, StringComparison.OrdinalIgnoreCase);
                var v = new LiteralCollector();
                fragment.Accept(v);
                foreach (var lit in v.Literals)
                {
                    literals++;
                    if (!IsHandKept(lit.Value)) continue;
                    if (isSpTriage && lit.StartLine >= blockFirst && lit.StartLine <= blockLast) continue;
                    if (Allowed(lit.Value, hits)) continue;
                    findings.Add($"{file}:{lit.StartLine}: '{lit.Value}' is a hand-kept build or support date in a shipped script. "
                        + "Read the generated support list (Config/sql-build-catalogue.json) instead, or allow it here with a reason.");
                }
            }
            foreach (var a in AllowedFiles.Where(a => !hits.Contains("file " + a.File)))
                findings.Add($"allow-list entry {a.File} is no longer a shipped .sql; delete the entry");
            foreach (var a in AllowedValues.Where(a => !hits.Contains("value " + a.Value)))
                findings.Add($"allow-list value '{a.Value}' is no longer found in any shipped .sql; delete the entry");
            _out.WriteLine($"shipped .sql files: {shipped.Count}; parsed: {parsed}; string literals read: {literals}; generated block lines {blockFirst}-{blockLast}");
            // Non-vacuity, not a pin: the item tree ships 18 .sql files (ShippedSqlOperatorCensusTests pins that number).
            Assert.True(parsed >= 10 && literals >= 100, $"only {parsed} files and {literals} literals were read; the census read nothing it should");
            Assert.True(findings.Count == 0, string.Join(Environment.NewLine, findings));
        }

        [Theory]
        [InlineData("13.0.5026.0", true)]
        [InlineData("9.0.5324.00", true)]
        [InlineData("2026-07-14", true)]
        [InlineData("1995-01-01", true)]
        [InlineData("2040-12-31", true)]
        [InlineData("2041-01-01", false)]
        [InlineData("1994-12-31", false)]
        [InlineData("100.0.0.1", false)]
        [InlineData("10.50", false)]
        [InlineData("Build in support", false)]
        public void The_value_classifier_matches_four_part_builds_and_iso_dates_from_1995_to_2040(string value, bool handKept) =>
            Assert.Equal(handKept, IsHandKept(value));

        // ── the port and the reader ─────────────────────────────────────────────────────────────────

        private static bool IsHandKept(string value) => FourPartBuild.IsMatch(value) || IsoDate.IsMatch(value);

        private static bool Allowed(string value, HashSet<string> hits)
        {
            if (!AllowedValues.Any(a => a.Value == value)) return false;
            hits.Add("value " + value);
            return true;
        }

        /// <summary>The C# port of build_block() in scripts/generate-sp-triage-build-table.py: LF lines, no final newline.
        /// The generator's refusals (G1-G6) live there; here a catalogue the port cannot read throws.</summary>
        internal static string BuildBlock(string catalogueJson)
        {
            var root = JsonNode.Parse(catalogueJson) ?? throw new InvalidOperationException("the catalogue is empty");
            var last = (string?)root["lastUpdated"] ?? throw new InvalidOperationException("the catalogue has no lastUpdated");
            var date = last.Substring(0, 10);
            var rows = new List<(string Label, int Major, int Minor, string Mainstream, string Extended)>();
            foreach (var pair in root["versions"]!.AsObject())
            {
                var v = pair.Value!;
                var pairs = v["builds"]!.AsArray()
                    .Select(b => ((string)b!["build"]!).Split('.'))
                    .Select(p => (Major: int.Parse(p[0], CultureInfo.InvariantCulture), Minor: int.Parse(p[1], CultureInfo.InvariantCulture)))
                    .Distinct()
                    .ToList();
                if (pairs.Count != 1)
                    throw new InvalidOperationException($"version {pair.Key}: its builds span {pairs.Count} (major, minor) pairs");
                rows.Add((Regex.Replace(pair.Key, @"(\d)R2$", "$1 R2"), pairs[0].Major, pairs[0].Minor,
                    (string)v["mainstreamSupportEnds"]!, (string)v["extendedSupportEnds"]!));
            }
            var lines = new List<string> { "\t" + Begin };
            lines.AddRange(Table.Select(t => "\t" + t));
            foreach (var r in rows.OrderBy(x => x.Major).ThenBy(x => x.Minor))
                lines.Add("\t" + string.Create(CultureInfo.InvariantCulture,
                    $"INSERT INTO @SupportList (VersionLabel, Major, Minor, MainstreamEnds, ExtendedEnds, CatalogueDate) VALUES (N'{r.Label.Replace("'", "''")}', {r.Major}, {r.Minor}, '{r.Mainstream}', '{r.Extended}', '{date}');"));
            lines.Add("\t" + End);
            return string.Join("\n", lines);
        }

        /// <summary>The block in a script (LF), from the BEGIN marker line to the END marker line, and their 1-based lines.</summary>
        internal static (string Block, int FirstLine, int LastLine) ScriptBlock(string scriptText)
        {
            var lines = scriptText.Replace("\r\n", "\n").Split('\n');
            var begins = Enumerable.Range(0, lines.Length).Where(i => lines[i].TrimStart().StartsWith(BeginPrefix, StringComparison.Ordinal)).ToList();
            var ends = Enumerable.Range(0, lines.Length).Where(i => lines[i].TrimStart().StartsWith(EndPrefix, StringComparison.Ordinal)).ToList();
            Assert.True(begins.Count == 1 && ends.Count == 1 && begins[0] < ends[0],
                $"sp_triage must hold one BEGIN and one END GENERATED sql-build-catalogue marker, in that order; found {begins.Count} and {ends.Count}");
            return (string.Join("\n", lines[begins[0]..(ends[0] + 1)]), begins[0] + 1, ends[0] + 1);
        }

        private static string FirstDifference(string a, string b)
        {
            var la = a.Split('\n');
            var lb = b.Split('\n');
            for (var i = 0; i < Math.Max(la.Length, lb.Length); i++)
            {
                var x = i < la.Length ? la[i] : "<none>";
                var y = i < lb.Length ? lb[i] : "<none>";
                if (!string.Equals(x, y, StringComparison.Ordinal)) return $"block line {i + 1}: [{x.Trim()}] vs [{y.Trim()}]";
            }
            return "none";
        }

        private sealed class LiteralCollector : TSqlFragmentVisitor
        {
            public readonly List<StringLiteral> Literals = new();
            public override void Visit(StringLiteral node) => Literals.Add(node);
        }
    }
}
