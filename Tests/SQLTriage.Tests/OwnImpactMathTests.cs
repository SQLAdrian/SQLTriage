/* In the name of God, the Merciful, the Compassionate */

using System;
using System.Collections.Generic;
using System.Linq;
using SQLTriage.Data.Services;
using Xunit;

namespace SQLTriage.Tests;

/// <summary>
/// Lane service-heavy-collectors-cadence-and-history-size, Part G, the small build's shape rows (meta
/// BRIEF-2026-11-23-own-impact-part-g.md: section 6 with critic rulings C1-03, C1-04, C1-09, C2-02, C2-11 and C2-14) on the pure
/// math, <see cref="OwnImpactServerState"/> and <see cref="OwnImpactMath"/>. No server, no store, no clock: every sample is built
/// here with the server's UTC clock it would carry. Collector rows (S2c, S10, S10c and the standing reasons asked once an hour)
/// are in OwnImpactCollectorTests; S24 is in OwnImpactStoreTests.
/// </summary>
public sealed class OwnImpactMathTests
{
    private static readonly OwnImpactIdentity Me = new("BOX", 4242);
    private static readonly DateTime H = new(2026, 11, 23, 5, 0, 0, DateTimeKind.Utc);

    /// <summary>login_time and sqlserver_start_time are server LOCAL time (C2-02): compared only with themselves.</summary>
    private static readonly DateTime Login0 = new(2026, 11, 23, 17, 0, 0);
    private static readonly DateTime Start0 = new(2026, 11, 17, 11, 14, 34);

    private static OwnImpactServerState NewState(int sampleSeconds = 10) => new("SRV", Me, "desktop 4242", sampleSeconds);

    private static OwnImpactSessionRow Row(int sid, long cpu, string? program = "SQLTriage", string? host = "BOX", int? pid = 4242,
        int loginMinute = 0, long reads = 0, long elapsed = 0, long tempdb = 0, long? grantKb = null, byte[]? handle = null)
        => new(sid, Login0.AddMinutes(loginMinute), host, pid, program, cpu, reads, elapsed, tempdb, grantKb, handle);

    private static OwnImpactSample Sample(DateTime now, long proc, long sched, DateTime? start, OwnImpactSessionRow[] rows,
        OwnImpactRequestRow[]? requests = null)
        => new(3, 16, now, true, true, sched, proc, start, rows, requests ?? Array.Empty<OwnImpactRequestRow>());

    /// <summary>A sample whose SQL Server CPU moved: process <paramref name="proc"/>, scheduler twice that.</summary>
    private static OwnImpactSample At(DateTime now, long proc, params OwnImpactSessionRow[] rows) => Sample(now, proc, proc * 2, Start0, rows);

    /// <summary>Closes the hour <paramref name="hourStart"/> with a sample 1 h 5 s later (its own window goes to the next hour,
    /// S30) and returns the closed row.</summary>
    private static OwnImpactHourRow Close(OwnImpactServerState s, DateTime hourStart, long proc, params OwnImpactSessionRow[] rows)
    {
        var closed = s.Good(At(hourStart.AddHours(1).AddSeconds(5), proc, rows));
        Assert.Single(closed);
        Assert.Equal(hourStart, closed[0].HourUtc);
        return closed[0];
    }

    /// <summary>Samples every <paramref name="step"/> s from <paramref name="from"/> up to and including <paramref name="to"/>;
    /// a null sample is a failed attempt at that time. Returns every closed row.</summary>
    private static List<OwnImpactHourRow> Fill(OwnImpactServerState s, DateTime from, DateTime to, Func<int, DateTime, OwnImpactSample?> sampleAt, int step = 10)
    {
        var closed = new List<OwnImpactHourRow>();
        var k = 0;
        for (var t = from; t <= to; t = t.AddSeconds(step), k++)
        {
            var smp = sampleAt(k, t);
            closed.AddRange(smp is null ? s.NotMeasured(t, "TimeoutException", standing: false) : s.Good(smp));
        }
        return closed;
    }

    private static OwnImpactSample Steady(int k, DateTime t) => At(t, 1000 + 10L * k, Row(51, 5L * k));

    // ── S2, S2b, S4: the standing answers of result set 1 ────────────────────────────────────────────────────────────────────

