/* In the name of God, the Merciful, the Compassionate */

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using SQLTriage.Data;
using SQLTriage.Data.Services;
using SQLTriage.Data.Services.WaitAnalysis;
using Xunit;
using Xunit.Abstractions;

namespace SQLTriage.Tests;

/// <summary>
/// Armed by <c>SQLTRIAGE_WAIT_COMPACTION_LIVE</c> = a SCRATCH folder that is a COPY of this test's build output, holding
/// a COPY of a live <c>governance-history.db</c> (+wal/shm) and a byte copy of the cipher key at <c>config/.sqlite-cipher-key</c>
/// (the opener reads the key beside the running dll, so the test must run from that copy). Unarmed it SKIPS. It refuses
/// any folder under <c>C:\SQLTriage-Service</c>. On the copy: step 0 (the start step, which must repair the pre-repair
/// file), then BEFORE numbers, then this build's schema, rollup, compaction, purge and page return, then AFTER numbers:
/// bytes (file, page_count, freelist, rows; per-object bytes are measured outside by dropping objects on copies, since this
/// build's SQLCipher has no dbstat), rows per server per day, every window the panel offers plus one
/// aligned 360-minute window (reader answers per wait type and the dropped ms), the rollup tables' hashes, the purge's
/// returned pages, and EXPLAIN QUERY PLAN of every raw reader at the base schema and at this build's. Results go to the
/// test output and to <c>&lt;folder&gt;/wait-compaction-live.txt</c>.
/// </summary>
public sealed class WaitHistoryCompactionLiveTests
{
    private const string Var = "SQLTRIAGE_WAIT_COMPACTION_LIVE";
    private static readonly CultureInfo Inv = CultureInfo.InvariantCulture;
    private readonly ITestOutputHelper _out;
    private readonly StringBuilder _log = new();
    private string _logPath = "";

    public WaitHistoryCompactionLiveTests(ITestOutputHelper output) => _out = output;

    private void L(string s)
    {
        _out.WriteLine(s);
        _log.AppendLine(s);
        if (_logPath.Length > 0) File.AppendAllText(_logPath, s + Environment.NewLine);
    }

    private static string Cs(string path) => $"Data Source={path};Mode=ReadWriteCreate;Cache=Shared";

    private sealed class ListSink : Serilog.Core.ILogEventSink
    {
        public readonly List<string> Lines = new();
        public void Emit(Serilog.Events.LogEvent e) { lock (Lines) Lines.Add($"[{e.Level}] {e.RenderMessage()}"); }
    }

    // The base readers' SQL (dev a37ebd1c, WaitStatsHistoryService.cs:187-191, :214-217, :239; HistoricalPerformanceService.cs:221, :265-279, :358).
    private static readonly (string Name, string Sql)[] BaseReaders =
    {
        ("window", "SELECT snapshot_id, recorded_at, wait_type, category, delta_wait_ms, delta_tasks, delta_signal_ms FROM wait_stats_history WHERE server_name = @s AND recorded_at >= @from AND recorded_at <= @to"),
        ("prior", "SELECT MAX(recorded_at) FROM wait_stats_history WHERE server_name = @s AND recorded_at < @oldest"),
        ("purge", "DELETE FROM wait_stats_history WHERE recorded_at < @cutoff"),
        ("rollup MIN", "SELECT MIN(recorded_at) FROM wait_stats_history"),
        ("rollup hourly", "INSERT OR REPLACE INTO wait_stats_hourly (server_name, hour_utc, wait_type, avg_wait_time_ms, max_wait_time_ms, sample_count) SELECT server_name, strftime('%Y-%m-%dT%H:00:00.0000000Z', recorded_at) AS hour_utc, wait_type, AVG(delta_wait_ms), MAX(delta_wait_ms), COUNT(*) FROM wait_stats_history WHERE recorded_at >= @from AND recorded_at < @to GROUP BY server_name, hour_utc, wait_type"),
    };

