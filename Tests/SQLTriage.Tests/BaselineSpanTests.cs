/* In the name of God, the Merciful, the Compassionate */

// ── L1 stage A (lane service-first-U2, 2026-09-29): INV-B5, seven days of evidence ───────────────
//
// Nothing learned fires until the stats window spans seven days, and the span is the FIRST sample to the
// service that ran for a day, was down for six and came back: its first sample is a week old but its
// samples cover one day, and it has not learned a week of anything.
//
// The span tests go through the REAL RecomputeAllStatsAsync over a cache database of the test's own, with
// samples inserted at stated times, and then ask the real EvaluateAdaptive. So they cover both halves of
// the span: how ComputeStats measures it and what RecomputeAllStatsAsync hands it.
//
// Residual LOW, recorded (G2-10): two samples a week apart still pass the span gate. The gate is about
// span, not density.

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Threading.Tasks;
using SQLTriage.Data.Models;
using SQLTriage.Data.Services;
using Xunit;

namespace SQLTriage.Tests;

public sealed class BaselineSpanTests : IDisposable
{
    private readonly AdaptiveTestHarness _h = new();
    public void Dispose() => _h.Dispose();

    [Fact]
    public void ADefaultRowHasNoSpan()
    {
        Assert.Equal(0, new BaselineStats().SpanHours);
        var noTimes = AlertBaselineService.ComputeStats("cpu_sql_usage", "S", new List<double> { 1, 2, 3 }, AdaptiveTestHarness.NoTrend);
        Assert.Equal(0, noTimes.SpanHours);
    }

    [Fact]
    public async Task SixPointNineDays_doesNotFire_sevenPointZero_does()
    {
        var now = DateTime.UtcNow;
        Assert.Null(await EvaluateAfterSamples(now, now.AddDays(-6.9), now));
        Assert.Equal(AlertBasisKind.LearnedBaseline, (await EvaluateAfterSamples(now, now.AddDays(-7.0).AddMinutes(-1), now))?.Kind);
    }

    /// <summary>The down-for-six-days case: every sample in the FIRST day of an 8-day-old window, then a
    /// recompute now. First sample to LastComputed is 8 days (which the old definition would pass); first
    /// to last sample is 1 day, which must not learn.</summary>
    [Fact]
    public async Task ServiceDownForSixDays_hasAOneDaySpan_andDoesNotLearn()
    {
        var now = DateTime.UtcNow;
        Assert.Null(await EvaluateAfterSamples(now, now.AddDays(-8), now.AddDays(-7)));
        // CONTROL: the same samples spread over the whole 8 days do learn.
        Assert.Equal(AlertBasisKind.LearnedBaseline, (await EvaluateAfterSamples(now, now.AddDays(-8), now))?.Kind);
    }

    /// <summary>Inserts 24 cpu_sql_usage samples of 55..62 percent evenly from <paramref name="first"/> to
    /// <paramref name="last"/>, runs the real recompute, and asks the real EvaluateAdaptive about a reading
    /// of 72 (past the learned fence and the 60 floor, short of the fixed 80).</summary>
    private async Task<FiringBasis?> EvaluateAfterSamples(DateTime now, DateTime first, DateTime last)
    {
        using var baseline = _h.NewBaseline(out var definitions);
        var alert = definitions.GetAlert("cpu_sql_usage")!;
        var values = new[] { 55.0, 57, 59, 62 };
        using (var conn = _h.BaselineCache!.CreateExternalConnection())
        {
            for (var i = 0; i < 24; i++)
            {
                var at = first + TimeSpan.FromTicks((last - first).Ticks * i / 23);
                using var cmd = conn.CreateCommand();
                cmd.CommandText = @"INSERT INTO alert_baseline_samples
                    (alert_id, server_name, sampled_at, value, hour_of_day, day_of_week, fetched_at)
                    VALUES (@a, @s, @t, @v, 0, 0, @t)";
                cmd.Parameters.AddWithValue("@a", alert.Id);
                cmd.Parameters.AddWithValue("@s", AdaptiveTestHarness.Server);
                cmd.Parameters.AddWithValue("@t", at.ToString("o", CultureInfo.InvariantCulture));
                cmd.Parameters.AddWithValue("@v", values[i % values.Length]);
                cmd.ExecuteNonQuery();
            }
        }

        await baseline.RecomputeAllStatsAsync();
        return baseline.EvaluateAdaptive(alert, AdaptiveTestHarness.Server, 72, now);
    }
}
