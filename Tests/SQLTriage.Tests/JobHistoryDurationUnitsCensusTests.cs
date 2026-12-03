/* In the name of God, the Merciful, the Compassionate */

// ── lane bundle-sp-triage-and-alerts, 2026-11-25: the defect class job-history-duration-units ──
//
// THE INVARIANT. msdb.dbo.sysjobhistory.run_duration is an HHMMSS integer (1 h 2 min 3 s is stored as 10203), not
// seconds. Every arithmetic on it (AVG, SUM, MIN, MAX, +, -, *, /, a comparison with a seconds value) first decodes it
// to seconds: (run_duration / 10000) * 3600 + ((run_duration / 100) % 100) * 60 + run_duration % 100. A raw
// run_duration may only be displayed or copied (a select-list item, an INSERT column, an ORDER BY), cast or converted
// to a string type, tested for NULL (IS [NOT] NULL), or be the LEFT operand of one of the decode's own three terms
// (/ 10000, / 100, % 100). Anything else is a FINDING naming the site and line. The alert job_duration_unusual averaged
// the raw value against a DATEDIFF in seconds until this lane, so a steady 1-hour job (10000) read as 64% off its own
// baseline at every evaluation. Defect class note: meta defect-classes/job-history-duration-units.md.
//
// THE SET, enumerated from the code, never hand-listed: (1)+(2) JobHistoryWindowCensusTests.ShippedBodies() (every
// alert query in Config/alert-definitions.json, every panel sqlServer and sqlServerLegacy body of the embedded
// Config/dashboard-config.json) plus the panel bodies of Config/dashboard-config.superseded.json (the migrator can
// restore them); (3) ShippedSqlOperatorCensusTests.ShippedSqlFiles() (the csproj item tree) plus every Deploy/**/*.sql
// (they run on client servers although the item tree does not ship them); (4) every C# string literal in EVERY product
// .cs file (every .cs under the repo root outside Tests/, tools/ and any bin/ or obj/: today Data/, Cli/, Mcp/,
// Components/, Pages/ code-behind, Properties/ and the root files such as Program.cs) and in the @code blocks of every
// product .razor file; (5) every string value under a key named query, implementation or sql (any depth below that key)
// in every Config/*.json other than alert-definitions.json, dashboard-config.json and dashboard-config.superseded.json
// (today Config/ruleset.json's T-SQL probes). Only texts that contain run_duration are parsed. Inside any parsed text,
// every T-SQL string literal whose value contains run_duration (dynamic SQL: sp_executesql N'...', SET @sql = '...') is
// parsed again, recursively, under the same rule. A text that does not parse is a FINDING unless Unparseable below
// lists it with a reason. Pages/AgentJobTimeline.razor's JobHistoryQuery is ALSO read as the compiled const by
// Gated/JobHistoryDurationUnitsCensusTests.cs, because buildprofile.targets Content-Removes that page from a community
// build. (Sets (4) and (5) were widened by the small-build gate's row 1, finding GF1: SQL-bearing C# lives outside Data/.)
//
// THE ALERT VALUE RULE (small-build gate row 2, finding GF2). In an ALERT body (set (1), site "alert <id>"), a raw
// run_duration that is, or is wrapped only by casts or parentheses in, the select-list item aliased value of a
// top-level SELECT statement (or that statement's only column) is a FINDING: the alert engine compares the value with
// thresholds in seconds. In panel, .sql, C# and Config probe texts the select-list copy stays allowed (display).
//
// STRUCTURE: the set (JobHistoryWindowCensusTests.ShippedBodies, the csproj item tree, Deploy/**/*.sql, the product
// source walk, the Config JSON tree, Roslyn literals) and the T-SQL parse (ScriptDom). TRIPWIRE parts: the Razor @code
// block extraction (ExtractRazorCodeBlocks, brace counting over characters), the file and literal prefilter (text
// contains run_duration), and the classifier, which checks a column's IMMEDIATE parent only. A lone
// `run_duration / 100` inside an aggregate, or arithmetic on an alias of a raw copy, is not seen; a decode with a term
// missing, a lone term used as seconds, or a string cast converted back to a number, is not seen either. A file on
// ShippedSqlOperatorCensusTests.Unparseable (reused read-only) is not parsed: the word run_duration in it is a finding
// by CHARACTERS (a tripwire), because this census cannot read its units. Each entry of this census's OWN Unparseable
// list pins the count of whole-word run_duration matches in its file (a CHARACTER tripwire, small-build gate row 6):
// a different count is a finding, so an edit to a file this census cannot parse is still seen.
// The self-test theory pins each named limit as KNOWN-PASSING, so a later tightening is visible.
//
// THE BODY CHECK (small-build gate row 4, finding GF4): The_job_duration_unusual_body_averages_decoded_outcome_rows_only
// parses the shipped job_duration_unusual body offline and asserts its sysjobhistory read filters step_id = 0 and its
// AVG argument is exactly the three decode terms; the armed LiveFact JobDurationUnusualLiveTests proves the values.
//
// OUT OF THE CENSUS, named: Tests/SQLTriage.Tests/Fixtures/prelane-*.json (pinned history: they keep the old body on
// purpose) and C# arithmetic on a value already read (Pages/AgentJobTimeline.razor ParseSqlAgentDuration decodes the
// DurationInt copy in C#; it is not T-SQL).

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.SqlServer.TransactSql.ScriptDom;
using Xunit;
using Xunit.Abstractions;

