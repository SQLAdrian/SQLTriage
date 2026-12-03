/* In the name of God, the Merciful, the Compassionate */

// ── No query the app ships calls sp_MSforeachdb or sp_MSforeachtable (lane own-query-cost-tune-and-guard, 2026-10-14) ──
//
// INVARIANT I1. No app-authored query that ships calls sys.sp_MSforeachdb or sys.sp_MSforeachtable. They are undocumented,
// they cannot be bounded (no per-database time limit, no per-database error handling), and index_fragmentation's
// sp_MSforeachdb walk measured 1,362,316 reads in one cold run on .\NEW2022 (stage 2a gate). A walk over databases is
// written as a cursor over sys.databases instead, one database at a time through sys.sp_executesql. An ALERT keeps the
// HAS_DBACCESS(name) = 1 filter (plus user_access <> 1, where the text must visit exactly the set sp_MSforeachdb visited)
// with the USE inside the dynamic text (database_space_full in Config/alert-definitions.json is the model). A DASHBOARD
// PANEL does not pre-filter: it tries every database, counts the ones it cannot read and says so
// (PerDatabasePanelIsolationCensusTests, rules C5 and C6).
//
// THE SITES. Every alert's query in Config/alert-definitions.json, enabled or not; every panel's query.sqlServer and
// query.sqlServerLegacy in Config/dashboard-config.json, over DashboardDefinition.AllPanels() (flat panels AND every tab's
// panels); and every ConfigScripts/*.sql. Third-party scripts (scripts/, Deploy/SQLWATCH_db/) are out of scope: the app did
// not author them. Config/script-configurations.json names the proc in prose only and is not a query field.
//
// THE SQL HALF READS STRUCTURE. Each site is parsed by ScriptDom's TSql160Parser and every ExecutableProcedureReference is
// collected: that node is the procedure of a plain EXEC and of INSERT ... EXEC alike (two of the three pre-lane sites were
// parses as T-SQL is walked too, to depth 3, so EXEC sys.sp_executesql N'EXEC sp_MSforeachdb ...' is seen. A parse error is a
// FAILURE naming the site, never a skip. The control The_census_reports_every_pre_lane_site walks the three pre-lane texts
// verbatim and must report exactly three sites, two of them INSERT ... EXEC.
//
// THE C# HALF (class OwnQuerySpMsForEachIlTripwireTests, below) IS A TRIPWIRE ON CHARACTERS, NOT A STRUCTURAL GUARANTEE (CLAUDE.md generation rule 2). It reads every ldstr
// operand in the product assembly (the profile this test assembly was built against: run it on both profiles) and fails on
// one that contains either name, case-insensitively. SQL assembled from non-literal parts, or a name split across two
// literals, escapes it. DangerousExecGuard is excluded: it names both procedures in order to refuse them.

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using System.Text.Json;
using Microsoft.SqlServer.TransactSql.ScriptDom;
using SQLTriage.Data;
using SQLTriage.Data.Models;
using Xunit;
using Xunit.Abstractions;

namespace SQLTriage.Tests
{
    public sealed class OwnQuerySpMsForEachCensusTests
    {
        internal static readonly string[] Banned = { "sp_MSforeachdb", "sp_MSforeachtable" };

        private readonly ITestOutputHelper _out;
        public OwnQuerySpMsForEachCensusTests(ITestOutputHelper output) => _out = output;

        /// <summary>One call to a banned procedure: where, the procedure as written, and whether it was INSERT ... EXEC.</summary>
        internal sealed record Hit(string Site, int Line, string Procedure, bool InsertExec);

        // ── The SQL walk ─────────────────────────────────────────────────────────────────────────────────────

        private sealed class ProcVisitor : TSqlFragmentVisitor
        {
            private readonly string _site;
            private readonly int _depth;
            private readonly List<Hit> _hits;
            private readonly HashSet<ExecutableProcedureReference> _insertExec = new();
            public ProcVisitor(string site, int depth, List<Hit> hits) { _site = site; _depth = depth; _hits = hits; }

