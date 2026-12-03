/* In the name of God, the Merciful, the Compassionate */

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Data.SqlClient;
using SQLTriage.Data.Services;
using Xunit;
using Xunit.Abstractions;

namespace SQLTriage.Tests;

/// <summary>
/// THE EQUIVALENCE PROOF (lane bundle-alert-round-trips, member B, brief B-4, critic C4/C11): <b>every alert returns the
/// same result batched or alone.</b> On a real server, every group of <see cref="AlertBatchGroups"/> runs with its SHIPPED
/// queries, each member ALONE through <see cref="AlertQueryBudget.ExecuteScalarAsync"/> and then all of them BATCHED through
/// <see cref="AlertQueryBudget.ExecuteBatchAsync"/>, on the same connection. Stable members must compare EQUAL (value and
/// type; a stable member that differs is re-run alone once, and the batched value must equal one of the two alone runs,
/// because a growth event or a service change can land between the runs). Time-varying members (listed in
/// <see cref="Varying"/>, each with its reason) compare TYPE and NULLNESS only, and the output names them.
///
/// <para>Then the error shapes of critic C4, as one synthetic batch (NEW2022 and OLD2017 only; it creates a #temp table):
/// a value then an error (two forms), an error on row 2, an error before any result (THROW 5000x, the G4 guards), no result
/// set, PRINT before the value, RETURN in the first branch, two result sets, a #temp table created by two members (scope
/// isolation), and a member that sets SERIALIZABLE followed by one that reads its own isolation level. Wherever ALONE
/// throws, the batched member must be "run alone" (so it throws the same way on the single path); wherever alone returns a
/// value, the batch must return the same.</para>
///
/// <para>INVOCATION: <c>SQLTRIAGE_LIVE_INSTANCE</c> = one or more of <c>lpc:MSI\NEW2022;lpc:MSI\OLD2017;lpc:MSI\AG2</c>
/// (AG2 runs the shipped groups only, reads only: both local instances have HADR off, so only AG2 exercises the real
/// dm_hadr_* branch, critic C11). Inside a build-mutex slot-1 window. Optional <c>SQLTRIAGE_BATCH_EQUIV_OUT</c>: a JSON
/// file to write the comparison to.</para>
/// </summary>
public sealed class AlertBatchEquivalenceLiveTests
{
    private const string InstanceVar = "SQLTRIAGE_LIVE_INSTANCE";
    private readonly ITestOutputHelper _out;
    public AlertBatchEquivalenceLiveTests(ITestOutputHelper output) => _out = output;

    /// <summary>Members whose value moves between two runs a few milliseconds apart, and why.</summary>
    private static readonly Dictionary<string, string> Varying = new(StringComparer.OrdinalIgnoreCase)
    {
        ["query_recompilations"] = "cumulative counter, moves with every recompile",
        ["page_splits"] = "cumulative counter, moves with every page split",
        ["buffer_cache_hit"] = "ratio of two live counters",
        ["tempdb_space_used"] = "tempdb allocation moves with any session's work",
        ["tempdb_version_store"] = "version store size moves with any snapshot work",
        ["ag_estimated_data_loss"] = "seconds since the last hardened log block, moves every second on a live AG",
        ["ag_sync_behind"] = "send + redo queue size on a live AG",
        ["ag_redo_queue"] = "redo queue size on a live AG",
        ["ag_query_slowdown_primary"] = "commit-to-harden latency on a live AG",
    };

    private sealed record Outcome(object? Value, int? ErrorNumber)
    {
        public override string ToString() => ErrorNumber is int n ? "THROW " + n : (Value == null ? "null" : Value + ":" + Value.GetType().Name);
    }

    /// <summary>One member ALONE, as production runs it: a rent of a pooled connection (SqlClient resets the session on the
    /// reuse, so a #temp table or a SET of the previous run does not carry over), the single executor, a return.</summary>
    private static async Task<Outcome> Alone(string cs, string sql)
    {
        await using var c = new SqlConnection(cs);
        await c.OpenAsync();
        try { return new Outcome((await AlertQueryBudget.ExecuteScalarAsync(c, sql, AlertQuerySite.Standard, null, CancellationToken.None)).Scalar, null); }
        catch (SqlException ex) { return new Outcome(null, ex.Number); }
    }

    private static Dictionary<string, string> ShippedQueries()
    {
        var path = Path.Combine(RawPassedScan.RepoRoot().FullName, "Config", "alert-definitions.json");
        using var doc = JsonDocument.Parse(File.ReadAllText(path));
        return doc.RootElement.GetProperty("alerts").EnumerateArray()
            .Where(a => a.TryGetProperty("query", out var q) && q.ValueKind == JsonValueKind.String)
            .ToDictionary(a => a.GetProperty("id").GetString()!, a => a.GetProperty("query").GetString()!, StringComparer.OrdinalIgnoreCase);
    }

    private static readonly (string Id, string Sql)[] ErrorShapes =
    {
        ("e_value_then_div0", "SELECT 1 AS v; SELECT 1/0 AS w;"),
        ("e_value_then_raiserror", "SELECT 1 AS v; RAISERROR('late', 16, 1);"),
        ("e_error_on_row_2", "SELECT x AS v FROM (VALUES (1), (0)) t(x) WHERE 1 / x > 0;"),
        ("e_throw_guard", "IF 1 = 1 THROW 50006, N'guard', 1; SELECT 9 AS value;"),
        ("e_no_result_set", "DECLARE @a int; SET NOCOUNT ON;"),
        ("e_print_then_value", "PRINT 'p'; SELECT 5 AS v;"),
        ("e_return_first_branch", "IF 1 = 1 BEGIN SELECT 7 AS value; RETURN; END SELECT 8 AS value;"),
        ("e_two_sets", "SELECT 2 AS v; SELECT 3 AS w;"),
        ("e_temp_a", "CREATE TABLE #sqlt_eq (i int); INSERT #sqlt_eq VALUES (4); SELECT i FROM #sqlt_eq;"),
        ("e_temp_b", "CREATE TABLE #sqlt_eq (i int); INSERT #sqlt_eq VALUES (5); SELECT i FROM #sqlt_eq;"),
        ("e_sets_serializable", "SET TRANSACTION ISOLATION LEVEL SERIALIZABLE; SELECT 6 AS v;"),
        ("e_reads_isolation", "SELECT transaction_isolation_level FROM sys.dm_exec_sessions WHERE session_id = @@SPID;"),
    };