namespace SQLTriage.Tests
{
    public sealed class JobHistoryDurationUnitsCensusTests
    {
        private readonly ITestOutputHelper _out;
        public JobHistoryDurationUnitsCensusTests(ITestOutputHelper output) => _out = output;

        internal const string Column = "run_duration";

        /// <summary>
        /// This census's OWN list of .sql files (SqlFiles() paths) that hold run_duration and cannot be parsed: (file,
        /// reason). An entry is a reviewed decision with a reason, and it must still fail to parse (the stale check in
        /// Every_shipped_and_deploy_sql_file_decodes_run_duration_before_arithmetic). ShippedSqlOperatorCensusTests.Unparseable
        /// is a different list (reused read-only) and is never extended for this census. RunDurationWords pins the count of
        /// whole-word run_duration matches (\brun_duration\b, case-insensitive) in the file: a CHARACTER tripwire, so an
        /// edit to a file this census cannot parse is still seen (small-build gate row 6).
        /// </summary>
        internal static readonly (string Site, string Reason, int RunDurationWords)[] Unparseable =
        {
            (@"Deploy\SQLWATCH_db\01_CreateSQLWATCHDB.sql",
                "third-party SQLWATCH install script (not ours to rewrite): TSql160Parser stops at its line 77, ALTER DATABASE ... SET "
                + "QUERY_STORE (... WAIT_STATS_CAPTURE_MODE = ON), an option this ScriptDom build does not know (probe 2026-11-25). "
                + "Its one run_duration site, line 12196 (run_duration_s), is the three-term decode, read by eye 2026-11-25; "
                + "its three whole-word matches are that decode's three terms (measured 2026-11-25)",
                3),
        };

        /// <summary>The Config/*.json files sets (1) and (2) read through ShippedBodies and ConfigBodies; set (5) skips them.</summary>
        private static readonly string[] ConfigFilesReadElsewhere = { "alert-definitions.json", "dashboard-config.json", "dashboard-config.superseded.json" };

        /// <summary>Set (5): a string value at any depth below a key with one of these names is a probe text.</summary>
        private static readonly string[] ProbeKeys = { "query", "implementation", "sql" };

        /// <summary>Set (4): folders the product source walk skips at the repo root, and at any depth.</summary>
        private static readonly string[] SkippedAtRoot = { "Tests", "tools" };
        private static readonly string[] SkippedAnywhere = { "bin", "obj", ".git" };

        private const string DecodeText = "(run_duration / 10000) * 3600 + ((run_duration / 100) % 100) * 60 + run_duration % 100";

        /// <summary>Nested dynamic SQL deeper than this is a finding, never a silent stop.</summary>
        private const int MaxDepth = 4;

        internal sealed class Report
        {
            public int Texts;
            public int Columns;
            public readonly List<string> Findings = new();
            public readonly HashSet<string> UnparseableHit = new(StringComparer.OrdinalIgnoreCase);
        }

        // ── the facts ───────────────────────────────────────────────────────────────────────────────

        [Fact]
        public void Every_shipped_config_body_decodes_run_duration_before_arithmetic()
        {
            var r = new Report();
            foreach (var (site, sql) in ConfigBodies()) Judge(site, sql, r, alertBody: IsAlertSite(site));
            _out.WriteLine($"config bodies holding run_duration parsed: {r.Texts}; run_duration references judged: {r.Columns}");
            // Non-vacuity, not a pin: agent_job_failure, agent_job_completion and job_duration_unusual hold it.
            Assert.True(r.Texts >= 3, $"only {r.Texts} config bodies holding run_duration were parsed; the census read nothing it should");
            Assert.True(r.Findings.Count == 0, string.Join(Environment.NewLine, r.Findings));
        }

        [Fact]
        public void Every_shipped_and_deploy_sql_file_decodes_run_duration_before_arithmetic()
        {
            var root = FrkContractTests.RepoRoot();
            var r = new Report();
            foreach (var file in SqlFiles())
            {
                var text = File.ReadAllText(Path.Combine(root, file));
                if (text.IndexOf(Column, StringComparison.OrdinalIgnoreCase) < 0) continue;
                if (ShippedSqlOperatorCensusTests.Unparseable.Any(u => u.File.Equals(file, StringComparison.OrdinalIgnoreCase)))
                {
                    // TRIPWIRE (characters): ShippedSqlOperatorCensusTests cannot parse this file, so its units cannot be read.
                    if (RunDurationWords(text) > 0)
                        r.Findings.Add($"{file}: holds run_duration and is on ShippedSqlOperatorCensusTests.Unparseable, so its units cannot be read");
                    continue;
                }
                Judge(file, text, r);
            }
            _out.WriteLine($"sql files holding run_duration parsed: {r.Texts}; run_duration references judged: {r.Columns}");
            // The stale check: every entry of this census's own Unparseable list still names a file that fails to parse.
            foreach (var u in Unparseable.Where(u => !r.UnparseableHit.Contains(u.Site)))
                r.Findings.Add($"{u.Site}: is on Unparseable but no longer fails to parse (or is gone); delete the entry so the file is read");
            // TRIPWIRE (characters): each entry pins its file's whole-word run_duration count, so an edit to an unread file is seen.
            foreach (var u in Unparseable)
            {
                var path = Path.Combine(root, u.Site);
                if (!File.Exists(path)) continue; // the stale check above already names a gone file
                var count = RunDurationWords(File.ReadAllText(path));
                if (count != u.RunDurationWords)
                    r.Findings.Add($"{u.Site}: is on Unparseable with {u.RunDurationWords} whole-word run_duration matches pinned, but holds {count}. "
                        + "This census cannot parse the file, so read the change by eye and re-pin the count with a reason");
            }
            // Non-vacuity, not a pin: scripts/SQLDBA.ORG.sp_triage.sql (and its SET @dynamicSQL text) and
            // Deploy/PerformanceMonitor_db/install/51_collect_running_jobs.sql hold it (SQLWATCH's file is on Unparseable).
            Assert.True(r.Texts >= 3, $"only {r.Texts} sql texts holding run_duration were parsed; the census read nothing it should");
            Assert.True(r.Findings.Count == 0, string.Join(Environment.NewLine, r.Findings));
        }

