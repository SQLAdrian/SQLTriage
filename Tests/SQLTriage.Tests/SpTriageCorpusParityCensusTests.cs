/* In the name of God, the Merciful, the Compassionate */

#nullable enable

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using FluentAssertions;
using Microsoft.SqlServer.TransactSql.ScriptDom;
using Xunit;

namespace SQLTriage.Tests
{
    /// <summary>
    /// Invariant (sp-triage-carries-the-core-checks, 2026-10-20): a check that exists both in SQLTriage's check library and
    /// in sp_triage exists ONCE in meaning, and sp_triage cites only "basic" library ids: ids whose public equivalent is a
    /// named sp_Blitz CheckID. <see cref="BasicPortedChecks"/> is that allow-list and the ONE id list: the runtime proof,
    /// the parity harness in the meta repo at tools/sp-triage/parity/Invoke-SpTriageCorpusParity.ps1, extracts its ids from
    /// this initializer and runs each library query and the matching sp_triage step on the same server. These rows read
    /// scripts/SQLDBA.ORG.sp_triage.sql and scripts/sp_Blitz.sql through ScriptDom (<see cref="SpTriageHostCommandCensusTests.ParseBatches"/>):
    /// (a) the library ids cited in string literals of INSERTs into #output_sqldba_org_sp_triage equal the allow-list;
    /// (b) each cites its own sp_Blitz CheckID, and that CheckID is one sp_Blitz.sql really sets or tests;
    /// (c) no literal in an output INSERT starts "sp_Blitz:" (the re-import writes that prefix inside dynamic SQL, which
    /// this walk cannot see), and every core Section starts "Core check: ";
    /// (d) the core-check SectionIDs are 3001-3011, each once, used by no other output INSERT, and no sp_Blitz CheckID;
    /// (e) every walk asserts it found its sites. Dynamic SQL text is a string to ScriptDom: a CheckID that sp_Blitz sets
    /// only inside dynamic SQL is not seen by row (d), which is why (b) also requires every cited CheckID to be found.
    /// </summary>
    public class SpTriageCorpusParityCensusTests
    {
        private const string OutputTable = "#output_sqldba_org_sp_triage";

        /// <summary>Library id -> public sp_Blitz CheckID. One entry per line, exactly this shape: the parity harness parses it.</summary>
        internal static readonly IReadOnlyDictionary<string, int> BasicPortedChecks = new Dictionary<string, int>(StringComparer.Ordinal)
        {
            { "SQLT-BLITZ-UNUSUAL-DATABASE-STATE", 102 },
            { "SQLT-BLITZ-DBCC-CHECKDB-NOT-PERFORMED-RECENTLY", 68 },
            { "SQLT-VA-PAGE-VERIFY-CHECKSUM", 14 },
            { "SQLT-BLITZ-AUTO-CLOSE", 12 },
            { "SQLT-BLITZ-AUTO-SHRINK", 13 },
            { "SQLT-BLITZ-QUERY-STORE-DISABLED", 163 },
            { "SQLT-BLITZ-GLOBAL-TRACE-FLAGS-ENABLED", 74 },
            { "SQLT-BLITZ-TDE-CERT-BACKUP", 119 },
            { "SQLT-BLITZ-BACKUP-ENCRYPTION-CERT-BACKUP", 202 },
            { "SQLT-BLITZ-MEMORY-DUMPS-HAVE-OCCURRED-SQLDUMP-FILES-PRESENT", 171 },
            { "SQLT-BLITZ-LINKED-SERVER-CONFIGURED", 49 },
        };

        private static readonly int[] CoreSectionIds = Enumerable.Range(3001, 11).ToArray();

        private static readonly Regex CitedId = new(@"\bSQLT-[A-Z0-9][A-Z0-9-]*", RegexOptions.CultureInvariant);

        private static readonly Regex CoreSection = new(
            @"^Core check: [^\[\]]+ \[(?<id>SQLT-[A-Z0-9-]+); public equivalent: sp_Blitz CheckID (?<cid>\d+)\]$",
            RegexOptions.CultureInvariant);

        private static string Read(string file) =>
            File.ReadAllText(Path.Combine(RawPassedScan.RepoRoot().FullName, "scripts", file));

        /// <summary>One INSERT into the output table: its string literals and the integer literals in its SectionID column.</summary>
        private sealed record OutputInsert(int Line, List<string> Literals, List<int> SectionIdLiterals)
        {
            public List<string> Ids => Literals.SelectMany(l => CitedId.Matches(l).Select(m => m.Value)).Distinct().ToList();
            public bool IsCore => Ids.Count > 0;
        }

