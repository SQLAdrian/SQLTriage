/* In the name of God, the Merciful, the Compassionate */

// ── L1 stage A (lane service-first-U2, 2026-09-29): INV-B4, the trend is a forecast ─────────────
//
// A trend fires only when (a) the regression explains the data (R-squared at least 0.3 over at least 20
// trend samples, AlertBaselineService.TrendFitAccepted), (b) the slope points the way the alert calls bad,
// and (c) at that slope the FIXED warning is crossed within 24 hours. The ETA is ONE expression for both
// operators, (fixedWarn - value) / slope, which is positive exactly when the value is heading for the
// warning. Every fact below goes through the real AdaptiveBounds.Decide with a row that passes every other
// gate (floor, span, sample count), so only the property named can decide it.

using System;
using SQLTriage.Data.Models;
using SQLTriage.Data.Services;
using Xunit;

namespace SQLTriage.Tests;

public sealed class AdaptiveBoundsTrendTests
{
    private static AlertDefinition Gt() => new()
    {
        Id = "u2_gt", Operator = "greater_than", Unit = "percent",
        Thresholds = new AlertThresholds { Warning = 80, Critical = 90 },
    };

    private static AlertDefinition Lt() => new()
    {
        Id = "u2_lt", Operator = "less_than", Unit = "percent",
        Thresholds = new AlertThresholds { Warning = 10, Critical = 5 },
    };

    private static readonly AdaptiveFloor GtFloor = new("u2_gt", 60, "test");
    private static readonly AdaptiveFloor LtFloor = new("u2_lt", 20, "test");

    /// <summary>A fresh trend row with no spread (so no learned fence), 8 days of span and 40 trend samples.</summary>
    private static BaselineStats TrendRow(double slope, double rSquared = 0.9) => new()
    {
        AlertId = "u2", SampleCount = 40, P50 = 50, Iqr = 0,
        TrendSlopePerHour = slope, TrendSampleCount = 40, TrendRSquared = rSquared,
        SpanHours = 192, LastComputed = DateTime.UtcNow,
    };

    private static FiringBasis? Decide(AlertDefinition a, double value, BaselineStats row, AdaptiveFloor floor)
        => AdaptiveBounds.Decide(a, value, row, floor, DateTime.UtcNow, acrossAllServers: false);

    [Fact]
    public void AFlatNoisySeriesWithAShortEta_doesNotFire()
    {
        // 70 rising 2 per hour would reach 80 in 5 hours, but R-squared 0.1 says the line explains nothing.
        Assert.Null(Decide(Gt(), 70, TrendRow(+2, rSquared: 0.1), GtFloor));
        // CONTROL: the same row with a real fit fires.
        Assert.Equal(AlertBasisKind.TrendAnomaly, Decide(Gt(), 70, TrendRow(+2), GtFloor)?.Kind);
    }

    [Fact]
    public void RisingWithTheWarningTenHoursAway_firesWarningAndStatesTheEta()
    {
        var r = Decide(Gt(), 70, TrendRow(+1), GtFloor);
        Assert.NotNull(r);
        Assert.Equal(AlertBasisKind.TrendAnomaly, r!.Kind);
        Assert.Null(r.Threshold);
        Assert.NotNull(r.Why);
        Assert.Equal(10, r.Why!.EtaHours!.Value, 6);
        Assert.Equal(1, r.Why.SlopePerHour!.Value, 6);
        Assert.Equal(80, r.Why.FixedWarning);
        Assert.Equal(60, r.Why.Floor);
    }

    [Fact]
    public void RisingWithTheWarningThirtyHoursAway_doesNotFire()
        => Assert.Null(Decide(Gt(), 70, TrendRow(1.0 / 3), GtFloor));

    [Fact]
    public void ASlopeTheWayTheAlertCallsGood_doesNotFire()
    {
        Assert.Null(Decide(Gt(), 70, TrendRow(-2), GtFloor));
        Assert.Null(Decide(Lt(), 15, TrendRow(+0.5), LtFloor));
    }

    [Fact]
    public void LessThanFalling_firesWarningWithTheSameEtaExpression()
    {
        // 15 falling 0.5 per hour reaches the fixed warning of 10 in (10 - 15) / -0.5 = 10 hours.
        var r = Decide(Lt(), 15, TrendRow(-0.5), LtFloor);
        Assert.NotNull(r);
        Assert.Equal(AlertBasisKind.TrendAnomaly, r!.Kind);
        Assert.Equal(10, r.Why!.EtaHours!.Value, 6);
        // And 30 hours away does not fire.
        Assert.Null(Decide(Lt(), 15, TrendRow(-5.0 / 30), LtFloor));
    }
}
