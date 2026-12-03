/* In the name of God, the Merciful, the Compassionate */

// ── Every panel that reads a PerformanceMonitor object opens PerformanceMonitor itself (lane bundle-new2022-panel-cost) ──
//
// INVARIANT. Every dashboard panel body (query.sqlServer and every non-empty query.sqlServerLegacy of every panel, enabled
// or not, through DashboardDefinition.AllPanels(), so panels on tabs count) in BOTH configs the loader serves,
// Config/dashboard-config.json and DefaultConfigGenerator.Generate(), that names a TWO-PART object in schema collect or
// report (PerformanceMonitor's own schemas) resolves to PerformanceMonitor through the product's resolver with NO load
// override: DashboardDatabaseResolver.Resolve(panel.RequiresDatabase, panel.GetEffectiveDefaultDatabase(dashboard),
// null). QueryExecutor then opens PerformanceMonitor through SqlServerConnectionFactory.OpenForDatabaseAsync ->
// OptionalDatabaseGuard, which answers OptionalDatabaseUnavailableException when the database is absent, as the pmh.*
// panels always did (their own defaultDatabase PerformanceMonitor).
//
// WHY. Until this lane eighteen panels (pm 6, memory analysis 4, pevents 4, pquery 4) carried defaultDatabase master and
// reached PerformanceMonitor ONLY through DynamicDashboard.razor's load override (CurrentServer.Database =
// Dashboard.DefaultDatabase), which runs only when MayExecuteActions, i.e. for a user with run_scripts. A user without
// run_scripts on a server WITH PerformanceMonitor got "Invalid object name 'collect.latch_stats'" on all eighteen
// same error for each. DashboardPresenceGateTests models the override as always applying, so it could not see this.
//
// WHAT THIS CENSUS READS: STRUCTURE. Each body is parsed by TSql160Parser (AlertQueryCensusSource.Parse, the shared parse)
// and walked as a syntax tree. A body reads PerformanceMonitor when it holds a SchemaObjectName (a table, view,
// table-valued function or procedure reference) or a scalar function call whose schema is collect or report and which
// names NO database. Each parseable string literal (dynamic SQL) is walked the same way, to depth 2. A parse error is a
// FAILURE naming the panel, never a skip, and the shipped config must yield the eighteen panels this lane changed and the
// pmh.* panels by id, so the census cannot pass empty.
//
// WHAT IS NOT SEEN, stated. A three-part name (PerformanceMonitor.collect.x, or distribution.dbo.* in the four
// replication panels) opens from wherever the panel runs and is out of scope here: the replication panels are behind their
// dashboard's own gate (critic C10; not tracked by this census). An object name built by string concatenation inside
// dynamic SQL is invisible to any parse. Config/dashboard-config.superseded.json holds old bodies on purpose (the re-base
// source); its entries for the eighteen are the CONTROL below, which proves the census catches the bodies this lane replaced.

using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.SqlServer.TransactSql.ScriptDom;
using SQLTriage.Data;
using SQLTriage.Data.Models;
using Xunit;
using Xunit.Abstractions;

namespace SQLTriage.Tests
{
    public sealed class PerformanceMonitorPanelDatabaseCensusTests
    {
        private readonly ITestOutputHelper _out;
        public PerformanceMonitorPanelDatabaseCensusTests(ITestOutputHelper output) => _out = output;

        internal const string ShippedConfig = "Config/dashboard-config.json";
        internal const string GeneratorConfig = "DefaultConfigGenerator.Generate()";
        internal const string PerformanceMonitor = "PerformanceMonitor";

