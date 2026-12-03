/* In the name of God, the Merciful, the Compassionate */

using System;
using System.Collections.Generic;
using System.Data;
using System.Globalization;
using System.IO;
using System.Linq;
using SQLTriage.Data;
using SQLTriage.Data.Models;
using SQLTriage.Data.Services;
using Xunit;
using Xunit.Abstractions;

namespace SQLTriage.Tests;

/// <summary>
/// Lane live-session-sampler (step 2a), the shape rows a pure function decides (brief section 5: R, M, A, W, G, C and X1)
/// on <see cref="LiveSampleMath"/> and <see cref="SessionWaitBands"/>. Every batch is a REAL result set captured from
/// NEW2022 or OLD2017 (<see cref="LiveSampleFixtures"/>) read through the product's mapper; a test that needs a shape the
/// capture did not hold edits ONE value of a real row to a value the producer sends (each says which).
/// </summary>
public sealed class LiveSampleMathTests
{
    private const int Tick = 2;

    private static LiveSample Compose(LiveBatch batch, LiveSample? previous, int tick = Tick) =>
        LiveSampleMath.Compose("MSI\\NEW2022", batch, previous, tick, DateTime.UtcNow);

    private static (LiveSample First, LiveSample Second, LiveSampleFixtures.Capture Ids) Pair(string server)
    {
        var c1 = LiveSampleFixtures.Load(server, 1);
        var first = Compose(LiveSampleFixtures.Batch(c1.Sets), null);
        var second = Compose(LiveSampleFixtures.Batch(server, 2), first);
        return (first, second, c1);
    }

    private static LiveSessionRow Row(LiveSample s, int sessionId) => s.Rows.Single(r => r.Session.SessionId == sessionId);

    // ── the mapper over the real result sets ──

    [Theory]
    [InlineData("new2022")]
    [InlineData("old2017")]
    public void The_mapper_reads_all_four_sets_of_the_real_batch(string server)
    {
        var c = LiveSampleFixtures.Load(server, 1);
        var b = LiveSampleFixtures.Batch(c.Sets);
        Assert.Equal(DateTimeKind.Utc, b.ServerUtc.Kind);
        Assert.True(b.ServerLocal > b.ServerUtc, "this box is UTC+13; the local clock is the one login_time is in");
        Assert.Equal(22, b.CpuCount);
        Assert.NotNull(b.ProcessCpuMs);
        Assert.Contains(b.Apps, a => a.ProgramName == "LssBlocked" && a.Sessions == 2);
        Assert.Equal(c.Sets[2].Rows.Count, b.Rows.Count);
        Assert.NotNull(b.OwnCost);
        var burner = b.Rows.Single(r => r.SessionId == c.Ids["burner"]);
        Assert.Equal("running", burner.RequestStatus);
        Assert.Equal(8, burner.QueryHash!.Length);   // query_hash stays; no sql_handle and no offsets in 2a (ruling B1)
    }

    // ── R rows: the rate rule ──

    [Theory]
    [InlineData("new2022")]
    [InlineData("old2017")]
    public void R1_the_same_request_in_two_samples_is_an_exact_rate_of_its_request_counters(string server)
    {
        var (first, second, c) = Pair(server);
        var id = c.Ids["burner"];
        var a = Row(first, id);
        var b = Row(second, id);
        var seconds = (second.ServerUtc!.Value - first.ServerUtc!.Value).TotalSeconds;
        Assert.Null(a.CpuMsPerSecond);   // V2: no rate on a first sight
        Assert.False(b.RateIsFloor);
        Assert.Equal((b.RequestCpuMs - a.RequestCpuMs) / seconds, b.CpuMsPerSecond!.Value, 2);
        Assert.Equal((b.RequestLogicalReads - a.RequestLogicalReads) / seconds, b.ReadsPerSecond!.Value, 1);
        Assert.InRange(b.CpuMsPerSecond!.Value, 800, 1100);   // a serial burner: about one core
    }

    [Theory]
    [InlineData("new2022")]
    [InlineData("old2017")]
    public void R1_a_parallel_request_is_exact_too_premise_P1_d(string server)
    {
        var (_, second, c) = Pair(server);
        var row = Row(second, c.Ids["parallel"]);
        Assert.False(row.RateIsFloor);
        Assert.InRange(row.CpuMsPerSecond!.Value, 3000, 4400);   // MAXDOP 4: P1 (d) read 3,997 ms a second
    }

    [Fact]
    public void R2_a_new_login_time_on_the_same_session_id_gives_no_rate_and_no_floor()
    {
        var c1 = LiveSampleFixtures.Load("new2022", 1);
        var first = Compose(LiveSampleFixtures.Batch(c1.Sets), null);
        var sets = LiveSampleFixtures.Copy(LiveSampleFixtures.Load("new2022", 2));
        // P1 (b), PROVED: a pooled reuse moves login_time and keeps the session id.
        foreach (var r in LiveSampleFixtures.RowsOf(sets, c1.Ids["burner"])) r["login_time"] = ((DateTime)r["login_time"]).AddSeconds(1);
        var row = Row(Compose(LiveSampleFixtures.Batch(sets), first), c1.Ids["burner"]);
        Assert.Null(row.CpuMsPerSecond);
        Assert.Null(row.ReadsPerSecond);
        Assert.False(row.RateIsFloor);
    }

    private static readonly DateTime Login = new(2026, 11, 20, 9, 36, 56, 443);
    private static readonly DateTime PrevLocal = new(2026, 11, 20, 9, 37, 0);

    private static LiveRateInput In(long sessionCpu, long sessionReads, params (int Id, DateTime Start, long Cpu, long Reads)[] requests) =>
        new(Login, sessionCpu, sessionReads, requests);

    [Fact]
    public void R3_a_session_counter_that_went_down_is_a_floor_of_its_new_value_never_negative_never_exact()
    {
        // P1 stage F/G numbers: 1,297 ms before the reset, 62 ms after 200 small requests.
        var rate = LiveSampleMath.Rates(In(1297, 5398), In(62, 12740), 2.0, PrevLocal, Tick);
        Assert.True(rate.HasValue);
        Assert.True(rate.IsFloor);
        Assert.Equal(62, rate.CpuMs);
        Assert.Equal(31.0, rate.CpuMsPerSecond, 3);
        Assert.Equal(12740, rate.LogicalReads);   // ruling B2: reads ROSE, yet a reset zeroes every counter, so the new value
        Assert.True(rate.CpuMsPerSecond >= 0 && rate.ReadsPerSecond >= 0);
        // The other way round: reads went down, CPU rose; both take their new values as floors.
        var other = LiveSampleMath.Rates(In(62, 12740), In(90, 40), 2.0, PrevLocal, Tick);
        Assert.True(other.IsFloor);
        Assert.Equal(90, other.CpuMs);
        Assert.Equal(40, other.LogicalReads);
    }

    [Fact]
    public void R4_a_request_that_ended_counts_the_session_rise_less_what_was_already_counted_once()
    {
        var start = PrevLocal.AddSeconds(-1);
        var prev = In(0, 0, (0, start, 1000, 400));
        var cur = In(1297, 600);   // the request ended; its CPU moved into the session counter
        var rate = LiveSampleMath.Rates(prev, cur, 2.0, PrevLocal, Tick);
        Assert.True(rate.IsFloor);
        Assert.Equal(297, rate.CpuMs);
        Assert.Equal(200, rate.LogicalReads);
    }

    [Fact]
    public void R4_a_request_that_began_after_the_previous_sample_counts_whole_and_one_that_did_not_counts_nothing()
    {
        var began = LiveSampleMath.Rates(In(0, 0), In(0, 0, (0, PrevLocal.AddMilliseconds(500), 700, 50)), 2.0, PrevLocal, Tick);
        Assert.True(began.IsFloor);
        Assert.Equal(700, began.CpuMs);
        var unseen = LiveSampleMath.Rates(In(0, 0), In(0, 0, (0, PrevLocal.AddSeconds(-5), 700, 50)), 2.0, PrevLocal, Tick);
        Assert.True(unseen.IsFloor);
        Assert.Equal(0, unseen.CpuMs);
    }

    [Fact]
    public void R4_a_session_the_previous_sample_did_not_list_is_a_floor_of_its_requests_that_began_after_it_and_nothing_else()
    {
        var began = LiveSampleMath.Rates(null, In(0, 0, (0, PrevLocal.AddMilliseconds(500), 700, 50)), 2.0, PrevLocal, Tick);
        Assert.True(began.HasValue);
        Assert.True(began.IsFloor);
        Assert.Equal(700, began.CpuMs);
        Assert.Equal(350.0, began.CpuMsPerSecond, 3);
        Assert.False(LiveSampleMath.Rates(null, In(0, 0, (0, PrevLocal.AddSeconds(-5), 700, 50)), 2.0, PrevLocal, Tick).HasValue);
        Assert.False(LiveSampleMath.Rates(null, In(5000, 900), 2.0, PrevLocal, Tick).HasValue);   // no request: nothing known
        Assert.False(LiveSampleMath.Rates(null, In(0, 0, (0, PrevLocal.AddMilliseconds(500), 700, 50)), 2.0, null, Tick).HasValue); // first sample
        Assert.False(LiveSampleMath.Rates(null, In(0, 0, (0, PrevLocal.AddMilliseconds(500), 700, 50)), 0.4, PrevLocal, Tick).HasValue); // R5
    }

    [Theory]
    [InlineData(0.4)]
    [InlineData(-3.0)]
    [InlineData(20.5)]
    public void R5_samples_under_half_a_second_or_over_ten_ticks_apart_give_no_rate_and_no_floor(double seconds)
    {
        var start = PrevLocal.AddSeconds(-1);
        var rate = LiveSampleMath.Rates(In(0, 0, (0, start, 10, 1)), In(0, 0, (0, start, 900, 2)), seconds, PrevLocal, Tick);
        Assert.False(rate.HasValue);
        Assert.True(LiveSampleMath.Rates(In(0, 0, (0, start, 10, 1)), In(0, 0, (0, start, 900, 2)), 20.0, PrevLocal, Tick).HasValue);
    }

