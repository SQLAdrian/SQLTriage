/* In the name of God, the Merciful, the Compassionate */

#nullable enable

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using FluentAssertions;
using Microsoft.SqlServer.TransactSql.ScriptDom;
using Xunit;

namespace SQLTriage.Tests
{
    /// <summary>
    /// Invariant (lane sp-triage-cpu-units-and-io-gb, 2026-11-19): every figure sp_triage prints carries the unit its source
    /// column is measured in, and every "GB" figure is computed from a byte counter, never from an operation count times an
    /// assumed page size. One IO in sys.dm_io_virtual_file_stats is not one 8 KB page (read-ahead and log writes are larger),
    /// and total_worker_time / total_elapsed_time are microseconds.
    /// STRUCTURE: these rows walk the ScriptDom tree of scripts/SQLDBA.ORG.sp_triage.sql (the parse of
    /// <see cref="SpTriageHostCommandCensusTests.ParseBatches"/>, TSql160Parser over the GO batches), never its characters.
    /// Every row that can be green on nothing also asserts it FOUND its sites. Dynamic SQL text is a string to ScriptDom, so
    /// an expression written inside dynamic SQL is not seen here.
    /// </summary>
    public class SpTriageIoBytesAndCpuUnitCensusTests
    {
        private const string CpuAlias = "CPU_Time(us)";

        private static string ScriptPath() =>
            Path.Combine(RawPassedScan.RepoRoot().FullName, "scripts", "SQLDBA.ORG.sp_triage.sql");

        private sealed class AllNodes : TSqlFragmentVisitor
        {
            public readonly List<TSqlFragment> Nodes = new();
            public override void Visit(TSqlFragment node) { Nodes.Add(node); base.Visit(node); }
        }

        internal static List<TSqlFragment> Subtree(TSqlFragment f) { var v = new AllNodes(); f.Accept(v); return v.Nodes; }

        private static List<List<TSqlFragment>> Trees()
        {
            var trees = SpTriageHostCommandCensusTests.ParseBatches(File.ReadAllText(ScriptPath()), out var parseErrors);
            parseErrors.Should().Be(0, "a census over a tree with parse errors can miss a site");
            return trees.Select(Subtree).ToList();
        }

        internal static ScalarExpression Unwrap(ScalarExpression e)
        {
            while (e is ParenthesisExpression p) e = p.Expression;
            return e;
        }

        internal static bool IsNumber(ScalarExpression e, decimal value)
        {
            var u = Unwrap(e);
            var text = u is IntegerLiteral i ? i.Value : u is NumericLiteral n ? n.Value : null;
            return text is not null && decimal.TryParse(text, NumberStyles.Number, CultureInfo.InvariantCulture, out var d) && d == value;
        }

        private static bool IsColumn(TSqlFragment f, string name) =>
            f is ColumnReferenceExpression c && c.MultiPartIdentifier is { Count: > 0 } m
            && string.Equals(m.Identifiers[^1].Value, name, StringComparison.OrdinalIgnoreCase);

        internal static bool Holds(TSqlFragment f, string name) => Subtree(f).Any(n => IsColumn(n, name));

        private static bool IsSumOf(ScalarExpression e, string column) =>
            Unwrap(e) is FunctionCall { CallTarget: null } fc
            && string.Equals(fc.FunctionName.Value, "SUM", StringComparison.OrdinalIgnoreCase)
            && fc.Parameters.Count == 1 && IsColumn(Unwrap(fc.Parameters[0]), column);

        /// <summary>
        /// R1: no Multiply has a page-size literal (8 or 8192, Integer or Numeric: 8, 8.0, 8192, 8192.0) as one operand and a
        /// reference to num_of_reads or num_of_writes in the other operand's subtree: an IO count times a page size is not
        /// bytes. (Widened from the literal 8 alone by lane bundle-sp-triage-and-alerts, 2026-11-25: a count * 8192 passed.)
        /// </summary>
        [Fact]
        public void No_io_count_is_multiplied_by_8_to_make_bytes()
        {
            var offenders = new List<string>();
            foreach (var nodes in Trees())
                foreach (var b in nodes.OfType<BinaryExpression>().Where(MultipliesAnIoCountByAPageSize))
                    offenders.Add($"batch line {b.StartLine}");
            offenders.Should().BeEmpty("GB per day must come from num_of_bytes_read + num_of_bytes_written; one IO is not one 8 KB page. "
                + $"{offenders.Count} site(s): " + string.Join(" | ", offenders));
        }

