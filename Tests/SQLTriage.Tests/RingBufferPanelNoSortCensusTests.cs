/* In the name of God, the Merciful, the Compassionate */

// ── Every panel statement that reads sys.dm_os_ring_buffers reads it without a sort (lane bundle-xe-ring-buffer-panels, fix round 2) ──
//
// INVARIANT. Every dashboard panel body (query.sqlServer and every non-empty query.sqlServerLegacy of every panel, any
// panelType, through DashboardDefinition.AllPanels(), so panels on tabs count) in BOTH configs the loader serves,
// Config/dashboard-config.json and DefaultConfigGenerator.Generate(), reads sys.dm_os_ring_buffers only in statements that
// neither sort nor hash: no ORDER BY (so no TOP ... ORDER BY), no GROUP BY, no DISTINCT (SELECT DISTINCT or an aggregate's
// DISTINCT), no UNION / EXCEPT / INTERSECT without ALL, no window OVER (PARTITION BY / ORDER BY), no HASH join hint, anywhere
// in that statement. The idiom: copy the raw columns into a table variable (INSERT @r SELECT ... FROM sys.dm_os_ring_buffers
// WHERE ..., no ORDER BY), and sort only in statements over table variables.
//
// WHY. A sort or a hash needs a memory grant. Measured 2026-10-27 under the standard workload (box2, storm-2/storm.json,
// mb_class grant-wait): pevents.memory_broker's ONE statement (TOP 50 ... ORDER BY over the DMV, estimated cost 113.9, a
// 1024 KB grant) waited on RESOURCE_SEMAPHORE for up to 29,986 ms in the workload's first 100-150 s, so a ~6 s page visit never
// saw it. The siblings that load under the same load (io_issues, nonyyielding, memory_oom) have NO grant on their expensive
// statement: they copy into a table variable without a sort and sort the small table variable (cost 0.015). BELIEVED, not run
// here: a grant under 5 MB on a statement of estimated cost under 3 uses the small-query semaphore and does not queue behind
// large grants. The MEASURED form of this invariant is box step 0 (mb_storm.py plan --hard-stop, on both test instances). It
// STOPS when a statement that reads the DMV has a grant. It only WARNS when any other granted statement costs 3 or more
// (orchestrator ruling 2026-10-27 10:3x). Measured 2026-10-27: corr.cpu_pct's INSERT @o on SQL Server 2022 is granted at cost
// 16.4 and reads no DMV (queue item monitoring-queries-queue-behind-workload-grants). This census is the structural guard of
// the DMV half in every build.
//
// WHAT THIS CENSUS READS: STRUCTURE. Each body is parsed by TSql160Parser (AlertQueryCensusSource.Parse, the shared parse) and
// walked as a syntax tree. A UNIT is one leaf statement (every TSqlStatement except BEGIN...END, IF, WHILE and TRY...CATCH,
// whose inner statements are units themselves) or the predicate of an IF or WHILE. A unit reads the DMV when it holds a
// table reference whose base name is dm_os_ring_buffers. Each parseable string literal (dynamic SQL) is walked the same way,
// to depth 2. A parse error is a FAILURE naming the panel, never a skip; each config must yield at least its floor of
// bodies, and the shipped config must yield the three ring-buffer panels by id, so the census cannot pass empty.
//
// WHAT IS NOT SEEN, stated. A sort or hash the OPTIMIZER chooses with nothing in the text (a hash join, a hash aggregate for
// a scalar aggregate, a sort for a merge join) is not visible in the syntax tree: box step 0 measures the plans. Alert bodies
// and the C# readers of the DMV are out of scope (queue item monitoring-queries-queue-behind-workload-grants).
// Config/dashboard-config.superseded.json holds old bodies on purpose (the re-base source); its last ring-buffer entries
// are the CONTROL below, which proves the census catches the bodies this round replaced.