        [Fact]
        public void Every_csharp_sql_literal_decodes_run_duration_before_arithmetic()
        {
            var root = FrkContractTests.RepoRoot();
            var r = new Report();
            var literals = 0;
            var walked = ProductSourceFiles(root).Select(f => Rel(root, f)).ToList();
            foreach (var rel in walked)
            {
                var file = Path.Combine(root, rel);
                if (rel.EndsWith(".cs", StringComparison.OrdinalIgnoreCase))
                {
                    var text = File.ReadAllText(file);
                    if (text.IndexOf(Column, StringComparison.OrdinalIgnoreCase) < 0) continue;
                    var tree = CSharpSyntaxTree.ParseText(text, DdlHoleProvenance.ParseOptions, file);
                    literals += JudgeLiterals(rel, tree.GetRoot(), lineOffset: 1, r);
                }
                else
                {
                    var norm = File.ReadAllText(file).Replace("\r\n", "\n");
                    if (norm.IndexOf(Column, StringComparison.OrdinalIgnoreCase) < 0) continue;
                    // TRIPWIRE: the @code blocks are found by brace counting over characters (the shared helper).
                    var blocks = StateHasChangedOffDispatcherCensusTests.ExtractRazorCodeBlocks(norm);
                    var interior = StateHasChangedOffDispatcherCensusTests.BuildLinePreservingRazorInterior(norm, blocks);
                    var tree = CSharpSyntaxTree.ParseText("partial class __RazorComponent {\n" + interior + "\n}", DdlHoleProvenance.ParseOptions, file);
                    literals += JudgeLiterals(rel, tree.GetRoot(), lineOffset: 0, r);
                }
            }
            _out.WriteLine($"product .cs and .razor files walked: {walked.Count}; C# literals holding run_duration: {literals}; "
                + $"parsed T-SQL texts: {r.Texts}; run_duration references judged: {r.Columns}");
            // The walk reaches every product root (gate row 1): a walk narrowed back to Data/ goes red here, not silently.
            foreach (var anchor in new[] { "Data/", "Cli/", "Mcp/", "Components/", "Pages/" })
                Assert.True(walked.Any(f => f.StartsWith(anchor, StringComparison.OrdinalIgnoreCase)), $"the product source walk read no file under {anchor}");
            Assert.True(walked.Any(f => string.Equals(f, "Program.cs", StringComparison.OrdinalIgnoreCase)), "the product source walk did not read the root Program.cs");
            Assert.DoesNotContain(walked, f => f.StartsWith("Tests/", StringComparison.OrdinalIgnoreCase) || f.StartsWith("tools/", StringComparison.OrdinalIgnoreCase));
            // Non-vacuity, not a pin: PainNowSampler.Batch, DynamicDashboard's job-step history and AgentJobTimeline's JobHistoryQuery.
            Assert.True(literals >= 3, $"only {literals} C# literals holding run_duration were found; the census read nothing it should");
            Assert.True(r.Findings.Count == 0, string.Join(Environment.NewLine, r.Findings));
        }

        [Fact]
        public void Every_config_probe_string_decodes_run_duration_before_arithmetic()
        {
            var root = FrkContractTests.RepoRoot();
            var r = new Report();
            var probes = ConfigProbeStrings(root, r.Findings, out var files);
            foreach (var (site, sql) in probes) Judge(site, sql, r);
            _out.WriteLine($"Config/*.json files read for set (5): {files}; probe strings: {probes.Count}; "
                + $"holding run_duration and parsed: {r.Texts}; run_duration references judged: {r.Columns}");
            // Non-vacuity, not a pin: Config/ruleset.json holds the T-SQL probes of the rule set.
            Assert.True(files >= 1 && probes.Count >= 1, $"set (5) read {files} files and {probes.Count} probe strings; the census read nothing it should");
            Assert.True(r.Findings.Count == 0, string.Join(Environment.NewLine, r.Findings));
        }

