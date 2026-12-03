/* In the name of God, the Merciful, the Compassionate */

using System;
using System.Collections.Generic;
using System.Data;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using Microsoft.Data.SqlClient;
using SQLTriage.Data;
using SQLTriage.Data.Services;
using Xunit;
using Xunit.Abstractions;

namespace SQLTriage.Tests;

/// <summary>
/// Lane service-heavy-collectors-cadence-and-history-size, Part G, small-build gate steps C2-12 (d) and (e). Two LIVE probes, each
/// armed by its own variable = a scratch folder (the log and the JSON go there). Unarmed they SKIP
/// (<see cref="LiveFactAttribute"/>; census LiveHarnessArmingIlCensusTests).
///
/// <para>(d) <c>SQLTRIAGE_OWN_IMPACT_COST</c>: the method cost on `.`, READ-ONLY. One held, non-pooled runner connection named
/// SQLTriage-OwnImpact runs each const 1 time to warm and 10 times measured; a SEPARATE monitor connection reads the runner
/// session's cpu_time, logical_reads and total_elapsed_time before and after each run (inside the measured batch the counters
/// read 0: OwnQueryCostCensusTests' method). The medians are the CollectorCadenceCensusTests.MeasuredRows["Own impact sample"]
/// evidence (C2-07); over the light line (100 ms CPU, 10,000 reads or 500 ms a run) the test fails and the class is Heavy.</para>
///
/// <para>(e) <c>SQLTRIAGE_OWN_IMPACT_PREMISE</c>: premise (d) of the brief on .\NEW2022 ONLY (claimed by the main loop): do the
/// sys.dm_db_session_space_usage counters reset on a pooled reuse? ONE temp table on NEW2022, dropped in the same batch.</para>
/// </summary>
public sealed class OwnImpactProbeLiveTests
{
    private const string CostVar = "SQLTRIAGE_OWN_IMPACT_COST";
    private const string PremiseVar = "SQLTRIAGE_OWN_IMPACT_PREMISE";

    private readonly ITestOutputHelper _out;
    private string _logPath = "";

    public OwnImpactProbeLiveTests(ITestOutputHelper output) => _out = output;

    private void L(string s)
    {
        _out.WriteLine(s);
        if (_logPath.Length > 0) File.AppendAllText(_logPath, s + Environment.NewLine);
    }

    private static string Cs(string server, string app, bool pooled, int maxPool = 100) => new SqlConnectionStringBuilder
    {
        DataSource = server, IntegratedSecurity = true, TrustServerCertificate = true, InitialCatalog = "master",
        ConnectTimeout = 10, ApplicationName = app, Pooling = pooled, MaxPoolSize = maxPool,
    }.ConnectionString;

    private static async Task<int> Spid(SqlConnection c)
    {
        await using var cmd = new SqlCommand("SELECT @@SPID;", c);
        return Convert.ToInt32(await cmd.ExecuteScalarAsync(), System.Globalization.CultureInfo.InvariantCulture);
    }

    private static string Folder(string variable)
    {
        var folder = LiveFactAttribute.RequireArmed(variable);
        Assert.False(folder.StartsWith(@"C:\SQLTriage-Service", StringComparison.OrdinalIgnoreCase), "refused: the live install's folder");
        Directory.CreateDirectory(folder);
        return folder;
    }

    private static double Median(IEnumerable<long> values)
    {
        var v = values.OrderBy(x => x).ToList();
        return v.Count % 2 == 1 ? v[v.Count / 2] : (v[v.Count / 2 - 1] + v[v.Count / 2]) / 2.0;
    }

