/* In the name of God, the Merciful, the Compassionate */

using System;
using System.Collections.Generic;
using System.Data;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging.Abstractions;
using SQLTriage.Data;
using SQLTriage.Data.Models;
using SQLTriage.Data.Services;
using Xunit;
using Xunit.Abstractions;

namespace SQLTriage.Tests;

/// <summary>
/// Lane live-timeline-drive-capture-4c (step 4c), the drive history store in <see cref="HistoricalPerformanceService"/>:
/// the shape rows of the brief (meta evidence/live-sessions-timeline-2026-11-19/BRIEF-step4c-live-timeline-drive-capture.md,
/// section 5 with both critic rulings), each through <c>WriteDriveSample</c> (the collector's one drive write) into a
/// scratch governance-history.db. The batches hold only shapes the producer sends (DriveReadSql.DriveBatchSql: a folder
/// the read did not call has mapped NULL and no volume; a call that failed has mapped 0; a failed read has no rows), with
/// folder keys and the mount point as NEW2022 sent them on 2026-12-03.
/// </summary>
public sealed class DriveHistoryStoreTests : IDisposable
{
    private readonly ITestOutputHelper _out;
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "drivehist-" + Guid.NewGuid().ToString("N"));
    private readonly string _db;
    private readonly List<HistoricalPerformanceService> _services = new();

    public DriveHistoryStoreTests(ITestOutputHelper output)
    {
        _out = output;
        Directory.CreateDirectory(_dir);
        _db = Path.Combine(_dir, "governance-history.db");
    }

    public void Dispose()
    {
        foreach (var s in _services) { try { s.Dispose(); } catch { /* best effort */ } }
        SqliteConnection.ClearAllPools();
        try { Directory.Delete(_dir, recursive: true); } catch { /* best effort */ }
    }

    private HistoricalPerformanceService Store(string? path = null)
    {
        var s = new HistoricalPerformanceService(NullLogger<HistoricalPerformanceService>.Instance, dbPath: path ?? _db);
        _services.Add(s);
        return s;
    }

    private SqliteConnection Open() => SqliteCipherHelper.OpenEncrypted($"Data Source={_db};Mode=ReadWriteCreate;Cache=Shared");

    private object? Value(string sql)
    {
        using var c = Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = sql;
        var o = cmd.ExecuteScalar();
        return o is DBNull ? null : o;
    }

    private long Count(string sql) => Convert.ToInt64(Value(sql) ?? -1L);

    private sealed record Row(string At, string Volume, long Reads, long Writes, long ReadBytes, long WriteBytes, long StallReadMs,
        long StallWriteMs, double Covered, long? Total, long? Available, string? FreeUtc, long Counted, long Unplaced, long Skipped);

    private List<Row> Raw(string server = "SRV")
    {
        using var c = Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = "SELECT sampled_utc, volume, reads, writes, read_bytes, write_bytes, stall_read_ms, stall_write_ms, covered_seconds, "
            + "total_bytes, available_bytes, free_utc, files_counted, files_unplaced, files_skipped FROM drive_io_history WHERE server_name = @s ORDER BY sampled_utc, volume";
        cmd.Parameters.AddWithValue("@s", server);
        var rows = new List<Row>();
        using var r = cmd.ExecuteReader();
        while (r.Read())
            rows.Add(new Row(r.GetString(0), r.GetString(1), r.GetInt64(2), r.GetInt64(3), r.GetInt64(4), r.GetInt64(5), r.GetInt64(6), r.GetInt64(7),
                r.GetDouble(8), r.IsDBNull(9) ? null : r.GetInt64(9), r.IsDBNull(10) ? null : r.GetInt64(10), r.IsDBNull(11) ? null : r.GetString(11),
                r.GetInt64(12), r.GetInt64(13), r.GetInt64(14)));
        return rows;
    }

    private static readonly DateTime T0 = new(2026, 12, 1, 10, 0, 0, DateTimeKind.Utc);
    private const long Ms0 = 5_000_000;
    private const string Run1 = "2026-12-01T21:00:00.000|1000";
    private const string Run2 = "2026-12-01T23:30:00.000|9000000";
    private const string DataDir = @"C:\DB\MSSQL16.NEW2022\MSSQL\DATA";
    private const string LogDir = @"L:\LOG";
    private const string C = @"C:\";
    private const string L = @"L:\";
    private const double Limit = 900;   // 3 x the default 5-minute period
    private const LiveTileReadStatus Read = LiveTileReadStatus.Read;

    /// <summary>One file's counters, every counter a multiple of <paramref name="n"/>: reads n, writes 2n, bytes read 8192n,
    /// bytes written 16384n, read stall 3n ms, write stall 5n ms.</summary>
    private static LiveFileCounters F(int db, int file, long n, long? handle = 7000) => new(db, file, n, 2 * n, 8192 * n, 16384 * n, 3 * n, 5 * n, handle);

    /// <summary>One row of the volume set: mapped true = the folder was called and answered; false = the call failed (ok 0);
    /// null = not called this read (the cap).</summary>
    private static LiveVolRow V(int db, int file, string dir, string? mount, bool? mapped = true, long available = 200_000) =>
        new(db, file, "ROWS", dir, mapped, mapped == true ? "vol:" + mount : null, mapped == true ? mount : null, null,
            mapped == true ? 500_000 : null, mapped == true ? available : null);

    private static LiveVolRow[] Vols(long available = 200_000) => new[] { V(5, 1, DataDir, C, available: available), V(5, 2, DataDir, C, available: available), V(5, 3, LogDir, L, available: available) };

    private static LiveFileCounters[] Files(long a, long b, long c) => new[] { F(5, 1, a), F(5, 2, b), F(5, 3, c) };

    /// <summary>A batch <paramref name="minute"/> minutes after T0 on the server's clock and its ms_ticks (pass ms null for a
    /// server that sent no ms_ticks). A read that failed carries no rows, as the producer sends it.</summary>
    private static DriveBatch B(double minute, IEnumerable<LiveFileCounters>? files, IEnumerable<LiveVolRow>? vols, string? run = Run1,
        LiveTileReadStatus io = Read, LiveTileReadStatus vol = Read, int ioMode = 1, long? ms = -1, double clockStepSeconds = 0) =>
        new(T0.AddMinutes(minute).AddSeconds(clockStepSeconds), ms == -1 ? Ms0 + (long)(minute * 60_000) : ms, run, io,
            io == LiveTileReadStatus.Failed ? 300 : null, vol, vol == LiveTileReadStatus.Failed ? 297 : null, 0, ioMode,
            (files ?? Array.Empty<LiveFileCounters>()).ToList(), (vols ?? Array.Empty<LiveVolRow>()).ToList());

    private static string Key(double minute) => CpuRingRecord.SecondKey(T0.AddMinutes(minute));

    // ── S1, S2, S8, S9 ──

    [Fact]
    public void S1_the_first_read_writes_baselines_and_the_map_and_no_row()
    {
        var store = Store();
        var w = store.WriteDriveSample("SRV", B(0, Files(100, 50, 10), Vols()), 0, Limit);
        Assert.False(w.Failed);
        Assert.Equal(0, w.Rows);
        Assert.False(w.Restarted);
        Assert.Empty(Raw());
        Assert.Equal(3, Count("SELECT COUNT(*) FROM drive_file_baseline WHERE server_name = 'SRV'"));
        Assert.Equal(2, Count("SELECT COUNT(*) FROM drive_folder_volume WHERE server_name = 'SRV' AND ok = 1"));
        Assert.Equal(0, Count("SELECT COUNT(*) FROM drive_io_hourly"));
    }

    /// <summary>S2, S9 and I2: one row per VOLUME, the sum of its files' deltas (two files in one folder), and
    /// covered_seconds from the server's ms_ticks: the server clock stepped 20 s between the reads and the row still says 300.</summary>
    [Fact]
    public void S2_S9_a_normal_read_writes_one_row_per_volume_and_takes_its_seconds_from_ms_ticks()
    {
        var store = Store();
        store.WriteDriveSample("SRV", B(0, Files(100, 50, 10), Vols()), 0, Limit);
        var w = store.WriteDriveSample("SRV", B(5, Files(160, 50, 40), Vols(), clockStepSeconds: 20), 0, Limit);
        Assert.Equal(2, w.Rows);
        Assert.Equal(0, w.Unplaced);
        var rows = Raw();
        Assert.Equal(new[] { C, L }, rows.Select(r => r.Volume));
        var at = CpuRingRecord.SecondKey(T0.AddMinutes(5).AddSeconds(20));
        Assert.Equal(new Row(at, C, 60, 120, 60 * 8192, 120 * 8192, 180, 300, 300.0, 500_000, 200_000, at, 2, 0, 0), rows[0]);
        Assert.Equal(new Row(at, L, 30, 60, 30 * 8192, 60 * 8192, 90, 150, 300.0, 500_000, 200_000, at, 1, 0, 0), rows[1]);
    }

    /// <summary>S8 (I1): no IO in the span is a real zero: a row of zeros with the true covered_seconds.</summary>
    [Fact]
    public void S8_no_io_in_the_span_is_a_row_of_zeros()
    {
        var store = Store();
        store.WriteDriveSample("SRV", B(0, Files(100, 50, 10), Vols()), 0, Limit);
        Assert.Equal(2, store.WriteDriveSample("SRV", B(5, Files(100, 50, 10), Vols()), 0, Limit).Rows);
        Assert.All(Raw(), r => { Assert.Equal(0, r.Reads + r.Writes + r.ReadBytes + r.WriteBytes + r.StallReadMs + r.StallWriteMs); Assert.Equal(300.0, r.Covered); });
    }

    // ── S3, S4, S5, S6/S7 (I4: LiveTileMath.Deltas) ──

    [Fact]
    public void S3_a_file_whose_counter_went_down_contributes_nothing_and_restarts()
    {
        var store = Store();
        store.WriteDriveSample("SRV", B(0, Files(100, 50, 10), Vols()), 0, Limit);
        store.WriteDriveSample("SRV", B(5, Files(90, 70, 10), Vols()), 0, Limit);    // file 1 reset (offline then online)
        var first = Raw().Single(r => r.Volume == C);
        Assert.Equal((20L, 1L, 1L), (first.Reads, first.Counted, first.Skipped));    // only file 2's delta; never a negative
        store.WriteDriveSample("SRV", B(10, Files(95, 70, 10), Vols()), 0, Limit);
        var second = Raw().Single(r => r.Volume == C && r.At == Key(10));
        Assert.Equal((5L, 2L, 0L), (second.Reads, second.Counted, second.Skipped)); // file 1 counts again from its new baseline

        // A new file_handle with higher counters is a reset too (LiveTileMath.IsReset).
        store.WriteDriveSample("SRV", B(15, new[] { F(5, 1, 200, handle: 7001), F(5, 2, 70), F(5, 3, 10) }, Vols()), 0, Limit);
        Assert.Equal((0L, 1L, 1L), Raw().Where(r => r.Volume == C && r.At == Key(15)).Select(r => (r.Reads, r.Counted, r.Skipped)).Single());
    }

    [Fact]
    public void S4_a_different_run_id_restarts_every_baseline_and_a_null_run_id_does_not()
    {
        var store = Store();
        store.WriteDriveSample("SRV", B(0, Files(100, 50, 10), Vols()), 0, Limit);
        var w = store.WriteDriveSample("SRV", B(5, Files(160, 80, 40), Vols(), run: Run2), 0, Limit);   // the instance restarted
        Assert.Equal(0, w.Rows);
        Assert.True(w.Restarted);
        Assert.Empty(Raw());
        Assert.Equal(160L, Value("SELECT reads FROM drive_file_baseline WHERE server_name = 'SRV' AND file_id = 1"));
        Assert.Equal(Run2, Value("SELECT run_id FROM drive_server_state WHERE server_name = 'SRV'"));

        // NULL on this side: not a restart; the per-file reset test still applies. The stored run is kept.
        Assert.Equal(2, store.WriteDriveSample("SRV", B(10, Files(170, 80, 40), Vols(), run: null), 0, Limit).Rows);
        Assert.Equal(Run2, Value("SELECT run_id FROM drive_server_state WHERE server_name = 'SRV'"));
        Assert.Equal(2, store.WriteDriveSample("SRV", B(15, Files(180, 80, 40), Vols(), run: Run2), 0, Limit).Rows);
    }

    [Fact]
    public void S5_a_file_new_this_read_gets_a_baseline_and_contributes_nothing()
    {
        var store = Store();
        store.WriteDriveSample("SRV", B(0, Files(100, 50, 10), Vols()), 0, Limit);
        var files = Files(110, 50, 10).Append(F(5, 4, 9_999)).ToArray();
        var vols = Vols().Append(V(5, 4, DataDir, C)).ToArray();
        store.WriteDriveSample("SRV", B(5, files, vols), 0, Limit);
        var c = Raw().Single(r => r.Volume == C);
        Assert.Equal((10L, 2L, 1L), (c.Reads, c.Counted, c.Skipped));
        Assert.Equal(4, Count("SELECT COUNT(*) FROM drive_file_baseline WHERE server_name = 'SRV'"));
    }

    /// <summary>S6 and S7 (one row since design ruling C1-3): a file not in this read (dropped, offline, its database
    /// skipped) loses its baseline; when it returns it is New, so it contributes nothing on that read.</summary>
    [Fact]
    public void S6_S7_a_file_not_in_the_read_loses_its_baseline_and_returns_as_new()
    {
        var store = Store();
        store.WriteDriveSample("SRV", B(0, Files(100, 50, 10), Vols()), 0, Limit);
        store.WriteDriveSample("SRV", B(5, new[] { F(5, 1, 110), F(5, 2, 50) }, Vols().Take(2)), 0, Limit);
        Assert.Equal(2, Count("SELECT COUNT(*) FROM drive_file_baseline WHERE server_name = 'SRV'"));
        Assert.DoesNotContain(Raw(), r => r.Volume == L);
        store.WriteDriveSample("SRV", B(10, Files(120, 50, 500), Vols()), 0, Limit);   // back, with 490 more reads nobody measured
        Assert.DoesNotContain(Raw(), r => r.Volume == L);                               // New: no row for a drive with nothing measured
        store.WriteDriveSample("SRV", B(15, Files(120, 50, 507), Vols()), 0, Limit);
        Assert.Equal(7, Raw().Single(r => r.Volume == L).Reads);
    }

    // ── S10, S11, S15: counted, never guessed onto a drive (I1) ──

    [Fact]
    public void S10_a_file_whose_folder_is_not_mapped_yet_is_unplaced_and_placed_once_its_folder_is_called()
    {
        var store = Store();
        const string other = @"D:\OTHER";
        LiveVolRow[] Map(bool? otherMapped) => new[] { V(5, 1, DataDir, C), V(6, 1, other, otherMapped == true ? @"D:\" : null, otherMapped) };
        store.WriteDriveSample("SRV", B(0, new[] { F(5, 1, 100), F(6, 1, 100) }, Map(null)), 0, Limit);
        var w = store.WriteDriveSample("SRV", B(5, new[] { F(5, 1, 110), F(6, 1, 130) }, Map(null)), 0, Limit);
        Assert.Equal((1, 1, 0), (w.Rows, w.Unplaced, w.NoVolume));
        var row = Raw().Single();
        Assert.Equal((C, 10L, 1L, 1L), (row.Volume, row.Reads, row.Counted, row.Unplaced));   // file 6:1's 30 reads are on no drive
        Assert.Equal(other, Value("SELECT folder_key FROM drive_file_baseline WHERE server_name = 'SRV' AND database_id = 6"));
        Assert.Equal(1L, Value("SELECT unplaced_last FROM drive_server_state WHERE server_name = 'SRV'"));

        w = store.WriteDriveSample("SRV", B(10, new[] { F(5, 1, 120), F(6, 1, 150) }, Map(true)), 0, Limit);
        Assert.Equal((2, 0), (w.Rows, w.Unplaced));
        Assert.Equal(20, Raw().Single(r => r.Volume == @"D:\").Reads);
    }

    [Fact]
    public void S11_a_folder_whose_volume_call_failed_has_a_map_row_with_no_volume_and_its_files_are_unplaced()
    {
        var store = Store();
        var vols = new[] { V(5, 1, DataDir, C), V(6, 1, @"\\share\x", null, mapped: false) };
        store.WriteDriveSample("SRV", B(0, new[] { F(5, 1, 100), F(6, 1, 100) }, vols), 0, Limit);
        var w = store.WriteDriveSample("SRV", B(5, new[] { F(5, 1, 110), F(6, 1, 130) }, vols), 0, Limit);
        Assert.Equal((1, 1, 1), (w.Rows, w.Unplaced, w.NoVolume));
        Assert.Equal(0L, Value(@"SELECT ok FROM drive_folder_volume WHERE server_name = 'SRV' AND folder_key = '\\share\x'"));
        Assert.Null(Value(@"SELECT volume FROM drive_folder_volume WHERE server_name = 'SRV' AND folder_key = '\\share\x'"));
        Assert.Equal(1, Raw().Single().Unplaced);
    }

    /// <summary>S15: a login without VIEW ANY DATABASE (io_mode 2) gets io rows for every database and volume rows only
    /// for the databases it sees; the files with no volume row are unplaced.</summary>
    [Fact]
    public void S15_io_mode_2_files_absent_from_the_volume_set_are_unplaced()
    {
        var store = Store();
        var vols = new[] { V(1, 1, DataDir, C) };
        store.WriteDriveSample("SRV", B(0, new[] { F(1, 1, 100), F(9, 1, 100), F(9, 2, 100) }, vols, ioMode: 2), 0, Limit);
        var w = store.WriteDriveSample("SRV", B(5, new[] { F(1, 1, 101), F(9, 1, 200), F(9, 2, 300) }, vols, ioMode: 2), 0, Limit);
        Assert.Equal((1, 2), (w.Rows, w.Unplaced));
        Assert.Equal((1L, 1L, 2L), Raw().Select(r => (r.Reads, r.Counted, r.Unplaced)).Single());
    }

    // ── S14 and the io x vol matrix (design ruling C2-11) ──

    [Fact]
    public void S14_an_io_read_that_failed_writes_no_row_and_keeps_baselines_and_base()
    {
        var store = Store();
        store.WriteDriveSample("SRV", B(0, Files(100, 50, 10), Vols()), 0, Limit);
        var w = store.WriteDriveSample("SRV", B(5, null, Vols(), io: LiveTileReadStatus.Failed), 0, Limit);   // io 2, vol 1
        Assert.Equal(0, w.Rows);
        Assert.Empty(Raw());                                                        // never a zero row (I1)
        Assert.Equal(3, Count("SELECT COUNT(*) FROM drive_file_baseline WHERE server_name = 'SRV'"));
        Assert.Equal(Ms0, Value("SELECT base_ms_ticks FROM drive_server_state WHERE server_name = 'SRV'"));
        Assert.Equal(2L, Value("SELECT io_status FROM drive_server_state WHERE server_name = 'SRV'"));
        Assert.Equal(Key(5), Value("SELECT status_utc FROM drive_server_state WHERE server_name = 'SRV'"));

        // The next good read covers the whole span since the last good one.
        Assert.Equal(2, store.WriteDriveSample("SRV", B(10, Files(130, 50, 10), Vols()), 0, Limit).Rows);
        Assert.Equal((30L, 600.0), Raw().Where(r => r.Volume == C).Select(r => (r.Reads, r.Covered)).Single());
    }

    /// <summary>S14c: vol_status 2 returns no volume rows at all, so each file is placed by its STORED folder key and the
    /// stored map; the cursor does not move.</summary>
    [Fact]
    public void S14c_a_failed_volume_read_places_files_by_the_stored_map_and_keeps_the_cursor()
    {
        var store = Store();
        store.WriteDriveSample("SRV", B(0, Files(100, 50, 10), Vols()), 3, Limit);
        var cursor = Value("SELECT vol_skip FROM drive_server_state WHERE server_name = 'SRV'");
        var w = store.WriteDriveSample("SRV", B(5, Files(160, 50, 40), null, vol: LiveTileReadStatus.Failed), 0, Limit);
        Assert.Equal((2, 0), (w.Rows, w.Unplaced));
        Assert.Equal(new[] { (C, 60L), (L, 30L) }, Raw().Select(r => (r.Volume, r.Reads)));
        Assert.Equal(cursor, Value("SELECT vol_skip FROM drive_server_state WHERE server_name = 'SRV'"));
        Assert.Equal(2L, Value("SELECT vol_status FROM drive_server_state WHERE server_name = 'SRV'"));
        Assert.Equal(2, Count("SELECT COUNT(*) FROM drive_folder_volume WHERE server_name = 'SRV'"));
        Assert.Equal(DataDir, Value("SELECT folder_key FROM drive_file_baseline WHERE server_name = 'SRV' AND file_id = 1"));   // kept for the next read
    }

    [Fact]
    public void S14b_a_refused_volume_read_advances_the_baselines_and_writes_no_row()
    {
        var store = Store();
        store.WriteDriveSample("SRV", B(0, Files(100, 50, 10), null, vol: LiveTileReadStatus.NotPermitted), 0, Limit);
        var w = store.WriteDriveSample("SRV", B(5, Files(160, 50, 40), null, vol: LiveTileReadStatus.NotPermitted), 0, Limit);
        Assert.Equal(0, w.Rows);
        Assert.Empty(Raw());
        Assert.Equal(160L, Value("SELECT reads FROM drive_file_baseline WHERE server_name = 'SRV' AND file_id = 1"));
        Assert.Equal(Ms0 + 300_000, Value("SELECT base_ms_ticks FROM drive_server_state WHERE server_name = 'SRV'"));
        Assert.Equal(4L, Value("SELECT vol_status FROM drive_server_state WHERE server_name = 'SRV'"));
    }

    [Fact]
    public void Both_reads_failed_stores_only_the_status()
    {
        var store = Store();
        store.WriteDriveSample("SRV", B(0, Files(100, 50, 10), Vols()), 0, Limit);
        var w = store.WriteDriveSample("SRV", B(5, null, null, io: LiveTileReadStatus.Failed, vol: LiveTileReadStatus.Failed), 0, Limit);
        Assert.Equal(0, w.Rows);
        Assert.Equal(100L, Value("SELECT reads FROM drive_file_baseline WHERE server_name = 'SRV' AND file_id = 1"));
        Assert.Equal(Ms0, Value("SELECT base_ms_ticks FROM drive_server_state WHERE server_name = 'SRV'"));
        Assert.Equal(2L, Value("SELECT io_status FROM drive_server_state WHERE server_name = 'SRV'"));
        Assert.Equal(2L, Value("SELECT vol_status FROM drive_server_state WHERE server_name = 'SRV'"));
        Assert.Equal(2, Count("SELECT COUNT(*) FROM drive_folder_volume WHERE server_name = 'SRV'"));
    }

    // ── S16, S16b, S17 (LiveTileMath.SpanSeconds, 3 x the period) ──

    [Fact]
    public void S16_a_missed_tick_within_the_limit_is_one_row_of_the_true_span()
    {
        var store = Store();
        store.WriteDriveSample("SRV", B(0, Files(100, 50, 10), Vols()), 0, Limit);
        Assert.Equal(2, store.WriteDriveSample("SRV", B(14, Files(160, 50, 40), Vols()), 0, Limit).Rows);
        Assert.All(Raw(), r => Assert.Equal(840.0, r.Covered));
    }

    [Fact]
    public void S16b_a_span_over_the_limit_writes_no_row_and_restarts_the_baselines()
    {
        var store = Store();
        store.WriteDriveSample("SRV", B(0, Files(100, 50, 10), Vols()), 0, Limit);
        var w = store.WriteDriveSample("SRV", B(16, Files(160, 50, 40), Vols()), 0, Limit);   // 960 s: the app was closed
        Assert.Equal(0, w.Rows);
        Assert.True(w.Restarted);
        Assert.Equal((double?)960.0, w.GapSeconds);
        Assert.Empty(Raw());                                                                   // a gap, never 16 minutes of IO in one row (I7)
        Assert.Equal(2, store.WriteDriveSample("SRV", B(21, Files(170, 50, 40), Vols()), 0, Limit).Rows);
        Assert.Equal((10L, 300.0), Raw().Where(r => r.Volume == C).Select(r => (r.Reads, r.Covered)).Single());
    }

    [Fact]
    public void S17_ms_ticks_lower_than_the_base_or_a_clock_that_went_back_writes_no_row()
    {
        var store = Store();
        store.WriteDriveSample("SRV", B(0, Files(100, 50, 10), Vols()), 0, Limit);
        var w = store.WriteDriveSample("SRV", B(5, Files(160, 50, 40), Vols(), ms: Ms0 - 1), 0, Limit);
        Assert.Equal((0, true), (w.Rows, w.Restarted));
        Assert.Null(w.GapSeconds);
        Assert.Empty(Raw());

        // No ms_ticks on either read: the server clock; a clock that went back is no row, a forward one is the clock's span.
        store.WriteDriveSample("NOTICKS", B(10, Files(100, 50, 10), Vols(), ms: null), 0, Limit);
        Assert.Equal(0, store.WriteDriveSample("NOTICKS", B(5, Files(160, 50, 40), Vols(), ms: null), 0, Limit).Rows);
        Assert.Equal(2, store.WriteDriveSample("NOTICKS", B(9, Files(170, 50, 40), Vols(), ms: null), 0, Limit).Rows);
        Assert.All(Raw("NOTICKS"), r => Assert.Equal(240.0, r.Covered));
    }

    // ── R6, S25b, S27 ──

    /// <summary>R6: the baseline comes from the STORE, so a NEW service instance on the same file writes a row on its
    /// first read; S25b: two instances reading alternately each cover only the span since the other's read, and no IO is
    /// counted twice.</summary>
    [Fact]
    public void R6_S25b_a_new_instance_continues_from_the_store_and_two_instances_never_count_io_twice()
    {
        var desktop = Store();
        desktop.WriteDriveSample("SRV", B(0, Files(100, 50, 10), Vols()), 0, Limit);
        var service = Store();                                                                     // another process, the same file
        Assert.Equal(2, service.WriteDriveSample("SRV", B(2, Files(120, 50, 10), Vols()), 0, Limit).Rows);
        Assert.Equal(2, desktop.WriteDriveSample("SRV", B(5, Files(150, 50, 10), Vols()), 0, Limit).Rows);
        Assert.Equal(2, service.WriteDriveSample("SRV", B(7, Files(155, 50, 10), Vols()), 0, Limit).Rows);
        var c = Raw().Where(r => r.Volume == C).ToList();
        Assert.Equal(new[] { (20L, 120.0), (30L, 180.0), (5L, 120.0) }, c.Select(r => (r.Reads, r.Covered)));
        Assert.Equal(155 - 100, c.Sum(r => r.Reads));
    }

    [Fact]
    public void S27_a_failed_write_stores_nothing_and_the_next_read_covers_the_span()
    {
        var store = Store();
        store.WriteDriveSample("SRV", B(0, Files(100, 50, 10), Vols()), 0, Limit);
        store.DriveWriteFaultForTests = () => throw new InvalidOperationException("planted");
        var w = store.WriteDriveSample("SRV", B(5, Files(160, 50, 40), Vols()), 0, Limit);
        Assert.True(w.Failed);
        Assert.Empty(Raw());
        Assert.Equal(Ms0, Value("SELECT base_ms_ticks FROM drive_server_state WHERE server_name = 'SRV'"));
        Assert.Equal(100L, Value("SELECT reads FROM drive_file_baseline WHERE server_name = 'SRV' AND file_id = 1"));
        store.DriveWriteFaultForTests = null;
        Assert.Equal(2, store.WriteDriveSample("SRV", B(10, Files(170, 50, 40), Vols()), 0, Limit).Rows);
        Assert.Equal((70L, 600.0), Raw().Where(r => r.Volume == C).Select(r => (r.Reads, r.Covered)).Single());
    }

    // ── S28, S29, the cursor (design rulings C2-2, C2-4) ──

    [Fact]
    public void S28_S29_the_two_writers_of_the_state_row_keep_each_others_columns()
    {
        var store = Store();
        var cpuAt = T0.AddMinutes(-3);
        store.NoteCpuRead("SRV", cpuAt, cpuAt.AddSeconds(2));
        store.WriteDriveSample("SRV", B(0, Files(100, 50, 10), Vols()), 5, Limit);
        var state = store.ReadDriveServerState("SRV");
        Assert.Equal((DateTime?)cpuAt, state.CpuReadUtc);                                                 // S28: a drive write keeps the CPU stamp
        Assert.Equal((DateTime?)cpuAt.AddSeconds(2), state.CpuReadAppUtc);
        Assert.Equal((5 + LiveTileMath.VolCallsMax) % 2, state.VolSkip);

        store.NoteCpuRead("SRV", T0.AddMinutes(57), T0.AddMinutes(57));
        Assert.Equal(Ms0, Value("SELECT base_ms_ticks FROM drive_server_state WHERE server_name = 'SRV'"));   // S29: a CPU stamp keeps the base
        Assert.Equal(Key(0), Value("SELECT base_server_utc FROM drive_server_state WHERE server_name = 'SRV'"));
        Assert.Equal((long)state.VolSkip, Value("SELECT vol_skip FROM drive_server_state WHERE server_name = 'SRV'"));
        Assert.Equal(Run1, Value("SELECT run_id FROM drive_server_state WHERE server_name = 'SRV'"));
        Assert.Equal((DateTime?)T0.AddMinutes(57), store.ReadDriveServerState("SRV").CpuReadUtc);
        Assert.Equal(new DriveServerState(0, null, null), store.ReadDriveServerState("NOBODY"));
    }

    /// <summary>C2-2: the cursor is the SENT @vol_skip advanced by the cap, modulo this read's folders, stored only when the
    /// volume read worked; a folder not called this read keeps its last mapping and its mapped_utc.</summary>
    [Fact]
    public void The_cursor_advances_by_the_cap_from_the_sent_value_and_uncalled_folders_keep_their_mapping()
    {
        var store = Store();
        string Dir(int i) => $@"E:\F{i}";
        LiveFileCounters[] Ten(long n) => Enumerable.Range(0, 10).Select(i => F(20 + i, 1, n)).ToArray();
        LiveVolRow[] Called(Func<int, bool> called) => Enumerable.Range(0, 10).Select(i => V(20 + i, 1, Dir(i), @"E:\", called(i) ? true : null)).ToArray();

        store.WriteDriveSample("SRV", B(0, Ten(100), Called(i => i < 8)), 0, Limit);            // sent 0: folders 0 to 7
        Assert.Equal(8, store.ReadDriveServerState("SRV").VolSkip);
        Assert.Equal(8, Count("SELECT COUNT(*) FROM drive_folder_volume WHERE server_name = 'SRV'"));
        var w = store.WriteDriveSample("SRV", B(5, Ten(110), Called(i => i >= 8 || i < 6)), 8, Limit);   // sent 8: folders 8, 9, 0 to 5
        Assert.Equal(6, store.ReadDriveServerState("SRV").VolSkip);
        Assert.Equal(10, Count("SELECT COUNT(*) FROM drive_folder_volume WHERE server_name = 'SRV'"));
        Assert.Equal(Key(0), Value($"SELECT mapped_utc FROM drive_folder_volume WHERE server_name = 'SRV' AND folder_key = '{Dir(6)}'"));
        Assert.Equal(Key(5), Value($"SELECT mapped_utc FROM drive_folder_volume WHERE server_name = 'SRV' AND folder_key = '{Dir(8)}'"));
        Assert.Equal((1, 0), (w.Rows, w.Unplaced));
        Assert.Equal((100L, 10L, Key(5)), Raw().Select(r => (r.Reads, r.Counted, r.FreeUtc!)).Single());

        store.WriteDriveSample("SRV", B(10, Ten(120), null, vol: LiveTileReadStatus.Failed), 6, Limit);
        Assert.Equal(6, store.ReadDriveServerState("SRV").VolSkip);                               // a failed read does not restart the rotation
    }

    // ── Rollups, reads (S21, S23), purge (S32 to S34) ──

    private static LiveFileCounters Io(long reads, long stallRead, long writes, long stallWrite) => new(5, 1, reads, writes, reads * 100, writes * 100, stallRead, stallWrite, 7000);

    [Fact]
    public void The_hourly_row_sums_its_reads_keeps_the_worst_and_takes_free_space_from_the_newest_and_the_day_follows()
    {
        var store = Store();
        LiveVolRow[] One(long available) => new[] { V(5, 1, DataDir, C, available: available) };
        store.WriteDriveSample("SRV", B(0, new[] { Io(0, 0, 0, 0) }, One(300_000)), 0, Limit);
        store.WriteDriveSample("SRV", B(5, new[] { Io(10, 500, 4, 8) }, One(200_000)), 0, Limit);       // 50 ms a read: the hour's worst
        store.WriteDriveSample("SRV", B(10, new[] { Io(20, 600, 4, 8) }, One(150_000)), 0, Limit);      // 10 ms a read, no writes; the hour's newest
        store.WriteDriveSample("SRV", B(65, new[] { Io(20, 600, 4, 8) }, One(140_000)), 0, 10_800);     // the next hour: no IO at all
        store.WriteDriveSample("SRV", B(70, new[] { Io(21, 620, 5, 108) }, One(130_000)), 0, Limit);    // 20 ms a read, 100 ms a write

        var from = T0.AddDays(-1);
        var hours = store.TryGetDriveHistory("SRV", C, from, T0.AddHours(3));
        Assert.False(hours.CouldNotRead);
        Assert.Equal(new[] { T0, T0.AddHours(1) }, hours.Value.Select(p => p.BucketUtc));
        var h10 = hours.Value[0];
        Assert.Equal((2, 20L, 4L, 600L, 8L, 600.0), (h10.Samples, h10.Reads, h10.Writes, h10.StallReadMs, h10.StallWriteMs, h10.CoveredSeconds));
        Assert.Equal((double?)50.0, h10.WorstReadMs);
        Assert.Equal((double?)2.0, h10.WorstWriteMs);
        Assert.Equal((long?)150_000L, h10.AvailableBytes);                                       // the newest row's, not the worst row's
        Assert.Equal((DateTime?)T0.AddMinutes(10), h10.FreeUtc);
        var h11 = hours.Value[1];
        Assert.Equal((2, 1L, 1L), (h11.Samples, h11.Reads, h11.Writes));
        Assert.Equal((double?)20.0, h11.WorstReadMs);
        Assert.Equal((double?)100.0, h11.WorstWriteMs);

        var days = store.TryGetDriveHistory("SRV", C, T0.AddDays(-30), T0.AddHours(3));    // over 14 days: the daily table
        var day = Assert.Single(days.Value);
        Assert.Equal(T0.Date, day.BucketUtc);
        Assert.Equal((4, 21L, 5L, 620L, 108L), (day.Samples, day.Reads, day.Writes, day.StallReadMs, day.StallWriteMs));
        Assert.Equal((double?)50.0, day.WorstReadMs);
        Assert.Equal((double?)100.0, day.WorstWriteMs);
        Assert.Equal((long?)130_000L, day.AvailableBytes);
        Assert.Equal((DateTime?)T0.AddMinutes(70), day.FreeUtc);
        Assert.Equal(h10.CoveredSeconds + h11.CoveredSeconds, day.CoveredSeconds);
    }

    [Fact]
    public void S21_the_volumes_of_a_range_come_in_name_order_with_the_newest_read_status()
    {
        var store = Store();
        var none = store.TryGetDriveVolumes("SRV", T0.AddDays(-3), T0.AddDays(1));
        Assert.False(none.CouldNotRead);
        Assert.Empty(none.Value.Volumes);
        Assert.Null(none.Value.IoStatus);
        Assert.Null(none.Value.VolStatus);
        Assert.Equal(0, none.Value.UnplacedLast);
        Assert.Empty(store.TryGetDriveHistory("SRV", C, T0.AddDays(-3), T0.AddDays(1)).Value);

        store.WriteDriveSample("SRV", B(0, Files(100, 50, 10), Vols()), 0, Limit);
        store.WriteDriveSample("SRV", B(5, Files(160, 50, 40), Vols()), 0, Limit);
        var hourly = store.TryGetDriveVolumes("SRV", T0.AddDays(-3), T0.AddDays(1));
        Assert.Equal(new[] { C, L }, hourly.Value.Volumes);
        Assert.Equal((int?)1, hourly.Value.IoStatus);
        Assert.Equal((int?)1, hourly.Value.VolStatus);
        Assert.Equal(new[] { C, L }, store.TryGetDriveVolumes("SRV", T0.AddDays(-30), T0.AddDays(1)).Value.Volumes);   // daily
        Assert.Empty(store.TryGetDriveVolumes("SRV", T0.AddDays(-30), T0.AddDays(-2)).Value.Volumes);                 // a range with no row
        Assert.Empty(store.TryGetDriveVolumes("OTHER", T0.AddDays(-3), T0.AddDays(1)).Value.Volumes);

        store.WriteDriveSample("REFUSED", B(0, Files(1, 1, 1), null, vol: LiveTileReadStatus.NotPermitted), 0, Limit);   // S21b
        Assert.Equal((int?)4, store.TryGetDriveVolumes("REFUSED", T0.AddDays(-3), T0.AddDays(1)).Value.VolStatus);
        store.WriteDriveSample("NOIO", B(0, null, Vols(), io: LiveTileReadStatus.Failed), 0, Limit);                      // S21c
        Assert.Equal((int?)2, store.TryGetDriveVolumes("NOIO", T0.AddDays(-3), T0.AddDays(1)).Value.IoStatus);
    }

    [Fact]
    public void S23_a_store_that_cannot_be_read_is_could_not_read_and_a_write_fails()
    {
        var folderAsFile = Path.Combine(_dir, "a-folder.db");
        Directory.CreateDirectory(folderAsFile);
        var store = Store(folderAsFile);
        var volumes = store.TryGetDriveVolumes("SRV", T0.AddDays(-7), T0);
        Assert.True(volumes.CouldNotRead);
        Assert.NotNull(volumes.NoteText);
        Assert.Empty(volumes.Value.Volumes);
        var history = store.TryGetDriveHistory("SRV", C, T0.AddDays(-7), T0);
        Assert.True(history.CouldNotRead);
        Assert.Empty(history.Value);
        Assert.True(store.WriteDriveSample("SRV", B(0, Files(1, 1, 1), Vols()), 0, Limit).Failed);
        Assert.Equal(new DriveServerState(0, null, null), store.ReadDriveServerState("SRV"));
    }

    /// <summary>The purge keeps the store's three retentions (raw 7 d, hourly 90 d, daily 365 d). S34: a removed server's
    /// state, baselines and map go once its base, CPU stamp and status are all past the raw cutoff. S32: a state row with
    /// no base and a fresh CPU stamp stays. S33: an old base with a fresh CPU stamp stays, with its baselines.</summary>
    [Fact]
    public async Task S32_S33_S34_the_purge_keeps_the_three_retentions_and_removes_a_gone_servers_state()
    {
        var store = Store();
        foreach (var server in new[] { "GONE", "MIX" })
        {
            store.WriteDriveSample(server, B(0, Files(100, 50, 10), Vols()), 0, Limit);
            store.WriteDriveSample(server, B(5, Files(160, 50, 40), Vols()), 0, Limit);
        }
        store.NoteCpuRead("MIX", T0.AddDays(7.5), T0.AddDays(7.5));       // S33
        store.NoteCpuRead("CPUONLY", T0.AddDays(7.5), T0.AddDays(7.5));   // S32: base NULL
        Assert.Equal(4, Count("SELECT COUNT(*) FROM drive_io_history"));

        store.UtcNow = () => T0.AddDays(8);
        await store.RunRollupAsync(CancellationToken.None);
        Assert.Equal(0, Count("SELECT COUNT(*) FROM drive_io_history"));
        Assert.Equal("CPUONLY,MIX", Value("SELECT group_concat(server_name) FROM (SELECT server_name FROM drive_server_state ORDER BY server_name)"));
        Assert.Equal(0, Count("SELECT COUNT(*) FROM drive_file_baseline WHERE server_name = 'GONE'"));
        Assert.Equal(0, Count("SELECT COUNT(*) FROM drive_folder_volume WHERE server_name = 'GONE'"));
        Assert.Equal(3, Count("SELECT COUNT(*) FROM drive_file_baseline WHERE server_name = 'MIX'"));
        Assert.Equal(2, Count("SELECT COUNT(*) FROM drive_folder_volume WHERE server_name = 'MIX'"));
        Assert.Equal(4, Count("SELECT COUNT(*) FROM drive_io_hourly"));
        Assert.Equal(4, Count("SELECT COUNT(*) FROM drive_io_daily"));

        store.UtcNow = () => T0.AddDays(91);
        await store.RunRollupAsync(CancellationToken.None);
        Assert.Equal(0, Count("SELECT COUNT(*) FROM drive_io_hourly"));
        Assert.Equal(4, Count("SELECT COUNT(*) FROM drive_io_daily"));
        Assert.Equal(0, Count("SELECT COUNT(*) FROM drive_server_state"));
        Assert.Equal(0, Count("SELECT COUNT(*) FROM drive_file_baseline"));
        store.UtcNow = () => T0.AddDays(367);
        await store.RunRollupAsync(CancellationToken.None);
        Assert.Equal(0, Count("SELECT COUNT(*) FROM drive_io_daily"));
    }

    // ── S18 and the batch reader; the write's cost (C1-26) ──

    /// <summary>S18 and I2: sys.dm_io_virtual_file_stats sends database_id and file_id as SMALLINT; the reader takes them
    /// through SqlIntReader, keeps the SERVER's clock and reads an empty run id as null.</summary>
    [Fact]
    public async Task S18_the_batch_reader_takes_smallint_ids_and_keeps_the_servers_clock()
    {
        static DataTableReader Reader(object runId)
        {
            var status = new DataTable();
            status.Columns.Add("utc_now", typeof(DateTime));
            status.Columns.Add("ms_ticks", typeof(long));
            status.Columns.Add("run_id", typeof(string));
            foreach (var name in new[] { "io_status", "io_error", "vol_status", "vol_error", "dbs_skipped", "io_mode" }) status.Columns.Add(name, typeof(int));
            status.Rows.Add(new DateTime(2026, 12, 2, 12, 29, 20, DateTimeKind.Unspecified), 33_717_558L, runId, 1, DBNull.Value, 4, DBNull.Value, 0, 1);
            var io = new DataTable();
            io.Columns.Add("database_id", typeof(short));
            io.Columns.Add("file_id", typeof(short));
            foreach (var name in new[] { "num_of_reads", "num_of_writes", "num_of_bytes_read", "num_of_bytes_written", "io_stall_read_ms", "io_stall_write_ms", "file_handle" })
                io.Columns.Add(name, typeof(long));
            io.Rows.Add((short)13, (short)1, 10L, 20L, 30L, 40L, 50L, 60L, 0x0A54L);
            io.Rows.Add((short)13, (short)2, 1L, 2L, 3L, 4L, 5L, 6L, DBNull.Value);
            var vol = new DataTable();
            vol.Columns.Add("database_id", typeof(int));
            vol.Columns.Add("file_id", typeof(int));
            vol.Columns.Add("file_type", typeof(string));
            vol.Columns.Add("dir_key", typeof(string));
            vol.Columns.Add("mapped", typeof(bool));
            foreach (var name in new[] { "volume_id", "volume_mount_point", "logical_volume_name" }) vol.Columns.Add(name, typeof(string));
            vol.Columns.Add("total_bytes", typeof(long));
            vol.Columns.Add("available_bytes", typeof(long));
            vol.Rows.Add(13, 1, "ROWS", DataDir, true, @"\\?\Volume{1}\", C, DBNull.Value, 500L, 200L);
            vol.Rows.Add(13, 65537, "FILESTREAM", "#13:65537", DBNull.Value, DBNull.Value, DBNull.Value, DBNull.Value, DBNull.Value, DBNull.Value);
            return new DataTableReader(new[] { status, io, vol });
        }

        var b = await DriveReadSql.MapDriveBatchAsync(Reader(Run1), CancellationToken.None);
        Assert.Equal(new DateTime(2026, 12, 2, 12, 29, 20, DateTimeKind.Utc), b.UtcNow);
        Assert.Equal(DateTimeKind.Utc, b.UtcNow.Kind);
        Assert.Equal((long?)33_717_558L, b.MsTicks);
        Assert.Equal(Run1, b.RunId);
        Assert.Equal((Read, LiveTileReadStatus.NotPermitted, 1), (b.IoStatus, b.VolStatus, b.IoMode));
        Assert.Equal(new[] { new LiveFileCounters(13, 1, 10, 20, 30, 40, 50, 60, 0x0A54), new LiveFileCounters(13, 2, 1, 2, 3, 4, 5, 6, null) }, b.Files);
        Assert.Equal(new (int, int, string, bool?, string?)[] { (13, 1, DataDir, true, C), (13, 65537, "#13:65537", null, null) },
            b.Volumes.Select(v => (v.DatabaseId, v.FileId, v.DirKey, v.Mapped, v.MountPoint)));
        Assert.Null((await DriveReadSql.MapDriveBatchAsync(Reader(""), CancellationToken.None)).RunId);
        Assert.Null((await DriveReadSql.MapDriveBatchAsync(Reader(DBNull.Value), CancellationToken.None)).RunId);
    }

    /// <summary>C1-26: the app-side cost of one read of 2,000 files (every baseline is rewritten on every read). The
    /// milliseconds are printed for the record; the assert is only that the read is stored.</summary>
    [Fact]
    public void A_read_of_2000_files_is_stored_and_its_write_time_is_printed()
    {
        var store = Store();
        LiveFileCounters[] Many(long n) => Enumerable.Range(0, 2000).Select(i => F(100 + i / 4, 1 + i % 4, n + i)).ToArray();
        var vols = Enumerable.Range(0, 2000).Select(i => V(100 + i / 4, 1 + i % 4, $@"C:\D{i % 8}", C)).ToArray();
        var sw = Stopwatch.StartNew();
        store.WriteDriveSample("BIG", B(0, Many(1_000), vols), 0, Limit);
        var first = sw.ElapsedMilliseconds;
        sw.Restart();
        var w = store.WriteDriveSample("BIG", B(5, Many(2_000), vols), 0, Limit);
        _out.WriteLine($"WriteDriveSample, 2,000 files in 8 folders on one drive: first read {first} ms, second read {sw.ElapsedMilliseconds} ms");
        Assert.Equal(1, w.Rows);
        Assert.Equal(2000, Raw("BIG").Single().Counted);
        Assert.Equal(2000, Count("SELECT COUNT(*) FROM drive_file_baseline WHERE server_name = 'BIG'"));
    }
}
