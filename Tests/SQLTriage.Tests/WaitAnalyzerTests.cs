/* In the name of God, the Merciful, the Compassionate */

// WaitAnalyzer: the one class that judges waits for the livewaits.verdict panel (lane live-wait-stats, brief R2/C1).
// The fixture is the scout's PROVED reading of this box's default instance (22 cores, uptime 1,621 min; tasks / wait ms
// / signal ms), plus one RESOURCE_SEMAPHORE row like the one on Adrian's screen. The two idle rows (PVS_PREALLOCATE,
// PREEMPTIVE_XE_DISPATCHER) are the largest waits on that box and must vanish. Their task and signal counts were not
// read by the scout ("?"), so they carry stand-in values that do not change any assertion.

using System.Collections.Generic;
using System.Data;
using System.Linq;
using SQLTriage.Data.Services.WaitAnalysis;
using Xunit;

namespace SQLTriage.Tests;

internal static class WaitFixture
{
    public const int Cores = 22;
    public const double UptimeMinutes = 1621;

    public static readonly WaitSample[] Rows =
    {
        new("PVS_PREALLOCATE", 1_000, 97_167_007, 0),
        new("PREEMPTIVE_XE_DISPATCHER", 1_000, 96_887_147, 0),
        new("CXCONSUMER", 1_626_771, 10_392_948, 1_211_363),
        new("LATCH_EX", 618_609, 2_830_302, 180_145),
        new("PREEMPTIVE_OS_WSASETLASTERROR", 1_037, 2_118_761, 0),
        new("CXSYNC_PORT", 321_130, 2_046_843, 112_421),
        new("OLEDB", 9_813_056, 992_730, 0),
        new("WRITELOG", 920_385, 812_546, 120_934),
        new("CXSYNC_CONSUMER", 138_151, 369_252, 67_909),
        new("PREEMPTIVE_OS_AUTHENTICATIONOPS", 678_531, 301_892, 0),
        new("RESOURCE_SEMAPHORE", 3, 4_500, 0),
    };

    /// <summary>Sum of the non-idle rows' wait ms, by hand: 19,865,274 + 4,500.</summary>
    public const long NonIdleWaitMs = 19_869_774;
    public const long NonIdleSignalMs = 1_692_772;

    /// <summary>The panel SQL's shape: the columns WaitAnalyzer.ReadSinceRestart reads.</summary>
    public static DataTable AsPanelTable(IEnumerable<WaitSample>? rows = null)
    {
        var dt = new DataTable();
        dt.Columns.Add("wait_type", typeof(string));
        dt.Columns.Add("waiting_tasks_count", typeof(long));
        dt.Columns.Add("wait_time_ms", typeof(long));
        dt.Columns.Add("signal_wait_time_ms", typeof(long));
        dt.Columns.Add("cores", typeof(int));
        dt.Columns.Add("sqlserver_start_time", typeof(System.DateTime));
        dt.Columns.Add("uptime_seconds", typeof(long));
        foreach (var r in rows ?? Rows)
            dt.Rows.Add(r.WaitType, r.Tasks, r.WaitMs, r.SignalMs, Cores, new System.DateTime(2026, 10, 11, 18, 0, 0), (long)(UptimeMinutes * 60));
        return dt;
    }
}

public class WaitAnalyzerTests
{
    private static WaitAnalysisResult Fixture() =>
        WaitAnalyzer.Analyze(WaitFixture.Rows, WaitFixture.Cores, WaitFixture.UptimeMinutes, WaitSourceKind.SinceRestart);

    [Fact]
    public void THREADPOOL_marks_CPU_pressure_only_at_one_percent_of_wait_time()
    {
        // Hub ruling 2026-10-13: this PC's 533 THREADPOOL waits in 31 h (0.0% of wait time) must not raise CPU pressure.
        WaitFamilyRow Pool(long threadpoolMs) => WaitAnalyzer.Analyze(new[]
            {
                new WaitSample("CXCONSUMER", 1_000_000, 10_000_000, 1_000_000),
                new WaitSample("THREADPOOL", 533, threadpoolMs, 0),
            }, 22, 1_860, WaitSourceKind.SinceRestart)
            .Families.Single(f => f.Family == "CPU pressure" && f.Measured.Contains("THREADPOOL"));
        var quiet = Pool(2_276);
        Assert.Equal(WaitLevel.Normal, quiet.Level);
        Assert.Contains("533 THREADPOOL waits", quiet.Measured);
        Assert.Equal(WaitLevel.WorthALook, Pool(200_000).Level);
    }