    [LiveFact(CostVar)]
    public async Task Dot_method_cost_is_the_median_of_10_runs_of_each_const_from_a_separate_monitor()
    {
        var folder = Folder(CostVar);
        var stamp = DateTime.UtcNow.ToString("yyyyMMddHHmmss", System.Globalization.CultureInfo.InvariantCulture);
        _logPath = Path.Combine(folder, $"own-impact-method-cost-{stamp}.txt");
        const string server = ".";
        await using var runner = new SqlConnection(Cs(server, OwnImpactSql.ApplicationName, pooled: false));
        await using var monitor = new SqlConnection(Cs(server, "OwnImpactCostMonitor", pooled: false));
        await runner.OpenAsync();
        await monitor.OpenAsync();
        var spid = await Spid(runner);
        L($"=== {server} {DateTime.UtcNow:o} runner session {spid}");

        async Task<(long Cpu, long Reads, long Elapsed)> Counters()
        {
            await using var cmd = new SqlCommand("SELECT CAST(cpu_time AS bigint), CAST(logical_reads AS bigint), CAST(total_elapsed_time AS bigint) "
                + "FROM sys.dm_exec_sessions WHERE session_id = @s;", monitor);
            cmd.Parameters.AddWithValue("@s", spid);
            await using var r = await cmd.ExecuteReaderAsync();
            Assert.True(await r.ReadAsync(), "the runner session vanished");
            return (r.GetInt64(0), r.GetInt64(1), r.GetInt64(2));
        }

        var handles = new List<byte[]>();
        async Task RunSample()
        {
            await using var cmd = runner.CreateCommand();
            cmd.CommandText = SqlSessionSafety.DefaultPrefix + OwnImpactSql.Sample;
            cmd.CommandTimeout = OwnImpactCollectorService.TimeoutSeconds;
            cmd.Parameters.Add("@sets", SqlDbType.NVarChar, -1).Value = OwnImpactSql.SampleSets;
            await using var r = await cmd.ExecuteReaderAsync();
            var sample = await OwnImpactCollectorService.MapSampleAsync(r, default);
            Assert.True(sample.SetsRead, "`.` did not run sets 2-4 (a standing reason?)");
            if (handles.Count == 0)
                handles.AddRange(sample.Sessions.Select(s => s.RecentHandle).Concat(sample.Requests.Select(q => q.SqlHandle))
                    .Where(h => h is { Length: > 0 }).Select(h => h!).GroupBy(OwnImpactMath.Hex).Select(g => g.First()).Take(OwnImpactSql.MaxHandles));
        }

        async Task RunStatements()
        {
            await using var cmd = runner.CreateCommand();
            cmd.CommandText = SqlSessionSafety.DefaultPrefix + OwnImpactSql.StatementStatsFor(handles.Count);
            cmd.CommandTimeout = OwnImpactCollectorService.TimeoutSeconds;
            var padded = OwnImpactSql.PaddedHandles(handles);   // SB-9: the product's NULL fillers to the next power of two
            for (var i = 0; i < padded.Count; i++) cmd.Parameters.Add("@h" + i, SqlDbType.VarBinary, 64).Value = (object?)padded[i] ?? DBNull.Value;
            await using var r = await cmd.ExecuteReaderAsync();
            await OwnImpactCollectorService.MapStatementsAsync(r, default);
        }

        async Task<object> Measure(string name, Func<Task> run)
        {
            await run();   // warm
            var cpu = new List<long>(); var reads = new List<long>(); var elapsed = new List<long>(); var client = new List<long>();
            for (var i = 0; i < 10; i++)
            {
                var before = await Counters();
                var sw = Stopwatch.StartNew();
                await run();
                client.Add(sw.ElapsedMilliseconds);
                var after = await Counters();
                cpu.Add(after.Cpu - before.Cpu); reads.Add(after.Reads - before.Reads); elapsed.Add(after.Elapsed - before.Elapsed);
            }
            L($"{name}: cpu ms [{string.Join(",", cpu)}] median {Median(cpu)}; reads [{string.Join(",", reads)}] median {Median(reads)}; "
              + $"server elapsed ms [{string.Join(",", elapsed)}] median {Median(elapsed)}; client ms median {Median(client)}");
            Assert.True(Median(cpu) < 100 && Median(reads) < 10_000 && Median(elapsed) < 500,
                $"{name} is over the light line (Data/CollectorCadence.cs: 100 ms CPU, 10,000 reads or 500 ms a run): the class is Heavy, a brief change (C2-07)");
            return new { name, cpuMs = cpu, reads, elapsedMs = elapsed, clientMs = client, medianCpuMs = Median(cpu), medianReads = Median(reads),
                medianElapsedMs = Median(elapsed), medianClientMs = Median(client) };
        }

        var sampleCost = await Measure("Sample (sets 1-4)", RunSample);
        L($"statement-stats handles sent: {handles.Count}");
        Assert.NotEmpty(handles);
        var statsCost = await Measure($"StatementStats ({handles.Count} handles)", RunStatements);
        File.WriteAllText(Path.Combine(folder, $"own-impact-method-cost-{stamp}.json"), JsonSerializer.Serialize(new
        {
            server, runnerSession = spid, handles = handles.Count, sample = sampleCost, statementStats = statsCost,
            note = "session counters read from a separate monitor connection before and after each run; cpu_time moves in whole ms",
        }, new JsonSerializerOptions { WriteIndented = true }));
        L($"=== {server} DONE");
    }

