/* In the name of God, the Merciful, the Compassionate */

using System;
using System.IO;
using System.Linq;
using System.Text.Json;
using SQLTriage.Data.Services;
using Xunit;

namespace SQLTriage.Tests
{
    /// <summary>
    /// Statement-level plan signals the plan viewer shows in one banner (lane hint-override, stage 1, A2): the plan
    /// guide, the Query Store hint and the row goal, per statement, from <see cref="ExecutionPlanParser"/>.
    ///
    /// <para><b>SYNTHETIC FIXTURES.</b> Every plan below is HAND-BUILT for these tests. The probe outputs in the meta
    /// evidence folder <c>fast-n-override-2026-09-29</c> hold XQuery-derived columns, not plan XML, so nothing could be
    /// extracted from them. The plan-guide and Query Store hint badges are proved on these synthetic plans only:
    /// producing a real one needs a write (a plan guide or a Query Store hint).</para>
    ///
    /// <para><b>THE ROW-GOAL RULE (I-7, critic H1).</b> "Row goal: not applied" only when <c>ShowPlanXML/@Build</c> has
    /// major 16 or later AND no <c>RelOp</c> carries <c>EstimateRowsWithoutRowGoal</c>. Measured from the probe
    /// columns: <c>row_goal = 1</c> on 16.0.4275.2 under FAST 10 (probe-2022/fast10-probe.out:7) and
    /// <c>row_goal = 0</c> on 14.0.2130.4 under the same FAST 10 plan shape (probe-2017/fast10-probe-2017.out:7). So
    /// 2017 omits the attribute even when a row goal is in force, and every build below 16 reads "unknown". 15.x is
    /// UNTESTED and reads "unknown" too. G5 is <see cref="G5_a_2017_plan_without_the_attribute_reads_unknown_not_not_applied"/>.</para>
    /// </summary>
    public class ExecutionPlanStatementSignalsTests
    {
        private const string Ns = "http://schemas.microsoft.com/sqlserver/2004/07/showplan";

        // SYNTHETIC: a minimal showplan document. {0} = Build attribute (or empty), {1} = extra StmtSimple attributes,
        // {2} = extra RelOp attributes.
        private static string Plan(string? build, string stmtAttrs = "", string relOpAttrs = "") =>
            $@"<?xml version=""1.0"" encoding=""utf-16""?>
<ShowPlanXML xmlns=""{Ns}"" Version=""1.5""{(build is null ? "" : $@" Build=""{build}""")}>
  <BatchSequence><Batch><Statements>
    <StmtSimple StatementText=""SELECT id FROM dbo.T WHERE grp &lt; @g OPTION (FAST 10)"" StatementId=""1"" StatementCompId=""1"" StatementType=""SELECT"" StatementSubTreeCost=""0.5""{stmtAttrs}>
      <QueryPlan CachedPlanSize=""16"">
        <RelOp NodeId=""0"" PhysicalOp=""Nested Loops"" LogicalOp=""Inner Join"" EstimateRows=""10""{relOpAttrs} EstimatedTotalSubtreeCost=""0.5"">
          <NestedLoops Optimized=""0"" />
        </RelOp>
      </QueryPlan>
    </StmtSimple>
  </Statements></Batch></BatchSequence>
</ShowPlanXML>";

        private const string RowGoal = @" EstimateRowsWithoutRowGoal=""100000""";

        [Fact]
        public void A_2022_plan_with_the_attribute_reads_applied()
        {
            var s = ExecutionPlanParser.Parse(Plan("16.0.4275.2", relOpAttrs: RowGoal)).StatementSignals;
            Assert.NotNull(s);
            Assert.Equal(RowGoalState.Applied, s!.RowGoal);
            Assert.Equal("16.0.4275.2", s.Build);
        }

        [Fact]
        public void A_2022_plan_without_the_attribute_reads_not_applied()
        {
            Assert.Equal(RowGoalState.NotApplied, ExecutionPlanParser.Parse(Plan("16.0.4275.2")).StatementSignals!.RowGoal);
        }

        [Fact]
        public void G5_a_2017_plan_without_the_attribute_reads_unknown_not_not_applied()
        {
            Assert.Equal(RowGoalState.Unknown, ExecutionPlanParser.Parse(Plan("14.0.2130.4")).StatementSignals!.RowGoal);
        }

        [Theory]
        [InlineData("15.0.4400.1")]   // 15.x UNTESTED: unknown
        [InlineData("13.0.6300.2")]
        [InlineData(null)]            // no Build attribute at all
        [InlineData("garbage")]
        public void Any_build_not_known_to_emit_the_attribute_reads_unknown(string? build)
        {
            Assert.Equal(RowGoalState.Unknown, ExecutionPlanParser.Parse(Plan(build)).StatementSignals!.RowGoal);
        }