using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;
using Microsoft.SqlServer.TransactSql.ScriptDom;
using SQLTriage.Data;
using SQLTriage.Data.Models;
using Xunit;
using Xunit.Abstractions;

namespace SQLTriage.Tests
{
    public sealed class RingBufferPanelNoSortCensusTests
    {
        private readonly ITestOutputHelper _out;
        public RingBufferPanelNoSortCensusTests(ITestOutputHelper output) => _out = output;

        internal const string ShippedConfig = "Config/dashboard-config.json";
        internal const string GeneratorConfig = "DefaultConfigGenerator.Generate()";

        /// <summary>The ring-buffer panels the shipped config carries at this round (2026-10-27). A floor, not a pin: a new one
        /// joins the census and stays green when it follows the idiom.</summary>
        internal static readonly string[] ShippedRingPanels = { "live.cpu", "pevents.memory_broker", "corr.cpu_pct" };

        internal sealed record Body(string Config, string DashboardId, string PanelId, string Field, string Sql);

        internal static List<Body> Bodies(DashboardConfigRoot root, string config)
        {
            var list = new List<Body>();
            foreach (var d in root.Dashboards ?? new List<DashboardDefinition>())
                foreach (var p in d.AllPanels())
                {
                    if (p is null) continue;
                    if (!string.IsNullOrWhiteSpace(p.Query?.SqlServer)) list.Add(new Body(config, d.Id, p.Id, "sqlServer", p.Query!.SqlServer));
                    if (!string.IsNullOrWhiteSpace(p.Query?.SqlServerLegacy)) list.Add(new Body(config, d.Id, p.Id, "sqlServerLegacy", p.Query!.SqlServerLegacy!));
                }
            return list;
        }

        internal static List<Body> ShippedBodies() => Bodies(OwnQueryCostCensusTests.LoadShippedDashboards(), ShippedConfig);

        internal static List<Body> GeneratorBodies() => Bodies(DefaultConfigGenerator.Generate(), GeneratorConfig);

        /// <summary>One unit's verdict: does it read the DMV, and every sort or hash construct in it (rendered).</summary>
        internal sealed record Unit(bool ReadsRing, List<string> Sorts);

        internal sealed record Walk(IList<ParseError> Errors, List<Unit> Units);

        private sealed class UnitCollector : TSqlFragmentVisitor
        {
            public readonly List<TSqlFragment> Units = new();
            public override void Visit(TSqlStatement node)
            {
                switch (node)
                {
                    case BeginEndBlockStatement:
                    case TryCatchStatement:
                        break;
                    case IfStatement i:
                        Units.Add(i.Predicate);
                        break;
                    case WhileStatement w:
                        Units.Add(w.Predicate);
                        break;
                    default:
                        Units.Add(node);
                        break;
                }
                base.Visit(node);
            }
        }

        private sealed class UnitInspector : TSqlFragmentVisitor
        {
            public bool ReadsRing;
            public readonly List<string> Sorts = new();

            public override void ExplicitVisit(NamedTableReference node)
            {
                if (string.Equals(node.SchemaObject?.BaseIdentifier?.Value, "dm_os_ring_buffers", StringComparison.OrdinalIgnoreCase)) ReadsRing = true;
                base.ExplicitVisit(node);
            }

            public override void Visit(QueryExpression node)
            {
                if (node.OrderByClause != null) Sorts.Add("ORDER BY");
                base.Visit(node);
            }

            public override void ExplicitVisit(QuerySpecification node)
            {
                if (node.GroupByClause != null) Sorts.Add("GROUP BY");
                if (node.UniqueRowFilter == UniqueRowFilter.Distinct) Sorts.Add("SELECT DISTINCT");
                base.ExplicitVisit(node);
            }

            public override void ExplicitVisit(BinaryQueryExpression node)
            {
                if (!node.All) Sorts.Add(node.BinaryQueryExpressionType.ToString().ToUpperInvariant() + " without ALL");
                base.ExplicitVisit(node);
            }

