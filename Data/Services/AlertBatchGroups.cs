/* In the name of God, the Merciful, the Compassionate */

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using SQLTriage.Data.Models;

namespace SQLTriage.Data.Services
{
    /// <summary>
    /// THE SHARED-DMV GROUPS (lane bundle-alert-round-trips, member B, brief B-1 as amended by critic C1): standard alerts
    /// that read the same DMV family. Members of one group that are due on the same server in the same cycle run as ONE
    /// batched round trip (<see cref="AlertQueryBudget.ExecuteBatchAsync"/>) instead of one each.
    ///
    /// <para><b>Declared in code, by alert id</b> (brief B-1): not a regex over query text (a string match measures the
    /// pattern, not the code) and not a JSON field (a user's copy of the definitions would not carry it). A group keys on
    /// "due on this tick", not on a fixed period, so a frequency change that keeps the members together keeps them batched
    /// and one that splits them merely runs them alone.</para>
    ///
    /// <para><b>Guard:</b> <c>AlertBatchGroupsCensusTests</c> parses the shipped <c>Config/alert-definitions.json</c> and
    /// refuses a mapped id that is missing, is not a standard alert, has no peer at its frequency, contains a
    /// <c>WAITFOR</c> (critic C1: three serial 5 s waits exhaust the batch's whole 15 s budget; the io group was dropped for
    /// exactly that, PROVED to time out on both local instances), or contains the batch's marker column name.</para>
    /// </summary>
    internal static class AlertBatchGroups
    {
        /// <summary>Group key -> member alert ids (brief F7 after critic C1; ids per critic C13).</summary>
        internal static readonly IReadOnlyDictionary<string, IReadOnlyList<string>> Groups =
            new Dictionary<string, IReadOnlyList<string>>(StringComparer.Ordinal)
            {
                ["hadr-60"] = new[] { "ag_failover", "ag_replica_unhealthy", "ag_estimated_data_loss" },
                ["hadr-900"] = new[] { "ag_sync_behind", "ag_redo_queue", "ag_query_slowdown_primary" },
                ["default-trace-growth"] = new[] { "data_file_autogrow", "log_file_autogrow", "tempdb_autogrow" },
                ["tempdb-space"] = new[] { "tempdb_space_used", "tempdb_version_store" },
                ["perf-counters"] = new[] { "query_recompilations", "page_splits", "buffer_cache_hit" },
                ["server-services"] = new[] { "fulltext_stopped", "dtc_stopped", "browser_stopped" },
            };

        /// <summary>Alert id -> its group key.</summary>
        internal static readonly IReadOnlyDictionary<string, string> GroupOf =
            Groups.SelectMany(g => g.Value.Select(id => (id, g.Key)))
                  .ToDictionary(p => p.id, p => p.Key, StringComparer.OrdinalIgnoreCase);
    }

    /// <summary>
    /// ONE CYCLE'S BATCHES (brief B-2, critic C5). Built once per evaluation cycle from the standard alerts due on it; holds,
    /// per group with at least two due members, those members, and per (group, connection, server) ONE lazily started batch
    /// task. The first member of a group to reach its query step starts the batch, INSIDE its own orchestrator work item and
    /// on the connection it rents; every other member awaits the same task BEFORE it rents anything, so no peer holds a pool
    /// slot while it waits and no peer ever starts a second batch for the same group, server and cycle. A member whose group
    /// has no other due member on this server runs alone, exactly as before the lane. Discarded at the end of the cycle.
    /// </summary>
    internal sealed class AlertBatchCycle
    {
        private readonly Dictionary<string, IReadOnlyList<AlertDefinition>> _dueByGroup;
        private readonly ConcurrentDictionary<string, Lazy<Task<AlertBatchAnswer>>> _batches = new(StringComparer.OrdinalIgnoreCase);

        private AlertBatchCycle(Dictionary<string, IReadOnlyList<AlertDefinition>> dueByGroup) => _dueByGroup = dueByGroup;

        /// <summary>The cycle's batches, or null when no group has two due members.</summary>
        internal static AlertBatchCycle? For(IEnumerable<AlertDefinition> dueStandard)
        {
            var byGroup = new Dictionary<string, List<AlertDefinition>>(StringComparer.Ordinal);
            foreach (var a in dueStandard)
            {
                if (a?.Id == null || !AlertBatchGroups.GroupOf.TryGetValue(a.Id, out var g)) continue;
                if (!byGroup.TryGetValue(g, out var list)) byGroup[g] = list = new List<AlertDefinition>();
                if (!list.Any(x => string.Equals(x.Id, a.Id, StringComparison.OrdinalIgnoreCase))) list.Add(a);
            }
            var due = byGroup.Where(kv => kv.Value.Count >= 2)
                             .ToDictionary(kv => kv.Key, kv => (IReadOnlyList<AlertDefinition>)kv.Value, StringComparer.Ordinal);
            return due.Count == 0 ? null : new AlertBatchCycle(due);
        }

        /// <summary>The groups that met on this cycle and their due members (diagnostics and tests).</summary>
        internal IReadOnlyDictionary<string, IReadOnlyList<AlertDefinition>> DueByGroup => _dueByGroup;

        /// <summary>
        /// The batch <paramref name="alertId"/> belongs to on <paramref name="serverKey"/> this cycle, started by THIS call
        /// when it is the first (through <paramref name="start"/>, handed the members), or null when the alert runs alone:
        /// not grouped, or fewer than two of its group's due members are <paramref name="eligible"/> on this server (the
        /// Azure skip), or it is not one of them.
        /// </summary>
        internal Task<AlertBatchAnswer>? BatchFor(string alertId, string serverKey,
            Func<AlertDefinition, bool> eligible, Func<IReadOnlyList<AlertDefinition>, Task<AlertBatchAnswer>> start)
        {
            if (!AlertBatchGroups.GroupOf.TryGetValue(alertId, out var group)) return null;
            if (!_dueByGroup.TryGetValue(group, out var due)) return null;
            var members = due.Where(eligible).ToList();
            if (members.Count < 2 || !members.Any(m => string.Equals(m.Id, alertId, StringComparison.OrdinalIgnoreCase))) return null;
            var lazy = _batches.GetOrAdd(group + "|" + serverKey,
                _ => new Lazy<Task<AlertBatchAnswer>>(() => start(members), LazyThreadSafetyMode.ExecutionAndPublication));
            return lazy.Value;
        }
    }
}
