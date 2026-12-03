/* In the name of God, the Merciful, the Compassionate */

using System;
using System.Collections.Generic;
using System.Linq;
using SQLTriage.Data.Services;
using Xunit;

namespace SQLTriage.Tests;

/// <summary>
/// Lane resource-history-capture, shape rows C1, C4, C5, C7, C8, C9, C10, C11 (brief section 5) on the app-side parser
/// <see cref="CpuRingRecord"/>. The record texts are REAL: captured read-only on 2026-11-20 (02:37 NZDT) by the lane's
/// builder from <c>sys.dm_os_ring_buffers</c> (RING_BUFFER_SCHEDULER_MONITOR) with the collector's own batch, two from
/// <c>.</c> (SQL Server 2025), one from <c>MSI\OLD2017</c> (2017: note its spaced attributes, <c>id = "167"</c>) and one
/// from <c>MSI\NEW2022</c> (2022), each with the ms_ticks and SYSUTCDATETIME() of the same batch (meta
/// evidence/live-sessions-timeline-2026-11-19, builder capture-1). C8's two shapes are those real texts cut short or with
/// the SystemHealth element renamed, the shapes the row names.
/// </summary>
public sealed class CpuRingRecordTests
{
    // `.`: batch SYSUTCDATETIME() 2026-11-19T13:37:58.860481, ms_ticks 228271437.
    internal static readonly DateTime DotUtcNow = new DateTime(2026, 11, 19, 13, 37, 58, DateTimeKind.Utc).AddTicks(8604810);
    internal const long DotMsTicks = 228271437;
    internal const long Dot2602Timestamp = 228240155;
    internal const string Dot2602 = "<Record id=\"2602\" type=\"RING_BUFFER_SCHEDULER_MONITOR\" time=\"228240155\" group=\"SQLServer\"><SchedulerMonitorEvent><SystemHealth><ProcessUtilization>0</ProcessUtilization><SystemIdle>70</SystemIdle><UserModeTime>35000000</UserModeTime><KernelModeTime>10312500</KernelModeTime><PageFaults>119896</PageFaults><WorkingSetDelta>65536</WorkingSetDelta><MemoryUtilization>100</MemoryUtilization></SystemHealth></SchedulerMonitorEvent></Record>";
    internal const long Dot2601Timestamp = 228180035;
    internal const string Dot2601 = "<Record id=\"2601\" type=\"RING_BUFFER_SCHEDULER_MONITOR\" time=\"228180035\" group=\"SQLServer\"><SchedulerMonitorEvent><SystemHealth><ProcessUtilization>0</ProcessUtilization><SystemIdle>69</SystemIdle><UserModeTime>29218750</UserModeTime><KernelModeTime>9218750</KernelModeTime><PageFaults>119871</PageFaults><WorkingSetDelta>-45056</WorkingSetDelta><MemoryUtilization>100</MemoryUtilization></SystemHealth></SchedulerMonitorEvent></Record>";

    // MSI\OLD2017: batch 2026-11-19T13:37:58.916869, ms_ticks 228271490.
    internal const long Old2017Timestamp = 228269934;
    internal const string Old2017 = "<Record id = \"167\" type =\"RING_BUFFER_SCHEDULER_MONITOR\" time =\"228269934\"><SchedulerMonitorEvent><SystemHealth><ProcessUtilization>0</ProcessUtilization><SystemIdle>75</SystemIdle><UserModeTime>24687500</UserModeTime><KernelModeTime>1718750</KernelModeTime><PageFaults>1869</PageFaults><WorkingSetDelta>868352</WorkingSetDelta><MemoryUtilization>85</MemoryUtilization></SystemHealth></SchedulerMonitorEvent></Record>";

    // MSI\NEW2022: batch 2026-11-19T13:37:58.978718, ms_ticks 228271552.
    internal const long New2022Timestamp = 228262327;
    internal const string New2022 = "<Record id=\"167\" type=\"RING_BUFFER_SCHEDULER_MONITOR\" time=\"228262327\"><SchedulerMonitorEvent><SystemHealth><ProcessUtilization>9</ProcessUtilization><SystemIdle>70</SystemIdle><UserModeTime>1156406250</UserModeTime><KernelModeTime>156406250</KernelModeTime><PageFaults>3625</PageFaults><WorkingSetDelta>827392</WorkingSetDelta><MemoryUtilization>100</MemoryUtilization></SystemHealth></SchedulerMonitorEvent></Record>";

