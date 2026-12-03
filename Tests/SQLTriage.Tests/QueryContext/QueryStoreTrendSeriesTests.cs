/* In the name of God, the Merciful, the Compassionate */
using FluentAssertions;
using SQLTriage.Data.Models;
using SQLTriage.Data.Services.QueryContext;
using Xunit;

namespace SQLTriage.Tests;

/// <summary>
/// What the reader makes of the rows SQL already summed (lane top-queries-s2-query-store-trend, O3, O4, C4, C15):
/// microseconds to milliseconds, the execution-weighted average, the plan ids each interval saw with a new plan marked,
/// the FIXED hourly glyph grid with gaps (never invented zeros), and the chart's series (hourly below 60-minute intervals).
/// </summary>
public sealed class QueryStoreTrendSeriesTests
{
    private static readonly QueryStoreTrendWindow W = QueryStoreTrendBatchingTests.Window;
    private static readonly string H = QueryStoreTrendBatchingTests.Hash(7);

    private static async Task<(QueryStoreDatabaseTrend Db, QueryStoreQueryTrend Q)> Read(int intervalMinutes,
        IEnumerable<QsIntervalRow> intervals, IEnumerable<QsPlanRow> plans)
    {
        var fake = new FakeQueryStoreExecutor
        {
            Outcome = c =>
            {
                var raw = new QsRawDatabase { DbId = c.DbId, Options = new QsOptionsRow(true, 2, "READ_WRITE", 0, "ALL", intervalMinutes) };
                raw.Intervals.AddRange(intervals);
                raw.Plans.AddRange(plans);
                return raw;
            },
        };
        var result = await new QueryStoreRuntimeStatsReader(fake).ReadAsync(new ServerConnection(), "srv", W, new[] { (5, H) });
        var (db, q) = result.For(5, H);
        return (db!, q!);
    }

    private static DateTimeOffset T(double hours) => W.FromUtc.AddHours(hours);

    [Fact]
    public async Task Step3_the_cards_runs_and_duration_strips_and_its_plan_change_hours()
    {
        var rows = new[]
        {
            new QsIntervalRow(H, T(0), T(0.5), 2, 4_000_000, 1_000_000, 1),
            new QsIntervalRow(H, T(0.5), T(1), 3, 3_000_000, 1_000_000, 1),
            new QsIntervalRow(H, T(5), T(5.5), 0, 0, 0, 0),
            new QsIntervalRow(H, T(10), T(10.5), 4, 8_000_000, 2_000_000, 1),
        };
        var (_, q) = await Read(30, rows, new[] { new QsPlanRow(H, 10, T(0), T(10)), new QsPlanRow(H, 11, T(10), T(10)) });
        var runs = QueryStoreTrendMap.HourlyExecutions(W, q);
        runs.Should().HaveCount(QueryStoreTrendWindow.HourCount);
        runs[0].Should().Be(5);
        runs[5].Should().BeNull("no execution in that hour is a gap, never 0");
        runs[10].Should().Be(4);
        var mean = QueryStoreTrendMap.HourlyMeanDurationMs(W, q);
        mean[0].Should().Be(1400, "7,000 ms over 5 runs");
        mean[5].Should().BeNull();
        mean[10].Should().Be(2000);
        // Q16r: plan 10 was in use from the first interval with executions: no mark; plan 11 first ran in hour 10.
        QueryStoreTrendMap.PlanChangeHours(W, q).Should().Equal(10);
    }

    [Fact]
    public void The_window_is_seven_days_of_whole_hours_ending_now()
    {
        var now = new DateTimeOffset(2026, 10, 16, 5, 30, 0, TimeSpan.Zero);
        var w = QueryStoreTrendWindow.EndingAt(now);
        w.ToUtc.Should().Be(now);
        w.FromUtc.Should().Be(new DateTimeOffset(2026, 10, 9, 6, 0, 0, TimeSpan.Zero));
        QueryStoreTrendWindow.HourCount.Should().Be(168);
    }

    [Fact]
    public async Task One_summed_interval_row_becomes_milliseconds_with_an_execution_weighted_average()
    {
        // SQL summed two plans and two execution types into this one row (C4): 4 executions, 6 s of duration, 2 s of CPU.
        var (_, q) = await Read(1, new[] { new QsIntervalRow(H, T(1), T(1).AddMinutes(1), 4, 6_000_000, 2_000_000, 1234) },
            new[] { new QsPlanRow(H, 10, T(1), T(1)), new QsPlanRow(H, 11, T(1), T(1)) });

        var i = q.Intervals.Should().ContainSingle().Subject;
        i.Executions.Should().Be(4);
        i.TotalDurationMs.Should().Be(6000);
        i.AvgDurationMs.Should().Be(1500);
        i.TotalCpuMs.Should().Be(2000);
        i.LogicalReads.Should().Be(1234);
        i.PlanIds.Should().BeEquivalentTo(new long[] { 10, 11 }, "both plans ran in the interval");
    }