        /// <summary>The eighteen panels this lane moved to defaultDatabase PerformanceMonitor (critic extract, probe/pm18.txt).</summary>
        internal static readonly string[] ChangedPanels =
        {
            "pm.latches", "pm.spinlocks", "pm.memory_grants", "pm.plan_cache", "pm.tempdb_usage", "pm.config_changes",
            "pmemory.memory_stats", "pmemory.memory_clerks", "pmemory.memory_grants", "pmemory.plan_cache",
            "pevents.default_trace", "pevents.system_health", "pevents.severe_errors", "pevents.config_changes",
            "pquery.expensive_queries", "pquery.query_stats", "pquery.blocking_events", "pquery.execution_trends",
        };

        /// <summary>The pmh.* panels that were already right; a floor, so a census that lost them is seen.</summary>
        internal static readonly string[] AlreadyGated = { "pmh.critical_issues", "pmh.blocking_chains" };

        internal static readonly string[] Schemas = { "collect", "report" };

        internal sealed record Body(string Config, string DashboardId, string PanelId, string Field, string Sql, string Resolved);

        internal static List<Body> Bodies(DashboardConfigRoot root, string config)
        {
            var list = new List<Body>();
            foreach (var d in root.Dashboards ?? new List<DashboardDefinition>())
                foreach (var p in d.AllPanels())
                {
                    if (p is null) continue;
                    var resolved = DashboardDatabaseResolver.Resolve(p.RequiresDatabase, p.GetEffectiveDefaultDatabase(d.DefaultDatabase), null);
                    if (!string.IsNullOrWhiteSpace(p.Query?.SqlServer)) list.Add(new Body(config, d.Id, p.Id, "sqlServer", p.Query!.SqlServer, resolved));
                    if (!string.IsNullOrWhiteSpace(p.Query?.SqlServerLegacy)) list.Add(new Body(config, d.Id, p.Id, "sqlServerLegacy", p.Query!.SqlServerLegacy!, resolved));
                }
            return list;
        }

        private sealed class PerfMonObjectCollector : TSqlFragmentVisitor
        {
            public readonly List<string> Names = new();

            private static bool IsPerfMonSchema(string? schema) =>
                schema != null && Schemas.Any(s => string.Equals(s, schema, StringComparison.OrdinalIgnoreCase));

            public override void ExplicitVisit(SchemaObjectName node)
            {
                if (node.DatabaseIdentifier == null && IsPerfMonSchema(node.SchemaIdentifier?.Value) && node.BaseIdentifier != null)
                    Names.Add(node.SchemaIdentifier!.Value + "." + node.BaseIdentifier.Value);
                base.ExplicitVisit(node);
            }

