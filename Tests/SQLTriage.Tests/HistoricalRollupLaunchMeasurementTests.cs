/* In the name of God, the Merciful, the Compassionate */

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging.Abstractions;
using SQLTriage.Data;
using SQLTriage.Data.Services;
using Xunit;
using Xunit.Abstractions;

namespace SQLTriage.Tests;

/// <summary>
/// MEASUREMENT harness, not a regression test (lane desktop-service-folder-hang, INV-2/INV-3 numbers, 2026-10-09).
/// Armed by <c>SQLTRIAGE_DSFH_MEASURE_OUT</c> (a scratch folder under C:\temp); unarmed it SKIPS.
///
/// <para>Seeds a scratch governance-history.db shaped like the live file (14 days of raw wait stats, 3 servers,
/// 100 wait types, one snapshot every 260 s: about 1.4M rows, production formats and the production raw DDL), then
/// times, on byte-identical copies: (1) the BASE launch rollup, replayed as the SQL text of
/// <c>HistoricalPerformanceService</c> at 1577fd41 with <c>fullBackfill: true</c> (hourly from the epoch, daily over
/// every day, the three purges), and (2) this tree's <see cref="HistoricalPerformanceService.RunRollupAsync"/>; each with
/// the hourly table filled to the last completed hour (the live shape) and with it empty. It also reports EXPLAIN QUERY
/// PLAN for the hourly SELECT, MIN(recorded_at) and the raw DELETE before and after <c>idx_wait_history_recorded</c>,
/// and that index's build time and size. Results go to <c>&lt;out&gt;/measure-*.txt</c>; the scratch DBs are deleted.</para>
/// </summary>
public sealed class HistoricalRollupLaunchMeasurementTests
{
    public sealed class LiveFactAttribute : FactAttribute
    {
        public LiveFactAttribute(params string[] required)
        {
            var missing = required.Where(v => string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable(v))).ToList();
            if (missing.Count > 0) Skip = "live harness not armed; set " + string.Join(", ", missing);
        }
    }

    private const string OutVar = "SQLTRIAGE_DSFH_MEASURE_OUT";
    private readonly ITestOutputHelper _out;
    private readonly StringBuilder _log = new();
    public HistoricalRollupLaunchMeasurementTests(ITestOutputHelper output) => _out = output;

    private void L(string s) { _out.WriteLine(s); _log.AppendLine(s); }

    private static string Cs(string path) => $"Data Source={path};Mode=ReadWriteCreate;Cache=Shared";

    // Production raw DDL (WaitStatsHistoryService at 1577fd41), WITHOUT the recorded_at index this lane adds.
    private const string RawDdl = @"
        CREATE TABLE IF NOT EXISTS wait_stats_history (
            server_name      TEXT    NOT NULL,
            recorded_at      TEXT    NOT NULL,
            wait_type        TEXT    NOT NULL,
            category         TEXT    NOT NULL,
            delta_wait_ms    INTEGER NOT NULL,
            delta_tasks      INTEGER NOT NULL,
            delta_signal_ms  INTEGER NOT NULL,
            snapshot_id      TEXT    NOT NULL,
            covered_seconds  REAL,
            PRIMARY KEY (server_name, snapshot_id, wait_type)
        );
        CREATE INDEX IF NOT EXISTS idx_wait_history_lookup ON wait_stats_history (server_name, wait_type, recorded_at);
        CREATE INDEX IF NOT EXISTS idx_wait_history_category ON wait_stats_history (server_name, category, recorded_at);";

    private const string IndexDdl = "CREATE INDEX IF NOT EXISTS idx_wait_history_recorded ON wait_stats_history (recorded_at);";

    // BASE SQL: the statements of HistoricalPerformanceService.cs at 1577fd41, whitespace condensed (:181-205 hourly, :221-236 daily, :261-270 purges).
    private const string BaseHourly = @"
        INSERT OR REPLACE INTO wait_stats_hourly
            (server_name, hour_utc, wait_type, avg_wait_time_ms, max_wait_time_ms, sample_count)
        SELECT server_name, strftime('%Y-%m-%dT%H:00:00.0000000Z', recorded_at) AS hour_utc, wait_type,
               AVG(delta_wait_ms) AS avg_wait_time_ms, MAX(delta_wait_ms) AS max_wait_time_ms, COUNT(*) AS sample_count
        FROM wait_stats_history WHERE recorded_at >= @from AND recorded_at < @to
        GROUP BY server_name, hour_utc, wait_type;";
    private const string BaseDaily = @"
        INSERT OR REPLACE INTO wait_stats_daily
            (server_name, day_utc, wait_type, avg_wait_time_ms, max_wait_time_ms, sample_count)
        SELECT server_name, substr(hour_utc, 1, 10) AS day_utc, wait_type,
               SUM(avg_wait_time_ms * sample_count) / SUM(sample_count) AS avg_wait_time_ms,
               MAX(max_wait_time_ms) AS max_wait_time_ms, SUM(sample_count) AS sample_count
        FROM wait_stats_hourly WHERE substr(hour_utc, 1, 10) >= @cutoff
        GROUP BY server_name, day_utc, wait_type;";

    private static long Exec(SqliteConnection c, string sql, params (string, object)[] ps)
    {
        using var cmd = c.CreateCommand();
        cmd.CommandText = sql;
        cmd.CommandTimeout = 0;
        foreach (var (n, v) in ps) cmd.Parameters.AddWithValue(n, v);
        return cmd.ExecuteNonQuery();
    }

    private static long Scalar(SqliteConnection c, string sql)
    {
        using var cmd = c.CreateCommand();
        cmd.CommandText = sql;
        cmd.CommandTimeout = 0;
        return Convert.ToInt64(cmd.ExecuteScalar());
    }

    private void Plan(SqliteConnection c, string label, string sql, params (string, object)[] ps)
    {
        using var cmd = c.CreateCommand();
        cmd.CommandText = "EXPLAIN QUERY PLAN " + sql;
        foreach (var (n, v) in ps) cmd.Parameters.AddWithValue(n, v);
        using var r = cmd.ExecuteReader();
        var rows = new List<string>();
        while (r.Read()) rows.Add(r.GetValue(r.FieldCount - 1)?.ToString() ?? "");
        L($"PLAN {label}: {string.Join(" | ", rows)}");
    }

    private static void Checkpoint(string path)
    {
        using (var c = SqliteCipherHelper.OpenEncrypted(Cs(path))) Exec(c, "PRAGMA wal_checkpoint(TRUNCATE);");
        SqliteConnection.ClearAllPools();
    }

    private static string CopyDb(string src, string dst)
    {
        Checkpoint(src);
        File.Copy(src, dst, overwrite: true);
        return dst;
    }

    private static void DeleteDb(string path)
    {
        SqliteConnection.ClearAllPools();
        foreach (var p in new[] { path, path + "-wal", path + "-shm" })
            try { File.Delete(p); } catch { /* scratch */ }
    }

    private (double hourly, double daily, double purge, long hRows, long dRows) RunBase(string path)
    {
        var now = DateTime.UtcNow;
        var cutoffHour = now.Date.Add(TimeSpan.FromHours(now.Hour));
        using var c = SqliteCipherHelper.OpenEncrypted(Cs(path));
        var sw = Stopwatch.StartNew();
        var h = Exec(c, BaseHourly, ("@from", DateTime.UnixEpoch.ToString("o")), ("@to", cutoffHour.ToString("o")));
        var th = sw.Elapsed.TotalSeconds; sw.Restart();
        var d = Exec(c, BaseDaily, ("@cutoff", now.Date.AddDays(-365).ToString("yyyy-MM-dd")));
        var td = sw.Elapsed.TotalSeconds; sw.Restart();
        Exec(c, "DELETE FROM wait_stats_history WHERE recorded_at < @cutoff;", ("@cutoff", now.AddDays(-14).ToString("o")));
        Exec(c, "DELETE FROM wait_stats_hourly WHERE hour_utc < @cutoff;", ("@cutoff", now.AddDays(-90).ToString("o")));
        Exec(c, "DELETE FROM wait_stats_daily WHERE day_utc < @cutoff;", ("@cutoff", now.AddDays(-365).ToString("yyyy-MM-dd")));
        Exec(c, "PRAGMA incremental_vacuum;");
        return (th, td, sw.Elapsed.TotalSeconds, h, d);
    }

    private async Task<double> RunNew(string path, string label)
    {
        using var svc = new HistoricalPerformanceService(NullLogger<HistoricalPerformanceService>.Instance, dbPath: path);
        var sw = Stopwatch.StartNew();
        await svc.RunRollupAsync(CancellationToken.None);
        var t = sw.Elapsed.TotalSeconds;
        L($"NEW {label}: RunRollupAsync {t:F3} s, hourly transactions {svc.LastHourlyTransactionCount}, daily from {svc.LastDailyFromDay}");
        return t;
    }

    [LiveFact(OutVar)]
    public async Task Measure_launch_rollup_base_vs_this_tree()
    {
        var outDir = Environment.GetEnvironmentVariable(OutVar)!;
        Assert.StartsWith(@"C:\temp\", Path.GetFullPath(outDir), StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("SQLTriage-Service", outDir, StringComparison.OrdinalIgnoreCase);
        var work = Path.Combine(outDir, "work-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(work);
        L($"measure start {DateTime.Now:yyyy-MM-dd HH:mm:ss zzz}, pid {Environment.ProcessId}, assembly {typeof(HistoricalPerformanceService).Assembly.Location}");

        var seed = Path.Combine(work, "seed.db");
        try
        {
            // Schema exactly as the app creates it: the rollup service's tables, then the raw table's production DDL.
            new HistoricalPerformanceService(NullLogger<HistoricalPerformanceService>.Instance, dbPath: seed).Dispose();
            var now = DateTime.UtcNow;
            var start = now.AddDays(-14).AddMinutes(10);
            const int interval = 260;
            int snaps = (int)((now - start).TotalSeconds / interval);
            long startEpoch = new DateTimeOffset(start).ToUnixTimeSeconds();
            var sw = Stopwatch.StartNew();
            using (var c = SqliteCipherHelper.OpenEncrypted(Cs(seed)))
            {
                Exec(c, RawDdl);
                using var tx = c.BeginTransaction();
                using var cmd = c.CreateCommand();
                cmd.Transaction = tx;
                cmd.CommandTimeout = 0;
                // recorded_at in DateTime.ToString("o") shape for a UTC time ("yyyy-MM-ddTHH:mm:ss.fffffffZ").
                cmd.CommandText = @"
                    WITH RECURSIVE snap(k) AS (SELECT 0 UNION ALL SELECT k + 1 FROM snap WHERE k < @snaps - 1),
                         wt(w) AS (SELECT 1 UNION ALL SELECT w + 1 FROM wt WHERE w < 100),
                         srv(s) AS (VALUES ('SRV-A'), ('SRV-B'), ('SRV-C'))
                    INSERT INTO wait_stats_history
                        (server_name, recorded_at, wait_type, category, delta_wait_ms, delta_tasks, delta_signal_ms, snapshot_id)
                    SELECT s,
                           strftime('%Y-%m-%dT%H:%M:%S', @e + k * @iv, 'unixepoch') || '.0000000Z',
                           'WAIT_TYPE_' || w, 'Other', abs(random() % 5000), abs(random() % 50), abs(random() % 100),
                           printf('%s-%08d', s, k)
                    FROM snap, srv, wt;";
                cmd.Parameters.AddWithValue("@snaps", snaps);
                cmd.Parameters.AddWithValue("@e", startEpoch);
                cmd.Parameters.AddWithValue("@iv", interval);
                cmd.ExecuteNonQuery();
                tx.Commit();
                L($"SEED raw rows {Scalar(c, "SELECT COUNT(*) FROM wait_stats_history;")} over {snaps} snapshots x 3 servers x 100 wait types, {sw.Elapsed.TotalSeconds:F1} s");

                var cutoffHour = now.Date.Add(TimeSpan.FromHours(now.Hour));
                var p2 = ("@from", (object)cutoffHour.AddHours(-2).ToString("o"));
                var pt = ("@to", (object)cutoffHour.ToString("o"));
                const string hourlySelect = "SELECT server_name, strftime('%Y-%m-%dT%H:00:00.0000000Z', recorded_at) AS hour_utc, wait_type, AVG(delta_wait_ms), MAX(delta_wait_ms), COUNT(*) FROM wait_stats_history WHERE recorded_at >= @from AND recorded_at < @to GROUP BY server_name, hour_utc, wait_type";
                const string rawDelete = "DELETE FROM wait_stats_history WHERE recorded_at < @cutoff";
                var pc = ("@cutoff", (object)now.AddDays(-14).ToString("o"));
                Plan(c, "BEFORE hourly SELECT", hourlySelect, p2, pt);
                Plan(c, "BEFORE MIN(recorded_at)", "SELECT MIN(recorded_at) FROM wait_stats_history");
                Plan(c, "BEFORE raw DELETE (WaitStatsHistoryService.cs:192 = HistoricalPerformanceService raw purge)", rawDelete, pc);
            }

            var empty = CopyDb(seed, Path.Combine(work, "empty.db"));

            // The live shape: hourly + daily filled up to the last completed hour (as the service leaves them).
            var swFill = Stopwatch.StartNew();
            var fill = RunBase(seed);
            L($"FILL (untimed prep, base SQL) hourly rows {fill.hRows}, daily rows {fill.dRows}, {swFill.Elapsed.TotalSeconds:F1} s");

            // 1) live shape, base
            var liveBase = CopyDb(seed, Path.Combine(work, "live-base.db"));
            var b = RunBase(liveBase);
            L($"BASE live-shaped: hourly {b.hourly:F3} s (+{b.hRows}), daily {b.daily:F3} s (+{b.dRows}), purge {b.purge:F3} s, TOTAL {b.hourly + b.daily + b.purge:F3} s");
            DeleteDb(liveBase);

            // 2) live shape, this tree WITHOUT the new index (isolates the batching/watermark change)
            var liveNoIx = CopyDb(seed, Path.Combine(work, "live-noindex.db"));
            await RunNew(liveNoIx, "live-shaped, no recorded_at index");
            DeleteDb(liveNoIx);

            // 3) live shape, this tree WITH the index (as WaitStatsHistoryService now creates it): index build timed
            var liveNew = CopyDb(seed, Path.Combine(work, "live-new.db"));
            using (var c = SqliteCipherHelper.OpenEncrypted(Cs(liveNew)))
            {
                var pages0 = Scalar(c, "PRAGMA page_count;");
                var pageSize = Scalar(c, "PRAGMA page_size;");
                var swIx = Stopwatch.StartNew();
                Exec(c, IndexDdl);
                var ixS = swIx.Elapsed.TotalSeconds;
                var pages1 = Scalar(c, "PRAGMA page_count;");
                var free1 = Scalar(c, "PRAGMA freelist_count;");
                L($"INDEX idx_wait_history_recorded build {ixS:F3} s; file grew {(pages1 - pages0) * pageSize / 1048576.0:F1} MB ({pages1 - pages0} pages of {pageSize} B; freelist after {free1})");
                var now2 = DateTime.UtcNow;
                var cutoffHour = now2.Date.Add(TimeSpan.FromHours(now2.Hour));
                Plan(c, "AFTER hourly SELECT", "SELECT server_name, strftime('%Y-%m-%dT%H:00:00.0000000Z', recorded_at) AS hour_utc, wait_type, AVG(delta_wait_ms), MAX(delta_wait_ms), COUNT(*) FROM wait_stats_history WHERE recorded_at >= @from AND recorded_at < @to GROUP BY server_name, hour_utc, wait_type",
                    ("@from", cutoffHour.AddHours(-2).ToString("o")), ("@to", cutoffHour.ToString("o")));
                Plan(c, "AFTER MIN(recorded_at)", "SELECT MIN(recorded_at) FROM wait_stats_history");
                Plan(c, "AFTER raw DELETE", "DELETE FROM wait_stats_history WHERE recorded_at < @cutoff", ("@cutoff", now2.AddDays(-14).ToString("o")));
            }
            SqliteConnection.ClearAllPools();
            await RunNew(liveNew, "live-shaped, with index");
            await RunNew(liveNew, "live-shaped, with index, second call (steady-state tick)");
            DeleteDb(liveNew);

            // 4) empty hourly, base vs this tree (with the index)
            var emptyBase = CopyDb(empty, Path.Combine(work, "empty-base.db"));
            var eb = RunBase(emptyBase);
            L($"BASE empty-hourly: hourly {eb.hourly:F3} s (+{eb.hRows}), daily {eb.daily:F3} s (+{eb.dRows}), purge {eb.purge:F3} s, TOTAL {eb.hourly + eb.daily + eb.purge:F3} s");
            DeleteDb(emptyBase);
            using (var c = SqliteCipherHelper.OpenEncrypted(Cs(empty))) Exec(c, IndexDdl);
            SqliteConnection.ClearAllPools();
            await RunNew(empty, "empty-hourly, with index");
            DeleteDb(empty);
        }
        finally
        {
            DeleteDb(seed);
            L($"measure end {DateTime.Now:yyyy-MM-dd HH:mm:ss zzz}");
            File.WriteAllText(Path.Combine(outDir, $"measure-{DateTime.Now:yyyyMMdd-HHmmss}-{Environment.ProcessId}.txt"), _log.ToString());
            try { Directory.Delete(work, recursive: true); } catch { /* scratch */ }
        }
    }
}