    [Theory]
    [InlineData(5, 16, true, OwnImpactMath.ReasonAzureSqlDatabase)]        // S4: Azure SQL Database
    [InlineData(5, 12, false, OwnImpactMath.ReasonAzureSqlDatabase)]       // S4 first, whatever else
    [InlineData(3, 12, true, OwnImpactMath.ReasonNeedsVersion)]            // S2b: SQL Server 2014
    [InlineData(3, null, true, OwnImpactMath.ReasonNeedsVersion)]          // S2b: no ProductMajorVersion
    [InlineData(2, 13, false, OwnImpactMath.ReasonNeedsPermission)]        // S2: no VIEW SERVER STATE
    [InlineData(8, 16, true, null)]                                        // S5: Managed Instance is measured
    [InlineData(3, 13, true, null)]                                        // S1: SQL Server 2016
    public void S2_S2b_S4_standing_reasons_come_from_result_set_1(int ee, int? major, bool canRead, string? reason)
    {
        Assert.Equal(reason, OwnImpactMath.StandingReason(ee, major, canRead));
        if (reason is not null) Assert.StartsWith("not measured: ", OwnImpactMath.NotMeasured(reason), StringComparison.Ordinal);
    }

    // ── M1: S8, S6, S7, S28, S29, S30, S31 ──────────────────────────────────────────────────────────────────────────────────

    /// <summary>S8: the first good sample is a BASELINE: nothing counted, though the session already holds 500 ms.</summary>
    [Fact]
    public void S8_the_first_sample_is_a_baseline_and_counts_nothing()
    {
        var s = NewState();
        Assert.Empty(s.Good(At(H.AddSeconds(5), 1000, Row(51, 500))));
        Assert.Empty(s.Good(At(H.AddSeconds(15), 1100, Row(51, 500))));
        var row = Close(s, H, 1200, Row(51, 500));
        Assert.Equal(OwnImpactMath.Measured, row.Status);
        Assert.Equal(0, row.ProcessCpuMs);
        Assert.Equal(0, row.ComputerCpuMs);
        Assert.Equal(0, row.AllCpuMs);
        Assert.Equal(100, row.ServerProcessCpuMs);
        Assert.Equal(200, row.ServerSchedCpuMs);
        Assert.Equal(2, row.Samples);
        Assert.Equal(10, row.CoveredSeconds);
    }

    /// <summary>S6: a counter lower than carried counts its current value, and the carry becomes the current value.</summary>
    [Fact]
    public void S6_a_counter_lower_than_carried_counts_its_current_value()
    {
        var s = NewState();
        s.Good(At(H.AddSeconds(5), 1000, Row(51, 500)));
        s.Good(At(H.AddSeconds(15), 1100, Row(51, 200)));   // reset: +200
        s.Good(At(H.AddSeconds(25), 1200, Row(51, 260)));   // +60
        Assert.Equal(260, Close(s, H, 1300, Row(51, 260)).ProcessCpuMs);
    }

    /// <summary>S7: a key first seen in a window (not a first sample) counts its whole current value.</summary>
    [Fact]
    public void S7_a_key_first_seen_in_a_window_counts_whole()
    {
        var s = NewState();
        s.Good(At(H.AddSeconds(5), 1000, Row(51, 100)));
        s.Good(At(H.AddSeconds(15), 1100, Row(51, 100), Row(52, 70)));
        Assert.Equal(70, Close(s, H, 1200, Row(51, 100), Row(52, 70)).ProcessCpuMs);
    }

    /// <summary>S28: a key alive across the hour change: hour H+1 counts only its value now minus the value carried from the
    /// last sample of H (the carry map is never cleared at the hour change). Mutant: clear the carry at the hour change.</summary>
    [Fact]
    public void S28_a_key_alive_across_the_hour_change_counts_only_its_new_work_in_the_next_hour()
    {
        var s = NewState();
        s.Good(At(H.AddMinutes(59).AddSeconds(40), 1000, Row(60, 100, program: "SQLTriage-HealthCheck", loginMinute: -4223)));
        s.Good(At(H.AddMinutes(59).AddSeconds(50), 1100, Row(60, 150, program: "SQLTriage-HealthCheck", loginMinute: -4223)));
        var closedH = s.Good(At(H.AddHours(1).AddSeconds(0), 1200, Row(60, 170, program: "SQLTriage-HealthCheck", loginMinute: -4223)));
        Assert.Single(closedH);
        Assert.Equal(50, closedH[0].ProcessCpuMs);
        var next = Close(s, H.AddHours(1), 1300, Row(60, 170, program: "SQLTriage-HealthCheck", loginMinute: -4223));
        Assert.Equal(20, next.ProcessCpuMs);   // 170 - 150, never 170
    }

