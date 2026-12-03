/* In the name of God, the Merciful, the Compassionate */

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Data.SqlClient;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging.Abstractions;
using SQLTriage.Data;
using SQLTriage.Data.Models;
using SQLTriage.Data.Services;
using Xunit;
using Xunit.Abstractions;

namespace SQLTriage.Tests;

/// <summary>
/// Lane resource-history-capture, acceptance 1 and 2, LIVE and READ-ONLY on MSI\OLD2017 and MSI\NEW2022.
///
/// <para>INVOCATION: armed by <c>SQLTRIAGE_CPU_HISTORY_LIVE</c> = a scratch folder (the log and the scratch store go
/// there), set only by a run that holds its own claims on both instances (meta tools/lanes/sql-instance.sh). Unarmed it
/// SKIPS (<see cref="LiveFactAttribute"/>; census LiveHarnessArmingIlCensusTests). Both instances are reached over shared
/// memory with Windows auth, database master; nothing is written to them.</para>
///
/// <para>(1) One <c>CollectServerAsync</c> into an EMPTY store writes one row per ring record: each stored row equals the
/// record an independent T-SQL shred of the ring returns (its second within 1 s, both percentages equal), and the record
/// count is written to the log. The two reads are separate round trips, so a record may arrive or the oldest leave between
/// them: at most two unmatched records are allowed, at the ends of the ring, and the log names them. (2) A second call at
/// least 61 s later adds only the new record or records, never a duplicate, and cpu_hourly and cpu_daily equal an
/// independent aggregate of cpu_history.</para>
/// </summary>
public sealed class ResourceHistoryLiveTests : IDisposable
{
    private const string Var = "SQLTRIAGE_CPU_HISTORY_LIVE";
    private readonly ITestOutputHelper _out;
    private readonly List<IDisposable> _owned = new();
    private string _logPath = "";

    public ResourceHistoryLiveTests(ITestOutputHelper output) => _out = output;

    public void Dispose()
    {
        foreach (var o in _owned) { try { o.Dispose(); } catch { /* best effort */ } }
        SqliteConnection.ClearAllPools();
    }

    private void L(string s)
    {
        _out.WriteLine(s);
        if (_logPath.Length > 0) File.AppendAllText(_logPath, s + Environment.NewLine);
    }

    [LiveFact(Var)]
    public Task Old2017_one_row_per_ring_record_and_a_second_read_adds_only_new_records() => Run(@"lpc:MSI\OLD2017");

    [LiveFact(Var)]
    public Task New2022_one_row_per_ring_record_and_a_second_read_adds_only_new_records() => Run(@"lpc:MSI\NEW2022");

    private sealed record Shredded(DateTime T, int P, int? I);

    /// <summary>The shred's time cut to the second, as the collector stores it.</summary>
    private static DateTime Second(DateTime t) => new(t.Ticks - t.Ticks % TimeSpan.TicksPerSecond, DateTimeKind.Utc);

    /// <summary>The independent shred: the ring's records with the server's own XML methods, in the test only.</summary>
    private static async Task<List<Shredded>> IndependentShred(string server)
    {
        const string sql = @"SELECT DATEADD(millisecond, -CONVERT(int, i.ms_ticks - rb.[timestamp]), SYSUTCDATETIME()),
       x.r.value('(./Record/SchedulerMonitorEvent/SystemHealth/ProcessUtilization)[1]', 'int'),
       x.r.value('(./Record/SchedulerMonitorEvent/SystemHealth/SystemIdle)[1]', 'int')
FROM sys.dm_os_ring_buffers rb CROSS JOIN sys.dm_os_sys_info i
CROSS APPLY (SELECT CONVERT(xml, rb.record)) x(r)
WHERE rb.ring_buffer_type = N'RING_BUFFER_SCHEDULER_MONITOR' AND rb.record LIKE N'%<SystemHealth>%';";
        var list = new List<Shredded>();
        await using var c = new SqlConnection(Cs(server));
        await c.OpenAsync();
        await using var cmd = new SqlCommand(sql, c) { CommandTimeout = 30 };
        await using var r = await cmd.ExecuteReaderAsync();
        while (await r.ReadAsync())
            list.Add(new Shredded(DateTime.SpecifyKind(r.GetDateTime(0), DateTimeKind.Utc), r.GetInt32(1), r.IsDBNull(2) ? null : r.GetInt32(2)));
        return list.OrderBy(x => x.T).ToList();
    }

    private static string Cs(string server) => new SqlConnectionStringBuilder
    {
        DataSource = server, IntegratedSecurity = true, TrustServerCertificate = true, InitialCatalog = "master",
        ConnectTimeout = 10, ApplicationName = "SQLTriage-cpu-history-live-test", ApplicationIntent = ApplicationIntent.ReadOnly,
    }.ConnectionString;