            public override void ExplicitVisit(OverClause node)
            {
                if (node.OrderByClause != null || node.Partitions?.Count > 0) Sorts.Add("window OVER (PARTITION BY / ORDER BY)");
                base.ExplicitVisit(node);
            }

            public override void ExplicitVisit(FunctionCall node)
            {
                if (node.UniqueRowFilter == UniqueRowFilter.Distinct) Sorts.Add(node.FunctionName.Value.ToUpperInvariant() + "(DISTINCT ...)");
                base.ExplicitVisit(node);
            }

            public override void ExplicitVisit(QualifiedJoin node)
            {
                if (node.JoinHint == JoinHint.Hash) Sorts.Add("HASH join hint");
                base.ExplicitVisit(node);
            }
        }

        private static void WalkScript(TSqlScript script, List<Unit> units, int depth)
        {
            var c = new UnitCollector();
            script.Accept(c);
            foreach (var u in c.Units)
            {
                var i = new UnitInspector();
                u.Accept(i);
                units.Add(new Unit(i.ReadsRing, i.Sorts));
            }
            if (depth >= 2) return;
            var lits = new StringLiteralCollector();
            script.Accept(lits);
            foreach (var text in lits.Values)
            {
                var inner = AlertQueryCensusSource.Parse(text, out var errors);
                if (inner != null && errors.Count == 0 && inner.Batches.Count > 0) WalkScript(inner, units, depth + 1);
            }
        }

        private sealed class StringLiteralCollector : TSqlFragmentVisitor
        {
            public readonly List<string> Values = new();
            public override void ExplicitVisit(StringLiteral node)
            {
                if (!string.IsNullOrWhiteSpace(node.Value)) Values.Add(node.Value);
                base.ExplicitVisit(node);
            }
        }

        internal static Walk WalkOf(string sql)
        {
            var script = AlertQueryCensusSource.Parse(sql, out var errors);
            var units = new List<Unit>();
            if (script == null || errors.Count > 0) return new Walk(errors, units);
            WalkScript(script, units, 0);
            return new Walk(errors, units);
        }

        /// <summary>Every rule broken by one body; empty when it reads the DMV only in units without a sort. Pure.</summary>
        internal static List<string> Violations(Body b, out bool readsRing)
        {
            var where = $"{b.Config} {b.DashboardId}/{b.PanelId} ({b.Field})";
            var w = WalkOf(b.Sql);
            readsRing = false;
            var v = new List<string>();
            if (w.Errors.Count > 0) { v.Add($"{where}: does not parse: {AlertQueryCensusSource.DescribeParseErrors(w.Errors)}"); return v; }
            readsRing = w.Units.Any(u => u.ReadsRing);
            foreach (var u in w.Units.Where(u => u.ReadsRing && u.Sorts.Count > 0))
                v.Add($"{where}: a statement that reads sys.dm_os_ring_buffers also has {string.Join(", ", u.Sorts.Distinct())}: it needs a memory grant "
                      + "and queues behind the workload's grants (RESOURCE_SEMAPHORE). Copy the raw columns into a table variable without a sort, "
                      + "and sort the table variable.");
            return v;
        }

        private List<Body> Census(List<Body> bodies, string config, int floor)
        {
            var v = new List<string>();
            var ring = new List<Body>();
            foreach (var b in bodies)
            {
                var found = Violations(b, out var reads);
                if (reads || found.Count > 0) _out.WriteLine($"{(found.Count == 0 ? "OK " : "BAD")} {b.DashboardId}/{b.PanelId} {b.Field}{(reads ? " reads sys.dm_os_ring_buffers" : "")}");
                if (reads) ring.Add(b);
                v.AddRange(found);
            }
            _out.WriteLine($"{config}: {bodies.Count} bodies walked (floor {floor}), {ring.Count} read sys.dm_os_ring_buffers, {v.Count} violation(s)");
            Assert.True(bodies.Count >= floor, $"{config}: the census walked {bodies.Count} bodies, under its floor of {floor}: the walk is reading nothing");
            Assert.True(v.Count == 0, string.Join(Environment.NewLine, v));
            return ring;
        }

