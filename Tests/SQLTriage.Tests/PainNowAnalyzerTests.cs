/* In the name of God, the Merciful, the Compassionate */

using System;
using System.Collections.Generic;
using System.Linq;
using FluentAssertions;
using SQLTriage.Data.Services;
using Xunit;

namespace SQLTriage.Tests;

/// <summary>
/// <see cref="PainNowAnalyzer"/> (lane live-pain-now, stage B, 2026-09-27), from pure fixtures. Declared
/// mutations, each RED then GREEN: m1 computes the wait rate from the cumulative value instead of the delta;
/// m2 skips the classifier's idle filter; m3 drops the minimum-I/O rule for file latency. Stage E (2026-09-28): e1
/// judges THREADPOOL by the current sample's waiter count alone; e3 titles the Workers item THREADPOOL whenever it
/// fired; e4 puts THREADPOOL back in the top-waits list. Lane blocking-tree-chain-count (2026-09-29, INV-4): m3 joins
/// the two THREADPOOL halves with another separator; m4 and m5 move the tempdb boundaries; m7 judges tempdb by the
/// current sample's count alone; m8 drops the usable-window bound on tempdb; m9 lists tempdb as Checked on the first
/// sample.
/// Fixture wait types avoid CXCONSUMER, XE_FILE_TARGET_TVF, XE_LIVE_TARGET_TVF and SLEEP_BPOOL_STEAL, whose
/// classification stage C of the same lane changes (R-M12).
/// </summary>
public sealed class PainNowAnalyzerTests
{
    private static readonly DateTime T0 = new(2026, 9, 27, 10, 0, 0, DateTimeKind.Utc);
    private static readonly DateTime Start = new(2026, 9, 26, 18, 54, 38);
    private const double Window = 15;

    /// <summary>A healthy server: every section answered, nothing hurting, HADR off.</summary>
    private static PainNowSnapshot Healthy(double atSeconds = 0, Action<Builder>? change = null)
    {
        var b = new Builder
        {
            Waits = new List<WaitStatRow>
            {
                new("SOS_SCHEDULER_YIELD", 1000, 50_000, 40_000),
                new("PAGEIOLATCH_SH", 500, 80_000, 1_000),
                new("WRITELOG", 800, 30_000, 500),
                new("XE_DISPATCHER_WAIT", 10, 9_000_000, 0),
            },
            Files = new List<FileIoRow>
            {
                new(5, 1, "Sales", "Sales_data", false, 10_000, 50_000, 5_000, 20_000),
                new(5, 2, "Sales", "Sales_log", true, 100, 100, 9_000, 9_000),
            },
            Workers = new WorkerRow(0, 8, 0),
            Tempdb = new TempdbRow(0),
            Logs = new List<LogSpaceRow> { new("Sales", 12, "NOTHING", true) },
            Hadr = false,
        };
        change?.Invoke(b);
        return b.Build(T0.AddSeconds(atSeconds));
    }

    private sealed class Builder
    {
        public List<WaitStatRow> Waits = new();
        public List<BlockedTaskRow> Blocked = new();
        public List<HeadSessionRow> Heads = new();
        public WorkerRow? Workers;
        public List<GrantWaiterRow> Grants = new();
        public List<FileIoRow> Files = new();
        public TempdbRow? Tempdb;
        public List<LogSpaceRow> Logs = new();
        public List<JobFailureRow> Jobs = new();
        public List<AgHealthRow> Ag = new();
        public bool? Hadr;
        public DateTime? StartTime = Start;
        public Dictionary<string, string> Unavailable = new(StringComparer.OrdinalIgnoreCase);

        /// <summary>Sets one wait type's cumulative wait; tasks and signal default to the row's current values
        /// (a lower task count would read as a counter reset, which is its own test).</summary>
        public void Wait(string type, long waitMs, long? signalMs = null, long? tasks = null)
        {
            var existing = Waits.FirstOrDefault(w => w.WaitType == type);
            Waits.RemoveAll(w => w.WaitType == type);
            Waits.Add(new WaitStatRow(type, tasks ?? existing?.Tasks ?? 1, waitMs, signalMs ?? existing?.SignalMs ?? 0));
        }

        public PainNowSnapshot Build(DateTime at) => new()
        {
            Server = @"MSI\NEW2022", SampledUtc = at, SqlServerStartTime = StartTime, HadrEnabled = Hadr,
            Unavailable = Unavailable, Waits = Waits, Blocked = Blocked, Heads = Heads, Workers = Workers,
            GrantWaiters = Grants, Files = Files, Tempdb = Tempdb, Logs = Logs, JobFailures = Jobs, AgUnhealthy = Ag,
        };
    }

    /// <summary>Two samples Window seconds apart; the second one takes the change.</summary>
    private static PainNowResult Pair(Action<Builder> second, Action<Builder>? first = null) =>
        PainNowAnalyzer.Analyze(Healthy(0, first), Healthy(Window, b => { first?.Invoke(b); second(b); }));

    private static long Base(string type) => Healthy().Waits.Single(w => w.WaitType == type).WaitMs;

    // ── states ────────────────────────────────────────────────────────────────────────

    [Fact]
    public void The_first_sample_warms_up_the_delta_signals_and_still_judges_the_point_in_time_ones()
    {
        var r = PainNowAnalyzer.Analyze(null, Healthy());
        r.WindowSeconds.Should().BeNull();
        // INV-4: tempdb needs a second sample too, so it warms up and is never listed as checked (critic C9).
        // P5 (lane bundle-sp-triage-and-alerts, Q4 A): workers and memory grants have no two-sample input yet either.
        r.WarmingUp.Should().BeEquivalentTo(new[] { PainSignal.Waits, PainSignal.Workers, PainSignal.MemoryGrants, PainSignal.Storage, PainSignal.Tempdb });
        r.Checked.Should().Contain(new[] { PainSignal.Blocking, PainSignal.Log, PainSignal.Jobs });
        r.Checked.Should().NotContain(PainSignal.Waits).And.NotContain(PainSignal.Tempdb)
            .And.NotContain(PainSignal.Workers).And.NotContain(PainSignal.MemoryGrants);
        r.Items.Should().BeEmpty();
        r.CannotSee.Should().BeNull();
    }

    [Fact]
    public void A_healthy_pair_is_empty_and_names_every_signal_it_checked_and_skips_AG_when_HADR_is_off()
    {
        var r = Pair(_ => { });
        r.Items.Should().BeEmpty();
        r.WindowSeconds.Should().Be(Window);
        r.Checked.Should().Equal(PainSignal.Blocking, PainSignal.Waits, PainSignal.Workers, PainSignal.MemoryGrants,
            PainSignal.Storage, PainSignal.Tempdb, PainSignal.Log, PainSignal.Jobs);
        r.NotVisible.Should().BeEmpty();
        r.WarmingUp.Should().BeEmpty();
    }