        [Fact]
        public void The_job_duration_unusual_body_averages_decoded_outcome_rows_only()
        {
            var alert = AlertQueryCensusSource.Shipped().Single(a => string.Equals(a.Id, "job_duration_unusual", StringComparison.Ordinal));
            var sql = alert.Query ?? "";
            var script = AlertQueryCensusSource.Parse(sql, out var errors);
            Assert.True(script != null && errors.Count == 0, "the job_duration_unusual body does not parse: " + AlertQueryCensusSource.DescribeParseErrors(errors));
            var found = new BodyParts();
            script!.Accept(found);

            var history = found.Specifications.Where(s => s.FromClause?.TableReferences.Any(t => t is NamedTableReference n
                && string.Equals(n.SchemaObject?.BaseIdentifier?.Value, "sysjobhistory", StringComparison.OrdinalIgnoreCase)) == true).ToList();
            Assert.True(history.Count == 1, $"the job_duration_unusual body reads sysjobhistory in {history.Count} query specifications, not 1");
            Assert.True(Conjuncts(history[0].WhereClause?.SearchCondition).Any(IsStepIdZero),
                "the job_duration_unusual history read does not filter step_id = 0, so a job's step rows are averaged with its outcome rows");

            var averages = found.Functions.Where(f => string.Equals(f.FunctionName?.Value, "AVG", StringComparison.OrdinalIgnoreCase)).ToList();
            Assert.True(averages.Count == 1 && averages[0].Parameters.Count == 1, $"the job_duration_unusual body holds {averages.Count} AVG calls, not one AVG of one argument");
            var argument = averages[0].Parameters[0];
            if (argument is CastCall cast) argument = cast.Parameter;
            var text = Regex.Replace(sql.Substring(argument.StartOffset, argument.FragmentLength), @"\s+", " ").Trim();
            Assert.True(string.Equals(DecodeText, text, StringComparison.OrdinalIgnoreCase),
                $"the job_duration_unusual AVG argument is [{text}], not exactly the three decode terms [{DecodeText}]");
        }

        [Theory]
        [InlineData("the gate's raw value column", "SELECT TOP 1 run_duration AS value FROM msdb.dbo.sysjobhistory WHERE step_id = 0 ORDER BY instance_id DESC", true, 1)]
        [InlineData("the gate's raw value column", "SELECT TOP 1 run_duration AS value FROM msdb.dbo.sysjobhistory WHERE step_id = 0 ORDER BY instance_id DESC", false, 0)]
        [InlineData("a string-converted raw value column", "SELECT CONVERT(varchar(10), run_duration) AS value FROM msdb.dbo.sysjobhistory", true, 1)]
        [InlineData("the only column, no alias", "SELECT run_duration FROM msdb.dbo.sysjobhistory", true, 1)]
        [InlineData("a decoded value column", "SELECT MAX((run_duration / 10000) * 3600 + ((run_duration / 100) % 100) * 60 + run_duration % 100) AS value FROM msdb.dbo.sysjobhistory", true, 0)]
        [InlineData("a raw copy beside other columns, no value alias", "SELECT job_id, run_duration FROM msdb.dbo.sysjobhistory", true, 0)]
        public void A_raw_run_duration_alert_value_is_a_finding_and_a_panel_copy_is_not(string shape, string sql, bool asAlert, int expectedFindings)
        {
            var r = new Report();
            Judge((asAlert ? "alert self-test " : "panel self-test ") + shape, sql, r, alertBody: asAlert);
            foreach (var f in r.Findings) _out.WriteLine(f);
            Assert.True(r.Texts >= 1, "the self-test text itself did not parse, so the shape was not judged");
            Assert.Equal(expectedFindings, r.Findings.Count);
        }

        [Theory]
        [InlineData("the decode", "SELECT (run_duration / 10000) * 3600 + ((run_duration / 100) % 100) * 60 + run_duration % 100 FROM msdb.dbo.sysjobhistory", 0)]
        [InlineData("a copy in a select list", "SELECT TOP 10 run_duration FROM msdb.dbo.sysjobhistory ORDER BY instance_id DESC", 0)]
        [InlineData("an INSERT column list", "INSERT INTO #h (run_duration) SELECT h.run_duration FROM msdb.dbo.sysjobhistory h", 0)]
        [InlineData("ORDER BY", "SELECT job_id FROM msdb.dbo.sysjobhistory ORDER BY run_duration DESC", 0)]
        [InlineData("CAST to a string", "SELECT RIGHT('0' + CAST(h.run_duration AS VARCHAR(10)), 6) FROM msdb.dbo.sysjobhistory h", 0)]
        [InlineData("CONVERT to a string", "SELECT CONVERT(nvarchar(10), run_duration) FROM msdb.dbo.sysjobhistory", 0)]
        [InlineData("IS NOT NULL (dashboard-config.json jobs.overview)", "SELECT CASE WHEN h.run_duration IS NOT NULL THEN 1 ELSE 0 END FROM msdb.dbo.sysjobhistory h", 0)]
        [InlineData("AVG of a float cast (the old job_duration_unusual)", "SELECT AVG(CAST(run_duration AS FLOAT)) FROM msdb.dbo.sysjobhistory", 1)]
        [InlineData("a comparison with seconds", "SELECT job_id FROM msdb.dbo.sysjobhistory WHERE run_duration > 60", 1)]
        [InlineData("a multiplication", "SELECT run_duration * 2 FROM msdb.dbo.sysjobhistory", 1)]
        [InlineData("a decode term with the wrong divisor", "SELECT (run_duration / 1000) * 3600 FROM msdb.dbo.sysjobhistory", 1)]
        [InlineData("dynamic SQL, raw AVG", "EXEC sys.sp_executesql N'SELECT AVG(h.run_duration) FROM msdb.dbo.sysjobhistory h'", 1)]
        [InlineData("dynamic SQL, decoded", "EXEC sys.sp_executesql N'SELECT AVG((h.run_duration / 10000) * 3600 + ((h.run_duration / 100) % 100) * 60 + h.run_duration % 100) FROM msdb.dbo.sysjobhistory h'", 0)]
        [InlineData("dynamic SQL that does not parse", "DECLARE @s nvarchar(max) = N'SELECT run_duration FROM msdb.dbo.sysjobhistory WHERE'", 1)]
        [InlineData("raw run_duration as DATEADD seconds", "SELECT job_id FROM msdb.dbo.sysjobhistory h WHERE DATEADD(SECOND, h.run_duration, msdb.dbo.agent_datetime(h.run_date, h.run_time)) > DATEADD(HOUR, -24, GETDATE())", 1)]
        [InlineData("KNOWN LIMIT, passes: a lone decode term inside an aggregate", "SELECT AVG(run_duration / 100) FROM msdb.dbo.sysjobhistory", 0)]
        [InlineData("KNOWN LIMIT, passes: arithmetic on an alias of a raw copy", "SELECT AVG(d) FROM (SELECT run_duration AS d FROM msdb.dbo.sysjobhistory) x", 0)]
        [InlineData("KNOWN LIMIT, passes: a decode with its minutes term dropped", "SELECT AVG((run_duration / 10000) * 3600 + run_duration % 100) FROM msdb.dbo.sysjobhistory", 0)]
        [InlineData("KNOWN LIMIT, passes: a lone seconds term used as seconds", "SELECT run_duration % 100 FROM msdb.dbo.sysjobhistory", 0)]
        [InlineData("KNOWN LIMIT, passes: a lone minutes term", "SELECT (run_duration / 100) * 60 FROM msdb.dbo.sysjobhistory", 0)]
        [InlineData("KNOWN LIMIT, passes: a string cast converted back to a number", "SELECT CONVERT(int, CONVERT(varchar(10), run_duration)) * 2 FROM msdb.dbo.sysjobhistory", 0)]
        public void The_classifier_allows_display_copy_decode_and_presence_and_flags_raw_arithmetic(string shape, string sql, int expectedFindings)
        {
            var r = new Report();
            Judge("self-test " + shape, sql, r);
            foreach (var f in r.Findings) _out.WriteLine(f);
            Assert.True(r.Texts >= 1, "the self-test text itself did not parse, so the shape was not judged");
            Assert.Equal(expectedFindings, r.Findings.Count);
        }