        [Fact]
        public void Every_ring_buffer_panel_statement_in_the_shipped_config_reads_without_a_sort()
        {
            // TimeSeriesPanelShapeCensusTests.ShippedFloor counts the TimeSeries bodies alone, so it is a floor for all bodies.
            var ring = Census(ShippedBodies(), ShippedConfig, TimeSeriesPanelShapeCensusTests.ShippedFloor);
            foreach (var id in ShippedRingPanels)
                Assert.True(ring.Any(b => b.PanelId == id), $"{id}: not seen reading sys.dm_os_ring_buffers in {ShippedConfig}; the census lost it (renamed? moved?)");
        }

        [Fact]
        public void Every_ring_buffer_panel_statement_in_the_default_generator_reads_without_a_sort() =>
            Census(GeneratorBodies(), GeneratorConfig, TimeSeriesPanelShapeCensusTests.GeneratorFloor);

        // ── Controls: each rule catches what it says, and the idiom the product ships passes ──

        private static Body Specimen(string sql) => new("specimen", "-", "specimen", "sqlServer", sql);

        private static List<string> V(string sql) => Violations(Specimen(sql), out _);

        [Fact]
        public void Control_the_bodies_this_round_replaced_are_caught()
        {
            // The body that round replaced (lane tip 2d624645) is picked BY CONTENT: the newest registered superseded body
            // of each ring-buffer panel that reads the ring and still sorts it. It was "the last superseded body" until
            // lane antigravity-waves-1-7-land (2026-12-01, class K3) appended live.cpu's next body, which already reads
            // the ring without a sort, so the last entry is no longer the violating one.
            var entries = JsonNode.Parse(ShippedConfigBodyHistoryCensusTests.SupersededPanelsJson())!["supersededPanels"]!.AsArray();
            foreach (var id in ShippedRingPanels)
            {
                var caught = entries.Where(e => (string?)e!["panelId"] == id)
                    .Select(e =>
                    {
                        var sql = (string?)e!["panel"]?["query"]?["sqlServer"] ?? "";
                        var v = Violations(new Body("superseded", (string)e["dashboardId"]!, id, "sqlServer", sql), out var reads);
                        return (Reads: reads, Violations: v);
                    })
                    .Where(x => x.Reads && x.Violations.Any(m => m.Contains("ORDER BY", StringComparison.Ordinal)))
                    .ToList();
                _out.WriteLine($"{id}: {caught.Count} superseded body(ies) read the ring under an ORDER BY");
                Assert.True(caught.Count > 0, $"{id}: no superseded body reads sys.dm_os_ring_buffers under an ORDER BY, so this controls nothing");
                Assert.Contains(caught[^1].Violations, m => m.Contains("ORDER BY", StringComparison.Ordinal));
            }
        }