    // ── fix round 1 (2026-09-28): the window bound, the window label, the selection note ──────────────────

    /// <summary>
    /// INV-F1: a delta is judged over at most <see cref="PainNowAnalyzer.MaxDeltaWindowSeconds"/>. The gate PROVED a
    /// previous sample of any age was used (meta evidence/live-pain-now-2026-09-27/gate/live/stale-analyzer.log), and
    /// the demo showed "last 584 s". 300 s is judged; 301 s discards the previous sample, says so, and warms up.
    /// </summary>
    [Fact]
    public void A_window_of_300_s_is_judged_and_301_s_starts_a_fresh_window()
    {
        var judged = PainNowAnalyzer.Analyze(Healthy(0), Healthy(300));
        judged.WindowSeconds.Should().Be(300);
        judged.Checked.Should().Contain(new[] { PainSignal.Waits, PainSignal.Storage });
        judged.WarmingUp.Should().BeEmpty();

        var stale = PainNowAnalyzer.Analyze(Healthy(0), Healthy(301));
        stale.WindowSeconds.Should().BeNull();
        stale.WarmingUp.Should().BeEquivalentTo(new[] { PainSignal.Waits, PainSignal.Workers, PainSignal.MemoryGrants, PainSignal.Storage, PainSignal.Tempdb });
        stale.Checked.Should().NotContain(PainSignal.Waits).And.NotContain(PainSignal.Storage).And.NotContain(PainSignal.Tempdb);
        stale.Notices.Should().ContainSingle().Which.Should().StartWith("The previous sample was 301 s old; starting a fresh window");
    }

    /// <summary>
    /// INV-F1 widened (lane bundle-dashboard-refresh-default, ruling R-PN): the bound is a window of up to two scheduled
    /// ticks of the refresh in force, never under the 300 s floor. At the 300 s dashboard default consecutive samples sit
    /// about 300 s apart plus load jitter, so 320 s must still be judged; 601 s (more than two ticks) starts fresh.
    /// </summary>
    [Fact]
    public void At_a_300_s_refresh_a_320_s_window_is_judged_and_601_s_starts_fresh()
    {
        PainNowAnalyzer.WindowBoundFor(300).Should().Be(600);
        PainNowAnalyzer.WindowBoundFor(15).Should().Be(PainNowAnalyzer.MaxDeltaWindowSeconds, "the floor holds for a fast refresh");
        PainNowAnalyzer.WindowBoundFor(900).Should().Be(1800);

        var bound = PainNowAnalyzer.WindowBoundFor(300);
        var judged = PainNowAnalyzer.Analyze(Healthy(0), Healthy(320), bound);
        judged.WindowSeconds.Should().Be(320);
        judged.Checked.Should().Contain(new[] { PainSignal.Waits, PainSignal.Storage });
        judged.WarmingUp.Should().BeEmpty();
        judged.Notices.Should().NotContain(n => n.StartsWith("The previous sample", System.StringComparison.Ordinal));

        var stale = PainNowAnalyzer.Analyze(Healthy(0), Healthy(601), bound);
        stale.WindowSeconds.Should().BeNull();
        stale.WarmingUp.Should().BeEquivalentTo(new[] { PainSignal.Waits, PainSignal.Workers, PainSignal.MemoryGrants, PainSignal.Storage, PainSignal.Tempdb });
        stale.Notices.Should().ContainSingle().Which.Should().StartWith("The previous sample was 601 s old; starting a fresh window");
    }

    /// <summary>
    /// Fix round 2 G3 (gate2 LOW-3): after a stale window the subtitle said "first sample on ..." (PROVED, meta
    /// evidence/live-pain-now-2026-09-27/gate2/live/f1live-NEW2022.log row A2). "first sample" is said only when there
    /// was no previous sample; a stale window, a restart or a counter reset is a "fresh window".
    /// </summary>
    [Fact]
    public void The_window_phrase_says_first_sample_only_for_a_real_first_sample()
    {
        var first = PainNowAnalyzer.Analyze(null, Healthy(0));
        first.FirstSample.Should().BeTrue();
        PainNowAnalyzer.WindowPhrase(first).Should().Be(@"first sample on MSI\NEW2022; rates from the next refresh");

        var stale = PainNowAnalyzer.Analyze(Healthy(0), Healthy(301));
        stale.FirstSample.Should().BeFalse();
        PainNowAnalyzer.WindowPhrase(stale).Should().Be(@"fresh window on MSI\NEW2022; rates from the next refresh");

        var restarted = PainNowAnalyzer.Analyze(Healthy(0), Healthy(15, b => b.StartTime = Start.AddHours(1)));
        PainNowAnalyzer.WindowPhrase(restarted).Should().StartWith("fresh window on ");

        // A wait-counter reset still judged storage over the window, so the window is claimed; never "first sample".
        var reset = Pair(b => b.Wait("PAGEIOLATCH_SH", 10));
        reset.FirstSample.Should().BeFalse();
        PainNowAnalyzer.WindowPhrase(reset).Should().NotContain("first sample");

        PainNowAnalyzer.WindowPhrase(Pair(_ => { })).Should().Be(@"last 15 s on MSI\NEW2022");
    }

    /// <summary>
    /// INV-F1/F3: no window is claimed when no delta signal was judged. A login that cannot read wait stats or file
    /// stats (sqlt_plain, error 300) must not see "last 7 s on ..." beside "Cannot see this server's live state".
    /// </summary>
    [Fact]
    public void No_window_is_claimed_when_no_delta_signal_answered()
    {
        void Blind(Builder b)
        {
            b.Unavailable[PainNowSampler.Sections.Waits] = "error 300: VIEW SERVER STATE permission was denied";
            b.Unavailable[PainNowSampler.Sections.Storage] = "error 300: VIEW SERVER STATE permission was denied";
        }
        var r = PainNowAnalyzer.Analyze(Healthy(0, Blind), Healthy(7, Blind));
        r.WindowSeconds.Should().BeNull();
        r.Checked.Should().NotContain(PainSignal.Waits).And.NotContain(PainSignal.Storage);
        r.WarmingUp.Should().BeEmpty();
    }

    /// <summary>
    /// INV-F3: the subtitle says which instance it shows whenever the dashboard's Instance selector names another,
    /// and says so for "ALL". Nothing extra when they agree (any case) or nothing is selected.
    /// </summary>
    [Fact]
    public void The_subtitle_says_which_instance_it_shows_when_the_selector_names_another()
    {
        PainNowAnalyzer.SelectionNote(null, @".\AG2").Should().BeNull();
        PainNowAnalyzer.SelectionNote("", @".\AG2").Should().BeNull();
        PainNowAnalyzer.SelectionNote(@".\ag2", @".\AG2").Should().BeNull();
        PainNowAnalyzer.SelectionNote("ALL", @".\AG2").Should().Be(@"(all instances selected; showing .\AG2)");
        PainNowAnalyzer.SelectionNote(@"MSI\NEW2022", @".\AG2").Should().Be(@"(the Instance selector shows MSI\NEW2022; showing .\AG2)");
    }

