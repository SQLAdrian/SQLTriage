/* In the name of God, the Merciful, the Compassionate */

#nullable enable

using System;
using System.Globalization;
using SQLTriage.Data.Services.ChangeVerification;

namespace SQLTriage.Data.Services.GuardedCapture;

/// <summary>
/// THE 1-in-k SAMPLE of the guarded Extended Events capture (lane bundle-xe-ring-buffer-panels M4, rulings M4-a/b/c). The
/// query truncated it and the reading became a loss state. A second session counts every run exactly (a
/// <c>package0.histogram</c> on query_hash_signed); the ring session keeps 1 statement event in every k
/// (<c>package0.divides_by_uint64(package0.counter, k)</c>, kept 2,004 of 20,000 in the critic's probe), with k calibrated
/// from the histogram's first interval so the sample stays under <see cref="TargetEvents"/> per window. Tests:
/// SQLTriage.Tests.Gated.GuardedXeSampledCaptureTests.
/// </summary>
public static class XeSampling
{
    /// <summary>The expected sampled statement events per window the ring is sized for (under the ~2,500 the XML view shows).</summary>
    public const int TargetEvents = 2000;

    /// <summary>The calibration interval the ruling allows: 10% of the window, at most 60 s. The capture calibrates at the
    /// first guard interval after the histogram starts, which is never longer than this for the shipped window and interval
    /// (120 s / 10 s), and it projects from the MEASURED elapsed server time.</summary>
    public static int CalibrationCapMs(int windowSeconds) => Math.Min(windowSeconds * 100, 60_000);

    /// <summary>k = max(1, ceil(projected runs / <see cref="TargetEvents"/>)); always 1 under <see cref="XeSampledJudging.HistogramCountsOnly"/> (the switch, <see cref="XeSampleMethod.Judging"/>).
    /// <paramref name="runsSoFar"/> = the histogram's total over <paramref name="elapsedMs"/>; unknown (null or no time) = 1.</summary>
    public static int SampleEvery(long? runsSoFar, long elapsedMs, int windowSeconds)
    {
        if (XeSampleMethod.Judging == XeSampledJudging.HistogramCountsOnly || runsSoFar is not { } runs || runs <= 0 || elapsedMs <= 0) return 1;
        var projected = (double)runs * windowSeconds * 1000.0 / elapsedMs;
        return (int)Math.Max(1, Math.Ceiling(projected / TargetEvents));
    }

}