    [Fact]
    public void R6_the_sql_server_cpu_share_is_the_process_counter_rise_over_elapsed_times_cpu_count_and_absent_when_it_went_down()
    {
        var (first, second, _) = Pair("new2022");
        Assert.Null(first.SqlServerCpuPercent);   // a first sample
        var ms = (second.ServerUtc!.Value - first.ServerUtc!.Value).TotalMilliseconds;
        Assert.Equal((second.ProcessCpuMs!.Value - first.ProcessCpuMs!.Value) / (ms * 22) * 100, second.SqlServerCpuPercent!.Value, 6);
        var t = DateTime.UtcNow;
        Assert.Null(LiveSampleMath.SqlServerCpuPercent(t, 5000, t.AddSeconds(2), 100, 22));   // sqlservr restarted
        Assert.Null(LiveSampleMath.SqlServerCpuPercent(t, 5000, t.AddSeconds(2), 6000, null)); // X1: not measured
    }

    // ── M1 ──

    [Theory]
    [InlineData("new2022")]
    [InlineData("old2017")]
    public void M1_a_MARS_session_with_two_requests_is_one_row_with_its_request_count_and_no_duplicate_key(string server)
    {
        var (first, second, c) = Pair(server);
        var id = c.Ids["mars"];
        Assert.Equal(2, LiveSampleFixtures.RowsOf(c.Sets, id).Count());   // the scenario is real in the capture
        foreach (var s in new[] { first, second })
        {
            Assert.Equal(s.Rows.Count, s.Rows.Select(r => r.Session.SessionId).Distinct().Count());
            var row = Row(s, id);
            Assert.Equal(2, row.RequestCount);
            Assert.Equal(2, row.Request!.RequestId);   // the longer running of the two (the earlier start)
            Assert.Single(row.OtherRequests!);
        }
        Assert.False(Row(second, id).RateIsFloor);   // rates summed over the requests seen in both samples
    }

    /// <summary>
    /// raw row comes first. The real NEW2022 capture's MARS session, its two rows given different database ids, shown once
    /// as request 2 and once as request 3 (blocked, so shown first). Mutation: the id taken from the first raw row (RED).
    /// </summary>
    [Fact]
    public void S17_a_MARS_session_takes_the_database_id_of_its_shown_request()
    {
        foreach (var shownRequest in new[] { 2, 3 })
        {
            var sets = LiveSampleFixtures.Copy(LiveSampleFixtures.Load("new2022", 1));
            var ids = LiveSampleFixtures.Load("new2022", 1).Ids;
            foreach (var r in LiveSampleFixtures.RowsOf(sets, ids["mars"]))
            {
                var rq = Convert.ToInt32(r["request_id"], CultureInfo.InvariantCulture);
                r["database_id"] = (short)(rq == 2 ? 7 : 9);
                if (rq == 3 && shownRequest == 3)
                {
                    r["blocking_session_id"] = (short)ids["head"];
                    r["wait_type"] = "LCK_M_S";
                }
            }
            var row = Row(Compose(LiveSampleFixtures.Batch(sets), null), ids["mars"]);
            Assert.Equal(shownRequest, row.Request!.RequestId);
            Assert.Equal(shownRequest == 2 ? 7 : 9, row.DatabaseId);
        }
    }

    [Fact]
    public void M1_a_blocked_request_is_shown_first()
    {
        var sets = LiveSampleFixtures.Copy(LiveSampleFixtures.Load("new2022", 1));
        var ids = LiveSampleFixtures.Load("new2022", 1).Ids;
        var later = LiveSampleFixtures.RowsOf(sets, ids["mars"]).Single(r => Convert.ToInt32(r["request_id"], CultureInfo.InvariantCulture) == 3);
        later["blocking_session_id"] = (short)ids["head"];
        later["wait_type"] = "LCK_M_S";
        var row = Row(Compose(LiveSampleFixtures.Batch(sets), null), ids["mars"]);
        Assert.Equal(3, row.Request!.RequestId);
        Assert.Equal(LiveBand.Blocked, row.Band);
    }

    // ── A rows ──

    [Fact]
    public void A1_an_application_whose_sessions_all_ended_is_absent_from_the_next_sample()
    {
        var (first, _, _) = Pair("new2022");
        var sets = LiveSampleFixtures.Copy(LiveSampleFixtures.Load("new2022", 2));
        foreach (var r in sets[1].Rows.Cast<DataRow>().Where(r => (string)r["program_name"] == "LssWaitfor").ToList()) sets[1].Rows.Remove(r);
        Assert.Contains(first.Applications, a => a.Name == "LssWaitfor");
        Assert.DoesNotContain(Compose(LiveSampleFixtures.Batch(sets), first).Applications, a => a.Name == "LssWaitfor");
    }

    [Fact]
    public void A2_a_null_or_empty_program_name_is_one_row_named_no_name()
    {
        var sets = LiveSampleFixtures.Copy(LiveSampleFixtures.Load("new2022", 1));
        sets[1].Rows[0]["program_name"] = DBNull.Value;
        sets[1].Rows[1]["program_name"] = "";
        var s = Compose(LiveSampleFixtures.Batch(sets), null);
        var noName = s.Applications.Single(a => a.Name == LiveSampleMath.NoName);
        Assert.Equal(2, noName.Sessions);
        Assert.Equal(LiveSampleMath.NoName, LiveSampleMath.AppName("  "));
    }

    [Fact]
    public void A3_SQLTriage_and_SQLTriage_dash_names_form_all_of_SQLTriage_and_nothing_else_does()
    {
        Assert.True(LiveSampleMath.IsSqlTriageApp("SQLTriage"));
        Assert.True(LiveSampleMath.IsSqlTriageApp("SQLTriage-LssFixture"));
        Assert.False(LiveSampleMath.IsSqlTriageApp("SQLTriageX"));
        Assert.False(LiveSampleMath.IsSqlTriageApp("sqltriage"));
        Assert.False(LiveSampleMath.IsSqlTriageApp(null));
        var (first, second, _) = Pair("new2022");
        var names = second.Applications.Where(a => LiveSampleMath.IsSqlTriageApp(a.Name)).Select(a => a.Name).ToList();
        Assert.Contains("SQLTriage", names);
        Assert.Contains("SQLTriage-LssFixture", names);
        // "on CPU in N of M samples" over the ring; none of ours ran a request in the capture besides the batch itself (A4).
        Assert.Equal((0, 2), LiveSampleMath.OnCpuSamples(new[] { first, second }, LiveSampleMath.IsSqlTriageApp));
        Assert.Equal((2, 2), LiveSampleMath.OnCpuSamples(new[] { first, second }, n => n == "LssBurner"));
    }

    [Fact]
    public void A4_the_samplers_own_session_is_never_in_set_3()
    {
        // Set 3's own statement (gate round 1 ruling R1's guard holds the same words, so the whole text would not do).
        var text = LiveSessionSampler.TickBatchSql;
        var set3At = text.IndexOf("SELECT s.session_id, s.login_time", StringComparison.Ordinal);
        Assert.True(set3At >= 0, "set 3 not found");
        Assert.Contains("AND s.session_id <> @@SPID", text[set3At..text.IndexOf(";\n", set3At, StringComparison.Ordinal)], StringComparison.Ordinal);
        foreach (var server in new[] { "new2022", "old2017" })
            Assert.DoesNotContain(LiveSampleFixtures.Batch(server, 1).Rows, r => r.ProgramName == "SQLTriage");
    }

    [Fact]
    public void A5_the_page_says_a_server_with_its_own_application_name_is_outside_all_of_SQLTriage()
    {
        // TRIPWIRE (characters over the page source), not the guarantee: the words a reader sees.
        var page = File.ReadAllText(Path.Combine(RepoRoot(), "Pages", "SessionsTimeline.razor"));
        Assert.Contains("connection string sets its own application name is not counted", page, StringComparison.Ordinal);
    }

    [Fact]
    public void C2_the_page_never_prints_a_measured_cost_or_its_share_as_0()
    {
        // Gate round 1, G4 (S5: a measured 0 is "under 1 ms", never 0), tested on VALUES since gate round 2 finding N3
        // moved the page's two strings into LiveSampleMath (PageShareText since step 2b, X2, and MeanOwnCostText). Step 3
        // (critic rulings S12, C3-M6): every cost text goes through LiveSampleMath.CostMsText, and the same values hold under
        // de-DE (the texts are invariant).
        var culture = CultureInfo.CurrentCulture;
        foreach (var c in new[] { CultureInfo.InvariantCulture, CultureInfo.GetCultureInfo("de-DE") })
        {
        CultureInfo.CurrentCulture = c;
        try
        {
            Assert.Equal("not measured", LiveSampleMath.CostMsText(null));
            Assert.Equal("under 1 ms", LiveSampleMath.CostMsText(0));
            Assert.Equal("under 1 ms", LiveSampleMath.CostMsText(0.4));
            Assert.Equal("17 ms", LiveSampleMath.CostMsText(17));
            Assert.Equal("1,234 ms", LiveSampleMath.CostMsText(1234));   // invariant N0: the group comma is not a culture's
            Assert.Equal("", LiveSampleMath.PageShareText(null));
            Assert.Equal("", LiveSampleMath.PageShareText(CostAt(2, 0)));                                // 0 ms: no share
            Assert.Equal(", under 0.01% of one core at 30 s", LiveSampleMath.PageShareText(CostAt(30, 1)));
            Assert.Equal(", 0.10% of one core at 2 s", LiveSampleMath.PageShareText(CostAt(2, 2)));
            Assert.Equal(", 0.15% of one core at 2 s", LiveSampleMath.PageShareText(CostAt(2, 2) with { TextCost = new LiveOwnCost(1, 0, 1) }));
            Assert.Equal("not measured", LiveSampleMath.MeanOwnCostText(Array.Empty<double>(), 2));
            Assert.Equal("under 1 ms CPU a batch over 2 batches", LiveSampleMath.MeanOwnCostText(new[] { 0.0, 0.8 }, 2));   // mean 0.4
            // Render ruling R3: one batch reads "over 1 batch", never "over 1 batches".
            Assert.Equal("under 1 ms CPU a batch over 1 batch", LiveSampleMath.MeanOwnCostText(new[] { 0.5 }, 2));
            Assert.Equal("1 ms CPU a batch over 1 batch, under 0.01% of one core at 30 s", LiveSampleMath.MeanOwnCostText(new[] { 1.0 }, 30));
            Assert.Equal("2 ms CPU a batch over 1 batch, 0.10% of one core at 2 s", LiveSampleMath.MeanOwnCostText(new[] { 2.0 }, 2));
            Assert.Equal("2 ms CPU a batch over 2 batches, 0.10% of one core at 2 s", LiveSampleMath.MeanOwnCostText(new[] { 1.0, 3.0 }, 2));
        }
        finally { CultureInfo.CurrentCulture = culture; }
        }
    }