    [Fact]
    public void The_two_idle_waits_vanish_from_the_rows_and_from_every_total()
    {
        var r = Fixture();
        Assert.DoesNotContain(r.Waits, w => w.WaitType == "PVS_PREALLOCATE");
        Assert.DoesNotContain(r.Waits, w => w.WaitType == "PREEMPTIVE_XE_DISPATCHER");
        Assert.Equal(9, r.Waits.Count);
        Assert.Equal(WaitFixture.NonIdleWaitMs, WaitFixture.Rows.Skip(2).Sum(w => w.WaitMs));
        Assert.Equal(WaitFixture.NonIdleWaitMs / 1000.0 / 22 / 1621, r.Total.SecondsPerCorePerMinute, 12);
        Assert.Equal(100.0, r.Waits.Sum(w => w.PercentOfWaiting), 9);
        Assert.Equal("CXCONSUMER", r.Waits[0].WaitType);
    }

    [Fact]
    public void Wait_seconds_per_core_per_minute_is_wait_ms_over_1000_over_cores_over_minutes()
    {
        var r = Fixture();
        var cx = r.Waits.Single(w => w.WaitType == "CXCONSUMER");
        Assert.Equal(10_392_948 / 1000.0 / 22 / 1621, cx.SecondsPerCorePerMinute, 12);
        Assert.Equal(0.29143, cx.SecondsPerCorePerMinute, 5);
        Assert.Equal(WaitFixture.NonIdleWaitMs / 1000.0 / 22 / 1621, r.Total.SecondsPerCorePerMinute, 12);
        Assert.Equal(r.Waits.Sum(w => w.SecondsPerCorePerMinute), r.Total.SecondsPerCorePerMinute, 12);
        Assert.Equal(10_392_948.0 / 1_626_771, cx.AvgMs!.Value, 12);
        Assert.Equal(WaitFixture.Rows.Skip(2).Sum(w => w.Tasks), r.Total.Waits);
        Assert.Equal(100.0, r.Total.PercentOfWaiting);
        Assert.Equal(10_392_948 * 100.0 / WaitFixture.NonIdleWaitMs, cx.PercentOfWaiting, 12);
    }

    [Fact]
    public void Load_is_context_only_and_reads_light_on_this_box()
    {
        var load = Fixture().Families.Single(f => f.Family == "Load");
        Assert.Equal(WaitLevel.Context, load.Level);
        Assert.Equal("light", load.Status);
        Assert.Equal(WaitFixture.NonIdleWaitMs / 1000.0 / 22 / 1621, load.Value, 12);

        var busy = WaitAnalyzer.Analyze(new[] { new WaitSample("LCK_M_X", 10, 24_000 * 4, 0) }, 4, 1, WaitSourceKind.Window);
        Assert.Equal("busy", busy.Families.Single(f => f.Family == "Load").Status);
    }

    [Fact]
    public void CPU_pressure_is_normal_at_the_measured_signal_share()
    {
        var r = Fixture();
        var cpu = r.Families.Where(f => f.Family == "CPU pressure").ToList();
        Assert.Equal(2, cpu.Count);
        Assert.Equal(WaitFixture.NonIdleSignalMs * 100.0 / WaitFixture.NonIdleWaitMs, cpu[0].Value, 12);
        Assert.Equal(8.519, cpu[0].Value, 3);
        Assert.Equal(WaitLevel.Normal, cpu[0].Level);
        Assert.Equal(WaitLevel.Normal, cpu[1].Level);
        Assert.Equal(0.0, cpu[1].Value);
    }

    [Fact]
    public void WRITELOG_is_normal_on_its_resource_wait_average()
    {
        var log = Fixture().Families.Single(f => f.Family == "Log writes");
        Assert.Equal((812_546.0 - 120_934) / 920_385, log.Value, 12);
        Assert.Equal(WaitLevel.Normal, log.Level);
        Assert.Equal("normal", log.Status);
    }

    [Fact]
    public void RESOURCE_SEMAPHORE_is_worth_a_look_and_names_the_headline()
    {
        var r = Fixture();
        var mem = r.Families.Single(f => f.Family == "Memory grants");
        Assert.Equal(WaitLevel.WorthALook, mem.Level);
        Assert.Equal("worth a look", mem.Status);
        Assert.Equal("Quiet server. One thing is worth a look: memory grants.", r.Headline);
        Assert.All(r.Families.Where(f => f.Family != "Memory grants" && f.Family != "Load"),
            f => Assert.Equal(WaitLevel.Normal, f.Level));
    }

