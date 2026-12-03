/* In the name of God, the Merciful, the Compassionate */

#nullable enable

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Xml.Linq;
using SQLTriage.Data.Services;
using Xunit;
using Xunit.Abstractions;

namespace SQLTriage.Tests;

/// <summary>
/// I3 (lane bundle-code-hotspots-and-plan-viewer): every name <see cref="ExecutionPlanParser"/> reads is declared in
/// showplan XSD 1.599 (census: <c>ExecutionPlanParserSchemaNamesTests</c>, AllowList empty). This class proves the
/// behaviour of the reads that replaced the five undeclared ones, on REAL plans captured live from SQL Server
/// (<c>Tests/SQLTriage.Tests/Fixtures/plans/*-loop-join.sqlplan</c>: one loop join over master.dbo.spt_values, an
/// ESTIMATED plan from SET SHOWPLAN_XML and an ACTUAL plan from SET STATISTICS XML; capture script in the lane's
/// evidence, capture-plans.ps1):
/// <list type="bullet">
/// <item>(i) estimated executions are 1 + EstimateRebinds + EstimateRewinds (no EstimateExecutions attribute exists):
/// on the inner side of a Nested Loops that itself runs once, that equals the XML's own rebinds and rewinds plus one and
/// is within 1 of the outer input's EstimateRows;</item>
/// <item>(ii) the read-ahead total is the sum of the declared <c>ActualReadAheads</c>; (ii-b) one element set to 8 (only
/// the number differs from a real element) reads 8, because a warm cache gives 0 and 0 = 0 proves nothing; both read
/// the operator's OWN RunTimeInformation only (T1): the Nested Loops' Actual Executions is its own 1, not the 2,050 of
/// every counter below it;</item>
/// <item>(iii) no parsed node carries the deleted per-RelOp memory-grant keys, the MemGrantFeedback badge or
/// "Build Column", even when an undeclared MemoryGrant element is planted inside a RelOp.</item>
/// <item>T4: an operator's Actual Rows is the sum over its own RunTimeCountersPerThread (a live parallel capture,
/// <c>new2022-actual-parallel.sqlplan</c>, lists the highest worker thread first and thread 0 last).</item>
/// <item>G3: the "Row Estimate Mismatch" badge compares Actual Rows with EstimateRows x estimated executions, on every
/// live actual capture.</item>
/// <item>G2: the T3 reads stop at a child operator: a child's warning, a subquery's columns and a subquery's scalars
/// never reach the parent's Warning badge, column lists or Seek Predicate (inline plans).</item>
/// </list>
/// Uses only product members the base build has, so it compiles there and runs red on (i) and (ii-b).
/// </summary>
public sealed class ExecutionPlanParserDeclaredReadsTests
{
    private static readonly XNamespace Ns = "http://schemas.microsoft.com/sqlserver/2004/07/showplan";
    private static readonly string[] DeletedKeys =
    {
        "Required Memory (KB)", "Desired Memory (KB)", "Granted Memory (KB)", "Max Used Memory (KB)",
        "Memory Grant Feedback", "Build Column",
    };

    private readonly ITestOutputHelper _out;
    public ExecutionPlanParserDeclaredReadsTests(ITestOutputHelper output) => _out = output;

    private static string PlansDir() =>
        Path.Combine(RawPassedScan.RepoRoot().FullName, "Tests", "SQLTriage.Tests", "Fixtures", "plans");

    /// <summary>Every captured loop-join plan. NEW2022's estimated and actual pair must be there (liveness); OLD2017's is
    /// read when present.</summary>
    public static IEnumerable<object[]> Fixtures() => FixtureFiles().Select(f => new object[] { f });

    private static List<string> FixtureFiles() =>
        Directory.EnumerateFiles(PlansDir(), "*-loop-join.sqlplan").Select(f => Path.GetFileName(f))
            .OrderBy(f => f, StringComparer.Ordinal).ToList();