        /// <summary>FR1 (fix round 1): set (5)'s reader takes a duplicate key without an exception, and reads every duplicate.
        /// The first row is the brief's; the second puts the duplicate on a probe key, so a reader that skips a repeated
        /// name drops the raw AVG and goes red here.</summary>
        [Theory]
        [InlineData("{\"a\":{\"level\":1,\"level\":2,\"query\":\"SELECT AVG(run_duration) FROM msdb.dbo.sysjobhistory\"}}", 1, 1)]
        [InlineData("{\"a\":{\"query\":\"SELECT 1\",\"query\":\"SELECT AVG(run_duration) FROM msdb.dbo.sysjobhistory\"}}", 2, 1)]
        public void A_duplicate_key_in_a_config_file_is_read_and_never_thrown(string json, int expectedProbes, int expectedFindings)
        {
            var unreadable = new List<string>();
            var found = new List<(string Site, string Sql)>();
            CollectProbeStrings("Config/self-test.json", json, unreadable, found);
            Assert.True(unreadable.Count == 0, string.Join(Environment.NewLine, unreadable));
            Assert.Equal(expectedProbes, found.Count);
            var r = new Report();
            foreach (var (site, sql) in found) Judge(site, sql, r);
            foreach (var f in r.Findings) _out.WriteLine(f);
            Assert.Equal(expectedFindings, r.Findings.Count);
        }

        // ── the set ─────────────────────────────────────────────────────────────────────────────────

        /// <summary>The shipped alert and panel bodies (JobHistoryWindowCensusTests' set) plus the superseded panel bodies.</summary>
        internal static List<(string Site, string Sql)> ConfigBodies()
        {
            var bodies = JobHistoryWindowCensusTests.ShippedBodies();
            var path = Path.Combine(FrkContractTests.RepoRoot(), "Config", "dashboard-config.superseded.json");
            var superseded = JsonNode.Parse(File.ReadAllText(path))!;
            foreach (var s in superseded["supersededPanels"]?.AsArray() ?? new JsonArray())
                foreach (var field in new[] { "sqlServer", "sqlServerLegacy" })
                    if (s!["panel"]?["query"]?[field] is JsonValue v && v.TryGetValue<string>(out var sql) && !string.IsNullOrEmpty(sql))
                        bodies.Add(($"superseded panel {(string?)s["dashboardId"]}/{(string?)s["panelId"]}.{field}", sql));
            return bodies;
        }

        /// <summary>The csproj's shipped .sql files plus every .sql under Deploy/, as repo-relative paths.</summary>
        internal static List<string> SqlFiles()
        {
            var root = FrkContractTests.RepoRoot();
            var files = ShippedSqlOperatorCensusTests.ShippedSqlFiles();
            files.AddRange(Directory.EnumerateFiles(Path.Combine(root, "Deploy"), "*.sql", SearchOption.AllDirectories)
                .Select(f => Path.GetRelativePath(root, f).Replace('/', '\\')));
            return files.Distinct(StringComparer.OrdinalIgnoreCase).OrderBy(f => f, StringComparer.OrdinalIgnoreCase).ToList();
        }

        private static string Rel(string root, string file) => Path.GetRelativePath(root, file).Replace('\\', '/');

