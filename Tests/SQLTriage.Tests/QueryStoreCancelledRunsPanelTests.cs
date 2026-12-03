/* In the name of God, the Merciful, the Compassionate */

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json.Nodes;
using Microsoft.SqlServer.TransactSql.ScriptDom;
using SQLTriage.Data;
using Xunit;

namespace SQLTriage.Tests
{
    /// <summary>
    /// The Query Store "Completed vs Cancelled Runs" panel (<c>querystore/qs.cancelled_runs</c>, lane hint-override
    /// stage 1, A1). Query Store splits runtime stats by <c>execution_type_desc</c> (Regular, Aborted, Exception); a
    /// query whose app cancels it while it waits looks slow on Top Duration, which averages every run type equally.
    ///
    /// <para>Every assertion reads STRUCTURE: the panel set through the embedded catalogue's JSON, the SQL through the
    /// ScriptDom syntax tree (TSql160Parser). Nothing here matches characters in the SQL text.</para>
    ///
    /// <para><b>H4 (version gate).</b> <c>sys.query_store_wait_stats</c> exists from SQL Server 2017 only, and a
    /// static reference to it fails the WHOLE batch on 2016. No panel has a per-version field, and the legacy query
    /// slot serves every major below 15, which includes 2017. So the static batch must never name the view; the wait
    /// split runs as dynamic SQL behind an <c>OBJECT_ID</c> test.</para>
    /// </summary>
    public class QueryStoreCancelledRunsPanelTests
    {
        internal const string DashboardId = "querystore";
        internal const string TabId = "top-queries";
        internal const string PanelId = "qs.cancelled_runs";
        private const string WaitStatsView = "query_store_wait_stats";

        private static JsonObject Dashboard()
        {
            var json = DashboardConfigMigrator.ReadShippedDefaults()
                ?? throw new InvalidOperationException("the shipped dashboard catalogue is not embedded");
            return JsonNode.Parse(json)!.AsObject()["dashboards"]!.AsArray()
                .Select(d => d!.AsObject())
                .Single(d => d["id"]?.GetValue<string>() == DashboardId);
        }

        private static JsonObject Panel()
        {
            var tab = Dashboard()["tabs"]!.AsArray().Select(t => t!.AsObject())
                .Single(t => t["id"]?.GetValue<string>() == TabId);
            return tab["panels"]!.AsArray().Select(p => p!.AsObject())
                .Single(p => p["id"]?.GetValue<string>() == PanelId);
        }

        private static TSqlFragment Parse(string sql)
        {
            var tree = new TSql160Parser(initialQuotedIdentifiers: true).Parse(new StringReader(sql), out var errors);
            Assert.True(errors.Count == 0, "the SQL must parse: " + string.Join("; ", errors.Select(e => $"line {e.Line}: {e.Message}")));
            return tree;
        }

        private static TSqlFragment PanelTree() => Parse(Panel()["query"]!["sqlServer"]!.GetValue<string>());

        private sealed class Collector<T> : TSqlFragmentVisitor where T : TSqlFragment
        {
            public readonly List<T> Found = new();
            public override void Visit(TSqlFragment node)
            {
                if (node is T t) Found.Add(t);
                base.Visit(node);
            }
        }

        private static List<T> All<T>(TSqlFragment tree) where T : TSqlFragment
        {
            var c = new Collector<T>();
            tree.Accept(c);
            return c.Found;
        }

        [Fact]
        public void The_panel_ships_on_the_top_queries_tab_with_no_execute_path()
        {
            var panel = Panel();
            Assert.Equal("DataGrid", panel["panelType"]?.GetValue<string>());
            // An actionColumn adds an Execute button over ExecuteNonQuery; this panel only reads.
            Assert.Null(panel["actionColumn"]);
            Assert.True(panel["enabled"]?.GetValue<bool>());
        }

        [Fact]
        public void The_static_batch_never_names_query_store_wait_stats_and_the_split_is_gated_on_OBJECT_ID()
        {
            var tree = PanelTree();

            var staticRefs = All<NamedTableReference>(tree)
                .Where(n => string.Equals(n.SchemaObject.BaseIdentifier.Value, WaitStatsView, StringComparison.OrdinalIgnoreCase))
                .ToList();
            Assert.True(staticRefs.Count == 0,
                $"the static batch names sys.{WaitStatsView} {staticRefs.Count} time(s); on SQL Server 2016 that fails the whole panel");

            var gate = All<FunctionCall>(tree).Where(f =>
                    string.Equals(f.FunctionName.Value, "OBJECT_ID", StringComparison.OrdinalIgnoreCase)
                    && f.Parameters.Count >= 1
                    && f.Parameters[0] is StringLiteral s
                    && string.Equals(s.Value, "sys." + WaitStatsView, StringComparison.OrdinalIgnoreCase))
                .ToList();
            Assert.Single(gate);

            // The dynamic statement (INSERT ... EXEC, so an ExecuteSpecification inside an InsertStatement) runs only
            // inside an IF, and its text is the one place the view is named.
            var ifs = All<IfStatement>(tree);
            var dynamicExecs = ifs.SelectMany(i => All<ExecuteSpecification>(i.ThenStatement)).ToList();
            Assert.Single(dynamicExecs);
            var allExecs = All<ExecuteSpecification>(tree);
            Assert.Single(allExecs);

            var entity = (ExecutableProcedureReference)dynamicExecs[0].ExecutableEntity;
            Assert.Equal("sp_executesql", entity.ProcedureReference.ProcedureReference.Name.BaseIdentifier.Value);
            var dynamicText = Assert.IsType<StringLiteral>(entity.Parameters[0].ParameterValue).Value;
            var dynamicTree = Parse(dynamicText);
            Assert.Contains(All<NamedTableReference>(dynamicTree),
                n => string.Equals(n.SchemaObject.BaseIdentifier.Value, WaitStatsView, StringComparison.OrdinalIgnoreCase));

            // The dynamic split reads the ABORTED runs' waits only.
            Assert.Contains(All<BooleanComparisonExpression>(dynamicTree), b =>
                b.FirstExpression is ColumnReferenceExpression c
                && c.MultiPartIdentifier.Identifiers.Last().Value == "execution_type_desc"
                && b.SecondExpression is StringLiteral lit && lit.Value == "Aborted");
        }

