/* In the name of God, the Merciful, the Compassionate */

//
// On the 2026-09-27 idle box two fixed-threshold alerts fired on nothing: AG Query Slowdown on Primary
// (4 Critical, 608,903 to 1,800,307 ms) and Long-Running Query (305 s, 3,602 s). Both were measurement
// defects, fixed in the shipped bodies:
//   - ag_query_slowdown_primary took DATEDIFF(last_commit_time, last_hardened_time), which grows on an idle
//     AG database and overflows int milliseconds (error 535) after about 24.8 days with no commit. It now
//     reads only databases with a commit in the last 5 minutes, and a non-HADR instance answers literal 0.
//   - long_running_query counted every request over session 50, background waits and its own included. It
//     now joins sys.dm_exec_sessions for user processes, excludes its own @@SPID and four background wait
//     types, and qualifies every column (the unqualified join is Msg 209, R4X-6).
//
// STRUCTURE, not characters: each EMBEDDED shipped body is parsed by ScriptDom's TSql160Parser and the
// syntax tree is walked.

using System;
using System.Collections.Generic;
using System.Linq;
using Microsoft.SqlServer.TransactSql.ScriptDom;
using Xunit;

namespace SQLTriage.Tests;

public sealed class IdleBoxDefinitionBodyTests
{
    [Fact]
    public void AgQuerySlowdown_boundsTheCommitWindow()
    {
        var script = LatencyMinimumIoTests.ParseShipped("ag_query_slowdown_primary");

        // The non-HADR branch: IF SERVERPROPERTY(N'IsHadrEnabled') = 0 BEGIN SELECT 0 AS value; RETURN; END
        var ifs = new Collector<IfStatement>();
        script.Accept(ifs);
        var hadr = ifs.Found.SingleOrDefault(i => LatencyMinimumIoTests.Text(i.Predicate).Contains("IsHadrEnabled", StringComparison.OrdinalIgnoreCase));
        Assert.True(hadr != null, "the body must branch on SERVERPROPERTY(N'IsHadrEnabled')");
        var branchCols = new LatencyMinimumIoTests.ValueColumnCollector();
        hadr!.ThenStatement.Accept(branchCols);
        Assert.True(branchCols.ValueColumns.Count == 1 && branchCols.ValueColumns[0] is IntegerLiteral { Value: "0" },
            "a non-HADR instance must answer literal 0, like the shipped branch always did");

        // The main SELECT's WHERE holds last_commit_time >= DATEADD(MINUTE, -5, ...).
        var cmps = new Collector<BooleanComparisonExpression>();
        script.Accept(cmps);
        Assert.True(cmps.Found.Any(c =>
                c.ComparisonType == BooleanComparisonType.GreaterThanOrEqualTo
                && c.FirstExpression is ColumnReferenceExpression col
                && string.Equals(col.MultiPartIdentifier.Identifiers[^1].Value, "last_commit_time", StringComparison.OrdinalIgnoreCase)
                && c.SecondExpression is FunctionCall { FunctionName.Value: var fn } f
                && string.Equals(fn, "DATEADD", StringComparison.OrdinalIgnoreCase)
                && f.Parameters.Count == 3
                && LatencyMinimumIoTests.Text(f.Parameters[0]).Equals("MINUTE", StringComparison.OrdinalIgnoreCase)
                && LatencyMinimumIoTests.Text(f.Parameters[1]).Replace(" ", "") == "-5"),
            "the main SELECT must read only databases with a commit in the last 5 minutes "
            + "(last_commit_time >= DATEADD(MINUTE, -5, GETDATE())): without it the difference grows on an idle AG "
            + "database and overflows after about 24.8 days (error 535)");
    }

    [Fact]
    public void LongRunningQuery_excludesOwnSessionAndBackgroundWaits()
    {
        var script = LatencyMinimumIoTests.ParseShipped("long_running_query");

        var specs = new Collector<QuerySpecification>();
        script.Accept(specs);
        var main = specs.Found.LastOrDefault(q => q.SelectElements.OfType<SelectScalarExpression>()
            .Any(e => string.Equals(e.ColumnName?.Value, "value", StringComparison.OrdinalIgnoreCase)));
        Assert.True(main != null, "HARNESS: no SELECT ... AS value in the shipped body");

        // Every column reference in the main SELECT is qualified (r. or s.): the join makes a bare name ambiguous (Msg 209).
        var cols = new Collector<ColumnReferenceExpression>();
        main!.Accept(cols);
        // ScriptDom parses a DATEDIFF/DATEADD datepart (SECOND) as a one-part column reference; it names no column.
        var calls = new Collector<FunctionCall>();
        main.Accept(calls);
        var dateparts = calls.Found.Where(f => f.FunctionName.Value.Equals("DATEDIFF", StringComparison.OrdinalIgnoreCase)
                                               || f.FunctionName.Value.Equals("DATEADD", StringComparison.OrdinalIgnoreCase))
            .Select(f => f.Parameters.FirstOrDefault()).OfType<ColumnReferenceExpression>().ToHashSet();
        var bare = cols.Found.Where(c => !dateparts.Contains(c) && c.ColumnType == ColumnType.Regular && c.MultiPartIdentifier?.Identifiers.Count < 2)
            .Select(c => LatencyMinimumIoTests.Text(c)).ToList();
        Assert.True(cols.Found.Count > 0 && bare.Count == 0, "every column must be qualified (Msg 209 otherwise); bare: " + string.Join(", ", bare));

        var where = main.WhereClause?.SearchCondition;
        Assert.True(where != null, "the main SELECT must have a WHERE clause");
        var cmps = new Collector<BooleanComparisonExpression>();
        where!.Accept(cmps);
        Assert.True(cmps.Found.Any(c => c.ComparisonType == BooleanComparisonType.NotEqualToBrackets
                                        && Tail(c.FirstExpression) == "session_id"
                                        && c.SecondExpression is GlobalVariableExpression { Name: var g }
                                        && string.Equals(g, "@@SPID", StringComparison.OrdinalIgnoreCase)),
            "the WHERE must exclude its own request: r.session_id <> @@SPID");
        Assert.True(cmps.Found.Any(c => c.ComparisonType == BooleanComparisonType.Equals
                                        && Tail(c.FirstExpression) == "is_user_process"
                                        && c.SecondExpression is IntegerLiteral { Value: "1" }),
            "the WHERE must keep user processes only: s.is_user_process = 1");

        var ins = new Collector<InPredicate>();
        where.Accept(ins);
        var waits = ins.Found.Where(p => p.NotDefined && LatencyMinimumIoTests.Text(p.Expression).Contains("wait_type", StringComparison.OrdinalIgnoreCase))
            .SelectMany(p => p.Values.OfType<StringLiteral>().Select(v => v.Value)).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var wanted = new[] { "WAITFOR", "BROKER_RECEIVE_WAITFOR", "SP_SERVER_DIAGNOSTICS_SLEEP", "XE_LIVE_TARGET_TVF" };
        var missing = wanted.Where(w => !waits.Contains(w)).ToList();
        Assert.True(missing.Count == 0, "the WHERE must exclude background waits with NOT IN over the wait type; missing: " + string.Join(", ", missing));
    }

    private static string Tail(ScalarExpression e) =>
        e is ColumnReferenceExpression c ? c.MultiPartIdentifier.Identifiers[^1].Value.ToLowerInvariant() : "";

    private sealed class Collector<T> : TSqlFragmentVisitor where T : TSqlFragment
    {
        public readonly List<T> Found = new();
        public override void Visit(TSqlFragment node) { if (node is T t) Found.Add(t); }
    }
}
