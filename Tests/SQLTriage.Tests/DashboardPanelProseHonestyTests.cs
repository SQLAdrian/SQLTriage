/* In the name of God, the Merciful, the Compassionate */

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Microsoft.SqlServer.TransactSql.ScriptDom;
using SQLTriage.Data;
using Xunit;

namespace SQLTriage.Tests
{
    /// <summary>
    /// The strings lane's cluster 3: six dashboard panels whose description told the operator one
    /// thing while their query did another. Nothing here was broken in the sense of throwing; every
    /// one of them rendered a confident answer to a question the operator had not asked.
    ///
    /// <para>WHAT WAS MEASURED, 2026-08-28, live on <c>.\NEW2022</c> (both instances running):</para>
    /// <list type="bullet">
    /// <item><c>queryperf.top_queries</c> called itself "Real-time" and "(Live)" over
    /// <c>sys.dm_exec_query_stats</c>, which is cumulative from the moment a plan entered cache. The
    /// dashboards lane had already corrected the sort key; the over-claim in the prose survived it.</item>
    /// <item><c>longqueries.querytext</c> promised execution plan XML it never selected, and stamped
    /// every row with <c>getdate()</c>. PROVED: the shipped projection over a row whose event_time
    /// is 2020-01-02 reported 2026-08-28 - a six-year error presented as the query's own timestamp,
    /// while <c>event_time</c> sat unread on the same view (confirmed in sys.columns). It also
    /// carried <c>defaultDatabase: "master"</c> while its view lives in SQLWATCH, so it did not
    /// render at all: <c>Msg 208, Invalid object name
    /// 'dbo.vw_sqlwatch_report_fact_xes_long_queries'</c>.</item>
    /// <item><c>waits.details</c> promised "percentage of total waits". PROVED by running the
    /// shipped query: it returns Time, Category, Wait Type, Wait Time (ms), Waiting Tasks,
    /// sql_instance. There is no percentage, and no division anywhere in it.</item>
    /// <item><c>queryperf.query_summary</c> shipped an internal bug report as its client-facing
    /// text: "BROKEN - StatCard mapper expects a Value column ... Disable until SQL or panel binding
    /// fixed." StatCard.razor renders description as a hover tooltip, and PanelEditorModal shows it
    /// verbatim in an editable textarea, so that note was addressed to us and delivered to them.</item>
    /// <item><c>live.sessions</c> described "Count of active user sessions from sys.dm_exec_sessions
    /// where is_user_process = 1" over a grid of <c>sys.sysprocesses</c> rows. PROVED: 10 of the 11
    /// rows it returned were sleeping, so "active" was false for 91% of what it showed; and its
    /// blank-name filters are genuinely exclusionary - <c>CAST('    ' AS NCHAR(128)) &lt;&gt; N''</c>
    /// evaluates to DROPPED under ANSI padding, discarding 13 of 47 sysprocesses rows on an idle
    /// box.</item>
    /// <item><c>sessions.top</c> promised "Top active sessions ... Shows session_id, login". PROVED
    /// by running it: fourteen columns come back and neither is among them, the oldest row's
    /// last_execution_time was 1900-01-01, and 1,495 cached plans were listed against 1 request
    /// actually executing. Deleted on 2026-09-24 (sweep2-wp2d, M1), with its two facts here: the
    /// sessions dashboard never rendered it.</item>
    /// </list>
    ///
    /// <para>THE FLOOR IS HONESTY, NOT NEW FEATURES. Five of the six are corrected by making the
    /// prose describe the measurement that is actually taken. Only <c>longqueries.querytext</c>
    /// changed behaviour, and only where the old behaviour was a fabricated reading: a render-clock
    /// timestamp presented as the row's own, and a database that made the panel unrenderable. This
    /// suite therefore pins the PROSE against the QUERY rather than pinning either alone - a
    /// description asserting a measurement the query does not take is the defect class, and it can
    /// come back from either side.</para>
    /// </summary>
    public class DashboardPanelProseHonestyTests
    {
        private static string RepoRoot() => RawPassedScan.RepoRoot().FullName;

        private static string ShippedJson() =>
            File.ReadAllText(Path.Combine(RepoRoot(), "Config", "dashboard-config.json"));

