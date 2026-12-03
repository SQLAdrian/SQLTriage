/* In the name of God, the Merciful, the Compassionate */

// ── Every TimeSeries panel returns the LONG shape: Time, Series, Value (lane bundle-xe-ring-buffer-panels, I-1) ──
//
// INVARIANT. Every TimeSeries panel body (query.sqlServer and every non-empty query.sqlServerLegacy of every panel whose
// panelType, as deserialised, is TimeSeries; through DashboardDefinition.AllPanels(), so panels on tabs count) in BOTH
// configs the loader serves, Config/dashboard-config.json and DefaultConfigGenerator.Generate() (the fallback
// DashboardConfigService serves when the file is absent), returns a client result set whose outermost SELECT NAMES the
// columns Time, Series and Value (case-insensitive), and has NO unnamed outer column.
//
// WHY. The rows of a TimeSeries panel are read in exactly two places, DynamicDashboard.MapTimeSeriesPoint (the page) and
// MetricHistoryCollectorService.MapPoint (retained history), and both now call the ONE mapper
// TimeSeriesValueMapper.MapPoint, which reads the three columns by NAME. corr.cpu_pct shipped from this lane at 576924c3
// WIDE (Time, "SQL CPU %", "Other CPU %"): every load threw, logged "[Panel:corr.cpu_pct] Panel loading failed: Series"
// under the phase-B load run. An UNNAMED outer column is a column the mapper can never read: in
// instance.file_stats_throughput it is the "top 5 + Other" bucketing CASE, so the chart shows the raw series instead.
//
// WHAT THIS CENSUS READS: STRUCTURE. Each body is parsed by TSql160Parser (AlertQueryCensusSource.Parse, the shared parse)
// and walked as a syntax tree; the outermost QuerySpecification of each client-visible SELECT statement is found through
// UNION and parentheses by AlertQueryResultSetCensusTests.FirstSpecification (CTEs are allowed: the WITH clause hangs off
// the statement, not the query). Client-visible = AlertQueryResultSetCensusTests.IsClientVisible (not SELECT ... INTO, not a
// pure variable assignment), and a cursor's SELECT is not walked. A parse error is a FAILURE naming the panel, never a
// skip, and each config must yield at least its floor of bodies, so the census cannot pass with nothing in it.
// A column's name is its alias, or the last part of a bare column reference; anything else is unnamed. SELECT * fails
// (its names are not in the text).
//
// WHAT IS NOT SEEN, stated. The column TYPES are not checked: a datetimeoffset Time would map to DateTime.MinValue
// (MapPoint reads `as DateTime?`), silently (brief v2 C12; no shipped body does it). Extra NAMED outer columns are allowed
// (the mapper ignores them). Result sets made inside dynamic SQL are not seen. Out of scope by design:
// Config/dashboard-config.superseded.json (old bodies on purpose, the re-base source) and the Tests/**/Fixtures copies.
//
// ONE PINNED EXEMPTION (orchestrator ruling C10, brief v2): instance.file_stats_throughput in Config/dashboard-config.json
// keeps its unnamed CASE column until queue item timeseries-unnamed-series-bucketing fixes it with its own live proof on a
// sqlwatch repository. The_unnamed_column_exemption_is_still_needed fails the day it is not, so the exemption cannot
// outlive its reason.
//
// The live half: TimeSeriesCpuPctLiveMapperTests runs the shipped corr.cpu_pct body through the shared mapper.

using System;
using System.Collections.Generic;
using System.Linq;
using Microsoft.SqlServer.TransactSql.ScriptDom;
using SQLTriage.Data;
using SQLTriage.Data.Models;
using Xunit;
using Xunit.Abstractions;

namespace SQLTriage.Tests
{
    public sealed class TimeSeriesPanelShapeCensusTests
    {
        private readonly ITestOutputHelper _out;
        public TimeSeriesPanelShapeCensusTests(ITestOutputHelper output) => _out = output;

        internal const string ShippedConfig = "Config/dashboard-config.json";
        internal const string GeneratorConfig = "DefaultConfigGenerator.Generate()";

        /// <summary>Floors measured at 76a63de8 + this lane (critic C9): 35 bodies in the file (32 flat, 3 on tabs), 21 in the
        /// generator. A floor, not a pin: a new TimeSeries panel raises the count and stays green.</summary>
        internal const int ShippedFloor = 35;
        internal const int GeneratorFloor = 21;

        internal static readonly string[] RequiredColumns = { "Time", "Series", "Value" };

        /// <summary>(config, panel id) -> why its unnamed outer column is allowed for now. Ruling C10.</summary>
        internal static readonly IReadOnlyDictionary<(string Config, string PanelId), string> UnnamedColumnExemptions =
            new Dictionary<(string, string), string>
            {
                [(ShippedConfig, "instance.file_stats_throughput")] =
                    "its unnamed CASE column is the 'top 5 + Other' bucketing, which the mapper never reads; the fix needs its own "
                    + "live proof on a sqlwatch repository (queue item timeseries-unnamed-series-bucketing, ruling C10)",
            };

        internal sealed record Body(string Config, string DashboardId, string PanelId, string Field, string Sql);