    /// <summary>S29: a key absent from a good sample is removed at that sample, so the map holds live sessions only; a key that
    /// comes back is new and counts whole. Mutant: keep absent keys.</summary>
    [Fact]
    public void S29_a_key_absent_from_a_good_sample_is_dropped_from_the_carry()
    {
        var s = NewState();
        s.Good(At(H.AddSeconds(5), 1000, Row(51, 100), Row(52, 10)));
        Assert.Equal(2, s.CarriedKeys);
        s.Good(At(H.AddSeconds(15), 1100, Row(52, 10)));
        Assert.Equal(1, s.CarriedKeys);
        s.Good(At(H.AddSeconds(25), 1200, Row(51, 130), Row(52, 10)));
        Assert.Equal(130, Close(s, H, 1300, Row(51, 130), Row(52, 10)).ProcessCpuMs);
    }

    /// <summary>S29b (GR-7): the same session_id with a moved login_time (pooled reuse) is a NEW incarnation: its counters
    /// count from 0, and the old incarnation's high-water stays counted. Keyed by session_id alone the new incarnation's 1500
    /// would count only 500 over the old 1000 (gate mutant G2).</summary>
    [Fact]
    public void S29b_a_moved_login_time_is_a_new_incarnation_counted_from_zero()
    {
        var s = NewState();
        s.Good(At(H.AddSeconds(5), 1000, Row(51, 0)));
        s.Good(At(H.AddSeconds(15), 1100, Row(51, 1000)));
        s.Good(At(H.AddSeconds(25), 1200, Row(51, 1500, loginMinute: 7)));
        Assert.Equal(1, s.CarriedKeys);
        var row = Close(s, H, 1300, Row(51, 1500, loginMinute: 7));
        Assert.Equal(2500, row.ProcessCpuMs);
        Assert.Equal(2500, row.ComputerCpuMs);
    }

    /// <summary>S30: a window whose two samples lie in different UTC hours goes WHOLE (deltas and seconds) to the hour of its
    /// END sample.</summary>
    [Fact]
    public void S30_a_window_across_the_hour_goes_whole_to_the_hour_of_its_end_sample()
    {
        var s = NewState();
        s.Good(At(H.AddMinutes(59).AddSeconds(55), 1000, Row(51, 100)));
        var closedH = s.Good(At(H.AddHours(1).AddSeconds(5), 1100, Row(51, 140)));
        Assert.Single(closedH);
        Assert.Equal(OwnImpactMath.NotMeasured(OwnImpactMath.ReasonNoWindow), closedH[0].Status);
        Assert.Null(closedH[0].ProcessCpuMs);
        Assert.Equal(1, closedH[0].Samples);
        var next = Close(s, H.AddHours(1), 1200, Row(51, 140));
        Assert.Equal(40, next.ProcessCpuMs);
        Assert.Equal(10, next.CoveredSeconds);
        Assert.Equal(100, next.ServerProcessCpuMs);
    }

    /// <summary>S31: a window longer than 3 x SampleSeconds is counted (still a floor) but adds no covered seconds.</summary>
    [Fact]
    public void S31_a_long_window_counts_its_deltas_but_not_its_seconds()
    {
        var s = NewState(sampleSeconds: 10);
        s.Good(At(H.AddMinutes(10), 1000, Row(51, 100)));
        s.Good(At(H.AddMinutes(10).AddSeconds(40), 1100, Row(51, 130)));   // 40 s > 30 s
        s.Good(At(H.AddMinutes(10).AddSeconds(50), 1200, Row(51, 135)));   // 10 s
        var row = Close(s, H, 1300, Row(51, 135));
        Assert.Equal(35, row.ProcessCpuMs);
        Assert.Equal(10, row.CoveredSeconds);
    }