    [Fact]
    public void One_failed_section_does_not_blank_the_others()
    {
        var r = Pair(b =>
        {
            b.Unavailable["waits"] = "error 300: VIEW SERVER STATE permission was denied";
            b.Blocked.Add(new BlockedTaskRow(70, 60, 45_000, "LCK_M_X"));
        });

        r.NotVisible.Should().ContainSingle().Which.Should().Be(new PainSignalGap(PainSignal.Waits, "error 300: VIEW SERVER STATE permission was denied"));
        r.Checked.Should().NotContain(PainSignal.Waits).And.Contain(PainSignal.Blocking);
        r.Items.Should().ContainSingle(i => i.Signal == PainSignal.Blocking);
        r.CannotSee.Should().BeNull();
    }

    [Fact]
    public void When_no_signal_answers_the_result_says_it_cannot_see_the_server()
    {
        var cur = Healthy(0, b =>
        {
            foreach (var s in new[] { "waits", "blocking", "workers", "grants", "storage", "tempdb", "log", "jobs", "ag", "startup" })
                b.Unavailable[s] = "error 300: VIEW SERVER STATE permission was denied";
            b.Hadr = null;
        });
        var r = PainNowAnalyzer.Analyze(null, cur);
        r.CannotSee.Should().Be("error 300: VIEW SERVER STATE permission was denied");
        r.Checked.Should().BeEmpty();
        r.Items.Should().BeEmpty();
    }

    // ── waits (INV-P1, INV-P2) ───────────────────────────────────────────────────────

    [Theory]
    [InlineData(1_515, null)]                    // 101 ms/s: the AG2 PREEMPTIVE_OS_DEVICEOPS reading (INV-R2)
    [InlineData(7_499, null)]                    // 499.9 ms/s
    [InlineData(7_500, PainSeverity.Warning)]    // 500 ms/s: half a session waiting continuously (fix round 2 C2)
    [InlineData(29_985, PainSeverity.Warning)]   // 1,999 ms/s
    [InlineData(30_000, PainSeverity.Critical)]  // 2,000 ms/s
    public void Wait_rate_thresholds_hold_at_the_boundaries(long deltaMs, PainSeverity? expected)
    {
        var r = Pair(b => b.Wait("PAGEIOLATCH_SH", Base("PAGEIOLATCH_SH") + deltaMs));
        var item = r.Items.SingleOrDefault(i => i.Signal == PainSignal.Waits);
        if (expected == null) item.Should().BeNull();
        else
        {
            item!.Severity.Should().Be(expected.Value);
            item.WindowSeconds.Should().Be(Window);
            item.DrillHref.Should().Be("/dashboard/livewaits");
            item.Where.Should().Be("I/O");
        }
    }

    [Fact]
    public void The_wait_rate_is_the_delta_between_samples_not_the_cumulative_total()
    {
        // 50,000 ms accumulated since startup; 150 ms more in this window = 10 ms/s: nothing hurts.
        var r = Pair(b => b.Wait("SOS_SCHEDULER_YIELD", Base("SOS_SCHEDULER_YIELD") + 150, 40_100));
        r.Items.Should().BeEmpty();
        r.Checked.Should().Contain(PainSignal.Waits);
    }

    [Fact]
    public void Idle_waits_are_filtered_by_the_one_classifier()
    {
        WaitCategoryClassifier.IsIdleBenign("XE_DISPATCHER_WAIT").Should().BeTrue("the fixture relies on the classifier calling it idle");
        var r = Pair(b => b.Wait("XE_DISPATCHER_WAIT", Base("XE_DISPATCHER_WAIT") + 75_000)); // 5,000 ms/s of idle
        r.Items.Should().BeEmpty();
    }

    [Fact]
    public void PVS_PREALLOCATE_at_the_measured_rate_raises_nothing_and_PVS_CLEANUP_LOCK_does()
    {
        // Stage D (2026-09-28, R-D1): 9,195 ms over the 15 s window = 613 ms/s, the rate the idle default instance
        // showed. Healthy() has no PVS_ row, so both samples carry one (a type missing from the first sample has no
        // delta, which would pass without the fix).
        var idle = Pair(b => b.Wait("PVS_PREALLOCATE", 1_000_000 + 9_195), first: b => b.Wait("PVS_PREALLOCATE", 1_000_000));
        idle.Items.Should().BeEmpty();
        idle.Checked.Should().Contain(PainSignal.Waits);

        // Control: the same delta on a real PVS wait crosses WaitWarningMsPerSec (500) and is one Warning.
        var real = Pair(b => b.Wait("PVS_CLEANUP_LOCK", 1_000_000 + 9_195), first: b => b.Wait("PVS_CLEANUP_LOCK", 1_000_000));
        var item = real.Items.Should().ContainSingle().Subject;
        item.Signal.Should().Be(PainSignal.Waits);
        item.Severity.Should().Be(PainSeverity.Warning);
    }

    [Fact]
    public void At_most_three_waits_show_highest_first()
    {
        var r = Pair(b =>
        {
            b.Wait("PAGEIOLATCH_SH", Base("PAGEIOLATCH_SH") + 15_000);        // 1,000 ms/s
            b.Wait("WRITELOG", Base("WRITELOG") + 30_000);                    // 2,000 ms/s
            b.Wait("SOS_SCHEDULER_YIELD", Base("SOS_SCHEDULER_YIELD") + 22_500, 40_000); // 1,500 ms/s
            b.Wait("LCK_M_S", 39_000);                                        // 2,500 ms/s
        }, first: b => b.Wait("LCK_M_S", 1_500));
        r.Items.Where(i => i.Signal == PainSignal.Waits).Select(i => i.Title)
            .Should().Equal("LCK_M_S waits", "WRITELOG waits", "SOS_SCHEDULER_YIELD waits");
    }

    [Fact]
    public void A_wait_type_missing_from_the_previous_sample_contributes_no_delta()
    {
        var r = Pair(b => b.Wait("LCK_M_X", 5_000_000));
        r.Items.Should().BeEmpty();
    }

    [Fact]
    public void A_counter_that_went_down_is_a_reset_never_a_negative_rate()
    {
        var r = Pair(b => b.Wait("PAGEIOLATCH_SH", 10));
        r.Items.Should().BeEmpty();
        r.WarmingUp.Should().Contain(PainSignal.Waits);
        r.Notices.Should().ContainSingle(n => n.Contains("went down"));
    }

