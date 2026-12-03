/* In the name of God, the Merciful, the Compassionate */

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using SQLTriage.Components.Shared;
using SQLTriage.Data;
using SQLTriage.Data.Models;
using SQLTriage.Data.Services;
using Xunit;

namespace SQLTriage.Tests;

/// <summary>
/// Lane live-timeline-chips-4b (meta evidence/live-sessions-timeline-2026-11-19/BRIEF-step4b-live-timeline-chips.md, section 5
/// with the critic rulings, the small-build stop rulings SR2, SR3 and the MAINT run of SG3 and SG10): <see cref="LiveChipMath"/>'s
/// per-tick rows (I1 to I10, OWN, G1 to G3, M1 to M9, M10a to M10g with M10d1, K1 to K3, N4), its CPU rows (C1r to C4r) and the
/// shown-time rows (N1, N2a, N2b, P), over the REAL
/// 2026-11-28 captures (<see cref="LiveSampleFixtures"/>: NEW2022 with three idle holders idle at least 45 s and a backup
/// running, and the CONNECT-SQL-only capture) through the product's mapper and Compose. A row whose shape the capture did not
/// hold edits ONE value of a real row to a value the producer sends; each says which. M6 (a CHECKDB moving through its command
/// strings) holds because every DBCC-family string is the one word "DBCC running" (SR2).
/// </summary>
public sealed class LiveChipMathTests
{
    private const string Server = "MSI\\NEW2022";

    private static (LiveSample Sample, IReadOnlyDictionary<string, int> Ids) Captured(string server = "new2022", int n = 1)
    {
        var c = LiveSampleFixtures.Load(server, n);
        return (LiveSampleMath.Compose(Server, LiveSampleFixtures.Batch(LiveSampleFixtures.Copy(c)), null, 2, DateTime.UtcNow), c.Ids);
    }

    private static LiveSessionRow Row(LiveSample s, int sessionId) => s.Rows.Single(r => r.Session.SessionId == sessionId);

    private static LiveSample WithRows(LiveSample s, IEnumerable<LiveSessionRow> rows) => s with { Rows = rows.ToArray() };

    /// <summary>The rows of <paramref name="s"/> with <paramref name="sessionId"/>'s row replaced by <paramref name="edit"/>'s result.</summary>
    private static LiveSample Edit(LiveSample s, int sessionId, Func<LiveSessionRow, LiveSessionRow> edit) =>
        WithRows(s, s.Rows.Select(r => r.Session.SessionId == sessionId ? edit(r) : r));

    private static readonly LiveTileAlert CpuAlert = new("cpu_os_usage", "Server CPU usage", true, 90, 95, "greater_than");
    private static readonly LiveChipRules Rules = new(true, false, CpuAlert, null, null);
    private static readonly LiveChipRules Full = LiveChipSamples.Shipped();
    private static LiveChipSet ForFull(LiveSample s, LiveChipRules? rules = null) => LiveChipMath.For(s, new[] { s }, s.ServerUtc, rules ?? Full);
    private static LiveSample WithChk(LiveSample s, Func<LiveChkReading, LiveChkReading> edit) => s with { Chk = edit(s.Chk!) };

    private static LiveChipSet For(LiveSample s) => LiveChipMath.For(s, new[] { s }, s.ServerUtc, Rules);

    /// <summary>SG3: <paramref name="s"/> after the page watched it for <paramref name="seconds"/> (LiveChipSamples.Watched; a MAINT run needs 10 s in the ring).</summary>
    private static LiveChipSet ForWatched(LiveSample s, int seconds = 12) => LiveChipMath.For(s, LiveChipSamples.Watched(s, seconds), s.ServerUtc, Rules);

    /// <summary>SG3 (row M10f): the ring's sample <paramref name="shown"/> on show, the WHOLE ring given (the math reads it up to the shown time only).</summary>
    private static LiveChipSet Shown(LiveSample[] ring, LiveSample shown) => LiveChipMath.For(shown, ring, shown.ServerUtc, Rules);

    private static LiveSample BackupEdit(LiveSample s, IReadOnlyDictionary<string, int> ids, Func<LiveSessionRow, LiveSessionRow> edit) => Edit(s, ids["backup"], edit);

    private static IEnumerable<LiveChip> Of(LiveChipSet set, LiveChipKind kind) => set.Chips.Where(c => c.Kind == kind);

    private static int[] IdleIds(IReadOnlyDictionary<string, int> ids) => new[] { ids["idle1"], ids["idle2"], ids["idle3"] };

    /// <summary>The capture with only <paramref name="keep"/>'s idle holders left holding (the others' rows removed).</summary>
    private static LiveSample OnlyIdle(LiveSample s, IReadOnlyDictionary<string, int> ids, params string[] keep) =>
        WithRows(s, s.Rows.Where(r => !IdleIds(ids).Contains(r.Session.SessionId) || keep.Any(k => ids[k] == r.Session.SessionId)));

    // ── the mapper carries the three new set-3 columns (4.1) ──

    [Fact]
    public void P1_the_capture_carries_the_new_columns_through_the_mapper()
    {
        var (s, ids) = Captured();
        foreach (var id in IdleIds(ids))
        {
            var r = Row(s, id);
            Assert.Null(r.Request);
            Assert.Equal("sleeping", r.SessionStatus);
            Assert.True(r.OpenTransactionCount > 0);
            Assert.NotNull(r.LastRequestEndTime);
            Assert.NotNull(r.TranBeginTime);   // the guard fired (sleeping holders), so the @tx fill ran
            Assert.True(r.TranBeginTime <= r.LastRequestEndTime);
        }
        var bk = Row(s, ids["backup"]);
        Assert.Equal("BACKUP DATABASE", bk.Request!.Command);
        Assert.NotNull(bk.PercentComplete);
    }

    // ── IDLE (R3, C9; rows I1 to I10) ──

    [Fact]
    public void PR_I1_I7_three_idle_holders_give_one_chip_naming_the_longest_idle()
    {
        var (s, ids) = Captured();
        var now = s.ServerLocal!.Value;
        var chip = Assert.Single(Of(For(s), LiveChipKind.Idle));
        Assert.Equal(3, chip.Count);   // idle1 to idle3; the head blocker was idle under 30 s at the capture (I6b)
        var oldest = IdleIds(ids).Select(id => Row(s, id)).OrderBy(r => r.LastRequestEndTime).ThenBy(r => r.Session.SessionId).First();
        Assert.Equal(oldest.Session.SessionId, chip.Session!.Session.SessionId);
        // I1: the idle age is the sample's server-LOCAL clock less last_request_end_time (never last_request_start_time).
        Assert.Equal((int)Math.Floor((now - oldest.LastRequestEndTime!.Value).TotalSeconds), chip.AgeSeconds);
        Assert.InRange(chip.AgeSeconds!.Value, IdleHolderRule.MinSeconds, 600);
        Assert.Equal((int)Math.Floor((now - oldest.TranBeginTime!.Value).TotalSeconds), chip.TranAgeSeconds);
        Assert.Equal(LiveTileLevel.Warning, chip.Level);   // no alert behind it: amber
    }

    [Fact]
    public void PR_I7_the_idle_chip_names_the_longest_idle_holder_not_the_lowest_SPID()
    {
        // Row I7 (gate finding GF1; mutation PR-I7: the holders ordered shortest idle first, RED). Both captures' three holders
        // share one whole-second idle age, so the order there falls to the SPID tie-break and cannot show the ordering. Two values
        // edited per holder: idle 40 s, 400 s and 90 s, the longest NOT the lowest SPID, each transaction begun 5 s before its
        // last request ended (a transaction begins inside a request, so never after the last one ended).
        var (s0, ids) = Captured();
        var now = s0.ServerLocal!.Value;
        var spids = IdleIds(ids).OrderBy(id => id).ToArray();
        var idle = new Dictionary<int, int> { [spids[0]] = 40, [spids[1]] = 400, [spids[2]] = 90 };
        var s = WithRows(s0, s0.Rows.Select(r => idle.TryGetValue(r.Session.SessionId, out var a)
            ? r with { LastRequestEndTime = now.AddSeconds(-a), TranBeginTime = now.AddSeconds(-a - 5) }
            : r));
        var chip = Assert.Single(Of(For(s), LiveChipKind.Idle));
        Assert.Equal(3, chip.Count);
        Assert.Equal(spids[1], chip.Session!.Session.SessionId);
        Assert.Equal(400, chip.AgeSeconds);
        Assert.Equal(405, chip.TranAgeSeconds);
    }