    // ── S9, S8b, S10, S10b, S10d: restarts and coverage ─────────────────────────────────────────────────────────────────────

    /// <summary>S9: a changed sqlserver_start_time, or a server CPU counter that went DOWN, resets every baseline (that sample
    /// counts nothing) and marks the hour PARTIAL even when it is fully covered.</summary>
    [Theory]
    [InlineData("start")]
    [InlineData("process")]
    [InlineData("scheduler")]
    public void S9_a_server_restart_resets_the_baselines_and_marks_the_hour_partial(string how)
    {
        var s = NewState();
        var restartAt = H.AddMinutes(30);
        var closed = Fill(s, H.AddSeconds(-10), H.AddHours(1), (k, t) =>
        {
            var after = t >= restartAt;
            var proc = after && how == "process" ? 10L * k : 100_000 + 10L * k;
            var sched = after && how == "scheduler" ? 10L * k : 300_000 + 20L * k;
            var start = after && how == "start" ? Start0.AddDays(6) : Start0;
            var cpu = after ? 1000 + 5L * k : 5L * k;   // a counter that jumps at the restart would count if not a baseline
            return Sample(t, proc, sched, start, new[] { Row(51, cpu, loginMinute: after ? 9000 : 0) });
        });
        var row = closed.Single(r => r.HourUtc == H);
        Assert.Equal(OwnImpactMath.Measured, row.Status);
        Assert.True(row.Partial);
        Assert.Equal(3590, row.CoveredSeconds);   // the restart sample makes no window; the hour is still partial
        Assert.Equal(359 * 5, row.ProcessCpuMs);  // 5 ms a window, nothing at the restart sample
    }

    /// <summary>S8b: the first hour after the sampler starts, covered under 3300 s: the row is written and is partial.</summary>
    [Fact]
    public void S8b_the_first_part_hour_is_written_and_partial()
    {
        var s = NewState();
        var closed = Fill(s, H.AddMinutes(50), H.AddHours(1), Steady);
        var row = closed.Single(r => r.HourUtc == H);
        Assert.Equal(OwnImpactMath.Measured, row.Status);
        Assert.Equal(590, row.CoveredSeconds);
        Assert.True(row.Partial);
        Assert.Equal(60, row.Samples);
        Assert.Equal(OwnImpactMath.StateNormal, row.StateAfter);
    }

    /// <summary>S10b (C2-14): one failed sample at the 10 s default makes one 20 s window; the hour is covered 3600 s and is
    /// not partial.</summary>
    [Fact]
    public void S10b_one_failed_sample_leaves_the_hour_covered_and_not_partial()
    {
        var s = NewState();
        var fail = H.AddMinutes(30);
        var closed = Fill(s, H.AddSeconds(-10), H.AddHours(1), (k, t) => t == fail ? null : Steady(k, t));
        var row = closed.Single(r => r.HourUtc == H);
        Assert.Equal(OwnImpactMath.Measured, row.Status);
        Assert.Equal(3600, row.CoveredSeconds);
        Assert.False(row.Partial);
        Assert.Equal(359, row.Samples);
    }

    /// <summary>S10d (C2-14): a 6-minute outage is one 360 s window, counted but not covered: 3240 s, partial.</summary>
    [Fact]
    public void S10d_a_six_minute_outage_makes_the_hour_partial()
    {
        var s = NewState();
        var closed = Fill(s, H.AddSeconds(-10), H.AddHours(1),
            (k, t) => t > H.AddMinutes(20) && t < H.AddMinutes(26) ? null : Steady(k, t));
        var row = closed.Single(r => r.HourUtc == H);
        Assert.Equal(3240, row.CoveredSeconds);
        Assert.True(row.Partial);
        Assert.Equal(OwnImpactMath.Measured, row.Status);
    }

