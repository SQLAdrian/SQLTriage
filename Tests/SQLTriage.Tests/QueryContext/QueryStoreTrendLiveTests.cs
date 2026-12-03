/* In the name of God, the Merciful, the Compassionate */
using System.IO;
using System.Text.Json;
using FluentAssertions;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Logging.Abstractions;
using SQLTriage.Data;
using SQLTriage.Data.Models;
using SQLTriage.Data.Services;
using SQLTriage.Data.Services.QueryContext;
using Xunit;
using Xunit.Abstractions;

namespace SQLTriage.Tests;

/// <summary>
/// LIVE harness for the one Query Store runtime-stats reader (lane top-queries-s2-query-store-trend, brief section 5).
/// INERT unless armed: <c>QSTREND_LIVE_INSTANCE</c> = the instance (<c>lpc:MSI\OLD2017</c> or <c>lpc:MSI\NEW2022</c>) where
/// <c>evidence/top-queries-s2-query-store-trend-2026-10-16/plant/plant.sql</c> has run; <c>QSTREND_LIVE_EXPECT</c> = the
/// state the plant is in now: <c>on</c>, <c>readonly</c> (after qs-readonly.sql), <c>off</c> (after qs-off.sql),
/// <c>offline</c> (after offline.sql) or <c>noperm</c> (any time; reads as the existing fixture login sqlt_plain through
/// EXECUTE AS LOGIN, no password, no login created); optional <c>QSTREND_LIVE_OUT</c> = a file for the result.
///
/// <para>It runs the NEW READER end to end on a real server. The planted hash is taken FROM S1's row (critic C13):
/// sys.dm_exec_query_stats names the statement, then <see cref="QueryContextService.GetTopQueriesAsync"/> reads it as
/// the page does, and the reader is given that row's QueryHash and DbId. It writes nothing to the server.</para>
/// </summary>
public sealed class QueryStoreTrendLiveTests : IDisposable
{
    private const string InstanceVar = "QSTREND_LIVE_INSTANCE";
    private const string ExpectVar = "QSTREND_LIVE_EXPECT";
    private const string PlantDb = "SQLTriageLane_QSTrend";
    private const string OfflineDb = "SQLTriageLane_QSTrendOff";
    private const string Marker = "QSTrendMarker";
    private const string AbsentHash = "0x0000000000000001";
    private readonly ITestOutputHelper _out;
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "qstrend-live-" + Guid.NewGuid().ToString("N"));

    public QueryStoreTrendLiveTests(ITestOutputHelper output)
    {
        _out = output;
        Directory.CreateDirectory(_dir);
    }

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch { /* temp store; a locked SQLite file is left for the OS */ }
    }

    [LiveFact(InstanceVar, ExpectVar)]
    public async Task The_reader_names_the_planted_database_state_and_reads_its_trend()
    {
        var instance = LiveFactAttribute.RequireArmed(InstanceVar);
        var expect = LiveFactAttribute.RequireArmed(ExpectVar).Trim().ToLowerInvariant();
        var outFile = Environment.GetEnvironmentVariable("QSTREND_LIVE_OUT");

        var store = Path.Combine(_dir, "server-connections.json");
        var conn = new ServerConnection { Id = "11111111-0000-0000-0000-000000000072", ServerNames = instance, Database = "master", TrustServerCertificate = true };
        File.WriteAllText(store, JsonSerializer.Serialize(new List<ServerConnection> { conn }));
        var manager = new ServerConnectionManager(NullLogger<ServerConnectionManager>.Instance, seats: null, connectionsFilePath: store);
        var saved = manager.GetConnections()[0];
        var cs = saved.GetConnectionString(instance, "master");

        int plantDbId = await ScalarIntAsync(cs, "SELECT database_id FROM sys.databases WHERE name = N'" + PlantDb + "';");
        int offlineDbId = await ScalarIntAsync(cs, "SELECT database_id FROM sys.databases WHERE name = N'" + OfflineDb + "';");

        // The join key, as the page has it: S1's row for the planted statement.
        TopQueryRow? planted = null;
        if (expect != "offline")
        {
            var (hash, dbid) = await PlantedFromPlanCacheAsync(cs);
            var history = new BlockingHistoryService(NullLogger<BlockingHistoryService>.Instance, dbPath: Path.Combine(_dir, "blocking-history.db"));
            var s1 = await new QueryContextService(history, new CodeHotspotsService())
                .GetTopQueriesAsync(saved, instance, TopQuerySort.Cpu, hash, dbid);
            planted = s1.Queries.Select(q => q.Row).FirstOrDefault();
            planted.Should().NotBeNull("S1's one-query read must return the planted statement");
            planted!.DbId.Should().Be(plantDbId, "S1's row carries the planted database's id");
        }

        var executor = new QueryStoreRuntimeStatsExecutor();
        if (expect == "noperm")
        {
            executor.DisablePoolingForTest = true;   // an impersonated session must never return to the pool (C7)
            executor.AfterOpenForTest = async (c, ct) =>
            {
                await using var cmd = new SqlCommand("EXECUTE AS LOGIN = N'sqlt_plain';", c);
                await cmd.ExecuteNonQueryAsync(ct);
            };
        }
        var reader = new QueryStoreRuntimeStatsReader(executor);
        var window = QueryStoreTrendWindow.EndingAt(DateTimeOffset.UtcNow);
        var asked = new List<(int, string)> { (1, AbsentHash), (2, AbsentHash), (-1, AbsentHash), (4, AbsentHash) };
        if (planted is not null) { asked.Add((planted.DbId, planted.QueryHash)); asked.Add((planted.DbId, AbsentHash)); }
        if (offlineDbId > 0) asked.Add((offlineDbId, AbsentHash));

        var started = DateTime.Now;
        var result = await reader.ReadAsync(saved, instance, window, asked);
        var ms = (DateTime.Now - started).TotalMilliseconds;

        var report = new
        {
            instance,
            expect,
            capturedLocal = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss zzz"),
            readMs = Math.Round(ms),
            window = new { from = window.FromUtc.ToString("o"), to = window.ToUtc.ToString("o") },
            plantDbId,
            offlineDbId,
            plantedFromS1 = planted is null ? null : new { planted.QueryHash, planted.DbId, planted.Database, planted.Executions },
            databases = result.Databases.Select(d => new
            {
                d.DbId, d.Database, state = d.State.ToString(), d.StateDesc, d.ReadonlyReason, d.CaptureMode, d.IntervalMinutes,
                d.ErrorNumber, d.Error, d.Truncated, sentence = d.IsRead ? null : QueryContextText.QsStateSentence(d),
                queries = d.Queries.Values.Select(q => new
                {
                    q.QueryHash, intervals = q.Intervals.Count, noHistory = q.NoHistory,
                    planIds = q.Plans.Select(p => p.PlanId).ToList(),
                    executions = q.Intervals.Sum(i => i.Executions),
                    totalCpuMs = Math.Round(q.Intervals.Sum(i => i.TotalCpuMs), 3),
                    firstIntervals = q.Intervals.Take(6).Select(i => new
                    {
                        start = i.StartUtc.ToString("o"), i.Executions, avgMs = Math.Round(i.AvgDurationMs, 3),
                        cpuMs = Math.Round(i.TotalCpuMs, 3), i.LogicalReads, i.PlanIds, i.NewPlanIds,
                    }).ToList(),
                    glyphNonNullBuckets = QueryStoreTrendMap.HourlyCpuMs(window, q).Count(v => v.HasValue),
                }).ToList(),
            }).ToList(),
        };
        var json = JsonSerializer.Serialize(report, new JsonSerializerOptions { WriteIndented = true });
        _out.WriteLine(json);
        if (!string.IsNullOrWhiteSpace(outFile)) File.WriteAllText(outFile, json);

        QueryStoreDatabaseTrend Db(int id) => result.Databases.Single(d => d.DbId == id);

        if (expect != "noperm")
        {
            Db(1).State.Should().Be(QueryStoreDbState.Unsupported, "master, by id");
            Db(2).State.Should().Be(QueryStoreDbState.Unsupported, "tempdb, by id (is_query_store_on reads 1 on 2022)");
        }
        Db(-1).State.Should().Be(QueryStoreDbState.DatabaseUnknown);

        switch (expect)
        {
            case "on":
            {
                var (db, q) = result.For(planted!.DbId, planted.QueryHash);
                db!.State.Should().Be(QueryStoreDbState.ReadWrite);
                db.CaptureMode.Should().Be("ALL");
                q!.Intervals.Count.Should().BeGreaterThanOrEqualTo(3, "the plant ran across at least three 1-minute intervals");
                q.Intervals.Select(i => i.StartUtc).Should().OnlyHaveUniqueItems("SQL sums plans and execution types into one row per interval");
                q.Plans.Select(p => p.PlanId).Distinct().Count().Should().BeGreaterThanOrEqualTo(2, "the index created midway gave a second plan");
                q.Intervals.Should().Contain(i => i.NewPlanIds.Count > 0 && i != q.Intervals[0], "the second plan's first interval is marked");
                result.For(planted.DbId, AbsentHash).Query!.NoHistory.Should().BeTrue();
                break;
            }
            case "readonly":
            {
                var (db, q) = result.For(planted!.DbId, planted.QueryHash);
                db!.State.Should().Be(QueryStoreDbState.ReadOnly);
                q!.Intervals.Count.Should().BeGreaterThanOrEqualTo(3, "a read-only store still shows its history");
                break;
            }
            case "off":
            {
                var (db, q) = result.For(planted!.DbId, planted.QueryHash);
                db!.State.Should().Be(QueryStoreDbState.Off);
                q.Should().BeNull("O1: an OFF store is not read");
                break;
            }
            case "offline":
                Db(offlineDbId).State.Should().Be(QueryStoreDbState.DatabaseOffline);
                Db(offlineDbId).StateDesc.Should().Be("OFFLINE");
                break;
            case "noperm":
                Db(4).State.Should().Be(QueryStoreDbState.NoPermission, "msdb: sqlt_plain enters as guest but cannot read Query Store");
                Db(planted!.DbId).State.Should().Be(QueryStoreDbState.NoPermission, "sqlt_plain has no access to the lane database");
                break;
            default:
                throw new InvalidOperationException(ExpectVar + " must be on, readonly, off, offline or noperm");
        }
    }

    private static async Task<int> ScalarIntAsync(string cs, string sql)
    {
        await using var c = new SqlConnection(cs);
        await c.OpenAsync();
        await using var cmd = new SqlCommand(sql, c) { CommandTimeout = 30 };
        var v = await cmd.ExecuteScalarAsync();
        return v is null or DBNull ? 0 : Convert.ToInt32(v);
    }

    private static async Task<(byte[] Hash, int DbId)> PlantedFromPlanCacheAsync(string cs)
    {
        await using var c = new SqlConnection(cs);
        await c.OpenAsync();
        await using var cmd = new SqlCommand(@"
SELECT TOP (1) qs.query_hash, CONVERT(int, pa.value) AS dbid
FROM sys.dm_exec_query_stats qs
CROSS APPLY sys.dm_exec_sql_text(qs.sql_handle) t
CROSS APPLY sys.dm_exec_plan_attributes(qs.plan_handle) pa
WHERE pa.attribute = 'dbid' AND t.text LIKE N'%" + Marker + @"%' AND t.text NOT LIKE N'%dm_exec_query_stats%'
ORDER BY qs.execution_count DESC;", c) { CommandTimeout = 30 };
        await using var rdr = await cmd.ExecuteReaderAsync();
        (await rdr.ReadAsync()).Should().BeTrue("the planted statement must be in the plan cache");
        return ((byte[])rdr.GetValue(0), rdr.GetInt32(1));
    }
}
