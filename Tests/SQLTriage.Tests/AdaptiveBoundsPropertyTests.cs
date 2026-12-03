/* In the name of God, the Merciful, the Compassionate */

// ── L1 stage A (lane service-first-U2, 2026-09-29): the learned-bounds invariants, swept ──────────
//
// AdaptiveBounds.Decide is THE ONE PLACE a learned or trend fire is decided. This class drives it with
// windows generated through the REAL AlertBaselineService.ComputeStats and SelectFences, on both
// operators, and checks each invariant on every (window, value) pair:
//
//   INV-B1  a learned or trend fire needs the value strictly past the product floor;
//   INV-B2  a fixed breach is never an adaptive fire, and the learned fence in force is
//           max(fence, floor) for greater_than and min(fence, floor) for less_than;
//   INV-B3  only the WARNING fence is read, only Warning kinds come back, and the evaluator routes
//           them as Warning even on a declared-Critical alert (engine level, below);
//   INV-B5  under seven days of span nothing fires.
//
// The oracle is computed here from the product's own SelectFences on the same row; nothing in this file
// re-implements a fence. The sweep is seeded, so a failure reproduces.

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging.Abstractions;
using SQLTriage.Data.Models;
using SQLTriage.Data.Services;
using Xunit;
using Xunit.Abstractions;

namespace SQLTriage.Tests;

public sealed class AdaptiveBoundsPropertyTests : IDisposable
{
    private readonly ITestOutputHelper _out;
    private readonly AdaptiveTestHarness _h = new();

    public AdaptiveBoundsPropertyTests(ITestOutputHelper output) => _out = output;

    public void Dispose() => _h.Dispose();

    private static readonly DateTime Now = new(2026, 9, 29, 0, 0, 0, DateTimeKind.Utc);

    /// <summary>greater_than, fixed 80/90, floor 60 (the shape of cpu_sql_usage).</summary>
    private static AlertDefinition Gt() => new()
    {
        Id = "u2_gt", Name = "U2 greater", Unit = "percent", Operator = "greater_than",
        Thresholds = new AlertThresholds { Warning = 80, Critical = 90 },
    };

    /// <summary>less_than, fixed 10/5, CEILING 20 (the shape of disk_space_low).</summary>
    private static AlertDefinition Lt() => new()
    {
        Id = "u2_lt", Name = "U2 less", Unit = "percent", Operator = "less_than",
        Thresholds = new AlertThresholds { Warning = 10, Critical = 5 },
    };

    private static readonly AdaptiveFloor GtFloor = new("u2_gt", 60, "test");
    private static readonly AdaptiveFloor LtFloor = new("u2_lt", 20, "test");

    // ── T5: the sweep ────────────────────────────────────────────────────────────────────────