        /// <summary>The alert bodies of set (1) carry the site "alert &lt;id&gt;" (JobHistoryWindowCensusTests.ShippedBodies).</summary>
        private static bool IsAlertSite(string site) => site.StartsWith("alert ", StringComparison.Ordinal);

        private static int RunDurationWords(string text) => Regex.Matches(text, @"\brun_duration\b", RegexOptions.IgnoreCase).Count;

        /// <summary>Set (4): every .cs and .razor under the repo root, skipping Tests/ and tools/ at the root and bin/, obj/
        /// and .git/ at any depth. A walk of the folders, not a hand list of them.</summary>
        internal static List<string> ProductSourceFiles(string root)
        {
            var files = new List<string>();
            var pending = new Stack<(string Dir, bool IsRoot)>();
            pending.Push((root, true));
            while (pending.Count > 0)
            {
                var (dir, isRoot) = pending.Pop();
                foreach (var sub in Directory.EnumerateDirectories(dir))
                {
                    var name = Path.GetFileName(sub);
                    if (SkippedAnywhere.Contains(name, StringComparer.OrdinalIgnoreCase)) continue;
                    if (isRoot && SkippedAtRoot.Contains(name, StringComparer.OrdinalIgnoreCase)) continue;
                    pending.Push((sub, false));
                }
                foreach (var f in Directory.EnumerateFiles(dir))
                    if (f.EndsWith(".cs", StringComparison.OrdinalIgnoreCase) || f.EndsWith(".razor", StringComparison.OrdinalIgnoreCase))
                        files.Add(f);
            }
            files.Sort(StringComparer.OrdinalIgnoreCase);
            return files;
        }

        /// <summary>Set (5): every string value at any depth below a ProbeKeys key in the Config/*.json files sets (1) and (2)
        /// do not read, as (file and JSON path, text). A file that does not parse as JSON is added to <paramref name="unreadable"/>.</summary>
        internal static List<(string Site, string Sql)> ConfigProbeStrings(string root, List<string> unreadable, out int files)
        {
            var found = new List<(string Site, string Sql)>();
            files = 0;
            foreach (var path in Directory.EnumerateFiles(Path.Combine(root, "Config"), "*.json", SearchOption.TopDirectoryOnly).OrderBy(p => p, StringComparer.OrdinalIgnoreCase))
            {
                var name = Path.GetFileName(path);
                if (ConfigFilesReadElsewhere.Contains(name, StringComparer.OrdinalIgnoreCase)) continue;
                files++;
                CollectProbeStrings("Config/" + name, File.ReadAllText(path), unreadable, found);
            }
            return found;
        }

        private static readonly System.Text.Json.JsonDocumentOptions ProbeReadOptions =
            new() { CommentHandling = System.Text.Json.JsonCommentHandling.Skip, AllowTrailingCommas = true };

        /// <summary>One file of set (5). Read with JsonDocument and JsonElement.EnumerateObject, never a dictionary or a typed
        /// model: a duplicate key is legal JSON (Config/ruleset.json ships objects with two "level" and two "tags" keys), and
        /// EnumerateObject yields every duplicate in order where JsonNode's dictionary threw (lane bundle-sp-triage-and-alerts,
        /// fix round 1, row FR1). Every string value below a ProbeKeys key is a probe text, duplicates included.</summary>
        internal static void CollectProbeStrings(string file, string json, List<string> unreadable, List<(string Site, string Sql)> found)
        {
            System.Text.Json.JsonDocument doc;
            try { doc = System.Text.Json.JsonDocument.Parse(json, ProbeReadOptions); }
            catch (System.Text.Json.JsonException e)
            {
                unreadable.Add($"{file}: does not parse as JSON ({e.Message}), so its probe strings cannot be read");
                return;
            }
            using (doc) CollectProbes(file, doc.RootElement, "$", under: false, found);
        }

        private static void CollectProbes(string file, System.Text.Json.JsonElement element, string path, bool under, List<(string Site, string Sql)> found)
        {
            switch (element.ValueKind)
            {
                case System.Text.Json.JsonValueKind.Object:
                    foreach (var p in element.EnumerateObject())
                        CollectProbes(file, p.Value, path + "." + p.Name, under || ProbeKeys.Contains(p.Name, StringComparer.OrdinalIgnoreCase), found);
                    break;
                case System.Text.Json.JsonValueKind.Array:
                    var i = 0;
                    foreach (var child in element.EnumerateArray()) CollectProbes(file, child, $"{path}[{i++}]", under, found);
                    break;
                case System.Text.Json.JsonValueKind.String when under:
                    found.Add(($"{file} {path}", element.GetString()!));
                    break;
            }
        }

        private static IEnumerable<BooleanExpression> Conjuncts(BooleanExpression? b)
        {
            switch (b)
            {
                case null: yield break;
                case BooleanBinaryExpression { BinaryExpressionType: BooleanBinaryExpressionType.And } both:
                    foreach (var x in Conjuncts(both.FirstExpression)) yield return x;
                    foreach (var x in Conjuncts(both.SecondExpression)) yield return x;
                    break;
                case BooleanParenthesisExpression p:
                    foreach (var x in Conjuncts(p.Expression)) yield return x;
                    break;
                default: yield return b; break;
            }
        }