    [Fact]
    public void The_new2022_estimated_and_actual_plans_are_captured()
    {
        var files = FixtureFiles();
        _out.WriteLine("captured plans: " + string.Join(", ", files));
        Assert.Contains("new2022-estimated-loop-join.sqlplan", files);
        Assert.Contains("new2022-actual-loop-join.sqlplan", files);
    }

    private static string Read(string file) => File.ReadAllText(Path.Combine(PlansDir(), file));

    private static double Attr(XElement e, string name) =>
        double.TryParse(e.Attribute(name)?.Value, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var v) ? v : 0;

    /// <summary>RelOps whose nearest RelOp ancestor is <paramref name="relOp"/>, in document order.</summary>
    private static List<XElement> DirectRelOpChildren(XElement relOp) =>
        relOp.Descendants(Ns + "RelOp").Where(d => d.Ancestors(Ns + "RelOp").First() == relOp).ToList();

    private static PlanNode NodeFor(PlanGraph g, XElement relOp)
    {
        var id = int.Parse(relOp.Attribute("NodeId")!.Value, System.Globalization.CultureInfo.InvariantCulture);
        return g.Nodes.Single(n => n.Id == id);
    }

    [Theory]
    [MemberData(nameof(Fixtures))]
    public void The_inner_side_of_a_loop_runs_one_plus_rebinds_plus_rewinds_times(string file)
    {
        var xml = Read(file);
        var doc = XDocument.Parse(xml);
        var graph = ExecutionPlanParser.Parse(xml);
        var loops = doc.Descendants(Ns + "RelOp")
            .Where(r => r.Attribute("PhysicalOp")?.Value == "Nested Loops" && Attr(r, "EstimateRebinds") == 0 && Attr(r, "EstimateRewinds") == 0)
            .ToList();
        Assert.True(loops.Count > 0, $"{file}: no Nested Loops that runs once");

        foreach (var loop in loops)
        {
            var kids = DirectRelOpChildren(loop);
            Assert.True(kids.Count == 2, $"{file}: Nested Loops NodeId {loop.Attribute("NodeId")?.Value} has {kids.Count} RelOp children");
            var outer = kids[0];
            var inner = kids[1];
            var expected = 1 + Attr(inner, "EstimateRebinds") + Attr(inner, "EstimateRewinds");
            var got = NodeFor(graph, inner).EstimateExecutions;
            var outerRows = Attr(outer, "EstimateRows");
            _out.WriteLine($"{file}: inner {inner.Attribute("PhysicalOp")?.Value} executions parsed {got}, 1+rebinds+rewinds {expected}, outer EstimateRows {outerRows}");
            Assert.True(Math.Abs(got - expected) < 1e-9, $"{file}: inner EstimateExecutions {got}, expected 1 + rebinds + rewinds = {expected}");
            Assert.True(Math.Abs(expected - outerRows) <= 1,
                $"STOP (brief 4.2 i): {file}: 1 + rebinds + rewinds = {expected} is not within 1 of the outer EstimateRows {outerRows}");
            Assert.Equal(1 + Attr(outer, "EstimateRebinds") + Attr(outer, "EstimateRewinds"), NodeFor(graph, outer).EstimateExecutions, 9);
        }
    }

    [Theory]
    [MemberData(nameof(Fixtures))]
    public void The_read_ahead_total_is_the_sum_of_the_declared_ActualReadAheads(string file)
    {
        if (!file.Contains("-actual-", StringComparison.Ordinal)) return;   // estimated plans carry no runtime counters
        var xml = Read(file);
        var doc = XDocument.Parse(xml);
        var graph = ExecutionPlanParser.Parse(xml);
        var counters = doc.Descendants(Ns + "RunTimeCountersPerThread").ToList();
        Assert.True(counters.Count > 0, $"{file}: an actual plan with no RunTimeCountersPerThread");
        Assert.True(counters.Any(c => c.Attribute("ActualReadAheads") is not null),
            $"{file}: no RunTimeCountersPerThread carries ActualReadAheads (report: this build omits it)");
        foreach (var relOp in doc.Descendants(Ns + "RelOp"))
        {
            // An operator's figures come from its OWN RunTimeInformation (the RelOp's direct child) only, never from a
            // child operator's (T1), so the expected sum reads the same element.
            var sum = OwnCounters(relOp).Sum(c => Attr(c, "ActualReadAheads"));
            var node = NodeFor(graph, relOp);
            node.Properties.TryGetValue("Actual Read-Ahead", out var shown);
            if (sum > 0) Assert.Equal(sum.ToString("N0"), shown);
            else Assert.Null(shown);
        }
    }

