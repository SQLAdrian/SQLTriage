/* In the name of God, the Merciful, the Compassionate */
#nullable enable
using System;
using System.Collections.Generic;
using SQLTriage.Data.Models;

namespace SQLTriage.Data.Services
{
    /// <summary>
    /// THE ONE PLACE a learned or trend fire is decided (L1, INV-B1..B5). Pure: no clock, no I/O.
    /// The only product caller is AlertBaselineService.EvaluateAdaptive, which picks the stats row.
    /// Guards, by their real names: AdaptiveBoundsPropertyTests (B1, B2, B3, B5 on both operators),
    /// AdaptiveBoundsTrendTests (B4), AdaptiveFloorsCensusTests (B7), AdaptiveExplanationCensusTests (B6),
    /// EvaluatorAdaptiveCallCensusTests (one caller).
    ///
    /// <para>INV-B1: a learned or trend fire needs the value strictly past the product floor. INV-B2:
    /// it never fires where the fixed warning already decides (a fixed breach is a fixed fire), and
    /// the fence in force is the floor or the learned fence, whichever is further out; never
    /// Math.Clamp. INV-B3: only the WARNING fence is read, and every fire this returns is Warning
    /// (the evaluator caps the severity). INV-B4: a trend fires only on an accepted fit, pointing the
    /// way the alert calls bad, with the fixed warning at most <see cref="ForecastHorizonHours"/>
    /// ahead. INV-B5: seven days of sample span before anything learned fires.</para>
    /// </summary>
    internal static class AdaptiveBounds
    {
        /// <summary>INV-B5: seven days of sample span before any learned fence or trend.</summary>
        internal const double MinEvidenceSpanHours = 7 * 24;
        /// <summary>INV-B4: a trend fires only when the fixed warning is at most this far ahead.</summary>
        internal const double ForecastHorizonHours = 24;

        internal static FiringBasis? Decide(AlertDefinition alert, double value, BaselineStats? row,
                                            AdaptiveFloor? floor, DateTime nowUtc, bool acrossAllServers)
        {
            if (row is null || floor?.Value is not double f) return null;                 // B7: missing = OFF = no fire
            if (alert.Thresholds.Warning is not double fixedWarn) return null;              // B2 fail closed
            var lessThan = alert.Operator == "less_than";                                   // the same test IsThresholdBreached makes
            if (lessThan ? fixedWarn >= f : fixedWarn <= f) return null;                    // B2: fixed already on the safe side
            if (lessThan ? !(value < f) : !(value > f)) return null;                         // B1: strict, like IsThresholdBreached
            if (AlertEvaluationService.IsThresholdBreached(value, fixedWarn, alert.Operator)) return null; // B2: a fixed fire
            if (row.SampleCount < AlertBaselineService.MinSeedSamples) return null;
            if (row.SpanHours < MinEvidenceSpanHours) return null;                          // B5 (default row: 0 -> fails)

            var why = new AdaptiveExplanation(row.P50, row.SpanHours / 24.0, f, fixedWarn, acrossAllServers);

            var (warnFence, _) = AlertBaselineService.SelectFences(row, alert.Operator);    // B3: the crit fence is never read
            if (warnFence is double fence)                                                   // null fence (zero IQR): no learned fire
            {
                var inForce = lessThan ? Math.Min(fence, f) : Math.Max(fence, f);           // B2: never Math.Clamp
                if (AlertEvaluationService.IsThresholdBreached(value, inForce, alert.Operator))
                    return FiringBasis.Learned(inForce, why);
            }

            if (AlertBaselineService.IsTrendCurrent(row, nowUtc)                             // B4: freshness + sample count
                && AlertBaselineService.TrendFitAccepted(row)                                // B4: R-squared gate kept
                && (lessThan ? row.TrendSlopePerHour < 0 : row.TrendSlopePerHour > 0))       // bad direction
            {
                var eta = (fixedWarn - value) / row.TrendSlopePerHour;                       // ONE expression, both operators
                if (eta > 0 && eta <= ForecastHorizonHours)
                    return FiringBasis.Trend(why with { SlopePerHour = row.TrendSlopePerHour, EtaHours = eta });
            }
            return null;
        }
    }

