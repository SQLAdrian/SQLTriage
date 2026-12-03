/* In the name of God, the Merciful, the Compassionate */

// Lane live-sessions-timeline-bubbles, step 3, the busiest-statements member (Adrian's request 2026-11-22, "top queries in the
// last 1 or 5 minutes"; meta evidence/live-sessions-timeline-2026-11-19/BRIEF-step3-live-timeline-bubbles.md, sections "Top
// press reads and the page holds in memory only (TQ2: nothing is written on the server or to a file).

using System;
using System.Collections.Generic;

namespace SQLTriage.Data.Models
{
    /// <summary>Which of the busiest-statements batches a read runs (LiveSessionSampler.ReadQueryStatsAsync).</summary>
    public enum LiveQsPart : byte { Probe, Stats, Detail }

    /// <summary>
    /// One busiest-statements read: the probe (Z-TQ1 point 1: the column groups and the plan-cache entry count), a stats
    /// read (read A or read B, Y-TQ1 point 1: <see cref="Spills"/> picks QueryStatsSql, else QueryStatsNoSpillsSql), or the
    /// details batch for at most 40 query hashes (Y-TQ1 point 4). <see cref="Since"/> is a stats read's @since (gate ruling
    /// Q1, rows TQ-22 to TQ-24): null for read A, read A's server LOCAL clock for read B, so B counts each hash's plans
    /// created inside the window (plans_since).
    /// </summary>
    public sealed record LiveQsAsk(LiveQsPart Part, bool Spills, IReadOnlyList<ulong>? Hashes, DateTime? Since = null)
    {
        public static LiveQsAsk Probe { get; } = new(LiveQsPart.Probe, false, null);
        public static LiveQsAsk Stats(bool spills, DateTime? since = null) => new(LiveQsPart.Stats, spills, null, since);
        public static LiveQsAsk Detail(IReadOnlyList<ulong> hashes) => new(LiveQsPart.Detail, false, hashes ?? throw new ArgumentNullException(nameof(hashes)));
    }

    /// <summary>
    /// Z-TQ1 point 1: the probe's answer. The three column groups (COL_LENGTH on sys.dm_exec_query_stats), the plan-cache
    /// entry count (SQL plans and object plans; null when the read was refused, <see cref="EntriesStatus"/> Failed), and the
    /// server's clocks.
    /// </summary>
    public sealed record LiveQsProbe(bool HasDop, bool HasGrant, bool HasSpills, long? PlanEntries, LiveReadStatus EntriesStatus,
        DateTime ServerUtc, DateTime ServerLocal);

    /// <summary>
    /// Y-TQ1 point 1: one query_hash of a stats read, summed over its cached plans. The version groups are null when the
    /// server has no such column (TQ5): dop (TotalDop, MaxDop), grant (GrantKb, UsedGrantKb, MaxUsedGrantKb), spills.
    /// Times are the server's LOCAL clock (T2: creation_time and last_execution_time are server-local datetime).
    /// <see cref="PlansSince"/> (gate ruling Q1): how many of its plans were created at or after the read's @since (0 for
    /// read A, whose @since is null).
    /// </summary>
    public sealed record LiveQsHash(ulong QueryHash, int Plans, int PlansSince, DateTime MinCreated, DateTime MaxCreated, DateTime? LastStarted,
        long Executions, long WorkerUs, long ElapsedUs, long LogicalReads, long LogicalWrites,
        long? TotalDop, long? MaxDop, long? GrantKb, long? UsedGrantKb, long? MaxUsedGrantKb, long? Spills);

    /// <summary>A stats read: its clocks, read BEFORE the stats SELECT (T15), and one row per query hash.</summary>
    public sealed record LiveQsSnapshot(DateTime ServerUtc, DateTime ServerLocal, IReadOnlyList<LiveQsHash> Hashes);

    /// <summary>
    /// Y-TQ1 point 4: one hash's detail row: the plan with the most CPU of that hash (its handles and statement offsets),
    /// the database of its batch, the monitoring flag (MonitoringStatementRule.IsMonitoring over the cut statement, in the
    /// SQL) and the cut statement text, at most 4,000 characters (memory only, B4).
    /// </summary>
    public sealed record LiveQsDetail(ulong QueryHash, byte[]? SqlHandle, byte[]? PlanHandle, int StartOffset, int EndOffset,
        string? DatabaseName, bool IsMonitoring, string? Text);