    /// <summary>S10 (C2-11): an hour with no good sample still writes ONE row: not measured with the last reason, samples 0,
    /// covered 0, partial, every figure null.</summary>
    [Fact]
    public void S10_an_hour_with_no_good_sample_still_writes_one_not_measured_row()
    {
        var s = NewState();
        for (var t = H.AddSeconds(5); t < H.AddHours(1); t = t.AddMinutes(1))
            Assert.Empty(s.NotMeasured(t, "SQL error 53", standing: false));
        var closed = s.NotMeasured(H.AddHours(1).AddSeconds(5), "SQL error 53", standing: false);
        var row = Assert.Single(closed);
        Assert.Equal("not measured: SQL error 53", row.Status);
        Assert.Equal(0, row.Samples);
        Assert.Equal(0, row.CoveredSeconds);
        Assert.True(row.Partial);
        Assert.Null(row.ProcessCpuMs);
        Assert.Null(row.ComputerCpuMs);
        Assert.Null(row.ServerProcessCpuMs);
        Assert.Null(row.Top3Json);
        Assert.Null(OwnImpactMath.SharePercent(row));
    }

    /// <summary>S10e (GR-6): attempts at 13:59:58 and 15:00:03 write rows for 13 AND 14. Hour 14, which had no attempt, is
    /// not measured with the last attempt's reason, samples 0, covered 0, partial. After a good last attempt the reason is
    /// "no window in the hour"; after a failed one it is that failure.</summary>
    [Fact]
    public void S10e_every_skipped_hour_gets_a_not_measured_row_with_the_last_reason()
    {
        var thirteen = new DateTime(2026, 11, 23, 13, 0, 0, DateTimeKind.Utc);
        var good = NewState();
        good.Good(At(thirteen.AddMinutes(59).AddSeconds(48), 1000, Row(51, 0)));
        good.Good(At(thirteen.AddMinutes(59).AddSeconds(58), 1100, Row(51, 10)));
        var closed = good.Good(At(thirteen.AddHours(2).AddSeconds(3), 1200, Row(51, 20)));
        Assert.Equal(new[] { thirteen, thirteen.AddHours(1) }, closed.Select(r => r.HourUtc));
        Assert.Equal(OwnImpactMath.Measured, closed[0].Status);
        var gap = closed[1];
        Assert.Equal(OwnImpactMath.NotMeasured(OwnImpactMath.ReasonNoWindow), gap.Status);
        Assert.Equal(0, gap.Samples);
        Assert.Equal(0, gap.CoveredSeconds);
        Assert.True(gap.Partial);
        Assert.Null(gap.ComputerCpuMs);
        Assert.Equal(thirteen.AddHours(2), good.HourInProgress);

        var failing = NewState();
        Assert.Empty(failing.NotMeasured(thirteen.AddMinutes(59).AddSeconds(58), "SQL error 53", standing: false));
        var rows = failing.NotMeasured(thirteen.AddHours(2).AddSeconds(3), "SQL error 53", standing: false);
        Assert.Equal(new[] { thirteen, thirteen.AddHours(1) }, rows.Select(r => r.HourUtc));
        Assert.All(rows, r => Assert.Equal("not measured: SQL error 53", r.Status));
        Assert.Equal(0, rows[1].Samples);
    }

    /// <summary>S10e: a gap of several hours writes one row per skipped hour, in order.</summary>
    [Fact]
    public void S10e_a_three_hour_gap_writes_every_skipped_hour()
    {
        var s = NewState();
        s.NotMeasured(H.AddSeconds(5), "TimeoutException", standing: false);
        var rows = s.NotMeasured(H.AddHours(4).AddSeconds(5), "TimeoutException", standing: false);
        Assert.Equal(Enumerable.Range(0, 4).Select(i => H.AddHours(i)), rows.Select(r => r.HourUtc));
    }

    // ── SB-11: the machine figure's data ─────────────────────────────────────────────────────────────────────────────────

    /// <summary>SB-11: machine% = 100 x computer CPU ms / (logical CPUs x covered seconds x 1000). SB11-i: a partial hour's
    /// capacity is its covered seconds, not 3600. SB11-g: an unknown (NULL) or 0 CPU count, 0 covered seconds or a not
    /// measured hour (NULL computer CPU) gives null, never 0%.</summary>
    [Theory]
    [InlineData(36_000L, 4, 1800, 0.5)]      // SB11-i: 1800 s covered
    [InlineData(36_000L, 4, 3600, 0.25)]
    [InlineData(17_280L, 8, 3600, 0.06)]     // SB11-a's idle figure
    [InlineData(0L, 4, 3600, 0.0)]
    public void SB11_machine_percent_uses_the_covered_seconds(long computerMs, int cpus, int covered, double expected)
        => Assert.Equal(expected, OwnImpactMath.MachinePercent(computerMs, cpus, covered)!.Value, 6);