        internal static bool MultipliesAnIoCountByAPageSize(BinaryExpression b)
        {
            if (b.BinaryExpressionType != BinaryExpressionType.Multiply) return false;
            static bool PageSize(ScalarExpression x) => IsNumber(x, 8m) || IsNumber(x, 8192m);
            static bool Counts(ScalarExpression x) => Holds(x, "num_of_reads") || Holds(x, "num_of_writes");
            return (PageSize(b.FirstExpression) && Counts(b.SecondExpression)) || (PageSize(b.SecondExpression) && Counts(b.FirstExpression));
        }

        [Theory]
        [InlineData("SELECT num_of_reads * 8 FROM s", true)]
        [InlineData("SELECT 8.0 * (num_of_reads + num_of_writes) FROM s", true)]
        [InlineData("SELECT num_of_writes * 8192 FROM s", true)]
        [InlineData("SELECT SUM(num_of_reads) * 8192.0 FROM s", true)]
        [InlineData("SELECT num_of_bytes_read * 8 FROM s", false)]
        [InlineData("SELECT num_of_reads * 4096 FROM s", false)]
        public void R1_flags_an_io_count_times_any_page_size_literal(string sql, bool flagged)
        {
            var fragment = new TSql160Parser(initialQuotedIdentifiers: true).Parse(new StringReader(sql), out var errors);
            errors.Should().BeEmpty();
            Subtree(fragment).OfType<BinaryExpression>().Any(MultipliesAnIoCountByAPageSize).Should().Be(flagged);
        }

        /// <summary>
        /// R2: the byte figures exist. A Divide whose right operand is the literal 1073741824.0 and whose left subtree reads
        /// BOTH num_of_bytes_read and num_of_bytes_written is one GB figure (the drive, file, database and server rows); at
        /// least 4 are found. Counting only Divides with that right operand keeps a nested Divide from counting twice.
        /// </summary>
        [Fact]
        public void The_gb_figures_divide_the_byte_counters()
        {
            var found = new List<string>();
            foreach (var nodes in Trees())
                foreach (var b in nodes.OfType<BinaryExpression>().Where(b => b.BinaryExpressionType == BinaryExpressionType.Divide))
                    if (Unwrap(b.SecondExpression) is NumericLiteral && IsNumber(b.SecondExpression, 1073741824m)
                        && Holds(b.FirstExpression, "num_of_bytes_read") && Holds(b.FirstExpression, "num_of_bytes_written"))
                        found.Add($"batch line {b.StartLine}");
            found.Count.Should().BeGreaterOrEqualTo(4, "the drive, file, database and server GB/day figures each divide the byte "
                + "counters by 1073741824.0; finding fewer means a figure lost its byte source or the walk is blind. Found: "
                + string.Join(" | ", found));
        }

        /// <summary>
        /// R3: every select-list item that is a bare SUM(total_worker_time) carries an alias naming its unit, (us)
        /// (microseconds); at least one is found.
        /// </summary>
        [Fact]
        public void Every_bare_worker_time_sum_is_aliased_in_microseconds()
        {
            var found = 0;
            var offenders = new List<string>();
            foreach (var nodes in Trees())
                foreach (var s in nodes.OfType<SelectScalarExpression>().Where(s => IsSumOf(s.Expression, "total_worker_time")))
                {
                    found++;
                    var alias = s.ColumnName?.Value;
                    if (alias is null || !alias.Contains("(us)", StringComparison.Ordinal))
                        offenders.Add($"batch line {s.StartLine}: alias '{alias ?? "<none>"}'");
                }
            found.Should().BeGreaterOrEqualTo(1, "section 14 sums total_worker_time per database; finding none means the walk is blind");
            offenders.Should().BeEmpty("total_worker_time is microseconds, so its alias must say (us). "
                + $"{offenders.Count} site(s): " + string.Join(" | ", offenders));
        }

        private static bool Inside(TSqlFragment inner, TSqlFragment outer) =>
            inner.StartOffset >= outer.StartOffset && inner.StartOffset + inner.FragmentLength <= outer.StartOffset + outer.FragmentLength;

