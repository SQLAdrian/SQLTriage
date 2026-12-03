/* In the name of God, the Merciful, the Compassionate */

// ── L1 stage B (lane service-first-U2, 2026-09-29): Page Life Expectancy only under page-read pressure ──
//
// reads (PAGEIOLATCH_*) in a 5-second window; otherwise the query returns NULL, which records no value.
// A low PLE on an idle instance is a counter, not a symptom. STRUCTURE: the EMBEDDED shipped body is
// parsed by ScriptDom's TSql160Parser and walked.
//
// PleWaitGateLiveTests runs the same shipped body on the real instances named by
// ALERTCORRECTNESS_LIVE_INSTANCES (read-only SELECTs and a WAITFOR) and is inert unless armed.

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.Data.SqlClient;
using Microsoft.SqlServer.TransactSql.ScriptDom;
using Xunit;
using Xunit.Abstractions;

namespace SQLTriage.Tests;

public sealed class PleWaitGateTests
{
    [Fact]
    public void TheShippedBodyReadsPleOnlyPastThePageReadWaitGate()
    {
        var a = AdaptiveTestHarness.ShippedAlert("page_life_expectancy");
        Assert.False(a.CanBaseline, "Q-d ruled: page_life_expectancy learns nothing");
        var script = LatencyMinimumIoTests.ParseShipped("page_life_expectancy");

        // The two readings of PAGEIOLATCH waits: LIKE N'PAGEIOLATCH[_]%' over sys.dm_os_wait_stats.
        var likes = new LikeCollector();
        script.Accept(likes);
        Assert.True(likes.Patterns.Count(p => p == "PAGEIOLATCH[_]%") >= 2,
            "the body must read PAGEIOLATCH waits before and after the window; LIKE patterns found: " + string.Join(", ", likes.Patterns));

        // The value column: CASE WHEN <delta> >= 2500 THEN (the counter) END, with no ELSE, so an idle window is NULL.
        var cols = new LatencyMinimumIoTests.ValueColumnCollector();
        script.Accept(cols);
        Assert.True(cols.ValueColumns.Count > 0, "HARNESS: no 'AS value' column");
        var value = cols.ValueColumns[^1];
        Assert.True(value is SearchedCaseExpression { ElseExpression: null } c
                    && c.WhenClauses.Count == 1
                    && c.WhenClauses[0].WhenExpression is BooleanComparisonExpression
                    {
                        ComparisonType: BooleanComparisonType.GreaterThanOrEqualTo,
                        FirstExpression: BinaryExpression { BinaryExpressionType: BinaryExpressionType.Subtract },
                        SecondExpression: IntegerLiteral { Value: "2500" },
                    },
            "the value column must be CASE WHEN <PAGEIOLATCH wait delta> >= 2500 THEN <PLE> END with no ELSE; found: "
            + LatencyMinimumIoTests.Text(value));
    }

    private sealed class LikeCollector : TSqlFragmentVisitor
    {
        public readonly List<string> Patterns = new();
        public override void Visit(LikePredicate node)
        {
            if (node.SecondExpression is StringLiteral s) Patterns.Add(s.Value);
        }
    }
}

public sealed class PleWaitGateLiveTests
{
    private readonly ITestOutputHelper _out;
    public PleWaitGateLiveTests(ITestOutputHelper output) => _out = output;

    /// <summary>On an idle lab instance the shipped PLE body returns NULL: no material page-read waiting.</summary>
    [LiveFact(AlertCorrectnessLive.InstancesVar)]
    public async Task OnAnIdleInstanceTheShippedBodyRecordsNoValue()
    {
        var sql = AdaptiveTestHarness.ShippedAlert("page_life_expectancy").Query;
        foreach (var instance in AlertCorrectnessLive.RequireInstances())
        {
            await using var conn = new SqlConnection(AlertCorrectnessLive.ConnectionString(instance));
            await conn.OpenAsync();
            await using var cmd = new SqlCommand(sql, conn) { CommandTimeout = 30 };
            var v = await cmd.ExecuteScalarAsync();
            _out.WriteLine($"{instance}: {(v is null || v is DBNull ? "NULL" : v)}");
            Assert.True(v is null || v is DBNull, $"{instance}: an idle instance must record no PLE value, got {v}");
        }
    }
}