    [Fact]
    public void X3_the_bubbles_take_the_sample_on_show()
    {
        // TRIPWIRE (characters over the page source), not the guarantee: the project has no bUnit (SQLTriage.Tests.csproj),
        // so the small-build gate's section 6 row pins the binding as text. X3: the bubbles follow Shown, the pinned sample or
        // the live one, never _lastData. Mutation: Sample="_lastData" (RED). The live proof is the orchestrator's render.
        var page = File.ReadAllText(Path.Combine(RepoRoot(), "Pages", "SessionsTimeline.razor"));
        Assert.Contains("<LiveBubbles Sample=\"Shown\"", page, StringComparison.Ordinal);
        Assert.Contains("<LiveSessionCard Sample=\"Shown\"", page, StringComparison.Ordinal);
        // Step 4b (critic rulings C1-H5, C3-H3): the chip strip's per-tick chips follow Shown, its slow chips the tiles' time.
        // Mutations: Sample="_lastData" (RED); ShownUtc="@(Shown?.ServerUtc)" (proof row PR-N2a, RED).
        Assert.Contains("<LiveChips Sample=\"Shown\"", page, StringComparison.Ordinal);
        Assert.Contains("ShownUtc=\"@TileShownUtc\" TileRules=\"@TileRules\" ChipRules=\"@ChipRules\"", page, StringComparison.Ordinal);
    }

    [Fact]
    public void C3_the_page_states_the_share_at_the_samples_own_tick_not_its_dial()
    {
        // Gate round 1, G3: a second viewer on a faster tick makes the batches run at ITS tick (S2), so the share is
        // computed at a sample's own TickSeconds, never at the page's dial (_tick). VALUES: the share uses the tick passed in.
        var culture = CultureInfo.CurrentCulture;
        CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
        try
        {
            Assert.Equal(", 0.10% of one core at 2 s", LiveSampleMath.PageShareText(CostAt(2, 2)));
            Assert.Equal(", 0.04% of one core at 5 s", LiveSampleMath.PageShareText(CostAt(5, 2)));
            Assert.Equal("2 ms CPU a batch over 1 batch, 0.04% of one core at 5 s", LiveSampleMath.MeanOwnCostText(new[] { 2.0 }, 5));
        }
        finally { CultureInfo.CurrentCulture = culture; }
        // TRIPWIRE (characters over the page source), not the guarantee: the page passes a sample's own TickSeconds.
        var page = File.ReadAllLines(Path.Combine(RepoRoot(), "Pages", "SessionsTimeline.razor"));
        Assert.Contains(page, l => l.Contains("LiveSampleMath.PageShareText(_lastData)", StringComparison.Ordinal));
        Assert.Contains(page, l => l.Contains("_ring.Count == 0 ? 0 : _ring[^1].TickSeconds", StringComparison.Ordinal));
        Assert.DoesNotContain(page, l => l.Contains("of one core at {_tick}", StringComparison.Ordinal));
    }

    /// <summary>A data sample as the meter reads it: its own tick and its own-cost row (null: row C1, no row).</summary>
    private static LiveSample CostAt(int tick, long? cpuMs) => new()
    {
        Kind = LiveSampleKind.Data, Server = "MSI\\NEW2022", TickSeconds = tick, MadeUtc = DateTime.UtcNow,
        OwnCost = cpuMs is { } c ? new LiveOwnCost(c, 0, 0) : null,
    };

    [Fact]
    public void T1_T4_the_mean_covers_only_the_batches_taken_at_the_newest_data_samples_tick()
    {
        // Render ruling R2: after the dial moved from 2 to 10 s the meter read a mean "over 18 batches" mostly taken at 2 s
        // and stated its share at 10 s. The mean now covers the batches taken at the newest data sample's tick.
        var t1 = new[] { CostAt(2, 3), CostAt(2, 4), CostAt(2, 5), CostAt(10, 7), CostAt(10, 9) };
        Assert.Equal(new[] { 7.0, 9.0 }, LiveSampleMath.PageCostsAtTick(t1));                                           // T1
        var now = DateTime.UtcNow;
        var t2 = t1.Append(LiveSampleMath.Gap("MSI\\NEW2022", 2, now, LiveGapReason.Timeout))
                   .Append(LiveSampleMath.Paused("MSI\\NEW2022", 5, now)).ToArray();
        Assert.Equal(new[] { 7.0, 9.0 }, LiveSampleMath.PageCostsAtTick(t2));                                           // T2
        Assert.Empty(LiveSampleMath.PageCostsAtTick(Array.Empty<LiveSample>()));                                        // T3
        Assert.Empty(LiveSampleMath.PageCostsAtTick(new[] { LiveSampleMath.Paused("MSI\\NEW2022", 5, now) }));         // T3
        Assert.Equal("not measured", LiveSampleMath.MeanOwnCostText(LiveSampleMath.PageCostsAtTick(Array.Empty<LiveSample>()), 0));
        Assert.Equal(new[] { 7.0, 9.0 }, LiveSampleMath.PageCostsAtTick(new[] { CostAt(10, 7), CostAt(10, null), CostAt(10, 9) }));   // T4
        // TRIPWIRE (characters over the page source), not the guarantee: the page's mean reads PageCostsAtTick.
        var page = File.ReadAllText(Path.Combine(RepoRoot(), "Pages", "SessionsTimeline.razor"));
        Assert.Contains("LiveSampleMath.MeanOwnCostText(LiveSampleMath.PageCostsAtTick(_ring),", page, StringComparison.Ordinal);
    }

    [Fact]
    public void R4_the_note_names_the_other_SQLTriage_connections_row_by_its_label()
    {
        // Render ruling R4. TRIPWIRE (characters over the page source), not the guarantee: the note under the meter names
        // the row by the label the reader sees, and says the batch that reads the page is not in it (set 3 leaves out
        // @@SPID: A4).
        var page = File.ReadAllText(Path.Combine(RepoRoot(), "Pages", "SessionsTimeline.razor"));
        Assert.Contains("<th>Other SQLTriage connections</th>", page, StringComparison.Ordinal);
        Assert.Contains("\"Other SQLTriage connections\" counts", page, StringComparison.Ordinal);
        Assert.Contains("The batches that read", page, StringComparison.Ordinal);   // step 2b, X15: the tick batch and the text batch
        Assert.DoesNotContain("All of SQLTriage", page, StringComparison.Ordinal);
    }

    [Fact]
    public void R5_the_history_row_shows_its_value_without_repeating_its_label()
    {
        // Render ruling R5. TRIPWIRE (characters over the page source), not the guarantee: the row "History" with the
        // value "N min", never "History | history: N min".
        var page = File.ReadAllText(Path.Combine(RepoRoot(), "Pages", "SessionsTimeline.razor"));
        Assert.Contains("<tr><th>History</th><td>@HistoryText</td></tr>", page, StringComparison.Ordinal);
        Assert.Contains("$\"{LiveSampleMath.SpanSeconds(_ring) / 60:N1} min\"", page, StringComparison.Ordinal);
        Assert.DoesNotContain("history:", page, StringComparison.Ordinal);
    }

    [Fact]
    public void R6_the_page_has_no_sample_age_row()
    {
        // Render ruling R6: the page renders only when a sample arrives, so a sample's age always read 0 s. TRIPWIRE
        // (characters over the page source), not the guarantee.
        var page = File.ReadAllText(Path.Combine(RepoRoot(), "Pages", "SessionsTimeline.razor"));
        Assert.DoesNotContain("Sample age", page, StringComparison.Ordinal);
        Assert.DoesNotContain("AgeText", page, StringComparison.Ordinal);
    }

    // ── W rows: bands ──