        /// <summary>
        /// R4: every reference to [CPU_Time(us)] outside an ORDER BY (the alias definition is not a reference) is the direct
        /// left operand of a Divide. A Divide by 1000 (to milliseconds) is allowed only inside an operand of a Multiply by 100.0,
        /// that is inside a percentage share, where the unit cancels; every other reference divides by 1000000.0, so a printed
        /// CPU figure is seconds (the Details header says "CPU time(s)"). At least 3 references are found, at least 1 of them
        /// in seconds.
        /// </summary>
        [Fact]
        public void Every_microsecond_cpu_reference_is_divided_to_its_printed_unit()
        {
            var found = 0;
            var seconds = 0;
            var offenders = new List<string>();
            foreach (var nodes in Trees())
            {
                var orderBys = nodes.OfType<OrderByClause>().ToList();
                var divides = nodes.OfType<BinaryExpression>().Where(b => b.BinaryExpressionType == BinaryExpressionType.Divide).ToList();
                var shareOperands = nodes.OfType<BinaryExpression>().Where(b => b.BinaryExpressionType == BinaryExpressionType.Multiply)
                    .SelectMany(m => new[]
                    {
                        Unwrap(m.SecondExpression) is NumericLiteral && IsNumber(m.SecondExpression, 100m) ? m.FirstExpression : null,
                        Unwrap(m.FirstExpression) is NumericLiteral && IsNumber(m.FirstExpression, 100m) ? m.SecondExpression : null,
                    })
                    .Where(o => o is not null).Select(o => (TSqlFragment)o!).ToList();
                foreach (var r in nodes.Where(n => IsColumn(n, CpuAlias)))
                {
                    if (orderBys.Any(o => r.StartOffset >= o.StartOffset && r.StartOffset < o.StartOffset + o.FragmentLength)) continue;
                    found++;
                    var d = divides.FirstOrDefault(b => ReferenceEquals(Unwrap(b.FirstExpression), r));
                    if (d is not null && Unwrap(d.SecondExpression) is NumericLiteral && IsNumber(d.SecondExpression, 1000000m))
                        seconds++;
                    else if (d is not null && Unwrap(d.SecondExpression) is IntegerLiteral && IsNumber(d.SecondExpression, 1000m)
                        && shareOperands.Any(o => Inside(d, o)))
                        continue;
                    else
                        offenders.Add($"batch line {r.StartLine}");
                }
            }
            found.Should().BeGreaterOrEqualTo(3, "section 14 reads [CPU_Time(us)] in its two CPU shares and its Details print; "
                + "finding fewer means the walk is blind");
            seconds.Should().BeGreaterOrEqualTo(1, "the section 14 Details print shows CPU in seconds ([CPU_Time(us)] / 1000000.0); "
                + "finding none means that print lost its unit or the walk is blind");
            offenders.Should().BeEmpty("[CPU_Time(us)] is microseconds: a printed figure divides it by 1000000.0 (seconds); only a "
                + "percentage share (under * 100.0) may divide by 1000. " + $"{offenders.Count} site(s): " + string.Join(" | ", offenders));
        }

        /// <summary>
        /// R6: every windowed SUM(...) OVER() whose argument reads [CPU_Time(us)] is the first argument of NULLIF(..., 0). It is
        /// the denominator of a CPU share; when all cached CPU rounds to 0 ms an unguarded sum raises error 8134 and the CATCH
        /// drops the whole section. At least 2 are found (the Summary share and the Details share).
        /// </summary>
        [Fact]
        public void Every_cpu_share_denominator_is_guarded_by_nullif()
        {
            var found = 0;
            var offenders = new List<string>();
            foreach (var nodes in Trees())
            {
                var guarded = new HashSet<TSqlFragment>(nodes.OfType<NullIfExpression>().Where(n => IsNumber(n.SecondExpression, 0m))
                    .Select(n => (TSqlFragment)Unwrap(n.FirstExpression)), ReferenceEqualityComparer.Instance);
                foreach (var s in nodes.OfType<FunctionCall>().Where(f => f.CallTarget is null && f.OverClause is not null
                    && string.Equals(f.FunctionName.Value, "SUM", StringComparison.OrdinalIgnoreCase)
                    && f.Parameters.Any(p => Holds(p, CpuAlias))))
                {
                    found++;
                    if (!guarded.Contains(s)) offenders.Add($"batch line {s.StartLine}");
                }
            }
            found.Should().BeGreaterOrEqualTo(2, "section 14 divides by SUM([CPU_Time(us)]/1000) OVER() in its Summary and Details "
                + "shares; finding fewer means the walk is blind");
            offenders.Should().BeEmpty("a CPU share denominator is 0 when all cached CPU is under 1 ms; NULLIF(..., 0) keeps error 8134 "
                + "from dropping section 14. " + $"{offenders.Count} site(s): " + string.Join(" | ", offenders));
        }