    [Fact]
    public void PR_I1_idle_age_comes_from_the_last_request_END()
    {
        // Mutation PR-I1: the idle age taken from last_request_start_time (RED). One value edited: idle1's request started
        // 50 s before the capture's clock and ended 2 s before it (a 48 s statement): idle 2 s, no chip.
        var (s0, ids) = Captured();
        var now = s0.ServerLocal!.Value;
        var s = Edit(OnlyIdle(s0, ids, "idle1"), ids["idle1"], r => r with { LastRequestStartTime = now.AddSeconds(-50), LastRequestEndTime = now.AddSeconds(-2) });
        Assert.Empty(Of(For(s), LiveChipKind.Idle));
        var positive = Edit(OnlyIdle(s0, ids, "idle1"), ids["idle1"], r => r with { LastRequestStartTime = now.AddSeconds(-50), LastRequestEndTime = now.AddSeconds(-45) });
        Assert.Equal(45, Assert.Single(Of(For(positive), LiveChipKind.Idle)).AgeSeconds);
    }

    [Fact]
    public void PR_I2_an_idle_holder_under_30_seconds_draws_no_chip()
    {
        // Row I2 (the flicker case; mutation PR-I2: the 30 s floor removed, RED). One value edited per holder: idle 2 s.
        var (s0, ids) = Captured();
        var now = s0.ServerLocal!.Value;
        var s = s0;
        foreach (var id in IdleIds(ids)) s = Edit(s, id, r => r with { LastRequestEndTime = now.AddSeconds(-2) });
        Assert.Empty(Of(For(s), LiveChipKind.Idle));
        Assert.Empty(For(s).Gaps);
        var at29 = Edit(OnlyIdle(s0, ids, "idle1"), ids["idle1"], r => r with { LastRequestEndTime = now.AddSeconds(-(IdleHolderRule.MinSeconds - 1)) });
        Assert.Empty(Of(For(at29), LiveChipKind.Idle));
        var at30 = Edit(OnlyIdle(s0, ids, "idle1"), ids["idle1"], r => r with { LastRequestEndTime = now.AddSeconds(-IdleHolderRule.MinSeconds) });
        Assert.Single(Of(For(at30), LiveChipKind.Idle));
    }

    [Fact]
    public void I3_I10_a_session_with_a_request_is_not_idle()
    {
        // I3: the burner's real row (a request) edited to hold a transaction and to have ended a request 45 s ago.
        // I10: the WAITFOR's real row (a request in an idle wait) edited the same way. Neither is an idle holder.
        // The WAITFOR's open_transaction_count is edited in the RAW set, before Compose: Compose keeps an idle waiter as a row
        // only when it blocks or holds a transaction (W5), so a row edited after Compose was never there to edit (SR7 (c):
        // the test's fault, not the code's; the producer sends open_transaction_count 1 for a WAITFOR inside a transaction).
        var c = LiveSampleFixtures.Load("new2022", 1);
        var ids = c.Ids;
        var sets = LiveSampleFixtures.Copy(c);
        foreach (var r in LiveSampleFixtures.RowsOf(sets, ids["waitfor"])) r["open_transaction_count"] = 1;
        var s0 = LiveSampleMath.Compose(Server, LiveSampleFixtures.Batch(sets), null, 2, DateTime.UtcNow);
        var now = s0.ServerLocal!.Value;
        var s = OnlyIdle(s0, ids);
        s = Edit(s, ids["burner"], r => r with { OpenTransactionCount = 1, LastRequestEndTime = now.AddSeconds(-45) });
        s = Edit(s, ids["waitfor"], r => r with { OpenTransactionCount = 1, LastRequestEndTime = now.AddSeconds(-45) });
        Assert.NotNull(Row(s, ids["burner"]).Request);
        Assert.NotNull(Row(s, ids["waitfor"]).Request);
        Assert.Empty(Of(For(s), LiveChipKind.Idle));
    }

