/* In the name of God, the Merciful, the Compassionate */

// The window reader (WaitStatsHistoryService.GetWindowTotals -> WaitWindowSummer.Sum), lane live-wait-stats R3.
// C2: idle is decided from the wait TYPE at read time, never from the stored category (rows up to 14 days old were
// classified by an older list). C3: minutes = newest snapshot minus the snapshot just before the window's oldest; with
// none, the oldest snapshot's deltas are dropped and minutes = newest minus oldest. Fewer than 2 snapshots -> null.

using System;
using System.Collections.Generic;
using System.Linq;
using SQLTriage.Data.Services.WaitAnalysis;
using Xunit;

namespace SQLTriage.Tests;

public class WaitWindowReaderTests
{
    private static readonly DateTime T0 = new(2026, 10, 12, 8, 0, 0, DateTimeKind.Utc);

    private static List<WaitHistoryRow> ThreeSnapshots() => new()
    {
        new("s1", T0, "WRITELOG", "Io", 100, 10, 1),
        new("s2", T0.AddSeconds(30), "WRITELOG", "Io", 200, 20, 2),
        new("s3", T0.AddSeconds(60), "WRITELOG", "Io", 300, 30, 3),
        // C2: stored as Other by the older list; the classifier now calls it idle. Neither shown nor counted.
        new("s2", T0.AddSeconds(30), "PREEMPTIVE_XE_DISPATCHER", "Other", 5_000, 1, 0),
        new("s3", T0.AddSeconds(60), "PREEMPTIVE_XE_DISPATCHER", "Other", 5_000, 1, 0),
        // The other direction: a non-idle wait whose stored category says IdleBenign is still counted.
        new("s3", T0.AddSeconds(60), "LCK_M_X", "IdleBenign", 40, 4, 0),
    };

    [Fact]
    public void A_stored_category_never_decides_idle_the_wait_type_does()
    {
        var w = WaitWindowSummer.Sum(ThreeSnapshots(), T0.AddSeconds(-30))!;
        Assert.DoesNotContain(w.Waits, s => s.WaitType == "PREEMPTIVE_XE_DISPATCHER");
        Assert.Equal(40, w.Waits.Single(s => s.WaitType == "LCK_M_X").WaitMs);
        var r = WaitAnalyzer.Analyze(w.Waits, 2, w.Minutes, WaitSourceKind.Window);
        Assert.DoesNotContain(r.Waits, x => x.WaitType == "PREEMPTIVE_XE_DISPATCHER");
        Assert.Equal(640, r.Waits.Sum(x => (double)x.SecondsPerCorePerMinute * 1000 * 2 * w.Minutes), 6);
    }

    [Fact]
    public void Minutes_run_from_the_snapshot_before_the_window_when_one_exists()
    {
        var w = WaitWindowSummer.Sum(ThreeSnapshots(), T0.AddSeconds(-30))!;
        Assert.Equal(1.5, w.Minutes, 12);
        Assert.Equal(3, w.Snapshots);
        var log = w.Waits.Single(s => s.WaitType == "WRITELOG");
        Assert.Equal(600, log.WaitMs);
        Assert.Equal(60, log.Tasks);
        Assert.Equal(6, log.SignalMs);
    }

    [Fact]
    public void Without_an_earlier_snapshot_the_oldest_deltas_are_dropped()
    {
        var w = WaitWindowSummer.Sum(ThreeSnapshots(), null)!;
        Assert.Equal(1.0, w.Minutes, 12);
        Assert.Equal(500, w.Waits.Single(s => s.WaitType == "WRITELOG").WaitMs);
        Assert.Equal(T0, w.FromUtc);
        Assert.Equal(T0.AddSeconds(60), w.ToUtc);
    }

    [Fact]
    public void A_gap_before_the_window_does_not_stretch_the_minutes()
    {
        // Gate F1 (its probe, kept as the guard): the prior snapshot is a day old (the writer was stopped). The three
        // in-window snapshots carry about 1.5 minutes of 30 s deltas; before the fix the window claimed 1,441 minutes.
        // The day-old gap counts at most 2.5 intervals (75 s): 75 + 30 + 30 = 135 s.
        var w = WaitWindowSummer.Sum(ThreeSnapshots(), T0.AddDays(-1))!;
        Assert.Equal(135 / 60.0, w.Minutes, 6);
    }

    [Fact]
    public void A_gap_inside_the_window_counts_at_most_one_and_a_half_intervals()
    {
        // A restart mid-window: s1, s2 30 s apart, then s3 an hour later. s3's deltas cover one interval, not the hour.
        var rows = new List<WaitHistoryRow>
        {
            new("s1", T0, "WRITELOG", "Io", 100, 10, 1),
            new("s2", T0.AddSeconds(30), "WRITELOG", "Io", 200, 20, 2),
            new("s3", T0.AddHours(1), "WRITELOG", "Io", 300, 30, 3),
        };
        var w = WaitWindowSummer.Sum(rows, T0.AddSeconds(-30))!;
        Assert.Equal((30 + 30 + 75) / 60.0, w.Minutes, 6);
    }