    /// <summary>The RunTimeCountersPerThread of the RelOp's own RunTimeInformation (its direct child), in document order.</summary>
    private static List<XElement> OwnCounters(XElement relOp) =>
        relOp.Elements(Ns + "RunTimeInformation").Elements(Ns + "RunTimeCountersPerThread").ToList();

    /// <summary>T1: the Nested Loops of the live NEW2022 actual plan runs once (own ActualExecutions 1) while its
    /// children ran 1 and 2,048 times. Its "Actual Executions" is its own sum, not the sum over every counter below it
    /// (red on the base, which shows the descendant sum).</summary>
    [Fact]
    public void A_nested_loops_actual_executions_come_from_its_own_RunTimeInformation_only()
    {
        var xml = Read("new2022-actual-loop-join.sqlplan");
        var doc = XDocument.Parse(xml);
        var graph = ExecutionPlanParser.Parse(xml);
        var loop = doc.Descendants(Ns + "RelOp").First(r => r.Attribute("PhysicalOp")?.Value == "Nested Loops");
        var own = OwnCounters(loop).Sum(c => Attr(c, "ActualExecutions"));
        var descendants = loop.Descendants(Ns + "RunTimeCountersPerThread").Sum(c => Attr(c, "ActualExecutions"));
        _out.WriteLine($"Nested Loops NodeId {loop.Attribute("NodeId")?.Value}: own ActualExecutions {own}, descendant sum {descendants}");
        Assert.True(own > 0, "control: the Nested Loops carries its own ActualExecutions");
        Assert.True(Math.Abs(descendants - own) >= 1, "control: the children's counters make the descendant sum differ from the own sum");
        NodeFor(graph, loop).Properties.TryGetValue("Actual Executions", out var shown);
        Assert.Equal(own.ToString("N0"), shown);
    }

    [Fact]
    public void A_read_ahead_of_eight_reads_eight()
    {
        var doc = XDocument.Parse(Read("new2022-actual-loop-join.sqlplan"));
        var counter = doc.Descendants(Ns + "RunTimeCountersPerThread").First(c => c.Attribute("ActualReadAheads") is not null);
        counter.SetAttributeValue("ActualReadAheads", "8");
        var owner = counter.Ancestors(Ns + "RelOp").First();
        var graph = ExecutionPlanParser.Parse(doc.ToString(SaveOptions.DisableFormatting));
        var node = NodeFor(graph, owner);
        node.Properties.TryGetValue("Actual Read-Ahead", out var shown);
        _out.WriteLine($"RelOp {owner.Attribute("NodeId")?.Value} ({owner.Attribute("PhysicalOp")?.Value}) Actual Read-Ahead: {shown ?? "(none)"}");
        Assert.Equal(8.0.ToString("N0"), shown);
    }

    // ── T4: Actual Rows is the sum over the operator's own threads ──────────────────────────────────────────────────

    /// <summary>T4 (brief section 15): a second thread added to one operator's OWN RunTimeInformation (a copy of its real
    /// element with Thread="1" and ActualRows="7") adds 7 to its Actual Rows (red where only the first element is read).</summary>
    [Fact]
    public void A_second_thread_of_seven_rows_adds_seven_to_actual_rows()
    {
        var doc = XDocument.Parse(Read("new2022-actual-loop-join.sqlplan"));
        var scan = doc.Descendants(Ns + "RelOp").First(r => r.Attribute("PhysicalOp")?.Value == "Index Scan");
        var own = OwnCounters(scan);
        Assert.True(own.Count == 1, $"control: the serial capture's Index Scan has {own.Count} threads, expected 1");
        var firstRows = Attr(own[0], "ActualRows");
        Assert.True(firstRows > 0, "control: the Index Scan returned rows");
        var second = new XElement(own[0]);
        second.SetAttributeValue("Thread", "1");
        second.SetAttributeValue("ActualRows", "7");
        own[0].AddAfterSelf(second);
        var graph = ExecutionPlanParser.Parse(doc.ToString(SaveOptions.DisableFormatting));
        var node = NodeFor(graph, scan);
        _out.WriteLine($"Index Scan NodeId {scan.Attribute("NodeId")?.Value}: first thread {firstRows}, parsed Actual Rows {node.ActualRows}");
        Assert.Equal((double?)(firstRows + 7), node.ActualRows);
    }