        private static bool IsColumn(ScalarExpression? e, string name) =>
            e is ColumnReferenceExpression c && c.MultiPartIdentifier?.Identifiers is { Count: > 0 } ids
            && string.Equals(ids[^1].Value, name, StringComparison.OrdinalIgnoreCase);

        private static bool IsStepIdZero(BooleanExpression b) =>
            b is BooleanComparisonExpression c && c.ComparisonType == BooleanComparisonType.Equals
            && ((IsColumn(c.FirstExpression, "step_id") && c.SecondExpression is IntegerLiteral { Value: "0" })
                || (IsColumn(c.SecondExpression, "step_id") && c.FirstExpression is IntegerLiteral { Value: "0" }));

        /// <summary>Peels casts, converts and parentheses off an expression (the alert value rule's "wrapped only by casts").</summary>
        private static ScalarExpression? StripCasts(ScalarExpression? e)
        {
            while (true)
            {
                switch (e)
                {
                    case CastCall c: e = c.Parameter; break;
                    case ConvertCall c: e = c.Parameter; break;
                    case TryCastCall c: e = c.Parameter; break;
                    case TryConvertCall c: e = c.Parameter; break;
                    case ParenthesisExpression p: e = p.Expression; break;
                    default: return e;
                }
            }
        }

        /// <summary>Judges every C# string literal under <paramref name="root"/> whose value holds run_duration; returns how many.</summary>
        private static int JudgeLiterals(string rel, SyntaxNode root, int lineOffset, Report r)
        {
            var n = 0;
            foreach (var lit in root.DescendantNodes().OfType<LiteralExpressionSyntax>())
            {
                if (!lit.IsKind(SyntaxKind.StringLiteralExpression)) continue;
                var value = lit.Token.ValueText;
                if (value.IndexOf(Column, StringComparison.OrdinalIgnoreCase) < 0) continue;
                n++;
                Judge($"{rel}:{lit.GetLocation().GetLineSpan().StartLinePosition.Line + lineOffset} C# literal", value, r);
            }
            foreach (var s in root.DescendantNodes().OfType<InterpolatedStringExpressionSyntax>())
            {
                if (!s.Contents.OfType<InterpolatedStringTextSyntax>().Any(t => t.TextToken.ValueText.IndexOf(Column, StringComparison.OrdinalIgnoreCase) >= 0)) continue;
                n++;
                var site = $"{rel}:{s.GetLocation().GetLineSpan().StartLinePosition.Line + lineOffset} C# interpolated string";
                if (ListedUnparseable(site) is { } entry) r.UnparseableHit.Add(entry);
                else
                    r.Findings.Add($"{site}: holds run_duration in an interpolated string, which this census cannot parse as one T-SQL text. "
                        + "Make the SQL a plain or verbatim literal with parameters, or list it in Unparseable with a reason.");
            }
            return n;
        }

        // ── the reader ──────────────────────────────────────────────────────────────────────────────

        /// <summary>
        /// Parses <paramref name="sql"/> (when it holds run_duration) and adds a finding for every run_duration column
        /// reference whose immediate parent is not an allowed one; then judges every string literal in it that holds
        /// run_duration as dynamic SQL, recursively.
        /// </summary>
        internal static void Judge(string site, string sql, Report r, bool alertBody = false, int depth = 0)
        {
            if (sql.IndexOf(Column, StringComparison.OrdinalIgnoreCase) < 0) return;
            var script = AlertQueryCensusSource.Parse(sql, out var errors);
            if (script == null || errors.Count > 0)
            {
                if (ListedUnparseable(site) is { } entry) r.UnparseableHit.Add(entry);
                else
                    r.Findings.Add($"{site}: holds run_duration and does not parse ({AlertQueryCensusSource.DescribeParseErrors(errors)}), "
                        + "so its units cannot be read. Fix it, or list it in Unparseable with a reason.");
                return;
            }
            r.Texts++;
            var v = new Collector();
            script.Accept(v);
            foreach (var col in v.Columns)
            {
                r.Columns++;
                if (!v.Allowed.Contains(col))
                    r.Findings.Add($"{site}: line {col.StartLine}: run_duration (HHMMSS) is used raw in arithmetic, an aggregate, a numeric "
                        + $"cast or a comparison [{Snip(sql, col.StartOffset)}]; decode it to seconds first: "
                        + "(run_duration / 10000) * 3600 + ((run_duration / 100) % 100) * 60 + run_duration % 100");
            }
            if (alertBody)
            {
                // THE ALERT VALUE RULE: a copy allowed above for display is a finding when it IS the alert's value. A column
                // already flagged above is not counted twice.
                var values = new ValueColumns();
                script.Accept(values);
                foreach (var e in values.Items)
                    if (StripCasts(e) is ColumnReferenceExpression col && IsRunDuration(col) && v.Allowed.Contains(col))
                        r.Findings.Add($"{site}: line {col.StartLine}: the alert's value column is a raw run_duration (HHMMSS), and the engine "
                            + "compares it with thresholds in seconds; decode it to seconds first: " + DecodeText);
            }
            foreach (var lit in v.Literals)
            {
                var inner = $"{site} > T-SQL literal at line {lit.StartLine}";
                if (depth + 1 > MaxDepth)
                    r.Findings.Add($"{inner}: dynamic SQL nested deeper than {MaxDepth} levels; this census stops here, so it is a finding");
                else
                    Judge(inner, lit.Value, r, alertBody, depth + 1);
            }
        }

