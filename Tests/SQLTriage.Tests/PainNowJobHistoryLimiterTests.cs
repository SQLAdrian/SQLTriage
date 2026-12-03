/* In the name of God, the Merciful, the Compassionate */

using System;
using System.Collections.Generic;
using System.Linq;
using FluentAssertions;
using SQLTriage.Data.Services;
using Xunit;

namespace SQLTriage.Tests;

/// <summary>
/// The "What hurts now" job history limiter signal (lane bundle-agent-job-history-limiter-checks, 2026-11-19), from pure
/// fixtures: one case per shape row L0 to L19 of the lane's brief, and two over the sampler's batch text.
/// Invariant: the limiter (msdb.dbo.sp_jobhistory_row_limiter) is reported when a run of it is in flight for 30 s or more,
/// when sessions wait behind it that long, or when it used 20 ms of CPU or more per second of the watched window; the
/// advice never says to KILL it; a section that failed is "not visible" and a section that does not apply is neither
/// checked nor "not visible". The numbers and sentences below are written out, never read from the analyzer's constants,
/// so a changed constant goes red here. Declared mutations: M3-1 the 30 s boundary moved to 31 (L6); M3-2 the CPU reset
/// rule removed (L13); M3-3 a section that does not apply listed as checked (L2); M3-4 the "Do not KILL it blind" sentence
/// emptied (L6); M3-5 the sampler's objectid predicate removed (the batch-text case). The live proof is
/// PainNowJobHistoryLimiterLiveTests.
/// </summary>
public sealed class PainNowJobHistoryLimiterTests
{
    private static readonly DateTime T0 = new(2026, 11, 19, 1, 0, 0, DateTimeKind.Utc);
    private static readonly DateTime Start = new(2026, 11, 18, 8, 0, 0);
    private static readonly DateTime Cached = new(2026, 11, 18, 9, 0, 0);
    private const string Limiter = PainNowSampler.Sections.Limiter;

    private const string RunningTitle = "SQL Agent job history limiter is running";
    private const string CpuTitle = "SQL Agent job history limiter is using CPU";
    private const string DoNotKill = "Do not KILL it blind: its deletes are one open transaction. Read the msdb log space and who waits behind it first, then turn the limiter off with msdb.dbo.sp_set_sqlagent_properties.";
    private const string TurnOff = "Turn the limiter off with msdb.dbo.sp_set_sqlagent_properties.";