    [Theory]
    [InlineData(36_000L, null, 3600)]   // SB11-g: cpu_count unread
    [InlineData(36_000L, 0, 3600)]
    [InlineData(36_000L, 4, 0)]
    [InlineData(null, 4, 3600)]         // not measured
    public void SB11_machine_percent_is_null_when_it_cannot_be_known(long? computerMs, int? cpus, int covered)
        => Assert.Null(OwnImpactMath.MachinePercent(computerMs, cpus, covered));

    /// <summary>SB-11: the hour's row carries the CPU count its good samples read (server_cpu_count); an hour none read is
    /// null.</summary>
    [Fact]
    public void SB11_the_hour_row_carries_the_cpu_count_read()
    {
        var s = NewState();
        s.Good(At(H.AddSeconds(5), 1000, Row(51, 0)) with { CpuCount = 8 });
        s.Good(At(H.AddSeconds(15), 1100, Row(51, 10)) with { CpuCount = 8 });
        Assert.Equal(8, Close(s, H, 1200, Row(51, 20)).ServerCpuCount);
        var none = NewState();
        none.Good(At(H.AddSeconds(5), 1000, Row(51, 0)));
        none.Good(At(H.AddSeconds(15), 1100, Row(51, 10)));
        Assert.Null(Close(none, H, 1200, Row(51, 20)).ServerCpuCount);
    }

    // ── S11, S11b: the denominator ─────────────────────────────────────────────────────────────────────────────────────────

    /// <summary>S11: no SQL Server CPU in the windows: "not measured: no SQL Server CPU in the window", never 0%.</summary>
    [Fact]
    public void S11_no_server_cpu_is_not_measured_never_zero_percent()
    {
        var s = NewState();
        s.Good(Sample(H.AddSeconds(5), 1000, 2000, Start0, new[] { Row(51, 0) }));
        s.Good(Sample(H.AddSeconds(15), 1000, 2000, Start0, new[] { Row(51, 0) }));
        var closed = s.Good(Sample(H.AddHours(1).AddSeconds(5), 1000, 2000, Start0, new[] { Row(51, 0) }));
        var row = Assert.Single(closed);
        Assert.Equal(OwnImpactMath.NotMeasured(OwnImpactMath.ReasonNoServerCpu), row.Status);
        Assert.Null(row.ComputerCpuMs);
        Assert.Null(OwnImpactMath.SharePercent(row));
    }

    /// <summary>S11b: the process CPU counter did not move while the scheduler sum did: the share is over scheduler time and
    /// the status names it.</summary>
    [Fact]
    public void S11b_a_still_process_counter_falls_back_to_scheduler_time()
    {
        var s = NewState();
        s.Good(Sample(H.AddSeconds(5), 1000, 2000, Start0, new[] { Row(51, 0) }));
        s.Good(Sample(H.AddSeconds(15), 1000, 2400, Start0, new[] { Row(51, 8) }));
        var closed = s.Good(Sample(H.AddHours(1).AddSeconds(5), 1000, 2500, Start0, new[] { Row(51, 8) }));
        var row = Assert.Single(closed);
        Assert.Equal(OwnImpactMath.MeasuredSchedulerCpu, row.Status);
        Assert.Equal(0, row.ServerProcessCpuMs);
        Assert.Equal(400, row.ServerSchedCpuMs);
        Assert.Equal(2.0, OwnImpactMath.SharePercent(row)!.Value, 6);
    }

    // ── I2, I3: S32, S23, the program-name re-filter ────────────────────────────────────────────────────────────────────────

