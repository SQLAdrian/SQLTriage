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
    /// Lane bundle-sp-triage-fixes-b (2026-10-26), member 5. Invariant: no RAISERROR in scripts/SQLDBA.ORG.sp_triage.sql takes
    /// text built at run time as its FORMAT string. RAISERROR (@msg, 0, 1) reads every % in @msg as a format code, so a
    /// database, object or error message holding a % printed garbage or (null); the 315 such sites became
    /// RAISERROR (N'%s', 0, 1, @msg) WITH NOWAIT. STRUCTURE (ScriptDom, the parse of
    /// <see cref="SpTriageHostCommandCensusTests"/>): every RaiseErrorStatement's first parameter is a string literal, or the
    /// constant NCHAR/CHAR of an integer literal that is not 37 (%). Dynamic SQL text is a string to ScriptDom and is not seen;
    /// the heap fix text's RAISERROR literal is quote- and %-doubled by member 4 and run by the lane's live harness.
    /// </summary>
    public class SpTriageRaiserrorCensusTests
    {
        private static string Script() =>
            File.ReadAllText(Path.Combine(RawPassedScan.RepoRoot().FullName, "scripts", "SQLDBA.ORG.sp_triage.sql"));

        private sealed class Walker : TSqlFragmentVisitor
        {
            public readonly List<RaiseErrorStatement> Found = new();
            public override void ExplicitVisit(RaiseErrorStatement node) { Found.Add(node); base.ExplicitVisit(node); }
        }

        private static bool ConstantFormat(ScalarExpression? e) => e switch
        {
            StringLiteral => true,
            FunctionCall f when (string.Equals(f.FunctionName.Value, "NCHAR", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(f.FunctionName.Value, "CHAR", StringComparison.OrdinalIgnoreCase))
                && f.Parameters.Count == 1 && f.Parameters[0] is IntegerLiteral { Value: var v } && v != "37" => true,
            _ => false,
        };

        [Fact]
        public void Every_raiserror_format_string_is_a_literal()
        {
            var trees = SpTriageHostCommandCensusTests.ParseBatches(Script(), out var parseErrors);
            parseErrors.Should().Be(0, "a census over a tree with parse errors can miss a site");
            var w = new Walker();
            foreach (var t in trees) t.Accept(w);
            w.Found.Count.Should().BeGreaterThan(400, "sp_triage prints hundreds of progress lines; finding few means the walk is blind");
            w.Found.Count(r => r.FirstParameter is StringLiteral { Value: "%s" } && r.OptionalParameters.Count == 1)
                .Should().BeGreaterThan(300, "the 315 rewritten sites print their text through N'%s'");
            w.Found.Where(r => !ConstantFormat(r.FirstParameter))
                .Select(r => $"batch line {r.StartLine}")
                .Should().BeEmpty("RAISERROR (@text, ...) reads every % in the text as a format code; write RAISERROR (N'%s', 0, 1, @text) WITH NOWAIT");
        }
    }
}