        /// <summary>
        /// Every panel in the shipped config, keyed dashboardId/panelId, walked exactly the way
        /// DashboardConfigMigrator walks it (flat panels plus every tab's panels).
        /// </summary>
        private static IReadOnlyDictionary<string, JsonObject> ShippedPanels()
        {
            var map = new Dictionary<string, JsonObject>(StringComparer.Ordinal);
            var root = JsonNode.Parse(ShippedJson())!.AsObject();

            foreach (var dashboardNode in root["dashboards"]!.AsArray())
            {
                var dashboard = dashboardNode!.AsObject();
                var dashboardId = dashboard["id"]?.GetValue<string>() ?? "";

                var panels = new List<JsonObject>();
                if (dashboard["panels"] is JsonArray flat)
                    panels.AddRange(flat.Select(p => p!.AsObject()));
                if (dashboard["tabs"] is JsonArray tabs)
                    foreach (var tab in tabs)
                        if (tab!.AsObject()["panels"] is JsonArray tabPanels)
                            panels.AddRange(tabPanels.Select(p => p!.AsObject()));

                foreach (var panel in panels)
                {
                    var id = panel["id"]?.GetValue<string>();
                    if (id is not null) map[dashboardId + "/" + id] = panel;
                }
            }

            return map;
        }

        private static JsonObject Panel(string key)
        {
            Assert.True(ShippedPanels().TryGetValue(key, out var panel),
                key + " is no longer in Config/dashboard-config.json. If it was deleted deliberately, "
                    + "delete its rows here in the same commit and say why.");
            return panel!;
        }

        private static string Description(string key) => Panel(key)["description"]?.GetValue<string>() ?? "";
        private static string Title(string key) => Panel(key)["title"]?.GetValue<string>() ?? "";
        private static string Sql(string key) => Panel(key)["query"]?["sqlServer"]?.GetValue<string>() ?? "";

        /// <summary>Cluster 3's keys, named for the six it began with. <c>sessions/sessions.top</c> left on
        /// 2026-09-24 with its panel (sweep2-wp2d, M1): the sessions dashboard never rendered it, because
        /// <c>Pages/Sessions.razor</c> owns <c>/sessions</c>.</summary>
        public static TheoryData<string> AllSix() => new()
        {
            "correlation/queryperf.top_queries",
            "correlation/queryperf.query_summary",
            "longqueries/longqueries.querytext",
            "livewaits/waits.details",
            "live/live.sessions",
        };

        /// <summary>
        /// Every panel in the shipped config with its POSITION, enumerated structurally from the JSON tree:
        /// each dashboard's flat panels plus every tab's panels, 218 after sweep2-wp2d (163 flat, 55 in
        /// tabs; 223 at 9437558, less the two dead session panels of M1 and the three duplicates below).
        /// Keyed by position, not by <c>dashboardId/panelId</c>: an id can repeat inside one dashboard, and
        /// the id-keyed <see cref="ShippedPanels"/> map keeps only the last of each. Until sweep2-wp2d the
        /// repository dashboard held repo.instance_count, repo.process_memory and repo.schedulers twice,
        /// so an id-keyed walk saw 220 of 223; <see cref="No_dashboard_holds_two_panels_with_the_same_id"/>
        /// now keeps that from coming back.
        /// </summary>
        private static readonly Lazy<IReadOnlyList<(string Location, JsonObject Panel)>> EveryPanel = new(() =>
        {
            var list = new List<(string, JsonObject)>();
            foreach (var dashboardNode in JsonNode.Parse(ShippedJson())!.AsObject()["dashboards"]!.AsArray())
            {
                var dashboard = dashboardNode!.AsObject();
                var id = dashboard["id"]?.GetValue<string>() ?? "?";
                if (dashboard["panels"] is JsonArray flat)
                    for (var i = 0; i < flat.Count; i++)
                        list.Add(($"{id}/{flat[i]!["id"]?.GetValue<string>()} (panels[{i}])", flat[i]!.AsObject()));
                if (dashboard["tabs"] is JsonArray tabs)
                    for (var t = 0; t < tabs.Count; t++)
                        if (tabs[t]!.AsObject()["panels"] is JsonArray tabPanels)
                            for (var i = 0; i < tabPanels.Count; i++)
                                list.Add(($"{id}/{tabPanels[i]!["id"]?.GetValue<string>()} (tabs[{t}].panels[{i}])", tabPanels[i]!.AsObject()));
            }
            return list;
        });