    [Fact]
    public async Task Each_interval_lists_the_plans_whose_span_covers_it_and_marks_a_plan_that_first_appears()
    {
        var rows = new[] { 0.0, 1, 2 }.Select(h => new QsIntervalRow(H, T(h), T(h).AddHours(1), 1, 1000, 1000, 1));
        var (_, q) = await Read(60, rows.Reverse(), new[] { new QsPlanRow(H, 10, T(0), T(1)), new QsPlanRow(H, 11, T(1), T(2)) });

        q.Intervals.Select(i => i.StartUtc).Should().BeInAscendingOrder("SQL returns newest first; the trend is oldest first");
        q.Intervals[0].PlanIds.Should().Equal(10);
        q.Intervals[0].NewPlanIds.Should().Equal(10);
        q.Intervals[1].PlanIds.Should().Equal(10, 11);
        q.Intervals[1].NewPlanIds.Should().Equal(new long[] { 11 }, "plan 11 first appears here: a plan change is visible");
        q.Intervals[2].PlanIds.Should().Equal(11);
        q.Intervals[2].NewPlanIds.Should().BeEmpty();
    }

    [Fact]
    public async Task The_glyph_is_a_fixed_hourly_grid_with_gaps_not_zeros()
    {
        var rows = new[]
        {
            new QsIntervalRow(H, T(3).AddMinutes(1), T(3).AddMinutes(2), 2, 0, 1_000, 0),
            new QsIntervalRow(H, T(3).AddMinutes(30), T(3).AddMinutes(31), 2, 0, 2_000, 0),
            new QsIntervalRow(H, T(167).AddMinutes(5), T(167).AddMinutes(6), 1, 0, 5_000, 0),
            new QsIntervalRow(H, T(-1), T(-1).AddMinutes(1), 1, 0, 9_000, 0),   // before the window: not drawn
        };
        var (db, q) = await Read(1, rows, Array.Empty<QsPlanRow>());

        var glyph = QueryStoreTrendMap.HourlyCpuMs(W, q);
        glyph.Should().HaveCount(168);
        glyph[3].Should().Be(3, "the intervals that start in an hour are summed");
        glyph[167].Should().Be(5);
        glyph.Count(v => v is null).Should().Be(166, "an hour with no Query Store interval is a gap, never a zero");

        QueryStoreTrendMap.ChartIsHourly(db, q).Should().BeTrue("1-minute intervals are charted per hour");
        QueryStoreTrendMap.ChartPoints(W, db, q, "Total CPU").Select(p => (p.Time, p.Value)).Should().Equal(
            (T(3).UtcDateTime, 3.0), (T(167).UtcDateTime, 5.0));
    }

    [Fact]
    public async Task Intervals_of_an_hour_or_more_are_charted_as_returned_in_UTC()
    {
        var rows = new[] { new QsIntervalRow(H, T(5), T(6), 1, 0, 4_000, 0), new QsIntervalRow(H, T(6), T(7), 1, 0, 8_000, 0) };
        var (db, q) = await Read(60, rows, Array.Empty<QsPlanRow>());

        QueryStoreTrendMap.ChartIsHourly(db, q).Should().BeFalse();
        var points = QueryStoreTrendMap.ChartPoints(W, db, q, "Total CPU");
        points.Select(p => p.Value).Should().Equal(4, 8);
        points.Should().OnlyContain(p => p.Time.Kind == DateTimeKind.Utc && p.Series == "Total CPU");
        points.Count.Should().BeLessThanOrEqualTo(QueryStoreTrendMap.ChartMaxPoints);
    }

    [Fact]
    public async Task A_hit_cap_is_reported_as_Truncated()
    {
        var fake = new FakeQueryStoreExecutor
        {
            Outcome = c => new QsRawDatabase { DbId = c.DbId, Options = new QsOptionsRow(true, 2, "READ_WRITE", 0, "ALL", 1), Truncated = true },
        };
        var result = await new QueryStoreRuntimeStatsReader(fake).ReadAsync(new ServerConnection(), "srv", W, new[] { (5, H) });
        result.For(5, H).Database!.Truncated.Should().BeTrue();
    }
}