    [Theory]
    [InlineData(Dot2602, 0, 70)]
    [InlineData(Dot2601, 0, 69)]
    [InlineData(Old2017, 0, 75)]
    [InlineData(New2022, 9, 70)]
    public void C1_a_real_record_reads_its_two_figures(string text, int sql, int idle)
    {
        Assert.True(CpuRingRecord.TryParse(text, out var p, out var i));
        Assert.Equal(sql, p);
        Assert.Equal(idle, i);
    }

    [Fact]
    public void C8_a_record_with_no_SystemHealth_or_that_does_not_parse_is_skipped()
    {
        Assert.False(CpuRingRecord.TryParse(Dot2602.Replace("SystemHealth", "SystemHealthX"), out _, out _));
        Assert.False(CpuRingRecord.TryParse(Dot2602.Substring(0, Dot2602.Length / 2), out _, out _));
        Assert.False(CpuRingRecord.TryParse("", out _, out _));
        Assert.False(CpuRingRecord.TryParse(null, out _, out _));
        Assert.False(CpuRingRecord.TryParse(Dot2602.Replace("<ProcessUtilization>0</ProcessUtilization>", ""), out _, out _));

        var shred = CpuRingRecord.Shred(DotUtcNow, DotMsTicks, false, new (long, string?)[]
        {
            (Dot2602Timestamp, Dot2602),
            (Dot2601Timestamp, Dot2601.Replace("SystemHealth", "Other")),
            (Dot2601Timestamp - 60000, Dot2601.Substring(0, 40)),
        });
        Assert.Single(shred.Samples);
        Assert.Equal(2, shred.Skipped);
    }

    /// <summary>C5: the record's second is the batch's UTC now minus (ms_ticks - timestamp) ms, cut to the second, from the
    /// SAME batch; the samples come out oldest first.</summary>
    [Fact]
    public void C5_the_second_comes_from_ms_ticks_and_the_same_batch_clock()
    {
        var shred = CpuRingRecord.Shred(DotUtcNow, DotMsTicks, false, new (long, string?)[]
        {
            (Dot2602Timestamp, Dot2602),   // newest first, as the server sent them
            (Dot2601Timestamp, Dot2601),
        });
        Assert.Equal(0, shred.Skipped);
        Assert.Equal(2, shred.Samples.Count);
        // 13:37:58.860481 - 31,282 ms = 13:37:27.578481 -> 13:37:27; 13:37:58.860481 - 91,402 ms = 13:36:27.458481 -> 13:36:27
        Assert.Equal(new DateTime(2026, 11, 19, 13, 36, 27, DateTimeKind.Utc), shred.Samples[0].SampleUtc);
        Assert.Equal(new DateTime(2026, 11, 19, 13, 37, 27, DateTimeKind.Utc), shred.Samples[1].SampleUtc);
        Assert.Equal(DateTimeKind.Utc, shred.Samples[0].SampleUtc.Kind);
        Assert.Equal(69, shred.Samples[0].IdlePct);
        Assert.Equal(70, shred.Samples[1].IdlePct);
        Assert.Equal(Dot2601Timestamp, shred.Samples[0].RingMs);   // the record's own ring timestamp rides with it (the mark)
        Assert.Equal(Dot2602Timestamp, shred.Samples[1].RingMs);
    }

    [Fact]
    public void C9_a_timestamp_later_than_ms_ticks_is_skipped()
    {
        var shred = CpuRingRecord.Shred(DotUtcNow, DotMsTicks, false, new (long, string?)[]
        {
            (DotMsTicks + 1, Dot2602),
            (Dot2601Timestamp, Dot2601),
        });
        Assert.Single(shred.Samples);
        Assert.Equal(1, shred.Skipped);
    }

    [Fact]
    public void C11_a_Linux_batch_drops_the_idle_figure()
    {
        var shred = CpuRingRecord.Shred(DotUtcNow, DotMsTicks, true, new (long, string?)[] { (Dot2602Timestamp, Dot2602) });
        Assert.Null(Assert.Single(shred.Samples).IdlePct);
        Assert.Equal(0, shred.Samples[0].SqlPct);
    }

    [Fact]
    public void Every_real_record_shreds_on_its_own_batch()
    {
        var old = CpuRingRecord.Shred(new DateTime(2026, 11, 19, 13, 37, 58, DateTimeKind.Utc).AddTicks(9168690), 228271490, false,
            new (long, string?)[] { (Old2017Timestamp, Old2017) });
        var @new = CpuRingRecord.Shred(new DateTime(2026, 11, 19, 13, 37, 58, DateTimeKind.Utc).AddTicks(9787180), 228271552, false,
            new (long, string?)[] { (New2022Timestamp, New2022) });
        Assert.Equal(new DateTime(2026, 11, 19, 13, 37, 57, DateTimeKind.Utc), Assert.Single(old.Samples).SampleUtc);   // 1,556 ms before
        Assert.Equal(new DateTime(2026, 11, 19, 13, 37, 49, DateTimeKind.Utc), Assert.Single(@new.Samples).SampleUtc);  // 9,225 ms before
        Assert.Equal(9, @new.Samples[0].SqlPct);
    }