    [Fact]
    public void A_restart_is_detected_by_start_time_and_warms_up_the_delta_signals_and_tempdb()
    {
        var r = Pair(b => { b.StartTime = Start.AddHours(20); b.Wait("PAGEIOLATCH_SH", Base("PAGEIOLATCH_SH") + 90_000); });
        r.Items.Should().BeEmpty();
        r.WarmingUp.Should().BeEquivalentTo(new[] { PainSignal.Waits, PainSignal.Workers, PainSignal.MemoryGrants, PainSignal.Storage, PainSignal.Tempdb });
        r.Notices.Should().ContainSingle(n => n.Contains("restarted"));
    }

    [Fact]
    public void A_section_unavailable_in_the_previous_sample_is_warming_up()
    {
        var r = PainNowAnalyzer.Analyze(
            Healthy(0, b => b.Unavailable["waits"] = "error 300: denied"),
            Healthy(Window, b => b.Wait("PAGEIOLATCH_SH", 5_000_000)));
        r.WarmingUp.Should().Contain(PainSignal.Waits);
        r.Items.Should().BeEmpty();
    }

    // ── blocking ─────────────────────────────────────────────────────────────────────

    [Theory]
    [InlineData(29_999, PainSeverity.Info)]
    [InlineData(30_000, PainSeverity.Warning)]
    [InlineData(299_999, PainSeverity.Warning)]
    [InlineData(300_000, PainSeverity.Critical)]
    public void Blocking_severity_follows_the_longest_blocked_wait(long waitMs, PainSeverity expected)
    {
        var r = Pair(b => b.Blocked.Add(new BlockedTaskRow(70, 60, waitMs, "LCK_M_X")));
        r.Items.Single().Severity.Should().Be(expected);
    }

    [Fact]
    public void One_item_per_head_blocker_counting_the_whole_chain_and_its_longest_wait()
    {
        var r = Pair(b =>
        {
            b.Blocked.Add(new BlockedTaskRow(60, 50, 40_000, "LCK_M_X"));
            b.Blocked.Add(new BlockedTaskRow(70, 60, 90_000, "LCK_M_S"));
            b.Blocked.Add(new BlockedTaskRow(71, 60, 1_000, "LCK_M_S"));
            b.Blocked.Add(new BlockedTaskRow(90, 80, 5_000, "LCK_M_U"));
        });
        var blocking = r.Items.Where(i => i.Signal == PainSignal.Blocking).ToList();
        // 50 -> 60 -> {70, 71}: three sessions in the chain, one of them directly (fix round 2 C3, BlockingChainCount).
        blocking.Select(i => i.Title).Should().Equal("SPID 50 blocks 3 sessions (1 directly)", "SPID 80 blocks 1 session");
        blocking[0].Value.Should().Be("3 blocked, longest 90 s");
        blocking[0].Impact.Should().Be(3);
        blocking[0].DrillHref.Should().Be("/sessions");
    }

    [Fact]
    public void An_idle_head_in_an_open_transaction_says_so_and_shows_its_last_batch_truncated()
    {
        var batch = "BEGIN TRAN; UPDATE dbo.Orders SET x = 1; " + new string('x', 400);
        var r = Pair(b =>
        {
            b.Blocked.Add(new BlockedTaskRow(68, 67, 2_592, "LCK_M_X"));
            b.Heads.Add(new HeadSessionRow(67, "sleeping", 1, false, "app", "web01", "App", "Sales", 42, batch));
        });
        var item = r.Items.Single();
        item.Title.Should().Be("SPID 67 is idle in an open transaction and blocks 1 session");
        item.Severity.Should().Be(PainSeverity.Info);
        item.Where.Should().Be("app@web01, Sales");
        item.Detail.Should().StartWith("idle for 42 s | Last batch: BEGIN TRAN; UPDATE dbo.Orders");
        item.Detail!.Length.Should().Be("idle for 42 s | Last batch: ".Length + PainNowAnalyzer.InputBufferChars);
    }

    // ── workers, grants, tempdb ──────────────────────────────────────────────────────

    // THREADPOOL by accrued wait time or waiters in BOTH samples (stage E, INV-E1; replaces fix round 2 C1's longest-wait
    // rule). Columns: waiters in the previous sample, waiters now, runnable now (8 schedulers), THREADPOOL ms/s accrued.
    // The old current-sample-only rows map as noted (old = waiters now, runnable, longest ms).
    [Theory]
    [InlineData(0, 0, 7, 0, null)]                        // 0.875 runnable per scheduler
    [InlineData(0, 0, 8, 0, PainSeverity.Warning)]        // 1.0
    [InlineData(0, 0, 31, 0, PainSeverity.Warning)]       // 3.875
    [InlineData(0, 0, 32, 0, PainSeverity.Critical)]      // 4.0
    [InlineData(0, 1, 0, 0, null)]                        // old (1,0,3,null): one waiter in one sample, the idle AG2 case
    [InlineData(1, 0, 0, 0, null)]                        // old (1,0,999,null): a waiter only in the previous sample
    [InlineData(1, 1, 0, 0, PainSeverity.Warning)]        // old (1,0,1_000,Warning): ThreadpoolWarningWaiters in both samples
    [InlineData(4, 4, 0, 0, PainSeverity.Warning)]        // old (4,0,4_999,Warning): below ThreadpoolCriticalWaiters in both
    [InlineData(0, 0, 0, 1_000, PainSeverity.Critical)]   // old (1,0,5_000,Critical): ThreadpoolCriticalMsPerSec accrued
    [InlineData(0, 4, 0, 99, null)]                       // old (4,0,999,null): four waiters now, 99 ms/s accrued: not shown
    [InlineData(0, 5, 0, 0, null)]                        // old (5,0,0,Critical): the B1 shape, one sample only: no item
    [InlineData(5, 5, 0, 0, PainSeverity.Critical)]       // ThreadpoolCriticalWaiters in both samples
    [InlineData(1, 5, 0, 0, PainSeverity.Warning)]        // persistent is the smaller count
    [InlineData(5, 4, 0, 0, PainSeverity.Warning)]
    [InlineData(0, 0, 0, 99, null)]                       // accrued boundaries
    [InlineData(0, 0, 0, 100, PainSeverity.Warning)]      // ThreadpoolWarningMsPerSec
    [InlineData(0, 0, 0, 999, PainSeverity.Warning)]
    [InlineData(0, 1, 8, 0, PainSeverity.Warning)]        // old (1,8,3,Warning): a one-sample waiter leaves the CPU queue's judgement alone
    [InlineData(2, 3, 0, 250, PainSeverity.Warning)]      // (a) and (b) together: "250 ms/s accrued over 15 s; 2 waiting in both samples"
    [InlineData(5, 6, 0, 1_000, PainSeverity.Critical)]   // (a) and (b) together: "1,000 ms/s accrued over 15 s; 5 waiting in both samples"
    public void Worker_pressure_thresholds(int threadpoolBefore, int threadpoolNow, long runnable, int accruedMsPerSec, PainSeverity? expected)
    {
        var r = Pair(
            b => { b.Workers = new WorkerRow(threadpoolNow, 8, runnable); b.Wait("THREADPOOL", 1_000 + accruedMsPerSec * (long)Window); },
            first: b => { b.Workers = new WorkerRow(threadpoolBefore, 8, runnable); b.Wait("THREADPOOL", 1_000); });
        var item = r.Items.SingleOrDefault(i => i.Signal == PainSignal.Workers);
        if (expected == null) item.Should().BeNull(); else item!.Severity.Should().Be(expected.Value);
        if (expected == null || runnable != 0) return;

        var persistent = Math.Min(threadpoolBefore, threadpoolNow);
        item!.Title.Should().Be("Tasks are waiting for a worker thread (THREADPOOL)");
        item.Value.Should().NotContain("longest");
        var accruedText = $"{accruedMsPerSec.ToString("N0", System.Globalization.CultureInfo.InvariantCulture)} ms/s accrued over 15 s";
        var persistentText = $"{persistent} waiting in both samples";
        var accruedFired = accruedMsPerSec >= PainNowAnalyzer.ThreadpoolWarningMsPerSec;
        var persistentFired = persistent >= PainNowAnalyzer.ThreadpoolWarningWaiters;
        if (accruedFired)
        {
            item.Value.Should().Contain(accruedText);
            item.WindowSeconds.Should().Be(Window);
            item.Impact.Should().Be(accruedMsPerSec / 1000.0);
        }
        else item.Impact.Should().Be(persistent);
        if (persistentFired)
            item.Value.Should().Contain(persistentText);
        // Critic C13 (lane blocking-tree-chain-count): when both halves fire, the WHOLE value is pinned, join included.
        if (accruedFired && persistentFired)
            item.Value.Should().Be(accruedText + "; " + persistentText);
    }