        /// <summary>
        /// R7: the figure printed before ' (avg)' is seconds per execution. In the concatenation A + figure + ' (avg)...', a
        /// SUM(total_elapsed_time) inside the figure is the left operand of a Divide by 1000000.0 (microseconds to seconds), and
        /// that Divide is the left operand of a Divide whose right side reads SUM(execution_count). At least 1 is found.
        /// </summary>
        [Fact]
        public void The_average_time_figure_is_seconds_per_execution()
        {
            var found = 0;
            var offenders = new List<string>();
            foreach (var nodes in Trees())
            {
                var divides = nodes.OfType<BinaryExpression>().Where(b => b.BinaryExpressionType == BinaryExpressionType.Divide).ToList();
                foreach (var b in nodes.OfType<BinaryExpression>().Where(b => b.BinaryExpressionType == BinaryExpressionType.Add
                    && Unwrap(b.SecondExpression) is StringLiteral sl && sl.Value.StartsWith(" (avg)", StringComparison.Ordinal)))
                {
                    if (Unwrap(b.FirstExpression) is not BinaryExpression { BinaryExpressionType: BinaryExpressionType.Add } left)
                    {
                        offenders.Add($"batch line {b.StartLine}: ' (avg)' does not follow a concatenated figure");
                        continue;
                    }
                    foreach (var sum in Subtree(left.SecondExpression).OfType<ScalarExpression>().Where(e => e is FunctionCall && IsSumOf(e, "total_elapsed_time")))
                    {
                        found++;
                        var toSeconds = divides.FirstOrDefault(d => ReferenceEquals(Unwrap(d.FirstExpression), sum)
                            && Unwrap(d.SecondExpression) is NumericLiteral && IsNumber(d.SecondExpression, 1000000m));
                        var perExecution = toSeconds is null ? null : divides.FirstOrDefault(d => ReferenceEquals(Unwrap(d.FirstExpression), toSeconds)
                            && Subtree(d.SecondExpression).OfType<ScalarExpression>().Any(e => e is FunctionCall && IsSumOf(e, "execution_count")));
                        if (perExecution is null) offenders.Add($"batch line {sum.StartLine}");
                    }
                }
            }
            found.Should().BeGreaterOrEqualTo(1, "section 99 prints the average time from SUM(total_elapsed_time); finding none means the walk is blind");
            offenders.Should().BeEmpty("total_elapsed_time is microseconds summed over every execution: the average divides it by "
                + "1000000.0 (seconds) and then by SUM(execution_count). " + $"{offenders.Count} site(s): " + string.Join(" | ", offenders));
        }

        /// <summary>
        /// R5: the figure printed before ' executions/day' is a rate. In the concatenation A + figure + ' executions/day...',
        /// every SUM(execution_count) inside the figure is the direct left operand of a Divide (by the cache age in days);
        /// at least one is found.
        /// </summary>
        [Fact]
        public void The_executions_per_day_figure_divides_the_execution_count()
        {
            var found = 0;
            var offenders = new List<string>();
            foreach (var nodes in Trees())
            {
                var divideLefts = new HashSet<TSqlFragment>(nodes.OfType<BinaryExpression>()
                    .Where(b => b.BinaryExpressionType == BinaryExpressionType.Divide).Select(b => (TSqlFragment)b.FirstExpression),
                    ReferenceEqualityComparer.Instance);
                foreach (var b in nodes.OfType<BinaryExpression>().Where(b => b.BinaryExpressionType == BinaryExpressionType.Add
                    && Unwrap(b.SecondExpression) is StringLiteral sl && sl.Value.Contains("executions/day", StringComparison.Ordinal)))
                {
                    if (Unwrap(b.FirstExpression) is not BinaryExpression { BinaryExpressionType: BinaryExpressionType.Add } left)
                    {
                        offenders.Add($"batch line {b.StartLine}: ' executions/day' does not follow a concatenated figure");
                        continue;
                    }
                    foreach (var sum in Subtree(left.SecondExpression).OfType<ScalarExpression>().Where(e => e is FunctionCall && IsSumOf(e, "execution_count")))
                    {
                        found++;
                        if (!divideLefts.Contains(sum)) offenders.Add($"batch line {sum.StartLine}");
                    }
                }
            }
            found.Should().BeGreaterOrEqualTo(1, "section 99 prints executions/day from SUM(execution_count); finding none means the walk is blind");
            offenders.Should().BeEmpty("a per-day figure divides the count by the days it covers. "
                + $"{offenders.Count} site(s): " + string.Join(" | ", offenders));
        }
    }
}