    [Theory]
    [InlineData("running", null, 0, LiveBand.OnCpu)]
    [InlineData("runnable", "SOS_SCHEDULER_YIELD", 0, LiveBand.WaitingForCpu)]
    [InlineData("suspended", "LCK_M_S", 101, LiveBand.Blocked)]
    [InlineData("suspended", "WRITELOG", 0, LiveBand.LogWrite)]
    [InlineData("suspended", "LOGBUFFER", 0, LiveBand.LogWrite)]
    [InlineData("suspended", "LOGMGR_RESERVE_APPEND", 0, LiveBand.LogWrite)]
    [InlineData("suspended", "LOGMGR_QUEUE", 0, LiveBand.IdleWait)]
    [InlineData("suspended", "PAGEIOLATCH_SH", 0, LiveBand.Disk)]
    [InlineData("suspended", "IO_COMPLETION", 0, LiveBand.Disk)]
    [InlineData("suspended", "ASYNC_NETWORK_IO", 0, LiveBand.Other)]
    [InlineData("suspended", "LCK_M_X", 0, LiveBand.Other)]
    [InlineData("suspended", "WAITFOR", 0, LiveBand.IdleWait)]
    [InlineData("suspended", "BROKER_RECEIVE_WAITFOR", 0, LiveBand.IdleWait)]
    [InlineData("suspended", "SP_SERVER_DIAGNOSTICS_SLEEP", 0, LiveBand.IdleWait)]
    [InlineData("suspended", "XE_LIVE_TARGET_TVF", 0, LiveBand.IdleWait)]
    [InlineData("running", "WAITFOR", 101, LiveBand.Blocked)]
    public void W1_W5_each_request_status_and_wait_family_has_its_band(string status, string? wait, int blocker, LiveBand expected)
    {
        Assert.Equal(expected, SessionWaitBands.Of(102, true, status, wait, blocker, cpuRoseThisTick: false, heldACore: false));
    }

    // ── W1b to W1e, A6 to A8 (gate round 1 ruling G1): 'runnable' read with the request's own CPU counter ──

    /// <summary>
    /// The real NEW2022 pair (<see cref="LiveSampleFixtures"/>) with the burner's request_status in sample 2 edited to
    /// 'runnable': the status a reader on the burner's own scheduler reads while the burner uses a whole core (a shape the
    /// producer sends: gate round 1, out/a3-new2022-thread-quiet-tran.txt, 9 of 9 samples). <paramref name="burnerCpu"/>,
    /// when given, sets the burner's request_cpu_ms in sample 2 from (sample 1's burner row, the interval's seconds);
    /// <paramref name="edit"/> edits sample 2's tables further.
    /// </summary>
    private static (LiveSample First, LiveSample Second, IReadOnlyDictionary<string, int> Ids) RunnablePair(
        Func<LiveSessionRow, double, long>? burnerCpu = null, Action<DataTable[], LiveSample, double>? edit = null)
    {
        var c1 = LiveSampleFixtures.Load("new2022", 1);
        var first = Compose(LiveSampleFixtures.Batch(c1.Sets), null);
        var sets = LiveSampleFixtures.Copy(LiveSampleFixtures.Load("new2022", 2));
        var seconds = (DateTime.SpecifyKind((DateTime)sets[0].Rows[0]["utc_now"], DateTimeKind.Utc) - first.ServerUtc!.Value).TotalSeconds;
        foreach (var r in LiveSampleFixtures.RowsOf(sets, c1.Ids["burner"]))
        {
            r["request_status"] = "runnable";
            if (burnerCpu != null) r["request_cpu_ms"] = checked((int)burnerCpu(Row(first, c1.Ids["burner"]), seconds));
        }
        edit?.Invoke(sets, first, seconds);
        return (first, Compose(LiveSampleFixtures.Batch(sets), first), c1.Ids);
    }

    private static long HalfOf(double seconds) => (long)Math.Ceiling(LiveSampleMath.OnCpuShareOfInterval * seconds * 1000.0);

    private static int RunningOf(LiveSample s, string app) => s.Applications.Single(a => a.Name == app).RunningRequests;

    [Fact]
    public void W1b_a_runnable_request_that_held_a_core_since_the_previous_sample_is_on_CPU()
    {
        var (first, second, ids) = RunnablePair();
        var row = Row(second, ids["burner"]);
        Assert.Equal("runnable", row.RequestStatus);
        var rise = row.RequestCpuMs - Row(first, ids["burner"]).RequestCpuMs;
        Assert.True(rise >= HalfOf(second.SecondsSincePrevious!.Value), $"the real burner rose {rise} ms in {second.SecondsSincePrevious:N3} s");
        Assert.Equal(LiveBand.OnCpu, row.Band);
        Assert.Equal(0, second.BandCounts.WaitingForCpu);
        // the ruled value (gate round 2 finding N2: a boundary computed from the const pins nothing)
        Assert.Equal(0.5, LiveSampleMath.OnCpuShareOfInterval);
        // the boundary, EXACT: samples exactly 2.000 s apart and a rise of exactly 1,000 ms is a core held
        var atHalf = ExactlyTwoSecondsApart(1000);
        Assert.Equal(2.0, atHalf.SecondsSincePrevious!.Value, 9);
        Assert.Equal(LiveBand.OnCpu, Row(atHalf, ids["burner"]).Band);
        Assert.Equal(LiveBand.OnCpu, SessionWaitBands.Of(102, true, "runnable", "SOS_SCHEDULER_YIELD", 0, cpuRoseThisTick: true, heldACore: true));
    }

    /// <summary>
    /// The <see cref="RunnablePair"/> pair with sample 2's utc_now set to sample 1's plus EXACTLY 2.000 s and the burner's
    /// request_cpu_ms set to sample 1's plus exactly <paramref name="riseMs"/> (gate round 2 finding N2).
    /// </summary>
    private static LiveSample ExactlyTwoSecondsApart(long riseMs)
    {
        var burner = LiveSampleFixtures.Load("new2022", 1).Ids["burner"];
        return RunnablePair(edit: (sets, first, _) =>
        {
            sets[0].Rows[0]["utc_now"] = DateTime.SpecifyKind(first.ServerUtc!.Value.AddMilliseconds(2000), DateTimeKind.Unspecified);
            foreach (var r in LiveSampleFixtures.RowsOf(sets, burner))
                r["request_cpu_ms"] = checked((int)(Row(first, burner).RequestCpuMs + riseMs));
        }).Second;
    }

    [Theory]
    [InlineData("rise 0")]
    [InlineData("just under half")]
    [InlineData("999 ms over exactly 2.000 s")]
    public void W1c_a_runnable_request_whose_CPU_rose_under_half_the_interval_is_waiting_for_CPU(string shape)
    {
        var ids = LiveSampleFixtures.Load("new2022", 1).Ids;
        var second = shape switch
        {
            "rise 0" => RunnablePair((f, _) => f.RequestCpuMs).Second,
            "just under half" => RunnablePair((f, s) => f.RequestCpuMs + HalfOf(s) - 1).Second,
            _ => ExactlyTwoSecondsApart(999),
        };
        var row = Row(second, ids["burner"]);
        Assert.False(row.RateIsFloor);   // the same request in both samples: the W1c shape, not W1d
        Assert.Equal(LiveBand.WaitingForCpu, row.Band);
        Assert.Equal(1, second.BandCounts.WaitingForCpu);
        Assert.Equal(LiveBand.WaitingForCpu, SessionWaitBands.Of(102, true, "runnable", "SOS_SCHEDULER_YIELD", 0, cpuRoseThisTick: true, heldACore: false));
    }

    // ── W1f to W1i, A9, A10 (gate round 2 ruling N1): a request first seen whose whole life is inside the interval ──

    /// <summary>
    /// The <see cref="RunnablePair"/> pair with the burner's request in sample 2 made a NEW request whose whole life is inside
    /// the interval: start_time = sample 2's local_now less <paramref name="lifeMs"/> (later than sample 1's), request_cpu_ms
    /// = <paramref name="cpuMs"/>. The shape the gate read live (gate2/short-1/short-new2022.txt: status runnable, started
    /// 0.2 to 1.4 s before the sample, back-to-back requests about 1.3 s long; lives 220 and 834 ms are two of its rows).
    /// </summary>
    private static (LiveSample First, LiveSample Second, IReadOnlyDictionary<string, int> Ids) FirstSight(double lifeMs, long cpuMs,
        Action<DataTable[]>? edit = null)
    {
        var burner = LiveSampleFixtures.Load("new2022", 1).Ids["burner"];
        var pair = RunnablePair(edit: (sets, first, _) =>
        {
            var local = (DateTime)sets[0].Rows[0]["local_now"];
            foreach (var r in LiveSampleFixtures.RowsOf(sets, burner))
            {
                r["start_time"] = local.AddMilliseconds(-lifeMs);
                r["request_cpu_ms"] = checked((int)cpuMs);
            }
            edit?.Invoke(sets);
        });
        var row = Row(pair.Second, burner);
        Assert.Equal("runnable", row.RequestStatus);
        Assert.True(row.Request!.StartTime > pair.First.ServerLocal!.Value, "the whole life is inside the interval");
        Assert.Equal(lifeMs, (pair.Second.ServerLocal!.Value - row.Request.StartTime).TotalMilliseconds, 9);
        Assert.True(LiveSampleMath.RatesAllowed(pair.Second.SecondsSincePrevious!.Value, Tick));
        return pair;
    }

    [Theory]
    [InlineData(834, 800)]   // a real life, a core held nearly all of it
    [InlineData(834, 417)]   // exactly half its life
    [InlineData(220, 110)]
    [InlineData(50, 25)]     // the shortest life judged, exactly half of it
    public void W1f_a_runnable_request_whose_whole_life_is_inside_the_interval_and_used_half_of_it_is_on_CPU(int lifeMs, int cpuMs)
    {
        Assert.Equal(50, LiveSampleMath.MinLifeForBandMs);
        Assert.Equal(0.5, LiveSampleMath.OnCpuShareOfInterval);
        var (_, second, ids) = FirstSight(lifeMs, cpuMs);
        var row = Row(second, ids["burner"]);
        Assert.True(row.RateIsFloor);   // first sight: R4's floor, as before
        Assert.Equal(LiveBand.OnCpu, row.Band);
        Assert.Equal(0, second.BandCounts.WaitingForCpu);
    }

    [Theory]
    [InlineData(834, 416)]   // 1 ms under half its life
    [InlineData(220, 109)]
    [InlineData(50, 24)]
    [InlineData(834, 0)]
    public void W1g_a_runnable_request_whose_whole_life_is_inside_the_interval_and_used_under_half_of_it_is_waiting_for_CPU(int lifeMs, int cpuMs)
    {
        var (_, second, ids) = FirstSight(lifeMs, cpuMs);
        Assert.Equal(LiveBand.WaitingForCpu, Row(second, ids["burner"]).Band);
        Assert.Equal(1, second.BandCounts.WaitingForCpu);
    }