            public override void ExplicitVisit(InsertStatement node)
            {
                if (node.InsertSpecification?.InsertSource is ExecuteInsertSource source
                    && source.Execute?.ExecutableEntity is ExecutableProcedureReference proc)
                    _insertExec.Add(proc);
                base.ExplicitVisit(node);
            }

            public override void ExplicitVisit(ExecutableProcedureReference node)
            {
                var name = node.ProcedureReference?.ProcedureReference?.Name;
                var last = name?.BaseIdentifier?.Value;
                if (last != null && Banned.Any(b => string.Equals(b, last, StringComparison.OrdinalIgnoreCase)))
                {
                    var written = string.Join(".", name!.Identifiers.Select(i => i.Value));
                    _hits.Add(new Hit(_site, node.StartLine, written, _insertExec.Contains(node)));
                }
                base.ExplicitVisit(node);
            }

            public override void ExplicitVisit(StringLiteral node)
            {
                if (_depth < 3 && !string.IsNullOrWhiteSpace(node.Value))
                {
                    var inner = AlertQueryCensusSource.Parse(node.Value, out var errors);
                    if (inner != null && errors.Count == 0)
                        inner.Accept(new ProcVisitor(_site + " (dynamic SQL at line " + node.StartLine + ")", _depth + 1, _hits));
                }
                base.ExplicitVisit(node);
            }
        }

        /// <summary>Every banned call in <paramref name="sql"/>. A parse error is reported in <paramref name="parseError"/>.</summary>
        internal static List<Hit> Find(string site, string sql, out string? parseError)
        {
            var hits = new List<Hit>();
            var script = AlertQueryCensusSource.Parse(sql, out var errors);
            parseError = errors.Count > 0 ? AlertQueryCensusSource.DescribeParseErrors(errors) : null;
            script?.Accept(new ProcVisitor(site, 0, hits));
            return hits;
        }

        // ── The sites, from structure ────────────────────────────────────────────────────────────────────────

        internal static List<(string Site, string Sql)> Sites()
        {
            var sites = new List<(string, string)>();
            foreach (var a in AlertQueryCensusSource.Shipped())
                if (!string.IsNullOrWhiteSpace(a.Query))
                    sites.Add(($"alert {a.Id}", a.Query));

            foreach (var d in OwnQueryCostCensusTests.LoadShippedDashboards().Dashboards)
                foreach (var (tab, p) in OwnQueryCostCensusTests.PanelsWithTab(d))
                {
                    var where = $"panel {d.Id}/{tab ?? "-"}/{p.Id}";
                    if (!string.IsNullOrWhiteSpace(p.Query?.SqlServer)) sites.Add((where + " sqlServer", p.Query!.SqlServer!));
                    if (!string.IsNullOrWhiteSpace(p.Query?.SqlServerLegacy)) sites.Add((where + " sqlServerLegacy", p.Query!.SqlServerLegacy!));
                }

            var scripts = Path.Combine(RawPassedScan.RepoRoot().FullName, "ConfigScripts");
            foreach (var f in Directory.GetFiles(scripts, "*.sql").OrderBy(f => f, StringComparer.OrdinalIgnoreCase))
                sites.Add(("ConfigScripts/" + Path.GetFileName(f), File.ReadAllText(f)));
            return sites;
        }