    /// <summary>The joined value as literal text (critic C13): the rows above build it from parts; this states it.</summary>
    [Fact]
    public void When_accrued_and_persistent_THREADPOOL_both_fire_the_value_names_both_in_that_order()
    {
        var r = Pair(
            b => { b.Workers = new WorkerRow(3, 8, 0); b.Wait("THREADPOOL", 1_000 + 250 * (long)Window); },
            first: b => { b.Workers = new WorkerRow(2, 8, 0); b.Wait("THREADPOOL", 1_000); });
        r.Items.Single(i => i.Signal == PainSignal.Workers).Value.Should().Be("250 ms/s accrued over 15 s; 2 waiting in both samples");
    }

    /// <summary>
    /// Gate D B1 (meta evidence/live-pain-now-2026-09-27/gateD/live/idle-DEFAULT.log): an idle default instance, 22
    /// schedulers, 0 THREADPOOL waiters in the previous sample and 17 in the current one, and THREADPOOL accrued at
    /// most 9 ms/s over the window (R-E6: 150 ms total since startup). The shipped rule raised Critical; INV-E1 raises nothing.
    /// </summary>
    [Theory]
    [InlineData(0)]
    [InlineData(9)]
    public void The_B1_replay_17_waiters_in_one_sample_and_nothing_accrued_raises_nothing(int accruedMsPerSec)
    {
        var r = Pair(
            b => { b.Workers = new WorkerRow(17, 22, 0); b.Wait("THREADPOOL", 150 + accruedMsPerSec * (long)Window, tasks: 115); },
            first: b => { b.Workers = new WorkerRow(0, 22, 0); b.Wait("THREADPOOL", 150, tasks: 115); });
        r.Checked.Should().Contain(new[] { PainSignal.Workers, PainSignal.Waits });
        r.Items.Should().BeEmpty();
    }

    [Fact]
    public void The_first_sample_judges_neither_THREADPOOL_nor_the_CPU_queue()
    {
        PainNowAnalyzer.Analyze(null, Healthy(0, b => { b.Workers = new WorkerRow(17, 8, 0); b.Wait("THREADPOOL", 9_000_000); }))
            .Items.Should().BeEmpty();

        // Was (before lane bundle-sp-triage-and-alerts): Critical "CPU queue" from 32 runnable on 8 schedulers in ONE sample.
        var r = PainNowAnalyzer.Analyze(null, Healthy(0, b => b.Workers = new WorkerRow(17, 8, 32)));
        r.Items.Should().BeEmpty();
        r.WarmingUp.Should().Contain(PainSignal.Workers);
        r.Checked.Should().NotContain(PainSignal.Workers);
    }

    /// <summary>R-E1: "both samples" is bounded like every delta. A stale window, a restart or a previous sample without
    /// the workers section is no evidence of persistence; a Waits gap leaves (b) alone to judge.</summary>
    [Theory]
    [InlineData("stale", null)]
    [InlineData("restart", null)]
    [InlineData("previous-workers-gap", null)]
    [InlineData("waits-gap", PainSeverity.Critical)]
    [InlineData("usable", PainSeverity.Critical)]
    public void Waiters_in_both_samples_count_only_inside_a_usable_window(string shape, PainSeverity? expected)
    {
        var at = shape == "stale" ? PainNowAnalyzer.MaxDeltaWindowSeconds + 1 : Window;
        var previous = Healthy(0, b =>
        {
            b.Workers = new WorkerRow(5, 8, 0);
            if (shape == "previous-workers-gap") { b.Workers = null; b.Unavailable[PainNowSampler.Sections.Workers] = "denied"; }
        });
        var current = Healthy(at, b =>
        {
            b.Workers = new WorkerRow(5, 8, 0);
            if (shape == "restart") b.StartTime = Start.AddHours(1);
            if (shape == "waits-gap") b.Unavailable[PainNowSampler.Sections.Waits] = "denied";
        });
        var item = PainNowAnalyzer.Analyze(previous, current).Items.SingleOrDefault(i => i.Signal == PainSignal.Workers);
        if (expected == null) { item.Should().BeNull(); return; }
        item!.Severity.Should().Be(expected.Value);
        item.Value.Should().Be("5 waiting in both samples");
    }

    [Theory]
    [InlineData(1, 8, PainSeverity.Warning, "Tasks are waiting for a worker thread (THREADPOOL); CPU queue: tasks are waiting for a scheduler")]
    [InlineData(1, 32, PainSeverity.Critical, "CPU queue: tasks are waiting for a scheduler")]
    [InlineData(5, 8, PainSeverity.Critical, "Tasks are waiting for a worker thread (THREADPOOL)")]
    public void The_Workers_title_names_the_condition_that_set_the_severity(int waitersInBoth, long runnable, PainSeverity severity, string title)
    {
        var r = Pair(b => b.Workers = new WorkerRow(waitersInBoth, 8, runnable), first: b => b.Workers = new WorkerRow(waitersInBoth, 8, runnable));
        var item = r.Items.Single(i => i.Signal == PainSignal.Workers);
        item.Severity.Should().Be(severity);
        item.Title.Should().Be(title);
        item.Value.Should().Contain($"{waitersInBoth} waiting in both samples").And.Contain(" runnable per scheduler");
        item.Impact.Should().Be(Math.Max(waitersInBoth, runnable / 8.0));
    }

