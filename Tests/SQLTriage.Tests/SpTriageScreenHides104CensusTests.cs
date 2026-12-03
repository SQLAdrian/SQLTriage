/* In the name of God, the Merciful, the Compassionate */

#nullable enable

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using FluentAssertions;
using Microsoft.SqlServer.TransactSql.ScriptDom;
using Xunit;

namespace SQLTriage.Tests
{
    /// <summary>
    /// Invariant 4 (lane sp-triage-perf-counter-summaries, stage S1, 2026-10-21; brief
    /// counter, about 2,100 rows a run) reaches the EXPORT TABLE in its old shape and NEVER the screen. Sections 120-123
    /// summarise it instead. Both halves are read from the syntax tree (ScriptDom, generation rule 2b):
    /// every client result set that reads <c>#output_sqldba_org_sp_triage</c> (the same definition of "client result set"
    /// as <see cref="SpTriageDbNameQuotingCensusTests"/>: a SELECT outside an INSERT, a cursor and <c>IF @Debug = 1</c>, not
    /// a variable assignment, not SELECT INTO) has a WHERE whose top-level AND chain holds <c>SectionID &lt;&gt; 104</c>
    /// (the column bare or inside ISNULL/COALESCE); and the section 104 INSERT still writes the
    /// <c>'[Object]:' ... ',[Counter]:'</c> Section text the app and the history read parse.
    /// What it CANNOT see: the TABLE export's INSERT is dynamic SQL text, which is not parsed; it must stay unfiltered, and
    /// the lane's live proof (104 rows in the scratch export table equal the DMV count) is the guard for that half.
    /// </summary>
    public class SpTriageScreenHides104CensusTests
    {
        private const string OutputTable = "#output_sqldba_org_sp_triage";

        private static string Script() =>
            File.ReadAllText(Path.Combine(RawPassedScan.RepoRoot().FullName, "scripts", "SQLDBA.ORG.sp_triage.sql"));

        private sealed class AllNodes : TSqlFragmentVisitor
        {
            public readonly List<TSqlFragment> Nodes = new();
            public override void Visit(TSqlFragment node) { Nodes.Add(node); base.Visit(node); }
        }

        private static bool Within(TSqlFragment outer, TSqlFragment inner) =>
            inner.StartOffset >= outer.StartOffset && inner.StartOffset + inner.FragmentLength <= outer.StartOffset + outer.FragmentLength;

        private static List<List<TSqlFragment>> Trees()
        {
            var trees = SpTriageHostCommandCensusTests.ParseBatches(Script(), out var parseErrors);
            parseErrors.Should().Be(0, "a census over a tree with parse errors can miss a site");
            return trees.Select(t => { var v = new AllNodes(); t.Accept(v); return v.Nodes; }).ToList();
        }

        /// <summary>The client result sets that read the output table, by the DbNameQuoting census's definition.</summary>
        private static List<(SelectStatement Select, List<TSqlFragment> Nodes)> ScreenSelects()
        {
            var found = new List<(SelectStatement, List<TSqlFragment>)>();
            foreach (var nodes in Trees())
            {
                var debugThen = nodes.OfType<IfStatement>()
                    .Where(i => i.Predicate is BooleanComparisonExpression { FirstExpression: VariableReference { Name: var n }, SecondExpression: IntegerLiteral { Value: "1" } }
                        && string.Equals(n, "@Debug", StringComparison.OrdinalIgnoreCase))
                    .Select(i => (TSqlFragment)i.ThenStatement).ToList();
                var containers = nodes.Where(n => n is InsertStatement || n is DeclareCursorStatement).ToList();
                foreach (var s in nodes.OfType<SelectStatement>())
                {
                    if (s.Into is not null) continue;
                    if (s.QueryExpression is QuerySpecification q && q.SelectElements.Count > 0 && q.SelectElements.All(e => e is SelectSetVariable)) continue;
                    if (containers.Any(c => Within(c, s)) || debugThen.Any(d => Within(d, s))) continue;
                    var reads = nodes.OfType<NamedTableReference>()
                        .Any(t => Within(s, t) && string.Equals(t.SchemaObject.BaseIdentifier.Value, OutputTable, StringComparison.OrdinalIgnoreCase));
                    if (reads) found.Add((s, nodes));
                }
            }
            return found;
        }

