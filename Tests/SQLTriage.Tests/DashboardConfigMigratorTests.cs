// In the name of God, the Merciful, the Compassionate

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Logging.Abstractions;
using SQLTriage.Data;
using Xunit;

namespace SQLTriage.Tests
{
    /// <summary>
    /// DashboardConfigMigrator carries a panel this product shipped broken and has since corrected to
    /// an EXISTING install that still holds the stock body, and never touches a panel an operator has
    /// edited. These tests exercise the pure re-base with inline fixtures, then the same mechanism
    /// against the real embedded shipped + superseded catalogues so a drift in either fails loudly.
    /// </summary>
    public class DashboardConfigMigratorTests
    {
        // p1 is the panel the "lane" corrected; p2 is a second panel the lane never touched.
        private const string Shipped =
            "{\"dashboards\":[{\"id\":\"d1\",\"panels\":[" +
            "{\"id\":\"p1\",\"title\":\"Corrected\",\"enabled\":true,\"defaultDatabase\":\"SQLWATCH\",\"query\":{\"sqlServer\":\"SELECT 1 /*fixed*/\"}}," +
            "{\"id\":\"p2\",\"title\":\"Untouched\",\"query\":{\"sqlServer\":\"SELECT 2\"}}" +
            "]}]}";

        private const string Superseded =
            "{\"supersededPanels\":[" +
            "{\"dashboardId\":\"d1\",\"panelId\":\"p1\",\"panel\":" +
            "{\"id\":\"p1\",\"title\":\"Broken\",\"defaultDatabase\":\"master\",\"query\":{\"sqlServer\":\"SELECT 1 /*broken*/\"}}}" +
            "]}";

        private static JsonObject PanelById(string configJson, string panelId)
        {
            var root = JsonNode.Parse(configJson)!.AsObject();
            return root["dashboards"]!.AsArray()
                .SelectMany(d => d!["panels"]!.AsArray())
                .Select(p => p!.AsObject())
                .Single(p => (string)p["id"]! == panelId);
        }

        [Fact]
        public void Rebases_a_stock_panel_and_preserves_the_operator_enabled_toggle()
        {
            // Operator disabled p1 but did not otherwise edit it; p2 they left alone.
            var installed =
                "{\"dashboards\":[{\"id\":\"d1\",\"panels\":[" +
                "{\"id\":\"p1\",\"title\":\"Broken\",\"enabled\":false,\"defaultDatabase\":\"master\",\"query\":{\"sqlServer\":\"SELECT 1 /*broken*/\"}}," +
                "{\"id\":\"p2\",\"title\":\"Untouched\",\"query\":{\"sqlServer\":\"SELECT 2\"}}" +
                "]}]}";

            var ok = DashboardConfigMigrator.TryRepairSupersededPanels(
                installed, Shipped, Superseded, out var merged, out var repaired);

            Assert.True(ok);
            Assert.Equal(new[] { "d1␟p1" }, repaired);
            Assert.NotNull(merged);

            var p1 = PanelById(merged!, "p1");
            Assert.Equal("Corrected", (string)p1["title"]!);                 // shipped body delivered
            Assert.Equal("SQLWATCH", (string)p1["defaultDatabase"]!);        // shipped body delivered
            Assert.Equal("SELECT 1 /*fixed*/", (string)p1["query"]!["sqlServer"]!);
            Assert.False((bool)p1["enabled"]!);                              // operator toggle preserved
        }

        [Fact]
        public void Leaves_an_operator_edited_panel_exactly_as_it_is()
        {
            // Operator edited p1's SQL, so it matches no shipped-and-retired body.
            var installed =
                "{\"dashboards\":[{\"id\":\"d1\",\"panels\":[" +
                "{\"id\":\"p1\",\"title\":\"Broken\",\"defaultDatabase\":\"master\",\"query\":{\"sqlServer\":\"SELECT 1 /*operator tuned*/\"}}" +
                "]}]}";

            var ok = DashboardConfigMigrator.TryRepairSupersededPanels(
                installed, Shipped, Superseded, out var merged, out var repaired);

            Assert.False(ok);
            Assert.Null(merged);
            Assert.Empty(repaired);
        }

        [Fact]
        public void Is_idempotent_once_a_panel_has_been_rebased()
        {
            var installed =
                "{\"dashboards\":[{\"id\":\"d1\",\"panels\":[" +
                "{\"id\":\"p1\",\"title\":\"Broken\",\"query\":{\"sqlServer\":\"SELECT 1 /*broken*/\"},\"defaultDatabase\":\"master\"}" +
                "]}]}";

            Assert.True(DashboardConfigMigrator.TryRepairSupersededPanels(
                installed, Shipped, Superseded, out var merged, out _));

            // The rebased panel now matches the current shipped body, which is not in the superseded set.
            Assert.False(DashboardConfigMigrator.TryRepairSupersededPanels(
                merged!, Shipped, Superseded, out var second, out var repaired2));
            Assert.Null(second);
            Assert.Empty(repaired2);
        }