    /// <summary>T4 with the G4 correction: on a live parallel plan SQL Server lists the highest worker thread first and
    /// thread 0 (0 rows) last. NEW2022 node 3 (Nested Loops, MAXDOP 4) returned 1,206,770 + 538,718 + 823,044 +
    /// 741,129 + 0 = 3,309,661 rows; the first element alone is one worker's share (1,206,770). Every operator's Actual
    /// Rows equals the sum over its own threads.</summary>
    [Fact]
    public void A_parallel_operator_shows_the_sum_of_its_threads_actual_rows()
    {
        var xml = Read("new2022-actual-parallel.sqlplan");
        var doc = XDocument.Parse(xml);
        var graph = ExecutionPlanParser.Parse(xml);
        var loop = doc.Descendants(Ns + "RelOp").Single(r => r.Attribute("NodeId")?.Value == "3");
        Assert.Equal("Nested Loops", loop.Attribute("PhysicalOp")?.Value);
        Assert.True(OwnCounters(loop).Count > 1, "control: node 3 ran on more than one thread");
        Assert.Equal((double?)3309661d, NodeFor(graph, loop).ActualRows);
        foreach (var relOp in doc.Descendants(Ns + "RelOp"))
        {
            var sum = OwnCounters(relOp).Sum(c => Attr(c, "ActualRows"));
            var node = NodeFor(graph, relOp);
            _out.WriteLine($"node {node.Id} {relOp.Attribute("PhysicalOp")?.Value}: threads {OwnCounters(relOp).Count}, sum {sum}, parsed {node.ActualRows}");
            if (sum > 0) Assert.Equal((double?)sum, node.ActualRows);
            else Assert.Null(node.ActualRows);
        }
    }

    // ── G3: the row-estimate badge compares with the estimate for ALL executions ────────────────────────────────────

    private const string MismatchBadge = "Row Estimate Mismatch";

    /// <summary>G3 (brief section 16): NEW2022 node 4, the Index Seek on the inner side of the loop, estimates 1.02 rows
    /// per execution over 1 + rebinds + rewinds = 2,048 executions and returned 2,048 rows in all: no mismatch (red
    /// where ActualRows is compared with the per-execution EstimateRows: x2,000 over).</summary>
    [Fact]
    public void The_inner_seek_of_a_loop_has_no_row_estimate_mismatch_badge()
    {
        var xml = Read("new2022-actual-loop-join.sqlplan");
        var doc = XDocument.Parse(xml);
        var graph = ExecutionPlanParser.Parse(xml);
        var seek = doc.Descendants(Ns + "RelOp").Single(r => r.Attribute("NodeId")?.Value == "4");
        Assert.Equal("Index Seek", seek.Attribute("PhysicalOp")?.Value);
        var node = NodeFor(graph, seek);
        _out.WriteLine($"node 4: EstimateRows {node.EstimateRows}, EstimateExecutions {node.EstimateExecutions}, ActualRows {node.ActualRows}, badges [{string.Join(", ", node.Badges)}]");
        Assert.True(node.EstimateExecutions > 1000, "control: node 4 is estimated to run about 2,048 times");
        Assert.True(node.ActualRows / node.EstimateRows > 10, "control: per execution, the old rule reads a mismatch");
        Assert.DoesNotContain(MismatchBadge, node.Badges);
    }