    private static List<(DateTime T, int P, int? I)> Stored(string db, string server)
    {
        using var c = SqliteCipherHelper.OpenEncrypted($"Data Source={db};Mode=ReadWriteCreate;Cache=Shared");
        using var cmd = c.CreateCommand();
        cmd.CommandText = "SELECT sample_utc, sql_pct, idle_pct FROM cpu_history WHERE server_name = @s ORDER BY sample_utc";
        cmd.Parameters.AddWithValue("@s", server);
        var rows = new List<(DateTime, int, int?)>();
        using var r = cmd.ExecuteReader();
        while (r.Read()) rows.Add((CpuRingRecord.ParseKey(r.GetString(0)), r.GetInt32(1), r.IsDBNull(2) ? null : r.GetInt32(2)));
        return rows;
    }

    /// <summary>The store's ring mark for the server (run id, highest ring timestamp), or null.</summary>
    private static (string RunId, long RingMs)? Mark(string db, string server)
    {
        using var c = SqliteCipherHelper.OpenEncrypted($"Data Source={db};Mode=ReadWriteCreate;Cache=Shared");
        using var cmd = c.CreateCommand();
        cmd.CommandText = "SELECT run_id, ring_ms FROM cpu_ring_mark WHERE server_name = @s";
        cmd.Parameters.AddWithValue("@s", server);
        using var r = cmd.ExecuteReader();
        return r.Read() ? (r.GetString(0), r.GetInt64(1)) : null;
    }

    private static List<string> RollupRows(string db, string table, string keyCol, string server)
    {
        using var c = SqliteCipherHelper.OpenEncrypted($"Data Source={db};Mode=ReadWriteCreate;Cache=Shared");
        using var cmd = c.CreateCommand();
        cmd.CommandText = $"SELECT {keyCol}, samples, sql_pct_sum, sql_pct_max, idle_pct_sum, busy_pct_max FROM {table} WHERE server_name = @s ORDER BY {keyCol}";
        cmd.Parameters.AddWithValue("@s", server);
        var rows = new List<string>();
        using var r = cmd.ExecuteReader();
        while (r.Read())
            rows.Add(string.Join("|", Enumerable.Range(0, 6).Select(k => r.IsDBNull(k) ? "NULL" : Convert.ToString(r.GetValue(k), CultureInfo.InvariantCulture))));
        return rows;
    }

    /// <summary>cpu_hourly and cpu_daily recomputed in C# from cpu_history (the independent aggregate).</summary>
    private static (List<string> Hours, List<string> Days) Aggregate(List<(DateTime T, int P, int? I)> raw)
    {
        string Row(string key, IEnumerable<(DateTime T, int P, int? I)> g)
        {
            var l = g.ToList();
            var all = l.All(x => x.I.HasValue);
            return string.Join("|", key, l.Count, l.Sum(x => (long)x.P), l.Max(x => x.P),
                all ? l.Sum(x => (long)x.I!.Value).ToString(CultureInfo.InvariantCulture) : "NULL",
                all ? l.Max(x => 100 - x.I!.Value).ToString(CultureInfo.InvariantCulture) : "NULL");
        }
        var hours = raw.GroupBy(x => CpuRingRecord.HourKey(x.T)).OrderBy(g => g.Key, StringComparer.Ordinal).Select(g => Row(g.Key, g)).ToList();
        var days = raw.GroupBy(x => CpuRingRecord.DayKey(x.T)).OrderBy(g => g.Key, StringComparer.Ordinal).Select(g => Row(g.Key, g)).ToList();
        return (hours, days);
    }