    [Fact]
    public void THREADPOOL_is_reported_only_by_the_Workers_item()
    {
        // 2,500 ms/s of THREADPOOL would be a Critical top wait; the Workers item reports it, the waits list does not,
        // and the next wait still gets its place in the list.
        var r = Pair(
            b => { b.Wait("THREADPOOL", 1_000 + 2_500 * (long)Window); b.Wait("WRITELOG", Base("WRITELOG") + 600 * (long)Window); },
            first: b => b.Wait("THREADPOOL", 1_000));
        r.Items.Should().NotContain(i => i.Signal == PainSignal.Waits && i.Title.Contains("THREADPOOL"));
        r.Items.Should().ContainSingle(i => i.Signal == PainSignal.Waits).Which.Title.Should().Be("WRITELOG waits");
        var workers = r.Items.Single(i => i.Signal == PainSignal.Workers);
        workers.Severity.Should().Be(PainSeverity.Critical);
        workers.Value.Should().Be("2,500 ms/s accrued over 15 s");
    }

    [Fact]
    public void Signal_wait_share_counts_only_when_non_idle_waiting_is_at_least_a_second_per_second()
    {
        // 30% signal share at 500 ms/s non-idle: too little waiting to mean anything.
        Pair(b => b.Wait("SOS_SCHEDULER_YIELD", Base("SOS_SCHEDULER_YIELD") + 7_500, 40_000 + 2_250))
            .Items.Should().NotContain(i => i.Signal == PainSignal.Workers);

        // 30% at 1,000 ms/s: a Warning, over the measured window.
        var r = Pair(b => b.Wait("SOS_SCHEDULER_YIELD", Base("SOS_SCHEDULER_YIELD") + 15_000, 40_000 + 4_500));
        var item = r.Items.Single(i => i.Signal == PainSignal.Workers);
        item.Severity.Should().Be(PainSeverity.Warning);
        item.WindowSeconds.Should().Be(Window);
    }

    // ── memory grants and the CPU queue: rows P1-P14 (lane bundle-sp-triage-and-alerts, member painnow-one-instant-signals;
    //    brief section 4 with rulings C1-12, C1-13, C2-10 and C2-16; orchestrator rulings Q1-Q4 and R-C1). Each row is RED
    //    on dev 7856dced, where one sample's grant waiters and one sample's runnable queue were judged. ──────────────

    private const string GrantTitle = "Queries are waiting for a memory grant (RESOURCE_SEMAPHORE)";

    private static List<GrantWaiterRow> Waiters(int n) =>
        Enumerable.Range(0, n).Select(i => new GrantWaiterRow(100 + i, 1_000, 1024)).ToList();

    private static void Semaphore(Builder b, int accruedMsPerSec) => b.Wait("RESOURCE_SEMAPHORE", 1_000 + accruedMsPerSec * (long)Window);

    [Fact]
    public void P1_a_grant_waiter_burst_in_one_sample_with_nothing_accrued_raises_nothing()
    {
        var r = Pair(b => { b.Grants = Waiters(3); Semaphore(b, 0); }, first: b => Semaphore(b, 0));
        r.Items.Should().NotContain(i => i.Signal == PainSignal.MemoryGrants);
        r.Checked.Should().Contain(PainSignal.MemoryGrants);
    }

    [Fact]
    public void P2_two_grant_waiters_in_both_samples_is_a_warning_that_says_so()
    {
        var item = Pair(_ => { }, first: b => b.Grants = Waiters(2)).Items.Single(i => i.Signal == PainSignal.MemoryGrants);
        item.Severity.Should().Be(PainSeverity.Warning);
        item.Title.Should().Be(GrantTitle);
        item.Value.Should().Be("2 waiting in both samples");
        item.Impact.Should().Be(2);
        item.WindowSeconds.Should().BeNull();
    }

    [Fact]
    public void P3_resource_semaphore_accrued_150_ms_per_s_with_no_waiter_at_either_tick_is_a_warning()
    {
        var item = Pair(b => Semaphore(b, 150), first: b => Semaphore(b, 0)).Items.Single(i => i.Signal == PainSignal.MemoryGrants);
        item.Severity.Should().Be(PainSeverity.Warning);
        item.Title.Should().Be(GrantTitle);
        item.Value.Should().Be("150 ms/s accrued over 15 s");
        item.WindowSeconds.Should().Be(Window);
        item.Impact.Should().Be(0.15);
    }

    [Fact]
    public void P4_resource_semaphore_accrued_1200_ms_per_s_is_critical()
    {
        var item = Pair(b => Semaphore(b, 1_200), first: b => Semaphore(b, 0)).Items.Single(i => i.Signal == PainSignal.MemoryGrants);
        item.Severity.Should().Be(PainSeverity.Critical);
        item.Value.Should().Be("1,200 ms/s accrued over 15 s");
    }

    [Fact]
    public void P5_the_first_sample_warms_up_memory_grants_and_workers()
    {
        var r = PainNowAnalyzer.Analyze(null, Healthy(0, b => { b.Grants = Waiters(5); b.Workers = new WorkerRow(0, 8, 32); }));
        r.WarmingUp.Should().Contain(new[] { PainSignal.MemoryGrants, PainSignal.Workers });
        r.Checked.Should().NotContain(PainSignal.MemoryGrants).And.NotContain(PainSignal.Workers);
        r.Items.Should().BeEmpty();
    }

    [Fact]
    public void P6_a_runnable_queue_in_the_second_sample_only_raises_nothing()
    {
        var r = Pair(b => b.Workers = new WorkerRow(0, 8, 32));
        r.Items.Should().NotContain(i => i.Signal == PainSignal.Workers);
        r.Checked.Should().Contain(PainSignal.Workers);
    }

    [Fact]
    public void P7_a_runnable_queue_of_4_per_scheduler_in_both_samples_is_critical()
    {
        var item = Pair(_ => { }, first: b => b.Workers = new WorkerRow(0, 8, 32)).Items.Single(i => i.Signal == PainSignal.Workers);
        item.Severity.Should().Be(PainSeverity.Critical);
        item.Title.Should().Be("CPU queue: tasks are waiting for a scheduler");
        item.Value.Should().Be("4.0 runnable per scheduler in both samples");
        item.Impact.Should().Be(4);
    }

    [Fact]
    public void P8_each_sample_is_averaged_over_its_own_schedulers_and_the_smaller_average_is_judged()
    {
        // 16 runnable on 8 schedulers (2.0), then 16 on 4 (4.0, an affinity change): the smaller, 2.0, is a Warning.
        var item = Pair(b => b.Workers = new WorkerRow(0, 4, 16), first: b => b.Workers = new WorkerRow(0, 8, 16))
            .Items.Single(i => i.Signal == PainSignal.Workers);
        item.Severity.Should().Be(PainSeverity.Warning);
        item.Value.Should().Be("2.0 runnable per scheduler in both samples");
    }