        /// <summary>
        /// A superseded entry whose panel the shipped file has DELETED is skipped: the installed panel is
        /// left exactly as it is, and every other registered panel still re-bases. The migrator never adds
        /// or removes a panel, so an install keeps a deleted one forever. Pinned because sweep2-wp2d (M1)
        /// deleted sessions.bubble and sessions.top and removed sessions.top's entry on the strength of this
        /// behaviour (the "shipped no longer defines it" continue in TryRepairSupersededPanels).
        /// </summary>
        [Fact]
        public void Skips_a_superseded_entry_whose_shipped_panel_no_longer_exists()
        {
            // p3 was registered as superseded, then deleted from the shipped file. p1 is a live correction.
            const string superseded =
                "{\"supersededPanels\":[" +
                "{\"dashboardId\":\"d1\",\"panelId\":\"p1\",\"panel\":" +
                "{\"id\":\"p1\",\"title\":\"Broken\",\"defaultDatabase\":\"master\",\"query\":{\"sqlServer\":\"SELECT 1 /*broken*/\"}}}," +
                "{\"dashboardId\":\"d1\",\"panelId\":\"p3\",\"panel\":" +
                "{\"id\":\"p3\",\"title\":\"Deleted\",\"query\":{\"sqlServer\":\"SELECT 3\"}}}" +
                "]}";
            const string orphan =
                "{\"id\":\"p3\",\"title\":\"Deleted\",\"enabled\":true,\"query\":{\"sqlServer\":\"SELECT 3\"}}";
            const string stockP1 =
                "{\"id\":\"p1\",\"title\":\"Broken\",\"defaultDatabase\":\"master\",\"query\":{\"sqlServer\":\"SELECT 1 /*broken*/\"}}";

            // Control: the orphan DOES match its entry. With p3 still shipped, it re-bases, so the skip
            // below is the absent shipped panel and not a body that simply fails to match.
            var shippedWithP3 = Shipped.Replace("]}]}",
                ",{\"id\":\"p3\",\"title\":\"Still shipped\",\"query\":{\"sqlServer\":\"SELECT 3\"}}]}]}");
            Assert.True(DashboardConfigMigrator.TryRepairSupersededPanels(
                "{\"dashboards\":[{\"id\":\"d1\",\"panels\":[" + orphan + "]}]}", shippedWithP3, superseded,
                out _, out var control));
            Assert.Equal(new[] { "d1␟p3" }, control);

            // Alone, the orphan repairs nothing and the file is not rewritten.
            Assert.False(DashboardConfigMigrator.TryRepairSupersededPanels(
                "{\"dashboards\":[{\"id\":\"d1\",\"panels\":[" + orphan + "]}]}", Shipped, superseded,
                out var none, out var noneRepaired));
            Assert.Null(none);
            Assert.Empty(noneRepaired);

            // Beside a live correction, the correction lands and the orphan stays exactly as it was.
            Assert.True(DashboardConfigMigrator.TryRepairSupersededPanels(
                "{\"dashboards\":[{\"id\":\"d1\",\"panels\":[" + stockP1 + "," + orphan + "]}]}", Shipped, superseded,
                out var merged, out var repaired));
            Assert.Equal(new[] { "d1␟p1" }, repaired);
            Assert.Equal("Corrected", (string)PanelById(merged!, "p1")["title"]!);

            var p3 = PanelById(merged!, "p3");
            Assert.Equal("Deleted", (string)p3["title"]!);
            Assert.Equal("SELECT 3", (string)p3["query"]!["sqlServer"]!);
            Assert.True((bool)p3["enabled"]!);
        }

        [Fact]
        public void Fails_closed_on_an_unparseable_installed_config()
        {
            var ok = DashboardConfigMigrator.TryRepairSupersededPanels(
                "{ this is not json", Shipped, Superseded, out var merged, out var repaired);

            Assert.False(ok);
            Assert.Null(merged);
            Assert.Empty(repaired);
        }

        /// <summary>
        /// A CRLF install (every real Windows install) must be handed back single CRLF line endings, not
        /// doubled CRs (\r\r\n). The serializer emits Environment.NewLine (CRLF on Windows), so the merge
        /// must collapse before it re-applies the installed file's endings. Regression pin for the
        /// line-ending-doubling defect the adversarial gate caught.
        /// </summary>
        [Fact]
        public void Preserves_single_crlf_line_endings_on_a_crlf_install()
        {
            var installed =
                "{\r\n  \"dashboards\": [\r\n    {\r\n      \"id\": \"d1\",\r\n      \"panels\": [\r\n" +
                "        { \"id\": \"p1\", \"title\": \"Broken\", \"defaultDatabase\": \"master\", \"query\": { \"sqlServer\": \"SELECT 1 /*broken*/\" } }\r\n" +
                "      ]\r\n    }\r\n  ]\r\n}\r\n";

            var ok = DashboardConfigMigrator.TryRepairSupersededPanels(
                installed, Shipped, Superseded, out var merged, out _);

            Assert.True(ok);
            Assert.NotNull(merged);
            Assert.DoesNotContain("\r\r\n", merged);                     // no doubled CR
            Assert.Contains("\r\n", merged);                             // CRLF is preserved
            Assert.Equal(merged!.Replace("\r\n", "\n"),                  // every LF is paired with exactly one CR
                merged.Replace("\r", ""));
        }

        /// <summary>
        /// An LF install gets bare LF back, never a stray CR. The migrator promises to match the file's
        /// existing line endings in either direction.
        /// </summary>
        [Fact]
        public void Preserves_bare_lf_line_endings_on_an_lf_install()
        {
            var installed =
                "{\n  \"dashboards\": [\n    {\n      \"id\": \"d1\",\n      \"panels\": [\n" +
                "        { \"id\": \"p1\", \"title\": \"Broken\", \"defaultDatabase\": \"master\", \"query\": { \"sqlServer\": \"SELECT 1 /*broken*/\" } }\n" +
                "      ]\n    }\n  ]\n}\n";

            var ok = DashboardConfigMigrator.TryRepairSupersededPanels(
                installed, Shipped, Superseded, out var merged, out _);

            Assert.True(ok);
            Assert.NotNull(merged);
            Assert.DoesNotContain("\r", merged);                         // no CR introduced on an LF file
        }

        // ── Against the real embedded catalogues ──────────────────────────────────────────

        [Fact]
        public void The_shipped_and_superseded_catalogues_are_embedded()
        {
            Assert.NotNull(DashboardConfigMigrator.ReadShippedDefaults());
            Assert.NotNull(DashboardConfigMigrator.ReadSupersededBodies());
        }

        /// <summary>
        /// THE CHOKEPOINT. Config/dashboard-config.json is what every config lint in this suite reads
        /// (DashboardCounterArithmeticTests, NavVisibilityConfigShapeTests, DashboardPresenceGateTests,
        /// WaitVerdictPanelTests). The copy compiled into SQLTriage.dll is what
        /// <c>DashboardConfigMigrator</c> re-bases installed panels from and what
        /// <c>DashboardFactoryReset</c> restores a dashboard to. Two artifacts, one set of assertions,
        /// and until this test nothing measured that they were the same thing.
        ///
        /// <para>WHY IT REPLACES A PAIR OF LINT LISTS. Until decisions 2026-08-26 18:23 ruling 3, drift
        /// between two config files was guarded by running ~21 hand-paired assertion rows against both.
        /// That is a scan: it covers what somebody remembered to duplicate, and the file it covered was
        /// read by nothing. This is one assertion over the whole document, so a panel, a query, a
        /// threshold, a title or a whole dashboard cannot differ between the linted file and the shipped
        /// artifact without failing here.</para>
        ///
        /// <para>It also makes a STALE BUILD detectable. Editing Config/dashboard-config.json without
        /// rebuilding SQLTriage would leave the lints reading a new file and the migrator and reset
        /// serving an old one. That divergence now fails a test instead of shipping.</para>
        /// </summary>
        [Fact]
        public void The_embedded_catalogue_is_byte_identical_to_the_shipped_config_file()
        {
            var onDisk = System.IO.File.ReadAllText(System.IO.Path.Combine(
                RawPassedScan.RepoRoot().FullName, "Config", "dashboard-config.json"));
            var embedded = DashboardConfigMigrator.ReadShippedDefaults();

            Assert.NotNull(embedded);
            Assert.Equal(onDisk, embedded);
        }

