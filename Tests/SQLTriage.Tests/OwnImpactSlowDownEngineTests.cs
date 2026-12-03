/* In the name of God, the Merciful, the Compassionate */

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Data;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using SQLTriage.Data;
using SQLTriage.Data.Models;
using SQLTriage.Data.Services;
using Xunit;

namespace SQLTriage.Tests;

/// <summary>
/// Part G, brief 4.3 in the REAL alert cycle (<see cref="AlertEvaluationService.EvaluateAllAsync"/>), no server: the slow-down
/// skips a slowable pair on a slowed server on every second due cycle and records nothing for it, keeps every other pair's
/// cadence (urgent, held, time text; row S20), leaves a server that is not slowed alone, and never sends a skipped member's
/// query in a peer's batch (C1-07, row S25). The engine has no cycle clock (C2-16): each cycle is made due by clearing the
/// per-alert due clock, and the hours are marked with <see cref="OwnImpactGovernor.MarkSlowedForTests"/>.
/// </summary>
public sealed class OwnImpactSlowDownEngineTests
{
    private const string Slow = @"OWN-IMPACT-HARNESS\SLOWED";
    private const string Calm = @"OWN-IMPACT-HARNESS\CALM";

    private static OwnImpactGovernor SlowedGovernor(string server)
    {
        var g = new OwnImpactGovernor(NullLogger<OwnImpactGovernor>.Instance);
        var now = DateTime.UtcNow;
        for (var h = -1; h <= 2; h++) g.MarkSlowedForTests(server, now.AddHours(h));   // the cycles below fall inside these
        return g;
    }

