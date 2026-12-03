/* In the name of God, the Merciful, the Compassionate */

using System;
using System.Collections.Generic;
using System.Linq;
using SQLTriage.Data.Models;

namespace SQLTriage.Data.Services
{
    /// <summary>
    /// The busiest-statements panel's numbers (lane live-sessions-timeline-bubbles, step 3; meta
    /// evidence/live-sessions-timeline-2026-11-19/BRIEF-step3-live-timeline-bubbles.md, "Top queries" with critic rulings T1 to
    /// T22, stop ruling Y-TQ1 and Adrian's cost ruling Z-TQ1). Pure: no service, no clock, no I/O; numbers, not words (the
    /// words are LiveCardText's, T16).
    ///
    /// <para>INVARIANTS. (1) A number is a difference over the window or it is labelled (TQ4 as Y-TQ1 point 3 and Z-TQ1
    /// point 5 restate it, per query_hash; gate ruling Q1): a hash that lost a plan inside the window (B's plans less the
    /// plans B counts as created since A's local clock are fewer than A's plans: an eviction, a recompile, or one plan out
    /// and one in with the count equal), or whose sum went down, is NotMeasured and carries no number. (2) Every comparison with creation_time uses the
    /// server's LOCAL clock read before the stats SELECT (T2, T15). (3) A version column the server lacks is null, never 0
    /// (TQ5). (4) Nothing is dropped silently: hashes only in A, NotMeasured hashes and the monitoring statements left out are
    /// counted in the result. Tests: LiveTopQueriesTests (rows TQ-1 to TQ-21 over the captured NEW2022 and OLD2017 reads).</para>
    /// </summary>
    public static class LiveTopQueriesMath
    {
        /// <summary>The two windows a press may ask for, in seconds ("last 1 min", "last 5 min").</summary>
        public static readonly IReadOnlyList<int> Windows = new[] { 60, 300 };

        /// <summary>Y-TQ1 point 4: the details batch reads at most this many hashes (QueryStatsDetailSql has 40 parameters).</summary>
        public const int DetailMax = 40;

        /// <summary>The Top queries design: the table shows at most this many rows.</summary>
        public const int ShownMax = 20;

        /// <summary>
        /// entries, or when the count could not be read, the panel asks before read A.
        /// </summary>
        public const long BigCacheEntries = 50_000;

        /// <summary>
        /// Z-TQ1 point 2: the server CPU one stats read costs per plan-cache entry, in microseconds: the worst measured, the
        /// default instance (SQL Server 2025) at 7.2 to 8.0 µs an entry (builder-tq2's measure/dot-recheck.txt and
        /// measure/measure-dot.txt, lane scratch C:/temp/lanes/live-sessions-timeline-bubbles/builder-tq2/).
        /// </summary>
        public const int MicrosPerEntry = 8;

        /// <summary>
        /// The plan cache's entry limit the unread-count wording assumes: 4 entries a bucket x 40,009 buckets (the bucket
        /// count PROVED on all three instances by builder-tq; four a bucket BELIEVED, not fetched).
        /// </summary>
        public const long BelievedEntryLimit = 160_000;

        /// <summary>Z-TQ1 point 2: the estimated server CPU of ONE stats read over <paramref name="entries"/> entries, in ms.</summary>
        public static double EstimateReadMs(long entries) => Math.Max(0, entries) * (double)MicrosPerEntry / 1000.0;

        /// <summary>
        /// Build ruling 4: a press scans the plan cache three times (read A, read B and the details batch), so the warning
        /// states EstimateReadMs times this.
        /// </summary>
        public const int ReadsPerPress = 3;

        /// <summary>Z-TQ1 point 2 (row TQ-20): a press asks first when the cache holds more than BigCacheEntries, or the count is unknown.</summary>
        public static bool NeedsConfirm(long? entries) => entries is not { } n || n > BigCacheEntries;

        /// <summary>The two stats consts need the dop and grant groups (QueryStatsSql, QueryStatsNoSpillsSql); spills may be absent.</summary>
        public static bool Readable(LiveQsProbe probe) => probe != null && probe.HasDop && probe.HasGrant;