        /// <summary>
        /// Config/dashboard-config.default.json is deleted (ruling 3). A test that only checks today's
        /// behaviour cannot catch somebody restoring the file, so this greps for it by name across the
        /// places that would bring it back: the repo tree, the project file, and the public allow-list.
        /// It was Content-Removed from every build and read by nothing, it drifted to a different
        /// dashboard and panel id set, and ~21 assertion rows were spent keeping a dead file tidy.
        /// </summary>
        [Fact]
        public void The_dead_default_seed_does_not_come_back()
        {
            var root = RawPassedScan.RepoRoot().FullName;

            Assert.False(
                System.IO.File.Exists(System.IO.Path.Combine(root, "Config", "dashboard-config.default.json")),
                "Config/dashboard-config.default.json was deleted by decisions 2026-08-26 18:23 ruling 3. "
                + "Nothing reads it; a copy on disk is drift waiting to be mistaken for what ships.");

            foreach (var relative in new[] { "SQLTriage.csproj", System.IO.Path.Combine(".handoff", ".publicallow") })
            {
                var path = System.IO.Path.Combine(root, relative);
                if (!System.IO.File.Exists(path)) continue;
                Assert.DoesNotContain("dashboard-config.default.json", System.IO.File.ReadAllText(path),
                    System.StringComparison.OrdinalIgnoreCase);
            }
        }

