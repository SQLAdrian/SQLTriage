/* In the name of God, the Merciful, the Compassionate */

using System;
using System.Collections.Generic;
using System.Data;
using System.Globalization;
using System.Linq;

namespace SQLTriage.Data.Services.WaitAnalysis;

public enum WaitSourceKind { Window, SinceRestart }

public enum WaitLevel { Context = -1, Normal = 0, WorthALook = 1, Problem = 2 }

/// <summary>One wait type's totals over a period: waits (waiting_tasks_count), wait ms and signal ms.</summary>
public sealed record WaitSample(string WaitType, long Tasks, long WaitMs, long SignalMs);

public sealed record WaitFamilyRow(
    string Family, string Status, WaitLevel Level, string Measured, double Value,
    string Threshold, string Source, string SourceRef, bool IsHeuristic);

public sealed record WaitTypeRow(
    string WaitType, double SecondsPerCorePerMinute, double? AvgMs, long Waits, double PercentOfWaiting,
    WaitNote? Note, string LibraryUrl);

public sealed record WaitAnalysisResult(
    string Headline, WaitSourceKind Source, double Minutes, int Cores,
    IReadOnlyList<WaitFamilyRow> Families, IReadOnlyList<WaitTypeRow> Waits, WaitTypeRow Total);

/// <summary>The since-restart rows the livewaits.verdict panel SQL returns, parsed.</summary>
public sealed record WaitSinceRestart(IReadOnlyList<WaitSample> Waits, int Cores, double UptimeMinutes);

/// <summary>
/// THE one place the wait page judges anything (brief R2/C1). Pure: no SQL, no clock, no I/O.
/// INVARIANT (INV-1): no wait that <see cref="WaitCategoryClassifier.IsIdleBenign"/> calls idle is shown or counted,
/// whatever filtered the rows before they got here. Guard: WaitAnalyzerTests (the idle fixture rows must vanish) and
/// the lane's mutation that deletes the filter.
/// </summary>
public static class WaitAnalyzer
{
    private static readonly CultureInfo Inv = CultureInfo.InvariantCulture;

    public static WaitAnalysisResult Analyze(IEnumerable<WaitSample> samples, int cores, double minutes, WaitSourceKind source)
    {
        var waits = samples
            .Where(s => !string.IsNullOrEmpty(s.WaitType))
            .Where(s => !WaitCategoryClassifier.IsIdleBenign(s.WaitType))
            .GroupBy(s => s.WaitType, StringComparer.OrdinalIgnoreCase)
            .Select(g => new WaitSample(g.Key, g.Sum(x => x.Tasks), g.Sum(x => x.WaitMs), g.Sum(x => x.SignalMs)))
            .Where(s => s.WaitMs > 0 || s.Tasks > 0)
            .OrderByDescending(s => s.WaitMs).ThenBy(s => s.WaitType, StringComparer.Ordinal)
            .ToList();

        var coreCount = Math.Max(1, cores);
        double totalMs = waits.Sum(w => (double)w.WaitMs);
        double PerCoreMin(double ms) => minutes > 0 ? ms / 1000.0 / coreCount / minutes : 0.0;
        double Pct(double ms) => totalMs > 0 ? ms * 100.0 / totalMs : 0.0;

        var rows = waits.Select(w => new WaitTypeRow(
            w.WaitType, PerCoreMin(w.WaitMs), w.Tasks > 0 ? (double)w.WaitMs / w.Tasks : null, w.Tasks, Pct(w.WaitMs),
            WaitNotes.For(w.WaitType), WaitNotes.LibraryUrl(w.WaitType))).ToList();
        long totalTasks = waits.Sum(w => w.Tasks);
        var total = new WaitTypeRow("TOTAL", PerCoreMin(totalMs), totalTasks > 0 ? totalMs / totalTasks : null,
            totalTasks, totalMs > 0 ? 100.0 : 0.0, null, "");

        var families = WaitThresholds.Rows.Select(t => Judge(t, waits, totalMs, PerCoreMin(totalMs))).ToList();
        return new WaitAnalysisResult(Headline(families, totalMs), source, minutes, coreCount, families, rows, total);
    }