    [Fact]
    public void The_bands_fire_at_their_edges()
    {
        WaitFamilyRow Log(double avg) => WaitAnalyzer.Analyze(
            new[] { new WaitSample("WRITELOG", 1000, (long)(avg * 1000), 0) }, 1, 1, WaitSourceKind.Window)
            .Families.Single(f => f.Family == "Log writes");
        Assert.Equal(WaitLevel.Normal, Log(9.9).Level);
        Assert.Equal(WaitLevel.WorthALook, Log(10).Level);
        Assert.Equal(WaitLevel.WorthALook, Log(15).Level);
        Assert.Equal(WaitLevel.Problem, Log(15.1).Level);

        var tp = WaitAnalyzer.Analyze(new[] { new WaitSample("THREADPOOL", 1, 5, 0), new WaitSample("WRITELOG", 10, 10, 0) },
            1, 1, WaitSourceKind.Window);
        Assert.Equal(WaitLevel.WorthALook, tp.Families.Where(f => f.Family == "CPU pressure").ElementAt(1).Level);

        var sig = WaitAnalyzer.Analyze(new[] { new WaitSample("SOS_SCHEDULER_YIELD", 10, 100, 50) }, 1, 1, WaitSourceKind.Window);
        Assert.Equal(WaitLevel.Problem, sig.Families.First(f => f.Family == "CPU pressure").Level);

        var mem = WaitAnalyzer.Analyze(new[] { new WaitSample("RESOURCE_SEMAPHORE", 1, 10, 0), new WaitSample("WRITELOG", 10, 90, 0) },
            1, 1, WaitSourceKind.Window);
        Assert.Equal(WaitLevel.Problem, mem.Families.Single(f => f.Family == "Memory grants").Level);
        Assert.Equal("Quiet server. One problem: memory grants.", mem.Headline);
    }

    [Fact]
    public void Two_problems_read_as_a_list_and_nothing_over_reads_as_such()
    {
        var two = WaitAnalyzer.Analyze(new[]
        {
            new WaitSample("LCK_M_X", 10, 600, 0), new WaitSample("ASYNC_NETWORK_IO", 10, 400, 0),
        }, 1, 1, WaitSourceKind.Window);
        Assert.Equal("Quiet server. Two problems: locking and network / client.", two.Headline);

        var none = WaitAnalyzer.Analyze(new[] { new WaitSample("WRITELOG", 10, 10, 0) }, 1, 1, WaitSourceKind.Window);
        Assert.Equal("Quiet server. Nothing is over its threshold.", none.Headline);

        var empty = WaitAnalyzer.Analyze(new[] { new WaitSample("PVS_PREALLOCATE", 10, 10, 0) }, 1, 1, WaitSourceKind.Window);
        Assert.Equal("No waits were recorded in this period.", empty.Headline);
        Assert.Empty(empty.Waits);
    }

    [Fact]
    public void Notes_resolve_exact_first_then_the_longest_prefix_and_otherwise_the_library_link()
    {
        Assert.Equal("PREEMPTIVE_OS_WSASETLASTERROR", WaitNotes.For("PREEMPTIVE_OS_WSASETLASTERROR")!.Key);
        Assert.Equal("PREEMPTIVE_OS_", WaitNotes.For("PREEMPTIVE_OS_AUTHENTICATIONOPS")!.Key);
        Assert.Equal("PAGEIOLATCH_", WaitNotes.For("PAGEIOLATCH_SH")!.Key);
        Assert.Null(WaitNotes.For("HADR_SYNC_COMMIT"));
        Assert.Equal("https://www.sqlskills.com/help/waits/hadr_sync_commit/", WaitNotes.LibraryUrl("HADR_SYNC_COMMIT"));
        var r = Fixture();
        Assert.All(r.Waits, w => Assert.NotNull(w.Note));
    }

    [Fact]
    public void The_panel_rows_parse_into_samples_cores_and_uptime()
    {
        var since = WaitAnalyzer.ReadSinceRestart(WaitFixture.AsPanelTable())!;
        Assert.Equal(22, since.Cores);
        Assert.Equal(1621.0, since.UptimeMinutes, 9);
        Assert.Equal(WaitFixture.Rows.Length, since.Waits.Count);
        Assert.Null(WaitAnalyzer.ReadSinceRestart(new DataTable()));
        Assert.Null(WaitAnalyzer.ReadSinceRestart(null));
    }
}