    [Theory]
    [InlineData(49, 49)]     // 1 ms under the floor, all of it on CPU
    [InlineData(0, 10)]
    [InlineData(-3, 10)]     // start_time is a datetime (3.33 ms steps): a life can read negative
    public void W1h_a_runnable_request_whose_whole_life_is_under_50_ms_is_waiting_for_CPU(int lifeMs, int cpuMs)
    {
        var (_, second, ids) = FirstSight(lifeMs, cpuMs);
        Assert.Equal(LiveBand.WaitingForCpu, Row(second, ids["burner"]).Band);
    }

    [Fact]
    public void W1i_a_runnable_request_that_held_a_core_over_its_whole_life_and_names_a_blocker_is_blocked()
    {
        var c1 = LiveSampleFixtures.Load("new2022", 1);
        var (_, second, ids) = FirstSight(834, 800, sets =>
        {
            foreach (var r in LiveSampleFixtures.RowsOf(sets, c1.Ids["burner"])) r["blocking_session_id"] = (short)c1.Ids["head"];
        });
        Assert.Equal(LiveBand.Blocked, Row(second, ids["burner"]).Band);
    }

    [Fact]
    public void A9_A10_an_application_counts_a_first_seen_runnable_request_only_when_it_held_a_core_over_its_whole_life()
    {
        // A9: the W1f shape is counted in RunningRequests, so "on CPU in N of M samples" sees it.
        var held = FirstSight(834, 417).Second;
        Assert.Equal(1, RunningOf(held, "LssBurner"));
        Assert.Equal((1, 1), LiveSampleMath.OnCpuSamples(new[] { held }, n => n == "LssBurner"));
        // A10: the W1g shape (1 ms under half its life) and the W1h shape (49 ms of life) are not.
        Assert.Equal(0, RunningOf(FirstSight(834, 416).Second, "LssBurner"));
        Assert.Equal(0, RunningOf(FirstSight(49, 49).Second, "LssBurner"));
    }

    [Theory]
    [InlineData("first sample")]
    [InlineData("new request")]
    [InlineData("new request started at the previous sample's time")]
    [InlineData("interval under half a second")]
    [InlineData("whole life inside an interval under half a second")]
    public void W1d_a_runnable_request_with_no_previous_sample_or_started_before_it_or_over_an_interval_R5_rejects_is_waiting_for_CPU(string shape)
    {
        var ids = LiveSampleFixtures.Load("new2022", 1).Ids;
        LiveSample s;
        if (shape == "first sample")
        {
            var sets = LiveSampleFixtures.Copy(LiveSampleFixtures.Load("new2022", 2));
            foreach (var r in LiveSampleFixtures.RowsOf(sets, ids["burner"])) r["request_status"] = "runnable";
            s = Compose(LiveSampleFixtures.Batch(sets), null);
        }
        else if (shape == "new request")
        {
            // a new start_time on the same request_id is another request (S6); its whole CPU is far over half the interval,
            // and it started BEFORE the previous sample, so its life is not inside the interval (narrowed W1d, ruling N1)
            s = RunnablePair(edit: (sets, _, _) =>
            {
                foreach (var r in LiveSampleFixtures.RowsOf(sets, ids["burner"])) r["start_time"] = ((DateTime)r["start_time"]).AddMilliseconds(1);
            }).Second;
        }
        else if (shape == "new request started at the previous sample's time")
        {
            // at, not after, the previous sample's server-local time: not a life inside the interval (ruling N1)
            s = RunnablePair(edit: (sets, first, _) =>
            {
                foreach (var r in LiveSampleFixtures.RowsOf(sets, ids["burner"]))
                {
                    r["start_time"] = first.ServerLocal!.Value;
                    r["request_cpu_ms"] = 1900;
                }
            }).Second;
        }
        else if (shape == "whole life inside an interval under half a second")
        {
            // 0.4 s apart: R5 rejects the interval; the request began 100 ms after the previous sample and used all of its life
            s = RunnablePair(edit: (sets, first, _) =>
            {
                sets[0].Rows[0]["utc_now"] = DateTime.SpecifyKind(first.ServerUtc!.Value.AddMilliseconds(400), DateTimeKind.Unspecified);
                sets[0].Rows[0]["local_now"] = first.ServerLocal!.Value.AddMilliseconds(400);
                foreach (var r in LiveSampleFixtures.RowsOf(sets, ids["burner"]))
                {
                    r["start_time"] = first.ServerLocal!.Value.AddMilliseconds(100);
                    r["request_cpu_ms"] = 300;
                }
            }).Second;
            Assert.False(LiveSampleMath.RatesAllowed(s.SecondsSincePrevious!.Value, Tick));
        }
        else
        {
            // 0.4 s apart: R5 rejects the interval, although the rise (about 2,000 ms) is far over half of it
            s = RunnablePair(edit: (sets, first, _) =>
            {
                var utc = first.ServerUtc!.Value.AddMilliseconds(400);
                sets[0].Rows[0]["utc_now"] = DateTime.SpecifyKind(utc, DateTimeKind.Unspecified);
            }).Second;
            Assert.False(LiveSampleMath.RatesAllowed(s.SecondsSincePrevious!.Value, Tick));
        }
        Assert.Equal("runnable", Row(s, ids["burner"]).RequestStatus);
        Assert.Equal(LiveBand.WaitingForCpu, Row(s, ids["burner"]).Band);
    }

    [Fact]
    public void W1e_a_runnable_request_that_held_a_core_and_names_a_blocker_is_blocked()
    {
        var (_, second, ids) = RunnablePair(edit: (sets, _, _) =>
        {
            foreach (var r in LiveSampleFixtures.RowsOf(sets, LiveSampleFixtures.Load("new2022", 1).Ids["burner"]))
                r["blocking_session_id"] = (short)LiveSampleFixtures.Load("new2022", 1).Ids["head"];
        });
        Assert.Equal(LiveBand.Blocked, Row(second, ids["burner"]).Band);
        Assert.Equal(LiveBand.Blocked, SessionWaitBands.Of(102, true, "runnable", null, 101, cpuRoseThisTick: true, heldACore: true));
    }

    [Fact]
    public void A6_A7_an_application_counts_a_runnable_request_as_on_CPU_only_when_it_held_a_core()
    {
        // A6: the W1b shape is counted in RunningRequests, so "on CPU in N of M samples" sees it.
        var (_, held, _) = RunnablePair();
        Assert.Equal(1, RunningOf(held, "LssBurner"));
        Assert.Equal((1, 1), LiveSampleMath.OnCpuSamples(new[] { held }, n => n == "LssBurner"));
        // A7: the W1c shape (rise 0 and just under half) and the W1d shape (no previous sample) are not.
        Assert.Equal(0, RunningOf(RunnablePair((f, _) => f.RequestCpuMs).Second, "LssBurner"));
        Assert.Equal(0, RunningOf(RunnablePair((f, s) => f.RequestCpuMs + HalfOf(s) - 1).Second, "LssBurner"));
        var sets = LiveSampleFixtures.Copy(LiveSampleFixtures.Load("new2022", 2));
        foreach (var r in LiveSampleFixtures.RowsOf(sets, LiveSampleFixtures.Load("new2022", 1).Ids["burner"])) r["request_status"] = "runnable";
        Assert.Equal(0, RunningOf(Compose(LiveSampleFixtures.Batch(sets), null), "LssBurner"));
    }

    [Fact]
    public void A8_a_MARS_session_counts_each_request_on_its_own_rise()
    {
        // Both of the MARS session's requests runnable in sample 2: request 3 (not the shown one) rose by half the interval,
        // request 2 (the shown one, the earlier start) not at all. Counted once; the shown request's band is its own.
        var ids = LiveSampleFixtures.Load("new2022", 1).Ids;
        var (_, second, _) = RunnablePair(edit: (sets, first, seconds) =>
        {
            var prev = Row(first, ids["mars"]);
            foreach (var r in LiveSampleFixtures.RowsOf(sets, ids["mars"]))
            {
                r["request_status"] = "runnable";
                r["request_cpu_ms"] = Convert.ToInt32(r["request_id"], CultureInfo.InvariantCulture) == 3
                    ? checked((int)(prev.OtherRequests!.Single().CpuMs + HalfOf(seconds)))
                    : checked((int)prev.RequestCpuMs);
            }
        });
        var mars = Row(second, ids["mars"]);
        Assert.Equal(2, mars.Request!.RequestId);
        Assert.Equal(LiveBand.WaitingForCpu, mars.Band);
        Assert.Equal(1, RunningOf(second, "LssMars"));
    }

    [Theory]
    [InlineData("new2022")]
    [InlineData("old2017")]
    public void W3_a_sleeping_session_with_an_open_transaction_blocking_two_is_a_head_blocker_with_chain_count_2(string server)
    {
        var (_, second, c) = Pair(server);
        var head = Row(second, c.Ids["head"]);
        Assert.Equal(LiveBand.IdleInTransaction, head.Band);
        Assert.Equal("Idle in transaction", SessionWaitBands.Label(head));
        Assert.True(head.IsHeadBlocker);
        Assert.Equal(2, head.ChainCount);
        Assert.Equal(1, head.DirectCount);   // the real lock queue: blocked2 waits behind blocked1
        var b1 = Row(second, c.Ids["blocked1"]);
        Assert.Equal(LiveBand.Blocked, b1.Band);
        Assert.False(b1.IsHeadBlocker);
        Assert.Equal(c.Ids["head"], b1.Blocker);
        Assert.Equal(LiveBand.Blocked, Row(second, c.Ids["blocked2"]).Band);
    }

