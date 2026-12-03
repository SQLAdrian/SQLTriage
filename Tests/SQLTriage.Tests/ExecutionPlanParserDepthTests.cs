/* In the name of God, the Merciful, the Compassionate */

#nullable enable

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text;
using System.Threading;
using System.Xml.Linq;
using SQLTriage.Data.Services;
using SQLTriage.Tests.Editions;
using Xunit;
using Xunit.Abstractions;

namespace SQLTriage.Tests;

/// <summary>
/// I4, server twin (lane bundle-code-hotspots-and-plan-viewer; brief rows 5.3 and T2): <see cref="ExecutionPlanParser"/>
/// walks the RelOp tree with a loop and an explicit stack, so a deep plan cannot overflow the stack. A .NET stack
/// overflow cannot be caught: it ends the test host (and, in the product, the desktop app or the service).
/// <list type="bullet">
/// <item>FIRST, STRUCTURE (IL via <see cref="U3IlGraph"/>): no method declared on ExecutionPlanParser, lambdas and state
/// machines included, calls itself. It fails naming the method. A control proves the detector finds a direct and a
/// lambda self-call in specimens, and no false one in a lambda or iterator that does not recurse.</item>
/// <item>The deep-parse facts check that condition FIRST and fail WITHOUT parsing when it does not hold, so a base
/// that still recurses fails here instead of crashing the host and every other class's result.</item>
/// <item>Order: for every fixture plan, the parsed nodes and edges equal a recursive pre-order walk over the direct
/// RelOp children, written in this test (fine at fixture depth).</item>
/// </list>
/// Plans deeper than 128 XML levels are real (6 of 50 on OLD2017, PlanXmlParserTests.cs:135-136). The bound, 2,000 and
/// 10,000 RelOp levels, is this lane's chosen margin on a 1 MB test thread (the stack this test gives the thread, not a
/// measured product value); measured in Release.
/// </summary>
public sealed class ExecutionPlanParserDepthTests
{
    private const string NotRun = "ParseRelOp still recurses; deep parse not run: it would crash the test host";
    private static readonly XNamespace Ns = "http://schemas.microsoft.com/sqlserver/2004/07/showplan";

    private readonly ITestOutputHelper _out;
    public ExecutionPlanParserDepthTests(ITestOutputHelper output) => _out = output;

    // ── Structure: no self-call ─────────────────────────────────────────────────────────────────────────────────────

    /// <summary>
    /// Every method of <paramref name="root"/> (its nested compiler-generated types included) whose body calls itself:
    /// a direct call to the same method, or a lambda, local function or state machine whose folded owner
    /// (<see cref="U3IlGraph.OwnerOf"/>) is the callee. A call that only creates the method's own lambda or state
    /// machine (ldftn, newobj) is not a self-call: its callee is compiler-generated, not a method a person wrote.
    /// </summary>
    internal static List<string> SelfCallingMethods(U3IlGraph g, Type root)
    {
        var found = new List<string>();
        foreach (var t in g.Types.Where(t => U3IlGraph.Root(t) == root))
            foreach (var m in I1ConfigStoreAnalyzer.DeclaredMethods(t))
            {
                var owner = g.OwnerOf(m);
                foreach (var c in g.CallsOf(m))
                {
                    var callee = c.Callee is MethodInfo mi && mi.IsGenericMethod && !mi.IsGenericMethodDefinition
                        ? mi.GetGenericMethodDefinition() : c.Callee;
                    var direct = Same(callee, m);
                    var viaOwner = Same(g.OwnerOf(callee), callee) && Same(callee, owner);
                    if (direct || viaOwner)
                        found.Add(U3IlGraph.Name(owner) + (Same(owner, m) ? "" : $" (from {m.DeclaringType?.Name}.{m.Name})"));
                }
            }
        return found.Distinct().OrderBy(s => s, StringComparer.Ordinal).ToList();
    }

    private static bool Same(MethodBase a, MethodBase b) => a.Module == b.Module && a.MetadataToken == b.MetadataToken;

    /// <summary>The parser's self-calling methods, read from the product IL. It calls the shared build-configuration guard
    /// first (ProductCountGuardCensusTests): every fact of this class that reads the product IL goes through here.</summary>
    private List<string> ParserSelfCalls()
    {
        ProductAssemblyBuildConfiguration.RequireTheBuildConfigurationTheseNumbersWereFrozenIn(
            ProductIl.Product, _out, "ExecutionPlanParser self-call census (Release)");
        return SelfCallingMethods(U3IlGraph.Product(), typeof(ExecutionPlanParser));
    }