    /// <summary>One product-owned floor. Value null = learning OFF for this id (floor = fixed warning).</summary>
    internal sealed record AdaptiveFloor(string AlertId, double? Value, string Source);

    /// <summary>
    /// INV-B7: product-owned, never in the operator's alert-definitions.json. Built verbatim from
    /// evidence/alert-learning-floors-2026-09-27/floor-proposal.py FLOORS, except the four ids
    /// In the alert's own unit; for less_than alerts the value is a CEILING. Raising a floor quiets
    /// alerts, so a change here is a severity-lowering change. Census: AdaptiveFloorsCensusTests.
    /// </summary>
    internal static class AdaptiveFloors
    {
        internal static readonly IReadOnlyDictionary<string, AdaptiveFloor> Table = Build(
            ("cpu_sql_usage", 60, "ORCH"),
            ("cpu_os_usage", 70, "REVIEW (\"CPU 70%\"; applied to OS CPU by ORCH)"),
            ("long_running_query", 120, "ORCH"),
            ("query_recompilations", 5, "ORCH (review said a 10% ratio; this metric is a per-second rate)"),
            ("batch_requests", 1000, "ORCH"),
            ("page_splits", 50, "ORCH"),
            ("wait_time_anomaly", 20, "ORCH (signal-wait ratio; common guidance is concern above ~25%)"),
            ("buffer_cache_hit", null, "OFF (weak signal; the 2026-08-23 zero-IQR finding was on this alert)"),
            ("os_memory_usage", 85, "ruling 2026-09-28-1213 (Q4-1 a); percent"),
            ("sql_memory_usage", 80, "ruling 2026-09-28-1213 (Q4-1 a); percent"),
            ("database_space_full", 70, "ORCH (the growth forecast is the most useful trend alert in the set)"),
            ("log_space_full", 60, "ORCH"),
            ("disk_space_low", 10240, "ruling 2026-09-28-1213 (Q4-1 a); ceiling, MB: fires only below 10,240 MB free"),
            ("filegroup_space", 70, "ORCH"),
            ("disk_latency_read", 10, "ORCH (extends the review write figure)"),
            ("disk_latency_write", 10, "REVIEW"),
            ("io_stall_time", 10, "ruling 2026-09-28-1213 (Q4-1 a); ms"),
            ("tempdb_space_used", 50, "REVIEW"),
            ("tempdb_contention", 2, "ORCH"),
            ("tempdb_version_store", 512, "ORCH"),
            ("blocking_process", 30, "ORCH"),
            ("blocked_sessions_count", 3, "ORCH"),
            ("agent_job_long_running", null, "OFF (job_duration_unusual already covers relative job length)"),
            ("ag_sync_behind", 50, "ORCH"),
            ("ag_estimated_data_loss", 10, "ORCH"),
            ("ag_redo_queue", 50, "ORCH"),
            ("index_fragmentation", null, "OFF (fragmentation is never urgent)"),
            ("job_duration_unusual", null, "OFF (already a relative measure)"),
            ("processor_under_utilization", null, "OFF"));

        internal static AdaptiveFloor? For(string alertId) => Table.TryGetValue(alertId, out var f) ? f : null;

        private static IReadOnlyDictionary<string, AdaptiveFloor> Build(params (string Id, double? Value, string Source)[] rows)
        {
            var d = new Dictionary<string, AdaptiveFloor>(StringComparer.OrdinalIgnoreCase);
            foreach (var r in rows) d.Add(r.Id, new AdaptiveFloor(r.Id, r.Value, r.Source));   // Add throws on a duplicate id
            return d;
        }
    }
}
