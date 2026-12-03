/* In the name of God, the Merciful, the Compassionate */

using System;
using System.Collections.Generic;
using System.Linq;
using SQLTriage.Data.Models;

namespace SQLTriage.Data
{
    /// <summary>
    /// The ONE walk that answers "does any panel id repeat in this dashboard config?".
    ///
    /// <para>INVARIANT: panel ids are unique across the WHOLE config, compared OrdinalIgnoreCase, on
    /// two dashboards or within one, except the ruled exceptions in <see cref="RuledSharedIds"/>, which
    /// are read from there and nowhere else. Every id-keyed lookup keeps one copy per id:
    /// <see cref="DashboardConfigService"/>'s query, panel-type and retained-history caches (last copy
    /// wins), its default-database and requires-database lookups (first copy wins), and every result
    /// cache in CachingQueryExecutor, which is keyed by panel id and instance with no dashboard. So a
    /// repeated id makes one panel run another panel's query. Guarded by DashboardPanelIdUniquenessTests
    /// (the shipped file and <see cref="DefaultConfigGenerator.Generate"/>); called by
    /// DashboardConfigService.RebuildQueryCache to warn at load about an installed config that still
    /// repeats one, and by DashboardConfigMigrator.TryDropDisabledDuplicatePanels, one dashboard at a
    /// time, to remove a disabled copy of an enabled panel's id at startup (SMALL-D6 = B).</para>
    ///
    /// <para>It walks <see cref="DashboardDefinition.AllPanels"/> and nothing else, so a flat panel and a
    /// tab's panel are seen alike. A panel with an empty id is skipped, as RebuildQueryCache skips it.
    /// Never replace this with a regex over the JSON text or a hand-kept list of ids.</para>
    /// </summary>
    internal static class DashboardPanelIds
    {
        /// <summary>Where one copy of a repeated id sits: its dashboard, its tab (null for a flat
        /// panel), and its zero-based position in that dashboard's <see cref="DashboardDefinition.AllPanels"/>
        /// walk.</summary>
        internal sealed record PanelSite(string DashboardId, string? TabId, int Index);

        /// <summary>An id that occurs more than once. <see cref="Sites"/> is in config order, so the
        /// first site is the copy the default-database lookup keeps and the last is the copy the query
        /// cache keeps. <see cref="BodiesIdentical"/> is true when every copy gives the same answer to
        /// every id-keyed lookup: query text (current and legacy), panel type, retained history,
        /// effective default database and requires-database.</summary>
        internal sealed record RepeatedPanelId(string Id, IReadOnlyList<PanelSite> Sites, bool BodiesIdentical);

        /// <summary>A ruled exception: <see cref="Id"/> may appear exactly once on each of
        /// <see cref="DashboardIds"/> and nowhere else.</summary>
        internal sealed record RuledSharedId(string Id, IReadOnlyList<string> DashboardIds);

        /// <summary>
        /// The ids a ruling lets repeat, the ONE list both the census facts and the load warning
        /// (DashboardConfigService.RebuildQueryCache) honour, because both go through
        /// <see cref="FindRepeatedIds"/>. An exception is EXACT: one copy on each named dashboard and no
        /// other copy. A third copy, or a copy on another dashboard, is reported like any other repeat.
        ///
        /// <para>repo.perf_counters on instance and repository: decisions 2026-09-25 10:4x, XD-D4'
        /// (Adrian). The Instance Overview copy keeps the shared id, so it keeps running the Repository
        /// copy's query, one raw row per snapshot. Its own query adds up each report_time minute's
        /// snapshots: on NEW2022 it plotted Batch Requests/sec at a median 4.44 times and Transactions/sec
        /// at a median 6.77 times the largest raw sample in the same minute (lane
        /// crossdash-panel-id-collision, gate finding G1). The fix is board item
        /// NEW-sqlwatch-timeseries-aggregation; when it lands, rename the Instance copy and delete this
        /// entry. Pinned by DashboardPanelIdUniquenessTests.The_ruled_shared_id_resolves_as_it_did_before_the_lane
        /// and DashboardPanelIdUniquenessTests.The_ruled_shared_id_is_left_out_only_on_exactly_its_dashboards.</para>
        /// </summary>
        internal static readonly IReadOnlyList<RuledSharedId> RuledSharedIds = new[]
        {
            new RuledSharedId("repo.perf_counters", new[] { "instance", "repository" }),
        };