    private static WaitFamilyRow Judge(WaitThreshold t, List<WaitSample> waits, double totalMs, double loadPerCoreMin)
    {
        var mine = waits.Where(w => t.Matches(w.WaitType)).ToList();
        double value;
        string measured;
        WaitLevel level;
        switch (t.Measure)
        {
            case WaitMeasure.Load:
                value = loadPerCoreMin;
                var light = value < t.WorthALookAt;
                return Row(t, light ? "light" : "busy", WaitLevel.Context, F(value, 2) + " s per core per minute", value);
            case WaitMeasure.SignalPercent:
                value = totalMs > 0 ? waits.Sum(w => (double)w.SignalMs) * 100.0 / totalMs : 0.0;
                measured = F(value, 1) + "% of wait time is signal wait";
                level = Band(t, value);
                break;
            case WaitMeasure.WaitCount:
                value = mine.Sum(w => (double)w.Tasks);
                measured = Count(value, t);
                level = Band(t, value);
                break;
            case WaitMeasure.ResourceAvgMs:
                double tasks = mine.Sum(w => (double)w.Tasks);
                if (tasks <= 0) return Row(t, "normal", WaitLevel.Normal, "No " + Names(t) + " waits", 0.0);
                value = mine.Sum(w => (double)(w.WaitMs - w.SignalMs)) / tasks;
                measured = F(value, 2) + " ms per wait over " + N(tasks) + " waits";
                level = Band(t, value);
                break;
            case WaitMeasure.SharePercent:
                value = totalMs > 0 ? mine.Sum(w => (double)w.WaitMs) * 100.0 / totalMs : 0.0;
                measured = F(value, 1) + "% of wait time";
                level = Band(t, value);
                break;
            case WaitMeasure.ShareWithCount:
                value = totalMs > 0 ? mine.Sum(w => (double)w.WaitMs) * 100.0 / totalMs : 0.0;
                measured = Count(mine.Sum(w => (double)w.Tasks), t) + ", " + F(value, 1) + "% of wait time";
                level = Band(t, value);
                break;
            case WaitMeasure.CountThenShare:
                double count = mine.Sum(w => (double)w.Tasks);
                value = totalMs > 0 ? mine.Sum(w => (double)w.WaitMs) * 100.0 / totalMs : 0.0;
                measured = Count(count, t) + ", " + F(value, 1) + "% of wait time";
                level = value >= t.ProblemAt ? WaitLevel.Problem : count >= t.WorthALookAt ? WaitLevel.WorthALook : WaitLevel.Normal;
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(t), t.Measure, "unknown measure");
        }
        return Row(t, Label(level), level, measured, value);
    }

    private static WaitLevel Band(WaitThreshold t, double v)
    {
        var problem = t.ProblemStrictlyAbove ? v > t.ProblemAt : v >= t.ProblemAt;
        if (problem) return WaitLevel.Problem;
        return v >= t.WorthALookAt ? WaitLevel.WorthALook : WaitLevel.Normal;
    }

    public static string Label(WaitLevel l) => l switch
    {
        WaitLevel.Problem => "problem",
        WaitLevel.WorthALook => "worth a look",
        _ => "normal",
    };

    private static WaitFamilyRow Row(WaitThreshold t, string status, WaitLevel level, string measured, double value) =>
        new(t.Family, status, level, measured, value, t.ThresholdText, t.SourceText, t.SourceRef, t.IsHeuristic);

    private static string Names(WaitThreshold t) => string.Join(" or ", t.WaitTypes.Concat(t.Prefixes.Select(p => p + "*")));

    private static string Count(double n, WaitThreshold t) => N(n) + " " + Names(t) + (n == 1 ? " wait" : " waits");

    private static string F(double v, int d) => v.ToString("N" + d, Inv);

    private static string N(double v) => v.ToString("N0", Inv);

    /// <summary>The verdict sentence. Plain and short: the load, then problems, then what is worth a look.</summary>
    public static string Headline(IReadOnlyList<WaitFamilyRow> families, double totalMs)
    {
        if (totalMs <= 0) return "No waits were recorded in this period.";
        var parts = new List<string>();
        var load = families.FirstOrDefault(f => f.Level == WaitLevel.Context);
        if (load != null) parts.Add(load.Status == "light" ? "Quiet server." : "Busy server.");
        var problems = families.Where(f => f.Level == WaitLevel.Problem).Select(f => Lower(f.Family)).Distinct().ToList();
        var worth = families.Where(f => f.Level == WaitLevel.WorthALook).Select(f => Lower(f.Family)).Distinct()
                            .Where(f => !problems.Contains(f)).ToList();
        if (problems.Count > 0)
            parts.Add((problems.Count == 1 ? "One problem: " : Word(problems.Count) + " problems: ") + Join(problems) + ".");
        if (worth.Count > 0)
            parts.Add((worth.Count == 1 ? "One thing is worth a look: " : Word(worth.Count) + " things are worth a look: ") + Join(worth) + ".");
        if (problems.Count == 0 && worth.Count == 0) parts.Add("Nothing is over its threshold.");
        return string.Join(" ", parts);
    }

    private static string Lower(string s) =>
        s.Length > 1 && char.IsUpper(s[0]) && !char.IsUpper(s[1]) ? char.ToLowerInvariant(s[0]) + s[1..] : s;

    private static string Word(int n) => n switch
    {
        2 => "Two", 3 => "Three", 4 => "Four", 5 => "Five", 6 => "Six", 7 => "Seven", 8 => "Eight", 9 => "Nine",
        _ => n.ToString(Inv),
    };

    private static string Join(List<string> xs) =>
        xs.Count == 1 ? xs[0] : string.Join(", ", xs.Take(xs.Count - 1)) + " and " + xs[^1];

    /// <summary>
    /// Parses the livewaits.verdict panel's rows: wait_type, waiting_tasks_count, wait_time_ms, signal_wait_time_ms,
    /// cores and uptime_seconds. Returns null when the table is missing or has none of those columns.
    /// </summary>
    public static WaitSinceRestart? ReadSinceRestart(DataTable? dt)
    {
        if (dt == null) return null;
        string[] need = { "wait_type", "waiting_tasks_count", "wait_time_ms", "signal_wait_time_ms", "cores", "uptime_seconds" };
        if (need.Any(c => !dt.Columns.Contains(c))) return null;
        var list = new List<WaitSample>();
        int cores = 0;
        double uptimeSeconds = 0;
        foreach (DataRow r in dt.Rows)
        {
            if (r["wait_type"] is not string wt) continue;
            list.Add(new WaitSample(wt, L(r["waiting_tasks_count"]), L(r["wait_time_ms"]), L(r["signal_wait_time_ms"])));
            cores = (int)L(r["cores"]);
            uptimeSeconds = r["uptime_seconds"] == DBNull.Value ? 0 : Convert.ToDouble(r["uptime_seconds"], Inv);
        }
        return new WaitSinceRestart(list, cores, uptimeSeconds / 60.0);
    }

    private static long L(object o) => o == null || o == DBNull.Value ? 0L : Convert.ToInt64(o, Inv);
}