        /// <summary>The value columns of every top-level SELECT statement: the items aliased value, else a statement's only
        /// column. A subquery is a QueryExpression, not a SelectStatement, so it is not visited here.</summary>
        private sealed class ValueColumns : TSqlFragmentVisitor
        {
            public readonly List<ScalarExpression> Items = new();

            public override void Visit(SelectStatement node) => Add(node.QueryExpression);

            private void Add(QueryExpression? q)
            {
                switch (q)
                {
                    case QuerySpecification s:
                        var scalars = s.SelectElements.OfType<SelectScalarExpression>().ToList();
                        var named = scalars.Where(x => string.Equals(x.ColumnName?.Value, "value", StringComparison.OrdinalIgnoreCase)).ToList();
                        if (named.Count > 0) Items.AddRange(named.Select(x => x.Expression));
                        else if (s.SelectElements.Count == 1 && scalars.Count == 1) Items.Add(scalars[0].Expression);
                        break;
                    case BinaryQueryExpression b: Add(b.FirstQueryExpression); Add(b.SecondQueryExpression); break;
                    case QueryParenthesisExpression p: Add(p.QueryExpression); break;
                }
            }
        }

        /// <summary>Every query specification and function call in a script (the body check).</summary>
        private sealed class BodyParts : TSqlFragmentVisitor
        {
            public readonly List<QuerySpecification> Specifications = new();
            public readonly List<FunctionCall> Functions = new();
            public override void Visit(QuerySpecification node) => Specifications.Add(node);
            public override void Visit(FunctionCall node) => Functions.Add(node);
        }

        private static string? ListedUnparseable(string site) =>
            Unparseable.Where(u => site.StartsWith(u.Site, StringComparison.OrdinalIgnoreCase)).Select(u => u.Site).FirstOrDefault();

        private static string Snip(string sql, int offset)
        {
            if (offset < 0 || offset >= sql.Length) return "";
            var start = Math.Max(0, offset - 60);
            var end = Math.Min(sql.Length, offset + 60);
            return sql.Substring(start, end - start).Replace('\r', ' ').Replace('\n', ' ').Trim();
        }

        private static bool IsRunDuration(ScalarExpression? e) =>
            e is ColumnReferenceExpression c
            && c.MultiPartIdentifier?.Identifiers is { Count: > 0 } ids
            && string.Equals(ids[^1].Value, Column, StringComparison.OrdinalIgnoreCase);

        private static bool IsStringType(DataTypeReference? t) =>
            t is SqlDataTypeReference s && s.SqlDataTypeOption is SqlDataTypeOption.Char or SqlDataTypeOption.VarChar
                or SqlDataTypeOption.NChar or SqlDataTypeOption.NVarChar or SqlDataTypeOption.Text or SqlDataTypeOption.NText;

        /// <summary>Collects every run_duration column reference, the ones whose immediate parent is allowed, and every
        /// string literal holding run_duration. ScriptDom has no parent pointers, so each allowed PARENT marks its child.</summary>
        private sealed class Collector : TSqlFragmentVisitor
        {
            public readonly List<ColumnReferenceExpression> Columns = new();
            public readonly HashSet<ColumnReferenceExpression> Allowed = new(ReferenceEqualityComparer.Instance);
            public readonly List<StringLiteral> Literals = new();

            private void Allow(ScalarExpression? e)
            {
                if (IsRunDuration(e)) Allowed.Add((ColumnReferenceExpression)e!);
            }

            public override void ExplicitVisit(ColumnReferenceExpression node)
            {
                if (IsRunDuration(node)) Columns.Add(node);
                base.ExplicitVisit(node);
            }

            // The decode's own three terms: run_duration / 10000, run_duration / 100, run_duration % 100 (column on the LEFT).
            public override void ExplicitVisit(BinaryExpression node)
            {
                if (node.SecondExpression is IntegerLiteral n
                    && ((node.BinaryExpressionType == BinaryExpressionType.Divide && (n.Value == "10000" || n.Value == "100"))
                        || (node.BinaryExpressionType == BinaryExpressionType.Modulo && n.Value == "100")))
                    Allow(node.FirstExpression);
                base.ExplicitVisit(node);
            }

            // Display or copy.
            public override void ExplicitVisit(SelectScalarExpression node) { Allow(node.Expression); base.ExplicitVisit(node); }

            public override void ExplicitVisit(InsertSpecification node)
            {
                foreach (var c in node.Columns) Allow(c);
                base.ExplicitVisit(node);
            }

            public override void ExplicitVisit(ExpressionWithSortOrder node) { Allow(node.Expression); base.ExplicitVisit(node); }

            // A cast or convert to a string type (display).
            public override void ExplicitVisit(CastCall node)
            {
                if (IsStringType(node.DataType)) Allow(node.Parameter);
                base.ExplicitVisit(node);
            }

            public override void ExplicitVisit(ConvertCall node)
            {
                if (IsStringType(node.DataType)) Allow(node.Parameter);
                base.ExplicitVisit(node);
            }

            // A presence test, no arithmetic (dashboard-config.json jobs.overview).
            public override void ExplicitVisit(BooleanIsNullExpression node) { Allow(node.Expression); base.ExplicitVisit(node); }

            public override void ExplicitVisit(StringLiteral node)
            {
                if (node.Value != null && node.Value.IndexOf(Column, StringComparison.OrdinalIgnoreCase) >= 0) Literals.Add(node);
                base.ExplicitVisit(node);
            }
        }
    }
}