        [Fact]
        public void No_shipped_query_calls_sp_MSforeachdb_or_sp_MSforeachtable()
        {
            var sites = Sites();
            var kinds = sites.GroupBy(s => s.Site.Split(' ')[0].Split('/')[0]).ToDictionary(g => g.Key, g => g.Count());
            _out.WriteLine("sites walked: " + string.Join(", ", kinds.Select(k => $"{k.Key} {k.Value}")));
            // HAYSTACK before needle: an empty walk reports no offender, which would read as a pass.
            Assert.True(kinds.GetValueOrDefault("alert") > 0 && kinds.GetValueOrDefault("panel") > 0 && kinds.GetValueOrDefault("ConfigScripts") > 0,
                "HARNESS: one of the three site kinds enumerated nothing, so silence below would mean nothing");

            var failures = new List<string>();
            foreach (var (site, sql) in sites)
            {
                var hits = Find(site, sql, out var parseError);
                if (parseError != null)
                    failures.Add($"{site}: ScriptDom (TSql160Parser) could not parse it ({parseError}); this census reads structure and cannot vouch for it");
                failures.AddRange(hits.Select(h =>
                    $"{h.Site}:{h.Line}: {(h.InsertExec ? "INSERT ... EXEC" : "EXEC")} {h.Procedure}. Walk the databases with the sibling cursor "
                    + "(a cursor over sys.databases WHERE state = 0, sys.sp_executesql per database; an alert adds HAS_DBACCESS(name) = 1 "
                    + "and puts USE inside the dynamic text, a dashboard panel counts what it cannot read: PerDatabasePanelIsolationCensusTests)"));
            }
            Assert.True(failures.Count == 0, string.Join("\n", failures));
        }

        // ── The control: the three pre-lane sites, verbatim (dev 5ce0a4fe) ───────────────────────────────────────

        private const string PreLaneIndexFragmentation =
            "DECLARE @frag TABLE([value] MONEY)\nINSERT INTO @frag\nEXEC sp_MSforeachdb N'USE [?];SELECT MAX(avg_fragmentation_in_percent) AS value FROM sys.dm_db_index_physical_stats(DB_ID(), NULL, NULL, NULL, ''LIMITED'') WHERE page_count > 1000 AND avg_fragmentation_in_percent > 10'\nSELECT MAX([value]) [value] FROM @frag";

        private const string PreLaneHardeningFileSizes =
            "DECLARE @sql nvarchar(max) = N'';\r\nSET @sql=' USE [?]\r\nSELECT ''?'' [Dbname]\r\n,[name] [Filename]\r\nFROM [?].sys.database_files'\r\n"
            + "DECLARE @Fdetails TABLE \r\n(Dbname VARCHAR(500),Filename VARCHAR(500),Autogrow_Value VARCHAR(15),Max_Size VARCHAR(30))\r\n"
            + "INSERT INTO @Fdetails \r\nEXEC sp_MSforeachdb @sql\r\n";

        private const string PreLaneHardeningColumnstore =
            "\tEXEC dbo.sp_MSforeachdb 'USE [?]; SET TRANSACTION ISOLATION LEVEL READ UNCOMMITTED; IF EXISTS(SELECT * FROM sys.indexes WHERE type IN (5,6)) INSERT INTO #TemporaryDatabaseResults (DatabaseName, Finding) VALUES (DB_NAME(), ''Yup'') OPTION (RECOMPILE);';\r\n";

        [Fact]
        public void The_census_reports_every_pre_lane_site()
        {
            var hits = new List<Hit>();
            foreach (var (site, sql) in new[]
            {
                ("alert-definitions.json:2150 index_fragmentation", PreLaneIndexFragmentation),
                ("Hardening.sql:3902", PreLaneHardeningFileSizes),
                ("Hardening.sql:4109", PreLaneHardeningColumnstore),
            })
            {
                var found = Find(site, sql, out var parseError);
                Assert.Null(parseError);
                hits.AddRange(found);
            }
            foreach (var h in hits) _out.WriteLine($"PRE-LANE {h.Site}: {(h.InsertExec ? "INSERT ... EXEC" : "EXEC")} {h.Procedure}");
            Assert.Equal(3, hits.Count);
            Assert.Equal(2, hits.Count(h => h.InsertExec));
            Assert.Contains(hits, h => h.Site.StartsWith("Hardening.sql:4109") && !h.InsertExec && h.Procedure == "dbo.sp_MSforeachdb");
        }