        /// <summary>
        /// Every superseded body, replayed as an installed panel, re-bases to a current shipped body —
        /// proving each superseded id still has a delivery target and the whole lane's corrections are
        /// reachable. A distinct-key count pins the reviewed set so an accidental addition or loss
        /// fails here.
        /// </summary>
        [Fact]
        public void Every_superseded_panel_rebases_to_a_current_shipped_body()
        {
            var superseded = JsonNode.Parse(DashboardConfigMigrator.ReadSupersededBodies()!)!.AsObject();
            var entries = superseded["supersededPanels"]!.AsArray();

            // Build an installed config from ONE superseded body per (dashboardId, panelId).
            var byDashboard = new Dictionary<string, Dictionary<string, JsonObject>>();
            foreach (var e in entries)
            {
                var did = (string)e!["dashboardId"]!;
                var pid = (string)e["panelId"]!;
                var panel = e["panel"]!.AsObject().DeepClone().AsObject();
                if (!byDashboard.TryGetValue(did, out var panels))
                    byDashboard[did] = panels = new Dictionary<string, JsonObject>();
                panels.TryAdd(pid, panel);
            }

            var dashboards = new JsonArray();
            foreach (var (did, panels) in byDashboard)
            {
                var panelArray = new JsonArray();
                foreach (var p in panels.Values) panelArray.Add(p);
                dashboards.Add(new JsonObject { ["id"] = did, ["panels"] = panelArray });
            }
            var installed = new JsonObject { ["dashboards"] = dashboards }.ToJsonString();

            var distinctKeys = byDashboard.Sum(kv => kv.Value.Count);

            var ok = DashboardConfigMigrator.TryRepairSupersededPanels(
                installed, DashboardConfigMigrator.ReadShippedDefaults()!,
                DashboardConfigMigrator.ReadSupersededBodies()!, out var merged, out var repaired);

            Assert.True(ok);
            // The reviewed set of corrected panels. 37 -> 39 on 2026-08-28 (strings lane cluster 1):
            // livetempdb.used_mb and livetempdb.version_store_mb joined it, both reading the
            // database-scoped sys.dm_db_file_space_usage unqualified against master and so returning
            // NULL on every install. pmemory.buffer_pool gained a THIRD superseded body in the same
            // commit but was already a distinct key, so the count moves by two and not by three.
            //
            // 39 -> 43 on 2026-08-28 (strings lane cluster 3), the six panels whose description
            // asserted a measurement their query did not take: queryperf.query_summary (shipped an
            // internal bug report as its client-facing tooltip), longqueries.querytext (promised
            // execution plan XML it never selected and stamped every row with getdate()),
            // live.sessions (described sys.dm_exec_sessions while querying sys.sysprocesses under
            // three undisclosed filters) and sessions.top (promised session_id and login that no
            // branch of its plan-cache aggregate can return). Four, not six: queryperf.top_queries
            // and waits.details were already distinct keys from this lane's own 2026-08-26 pass, and
            // each merely gained a second superseded body covering the 84beb1c generation - the same
            // shape pmemory.buffer_pool needed above, and the reason this count moves by fewer than
            // the number of panels a lane corrects.
            //
            // 43 -> 46 on 2026-09-24 (sweep2-wp2d, the caption set): queryperf.wait_stats (C23; its
            // shipped caption was fixed by 6ab1957 with no entry here, so the fix had reached fresh
            // installs only), queryperf.plan_cache (called cumulative use counts real-time) and
            // pmemory.memory_stats (C24; named sys.dm_os_sys_memory while its query reads
            // collect.memory_stats). Five entries, three new keys: the two correlation panels each
            // carry the 60e18cb body and the older 8f3b30f body. This test replays ONE body per key,
            // so the 8f3b30f generation is exercised in DashboardConfigMigratorCluster4Tests.
            //
            // 46 -> 45 on 2026-09-24 (sweep2-wp2d, M1): sessions.top left the shipped file with its
            // sibling sessions.bubble, because Pages/Sessions.razor owns /sessions and the sessions
            // dashboard never rendered either. Its superseded entry left in the same commit. The
            // migrator skips an entry whose shipped panel is gone
            // (Skips_a_superseded_entry_whose_shipped_panel_no_longer_exists), so keeping it would
            // have left this test with 46 keys and 45 re-bases.
            //
            // 45 -> 49 on 2026-09-25 (crossdash-panel-id-collision, stage 2): instance/repo.file_stats,
            // instance/repo.perf_counters, instance/repo.checks and longqueries/repo.long_queries. Each shared its
            // id with a Repository dashboard panel, so it ran that panel's query; the shipped file renamed it and
            // each entry carries shippedPanelId, so the re-base gives the installed panel its new id. Sixteen
            // entries (every body each shipped with, four each), four new keys. The second pass below is still a
            // no-op: after the re-base the old id is gone from that dashboard.
            //
            // 49 -> 59 on 2026-09-25 (crossdash-panel-id-collision, stage 3, XD-D2 = a): the nine Repository
            // panels that read SQLWATCH tables (repo.instance_count, repo.process_memory, repo.schedulers,
            // repo.checks, repo.cpu, repo.perf_counters, repo.wait_stats, repo.file_stats, repo.long_queries)
            // and instance/instance.ks2 now name SQLWATCH as their defaultDatabase instead of master. Forty
            // entries, ten new keys, no rename.
            //
            // 59 -> 58 on 2026-09-25 (crossdash-panel-id-collision, fix round 1, XD-D4' re-ruled by Adrian,
            // it shares with the Repository copy (DashboardPanelIds.RuledSharedIds), because its own query adds
            // up each minute's samples and read several times too high; its four entries left in the same
            // commit. So stage 2 added twelve entries and three keys, not sixteen and four.
            //
            // 58 -> 59 on 2026-09-25 (small-followups-0924, stage E, SMALL-D7 = B): pm/pm.plan_cache, whose
            // caption promised hit ratio and plan reuse over a query that summed average plan sizes across the
            // range. Four entries, every body it shipped with from c3e91cd, one new key, no rename.
            //
            // 59 -> 114 on 2026-09-26 (3301-signatures-fix): every OTHER non-current body any commit shipped for a
            // panel that still ships, found by ShippedConfigBodyHistoryCensusTests.Generate_the_history_file_from_git
            // over all 41 commits that touched Config/dashboard-config.json. Each earlier lane registered only the
            // bodies it replaced, so an install upgraded from build 3301 kept livequerystats.plan_cache_hit and
            // queryperf.batch_requests on their old queries. Ninety entries (one per match key) over 74 keys, 55 of
            // them new. ShippedConfigBodyHistoryCensusTests now holds the set; this pin holds its size.
            //
            // 114 -> 122 on 2026-09-27 (live-pain-now, stage C): twelve panels corrected, one entry each for the 40c2026
            // body (read from git) plus the lane's own two unreleased live.deadlocks bodies, the first fix (327d4bb)
            // and the second (1ae86b9); live.deadlocks, live.blocking, queryperf.wait_stats and dbh.security_overview
            // were already keys, so eight are new. DashboardConfigMigratorCluster5Tests holds the twelve 40c2026 bodies.
            // Still 122 on 2026-09-28 (fix round 1): the lane's unreleased live.blocking body (327d4bb) is one more
            // entry under a key that already exists, and this test re-bases it with the rest. Still 122 on 2026-09-28
            // (fix round 2): the second unreleased live.blocking body (fcbe4ac) is one more entry under the same key.
            // Still 122 on 2026-09-28 (stage D): corr.waits, queryperf.wait_stats and bp.wait_stats each add their
            // unreleased 327d4bb body (the one 63c7970 carried) under a key that already exists.
            // 122 -> 123 on 2026-10-12 (app-querystore-exclude-tooling): seven querystore panels changed (the tooling
            // exclusion on six, markers on qs.forced_plans_list). Only qs.forced_plans_list is registered (one new key);
            // the six filtered panels' prior bodies are REVIEWED exemptions in the body history, held back from existing
            // installs because the two panels that show what the filter leaves out can never be added to one.
            // 123 -> 124 on 2026-10-12 (live-wait-stats stage A): nineteen panels re-listed to the canonical idle list;
            // eighteen were already keys and livewaits.verdict (its allow-list lost EXECSYNC) is the one new key.
            // 124 -> 126 on 2026-10-26 (bundle-alert-windows): agent-jobs/jobs.failed_24h, jobs.succeeded_24h and
            // jobs.failed_detail now window on a run's END time; one entry each for the body they shipped up to f74a83de
            // (all earlier bodies of each key share that match key). jobs.failed_detail was already a key; two are new.
            // 126 -> 127 on 2026-10-27 (bundle-xe-ring-buffer-panels fix round 2): live.cpu, corr.cpu_pct and
            // pevents.memory_broker no longer sort sys.dm_os_ring_buffers (RingBufferPanelNoSortCensusTests); one entry each
            // for the body they shipped before it. corr.cpu_pct and pevents.memory_broker were already keys; live.cpu is new.
            // 127 -> 146 on 2026-10-29 (bundle-new2022-panel-cost): seven bodies tuned or fixed (instance.schedulers,
            // instance.memory_clerks, repository/repo.checks, instance.file_stats_throughput, jobs.overview,
            // qs.regressed_queries, bp.memory_config) and eighteen PerformanceMonitor panels now name PerformanceMonitor
            // as their own defaultDatabase (PerformanceMonitorPanelDatabaseCensusTests); one entry each for the body
            // they shipped before it. jobs.overview, pmemory.memory_stats, pm.plan_cache, pquery.expensive_queries,
            // qs.regressed_queries and repository/repo.checks were already keys; nineteen are new.
            // 146 -> 154 on 2026-10-29 (bundle-new2022-panel-cost, phase A2): twelve SQLWATCH header-join twins take the
            // same header bound (instance.cpu, instance.activity, instance.memory, instance.sessions,
            // instance.file_io_throughput, instance.lock_requests, instance.page_life, instance.tempdb, repository/repo.cpu,
            // repository/repo.perf_counters, repository/repo.wait_stats, repository/repo.file_stats), one entry each for the
            // body they shipped before it; and the four A1 bound bodies (instance.schedulers, instance.memory_clerks,
            // repository/repo.checks, instance.file_stats_throughput) gain an entry each for the A1 body, which the A2 form
            // (HAVING COUNT_BIG(*) > 0 in each bound) replaced. The four repository twins and the four A1 panels were already
            // keys; eight are new.
            // 154 -> 156 on 2026-10-30 (same lane, A2b, orchestrator ruling): instance.requests and
            // instance.checks_history take the same bound (rows equal on NEW2022 and OLD2017, OLD2017 reads and ms
            // lower); one entry each for the body they shipped before it; both are new keys.
            // 156 -> 155 on 2026-10-30 (same lane, fix round 2, orchestrator ruling): instance.file_io_throughput is back
            // on its base body and its entry is gone. The four instance/repo.file_stats entries (crossdash rename) already
            // re-base onto that panel, and a second key on the same target broke the real-startup-path substitution in
            // DashboardConfigMigratorSavedShapeTests.A_saved_config_is_rebased_through_the_real_startup_path.
            // Still 155 on 2026-10-30 (same lane, fix round 3): the seventeen panels with the header bound end in
            // OPTION (OPTIMIZE FOR UNKNOWN), so the plan no longer moves with the report_time statistics, and the three
            // that read sqlwatch_logger_perf_file_stats seek its primary key on both key columns (FORCESEEK). One entry
            // each for the HAVING-bound body they carried before; all seventeen were already keys. Then (orchestrator
            // ruling R3-a) instance.tempdb went back to its base body: its base-body entry is gone (that is the current
            // match key again) and its fix-round-3 body has one instead, so it stays one key.
            // 155 -> 158 on 2026-11-18 (dashboard-per-database-panels): nine panels that read other databases by name now
            // walk them one at a time inside TRY (PerDatabasePanelIsolationCensusTests); one entry each for the body they
            // shipped up to fd6785f0. qs.forced_plans_list, qs.regressed_queries, dbh.iqp_configs, security.orphaned_users,
            // security.clr_enabled_modules and security.public_role_permissions were already keys; qs.state_alert,
            // qs.forced_plans and qs.db_status are new.
            // 158 -> 159 on 2026-11-23 (per-database-panels-partial-read-says-so): nine panels now report the databases
            // they could not read; one entry each for the body they shipped up to a3a3a6f4. Eight were already keys
            // (dbh.vlf_detail among them); livedbhealth/dbh.high_vlf_count is new.
            // 159 -> 161 on 2026-12-01 (antigravity-waves-1-7-land, stage A1 group fb, classes K3, K4 and K9): five panels
            // changed body, one entry each for the body they shipped before it: instance/instance.disk_space,
            // live/live.cpu, live/live.blocking, livedbhealth/dbh.file_growth_7d and correlation/corr.io_latency.
            // live.cpu, live.blocking and corr.io_latency were already keys; instance/instance.disk_space and
            // livedbhealth/dbh.file_growth_7d are new.
            Assert.Equal(161, distinctKeys);
            Assert.Equal(distinctKeys, repaired.Count);     // every one found a shipped target and re-based
            Assert.NotNull(merged);

            // A second pass is a no-op: the rebased bodies are the current shipped ones.
            Assert.False(DashboardConfigMigrator.TryRepairSupersededPanels(
                merged!, DashboardConfigMigrator.ReadShippedDefaults()!,
                DashboardConfigMigrator.ReadSupersededBodies()!, out _, out _));
        }