    /// <summary>G3 control (shape row "operator run once"): an operator that runs once (no rebinds or rewinds) and
    /// returns 15 times its estimate still carries the badge.</summary>
    [Fact]
    public void An_operator_run_once_with_fifteen_times_its_estimate_has_the_badge()
    {
        var doc = XDocument.Parse(Read("new2022-actual-loop-join.sqlplan"));
        var scan = doc.Descendants(Ns + "RelOp").First(r => r.Attribute("PhysicalOp")?.Value == "Index Scan");
        Assert.Equal(0d, Attr(scan, "EstimateRebinds") + Attr(scan, "EstimateRewinds"));
        var est = Attr(scan, "EstimateRows");
        var own = OwnCounters(scan);
        Assert.True(est > 0 && own.Count == 1, "control: a serial Index Scan with an estimate");
        own[0].SetAttributeValue("ActualRows", (est * 15).ToString("R", System.Globalization.CultureInfo.InvariantCulture));
        var node = NodeFor(ExecutionPlanParser.Parse(doc.ToString(SaveOptions.DisableFormatting)), scan);
        Assert.Equal(1d, node.EstimateExecutions, 9);
        Assert.Contains(MismatchBadge, node.Badges);
    }

    /// <summary>The actual captures (serial loop joins on both instances, and the parallel plan).</summary>
    public static IEnumerable<object[]> ActualFixtures() =>
        Directory.EnumerateFiles(PlansDir(), "*-actual-*.sqlplan").Select(f => Path.GetFileName(f))
            .OrderBy(f => f, StringComparer.Ordinal).Select(f => new object[] { f });

    /// <summary>G3 on every live actual plan: an operator has the badge exactly when its own total ActualRows A (the
    /// sum over its threads) is over 10x or under 0.1x of EstimateRows x (1 + EstimateRebinds + EstimateRewinds), read
    /// from the XML. Each capture holds at least one operator the per-execution rule flagged and this rule does not.</summary>
    [Theory]
    [MemberData(nameof(ActualFixtures))]
    public void The_row_estimate_badge_compares_actual_rows_with_rows_times_executions(string file)
    {
        var xml = Read(file);
        var doc = XDocument.Parse(xml);
        var graph = ExecutionPlanParser.Parse(xml);
        var perExecutionOnly = 0;
        foreach (var relOp in doc.Descendants(Ns + "RelOp"))
        {
            var actual = OwnCounters(relOp).Sum(c => Attr(c, "ActualRows"));
            var rows = Attr(relOp, "EstimateRows");
            var executions = 1 + Attr(relOp, "EstimateRebinds") + Attr(relOp, "EstimateRewinds");
            var expected = actual > 0 && rows > 0 && (actual / (rows * executions) > 10 || actual / (rows * executions) < 0.1);
            if (actual > 0 && rows > 0 && !expected && (actual / rows > 10 || actual / rows < 0.1)) perExecutionOnly++;
            var node = NodeFor(graph, relOp);
            Assert.True(expected == node.Badges.Contains(MismatchBadge),
                $"{file}: node {node.Id} {relOp.Attribute("PhysicalOp")?.Value} A {actual} r {rows} e {executions}: badge expected {expected}, parsed [{string.Join(", ", node.Badges)}]");
        }
        _out.WriteLine($"{file}: {perExecutionOnly} operator(s) the per-execution rule flagged and rows x executions does not");
        Assert.True(perExecutionOnly > 0, $"control: {file} has no inner-side operator the old rule flagged");
    }

    // ── G2: the T3 reads stop at a child operator ───────────────────────────────────────────────────────────────────

    private static string InlinePlan(string relOps) =>
        $@"<ShowPlanXML xmlns=""{Ns.NamespaceName}"" Version=""1.564"" Build=""16.0.4315.2""><BatchSequence><Batch><Statements>
    <StmtSimple StatementText=""SELECT 1"" StatementId=""1"" StatementCompId=""1"" StatementType=""SELECT"" StatementSubTreeCost=""1"">
      <QueryPlan CachedPlanSize=""16"">{relOps}</QueryPlan>
    </StmtSimple></Statements></Batch></BatchSequence></ShowPlanXML>";