/// <summary>One history row as WaitStatsHistoryService stored it: a 30 s delta (<paramref name="CoveredSeconds"/> null),
/// or a compacted 5-minute bucket row whose covered seconds are stored (lane wait-history-five-minute-sums, D1/F20).</summary>
public sealed record WaitHistoryRow(string SnapshotId, DateTime RecordedAtUtc, string WaitType, string Category,
    long DeltaWaitMs, long DeltaTasks, long DeltaSignalMs, double? CoveredSeconds = null);

/// <summary>Per-wait sums over a window, and the minutes those sums actually cover.</summary>
public sealed record WaitWindowTotals(IReadOnlyList<WaitSample> Waits, double Minutes, int Snapshots,
    DateTime FromUtc, DateTime ToUtc)
{
    /// <summary>True when the window read at least one compacted 5-minute row (lane wait-history-five-minute-sums, F19):
    /// the WaitAnalysis panel then says that waits under 10 ms in a 5-minute period are not kept.</summary>
    public bool HasCompacted { get; init; }
}

/// <summary>
/// Pure summing for <see cref="WaitStatsHistoryService.GetWindowTotals"/>. INVARIANT (brief C2): idle is decided by
/// <see cref="WaitCategoryClassifier.IsIdleBenign"/> on the wait type AT READ TIME; the stored category is never
/// trusted (rows up to 7 days old were classified by an older list). Minutes (C3): newest snapshot minus the
/// server's snapshot just before the oldest one in the window; with no earlier snapshot the oldest snapshot's deltas
/// are dropped and minutes = newest minus oldest. Fewer than 2 snapshots in the window gives null.
/// GAPS (gate F1, re-gate R1-R4): each counted snapshot covers at most <see cref="MaxGapIntervals"/> sampling intervals
/// of the CONFIGURED cadence (WaitStats:SnapshotIntervalSeconds, default 30, passed in by the reader; never inferred from
/// the gaps). The premise is made true by the writer: WaitStatsService stores no delta when its baseline is older than
/// that (<see cref="BaselineTooOld"/>), so a snapshot after any stop carries at most that much time.
/// COMPACTED ROWS (lane wait-history-five-minute-sums, D3/F4/F20): a row with <see cref="WaitHistoryRow.CoveredSeconds"/>
/// is a 5-minute bucket that <see cref="WaitStatsHistoryService.CompactOld"/> wrote from 30 s rows. Its covered seconds are
/// counted once per snapshot id and it needs no prior snapshot; a 30 s row right after it measures its gap to the bucket's
/// recorded_at (the MAX of its source rows), as it did to the last source row. The result is null only when no compacted
/// row is in the window AND fewer than 2 live snapshots are.
/// Guard: WaitWindowReaderTests, WaitHistoryCompactionTests.
/// </summary>
public static class WaitWindowSummer
{
    /// <summary>WaitStatsService's default cadence (config WaitStats:SnapshotIntervalSeconds, default 30).</summary>
    public const double DefaultIntervalSeconds = 30.0;