        // ── A re-base that renames (lane crossdash-panel-id-collision) ───────────────────────

        private static readonly (string Dashboard, string OldId, string NewId)[] Renamed =
        {
            ("instance", "repo.file_stats", "instance.file_io_throughput"),
            ("instance", "repo.checks", "instance.health_checks"),
            ("longqueries", "repo.long_queries", "longqueries.trend"),
        };

        private static JsonArray CatalogueEntries() =>
            JsonNode.Parse(DashboardConfigMigrator.ReadSupersededBodies()!)!.AsObject()["supersededPanels"]!.AsArray();

        private static JsonObject ShippedPanelById(string dashboardId, string panelId)
        {
            var dashboard = JsonNode.Parse(DashboardConfigMigrator.ReadShippedDefaults()!)!.AsObject()["dashboards"]!.AsArray()
                .Select(d => d!.AsObject())
                .Single(d => (string)d["id"]! == dashboardId);
            return DashboardConfigMigrator.EnumerateDashboardPanels(dashboard)
                .Single(p => (string)p["id"]! == panelId)
                .DeepClone().AsObject();
        }

        /// <summary>
        /// An install holding the Instance Overview's last shipped "File IO Throughput MB/s" panel under
        /// its old id receives the renamed shipped panel: new id, shipped body, the operator's enabled
        /// toggle kept. The Repository dashboard's panel under the SAME old id is untouched: the match is
        /// by dashboard and id. A second pass is a no-op, because the old id is gone from that dashboard.
        /// </summary>
        [Fact]
        public void A_renamed_panel_is_rekeyed_and_the_other_dashboards_copy_is_untouched()
        {
            // The last catalogue body under the key: the one every build from 60e18cb to the rename shipped.
            var old = CatalogueEntries()
                .Where(e => (string)e!["dashboardId"]! == "instance" && (string)e["panelId"]! == "repo.file_stats")
                .Select(e => e!["panel"]!.DeepClone().AsObject())
                .Last();
            old["enabled"] = false;
            var repositoryCopy = ShippedPanelById("repository", "repo.file_stats");
            var repositoryBefore = DashboardConfigMigrator.CanonicalNode(repositoryCopy);
            var installed = new JsonObject
            {
                ["dashboards"] = new JsonArray(
                    new JsonObject { ["id"] = "instance", ["panels"] = new JsonArray(old) },
                    new JsonObject { ["id"] = "repository", ["panels"] = new JsonArray(repositoryCopy) })
            }.ToJsonString();

            var ok = DashboardConfigMigrator.TryRepairSupersededPanels(
                installed, DashboardConfigMigrator.ReadShippedDefaults()!, DashboardConfigMigrator.ReadSupersededBodies()!,
                out var merged, out var repaired);

            Assert.True(ok);
            Assert.Equal(new[] { "instance␟repo.file_stats" }, repaired);
            var root = JsonNode.Parse(merged!)!.AsObject();
            var instancePanel = root["dashboards"]![0]!["panels"]![0]!.AsObject();
            Assert.Equal("instance.file_io_throughput", (string)instancePanel["id"]!);
            Assert.Equal(
                DashboardConfigMigrator.CanonicalPanel(ShippedPanelById("instance", "instance.file_io_throughput")),
                DashboardConfigMigrator.CanonicalPanel(instancePanel));
            Assert.False((bool)instancePanel["enabled"]!);                                   // operator toggle kept
            Assert.Equal(repositoryBefore,
                DashboardConfigMigrator.CanonicalNode(root["dashboards"]![1]!["panels"]![0]));  // same old id, other dashboard: untouched

            Assert.False(DashboardConfigMigrator.TryRepairSupersededPanels(
                merged!, DashboardConfigMigrator.ReadShippedDefaults()!, DashboardConfigMigrator.ReadSupersededBodies()!,
                out var second, out var repaired2));
            Assert.Null(second);
            Assert.Empty(repaired2);
        }