    /// <summary>
    /// What one ReadQueryStatsAsync returned: <see cref="Status"/> Read, or Failed when the server refused the read (no VIEW
    /// SERVER STATE, Y-TQ1 point 2: a caught SqlException, never thrown to the page). One of <see cref="Probe"/>,
    /// <see cref="Snapshot"/> or <see cref="Details"/> is set on Read. <see cref="Cost"/> is the batch's own cost (null: not
    /// measured).
    /// </summary>
    public sealed record LiveQsResult(LiveReadStatus Status, LiveQsProbe? Probe, LiveQsSnapshot? Snapshot,
        IReadOnlyList<LiveQsDetail>? Details, LiveOwnCost? Cost)
    {
        /// <summary>The server refused the read (permission).</summary>
        public static LiveQsResult Refused { get; } = new(LiveReadStatus.Failed, null, null, null, null);
    }

    /// <summary>
    /// How a hash's window was measured (Y-TQ1 point 3, Z-TQ1 point 5): Measured (B minus A, or B's whole sums for a hash
    /// first compiled inside the window); NotMeasured (a plan left the cache or recompiled during the window, or a sum went
    /// down: no numbers shown); AtLeast (only in B though compiled before A: its run count only, labelled "at least").
    /// </summary>
    public enum LiveTopKind : byte { Measured, NotMeasured, AtLeast }

    /// <summary>The panel's sort keys (the Top queries design): total CPU (the default), duration, reads, executions, grant.</summary>
    public enum LiveTopSort : byte { Cpu, Duration, Reads, Executions, Grant }

    /// <summary>
    /// One query hash over the window (LiveTopQueriesMath.Diff). Totals over the window; per-run figures are derived by the
    /// writer. A version group the server lacks is null (TQ5). <see cref="Detail"/> is set by LiveTopQueriesMath.Final for
    /// the hashes the details batch read.
    /// </summary>
    public sealed record LiveTopRow(ulong QueryHash, LiveTopKind Kind, bool CompiledInWindow, int Plans, long Executions,
        double CpuMs, double DurationMs, long LogicalReads, long LogicalWrites, double? DopPerRun, long? MaxDop,
        double? GrantKbPerRun, double? UsedGrantKbPerRun, long? MaxUsedGrantKb, long? Spills, DateTime? LastStarted,
        LiveQsDetail? Detail = null);

    /// <summary>
    /// The window's result: its real length and server-local ends, the rows (after Final: the detailed rows that are not
    /// monitoring, at most LiveTopQueriesMath.DetailMax), and the counts the panel states so nothing is hidden silently.
    /// </summary>
    public sealed record LiveTopQueriesResult(double WindowSeconds, DateTime FromLocal, DateTime ToLocal, IReadOnlyList<LiveTopRow> Rows,
        int MeasuredCount, int NotMeasuredCount, int LeftCache, int MonitoringCount, double MonitoringCpuMs, bool DetailsRead,
        bool HasDop, bool HasGrant, bool HasSpills);

    /// <summary>Where a press stands (Z-TQ1): the page holds one <see cref="LiveTopQueriesView"/>, null when idle.</summary>
    public enum LiveTopPhase : byte { Probing, Confirm, ReadingA, Waiting, ReadingB, Done, Failed, NotOnThisVersion }

    /// <summary>Why a press failed: the server refused a read (permission), or another failure (its type name is logged only).</summary>
    public enum LiveTopFailure : byte { None, Permission, Other }

    /// <summary>
    /// The page's busiest-statements state, page-level (T7: not a card field), memory only. <see cref="A"/> is dropped after
    /// the diff and at ResetTopQueries (T22). <see cref="Plan"/> is the last plan press's result for row
    /// <see cref="PlanIndex"/>.
    /// </summary>
    public sealed record LiveTopQueriesView(LiveTopPhase Phase, int WindowSeconds, LiveQsProbe? Probe = null, LiveOwnCost? ProbeCost = null,
        LiveQsSnapshot? A = null, LiveOwnCost? ACost = null, LiveOwnCost? BCost = null, LiveOwnCost? DetailCost = null,
        LiveTopQueriesResult? Result = null, LiveTopFailure Failure = LiveTopFailure.None, LiveCardResult? Plan = null, int PlanIndex = -1,
        bool PlanBusy = false);
}