        [Fact]
        public void The_columns_name_the_outcome_the_weighting_and_the_unit()
        {
            var tree = PanelTree();
            var outer = All<SelectStatement>(tree).Single(s => s.WithCtesAndXmlNamespaces != null);
            var spec = (QuerySpecification)outer.QueryExpression;
            var names = spec.SelectElements.OfType<SelectScalarExpression>().Select(e => e.ColumnName?.Value).ToList();

            Assert.Equal(new[]
            {
                "Query ID",
                "Query (truncated)",
                "Completed runs",
                "Completed avg (ms, weighted by runs)",
                "Cancelled runs",
                "Cancelled avg (ms, weighted by runs)",
                "Failed runs",
                "Cancelled share of total duration (%)",
                "Main wait of cancelled runs",
            }, names);
        }

        [Fact]
        public void The_cancelled_share_denominator_counts_every_run_type()
        {
            // M3: execution_type_desc has THREE values (Regular, Aborted, Exception). The share's denominator is the
            // unfiltered sum, so a failed run counts toward the total and cannot inflate the cancelled share.
            var tree = PanelTree();
            var cte = All<CommonTableExpression>(tree).Single();
            var cteSpec = (QuerySpecification)cte.QueryExpression;
            var allUs = cteSpec.SelectElements.OfType<SelectScalarExpression>().Single(e => e.ColumnName?.Value == "all_us");
            var sum = Assert.IsType<FunctionCall>(allUs.Expression);
            Assert.Equal("SUM", sum.FunctionName.Value, ignoreCase: true);
            Assert.Empty(All<SearchedCaseExpression>(sum));

            // And every per-outcome column filters on exactly one of the three values.
            var filtered = cteSpec.SelectElements.OfType<SelectScalarExpression>()
                .Where(e => e.ColumnName?.Value != "all_us" && e.ColumnName?.Value != "query_id")
                .SelectMany(e => All<BooleanComparisonExpression>(e.Expression))
                .Select(b => (b.SecondExpression as StringLiteral)?.Value)
                .ToHashSet(StringComparer.Ordinal);
            Assert.Equal(new HashSet<string?> { "Regular", "Aborted", "Exception" }, filtered);
        }

        private static bool HasPanel(string configJson) =>
            JsonNode.Parse(configJson)!.AsObject()["dashboards"]!.AsArray()
                .Select(d => d!.AsObject())
                .Where(d => d["id"]?.GetValue<string>() == DashboardId)
                .SelectMany(d => d["tabs"]?.AsArray() ?? new JsonArray())
                .SelectMany(t => t!["panels"]?.AsArray() ?? new JsonArray())
                .Any(p => p!["id"]?.GetValue<string>() == PanelId);

        /// <summary>
        /// FX2 (the CHANGELOG's claim of who sees the table). An upgraded install is the shipped catalogue without
        /// this panel. The migrator's automatic pass re-bases superseded panels and adds none, so the panel stays
        /// absent; Settings > Restore a Dashboard > Query Store replaces the whole dashboard with the shipped one, so
        /// it comes back. Both halves run the real code paths the app calls.
        /// </summary>
        [Fact]
        public void FX2_an_upgraded_install_gets_the_panel_only_from_a_restore_of_the_query_store_dashboard()
        {
            var shipped = DashboardConfigMigrator.ReadShippedDefaults()
                ?? throw new InvalidOperationException("the shipped dashboard catalogue is not embedded");
            Assert.True(HasPanel(shipped));

            var root = JsonNode.Parse(shipped)!.AsObject();
            var panels = root["dashboards"]!.AsArray().Select(d => d!.AsObject())
                .Single(d => d["id"]?.GetValue<string>() == DashboardId)["tabs"]!.AsArray().Select(t => t!.AsObject())
                .Single(t => t["id"]?.GetValue<string>() == TabId)["panels"]!.AsArray();
            panels.Remove(panels.Single(p => p!["id"]?.GetValue<string>() == PanelId));
            var upgraded = root.ToJsonString();
            Assert.False(HasPanel(upgraded));

            var superseded = DashboardConfigMigrator.ReadSupersededBodies()
                ?? throw new InvalidOperationException("the superseded bodies are not embedded");
            var afterMigrator = DashboardConfigMigrator.TryRepairSupersededPanels(upgraded, shipped, superseded, out var repaired, out _)
                ? repaired! : upgraded;   // false = nothing matched, and the caller writes nothing
            Assert.False(HasPanel(afterMigrator), "the migrator added the panel to an upgraded install");

            var ok = DashboardFactoryReset.TryResetDashboard(afterMigrator, shipped, DashboardId,
                out var restored, out var outcome, out _, out _);
            Assert.True(ok);
            Assert.Equal(DashboardFactoryReset.ResetOutcome.Restored, outcome);
            Assert.True(HasPanel(restored!), "the restore of the Query Store dashboard did not bring the panel back");
        }
    }
}