    [Fact]
    public void No_method_of_ExecutionPlanParser_calls_itself()
    {
        ProductAssemblyBuildConfiguration.RequireTheBuildConfigurationTheseNumbersWereFrozenIn(
            ProductIl.Product, _out, "ExecutionPlanParser self-call census (Release)");
        var g = U3IlGraph.Product();
        var methods = g.Types.Where(t => U3IlGraph.Root(t) == typeof(ExecutionPlanParser))
            .SelectMany(I1ConfigStoreAnalyzer.DeclaredMethods).ToList();
        var calls = methods.Sum(m => g.CallsOf(m).Count);
        _out.WriteLine($"ExecutionPlanParser: {methods.Count} methods (nested types included), {calls} call instructions");
        Assert.True(methods.Any(m => m.Name == "ParseStatement") && calls > 100,
            $"control: the IL graph holds ExecutionPlanParser's bodies ({methods.Count} methods, {calls} calls)");

        var self = SelfCallingMethods(g, typeof(ExecutionPlanParser));
        Assert.True(self.Count == 0,
            "A method of ExecutionPlanParser calls itself (one stack frame per plan level overflows on a deep plan; walk " +
            "with a loop and an explicit stack): " + string.Join(", ", self));
    }

    [Fact]
    public void The_self_call_detector_finds_direct_and_lambda_recursion_and_nothing_else()
    {
        var self = SelfCallingMethods(U3IlGraph.For(typeof(SelfCallSpecimens).Assembly), typeof(SelfCallSpecimens));
        _out.WriteLine("specimens flagged: " + string.Join(", ", self));
        Assert.Contains(self, s => s.StartsWith(typeof(SelfCallSpecimens).FullName + "." + nameof(SelfCallSpecimens.Direct), StringComparison.Ordinal));
        Assert.Contains(self, s => s.StartsWith(typeof(SelfCallSpecimens).FullName + "." + nameof(SelfCallSpecimens.ViaLambda) + " (from ", StringComparison.Ordinal));
        Assert.DoesNotContain(self, s => s.Contains(nameof(SelfCallSpecimens.LambdaNoRecursion), StringComparison.Ordinal));
        Assert.DoesNotContain(self, s => s.Contains(nameof(SelfCallSpecimens.Iterator), StringComparison.Ordinal));
        Assert.Equal(2, self.Count);
    }

    // ── Depth ───────────────────────────────────────────────────────────────────────────────────────────────────────

    /// <summary>The live NEW2022 estimated loop-join capture with its top RelOp wrapped in <paramref name="levels"/>
    /// Compute Scalar RelOps (the generator idea of PlanXmlParserTests), built as a string so nothing but the parser
    /// walks the depth.</summary>
    private static string DeepPlan(int levels)
    {
        var path = Path.Combine(RawPassedScan.RepoRoot().FullName, "Tests", "SQLTriage.Tests", "Fixtures", "plans", "new2022-estimated-loop-join.sqlplan");
        var doc = XDocument.Parse(File.ReadAllText(path));
        var qp = doc.Descendants(Ns + "QueryPlan").First();
        var top = qp.Element(Ns + "RelOp")!;
        var topXml = top.ToString(SaveOptions.DisableFormatting);
        top.ReplaceWith(new XElement(Ns + "DEEP_PLACEHOLDER"));
        var shell = doc.ToString(SaveOptions.DisableFormatting);

        var ns = Ns.NamespaceName;
        var sb = new StringBuilder();
        for (var i = 0; i < levels; i++)
            sb.Append("<RelOp xmlns=\"").Append(ns).Append("\" NodeId=\"").Append(100000 + i)
              .Append("\" PhysicalOp=\"Compute Scalar\" LogicalOp=\"Compute Scalar\" EstimateRows=\"1\" EstimatedTotalSubtreeCost=\"1\">")
              .Append("<OutputList /><ComputeScalar>");
        sb.Append(topXml);
        for (var i = 0; i < levels; i++) sb.Append("</ComputeScalar></RelOp>");

        var marker = shell.IndexOf("<DEEP_PLACEHOLDER", StringComparison.Ordinal);
        Assert.True(marker >= 0, "control: the placeholder is in the plan shell");
        var end = shell.IndexOf("/>", marker, StringComparison.Ordinal) + 2;
        return shell.Substring(0, marker) + sb + shell.Substring(end);
    }

