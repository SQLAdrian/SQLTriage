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
/// THE BATCH IN THE CYCLE (lane bundle-alert-round-trips, member B, brief B-2/B-5, critic C5/C6/C16), no server. A whole
/// <see cref="AlertEvaluationService.EvaluateAllAsync"/> runs through the product's <see cref="SqlConnectionPoolService"/>
/// (its open seamed to hand out a never-opened connection, and counted) and <see cref="AlertQueryBudget"/> (its one seam
/// answering both the batch and any single query, and recording which it saw). The rules:
/// <list type="bullet">
/// <item>members of one group due together on one server make ONE batch on ONE rented connection, at any degree of alert
/// parallelism (critic C5: 1 and 4), and each is measured from it;</item>
/// <item>a member whose scope errored runs alone and fails there as it would alone, and its peers are still measured;</item>
/// <item>a batch that faults as a whole sends every member to run alone, each still measured (critic C6);</item>
/// <item>with <c>StandardQueryOverrideForTests</c> set there is no batch at all (critic C16);</item>
/// <item>a member with no due peer runs alone; one batch per server; a new cycle makes a new batch;</item>
/// <item>a failed rent of the batch's connection is every member's failed rent: one attempt, every member recorded failed
/// (the builder's choice, see AlertEvaluationService.TakeBatchedAnswerAsync).</item>
/// </list>
/// </summary>
public sealed class AlertBatchEngineTests
{
    private const string S1 = @"BATCH-HARNESS\SQL1";
    private const string S2 = @"BATCH-HARNESS\SQL2";
    private static readonly string[] Hadr60 = { "ag_failover", "ag_replica_unhealthy", "ag_estimated_data_loss" };

    private static AlertDefinition Def(string id)
    {
        var a = U3EngineHarness.Standard(id);
        a.Query = "SELECT 15 AS value -- " + id;
        return a;
    }

    private sealed class Rig : IDisposable
    {
        internal readonly U3EngineHarness H;
        internal readonly AlertEvaluationService Engine;
        internal readonly SqlConnectionPoolService Pool;
        internal int Rents;
        internal readonly ConcurrentQueue<IReadOnlyList<string>> Batches = new();
        internal readonly ConcurrentQueue<string> Singles = new();