    [Fact]
    public void P9_resource_semaphore_is_judged_by_the_memory_grants_item_only_never_as_a_top_wait()
    {
        var r = Pair(b => Semaphore(b, 600), first: b => Semaphore(b, 0));
        r.Items.Should().NotContain(i => i.Signal == PainSignal.Waits && i.Title.Contains("RESOURCE_SEMAPHORE"));
        r.Items.Single(i => i.Signal == PainSignal.MemoryGrants).Value.Should().Be("600 ms/s accrued over 15 s");
    }

    [Fact]
    public void P10_the_requested_memory_line_is_shown_only_when_the_current_sample_has_waiters()
    {
        Pair(b => Semaphore(b, 150), first: b => Semaphore(b, 0)).Items.Single(i => i.Signal == PainSignal.MemoryGrants)
            .Where.Should().BeEmpty();
        Pair(_ => { }, first: b => b.Grants = Waiters(2)).Items.Single(i => i.Signal == PainSignal.MemoryGrants)
            .Where.Should().Be("2,048 KB requested");
    }

    [Fact]
    public void P11_after_a_wait_counter_reset_grant_waiters_in_both_samples_are_still_judged()
    {
        var r = Pair(b => { b.Grants = Waiters(2); b.Wait("PAGEIOLATCH_SH", 10); }, first: b => b.Grants = Waiters(3));
        var item = r.Items.Single(i => i.Signal == PainSignal.MemoryGrants);
        item.Severity.Should().Be(PainSeverity.Warning);
        item.Value.Should().Be("2 waiting in both samples");
        r.Checked.Should().Contain(PainSignal.MemoryGrants);
        r.WarmingUp.Should().Contain(PainSignal.Waits);
    }

    [Fact]
    public void P12_with_no_previous_grants_section_the_accrued_half_still_judges()
    {
        var r = PainNowAnalyzer.Analyze(
            Healthy(0, b => { b.Unavailable[PainNowSampler.Sections.Grants] = "denied"; Semaphore(b, 0); }),
            Healthy(Window, b => Semaphore(b, 150)));
        r.Items.Single(i => i.Signal == PainSignal.MemoryGrants).Value.Should().Be("150 ms/s accrued over 15 s");
        r.Checked.Should().Contain(PainSignal.MemoryGrants);
    }

    [Fact]
    public void P13_with_no_previous_grants_section_and_a_wait_counter_reset_memory_grants_warm_up()
    {
        var r = PainNowAnalyzer.Analyze(
            Healthy(0, b => b.Unavailable[PainNowSampler.Sections.Grants] = "denied"),
            Healthy(Window, b => { b.Grants = Waiters(5); b.Wait("PAGEIOLATCH_SH", 10); }));
        r.WarmingUp.Should().Contain(new[] { PainSignal.MemoryGrants, PainSignal.Waits });
        r.Checked.Should().NotContain(PainSignal.MemoryGrants);
        r.Items.Should().NotContain(i => i.Signal == PainSignal.MemoryGrants);
    }

    [Fact]
    public void P14_with_no_previous_workers_section_the_signal_share_still_judges_and_the_queue_does_not()
    {
        var r = PainNowAnalyzer.Analyze(
            Healthy(0, b => { b.Workers = null; b.Unavailable[PainNowSampler.Sections.Workers] = "denied"; }),
            Healthy(Window, b =>
            {
                b.Workers = new WorkerRow(0, 8, 32);
                b.Wait("SOS_SCHEDULER_YIELD", Base("SOS_SCHEDULER_YIELD") + 15_000, 40_000 + 4_500);
            }));
        var item = r.Items.Single(i => i.Signal == PainSignal.Workers);
        item.Severity.Should().Be(PainSeverity.Warning);
        item.Title.Should().Be("Signal waits are a large share of non-idle waiting (CPU pressure)");
        item.Value.Should().Be($"{0.3.ToString("P0", System.Globalization.CultureInfo.InvariantCulture)} of non-idle wait time");
        r.Checked.Should().Contain(PainSignal.Workers);
    }

    [Theory]
    [InlineData(1, 1, null)]                          // old (1, null)
    [InlineData(2, 2, PainSeverity.Warning)]          // old (2, Warning): TempdbWarningTasks
    [InlineData(9, 9, PainSeverity.Warning)]          // old (9, Warning)
    [InlineData(10, 10, PainSeverity.Critical)]       // old (10, Critical): TempdbCriticalTasks
    [InlineData(1, 10, null)]                         // the smaller count is 1
    [InlineData(10, 1, null)]
    [InlineData(2, 10, PainSeverity.Warning)]         // the smaller count is 2
    [InlineData(10, 9, PainSeverity.Warning)]
    [InlineData(12, 10, PainSeverity.Critical)]
    public void Tempdb_contention_thresholds(int before, int now, PainSeverity? expected)
    {
        var r = Pair(b => b.Tempdb = new TempdbRow(now), first: b => b.Tempdb = new TempdbRow(before));
        r.Checked.Should().Contain(PainSignal.Tempdb);
        var item = r.Items.SingleOrDefault(i => i.Signal == PainSignal.Tempdb);
        if (expected == null) { item.Should().BeNull(); return; }
        var inBoth = Math.Min(before, now);
        item!.Severity.Should().Be(expected.Value);
        item.Title.Should().Be("Tasks are waiting on tempdb pages (PAGELATCH)");
        item.Value.Should().Be($"{inBoth} waiting on tempdb pages in both samples");
        item.Impact.Should().Be(inBoth);
        item.WindowSeconds.Should().BeNull();
    }

    /// <summary>
    /// The B1 shape (gate D, meta evidence/live-pain-now-2026-09-27/gateD/live/idle-DEFAULT.log) on tempdb: many waiters in
    /// ONE sample and none in the other. Judged by one instant this read Critical; INV-4 raises nothing, and tempdb is
    /// still listed as checked because the window was usable.
    /// </summary>
    [Theory]
    [InlineData(0, 10)]
    [InlineData(10, 0)]
    public void A_B1_shaped_tempdb_replay_10_waiters_in_one_sample_raises_nothing(int before, int now)
    {
        var r = Pair(b => b.Tempdb = new TempdbRow(now), first: b => b.Tempdb = new TempdbRow(before));
        r.Checked.Should().Contain(PainSignal.Tempdb);
        r.WarmingUp.Should().NotContain(PainSignal.Tempdb);
        r.Items.Should().BeEmpty();
    }