    private static CpuSample S(DateTime t, long ringMs = 0) => new(t, 1, 90, ringMs);

    /// <summary>C13/C14 (gate round 1, G1): inside one SQL Server run a record is recognised by its own ring timestamp. A
    /// read whose clock stepped 300 s forward re-sends the same records at shifted seconds: none is new; only a record
    /// above the mark is. A different run, or no run id, falls back to the 30 s rule.</summary>
    [Fact]
    public void C13_inside_one_run_the_mark_not_the_second_decides()
    {
        var t = new DateTime(2026, 11, 19, 12, 0, 0, DateTimeKind.Utc);
        var mark = new CpuRingMark("2026-11-19T00:00:00.000|1000", 5_000_000);
        var stepped = new[] { S(t.AddSeconds(300), 4_939_949), S(t.AddSeconds(360), 5_000_000), S(t.AddSeconds(420), 5_060_051) };
        Assert.Equal(new[] { 5_060_051L }, CpuRingRecord.SelectNew(stepped, t, mark, mark.RunId).Select(s => s.RingMs));
        Assert.Equal(3, CpuRingRecord.SelectNew(stepped, t, mark, "2026-11-19T06:00:00.000|9000").Count);   // C15: another run
        Assert.Equal(3, CpuRingRecord.SelectNew(stepped, t, mark, null).Count);                              // C16: no run id
        Assert.Equal(3, CpuRingRecord.SelectNew(stepped, t, null, mark.RunId).Count);                        // C17: no mark
    }

    /// <summary>C4: the same record in two reads computes a second up to 1 s apart; the 30 s rule keeps it once.</summary>
    [Fact]
    public void C4_the_same_record_read_twice_is_new_once()
    {
        var t = new DateTime(2026, 11, 19, 13, 37, 27, DateTimeKind.Utc);
        Assert.Single(CpuRingRecord.SelectNew(new[] { S(t) }, null));
        Assert.Empty(CpuRingRecord.SelectNew(new[] { S(t.AddSeconds(1)) }, t));
        Assert.Empty(CpuRingRecord.SelectNew(new[] { S(t.AddSeconds(-1)) }, t));
        Assert.Single(CpuRingRecord.SelectNew(new[] { S(t.AddSeconds(1)), S(t.AddSeconds(61)) }, t));
    }

    /// <summary>C7: SQL Server restarted (the ring emptied; ms_ticks continues): only records more than 30 s newer than the
    /// store's newest are new; an older one is never written (no duplicate, no negative time).</summary>
    [Fact]
    public void C7_after_a_restart_only_newer_records_are_new()
    {
        var newest = new DateTime(2026, 11, 19, 12, 0, 0, DateTimeKind.Utc);
        var ring = Enumerable.Range(0, 5).Select(i => S(newest.AddMinutes(-2 + i))).ToList();   // 11:58 .. 12:02
        var picked = CpuRingRecord.SelectNew(ring, newest);
        Assert.Equal(new[] { newest.AddMinutes(1), newest.AddMinutes(2) }, picked.Select(p => p.SampleUtc));
    }

    /// <summary>C10: the server clock stepped back by s seconds: records are skipped until the clock passes the stored
    /// newest, so at most s seconds are lost (stated, accepted).</summary>
    [Fact]
    public void C10_a_clock_step_back_loses_at_most_the_step()
    {
        var newest = new DateTime(2026, 11, 19, 12, 0, 0, DateTimeKind.Utc);
        var ring = Enumerable.Range(1, 6).Select(i => S(newest.AddMinutes(i - 3))).ToList();   // a 3-minute step back
        var picked = CpuRingRecord.SelectNew(ring, newest);
        Assert.All(picked, p => Assert.True(p.SampleUtc - newest > CpuRingRecord.NewAfter));
        Assert.Equal(3, picked.Count);
    }

    /// <summary>Two records 60 s apart in one read are both new (the rule compares with the last ACCEPTED one too).</summary>
    [Fact]
    public void Adjacent_minutes_in_one_read_are_all_new()
    {
        var t = new DateTime(2026, 11, 19, 12, 0, 0, DateTimeKind.Utc);
        var ring = new[] { S(t), S(t.AddSeconds(60)), S(t.AddSeconds(120)) };   // 60,051 ms apart, cut to the second
        Assert.Equal(3, CpuRingRecord.SelectNew(ring, null).Count);
    }
}