    private async Task Run(string server)
    {
        var folder = LiveFactAttribute.RequireArmed(Var);
        Assert.False(folder.StartsWith(@"C:\SQLTriage-Service", StringComparison.OrdinalIgnoreCase), "refused: the live install's folder");
        Directory.CreateDirectory(folder);
        var tag = server.Split('\\').Last();
        _logPath = Path.Combine(folder, $"cpu-history-live-{tag}.txt");
        var db = Path.Combine(folder, $"governance-history-{tag}-{DateTime.UtcNow:yyyyMMddHHmmss}.db");
        L($"=== {server} {DateTime.UtcNow:o} store {db}");

        var store = new HistoricalPerformanceService(NullLogger<HistoricalPerformanceService>.Instance, dbPath: db);
        _owned.Add(store);
        var manager = new ServerConnectionManager(NullLogger<ServerConnectionManager>.Instance, seats: null,
            connectionsFilePath: Path.Combine(folder, $"sc-{Guid.NewGuid():N}.json"));
        var svc = new ResourceHistoryCollectorService(NullLogger<ResourceHistoryCollectorService>.Instance, manager, store);
        _owned.Add(svc);
        var conn = new ServerConnection { ServerNames = server, UseWindowsAuthentication = true, TrustServerCertificate = true, ConnectionTimeout = 10 };

        // ── Acceptance 1 ──
        var first = await svc.CollectServerAsync(conn, server, CancellationToken.None);
        var shred1 = await IndependentShred(server);
        var stored1 = Stored(db, server);
        L($"read 1: ring records {first.Records}, skipped {first.Skipped}, written {first.Written}, store failed {first.StoreFailed}, failure {first.Failure ?? "none"}");
        L($"read 1: independent shred {shred1.Count} records, stored rows {stored1.Count}");
        Assert.Null(first.Failure);
        Assert.False(first.StoreFailed);
        Assert.Equal(0, first.Skipped);
        Assert.Equal(first.Records, first.Written);   // one row per ring record (an empty store; records are ~60 s apart)
        Assert.Equal(stored1.Count, first.Written);

        var unmatchedStored = 0;
        foreach (var row in stored1)
        {
            var m = shred1.Where(s => Math.Abs((Second(s.T) - row.T).TotalSeconds) <= 1.0).ToList();
            if (m.Count == 0) { unmatchedStored++; L($"  stored {CpuRingRecord.SecondKey(row.T)} has no shred record (left the ring between the two reads?)"); continue; }
            Assert.True(m.Count == 1, $"two shred records within 1 s of {row.T:o}");
            Assert.Equal(m[0].P, row.P);
            Assert.Equal(m[0].I, row.I);
        }
        var unmatchedShred = shred1.Count(s => !stored1.Any(row => Math.Abs((Second(s.T) - row.T).TotalSeconds) <= 1.0));
        L($"read 1: {stored1.Count - unmatchedStored} stored rows equal their shred record (second within 1 s, both percentages equal); "
          + $"{unmatchedStored} stored and {unmatchedShred} shred record(s) unmatched (the ends of the ring between two round trips)");
        Assert.True(unmatchedStored + unmatchedShred <= 2, "more than two records differ between the collector's read and the independent shred");
        Assert.True(stored1.Count > 100, $"only {stored1.Count} ring records: the instance restarted recently? (expected 167 or more)");
        var mark1 = Mark(db, server);
        L($"read 1: ring mark {(mark1 is { } m1 ? m1.RunId + " at " + m1.RingMs : "none")}");
        Assert.NotNull(mark1);
        Assert.False(string.IsNullOrEmpty(mark1!.Value.RunId));

        // ── Acceptance 2 ──
        await Task.Delay(TimeSpan.FromSeconds(65));
        var second = await svc.CollectServerAsync(conn, server, CancellationToken.None);
        var stored2 = Stored(db, server);
        var shred2 = await IndependentShred(server);
        var newInShred = shred2.Count(s => s.T > stored1.Last().T.AddSeconds(30));
        L($"read 2 (65 s later): ring records {second.Records}, written {second.Written}; stored rows {stored1.Count} -> {stored2.Count}; "
          + $"shred records newer than the first read's newest: {newInShred}");
        Assert.Null(second.Failure);
        var mark2 = Mark(db, server);
        L($"read 2: ring mark {(mark2 is { } m2 ? m2.RunId + " at " + m2.RingMs : "none")} (the same run as read 1: {mark2?.RunId == mark1.Value.RunId})");
        Assert.Equal(mark1.Value.RunId, mark2?.RunId);   // statement 1 read twice, 65 s apart, names the same run
        Assert.True(mark2!.Value.RingMs > mark1.Value.RingMs, "the mark did not move to the newer record");
        Assert.InRange(second.Written, 1, 3);
        Assert.Equal(stored1.Count + second.Written, stored2.Count);
        Assert.True(Math.Abs(newInShred - second.Written) <= 1, "the second read did not add exactly the new records");
        Assert.Equal(stored2.Count, stored2.Select(r => r.T).Distinct().Count());
        for (var k = 1; k < stored2.Count; k++)
            Assert.True(stored2[k].T - stored2[k - 1].T > CpuRingRecord.NewAfter, $"two rows within 30 s at {stored2[k].T:o}: a duplicate");

        var (hours, days) = Aggregate(stored2);
        var storedHours = RollupRows(db, "cpu_hourly", "hour_utc", server);
        var storedDays = RollupRows(db, "cpu_daily", "day_utc", server);
        L($"rollups: {storedHours.Count} hourly and {storedDays.Count} daily rows; independent aggregate {hours.Count} and {days.Count}");
        foreach (var h in storedHours) L("  hourly " + h);
        foreach (var d in storedDays) L("  daily  " + d);
        Assert.Equal(hours, storedHours);
        Assert.Equal(days, storedDays);
        L($"=== {server} PASS");
    }
}