        /// <summary>One client-visible SELECT's outer columns; a null name is an unnamed column, "*" a star.</summary>
        internal sealed record ResultSet(List<string?> Columns);

        internal sealed record Shape(IList<ParseError> Errors, List<ResultSet> ResultSets, string? Unreadable);

        internal static List<Body> Bodies(DashboardConfigRoot root, string config)
        {
            var list = new List<Body>();
            foreach (var d in root.Dashboards ?? new List<DashboardDefinition>())
                foreach (var p in d.AllPanels())
                {
                    if (p is null || !string.Equals(p.PanelType, "TimeSeries", StringComparison.OrdinalIgnoreCase)) continue;
                    if (!string.IsNullOrWhiteSpace(p.Query?.SqlServer)) list.Add(new Body(config, d.Id, p.Id, "sqlServer", p.Query!.SqlServer));
                    if (!string.IsNullOrWhiteSpace(p.Query?.SqlServerLegacy)) list.Add(new Body(config, d.Id, p.Id, "sqlServerLegacy", p.Query!.SqlServerLegacy!));
                }
            return list;
        }

        internal static List<Body> ShippedBodies() => Bodies(OwnQueryCostCensusTests.LoadShippedDashboards(), ShippedConfig);

        internal static List<Body> GeneratorBodies() => Bodies(DefaultConfigGenerator.Generate(), GeneratorConfig);

        private sealed class SelectCollector : TSqlFragmentVisitor
        {
            public readonly List<SelectStatement> Selects = new();
            public override void ExplicitVisit(SelectStatement node)
            {
                if (AlertQueryResultSetCensusTests.IsClientVisible(node)) Selects.Add(node);
                base.ExplicitVisit(node);
            }
            // A cursor's SELECT returns nothing to the client.
            public override void ExplicitVisit(DeclareCursorStatement node) { }
        }

        private static string? ColumnName(SelectElement e) => e switch
        {
            SelectScalarExpression { ColumnName: not null } s => s.ColumnName.Value,
            SelectScalarExpression { Expression: ColumnReferenceExpression c } when c.MultiPartIdentifier != null
                => c.MultiPartIdentifier.Identifiers.Last().Value,
            SelectStarExpression => "*",
            _ => null
        };

        internal static Shape ShapeOf(string sql)
        {
            var script = AlertQueryCensusSource.Parse(sql, out var errors);
            var sets = new List<ResultSet>();
            if (script == null || errors.Count > 0) return new Shape(errors, sets, null);
            var v = new SelectCollector();
            script.Accept(v);
            foreach (var s in v.Selects)
            {
                var spec = AlertQueryResultSetCensusTests.FirstSpecification(s.QueryExpression);
                if (spec == null) return new Shape(errors, sets, s.QueryExpression?.GetType().Name ?? "(no query)");
                sets.Add(new ResultSet(spec.SelectElements.Select(ColumnName).ToList()));
            }
            return new Shape(errors, sets, null);
        }

        /// <summary>Every rule broken by one body. <paramref name="unnamedAllowed"/> is the C10 exemption.</summary>
        internal static List<string> Violations(Body b, bool unnamedAllowed)
        {
            var where = $"{b.Config} {b.DashboardId}/{b.PanelId} ({b.Field})";
            var shape = ShapeOf(b.Sql);
            var v = new List<string>();
            if (shape.Errors.Count > 0) { v.Add($"{where}: does not parse: {AlertQueryCensusSource.DescribeParseErrors(shape.Errors)}"); return v; }
            if (shape.Unreadable != null) { v.Add($"{where}: a client SELECT whose outer query is a {shape.Unreadable}, not readable"); return v; }
            if (shape.ResultSets.Count == 0) { v.Add($"{where}: returns no client result set"); return v; }
            foreach (var rs in shape.ResultSets)
            {
                var shown = string.Join(", ", rs.Columns.Select(c => c ?? "(unnamed)"));
                if (rs.Columns.Contains("*")) v.Add($"{where}: SELECT * (its column names are not in the text): [{shown}]");
                foreach (var need in RequiredColumns)
                    if (!rs.Columns.Any(c => string.Equals(c, need, StringComparison.OrdinalIgnoreCase)))
                        v.Add($"{where}: no outer column named {need}; TimeSeriesValueMapper.MapPoint reads Time, Series and Value by name: [{shown}]");
                if (!unnamedAllowed && rs.Columns.Any(c => c is null))
                    v.Add($"{where}: an UNNAMED outer column, which the mapper can never read: [{shown}]");
            }
            return v;
        }

        private void Census(List<Body> bodies, string config, int floor)
        {
            var v = new List<string>();
            foreach (var b in bodies)
            {
                var exempt = UnnamedColumnExemptions.ContainsKey((b.Config, b.PanelId));
                var found = Violations(b, exempt);
                _out.WriteLine($"{(found.Count == 0 ? "OK " : "BAD")} {b.DashboardId}/{b.PanelId} {b.Field}{(exempt ? " (C10 exemption: unnamed columns allowed)" : "")}");
                v.AddRange(found);
            }
            _out.WriteLine($"{config}: {bodies.Count} TimeSeries bodies (floor {floor}), {v.Count} violation(s)");
            Assert.True(bodies.Count >= floor, $"{config}: the census found {bodies.Count} TimeSeries bodies, under its floor of {floor}: the walk is reading nothing");
            Assert.True(v.Count == 0, string.Join(Environment.NewLine, v));
        }