    [LiveFact(InstanceVar)]
    public async Task Every_group_and_every_error_shape_answers_the_same_batched_as_alone()
    {
        var instances = LiveFactAttribute.RequireArmed(InstanceVar).Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var queries = ShippedQueries();
        var report = new List<object>();
        var problems = new List<string>();

        foreach (var instance in instances)
        {
            var local = instance.Contains("NEW2022", StringComparison.OrdinalIgnoreCase) || instance.Contains("OLD2017", StringComparison.OrdinalIgnoreCase);
            Assert.True(local || instance.Contains("AG2", StringComparison.OrdinalIgnoreCase), "NEW2022, OLD2017 or AG2 only; got " + instance);
            var cs = new SqlConnectionStringBuilder
            {
                DataSource = instance, InitialCatalog = "master", IntegratedSecurity = true, TrustServerCertificate = true,
                ApplicationName = "sqltriage-batch-equivalence", Pooling = true, MaxPoolSize = 2,
            }.ConnectionString;
            int hadr;
            await using (var h = new SqlConnection(cs))
            {
                await h.OpenAsync();
                hadr = Convert.ToInt32(await new SqlCommand("SELECT CAST(SERVERPROPERTY('IsHadrEnabled') AS int)", h).ExecuteScalarAsync());
            }

            var groups = AlertBatchGroups.Groups.Select(g => (g.Key, Members: g.Value.Select(id => (Id: id, Sql: queries[id])).ToArray())).ToList();
            if (local) groups.Add(("c4-error-shapes", ErrorShapes));

            foreach (var (group, members) in groups)
            {
                var alone = new Dictionary<string, Outcome>();
                foreach (var m in members) alone[m.Id] = await Alone(cs, m.Sql);
                AlertBatchAnswer batch;
                await using (var bc = new SqlConnection(cs))
                {
                    await bc.OpenAsync();
                    batch = await AlertQueryBudget.ExecuteBatchAsync(bc, members.Select(m => new AlertBatchMember(m.Id, m.Sql)).ToList(), CancellationToken.None);
                }
                _out.WriteLine($"{instance} (IsHadrEnabled={hadr}) {group}: batch {(long)batch.Elapsed.TotalMilliseconds} ms{(batch.Fault != null ? " FAULT " + batch.Fault.Message : "")}");
                if (batch.Fault != null) problems.Add($"{instance} {group}: the batch faulted: {batch.Fault.Message}");

                foreach (var m in members)
                {
                    var a = alone[m.Id];
                    var answered = batch.TryGetScalar(m.Id, out var bv);
                    string verdict;
                    if (a.ErrorNumber != null)
                        verdict = answered ? "MISMATCH: alone throws, batch answered " + Show(bv) : "equal (alone throws " + a.ErrorNumber + "; batch sends it alone: " + batch.WhyAlone(m.Id) + ")";
                    else if (!answered)
                        verdict = "MISMATCH: alone answered " + a + ", batch sent it alone: " + batch.WhyAlone(m.Id);
                    else if (Varying.TryGetValue(m.Id, out var why))
                        verdict = SameShape(a.Value, bv) ? $"same type and nullness (varying: {why})" : "MISMATCH in type or nullness: alone " + a + ", batch " + Show(bv);
                    else if (Equal(a.Value, bv))
                        verdict = "equal";
                    else
                    {
                        var again = await Alone(cs, m.Sql);
                        verdict = Equal(again.Value, bv) ? $"equal to a second alone run (first alone run {a})" : "MISMATCH: alone " + a + " then " + again + ", batch " + Show(bv);
                    }
                    _out.WriteLine($"   {m.Id}: alone={a} batched={(answered ? Show(bv) : "ALONE")} -> {verdict}");
                    if (verdict.StartsWith("MISMATCH", StringComparison.Ordinal)) problems.Add($"{instance} {group}/{m.Id}: {verdict}");
                    report.Add(new { instance, hadr, group, id = m.Id, alone = a.ToString(), batched = answered ? Show(bv) : "ALONE: " + batch.WhyAlone(m.Id), verdict });
                }
            }
        }

        var outPath = Environment.GetEnvironmentVariable("SQLTRIAGE_BATCH_EQUIV_OUT");
        if (!string.IsNullOrWhiteSpace(outPath))
            File.WriteAllText(outPath, JsonSerializer.Serialize(new { problems, rows = report }, new JsonSerializerOptions { WriteIndented = true }));
        Assert.True(problems.Count == 0, "Batched and alone disagree:\n  " + string.Join("\n  ", problems));
    }

    private static string Show(object? v) => v == null ? "null" : v + ":" + v.GetType().Name;
    private static bool Equal(object? a, object? b) => a == null ? b == null : b != null && a.GetType() == b.GetType() && a.Equals(b);
    private static bool SameShape(object? a, object? b) =>
        (a == null || a is DBNull) == (b == null || b is DBNull) && (a == null || b == null || a.GetType() == b.GetType());
}
