/* In the name of God, the Merciful, the Compassionate */

// ── L1 stage B (lane service-first-U2, 2026-09-29): INV-D2, too few I/Os is no reading ─────────────
//
// The three windowed latency alerts divide the stall time that accrued in a 5-second window by the I/Os
// that completed in it. Before this lane the per-file gate was "more than 0" and the final SELECT wrapped
// the MAX in ISNULL(..., 0): one I/O was a reading, and NO I/O was a reading of 0 ms, which the learned
// baseline then learned as normal. INV-D2: a file counts only with at least N = 20 I/Os in the window, and
// when no file does, the alert records NO value (NULL), never a 0.
//
// STRUCTURE, not characters: each shipped body (the EMBEDDED catalogue, the bytes that install) is parsed
// by ScriptDom's TSql160Parser and the syntax tree is walked. The N here is the same N the live-pain-now
// analyzer uses per direction (PainNowAnalyzer.MinFileIosInWindow), so the two copies cannot drift.

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Microsoft.SqlServer.TransactSql.ScriptDom;
using SQLTriage.Data.Services;
using Xunit;

namespace SQLTriage.Tests;

public sealed class LatencyMinimumIoTests
{
    public static IEnumerable<object[]> Ids => new[]
    {
        new object[] { "disk_latency_read" }, new object[] { "disk_latency_write" }, new object[] { "io_stall_time" },
    };

    [Theory]
    [MemberData(nameof(Ids))]
    public void TheShippedBodyGatesEachFileAtNIosAndRecordsNoValueBelowIt(string id)
    {
        var script = ParseShipped(id);

        // 1. Every per-file CASE WHEN predicate is "<I/Os in the window> >= N", N = the analyzer's constant.
        var cases = new CaseCollector();
        script.Accept(cases);
        Assert.True(cases.WhenPredicates.Count > 0, $"{id}: HARNESS: no CASE WHEN predicate found in the shipped body");
        foreach (var p in cases.WhenPredicates)
        {
            Assert.True(p is BooleanComparisonExpression
            {
                ComparisonType: BooleanComparisonType.GreaterThanOrEqualTo,
                FirstExpression: BinaryExpression { BinaryExpressionType: BinaryExpressionType.Subtract },
                SecondExpression: IntegerLiteral lit,
            } && lit.Value == PainNowAnalyzer.MinFileIosInWindow.ToString(System.Globalization.CultureInfo.InvariantCulture),
                $"{id}: the per-file gate must read '<I/Os in the window> >= {PainNowAnalyzer.MinFileIosInWindow}' "
                + "(INV-D2, PainNowAnalyzer.MinFileIosInWindow); found: " + Text(p));
        }

        // 2. The value column of the final SELECT is the bare MAX: no ISNULL/COALESCE turns "no reading" into 0.
        var selects = new ValueColumnCollector();
        script.Accept(selects);
        Assert.True(selects.ValueColumns.Count > 0, $"{id}: HARNESS: no 'AS value' column found");
        var last = selects.ValueColumns[^1];
        Assert.True(last is FunctionCall { FunctionName.Value: var fn } && string.Equals(fn, "MAX", StringComparison.OrdinalIgnoreCase),
            $"{id}: the value column must be the bare MAX(...), so a window with too few I/Os records no value (INV-D2); found: {Text(last)}");
        var wrappers = new WrapperCollector();
        last.Accept(wrappers);
        Assert.True(wrappers.Found.Count == 0, $"{id}: the value column wraps its reading in {string.Join(", ", wrappers.Found)}");
    }

    internal static TSqlScript ParseShipped(string id)
    {
        var sql = AdaptiveTestHarness.ShippedAlert(id).Query;
        var script = AlertQueryCensusSource.Parse(sql, out var errors);
        Assert.True(script != null && errors.Count == 0, $"{id}: the shipped body does not parse: {AlertQueryCensusSource.DescribeParseErrors(errors)}");
        return script!;
    }

    internal static string Text(TSqlFragment f)
    {
        var sb = new System.Text.StringBuilder();
        for (var i = f.FirstTokenIndex; i <= f.LastTokenIndex && i >= 0; i++) sb.Append(f.ScriptTokenStream[i].Text);
        return sb.ToString();
    }

    private sealed class CaseCollector : TSqlFragmentVisitor
    {
        public readonly List<BooleanExpression> WhenPredicates = new();
        public override void Visit(SearchedWhenClause node) => WhenPredicates.Add(node.WhenExpression);
    }

    internal sealed class ValueColumnCollector : TSqlFragmentVisitor
    {
        public readonly List<ScalarExpression> ValueColumns = new();
        public override void Visit(SelectScalarExpression node)
        {
            if (string.Equals(node.ColumnName?.Value, "value", StringComparison.OrdinalIgnoreCase)) ValueColumns.Add(node.Expression);
        }
    }

    private sealed class WrapperCollector : TSqlFragmentVisitor
    {
        public readonly List<string> Found = new();
        public override void Visit(FunctionCall node)
        {
            if (string.Equals(node.FunctionName.Value, "ISNULL", StringComparison.OrdinalIgnoreCase)) Found.Add("ISNULL");
        }
        public override void Visit(CoalesceExpression node) => Found.Add("COALESCE");
    }
}