    [Fact]
    public void W4_a_blocker_that_is_a_system_session_or_not_in_the_sample_is_shown_by_id_with_no_row_and_no_crash()
    {
        var c = LiveSampleFixtures.Load("new2022", 1);
        var sets = LiveSampleFixtures.Copy(c);
        foreach (var r in LiveSampleFixtures.RowsOf(sets, c.Ids["blocked1"])) r["blocking_session_id"] = (short)4;
        var s = Compose(LiveSampleFixtures.Batch(sets), null);
        var b1 = Row(s, c.Ids["blocked1"]);
        Assert.Equal(LiveBand.Blocked, b1.Band);
        Assert.Equal(4, b1.Blocker);
        Assert.DoesNotContain(s.Rows, r => r.Session.SessionId == 4);
    }

    [Theory]
    [InlineData("new2022")]
    [InlineData("old2017")]
    public void W5_a_request_in_a_benign_wait_is_an_idle_waiter_not_working_and_not_a_row(string server)
    {
        var (_, second, c) = Pair(server);
        Assert.DoesNotContain(second.Rows, r => r.Session.SessionId == c.Ids["waitfor"]);
        Assert.Equal(1, second.IdleWaiters);
        var kept = second.Rows.Count(r => r.Band != LiveBand.IdleWait);
        Assert.Equal(kept, second.BandCounts.Working);
    }

    [Fact]
    public void W5_an_idle_waiter_that_holds_a_transaction_is_kept_as_a_row()
    {
        var c = LiveSampleFixtures.Load("new2022", 1);
        var sets = LiveSampleFixtures.Copy(c);
        foreach (var r in LiveSampleFixtures.RowsOf(sets, c.Ids["waitfor"])) r["open_transaction_count"] = 1;
        var s = Compose(LiveSampleFixtures.Batch(sets), null);
        Assert.Equal(LiveBand.IdleWait, Row(s, c.Ids["waitfor"]).Band);
        Assert.Equal(1, s.IdleWaiters);
    }

    [Theory]
    [InlineData("new2022", "CXSYNC_PORT")]
    [InlineData("old2017", "CXPACKET")]
    public void W6_a_parallel_coordinator_is_on_CPU_when_its_CPU_rose_this_tick_else_other(string server, string wait)
    {
        var (first, second, c) = Pair(server);
        var id = c.Ids["parallel"];
        Assert.Equal(wait, Row(second, id).WaitType);   // the coordinator's real wait on that version
        Assert.Equal(LiveBand.Other, Row(first, id).Band);   // a first sight: no rise is known
        Assert.Equal(LiveBand.OnCpu, Row(second, id).Band);
        foreach (var w in new[] { "CXPACKET", "CXCONSUMER", "CXSYNC_PORT", "CXSYNC_CONSUMER" })
            Assert.Equal(LiveBand.Other, SessionWaitBands.Of(111, true, "suspended", w, 0, cpuRoseThisTick: false, heldACore: false));
    }

    [Theory]
    [InlineData("new2022")]
    [InlineData("old2017")]
    public void W7_a_sleeping_session_with_no_transaction_named_as_a_blocker_is_idle_holding_locks_and_a_head_blocker(string server)
    {
        var (_, second, c) = Pair(server);
        var holder = Row(second, c.Ids["applockHolder"]);
        Assert.Equal(0, holder.OpenTransactionCount);
        Assert.True(holder.HoldsLocksOnly);
        Assert.Equal("Idle, holding locks", SessionWaitBands.Label(holder));
        Assert.True(holder.IsHeadBlocker);
        Assert.Equal(1, holder.ChainCount);
    }

    [Theory]
    [InlineData(-2)]
    [InlineData(-4)]
    [InlineData(102)]
    public void W8_a_blocking_session_id_below_0_or_the_sessions_own_id_is_not_blocked(int blocker)
    {
        Assert.NotEqual(LiveBand.Blocked, SessionWaitBands.Of(102, true, "suspended", "LCK_M_S", blocker, false, false));
        var c = LiveSampleFixtures.Load("new2022", 1);
        var sets = LiveSampleFixtures.Copy(c);
        var id = c.Ids["blocked1"];
        foreach (var r in LiveSampleFixtures.RowsOf(sets, id)) r["blocking_session_id"] = (short)(blocker == 102 ? id : blocker);
        var row = Row(Compose(LiveSampleFixtures.Batch(sets), null), id);
        Assert.NotEqual(LiveBand.Blocked, row.Band);
        Assert.Null(row.Blocker);
    }

    // ── G rows: the cap and the ring ──

    [Fact]
    public void G1_over_200_working_sessions_keeps_200_rows_blockers_first_and_counts_every_session()
    {
        var c = LiveSampleFixtures.Load("new2022", 1);
        var sets = LiveSampleFixtures.Copy(c);
        var burner = LiveSampleFixtures.RowsOf(sets, c.Ids["burner"]).Single();
        for (int i = 0; i < 250; i++)
        {
            var copy = sets[2].NewRow();
            copy.ItemArray = burner.ItemArray;
            copy["session_id"] = (short)(1000 + i);
            sets[2].Rows.Add(copy);
        }
        var s = Compose(LiveSampleFixtures.Batch(sets), null);
        Assert.Equal(LiveSampleMath.MaxRowsPerSample, s.Rows.Count);
        var working = s.BandCounts.Working;
        Assert.Equal(working - LiveSampleMath.MaxRowsPerSample + s.Rows.Count(r => r.Band == LiveBand.IdleWait), s.RowsDropped);
        // The capture's own on-CPU count plus the 250 copies (step 4a's re-capture has two on CPU, 2b's had one).
        var before = Compose(LiveSampleFixtures.Batch(LiveSampleFixtures.Copy(c)), null).BandCounts.OnCpu;
        Assert.True(before >= 1);
        Assert.Equal(before + 250, s.BandCounts.OnCpu);
        // blockers and blocked first, then idle in a transaction, then by CPU.
        // The chain set is read from the capture, not pinned: step 4a's re-capture has a second chain
        // (the MARS session 112 blocks the capture's own SQLCMD session 56) that 2b's did not.
        var chain = new HashSet<int>();
        foreach (System.Data.DataRow r in c.Sets[2].Rows)
        {
            if (r["blocking_session_id"] is short b && b > 0 && b != Convert.ToInt16(r["session_id"]))
            {
                chain.Add(Convert.ToInt16(r["session_id"]));
                chain.Add(b);
            }
        }
        foreach (var k in new[] { "head", "blocked1", "blocked2", "applockHolder", "applockWaiter" })
            Assert.Contains(c.Ids[k], chain);
        var first = s.Rows.Take(chain.Count).Select(r => (int)r.Session.SessionId).ToHashSet();
        Assert.Equal(chain.OrderBy(x => x), first.OrderBy(x => x));
    }

    private static LiveSample DataAt(DateTime utc) => new() { Kind = LiveSampleKind.Data, Server = "x", ServerUtc = utc };

    [Fact]
    public void G2_a_sample_older_than_15_minutes_than_the_newest_leaves_the_ring()
    {
        var t = new DateTime(2026, 11, 20, 0, 0, 0, DateTimeKind.Utc);
        var ring = new[] { DataAt(t), DataAt(t.AddMinutes(1)) };
        var after = LiveSampleMath.AppendToRing(ring, DataAt(t.AddMinutes(15).AddSeconds(1)));
        Assert.Equal(2, after.Length);
        Assert.Same(ring[1], after[0]);   // S8: references, not copies
        Assert.Equal(2, ring.Length);     // the reader's array never changes
        var gap = new LiveSample { Kind = LiveSampleKind.Gap, Server = "x" };
        Assert.Equal(2, LiveSampleMath.AppendToRing(ring, gap).Length);   // only data samples enter
    }

    [Fact]
    public void G3_a_newest_sample_earlier_than_the_rings_newest_clears_the_ring_first()
    {
        var t = new DateTime(2026, 11, 20, 0, 0, 0, DateTimeKind.Utc);
        var after = LiveSampleMath.AppendToRing(new[] { DataAt(t), DataAt(t.AddSeconds(2)) }, DataAt(t.AddSeconds(1)));
        Assert.Single(after);
        Assert.Equal(t.AddSeconds(1), after[0].ServerUtc);
    }

    // ── C rows and X1 ──

    [Fact]
    public void C1_a_missing_own_cost_row_reads_not_measured()
    {
        var sets = LiveSampleFixtures.Copy(LiveSampleFixtures.Load("new2022", 1));
        sets[8].Rows.Clear();   // set 9 since step 4b (8 since 4a, 5 since 2b, review 3 ruling X9): the own cost
        var b = LiveSampleFixtures.Batch(sets);
        Assert.Null(b.OwnCost);
        Assert.Equal("not measured", LiveSampleMath.PageCostText(Compose(b, null)));
    }

    [Fact]
    public void C2_an_own_cost_measured_as_0_ms_reads_under_1_ms_and_never_0()
    {
        Assert.Equal("under 1 ms", LiveSampleMath.PageCostText(CostAt(2, 0)));
        Assert.Equal("17 ms", LiveSampleMath.PageCostText(CostAt(2, 17)));
        Assert.Equal("20 ms", LiveSampleMath.PageCostText(CostAt(2, 17) with { TextCost = new LiveOwnCost(3, 1, 3) }));
        Assert.Equal("not measured", LiveSampleMath.PageCostText(CostAt(2, null) with { TextCost = new LiveOwnCost(3, 1, 3) }));   // B6
        Assert.Equal(0.0085, LiveSampleMath.CoreShare(17, 2), 6);
    }