        /// <summary>Every panel id that occurs more than once in <paramref name="config"/>, compared
        /// OrdinalIgnoreCase (the comparer of DashboardConfigService's caches), whether the copies are on
        /// two dashboards or within one. A repeat that matches a <see cref="RuledSharedIds"/> entry exactly
        /// is left out. Empty when every id is unique. The <see cref="RepeatedPanelId.Id"/> reported is the
        /// first copy's spelling.</summary>
        internal static IReadOnlyList<RepeatedPanelId> FindRepeatedIds(DashboardConfigRoot config)
        {
            var copies = new Dictionary<string, List<(PanelSite Site, PanelDefinition Panel, DashboardDefinition Dashboard)>>(
                StringComparer.OrdinalIgnoreCase);
            var order = new List<string>();

            foreach (var dashboard in config?.Dashboards ?? new List<DashboardDefinition>())
            {
                if (dashboard is null) continue;
                var index = 0;
                foreach (var panel in dashboard.AllPanels())
                {
                    var position = index++;
                    if (panel is null || string.IsNullOrEmpty(panel.Id)) continue;
                    if (!copies.TryGetValue(panel.Id, out var list))
                    {
                        list = new List<(PanelSite, PanelDefinition, DashboardDefinition)>();
                        copies[panel.Id] = list;
                        order.Add(panel.Id);
                    }
                    list.Add((new PanelSite(dashboard.Id, TabOf(dashboard, panel), position), panel, dashboard));
                }
            }

            var repeated = new List<RepeatedPanelId>();
            foreach (var id in order)
            {
                var list = copies[id];
                if (list.Count < 2) continue;
                var first = Lookups(list[0].Panel, list[0].Dashboard);
                var identical = list.Skip(1).All(c => Lookups(c.Panel, c.Dashboard) == first);
                var repeat = new RepeatedPanelId(id, list.Select(c => c.Site).ToList(), identical);
                if (IsRuledShare(repeat)) continue;
                repeated.Add(repeat);
            }
            return repeated;
        }

        /// <summary>True when <paramref name="repeat"/> matches a <see cref="RuledSharedIds"/> entry
        /// exactly: the same id, and one copy on each of its dashboards and on no other.</summary>
        private static bool IsRuledShare(RepeatedPanelId repeat) =>
            RuledSharedIds.Any(rule =>
                string.Equals(rule.Id, repeat.Id, StringComparison.OrdinalIgnoreCase)
                && repeat.Sites.Count == rule.DashboardIds.Count
                && repeat.Sites.Select(s => s.DashboardId).OrderBy(d => d, StringComparer.Ordinal)
                    .SequenceEqual(rule.DashboardIds.OrderBy(d => d, StringComparer.Ordinal), StringComparer.Ordinal));

        /// <summary>The tab that holds <paramref name="panel"/>, by reference, or null for a flat panel.</summary>
        private static string? TabOf(DashboardDefinition dashboard, PanelDefinition panel)
        {
            if (dashboard.Tabs is null) return null;
            foreach (var tab in dashboard.Tabs)
                if (tab?.Panels is not null && tab.Panels.Any(p => ReferenceEquals(p, panel)))
                    return tab.Id;
            return null;
        }

        /// <summary>What each id-keyed lookup returns for this copy, as DashboardConfigService computes it.</summary>
        private static (string? Query, string? Legacy, string? Type, bool Retains, string Database, string? Requires)
            Lookups(PanelDefinition panel, DashboardDefinition dashboard) =>
            (panel.Query?.SqlServer,
             panel.Query?.SqlServerLegacy,
             panel.PanelType,
             panel.RetainHistory && string.Equals(panel.PanelType, "TimeSeries", StringComparison.OrdinalIgnoreCase),
             panel.GetEffectiveDefaultDatabase(dashboard.DefaultDatabase),
             panel.RequiresDatabase);
    }
}