    [Fact]
    public void Sweep_bothOperators()
    {
        var rng = new Random(20260929);
        var checkedPairs = 0;
        var learnedFires = 0;
        var trendFires = 0;
        var failures = new List<string>();

        foreach (var (alert, floor) in new[] { (Gt(), GtFloor), (Lt(), LtFloor) })
        {
            var lessThan = alert.Operator == "less_than";
            var f = floor.Value!.Value;
            var fixedWarn = alert.Thresholds.Warning!.Value;

            for (var w = 0; w < 240; w++)
            {
                // A window centred anywhere from well inside the floor to past the fixed warning.
                var center = lessThan ? 2 + rng.NextDouble() * 40 : 20 + rng.NextDouble() * 75;
                var spread = 0.5 + rng.NextDouble() * 12;
                var n = 12 + rng.Next(40);
                var samples = Enumerable.Range(0, n)
                    .Select(_ => center + (rng.NextDouble() + rng.NextDouble() - 1) * spread)
                    .OrderBy(v => v).ToList();

                // Half the windows carry a fitted trend (good or bad direction), half none.
                var trend = new List<(string, string, double, DateTime)>();
                if (rng.Next(2) == 0)
                {
                    var slope = (rng.NextDouble() * 2 - 1) * 3;
                    for (var i = 0; i < 40; i++)
                    {
                        var t = Now.AddHours(-72 + i * 1.8);
                        trend.Add((alert.Id, AdaptiveTestHarness.Server, center + slope * i * 1.8 + (rng.NextDouble() - 0.5) * 0.2, t));
                    }
                }

                // Every fifth window is one tick short of seven days (INV-B5).
                var span = w % 5 == 0 ? AdaptiveBounds.MinEvidenceSpanHours - 0.1 : 192;
                var row = AlertBaselineService.ComputeStats(alert.Id, AdaptiveTestHarness.Server, samples, trend,
                    firstSampleUtc: Now.AddHours(-span), lastSampleUtc: Now);
                // ComputeStats stamps LastComputed with the wall clock; the trend's freshness is judged against it.
                var now = row.LastComputed;
                var (warnFence, _) = AlertBaselineService.SelectFences(row, alert.Operator);

                for (var k = 0; k <= 100; k++)
                {
                    var value = lessThan ? k * 0.4 : k * 1.0;
                    checkedPairs++;
                    var r = AdaptiveBounds.Decide(alert, value, row, floor, now, acrossAllServers: false);
                    var fixedBreach = AlertEvaluationService.IsThresholdBreached(value, fixedWarn, alert.Operator);
                    var pastFloor = lessThan ? value < f : value > f;
                    string Where() => $"{alert.Operator} window {w} (center {center:F2}, spread {spread:F2}, span {span} h) value {value}";

                    if (fixedBreach && r != null) failures.Add($"B2: a fixed breach came back {r.Kind}: {Where()}");
                    if (span < AdaptiveBounds.MinEvidenceSpanHours && r != null) failures.Add($"B5: under 7 days fired {r.Kind}: {Where()}");
                    if (r == null) continue;

                    if (!pastFloor) failures.Add($"B1: {r.Kind} fired at or inside the floor {f}: {Where()}");
                    if (r.Kind is not (AlertBasisKind.LearnedBaseline or AlertBasisKind.TrendAnomaly))
                        failures.Add($"B3: Decide returned {r.Kind}: {Where()}");
                    if (r.Kind == AlertBasisKind.LearnedBaseline)
                    {
                        learnedFires++;
                        if (warnFence is not double fence) { failures.Add($"B3: a learned fire with no warning fence: {Where()}"); continue; }
                        var inForce = lessThan ? Math.Min(fence, f) : Math.Max(fence, f);
                        if (r.Threshold != inForce)
                            failures.Add($"B2/B3: learned threshold {r.Threshold} is not the fence in force {inForce} (warning fence {fence}, floor {f}): {Where()}");
                    }
                    else if (r.Kind == AlertBasisKind.TrendAnomaly) trendFires++;
                }
            }
        }

        _out.WriteLine($"pairs checked {checkedPairs}; learned fires {learnedFires}; trend fires {trendFires}; failures {failures.Count}");
        foreach (var fl in failures.Take(20)) _out.WriteLine(fl);

        // Liveness: a sweep that never fires proves nothing about what a fire looks like.
        Assert.True(learnedFires > 0, "HARNESS: the sweep produced no learned fire, so it checked nothing about one");
        Assert.True(trendFires > 0, "HARNESS: the sweep produced no trend fire, so it checked nothing about one");
        Assert.True(failures.Count == 0, string.Join(Environment.NewLine, failures.Take(20)));
    }

    // ── T6: every guard fails closed, each beside a control that fires ───────────────────────

    private static BaselineStats Firing(double warnFence) => AdaptiveTestHarness.UpperFenceRow("u2_gt", warnFence);

