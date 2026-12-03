/* In the name of God, the Merciful, the Compassionate */

// ── WaitHistoryCompactionTests (lane wait-history-five-minute-sums, 2026-11-19) ─────────────────────────────────────
//
// INVARIANTS (brief section 0, critic rulings folded): I1 every reader of wait history gets the answer it gets today for
// a window whose edges are on 5-minute UTC boundaries, or that lies wholly in the hot tier, apart from waits under 10 ms
// per 5-minute bucket, which are dropped once a bucket is compacted; an unaligned window may read one whole edge bucket at
// its start, never fewer rows. I2 the hourly and daily rollups keep their bytes: the rollup reads only 30 s rows, before
// they are compacted (R1, F7). I3 the hot tier (3 to 4 hours when the rollup is current, never under 60 minutes) stays at
// 30 s grain. I4 raw history is kept 7 days (Historical:RawWaitRetentionDays, read by WaitStatsHistoryService.
// RawRetentionDaysFrom for both raw purges; gate G1), purged in one-hour batches. Each test below is one row of the brief's
// shape table (S1-S17, S19-S21, S25-S28, S30; S11 is S23, and S22/S23 are in StoreRepairAtStartTests and S29 in
// StoreIncrementalFormatTests; S18 is a deleted row, S24 a row not built; S26 replaces S19's premise).
// The product SQL is read from the same constants the product runs (WaitStatsHistoryService / HistoricalPerformanceService
// *Sql), so S14's EXPLAIN QUERY PLAN is the plan of the shipped statement, on this build's SQLCipher.

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reflection;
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

public sealed class WaitHistoryCompactionTests : IDisposable
{
    /// <summary>The fixed clock: not on a 5-minute boundary, so "now" windows are unaligned as in production.</summary>
    private static readonly DateTime Now = new(2026, 11, 19, 3, 7, 30, DateTimeKind.Utc);
    /// <summary>The compaction bound a current rollup gives at <see cref="Now"/>: cutoff 03:00, max hour 02:00, minus 2 h.</summary>
    private static readonly DateTime Bound = new(2026, 11, 19, 0, 0, 0, DateTimeKind.Utc);
    private static readonly CultureInfo Inv = CultureInfo.InvariantCulture;
    private const string S = "srv-a";

    private readonly ITestOutputHelper _out;
    private readonly string _dir;
    private readonly List<IDisposable> _owned = new();