        /// <summary>The theory rows over <see cref="EveryPanel"/>. The haystack is asserted before any row
        /// runs, so a walk that found nothing fails instead of producing an empty, vacuous theory.</summary>
        public static TheoryData<string> AllPanels()
        {
            var locations = EveryPanel.Value.Select(p => p.Location).ToList();
            Assert.True(locations.Count >= 200, // above the 163 flat panels: a broken tab walk fails here
               
                "only " + locations.Count + " panel(s) enumerated from Config/dashboard-config.json (218 measured "
                + "after sweep2-wp2d). Check which file the walk read and whether the panels still sit under "
                + "dashboards[].panels and dashboards[].tabs[].panels.");
            Assert.True(locations.Distinct(StringComparer.Ordinal).Count() == locations.Count,
                "two panels share a position label, so a theory row would stand for more than one panel.");
            var data = new TheoryData<string>();
            foreach (var location in locations) data.Add(location);
            return data;
        }

        /// <summary>DMVs whose counters accumulate from the last reset or restart (or, for the
        /// exec_*_stats family, from the moment a plan entered cache). A reading of one of them is a
        /// running total, never a reading of now, unless the query takes a delta. <c>dm_exec_cached_plans</c>
        /// is listed for its usecounts, which accumulate from when each plan entered cache (sweep2-wp2d,
        /// NEW-wp1-plancache: <c>queryperf.plan_cache</c> called them real-time until that lane). The
        /// sqlServerLegacy query variants are not scanned.</summary>
        private static readonly string[] CumulativeDmvs =
        {
            "dm_os_wait_stats", "dm_os_latch_stats", "dm_os_spinlock_stats", "dm_io_virtual_file_stats",
            "dm_exec_query_stats", "dm_exec_procedure_stats", "dm_exec_trigger_stats", "dm_exec_function_stats",
            "dm_db_index_usage_stats", "dm_db_index_operational_stats", "dm_db_missing_index_group_stats",
            "dm_exec_cached_plans",
        };

        // ── 00. No dashboard holds the same panel id twice (sweep2-wp2d, NEW-wp1-dupids) ────────

        /// <summary>
        /// INVARIANT: no dashboard holds two panels with the same id, across its flat panels and all its
        /// tabs. Edit mode lists disabled panels (<c>DynamicDashboard.razor</c>), so a second copy shows its
        /// title twice. <c>DashSavePanel</c> used to find the panel to overwrite by id, so saving an edit to
        /// the second copy overwrote the first. Since lane small-followups-0924 it finds the panel by
        /// REFERENCE and the editor clones per panel object, so a second copy's save no longer overwrites
        /// the first (pinned by DashboardSavePanelIdentityTests). Read structurally from the JSON tree,
        /// never by pattern. Born from the repository dashboard's three disabled second copies, deleted in
        /// sweep2-wp2d. Ids shared ACROSS dashboards are asserted by
        /// DashboardPanelIdUniquenessTests.No_panel_id_repeats_across_the_shipped_config. An install that
        /// still carries a DISABLED copy of an enabled panel's id loses that copy at startup
        /// (DashboardConfigMigrator.TryDropDisabledDuplicatePanels, SMALL-D6 = B); two ENABLED copies are kept.
        /// </summary>
        [Fact]
        public void No_dashboard_holds_two_panels_with_the_same_id()
        {
            var dashboards = JsonNode.Parse(ShippedJson())!.AsObject()["dashboards"]!.AsArray();
            Assert.True(dashboards.Count > 0, "no dashboards enumerated, so this census would pass vacuously");

            var duplicates = new List<string>();
            foreach (var dashboardNode in dashboards)
            {
                var dashboard = dashboardNode!.AsObject();
                var ids = new List<string>();
                if (dashboard["panels"] is JsonArray flat)
                    ids.AddRange(flat.Select(p => p!["id"]?.GetValue<string>() ?? ""));
                if (dashboard["tabs"] is JsonArray tabs)
                    foreach (var tab in tabs)
                        if (tab!.AsObject()["panels"] is JsonArray tabPanels)
                            ids.AddRange(tabPanels.Select(p => p!["id"]?.GetValue<string>() ?? ""));

                duplicates.AddRange(ids.GroupBy(i => i, StringComparer.Ordinal)
                    .Where(g => g.Count() > 1)
                    .Select(g => (dashboard["id"]?.GetValue<string>() ?? "?") + "/" + g.Key + " x" + g.Count()));
            }

            Assert.True(duplicates.Count == 0,
                "a dashboard holds the same panel id more than once: " + string.Join(", ", duplicates)
                + ". Editing the later copy overwrites the earlier one. Delete the copy, or give it its own id.");
        }

