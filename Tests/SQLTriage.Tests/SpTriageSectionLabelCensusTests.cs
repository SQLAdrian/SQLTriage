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
    /// Lane bundle-sp-triage-fixes-b (2026-10-26), member 3: two structural censuses over scripts/SQLDBA.ORG.sp_triage.sql,
    /// on the parse of <see cref="SpTriageHostCommandCensusTests"/> (<c>ParseBatches</c>, TSql160Parser over the GO
    /// batches). Each walk asserts it FOUND its sites, because a census that matches nothing is green on nothing. Dynamic SQL
    /// text is a string to ScriptDom, so a header row written inside dynamic SQL is not seen here.
    /// </summary>
    public class SpTriageSectionLabelCensusTests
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

        private static string Text(TSqlFragment f) =>
            string.Concat(Enumerable.Range(f.FirstTokenIndex, f.LastTokenIndex - f.FirstTokenIndex + 1).Select(k => f.ScriptTokenStream[k].Text));

        /// <summary>
        /// SectionIDs that carry more than one header label ON PURPOSE, each with its reason. Measured from the tree on
        /// 2026-10-26 (dev f74a83de plus this lane). Ruling R6 of the lane's brief keeps the ids (no renumber: the report
        /// order and the deployed SQLDBA.ORG copy key on them). The brief named {8, 108}: 8 is NOT a duplicate under this
        /// census's definition, because its second label ('Log and VLF Checks') heads a column-header row whose Summary is
        /// '[DBName].[Comments]', not '------'. Every entry here must still BE a duplicate, or the test goes red.
        /// </summary>
        internal static readonly Dictionary<int, string> AllowedMultiLabelIds = new()
        {
            [0] = "the server-level notes bucket: the run stamp, worker threads, the Azure calculations and suspect pages each head their own rows",
            [1] = "the warnings bucket: two warning headers (CHECK SET, breaking database settings)",
            [108] = "two sub-sections share the id: 'Connections ports and IPs' and 'Server registry'",
        };

        /// <summary>
        /// Invariant (member 3, F20): each SectionID's header rows carry ONE label, except the ids listed with a reason.
        /// STRUCTURE: a header row is an INSERT into #output_sqldba_org_sp_triage (column list given) whose Summary element is
        /// the literal '------'. Rows are grouped by the SectionID element, which must be an IntegerLiteral. The label is the
        /// Section element: a StringLiteral, or a variable whose nearest preceding SET in the same batch assigns a
        /// StringLiteral; any other expression counts by its own text.
        /// </summary>
        [Fact]
        public void Each_section_id_has_one_header_label_except_the_listed_ones()
        {
            var headers = new List<(int Id, string Label, int Line)>();
            var offenders = new List<string>();
            foreach (var nodes in Trees())
            {
                var sets = nodes.OfType<SetVariableStatement>().ToList();
                foreach (var ins in nodes.OfType<InsertStatement>())
                {
                    if (ins.InsertSpecification?.Target is not NamedTableReference t
                        || !string.Equals(t.SchemaObject?.BaseIdentifier?.Value, OutputTable, StringComparison.OrdinalIgnoreCase)
                        || ins.InsertSpecification.Columns.Count == 0) continue;
                    var cols = ins.InsertSpecification.Columns.Select(c => c.MultiPartIdentifier.Identifiers[^1].Value).ToList();
                    List<ScalarExpression?>? values = ins.InsertSpecification.InsertSource switch
                    {
                        SelectInsertSource { Select: QuerySpecification q } => q.SelectElements.Select(e => (e as SelectScalarExpression)?.Expression).ToList(),
                        ValuesInsertSource { RowValues.Count: 1 } v => v.RowValues[0].ColumnValues.Select(e => (ScalarExpression?)e).ToList(),
                        _ => null,
                    };
                    if (values is null || values.Count != cols.Count) continue;
                    ScalarExpression? Col(string name)
                    {
                        var k = cols.FindIndex(c => string.Equals(c, name, StringComparison.OrdinalIgnoreCase));
                        return k < 0 ? null : values[k];
                    }
                    if (Col("Summary") is not StringLiteral { Value: "------" }) continue;
                    if (Col("SectionID") is not IntegerLiteral id)
                    {
                        offenders.Add($"header at batch line {ins.StartLine} has a SectionID that is not an integer literal");
                        continue;
                    }
                    var sec = Col("Section");
                    string label;
                    if (sec is StringLiteral sl) label = sl.Value;
                    else if (sec is VariableReference vr)
                    {
                        var set = sets.Where(s => string.Equals(s.Variable.Name, vr.Name, StringComparison.OrdinalIgnoreCase) && s.StartOffset < ins.StartOffset)
                            .OrderByDescending(s => s.StartOffset).FirstOrDefault();
                        label = set is null ? "<unset " + vr.Name + ">" : set.Expression is StringLiteral setLit ? setLit.Value : "<expr " + Text(set.Expression) + ">";
                    }
                    else label = sec is null ? "<no Section column>" : "<expr " + Text(sec) + ">";
                    headers.Add((int.Parse(id.Value), label, ins.StartLine));
                }
            }
            headers.Count.Should().BeGreaterThan(50, "sp_triage writes a '------' header row per section; finding few means the walk is blind");
            offenders.Should().BeEmpty();
            var multi = headers.GroupBy(h => h.Id).Where(g => g.Select(h => h.Label).Distinct(StringComparer.Ordinal).Count() > 1)
                .ToDictionary(g => g.Key, g => string.Join(" | ", g.Select(h => $"'{h.Label}' (batch line {h.Line})")));
            multi.Keys.Where(k => !AllowedMultiLabelIds.ContainsKey(k)).Select(k => $"SectionID {k}: {multi[k]}")
                .Should().BeEmpty("a SectionID whose header rows carry two labels merges two sections in the report; give the new section its own id");
            AllowedMultiLabelIds.Keys.Where(k => !multi.ContainsKey(k)).Select(k => $"SectionID {k}")
                .Should().BeEmpty("an allowlist entry that is no longer a duplicate is stale: delete it");
        }

        /// <summary>
        /// Invariant (member 3, F16): no code reads a per-database loop variable outside its loop. STRUCTURE: the loop
        /// variables are the targets of every SELECT @v = ... whose FROM reads the table variable @Databases inside a WHILE
        /// (the VLF loop and the per-database loop). Every reference to one of them sits inside a WHILE that assigns it that
        /// way. Born from the index-usage block, which ran once BEFORE the per-database loop on whatever @DatabaseName the VLF
        /// loop left behind. Declarations are not references; the cursor loops over @dbname use FETCH and are not covered.
        /// </summary>
        [Fact]
        public void No_per_database_loop_variable_is_read_outside_its_loop()
        {
            var loops = 0;
            var refsInLoops = 0;
            var offenders = new List<string>();
            var allVars = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var nodes in Trees())
            {
                var whiles = nodes.OfType<WhileStatement>().ToList();
                var assigned = new List<(WhileStatement W, string Var)>();
                foreach (var q in nodes.OfType<QuerySpecification>())
                {
                    if (q.SelectElements.Count == 0 || !q.SelectElements.All(e => e is SelectSetVariable) || q.FromClause is null) continue;
                    var readsDatabases = nodes.OfType<VariableTableReference>()
                        .Any(v => Within(q.FromClause, v) && string.Equals(v.Variable.Name, "@Databases", StringComparison.OrdinalIgnoreCase));
                    if (!readsDatabases) continue;
                    var w = whiles.Where(x => Within(x, q)).OrderBy(x => x.FragmentLength).FirstOrDefault();
                    if (w is null) continue;
                    foreach (var s in q.SelectElements.Cast<SelectSetVariable>()) assigned.Add((w, s.Variable.Name));
                }
                loops += assigned.Select(a => a.W).Distinct().Count();
                var vars = new HashSet<string>(assigned.Select(a => a.Var), StringComparer.OrdinalIgnoreCase);
                allVars.UnionWith(vars);
                foreach (var r in nodes.OfType<VariableReference>().Where(r => vars.Contains(r.Name)))
                {
                    if (assigned.Any(a => string.Equals(a.Var, r.Name, StringComparison.OrdinalIgnoreCase) && Within(a.W, r))) refsInLoops++;
                    else offenders.Add($"{r.Name} at batch line {r.StartLine}");
                }
            }
            loops.Should().BeGreaterOrEqualTo(2, "the VLF loop and the per-database loop both read @Databases; finding fewer means the walk is blind");
            allVars.Should().Contain("@DatabaseName");
            refsInLoops.Should().BeGreaterThan(50, "the per-database sections read @DatabaseName many times inside the loop");
            offenders.Should().BeEmpty("a loop variable read after its loop holds the LAST database the loop saw (or NULL), so that step runs on the wrong database");
        }
    }
}