        /// <summary>The top-level AND chain of a WHERE: an OR anywhere above a conjunct would let 104 back through.</summary>
        private static IEnumerable<BooleanExpression> Conjuncts(BooleanExpression e)
        {
            switch (e)
            {
                case BooleanParenthesisExpression p:
                    foreach (var x in Conjuncts(p.Expression)) yield return x;
                    break;
                case BooleanBinaryExpression { BinaryExpressionType: BooleanBinaryExpressionType.And } b:
                    foreach (var x in Conjuncts(b.FirstExpression)) yield return x;
                    foreach (var x in Conjuncts(b.SecondExpression)) yield return x;
                    break;
                default:
                    yield return e;
                    break;
            }
        }

        private static bool IsSectionId(ScalarExpression e) => e switch
        {
            ColumnReferenceExpression c => string.Equals(c.MultiPartIdentifier?.Identifiers.LastOrDefault()?.Value, "SectionID", StringComparison.OrdinalIgnoreCase),
            ParenthesisExpression p => IsSectionId(p.Expression),
            CoalesceExpression co => co.Expressions.Count > 0 && IsSectionId(co.Expressions[0]),
            FunctionCall f => string.Equals(f.FunctionName.Value, "ISNULL", StringComparison.OrdinalIgnoreCase) && f.Parameters.Count == 2 && IsSectionId(f.Parameters[0]),
            _ => false,
        };

        private static bool Is104(ScalarExpression e) => e is IntegerLiteral { Value: "104" } || (e is ParenthesisExpression p && Is104(p.Expression));

        private static bool Excludes104(BooleanExpression e) =>
            e is BooleanComparisonExpression c
            && (c.ComparisonType == BooleanComparisonType.NotEqualToBrackets || c.ComparisonType == BooleanComparisonType.NotEqualToExclamation)
            && ((IsSectionId(c.FirstExpression) && Is104(c.SecondExpression)) || (Is104(c.FirstExpression) && IsSectionId(c.SecondExpression)));

        /// <summary>STRUCTURE: every screen SELECT of the output table carries SectionID &lt;&gt; 104 in its WHERE's AND chain.</summary>
        [Fact]
        public void Every_screen_select_of_the_output_table_hides_section_104()
        {
            var selects = ScreenSelects();
            selects.Should().NotBeEmpty("the screen output is a client result set; finding none means the walk is blind");
            var missing = selects
                .Where(x => x.Select.QueryExpression is not QuerySpecification q || q.WhereClause?.SearchCondition is null
                    || !Conjuncts(q.WhereClause.SearchCondition).Any(Excludes104))
                .Select(x => $"batch line {x.Select.StartLine}")
                .ToList();
            missing.Should().BeEmpty($"each of the {selects.Count} screen SELECTs of {OutputTable} must hide SectionID 104 "
                + "(WHERE ISNULL(T1.SectionID, -1) <> 104): the raw counters go to the export table only");
        }

        /// <summary>STRUCTURE: section 104's INSERT still writes SectionID 104 with the '[Object]:' ... ',[Counter]:' Section text.</summary>
        [Fact]
        public void Section_104_still_writes_the_old_section_shape()
        {
            var shapes = new List<int>();
            foreach (var nodes in Trees())
            {
                foreach (var ins in nodes.OfType<InsertStatement>())
                {
                    if (ins.InsertSpecification?.Target is not NamedTableReference t
                        || !string.Equals(t.SchemaObject?.BaseIdentifier?.Value, OutputTable, StringComparison.OrdinalIgnoreCase)) continue;
                    if (ins.InsertSpecification.InsertSource is not SelectInsertSource { Select: QuerySpecification q } || q.SelectElements.Count < 2) continue;
                    if (q.SelectElements[0] is not SelectScalarExpression { Expression: IntegerLiteral { Value: "104" } }) continue;
                    if (q.SelectElements[1] is not SelectScalarExpression second) continue;
                    var lits = nodes.OfType<StringLiteral>().Where(l => Within(second, l)).Select(l => l.Value).ToList();
                    if (lits.Contains("[Object]:") && lits.Contains(",[Counter]:") && q.FromClause is not null) shapes.Add(ins.StartLine);
                }
            }
            shapes.Should().ContainSingle("ONE INSERT writes the raw counters as '[Object]:'+object_name+',[Counter]:'+counter_name; "
                + "the export table's 104 rows keep that shape (invariant 4)");
        }
    }
}