        /// <summary>
        /// The migrator keeps ONE shipped target per dashboard and panel id, so every entry under a key
        /// must name the same <c>shippedPanelId</c> (or none), and each named target must be a panel the
        /// shipped file defines on that dashboard. Also pins the three renames and their body counts: every
        /// body each old id shipped with from c3e91cd to the rename, recounted with
        /// <see cref="DashboardConfigMigrator.CanonicalPanel"/>. And the ruled shared id
        /// (DashboardPanelIds.RuledSharedIds, XD-D4') has no entry on Instance Overview, so the migrator
        /// never renames or re-bases that copy.
        /// </summary>
        [Fact]
        public void Every_entry_under_one_key_names_the_same_shipped_panel_id()
        {
            var shipped = JsonNode.Parse(DashboardConfigMigrator.ReadShippedDefaults()!)!.AsObject()["dashboards"]!.AsArray()
                .Select(d => d!.AsObject())
                .SelectMany(d => DashboardConfigMigrator.EnumerateDashboardPanels(d).Select(p => (string)d["id"]! + "␟" + (string)p["id"]!))
                .ToHashSet();

            var failures = new List<string>();
            foreach (var group in CatalogueEntries().GroupBy(e => (string)e!["dashboardId"]! + "␟" + (string)e["panelId"]!))
            {
                var targets = group.Select(e => (string?)e!["shippedPanelId"]).Distinct().ToList();
                if (targets.Count != 1)
                    failures.Add($"{group.Key}: entries name {targets.Count} targets [{string.Join(", ", targets.Select(t => t ?? "(none)"))}]");
                else if (targets[0] is not null && !shipped.Contains(group.Key.Split('␟')[0] + "␟" + targets[0]))
                    failures.Add($"{group.Key}: shippedPanelId {targets[0]} is not a shipped panel on that dashboard");
            }
            Assert.True(failures.Count == 0, string.Join("\n", failures));

            foreach (var (dashboard, oldId, newId) in Renamed)
            {
                var entries = CatalogueEntries()
                    .Where(e => (string)e!["dashboardId"]! == dashboard && (string)e["panelId"]! == oldId)
                    .ToList();
                Assert.All(entries, e => Assert.Equal(newId, (string?)e!["shippedPanelId"]));
                var distinct = entries.Select(e => DashboardConfigMigrator.CanonicalPanel(e!["panel"]!.AsObject())).Distinct().Count();
                Assert.True(distinct == 4, $"{dashboard}/{oldId}: {distinct} distinct bodies, expected the 4 it shipped with (c3e91cd, a0c9566, 95a7b57, 60e18cb)");
                Assert.Equal(4, entries.Count);
            }

            Assert.DoesNotContain(CatalogueEntries(),
                e => (string)e!["dashboardId"]! == "instance" && (string)e["panelId"]! == "repo.perf_counters");
        }

        // ── Gate finding G2: the bodies installs carry today are the ones registered ─────────

        /// <summary>Every panel this lane renames or re-databases, as dashboard, id at the lane's base
        /// 939ba47, and the shipped id it re-bases onto.</summary>
        private static readonly (string Dashboard, string OldId, string TargetId)[] ChangedAtLaneBase =
        {
            ("instance", "repo.checks", "instance.health_checks"),
            ("instance", "repo.file_stats", "instance.file_io_throughput"),
            ("instance", "instance.ks2", "instance.ks2"),
            ("longqueries", "repo.long_queries", "longqueries.trend"),
            ("repository", "repo.instance_count", "repo.instance_count"),
            ("repository", "repo.process_memory", "repo.process_memory"),
            ("repository", "repo.schedulers", "repo.schedulers"),
            ("repository", "repo.checks", "repo.checks"),
            ("repository", "repo.cpu", "repo.cpu"),
            ("repository", "repo.perf_counters", "repo.perf_counters"),
            ("repository", "repo.wait_stats", "repo.wait_stats"),
            ("repository", "repo.file_stats", "repo.file_stats"),
            ("repository", "repo.long_queries", "repo.long_queries"),
        };

        /// <summary>
        /// The fixture prelane-crossdash-panels-939ba47.json holds, read out of git at the lane's base,
        /// the body of every panel this lane renames or re-databases: what an install that never edited
        /// them carries today. Run as an installed config through the real migrator and the EMBEDDED
        /// catalogues, every one of them is re-based onto its shipped target, under the target's id.
        /// Nothing else pins that the catalogue holds the LATEST body of each key: without this, a
        /// wrong or missing latest body passed every test and most installs would silently miss the
        /// change (gate finding G2, its mutation g3).
        /// </summary>
        [Fact]
        public void Every_lane_base_body_this_lane_changes_rebases_onto_its_shipped_target()
        {
            var installed = File.ReadAllText(Path.Combine(RawPassedScan.RepoRoot().FullName,
                "Tests", "SQLTriage.Tests", "Fixtures", "prelane-crossdash-panels-939ba47.json"));
            var expected = ChangedAtLaneBase.Select(c => c.Dashboard + "␟" + c.OldId).OrderBy(k => k, System.StringComparer.Ordinal).ToList();

            var held = JsonNode.Parse(installed)!["dashboards"]!.AsArray().Select(d => d!.AsObject())
                .SelectMany(d => DashboardConfigMigrator.EnumerateDashboardPanels(d).Select(p => (string)d["id"]! + "␟" + (string)p["id"]!))
                .OrderBy(k => k, System.StringComparer.Ordinal).ToList();
            Assert.Equal(expected, held);   // a fixture that lost a body cannot shrink this to nothing

            Assert.True(DashboardConfigMigrator.TryRepairSupersededPanels(
                installed, DashboardConfigMigrator.ReadShippedDefaults()!, DashboardConfigMigrator.ReadSupersededBodies()!,
                out var merged, out var repaired));
            Assert.Equal(expected, repaired.OrderBy(k => k, System.StringComparer.Ordinal));

            var after = JsonNode.Parse(merged!)!["dashboards"]!.AsArray().Select(d => d!.AsObject()).ToList();
            var failures = new List<string>();
            foreach (var (dashboard, oldId, targetId) in ChangedAtLaneBase)
            {
                var panels = DashboardConfigMigrator.EnumerateDashboardPanels(after.Single(d => (string)d["id"]! == dashboard)).ToList();
                var target = panels.SingleOrDefault(p => (string)p["id"]! == targetId);
                if (target is null) { failures.Add($"{dashboard}/{oldId}: no panel with id {targetId} after the re-base"); continue; }
                if (DashboardConfigMigrator.CanonicalPanel(target) != DashboardConfigMigrator.CanonicalPanel(ShippedPanelById(dashboard, targetId)))
                    failures.Add($"{dashboard}/{oldId}: re-based to something other than the shipped {targetId}");
                if (oldId != targetId && panels.Any(p => (string)p["id"]! == oldId))
                    failures.Add($"{dashboard}/{oldId}: the old id is still on the dashboard");
            }
            Assert.True(failures.Count == 0, string.Join("\n", failures));
        }

