/* In the name of God, the Merciful, the Compassionate */

#nullable enable

using System;
using System.Globalization;

namespace SQLTriage.Data.Services.GuardedCapture;

/// <summary>One load reading of the server (R5 as amended by H4, H5, L3): the summed <c>total_cpu_usage_ms</c> and the
/// summed <c>runnable_tasks_count</c> over VISIBLE ONLINE schedulers, their count, the active user requests, and the
/// server's <c>ms_ticks</c> and SYSUTCDATETIME() at the read. CPU percent needs TWO samples (a delta).</summary>
public sealed record LoadSample(long CpuMs, int Schedulers, long Runnable, int ActiveUserRequests, long MsTicks, DateTime ServerUtc);

/// <summary>
/// THE thresholds of the load guard, in ONE place (brief R5, ruled in §6 H4/H5). Orchestrator's numbers: start when SQL
/// CPU is under 70 % over the first 10 s interval, runnable tasks per scheduler under 2 and active user requests under 50;
/// stop when two consecutive 10 s intervals each read SQL CPU at or above 85 % or runnable per scheduler at or above 4.
/// Measured idle on 2026-10-21 (builder probe): SQL CPU 0.3-0.6 %, runnable 0, active user requests 0 on OLD2017 and
/// NEW2022. They never trip under the standard workload (critic L3), so the refuse and trip proofs use the test seam
/// <see cref="XeCaptureSession.ThresholdsForTests"/>, never an edit here.
/// </summary>
public sealed record GuardThresholds(double StartCpuPercent = 70, double StartRunnablePerScheduler = 2, int StartActiveRequests = 50,
    double TripCpuPercent = 85, double TripRunnablePerScheduler = 4, int TripConsecutiveIntervals = 2)
{
    public static readonly GuardThresholds Default = new();
}

public enum GuardVerdict { Pending, Start, Refuse, Continue, Stop }

/// <summary>What the guard read: SQL CPU % over the last interval (null before the second sample), runnable tasks per
/// scheduler and active user requests at the last sample.</summary>
public sealed record GuardReading(double? CpuPercent, double RunnablePerScheduler, int ActiveRequests)
{
    /// <summary>The log line's readings: <c>cpu=&lt;n&gt;% runnable=&lt;n&gt; active=&lt;n&gt;</c>.</summary>
    public string LogText => string.Create(CultureInfo.InvariantCulture,
        $"cpu={(CpuPercent is { } c ? c.ToString("0.0", CultureInfo.InvariantCulture) : "-")}% runnable={RunnablePerScheduler:0.00} active={ActiveRequests}");
}

/// <summary>A guard decision. <see cref="Over"/> = the client words for the reading that was over its limit (for the named
/// state), <see cref="Reason"/> = the log line's reason.</summary>
public sealed record GuardDecision(GuardVerdict Verdict, GuardReading? Reading, string Reason, string? Over = null);

/// <summary>
/// THE LOAD GUARD of a guarded capture (brief I2, R5, H4, H5, M12). Before a capture starts it needs two samples one
/// interval apart (CPU is a delta); while it runs it reads once per interval and stops after
/// <see cref="GuardThresholds.TripConsecutiveIntervals"/> consecutive intervals over a trip threshold. A sample that could
/// not be read (null) REFUSES before the start and STOPS while running: the guard never decides blind (M12). Pure: the
/// caller does the reads (one per interval, riding the change check's counters loop), so the guard is tested without a server.
/// </summary>
public sealed class CaptureLoadGuard
{
    private readonly GuardThresholds _t;
    private LoadSample? _previous;
    private int _overIntervals;

    public CaptureLoadGuard(GuardThresholds? thresholds = null) => _t = thresholds ?? GuardThresholds.Default;

    public GuardThresholds Thresholds => _t;

    /// <summary>The first sample, taken when the capture starts. Pending (CPU needs a second sample), or Refuse when unreadable.</summary>
    public GuardDecision First(LoadSample? sample)
    {
        _previous = sample;
        if (sample is null || sample.Schedulers <= 0) return Unreadable(GuardVerdict.Refuse);
        return new GuardDecision(GuardVerdict.Pending, new GuardReading(null, PerScheduler(sample), sample.ActiveUserRequests), "first reading taken");
    }

