/* In the name of God, the Merciful, the Compassionate */

using System;
using System.Collections.Generic;
using System.Linq;

namespace SQLTriage.Data.Services.WaitAnalysis;

/// <summary>What a threshold row measures. The arithmetic for each lives in <see cref="WaitAnalyzer"/>.</summary>
public enum WaitMeasure
{
    /// <summary>Total waiting seconds per core per minute. Context only, never judged (brief C4).</summary>
    Load,
    /// <summary>Signal wait time as a percentage of all waiting.</summary>
    SignalPercent,
    /// <summary>Number of waits (waiting_tasks_count) of the named types.</summary>
    WaitCount,
    /// <summary>Average resource wait per wait in ms: (wait_time_ms - signal_wait_time_ms) / waiting_tasks_count (C12).</summary>
    ResourceAvgMs,
    /// <summary>The named waits' share of all waiting, in percent.</summary>
    SharePercent,
    /// <summary>Any wait is worth a look; a share at or over <see cref="WaitThreshold.ProblemAt"/> percent is a problem.</summary>
    CountThenShare,
    /// <summary>The named waits' share of all waiting, judged like <see cref="SharePercent"/>; shown with their count.</summary>
    ShareWithCount,
}

/// <summary>
/// One row of THE threshold table. The analyzer and the page both read <see cref="WaitThresholds.Rows"/>; nothing
/// restates a band anywhere else. INVARIANT (brief INV-4): every row names its source. A row with no external source
/// says "SQLTriage heuristic" in <see cref="SourceText"/> and is flagged <see cref="IsHeuristic"/>; every other row
/// carries a URL or a file:line in <see cref="SourceRef"/>. Guard: WaitThresholdsCensusTests.
/// </summary>
public sealed record WaitThreshold(
    string Family,
    WaitMeasure Measure,
    IReadOnlyList<string> WaitTypes,
    IReadOnlyList<string> Prefixes,
    double WorthALookAt,
    double ProblemAt,
    bool ProblemStrictlyAbove,
    string ThresholdText,
    string SourceText,
    string SourceRef,
    bool IsHeuristic)
{
    public bool IsContext => Measure == WaitMeasure.Load;

    public bool Matches(string waitType) =>
        WaitTypes.Any(t => string.Equals(t, waitType, StringComparison.OrdinalIgnoreCase))
        || Prefixes.Any(p => waitType.StartsWith(p, StringComparison.OrdinalIgnoreCase));
}

public static class WaitThresholds
{
    public const string Heuristic = "SQLTriage heuristic";
    public const string ThisFile = "Data/Services/WaitAnalysis/WaitThresholds.cs";
    public const string MsIoUrl = "https://learn.microsoft.com/en-us/troubleshoot/sql/database-engine/performance/troubleshoot-sql-io-performance";
    public const string MsDmvUrl = "https://learn.microsoft.com/en-us/sql/relational-databases/system-dynamic-management-views/sys-dm-os-wait-stats-transact-sql";

    /// <summary>Load below this many waiting seconds per core per minute reads "light", else "busy".</summary>
    public const double LightLoadBelow = 24.0;

    private static readonly string[] None = Array.Empty<string>();

    public static readonly IReadOnlyList<WaitThreshold> Rows = new[]
    {
        new WaitThreshold("Load", WaitMeasure.Load, None, None, LightLoadBelow, double.PositiveInfinity, false,
            "Under 24 s per core per minute is light. More is busy. Load alone is not judged.",
            "Method: Brent Ozar, Wait Time per Core per Second (sp_BlitzFirst check 20). Light under 24: SQLTriage heuristic, from his example of 0.4 s per core per second as no hard work.",
            "https://www.brentozar.com/go/measure; BPScripts/Install-All-Scripts.sql:43362", false),

        new WaitThreshold("CPU pressure", WaitMeasure.SignalPercent, None, None, 30.0, 50.0, false,
            "Signal wait under 30% is normal. 30% to 50% is worth a look. 50% or more is a problem.",
            "Erik Darling's sp_PerfCheck 2.8: medium at 30% signal wait, high at 50%.",
            "scripts/sp_PerfCheck.sql:2477-2498", false),

        // not any wait. A quiet PC showed CPU pressure "worth a look" on 533 momentary waits in 31 h (0.0% of wait time).
        new WaitThreshold("CPU pressure", WaitMeasure.ShareWithCount, new[] { "THREADPOOL" }, None, 1.0, double.PositiveInfinity, false,
            "THREADPOOL at 1% or more of wait time is worth a look.",
            "SQLTriage heuristic. A THREADPOOL wait means a task found no free worker thread.",
            ThisFile, true),

        new WaitThreshold("Log writes", WaitMeasure.ResourceAvgMs, new[] { "WRITELOG" }, None, 10.0, 15.0, true,
            "Under 10 ms per write is normal. 10 to 15 ms is worth a look. Over 15 ms is a problem.",
            "Microsoft Learn, Troubleshoot slow SQL Server performance caused by I/O issues: I/O waits should generally stay below 10-15 ms.",
            MsIoUrl, false),

        new WaitThreshold("Data file I/O", WaitMeasure.ResourceAvgMs, None, new[] { "PAGEIOLATCH_" }, 10.0, 15.0, true,
            "Under 10 ms per read is normal. 10 to 15 ms is worth a look. Over 15 ms is a problem.",
            "Microsoft Learn, Troubleshoot slow SQL Server performance caused by I/O issues: I/O waits should generally stay below 10-15 ms.",
            MsIoUrl, false),

        new WaitThreshold("Parallelism", WaitMeasure.SharePercent, new[] { "CXPACKET", "CXSYNC_PORT", "CXSYNC_CONSUMER" }, None, 25.0, 50.0, false,
            "Under 25% of wait time is normal. 25% to 50% is worth a look. 50% or more is a problem. CXCONSUMER is shown and not judged. Skew between threads cannot be measured from these totals.",
            "SQLTriage heuristic. Microsoft's reference page for the wait statistics DMV calls CXCONSUMER a normal part of parallel query execution.",
            ThisFile + "; " + MsDmvUrl, true),

        new WaitThreshold("Memory grants", WaitMeasure.CountThenShare, new[] { "RESOURCE_SEMAPHORE" }, None, 1.0, 10.0, false,
            "No waits is normal. Any wait is worth a look. 10% or more of wait time is a problem.",
            "SQLTriage heuristic. A RESOURCE_SEMAPHORE wait means a query waited for memory to run.",
            ThisFile, true),

        new WaitThreshold("Locking", WaitMeasure.SharePercent, None, new[] { "LCK_M_" }, 10.0, 25.0, false,
            "Under 10% of wait time is normal. 10% to 25% is worth a look. 25% or more is a problem.",
            "SQLTriage heuristic.",
            ThisFile, true),

        new WaitThreshold("Network / client", WaitMeasure.SharePercent, new[] { "ASYNC_NETWORK_IO" }, None, 10.0, 25.0, false,
            "Under 10% of wait time is normal. 10% to 25% is worth a look. 25% or more is a problem.",
            "SQLTriage heuristic. This wait is usually the client reading results slowly.",
            ThisFile, true),

        new WaitThreshold("External calls", WaitMeasure.SharePercent, new[] { "OLEDB" }, new[] { "PREEMPTIVE_" }, 25.0, 50.0, false,
            "Under 25% of wait time is normal. 25% to 50% is worth a look. 50% or more is a problem.",
            "SQLTriage heuristic. Idle PREEMPTIVE waits are left out before this is measured.",
            ThisFile, true),
    };
}