    [Fact]
    public void FailsClosed_nullFence()
    {
        // CONTROL: the row with spread fires a learned fence at 70.
        Assert.Equal(AlertBasisKind.LearnedBaseline, AdaptiveBounds.Decide(Gt(), 70, Firing(65), GtFloor, Now, false)?.Kind);

        // Zero spread: SelectFences hands back no fence (ruling 2026-08-23 #2), even though the row's
        // stored fence columns still hold a number. No trend either, so nothing fires.
        var noSpread = new BaselineStats
        {
            AlertId = "u2_gt", SampleCount = 40, Iqr = 0, P50 = 62, ThresholdWarn = 65, ThresholdCrit = 75,
            SpanHours = 192, LastComputed = DateTime.UtcNow,
        };
        Assert.Null(AdaptiveBounds.Decide(Gt(), 70, noSpread, GtFloor, Now, false));
    }

    [Fact]
    public void FailsClosed_nullWarning()
    {
        var noWarning = Gt();
        noWarning.Thresholds = new AlertThresholds { Warning = null, Critical = 90 };
        Assert.Equal(AlertBasisKind.LearnedBaseline, AdaptiveBounds.Decide(Gt(), 70, Firing(65), GtFloor, Now, false)?.Kind);
        Assert.Null(AdaptiveBounds.Decide(noWarning, 70, Firing(65), GtFloor, Now, false));
    }

    /// <summary>A fixed warning on the safe side of the floor leaves no band for learning. NOTE, measured
    /// by reasoning and stated so no mutation claim is made on it: this guard is redundant on the
    /// reachable domain (any value past such a floor is also past the fixed warning, which the fixed-breach
    /// guard refuses), so deleting it alone turns nothing red. The pin holds the behaviour, not the line.</summary>
    [Fact]
    public void FailsClosed_fixedWarnOnTheSafeSideOfTheFloor()
    {
        var low = Gt();
        low.Thresholds = new AlertThresholds { Warning = 50, Critical = 90 };
        foreach (var v in new[] { 40.0, 55, 61, 70, 85 })
            Assert.Null(AdaptiveBounds.Decide(low, v, Firing(45), GtFloor, Now, false));
    }

    [Fact]
    public void FailsClosed_idAbsentFromTheTable()
    {
        Assert.Null(AdaptiveFloors.For("u2_not_tabled"));
        Assert.Equal(AlertBasisKind.LearnedBaseline, AdaptiveBounds.Decide(Gt(), 70, Firing(65), GtFloor, Now, false)?.Kind);
        Assert.Null(AdaptiveBounds.Decide(Gt(), 70, Firing(65), AdaptiveFloors.For("u2_not_tabled"), Now, false));
    }

    [Fact]
    public void FailsClosed_offEntry()
    {
        // agent_job_long_running is tabled OFF (greater_than, fixed warning 200 s).
        var off = AdaptiveFloors.For("agent_job_long_running");
        Assert.NotNull(off);
        Assert.Null(off!.Value);
        var job = new AlertDefinition
        {
            Id = "agent_job_long_running", Operator = "greater_than",
            Thresholds = new AlertThresholds { Warning = 200, Critical = 500 },
        };
        var row = AdaptiveTestHarness.UpperFenceRow("agent_job_long_running", 100);
        Assert.Equal(AlertBasisKind.LearnedBaseline,
            AdaptiveBounds.Decide(job, 150, row, new AdaptiveFloor("agent_job_long_running", 50, "control"), Now, false)?.Kind);
        Assert.Null(AdaptiveBounds.Decide(job, 150, row, off, Now, false));
    }

    /// <summary>A constructed or loaded row (SpanHours 0, SampleCount 0, no spread) never fires. Several
    /// guards refuse it at once, so no single deletion turns this red; it pins the behaviour.</summary>
    [Fact]
    public void FailsClosed_defaultBaselineStats()
    {
        Assert.Null(AdaptiveBounds.Decide(Gt(), 70, new BaselineStats(), GtFloor, Now, false));
        Assert.Null(AdaptiveBounds.Decide(Lt(), 15, new BaselineStats(), LtFloor, Now, false));
    }