    [LiveFact(PremiseVar)]
    public async Task New2022_whether_session_space_usage_resets_on_a_pooled_reuse()
    {
        var folder = Folder(PremiseVar);
        var stamp = DateTime.UtcNow.ToString("yyyyMMddHHmmss", System.Globalization.CultureInfo.InvariantCulture);
        _logPath = Path.Combine(folder, $"own-impact-premise-d-{stamp}.txt");
        const string server = @".\NEW2022";
        var pooled = Cs(server, "OwnImpactPremise-" + Guid.NewGuid().ToString("N").Substring(0, 8), pooled: true, maxPool: 1);
        await using var monitor = new SqlConnection(Cs(server, "OwnImpactPremiseMonitor", pooled: false));
        await monitor.OpenAsync();
        await using (var who = new SqlCommand("SELECT @@SERVERNAME;", monitor))
        {
            var name = Convert.ToString(await who.ExecuteScalarAsync(), System.Globalization.CultureInfo.InvariantCulture) ?? "";
            Assert.True(name.EndsWith("NEW2022", StringComparison.OrdinalIgnoreCase), $"refused: the temp table probe runs on NEW2022 only, not {name}");
        }

        async Task<Dictionary<string, object?>> Read(int spid)
        {
            await using var cmd = new SqlCommand(
                "SELECT s.login_time, su.user_objects_alloc_page_count, su.user_objects_dealloc_page_count, su.internal_objects_alloc_page_count, "
                + "su.internal_objects_dealloc_page_count, CAST(s.cpu_time AS bigint), CAST(s.logical_reads AS bigint) "
                + "FROM sys.dm_exec_sessions s LEFT JOIN sys.dm_db_session_space_usage su ON su.session_id = s.session_id WHERE s.session_id = @s;", monitor);
            cmd.Parameters.AddWithValue("@s", spid);
            await using var r = await cmd.ExecuteReaderAsync();
            Assert.True(await r.ReadAsync(), $"session {spid} vanished");
            var d = new Dictionary<string, object?>();
            for (var i = 0; i < r.FieldCount; i++) d[i switch { 0 => "login_time", 1 => "user_alloc", 2 => "user_dealloc", 3 => "internal_alloc", 4 => "internal_dealloc", 5 => "cpu_time", _ => "logical_reads" }] = r.IsDBNull(i) ? null : r.GetValue(i);
            return d;
        }

        int spid1, spid2;
        Dictionary<string, object?> before, after;
        try
        {
            await using (var c1 = new SqlConnection(pooled))
            {
                await c1.OpenAsync();
                spid1 = await Spid(c1);
                await using var cmd = new SqlCommand(
                    "CREATE TABLE #own_impact_premise (n int NOT NULL, pad char(2000) NOT NULL); "
                    + "INSERT #own_impact_premise (n, pad) SELECT TOP (200) ROW_NUMBER() OVER (ORDER BY (SELECT NULL)), 'x' FROM sys.all_objects; "
                    + "DROP TABLE #own_impact_premise;", c1) { CommandTimeout = 30 };
                await cmd.ExecuteNonQueryAsync();
            }
            before = await Read(spid1);
            await using (var c2 = new SqlConnection(pooled))
            {
                await c2.OpenAsync();
                spid2 = await Spid(c2);   // the first request after a reuse carries the pool's reset
            }
            after = await Read(spid2);
        }
        finally
        {
            SqlConnection.ClearPool(new SqlConnection(pooled));
        }

        var sameSession = spid1 == spid2;
        var userBefore = Convert.ToInt64(before["user_alloc"] ?? 0L, System.Globalization.CultureInfo.InvariantCulture);
        var userAfter = Convert.ToInt64(after["user_alloc"] ?? 0L, System.Globalization.CultureInfo.InvariantCulture);
        var resets = userAfter < userBefore;
        L($"session {spid1} -> {spid2} (same physical session: {sameSession}); before {JsonSerializer.Serialize(before)}; after {JsonSerializer.Serialize(after)}");
        L($"ANSWER: sys.dm_db_session_space_usage user_objects_alloc_page_count {(resets ? "RESETS" : "does NOT reset")} on a pooled reuse ({userBefore} -> {userAfter})");
        File.WriteAllText(Path.Combine(folder, $"own-impact-premise-d-{stamp}.json"), JsonSerializer.Serialize(new
        {
            server, spid1, spid2, sameSession, before, after, userAllocBefore = userBefore, userAllocAfter = userAfter, resetsOnPooledReuse = resets,
        }, new JsonSerializerOptions { WriteIndented = true }));
        Assert.True(sameSession, "the pool did not hand back the same session, so the probe is inconclusive: re-run it");
        Assert.True(userBefore > 0, "the temp table allocated no user object page, so the probe is inconclusive");
    }
}