        /// <summary>
        /// Lane dashboards-sqlwatch-absent-db (critic C5): the shipped JSON reaches fresh installs only, and an
        /// upgraded install keeps its own copy of livewaits' two SQLWATCH panels, with no requiresDatabase, so the
        /// dashboard would still run them on an instance without SQLWATCH. Their pre-fix bodies (the fixture, read
        /// out of git at 204460c7) must re-base, through the EMBEDDED catalogues, onto the tagged shipped bodies,
        /// and an operator's enabled toggle survives. (The guard under QueryExecutor protects such an install even
        /// before this re-base; that is proved live, not here.)
        /// </summary>
        [Fact]
        public void The_pre_lane_livewaits_SQLWATCH_panels_rebase_onto_the_tagged_bodies()
        {
            var node = JsonNode.Parse(File.ReadAllText(Path.Combine(RawPassedScan.RepoRoot().FullName,
                "Tests", "SQLTriage.Tests", "Fixtures", "prelane-livewaits-sqlwatch-panels-204460c7.json")))!.AsObject();
            node.Remove("_comment");
            var dashboard = node["dashboards"]!.AsArray()[0]!.AsObject();
            var held = DashboardConfigMigrator.EnumerateDashboardPanels(dashboard).ToList();
            Assert.Equal(2, held.Count);   // the fixture's own shape: a fixture that lost a body cannot pass
            Assert.All(held, p => Assert.False(p.ContainsKey("requiresDatabase")));
            held.Single(p => (string)p["id"]! == "waits.details")["enabled"] = false;   // the operator disabled one

            Assert.True(DashboardConfigMigrator.TryRepairSupersededPanels(
                node.ToJsonString(), DashboardConfigMigrator.ReadShippedDefaults()!, DashboardConfigMigrator.ReadSupersededBodies()!,
                out var merged, out var repaired));
            Assert.Equal(new[] { "livewaits␟waits.details", "livewaits␟waits.timeseries_category" },
                repaired.OrderBy(k => k, System.StringComparer.Ordinal));

            var after = DashboardConfigMigrator.EnumerateDashboardPanels(
                JsonNode.Parse(merged!)!["dashboards"]!.AsArray()[0]!.AsObject()).ToList();
            foreach (var id in new[] { "waits.timeseries_category", "waits.details" })
            {
                var panel = after.Single(p => (string)p["id"]! == id);
                Assert.Equal("SQLWATCH", (string)panel["requiresDatabase"]!);
                Assert.Equal(DashboardConfigMigrator.CanonicalPanel(ShippedPanelById("livewaits", id)),
                    DashboardConfigMigrator.CanonicalPanel(panel));
            }
            Assert.False((bool)after.Single(p => (string)p["id"]! == "waits.details")["enabled"]!);
            Assert.True((bool)after.Single(p => (string)p["id"]! == "waits.timeseries_category")["enabled"]!);
        }

        // ── SMALL-D6 = B (lane small-followups-0924): a DISABLED copy of an ENABLED panel's id on the same
        // dashboard is removed at startup. Found by DashboardPanelIds.FindRepeatedIds, one dashboard at a time.

        private static string[] PanelTitles(string configJson, string dashboardId)
        {
            var root = JsonNode.Parse(configJson)!.AsObject();
            var dashboard = root["dashboards"]!.AsArray().Single(d => (string)d!["id"]! == dashboardId)!.AsObject();
            return DashboardConfigMigrator.EnumerateDashboardPanels(dashboard).Select(p => (string)p["title"]!).ToArray();
        }

        [Fact]
        public void A_disabled_copy_of_an_enabled_panels_id_is_removed()
        {
            // d1: "a" enabled in the flat list, a disabled "A" (ids compare OrdinalIgnoreCase) in a tab, and an
            // unrelated "b". d2: its own disabled "a", a cross-dashboard id that this step must not touch.
            var installed =
                "{\"dashboards\":[" +
                "{\"id\":\"d1\",\"panels\":[" +
                "{\"id\":\"a\",\"title\":\"a on\",\"query\":{\"sqlServer\":\"SELECT 1\"}}," +
                "{\"id\":\"b\",\"title\":\"b\",\"query\":{\"sqlServer\":\"SELECT 2\"}}]," +
                "\"tabs\":[{\"id\":\"t1\",\"panels\":[" +
                "{\"id\":\"A\",\"title\":\"a off\",\"enabled\":false,\"query\":{\"sqlServer\":\"SELECT 3\"}}]}]}," +
                "{\"id\":\"d2\",\"panels\":[" +
                "{\"id\":\"a\",\"title\":\"d2 a off\",\"enabled\":false,\"query\":{\"sqlServer\":\"SELECT 4\"}}]}" +
                "]}";

            var ok = DashboardConfigMigrator.TryDropDisabledDuplicatePanels(installed, out var merged, out var dropped);

            Assert.True(ok);
            Assert.Equal(new[] { "d1/A" }, dropped);
            Assert.Equal(new[] { "a on", "b" }, PanelTitles(merged!, "d1"));
            Assert.Equal(new[] { "d2 a off" }, PanelTitles(merged!, "d2"));

            // Once removed there is nothing left to remove.
            Assert.False(DashboardConfigMigrator.TryDropDisabledDuplicatePanels(merged!, out var again, out _));
            Assert.Null(again);
        }