    public WaitHistoryCompactionTests(ITestOutputHelper output)
    {
        _out = output;
        _dir = Path.Combine(Path.GetTempPath(), "whc-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_dir);
    }

    public void Dispose()
    {
        foreach (var d in _owned) try { d.Dispose(); } catch { /* test cleanup */ }
        SqliteConnection.ClearAllPools();
        try { Directory.Delete(_dir, recursive: true); } catch { /* test cleanup */ }
    }

    // ── helpers ──────────────────────────────────────────────────────────────────────────────────

    private string Db => Path.Combine(_dir, "governance-history.db");
    private static string Cs(string p) => $"Data Source={p};Mode=ReadWriteCreate;Cache=Shared";
    private SqliteConnection Open() => SqliteCipherHelper.OpenEncrypted(Cs(Db));

    private WaitStatsHistoryService History(int interval = 30, IConfiguration? config = null)
    {
        config ??= Config(("WaitStats:SnapshotIntervalSeconds", interval.ToString(Inv)));
        var w = new WaitStatsHistoryService(NullLogger<WaitStatsHistoryService>.Instance, 7, config, Db) { UtcNow = () => Now };
        _owned.Add(w);
        return w;
    }

    private static IConfiguration Config(params (string Key, string Value)[] values) =>
        new ConfigurationBuilder().AddInMemoryCollection(values.ToDictionary(v => v.Key, v => (string?)v.Value)).Build();

    private HistoricalPerformanceService Rollup(int rawRetentionDays = 7, int interval = 30)
    {
        var h = new HistoricalPerformanceService(NullLogger<HistoricalPerformanceService>.Instance,
            rawRetentionDays: rawRetentionDays, dbPath: Db, snapshotIntervalSeconds: interval) { UtcNow = () => Now };
        _owned.Add(h);
        return h;
    }

    private sealed record Wait(string Type, long Ms, long Tasks, long Signal);
    private sealed record Snap(string Server, DateTime At, string Id, Wait[] Waits);

    private static IEnumerable<DateTime> Every(DateTime from, DateTime to, double seconds)
    {
        int i = 0;
        for (var t = from; t < to; t = from.AddSeconds(seconds * ++i))
            yield return t.AddMilliseconds(137 + i % 3 * 137);   // the writer's timestamps are never on a 5-minute boundary
    }

    private static Wait[] BigWaits(int i) => new[]
    {
        new Wait("WRITELOG", 100 + i % 7, 10, 1),
        new Wait("PAGEIOLATCH_SH", 40 + i % 3, 4, 0),
    };

    /// <summary>BigWaits plus LCK_M_X (2 ms a snapshot: 20 ms a bucket, kept) and ASYNC_NETWORK_IO (1 ms on every tenth
    /// snapshot: about 1 ms a bucket, dropped).</summary>
    private static Wait[] MixedWaits(int i)
    {
        var w = BigWaits(i).ToList();
        w.Add(new Wait("LCK_M_X", 2, 1, 0));
        if (i % 10 == 0) w.Add(new Wait("ASYNC_NETWORK_IO", 1, 1, 0));
        return w.ToArray();
    }

    private List<Snap> Seed(string server, IEnumerable<DateTime> times, Func<int, Wait[]> waits)
    {
        var snaps = times.Select((t, i) => new Snap(server, t, Guid.NewGuid().ToString("N"), waits(i))).ToList();
        using var c = Open();
        using var tx = c.BeginTransaction();
        using var cmd = c.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = "INSERT INTO wait_stats_history (server_name, recorded_at, wait_type, category, delta_wait_ms, "
                          + "delta_tasks, delta_signal_ms, snapshot_id) VALUES ($s, $t, $w, 'Other', $dw, $dt, $ds, $sid);";
        var ps = new[] { "$s", "$t", "$w", "$dw", "$dt", "$ds", "$sid" }.Select(n => cmd.Parameters.Add(new SqliteParameter(n, null))).ToArray();
        foreach (var s in snaps)
            foreach (var w in s.Waits)
            {
                ps[0].Value = s.Server; ps[1].Value = s.At.ToString("o"); ps[2].Value = w.Type; ps[3].Value = w.Ms;
                ps[4].Value = w.Tasks; ps[5].Value = w.Signal; ps[6].Value = s.Id;
                cmd.ExecuteNonQuery();
            }
        tx.Commit();
        return snaps;
    }

    private static WaitWindowTotals? Window(WaitStatsHistoryService w, DateTime end, int minutes, string server = S)
    {
        var keep = w.UtcNow;
        w.UtcNow = () => end;
        try { return w.GetWindowTotals(server, minutes).Value; }
        finally { w.UtcNow = keep; }
    }

    private WaitStatsHistoryService.CompactionResult Compact(DateTime bound, int interval = 30)
    {
        using var c = Open();
        var r = WaitStatsHistoryService.CompactOld(c, bound, interval, TimeSpan.FromMinutes(5));
        _out.WriteLine($"compact to {bound:o}: {r}");
        return r;
    }

    private long Scalar(string sql, params (string, object)[] ps)
    {
        using var c = Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = sql;
        foreach (var (n, v) in ps) cmd.Parameters.AddWithValue(n, v);
        var o = cmd.ExecuteScalar();
        return o is null or DBNull ? -1 : Convert.ToInt64(o, Inv);
    }

    private long LiveBefore(DateTime bound) =>
        Scalar("SELECT count(*) FROM wait_stats_history WHERE covered_seconds IS NULL AND recorded_at < $b;", ("$b", bound.ToString("o")));

    private List<(string Id, string At, string Type, long Ms, double Covered)> CompactedRows(string server = S)
    {
        var rows = new List<(string, string, string, long, double)>();
        using var c = Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = "SELECT snapshot_id, recorded_at, wait_type, delta_wait_ms, covered_seconds FROM wait_stats_history "
                          + "WHERE server_name = $s AND covered_seconds IS NOT NULL ORDER BY recorded_at, wait_type;";
        cmd.Parameters.AddWithValue("$s", server);
        using var r = cmd.ExecuteReader();
        while (r.Read()) rows.Add((r.GetString(0), r.GetString(1), r.GetString(2), r.GetInt64(3), r.GetDouble(4)));
        return rows;
    }

    /// <summary>SHA-256 over every row of the hourly and daily tables, in key order, doubles round-tripped.</summary>
    private string RollupHash(string? hourBelow = null, bool daily = true)
    {
        using var c = Open();
        var sb = new StringBuilder();
        foreach (var (t, k) in new[] { ("wait_stats_hourly", "hour_utc"), ("wait_stats_daily", "day_utc") })
        {
            if (!daily && t == "wait_stats_daily") continue;
            using var cmd = c.CreateCommand();
            cmd.CommandText = $"SELECT * FROM {t} {(hourBelow != null && t == "wait_stats_hourly" ? "WHERE hour_utc < $h " : "")}ORDER BY server_name, {k}, wait_type;";
            if (hourBelow != null) cmd.Parameters.AddWithValue("$h", hourBelow);
            using var r = cmd.ExecuteReader();
            while (r.Read())
            {
                for (int i = 0; i < r.FieldCount; i++)
                    sb.Append(r.GetValue(i) is double d ? d.ToString("R", Inv) : Convert.ToString(r.GetValue(i), Inv)).Append('|');
                sb.Append('\n');
            }
        }
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(sb.ToString())));
    }

    private void AssertSame(string label, WaitWindowTotals? before, WaitWindowTotals? after, IReadOnlyDictionary<string, long>? dropped = null)
    {
        Assert.True(before != null, label + ": the window before compaction is null");
        Assert.True(after != null, label + ": the window after compaction is null");
        _out.WriteLine($"{label}: minutes {before!.Minutes:F4} -> {after!.Minutes:F4}, snapshots {before.Snapshots} -> {after.Snapshots}, "
                       + $"compacted {after.HasCompacted}; " + string.Join(", ", before.Waits.OrderBy(w => w.WaitType)
                           .Select(b => $"{b.WaitType} {b.WaitMs}->{after.Waits.FirstOrDefault(a => a.WaitType == b.WaitType)?.WaitMs ?? 0}")));
        Assert.True(Math.Abs(before.Minutes - after.Minutes) < 1e-6, $"{label}: minutes {before.Minutes} -> {after.Minutes}");
        foreach (var type in before.Waits.Select(w => w.WaitType).Union(after.Waits.Select(w => w.WaitType)))
        {
            var b = before.Waits.FirstOrDefault(w => w.WaitType == type);
            var a = after.Waits.FirstOrDefault(w => w.WaitType == type);
            var drop = dropped != null && dropped.TryGetValue(type, out var d) ? d : 0;
            Assert.True((b?.WaitMs ?? 0) - drop == (a?.WaitMs ?? 0),
                $"{label}: {type} wait ms {b?.WaitMs ?? 0} minus {drop} dropped should be {a?.WaitMs ?? 0}");
            if (drop == 0)
            {
                Assert.True((b?.Tasks ?? 0) == (a?.Tasks ?? 0), $"{label}: {type} tasks {b?.Tasks} -> {a?.Tasks}");
                Assert.True((b?.SignalMs ?? 0) == (a?.SignalMs ?? 0), $"{label}: {type} signal {b?.SignalMs} -> {a?.SignalMs}");
            }
        }
    }

    private static DateTime Floor5(DateTime t) => DateTime.UnixEpoch.AddSeconds(WaitStatsHistoryService.BucketEpoch(t));

    private const string BaseDdl = @"
        CREATE TABLE IF NOT EXISTS wait_stats_history (
            server_name TEXT NOT NULL, recorded_at TEXT NOT NULL, wait_type TEXT NOT NULL, category TEXT NOT NULL,
            delta_wait_ms INTEGER NOT NULL, delta_tasks INTEGER NOT NULL, delta_signal_ms INTEGER NOT NULL,
            snapshot_id TEXT NOT NULL, PRIMARY KEY (server_name, snapshot_id, wait_type));
        CREATE INDEX IF NOT EXISTS idx_wait_history_lookup ON wait_stats_history (server_name, wait_type, recorded_at);
        CREATE INDEX IF NOT EXISTS idx_wait_history_category ON wait_stats_history (server_name, category, recorded_at);
        CREATE INDEX IF NOT EXISTS idx_wait_history_recorded ON wait_stats_history (recorded_at);";

    private List<string> Indexes()
    {
        var list = new List<string>();
        using var c = Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = "SELECT name FROM sqlite_master WHERE type = 'index' AND tbl_name = 'wait_stats_history' "
                          + "AND name NOT LIKE 'sqlite_autoindex%' ORDER BY name;";
        using var r = cmd.ExecuteReader();
        while (r.Read()) list.Add(r.GetString(0));
        return list;
    }

    private static readonly string[] KeptIndexes = { "idx_wait_history_recorded", "idx_wait_history_server_recorded" };

    // ── S1: fresh install ────────────────────────────────────────────────────────────────────────

    [Fact]
    public async Task S1_a_fresh_file_has_the_grain_column_and_only_the_kept_indexes_and_nothing_to_compact()
    {
        var w = History();
        Assert.Equal(1L, Scalar("SELECT count(*) FROM pragma_table_info('wait_stats_history') WHERE name = 'covered_seconds';"));
        Assert.Equal(KeptIndexes, Indexes());
        var h = Rollup();
        await h.RunRollupAsync(CancellationToken.None);
        Assert.Null(h.LastCompactBound);
        var missingRead = w.GetWindowTotals(S, 60);
        Assert.False(missingRead.CouldNotRead);
        Assert.Null(missingRead.Value);
        Assert.Equal(0, Compact(Bound).Buckets);
    }

    // ── S2: upgrade of a 14-day file ─────────────────────────────────────────────────────────────

    [Fact]
    public async Task S2_an_upgraded_file_is_purged_to_seven_days_and_compacted_and_the_rollups_keep_their_bytes()
    {
        using (var c = Open())
        using (var cmd = c.CreateCommand()) { cmd.CommandText = BaseDdl; cmd.ExecuteNonQuery(); }
        Seed(S, Every(Now.AddDays(-14), Now.AddSeconds(-20), 30), BigWaits);
        long Bytes() => Scalar("PRAGMA page_count;") * Scalar("PRAGMA page_size;");
        var bytesBefore = Bytes();

        History();   // the upgrade: grain column, two indexes dropped, one added
        Assert.Equal(1L, Scalar("SELECT count(*) FROM pragma_table_info('wait_stats_history') WHERE name = 'covered_seconds';"));
        Assert.Equal(KeptIndexes, Indexes());

        var h = Rollup();
        await h.RunRollupAsync(CancellationToken.None);   // hourly empty at its start: rolls all 14 days, compacts nothing (R1)
        Assert.Null(h.LastCompactBound);
        var rollups = RollupHash();
        Assert.Equal(0L, Scalar("SELECT count(*) FROM wait_stats_history WHERE recorded_at < $c;", ("$c", Now.AddDays(-7).ToString("o"))));

        for (int run = 0; run < 60; run++)
        {
            await h.RunRollupAsync(CancellationToken.None);
            Assert.NotNull(h.LastCompaction);
            Assert.Equal(rollups, RollupHash());          // I2: every run keeps the rollup bytes
            if (!h.LastCompaction!.Value.OutOfTime) break;
        }
        Assert.False(h.LastCompaction!.Value.OutOfTime, "compaction did not finish within 60 runs");
        Assert.Equal(Bound, h.LastCompactBound);
        Assert.Equal(0L, LiveBefore(Bound));                 // D7: converted, not left to age out
        Assert.True(CompactedRows().Count > 0);
        Assert.True(Scalar("SELECT count(*) FROM wait_stats_history WHERE covered_seconds IS NULL AND recorded_at >= $b;",
            ("$b", Bound.ToString("o"))) > 0, "the hot tier is kept at 30 s grain");

        await h.RunRollupAsync(CancellationToken.None);       // idempotent
        Assert.Equal(0, h.LastCompaction!.Value.Buckets);
        Assert.Equal(rollups, RollupHash());
        var bytesAfter = Bytes();
        _out.WriteLine($"S2 bytes {bytesBefore} -> {bytesAfter}; freelist {Scalar("PRAGMA freelist_count;")}");
        Assert.True(bytesAfter < bytesBefore, $"the file did not shrink: {bytesBefore} -> {bytesAfter}");
        Assert.Equal(0L, Scalar("PRAGMA freelist_count;"));
    }

    // ── S3 / S12: a bucket cut by a restart, and a server offline ────────────────────────────────

    private void AssertWindowsSurviveCompaction(string label, List<DateTime> times, int interval, Func<int, Wait[]> waits,
        (DateTime End, int Minutes)[] windows)
    {
        var w = History(interval);
        Seed(S, times, waits);
        var before = windows.Select(x => Window(w, x.End, x.Minutes)).ToList();
        Compact(Bound, interval);
        Assert.Equal(0L, LiveBefore(Bound));
        for (int i = 0; i < windows.Length; i++)
            AssertSame($"{label} {windows[i].Minutes} min to {windows[i].End:HH:mm}", before[i], Window(w, windows[i].End, windows[i].Minutes));
    }

    private static readonly (DateTime End, int Minutes)[] AlignedWindows =
    {
        (Bound, 60), (Bound, 180), (Bound.AddMinutes(-45), 120), (Floor5(Now), 360),
    };

    [Fact]
    public void S3_a_bucket_cut_by_a_restart_keeps_the_capped_seconds_and_the_window_total()
    {
        var start = Bound.AddHours(-5);
        var cut1 = Bound.AddHours(-3).AddSeconds(61);     // a 210 s gap inside one bucket
        var cut2 = Bound.AddHours(-2);                    // a 180 s gap across a bucket boundary
        var times = Every(start, Now.AddSeconds(-20), 30)
            .Where(t => !(t > cut1 && t <= cut1.AddSeconds(180)) && !(t > cut2.AddSeconds(-60) && t <= cut2.AddSeconds(120)))
            .ToList();
        AssertWindowsSurviveCompaction("S3", times, 30, BigWaits, AlignedWindows);
        // The bucket holding the 210 s gap covers its capped seconds, not the wall time.
        var gapBucket = CompactedRows().First(r => r.Id == "b5:" + WaitStatsHistoryService.BucketEpoch(cut1).ToString(Inv));
        Assert.True(gapBucket.Covered < 300, $"covered {gapBucket.Covered}");
    }

    [Fact]
    public void S12_an_offline_server_leaves_no_bucket_and_the_same_minutes()
    {
        var off = Bound.AddHours(-3);
        var times = Every(Bound.AddHours(-5), Now.AddSeconds(-20), 30).Where(t => t < off || t >= off.AddHours(2)).ToList();
        AssertWindowsSurviveCompaction("S12", times, 30, BigWaits, AlignedWindows);
        var during = CompactedRows().Where(r => string.CompareOrdinal(r.At, off.AddMinutes(5).ToString("o")) >= 0
                                               && string.CompareOrdinal(r.At, off.AddHours(2).ToString("o")) < 0).ToList();
        Assert.Empty(during);
    }

    // ── S4: the bucket sums the deltas the writer stored ─────────────────────────────────────────

    [Fact]
    public void S4_a_bucket_sums_only_the_deltas_the_writer_stored()
    {
        History();
        var bucket = Bound.AddHours(-2);
        // The writer skipped one reading (a negative delta after a counter reset stores nothing): 9 snapshots, one 60 s gap.
        var times = Every(bucket.AddSeconds(-30), bucket.AddSeconds(300), 30).Where(t => t < bucket.AddSeconds(120) || t >= bucket.AddSeconds(150)).ToList();
        var snaps = Seed(S, times, i => new[] { new Wait("WRITELOG", 10 + i * 3, 1 + i, i) });
        Compact(Bound);
        var inBucket = snaps.Where(s => s.At >= bucket).ToList();
        var row = Assert.Single(CompactedRows(), r => r.Id == "b5:" + WaitStatsHistoryService.BucketEpoch(bucket).ToString(Inv));
        Assert.Equal(inBucket.Sum(s => s.Waits[0].Ms), row.Ms);
        Assert.Equal(inBucket.Max(s => s.At).ToString("o"), row.At);   // the bucket keeps its last source row's time
        Assert.Equal((inBucket.Max(s => s.At) - snaps[0].At).TotalSeconds, row.Covered, 6);   // every gap under the cap
    }

    // ── S5: 9 ms dropped, 10 ms kept; all under 10 keeps the largest ─────────────────────────────

    [Fact]
    public void S5_a_wait_summing_9_ms_in_a_bucket_is_dropped_and_10_ms_is_kept_and_an_all_small_bucket_keeps_its_largest()
    {
        History();
        var b1 = Bound.AddHours(-2);
        var b2 = b1.AddSeconds(300);
        var times = new List<DateTime> { b1.AddSeconds(-30) };   // the predecessor
        times.AddRange(Enumerable.Range(0, 3).Select(i => b1.AddSeconds(30 * i)));
        times.AddRange(Enumerable.Range(0, 3).Select(i => b2.AddSeconds(30 * i)));
        Seed(S, times, i => i == 0 ? new[] { new Wait("WRITELOG", 50, 1, 0) }
            : i <= 3 ? new[] { new Wait("WRITELOG", 20, 1, 0), new Wait("LCK_M_S", 3, 1, 0), new Wait("LCK_M_X", i == 1 ? 4 : 3, 1, 0) }   // 60, 9 and 10
            : new[] { new Wait("LCK_M_X", 1, 1, 0), new Wait("LCK_M_S", 1, 1, 0), new Wait("LCK_M_U", 1, 1, 0) }); // 3, 3, 3
        var r = Compact(Bound);
        var rows = CompactedRows();
        var first = rows.Where(x => x.Id == "b5:" + WaitStatsHistoryService.BucketEpoch(b1).ToString(Inv)).ToList();
        // 10 kept by the threshold beside a larger type (not as the bucket's largest), 9 dropped (strict < 10).
        Assert.Equal(new[] { "LCK_M_X", "WRITELOG" }, first.Select(x => x.Type).OrderBy(x => x, StringComparer.Ordinal).ToArray());
        Assert.Equal(10L, first.Single(x => x.Type == "LCK_M_X").Ms);
        var second = rows.Where(x => x.Id == "b5:" + WaitStatsHistoryService.BucketEpoch(b2).ToString(Inv)).ToList();
        var kept = Assert.Single(second);                                         // F14: no marker row; the largest is kept
        Assert.Equal("LCK_M_S", kept.Type);                                       // a three-way tie: the first name, ordinal
        Assert.Equal(75 + 30 + 30, kept.Covered, 6);                              // its seconds survive (240 s gap capped)
        Assert.Equal(9 + 3 + 3, r.DroppedWaitMs);
    }

    // ── S6 / S6b: UTC epoch buckets; a clock that steps back ─────────────────────────────────────

    [Fact]
    public void S6_buckets_are_on_the_utc_epoch_across_a_daylight_saving_change()
    {
        History();
        // NZDT ends 2026-04-05 03:00 local = 2026-04-04T14:00Z: local 02:00-03:00 happens twice in these two UTC hours.
        var from = new DateTime(2026, 4, 4, 13, 0, 0, DateTimeKind.Utc);
        var snaps = Seed(S, Every(from, from.AddHours(2), 30), BigWaits);
        Compact(from.AddHours(2));
        var ids = CompactedRows().Select(r => r.Id).Distinct().ToList();
        var expected = snaps.Select(s => "b5:" + WaitStatsHistoryService.BucketEpoch(s.At).ToString(Inv)).Distinct().ToList();
        Assert.Equal(24, expected.Count);
        Assert.Equal(expected, ids);
        foreach (var r in CompactedRows())
        {
            var epoch = long.Parse(r.Id[3..], Inv);
            Assert.Equal(0, epoch % 300);
            var at = DateTime.Parse(r.At, Inv, DateTimeStyles.RoundtripKind).ToUniversalTime();
            Assert.EndsWith("Z", r.At, StringComparison.Ordinal);
            Assert.InRange((at - DateTime.UnixEpoch).TotalSeconds, epoch, epoch + 300);
        }
    }

    [Fact]
    public void S6b_a_clock_that_steps_back_buckets_by_value_without_a_crash()
    {
        // 21:00-23:00, then the clock steps back 20 minutes and runs 22:40-23:30: recorded_at is out of insertion order.
        var start = Bound.AddHours(-3);
        var times = Every(start, start.AddHours(2), 30).Concat(Every(start.AddMinutes(100), start.AddMinutes(150), 30)).ToList();
        AssertWindowsSurviveCompaction("S6b", times, 30, BigWaits,
            new[] { (start.AddMinutes(150), 150), (start.AddMinutes(120), 20), (Bound, 60) });
        foreach (var r in CompactedRows())
        {
            var epoch = long.Parse(r.Id[3..], Inv);
            var at = (DateTime.Parse(r.At, Inv, DateTimeStyles.RoundtripKind).ToUniversalTime() - DateTime.UnixEpoch).TotalSeconds;
            Assert.InRange(at, epoch, epoch + 300);
        }
    }

    // ── S7: two processes on one file; a stray row ───────────────────────────────────────────────

    [Fact]
    public async Task S7_two_processes_compact_one_file_once_and_a_stray_row_stays_live()
    {
        var w = History();
        var snaps = Seed(S, Every(Bound.AddHours(-6), Now.AddSeconds(-20), 30), BigWaits);
        await Rollup().RunRollupAsync(CancellationToken.None);   // the hourly table now holds rows
        var before = Window(w, Bound, 300);
        var a = Rollup();
        var b = Rollup();
        await Task.WhenAll(Task.Run(() => a.RunRollupAsync(CancellationToken.None)), Task.Run(() => b.RunRollupAsync(CancellationToken.None)));
        Assert.NotNull(a.LastCompaction);
        Assert.NotNull(b.LastCompaction);
        var expectedBuckets = snaps.Where(s => s.At < Bound).Select(s => WaitStatsHistoryService.BucketEpoch(s.At)).Distinct().Count();
        Assert.Equal(expectedBuckets, a.LastCompaction!.Value.Buckets + b.LastCompaction!.Value.Buckets);   // each bucket once
        Assert.Equal(expectedBuckets, CompactedRows().Select(r => r.Id).Distinct().Count());
        AssertSame("S7 300 min", before, Window(w, Bound, 300));

        // F15: a late 30 s row inside a compacted bucket stays live, and the next compaction writes nothing.
        var stray = Bound.AddHours(-1).AddSeconds(17);
        Seed(S, new[] { stray }, BigWaits);
        var compacted = CompactedRows();
        var again = Compact(Bound);
        Assert.Equal(0, again.Buckets);
        Assert.Equal(0, again.RowsWritten);
        Assert.Equal(compacted, CompactedRows());
        Assert.Equal(2L, LiveBefore(Bound));                 // the stray snapshot's two rows
    }

    // ── S8: a window across compacted and live rows ──────────────────────────────────────────────

    [Fact]
    public void S8_a_window_across_compacted_and_live_rows_gives_the_same_answer()
    {
        var w = History();
        Seed(S, Every(Bound.AddHours(-6), Now.AddSeconds(-20), 30), BigWaits);
        var end = Floor5(Now);
        var before = Window(w, end, 300);
        Compact(Bound);
        var after = Window(w, end, 300);
        Assert.True(after!.HasCompacted);
        AssertSame("S8 300 min", before, after);
    }

    // ── S9: the hourly rollup never reads a compacted row ────────────────────────────────────────

    [Fact]
    public async Task S9_the_hourly_rollup_never_reads_a_compacted_row()
    {
        History();
        Seed(S, Every(Bound.AddHours(-8), Now.AddSeconds(-20), 30), BigWaits);
        var h = Rollup();
        await h.RunRollupAsync(CancellationToken.None);
        await h.RunRollupAsync(CancellationToken.None);
        Assert.Equal(Bound, h.LastCompactBound);
        Assert.Equal(0L, LiveBefore(Bound));
        var compactedHours = Bound.AddHours(-4).ToString("yyyy-MM-dd'T'HH':00:00.0000000Z'", Inv);
        var kept = RollupHash(hourBelow: Bound.ToString("yyyy-MM-dd'T'HH':00:00.0000000Z'", Inv), daily: false);
        // The watermark recedes into compacted hours (an hourly row lost): the next pass re-reads [max - 2 h, cutoff).
        using (var c = Open())
        using (var cmd = c.CreateCommand())
        {
            cmd.CommandText = "DELETE FROM wait_stats_hourly WHERE hour_utc > $h;";
            cmd.Parameters.AddWithValue("$h", compactedHours);
            cmd.ExecuteNonQuery();
        }
        var below = RollupHash(hourBelow: Bound.AddHours(-3).ToString("yyyy-MM-dd'T'HH':00:00.0000000Z'", Inv), daily: false);
        await h.RunRollupAsync(CancellationToken.None);
        // Hours 22:00 and earlier were compacted before this pass re-read them: their rows keep their bytes.
        Assert.Equal(below, RollupHash(hourBelow: Bound.AddHours(-3).ToString("yyyy-MM-dd'T'HH':00:00.0000000Z'", Inv), daily: false));
        Assert.NotEqual(kept, RollupHash(hourBelow: Bound.ToString("yyyy-MM-dd'T'HH':00:00.0000000Z'", Inv), daily: false));   // 23:00, wholly compacted, is not rebuilt
    }

    // ── S10 / S19: 7-day retention, one number, and the page return ──────────────────────────────

    [Fact]
    public async Task S10_the_purges_keep_seven_days_and_return_the_pages()
    {
        var w = History();
        Seed(S, Every(Now.AddDays(-9), Now.AddSeconds(-20), 60), BigWaits);
        var h = Rollup();
        await h.RunRollupAsync(CancellationToken.None);
        var cutoff = Now.AddDays(-7).ToString("o");
        Assert.Equal(0L, Scalar("SELECT count(*) FROM wait_stats_history WHERE recorded_at < $c;", ("$c", cutoff)));
        Assert.True(Scalar("SELECT count(*) FROM wait_stats_history WHERE recorded_at >= $c;", ("$c", cutoff)) > 0);
        Assert.NotNull(h.LastPageReturn);
        Assert.Equal(PageReturnStop.Done, h.LastPageReturn!.Value.Stop);
        Assert.True(h.LastPageReturn.Value.Returned > 0, "the purge freed pages and returned none");
        Assert.Equal(0L, Scalar("PRAGMA freelist_count;"));

        Seed("srv-old", Every(Now.AddDays(-8), Now.AddDays(-7.5), 60), BigWaits);
        typeof(WaitStatsHistoryService).GetMethod("PurgeOld", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(w, null);
        Assert.Equal(0L, Scalar("SELECT count(*) FROM wait_stats_history WHERE recorded_at < $c;", ("$c", cutoff)));
        Assert.Equal(0L, Scalar("PRAGMA freelist_count;"));
    }

    /// <summary>G3 (gate round 1): S10's "WAL per batch bounded" needs the batches themselves pinned. A store holding more
    /// than <see cref="SqliteIncrementalVacuum.BatchPages"/> free pages is returned in two batches or more, every page.</summary>
    [Fact]
    public void S10_a_page_return_of_more_than_one_batch_runs_in_batches_and_returns_every_page()
    {
        var path = Path.Combine(_dir, "batches.db");
        using var c = SqliteCipherHelper.OpenEncrypted(Cs(path));
        using (var cmd = c.CreateCommand())
        {
            cmd.CommandText = "PRAGMA auto_vacuum=INCREMENTAL; PRAGMA journal_mode=WAL; CREATE TABLE big (b BLOB);";
            cmd.ExecuteNonQuery();
            cmd.CommandText = "PRAGMA auto_vacuum;";
            Assert.Equal(2L, Convert.ToInt64(cmd.ExecuteScalar(), Inv));
            using (var tx = c.BeginTransaction())
            {
                cmd.Transaction = tx;
                cmd.CommandText = "INSERT INTO big (b) VALUES (zeroblob(3145728));";
                for (int i = 0; i < 14; i++) cmd.ExecuteNonQuery();   // 42 MiB: about 10,750 pages of 4,096 bytes
                tx.Commit();
            }
            cmd.Transaction = null;
            cmd.CommandText = "DELETE FROM big;";
            cmd.ExecuteNonQuery();
        }
        long Free() { using var q = c.CreateCommand(); q.CommandText = "PRAGMA freelist_count;"; return Convert.ToInt64(q.ExecuteScalar(), Inv); }
        var before = Free();
        Assert.True(before > SqliteIncrementalVacuum.BatchPages, $"fixture: {before} free pages, not more than one batch");
        var r = SqliteIncrementalVacuum.Run(c, path, _ => long.MaxValue);
        _out.WriteLine($"S10 batches: freelist {before} -> {Free()}; {r}");
        Assert.Equal(PageReturnStop.Done, r.Stop);
        Assert.True(r.Batches >= 2, $"{before} free pages were returned in {r.Batches} batch(es)");
        Assert.Equal(before, r.Returned);
        Assert.Equal(0L, Free());
    }

    // ── S25 / S26 / S27 (gate G1): the raw retention key an existing install cannot carry an old 14 in ─────────────

    private static int RetentionField(WaitStatsHistoryService w) =>
        (int)typeof(WaitStatsHistoryService).GetField("_retentionDays", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(w)!;

    private static void PurgeOld(WaitStatsHistoryService w) =>
        typeof(WaitStatsHistoryService).GetMethod("PurgeOld", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(w, null);

    private long OlderThanSevenDays() =>
        Scalar("SELECT count(*) FROM wait_stats_history WHERE recorded_at < $c;", ("$c", Now.AddDays(-7).ToString("o")));

    [Fact]
    public async Task S25_an_install_whose_config_holds_the_old_key_at_14_keeps_seven_days_in_both_purges()
    {
        // The previously shipped value, still in every older install's own config/appsettings.json (the installer copies
        // the file only if it does not exist; ConfigDefaultsSeeder never overwrites it), and no new key.
        var config = Config(("Historical:RawRetentionDays", "14"), ("Historical:HourlyRetentionDays", "90"));
        Assert.Equal(7, WaitStatsHistoryService.RawRetentionDaysFrom(config));
        var w = History(config: config);
        Assert.Equal(7, RetentionField(w));

        Seed(S, Every(Now.AddDays(-10), Now.AddDays(-9.9), 60), BigWaits);
        Assert.True(OlderThanSevenDays() > 0);
        PurgeOld(w);
        Assert.Equal(0L, OlderThanSevenDays());                       // PurgeOld keeps 7 days

        Seed(S, Every(Now.AddDays(-10), Now.AddDays(-9.9), 60), BigWaits);
        // PurgeAsync's number is the one ServiceCollectionExtensions passes: RawRetentionDaysFrom(configuration).
        await Rollup(rawRetentionDays: WaitStatsHistoryService.RawRetentionDaysFrom(config)).RunRollupAsync(CancellationToken.None);
        Assert.Equal(0L, OlderThanSevenDays());                       // PurgeAsync keeps 7 days
        // That both purges' numbers come from RawRetentionDaysFrom (product IL), and that nothing reads the old key, is
        // RawWaitRetentionReaderCensusTests: an IL reader here would make this number-pinning class a product counter.
    }

    [Fact]
    public async Task S26_a_client_retention_of_14_days_under_the_new_key_is_honoured_by_both_purges()
    {
        var config = Config((WaitStatsHistoryService.RawRetentionKey, "14"));
        Assert.Equal("Historical:RawWaitRetentionDays", WaitStatsHistoryService.RawRetentionKey);
        Assert.Equal(14, WaitStatsHistoryService.RawRetentionDaysFrom(config));
        var w = History(config: config);
        Assert.Equal(14, RetentionField(w));
        Seed(S, Every(Now.AddDays(-10), Now.AddDays(-9.9), 60), BigWaits);
        var seeded = OlderThanSevenDays();
        PurgeOld(w);
        await Rollup(rawRetentionDays: WaitStatsHistoryService.RawRetentionDaysFrom(config)).RunRollupAsync(CancellationToken.None);
        Assert.Equal(seeded, OlderThanSevenDays());

        var byDefault = History();
        Assert.Equal(7, RetentionField(byDefault));
        PurgeOld(byDefault);
        Assert.Equal(0L, OlderThanSevenDays());
    }

    [Fact]
    public void S27_a_fresh_install_reads_seven_from_the_shipped_config()
    {
        var path = Path.Combine(RawPassedScan.RepoRoot().FullName, "Config", "appsettings.json");
        using var doc = System.Text.Json.JsonDocument.Parse(File.ReadAllText(path));
        var leaves = AppSettingsKeysAreReadTests.Flatten(doc.RootElement);
        Assert.True(leaves.ContainsKey(WaitStatsHistoryService.RawRetentionKey), "the shipped config does not carry the new key");
        Assert.False(leaves.ContainsKey("Historical:RawRetentionDays"), "the shipped config still carries the old key");
        var config = Config(leaves.Select(kv => (kv.Key, kv.Value.ToString())).ToArray());
        Assert.Equal(7, WaitStatsHistoryService.RawRetentionDaysFrom(config));
        Assert.Equal(7, RetentionField(History(config: config)));
        Assert.Equal(7, WaitStatsHistoryService.RawRetentionDaysFrom(null));      // and absent
    }

    // ── S28 (gate G1): every raw purge deletes in one-hour batches ───────────────────────────────

    private (long Rows, long Hours) Expired(DateTime cutoff)
    {
        using var c = Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = "SELECT count(*), count(DISTINCT substr(recorded_at, 1, 13)) FROM wait_stats_history WHERE recorded_at < $c;";
        cmd.Parameters.AddWithValue("$c", cutoff.ToString("o"));
        using var r = cmd.ExecuteReader();
        r.Read();
        return (r.GetInt64(0), r.GetInt64(1));
    }

    private static WaitStatsHistoryService.RawPurgeResult Purge(SqliteConnection c, DateTime cutoff, TimeSpan budget) =>
        WaitStatsHistoryService.PurgeRawInBatches(c, WaitStatsHistoryService.PurgeSql, cutoff, budget);

    [Fact]
    public void S28_the_raw_purge_deletes_one_hour_per_transaction_oldest_first_and_checkpoints_after_each()
    {
        History();
        Seed(S, Every(Now.AddDays(-14), Now.AddDays(-6), 300), BigWaits);
        var cutoff = Now.AddDays(-7);
        var (rows, hours) = Expired(cutoff);
        var kept = Scalar("SELECT count(*) FROM wait_stats_history WHERE recorded_at >= $c;", ("$c", cutoff.ToString("o")));
        Assert.True(hours > 100, $"fixture: {hours} expired hours");
        WaitStatsHistoryService.RawPurgeResult r;
        long walAfter;
        using (var c = Open())
        {
            r = Purge(c, cutoff, TimeSpan.FromMinutes(5));
            walAfter = File.Exists(Db + "-wal") ? new FileInfo(Db + "-wal").Length : 0;
        }
        _out.WriteLine($"S28: {rows} expired rows in {hours} hours; {r}; WAL after {walAfter} bytes");
        Assert.True(r.Finished);
        Assert.Equal(hours, r.Batches);                 // one transaction per hour of recorded_at, never two hours in one
        Assert.Equal(rows, r.Deleted);
        Assert.Equal(0L, Expired(cutoff).Rows);
        Assert.Equal(kept, Scalar("SELECT count(*) FROM wait_stats_history WHERE recorded_at >= $c;", ("$c", cutoff.ToString("o"))));
        Assert.Equal(0L, walAfter);                     // wal_checkpoint(TRUNCATE) after the last batch
        Assert.True(r.MaxWalBytes > 0 && r.MaxWalBytes < 4 * 1024 * 1024, $"the largest batch WAL was {r.MaxWalBytes} bytes");
    }

    [Fact]
    public void S28_a_spent_budget_stops_after_the_oldest_hour_and_the_next_purge_resumes()
    {
        History();
        Seed(S, Every(Now.AddDays(-9), Now.AddDays(-6), 300), BigWaits);
        var cutoff = Now.AddDays(-7);
        var (rows, hours) = Expired(cutoff);
        var oldestHour = Scalar("SELECT count(*) FROM wait_stats_history WHERE substr(recorded_at, 1, 13) = "
                                + "(SELECT substr(MIN(recorded_at), 1, 13) FROM wait_stats_history);");
        using var c = Open();
        var first = Purge(c, cutoff, TimeSpan.Zero);
        _out.WriteLine($"S28 budget: {first}");
        Assert.True(first.OutOfTime);
        Assert.Equal(1, first.Batches);                 // a call always makes progress: one batch, the oldest hour
        Assert.Equal(oldestHour, first.Deleted);
        var next = Purge(c, cutoff, TimeSpan.FromMinutes(5));
        Assert.True(next.Finished);
        Assert.Equal(hours - 1, next.Batches);
        Assert.Equal(rows, first.Deleted + next.Deleted);
        Assert.Equal(0L, Expired(cutoff).Rows);
    }

    [Fact]
    public void S28_a_reader_holding_the_wal_stops_the_purge_after_one_batch_and_the_next_purge_resumes()
    {
        History();
        Seed(S, Every(Now.AddDays(-9), Now.AddDays(-6), 300), BigWaits);
        var cutoff = Now.AddDays(-7);
        var (rows, hours) = Expired(cutoff);
        WaitStatsHistoryService.RawPurgeResult held;
        // Another process reading an older snapshot (a private cache, so it is a WAL reader, not a shared-cache peer).
        using (var reader = SqliteCipherHelper.OpenEncrypted($"Data Source={Db};Mode=ReadWriteCreate;Cache=Private;Pooling=False"))
        {
            using (var b = reader.CreateCommand()) { b.CommandText = "BEGIN;"; b.ExecuteNonQuery(); }
            using (var q = reader.CreateCommand()) { q.CommandText = "SELECT count(*) FROM wait_stats_history;"; q.ExecuteScalar(); }
            using (var c = Open())
            {
                c.DefaultTimeout = 1;   // a busy checkpoint answers at once; the test need not wait out a long busy timeout
                held = Purge(c, cutoff, TimeSpan.FromMinutes(5));
            }
            using (var e = reader.CreateCommand()) { e.CommandText = "ROLLBACK;"; e.ExecuteNonQuery(); }
        }
        _out.WriteLine($"S28 held: {held}");
        Assert.True(held.CheckpointBusy);
        Assert.Equal(1, held.Batches);
        using (var c = Open())
        {
            var next = Purge(c, cutoff, TimeSpan.FromMinutes(5));
            Assert.True(next.Finished);
            Assert.Equal(hours - 1, next.Batches);
            Assert.Equal(rows, held.Deleted + next.Deleted);
        }
        Assert.Equal(0L, Expired(cutoff).Rows);
    }

    // ── S13: other cadences ──────────────────────────────────────────────────────────────────────

    [Theory]
    [InlineData(45)]
    [InlineData(90)]
    [InlineData(600)]
    public void S13_a_cadence_that_does_not_divide_five_minutes_keeps_the_window_totals(int interval)
    {
        var times = Every(Bound.AddHours(-6), Now.AddSeconds(-20), interval).ToList();
        AssertWindowsSurviveCompaction($"S13 {interval} s", times, interval, BigWaits, AlignedWindows);
    }

    // ── S14: every raw reader's plan on the SQLCipher build ──────────────────────────────────────

    [Fact]
    public void S14_every_raw_reader_uses_a_recorded_at_index_on_the_sqlcipher_build()
    {
        History();
        Rollup();   // the hourly table the rollup statement writes
        Seed(S, Every(Bound.AddHours(-1), Bound, 30), BigWaits);
        var readers = new (string Name, string Sql)[]
        {
            ("GetWindowTotals window", WaitStatsHistoryService.WindowSelectSql),
            ("GetWindowTotals prior / compaction prior", WaitStatsHistoryService.PriorLookupSql),
            ("PurgeOld", WaitStatsHistoryService.PurgeSql),
            ("purge next hour (S28)", WaitStatsHistoryService.PurgeNextSql),
            ("compaction servers", WaitStatsHistoryService.CompactServersSql),
            ("compaction next hour", WaitStatsHistoryService.CompactNextSql),
            ("compaction hour select", WaitStatsHistoryService.CompactHourSql),
            ("compaction delete", WaitStatsHistoryService.CompactDeleteSql),
            ("rollup MIN(recorded_at)", HistoricalPerformanceService.MinRawSql),
            ("rollup hourly select", HistoricalPerformanceService.HourlyRollupSql),
            ("PurgeAsync raw", HistoricalPerformanceService.RawPurgeSql),
        };
        using var c = Open();
        using (var v = c.CreateCommand())
        {
            v.CommandText = "PRAGMA cipher_version;";
            var cipher = Convert.ToString(v.ExecuteScalar(), Inv);
            _out.WriteLine("cipher_version " + cipher);
            Assert.False(string.IsNullOrEmpty(cipher), "not the SQLCipher build");
        }
        var problems = new List<string>();
        foreach (var (name, sql) in readers)
        {
            using var cmd = c.CreateCommand();
            cmd.CommandText = "EXPLAIN QUERY PLAN " + sql.Trim();
            foreach (var p in new[] { "@s", "@from", "@to", "@oldest", "@cutoff", "@bound" })
                if (sql.Contains(p, StringComparison.Ordinal)) cmd.Parameters.AddWithValue(p, p == "@s" ? S : Bound.ToString("o"));
            var lines = new List<string>();
            using (var r = cmd.ExecuteReader())
                while (r.Read()) lines.Add(Convert.ToString(r.GetValue(r.FieldCount - 1), Inv) ?? "");
            _out.WriteLine($"PLAN {name}: {string.Join(" | ", lines)}");
            var raw = lines.Where(l => l.Contains("wait_stats_history", StringComparison.Ordinal)).ToList();
            if (raw.Count == 0) problems.Add($"{name}: no plan line for wait_stats_history");
            foreach (var l in raw)
            {
                var index = KeptIndexes.FirstOrDefault(i => l.Contains("INDEX " + i, StringComparison.Ordinal));
                var onRecorded = l.Contains("recorded_at", StringComparison.Ordinal)
                                 || (sql.Contains("MIN(recorded_at)", StringComparison.Ordinal) && index == "idx_wait_history_recorded");
                if (!l.StartsWith("SEARCH", StringComparison.Ordinal) || index == null || !onRecorded)
                    problems.Add($"{name}: {l}");
            }
        }
        Assert.True(problems.Count == 0, "raw readers not served by a recorded_at index:\n" + string.Join("\n", problems));
    }

    // ── S15: the rollup never ran ────────────────────────────────────────────────────────────────

    [Fact]
    public async Task S15_compaction_does_nothing_on_a_file_the_rollup_has_never_run_on()
    {
        History();
        Seed(S, Every(Bound.AddHours(-6), Now.AddSeconds(-20), 30), BigWaits);
        var live = LiveBefore(Now);
        var h = Rollup();
        await h.RunRollupAsync(CancellationToken.None);
        Assert.Null(h.LastCompactBound);
        Assert.Null(h.LastCompaction);
        Assert.Empty(CompactedRows());
        Assert.Equal(live, LiveBefore(Now));
    }

    // ── S30 (gate G4): an hourly pass that fails gives no bound ─────────────────────────────────

    [Fact]
    public async Task S30_an_hourly_pass_that_fails_after_the_watermark_read_gives_no_bound_and_compacts_nothing()
    {
        History();
        Seed(S, Every(Bound.AddHours(-6), Now.AddSeconds(-20), 30), BigWaits);
        var h = Rollup();
        await h.RunRollupAsync(CancellationToken.None);          // the hourly table now holds rows (no bound yet, R1)
        Assert.Null(h.LastCompactBound);
        using (var c = Open())
        using (var cmd = c.CreateCommand())
        {
            // The hourly table's INSERT fails: the pass reads the watermark, then throws inside its first transaction.
            cmd.CommandText = "CREATE TRIGGER s30_hourly_insert_fails BEFORE INSERT ON wait_stats_hourly "
                              + "BEGIN SELECT RAISE(ABORT, 's30: the hourly insert fails'); END;";
            cmd.ExecuteNonQuery();
        }
        var live = LiveBefore(Now);
        await h.RunRollupAsync(CancellationToken.None);
        Assert.Null(h.LastCompactBound);                         // R1: a pass that failed gives no bound
        Assert.Null(h.LastCompaction);
        Assert.Empty(CompactedRows());
        Assert.Equal(live, LiveBefore(Now));
    }

    // ── S16 / S17: the hot tier, and long aligned windows ────────────────────────────────────────

    [Fact]
    public async Task S16_the_hot_tier_windows_read_only_30_second_rows()
    {
        var w = History();
        Seed(S, Every(Now.AddHours(-8), Now.AddSeconds(-10), 30), MixedWaits);
        var windows = new[] { 5, 15, 60 };
        var before = windows.Select(m => w.GetWindowTotals(S, m).Value).ToList();
        var h = Rollup();
        await h.RunRollupAsync(CancellationToken.None);
        await h.RunRollupAsync(CancellationToken.None);
        Assert.Equal(Bound, h.LastCompactBound);                 // the hot tier: 3 h 7 min here, never under 60 min
        Assert.True(h.LastCompaction!.Value.Buckets > 0);
        // G5 (F5's order): the run that compacted also returned the pages the compaction freed, so the purge's page
        // return ran after the compaction, in the same run.
        Assert.NotNull(h.LastPageReturn);
        Assert.True(h.LastPageReturn!.Value.Returned > 0, $"the compacting run returned no page: {h.LastPageReturn}");
        Assert.Equal(0L, Scalar("PRAGMA freelist_count;"));
        Assert.True(Now - Bound >= TimeSpan.FromMinutes(60));
        for (int i = 0; i < windows.Length; i++)
        {
            var after = w.GetWindowTotals(S, windows[i]).Value;
            Assert.False(after!.HasCompacted, $"{windows[i]} min read a compacted row");
            AssertSame($"S16 {windows[i]} min", before[i], after);
        }
    }

    [Fact]
    public void S17_long_aligned_windows_are_identical_apart_from_the_dropped_small_waits()
    {
        var w = History();
        var snaps = Seed(S, Every(Now.AddDays(-8), Now.AddSeconds(-10), 30), MixedWaits);
        var windows = new[] { (End: Bound, Minutes: 360), (End: Bound, Minutes: 1440), (End: Bound, Minutes: 10080), (End: Floor5(Now), Minutes: 1440) };
        var before = windows.Select(x => Window(w, x.End, x.Minutes)).ToList();
        var unalignedBefore = w.GetWindowTotals(S, 360).Value!;
        var r = Compact(Bound);
        Assert.False(r.OutOfTime);
        foreach (var (x, i) in windows.Select((x, i) => (x, i)))
        {
            var from = x.End.AddMinutes(-x.Minutes);
            var top = x.End < Bound ? x.End : Bound;
            // ASYNC_NETWORK_IO sums about 1 ms a bucket: every compacted bucket in the window drops it.
            var dropped = snaps.Where(s => s.At >= from && s.At < top).SelectMany(s => s.Waits).Where(t => t.Type == "ASYNC_NETWORK_IO").Sum(t => t.Ms);
            var after = Window(w, x.End, x.Minutes);
            Assert.True(after!.HasCompacted);
            AssertSame($"S17 {x.Minutes} min to {x.End:HH:mm}", before[i], after, new Dictionary<string, long> { ["ASYNC_NETWORK_IO"] = dropped });
            _out.WriteLine($"  dropped {dropped} ms");
        }
        // Unaligned (ends at now, F3): never fewer rows than today; the difference is the one bucket at its start.
        var a = w.GetWindowTotals(S, 360).Value!;
        var b = unalignedBefore;
        var edge = Floor5(Now.AddMinutes(-360));
        var edgeMs = snaps.Where(s => s.At >= edge && s.At < Now.AddMinutes(-360)).SelectMany(s => s.Waits).Where(t => t.Type == "WRITELOG").Sum(t => t.Ms);
        _out.WriteLine($"S17 unaligned 360 min: minutes {b.Minutes:F4} -> {a.Minutes:F4}; WRITELOG {b.Waits.Single(x => x.WaitType == "WRITELOG").WaitMs} -> {a.Waits.Single(x => x.WaitType == "WRITELOG").WaitMs} (edge bucket rows before the window start {edgeMs} ms)");
        Assert.True(a.Minutes >= b.Minutes - 1e-9);
        Assert.Equal(b.Waits.Single(x => x.WaitType == "WRITELOG").WaitMs + edgeMs, a.Waits.Single(x => x.WaitType == "WRITELOG").WaitMs);
    }

    // ── S20 / S21: one compacted bucket alone; the first snapshot ever ───────────────────────────

    [Fact]
    public void S20_a_window_holding_one_compacted_bucket_only_has_totals()
    {
        var w = History();
        var start = Bound.AddHours(-3);
        Seed(S, Every(start.AddSeconds(-30), start.AddMinutes(30), 30), BigWaits);
        var before = Window(w, start.AddMinutes(10), 5);
        Compact(Bound);
        var after = Window(w, start.AddMinutes(10), 5);
        Assert.NotNull(after);
        Assert.Equal(1, after!.Snapshots);
        AssertSame("S20 one bucket", before, after);
    }

    [Fact]
    public void S21_the_first_snapshot_ever_stored_keeps_its_deltas_out_as_today()
    {
        var w = History();
        var start = Bound.AddHours(-3);
        var snaps = Seed(S, Every(start, start.AddMinutes(10), 30), i => new[] { new Wait("WRITELOG", 1000 + i, 1, 0) });
        var before = Window(w, start.AddMinutes(10), 10);
        Compact(Bound);
        var first = CompactedRows().Single(r => r.Id == "b5:" + WaitStatsHistoryService.BucketEpoch(start).ToString(Inv));
        Assert.Equal(snaps.Where(s => s.At < start.AddMinutes(5)).Skip(1).Sum(s => s.Waits[0].Ms), first.Ms);
        AssertSame("S21 first ever", before, Window(w, start.AddMinutes(10), 10));
    }
}