    private static (string Name, string Sql)[] TipReaders() => new[]
    {
        ("window", WaitStatsHistoryService.WindowSelectSql), ("prior", WaitStatsHistoryService.PriorLookupSql),
        ("purge (PurgeOld)", WaitStatsHistoryService.PurgeSql), ("rollup MIN", HistoricalPerformanceService.MinRawSql),
        ("rollup hourly", HistoricalPerformanceService.HourlyRollupSql), ("purge (PurgeAsync)", HistoricalPerformanceService.RawPurgeSql),
        ("compaction servers", WaitStatsHistoryService.CompactServersSql), ("compaction next", WaitStatsHistoryService.CompactNextSql),
        ("compaction hour", WaitStatsHistoryService.CompactHourSql), ("compaction delete", WaitStatsHistoryService.CompactDeleteSql),
        ("purge next hour (S28)", WaitStatsHistoryService.PurgeNextSql),
    };

    private void Plans(SqliteConnection c, string label, IEnumerable<(string Name, string Sql)> readers, string server, string at)
    {
        foreach (var (name, sql) in readers)
        {
            using var cmd = c.CreateCommand();
            cmd.CommandText = "EXPLAIN QUERY PLAN " + sql.Trim();
            foreach (var p in new[] { "@s", "@from", "@to", "@oldest", "@cutoff", "@bound" })
                if (sql.Contains(p, StringComparison.Ordinal)) cmd.Parameters.AddWithValue(p, p == "@s" ? server : at);
            var lines = new List<string>();
            using (var r = cmd.ExecuteReader()) while (r.Read()) lines.Add(Convert.ToString(r.GetValue(r.FieldCount - 1), Inv) ?? "");
            L($"PLAN {label} {name}: {string.Join(" | ", lines)}");
        }
    }

    private static long Scalar(SqliteConnection c, string sql, params (string, object)[] ps)
    {
        using var cmd = c.CreateCommand();
        cmd.CommandText = sql;
        cmd.CommandTimeout = 0;
        foreach (var (n, v) in ps) cmd.Parameters.AddWithValue(n, v);
        var o = cmd.ExecuteScalar();
        return o is null or DBNull ? -1 : Convert.ToInt64(o, Inv);
    }

    private sealed record Bytes(long File, long Wal, long Pages, long PageSize, long Free, Dictionary<string, long> Objects, long Rows,
        Dictionary<string, double> PerServerRowsPerDay);

    private Bytes Account(string label, string path, DateTime now)
    {
        SqliteConnection.ClearAllPools();
        using var c = SqliteCipherHelper.OpenEncrypted(Cs(path));
        // This build's SQLCipher has no dbstat: per-object bytes are measured outside the test by dropping each object on a
        // scratch copy of the BEFORE snapshot and of the AFTER file (the cadence lane's size.py method; evidence README).
        var objects = new Dictionary<string, long>(StringComparer.Ordinal);
        var rows = Scalar(c, "SELECT count(*) FROM wait_stats_history;");
        // Rows per server per day over six whole days well inside the 7-day window: [now - 7 d + 12 h, now - 1 d + 12 h).
        var from = now.AddDays(-6.5).ToString("o");
        var to = now.AddDays(-0.5).ToString("o");
        var perServer = new Dictionary<string, double>(StringComparer.Ordinal);
        using (var cmd = c.CreateCommand())
        {
            cmd.CommandText = "SELECT server_name, count(*) FROM wait_stats_history WHERE recorded_at >= @f AND recorded_at < @t GROUP BY server_name ORDER BY 1;";
            cmd.Parameters.AddWithValue("@f", from);
            cmd.Parameters.AddWithValue("@t", to);
            using var r = cmd.ExecuteReader();
            while (r.Read()) perServer[r.GetString(0)] = r.GetInt64(1) / 6.0;
        }
        var b = new Bytes(new FileInfo(path).Length, File.Exists(path + "-wal") ? new FileInfo(path + "-wal").Length : 0,
            Scalar(c, "PRAGMA page_count;"), Scalar(c, "PRAGMA page_size;"), Scalar(c, "PRAGMA freelist_count;"), objects, rows, perServer);
        L($"BYTES {label}: file {b.File} wal {b.Wal} page_count {b.Pages} page_size {b.PageSize} freelist {b.Free}; "
          + $"wait_stats_history rows {rows}");
        foreach (var (server, perDay) in perServer)
            L($"BYTES {label} rows per server per day (six whole days): {server}: {perDay:F0} rows/day");
        return b;
    }