    /// <summary>The second sample, one interval later: Start, or Refuse naming the reading over its start limit.</summary>
    public GuardDecision StartDecision(LoadSample? sample)
    {
        var reading = Read(sample);
        if (reading is null) return Unreadable(GuardVerdict.Refuse);
        if (reading.CpuPercent >= _t.StartCpuPercent)
            return Over(GuardVerdict.Refuse, reading, GuardedCaptureText.SqlCpuReading(reading.CpuPercent!.Value), "SQL CPU", _t.StartCpuPercent, "%");
        if (reading.RunnablePerScheduler >= _t.StartRunnablePerScheduler)
            return Over(GuardVerdict.Refuse, reading, GuardedCaptureText.RunnableReading(reading.RunnablePerScheduler), "runnable per scheduler", _t.StartRunnablePerScheduler, "");
        if (reading.ActiveRequests >= _t.StartActiveRequests)
            return Over(GuardVerdict.Refuse, reading, GuardedCaptureText.ActiveReading(reading.ActiveRequests), "active user requests", _t.StartActiveRequests, "");
        return new GuardDecision(GuardVerdict.Start, reading, "under the start limits");
    }

    /// <summary>One interval while the capture runs: Continue, or Stop after the stated number of consecutive intervals
    /// over a trip threshold, or at once when the sample could not be read.</summary>
    public GuardDecision Running(LoadSample? sample)
    {
        var reading = Read(sample);
        if (reading is null) return Unreadable(GuardVerdict.Stop);
        var cpuOver = reading.CpuPercent >= _t.TripCpuPercent;
        var runOver = reading.RunnablePerScheduler >= _t.TripRunnablePerScheduler;
        _overIntervals = cpuOver || runOver ? _overIntervals + 1 : 0;
        if (_overIntervals < _t.TripConsecutiveIntervals) return new GuardDecision(GuardVerdict.Continue, reading, "under the trip limits");
        return cpuOver
            ? Over(GuardVerdict.Stop, reading, GuardedCaptureText.SqlCpuReading(reading.CpuPercent!.Value), "SQL CPU", _t.TripCpuPercent, "%", _overIntervals)
            : Over(GuardVerdict.Stop, reading, GuardedCaptureText.RunnableReading(reading.RunnablePerScheduler), "runnable per scheduler", _t.TripRunnablePerScheduler, "", _overIntervals);
    }

    /// <summary>The reading for this sample against the previous one; null when either is missing or the delta is not a
    /// time interval (ticks did not move forward, or the CPU counter went back: a restart).</summary>
    private GuardReading? Read(LoadSample? sample)
    {
        var prev = _previous;
        _previous = sample;
        if (sample is null || prev is null || sample.Schedulers <= 0) return null;
        var elapsed = sample.MsTicks - prev.MsTicks;
        var cpu = sample.CpuMs - prev.CpuMs;
        if (elapsed <= 0 || cpu < 0) return null;
        return new GuardReading(100.0 * cpu / (sample.Schedulers * (double)elapsed), PerScheduler(sample), sample.ActiveUserRequests);
    }

    private static double PerScheduler(LoadSample s) => s.Schedulers <= 0 ? 0 : s.Runnable / (double)s.Schedulers;

    private static GuardDecision Unreadable(GuardVerdict v) => new(v, null, "the load could not be read");

    private static GuardDecision Over(GuardVerdict v, GuardReading r, string words, string what, double limit, string unit, int intervals = 1) =>
        new(v, r, FormattableString.Invariant(
            $"{what} {(what == "SQL CPU" ? r.CpuPercent!.Value : what == "runnable per scheduler" ? r.RunnablePerScheduler : r.ActiveRequests):0.##}{unit} at or over {limit:0.##}{unit}")
            + (v == GuardVerdict.Stop ? FormattableString.Invariant($" for {intervals} consecutive intervals") : ""), words);
}
