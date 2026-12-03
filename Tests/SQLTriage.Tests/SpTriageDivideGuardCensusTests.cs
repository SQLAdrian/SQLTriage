/* In the name of God, the Merciful, the Compassionate */

#nullable enable

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Microsoft.SqlServer.TransactSql.ScriptDom;
using Xunit;
using Xunit.Abstractions;

namespace SQLTriage.Tests
{
    /// <summary>
    /// Invariant (lane bundle-sp-triage-and-alerts, member sp-triage-unit-labels-and-unguarded-divides-remaining, 2026-11-25):
    /// no division in a figure sp_triage prints can raise error 8134. Each divisor that can be 0 sits in NULLIF(divisor, 0),
    /// and the printed text says 0 or n/a where the divisor was 0 (an ISNULL around the converted figure), never a NULL that
    /// blanks the whole line. Error 8134 inside a section's TRY drops the whole section: PROVED live for the wait statistics
    /// step on a freshly started NEW2022 and OLD2017 (meta evidence/sp-triage-cpu-units-and-io-gb-2026-11-19/gate/).
    /// <para>THE SET, read from the ScriptDom tree of scripts/SQLDBA.ORG.sp_triage.sql (the GO batches parsed by
    /// <see cref="SpTriageHostCommandCensusTests.ParseBatches"/>, TSql160Parser): every Divide whose right operand, after
    /// parentheses, is (a) a window SUM(...) with any OVER clause, (b) the variable @minutesSinceRestart or
    /// @TotalIODailyWorkload, or (c) a SUM over num_of_reads or num_of_writes, or a sum of such SUMs. Each one is either
    /// NULLIF(..., 0) or on <see cref="Exempt"/> with a reason; every Exempt entry must still be found (the stale check).
    /// No count is pinned. This class replaces the brief's "R5" because SpTriageIoBytesAndCpuUnitCensusTests already has
    /// an R5 (executions/day).</para>
    /// <para>NAMED LIMITS. Dynamic SQL is a string literal to ScriptDom, so a divide written inside dynamic SQL is not seen
    /// (today: the index read-activity shares in section 7's dynamic text, which its WHERE ... &gt; 0 keeps from 0; brief
    /// row U11; and section 33's Trace Data Autogrowth %Change, NULLIF(MAX(CurrentFileSizeMB) - SUM(EventGrowthMB), 0), brief
    /// row U14 / fix row FR9). The ISNULL half of the invariant is not checked here; the lane's live proof and its review hold it.</para>
    /// </summary>
    public sealed class SpTriageDivideGuardCensusTests
    {
        private readonly ITestOutputHelper _out;
        public SpTriageDivideGuardCensusTests(ITestOutputHelper output) => _out = output;

        private static readonly string[] GuardedVariables = { "@minutesSinceRestart", "@TotalIODailyWorkload" };
        private static readonly string[] IoCounts = { "num_of_reads", "num_of_writes" };

        /// <summary>
        /// (the right operand's script text with all whitespace removed, why it may stay unguarded). Widening this is a ruling.
        /// </summary>
        internal static readonly (string Operand, string Reason)[] Exempt =
        {
            ("SUM(T2.[TotalIO])OVER()",
                "brief row U8 (section 14, each database's share of the I/O; four divides): ruled safe, no change, by lane "
                + "sp-triage-cpu-units-and-io-gb (2026-11-19); re-checked by lane bundle-sp-triage-and-alerts, not changed"),
            ("SUM(src.db_buffer_pages)OVER()",
                "brief row U8 (section 14, each database's share of the buffer pool): the same ruling"),
        };

        [Fact]
        public void Every_divisor_that_can_be_zero_is_guarded_by_nullif()
        {
            var text = File.ReadAllText(Path.Combine(RawPassedScan.RepoRoot().FullName, "scripts", "SQLDBA.ORG.sp_triage.sql"));
            var trees = SpTriageHostCommandCensusTests.ParseBatches(text, out var parseErrors);
            Assert.True(parseErrors == 0, "a census over a tree with parse errors can miss a site");
            var r = new Result();
            foreach (var tree in trees) Judge(SpTriageIoBytesAndCpuUnitCensusTests.Subtree(tree), r);
            foreach (var e in Exempt.Where(e => !r.ExemptHit.Contains(e.Operand)))
                r.Findings.Add($"Exempt entry {e.Operand} is no longer found; delete it");
            _out.WriteLine($"guarded divides: {r.Guarded}; exempt divides: {r.ExemptCount}");
            // Non-vacuity, not a pin: this lane guarded 28 divides (rows U1, U2, U4, U5, U7, U9, U10, U12, U13 and their
            // twins), beside section 14's two CPU shares guarded before it (SpTriageIoBytesAndCpuUnitCensusTests R6).
            Assert.True(r.Guarded >= 20, $"only {r.Guarded} guarded divides found; the walk is blind");
            Assert.True(r.Findings.Count == 0, string.Join(Environment.NewLine, r.Findings));
        }