    /// <summary>S32: same program name, other host or other pid: in all; in this computer only when host_name matches
    /// (ignoring case); in this process only when host_process_id matches too.</summary>
    [Fact]
    public void S32_three_figures_by_program_host_and_pid()
    {
        var s = NewState();
        s.Good(At(H.AddSeconds(5), 1000));
        s.Good(At(H.AddSeconds(15), 2000,
            Row(51, 10, reads: 100, grantKb: 100),             // this process
            Row(52, 20, pid: 999, reads: 200, grantKb: 50),    // this computer, another process (the service beside the desktop, S14)
            Row(53, 40, host: "OTHER", reads: 400),            // another computer
            Row(54, 80, host: "box", reads: 800)));            // this process, host name in another case
        var row = Close(s, H, 3000);
        Assert.Equal(90, row.ProcessCpuMs);
        Assert.Equal(110, row.ComputerCpuMs);
        Assert.Equal(150, row.AllCpuMs);
        Assert.Equal(1100, row.ComputerLogicalReads);
        Assert.Equal(150, row.ComputerMaxGrantKb);
        Assert.Equal(3, row.ComputerMaxSessions);
        Assert.Equal(4, row.AllMaxSessions);
        Assert.Equal(0, row.MethodCpuMs);
        Assert.Equal(11.0, OwnImpactMath.SharePercent(row)!.Value, 6);   // this computer over SQL Server's process CPU
    }

    /// <summary>C1-18 test (2): only SQLTriage and SQLTriage-* are counted, whatever the server's collation matched (the C#
    /// re-filter by LiveSampleMath.IsSqlTriageApp is the guarantee).</summary>
    [Fact]
    public void Only_SQLTriage_program_names_are_counted()
    {
        var s = NewState();
        s.Good(At(H.AddSeconds(5), 1000));
        s.Good(At(H.AddSeconds(15), 2000,
            Row(51, 1, program: "SQLTriage"), Row(52, 2, program: "SQLTriage-OwnImpact"), Row(53, 4, program: "SQLTriageX"),
            Row(54, 8, program: "sqltriage"), Row(55, 16, program: null)));
        var row = Close(s, H, 3000);
        Assert.Equal(3, row.AllCpuMs);
        Assert.Equal(3, row.ProcessCpuMs);
        Assert.Equal(2, row.MethodCpuMs);
        Assert.Equal(2, row.AllMaxSessions);
    }

    /// <summary>S23: the sampler's own held session (SQLTriage-OwnImpact, this process) is inside all three figures and is
    /// the method cost; a new sampler session counts its whole value, which is 0 on the first sample after a connect (its
    /// running batch is not in its counter).</summary>
    [Fact]
    public void S23_the_sampler_session_is_inside_every_figure_and_is_the_method_cost()
    {
        var s = NewState();
        s.Good(At(H.AddSeconds(5), 1000, Row(51, 100)));
        s.Good(At(H.AddSeconds(15), 1100, Row(51, 100), Row(60, 0, program: OwnImpactSql.ApplicationName)));
        s.Good(At(H.AddSeconds(25), 1200, Row(51, 100), Row(60, 7, program: OwnImpactSql.ApplicationName)));
        var row = Close(s, H, 1300, Row(51, 100), Row(60, 7, program: OwnImpactSql.ApplicationName));
        Assert.Equal(7, row.MethodCpuMs);
        Assert.Equal(7, row.ProcessCpuMs);
        Assert.Equal(7, row.ComputerCpuMs);
        Assert.Equal(7, row.AllCpuMs);
    }

    // ── M4: S12, S21 and the top three ─────────────────────────────────────────────────────────────────────────────────────

    private static byte[] Handle(int n) => BitConverter.GetBytes(n).Concat(new byte[40]).ToArray();

    private static OwnImpactStatRow Stat(byte[] handle, long workerUs, int start = 0, int creationMinute = 0, long execs = 1, string? text = "SELECT 1")
        => new(handle, start, -1, Login0.AddMinutes(creationMinute), execs, workerUs, 10 * execs, workerUs, new byte[] { 0xAB, (byte)start }, text);

    /// <summary>S12: a measured hour in which no SQLTriage statement was seen in the plan cache stores an empty top three.</summary>
    [Fact]
    public void S12_no_statement_in_the_plan_cache_stores_an_empty_top_three()
    {
        var s = NewState();
        s.Good(At(H.AddSeconds(5), 1000, Row(51, 0)));
        s.Statements(Array.Empty<byte[]>(), Array.Empty<OwnImpactStatRow>(), H.AddSeconds(15));
        s.Good(At(H.AddSeconds(15), 1100, Row(51, 5)));
        var row = Close(s, H, 1200, Row(51, 5));
        Assert.Equal(OwnImpactMath.Measured, row.Status);
        Assert.Equal("[]", row.Top3Json);
        Assert.Empty(OwnImpactMath.ParseTop3(row.Top3Json!));
        Assert.Equal("no SQLTriage statement in the plan cache", OwnImpactMath.NoStatementText);
    }