        // ── 0. No panel calls a cumulative counter real-time (sweep 2, C23) ─────────────────

        /// <summary>
        /// INVARIANT: no panel describes a counter that is CUMULATIVE since the last reset or restart as
        /// real-time unless its query takes a delta, a snapshot or a time filter.
        ///
        /// <para>The SET is structural: <see cref="AllPanels"/> reads every panel out of the JSON tree, so a
        /// panel added anywhere is covered without anyone listing it. The PREDICATE is a ⚠ TRIPWIRE, a
        /// character test: the words "real-time" / "realtime" / "real time" / "(live)" in the title or
        /// description, and a name from <see cref="CumulativeDmvs"/> in the SQL text. It cannot see a
        /// synonym ("right now", "current"), a cumulative DMV reached through a view, or a query that
        /// really does take a delta (none does at 9437558; one that did would read red here and need its
        /// reason recorded beside the DMV list).</para>
        ///
        /// <para>Born from <c>correlation/queryperf.wait_stats</c>, captioned "Real-time wait statistics"
        /// over raw <c>sys.dm_os_wait_stats</c> while the six hand-picked keys of <see cref="AllSix"/> did
        /// not include it. <see cref="AllSix"/> is left as it is: it also feeds the em-dash check, which 16
        /// other panels (12 descriptions) would fail, measured after sweep2-wp2d's caption commit took the
        /// em dash out of <c>queryperf.plan_cache</c> (17 and 13 after C23's).</para>
        /// </summary>
        [Theory]
        [MemberData(nameof(AllPanels))]
        public void No_panel_calls_a_cumulative_counter_real_time(string location)
        {
            var panel = EveryPanel.Value.Single(p => p.Location == location).Panel;
            var prose = (panel["title"]?.GetValue<string>() ?? "") + " \n " + (panel["description"]?.GetValue<string>() ?? "");
            var sql = panel["query"]?["sqlServer"]?.GetValue<string>() ?? "";
            var claim = Regex.Match(prose, @"real[\s-]?time|\(live\)", RegexOptions.IgnoreCase);
            var cumulative = CumulativeDmvs.Where(d => sql.Contains(d, StringComparison.OrdinalIgnoreCase)).ToList();

            Assert.False(claim.Success && cumulative.Count > 0,
                location + " calls itself \"" + claim.Value + "\" over " + string.Join(", ", cumulative)
                + ", which count from the last reset or restart. Check whether the query takes a delta, a "
                + "snapshot or a time filter, and what its caption tells the operator the number is.");
        }

        // ── 1. queryperf.top_queries: a lifetime average is not a real-time reading ─────────

        [Fact]
        public void Top_queries_does_not_call_a_cumulative_dmv_reading_real_time()
        {
            const string key = "correlation/queryperf.top_queries";

            Assert.Contains("dm_exec_query_stats", Sql(key), StringComparison.OrdinalIgnoreCase);

            foreach (var claim in new[] { "real-time", "realtime", "(live)" })
            {
                Assert.DoesNotContain(claim, Description(key), StringComparison.OrdinalIgnoreCase);
                Assert.DoesNotContain(claim, Title(key), StringComparison.OrdinalIgnoreCase);
            }

            // The correction is not merely a deletion: the prose has to say what the number IS, or
            // the operator is left to assume the same wrong thing the removed word told them.
            Assert.Contains("cache", Description(key), StringComparison.OrdinalIgnoreCase);
        }

        // ── 2. longqueries.querytext: no fabricated timestamps, no unpromised plans ─────────