        [Theory]
        [InlineData("EXEC master.sys.sp_MSForEachTable N'SELECT 1'", 1)]
        [InlineData("EXECUTE sp_msforeachdb 'SELECT 1'", 1)]
        [InlineData("EXEC sys.sp_executesql N'EXEC sp_MSforeachdb N''SELECT 1'''", 1)]
        [InlineData("EXEC sys.sp_executesql N'SELECT 1'", 0)]
        [InlineData("SELECT 'it once ran sp_MSforeachdb on each database' AS prose", 0)]
        // A literal that IS a bare procedure name parses as an implicit EXEC, so it is reported: conservative on purpose.
        [InlineData("SELECT 'sp_MSforeachdb' AS bare_name", 1)]
        public void Specimens(string sql, int expected) => Assert.Equal(expected, Find("specimen", sql, out _).Count);

    }

    /// <summary>The C# half of invariant I1, kept in its OWN class (moved at the lane's landing, 2026-10-15) so that the IL
    /// read sits in a type that pins no product number: its [PinsNoProductNumber] mark exempts it from ProductCountGuardCensusTests, while
    /// OwnQuerySpMsForEachCensusTests keeps its numeric controls over the SQL texts and reads no IL.</summary>
    // Lane own-query-cost-tune-and-guard (2026-10-15, found by its landing run): an IL Ldstr tripwire that asserts emptiness.
    [PinsNoProductNumber("pins no number about the product: it asserts that no product string literal outside DangerousExecGuard "
        + "names sp_MSforeachdb or sp_MSforeachtable (emptiness) and that the scan saw DangerousExecGuard's own literal (a liveness "
        + "floor, greater than zero), and nothing else; the SQL half with its fixed controls lives in OwnQuerySpMsForEachCensusTests, which reads no IL.")]
    public sealed class OwnQuerySpMsForEachIlTripwireTests
    {
        private readonly ITestOutputHelper _out;
        public OwnQuerySpMsForEachIlTripwireTests(ITestOutputHelper output) => _out = output;

        // ── The C# half: a TRIPWIRE on ldstr characters ──────────────────────────────────────────────────────────

        private static U3IlGraph G => U3IlGraph.Product();

        private static List<(MethodBase Owner, string Literal)> LiteralsNaming()
        {
            var list = new List<(MethodBase, string)>();
            foreach (var t in G.Types)
                foreach (var m in I1ConfigStoreAnalyzer.DeclaredMethods(t))
                {
                    var il = I1ConfigStoreAnalyzer.IlOf(m);
                    if (il == null || il.Length == 0) continue;
                    foreach (var ins in I1ConfigStoreAnalyzer.Decode(il))
                    {
                        if (ins.Op.Value != OpCodes.Ldstr.Value) continue;
                        string? s;
                        try { s = m.Module.ResolveString(ins.Token); } catch (ArgumentException) { s = null; }
                        if (s != null && OwnQuerySpMsForEachCensusTests.Banned.Any(b => s.Contains(b, StringComparison.OrdinalIgnoreCase)))
                            list.Add((G.OwnerOf(m), s));
                    }
                }
            return list;
        }

        [Fact]
        public void No_product_string_literal_names_either_procedure_outside_DangerousExecGuard()
        {
            var all = LiteralsNaming();
            var guard = all.Where(x => x.Owner.DeclaringType != null && U3IlGraph.Root(x.Owner.DeclaringType) == typeof(DangerousExecGuard)).ToList();
            // PRESENCE: the scan must see the guard's own literals, or its silence about every other type means nothing.
            Assert.True(guard.Count > 0, "HARNESS: the ldstr scan did not see DangerousExecGuard's own sp_MSforeach literal");
            var offenders = all.Except(guard).ToList();
            foreach (var o in offenders) _out.WriteLine($"OFFENDER {o.Owner.DeclaringType?.FullName}.{o.Owner.Name}: {o.Literal}");
            Assert.True(offenders.Count == 0,
                "A product string literal names sp_MSforeachdb or sp_MSforeachtable (a TRIPWIRE on characters):\n"
                + string.Join("\n", offenders.Select(o => $"{o.Owner.DeclaringType?.FullName}.{o.Owner.Name}")));
        }
    }
}