    /// <summary>Every row of a rollup table as (key column, row text), doubles round-tripped.</summary>
    private static List<(string Key, string Row)> RollupRows(SqliteConnection c, string table, string key)
    {
        using var cmd = c.CreateCommand();
        cmd.CommandText = $"SELECT {key}, * FROM {table} ORDER BY server_name, {key}, wait_type;";
        var list = new List<(string, string)>();
        using var r = cmd.ExecuteReader();
        while (r.Read())
        {
            var sb = new StringBuilder();
            for (int i = 1; i < r.FieldCount; i++)
                sb.Append(r.GetValue(i) is double d ? d.ToString("R", Inv) : Convert.ToString(r.GetValue(i), Inv)).Append('|');
            list.Add((r.GetString(0), sb.ToString()));
        }
        return list;
    }

    private static string Hash(IEnumerable<(string Key, string Row)> rows, string? below)
    {
        var picked = rows.Where(x => below == null || string.CompareOrdinal(x.Key, below) < 0).Select(x => x.Row).ToList();
        return picked.Count + " rows sha256 " + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(string.Join("\n", picked))));
    }

    /// <summary>The BASE window reader: the base SQL and the summer, over rows that are all 30 s rows.</summary>
    private static (WaitWindowTotals? Totals, List<WaitHistoryRow> Rows) BaseWindow(SqliteConnection c, string server, DateTime from, DateTime to, int interval)
    {
        var rows = new List<WaitHistoryRow>();
        using (var cmd = c.CreateCommand())
        {
            cmd.CommandText = BaseReaders[0].Sql;
            cmd.Parameters.AddWithValue("@s", server);
            cmd.Parameters.AddWithValue("@from", from.ToString("o"));
            cmd.Parameters.AddWithValue("@to", to.ToString("o"));
            using var r = cmd.ExecuteReader();
            while (r.Read())
                rows.Add(new WaitHistoryRow(r.GetString(0), DateTime.Parse(r.GetString(1), Inv, DateTimeStyles.RoundtripKind).ToUniversalTime(),
                    r.GetString(2), r.GetString(3), r.GetInt64(4), r.GetInt64(5), r.GetInt64(6)));
        }
        if (rows.Count == 0) return (null, rows);
        DateTime? prior = null;
        using (var cmd = c.CreateCommand())
        {
            cmd.CommandText = BaseReaders[1].Sql;
            cmd.Parameters.AddWithValue("@s", server);
            cmd.Parameters.AddWithValue("@oldest", rows.Min(x => x.RecordedAtUtc).ToString("o"));
            if (cmd.ExecuteScalar() is string t) prior = DateTime.Parse(t, Inv, DateTimeStyles.RoundtripKind).ToUniversalTime();
        }
        return (WaitWindowSummer.Sum(rows, prior, interval), rows);
    }

    /// <summary>The wait ms per type the compaction rule drops from the 30 s rows of one window (buckets that end at or
    /// before the bound), computed independently of the product's compaction: per bucket per type sum &lt; 10, unless every
    /// type is under 10, when the largest (ties by name) is kept.</summary>
    private static Dictionary<string, long> ExpectedDrops(List<WaitHistoryRow> rows, DateTime bound)
    {
        var drops = new Dictionary<string, long>(StringComparer.Ordinal);
        var b = WaitStatsHistoryService.BucketEpoch(bound);
        foreach (var bucket in rows.GroupBy(r => WaitStatsHistoryService.BucketEpoch(r.RecordedAtUtc)).Where(g => g.Key + 300 <= b))
        {
            var sums = bucket.GroupBy(r => r.WaitType, StringComparer.Ordinal).Select(g => (Type: g.Key, Ms: g.Sum(r => r.DeltaWaitMs))).ToList();
            var keep = sums.Where(t => t.Ms >= 10).Select(t => t.Type).ToHashSet(StringComparer.Ordinal);
            if (keep.Count == 0) keep.Add(sums.OrderByDescending(t => t.Ms).ThenBy(t => t.Type, StringComparer.Ordinal).First().Type);
            foreach (var t in sums.Where(t => !keep.Contains(t.Type)))
                drops[t.Type] = (drops.TryGetValue(t.Type, out var v) ? v : 0) + t.Ms;
        }
        return drops;
    }

    [LiveFact(Var)]
    public async Task Compaction_purge_and_page_return_on_a_copy_of_the_live_store()
    {
        var dir = LiveFactAttribute.RequireArmed(Var);
        var full = Path.GetFullPath(dir);
        Assert.False(full.StartsWith(@"C:\SQLTriage-Service", StringComparison.OrdinalIgnoreCase), "REFUSED: the live service folder");
        Assert.True(string.Equals(Path.GetFullPath(AppContext.BaseDirectory).TrimEnd('\\'), full.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase),
            $"run from the copy of the build output that holds the store and its key ({full}); this dll runs from {AppContext.BaseDirectory}");
        var path = Path.Combine(full, "governance-history.db");
        Assert.True(File.Exists(path), "no governance-history.db copy in " + full);
        _logPath = Path.Combine(full, "wait-compaction-live.txt");
        File.WriteAllText(_logPath, "");
        L($"copy {path}: {new FileInfo(path).Length} bytes at {DateTime.UtcNow:o}");

        // ── step 0 (F2): the start step on the copy; the pre-repair file must be repaired. ──
        var sink = new ListSink();
        var log = new Serilog.LoggerConfiguration().MinimumLevel.Verbose().WriteTo.Sink(sink).CreateLogger();
        var outcomes = SqliteCipherHelper.ConvertStores(full, log, SqliteCipherHelper.FreeDiskBytes,
            SqliteCipherHelper.AvailablePhysicalMemoryBytes, SqliteCipherHelper.ConvertBusySeconds);
        var gov = outcomes.Single(o => o.Store == "governance-history.db");
        L($"STEP0 {gov.Result}: {gov.BytesBefore} -> {gov.BytesAfter} bytes, {gov.Seconds:F1} s");
        foreach (var line in sink.Lines) L("STEP0 log " + line);
        Assert.Equal(SqliteCipherHelper.StoreFormatResult.Repaired, gov.Result);
        SqliteConnection.ClearAllPools();
        // The BEFORE snapshot for the per-object bytes measured outside (the AFTER file is the copy itself at the end).
        File.Copy(path, Path.Combine(full, "governance-history.before-step0.db"), overwrite: true);

        // ── BEFORE ──
        DateTime now;
        List<string> servers;
        using (var c = SqliteCipherHelper.OpenEncrypted(Cs(path)))
        {
            using (var cmd = c.CreateCommand())
            {
                cmd.CommandText = "SELECT MAX(recorded_at) FROM wait_stats_history;";
                now = DateTime.Parse((string)cmd.ExecuteScalar()!, Inv, DateTimeStyles.RoundtripKind).ToUniversalTime().AddSeconds(30);
            }
            servers = new List<string>();
            using (var cmd = c.CreateCommand())
            {
                cmd.CommandText = "SELECT DISTINCT server_name FROM wait_stats_history ORDER BY 1;";
                using var r = cmd.ExecuteReader();
                while (r.Read()) servers.Add(r.GetString(0));
            }
            L($"nowUtc {now:o} (MAX(recorded_at) + 30 s); servers {string.Join(", ", servers)}");
            Plans(c, "BASE", BaseReaders, servers[0], now.AddHours(-3).ToString("o"));
        }
        var before = Account("BEFORE", path, now);

        // The window (each toolbar window ending at now, plus an aligned 360 min ending 2 h before now), per server.
        var alignedEnd = DateTime.UnixEpoch.AddSeconds(WaitStatsHistoryService.BucketEpoch(now.AddHours(-2)));
        var windows = new (string Name, DateTime From, DateTime To, bool Aligned)[]
        {
            ("5 min", now.AddMinutes(-5), now, false), ("15 min", now.AddMinutes(-15), now, false), ("60 min", now.AddMinutes(-60), now, false),
            ("360 min", now.AddMinutes(-360), now, false), ("1440 min", now.AddMinutes(-1440), now, false), ("10080 min", now.AddMinutes(-10080), now, false),
            ($"aligned 360 min to {alignedEnd:o}", alignedEnd.AddMinutes(-360), alignedEnd, true),
        };
        const int interval = 30;
        var beforeAnswers = new Dictionary<(string, string), (WaitWindowTotals? T, List<WaitHistoryRow> Rows)>();
        List<(string Key, string Row)> hourlyBefore, dailyBefore;
        using (var c = SqliteCipherHelper.OpenEncrypted(Cs(path)))
        {
            foreach (var s in servers)
                foreach (var w in windows)
                    beforeAnswers[(s, w.Name)] = BaseWindow(c, s, w.From, w.To, interval);
            hourlyBefore = RollupRows(c, "wait_stats_hourly", "hour_utc");
            dailyBefore = RollupRows(c, "wait_stats_daily", "day_utc");
        }

        // ── this build: schema (grain column, index changes), then the rollup run(s): hourly, daily, compaction, purge, page return ──
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>()).Build();
        using var history = new WaitStatsHistoryService(NullLogger<WaitStatsHistoryService>.Instance, 7, config, path) { UtcNow = () => now };
        using var rollup = new HistoricalPerformanceService(NullLogger<HistoricalPerformanceService>.Instance, dbPath: path) { UtcNow = () => now };
        using (var c = SqliteCipherHelper.OpenEncrypted(Cs(path)))
            Plans(c, "TIP", TipReaders(), servers[0], now.AddHours(-3).ToString("o"));
        var runs = 0;
        do
        {
            var sw = System.Diagnostics.Stopwatch.StartNew();
            await rollup.RunRollupAsync(CancellationToken.None);
            runs++;
            L($"RUN {runs}: {sw.Elapsed.TotalSeconds:F1} s; bound {rollup.LastCompactBound:o}; compaction {rollup.LastCompaction}; "
              + $"raw purge {rollup.LastRawPurge}; purge page return {rollup.LastPageReturn}");
            Assert.NotNull(rollup.LastCompaction);
            Assert.NotNull(rollup.LastRawPurge);
            Assert.NotNull(rollup.LastPageReturn);
            var rp = rollup.LastRawPurge!.Value;
            // S28: the largest WAL file seen just before one of the raw purge's checkpoints. The first batch's figure also
            // holds the compaction's frames (it runs just before, with no TRUNCATE of its own); each later batch's is its own.
            L($"S28 RUN {runs}: raw purge deleted {rp.Deleted} rows in {rp.Batches} one-hour batch(es); largest WAL before one of its "
              + $"checkpoints {rp.MaxWalBytes} bytes (the first batch's includes the compaction's frames)"
              + (rp.Batches > 0 ? $"; {rp.Deleted / rp.Batches} rows per batch on average" : ""));
        } while ((rollup.LastCompaction!.Value.OutOfTime || !rollup.LastRawPurge!.Value.Finished) && runs < 40);
        var bound = rollup.LastCompactBound!.Value;
        var after = Account("AFTER", path, now);
        L($"P5 purge: the last run's page return {rollup.LastPageReturn}; freelist after {after.Free}");

        // ── rollup hashes (P4): hours before the bound and days before the bound's day keep their bytes (I2) ──
        var p4 = new List<string>();
        using (var c = SqliteCipherHelper.OpenEncrypted(Cs(path)))
        {
            var hourKey = bound.ToString("yyyy-MM-dd'T'HH':00:00.0000000Z'", Inv);
            var dayKey = bound.ToString("yyyy-MM-dd", Inv);
            foreach (var (name, beforeRows, afterRows, cut) in new[]
                     {
                         ("wait_stats_hourly", hourlyBefore, RollupRows(c, "wait_stats_hourly", "hour_utc"), hourKey),
                         ("wait_stats_daily", dailyBefore, RollupRows(c, "wait_stats_daily", "day_utc"), dayKey),
                     })
            {
                var hb = Hash(beforeRows, cut);
                var ha = Hash(afterRows, cut);
                L($"P4 {name} rows with key < {cut}: before {hb}; after {ha}; {(hb == ha ? "IDENTICAL" : "DIFFERENT")}");
                L($"P4 {name} whole table: before {Hash(beforeRows, null)}; after {Hash(afterRows, null)}");
                var beforeSet = beforeRows.Select(x => x.Row).ToHashSet(StringComparer.Ordinal);
                var afterSet = afterRows.Select(x => x.Row).ToHashSet(StringComparer.Ordinal);
                L($"P4 {name}: {afterRows.Count(x => !beforeSet.Contains(x.Row))} rows new or changed after, keys "
                  + string.Join(", ", afterRows.Where(x => !beforeSet.Contains(x.Row)).Select(x => x.Key).Distinct().Take(12))
                  + $"; {beforeRows.Count(x => !afterSet.Contains(x.Row))} rows gone or changed, keys "
                  + string.Join(", ", beforeRows.Where(x => !afterSet.Contains(x.Row)).Select(x => x.Key).Distinct().Take(12)));
                if (hb != ha) p4.Add(name);
            }
        }

        // ── reader answers (P3) ──
        var problems = new List<string>();
        foreach (var s in servers)
            foreach (var w in windows)
            {
                var (b, rows) = beforeAnswers[(s, w.Name)];
                history.UtcNow = () => w.To;
                var a = history.GetWindowTotals(s, (int)Math.Round((w.To - w.From).TotalMinutes)).Value;
                history.UtcNow = () => now;
                var drops = ExpectedDrops(rows, bound);
                var dropTotal = drops.Values.Sum();
                L($"P3 {s} {w.Name}: minutes {b?.Minutes:F3} -> {a?.Minutes:F3}; snapshots {b?.Snapshots} -> {a?.Snapshots}; compacted {a?.HasCompacted}; "
                  + $"waits {b?.Waits.Sum(x => x.WaitMs)} -> {a?.Waits.Sum(x => x.WaitMs)} ms; dropped by rule {dropTotal} ms");
                if (b == null || a == null) { if ((b == null) != (a == null)) problems.Add($"{s} {w.Name}: null {b == null} -> {a == null}"); continue; }
                foreach (var t in b.Waits.Select(x => x.WaitType).Union(a.Waits.Select(x => x.WaitType)).OrderBy(x => x, StringComparer.Ordinal))
                {
                    var bm = b.Waits.FirstOrDefault(x => x.WaitType == t)?.WaitMs ?? 0;
                    var am = a.Waits.FirstOrDefault(x => x.WaitType == t)?.WaitMs ?? 0;
                    var dm = drops.TryGetValue(t, out var d) ? d : 0;
                    if (bm - dm != am) L($"    {t}: {bm} -> {am} (rule drops {dm}; difference {am - (bm - dm)})");
                    if (w.Aligned && bm - dm != am) problems.Add($"{s} {w.Name} {t}: {bm} - {dm} != {am}");
                }
                if (w.Aligned && Math.Abs(b.Minutes - a.Minutes) > 1e-6) problems.Add($"{s} {w.Name}: minutes {b.Minutes} -> {a.Minutes}");
                // G6 (gate round 1): F3's "never fewer rows than today" is checked only for a window that starts at least
                // 5 minutes inside the 7-day retention edge; here that EXEMPTS the 10080-minute window. At the upgrade, a
                // server compacted after the first purge loses the one snapshot at the 7-day edge, because its predecessor
                // was purged (F4 then leaves that snapshot's deltas out), so this window may read fewer minutes than today,
                // once, on rows the next purges remove anyway. The exemption is printed, never silent.
                var exempt = !w.Aligned && w.From < now.AddDays(-7).AddMinutes(5);
                if (exempt)
                    L($"P3 EXEMPT {s} {w.Name}: the fewer-minutes check is not applied (the window starts within 5 minutes of the 7-day "
                      + $"retention edge; a server compacted after the first purge loses its edge snapshot): minutes {b.Minutes:F3} -> {a.Minutes:F3}"
                      + (a.Minutes + 1e-6 < b.Minutes ? $", {b.Minutes - a.Minutes:F3} fewer" : ", not fewer"));
                if (!w.Aligned && !exempt && a.Minutes + 1e-6 < b.Minutes)
                    problems.Add($"{s} {w.Name}: fewer minutes than today {b.Minutes} -> {a.Minutes}");
            }

        L($"SUMMARY bytes {before.File} -> {after.File} (file), wait_stats_history rows {before.Rows} -> {after.Rows}; "
          + $"freelist {before.Free} -> {after.Free}; runs {runs}; problems {problems.Count}");
        problems.AddRange(p4.Select(n => "P4 " + n + " rows before the bound changed"));
        foreach (var p in problems) L("PROBLEM " + p);
        Assert.True(problems.Count == 0, string.Join("\n", problems));
        Assert.Equal(0L, after.Free);
    }
}