    /// <summary>INV-4 is bounded like R-E1: a first sample, a stale window, a restart or a previous sample without the
    /// tempdb section is no evidence of persistence, so tempdb warms up and is not checked. A Waits gap does not matter.</summary>
    [Theory]
    [InlineData("first", null)]
    [InlineData("stale", null)]
    [InlineData("restart", null)]
    [InlineData("previous-tempdb-gap", null)]
    [InlineData("waits-gap", PainSeverity.Critical)]
    [InlineData("usable", PainSeverity.Critical)]
    public void Tempdb_waiters_in_both_samples_count_only_inside_a_usable_window(string shape, PainSeverity? expected)
    {
        var at = shape == "stale" ? PainNowAnalyzer.MaxDeltaWindowSeconds + 1 : Window;
        var previous = shape == "first" ? null : Healthy(0, b =>
        {
            b.Tempdb = new TempdbRow(10);
            if (shape == "previous-tempdb-gap") { b.Tempdb = null; b.Unavailable[PainNowSampler.Sections.Tempdb] = "denied"; }
        });
        var current = Healthy(at, b =>
        {
            b.Tempdb = new TempdbRow(10);
            if (shape == "restart") b.StartTime = Start.AddHours(1);
            if (shape == "waits-gap") b.Unavailable[PainNowSampler.Sections.Waits] = "denied";
        });
        var r = PainNowAnalyzer.Analyze(previous, current);
        var item = r.Items.SingleOrDefault(i => i.Signal == PainSignal.Tempdb);
        if (expected == null)
        {
            item.Should().BeNull();
            r.WarmingUp.Should().Contain(PainSignal.Tempdb);
            r.Checked.Should().NotContain(PainSignal.Tempdb);
            return;
        }
        r.Checked.Should().Contain(PainSignal.Tempdb);
        r.WarmingUp.Should().NotContain(PainSignal.Tempdb);
        item!.Severity.Should().Be(expected.Value);
        item.Value.Should().Be("10 waiting on tempdb pages in both samples");
    }

    // ── storage (m3) ─────────────────────────────────────────────────────────────────

    private static PainNowResult FileDelta(bool isLog, long reads, long readStall, long writes, long writeStall) =>
        Pair(b =>
        {
            var f = b.Files.Single(x => x.IsLog == isLog);
            b.Files.Remove(f);
            b.Files.Add(f with
            {
                Reads = f.Reads + reads, ReadStallMs = f.ReadStallMs + readStall,
                Writes = f.Writes + writes, WriteStallMs = f.WriteStallMs + writeStall,
            });
        });

    [Theory]
    [InlineData(20, 399, null)]                        // 19.95 ms
    [InlineData(20, 400, PainSeverity.Warning)]        // 20 ms
    [InlineData(20, 1000, PainSeverity.Critical)]      // 50 ms
    public void Data_file_latency_thresholds(long reads, long stall, PainSeverity? expected)
    {
        var item = FileDelta(false, reads, stall, 0, 0).Items.SingleOrDefault(i => i.Signal == PainSignal.Storage);
        if (expected == null) item.Should().BeNull();
        else { item!.Severity.Should().Be(expected.Value); item.WindowSeconds.Should().Be(Window); item.Where.Should().Be("Sales"); }
    }

    [Fact]
    public void A_file_with_fewer_than_twenty_ios_in_the_window_is_not_judged()
    {
        FileDelta(false, 19, 1_900, 0, 0).Items.Should().BeEmpty(); // 100 ms, but only 19 reads
        FileDelta(true, 0, 0, 5, 500).Items.Should().BeEmpty();      // 100 ms log writes, only 5
    }

    [Theory]
    [InlineData(20, 199, null)]
    [InlineData(20, 200, PainSeverity.Warning)]
    [InlineData(20, 400, PainSeverity.Critical)]
    public void Log_write_latency_thresholds_and_log_reads_are_not_judged(long writes, long stall, PainSeverity? expected)
    {
        FileDelta(true, 100, 100_000, 0, 0).Items.Should().BeEmpty();
        var item = FileDelta(true, 0, 0, writes, stall).Items.SingleOrDefault(i => i.Signal == PainSignal.Storage);
        if (expected == null) item.Should().BeNull(); else item!.Severity.Should().Be(expected.Value);
    }

    // ── log, jobs, AG ────────────────────────────────────────────────────────────────

    [Theory]
    [InlineData(98, "NOTHING", true, null)]              // NEW2022 model: 98% of 8 MB that can grow (R-H3)
    [InlineData(95, "NOTHING", false, PainSeverity.Critical)]
    [InlineData(94, "LOG_BACKUP", false, PainSeverity.Warning)]
    [InlineData(80, "LOG_BACKUP", true, PainSeverity.Warning)]
    [InlineData(79, "LOG_BACKUP", true, null)]
    [InlineData(90, "CHECKPOINT", true, null)]
    public void Log_space_fires_only_when_the_log_cannot_grow_or_cannot_be_reused(int pct, string reuse, bool canGrow, PainSeverity? expected)
    {
        var r = Pair(b => b.Logs = new List<LogSpaceRow> { new("Sales", pct, reuse, canGrow) });
        var item = r.Items.SingleOrDefault(i => i.Signal == PainSignal.Log);
        if (expected == null) item.Should().BeNull(); else item!.Severity.Should().Be(expected.Value);
    }

    [Fact]
    public void A_failed_job_run_is_a_warning_and_an_unhealthy_AG_replica_is_critical()
    {
        var r = Pair(b =>
        {
            b.Jobs.Add(new JobFailureRow("Nightly ETL", new DateTime(2026, 9, 27, 21, 10, 0), "The job failed."));
            b.Hadr = true;
            b.Ag.Add(new AgHealthRow("AG1", @"MSI\AG2", "Sales", "NOT_HEALTHY", "NOT SYNCHRONIZING"));
        });
        r.Items.Select(i => (i.Signal, i.Severity)).Should().Equal(
            (PainSignal.Availability, PainSeverity.Critical), (PainSignal.Jobs, PainSeverity.Warning));
        r.Checked.Should().Contain(PainSignal.Availability);
    }

    // ── ranking ──────────────────────────────────────────────────────────────────────

    [Fact]
    public void Ranking_is_critical_then_warning_then_info_and_by_impact_inside_a_severity()
    {
        var r = Pair(b =>
        {
            b.Blocked.Add(new BlockedTaskRow(70, 60, 1_000, "LCK_M_X"));     // Info
        }, first: b =>
        {
            b.Grants.Add(new GrantWaiterRow(1, 100, 10));                    // Warning, impact 1 (1 waiting in both samples)
            b.Workers = new WorkerRow(5, 8, 0);                             // Critical (5 THREADPOOL waiters in both samples)
            b.Tempdb = new TempdbRow(3);                                    // Warning, impact 3 (3 in both samples, INV-4)
        });
        r.Items.Select(i => i.Signal).Should().Equal(PainSignal.Workers, PainSignal.Tempdb, PainSignal.MemoryGrants, PainSignal.Blocking);
    }
}