        internal Rig(AlertDefinition[] alerts, int maxConcurrent = 4, string[]? servers = null, Func<string, CancellationToken, Task<IDbConnection>>? open = null)
        {
            H = new U3EngineHarness(new AlertGlobalDefaults(), U3EngineHarness.NoChannels(), alerts: alerts);
            Pool = new SqlConnectionPoolService(new ConfigurationBuilder().Build(), NullLogger<SqlConnectionPoolService>.Instance);
            Pool.OpenOverrideForTests = open ?? ((cs, _) => { Interlocked.Increment(ref Rents); return Task.FromResult<IDbConnection>(new SqlConnection("Server=never-opened;")); });
            var cfg = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["AlertEvaluation:MaxConcurrentAlerts"] = maxConcurrent.ToString(),
            }).Build();
            Engine = H.NewEngineOverThisStore(H.ConnectionsFor(servers ?? new[] { S1 }), new U3CapturingLogger<AlertEvaluationService>(),
                pool: Pool, configuration: cfg);
            Engine.DryRun = true;
        }

        /// <summary>The AlertQueryBudget seam: a batch is answered member by member by <paramref name="member"/> (a value,
        /// or an int error number for an ERROR marker), or as a whole by <paramref name="wholeBatch"/> when it is non-null;
        /// a single query by <paramref name="single"/> (a value or an exception).</summary>
        internal void Answer(Func<string, object?> member, Func<string, object?> single, object? wholeBatch = null)
        {
            AlertQueryBudget.ExecuteOverrideForTests = a =>
            {
                if (a.BatchMembers is { } ids)
                {
                    Batches.Enqueue(ids.ToList());
                    if (wholeBatch is Exception wx) return Task.FromException<object?>(wx);
                    var sets = new List<AlertBatchResultSet>();
                    foreach (var id in ids)
                    {
                        sets.Add(new AlertBatchResultSet(AlertQueryBudget.BatchMarkerColumn, new object?[] { "m", id }));
                        var v = member(id);
                        sets.Add(v is int err && err < 0
                            ? new AlertBatchResultSet(AlertQueryBudget.BatchMarkerColumn, new object?[] { "e", id, -err })
                            : new AlertBatchResultSet("value", new[] { v }));
                    }
                    return Task.FromResult<object?>(sets);
                }
                var sid = a.Sql.Substring(a.Sql.LastIndexOf("-- ", StringComparison.Ordinal) + 3).Trim();
                Singles.Enqueue(sid);
                var r = single(sid);
                return r is Exception ex ? Task.FromException<object?>(ex) : Task.FromResult(r);
            };
        }

        internal bool Measured(string id, string server = S1)
        {
            var f = typeof(AlertEvaluationService).GetField("_lastServerEvaluation", BindingFlags.Instance | BindingFlags.NonPublic)!;
            var d = (ConcurrentDictionary<string, DateTime>)f.GetValue(Engine)!;
            return d.ContainsKey(AlertEvaluationService.StateKey(id, server));
        }

        internal bool Failed(string id, string server = S1) =>
            Engine.EvaluationFailures.Any(x => x.AlertId == id && string.Equals(x.ServerName, server, StringComparison.OrdinalIgnoreCase));

        internal void ShiftDue(TimeSpan by)
        {
            var f = typeof(AlertEvaluationService).GetField("_lastDueCheck", BindingFlags.Instance | BindingFlags.NonPublic)!;
            var d = (ConcurrentDictionary<string, DateTime>)f.GetValue(Engine)!;
            foreach (var k in d.Keys.ToList()) d[k] = d[k] + by;
        }

        public void Dispose()
        {
            AlertQueryBudget.ExecuteOverrideForTests = null;
            try { Engine.Dispose(); } catch { /* best effort */ }
            Pool.Dispose();
            H.Dispose();
        }
    }

    [Theory]
    [InlineData(1)]
    [InlineData(4)]
    public async Task A_group_due_together_makes_one_batch_on_one_connection_at_any_parallelism(int maxConcurrent)
    {
        using var rig = new Rig(Hadr60.Select(Def).ToArray(), maxConcurrent);
        rig.Answer(_ => 15, _ => 15);
        await rig.Engine.EvaluateAllAsync().WaitAsync(TimeSpan.FromSeconds(30));

        var batch = Assert.Single(rig.Batches);
        Assert.Equal(Hadr60.OrderBy(x => x), batch.OrderBy(x => x));
        Assert.Empty(rig.Singles);
        Assert.Equal(1, rig.Rents);
        foreach (var id in Hadr60) Assert.True(rig.Measured(id), id + " was not measured from the batch");
        Assert.Equal(0, rig.Pool.TotalActiveConnections);
    }

    [Fact]
    public async Task A_member_whose_scope_errored_runs_alone_and_fails_there_and_its_peers_are_still_measured()
    {
        using var rig = new Rig(Hadr60.Select(Def).ToArray());
        rig.Answer(id => id == "ag_replica_unhealthy" ? -50000 : 15,
                   id => id == "ag_replica_unhealthy" ? ServerAnswerClassifierTests.MakeSqlException((50000, 16)) : 15);
        await rig.Engine.EvaluateAllAsync().WaitAsync(TimeSpan.FromSeconds(30));

        Assert.Single(rig.Batches);
        Assert.Equal(new[] { "ag_replica_unhealthy" }, rig.Singles.ToArray());   // only the errored member ran alone
        Assert.False(rig.Measured("ag_replica_unhealthy"));
        Assert.True(rig.Failed("ag_replica_unhealthy"), "the errored member must fail exactly as alone (a recorded failure), never read as a NULL");
        Assert.True(rig.Measured("ag_failover"));
        Assert.True(rig.Measured("ag_estimated_data_loss"));
        Assert.False(rig.Failed("ag_failover"));
        Assert.False(rig.Failed("ag_estimated_data_loss"));
    }

    [Fact]
    public async Task A_batch_that_times_out_sends_every_member_to_run_alone_and_each_is_measured()
    {
        using var rig = new Rig(Hadr60.Select(Def).ToArray());
        rig.Answer(_ => 15, _ => 15, wholeBatch: ServerAnswerClassifierTests.MakeSqlException((-2, 11)));
        await rig.Engine.EvaluateAllAsync().WaitAsync(TimeSpan.FromSeconds(30));

        Assert.Single(rig.Batches);
        Assert.Equal(Hadr60.OrderBy(x => x), rig.Singles.OrderBy(x => x));
        foreach (var id in Hadr60) { Assert.True(rig.Measured(id)); Assert.False(rig.Failed(id)); }
    }

    [Fact]
    public async Task With_the_standard_query_seam_set_there_is_no_batch()
    {
        using var rig = new Rig(Hadr60.Select(Def).ToArray());
        rig.Answer(_ => 15, _ => 15);
        var asked = new ConcurrentQueue<string>();
        rig.Engine.StandardQueryOverrideForTests = (a, _) => { asked.Enqueue(a.Id); return Task.FromResult<object?>(15); };
        await rig.Engine.EvaluateAllAsync().WaitAsync(TimeSpan.FromSeconds(30));

        Assert.Empty(rig.Batches);
        Assert.Empty(rig.Singles);
        Assert.Equal(Hadr60.OrderBy(x => x), asked.OrderBy(x => x));
        Assert.Equal(0, rig.Rents);
    }

    [Fact]
    public async Task A_member_with_no_due_peer_runs_alone()
    {
        var alerts = Hadr60.Select(Def).ToArray();
        alerts[1].Enabled = false;
        alerts[2].Enabled = false;
        using var rig = new Rig(alerts);
        rig.Answer(_ => 15, _ => 15);
        await rig.Engine.EvaluateAllAsync().WaitAsync(TimeSpan.FromSeconds(30));

        Assert.Empty(rig.Batches);
        Assert.Equal(new[] { "ag_failover" }, rig.Singles.ToArray());
        Assert.True(rig.Measured("ag_failover"));
    }

    [Fact]
    public async Task One_batch_per_server_and_a_new_cycle_makes_a_new_batch()
    {
        using var rig = new Rig(Hadr60.Select(Def).ToArray(), servers: new[] { S1, S2 });
        rig.Answer(_ => 15, _ => 15);
        await rig.Engine.EvaluateAllAsync().WaitAsync(TimeSpan.FromSeconds(30));
        Assert.Equal(2, rig.Batches.Count);
        Assert.Empty(rig.Singles);
        foreach (var id in Hadr60) { Assert.True(rig.Measured(id, S1)); Assert.True(rig.Measured(id, S2)); }

        rig.ShiftDue(TimeSpan.FromSeconds(-61));
        await rig.Engine.EvaluateAllAsync().WaitAsync(TimeSpan.FromSeconds(30));
        Assert.Equal(4, rig.Batches.Count);
        Assert.Empty(rig.Singles);
    }

    [Fact]
    public async Task A_failed_rent_of_the_batch_connection_is_every_members_failed_rent()
    {
        var attempts = 0;
        using var rig = new Rig(Hadr60.Select(Def).ToArray(), open: (_, _) =>
        {
            Interlocked.Increment(ref attempts);
            return Task.FromException<IDbConnection>(ServerAnswerClassifierTests.MakeSqlException((18456, 14)));
        });
        rig.Answer(_ => 15, _ => 15);
        await rig.Engine.EvaluateAllAsync().WaitAsync(TimeSpan.FromSeconds(30));

        Assert.Equal(1, attempts);
        Assert.Empty(rig.Batches);
        Assert.Empty(rig.Singles);
        foreach (var id in Hadr60) { Assert.False(rig.Measured(id)); Assert.True(rig.Failed(id), id + " must record the failed rent"); }
        Assert.Equal(0, rig.Pool.TotalActiveConnections);
    }
}