        private static List<OutputInsert> OutputInserts()
        {
            var trees = SpTriageHostCommandCensusTests.ParseBatches(Read("SQLDBA.ORG.sp_triage.sql"), out var parseErrors);
            parseErrors.Should().Be(0, "a census over a tree with parse errors can miss a site");
            var v = new InsertWalker();
            foreach (var t in trees) t.Accept(v);
            v.Inserts.Should().NotBeEmpty("a census that finds no INSERT into " + OutputTable + " is green on nothing");
            return v.Inserts;
        }

        [Fact]
        public void A_cited_library_ids_equal_the_basic_allow_list()
        {
            var cited = OutputInserts().SelectMany(i => i.Ids).Distinct().OrderBy(x => x, StringComparer.Ordinal).ToList();
            cited.Should().BeEquivalentTo(BasicPortedChecks.Keys,
                "sp_triage may cite only basic library ids (a public sp_Blitz equivalent exists), and every allow-listed id must be ported");
        }

        [Fact]
        public void B_each_core_section_cites_its_own_sp_Blitz_CheckID_and_that_CheckID_exists()
        {
            var core = OutputInserts().Where(i => i.IsCore).ToList();
            core.Should().HaveCount(BasicPortedChecks.Count, "one summary-and-object INSERT per ported step");
            var blitz = SpBlitzCheckIds();
            foreach (var ins in core)
            {
                var sections = ins.Literals.Select(l => CoreSection.Match(l)).Where(m => m.Success).ToList();
                sections.Should().ContainSingle($"the core INSERT at line {ins.Line} carries ONE Section literal of the form "
                    + "'Core check: <title> [<id>; public equivalent: sp_Blitz CheckID <n>]'");
                var id = sections[0].Groups["id"].Value;
                var cid = int.Parse(sections[0].Groups["cid"].Value);
                BasicPortedChecks.Should().ContainKey(id);
                cid.Should().Be(BasicPortedChecks[id], $"line {ins.Line} must cite the CheckID the allow-list pairs with {id}");
                blitz.Should().Contain(cid, $"CheckID {cid} (line {ins.Line}) must be a CheckID scripts/sp_Blitz.sql really sets or tests");
            }
        }

        [Fact]
        public void C_no_core_section_starts_with_the_sp_Blitz_prefix()
        {
            var inserts = OutputInserts();
            var prefixed = inserts.Where(i => i.Literals.Any(l => l.StartsWith("sp_Blitz:", StringComparison.OrdinalIgnoreCase))).ToList();
            prefixed.Should().BeEmpty("measured 2026-10-20: no T-SQL literal in an output INSERT starts 'sp_Blitz:' (the re-import "
                + "builds that prefix inside its dynamic SQL), so a core check's Section never does either; lines: "
                + string.Join(", ", prefixed.Select(p => p.Line)));
            var core = inserts.Where(i => i.IsCore).ToList();
            core.Should().NotBeEmpty();
            core.SelectMany(i => i.Literals.Where(l => CitedId.IsMatch(l)))
                .Should().OnlyContain(l => l.StartsWith("Core check: ", StringComparison.Ordinal), "every core Section starts 'Core check: '");
        }

        [Fact]
        public void D_core_SectionIDs_are_3001_to_3011_unique_unused_elsewhere_and_not_sp_Blitz_CheckIDs()
        {
            var inserts = OutputInserts();
            var core = inserts.Where(i => i.IsCore).ToList();
            core.Should().NotBeEmpty();
            var coreIds = core.SelectMany(i => i.SectionIdLiterals).ToList();
            coreIds.Should().HaveCount(core.Count, "each core INSERT writes ONE integer-literal SectionID");
            coreIds.Should().OnlyHaveUniqueItems();
            coreIds.Should().BeEquivalentTo(CoreSectionIds);
            var others = inserts.Where(i => !i.IsCore).SelectMany(i => i.SectionIdLiterals).ToList();
            others.Should().NotBeEmpty("the walk must find the SectionIDs of the existing steps too");
            others.Intersect(CoreSectionIds).Should().BeEmpty("SectionIDs 3001-3011 belong to the core checks only");
            var blitz = SpBlitzCheckIds();
            blitz.Intersect(CoreSectionIds).Should().BeEmpty("a core SectionID must not collide with an sp_Blitz CheckID");
        }

        /// <summary>
        /// The CheckIDs scripts/sp_Blitz.sql sets or tests, read from its tree: <c>n AS CheckID</c>, <c>CheckID = n</c>,
        /// and an integer literal in the CheckID column of an INSERT. Asserts it found the bulk of them.
        /// </summary>
        private static HashSet<int> SpBlitzCheckIds()
        {
            var trees = SpTriageHostCommandCensusTests.ParseBatches(Read("sp_Blitz.sql"), out var parseErrors);
            parseErrors.Should().Be(0, "a CheckID census over a tree with parse errors can miss a collision");
            var v = new CheckIdWalker();
            foreach (var t in trees) t.Accept(v);
            v.Ids.Count.Should().BeGreaterThan(150, "measured 2026-10-20: sp_Blitz.sql sets or tests well over 150 CheckIDs");
            return v.Ids;
        }