        [Fact]
        public void Query_text_panel_reports_the_time_the_query_ran_not_the_time_it_was_rendered()
        {
            const string key = "longqueries/longqueries.querytext";
            var sql = Sql(key);

            Assert.DoesNotContain("getdate()", sql, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("event_time", sql, StringComparison.OrdinalIgnoreCase);
        }

        [Fact]
        public void Query_text_panel_reaches_the_database_its_view_lives_in()
        {
            const string key = "longqueries/longqueries.querytext";

            // Its sibling on the same tab reads the same SQLWATCH view and has always been right.
            // Pinning against the sibling rather than against the literal "SQLWATCH" keeps the two
            // panels from drifting apart again if the deployment database is ever renamed.
            var sibling = Panel("longqueries/longqueries.querydetails")["defaultDatabase"]?.GetValue<string>();
            var mine = Panel(key)["defaultDatabase"]?.GetValue<string>();

            Assert.Equal(sibling, mine);
            Assert.Contains("vw_sqlwatch_report_fact_xes_long_queries", Sql(key), StringComparison.OrdinalIgnoreCase);
        }

        [Fact]
        public void Query_text_panel_does_not_promise_execution_plans_it_never_selects()
        {
            const string key = "longqueries/longqueries.querytext";
            var sql = Sql(key);
            var description = Description(key);

            var promisesPlans = description.Contains("execution plan", StringComparison.OrdinalIgnoreCase)
                                && !description.Contains("not shown", StringComparison.OrdinalIgnoreCase)
                                && !description.Contains("are not", StringComparison.OrdinalIgnoreCase);

            var deliversPlans = sql.Contains("query_plan", StringComparison.OrdinalIgnoreCase);

            Assert.False(promisesPlans && !deliversPlans,
                "longqueries.querytext promises execution plans and its query selects no plan column. "
                + "Either select one, or say plainly that plans are not shown here.");
        }

        // ── 3. waits.details: a percentage claim needs an actual percentage ────────────────

        [Fact]
        public void Wait_details_does_not_promise_a_percentage_it_never_computes()
        {
            const string key = "livewaits/waits.details";
            var sql = Sql(key);
            var description = Description(key);

            var computesAShare = sql.Contains('%') || sql.Contains('/') || sql.Contains("OVER (", StringComparison.OrdinalIgnoreCase);

            // "not each wait type's share of total wait time" is a DENIAL, not a promise, so the
            // word may appear as long as it is being ruled out.
            var promisesAShare =
                (description.Contains("percentage", StringComparison.OrdinalIgnoreCase)
                 || description.Contains("% of", StringComparison.OrdinalIgnoreCase))
                && !description.Contains("not ", StringComparison.OrdinalIgnoreCase);

            Assert.False(promisesAShare && !computesAShare,
                "waits.details promises a percentage of total waits and its query computes no share: "
                + "no percent sign, no division, no window function. Compute it, or stop offering it.");
        }

        // ── 4. queryperf.query_summary: no internal bug reports in client-facing text ──────

        [Theory]
        [MemberData(nameof(AllSix))]
        public void No_panel_ships_an_internal_bug_report_as_its_client_facing_description(string key)
        {
            var description = Description(key);

            // StatCard.razor renders description as a hover tooltip and PanelEditorModal shows it
            // verbatim in an editable textarea. Anything written here is written to the client.
            foreach (var leak in new[]
                     {
                         "BROKEN", "Disable until", "StatCard mapper", "panel binding",
                         "TODO", "FIXME", "HACK", "XXX", "workaround until", "needs fixing",
                     })
            {
                Assert.False(description.Contains(leak, StringComparison.OrdinalIgnoreCase),
                    key + " ships an engineering note to the client in its description: it contains \""
                        + leak + "\". Say what the operator sees and why, in their language.");
            }
        }

        [Fact]
        public void Query_summary_states_that_it_is_off_and_why_rather_than_how_to_fix_it()
        {
            const string key = "correlation/queryperf.query_summary";
            var panel = Panel(key);
            var description = Description(key);

            // The honest state is unchanged: still off. This fix corrects the wording, and must not
            // quietly switch a panel on under cover of a prose commit.
            Assert.False(panel["enabled"]!.GetValue<bool>(),
                "queryperf.query_summary was turned on by a prose fix. Its query still returns no "
                + "Value column, so the card would render empty. Enabling it is a separate decision "
                + "with its own evidence.");

            // "Value column" alone is NOT enough to pin this: the old bug-report text contained
            // that phrase too ("StatCard mapper expects a Value column"), so an assertion on it
            // passed against the very text this fix removed - found by mutation, 2026-08-28. What
            // separates the two is who the sentence is addressed to. The new text has to tell the
            // OPERATOR the panel's state; the old text told an ENGINEER what to go and repair.
            Assert.Contains("Value column", description, StringComparison.OrdinalIgnoreCase);
            Assert.True(
                description.Contains("Turned off", StringComparison.OrdinalIgnoreCase)
                || description.Contains("is off", StringComparison.OrdinalIgnoreCase),
                "queryperf.query_summary's description does not tell the operator the panel is off. "
                + "A tile that renders nothing has to say so, in its own words, not leave them to "
                + "infer it from an engineering note.");

            // The description's central claim has to stay true of the query it describes.
            Assert.DoesNotContain(" AS [Value]", Sql(key), StringComparison.OrdinalIgnoreCase);
        }

        // ── 5. live.sessions: describe the view you query and the rows you drop ───────────

        [Fact]
        public void Live_sessions_names_the_view_it_actually_queries()
        {
            const string key = "live/live.sessions";
            var sql = Sql(key);
            var description = Description(key);

            Assert.Contains("sysprocesses", sql, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("dm_exec_sessions", sql, StringComparison.OrdinalIgnoreCase);

            Assert.False(description.Contains("dm_exec_sessions", StringComparison.OrdinalIgnoreCase),
                "live.sessions still tells the operator it reads sys.dm_exec_sessions. It reads "
                + "sys.sysprocesses, which is a different set of rows under different filters.");

            Assert.False(description.Contains("is_user_process", StringComparison.OrdinalIgnoreCase),
                "live.sessions still cites the is_user_process predicate. Its query uses spid > 50, "
                + "which is folklore for the same idea and is not the same predicate.");
        }

        [Fact]
        public void Live_sessions_discloses_every_filter_that_silently_drops_rows()
        {
            const string key = "live/live.sessions";
            var sql = Sql(key);
            var description = Description(key);

            // Each exclusion in the query has to be visible in the prose, because each one makes the
            // list smaller than the operator's mental model of "the sessions on this server". The
            // blank-name pair is not theoretical: under ANSI padding a blank NCHAR compares equal to
            // N'', so those rows are dropped, and 13 of 47 were dropped on an idle instance.
            if (sql.Contains("spid > 50", StringComparison.OrdinalIgnoreCase))
                Assert.Contains("50", description, StringComparison.OrdinalIgnoreCase);

            if (sql.Contains("hostname <> ''", StringComparison.OrdinalIgnoreCase))
                Assert.Contains("host name", description, StringComparison.OrdinalIgnoreCase);

            if (sql.Contains("program_name <> ''", StringComparison.OrdinalIgnoreCase))
                Assert.Contains("program name", description, StringComparison.OrdinalIgnoreCase);

            if (sql.Contains("SQLMonitorUI", StringComparison.OrdinalIgnoreCase))
                Assert.Contains("SQLMonitorUI", description, StringComparison.OrdinalIgnoreCase);
        }

        [Fact]
        public void Live_sessions_does_not_call_a_mostly_sleeping_list_active_or_a_grid_a_count()
        {
            const string key = "live/live.sessions";

            Assert.Equal("DataGrid", Panel(key)["panelType"]?.GetValue<string>());

            Assert.False(Description(key).StartsWith("Count of", StringComparison.OrdinalIgnoreCase),
                "live.sessions is a DataGrid of session rows, not a count.");

            // 10 of the 11 rows it returned on an idle instance were sleeping. A panel titled
            // "Active Sessions" over that list is wrong most of the time it is looked at.
            Assert.DoesNotContain("Active Session", Title(key), StringComparison.OrdinalIgnoreCase);
        }

        // ── 7. Nothing in this cluster reintroduces a client-facing em dash ───────────────

        [Theory]
        [MemberData(nameof(AllSix))]
        public void Corrected_descriptions_carry_no_em_dash(string key)
        {
            // The repo's voice lint reads staged .cs and .razor only, so panel copy in
            // Config/dashboard-config.json has never been covered by it. These six descriptions
            // were rewritten by hand; this is the check that would otherwise not exist.
            Assert.DoesNotContain('—', Description(key));   // voice-lint:allow - the character IS the subject
            Assert.DoesNotContain('—', Title(key));         // voice-lint:allow - the character IS the subject
        }

        // ── 8. pm.plan_cache: the caption names only what the query returns (small-followups-0924, SMALL-D7 = B) ──
        //
        // It said "cache size, hit ratio, and plan reuse metrics" over a query that returned a SUM of per-row
        // AVERAGE plan sizes across every collection in the range, which grows with the range. The query now
        // returns each cache object type's total_size_mb from the latest collection in the range. Checked by
        // parsing and against the vendored table only: UNTESTED against a real PerformanceMonitor database,
        // none exists on the build box.

        [Fact]
        public void Plan_cache_caption_names_only_what_its_query_returns()
        {
            const string key = "pm/pm.plan_cache";
            var sql = Sql(key);
            var description = Description(key);

            // collect.plan_cache_stats has no hit ratio column, and the query returns no use count.
            Assert.DoesNotContain("hit ratio", description, StringComparison.OrdinalIgnoreCase);
            var returnsReuse = sql.Contains("use_count", StringComparison.OrdinalIgnoreCase)
                               || sql.Contains("single_use", StringComparison.OrdinalIgnoreCase)
                               || sql.Contains("multi_use", StringComparison.OrdinalIgnoreCase);
            Assert.False(description.Contains("reuse", StringComparison.OrdinalIgnoreCase) && !returnsReuse,
                "pm.plan_cache promises plan reuse and its query returns no use count.");

            // "size ... latest collection" promises two things the query must do.
            Assert.True(description.Contains("size", StringComparison.OrdinalIgnoreCase)
                        && description.Contains("latest collection", StringComparison.OrdinalIgnoreCase),
                "pm.plan_cache's caption no longer says what the panel shows. Re-pin it to the new wording.");
            Assert.True(sql.Contains("total_size_mb", StringComparison.OrdinalIgnoreCase)
                        && sql.Contains("MAX(", StringComparison.OrdinalIgnoreCase)
                        && sql.Contains("collection_time", StringComparison.OrdinalIgnoreCase),
                "pm.plan_cache's caption promises the latest collection's plan cache size, and its query does not read "
                + "total_size_mb from the collection with the MAX(collection_time) in the range.");

            // The value is megabytes, not a percentage.
            Assert.Equal(" MB", Panel(key)["barGaugeUnitSuffix"]?.GetValue<string>());
            Assert.DoesNotContain('—', description);   // voice-lint:allow - the character IS the subject
        }

        [Fact]
        public void Plan_cache_query_parses_and_reads_only_columns_the_vendored_table_has()
        {
            const string key = "pm/pm.plan_cache";
            var parser = new TSql160Parser(initialQuotedIdentifiers: true);

            var query = parser.Parse(new StringReader(Sql(key)), out var errors);
            Assert.True(errors.Count == 0,
                "pm.plan_cache's query does not parse: " + string.Join("; ", errors.Select(e => $"line {e.Line}: {e.Message}")));
            var used = new ColumnReferenceCollector();
            query.Accept(used);
            Assert.NotEmpty(used.Names);

            var schemaPath = Path.Combine(RepoRoot(), "Deploy", "PerformanceMonitor_db", "install", "02_create_tables.sql");
            var schema = parser.Parse(new StringReader(File.ReadAllText(schemaPath)), out var schemaErrors);
            var tables = new CreateTableCollector();
            schema.Accept(tables);
            var table = Assert.Single(tables.Found, t =>
                string.Equals(t.SchemaObjectName.SchemaIdentifier?.Value, "collect", StringComparison.OrdinalIgnoreCase)
                && string.Equals(t.SchemaObjectName.BaseIdentifier.Value, "plan_cache_stats", StringComparison.OrdinalIgnoreCase));
            var known = table.Definition.ColumnDefinitions
                .Select(c => c.ColumnIdentifier.Value)
                .ToHashSet(StringComparer.OrdinalIgnoreCase);

            var unknown = used.Names.Where(n => !known.Contains(n)).Distinct().ToList();
            Assert.True(unknown.Count == 0,
                "pm.plan_cache reads column(s) collect.plan_cache_stats does not have in the vendored schema: "
                + string.Join(", ", unknown) + ". Schema columns: " + string.Join(", ", known)
                + $". (Schema file parse errors: {schemaErrors.Count}.)");
        }

        private sealed class ColumnReferenceCollector : TSqlFragmentVisitor
        {
            public List<string> Names { get; } = new();

            public override void ExplicitVisit(ColumnReferenceExpression node)
            {
                if (node.MultiPartIdentifier is { Count: > 0 } name)
                    Names.Add(name.Identifiers[name.Count - 1].Value);
                base.ExplicitVisit(node);
            }
        }

        private sealed class CreateTableCollector : TSqlFragmentVisitor
        {
            public List<CreateTableStatement> Found { get; } = new();

            public override void ExplicitVisit(CreateTableStatement node)
            {
                Found.Add(node);
                base.ExplicitVisit(node);
            }
        }
    }
}