        [Theory]
        [InlineData("SELECT 100.0 * x / SUM(x) OVER() FROM t", 1)]
        [InlineData("SELECT 100.0 * x / NULLIF(SUM(x) OVER(), 0) FROM t", 0)]
        [InlineData("SELECT x / (SUM(x) OVER (PARTITION BY y)) FROM t", 1)]
        [InlineData("SELECT x / NULLIF(SUM(x) OVER(), 1) FROM t", 1)]
        [InlineData("SELECT x / @minutesSinceRestart / 60000", 1)]
        [InlineData("SELECT x / NULLIF(@minutesSinceRestart, 0) / 60000", 0)]
        [InlineData("SELECT x / @TotalIODailyWorkload * 100", 1)]
        [InlineData("SELECT SUM(io_stall) / SUM(num_of_reads + num_of_writes) FROM s", 1)]
        [InlineData("SELECT SUM(io_stall) / (SUM(num_of_reads) + SUM(num_of_writes)) FROM s", 1)]
        [InlineData("SELECT SUM(io_stall) / NULLIF(SUM(num_of_reads) + SUM(num_of_writes), 0) FROM s", 0)]
        [InlineData("SELECT x / SUM(x) FROM t", 0)]
        [InlineData("SELECT io_stall / num_of_reads FROM s", 0)]
        public void The_classifier_flags_unguarded_divisors_of_the_named_shapes(string sql, int expectedFindings)
        {
            var fragment = new TSql160Parser(initialQuotedIdentifiers: true).Parse(new StringReader(sql), out var errors);
            Assert.Empty(errors);
            var r = new Result();
            Judge(SpTriageIoBytesAndCpuUnitCensusTests.Subtree(fragment), r);
            foreach (var f in r.Findings) _out.WriteLine(f);
            Assert.Equal(expectedFindings, r.Findings.Count);
        }

        private sealed class Result
        {
            public int Guarded;
            public int ExemptCount;
            public readonly List<string> Findings = new();
            public readonly HashSet<string> ExemptHit = new(StringComparer.Ordinal);
        }

        private static void Judge(List<TSqlFragment> nodes, Result r)
        {
            foreach (var b in nodes.OfType<BinaryExpression>().Where(b => b.BinaryExpressionType == BinaryExpressionType.Divide))
            {
                var right = SpTriageIoBytesAndCpuUnitCensusTests.Unwrap(b.SecondExpression);
                if (right is NullIfExpression n)
                {
                    if (Kind(n.FirstExpression) is not { } inner) continue;
                    if (SpTriageIoBytesAndCpuUnitCensusTests.IsNumber(n.SecondExpression, 0m)) r.Guarded++;
                    else r.Findings.Add($"batch line {b.StartLine}: a {inner} divisor sits in NULLIF but not NULLIF(..., 0)");
                    continue;
                }
                if (Kind(right) is not { } kind) continue;
                var operand = Text(right);
                if (Exempt.Any(e => e.Operand == operand)) { r.ExemptHit.Add(operand); r.ExemptCount++; continue; }
                r.Findings.Add($"batch line {b.StartLine}: a {kind} divisor [{operand}] can be 0 and is not NULLIF(..., 0); error 8134 "
                    + "would drop the whole section. Wrap it, and ISNULL the printed figure to '0' or 'n/a'.");
            }
        }

        /// <summary>The named divisor shapes, or null.</summary>
        private static string? Kind(ScalarExpression e)
        {
            var x = SpTriageIoBytesAndCpuUnitCensusTests.Unwrap(e);
            if (x is FunctionCall { CallTarget: null, OverClause: not null } w && IsSum(w)) return "window SUM";
            if (x is VariableReference v && GuardedVariables.Contains(v.Name, StringComparer.OrdinalIgnoreCase)) return "variable " + v.Name;
            if (IsIoCountSum(x)) return "SUM of I/O counts";
            return null;
        }

        private static bool IsSum(FunctionCall f) => string.Equals(f.FunctionName.Value, "SUM", StringComparison.OrdinalIgnoreCase);

        private static bool IsIoCountSum(ScalarExpression e)
        {
            var x = SpTriageIoBytesAndCpuUnitCensusTests.Unwrap(e);
            if (x is FunctionCall { CallTarget: null, OverClause: null } s && IsSum(s))
                return s.Parameters.Any(p => IoCounts.Any(c => SpTriageIoBytesAndCpuUnitCensusTests.Holds(p, c)));
            return x is BinaryExpression { BinaryExpressionType: BinaryExpressionType.Add } add
                && IsIoCountSum(add.FirstExpression) && IsIoCountSum(add.SecondExpression);
        }

        private static string Text(TSqlFragment f) =>
            string.Concat(f.ScriptTokenStream.Skip(f.FirstTokenIndex).Take(f.LastTokenIndex - f.FirstTokenIndex + 1)
                .Where(t => t.TokenType != TSqlTokenType.WhiteSpace).Select(t => t.Text));
    }
}