        [Fact]
        public void Control_each_sort_or_hash_construct_over_the_ring_is_caught()
        {
            const string From = " FROM sys.dm_os_ring_buffers AS rb WHERE rb.ring_buffer_type = N'RING_BUFFER_MEMORY_BROKER'";
            Assert.Contains(V("SELECT TOP 50 rb.[timestamp]" + From + " ORDER BY rb.[timestamp] DESC"), m => m.Contains("ORDER BY", StringComparison.Ordinal));
            Assert.Contains(V("SELECT x.t FROM (SELECT TOP (60) rb.[timestamp] AS t" + From + " ORDER BY rb.[timestamp] DESC) x"), m => m.Contains("ORDER BY", StringComparison.Ordinal));
            Assert.Contains(V("SELECT x.t FROM (SELECT rb.[timestamp] AS t" + From + ") x ORDER BY x.t"), m => m.Contains("ORDER BY", StringComparison.Ordinal));
            Assert.Contains(V("DECLARE @r TABLE (t bigint); INSERT @r (t) SELECT rb.[timestamp]" + From + " ORDER BY rb.[timestamp] DESC;"), m => m.Contains("ORDER BY", StringComparison.Ordinal));
            Assert.Contains(V("SELECT rb.ring_buffer_type, COUNT(*) AS n FROM sys.dm_os_ring_buffers AS rb GROUP BY rb.ring_buffer_type"), m => m.Contains("GROUP BY", StringComparison.Ordinal));
            Assert.Contains(V("SELECT DISTINCT rb.ring_buffer_type FROM sys.dm_os_ring_buffers AS rb"), m => m.Contains("SELECT DISTINCT", StringComparison.Ordinal));
            Assert.Contains(V("SELECT COUNT(DISTINCT rb.ring_buffer_type) AS n FROM sys.dm_os_ring_buffers AS rb"), m => m.Contains("(DISTINCT", StringComparison.Ordinal));
            Assert.Contains(V("SELECT rb.[timestamp]" + From + " UNION SELECT 1"), m => m.Contains("UNION without ALL", StringComparison.Ordinal));
            Assert.Contains(V("SELECT ROW_NUMBER() OVER (ORDER BY rb.[timestamp] DESC) AS n" + From), m => m.Contains("window OVER", StringComparison.Ordinal));
            Assert.Contains(V("SELECT rb.[timestamp] FROM sys.dm_os_ring_buffers AS rb INNER HASH JOIN sys.dm_os_sys_info AS i ON 1 = 1"), m => m.Contains("HASH join hint", StringComparison.Ordinal));
            Assert.Contains(V("IF EXISTS (SELECT TOP 1 1" + From + " ORDER BY rb.[timestamp]) SELECT 1 AS [Value]"), m => m.Contains("ORDER BY", StringComparison.Ordinal));
            Assert.Contains(V("IF 1 = 1 BEGIN SELECT TOP 5 rb.[timestamp]" + From + " ORDER BY rb.[timestamp] DESC END"), m => m.Contains("ORDER BY", StringComparison.Ordinal));
            Assert.Contains(V("EXEC sys.sp_executesql N'SELECT TOP 5 rb.[timestamp] FROM sys.dm_os_ring_buffers AS rb ORDER BY rb.[timestamp] DESC'"), m => m.Contains("ORDER BY", StringComparison.Ordinal));
        }

        [Fact]
        public void Control_the_table_variable_idiom_and_sorts_elsewhere_pass()
        {
            Assert.Empty(V("DECLARE @r TABLE ([timestamp] bigint NOT NULL, record nvarchar(3072) NULL); "
                + "INSERT @r ([timestamp], record) SELECT rb.[timestamp], rb.record FROM sys.dm_os_ring_buffers AS rb WHERE rb.ring_buffer_type = N'RING_BUFFER_MEMORY_BROKER'; "
                + "SELECT TOP (50) [timestamp], CAST(record AS XML) AS x FROM @r ORDER BY [timestamp] DESC;"));
            // A sort in a statement that does not read the DMV is not this census's business.
            Assert.Empty(V("SELECT TOP 5 name FROM sys.databases ORDER BY name"));
            // TOP without ORDER BY asks for no sort.
            Assert.Empty(V("SELECT TOP (1) rb.record FROM sys.dm_os_ring_buffers AS rb"));
            Assert.True(Violations(Specimen("SELECT rb.record FROM sys.dm_os_ring_buffers AS rb"), out var reads).Count == 0 && reads);
        }

        [Fact]
        public void Control_a_parse_error_fails_naming_the_panel()
        {
            Assert.Contains(V("SELECT rb.record FROM sys.dm_os_ring_buffers AS rb ORDER BY"), m => m.Contains("specimen -/specimen (sqlServer)", StringComparison.Ordinal) && m.Contains("does not parse", StringComparison.Ordinal));
        }
    }
}