    [Fact]
    public void I4_no_transaction_begin_time_shows_by_idle_age_alone()
    {
        var (s0, ids) = Captured();
        var s = Edit(OnlyIdle(s0, ids, "idle1"), ids["idle1"], r => r with { TranBeginTime = null });
        var chip = Assert.Single(Of(For(s), LiveChipKind.Idle));
        Assert.Null(chip.TranAgeSeconds);
        Assert.NotNull(chip.AgeSeconds);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void I5_an_unknown_idle_age_draws_no_chip_and_is_counted_in_the_muted_line(bool farPast)
    {
        var (s0, ids) = Captured();
        var s = Edit(OnlyIdle(s0, ids, "idle1"), ids["idle1"], r => r with { LastRequestEndTime = farPast ? new DateTime(1900, 1, 1) : null });
        var set = For(s);
        Assert.Empty(Of(set, LiveChipKind.Idle));
        var gap = Assert.Single(set.Gaps);
        Assert.Equal(LiveChipGapSource.IdleAgeUnknown, gap.Source);
        Assert.Equal(1, gap.Count);
    }

    [Fact]
    public void I6_an_idle_holder_that_is_a_head_blocker_is_on_the_chip_and_I6b_under_30_s_it_is_not()
    {
        // The head blocker's real row (W3: sleeping, open transaction, blocks two) with its idle age edited.
        var (s0, ids) = Captured();
        var now = s0.ServerLocal!.Value;
        var head = Row(s0, ids["head"]);
        Assert.True(head.IsHeadBlocker);
        var s = Edit(OnlyIdle(s0, ids), ids["head"], r => r with { LastRequestEndTime = now.AddSeconds(-45) });
        var chip = Assert.Single(Of(For(s), LiveChipKind.Idle));
        Assert.Equal(ids["head"], chip.Session!.Session.SessionId);
        Assert.True(chip.Session.ChainCount > 0);   // the layout adds "blocks N" from the row's own counts
        var under = Edit(OnlyIdle(s0, ids), ids["head"], r => r with { LastRequestEndTime = now.AddSeconds(-5) });
        Assert.Empty(Of(For(under), LiveChipKind.Idle));   // I6b: the bubbles show the blocking
    }

    [Fact]
    public void PR_I9_a_row_with_no_request_that_is_not_sleeping_is_not_idle()
    {
        // DMV reads, so the row has no request and the session's status is running. One value edited: session_status.
        var (s0, ids) = Captured();
        var s = s0;
        foreach (var id in IdleIds(ids)) s = Edit(s, id, r => r with { SessionStatus = "running" });
        Assert.Empty(Of(For(s), LiveChipKind.Idle));
        Assert.Empty(For(s).Gaps);
    }

    [Fact]
    public void PR_OWN_a_login_that_sees_only_its_own_session_says_so_once()
    {
        // CONNECT-SQL-only capture: cpu_count NULL (P7's marker) and no session rows.
        var (s, _) = Captured("new2022-connectonly", 1);
        Assert.Equal(LiveSampleKind.Data, s.Kind);
        Assert.Null(s.CpuCount);
        Assert.Empty(s.Rows);
        var set = For(s);
        var gap = Assert.Single(set.Gaps);
        Assert.Equal(LiveChipGapSource.OtherSessions, gap.Source);
        Assert.DoesNotContain(set.Chips, c => c.Kind is LiveChipKind.Idle or LiveChipKind.MemGrant or LiveChipKind.Maint);
    }

    [Fact]
    public void N4_a_data_sample_with_no_session_rows_and_the_marker_off_draws_nothing()
    {
        var (s0, _) = Captured();
        var s = WithRows(s0, Array.Empty<LiveSessionRow>());
        Assert.NotNull(s.CpuCount);
        Assert.Same(LiveChipSet.Empty, LiveChipMath.For(s, new[] { s }, s.ServerUtc, Rules with { CpuOsUsage = null }));
    }

    // ── MEM grant (R4; rows G1 to G3) ──

    private static LiveSample Grant(LiveSample s, int sessionId, string waitType, int waitMs) =>
        Edit(s, sessionId, r => r with { WaitType = waitType, WaitTimeMs = waitMs });

    [Fact]
    public void G1_G1b_every_grant_waiter_counts_once_one_has_waited_a_second()
    {
        // The burner's and the parallel request's real rows (requests) edited to wait on RESOURCE_SEMAPHORE.
        var (s0, ids) = Captured();
        var g1 = Assert.Single(Of(For(Grant(s0, ids["burner"], "RESOURCE_SEMAPHORE", 12_000)), LiveChipKind.MemGrant));
        Assert.Equal(1, g1.Count);
        Assert.Equal(12_000, g1.WaitMs);
        var two = Grant(Grant(s0, ids["burner"], "RESOURCE_SEMAPHORE", 12_000), ids["parallel"], "RESOURCE_SEMAPHORE", 200);
        var g1b = Assert.Single(Of(For(two), LiveChipKind.MemGrant));
        Assert.Equal(2, g1b.Count);
        Assert.Equal(12_000, g1b.WaitMs);
    }

    [Fact]
    public void PR_G2_a_grant_wait_under_a_second_draws_no_chip()
    {
        // Mutation PR-G2: the GrantWaitMinMs floor removed (RED).
        var (s0, ids) = Captured();
        Assert.Empty(Of(For(Grant(s0, ids["burner"], "RESOURCE_SEMAPHORE", 200)), LiveChipKind.MemGrant));
        Assert.Empty(Of(For(Grant(s0, ids["burner"], "RESOURCE_SEMAPHORE", LiveChipMath.GrantWaitMinMs - 1)), LiveChipKind.MemGrant));
        Assert.Single(Of(For(Grant(s0, ids["burner"], "RESOURCE_SEMAPHORE", LiveChipMath.GrantWaitMinMs)), LiveChipKind.MemGrant));
    }

    [Fact]
    public void PR_G3_a_compile_memory_wait_is_not_a_grant_wait()
    {
        // Mutation PR-G3: RESOURCE_SEMAPHORE_QUERY_COMPILE counted (RED).
        var (s0, ids) = Captured();
        Assert.Empty(Of(For(Grant(s0, ids["burner"], "RESOURCE_SEMAPHORE_QUERY_COMPILE", 12_000)), LiveChipKind.MemGrant));
    }

    // ── MAINT (R6; rows M1 to M9 but M6) ──

    [Fact]
    public void M1_M5_a_running_backup_gives_its_chip_with_percent_age_and_database()
    {
        // SG3: the capture's backup watched for 12 s in the ring: the age is the run's span, "at least" (the ring's oldest sample).
        var (s, ids) = Captured();
        var bk = Row(s, ids["backup"]);
        var chip = Assert.Single(Of(ForWatched(s), LiveChipKind.Maint));
        Assert.Equal(LiveMaintWord.Backup, chip.Word);
        Assert.Equal(1, chip.Count);
        Assert.Equal(ids["backup"], chip.Session!.Session.SessionId);
        Assert.Equal(12, chip.AgeSeconds);
        Assert.True(chip.AgeAtLeast);
        Assert.Equal(bk.PercentComplete is { } p && p > 0 ? (int?)Math.Floor(p) : null, chip.Percent);
        // M5: no database name on the chip (small-gate correction SG1; LiveChipLayoutTests.PR_M5n_no_maint_chip_carries_the_database_name).
        Assert.Equal(LiveTileLevel.Warning, chip.Level);
    }

    [Theory]
    [InlineData("DBCC CHECKCATALOG")]
    [InlineData("DBCC")]
    [InlineData("DBCC TABLE CHECK")]
    [InlineData("DBCC ALLOC CHECK")]
    [InlineData("DBCC SYS CHECK")]
    [InlineData("DBCC SSB CHECK")]
    [InlineData("DBCC QDS REPAIR")]
    public void M6_a_checkdb_keeps_one_DBCC_chip_through_its_phases(string phase)
    {
        // Row M6 (small-build stop ruling SR2, small-gate correction SG2: the DBCC word is a RULE): a CHECKDB reports every one
        // of these in turn (the small gate's tight poll, both instances). One value of the backup's real row edited per phase:
        // its command. Every phase is the one word (mutation PR-M6b: the rule put back to exact keys, RED).
        var (s0, ids) = Captured();
        var s = Edit(s0, ids["backup"], r => r with { Request = r.Request! with { Command = phase } });
        var chip = Assert.Single(Of(ForWatched(s), LiveChipKind.Maint));
        Assert.Equal(LiveMaintWord.Dbcc, chip.Word);
        Assert.Equal(ids["backup"], chip.Session!.Session.SessionId);
    }

    [Fact]
    public void PR_M2_maintenance_whose_run_covers_under_10_seconds_draws_no_chip()
    {
        // Row M2 as SG3 words it (mutation PR-M2: the MaintMinSeconds floor removed, RED). The capture's backup, whose
        // start_time is older than 10 s, watched for 9 s: no chip (start_time decides nothing); for 10 s: the chip. One sample
        // alone (the page has just opened): no chip.
        var (s, ids) = Captured();
        Assert.True(s.ServerLocal!.Value - Row(s, ids["backup"]).Request!.StartTime >= TimeSpan.FromSeconds(LiveChipMath.MaintMinSeconds), "positive control: start_time alone would chip");
        Assert.Empty(Of(For(s), LiveChipKind.Maint));
        Assert.Empty(Of(ForWatched(s, LiveChipMath.MaintMinSeconds - 1), LiveChipKind.Maint));
        Assert.Equal(LiveChipMath.MaintMinSeconds, Assert.Single(Of(ForWatched(s, LiveChipMath.MaintMinSeconds), LiveChipKind.Maint)).AgeSeconds);
    }

    // ── the MAINT run (small-gate correction SG3, rest-builder stop ruling SG10; rows M10a to M10g, M10d1) ──

    [Fact]
    public void M10a_a_backup_watched_from_its_start_chips_10_seconds_after_its_first_sample()
    {
        // The capture's backup; the ring's first sample (14 s back) has no backup row (it had not started).
        var (s, ids) = Captured();
        var ring = LiveChipSamples.Watched(s, 14, (t, e) => t == 14 ? LiveChipSamples.Without(e, ids["backup"]) : e);
        Assert.Empty(Of(Shown(ring, ring[^3]), LiveChipKind.Maint));   // 8 s into the run
        var at10 = Assert.Single(Of(Shown(ring, ring[^2]), LiveChipKind.Maint));
        Assert.Equal(10, at10.AgeSeconds);
        Assert.False(at10.AgeAtLeast);
        Assert.Equal(12, Assert.Single(Of(Shown(ring, s), LiveChipKind.Maint)).AgeSeconds);
    }

    [Fact]
    public void PR_M10b_a_short_backup_at_the_end_of_a_long_batch_draws_no_chip()
    {
        // Row M10b (the gate's maint4 shape: WAITFOR 12 s then BACKUP in ONE batch, so start_time is the batch's start).
        // Mutation PR-M10b: the floor and age from start_time put back (RED: 13 s). Values edited: the backup row's start_time
        // 13 s before the clock, and in the samples more than 2 s back its command is "WAITFOR" (the string the capture's own
        // WAITFOR request reports, tick-new2022-1.json set 3; Compose drops that idle waiter's row, W5, so it is named here).
        var (s0, ids) = Captured();
        var now = s0.ServerLocal!.Value;
        const string waitfor = "WAITFOR";
        Assert.Null(LiveChipMath.MaintWordOf(waitfor));
        var s = BackupEdit(s0, ids, r => r with { Request = r.Request! with { StartTime = now.AddSeconds(-13) } });
        var ring = LiveChipSamples.Watched(s, 12, (t, e) => t > 2 ? BackupEdit(e, ids, r => r with { Request = r.Request! with { Command = waitfor }, PercentComplete = null }) : e);
        Assert.Empty(Of(Shown(ring, s), LiveChipKind.Maint));
    }

    [Fact]
    public void M10c_a_page_opened_during_a_2_hour_checkdb_chips_after_10_seconds_and_says_at_least()
    {
        // Row M10c: the backup row's command and start_time edited to a CHECKDB that began 2 h before the clock; the ring starts
        // with the page (its oldest sample is inside the run).
        var (s0, ids) = Captured();
        var now = s0.ServerLocal!.Value;
        var s = BackupEdit(s0, ids, r => r with { Request = r.Request! with { Command = "DBCC", StartTime = now.AddHours(-2) } });
        var ring = LiveChipSamples.Watched(s, 10);
        Assert.Empty(Of(Shown(ring, ring[0]), LiveChipKind.Maint));   // the page's first sample
        Assert.Empty(Of(Shown(ring, ring[^2]), LiveChipKind.Maint));  // 8 s
        var chip = Assert.Single(Of(Shown(ring, s), LiveChipKind.Maint));
        Assert.Equal(LiveMaintWord.Dbcc, chip.Word);
        Assert.Equal(10, chip.AgeSeconds);   // never 2 h: start_time decides nothing
        Assert.True(chip.AgeAtLeast);
    }

    [Fact]
    public void PR_M10d_a_break_the_lanes_draw_restarts_the_run()
    {
        // Row M10d (SG10): three ticks missed inside a 30 s backup, so 8 s between two samples, over BreakTickMultiple (3) times
        // the 2 s tick: Joined is false and the lane draws a break. The run restarts after it: no chip until 10 s more.
        // Mutation PR-M10d: the run ignores Joined (RED: 28 s). Two missed ticks (6 s, exactly 3 ticks) are joined by the
        // lanes' rule, so they are row M10d1's shape, not this one.
        var (s, ids) = Captured();
        var ring = LiveChipSamples.Watched(s, 30, (t, e) => t is 16 or 14 or 12 ? null : e);
        Assert.False(LiveLaneGeometry.Joined(ring.Single(x => x.ServerUtc == s.ServerUtc!.Value.AddSeconds(-18)), ring.Single(x => x.ServerUtc == s.ServerUtc!.Value.AddSeconds(-10))));
        Assert.Empty(Of(Shown(ring, ring[^2]), LiveChipKind.Maint));   // 8 s after the break
        var chip = Assert.Single(Of(Shown(ring, s), LiveChipKind.Maint));
        Assert.Equal(10, chip.AgeSeconds);
        Assert.False(chip.AgeAtLeast);   // the run starts at the break, which the page saw
        Assert.Equal(ids["backup"], chip.Session!.Session.SessionId);
    }

    [Fact]
    public void PR_M10d1_one_or_two_missed_ticks_inside_the_lanes_join_span_do_not_end_the_run()
    {
        // Row M10d1 (SG10): one missed tick (4 s, 2 ticks) and two (6 s, 3 ticks: L4's boundary, still joined): Joined is true,
        // the lane draws no break, the run continues. Mutation PR-M10d1: a break on every widened interval (RED: 4 s, no chip).
        var (s, _) = Captured();
        foreach (var missed in new[] { new[] { 6 }, new[] { 6, 8 } })
        {
            var ring = LiveChipSamples.Watched(s, 12, (t, e) => missed.Contains(t) ? null : e);
            var chip = Assert.Single(Of(Shown(ring, s), LiveChipKind.Maint));
            Assert.Equal(12, chip.AgeSeconds);
            Assert.True(chip.AgeAtLeast);
        }
    }

    [Fact]
    public void M10e_a_job_step_looping_over_short_backups_is_one_run()
    {
        // Row M10e: one session, one start_time (the job step's batch), the word Backup on every tick, the database it reports
        // moving (the capture's own name, msdb at each backup's end, SG1). One run: the chip after 10 s, its age growing.
        var (s, ids) = Captured();
        var ring = LiveChipSamples.Watched(s, 30, (t, e) => t % 4 == 0 ? BackupEdit(e, ids, r => r with { DatabaseName = "msdb" }) : e);
        Assert.Equal(10, Assert.Single(Of(Shown(ring, ring[5]), LiveChipKind.Maint)).AgeSeconds);
        Assert.Equal(30, Assert.Single(Of(Shown(ring, s), LiveChipKind.Maint)).AgeSeconds);
    }

    [Fact]
    public void M10f_the_cursor_moved_back_reads_the_ring_up_to_the_shown_sample_only()
    {
        // Row M10f: pinned on the capture after 12 s of the backup, with 5 min of newer samples in the ring in which the backup
        // has ended. The run is the same as with the ring cut at the shown sample: nothing newer reaches it, and the math reads
        // only the ring it is given (C2; LiveCursorTests.U1_X8_the_cursor_and_the_pages_handlers_reach_no_server_batch).
        var (s, ids) = Captured();
        var watched = LiveChipSamples.Watched(s, 12);
        var newer = Enumerable.Range(1, 150).Select(k => LiveChipSamples.Without(LiveChipSamples.Earlier(s, -2 * k), ids["backup"]));
        var ring = watched.Concat(newer).ToArray();
        var pinned = Assert.Single(Of(Shown(ring, s), LiveChipKind.Maint));
        var cut = Assert.Single(Of(Shown(watched, s), LiveChipKind.Maint));
        Assert.Equal(cut.AgeSeconds, pinned.AgeSeconds);
        Assert.Equal(cut.AgeAtLeast, pinned.AgeAtLeast);
        Assert.Empty(Of(Shown(ring, ring[^1]), LiveChipKind.Maint));   // Live: the backup has ended
    }

    [Fact]
    public void M10g_a_session_id_reused_by_a_new_request_is_a_new_run()
    {
        // Row M10g: in the samples more than 6 s back the session's request is an older one (start_time 10 min earlier, the same
        // word). The new request's run covers 6 s: no chip. With the old request more than 12 s back: 12 s, a chip.
        var (s, ids) = Captured();
        LiveSample Old(LiveSample e) => BackupEdit(e, ids, r => r with { Request = r.Request! with { StartTime = r.Request.StartTime.AddMinutes(-10) } });
        Assert.Empty(Of(Shown(LiveChipSamples.Watched(s, 30, (t, e) => t > 6 ? Old(e) : e), s), LiveChipKind.Maint));
        var chip = Assert.Single(Of(Shown(LiveChipSamples.Watched(s, 30, (t, e) => t > 12 ? Old(e) : e), s), LiveChipKind.Maint));
        Assert.Equal(12, chip.AgeSeconds);
        Assert.False(chip.AgeAtLeast);
    }

    [Theory]
    [InlineData(0f)]
    [InlineData(null)]
    public void M3_a_command_that_reports_no_percent_has_a_chip_without_one(float? pct)
    {
        var (s0, ids) = Captured();
        var chip = Assert.Single(Of(ForWatched(Edit(s0, ids["backup"], r => r with { PercentComplete = pct })), LiveChipKind.Maint));
        Assert.Null(chip.Percent);
    }

    [Fact]
    public void M4_a_backup_issued_by_an_agent_job_is_a_chip_as_any_other()
    {
        var (s0, ids) = Captured();
        var s = Edit(s0, ids["backup"], r => r with { Session = r.Session with { ProgramName = "SQLAgent - TSQL JobStep (Job 0x1356CF39F52AFD4CA0460145318FDF82 : Step 1)" } });
        Assert.Equal(LiveMaintWord.Backup, Assert.Single(Of(ForWatched(s), LiveChipKind.Maint)).Word);
    }

    [Fact]
    public void M6_a_rebuild_keeps_its_chip_through_ALTER_INDEX_STATMAN()
    {
        // SG2: a rebuild on NEW2022 also sends "ALTER INDEX (STATMAN)" (the small gate's tight poll): the Index maintenance RULE (SG12).
        var (s0, ids) = Captured();
        foreach (var phase in new[] { "ALTER INDEX", "ALTER INDEX (STATMAN)" })
            Assert.Equal(LiveMaintWord.IndexMaintenance, Assert.Single(Of(ForWatched(Edit(s0, ids["backup"], r => r with { Request = r.Request! with { Command = phase } })), LiveChipKind.Maint)).Word);
    }

    [Theory]
    [InlineData("RESTORE DATABASE")]
    [InlineData("DbccFilesCompact")]
    [InlineData("DbccSpaceReclaim")]
    [InlineData("UPDATE STATISTIC")]
    public void M7_commands_outside_the_families_draw_no_chip(string command)
    {
        var (s0, ids) = Captured();
        var s = Edit(s0, ids["backup"], r => r with { Request = r.Request! with { Command = command } });
        Assert.Empty(Of(ForWatched(s), LiveChipKind.Maint));
    }

    [Fact]
    public void M8_two_requests_of_one_word_give_one_chip_naming_the_longest()
    {
        // The backup's real row copied to a second session (another backup started later), whose run covers 12 s of the 30 s
        // the page watched (it is absent from the older samples); the chip counts both and names the longer run.
        var (s0, ids) = Captured();
        var bk = Row(s0, ids["backup"]);
        var second = bk with { Session = bk.Session with { SessionId = 9001 }, Request = bk.Request! with { StartTime = bk.Request.StartTime.AddSeconds(18) } };
        var s = WithRows(s0, s0.Rows.Append(second));
        var ring = LiveChipSamples.Watched(s, 30, (t, e) => t > 12 ? LiveChipSamples.Without(e, 9001) : e);
        var chip = Assert.Single(Of(Shown(ring, s), LiveChipKind.Maint));
        Assert.Equal(2, chip.Count);
        Assert.Equal(ids["backup"], chip.Session!.Session.SessionId);
        Assert.Equal(30, chip.AgeSeconds);
    }

    [Fact]
    public void M9_requests_of_different_words_give_one_chip_per_word()
    {
        var (s0, ids) = Captured();
        var bk = Row(s0, ids["backup"]);
        var check = bk with { Session = bk.Session with { SessionId = 9002 }, Request = bk.Request! with { Command = "DBCC TABLE CHECK" } };
        var chips = Of(ForWatched(WithRows(s0, s0.Rows.Append(check))), LiveChipKind.Maint).ToList();
        Assert.Equal(new[] { LiveMaintWord.Backup, LiveMaintWord.Dbcc }, chips.Select(c => c.Word!.Value).ToArray());
    }


    [Fact]
    public void PR_K1_every_age_is_taken_against_the_servers_local_clock()
    {
        // NEW2022's local clock is 13 h ahead of its UTC clock (the capture's own two clocks). Mutations PR-K1 (three: the idle
        // and transaction ages taken against ServerUtc, and the MAINT run's span taken from the shown sample's LOCAL clock to the
        // first sample's UTC clock, SG3): each RED here.
        var (s, ids) = Captured();
        Assert.True(s.ServerLocal!.Value - s.ServerUtc!.Value > TimeSpan.FromHours(1), "positive control: the capture's local clock is not UTC");
        var set = ForWatched(s);
        var idle = Assert.Single(Of(set, LiveChipKind.Idle));
        Assert.InRange(idle.AgeSeconds!.Value, IdleHolderRule.MinSeconds, 600);
        Assert.InRange(idle.TranAgeSeconds!.Value, IdleHolderRule.MinSeconds, 600);
        Assert.InRange(Assert.Single(Of(set, LiveChipKind.Maint)).AgeSeconds!.Value, LiveChipMath.MaintMinSeconds, 600);
    }

    [Fact]
    public void K2_a_request_that_ended_during_the_batch_is_idle_0_seconds()
    {
        var (s0, ids) = Captured();
        var now = s0.ServerLocal!.Value;
        var s = Edit(OnlyIdle(s0, ids, "idle1"), ids["idle1"], r => r with { LastRequestEndTime = now.AddMilliseconds(5) });
        Assert.Empty(Of(For(s), LiveChipKind.Idle));
        Assert.Equal(0, LiveChipMath.SecondsSince(now, now.AddMilliseconds(5)));
        // K3 (a daylight-saving change moves the server's local clock): ages can be an hour out for that hour. UNTESTED,
    }

    // ── CPU (R2, C4; rows C1r to C4r) ──

    /// <summary>The capture-1 sample (a 15-minute ring read) with its newest ring record's figures set; one value pair edited.</summary>
    private static (LiveSample Sample, LiveMachineCpu Record) Cpu(int sql, int? idle, int ageSeconds = 30)
    {
        var (s, _) = Captured();
        Assert.NotNull(s.MachineCpu);
        Assert.NotEmpty(s.MachineCpu!);   // positive control: the real capture read the ring
        var last = s.MachineCpu![^1];
        var rec = last with { ServerUtc = s.ServerUtc!.Value.AddSeconds(-ageSeconds), SqlPercent = sql, IdlePercent = idle };
        return (s with { MachineCpu = s.MachineCpu.Take(s.MachineCpu.Count - 1).Append(rec).ToArray() }, rec);
    }

    [Fact]
    public void C1r_everything_else_over_SQL_on_a_busy_machine_gives_the_CPU_chip()
    {
        var (s, rec) = Cpu(30, 4);
        var chip = Assert.Single(Of(For(s), LiveChipKind.Cpu));
        // Row T5 (rest-gate ruling SG16): cpu_os_usage's alert waits its duration (300 s) before it fires; the chip does not
        // wait: the FIRST reading over the threshold (a ring of ONE sample holding ONE ring record) draws it.
        Assert.True(Of(For(s with { MachineCpu = new[] { rec } }), LiveChipKind.Cpu).Count() == 1, "T5: the chip shows on the first reading over the threshold; it does not wait");
        Assert.Equal(96, chip.MachinePercent);
        Assert.Equal(30, chip.SqlPercent);
        Assert.Equal(66, chip.OtherPercent);
        Assert.Equal(LiveTileLevel.Critical, chip.Level);   // 96 breaches cpu_os_usage's critical 95 here
        var warn = LiveChipMath.For(s, new[] { s }, s.ServerUtc, Rules with { CpuOsUsage = CpuAlert with { Critical = 99 } });
        Assert.Equal(LiveTileLevel.Warning, Assert.Single(Of(warn, LiveChipKind.Cpu)).Level);
        // C4: the EFFECTIVE threshold, never a literal: a lowered warning makes a 60% machine a chip.
        var (low, _) = Cpu(20, 40);
        Assert.Empty(Of(For(low), LiveChipKind.Cpu));
        Assert.Single(Of(LiveChipMath.For(low, new[] { low }, low.ServerUtc, Rules with { CpuOsUsage = CpuAlert with { Warning = 50 } }), LiveChipKind.Cpu));
        // An alert turned off or missing: no CPU chip (its muted text is the rest's row T1).
        Assert.Empty(Of(LiveChipMath.For(s, new[] { s }, s.ServerUtc, Rules with { CpuOsUsage = CpuAlert with { Enabled = false } }), LiveChipKind.Cpu));
        Assert.Empty(Of(LiveChipMath.For(s, new[] { s }, s.ServerUtc, Rules with { CpuOsUsage = null }), LiveChipKind.Cpu));
    }

    [Fact]
    public void C2r_SQL_the_larger_share_draws_no_CPU_chip()
    {
        Assert.Empty(Of(For(Cpu(70, 4).Sample), LiveChipKind.Cpu));
        Assert.Empty(Of(For(Cpu(48, 4).Sample), LiveChipKind.Cpu));   // everything else 48, equal: not greater
    }

    [Fact]
    public void C3r_no_idle_figure_draws_no_CPU_chip() => Assert.Empty(Of(For(Cpu(30, null).Sample), LiveChipKind.Cpu));

    [Fact]
    public void C4r_no_record_at_or_before_the_shown_time_or_one_too_old_draws_no_CPU_chip()
    {
        var (s, rec) = Cpu(30, 4);
        Assert.Empty(Of(LiveChipMath.For(null, new[] { s }, s.ServerUtc!.Value.AddSeconds(-1), Rules), LiveChipKind.Cpu));
        Assert.Empty(Of(LiveChipMath.For(null, new[] { s }, rec.ServerUtc.AddSeconds(-1), Rules), LiveChipKind.Cpu));
        var (old, _) = Cpu(30, 4, (int)LiveLaneGeometry.MachineJoin.TotalSeconds + 1);   // C6: past the lane's own join span
        Assert.Empty(Of(For(old), LiveChipKind.Cpu));
    }

    [Fact]
    public void PR_C6r_a_breaching_ring_record_older_than_the_machine_join_span_draws_no_CPU_chip()
    {
        // C6 (gate finding GF2; mutation PR-C6r: the age check removed from the CPU chip, RED). The ring holds ONLY the edited
        // record, so no fresher real record can be chosen instead: the capture's newest record, its figures set to SQL 30,
        // idle 4 (machine 96, breaching), its time moved back. One second past MachineJoin: no chip; exactly MachineJoin: the
        // chip (the boundary: "older than" is strict).
        var (s0, _) = Captured();
        Assert.NotEmpty(s0.MachineCpu!);   // positive control: the real capture read the ring
        var shown = s0.ServerUtc!.Value;
        LiveChipSet OnlyRecordAged(TimeSpan age)
        {
            var rec = s0.MachineCpu![^1] with { ServerUtc = shown - age, SqlPercent = 30, IdlePercent = 4 };
            var s = s0 with { MachineCpu = new[] { rec } };
            return LiveChipMath.For(s, new[] { s }, shown, Rules);
        }
        Assert.Empty(Of(OnlyRecordAged(LiveLaneGeometry.MachineJoin + TimeSpan.FromSeconds(1)), LiveChipKind.Cpu));
        var chip = Assert.Single(Of(OnlyRecordAged(LiveLaneGeometry.MachineJoin), LiveChipKind.Cpu));
        Assert.Equal(96, chip.MachinePercent);
    }


    [Fact]
    public void N1_no_sample_and_no_shown_time_draws_nothing() =>
        Assert.Same(LiveChipSet.Empty, LiveChipMath.For(null, Array.Empty<LiveSample>(), null, Rules));

    [Fact]
    public void N2a_live_with_a_gap_last_keeps_the_slow_chip_and_draws_no_per_tick_chip()
    {
        // Live, last sample a Gap: the page's Shown is NULL and its TileShownUtc is the newest Data sample's time.
        var (s, _) = Cpu(30, 4);
        var gap = new LiveSample { Kind = LiveSampleKind.Gap, Server = Server, GapReason = LiveGapReason.Timeout };
        var set = LiveChipMath.For(null, new[] { s, gap }, s.ServerUtc, Rules);
        Assert.Single(Of(set, LiveChipKind.Cpu));
        Assert.Empty(set.Chips.Where(c => c.Kind != LiveChipKind.Cpu));
        Assert.Empty(set.Gaps);
    }

    [Fact]
    public void N2b_pinned_on_a_gap_draws_no_per_tick_chip_and_the_slow_chip_at_the_shown_time()
    {
        var (s, _) = Cpu(30, 4);
        var gap = new LiveSample { Kind = LiveSampleKind.Gap, Server = Server, GapReason = LiveGapReason.Timeout };
        var set = LiveChipMath.For(gap, new[] { s, gap }, s.ServerUtc!.Value.AddSeconds(2), Rules);
        Assert.Single(Of(set, LiveChipKind.Cpu));
        Assert.Empty(set.Chips.Where(c => c.Kind != LiveChipKind.Cpu));
    }

    [Fact]
    public void P_a_pinned_sample_shows_its_own_per_tick_chips_and_slow_chips_at_or_before_it()
    {
        // Pinned on capture 1 (idle holders, backup) while a newer sample (no holders, SQL the larger CPU share) is in the
        // ring: the per-tick chips are capture 1's, the CPU chip resolves at capture 1's time.
        var (s1, _) = Cpu(30, 4);
        var newer = WithRows(s1, Array.Empty<LiveSessionRow>()) with
        {
            ServerUtc = s1.ServerUtc!.Value.AddSeconds(2), ServerLocal = s1.ServerLocal!.Value.AddSeconds(2),
            MachineCpu = new[] { new LiveMachineCpu(s1.ServerUtc!.Value.AddSeconds(1), 90, 4) },
        };
        var set = LiveChipMath.For(s1, LiveChipSamples.Watched(s1, 12).Append(newer).ToArray(), s1.ServerUtc, Rules);   // SG3: the backup watched 12 s
        Assert.Single(Of(set, LiveChipKind.Idle));
        Assert.Single(Of(set, LiveChipKind.Maint));
        Assert.Equal(30, Assert.Single(Of(set, LiveChipKind.Cpu)).SqlPercent);
        Assert.Empty(Of(LiveChipMath.For(newer, new[] { s1, newer }, newer.ServerUtc, Rules), LiveChipKind.Cpu));   // the newer record: SQL 90
    }

    // ── census 6(a): the MAINT commands against the P2 records ──

    /// <summary>
    /// The statements each word names (SR2, ruling SG12). Only DBCC running and Index maintenance running name two or more,
    /// so only under them may one command string be recorded for two statements.
    /// </summary>
    private static readonly IReadOnlyDictionary<LiveMaintWord, string[]> WordStatements = new Dictionary<LiveMaintWord, string[]>
    {
        [LiveMaintWord.Backup] = new[] { "BACKUP DATABASE" },
        [LiveMaintWord.LogBackup] = new[] { "BACKUP LOG" },
        [LiveMaintWord.Dbcc] = new[] { "DBCC CHECKDB", "DBCC CHECKTABLE", "ALTER INDEX REORGANIZE" },
        [LiveMaintWord.IndexMaintenance] = new[] { "ALTER INDEX REBUILD", "ALTER INDEX REORGANIZE" },
        [LiveMaintWord.IndexBuild] = new[] { "CREATE INDEX" },
    };

    [Fact]
    public void C6a_the_maint_commands_are_exactly_the_p2_records()
    {
        // instances' records; it reads text files, not the server): every command string P2 saw for a statement of the three
        // families maps THROUGH THE RULE (LiveChipMath.MaintWordOf) to exactly ONE word, and that word names every statement the
        // string was recorded for (WordStatements). A string equal to "DBCC" or starting "DBCC " is the DBCC word; one equal to
        // "ALTER INDEX" or starting "ALTER INDEX " is the Index maintenance word. Only under those two words may one string be
        // recorded for two statements (bare "DBCC": CHECKDB, CHECKTABLE and ALTER INDEX REORGANIZE; "ALTER INDEX": REBUILD and
        // REORGANIZE); a string recorded for two statements under any other word fails. The exact keys (MaintCommands) are
        // exactly the records' strings the two rules do not take, and every word is reached. The strings the small gate's tight
        // poll saw beyond the records are fed too. Mutations: a key added (C6a-key-added), the DBCC rule given another word
        // (PR-M6a), the rule put back to exact keys (PR-M6b) (each RED).
        var statements = new Dictionary<string, HashSet<string>>(StringComparer.OrdinalIgnoreCase);
        foreach (var tag in new[] { "new2022", "old2017" })
        {
            var lines = File.ReadAllLines(Path.Combine(AppContext.BaseDirectory, "Fixtures", "LiveSampler", $"maint-commands-{tag}.txt"))
                .Where(l => l.Length > 0 && l[0] != '#').Select(l => l.Split('\t')).ToList();
            Assert.NotEmpty(lines);
            foreach (var f in lines.Where(f => f[2] == "family"))
            {
                if (!statements.TryGetValue(f[0], out var of)) statements[f[0]] = of = new HashSet<string>(StringComparer.Ordinal);
                of.Add(f[1]);
            }
        }
        static bool Rule(string c, string key) => c == key || c.StartsWith(key + " ", StringComparison.Ordinal);
        var exact = new Dictionary<string, LiveMaintWord>(StringComparer.OrdinalIgnoreCase);
        var reached = new HashSet<LiveMaintWord>();
        foreach (var (command, of) in statements)
        {
            var got = LiveChipMath.MaintWordOf(command);
            Assert.True(got != null, $"P2 recorded \"{command}\", which maps to no word");
            var word = got!.Value;
            reached.Add(word);
            foreach (var statement in of)
                Assert.True(WordStatements[word].Contains(statement), $"P2 recorded \"{command}\" for \"{statement}\", which its word {word} does not name");
            // A string recorded for two statements is allowed only under a word that names both (SG12).
            if (of.Count > 1)
                Assert.True(word is LiveMaintWord.Dbcc or LiveMaintWord.IndexMaintenance, $"P2 recorded \"{command}\" for {of.Count} statements, under {word}");
            if (Rule(command, "DBCC")) Assert.Equal(LiveMaintWord.Dbcc, word);
            else if (Rule(command, "ALTER INDEX")) Assert.Equal(LiveMaintWord.IndexMaintenance, word);
            else exact[command] = word;
        }
        Assert.True(statements["DBCC"].Count > 1);          // positive controls: both shared strings are in the records
        Assert.True(statements["ALTER INDEX"].Count > 1);
        Assert.Equal(exact.OrderBy(kv => kv.Key, StringComparer.Ordinal), LiveChipMath.MaintCommands.OrderBy(kv => kv.Key, StringComparer.Ordinal));
        Assert.Equal(Enum.GetValues<LiveMaintWord>().OrderBy(w => w), reached.OrderBy(w => w));
        foreach (var seen in new[] { "DBCC ALLOC CHECK", "DBCC SYS CHECK", "DBCC SSB CHECK", "DBCC QDS REPAIR" })
            Assert.Equal(LiveMaintWord.Dbcc, LiveChipMath.MaintWordOf(seen));
        Assert.Equal(LiveMaintWord.IndexMaintenance, LiveChipMath.MaintWordOf("ALTER INDEX (STATMAN)"));
        Assert.Null(LiveChipMath.MaintWordOf("DbccFilesCompact"));
    }

    // ── SG4 (PR-I1m) and I11: the two times through the mapper ──

    [Theory]
    [InlineData("new2022")]
    [InlineData("old2017")]
    public void SG4_PR_I1m_the_last_request_end_and_the_transaction_begin_come_from_their_own_columns(string server)
    {
        // Small-gate correction SG4: capture-4b-rest's idle holders ran a second UPDATE 6 s after BEGIN TRAN, so each one's
        // transaction began at least 5 s before its last request ended. Mutation PR-I1m: the mapper reads ordinal 28 (the
        // transaction begin) for LastRequestEndTime (RED: the difference is 0).
        var (s, ids) = Captured(server);
        foreach (var id in IdleIds(ids))
        {
            var r = Row(s, id);
            Assert.True(r.LastRequestEndTime!.Value - r.TranBeginTime!.Value >= TimeSpan.FromSeconds(5), $"{server} {id}: {r.TranBeginTime:o} to {r.LastRequestEndTime:o}");
        }
        var chip = Assert.Single(Of(For(s), LiveChipKind.Idle));
        Assert.True(chip.TranAgeSeconds - chip.AgeSeconds >= 5, $"transaction {chip.TranAgeSeconds} s, idle {chip.AgeSeconds} s");
    }

    [Fact]
    public void I11_a_transaction_that_has_written_nothing_is_drawn_as_any_holder()
    {
        // Small-gate correction SG8 (row I11): BEGIN TRAN alone, or an implicit transaction opened by a SELECT, is sleeping with
        // an open transaction; the tick does not read whether it wrote, and the chip says "transaction open", not "blocking".
        // One value of idle1's real row edited: its transaction began when its last request ended (nothing after BEGIN TRAN).
        var (s0, ids) = Captured();
        var s = Edit(OnlyIdle(s0, ids, "idle1"), ids["idle1"], r => r with { TranBeginTime = r.LastRequestEndTime });
        var chip = Assert.Single(Of(For(s), LiveChipKind.Idle));
        Assert.Equal(chip.AgeSeconds, chip.TranAgeSeconds);
    }


    [Fact]
    public void G6_the_real_reading_both_signals_off_and_tempdb_far_under_80_draws_nothing()
    {
        foreach (var server in new[] { "new2022", "old2017" })
        {
            var (s, _) = Captured(server);
            var chk = s.Chk!;
            Assert.Equal(LiveReadStatus.Read, chk.MemoryStatus);
            Assert.Equal(LiveReadStatus.Read, chk.TempdbStatus);
            Assert.False(chk.LowSignal);
            Assert.False(chk.ProcessLow);
            Assert.InRange(chk.TempdbPercent!.Value, 0.0, 79.0);
            var set = ForFull(s);
            Assert.DoesNotContain(set.Chips, c => c.Kind is LiveChipKind.MemPressure or LiveChipKind.Tempdb);
            Assert.DoesNotContain(set.Gaps, g => g.Source is LiveChipGapSource.MemoryPressure or LiveChipGapSource.TempdbSpace or LiveChipGapSource.NotReadYet);
        }
    }

    [Fact]
    public void PR_G4_one_signal_is_amber_both_red_by_os_paging_and_G4c_off_draws_none()
    {
        // Rows G4, G4b, G4c (HAND-MADE: neither signal can be forced on a shared box; the real reading has both off). Mutation
        // PR-G4: the pressure chip coloured by a constant (RED on G4b, both signals: red at os_paging's critical 1).
        var (s0, _) = Captured();
        var one = Assert.Single(Of(ForFull(WithChk(s0, c => c with { LowSignal = true })), LiveChipKind.MemPressure));
        Assert.Equal(LiveTileLevel.Warning, one.Level);
        Assert.True(one.LowSignal);
        Assert.Equal(LiveTileLevel.Warning, Assert.Single(Of(ForFull(WithChk(s0, c => c with { ProcessLow = true })), LiveChipKind.MemPressure)).Level);
        var both = WithChk(s0, c => c with { LowSignal = true, ProcessLow = true });
        Assert.Equal(LiveTileLevel.Critical, Assert.Single(Of(ForFull(both), LiveChipKind.MemPressure)).Level);
        // C4: the EFFECTIVE thresholds: os_paging's warning raised to 1 and critical to 2: one signal draws nothing, both amber.
        var raised = Full with { OsPaging = Full.OsPaging! with { Warning = 1, Critical = 2 } };
        Assert.Empty(Of(ForFull(WithChk(s0, c => c with { LowSignal = true }), raised), LiveChipKind.MemPressure));
        Assert.Equal(LiveTileLevel.Warning, Assert.Single(Of(ForFull(both, raised), LiveChipKind.MemPressure)).Level);
        // G4c: os_paging turned off: no pressure chip; the turned-off entry (row T1).
        var off = ForFull(both, Full with { OsPaging = Full.OsPaging! with { Enabled = false } });
        Assert.Empty(Of(off, LiveChipKind.MemPressure));
        Assert.Contains(off.Gaps, g => g.Source == LiveChipGapSource.AlertOff && g.Name == "Memory Pressure Signal");
        // G4L: the sample's IsLinux rides on the chip (the layout never says Windows then).
        Assert.True(Assert.Single(Of(ForFull(both with { IsLinux = true }), LiveChipKind.MemPressure)).IsLinux);
    }

    [Fact]
    public void PR_G5_a_refused_memory_read_is_a_muted_entry_and_G5b_any_other_error_too()
    {
        // Rows G5, G5b (mutation PR-G5: the could-not-check drawn as nothing, RED). G5 is the REAL connect-only capture.
        var (co, _) = Captured("new2022-connectonly", 1);
        Assert.Contains(ForFull(co).Gaps, g => g.Source == LiveChipGapSource.MemoryPressure && g.Error == 300);
        var (s0, _) = Captured();
        var g5b = ForFull(WithChk(s0, c => c with { MemoryStatus = LiveReadStatus.Failed, MemoryError = 1222, LowSignal = false, ProcessLow = false }));
        Assert.Contains(g5b.Gaps, g => g.Source == LiveChipGapSource.MemoryPressure && g.Error == 1222);
        Assert.Empty(Of(g5b, LiveChipKind.MemPressure));
    }

    [Fact]
    public void PR_S1_tempdb_over_its_warning_is_amber_S1b_over_critical_red_S1c_at_80_nothing()
    {
        // Rows S1, S1b, S1c (one value of the real reading edited). Mutation PR-S1: a literal 80 instead of the effective
        // threshold (RED: tempdb_space_used's warning set to 0 makes the REAL reading, under 1%, a chip).
        var (s0, _) = Captured();
        Assert.Equal(LiveTileLevel.Warning, Assert.Single(Of(ForFull(WithChk(s0, c => c with { TempdbPercent = 86 })), LiveChipKind.Tempdb)).Level);
        Assert.Equal(86.0, Assert.Single(Of(ForFull(WithChk(s0, c => c with { TempdbPercent = 86 })), LiveChipKind.Tempdb)).Value);
        Assert.Equal(LiveTileLevel.Critical, Assert.Single(Of(ForFull(WithChk(s0, c => c with { TempdbPercent = 95 })), LiveChipKind.Tempdb)).Level);
        Assert.Empty(Of(ForFull(WithChk(s0, c => c with { TempdbPercent = 80 })), LiveChipKind.Tempdb));   // greater_than: 80 is not over 80
        var zero = Full with { TempdbSpaceUsed = Full.TempdbSpaceUsed! with { Warning = 0 } };
        Assert.Equal(LiveTileLevel.Warning, Assert.Single(Of(ForFull(s0, zero), LiveChipKind.Tempdb)).Level);
    }

    [Fact]
    public void S3_S3b_S4_a_failed_or_sizeless_tempdb_read_is_a_muted_entry_and_S6_off_is_said_once()
    {
        var (co, _) = Captured("new2022-connectonly", 1);
        Assert.Contains(ForFull(co).Gaps, g => g.Source == LiveChipGapSource.TempdbSpace && g.Error == 300);   // S3, the real refusal
        var (s0, _) = Captured();
        Assert.Contains(ForFull(WithChk(s0, c => c with { TempdbStatus = LiveReadStatus.Failed, TempdbError = 1222, TempdbPercent = null })).Gaps,
            g => g.Source == LiveChipGapSource.TempdbSpace && g.Error == 1222);                                   // S3b
        Assert.Contains(ForFull(WithChk(s0, c => c with { TempdbPercent = null })).Gaps, g => g.Source == LiveChipGapSource.TempdbSpace && g.Error == null);   // S4
        var off = ForFull(WithChk(s0, c => c with { TempdbPercent = 95 }), Full with { TempdbSpaceUsed = Full.TempdbSpaceUsed! with { Enabled = false } });
        Assert.Empty(Of(off, LiveChipKind.Tempdb));
        Assert.Single(off.Gaps, g => g.Source == LiveChipGapSource.AlertOff && g.Name == "TempDB Space Used");      // S6 = T1
    }

    [Fact]
    public void PR_T1r_a_turned_off_tempdb_alert_adds_no_read_entry_failed_or_not_read_yet()
    {
        // Rows S6 and T1 (rest-gate ruling SG14; mutation PR-T1r: the chk reader keeps tempdb when its alert is off, RED): an
        // alert turned off draws no chip AND no read entry; T1's one turned-off entry says it. (1) tempdb_space_used off and the
        // real reading's tempdb read edited to Failed (error 1222): the turned-off entry alone, no "could not check". (2) The
        // real not-due capture (no chk reading) with os_paging off too: the two turned-off entries alone, no "checking".
        var (s0, _) = Captured();
        var failedRead = WithChk(s0, c => c with { TempdbStatus = LiveReadStatus.Failed, TempdbError = 1222, TempdbPercent = null });
        Assert.Contains(ForFull(failedRead).Gaps, g => g.Source == LiveChipGapSource.TempdbSpace && g.Error == 1222);   // positive control: alert on
        var tempdbOff = Full with { TempdbSpaceUsed = Full.TempdbSpaceUsed! with { Enabled = false } };
        var failed = ForFull(failedRead, tempdbOff);
        Assert.All(failed.Gaps, g => Assert.Equal(LiveChipGapSource.AlertOff, g.Source));
        Assert.Equal("TempDB Space Used", Assert.Single(failed.Gaps).Name);
        var (three, _) = Captured("new2022", 3);
        Assert.Null(three.Chk);   // positive control: the real not-due capture holds no chk reading
        var bothOff = ForFull(three, tempdbOff with { OsPaging = Full.OsPaging! with { Enabled = false } });
        Assert.All(bothOff.Gaps, g => Assert.Equal(LiveChipGapSource.AlertOff, g.Source));
        Assert.Equal(new[] { "Memory Pressure Signal", "TempDB Space Used" }, bothOff.Gaps.Select(g => g.Name).OrderBy(n => n, StringComparer.Ordinal).ToArray());
    }

    [Fact]
    public void PR_S8_a_chk_reading_older_than_two_periods_is_not_read_yet_and_S7_none_yet_is_too()
    {
        // Mutation PR-S8: a chip from a slow reading past C6's age (RED). The real reading with tempdb edited to 95.
        var (s0, _) = Captured();
        var s = WithChk(s0, c => c with { TempdbPercent = 95 });
        var ring = new[] { s };
        var fresh = LiveChipMath.For(null, ring, s.ServerUtc!.Value + LiveChipMath.ChkMaxAge - TimeSpan.FromSeconds(1), Full);
        Assert.Single(Of(fresh, LiveChipKind.Tempdb));
        var stale = LiveChipMath.For(null, ring, s.ServerUtc!.Value + LiveChipMath.ChkMaxAge + TimeSpan.FromSeconds(1), Full);
        Assert.Empty(Of(stale, LiveChipKind.Tempdb));
        Assert.Single(stale.Gaps, g => g.Source == LiveChipGapSource.NotReadYet);
        // S7: shown before the first chk reading (the real -3 capture holds none): one "not read yet"; N1: no time, nothing.
        var (three, _) = Captured("new2022", 3);
        Assert.Single(ForFull(three).Gaps, g => g.Source == LiveChipGapSource.NotReadYet);
        Assert.Same(LiveChipSet.Empty, LiveChipMath.For(null, Array.Empty<LiveSample>(), null, Full));
    }

    [Fact]
    public void MI_hand_made_an_error_on_both_reads_is_two_muted_entries_and_never_absent()
    {
        // Row MI (Azure SQL Managed Instance; no MI here: UNTESTED live; this shape is HAND-MADE and LABELLED): each new read
        // sits in its own TRY/CATCH, so an error is "could not check", never nothing. Row V16 (SQL Server 2016): every column
        // read exists on 2016 (BELIEVED, documented); no 2016 instance here: UNTESTED.
        var (s0, _) = Captured();
        var mi = WithChk(s0, c => new LiveChkReading(LiveReadStatus.Failed, 208, false, false, LiveReadStatus.Failed, 208, null));
        var set = ForFull(mi);
        Assert.Contains(set.Gaps, g => g.Source == LiveChipGapSource.MemoryPressure && g.Error == 208);
        Assert.Contains(set.Gaps, g => g.Source == LiveChipGapSource.TempdbSpace && g.Error == 208);
    }
}