    private static void MakeEveryAlertDue(AlertEvaluationService engine) =>
        ((System.Collections.IDictionary)typeof(AlertEvaluationService)
            .GetField("_lastDueCheck", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(engine)!).Clear();

    private static AlertDefinition Def(string id, Action<AlertDefinition>? shape = null)
    {
        var a = U3EngineHarness.Standard(id);
        a.Query = "SELECT 1 AS value -- " + id;
        shape?.Invoke(a);
        return a;
    }

    /// <summary>Section 8: a slowable pair on a slowed server runs on every second due cycle (run, skip, run, skip); the same
    /// alert on a server that is not slowed, and an urgent, a held and a time-text alert on the slowed server, run every cycle.
    /// The engine counts its skips.</summary>
    [Fact]
    public async Task A_slowable_pair_on_a_slowed_server_runs_every_second_due_cycle_and_the_rest_keep_their_rate()
    {
        var alerts = new[]
        {
            Def("oi_slowable"),
            Def("oi_urgent", a => a.CadenceTier = AlertCadence.Urgent),
            Def("oi_held", a => a.HoldSeconds = 120),
            Def("oi_window", a => a.Query = "SELECT COUNT(*) AS value FROM msdb.dbo.sysjobhistory WHERE run_date > DATEADD(hour, -1, GETDATE()) -- oi_window"),
        };
        using var h = new U3EngineHarness(new AlertGlobalDefaults(), U3EngineHarness.NoChannels(), alerts: alerts);
        var asked = new ConcurrentQueue<(string Id, string Server, int Cycle)>();
        var cycle = 0;
        var engine = h.NewEngineOverThisStore(h.ConnectionsFor(Slow, Calm), new U3CapturingLogger<AlertEvaluationService>(),
            ownImpact: SlowedGovernor(Slow));
        engine.DryRun = true;
        engine.StandardQueryOverrideForTests = (a, server) => { asked.Enqueue((a.Id, server, cycle)); return Task.FromResult<object?>(1.0); };
        using var engineScope = engine;

        for (cycle = 1; cycle <= 4; cycle++)
        {
            MakeEveryAlertDue(engine);
            await engine.EvaluateAllAsync().WaitAsync(TimeSpan.FromSeconds(30));
        }

        string Pattern(string id, string server) => string.Join(",", Enumerable.Range(1, 4)
            .Select(c => asked.Any(x => x.Id == id && x.Cycle == c && string.Equals(x.Server, server, StringComparison.OrdinalIgnoreCase)) ? "run" : "skip"));
        Assert.Equal("run,skip,run,skip", Pattern("oi_slowable", Slow));
        Assert.Equal("run,run,run,run", Pattern("oi_slowable", Calm));
        foreach (var id in new[] { "oi_urgent", "oi_held", "oi_window" })
            Assert.True(Pattern(id, Slow) == "run,run,run,run", id + " was skipped on the slowed server: " + Pattern(id, Slow));
        Assert.Equal(2, engine.OwnImpactSkippedPairs);
        Assert.Empty(engine.EvaluationFailures);   // a skip records nothing
    }

    /// <summary>A null governor (a host or a test that passes none) never skips.</summary>
    [Fact]
    public async Task Without_a_governor_nothing_is_skipped()
    {
        using var h = new U3EngineHarness(new AlertGlobalDefaults(), U3EngineHarness.NoChannels(), alerts: new[] { Def("oi_plain") });
        var engine = h.NewEngineOverThisStore(h.ConnectionsFor(Slow), new U3CapturingLogger<AlertEvaluationService>());
        engine.DryRun = true;
        var asked = 0;
        engine.StandardQueryOverrideForTests = (_, _) => { Interlocked.Increment(ref asked); return Task.FromResult<object?>(1.0); };
        using var engineScope = engine;
        for (var c = 0; c < 4; c++) { MakeEveryAlertDue(engine); await engine.EvaluateAllAsync().WaitAsync(TimeSpan.FromSeconds(30)); }
        Assert.Equal(4, asked);
        Assert.Equal(0, engine.OwnImpactSkippedPairs);
    }

    // ── S25 (C1-07): a skipped member is never sent in a peer's batch ───────────────────────────────────────────────────

    /// <summary>
    /// Row S25: group hadr-900 on a slowed server. Cycle 1 batches all three. Cycle 2 skips ag_sync_behind and ag_redo_queue
    /// (slowable, answered in a slowed hour) and ag_query_slowdown_primary (time text, never slowed) runs ALONE: fewer than two
    /// members are eligible, so the skipped queries are not sent. Cycle 3 batches the three again.
    /// </summary>
    [Fact]
    public async Task S25_a_skipped_member_is_not_sent_in_its_groups_batch()
    {
        var alerts = new[]
        {
            Def("ag_sync_behind", a => a.Query = "SELECT 15 AS value -- ag_sync_behind"),
            Def("ag_redo_queue", a => a.Query = "SELECT 15 AS value -- ag_redo_queue"),
            Def("ag_query_slowdown_primary", a => a.Query = "SELECT DATEDIFF(second, 0, 0) AS value -- ag_query_slowdown_primary"),
        };
        Assert.True(OwnImpactGovernor.IsSlowable(alerts[0]) && OwnImpactGovernor.IsSlowable(alerts[1]) && !OwnImpactGovernor.IsSlowable(alerts[2]),
            "HARNESS: the group's slowable split is not two and one");
        using var h = new U3EngineHarness(new AlertGlobalDefaults(), U3EngineHarness.NoChannels(), alerts: alerts);
        using var pool = new SqlConnectionPoolService(new ConfigurationBuilder().Build(), NullLogger<SqlConnectionPoolService>.Instance);
        pool.OpenOverrideForTests = (_, _) => Task.FromResult<IDbConnection>(new SqlConnection("Server=never-opened;"));
        var batches = new ConcurrentQueue<(int Cycle, IReadOnlyList<string> Ids)>();
        var singles = new ConcurrentQueue<(int Cycle, string Id)>();
        var cycle = 0;
        AlertQueryBudget.ExecuteOverrideForTests = a =>
        {
            if (a.BatchMembers is { } ids)
            {
                batches.Enqueue((cycle, ids.ToList()));
                var sets = new List<AlertBatchResultSet>();
                foreach (var id in ids)
                {
                    sets.Add(new AlertBatchResultSet(AlertQueryBudget.BatchMarkerColumn, new object?[] { "m", id }));
                    sets.Add(new AlertBatchResultSet("value", new object?[] { 1 }));
                }
                return Task.FromResult<object?>(sets);
            }
            singles.Enqueue((cycle, a.Sql.Substring(a.Sql.LastIndexOf("-- ", StringComparison.Ordinal) + 3).Trim()));
            return Task.FromResult<object?>(1);
        };
        try
        {
            var engine = h.NewEngineOverThisStore(h.ConnectionsFor(Slow), new U3CapturingLogger<AlertEvaluationService>(),
                pool: pool, ownImpact: SlowedGovernor(Slow));
            engine.DryRun = true;
            using var engineScope = engine;
            for (cycle = 1; cycle <= 3; cycle++)
            {
                MakeEveryAlertDue(engine);
                await engine.EvaluateAllAsync().WaitAsync(TimeSpan.FromSeconds(30));
            }

            Assert.Equal(new[] { 1, 3 }, batches.Select(b => b.Cycle).OrderBy(c => c));
            Assert.All(batches, b => Assert.Equal(alerts.Select(a => a.Id).OrderBy(x => x), b.Ids.OrderBy(x => x)));
            Assert.Equal(new[] { (2, "ag_query_slowdown_primary") }, singles.ToArray());
            Assert.Equal(2, engine.OwnImpactSkippedPairs);
        }
        finally
        {
            AlertQueryBudget.ExecuteOverrideForTests = null;
        }
    }
}