        [Fact]
        public void Every_timeseries_body_in_the_shipped_config_returns_time_series_value() =>
            Census(ShippedBodies(), ShippedConfig, ShippedFloor);

        [Fact]
        public void Every_timeseries_body_in_the_default_generator_returns_time_series_value() =>
            Census(GeneratorBodies(), GeneratorConfig, GeneratorFloor);

        [Fact]
        public void The_unnamed_column_exemption_is_still_needed()
        {
            var all = ShippedBodies().Concat(GeneratorBodies()).ToList();
            foreach (var ((config, id), reason) in UnnamedColumnExemptions)
            {
                var bodies = all.Where(b => b.Config == config && b.PanelId == id).ToList();
                Assert.True(bodies.Count > 0, $"{config} {id}: exempted, but no such TimeSeries panel exists: delete the exemption");
                Assert.True(bodies.Any(b => Violations(b, unnamedAllowed: false).Any(m => m.Contains("UNNAMED", StringComparison.Ordinal))),
                    $"{config} {id}: exempted ({reason}), but it no longer has an unnamed outer column: delete the exemption");
                Assert.True(bodies.All(b => Violations(b, unnamedAllowed: true).Count == 0),
                    $"{config} {id}: the exemption covers unnamed columns only, and this body breaks another rule");
            }
        }

        // ── Controls: each rule catches what it says, and the long shapes the product ships pass ──

        private static Body Specimen(string sql) => new("specimen", "-", "specimen", "sqlServer", sql);

        [Fact]
        public void Control_the_576924c3_wide_cpu_body_is_caught()
        {
            const string wide = "SELECT record_time AS [Time], sql_cpu_utilization AS [SQL CPU %], 100 - system_idle - sql_cpu_utilization AS [Other CPU %] "
                + "FROM (SELECT TOP (60) GETDATE() AS record_time, 1 AS sql_cpu_utilization, 90 AS system_idle FROM sys.dm_os_ring_buffers rb ORDER BY rb.timestamp DESC) x ORDER BY record_time ASC";
            var v = Violations(Specimen(wide), unnamedAllowed: false);
            Assert.Contains(v, m => m.Contains("no outer column named Series", StringComparison.Ordinal));
            Assert.Contains(v, m => m.Contains("no outer column named Value", StringComparison.Ordinal));
        }

        [Fact]
        public void Control_an_unnamed_outer_column_is_caught_unless_exempted()
        {
            const string sql = "SELECT [Time], [Series], CASE WHEN r > 5 THEN 'Other' ELSE [Series] END, [Value] FROM (SELECT GETDATE() AS [Time], N's' AS [Series], 1 AS [Value], 1 AS r) t";
            Assert.Contains(Violations(Specimen(sql), unnamedAllowed: false), m => m.Contains("UNNAMED", StringComparison.Ordinal));
            Assert.Empty(Violations(Specimen(sql), unnamedAllowed: true));
        }

        [Fact]
        public void Control_star_parse_error_and_no_result_set_fail()
        {
            Assert.Contains(Violations(Specimen("SELECT * FROM (SELECT GETDATE() AS [Time], N's' AS [Series], 1 AS [Value]) t"), false), m => m.Contains("SELECT *", StringComparison.Ordinal));
            Assert.Contains(Violations(Specimen("SELECT [Time], FROM"), false), m => m.Contains("does not parse", StringComparison.Ordinal));
            Assert.Contains(Violations(Specimen("DECLARE @x int = 1; SELECT @x = 2;"), false), m => m.Contains("no client result set", StringComparison.Ordinal));
        }

        [Fact]
        public void Control_long_shapes_through_a_cte_a_union_and_bare_column_names_pass()
        {
            Assert.Empty(Violations(Specimen("WITH c AS (SELECT GETDATE() AS t, N's' AS s, 1 AS v) SELECT t AS [Time], s AS [Series], v AS [Value] FROM c"), false));
            Assert.Empty(Violations(Specimen("(SELECT GETDATE() AS [Time], N'a' AS [Series], 1 AS [Value]) UNION ALL SELECT GETDATE(), N'b', 2"), false));
            Assert.Empty(Violations(Specimen("SET TRANSACTION ISOLATION LEVEL READ UNCOMMITTED; SELECT x.Time, x.Series, x.Value FROM (SELECT GETDATE() AS Time, N'a' AS Series, 1 AS Value) x"), false));
        }

        [Fact]
        public void Control_the_shipped_cpu_pct_body_is_long_shape()
        {
            var cpu = Assert.Single(ShippedBodies(), b => b.PanelId == "corr.cpu_pct");
            var shape = ShapeOf(cpu.Sql);
            var rs = Assert.Single(shape.ResultSets);
            Assert.Equal(new[] { "Time", "Series", "Value" }, rs.Columns);
        }
    }
}