        /// <summary>
        /// Y-TQ1 point 3 with Z-TQ1 point 5 (rows TQ-1 to TQ-19 per query_hash) and gate ruling Q1 (rows TQ-22 to TQ-24): read
        /// A against read B. In both: NotMeasured when B's plans less its plans created since A's local clock (PlansSince) are
        /// fewer than A's plans (one of A's plans left the cache or recompiled, whatever B's count), a duplicate hash (T21) or
        /// any sum lower than A's; no row when no run
        /// finished in the window (TQ-19); else B minus A, flagged CompiledInWindow when B's newest plan is later than A's
        /// local clock. Only in B: B's whole sums when its oldest plan is later than A's local clock (TQ-2), else AtLeast
        /// (TQ-3). Only in A: counted in LeftCache (TQ-4).
        /// </summary>
        public static LiveTopQueriesResult Diff(LiveQsSnapshot a, LiveQsSnapshot b, LiveQsProbe columns)
        {
            if (a == null) throw new ArgumentNullException(nameof(a));
            if (b == null) throw new ArgumentNullException(nameof(b));
            if (columns == null) throw new ArgumentNullException(nameof(columns));
            var aLocal = a.ServerLocal;
            var byA = a.Hashes.GroupBy(h => h.QueryHash).ToDictionary(g => g.Key, g => g.ToList());
            var rows = new List<LiveTopRow>();
            var seenB = new HashSet<ulong>();
            foreach (var group in b.Hashes.GroupBy(h => h.QueryHash))
            {
                seenB.Add(group.Key);
                var hb = group.First();
                bool duplicate = group.Count() > 1;
                if (byA.TryGetValue(group.Key, out var inA))
                {
                    var ha = inA[0];
                    if (duplicate || inA.Count > 1 || hb.Plans - hb.PlansSince < ha.Plans)   // Q1: TQ-5b, TQ-5c, TQ-22, TQ-23
                    {
                        rows.Add(NotMeasured(hb));
                        continue;
                    }
                    var exec = hb.Executions - ha.Executions;
                    var worker = hb.WorkerUs - ha.WorkerUs;
                    var elapsed = hb.ElapsedUs - ha.ElapsedUs;
                    var reads = hb.LogicalReads - ha.LogicalReads;
                    var writes = hb.LogicalWrites - ha.LogicalWrites;
                    var dop = Minus(hb.TotalDop, ha.TotalDop);
                    var grant = Minus(hb.GrantKb, ha.GrantKb);
                    var used = Minus(hb.UsedGrantKb, ha.UsedGrantKb);
                    var spills = Minus(hb.Spills, ha.Spills);
                    if (exec < 0 || worker < 0 || elapsed < 0 || reads < 0 || writes < 0 || dop < 0 || grant < 0 || used < 0 || spills < 0)
                    {
                        rows.Add(NotMeasured(hb));   // TQ-6: a sum went down (plans left the cache, or a reset): never a negative number
                        continue;
                    }
                    if (exec == 0) continue;         // TQ-19: nothing finished in the window
                    rows.Add(Measured(hb, columns, hb.MaxCreated > aLocal, exec, worker, elapsed, reads, writes, dop, grant, used, spills));
                }
                else if (duplicate)
                    rows.Add(NotMeasured(hb));
                else if (hb.MinCreated >= aLocal)
                    rows.Add(Measured(hb, columns, true, hb.Executions, hb.WorkerUs, hb.ElapsedUs, hb.LogicalReads, hb.LogicalWrites,
                        hb.TotalDop, hb.GrantKb, hb.UsedGrantKb, hb.Spills));   // TQ-2: every run of it is inside the window
                else
                    rows.Add(new LiveTopRow(hb.QueryHash, LiveTopKind.AtLeast, false, hb.Plans, hb.Executions, 0, 0, 0, 0, null, null,
                        null, null, null, null, hb.LastStarted));   // TQ-3 (defensive): its run count only
            }
            int leftCache = byA.Keys.Count(k => !seenB.Contains(k));
            var measured = rows.Count(r => r.Kind == LiveTopKind.Measured);
            return new LiveTopQueriesResult((b.ServerUtc - a.ServerUtc).TotalSeconds, aLocal, b.ServerLocal, rows, measured,
                rows.Count - measured, leftCache, 0, 0, false, columns.HasDop, columns.HasGrant, columns.HasSpills);
        }

        private static long? Minus(long? b, long? a) => b is { } x && a is { } y ? x - y : null;

        private static LiveTopRow NotMeasured(LiveQsHash h) =>
            new(h.QueryHash, LiveTopKind.NotMeasured, false, h.Plans, 0, 0, 0, 0, 0, null, null, null, null, null, null, h.LastStarted);