    private static PlanNode Node(PlanGraph g, int id) => g.Nodes.Single(n => n.Id == id);

    /// <summary>G2 (a): a Nested Loops whose CHILD Nested Loops carries a NoJoinPredicate warning. The child has the
    /// Warning badge; the parent does not (a Descendants() read badged every ancestor of a warned operator).</summary>
    [Fact]
    public void A_childs_warning_does_not_badge_its_parent()
    {
        var graph = ExecutionPlanParser.Parse(InlinePlan(@"
<RelOp NodeId=""0"" PhysicalOp=""Nested Loops"" LogicalOp=""Inner Join"" EstimateRows=""10"" EstimatedTotalSubtreeCost=""1""><OutputList /><NestedLoops Optimized=""0"">
  <RelOp NodeId=""1"" PhysicalOp=""Constant Scan"" LogicalOp=""Constant Scan"" EstimateRows=""1"" EstimatedTotalSubtreeCost=""0.1""><OutputList /><ConstantScan /></RelOp>
  <RelOp NodeId=""2"" PhysicalOp=""Nested Loops"" LogicalOp=""Inner Join"" EstimateRows=""10"" EstimatedTotalSubtreeCost=""0.5""><OutputList /><Warnings NoJoinPredicate=""true"" /><NestedLoops Optimized=""0"">
    <RelOp NodeId=""3"" PhysicalOp=""Constant Scan"" LogicalOp=""Constant Scan"" EstimateRows=""1"" EstimatedTotalSubtreeCost=""0.1""><OutputList /><ConstantScan /></RelOp>
    <RelOp NodeId=""4"" PhysicalOp=""Constant Scan"" LogicalOp=""Constant Scan"" EstimateRows=""10"" EstimatedTotalSubtreeCost=""0.1""><OutputList /><ConstantScan /></RelOp>
  </NestedLoops></RelOp>
</NestedLoops></RelOp>"));
        Assert.Contains("Warning", Node(graph, 2).Badges);
        Assert.DoesNotContain("Warning", Node(graph, 0).Badges);
    }

    /// <summary>G2 (b): a Hash Match whose HashKeysProbe column carries a scalar subquery (a RelOp below the column
    /// list). "Hash Keys (Probe)" holds the operator's own column only, never a column of the subquery's operator.</summary>
    [Fact]
    public void A_column_list_holds_only_its_own_columns()
    {
        var graph = ExecutionPlanParser.Parse(InlinePlan(@"
<RelOp NodeId=""0"" PhysicalOp=""Hash Match"" LogicalOp=""Inner Join"" EstimateRows=""10"" EstimatedTotalSubtreeCost=""1""><OutputList /><Hash>
  <DefinedValues />
  <HashKeysBuild><ColumnReference Column=""b_id"" /></HashKeysBuild>
  <HashKeysProbe><ColumnReference Column=""p_id""><ScalarOperator ScalarString=""(subquery)""><Subquery Operation=""EXPR"">
    <RelOp NodeId=""3"" PhysicalOp=""Constant Scan"" LogicalOp=""Constant Scan"" EstimateRows=""1"" EstimatedTotalSubtreeCost=""0.1""><OutputList><ColumnReference Column=""leaked_col"" /></OutputList><ConstantScan /></RelOp>
  </Subquery></ScalarOperator></ColumnReference></HashKeysProbe>
  <RelOp NodeId=""1"" PhysicalOp=""Constant Scan"" LogicalOp=""Constant Scan"" EstimateRows=""10"" EstimatedTotalSubtreeCost=""0.1""><OutputList /><ConstantScan /></RelOp>
  <RelOp NodeId=""2"" PhysicalOp=""Constant Scan"" LogicalOp=""Constant Scan"" EstimateRows=""10"" EstimatedTotalSubtreeCost=""0.1""><OutputList /><ConstantScan /></RelOp>
</Hash></RelOp>"));
        var hash = Node(graph, 0);
        hash.Properties.TryGetValue("Hash Keys (Probe)", out var probe);
        _out.WriteLine("Hash Keys (Probe): " + (probe ?? "(none)"));
        Assert.Equal("p_id", probe);
        Assert.Equal("b_id", hash.Properties["Hash Keys (Build)"]);
    }

    /// <summary>G2 (c): an Index Seek whose seek key is a scalar subquery (a RelOp inside the SeekPredicates). "Seek
    /// Predicate" lists the seek's own scalar only, never the scalars of the subquery's operators.</summary>
    [Fact]
    public void A_seek_predicate_does_not_list_a_subquerys_scalars()
    {
        var graph = ExecutionPlanParser.Parse(InlinePlan(@"
<RelOp NodeId=""0"" PhysicalOp=""Index Seek"" LogicalOp=""Index Seek"" EstimateRows=""1"" EstimatedTotalSubtreeCost=""1""><OutputList /><IndexScan Ordered=""1"">
  <DefinedValues />
  <Object Database=""[db]"" Schema=""[dbo]"" Table=""[t]"" Index=""[ix_t]"" />
  <SeekPredicates><SeekPredicateNew><SeekKeys><Prefix ScanType=""EQ""><RangeColumns><ColumnReference Column=""id"" /></RangeColumns><RangeExpressions>
    <ScalarOperator ScalarString=""[Expr1002]""><Subquery Operation=""EXPR"">
      <RelOp NodeId=""1"" PhysicalOp=""Stream Aggregate"" LogicalOp=""Aggregate"" EstimateRows=""1"" EstimatedTotalSubtreeCost=""0.5""><OutputList /><StreamAggregate>
        <DefinedValues><DefinedValue><ColumnReference Column=""Expr1002"" /><ScalarOperator ScalarString=""MAX([u].[x])"" /></DefinedValue></DefinedValues>
        <RelOp NodeId=""2"" PhysicalOp=""Index Scan"" LogicalOp=""Index Scan"" EstimateRows=""5"" EstimatedTotalSubtreeCost=""0.4""><OutputList /><IndexScan Ordered=""0"">
          <Object Database=""[db]"" Schema=""[dbo]"" Table=""[u]"" Index=""[ix_u]"" />
          <Predicate><ScalarOperator ScalarString=""[u].[flag]=(1)"" /></Predicate>
        </IndexScan></RelOp>
      </StreamAggregate></RelOp>
    </Subquery></ScalarOperator>
  </RangeExpressions></Prefix></SeekKeys></SeekPredicateNew></SeekPredicates>
</IndexScan></RelOp>"));
        var seek = Node(graph, 0);
        seek.Properties.TryGetValue("Seek Predicate", out var shown);
        _out.WriteLine("Seek Predicate: " + (shown ?? "(none)"));
        Assert.Equal("[Expr1002]", shown);
        Assert.Equal("[u].[flag]=(1)", Node(graph, 2).Predicate);
    }

    [Theory]
    [MemberData(nameof(Fixtures))]
    public void No_node_carries_the_deleted_memory_grant_or_build_column_keys(string file)
    {
        var doc = XDocument.Parse(Read(file));
        // Plant an undeclared per-RelOp MemoryGrant element, the shape the deleted block read: it must stay unread.
        var leaf = doc.Descendants(Ns + "RelOp").Last();
        leaf.Add(new XElement(Ns + "MemoryGrant",
            new XAttribute("SerialRequiredMemory", "1024"), new XAttribute("SerialDesiredMemory", "2048"),
            new XAttribute("GrantedMemory", "2048"), new XAttribute("MaxUsedMemory", "16"),
            new XAttribute("IsMemoryGrantFeedbackAdjusted", "YesStable")));
        var graph = ExecutionPlanParser.Parse(doc.ToString(SaveOptions.DisableFormatting));
        Assert.NotEmpty(graph.Nodes);
        foreach (var n in graph.Nodes)
        {
            foreach (var key in DeletedKeys)
                Assert.False(n.Properties.ContainsKey(key), $"{file}: node {n.Id} carries the deleted key '{key}'");
            Assert.DoesNotContain("MemGrantFeedback", n.Badges);
        }
    }
}