        [Fact]
        public void Two_enabled_copies_of_one_id_are_both_kept()
        {
            var bothEnabled =
                "{\"dashboards\":[{\"id\":\"d1\",\"panels\":[" +
                "{\"id\":\"a\",\"title\":\"one\",\"query\":{\"sqlServer\":\"SELECT 1\"}}," +
                "{\"id\":\"a\",\"title\":\"two\",\"enabled\":true,\"query\":{\"sqlServer\":\"SELECT 2\"}}]}]}";
            Assert.False(DashboardConfigMigrator.TryDropDisabledDuplicatePanels(bothEnabled, out var merged, out var dropped));
            Assert.Null(merged);
            Assert.Empty(dropped);

            // Copies that are ALL disabled are kept too: there is no enabled copy for them to shadow.
            var bothDisabled =
                "{\"dashboards\":[{\"id\":\"d1\",\"panels\":[" +
                "{\"id\":\"a\",\"title\":\"one\",\"enabled\":false,\"query\":{\"sqlServer\":\"SELECT 1\"}}," +
                "{\"id\":\"a\",\"title\":\"two\",\"enabled\":false,\"query\":{\"sqlServer\":\"SELECT 2\"}}]}]}";
            Assert.False(DashboardConfigMigrator.TryDropDisabledDuplicatePanels(bothDisabled, out _, out _));
        }

        [Fact]
        public void A_disabled_panel_with_a_unique_id_is_kept()
        {
            var installed =
                "{\"dashboards\":[{\"id\":\"d1\",\"panels\":[" +
                "{\"id\":\"a\",\"title\":\"a\",\"query\":{\"sqlServer\":\"SELECT 1\"}}," +
                "{\"id\":\"b\",\"title\":\"b off\",\"enabled\":false,\"query\":{\"sqlServer\":\"SELECT 2\"}}]}]}";
            Assert.False(DashboardConfigMigrator.TryDropDisabledDuplicatePanels(installed, out var merged, out var dropped));
            Assert.Null(merged);
            Assert.Empty(dropped);
        }

        [Fact]
        public void The_startup_migration_removes_a_disabled_copy_from_the_installed_file()
        {
            // The IO half DashboardConfigService's constructor calls before Load: the step is wired, not just written.
            var dir = Path.Combine(Path.GetTempPath(), "dash-d6-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(dir);
            try
            {
                var path = Path.Combine(dir, "dashboard-config.json");
                File.WriteAllText(path,
                    "{\r\n\"dashboards\":[{\"id\":\"repository\",\"panels\":[" +
                    "{\"id\":\"repo.dup\",\"title\":\"on\",\"query\":{\"sqlServer\":\"SELECT 1\"}}," +
                    "{\"id\":\"repo.dup\",\"title\":\"off\",\"enabled\":false,\"query\":{\"sqlServer\":\"SELECT 1\"}}]}]\r\n}");

                var rebased = DashboardConfigMigrator.RepairSupersededPanels(path, NullLogger.Instance);

                Assert.Empty(rebased);   // nothing re-based: the return value lists re-bases only
                var after = File.ReadAllText(path);
                Assert.Equal(new[] { "on" }, PanelTitles(after, "repository"));

                // A second start is a no-op: the file is not rewritten.
                DashboardConfigMigrator.RepairSupersededPanels(path, NullLogger.Instance);
                Assert.Equal(after, File.ReadAllText(path));
            }
            finally
            {
                try { Directory.Delete(dir, recursive: true); } catch { /* test cleanup */ }
            }
        }

        // ── SMALL-D7 = B (lane small-followups-0924): pm/pm.plan_cache re-bases from every body it shipped with ──

        [Fact]
        public void Every_old_plan_cache_body_rebases_to_the_latest_size_query_and_an_edited_copy_does_not()
        {
            var shipped = DashboardConfigMigrator.ReadShippedDefaults();
            var superseded = DashboardConfigMigrator.ReadSupersededBodies();
            Assert.NotNull(shipped);
            Assert.NotNull(superseded);

            var bodies = JsonNode.Parse(superseded!)!["supersededPanels"]!.AsArray()
                .Select(e => e!.AsObject())
                .Where(e => (string?)e["dashboardId"] == "pm" && (string?)e["panelId"] == "pm.plan_cache")
                .Select(e => e["panel"]!.AsObject())
                .ToList();
            // Every body it shipped with from c3e91cd to the lane's base, read out of git: four, each over the old size
            // query. 4 -> 5 on 2026-10-29 (bundle-new2022-panel-cost): the size-query body this lane's base shipped, with
            // defaultDatabase master, registered when the panel began naming PerformanceMonitor itself
            // (PerformanceMonitorPanelDatabaseCensusTests). It re-bases like the four.
            Assert.Equal(5, bodies.Count);
            Assert.Equal(4, bodies.Count(b => ((string)b["query"]!["sqlServer"]!).Contains("avg_size_kb", StringComparison.Ordinal)));
            var laneBase = Assert.Single(bodies, b => !((string)b["query"]!["sqlServer"]!).Contains("avg_size_kb", StringComparison.Ordinal));
            Assert.Contains("total_size_mb", (string)laneBase["query"]!["sqlServer"]!, StringComparison.Ordinal);
            Assert.Equal("master", (string?)laneBase["defaultDatabase"]);

            foreach (var body in bodies)
            {
                var installedPanel = (JsonObject)body.DeepClone();
                installedPanel["enabled"] = false;   // the operator's toggle survives a re-base
                var installed = new JsonObject
                {
                    ["dashboards"] = new JsonArray(new JsonObject { ["id"] = "pm", ["panels"] = new JsonArray(installedPanel) }),
                }.ToJsonString();

                Assert.True(DashboardConfigMigrator.TryRepairSupersededPanels(installed, shipped!, superseded!, out var merged, out var repaired));
                Assert.Equal(new[] { "pm\u241Fpm.plan_cache" }, repaired);
                var panel = PanelById(merged!, "pm.plan_cache");
                Assert.Contains("total_size_mb", (string)panel["query"]!["sqlServer"]!, StringComparison.Ordinal);
                Assert.DoesNotContain("avg_size_kb", (string)panel["query"]!["sqlServer"]!, StringComparison.Ordinal);
                Assert.Equal("Plan cache size in MB per cache object type, from the latest collection in the selected range.",
                    (string)panel["description"]!);
                Assert.Equal(" MB", (string)panel["barGaugeUnitSuffix"]!);
                Assert.False((bool)panel["enabled"]!);
            }

            // An operator who edited the panel keeps their version.
            var edited = (JsonObject)bodies[0].DeepClone();
            edited["title"] = "Plan Cache (mine)";
            var editedInstall = new JsonObject
            {
                ["dashboards"] = new JsonArray(new JsonObject { ["id"] = "pm", ["panels"] = new JsonArray(edited) }),
            }.ToJsonString();
            Assert.False(DashboardConfigMigrator.TryRepairSupersededPanels(editedInstall, shipped!, superseded!, out var untouched, out _));
            Assert.Null(untouched);
        }
    }
}