        private static LiveTopRow Measured(LiveQsHash b, LiveQsProbe columns, bool compiledInWindow, long exec, long workerUs, long elapsedUs,
            long reads, long writes, long? dop, long? grant, long? used, long? spills)
        {
            double? PerRun(long? v) => v is { } x && exec > 0 ? (double)x / exec : null;
            return new LiveTopRow(b.QueryHash, LiveTopKind.Measured, compiledInWindow, b.Plans, exec, workerUs / 1000.0, elapsedUs / 1000.0,
                reads, writes,
                columns.HasDop ? PerRun(dop) : null, columns.HasDop ? b.MaxDop : null,
                columns.HasGrant ? PerRun(grant) : null, columns.HasGrant ? PerRun(used) : null, columns.HasGrant ? b.MaxUsedGrantKb : null,
                columns.HasSpills ? spills : null, b.LastStarted);
        }

        /// <summary>The value a measured row is ranked by under <paramref name="sort"/> (totals over the window; a missing group ranks 0).</summary>
        public static double SortValue(LiveTopRow row, LiveTopSort sort)
        {
            if (row == null) throw new ArgumentNullException(nameof(row));
            return sort switch
            {
                LiveTopSort.Duration => row.DurationMs,
                LiveTopSort.Reads => row.LogicalReads,
                LiveTopSort.Executions => row.Executions,
                LiveTopSort.Grant => (row.GrantKbPerRun ?? 0) * row.Executions,
                _ => row.CpuMs,
            };
        }

        /// <summary>
        /// The rows in the order the table shows them: measured rows by <paramref name="sort"/>, largest first (ties by hash),
        /// then the labelled rows (NotMeasured, AtLeast) by their last start, newest first.
        /// </summary>
        public static IReadOnlyList<LiveTopRow> Order(IEnumerable<LiveTopRow> rows, LiveTopSort sort)
        {
            if (rows == null) throw new ArgumentNullException(nameof(rows));
            var list = rows.ToList();
            return list.Where(r => r.Kind == LiveTopKind.Measured).OrderByDescending(r => SortValue(r, sort)).ThenBy(r => r.QueryHash)
                .Concat(list.Where(r => r.Kind != LiveTopKind.Measured).OrderByDescending(r => r.LastStarted ?? DateTime.MinValue).ThenBy(r => r.QueryHash))
                .ToList();
        }

        /// <summary>
        /// Y-TQ1 point 4: the hashes the details batch reads: the measured rows with the most CPU (at most DetailMax), then, if
        /// room is left, the labelled rows by their last start.
        /// </summary>
        public static IReadOnlyList<ulong> DetailHashes(LiveTopQueriesResult diff)
        {
            if (diff == null) throw new ArgumentNullException(nameof(diff));
            return Order(diff.Rows, LiveTopSort.Cpu).Take(DetailMax).Select(r => r.QueryHash).ToList();
        }

        /// <summary>
        /// Y-TQ1 point 4 (T8 option (a)): the window's rows once the details batch answered: the DetailHashes rows, each with its
        /// detail; a row the batch flagged as monitoring (MonitoringStatementRule, in the SQL) leaves the rows and is counted with
        /// its measured CPU ("N monitoring statements left out of the top 40, X ms CPU"). When the batch did not run or failed
        /// (<paramref name="details"/> null), the rows stay with no detail and no monitoring statement is left out (DetailsRead
        /// false says so).
        /// </summary>
        public static LiveTopQueriesResult Final(LiveTopQueriesResult diff, IReadOnlyList<LiveQsDetail>? details)
        {
            if (diff == null) throw new ArgumentNullException(nameof(diff));
            var picked = new HashSet<ulong>(DetailHashes(diff));
            var pool = diff.Rows.Where(r => picked.Contains(r.QueryHash)).ToList();
            if (details == null)
                return diff with { Rows = pool, DetailsRead = false };
            var byHash = new Dictionary<ulong, LiveQsDetail>();
            foreach (var d in details) byHash.TryAdd(d.QueryHash, d);
            var kept = new List<LiveTopRow>();
            int monitoring = 0;
            double monitoringCpu = 0;
            foreach (var r in pool)
            {
                var d = byHash.TryGetValue(r.QueryHash, out var x) ? x : null;
                if (d is { IsMonitoring: true })
                {
                    monitoring++;
                    if (r.Kind == LiveTopKind.Measured) monitoringCpu += r.CpuMs;
                    continue;
                }
                kept.Add(r with { Detail = d });
            }
            return diff with { Rows = kept, MonitoringCount = monitoring, MonitoringCpuMs = monitoringCpu, DetailsRead = true };
        }
    }
}