    /// <summary>M4: a handle new to the read is a baseline; a carried key counts its delta; a key that appears later for a
    /// handle the previous read sent counts whole (its plan was created since). Text is cut to 120 characters; at most three.</summary>
    [Fact]
    public void The_top_three_counts_plan_cache_deltas_of_seen_handles()
    {
        var s = NewState();
        var h1 = Handle(1);
        var h2 = Handle(2);
        var longText = new string('x', 200);
        s.Good(At(H.AddSeconds(5), 1000, Row(51, 0, handle: h1), Row(52, 0, handle: h2)));
        Assert.Equal(2, s.SeenHandles().Count);
        Assert.True(s.StatementsDue(H.AddSeconds(10)));
        s.Statements(s.SeenHandles(), new[] { Stat(h1, 1_000), Stat(h2, 9_000) }, H.AddSeconds(10));   // baselines
        Assert.False(s.StatementsDue(H.AddSeconds(50)));
        Assert.True(s.StatementsDue(H.AddMinutes(1)));
        s.Statements(s.SeenHandles(), new[]
        {
            Stat(h1, 5_000, execs: 3),                              // +4,000 us, +2 runs
            Stat(h1, 700, start: 100, creationMinute: 1, text: longText),   // new key of a sent handle: whole
            Stat(h2, 9_000),                                        // no new work
        }, H.AddMinutes(1));
        s.Good(At(H.AddMinutes(1), 1100, Row(51, 0, handle: h1), Row(52, 0, handle: h2)));
        var row = Close(s, H, 1200, Row(51, 0), Row(52, 0));
        var top = OwnImpactMath.ParseTop3(row.Top3Json!);
        Assert.Equal(2, top.Count);
        Assert.Equal(4, top[0].CpuMs);
        Assert.Equal(2, top[0].Execs);
        Assert.Equal(1, top[1].CpuMs);   // 700 us rounds to 1 ms
        Assert.Equal(120, top[1].Text!.Length);
        Assert.Equal("0xAB64", top[1].Hash);
    }

    /// <summary>S21: more than 256 distinct handles: the least recently seen are dropped; a handle seen again stays.</summary>
    [Fact]
    public void S21_the_seen_handles_hold_at_most_256_least_recently_seen_out()
    {
        var s = NewState();
        var rows = Enumerable.Range(0, 300).Select(i => Row(1000 + i, 0, handle: Handle(i))).ToArray();
        s.Good(At(H.AddSeconds(5), 1000, rows));
        var seen = s.SeenHandles().Select(OwnImpactMath.Hex).ToHashSet();
        Assert.Equal(256, seen.Count);
        Assert.DoesNotContain(OwnImpactMath.Hex(Handle(0)), seen);
        Assert.DoesNotContain(OwnImpactMath.Hex(Handle(43)), seen);
        Assert.Contains(OwnImpactMath.Hex(Handle(44)), seen);
        Assert.Contains(OwnImpactMath.Hex(Handle(299)), seen);

        s.Good(At(H.AddSeconds(15), 1100, Row(2000, 0, handle: Handle(50)), Row(2001, 0, handle: Handle(300))));
        seen = s.SeenHandles().Select(OwnImpactMath.Hex).ToHashSet();
        Assert.Equal(256, seen.Count);
        Assert.Contains(OwnImpactMath.Hex(Handle(50)), seen);
        Assert.Contains(OwnImpactMath.Hex(Handle(300)), seen);
        Assert.DoesNotContain(OwnImpactMath.Hex(Handle(44)), seen);
        // SB9-e: more than 256 handles are capped at 256 (the cap stays the guard), sent as bucket 256 with no filler
        Assert.Equal(256, OwnImpactSql.HandleBucket(s.SeenHandles().Count));
        Assert.All(OwnImpactSql.PaddedHandles(s.SeenHandles()), h => Assert.NotNull(h));
    }
}