    [Fact]
    public void Every_gap_long_still_counts_at_most_two_and_a_half_intervals_each()
    {
        // Re-gate R2: three snapshots an hour apart (each after a stop) claimed 120 minutes when the interval was
        // inferred from the gaps. The cap comes from the configured cadence, never from the gaps.
        var rows = new List<WaitHistoryRow>
        {
            new("s1", T0, "WRITELOG", "Io", 100, 10, 1),
            new("s2", T0.AddHours(1), "WRITELOG", "Io", 200, 20, 2),
            new("s3", T0.AddHours(2), "WRITELOG", "Io", 300, 30, 3),
        };
        // No prior snapshot: s1's deltas are dropped; s2 and s3 each count at most 75 s (2.5 x 30 s).
        var w = WaitWindowSummer.Sum(rows, null)!;
        Assert.Equal(150 / 60.0, w.Minutes, 6);
    }

    [Fact]
    public void A_slower_configured_cadence_counts_its_full_gaps()
    {
        // Re-gate R3: at a 60 s cadence two snapshots plus the prior cover 2.0 minutes, not 1.5.
        var rows = new List<WaitHistoryRow>
        {
            new("s1", T0, "WRITELOG", "Io", 100, 10, 1),
            new("s2", T0.AddSeconds(60), "WRITELOG", "Io", 200, 20, 2),
        };
        var w = WaitWindowSummer.Sum(rows, T0.AddSeconds(-60), intervalSeconds: 60)!;
        Assert.Equal(2.0, w.Minutes, 6);
    }

    [Fact]
    public void The_writer_asks_the_baseline_rule_before_storing_a_delta()
    {
        // TRIPWIRE, not a guarantee: a CHARACTER match over WaitStatsService.cs that the delta path calls
        // WaitWindowSummer.BaselineTooOld and returns before building deltas. A rename or a moved call defeats it.
        var src = System.IO.File.ReadAllText(System.IO.Path.Combine(RawPassedScan.RepoRoot().FullName, "Data", "Services", "WaitStatsService.cs"));
        var call = src.IndexOf("WaitWindowSummer.BaselineTooOld(previousAtUtc, readAtUtc, SnapshotIntervalSeconds)", StringComparison.Ordinal);
        var deltas = src.IndexOf("foreach (var (wt, cur) in current)", StringComparison.Ordinal);
        Assert.True(call > 0 && deltas > call, "WaitStatsService must ask BaselineTooOld before it builds deltas");
    }

    [Fact]
    public void The_writer_drops_a_delta_whose_baseline_is_older_than_two_and_a_half_intervals()
    {
        // Re-gate R1: Watch my servers off and on keeps the old baseline in memory; the next delta would carry the whole
        // gap while the summer counts 2.5 intervals. WaitStatsService asks this rule and stores no delta instead.
        Assert.False(WaitWindowSummer.BaselineTooOld(null, T0, 30));
        Assert.False(WaitWindowSummer.BaselineTooOld(T0.AddSeconds(-60), T0, 30));   // one overrun tick dropped: kept
        Assert.False(WaitWindowSummer.BaselineTooOld(T0.AddSeconds(-75), T0, 30));
        Assert.True(WaitWindowSummer.BaselineTooOld(T0.AddSeconds(-76), T0, 30));
        Assert.True(WaitWindowSummer.BaselineTooOld(T0.AddHours(-3), T0, 30));
    }

    // ── Compacted 5-minute rows (lane wait-history-five-minute-sums, D3/F4/F20) ──

    [Fact]
    public void A_compacted_row_counts_its_covered_seconds_once_per_snapshot_and_needs_no_prior()
    {
        // One bucket of two wait types (each row carries the bucket's covered seconds) and a live row 30 s after it.
        var rows = new List<WaitHistoryRow>
        {
            new("b5:1", T0, "WRITELOG", "Io", 1_000, 100, 10, 300),
            new("b5:1", T0, "LCK_M_X", "Lock", 500, 5, 0, 300),
            new("s9", T0.AddSeconds(30), "WRITELOG", "Io", 100, 10, 1),
        };
        var w = WaitWindowSummer.Sum(rows, null)!;
        Assert.Equal((300 + 30) / 60.0, w.Minutes, 9);       // 300 once (not 600), then the live row's gap to the bucket
        Assert.Equal(1_100, w.Waits.Single(s => s.WaitType == "WRITELOG").WaitMs);   // nothing dropped: no prior was needed
        Assert.True(w.HasCompacted);
        Assert.Equal(2, w.Snapshots);
    }

    [Fact]
    public void A_window_of_one_compacted_bucket_is_not_null()
    {
        // S20: one compacted bucket alone gives totals.
        var w = WaitWindowSummer.Sum(new List<WaitHistoryRow> { new("b5:1", T0, "WRITELOG", "Io", 1_000, 100, 10, 270) }, null);
        Assert.NotNull(w);
        Assert.Equal(4.5, w!.Minutes, 9);
        Assert.Equal(1_000, w.Waits.Single().WaitMs);
    }

    [Fact]
    public void Live_rows_only_say_nothing_was_compacted()
    {
        var w = WaitWindowSummer.Sum(ThreeSnapshots(), T0.AddSeconds(-30))!;
        Assert.False(w.HasCompacted);
    }

    [Fact]
    public void Fewer_than_two_snapshots_give_null_so_the_page_falls_back()
    {
        Assert.Null(WaitWindowSummer.Sum(new List<WaitHistoryRow>(), null));
        Assert.Null(WaitWindowSummer.Sum(ThreeSnapshots().Where(r => r.SnapshotId == "s3").ToList(), T0));
    }
}