    private void ParsesOnAOneMegabyteStack(int levels)
    {
        // Checked FIRST: a parser that still recurses would overflow and kill the host, so it is never run here.
        var self = ParserSelfCalls();
        if (self.Count > 0) Assert.Fail(NotRun + ". Self-calling: " + string.Join(", ", self));

        var xml = DeepPlan(levels);
        PlanGraph? graph = null;
        Exception? error = null;
        var worker = new Thread(() =>
        {
            try { graph = ExecutionPlanParser.Parse(xml); }
            catch (Exception ex) { error = ex; }
        }, maxStackSize: 1024 * 1024) { IsBackground = true };
        var started = DateTime.UtcNow;
        worker.Start();
        Assert.True(worker.Join(TimeSpan.FromSeconds(120)), $"the {levels}-level parse did not finish in 120 s");
        Assert.Null(error);
        Assert.NotNull(graph);
        _out.WriteLine($"parsed {graph!.Nodes.Count} nodes, {graph.Edges.Count} edges from a {levels}-level Compute Scalar chain in {(DateTime.UtcNow - started).TotalSeconds:N1} s");
        Assert.True(graph.Nodes.Count >= levels, $"parsed {graph.Nodes.Count} nodes, expected at least {levels}");
        Assert.Contains(graph.Nodes, n => n.Id == 100000);
        Assert.Contains(graph.Nodes, n => n.Id == 100000 + levels - 1);
    }

    [Fact]
    public void A_2000_level_RelOp_chain_parses_on_a_one_megabyte_stack() => ParsesOnAOneMegabyteStack(2000);

    [Fact]
    public void A_10000_level_RelOp_chain_parses_on_a_one_megabyte_stack() => ParsesOnAOneMegabyteStack(10000);

    // ── Order: the loop walks the tree the recursive walk did ───────────────────────────────────────────────────────

    /// <summary>Recursive pre-order over the direct RelOp children (nearest RelOp ancestor), document order: the walk
    /// the parser's recursion did. Ids as the parser makes them: NodeId, else -2 - (nodes so far, SELECT root included).</summary>
    private static void OracleWalk(XElement relOp, int parentId, List<int> ids, List<(int Source, int Target)> edges)
    {
        var id = int.TryParse(relOp.Attribute("NodeId")?.Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var n)
            ? n : -2 - (ids.Count + 1);
        ids.Add(id);
        edges.Add((parentId, id));
        var children = relOp.Descendants()
            .Where(d => d.Name.LocalName == "RelOp" && d.Ancestors().First(a => a.Name.LocalName == "RelOp") == relOp)
            .ToList();
        foreach (var child in children)
            OracleWalk(child, id, ids, edges);
    }

