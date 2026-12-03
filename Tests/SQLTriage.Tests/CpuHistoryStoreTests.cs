/* In the name of God, the Merciful, the Compassionate */

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging.Abstractions;
using SQLTriage.Data;
using SQLTriage.Data.Services;
using Xunit;

namespace SQLTriage.Tests;

/// <summary>
/// Lane resource-history-capture, the CPU history store in <see cref="HistoricalPerformanceService"/> (brief section 4,
/// shape rows C1, C2, C4, C6, C7, C11, C12, E2, G1, G3, and the late-row rollup of acceptance 7; gate round 1: the ring
/// mark's rows C13 to C18 and the restated C4, C10 and C12, and the rollup-failure row of G3). Every test writes through
/// <c>WriteCpuSamples</c> (the collector's one write) into a scratch governance-history.db and checks the stored rows and
/// the rollups against an independent aggregate of cpu_history.
/// </summary>
public sealed class CpuHistoryStoreTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "cpuhist-" + Guid.NewGuid().ToString("N"));
    private readonly string _db;
    private readonly List<HistoricalPerformanceService> _services = new();

    public CpuHistoryStoreTests()
    {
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

    private long Scalar(string sql, params (string, object)[] ps)
    {
        using var c = Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = sql;
        foreach (var (n, v) in ps) cmd.Parameters.AddWithValue(n, v);
        var o = cmd.ExecuteScalar();
        return o is null or DBNull ? -1 : Convert.ToInt64(o);
    }

    private List<(string Key, long Samples, long SqlSum, long SqlMax, long? IdleSum, long? BusyMax)> Rollup(string table, string keyCol, string server)
    {
        using var c = Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = $"SELECT {keyCol}, samples, sql_pct_sum, sql_pct_max, idle_pct_sum, busy_pct_max FROM {table} WHERE server_name = @s ORDER BY {keyCol}";
        cmd.Parameters.AddWithValue("@s", server);
        var rows = new List<(string, long, long, long, long?, long?)>();
        using var r = cmd.ExecuteReader();
        while (r.Read())
            rows.Add((r.GetString(0), r.GetInt64(1), r.GetInt64(2), r.GetInt64(3), r.IsDBNull(4) ? null : r.GetInt64(4), r.IsDBNull(5) ? null : r.GetInt64(5)));
        return rows;
    }

    /// <summary>The independent aggregate: hourly and daily rows recomputed in C# from cpu_history.</summary>
    private void AssertRollupsEqualAnIndependentAggregate(string server)
    {
        var raw = new List<(DateTime T, long P, long? I)>();
        using (var c = Open())
        using (var cmd = c.CreateCommand())
        {
            cmd.CommandText = "SELECT sample_utc, sql_pct, idle_pct FROM cpu_history WHERE server_name = @s";
            cmd.Parameters.AddWithValue("@s", server);
            using var r = cmd.ExecuteReader();
            while (r.Read()) raw.Add((CpuRingRecord.ParseKey(r.GetString(0)), r.GetInt64(1), r.IsDBNull(2) ? null : r.GetInt64(2)));
        }
        static (long, long, long, long?, long?) Agg(IEnumerable<(DateTime T, long P, long? I)> g)
        {
            var l = g.ToList();
            var all = l.All(x => x.I.HasValue);
            return (l.Count, l.Sum(x => x.P), l.Max(x => x.P), all ? l.Sum(x => x.I!.Value) : null, all ? l.Max(x => 100 - x.I!.Value) : null);
        }
        var hours = raw.GroupBy(x => CpuRingRecord.HourKey(x.T)).OrderBy(g => g.Key, StringComparer.Ordinal)
            .Select(g => { var a = Agg(g); return (g.Key, a.Item1, a.Item2, a.Item3, a.Item4, a.Item5); }).ToList();
        Assert.Equal(hours, Rollup("cpu_hourly", "hour_utc", server));
        var days = hours.GroupBy(h => h.Key.Substring(0, 10)).OrderBy(g => g.Key, StringComparer.Ordinal)
            .Select(g => (g.Key, g.Sum(h => h.Item2), g.Sum(h => h.Item3), g.Max(h => h.Item4),
                g.All(h => h.Item5.HasValue) ? g.Sum(h => h.Item5!.Value) : (long?)null,
                g.All(h => h.Item6.HasValue) ? g.Max(h => h.Item6!.Value) : (long?)null)).ToList();
        Assert.Equal(days, Rollup("cpu_daily", "day_utc", server));
    }

    private static CpuSample S(DateTime t, int p = 5, int? i = 80, long ms = 0) => new(t, p, i, ms);

    /// <summary>Records a minute apart; <paramref name="ms0"/> is the first one's ring timestamp, the rest 60,051 ms apart
    /// (the spacing the critic measured on `.`).</summary>
    private static List<CpuSample> Minutes(DateTime from, int count, int p = 5, int? i = 80, long ms0 = 0) =>
        Enumerable.Range(0, count).Select(k => S(from.AddMinutes(k).AddSeconds(k % 3), p, i, ms0 + k * Spacing)).ToList();

    private static readonly DateTime T0 = new(2026, 11, 18, 9, 0, 3, DateTimeKind.Utc);

    private const long Spacing = 60_051;
    private const long Ms0 = 200_000_000;   // a ring timestamp of a server up about 55 hours

    /// <summary>A run id as statement 1 of the batch builds it (sqlserver_start_time, 126 style | its ms_ticks).</summary>
    private const string Run1 = "2026-11-16T07:33:20.000|1234";
    private const string Run2 = "2026-11-18T09:30:00.000|987";

    private static List<CpuSample> Stepped(IEnumerable<CpuSample> ring, int seconds) =>
        ring.Select(s => s with { SampleUtc = s.SampleUtc.AddSeconds(seconds) }).ToList();

    private (string RunId, long RingMs)? Mark(string server)
    {
        using var c = Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = "SELECT run_id, ring_ms FROM cpu_ring_mark WHERE server_name = @s";
        cmd.Parameters.AddWithValue("@s", server);
        using var r = cmd.ExecuteReader();
        return r.Read() ? (r.GetString(0), r.GetInt64(1)) : null;
    }

    private long Rows(string server) => Scalar("SELECT COUNT(*) FROM cpu_history WHERE server_name = @s", ("@s", server));

    [Fact]
    public void C1_rows_are_stored_as_sent_and_rolled_up_by_hour_and_day()
    {
        var store = Store();
        var samples = Minutes(T0, 150);   // 09:00 .. 11:29
        var w = store.WriteCpuSamples("SRV", samples);
        Assert.False(w.Failed);
        Assert.Equal(150, w.Written);
        Assert.Equal(150, Scalar("SELECT COUNT(*) FROM cpu_history WHERE server_name = 'SRV'"));
        Assert.Equal(3, Scalar("SELECT COUNT(*) FROM cpu_hourly WHERE server_name = 'SRV'"));
        Assert.Equal(1, Scalar("SELECT COUNT(*) FROM cpu_daily WHERE server_name = 'SRV'"));
        AssertRollupsEqualAnIndependentAggregate("SRV");
    }

    /// <summary>C4 under the fallback (no run id, C16: the 30 s rule): the same records read again compute a second up to
    /// 1 s later; nothing new is stored. The duplicate test of acceptance 7: remove the 30 s rule and this goes red.</summary>
    [Fact]
    public void C4_the_same_records_read_twice_are_stored_once()
    {
        var store = Store();
        var first = Minutes(T0, 10);
        Assert.Equal(10, store.WriteCpuSamples("SRV", first).Written);
        var reread = first.Select(s => s with { SampleUtc = s.SampleUtc.AddSeconds(1) }).Concat(new[] { S(T0.AddMinutes(10).AddSeconds(2)) }).ToList();
        var w = store.WriteCpuSamples("SRV", reread);
        Assert.Equal(1, w.Written);
        Assert.Equal(11, Scalar("SELECT COUNT(*) FROM cpu_history WHERE server_name = 'SRV'"));
        AssertRollupsEqualAnIndependentAggregate("SRV");
    }

    /// <summary>C2: figures outside 0..100, or SQL + idle over 100, are stored as sent; the read clamps busy and SQL to
    /// 0..100 and never shows SQL above the whole machine.</summary>
    [Fact]
    public void C2_out_of_range_figures_are_stored_as_sent_and_clamped_at_read()
    {
        var store = Store();
        var t = new DateTime(2026, 11, 18, 9, 0, 0, DateTimeKind.Utc);
        store.WriteCpuSamples("SRV", new[] { S(t, 60, 55), S(t.AddMinutes(1), 120, -10) });
        Assert.Equal(180, Scalar("SELECT SUM(sql_pct) FROM cpu_history"));
        Assert.Equal(45, Scalar("SELECT SUM(idle_pct) FROM cpu_history"));
        var p = Assert.Single(store.TryGetCpuHistory("SRV", t.AddDays(-6), t.AddDays(1)).Value);
        Assert.Equal(2, p.Samples);
        Assert.Equal(77.5, p.BusyAvg);            // 100 - 45/2
        Assert.Equal(77.5, p.SqlAvg);             // 90 clamped to the whole machine
        Assert.Equal(100, p.BusyMax);             // 110 clamped
        Assert.Equal(100, p.SqlMax);              // 120 clamped
        var q = HistoricalPerformanceService.ToCpuPoint(t, 1, -5, -5, 150, -50);
        Assert.Equal(0, q.SqlAvg);
        Assert.Equal(0, q.BusyAvg);
        Assert.Equal(0, q.BusyMax);
        Assert.Equal(0, q.SqlMax);
    }

    /// <summary>C6/R2: an outage longer than the ring leaves the hours between with no row: a gap, never a zero.</summary>
    [Fact]
    public void C6_hours_with_no_record_have_no_row()
    {
        var store = Store();
        store.WriteCpuSamples("SRV", Minutes(T0, 3));
        store.WriteCpuSamples("SRV", Minutes(T0.AddHours(5), 3));
        Assert.Equal(new[] { "2026-11-18T09:00:00Z", "2026-11-18T14:00:00Z" }, Rollup("cpu_hourly", "hour_utc", "SRV").Select(r => r.Key));
        var points = store.TryGetCpuHistory("SRV", T0.AddDays(-6), T0.AddDays(1)).Value;
        Assert.Equal(2, points.Count);
        Assert.All(points, p => Assert.True(p.Samples > 0));
    }

    /// <summary>C7: after a restart the ring re-sends older records; only records more than 30 s newer than the store's
    /// newest are written.</summary>
    [Fact]
    public void C7_after_a_restart_only_newer_records_are_written()
    {
        var store = Store();
        store.WriteCpuSamples("SRV", Minutes(T0, 10));
        var newest = T0.AddMinutes(9).AddSeconds(9 % 3);
        var ring = Minutes(newest.AddMinutes(-4), 7);   // 4 older, the newest again, 2 newer
        var w = store.WriteCpuSamples("SRV", ring);
        Assert.Equal(2, w.Written);
        Assert.Equal(0, Scalar("SELECT COUNT(*) FROM (SELECT sample_utc FROM cpu_history GROUP BY server_name, sample_utc HAVING COUNT(*) > 1)"));
        AssertRollupsEqualAnIndependentAggregate("SRV");
    }

    /// <summary>C11/G5 source: a Linux server's rows carry no idle figure; its hour and day hold NULL busy figures, and a
    /// mixed hour (one sample without idle) holds NULL too.</summary>
    [Fact]
    public void C11_rows_with_no_idle_figure_give_null_busy_figures()
    {
        var store = Store();
        store.WriteCpuSamples("LNX", Minutes(T0, 5, 7, null));
        store.WriteCpuSamples("MIX", new[] { S(T0, 5, 80), S(T0.AddMinutes(1), 5, null) });
        Assert.All(Rollup("cpu_hourly", "hour_utc", "LNX"), r => { Assert.Null(r.IdleSum); Assert.Null(r.BusyMax); });
        Assert.All(Rollup("cpu_daily", "day_utc", "LNX"), r => { Assert.Null(r.IdleSum); Assert.Null(r.BusyMax); });
        Assert.All(Rollup("cpu_hourly", "hour_utc", "MIX"), r => Assert.Null(r.BusyMax));
        var p = Assert.Single(store.TryGetCpuHistory("LNX", T0.AddDays(-6), T0.AddDays(1)).Value);
        Assert.Null(p.BusyAvg);
        Assert.Null(p.BusyMax);
        Assert.Equal(7, p.SqlAvg);
        AssertRollupsEqualAnIndependentAggregate("LNX");
        AssertRollupsEqualAnIndependentAggregate("MIX");
    }

    /// <summary>C12 (restated, gate round 1): the desktop app and the Windows service alive on one store, both reading the
    /// same ring of one run: whichever writes second reads the stored mark first (R6) and writes nothing, even when its read
    /// came after a 300 s clock step; in parallel, still no duplicate (the mark read and the writes are one transaction).</summary>
    [Fact]
    public async Task C12_two_processes_on_one_store_write_each_record_once()
    {
        var desktop = Store();
        var service = Store();
        var ring = Minutes(T0, 30, ms0: Ms0);
        Assert.Equal(30, desktop.WriteCpuSamples("SRV", ring, Run1).Written);
        Assert.Equal(0, service.WriteCpuSamples("SRV", Stepped(ring, 300), Run1).Written);

        var more = Minutes(T0.AddMinutes(30), 30, ms0: Ms0 + 30 * Spacing);
        var a = Task.Run(() => desktop.WriteCpuSamples("SRV", more, Run1));
        var b = Task.Run(() => service.WriteCpuSamples("SRV", Stepped(more, 300), Run1));
        var results = await Task.WhenAll(a, b);
        Assert.All(results, r => Assert.False(r.Failed));
        Assert.Equal(30, results.Sum(r => r.Written));
        Assert.Equal(60, Rows("SRV"));
        Assert.Equal((Run1, more.Max(s => s.RingMs)), Mark("SRV"));
        AssertRollupsEqualAnIndependentAggregate("SRV");
    }

    /// <summary>C4 (restated): same run, the same records read again within 1 s: 0 written, by the mark; the one record
    /// above the mark is written and the mark moves to it.</summary>
    [Fact]
    public void C4_same_run_the_same_records_read_again_are_stored_once_by_the_mark()
    {
        var store = Store();
        var first = Minutes(T0, 10, ms0: Ms0);
        Assert.Equal(10, store.WriteCpuSamples("SRV", first, Run1).Written);
        Assert.Equal((Run1, Ms0 + 9 * Spacing), Mark("SRV"));
        Assert.Equal(0, store.WriteCpuSamples("SRV", Stepped(first, 1), Run1).Written);
        var next = S(T0.AddMinutes(10).AddSeconds(2), ms: Ms0 + 10 * Spacing);
        Assert.Equal(1, store.WriteCpuSamples("SRV", Stepped(first, 1).Append(next).ToList(), Run1).Written);
        Assert.Equal(11, Rows("SRV"));
        Assert.Equal((Run1, next.RingMs), Mark("SRV"));
        AssertRollupsEqualAnIndependentAggregate("SRV");
    }

    /// <summary>C13 (gate round 1, G1; the gate's probe g12): same run, the second read's clock is 300 s ahead and the ring
    /// is unchanged: the records come back at shifted seconds and 0 are written (R3, R2). The mark is rewritten as it was.
    /// Mutant: SelectNew ignores the mark (the 30 s rule always) and 5 records are stored a second time.</summary>
    [Fact]
    public void C13_same_run_a_clock_stepped_300s_forward_stores_nothing_twice()
    {
        var store = Store();
        var first = Minutes(T0, 10, ms0: Ms0);
        Assert.Equal(10, store.WriteCpuSamples("SRV", first, Run1).Written);
        var w = store.WriteCpuSamples("SRV", Stepped(first, 300), Run1);
        Assert.False(w.Failed);
        Assert.Equal(0, w.Written);
        Assert.Equal(10, Rows("SRV"));
        Assert.Equal((Run1, Ms0 + 9 * Spacing), Mark("SRV"));
        AssertRollupsEqualAnIndependentAggregate("SRV");
    }

    /// <summary>C14: the same 300 s step while the ring also holds n = 3 records above the mark: exactly those 3 are
    /// written, in order, at the seconds the stepped clock gives them.</summary>
    [Fact]
    public void C14_same_run_after_a_forward_step_only_the_records_above_the_mark_are_written()
    {
        var store = Store();
        var first = Minutes(T0, 10, ms0: Ms0);
        store.WriteCpuSamples("SRV", first, Run1);
        var fresh = Stepped(Minutes(T0.AddMinutes(10), 3, ms0: Ms0 + 10 * Spacing), 300);
        var w = store.WriteCpuSamples("SRV", Stepped(first, 300).Concat(fresh).ToList(), Run1);
        Assert.Equal(3, w.Written);
        Assert.Equal(13, Rows("SRV"));
        foreach (var f in fresh)
            Assert.Equal(1, Scalar("SELECT COUNT(*) FROM cpu_history WHERE server_name = 'SRV' AND sample_utc = @t", ("@t", CpuRingRecord.SecondKey(f.SampleUtc))));
        Assert.Equal((Run1, fresh[^1].RingMs), Mark("SRV"));
        AssertRollupsEqualAnIndependentAggregate("SRV");
    }

    /// <summary>C15 (C7 with a run): SQL Server restarted, so the run id differs from the mark and the new run's ring
    /// timestamps start low: the 30 s rule decides (2 newer records written, the older ones not), and the mark is replaced
    /// with the new run and its highest timestamp.</summary>
    [Fact]
    public void C15_a_new_run_falls_back_to_the_30s_rule_and_replaces_the_mark()
    {
        var store = Store();
        store.WriteCpuSamples("SRV", Minutes(T0, 10, ms0: Ms0), Run1);
        var newest = T0.AddMinutes(9).AddSeconds(9 % 3);
        var ring = Minutes(newest.AddMinutes(-4), 7, ms0: 30_000);   // 4 older, the newest again, 2 newer; a fresh run's timestamps
        var w = store.WriteCpuSamples("SRV", ring, Run2);
        Assert.Equal(2, w.Written);
        Assert.Equal((Run2, 30_000 + 6 * Spacing), Mark("SRV"));
        Assert.Equal(0, Scalar("SELECT COUNT(*) FROM (SELECT sample_utc FROM cpu_history GROUP BY server_name, sample_utc HAVING COUNT(*) > 1)"));
        AssertRollupsEqualAnIndependentAggregate("SRV");
    }

    /// <summary>C16: the batch gave no run id (NULL or empty): the 30 s rule decides and the mark is not written. Stated and
    /// pinned: under the fallback a clock stepped 300 s forward stores the 5 records again (the gate's g12 outcome), and an
    /// existing mark is left as it was.</summary>
    [Theory]
    [InlineData(null)]
    [InlineData("")]
    public void C16_no_run_id_falls_back_to_the_30s_rule_and_writes_no_mark(string? runId)
    {
        var store = Store();
        var first = Minutes(T0, 5, ms0: Ms0);
        store.WriteCpuSamples("SRV", first, Run1);
        Assert.Equal(5, store.WriteCpuSamples("SRV", Stepped(first, 300), runId).Written);
        Assert.Equal((Run1, Ms0 + 4 * Spacing), Mark("SRV"));

        Assert.Equal(3, store.WriteCpuSamples("NOID", Minutes(T0, 3, ms0: Ms0), runId).Written);
        Assert.Equal(0, store.WriteCpuSamples("NOID", Stepped(Minutes(T0, 3, ms0: Ms0), 1), runId).Written);
        Assert.Null(Mark("NOID"));
    }

    /// <summary>C17: no mark row yet (the first read of a server; here rows an earlier read stored without a run): the 30 s
    /// rule decides, and the mark is written with the run and the highest timestamp among ALL samples offered.</summary>
    [Fact]
    public void C17_the_first_read_with_a_run_uses_the_30s_rule_and_writes_the_mark()
    {
        var store = Store();
        var first = Minutes(T0, 10, ms0: Ms0);
        store.WriteCpuSamples("SRV", first);
        Assert.Null(Mark("SRV"));
        var next = S(T0.AddMinutes(10).AddSeconds(2), ms: Ms0 + 10 * Spacing);
        var w = store.WriteCpuSamples("SRV", Stepped(first, 1).Append(next).ToList(), Run1);
        Assert.Equal(1, w.Written);
        Assert.Equal((Run1, next.RingMs), Mark("SRV"));

        Assert.Equal(0, store.WriteCpuSamples("OTHER", Array.Empty<CpuSample>(), Run1).Offered);   // zero offered: early return
        Assert.Null(Mark("OTHER"));
    }

    /// <summary>C18 (E2 with the mark): a write that fails leaves the mark unchanged (one transaction); the next read stores
    /// the same records once and moves the mark; a third read of them stores nothing.</summary>
    [Fact]
    public void C18_a_failed_write_leaves_the_mark_and_the_next_read_stores_the_records_once()
    {
        var store = Store();
        store.WriteCpuSamples("SRV", Minutes(T0, 5, ms0: Ms0), Run1);
        var next = Minutes(T0.AddMinutes(5), 5, ms0: Ms0 + 5 * Spacing);
        store.CpuWriteFaultForTests = () => throw new IOException("planted: disk full");
        Assert.True(store.WriteCpuSamples("SRV", next, Run1).Failed);
        Assert.Equal((Run1, Ms0 + 4 * Spacing), Mark("SRV"));
        Assert.Equal(5, Rows("SRV"));

        store.CpuWriteFaultForTests = null;
        Assert.Equal(5, store.WriteCpuSamples("SRV", next, Run1).Written);
        Assert.Equal(0, store.WriteCpuSamples("SRV", Stepped(next, 300), Run1).Written);
        Assert.Equal(10, Rows("SRV"));
        Assert.Equal((Run1, Ms0 + 9 * Spacing), Mark("SRV"));
        AssertRollupsEqualAnIndependentAggregate("SRV");
    }

    /// <summary>C10 (restated): same run, the server clock stepped BACK 180 s: the records above the mark are stored at
    /// their new seconds; one whose new second is already stored is dropped by INSERT OR IGNORE (at most the step lost);
    /// the records at or below the mark are not stored again.</summary>
    [Fact]
    public void C10_same_run_a_clock_stepped_back_stores_the_records_above_the_mark_at_their_new_seconds()
    {
        var store = Store();
        var first = Minutes(T0, 10, ms0: Ms0);
        store.WriteCpuSamples("SRV", first, Run1);
        var lands = S(T0.AddMinutes(8).AddSeconds(1), ms: Ms0 + 11 * Spacing);       // no stored row at this second
        var collides = S(T0.AddMinutes(7).AddSeconds(1), ms: Ms0 + 10 * Spacing);    // stored k=7 holds this second
        var ring = Stepped(first, -180).Append(collides).Append(lands).ToList();
        var w = store.WriteCpuSamples("SRV", ring, Run1);
        Assert.Equal(1, w.Written);
        Assert.Equal(11, Rows("SRV"));
        Assert.Equal(1, Scalar("SELECT COUNT(*) FROM cpu_history WHERE server_name = 'SRV' AND sample_utc = @t", ("@t", CpuRingRecord.SecondKey(lands.SampleUtc))));
        Assert.Equal((Run1, lands.RingMs), Mark("SRV"));
        AssertRollupsEqualAnIndependentAggregate("SRV");
    }

    /// <summary>G3 of gate round 1 (the rule "new rows and their rollups go in ONE transaction"), with no seam: the rollup
    /// itself fails (cpu_hourly dropped through the test's own connection), so the write fails and the new raw rows are
    /// rolled back with it. A rollup moved after the commit would leave 10 rows.</summary>
    [Fact]
    public void E2_a_rollup_that_fails_rolls_back_the_rows_it_follows()
    {
        var store = Store();
        Assert.Equal(5, store.WriteCpuSamples("SRV", Minutes(T0, 5)).Written);
        using (var c = Open())
        using (var cmd = c.CreateCommand())
        {
            cmd.CommandText = "DROP TABLE cpu_hourly;";
            cmd.ExecuteNonQuery();
        }
        var w = store.WriteCpuSamples("SRV", Minutes(T0.AddMinutes(5), 5));
        Assert.True(w.Failed);
        Assert.Equal(5, Rows("SRV"));
    }

    /// <summary>E2: a store write that fails leaves nothing half-written (one transaction) and is logged; the next read
    /// offers the same records again and they are stored.</summary>
    [Fact]
    public void E2_a_failed_write_writes_nothing_and_the_next_read_retries()
    {
        var store = Store();
        store.WriteCpuSamples("SRV", Minutes(T0, 5));
        var next = Minutes(T0.AddMinutes(5), 5);
        store.CpuWriteFaultForTests = () => throw new IOException("planted: disk full");
        var failed = store.WriteCpuSamples("SRV", next);
        Assert.True(failed.Failed);
        Assert.Equal(0, failed.Written);
        Assert.Equal(5, Scalar("SELECT COUNT(*) FROM cpu_history WHERE server_name = 'SRV'"));
        Assert.Equal(5, Scalar("SELECT samples FROM cpu_hourly WHERE server_name = 'SRV'"));

        store.CpuWriteFaultForTests = null;
        Assert.Equal(5, store.WriteCpuSamples("SRV", next).Written);
        Assert.Equal(10, Scalar("SELECT COUNT(*) FROM cpu_history WHERE server_name = 'SRV'"));
        AssertRollupsEqualAnIndependentAggregate("SRV");
    }

    /// <summary>The late-row rollup of acceptance 7 (F4): the first read after an outage backfills up to 4 hours; a record
    /// 200 minutes old lands in ITS OWN hour's row, in the write's transaction. The wait rollup's watermark (2 hours back
    /// from the newest hour) would miss it; this goes red if the rollup is driven from such a window.</summary>
    [Fact]
    public void A_record_200_minutes_old_lands_in_its_own_hours_row()
    {
        var store = Store();
        var now = DateTime.UtcNow;
        var old = new DateTime(now.Ticks - now.Ticks % TimeSpan.TicksPerSecond, DateTimeKind.Utc).AddMinutes(-200);
        var ring = Enumerable.Range(0, 200).Select(k => S(old.AddMinutes(k), 3, 90)).ToList();
        Assert.Equal(200, store.WriteCpuSamples("SRV", ring).Written);
        var hour = CpuRingRecord.HourKey(old);
        var expected = ring.Count(s => CpuRingRecord.HourKey(s.SampleUtc) == hour);
        Assert.Equal(expected, Scalar("SELECT samples FROM cpu_hourly WHERE server_name = 'SRV' AND hour_utc = @h", ("@h", hour)));
        AssertRollupsEqualAnIndependentAggregate("SRV");
    }

    /// <summary>A late row after a later hour already has a row: its own (older) hour is re-aggregated, the newer one kept.</summary>
    [Fact]
    public void A_late_row_into_an_hour_already_rolled_up_re_aggregates_that_hour()
    {
        var store = Store();
        store.WriteCpuSamples("A", Minutes(T0, 3, 10, 50));
        store.WriteCpuSamples("A", Minutes(T0.AddHours(3), 3, 20, 40));
        // Another server's store is separate: server B's write with an old hour must not touch A's rows.
        store.WriteCpuSamples("B", Minutes(T0, 2, 99, 1));
        AssertRollupsEqualAnIndependentAggregate("A");
        AssertRollupsEqualAnIndependentAggregate("B");
        Assert.Equal(2, Rollup("cpu_hourly", "hour_utc", "A").Count);
    }

    /// <summary>G1: a 7-day range reads hourly points, 30, 90 and 365 days read daily points (the page's own rule).</summary>
    [Fact]
    public void G1_seven_days_read_hourly_and_longer_ranges_read_daily()
    {
        var store = Store();
        store.WriteCpuSamples("SRV", Minutes(T0, 150));
        var to = T0.AddHours(12);
        Assert.True(HistoricalPerformanceService.IsCpuHourly(to.AddDays(-7), to));
        Assert.False(HistoricalPerformanceService.IsCpuHourly(to.AddDays(-30), to));
        var hourly = store.TryGetCpuHistory("SRV", to.AddDays(-7), to).Value;
        Assert.Equal(3, hourly.Count);
        Assert.Equal(new DateTime(2026, 11, 18, 9, 0, 0, DateTimeKind.Utc), hourly[0].BucketUtc);
        foreach (var days in new[] { 30, 90, 365 })
        {
            var daily = store.TryGetCpuHistory("SRV", to.AddDays(-days), to).Value;
            var d = Assert.Single(daily);
            Assert.Equal(new DateTime(2026, 11, 18, 0, 0, 0, DateTimeKind.Utc), d.BucketUtc);
            Assert.Equal(150, d.Samples);
        }
    }

    /// <summary>G3: a store that cannot be read gives CouldNotRead and the page's could-not-read sentence, never "no data".</summary>
    [Fact]
    public void G3_a_failed_read_is_could_not_read()
    {
        var folderAsFile = Path.Combine(_dir, "a-folder.db");
        Directory.CreateDirectory(folderAsFile);
        var store = Store(folderAsFile);
        var read = store.TryGetCpuHistory("SRV", T0.AddDays(-7), T0);
        Assert.True(read.CouldNotRead);
        Assert.NotNull(read.NoteText);
        Assert.Empty(read.Value);
        Assert.True(store.WriteCpuSamples("SRV", Minutes(T0, 2)).Failed);
    }

    /// <summary>R7: the CPU purges run in PurgeAsync with the three retentions the service already holds (raw 7 d, hourly
    /// 90 d, daily 365 d).</summary>
    [Fact]
    public async Task R7_the_purge_keeps_the_three_retentions()
    {
        var store = Store();
        store.WriteCpuSamples("SRV", Minutes(T0, 3, ms0: Ms0), Run1);
        store.WriteCpuSamples("LIVE", Minutes(T0.AddDays(7), 3, ms0: Ms0), Run1);
        Assert.NotNull(Mark("SRV"));
        store.UtcNow = () => T0.AddDays(8);
        await store.RunRollupAsync(CancellationToken.None);
        Assert.Equal(0, Rows("SRV"));
        Assert.Null(Mark("SRV"));          // the mark goes with its server's last cpu_history row
        Assert.NotNull(Mark("LIVE"));      // a server with rows keeps its mark
        Scalar("DELETE FROM cpu_history WHERE server_name = 'LIVE'");
        Scalar("DELETE FROM cpu_hourly WHERE server_name = 'LIVE'");
        Scalar("DELETE FROM cpu_daily WHERE server_name = 'LIVE'");
        Assert.Equal(0, Scalar("SELECT COUNT(*) FROM cpu_history"));
        Assert.Equal(1, Scalar("SELECT COUNT(*) FROM cpu_hourly"));
        Assert.Equal(1, Scalar("SELECT COUNT(*) FROM cpu_daily"));
        store.UtcNow = () => T0.AddDays(91);
        await store.RunRollupAsync(CancellationToken.None);
        Assert.Equal(0, Scalar("SELECT COUNT(*) FROM cpu_hourly"));
        Assert.Equal(1, Scalar("SELECT COUNT(*) FROM cpu_daily"));
        store.UtcNow = () => T0.AddDays(367);
        await store.RunRollupAsync(CancellationToken.None);
        Assert.Equal(0, Scalar("SELECT COUNT(*) FROM cpu_daily"));
    }
}