    /// <summary>The most intervals one stored snapshot may cover. 2.5 keeps a tick that overran (the next one dropped,
    /// a 2-interval gap) and drops a baseline left over from a stop.</summary>
    public const double MaxGapIntervals = 2.5;

    /// <summary>The writer's rule: true when the previous reading is too old to give a delta.</summary>
    public static bool BaselineTooOld(DateTime? previousReadUtc, DateTime nowUtc, double intervalSeconds) =>
        previousReadUtc.HasValue && (nowUtc - previousReadUtc.Value).TotalSeconds > MaxGapIntervals * intervalSeconds;

    /// <summary>The seconds one 30 s snapshot covers: its gap to the previous snapshot, capped at
    /// <see cref="MaxGapIntervals"/> configured intervals. The ONE rule the summer and the compaction both use.</summary>
    public static double CappedGapSeconds(DateTime previousUtc, DateTime atUtc, double intervalSeconds) =>
        Math.Min((atUtc - previousUtc).TotalSeconds,
            MaxGapIntervals * (intervalSeconds > 0 ? intervalSeconds : DefaultIntervalSeconds));

    public static WaitWindowTotals? Sum(IReadOnlyList<WaitHistoryRow> rowsInWindow, DateTime? priorSnapshotUtc,
        double intervalSeconds = DefaultIntervalSeconds)
    {
        var snapshots = rowsInWindow.GroupBy(r => r.SnapshotId)
            .Select(g => (Id: g.Key, At: g.Min(r => r.RecordedAtUtc),
                          Covered: g.Select(r => r.CoveredSeconds).FirstOrDefault(c => c.HasValue)))
            .OrderBy(s => s.At).ToList();
        var compacted = snapshots.Count(s => s.Covered.HasValue);
        if (snapshots.Count == 0 || (compacted == 0 && snapshots.Count < 2)) return null;

        var dropped = new HashSet<string>(StringComparer.Ordinal);
        var from = snapshots[0].At;
        double seconds = 0;
        for (int i = 0; i < snapshots.Count; i++)
        {
            var s = snapshots[i];
            if (s.Covered is double covered)
            {
                seconds += covered;
                if (i == 0) from = s.At.AddSeconds(-covered);
                continue;
            }
            DateTime? previous = i > 0
                ? snapshots[i - 1].At
                : (priorSnapshotUtc.HasValue && priorSnapshotUtc.Value < s.At ? priorSnapshotUtc : null);
            if (previous == null)
            {
                dropped.Add(s.Id);   // the oldest snapshot with nothing before it: its deltas cover an unknown span
                continue;
            }
            if (i == 0) from = previous.Value;
            seconds += CappedGapSeconds(previous.Value, s.At, intervalSeconds);
        }
        var minutes = seconds / 60.0;
        if (minutes <= 0) return null;

        var waits = rowsInWindow
            .Where(r => !dropped.Contains(r.SnapshotId))
            .Where(r => !WaitCategoryClassifier.IsIdleBenign(r.WaitType))
            .GroupBy(r => r.WaitType, StringComparer.OrdinalIgnoreCase)
            .Select(g => new WaitSample(g.Key, g.Sum(r => r.DeltaTasks), g.Sum(r => r.DeltaWaitMs), g.Sum(r => r.DeltaSignalMs)))
            .ToList();
        return new WaitWindowTotals(waits, minutes, snapshots.Count, from, snapshots[^1].At) { HasCompacted = compacted > 0 };
    }
}