    /// <summary>Copies of the inline plans existing parser tests use (ExecutionPlanStatementSignalsTests two-statement
    /// plan, ExecutionPlanParserSchemaNamesTests NoJoinPredicate plan), plus one SYNTHETIC plan for the shapes the
    /// captures lack: three children in two wrappers, a grandchild pair, and a RelOp with no NodeId.</summary>
    private static IEnumerable<(string Name, string Xml)> InlinePlans()
    {
        var ns = Ns.NamespaceName;
        yield return ("inline: two statements", $@"<ShowPlanXML xmlns=""{ns}"" Version=""1.5"" Build=""16.0.4275.2""><BatchSequence><Batch><Statements>
  <StmtSimple StatementText=""SELECT 1"" StatementId=""1"" StatementType=""SELECT"" StatementSubTreeCost=""0.1""><QueryPlan><RelOp NodeId=""0"" PhysicalOp=""Constant Scan"" LogicalOp=""Constant Scan"" EstimateRows=""1"" EstimatedTotalSubtreeCost=""0.1""><ConstantScan /></RelOp></QueryPlan></StmtSimple>
  <StmtSimple StatementText=""SELECT TOP 5 id FROM dbo.T"" StatementId=""2"" StatementType=""SELECT"" StatementSubTreeCost=""0.4""><QueryPlan><RelOp NodeId=""0"" PhysicalOp=""Top"" LogicalOp=""Top"" EstimateRows=""5"" EstimatedTotalSubtreeCost=""0.4""><Top /></RelOp></QueryPlan></StmtSimple>
</Statements></Batch></BatchSequence></ShowPlanXML>");
        yield return ("inline: NoJoinPredicate", $@"<ShowPlanXML xmlns=""{ns}"" Version=""1.5"" Build=""16.0.4275.2""><BatchSequence><Batch><Statements>
    <StmtSimple StatementText=""SELECT 1"" StatementId=""1"" StatementCompId=""1"" StatementType=""SELECT"" StatementSubTreeCost=""0.5"">
      <QueryPlan CachedPlanSize=""16""><RelOp NodeId=""0"" PhysicalOp=""Nested Loops"" LogicalOp=""Inner Join"" EstimateRows=""10"" EstimatedTotalSubtreeCost=""0.5""><Warnings NoJoinPredicate=""true"" /><NestedLoops Optimized=""0"" /></RelOp></QueryPlan>
    </StmtSimple></Statements></Batch></BatchSequence></ShowPlanXML>");
        yield return ("inline: SYNTHETIC wrappers and a missing NodeId", $@"<ShowPlanXML xmlns=""{ns}"" Version=""1.5"" Build=""16.0.4275.2""><BatchSequence><Batch><Statements>
    <StmtSimple StatementText=""SELECT 1"" StatementId=""1"" StatementType=""SELECT"" StatementSubTreeCost=""1"">
      <QueryPlan><RelOp NodeId=""0"" PhysicalOp=""Concatenation"" LogicalOp=""Concatenation"" EstimateRows=""3"" EstimatedTotalSubtreeCost=""1""><OutputList /><Concat>
        <DefinedValues />
        <RelOp NodeId=""1"" PhysicalOp=""Constant Scan"" LogicalOp=""Constant Scan"" EstimateRows=""1"" EstimatedTotalSubtreeCost=""0.1""><ConstantScan /></RelOp>
        <RelOp NodeId=""2"" PhysicalOp=""Nested Loops"" LogicalOp=""Inner Join"" EstimateRows=""1"" EstimatedTotalSubtreeCost=""0.5""><NestedLoops Optimized=""0"">
          <RelOp NodeId=""3"" PhysicalOp=""Constant Scan"" LogicalOp=""Constant Scan"" EstimateRows=""1"" EstimatedTotalSubtreeCost=""0.1""><ConstantScan /></RelOp>
          <RelOp PhysicalOp=""Constant Scan"" LogicalOp=""Constant Scan"" EstimateRows=""1"" EstimatedTotalSubtreeCost=""0.1""><ConstantScan /></RelOp>
        </NestedLoops></RelOp>
        <RelOp NodeId=""5"" PhysicalOp=""Constant Scan"" LogicalOp=""Constant Scan"" EstimateRows=""1"" EstimatedTotalSubtreeCost=""0.1""><ConstantScan /></RelOp>
      </Concat></RelOp></QueryPlan>
    </StmtSimple></Statements></Batch></BatchSequence></ShowPlanXML>");
    }

    private static IEnumerable<(string Name, string Xml)> AllFixturePlans()
    {
        var fixtures = Path.Combine(RawPassedScan.RepoRoot().FullName, "Tests", "SQLTriage.Tests", "Fixtures");
        foreach (var dir in new[] { "plans", "PlanProbe" })
            foreach (var f in Directory.EnumerateFiles(Path.Combine(fixtures, dir), "*.sqlplan").OrderBy(f => f, StringComparer.Ordinal))
                yield return ($"{dir}/{Path.GetFileName(f)}", File.ReadAllText(f));
        foreach (var p in InlinePlans()) yield return p;
    }

    [Fact]
    public void Every_fixture_plan_parses_to_the_recursive_pre_order_nodes_and_edges()
    {
        var self = ParserSelfCalls();
        _out.WriteLine(self.Count == 0 ? "parser: no self-call" : "parser self-calls: " + string.Join(", ", self));

        var failures = new List<string>();
        int plans = 0, graphsChecked = 0;
        foreach (var (name, xml) in AllFixturePlans())
        {
            plans++;
            var doc = XDocument.Parse(xml.TrimStart('﻿', '￾', '\u0000'));
            var expected = doc.Descendants().Where(e => e.Name.LocalName == "QueryPlan")
                .Select(qp => qp.Elements().FirstOrDefault(e => e.Name.LocalName == "RelOp"))
                .Where(r => r != null)
                .Select(r =>
                {
                    var ids = new List<int>();
                    var edges = new List<(int Source, int Target)>();
                    OracleWalk(r!, -1, ids, edges);
                    return (Ids: ids, Edges: edges);
                })
                .ToList();

            var cursor = 0;
            var checkedHere = 0;
            foreach (var graph in ExecutionPlanParser.ParseStatements(xml))
            {
                if (graph.Nodes.Count <= 1) continue;   // no operator tree (SELECT root only, or empty)
                var ids = graph.Nodes.Skip(1).Select(n => n.Id).ToList();
                var edges = graph.Edges.Select(e => (Source: e.Source, Target: e.Target)).ToList();
                if (graph.Nodes[0].Id != -1) failures.Add($"{name} statement {graph.StatementNumber}: first node is {graph.Nodes[0].Id}, not the SELECT root -1");
                var match = -1;
                for (var k = cursor; k < expected.Count && match < 0; k++)
                    if (expected[k].Ids.SequenceEqual(ids) && expected[k].Edges.SequenceEqual(edges)) match = k;
                if (match < 0)
                {
                    failures.Add($"{name} statement {graph.StatementNumber}: nodes [{string.Join(",", ids)}] edges [{string.Join(" ", edges.Select(e => $"{e.Source}>{e.Target}"))}] match no remaining pre-order walk");
                    continue;
                }
                cursor = match + 1;
                checkedHere++;
            }
            _out.WriteLine($"{name}: {checkedHere} statement graph(s) equal the recursive pre-order walk");
            if (checkedHere == 0) failures.Add($"{name}: no statement graph with operators was checked");
            graphsChecked += checkedHere;
        }

        Assert.True(plans >= 15, $"control: expected the 12 fixture files and 3 inline plans, read {plans}");
        Assert.True(failures.Count == 0, string.Join(Environment.NewLine, failures));
        _out.WriteLine($"{plans} plans, {graphsChecked} statement graphs checked");
    }

    // ── Local cost: the lookups give the costs of the per-node scan (G8) ──────────────────────────────────────────────

    /// <summary>G8 (lane bundle-code-hotspots-and-plan-viewer): the local-cost pass looks children up by Source and nodes
    /// by Id once, where it scanned every edge and node per node (quadratic in the plan's size). Every node of every
    /// fixture plan carries the IDENTICAL LocalCost and LocalCostPercentage the scan gives: the scan is copied here and
    /// run over the parsed graph (the SELECT root, Nodes[0], carries the statement's cost the pass divides by).</summary>
    [Fact]
    public void Every_fixture_plan_has_the_local_costs_of_the_per_node_scan()
    {
        var failures = new List<string>();
        int plans = 0, graphs = 0, nodes = 0;
        foreach (var (name, xml) in AllFixturePlans())
        {
            plans++;
            foreach (var graph in ExecutionPlanParser.ParseStatements(xml))
            {
                if (graph.Nodes.Count <= 1 || graph.Nodes[0].Id != -1) continue;
                graphs++;
                var rootCost = graph.Nodes[0].SubTreeCost;
                foreach (var node in graph.Nodes)
                {
                    // The pass before G8, copied: every edge and every node scanned per node.
                    double childCostSum = 0.0;
                    foreach (var edge in graph.Edges.Where(e => e.Source == node.Id))
                    {
                        var childNode = graph.Nodes.FirstOrDefault(n => n.Id == edge.Target);
                        if (childNode != null) childCostSum += childNode.SubTreeCost;
                    }
                    var local = Math.Max(node.SubTreeCost - childCostSum, 0.0);
                    var pct = rootCost > 0 ? local / rootCost * 100.0 : 0.0;
                    nodes++;
                    if (!local.Equals(node.LocalCost) || !pct.Equals(node.LocalCostPercentage))
                        failures.Add($"{name} statement {graph.StatementNumber} node {node.Id}: parsed {node.LocalCost:R} ({node.LocalCostPercentage:R}%), scan {local:R} ({pct:R}%)");
                }
            }
        }
        _out.WriteLine($"{plans} plans, {graphs} statement graphs, {nodes} nodes compared");
        Assert.True(plans >= 15 && nodes > plans, $"control: read {plans} plans and {nodes} nodes");
        Assert.True(failures.Count == 0, string.Join(Environment.NewLine, failures));
    }
}

/// <summary>Specimens for the self-call detector's control (never called): two that recurse, two that do not.</summary>
internal static class SelfCallSpecimens
{
    internal static int Direct(int n) => n <= 0 ? 0 : 1 + Direct(n - 1);

    internal static int ViaLambda(int n)
    {
        Func<int, int> step = k => k <= 0 ? 0 : 1 + ViaLambda(k - 1);
        return step(n);
    }

    internal static int LambdaNoRecursion(int n)
    {
        Func<int, int> twice = k => k * 2;
        return twice(n);
    }

    internal static IEnumerable<int> Iterator(int n)
    {
        for (var i = 0; i < n; i++) yield return i;
    }
}
