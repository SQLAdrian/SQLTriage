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
    /// Invariant 2 (lane sp-triage-no-shell-skip, 2026-10-16): every sp_triage step either emits its rows or emits ONE
    /// "Could not run" output row (Severity 8) naming the step, the SQL error number when there is one, and the message
    /// (the row shape is run live by SpTriageCouldNotRunShapeLiveTests). ONE mechanism:
    /// the FIRST statement of every BEGIN CATCH that starts before the conversion point is an INSERT into
    /// <c>#sp_triage_skipped</c> using ERROR_NUMBER() and ERROR_MESSAGE(), and exactly ONE INSERT into
    /// <c>#output_sqldba_org_sp_triage</c> reads <c>#sp_triage_skipped</c> (the conversion). A CATCH after the
    /// conversion cannot reach the output and keeps its severity-0 RAISERROR; those are counted by tree position.
    /// The runtime proof (a seeded failure shows up as a Could not run row) is the lane's live L2/L3.
    /// </summary>
    public class SpTriageSkipRowCensusTests
    {
        private const string SkipTable = "#sp_triage_skipped";
        private const string OutputTable = "#output_sqldba_org_sp_triage";

        private static string Script() =>
            File.ReadAllText(Path.Combine(RawPassedScan.RepoRoot().FullName, "scripts", "SQLDBA.ORG.sp_triage.sql"));

        internal sealed record Census(
            List<(TryCatchStatement Node, int CatchLine, int CatchOffset)> Catches,
            List<InsertStatement> Conversions,
            List<CreateTableStatement> SkipTableCreates,
            int FirstTryOffset);

        internal static Census Take()
        {
            var trees = SpTriageHostCommandCensusTests.ParseBatches(Script(), out var parseErrors);
            parseErrors.Should().Be(0, "a census over a tree with parse errors can miss a CATCH");
            var v = new Walker();
            foreach (var t in trees) t.Accept(v);
            var catches = v.Tries.Select(t => (t, CatchToken(t).Line, CatchToken(t).Offset)).ToList();
            return new Census(catches, v.Conversions, v.Creates, v.Tries.Count == 0 ? -1 : v.Tries.Min(t => t.StartOffset));
        }

        /// <summary>The CATCH keyword of this TRY/CATCH: the first CATCH token after its last TRY statement.</summary>
        private static TSqlParserToken CatchToken(TryCatchStatement t)
        {
            var toks = t.ScriptTokenStream;
            var from = t.TryStatements.Statements.Count > 0 ? t.TryStatements.Statements[^1].LastTokenIndex + 1 : t.FirstTokenIndex;
            for (var k = from; k <= t.LastTokenIndex; k++)
                if (string.Equals(toks[k].Text, "CATCH", StringComparison.OrdinalIgnoreCase))
                    return toks[k];
            throw new InvalidOperationException($"no CATCH token for the TRY at line {t.StartLine}");
        }

        internal static bool IsSkipInsert(TSqlStatement? s)
        {
            if (s is not InsertStatement ins || !TargetIs(ins, SkipTable)) return false;
            var f = new FunctionNames();
            ins.InsertSpecification.InsertSource?.Accept(f);
            return f.Names.Contains("ERROR_NUMBER") && f.Names.Contains("ERROR_MESSAGE");
        }

        private static bool TargetIs(InsertStatement ins, string table) =>
            ins.InsertSpecification?.Target is NamedTableReference n
            && string.Equals(n.SchemaObject?.BaseIdentifier?.Value, table, StringComparison.OrdinalIgnoreCase);

        /// <summary>
        /// STRUCTURE (ScriptDom): every TRY/CATCH (nested included) whose CATCH starts before the conversion INSERT has a
        /// skip INSERT as the FIRST, top-level statement of its CATCH block: not under an IF, not inside a BEGIN...END.
        /// </summary>
        [Fact]
        public void Every_catch_before_the_conversion_records_a_skip_first()
        {
            var c = Take();
            c.Conversions.Should().ContainSingle("exactly ONE INSERT into " + OutputTable + " reads " + SkipTable
                + " (the one place the Could not run row format lives)");
            var conv = c.Conversions[0].StartOffset;

            var before = c.Catches.Where(x => x.CatchOffset < conv).ToList();
            before.Count.Should().BeGreaterThan(0, "a census that finds no CATCH is green on nothing");
            var missing = before
                .Where(x => !IsSkipInsert(x.Node.CatchStatements.Statements.FirstOrDefault()))
                .Select(x => $"CATCH at line {x.CatchLine}")
                .ToList();
            missing.Should().BeEmpty($"each of the {before.Count} CATCHes before the conversion must START with "
                + $"INSERT {SkipTable} (Step, ErrorNumber, ErrorMessage) VALUES (..., ERROR_NUMBER(), ERROR_MESSAGE()), "
                + "or its failure never reaches the client");
        }

        /// <summary>
        /// STRUCTURE (ScriptDom): the CATCHes AFTER the conversion (the hoisted xp_cmdshell restore, the export-table
        /// paths, the end-of-run restore, housekeeping) cannot reach the output. They are counted by tree position, not
        /// by a hand list, and none of them writes a skip row that would be silently lost.
        /// </summary>
        [Fact]
        public void Catches_after_the_conversion_are_counted_by_position_and_write_no_lost_skip()
        {
            var c = Take();
            var conv = c.Conversions.Single().StartOffset;
            var after = c.Catches.Where(x => x.CatchOffset > conv).ToList();
            after.Should().HaveCount(10, "measured 2026-10-16 from the tree (lane bundle-sp-triage-fixes-a), plus the output sanitise (2026-10-23), "
                + "plus the @Anonymise choke point (2026-11-28, lane bundle-client-run-scripts-and-client-asks: it runs after the "
                + "conversion on purpose, and its CATCH fails closed, emptying the output and writing ONE Anonymise failed row "
                + "instead of a skip row): "
                + "the hoisted restore (1), the control-character sanitise of the output table (1), the @Anonymise tokenising (1), the export table's "
                + "create, its ONE retention DELETE and column ALTER (3), the TABLE-output insert, the screen SELECT and its retry "
                + "without QueryPlan (3) and the end-of-run restore (1) sit after the conversion and keep "
                + "their severity-0 RAISERROR. A new CATCH there must be "
                + "looked at: its failure cannot become a Could not run row. Lines: "
                + string.Join(", ", after.Select(x => x.CatchLine)));
            var w = new Walker();
            foreach (var x in after) x.Node.CatchStatements.Accept(w);
            w.SkipInserts.Should().Be(0, "a skip row written after the conversion is lost without a trace");
        }

        /// <summary>STRUCTURE: the skip table is created before the first TRY, so the first CATCH can write to it.</summary>
        [Fact]
        public void The_skip_table_is_created_before_the_first_try()
        {
            var c = Take();
            c.SkipTableCreates.Should().ContainSingle();
            c.SkipTableCreates[0].StartOffset.Should().BeLessThan(c.FirstTryOffset);
        }

        private sealed class Walker : TSqlFragmentVisitor
        {
            public readonly List<TryCatchStatement> Tries = new();
            public readonly List<InsertStatement> Conversions = new();
            public readonly List<CreateTableStatement> Creates = new();
            public int SkipInserts;

            public override void ExplicitVisit(TryCatchStatement node) { Tries.Add(node); base.ExplicitVisit(node); }

            public override void ExplicitVisit(CreateTableStatement node)
            {
                if (string.Equals(node.SchemaObjectName?.BaseIdentifier?.Value, SkipTable, StringComparison.OrdinalIgnoreCase))
                    Creates.Add(node);
                base.ExplicitVisit(node);
            }

            public override void ExplicitVisit(InsertStatement node)
            {
                if (TargetIs(node, SkipTable)) SkipInserts++;
                if (TargetIs(node, OutputTable))
                {
                    var r = new TableNames();
                    node.InsertSpecification.InsertSource?.Accept(r);
                    if (r.Names.Contains(SkipTable, StringComparer.OrdinalIgnoreCase)) Conversions.Add(node);
                }
                base.ExplicitVisit(node);
            }
        }

        private sealed class TableNames : TSqlFragmentVisitor
        {
            public readonly List<string> Names = new();
            public override void ExplicitVisit(NamedTableReference node)
            {
                if (node.SchemaObject?.BaseIdentifier?.Value is string n) Names.Add(n);
                base.ExplicitVisit(node);
            }
        }

        private sealed class FunctionNames : TSqlFragmentVisitor
        {
            public readonly HashSet<string> Names = new(StringComparer.OrdinalIgnoreCase);
            public override void ExplicitVisit(FunctionCall node)
            {
                if (node.FunctionName?.Value is string n) Names.Add(n);
                base.ExplicitVisit(node);
            }
        }
    }
}