    // ── T7: the severity cap, engine level ───────────────────────────────────────────────────

    /// <summary>
    /// other fire of it to Critical. A learned or trend fire stays Warning. Driven through the real
    /// evaluator with the shipped definition and floor (70). CONTROL: a fixed fire at 86 is still lifted.
    /// </summary>
    [Fact]
    public async Task LearnedAndTrendFiresAreWarning_evenWhenDeclaredCritical()
    {
        using var baseline = _h.NewBaseline(out var definitions);
        var alert = definitions.GetAlert("database_space_full")!;
        Assert.Equal("Critical", alert.Severity, ignoreCase: true);
        Assert.Equal(85, alert.Thresholds.Warning);
        Assert.Equal(70, AdaptiveFloors.For(alert.Id)!.Value);

        AdaptiveTestHarness.SeedStats(baseline, alert.Id, AdaptiveTestHarness.Server,
            AdaptiveTestHarness.UpperFenceRow(alert.Id, 72));
        var learned = await _h.ObserveAsync(alert, definitions, baseline, AdaptiveTestHarness.Server, 80);
        Assert.NotNull(learned);
        Assert.Equal("LearnedBaseline", learned!.BasisKind);
        Assert.Equal("Warning", learned.Severity);

        AdaptiveTestHarness.SeedStats(baseline, alert.Id, AdaptiveTestHarness.Server, new BaselineStats
        {
            AlertId = alert.Id, ServerName = AdaptiveTestHarness.Server, SampleCount = 40, P50 = 75,
            TrendSlopePerHour = 2, TrendSampleCount = 40, TrendRSquared = 0.9, SpanHours = 192,
            LastComputed = DateTime.UtcNow,
        });
        var trend = await _h.ObserveAsync(alert, definitions, baseline, AdaptiveTestHarness.Server, 80);
        Assert.NotNull(trend);
        Assert.Equal("TrendAnomaly", trend!.BasisKind);
        Assert.Equal("Warning", trend.Severity);

        // CONTROL: the lift itself is intact for a fixed fire.
        var fixedFire = await _h.ObserveAsync(alert, definitions, baseline, AdaptiveTestHarness.Server, 86);
        Assert.NotNull(fixedFire);
        Assert.Equal("FixedThreshold", fixedFire!.BasisKind);
        Assert.Equal("Critical", fixedFire.Severity);
    }

    /// <summary>
    /// operator's own "page harder if unacknowledged" policy, for every basis. With escalate: true and no
    /// wait, a learned fire of database_space_full opens as Warning and the escalation in the same cycle
    /// makes it Critical. Escalation needs dry run OFF, so this writes one history row under a unique
    /// server name and resolves it in finally.
    /// </summary>
    [Fact]
    public async Task EscalationStillLiftsALearnedFire_byOperatorPolicy()
    {
        using var baseline = _h.NewBaseline(out var definitions);
        var alert = definitions.GetAlert("database_space_full")!;
        alert.Escalate = true;
        alert.EscalationThresholdEvents = 0;
        alert.EscalationWindowMinutes = 0;
        alert.EscalationAfterMinutes = 0;

        var server = "U2-R8-" + Guid.NewGuid().ToString("N");
        AdaptiveTestHarness.SeedStats(baseline, alert.Id, server, AdaptiveTestHarness.UpperFenceRow(alert.Id, 72));
        using var history = new AlertHistoryService(NullLogger<AlertHistoryService>.Instance);
        try
        {
            var state = await _h.ObserveAsync(alert, definitions, baseline, server, 80, dryRun: false, history: history);
            Assert.NotNull(state);
            Assert.Equal("LearnedBaseline", state!.BasisKind);
            Assert.True(state.IsEscalated, "HARNESS: escalate: true with no wait must escalate in the firing cycle");
            Assert.Equal("Critical", state.Severity);
        }
        finally
        {
            history.ResolveAlert(alert.Id, server);
        }
    }
}