    [Fact]
    public void X1_a_refused_process_read_leaves_the_batch_whole_with_the_cpu_share_not_measured()
    {
        Assert.Contains("BEGIN CATCH", LiveSessionSampler.TickBatchSql, StringComparison.Ordinal);
        var first = Compose(LiveSampleFixtures.Batch("new2022", 1), null);
        var sets = LiveSampleFixtures.Copy(LiveSampleFixtures.Load("new2022", 2));
        sets[0].Rows[0]["cpu_count"] = DBNull.Value;            // the CATCH branch's shape
        sets[0].Rows[0]["process_cpu_ms"] = DBNull.Value;
        var s = Compose(LiveSampleFixtures.Batch(sets), first);
        Assert.Equal(LiveSampleKind.Data, s.Kind);
        Assert.Null(s.SqlServerCpuPercent);
        Assert.NotEmpty(s.Rows);
    }

    // ── S4, S7: what the batch may not do (TRIPWIRES over the batch text, not the guarantee) ──

    [Fact]
    public void S4_the_tick_batch_fetches_no_text_no_input_buffer_and_no_plan()
    {
        foreach (var banned in new[] { "dm_exec_sql_text", "dm_exec_query_plan", "dm_exec_text_query_plan", "dm_exec_input_buffer",
                                       "INPUTBUFFER", "query_plan", "APPLY" })
            Assert.DoesNotContain(banned, LiveSessionSampler.TickBatchSql, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void S7_no_counter_is_summed_per_application_in_SQL()
    {
        // selector is narrowed to the per-application set; the AG segment is asserted to group by replica and never by name.
        var set2 = LiveSessionSampler.TickBatchSql.Split(';').Single(x => x.Contains("GROUP BY s.program_name", StringComparison.Ordinal));
        Assert.Contains("GROUP BY s.program_name", set2, StringComparison.Ordinal);
        Assert.DoesNotContain("cpu_time", set2, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("reads", set2, StringComparison.OrdinalIgnoreCase);
        // Step 4b (small-build stop ruling SR7 (b)): the @tx fill's inner literal sums per SESSION (GROUP BY st.session_id,
        // the MIN transaction begin of each session), asserted to group by session and never by application. The three
        // segments: (1) set 2, per application, no counter; (2) the AG read, per replica; (3) the @tx fill, per session.
        var groups = LiveSessionSampler.TickBatchSql.Split(';').Where(x => x.Contains("GROUP BY", StringComparison.Ordinal)).ToList();
        Assert.Equal(3, groups.Count);
        var ag = groups.Single(x => x != set2 && x.Contains("GROUP BY x.replica_id", StringComparison.Ordinal));
        Assert.DoesNotContain("program_name", ag, StringComparison.Ordinal);
        var tx = groups.Single(x => x != set2 && x != ag);
        Assert.Contains("INSERT @tx", tx, StringComparison.Ordinal);
        Assert.Contains("GROUP BY st.session_id", tx, StringComparison.Ordinal);
        Assert.DoesNotContain("program_name", tx, StringComparison.Ordinal);
    }

    [Fact]
    public void B2_a_failed_batch_reason_comes_from_a_fixed_list()
    {
        Assert.Equal(LiveGapReason.Timeout, LiveSampleMath.GapReasonOf(-2, false, false));
        Assert.Equal(LiveGapReason.Timeout, LiveSampleMath.GapReasonOf(null, true, false));
        Assert.Equal(LiveGapReason.Login, LiveSampleMath.GapReasonOf(18456, false, false));
        Assert.Equal(LiveGapReason.Login, LiveSampleMath.GapReasonOf(4060, false, false));
        Assert.Equal(LiveGapReason.Permission, LiveSampleMath.GapReasonOf(300, false, false));
        Assert.Equal(LiveGapReason.Permission, LiveSampleMath.GapReasonOf(297, false, false));
        Assert.Equal(LiveGapReason.Cancelled, LiveSampleMath.GapReasonOf(null, false, true));
        Assert.Equal(LiveGapReason.Other, LiveSampleMath.GapReasonOf(53, false, false));
        Assert.Equal(LiveGapReason.Timeout, LiveSessionSampler.ReasonOf(new TimeoutException()));
        Assert.Equal(LiveGapReason.Other, LiveSessionSampler.ReasonOf(new InvalidOperationException("x")));
    }

    // ── G4 to G6: the ring's byte cap (builder stop ruling B1) ──

    [Fact]
    public void G6_a_single_sample_whose_rows_alone_exceed_the_cap_is_kept_the_newest_is_never_dropped()
    {
        var newest = Compose(LiveSampleFixtures.Batch("new2022", 1), null);
        var t = newest.ServerUtc!.Value;
        var ring = new[] { DataAt(t.AddSeconds(-4)), DataAt(t.AddSeconds(-2)) };
        long cap = (long)newest.Rows.Count * LiveSampleMath.EstimatedBytesPerRow / 2;   // its rows alone are twice the cap
        var after = LiveSampleMath.AppendToRing(ring, newest, cap);
        Assert.Same(newest, Assert.Single(after));
        Assert.Equal(0, LiveSampleMath.SpanSeconds(after));
        Assert.Equal(3, LiveSampleMath.AppendToRing(ring, newest).Length);   // under the real cap all three stay
    }

    private static string RepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir != null && !File.Exists(Path.Combine(dir.FullName, "SQLTriage.csproj"))) dir = dir.Parent;
        return dir?.FullName ?? throw new InvalidOperationException("repo root not found");
    }
}

/// <summary>
/// Gate round 2 finding N5: the byte-measuring ring tests (rows G4 and G5, builder stop ruling B1), moved out of
/// <see cref="LiveSampleMathTests"/>. They read the GC heap's difference. One reading in 30 recorded runs was low (16.2 MB
/// against 21.0 MB). The cause is not established (believed: memory left by earlier classes, freed between the two
/// readings). The guard is MeasureRing's three readings. Classes in this suite already run one at a time
/// (xunit.runner.json), so this collection changes nothing today: it only keeps these tests alone if the runner settings
/// ever change.
/// </summary>
[CollectionDefinition("live-sample-ring-bytes", DisableParallelization = true)]
public sealed class LiveSampleRingBytesCollection { }

[Collection("live-sample-ring-bytes")]
public sealed class LiveSampleRingBytesTests
{
    private const int Tick = 2;
    private readonly ITestOutputHelper _out;

    public LiveSampleRingBytesTests(ITestOutputHelper output) => _out = output;

    /// <summary>
    /// <paramref name="samples"/> batches at tick 2 from the real NEW2022 capture, set 3 replaced by
    /// <paramref name="rowsPerSample"/> copies of the burner's real row with the session id <paramref name="sessionId"/>
    /// gives (k = sample, i = row) and CPU rising <paramref name="cpuPerTick"/> a tick; then the bytes the ring holds after
    /// every batch joined it through Compose and AppendToRing (strings shared as the sampler shares them), measured as the
    /// rise of the GC heap with every batch built BEFORE the first reading.
    /// </summary>
    private static (LiveSample[] Ring, long Bytes) MeasureRing(int samples, int rowsPerSample, Func<int, int, int> sessionId, int cpuPerTick,
        bool newKeyEveryRow = false)
    {
        // allocated while the ring is measured (the template row is the burner's real row, which carries its real sql_handle).
        Func<LiveStatementKey, LiveStatementKey>? keyOf = newKeyEveryRow
            ? k => new LiveStatementKey((byte[])k.Handle.Clone(), k.StartOffset, k.EndOffset, k.IsMostRecentBatch)
            : null;
        var c = LiveSampleFixtures.Load("new2022", 1);
        var pool = new Dictionary<string, string>(StringComparer.Ordinal);
        string? Intern(string? x) { if (x == null) return null; if (pool.TryGetValue(x, out var h)) return h; pool[x] = x; return x; }
        var template = LiveSampleFixtures.RowsOf(c.Sets, c.Ids["burner"]).Single();
        var t0 = (DateTime)c.Sets[0].Rows[0]["utc_now"];
        var batches = new List<LiveBatch>();
        for (int k = 0; k < samples; k++)
        {
            var sets = LiveSampleFixtures.Copy(c);
            sets[2].Rows.Clear();
            for (int i = 0; i < rowsPerSample; i++)
            {
                var row = sets[2].NewRow();
                row.ItemArray = template.ItemArray;
                row["session_id"] = (short)sessionId(k, i);
                row["program_name"] = "App" + (i % 20).ToString(CultureInfo.InvariantCulture);
                row["request_cpu_ms"] = 1000 + k * cpuPerTick;
                sets[2].Rows.Add(row);
            }
            sets[0].Rows[0]["utc_now"] = t0.AddSeconds(2 * k);
            sets[0].Rows[0]["local_now"] = t0.AddSeconds(2 * k).AddHours(13);
            batches.Add(LiveSampleFixtures.Batch(sets));
        }
        // Drain pending finalizers from any earlier tests before snapping baseline, then keep the largest valid
        // live-heap delta bounded by this thread's own allocations.
        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();
        LiveSample[] ring = Array.Empty<LiveSample>();
        long most = long.MinValue;
        long validMost = long.MinValue;
        for (int attempt = 0; attempt < 6; attempt++)
        {
            ring = Array.Empty<LiveSample>();
            var before = GC.GetTotalMemory(true);
            var allocBefore = GC.GetAllocatedBytesForCurrentThread();
            foreach (var b in batches)
                ring = LiveSampleMath.AppendToRing(ring, LiveSampleMath.Compose("x", b, ring.Length == 0 ? null : ring[^1], Tick, DateTime.UtcNow, Intern, null, keyOf));
            var allocDelta = GC.GetAllocatedBytesForCurrentThread() - allocBefore;
            var after = GC.GetTotalMemory(true);
            var heapDelta = after - before;
            most = Math.Max(most, heapDelta);
            if (heapDelta > 0 && heapDelta <= allocDelta)
                validMost = Math.Max(validMost, heapDelta);
        }
        GC.KeepAlive(batches);
        GC.KeepAlive(ring);
        return (ring, validMost > 0 ? validMost : most);
    }