    /// <summary>A server where every other signal is quiet; only the limiter members vary.</summary>
    private static PainNowSnapshot Snap(double atSeconds, LimiterRow? limiter, Dictionary<string, string>? unavailable = null,
        List<LogSpaceRow>? logs = null, DateTime? start = null) => new()
    {
        Server = @"MSI\NEW2022",
        SampledUtc = T0.AddSeconds(atSeconds),
        SqlServerStartTime = start ?? Start,
        HadrEnabled = false,
        Unavailable = unavailable ?? new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase),
        Workers = new WorkerRow(0, 8, 0),
        Tempdb = new TempdbRow(0),
        Logs = logs ?? new List<LogSpaceRow> { new("msdb", 12, "NOTHING", true) },
        Limiter = limiter,
    };

    private static LimiterRow Lim(long? rows = 17_000, long? runs = null, long? cpuUs = null, DateTime? cached = null,
        params LimiterRequestRow[] requests) => new(rows, runs, cpuUs, cached, requests.ToList());

    /// <summary>A limiter row with a CPU row: <paramref name="cpuUs"/> microseconds over <paramref name="runs"/> runs.</summary>
    private static LimiterRow Cpu(long cpuUs, long runs, DateTime? cached = null, params LimiterRequestRow[] requests) =>
        Lim(17_000, runs, cpuUs, cached ?? Cached, requests);

    private static LimiterRequestRow Req(int spid, long elapsedMs, int blocker = 0, string? waitType = null, int waiters = 0,
        long longestWaiterMs = 0) => new(spid, elapsedMs, 1, blocker, waitType, 1, waiters, longestWaiterMs);

    private static Dictionary<string, string> Gone(string section, string reason) =>
        new(StringComparer.OrdinalIgnoreCase) { [section] = reason };

    private static PainItem? Item(PainNowResult r) => r.Items.SingleOrDefault(i => i.Signal == PainSignal.JobHistoryLimiter);

    /// <summary>The CPU case over a 60 s window: the previous sample at 1,000,000 us and 10 runs.</summary>
    private static PainNowResult CpuPair(long currentCpuUs, long currentRuns = 40, params LimiterRequestRow[] requests) =>
        PainNowAnalyzer.Analyze(Snap(0, Cpu(1_000_000, 10)), Snap(60, Cpu(currentCpuUs, currentRuns, null, requests)));

    private static void NotApplicable(PainNowResult r)
    {
        Item(r).Should().BeNull();
        r.Checked.Should().NotContain(PainSignal.JobHistoryLimiter);
        r.WarmingUp.Should().NotContain(PainSignal.JobHistoryLimiter);
        r.NotVisible.Select(g => g.Signal).Should().NotContain(PainSignal.JobHistoryLimiter);
    }

    private static void NotVisible(PainNowResult r, string reason)
    {
        Item(r).Should().BeNull();
        r.Checked.Should().NotContain(PainSignal.JobHistoryLimiter);
        r.WarmingUp.Should().NotContain(PainSignal.JobHistoryLimiter);
        r.NotVisible.Should().ContainSingle(g => g.Signal == PainSignal.JobHistoryLimiter).Which.Reason.Should().Be(reason);
    }

    // ── L0 to L2: applicability and visibility ───────────────────────────────────────

    [Fact]
    public void L0_a_snapshot_with_no_limiter_row_and_no_reason_is_not_applicable()
    {
        // The shape every fake written before this signal sends, and the shape of an engine with no SQL Server Agent.
        NotApplicable(PainNowAnalyzer.Analyze(null, Snap(0, null)));
        NotApplicable(PainNowAnalyzer.Analyze(Snap(0, null), Snap(60, null)));
        NotApplicable(PainNowAnalyzer.Analyze(Snap(0, Cpu(1_000_000, 10)), Snap(60, null)));
    }

    [Fact]
    public void L1_a_limiter_section_that_failed_is_not_visible_with_its_reason()
    {
        const string noPermission = "not visible to this login: needs VIEW SERVER STATE";
        PainNowSampler.Batch.Should().Contain("N'" + noPermission + "'");
        // Gate G-1: PainNowLiveTests.Live_one_failing_signal_does_not_blank_the_others_under_low_privilege_fixtures
        // accepts a number-0 reason only when it says what is not visible. That class is [LiveFact], so this pins it here.
        noPermission.Should().Contain(" visible", "a failed section carries its error number or says what is not visible");
        NotVisible(PainNowAnalyzer.Analyze(null, Snap(0, null, Gone(Limiter, noPermission))), noPermission);
        // Any error: the reader's "error N: message" shape, with a usable previous sample that did answer.
        const string error = "error 300: VIEW SERVER STATE permission was denied on object 'server', database 'master'.";
        NotVisible(PainNowAnalyzer.Analyze(Snap(0, Cpu(1_000_000, 10)), Snap(60, null, Gone(Limiter, error))), error);
    }

    [Fact]
    public void L2_an_engine_without_agent_is_not_applicable_and_an_unproved_platform_or_a_hidden_procedure_is_not_visible()
    {
        // L2a: Express (EngineEdition 4) and Azure SQL Database (5): the sampler writes no row and no reason.
        var noAgent = PainNowAnalyzer.Analyze(Snap(0, null), Snap(60, null));
        NotApplicable(noAgent);
        noAgent.Checked.Should().Equal(PainSignal.Blocking, PainSignal.Waits, PainSignal.Workers, PainSignal.MemoryGrants,
            PainSignal.Storage, PainSignal.Tempdb, PainSignal.Log, PainSignal.Jobs);

        // L2b: Managed Instance, Linux or another edition: the sampler's own reason, number 0.
        foreach (var reason in new[] { "not proved on Azure SQL Managed Instance", "not proved on SQL Server on Linux", "not proved on this engine edition" })
        {
            PainNowSampler.Batch.Should().Contain("N'" + reason + "'");
            NotVisible(PainNowAnalyzer.Analyze(null, Snap(0, null, Gone(Limiter, reason))), reason);
        }

        // L2c: EngineEdition 2 or 3 and the procedure is not visible to the login.
        const string hidden = "msdb.dbo.sp_jobhistory_row_limiter is not visible to this login";
        PainNowSampler.Batch.Should().Contain("N'" + hidden + "'");
        NotVisible(PainNowAnalyzer.Analyze(null, Snap(0, null, Gone(Limiter, hidden))), hidden);
    }

    // ── L3 to L5: quiet ──────────────────────────────────────────────────────────────

    [Fact]
    public void L3_with_no_usable_previous_sample_the_request_part_is_judged_and_the_cpu_part_is_not()
    {
        // No previous sample: a CPU total that would be far over the line as a rate is not a rate.
        var first = PainNowAnalyzer.Analyze(null, Snap(0, Cpu(7_000_000_000, 40)));
        Item(first).Should().BeNull();
        first.Checked.Should().Contain(PainSignal.JobHistoryLimiter);
        first.WarmingUp.Should().NotContain(PainSignal.JobHistoryLimiter);

        // A stale previous sample (301 s at the default bound) is no previous sample.
        var stale = PainNowAnalyzer.Analyze(Snap(0, Cpu(1_000_000, 10)), Snap(301, Cpu(7_000_000_000, 40)));
        Item(stale).Should().BeNull();
        stale.Checked.Should().Contain(PainSignal.JobHistoryLimiter);

        // The request part still fires on a first sample.
        var running = PainNowAnalyzer.Analyze(null, Snap(0, Cpu(7_000_000_000, 40, null, Req(77, 30_000))));
        Item(running)!.Title.Should().Be(RunningTitle);
        Item(running)!.Detail.Should().NotContain("It used");
    }

    [Fact]
    public void L4_a_cpu_delta_under_20_ms_per_second_raises_nothing()
    {
        // 1,140,000 us over 60 s = 19 ms/s.
        var r = CpuPair(1_000_000 + 1_140_000);
        Item(r).Should().BeNull();
        r.Checked.Should().Contain(PainSignal.JobHistoryLimiter);
        r.NotVisible.Should().BeEmpty();
    }

    [Fact]
    public void L5_a_request_of_29_999_ms_with_no_waiters_raises_nothing()
    {
        var r = PainNowAnalyzer.Analyze(null, Snap(0, Lim(17_000, null, null, null, Req(77, 29_999))));
        Item(r).Should().BeNull();
        r.Checked.Should().Contain(PainSignal.JobHistoryLimiter);
    }

    // ── L6 to L10: the request part ──────────────────────────────────────────────────

    [Fact]
    public void L6_a_request_of_30_000_ms_is_a_warning_with_the_exact_text()
    {
        var item = Item(PainNowAnalyzer.Analyze(null, Snap(0, Lim(17_000, null, null, null, Req(77, 30_000)))))!;
        item.Severity.Should().Be(PainSeverity.Warning);
        item.Title.Should().Be(RunningTitle);
        item.Value.Should().Be("session 77, 30 s");
        item.Where.Should().Be("msdb.dbo.sp_jobhistory_row_limiter");
        item.DrillHref.Should().Be("/sessions");
        item.WindowSeconds.Should().BeNull();
        item.Impact.Should().Be(30, "the request part's impact is its seconds");
        item.Detail.Should().Be("Session 77 has run for 30 s. msdb.dbo.sysjobhistory holds 17,000 row(s). msdb log 12% used. " + DoNotKill);
    }

    [Fact]
    public void L7_a_request_of_300_000_ms_is_critical()
    {
        var item = Item(PainNowAnalyzer.Analyze(null, Snap(0, Lim(17_000, null, null, null, Req(77, 300_000)))))!;
        item.Severity.Should().Be(PainSeverity.Critical);
        item.Title.Should().Be(RunningTitle);
        item.Value.Should().Be("session 77, 5 min");
        Item(PainNowAnalyzer.Analyze(null, Snap(0, Lim(17_000, null, null, null, Req(77, 299_999)))))!.Severity.Should().Be(PainSeverity.Warning);
    }

    [Fact]
    public void L8_a_short_request_with_three_waiters_the_longest_45_s_is_a_warning_that_names_them()
    {
        var item = Item(PainNowAnalyzer.Analyze(null, Snap(0, Lim(17_000, null, null, null, Req(77, 2_000, waiters: 3, longestWaiterMs: 45_000)))))!;
        item.Severity.Should().Be(PainSeverity.Warning);
        item.Title.Should().Be(RunningTitle);
        item.Value.Should().Be("3 session(s) waiting 45 s");
        item.DrillHref.Should().Be("/sessions");
        item.Impact.Should().Be(45, "the longest waiter's seconds, the larger of the two");
        item.Detail.Should().Be("Session 77 has run for 2 s. 3 session(s) wait behind it, the longest 45 s. "
            + "msdb.dbo.sysjobhistory holds 17,000 row(s). msdb log 12% used. " + DoNotKill);
    }

    [Fact]
    public void L9_a_request_that_is_itself_blocked_says_what_it_waits_on_and_behind_whom()
    {
        var item = Item(PainNowAnalyzer.Analyze(null, Snap(0, Lim(17_000, null, null, null, Req(77, 40_000, blocker: 55, waitType: "LCK_M_X")))))!;
        item.Severity.Should().Be(PainSeverity.Warning);
        item.Value.Should().Be("session 77, 40 s");
        item.Detail.Should().StartWith("Session 77 has run for 40 s and waits on LCK_M_X behind session 55. ");
        item.Detail.Should().EndWith(DoNotKill);
    }

    [Fact]
    public void L10_two_limiter_requests_give_one_item_for_the_one_no_other_limiter_blocks()
    {
        // Session 61 has run longer on the clock, but it queues behind limiter session 60: the head is 60.
        var r = PainNowAnalyzer.Analyze(null, Snap(0, Lim(17_000, null, null, null,
            Req(61, 90_000, blocker: 60, waitType: "LCK_M_X"),
            Req(60, 50_000, waiters: 1, longestWaiterMs: 48_000))));
        r.Items.Count(i => i.Signal == PainSignal.JobHistoryLimiter).Should().Be(1);
        var item = Item(r)!;
        item.Severity.Should().Be(PainSeverity.Warning);
        item.Value.Should().Be("session 60, 50 s");
        item.Detail.Should().Be("Session 60 has run for 50 s. 1 session(s) wait behind it, the longest 48 s. 1 more limiter session(s). "
            + "msdb.dbo.sysjobhistory holds 17,000 row(s). msdb log 12% used. " + DoNotKill);

        // Two limiter sessions that do not block each other: the longest is the one named.
        var apart = Item(PainNowAnalyzer.Analyze(null, Snap(0, Lim(17_000, null, null, null, Req(60, 35_000), Req(61, 95_000)))))!;
        apart.Value.Should().Be("session 61, 95 s");
        apart.Detail.Should().Contain("1 more limiter session(s).");
    }

    [Fact]
    public void A_request_with_a_negative_elapsed_or_wait_time_is_not_judged()
    {
        Item(PainNowAnalyzer.Analyze(null, Snap(0, Lim(17_000, null, null, null, Req(77, -5, waiters: 2, longestWaiterMs: 99_000))))).Should().BeNull();
        Item(PainNowAnalyzer.Analyze(null, Snap(0, Lim(17_000, null, null, null, Req(77, 99_000, waiters: 2, longestWaiterMs: -1))))).Should().BeNull();
    }

    // ── L11 to L15: the CPU part ─────────────────────────────────────────────────────

    [Fact]
    public void L11_a_cpu_delta_of_100_ms_per_second_is_a_warning_with_the_cpu_text()
    {
        // 1,000,000 us and 10 runs, then 7,000,000 us and 40 runs, 60 s apart: 6,000 ms over 60 s = 100 ms/s, 30 runs.
        var item = Item(CpuPair(7_000_000))!;
        item.Severity.Should().Be(PainSeverity.Warning);
        item.Title.Should().Be(CpuTitle);
        item.Value.Should().Be("100 ms CPU/s");
        item.Where.Should().Be("msdb.dbo.sp_jobhistory_row_limiter");
        item.DrillHref.Should().BeNull();
        item.WindowSeconds.Should().Be(60);
        item.Impact.Should().Be(0.1, "the CPU part's impact is its rate / 1000: 100 ms/s is 0.1");
        item.Detail.Should().Be("It used 100 ms of CPU per second over the last 60 s (30 run(s)). "
            + "msdb.dbo.sysjobhistory holds 17,000 row(s). msdb log 12% used. " + TurnOff);
        item.Detail.Should().NotContain("KILL");

        // The boundary: 20 ms/s is a warning (1,200,000 us over 60 s).
        Item(CpuPair(1_000_000 + 1_200_000))!.Severity.Should().Be(PainSeverity.Warning);
    }

    [Fact]
    public void L12_a_cpu_delta_of_200_ms_per_second_or_more_is_critical()
    {
        Item(CpuPair(1_000_000 + 12_000_000))!.Severity.Should().Be(PainSeverity.Critical);
        Item(CpuPair(1_000_000 + 11_999_000))!.Severity.Should().Be(PainSeverity.Warning);
    }

    [Fact]
    public void L13_a_cpu_counter_that_went_down_or_was_recached_or_a_restart_gives_no_cpu_item_and_the_request_is_still_judged()
    {
        // The CPU total is lower than the previous one.
        Item(PainNowAnalyzer.Analyze(Snap(0, Cpu(9_000_000, 10)), Snap(60, Cpu(7_000_000, 40)))).Should().BeNull();
        // The run count is lower.
        Item(PainNowAnalyzer.Analyze(Snap(0, Cpu(1_000_000, 50)), Snap(60, Cpu(7_000_000, 40)))).Should().BeNull();
        // cached_time changed (the plan left the cache and came back): the totals are not the same counter, even when higher.
        Item(PainNowAnalyzer.Analyze(Snap(0, Cpu(1_000_000, 10, Cached)), Snap(60, Cpu(7_000_000, 40, Cached.AddMinutes(5))))).Should().BeNull();
        // A restart: sqlserver_start_time changed.
        var restarted = PainNowAnalyzer.Analyze(Snap(0, Cpu(1_000_000, 10)), Snap(60, Cpu(7_000_000, 40), start: Start.AddHours(1)));
        Item(restarted).Should().BeNull();
        restarted.Checked.Should().Contain(PainSignal.JobHistoryLimiter);

        // The request part is still judged, and says nothing about CPU.
        var item = Item(PainNowAnalyzer.Analyze(Snap(0, Cpu(1_000_000, 10, Cached)),
            Snap(60, Cpu(7_000_000, 40, Cached.AddMinutes(5), Req(77, 30_000)))))!;
        item.Severity.Should().Be(PainSeverity.Warning);
        item.Title.Should().Be(RunningTitle);
        item.Detail.Should().NotContain("It used");
    }

    [Fact]
    public void L14_with_no_previous_cpu_row_or_a_previous_section_that_failed_the_cpu_part_is_not_judged()
    {
        // The previous sample answered and had no row in sys.dm_exec_procedure_stats.
        var noRow = PainNowAnalyzer.Analyze(Snap(0, Lim()), Snap(60, Cpu(7_000_000_000, 40)));
        Item(noRow).Should().BeNull();
        noRow.Checked.Should().Contain(PainSignal.JobHistoryLimiter);
        // The previous sample's limiter section failed.
        Item(PainNowAnalyzer.Analyze(Snap(0, null, Gone(Limiter, "error 300: denied")), Snap(60, Cpu(7_000_000_000, 40)))).Should().BeNull();
        // The current sample has no CPU row.
        Item(PainNowAnalyzer.Analyze(Snap(0, Cpu(1_000_000, 10)), Snap(60, Lim()))).Should().BeNull();
    }

    [Fact]
    public void L15_a_request_and_a_cpu_rate_that_both_qualify_give_one_item_with_the_higher_severity_and_both_parts()
    {
        // The request is a warning (40 s); the CPU rate is critical (200 ms/s).
        var r = CpuPair(1_000_000 + 12_000_000, 40, Req(77, 40_000));
        r.Items.Count(i => i.Signal == PainSignal.JobHistoryLimiter).Should().Be(1);
        var item = Item(r)!;
        item.Severity.Should().Be(PainSeverity.Critical);
        item.Title.Should().Be(RunningTitle);
        item.Value.Should().Be("session 77, 40 s");
        item.DrillHref.Should().Be("/sessions");
        item.WindowSeconds.Should().Be(60);
        item.Impact.Should().Be(40, "the larger of the request's 40 seconds and the CPU part's 200 / 1000");
        item.Detail.Should().Be("Session 77 has run for 40 s. It used 200 ms of CPU per second over the last 60 s (30 run(s)). "
            + "msdb.dbo.sysjobhistory holds 17,000 row(s). msdb log 12% used. " + DoNotKill);
    }

    // ── L16 to L18 ───────────────────────────────────────────────────────────────────

    [Fact]
    public void L16_with_no_msdb_log_row_or_no_log_section_the_detail_says_the_log_space_was_not_read()
    {
        var noRow = Item(PainNowAnalyzer.Analyze(null, Snap(0, Lim(17_000, null, null, null, Req(77, 30_000)),
            logs: new List<LogSpaceRow> { new("Sales", 97, "LOG_BACKUP", true) })))!;
        noRow.Detail.Should().Be("Session 77 has run for 30 s. msdb.dbo.sysjobhistory holds 17,000 row(s). msdb log space was not read. " + DoNotKill);

        var noSection = Item(PainNowAnalyzer.Analyze(null, Snap(0, Lim(17_000, null, null, null, Req(77, 30_000)),
            Gone(PainNowSampler.Sections.Log, "only the databases this login owns are visible (sys.databases needs VIEW ANY DATABASE)"))))!;
        noSection.Detail.Should().Contain(" msdb log space was not read. ");
        noSection.Detail.Should().NotContain("% used");
    }

    [Fact]
    public void L17_with_no_history_row_count_the_rows_sentence_is_omitted()
    {
        var item = Item(PainNowAnalyzer.Analyze(null, Snap(0, Lim(null, null, null, null, Req(77, 30_000)))))!;
        item.Detail.Should().Be("Session 77 has run for 30 s. msdb log 12% used. " + DoNotKill);
    }

    [Fact]
    public void L18_outside_a_usable_window_the_cpu_part_is_not_judged()
    {
        // No time between the samples, and time running backwards.
        Item(PainNowAnalyzer.Analyze(Snap(0, Cpu(1_000_000, 10)), Snap(0, Cpu(7_000_000_000, 40)))).Should().BeNull();
        Item(PainNowAnalyzer.Analyze(Snap(60, Cpu(1_000_000, 10)), Snap(0, Cpu(7_000_000_000, 40)))).Should().BeNull();
        // Over the bound in force: 601 s at a 300 s refresh (bound 600) is not judged; 320 s is.
        var bound = PainNowAnalyzer.WindowBoundFor(300);
        Item(PainNowAnalyzer.Analyze(Snap(0, Cpu(1_000_000, 10)), Snap(601, Cpu(7_000_000_000, 40)), bound)).Should().BeNull();
        Item(PainNowAnalyzer.Analyze(Snap(0, Cpu(1_000_000, 10)), Snap(320, Cpu(7_000_000_000, 40)), bound))!.Severity.Should().Be(PainSeverity.Critical);
    }

    [Fact]
    public void L19_a_short_request_with_no_waiters_and_a_cpu_rate_over_the_line_is_the_running_item_with_the_cpu_value()
    {
        // The request (2 s, no waiters) does not qualify; the CPU rate (100 ms/s over 60 s, as in L11) does. A request is
        // in flight, so the title, the drill and the last sentence are the running item's. Pinned as the code gives today.
        var r = CpuPair(7_000_000, 40, Req(77, 2_000));
        r.Items.Count(i => i.Signal == PainSignal.JobHistoryLimiter).Should().Be(1);
        var item = Item(r)!;
        item.Severity.Should().Be(PainSeverity.Warning);
        item.Title.Should().Be(RunningTitle);
        item.Value.Should().Be("100 ms CPU/s");
        item.DrillHref.Should().Be("/sessions");
        item.WindowSeconds.Should().Be(60);
        item.Impact.Should().Be(0.1);
        item.Detail.Should().Be("Session 77 has run for 2 s. It used 100 ms of CPU per second over the last 60 s (30 run(s)). "
            + "msdb.dbo.sysjobhistory holds 17,000 row(s). msdb log 12% used. " + DoNotKill);
        item.Detail.Should().EndWith(DoNotKill);
    }

    // ── the sampler's text and its registrations ─────────────────────────────────────

    /// <summary>
    /// ⚠ A TRIPWIRE on the batch's CHARACTERS, not a structural guarantee and not a run: inside the limiter section the
    /// engine edition 4/5 test (Express, Azure SQL Database: no SQL Server Agent, so no row and no reason) sits before the
    /// VIEW SERVER STATE test, so a login without the permission on those editions is not applicable, never "not visible".
    /// It compares the offsets of two substrings; it does not parse the T-SQL.
    /// </summary>
    [Fact]
    public void The_limiter_section_tests_the_engine_edition_before_the_permission()
    {
        var batch = PainNowSampler.Batch;
        var start = batch.IndexOf("-- The SQL Agent job history limiter", StringComparison.Ordinal);
        start.Should().BeGreaterThan(0);
        var end = batch.IndexOf("END TRY BEGIN CATCH INSERT @err VALUES (N'limiter', ERROR_NUMBER(), ERROR_MESSAGE()); END CATCH;", start, StringComparison.Ordinal);
        end.Should().BeGreaterThan(start);
        var section = batch.Substring(start, end - start);

        var edition = section.IndexOf("IF ISNULL(CONVERT(int, SERVERPROPERTY('EngineEdition')), -1) NOT IN (4, 5)", StringComparison.Ordinal);
        var permission = section.IndexOf("IF HAS_PERMS_BY_NAME(NULL, NULL, 'VIEW SERVER STATE') = 0", StringComparison.Ordinal);
        edition.Should().BeGreaterThan(0, "the limiter section tests for an engine with no SQL Server Agent");
        permission.Should().BeGreaterThan(0, "the limiter section tests VIEW SERVER STATE");
        edition.Should().BeLessThan(permission, "on Express and Azure SQL Database the section does not apply, whatever the login may read");
    }

    /// <summary>
    /// ⚠ A TRIPWIRE on the batch's CHARACTERS, not a run: a request is the limiter only when the statement it runs belongs
    /// to msdb.dbo.sp_jobhistory_row_limiter. Without the objectid predicate every msdb request would be reported as the
    /// limiter. The live proof that the predicate matches a real limiter run is PainNowJobHistoryLimiterLiveTests.
    /// </summary>
    [Fact]
    public void The_sampler_batch_matches_a_request_to_the_limiter_by_its_database_and_object_id()
    {
        PainNowSampler.Batch.Should().Contain(
            "WHERE st.dbid = DB_ID(N'msdb') AND st.objectid = OBJECT_ID(N'msdb.dbo.sp_jobhistory_row_limiter')");
        PainNowSampler.Batch.Should().Contain("CROSS APPLY sys.dm_exec_sql_text(r.sql_handle) st");
        PainNowSampler.Batch.Should().Contain("AND r.session_id <> @@SPID;");
        // The row count is partition statistics, never a count of the table.
        PainNowSampler.Batch.Should().Contain("msdb.sys.dm_db_partition_stats");
        PainNowSampler.Batch.Should().NotContain("COUNT(*) FROM msdb.dbo.sysjobhistory");
    }

    [Fact]
    public void The_limiter_section_is_the_panels_only_and_the_signal_has_its_name()
    {
        PainNowSampler.ChangeCheckUnreadSections.Should().Contain(Limiter);
        PainNowSampler.ChangeCheckReadSections.Should().NotContain(Limiter);
        PainNowSampler.ChangeCheckBatch.Should().NotContain("limiter");
        PainNowSampler.Batch.Should().EndWith("FROM @limreq;", "the limiter's result sets are the last two, read last");
        PainNowAnalyzer.SignalName(PainSignal.JobHistoryLimiter).Should().Be("job history limiter");
        Enum.GetValues<PainSignal>().Last().Should().Be(PainSignal.JobHistoryLimiter, "a new signal is appended last: Rank orders by the enum");
    }
}