            public override void ExplicitVisit(FunctionCall node)
            {
                // collect.fn(...) as a scalar call: ScriptDom puts the schema in a one-part call target, not a SchemaObjectName.
                if (node.CallTarget is MultiPartIdentifierCallTarget t && t.MultiPartIdentifier?.Identifiers.Count == 1
                    && IsPerfMonSchema(t.MultiPartIdentifier.Identifiers[0].Value))
                    Names.Add(t.MultiPartIdentifier.Identifiers[0].Value + "." + node.FunctionName.Value);
                base.ExplicitVisit(node);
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

        private static void WalkScript(TSqlScript script, List<string> names, int depth)
        {
            var c = new PerfMonObjectCollector();
            script.Accept(c);
            names.AddRange(c.Names);
            if (depth >= 2) return;
            var lits = new StringLiteralCollector();
            script.Accept(lits);
            foreach (var text in lits.Values)
            {
                var inner = AlertQueryCensusSource.Parse(text, out var errors);
                if (inner != null && errors.Count == 0 && inner.Batches.Count > 0) WalkScript(inner, names, depth + 1);
            }
        }

        /// <summary>Every rule broken by one body; empty when it names no collect./report. object or resolves to
        /// PerformanceMonitor. Pure.</summary>
        internal static List<string> Violations(Body b, out List<string> objects)
        {
            var where = $"{b.Config} {b.DashboardId}/{b.PanelId} ({b.Field})";
            objects = new List<string>();
            var script = AlertQueryCensusSource.Parse(b.Sql, out var errors);
            if (script == null || errors.Count > 0)
                return new List<string> { $"{where}: does not parse: {AlertQueryCensusSource.DescribeParseErrors(errors)}" };
            WalkScript(script, objects, 0);
            if (objects.Count == 0 || string.Equals(b.Resolved, PerformanceMonitor, StringComparison.OrdinalIgnoreCase))
                return new List<string>();
            return new List<string>
            {
                $"{where}: reads {string.Join(", ", objects.Distinct(StringComparer.OrdinalIgnoreCase))} but resolves to "
                + $"'{b.Resolved}' without the load override. Give the panel \"defaultDatabase\": \"PerformanceMonitor\" (as the "
                + "pmh.* panels have), so it opens PerformanceMonitor through OptionalDatabaseGuard for every user, and register "
                + "its pre-fix body in Config/dashboard-config.superseded.json."
            };
        }

        private List<Body> Census(List<Body> bodies, string config)
        {
            var v = new List<string>();
            var readers = new List<Body>();
            foreach (var b in bodies)
            {
                var found = Violations(b, out var objects);
                if (objects.Count > 0 || found.Count > 0)
                    _out.WriteLine($"{(found.Count == 0 ? "OK " : "BAD")} {b.DashboardId}/{b.PanelId} {b.Field} resolves {b.Resolved}; reads {string.Join(", ", objects.Distinct(StringComparer.OrdinalIgnoreCase))}");
                if (objects.Count > 0) readers.Add(b);
                v.AddRange(found);
            }
            _out.WriteLine($"{config}: {bodies.Count} bodies walked, {readers.Count} read a collect./report. object, {v.Count} violation(s)");
            Assert.True(v.Count == 0, string.Join(Environment.NewLine, v));
            return readers;
        }

        [Fact]
        public void Every_panel_that_reads_a_collect_or_report_object_opens_PerformanceMonitor_without_the_load_override()
        {
            var bodies = Bodies(OwnQueryCostCensusTests.LoadShippedDashboards(), ShippedConfig);
            // TimeSeriesPanelShapeCensusTests.ShippedFloor counts the TimeSeries bodies alone, so it is a floor for all bodies.
            Assert.True(bodies.Count >= TimeSeriesPanelShapeCensusTests.ShippedFloor,
                $"{ShippedConfig}: the census walked {bodies.Count} bodies, under the floor of {TimeSeriesPanelShapeCensusTests.ShippedFloor}: the walk is reading nothing");
            var readers = Census(bodies, ShippedConfig);
            foreach (var id in ChangedPanels.Concat(AlreadyGated))
                Assert.True(readers.Any(b => b.PanelId == id), $"{id}: not seen reading a collect./report. object in {ShippedConfig}; the census lost it (renamed? moved?)");
        }

        [Fact]
        public void Every_panel_that_reads_a_collect_or_report_object_in_the_default_generator_opens_PerformanceMonitor() =>
            Census(Bodies(DefaultConfigGenerator.Generate(), GeneratorConfig), GeneratorConfig);

        // ── Controls: the census names what it says, and passes what it should ──

        private static Body Specimen(string sql, string resolved) => new("specimen", "-", "specimen", "sqlServer", sql, resolved);

        private static List<string> V(string sql, string resolved) => Violations(Specimen(sql, resolved), out _);

        [Fact]
        public void Control_the_bodies_this_lane_replaced_are_caught()
        {
            // The LAST registered superseded entry of each of the eighteen is the body this lane replaced (defaultDatabase
            // master). Read through the app's model and resolved by the product, it must be named.
            var entries = JsonNode.Parse(ShippedConfigBodyHistoryCensusTests.SupersededPanelsJson())!["supersededPanels"]!.AsArray();
            var shipped = OwnQueryCostCensusTests.LoadShippedDashboards().Dashboards;
            foreach (var id in ChangedPanels)
            {
                var last = entries.Last(e => (string?)e!["panelId"] == id)!;
                var did = (string)last["dashboardId"]!;
                var panel = JsonSerializer.Deserialize<PanelDefinition>(last["panel"]!.ToJsonString(), DashboardConfigService.SerializerOptions)!;
                var dashboard = shipped.Single(d => d.Id == did);
                var specimen = new DashboardDefinition { Id = did, DefaultDatabase = dashboard.DefaultDatabase, RequiresDatabase = dashboard.RequiresDatabase, Panels = new() { panel } };
                var b = Bodies(new DashboardConfigRoot { Dashboards = new() { specimen } }, "superseded").Single(x => x.Field == "sqlServer");
                var v = Violations(b, out var objects);
                _out.WriteLine($"{did}/{id}: superseded body resolves {b.Resolved}; reads {objects.Count} object(s); {v.Count} violation(s)");
                Assert.True(objects.Count > 0, $"{id}: its replaced body reads no collect./report. object, so it controls nothing");
                Assert.Equal("master", b.Resolved);
                Assert.Contains(v, m => m.Contains("resolves to 'master'", StringComparison.Ordinal));
            }
        }

        [Fact]
        public void Control_each_way_of_naming_a_PerformanceMonitor_object_is_seen()
        {
            Assert.NotEmpty(V("SELECT TOP 10 * FROM collect.latch_stats ORDER BY collection_time DESC", "master"));
            Assert.NotEmpty(V("SELECT s.x FROM [report].[expensive_queries_today] AS s", "master"));
            Assert.NotEmpty(V("SELECT a.x FROM sys.databases AS d JOIN collect.query_stats AS a ON a.database_id = d.database_id", "master"));
            Assert.NotEmpty(V("SELECT * FROM report.some_function(1)", "master"));
            Assert.NotEmpty(V("SELECT collect.some_scalar(1) AS v", "master"));
            Assert.NotEmpty(V("EXEC report.some_procedure", "master"));
            Assert.NotEmpty(V("WITH c AS (SELECT x FROM collect.memory_stats) SELECT x FROM c", "master"));
            Assert.NotEmpty(V("DECLARE @s nvarchar(max) = N'SELECT x FROM collect.query_stats'; EXEC sys.sp_executesql @s", "master"));
            // The same bodies resolving to PerformanceMonitor pass.
            Assert.Empty(V("SELECT TOP 10 * FROM collect.latch_stats ORDER BY collection_time DESC", "PerformanceMonitor"));
            Assert.Empty(V("SELECT * FROM report.some_function(1)", "performancemonitor"));
        }

        [Fact]
        public void Control_three_part_names_other_schemas_and_lookalike_text_are_not_readers()
        {
            Assert.True(Violations(Specimen("SELECT x FROM PerformanceMonitor.collect.latch_stats", "master"), out var o1).Count == 0 && o1.Count == 0);
            Assert.True(Violations(Specimen("SELECT x FROM distribution.dbo.MSpublications", "master"), out var o2).Count == 0 && o2.Count == 0);
            Assert.True(Violations(Specimen("SELECT collect.x FROM dbo.collect AS collect", "master"), out var o3).Count == 0 && o3.Count == 0);
            Assert.True(Violations(Specimen("-- reads collect.latch_stats\nSELECT report_time FROM dbo.report_log /* report.x */", "master"), out var o4).Count == 0 && o4.Count == 0);
            Assert.True(Violations(Specimen("SELECT name FROM sys.databases", "master"), out var o5).Count == 0 && o5.Count == 0);
        }

        [Fact]
        public void Control_a_parse_error_fails_naming_the_panel()
        {
            Assert.Contains(V("SELECT x FROM collect.latch_stats WHERE", "PerformanceMonitor"),
                m => m.Contains("specimen -/specimen (sqlServer)", StringComparison.Ordinal) && m.Contains("does not parse", StringComparison.Ordinal));
        }
    }
}