        [Fact]
        public void The_attribute_reads_applied_on_any_build()
        {
            Assert.Equal(RowGoalState.Applied, ExecutionPlanParser.Parse(Plan("14.0.2130.4", relOpAttrs: RowGoal)).StatementSignals!.RowGoal);
        }

        [Fact]
        public void A_plan_guide_is_read_from_the_statement()
        {
            var s = ExecutionPlanParser.Parse(Plan("14.0.2130.4", @" PlanGuideDB=""AppDb"" PlanGuideName=""SQLT_nofast_q15""")).StatementSignals!;
            Assert.Equal("SQLT_nofast_q15", s.PlanGuideName);
            Assert.Equal("AppDb", s.PlanGuideDb);
            Assert.Null(s.QueryStoreHintId);
        }

        [Fact]
        public void A_query_store_hint_is_read_from_the_statement()
        {
            var s = ExecutionPlanParser.Parse(Plan("16.0.4275.2",
                @" QueryStoreStatementHintId=""2"" QueryStoreStatementHintText=""OPTION (USE HINT('DISABLE_OPTIMIZER_ROWGOAL'))"" QueryStoreStatementHintSource=""User""")).StatementSignals!;
            Assert.Equal("2", s.QueryStoreHintId);
            Assert.Equal("OPTION (USE HINT('DISABLE_OPTIMIZER_ROWGOAL'))", s.QueryStoreHintText);
            Assert.Equal("User", s.QueryStoreHintSource);
            Assert.Null(s.PlanGuideName);
        }

        [Fact]
        public void Signals_are_per_statement_and_reach_the_json_the_viewer_reads()
        {
            // SYNTHETIC: two statements, only the second guided and row-goaled.
            var xml = $@"<ShowPlanXML xmlns=""{Ns}"" Version=""1.5"" Build=""16.0.4275.2""><BatchSequence><Batch><Statements>
  <StmtSimple StatementText=""SELECT 1"" StatementId=""1"" StatementType=""SELECT"" StatementSubTreeCost=""0.1""><QueryPlan><RelOp NodeId=""0"" PhysicalOp=""Constant Scan"" LogicalOp=""Constant Scan"" EstimateRows=""1"" EstimatedTotalSubtreeCost=""0.1""><ConstantScan /></RelOp></QueryPlan></StmtSimple>
  <StmtSimple StatementText=""SELECT TOP 5 id FROM dbo.T"" StatementId=""2"" StatementType=""SELECT"" StatementSubTreeCost=""0.4"" PlanGuideDB=""AppDb"" PlanGuideName=""PG_x""><QueryPlan><RelOp NodeId=""0"" PhysicalOp=""Top"" LogicalOp=""Top"" EstimateRows=""5""{RowGoal} EstimatedTotalSubtreeCost=""0.4""><Top /></RelOp></QueryPlan></StmtSimple>
</Statements></Batch></BatchSequence></ShowPlanXML>";

            using var doc = JsonDocument.Parse(ExecutionPlanParser.ParseToJson(xml));
            var graphs = doc.RootElement.EnumerateArray().ToList();
            Assert.Equal(2, graphs.Count);

            var first = graphs[0].GetProperty("statementSignals");
            Assert.Equal("NotApplied", first.GetProperty("rowGoal").GetString());
            Assert.False(first.TryGetProperty("planGuideName", out _));

            var second = graphs[1].GetProperty("statementSignals");
            Assert.Equal("Applied", second.GetProperty("rowGoal").GetString());
            Assert.Equal("PG_x", second.GetProperty("planGuideName").GetString());
            Assert.Equal("AppDb", second.GetProperty("planGuideDb").GetString());
        }

        /// <summary>
        /// TRIPWIRE, NOT THE GUARANTEE (CLAUDE.md generation rule 2): this reads the CHARACTERS of queryPlanV2.js, so
        /// a rewrite can defeat it. It pins that the banner exists under the statement header, and that the function
        /// which writes server strings (plan-guide names, hint text) never assigns innerHTML (critic M2).
        /// </summary>
        [Fact]
        public void Tripwire_the_viewer_banner_writes_server_strings_as_text()
        {
            var js = File.ReadAllText(Path.Combine(RawPassedScan.RepoRoot().FullName, "wwwroot", "scripts", "queryPlanV2.js"));
            var start = js.IndexOf("function renderStatementBanner(", StringComparison.Ordinal);
            Assert.True(start >= 0, "queryPlanV2.js has no renderStatementBanner function");
            var end = js.IndexOf("\n    function ", start + 1, StringComparison.Ordinal);
            var body = js.Substring(start, (end < 0 ? js.Length : end) - start);
            Assert.DoesNotContain("innerHTML", body, StringComparison.Ordinal);
            Assert.Contains("textContent", body, StringComparison.Ordinal);
            Assert.Contains("renderStatementBanner(container, graph.statementSignals)", js, StringComparison.Ordinal);
        }
    }
}