        private static bool IsCheckIdColumn(ColumnReferenceExpression? c) =>
            c?.MultiPartIdentifier?.Identifiers.LastOrDefault()?.Value is string n && string.Equals(n, "CheckID", StringComparison.OrdinalIgnoreCase);

        private static int IndexWhere<T>(IList<T> list, Func<T, bool> p)
        {
            for (var k = 0; k < list.Count; k++) if (p(list[k])) return k;
            return -1;
        }

        private static int? IntLiteral(ScalarExpression? e) => e switch
        {
            IntegerLiteral i when int.TryParse(i.Value, out var n) => n,
            ParenthesisExpression p => IntLiteral(p.Expression),
            _ => null,
        };

        private sealed class CheckIdWalker : TSqlFragmentVisitor
        {
            public readonly HashSet<int> Ids = new();

            public override void ExplicitVisit(SelectScalarExpression node)
            {
                if (string.Equals(node.ColumnName?.Value, "CheckID", StringComparison.OrdinalIgnoreCase) && IntLiteral(node.Expression) is int n) Ids.Add(n);
                base.ExplicitVisit(node);
            }

            public override void ExplicitVisit(BooleanComparisonExpression node)
            {
                if (node.ComparisonType == BooleanComparisonType.Equals)
                {
                    if (IsCheckIdColumn(node.FirstExpression as ColumnReferenceExpression) && IntLiteral(node.SecondExpression) is int a) Ids.Add(a);
                    if (IsCheckIdColumn(node.SecondExpression as ColumnReferenceExpression) && IntLiteral(node.FirstExpression) is int b) Ids.Add(b);
                }
                base.ExplicitVisit(node);
            }

            public override void ExplicitVisit(InsertStatement node)
            {
                var cols = node.InsertSpecification?.Columns;
                var ix = cols is null ? -1 : IndexWhere(cols, IsCheckIdColumn);
                if (ix >= 0)
                    foreach (var e in ColumnValues(node.InsertSpecification!.InsertSource, ix))
                        if (IntLiteral(e) is int n) Ids.Add(n);
                base.ExplicitVisit(node);
            }
        }

        /// <summary>The expressions an INSERT source puts in column <paramref name="ix"/>: VALUES rows, or each SELECT of a UNION.</summary>
        private static IEnumerable<ScalarExpression?> ColumnValues(InsertSource? src, int ix)
        {
            switch (src)
            {
                case ValuesInsertSource v:
                    foreach (var row in v.RowValues)
                        if (ix < row.ColumnValues.Count) yield return row.ColumnValues[ix];
                    break;
                case SelectInsertSource s:
                    foreach (var q in QuerySpecs(s.Select))
                        if (ix < q.SelectElements.Count && q.SelectElements[ix] is SelectScalarExpression se) yield return se.Expression;
                    break;
            }
        }

        private static IEnumerable<QuerySpecification> QuerySpecs(QueryExpression? q)
        {
            switch (q)
            {
                case QuerySpecification qs: yield return qs; break;
                case QueryParenthesisExpression p: foreach (var x in QuerySpecs(p.QueryExpression)) yield return x; break;
                case BinaryQueryExpression b:
                    foreach (var x in QuerySpecs(b.FirstQueryExpression)) yield return x;
                    foreach (var x in QuerySpecs(b.SecondQueryExpression)) yield return x;
                    break;
            }
        }

        private sealed class InsertWalker : TSqlFragmentVisitor
        {
            public readonly List<OutputInsert> Inserts = new();

            public override void ExplicitVisit(InsertStatement node)
            {
                if (node.InsertSpecification?.Target is NamedTableReference t
                    && string.Equals(t.SchemaObject?.BaseIdentifier?.Value, OutputTable, StringComparison.OrdinalIgnoreCase))
                {
                    var lits = new LiteralWalker();
                    node.InsertSpecification.Accept(lits);
                    var sectionIds = new List<int>();
                    var ix = IndexWhere(node.InsertSpecification.Columns, c =>
                        c.MultiPartIdentifier?.Identifiers.LastOrDefault()?.Value is string n && string.Equals(n, "SectionID", StringComparison.OrdinalIgnoreCase));
                    if (ix >= 0)
                        foreach (var e in ColumnValues(node.InsertSpecification.InsertSource, ix))
                            if (IntLiteral(e) is int n) sectionIds.Add(n);
                    Inserts.Add(new OutputInsert(node.StartLine, lits.Values, sectionIds));
                }
                base.ExplicitVisit(node);
            }
        }

        private sealed class LiteralWalker : TSqlFragmentVisitor
        {
            public readonly List<string> Values = new();
            public override void ExplicitVisit(StringLiteral node) { Values.Add(node.Value); base.ExplicitVisit(node); }
        }
    }
}