    [Fact]
    public void T4a_the_tile_estimate_is_within_25_percent_of_the_heap_it_takes()
    {
        // Step 4a, 4.2: measure per-thread allocations (after warmup) so unrelated background threads cannot
        // free memory mid-measurement and depress the reading.
        var b1 = LiveSampleFixtures.Batch("new2022", 1);
        var b2 = LiveSampleFixtures.Batch("new2022", 2);
        var every = LiveTileMath.IoReadEveryMin;
        var (s1, _) = LiveTileMath.Next(LiveTileState.Empty, b1.TileRead, b1.ServerUtc, b1.MsTicks, Tick, every, every);
        var template = LiveTileMath.Next(s1, b2.TileRead, b2.ServerUtc, b2.MsTicks, Tick, every, every).Tiles!;
        var drive = template.Drives[0];
        var replicas = LiveTileMath.Replicas(LiveSampleFixtures.Batch("dot", 1).TileRead!.Ag);
        Assert.True(replicas.Count >= 2);
        foreach (var (drives, reps) in new[] { (3, 2), (1, 0) })
        {
            const int n = 2000;
            long least = long.MaxValue;
            LiveTiles[] keep = Array.Empty<LiveTiles>();
            for (int attempt = 0; attempt < 4; attempt++)
            {
                keep = new LiveTiles[n];
                var allocBefore = GC.GetAllocatedBytesForCurrentThread();
                for (int i = 0; i < n; i++)
                {
                    var d = new LiveDriveInterval[drives];
                    for (int k = 0; k < drives; k++) d[k] = drive with { Reads = i + k };
                    IReadOnlyList<LiveAgReplica> r = Array.Empty<LiveAgReplica>();
                    if (reps > 0)
                    {
                        var ra = new LiveAgReplica[reps];
                        for (int k = 0; k < reps; k++) ra[k] = replicas[k] with { Databases = i };
                        r = ra;
                    }
                    keep[i] = template with { Drives = d, Replicas = r, DbsSkipped = i };
                }
                var allocDelta = GC.GetAllocatedBytesForCurrentThread() - allocBefore;
                GC.KeepAlive(keep);
                if (attempt > 0)
                    least = Math.Min(least, allocDelta);
            }
            double per = (double)least / n;
            long estimate = LiveSampleMath.EstimateTileBytes(keep[0]);
            _out.WriteLine($"T4a TILE BYTES: {drives} drives, {reps} AG rows: measured {per:N1} bytes a reading, estimate {estimate:N0} ({estimate / per:N3} of measured)");
            Assert.InRange((double)estimate, per * 0.75, per * 1.25);
        }
        Assert.Equal(0, LiveSampleMath.EstimateTileBytes(null));
    }

    [Fact]
    public void T4b_the_chk_estimate_is_within_25_percent_of_the_heap_it_takes()
    {
        var real = LiveSampleFixtures.Batch("new2022", 1).Chk!;
        const int n = 2000;
        long least = long.MaxValue;
        var keep = Array.Empty<LiveChkReading>();
        for (int attempt = 0; attempt < 4; attempt++)
        {
            keep = new LiveChkReading[n];
            var allocBefore = GC.GetAllocatedBytesForCurrentThread();
            for (int i = 0; i < n; i++) keep[i] = real with { TempdbPercent = i + 0.5 };
            var allocDelta = GC.GetAllocatedBytesForCurrentThread() - allocBefore;
            GC.KeepAlive(keep);
            if (attempt > 0)
                least = Math.Min(least, allocDelta);
        }
        double per = (double)least / n;
        _out.WriteLine($"T4b CHK BYTES: measured {per:N1} bytes a reading, estimate {LiveSampleMath.EstimatedBytesPerChk:N0} ({LiveSampleMath.EstimatedBytesPerChk / per:N3} of measured)");
        Assert.InRange((double)LiveSampleMath.EstimatedBytesPerChk, per * 0.75, per * 1.25);
    }

    [Fact]
    public void G4_a_worst_case_ring_stays_under_the_byte_cap_and_reports_its_span()
    {
        // 15 minutes at tick 2 = 450 samples, each at the 200-row cap, every session NEW every tick (no identity shared
        // across samples): the most the ring can be asked to hold. Builder2 measured this shape at 46,608,456 bytes WITH
        // statement handles and no cap.
        var (ring, bytes) = MeasureRing(450, LiveSampleMath.MaxRowsPerSample, (k, i) => 1 + (k * 200 + i) % 30000, 0, newKeyEveryRow: true);
        Assert.All(ring[^1].Rows, r => Assert.NotNull(r.Statement));   // the worst case carries a key on every row (F9)
        var rows = ring.Sum(s => s.Rows.Count);
        var estimate = LiveSampleMath.EstimateBytes(ring);
        var span = LiveSampleMath.SpanSeconds(ring);
        _out.WriteLine($"G4 RING BYTES: samples {ring.Length} of 450, rows {rows:N0}, measured {bytes:N0} bytes ({bytes / 1048576.0:N2} MB), "
                       + $"estimate {estimate:N0} ({(double)estimate / bytes:N3} of measured), span {span:N0} s ({span / 60:N1} min), "
                       + $"measured per row incl. its sample's share {(double)bytes / rows:N1}");
        // Calibration of the per-sample constant: the same 450 samples with no session rows.
        var (empty, emptyBytes) = MeasureRing(450, 0, (k, i) => 1, 0);
        _out.WriteLine($"G4 CALIBRATION: {empty.Length} samples with no rows measured {emptyBytes:N0} bytes = {(double)emptyBytes / empty.Length:N1} a sample; "
                       + $"so a row is {(double)(bytes - (double)emptyBytes / empty.Length * ring.Length) / rows:N1} bytes");
        Assert.InRange(estimate, 1, LiveSampleMath.RingByteCap);
        Assert.InRange(bytes, 1, 25L * 1024 * 1024);
        Assert.InRange((double)estimate, bytes * 0.75, bytes * 1.25);   // the constants are the measured ones
        Assert.True(ring.Length < 450, "the cap, not the 15 minutes, bounds this ring");
        Assert.True(span >= 300, "review 1 ruling F9: a worst-case ring under 5 minutes is a STOP");
        Assert.True(span < LiveSampleMath.RingSpan.TotalSeconds);
        Assert.Equal(2.0 * (ring.Length - 1), span, 3);
    }

    private static (long Measured, long Estimate, int Entries) MeasureTextCacheFill()
    {
        long least = long.MaxValue, estimate = 0;
        int entries = 0;
        for (int attempt = 0; attempt < 4; attempt++)
        {
            var allocBefore = GC.GetAllocatedBytesForCurrentThread();
            var cache = new LiveTextCache();
            int i = 0;
            while (cache.EstimatedBytes < LiveSampleMath.TextCacheByteCap - 8_000)
            {
                var h = new byte[44];
                BitConverter.TryWriteBytes(h, i);
                h[43] = 1;
                cache.Store(new LiveStatementKey(h, i % 7 * 2, -1, false), new string('s', 20 + i * 37 % 2000));
                i++;
            }
            var allocDelta = GC.GetAllocatedBytesForCurrentThread() - allocBefore;
            if (attempt > 0)
            {
                least = Math.Min(least, allocDelta);
                estimate = cache.EstimatedBytes;
                entries = cache.Count;
            }
            GC.KeepAlive(cache);
        }
        return (least, estimate, entries);
    }

    [Fact]
    public void T9_the_text_cache_estimate_is_within_25_percent_at_its_cap()
    {
        var (measured, estimate, entries) = MeasureTextCacheFill();
        _out.WriteLine($"T9 TEXT CACHE: entries {entries:N0}, estimate {estimate:N0}, measured {measured:N0} ({(double)estimate / measured:N3} of measured), "
                       + $"measured per entry beyond 2 x length {(measured - (estimate - (long)entries * LiveSampleMath.TextCacheEntryOverhead)) / (double)entries:N1}");
        Assert.InRange(estimate, 1, LiveSampleMath.TextCacheByteCap);
        Assert.InRange((double)estimate, measured * 0.75, measured * 1.25);
    }

    [Fact]
    public async System.Threading.Tasks.Task T9_resists_background_allocator_disturbance()
    {
        using var cts = new System.Threading.CancellationTokenSource();
        var churn = System.Threading.Tasks.Task.Run(() =>
        {
            while (!cts.IsCancellationRequested)
            {
                var buf = new byte[2 * 1024 * 1024];
                buf[0] = 1;
                GC.Collect(0, GCCollectionMode.Forced, blocking: false);
            }
        });
        try
        {
            var (measured, estimate, _) = MeasureTextCacheFill();
            Assert.InRange(estimate, 1, LiveSampleMath.TextCacheByteCap);
            Assert.InRange((double)estimate, measured * 0.75, measured * 1.25);
        }
        finally
        {
            cts.Cancel();
            await churn;
        }
    }

    [Fact]
    public void G5_a_typical_ring_of_20_working_sessions_that_persist_keeps_all_15_minutes()
    {
        var (ring, bytes) = MeasureRing(450, 20, (k, i) => 1 + i, 2000);
        var estimate = LiveSampleMath.EstimateBytes(ring);
        _out.WriteLine($"G5 RING BYTES: samples {ring.Length}, rows {ring.Sum(s => s.Rows.Count):N0}, measured {bytes:N0} bytes "
                       + $"({bytes / 1048576.0:N2} MB), estimate {estimate:N0}, span {LiveSampleMath.SpanSeconds(ring):N0} s");
        Assert.Equal(450, ring.Length);
        Assert.Equal(898.0, LiveSampleMath.SpanSeconds(ring), 3);
        Assert.InRange(estimate, 1, LiveSampleMath.RingByteCap);
        Assert.InRange(bytes, 1, LiveSampleMath.RingByteCap);
        Assert.All(ring.Skip(1), s => Assert.All(s.Rows, r => Assert.False(r.RateIsFloor)));   // the same requests: exact rates
    }
}
