/* In the name of God, the Merciful, the Compassionate */

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using SQLTriage.Data;
using SQLTriage.Data.Models;
using Xunit;
using Xunit.Abstractions;
// SQLTriage.Data has its own LogLevel (LocalLogService); the alias says which one is meant (CS0104 otherwise).
using MsLogLevel = Microsoft.Extensions.Logging.LogLevel;

namespace SQLTriage.Tests
{
    /// <summary>
    /// INVARIANT (lane crossdash-panel-id-collision): every dashboard panel resolves its OWN definition,
    /// so panel ids are unique across the whole config, and across every config the product can build
    /// (the shipped file AND DefaultConfigGenerator.Generate()), compared OrdinalIgnoreCase.
    ///
    /// <para>Why the ids and not the lookups: DashboardConfigService keeps ONE copy per id. Its query,
    /// panel-type and retained-history caches keep the LAST copy in config order; its default-database
    /// and requires-database lookups keep the FIRST. Every result cache in CachingQueryExecutor is keyed
    /// by panel id and instance with no dashboard. So two panels sharing an id run one query, connect to
    /// the other's database, and share cached rows. Until this lane the shipped file had four such ids
    /// (repo.file_stats, repo.perf_counters, repo.checks on instance and repository; repo.long_queries on
    /// longqueries and repository).</para>
    ///
    /// <para>ONE DECIDED EXCEPTION (decisions 2026-09-25 10:4x, XD-D4'): repo.perf_counters stays shared by
    /// Instance Overview and Repository, because the Instance copy's own query adds up each minute's
    /// samples and would read several times too high (board item NEW-sqlwatch-timeseries-aggregation).
    /// Every fact here reads it from DashboardPanelIds.RuledSharedIds, the one list, and
    /// The_ruled_shared_id_resolves_as_it_did_before_the_lane pins what that pair resolves to.</para>
    ///
    /// <para>The census facts call <see cref="DashboardPanelIds.FindRepeatedIds"/>, the one shared walk,
    /// which reads the loaded MODEL (DashboardDefinition.AllPanels), never the JSON text.</para>
    /// </summary>
    public class DashboardPanelIdUniquenessTests
    {
        private readonly ITestOutputHelper _output;

        public DashboardPanelIdUniquenessTests(ITestOutputHelper output) => _output = output;

        private static DashboardConfigRoot LoadShipped()
        {
            // Loaded exactly as ExecSurfaceGuardTests.LoadPath_FullShippedConfig_CachesEveryShippedQuery_NoneDroppedByTheGate does.
            var path = Path.Combine(RawPassedScan.RepoRoot().FullName, "Config", "dashboard-config.json");
            Assert.True(File.Exists(path), $"the shipped config must exist at {path} to be asserted against");
            var config = JsonSerializer.Deserialize<DashboardConfigRoot>(File.ReadAllText(path), new JsonSerializerOptions
            {
                PropertyNameCaseInsensitive = true,
                ReadCommentHandling = JsonCommentHandling.Skip,
                AllowTrailingCommas = true
            });
            Assert.NotNull(config);
            return config!;
        }

        private static string Site(DashboardPanelIds.PanelSite s) =>
            s.TabId is null ? $"{s.DashboardId}#{s.Index}" : $"{s.DashboardId}/{s.TabId}#{s.Index}";

        private static string Describe(IReadOnlyList<DashboardPanelIds.RepeatedPanelId> repeated) =>
            string.Join("\n", repeated.Select(r =>
                $"'{r.Id}' x{r.Sites.Count} ({(r.BodiesIdentical ? "identical" : "DIFFERENT")}): "
                + string.Join(", ", r.Sites.Select(Site))));

        // ── I-1: every panel resolves its own definition ─────────────────────────────────────

        /// <summary>
        /// For every panel on every dashboard (flat and tab panels, enabled or not) with an id and a
        /// query, the service's id-keyed lookups return THAT panel's values: the query (current, and the
        /// legacy text a SQL Server 2017 connection gets), the panel type, retained history, the effective
        /// default database and requires-database. One mismatch is recorded per panel per lookup kind
        /// (the two query texts count as one kind). This proves each panel gets its OWN values, not that
        /// those values are right: Repository_panels_resolve_the_database_the_ruling_chose pins the one
        /// value this lane changes. The copies of a ruled shared id (DashboardPanelIds.RuledSharedIds) are
        /// left out, and counted: exactly one per named dashboard, or this fails.
        /// The_ruled_shared_id_resolves_as_it_did_before_the_lane asserts what they resolve to.
        /// </summary>
        [Fact]
        public void Every_shipped_panel_resolves_its_own_definition()
        {
            var config = LoadShipped();
            var svc = new DashboardConfigService(NullLogger<DashboardConfigService>.Instance, config);

            var ruled = DashboardPanelIds.RuledSharedIds.ToDictionary(r => r.Id, r => r.DashboardIds.Count, StringComparer.OrdinalIgnoreCase);
            var ruledSeen = 0;
            var walked = 0;
            var mismatches = new List<string>();
            foreach (var dashboard in config.Dashboards)
            {
                foreach (var panel in dashboard.AllPanels())
                {
                    if (string.IsNullOrEmpty(panel.Id) || panel.Query is null || string.IsNullOrEmpty(panel.Query.SqlServer))
                        continue;
                    if (ruled.ContainsKey(panel.Id)) { ruledSeen++; continue; }
                    walked++;
                    var where = $"{dashboard.Id}/{panel.Id}";

                    string current, legacy;
                    try
                    {
                        current = svc.GetQuery(panel.Id, "SqlServer", 0);
                        legacy = svc.GetQuery(panel.Id, "SqlServer", 14);
                    }
                    catch (KeyNotFoundException)
                    {
                        mismatches.Add($"{where}: query not cached");
                        continue;
                    }
                    var expectedLegacy = string.IsNullOrEmpty(panel.Query.SqlServerLegacy) ? panel.Query.SqlServer : panel.Query.SqlServerLegacy;
                    if (current != panel.Query.SqlServer || legacy != expectedLegacy)
                        mismatches.Add($"{where}: query");

                    if (svc.GetPanelType(panel.Id) != panel.PanelType)
                        mismatches.Add($"{where}: panelType");

                    var retains = panel.RetainHistory && string.Equals(panel.PanelType, "TimeSeries", StringComparison.OrdinalIgnoreCase);
                    if (svc.RetainsHistory(panel.Id) != retains)
                        mismatches.Add($"{where}: retainHistory");

                    var ownDatabase = panel.GetEffectiveDefaultDatabase(dashboard.DefaultDatabase);
                    var resolvedDatabase = svc.GetEffectiveDefaultDatabase(panel.Id);
                    if (resolvedDatabase != ownDatabase)
                        mismatches.Add($"{where}: defaultDatabase {resolvedDatabase} (own {ownDatabase})");

                    if (svc.GetPanelRequiresDatabase(panel.Id) != panel.RequiresDatabase)
                        mismatches.Add($"{where}: requiresDatabase");
                }
            }

            Assert.True(walked >= 200, $"the walk found {walked} panels with a query; the shipped file carries over 200, so this would pass vacuously");
            Assert.True(ruledSeen == ruled.Values.Sum(),
                $"the walk left out {ruledSeen} copies of a ruled shared id; the rulings allow exactly {ruled.Values.Sum()}, one per named dashboard");
            Assert.True(mismatches.Count == 0,
                $"{mismatches.Count} lookup(s) over {walked} panels return another panel's value:\n" + string.Join("\n", mismatches));
        }

        // ── I-2: the census, over every config the product can build ─────────────────────────

        [Fact]
        public void No_panel_id_repeats_across_the_shipped_config()
        {
            var config = LoadShipped();
            Assert.True(config.Dashboards.Sum(d => d.AllPanels().Count()) >= 200, "the walk found under 200 panels, so this census would pass vacuously");

            var repeated = DashboardPanelIds.FindRepeatedIds(config);

            Assert.True(repeated.Count == 0,
                $"{repeated.Count} panel id(s) repeat in Config/dashboard-config.json. Each lookup keeps one copy per id, so the other copy runs its query:\n"
                + Describe(repeated));
        }

        /// <summary>The config Load() serves when both the file and the embedded shipped layout fail.</summary>
        [Fact]
        public void No_panel_id_repeats_in_the_generated_fallback_config()
        {
            var config = DefaultConfigGenerator.Generate();
            Assert.True(config.Dashboards.Sum(d => d.AllPanels().Count()) > 0, "the generator produced no panels, so this census would pass vacuously");

            var repeated = DashboardPanelIds.FindRepeatedIds(config);

            Assert.True(repeated.Count == 0,
                $"{repeated.Count} panel id(s) repeat in DefaultConfigGenerator.Generate():\n" + Describe(repeated));
        }

        // ── The walk itself, on synthetic configs ────────────────────────────────────────────

        private static PanelDefinition Panel(string id, string sql = "SELECT 1", string database = "master") =>
            new() { Id = id, PanelType = "TimeSeries", DefaultDatabase = database, Query = new QueryPair { SqlServer = sql } };

        private static DashboardDefinition Dashboard(string id, params PanelDefinition[] panels) =>
            new() { Id = id, DefaultDatabase = "master", Panels = panels.ToList() };

        /// <summary>Mutation control (b): ids that differ only in case are one id to every cache.</summary>
        [Fact]
        public void An_id_repeated_in_another_case_on_another_dashboard_is_reported()
        {
            var config = new DashboardConfigRoot
            {
                Dashboards = { Dashboard("a", Panel("Repo.X", "SELECT 1")), Dashboard("b", Panel("repo.x", "SELECT 2")) }
            };

            var only = Assert.Single(DashboardPanelIds.FindRepeatedIds(config));

            Assert.Equal("Repo.X", only.Id);
            Assert.Equal(new[] { "a", "b" }, only.Sites.Select(s => s.DashboardId));
            Assert.False(only.BodiesIdentical);
        }

        /// <summary>Mutation control (c), the negative control: no repeat, nothing reported.</summary>
        [Fact]
        public void A_config_with_no_repeated_id_reports_nothing()
        {
            var config = new DashboardConfigRoot
            {
                Dashboards = { Dashboard("a", Panel("p1"), Panel("p2")), Dashboard("b", Panel("p3"), Panel("")) }
            };
            config.Dashboards[1].Tabs = new List<DashboardTab> { new() { Id = "t", Panels = { Panel("p4"), Panel("") } } };

            Assert.Empty(DashboardPanelIds.FindRepeatedIds(config));
        }

        /// <summary>Mutation control (d): the same id twice on ONE dashboard, a flat panel and a tab's
        /// panel, is reported with both sites. This is the shape small-followups-0924 (NEW-dash-save-dup-id)
        /// calls this walk for. Copies whose lookups agree are reported as identical.</summary>
        [Fact]
        public void An_id_repeated_within_one_dashboard_is_reported_with_both_sites()
        {
            var dashboard = Dashboard("repository", Panel("repo.schedulers"), Panel("repo.cpu"));
            dashboard.Tabs = new List<DashboardTab> { new() { Id = "extra", Panels = { Panel("repo.schedulers") } } };
            var config = new DashboardConfigRoot { Dashboards = { dashboard } };

            var only = Assert.Single(DashboardPanelIds.FindRepeatedIds(config));

            Assert.Equal("repo.schedulers", only.Id);
            Assert.Equal(new DashboardPanelIds.PanelSite("repository", null, 0), only.Sites[0]);
            Assert.Equal(new DashboardPanelIds.PanelSite("repository", "extra", 2), only.Sites[1]);
            Assert.True(only.BodiesIdentical);
        }

        /// <summary>BodiesIdentical compares what the lookups return: a different effective database is
        /// a different body even when the SQL is the same (the shipped repo.checks pair differed only
        /// there, SQLWATCH against master).</summary>
        [Fact]
        public void Copies_that_differ_only_in_database_are_not_identical()
        {
            var config = new DashboardConfigRoot
            {
                Dashboards =
                {
                    Dashboard("instance", Panel("repo.checks", "SELECT 1", "SQLWATCH")),
                    Dashboard("repository", Panel("repo.checks", "SELECT 1", "master"))
                }
            };

            Assert.False(Assert.Single(DashboardPanelIds.FindRepeatedIds(config)).BodiesIdentical);
        }

        // ── XD-D4': the one ruled exception, exact ───────────────────────────────────────────

        /// <summary>
        /// The ruled exception is EXACT: repo.perf_counters once on instance and once on repository, in
        /// either order, is left out. A third copy, a copy on another dashboard, a second copy on the same
        /// dashboard, or another id on the same two dashboards is reported like any other repeat.
        /// </summary>
        [Fact]
        public void The_ruled_shared_id_is_left_out_only_on_exactly_its_dashboards()
        {
            static IReadOnlyList<DashboardPanelIds.RepeatedPanelId> Find(string id, params (string Dashboard, int Copies)[] layout)
            {
                var config = new DashboardConfigRoot();
                foreach (var (dashboardId, copies) in layout)
                    config.Dashboards.Add(Dashboard(dashboardId,
                        Enumerable.Range(0, copies).Select(i => Panel(id, $"SELECT {i} /*{dashboardId}*/")).ToArray()));
                return DashboardPanelIds.FindRepeatedIds(config);
            }

            Assert.Empty(Find("repo.perf_counters", ("instance", 1), ("repository", 1)));
            Assert.Empty(Find("repo.perf_counters", ("repository", 1), ("instance", 1)));

            Assert.Equal(3, Assert.Single(Find("repo.perf_counters", ("instance", 1), ("repository", 1), ("live", 1))).Sites.Count);
            Assert.Single(Find("repo.perf_counters", ("instance", 1), ("live", 1)));
            Assert.Equal(3, Assert.Single(Find("repo.perf_counters", ("instance", 2), ("repository", 1))).Sites.Count);
            Assert.Single(Find("repo.perf_counters", ("instance", 2)));
            Assert.Single(Find("repo.file_stats", ("instance", 1), ("repository", 1)));
        }

        /// <summary>
        /// The pinned query text of the Repository copy of repo.perf_counters, from
        /// Fixtures/ruled-shared-id-repo-perf-counters.json (JSON, so a checkout's line-ending conversion
        /// cannot change it).
        /// </summary>
        private static string RuledSharedQuery()
        {
            var path = Path.Combine(RawPassedScan.RepoRoot().FullName, "Tests", "SQLTriage.Tests", "Fixtures", "ruled-shared-id-repo-perf-counters.json");
            var pinned = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(path))!.AsObject();
            Assert.Equal("repository", (string?)pinned["dashboardId"]);
            Assert.Equal("repo.perf_counters", (string?)pinned["panelId"]);
            return pinned["sqlServer"]!.GetValue<string>();
        }

        /// <summary>
        /// Repository and keeps today's numbers. The query, panel type and retained history come from the
        /// LAST copy (Repository): one raw row per snapshot. The default database and requires-database
        /// come from the FIRST copy (Instance Overview), which names SQLWATCH. Each lookup is written to the
        /// test output.
        /// <para>Until 2026-10-30 the query was pinned to the 939ba47 text (lane crossdash-panel-id-collision,
        /// Fixtures/prelane-crossdash-panels-939ba47.json). Lane bundle-new2022-panel-cost (fix round 2,
        /// orchestrator ruling) bounded its header seek with HAVING COUNT_BIG(*) &gt; 0 and moved the pin to
        /// Fixtures/ruled-shared-id-repo-perf-counters.json: the same rows as the 939ba47 text on NEW2022 and
        /// evidence/bundle-new2022-panel-cost-2026-10-29/. A change to this text needs the same proof of equal
        /// rows on both instances before the fixture moves with it. Fix round 3 (2026-10-30) moved it once more: the
        /// text now ends in OPTION (OPTIMIZE FOR UNKNOWN), so its plan does not move with the report_time statistics;
        /// evidence/bundle-new2022-panel-cost-2026-10-29/).</para>
        /// </summary>
        [Fact]
        public void The_ruled_shared_id_resolves_as_it_did_before_the_lane()
        {
            const string id = "repo.perf_counters";
            var config = LoadShipped();
            var svc = new DashboardConfigService(NullLogger<DashboardConfigService>.Instance, config);
            var copies = config.Dashboards
                .SelectMany(d => d.AllPanels()
                    .Where(p => string.Equals(p.Id, id, StringComparison.OrdinalIgnoreCase))
                    .Select(p => (Dashboard: d, Panel: p)))
                .ToList();
            Assert.Equal(new[] { "instance", "repository" }, copies.Select(c => c.Dashboard.Id));
            var (firstDashboard, first) = copies[0];
            var last = copies[1].Panel;
            var pinnedQuery = RuledSharedQuery();

            var current = svc.GetQuery(id, "SqlServer", 0);
            var legacy = svc.GetQuery(id, "SqlServer", 14);
            var type = svc.GetPanelType(id);
            var retains = svc.RetainsHistory(id);
            var database = svc.GetEffectiveDefaultDatabase(id);
            var requires = svc.GetPanelRequiresDatabase(id);
            _output.WriteLine($"query current: Repository copy's text = {current == last.Query.SqlServer}; pinned Repository text = {current == pinnedQuery}; Instance copy's text = {current == first.Query.SqlServer}");
            _output.WriteLine($"query legacy: pinned Repository text = {legacy == pinnedQuery}");
            _output.WriteLine($"panelType = {type}; retainsHistory = {retains}; defaultDatabase = {database}; requiresDatabase = {requires ?? "(null)"}");

            Assert.Equal(pinnedQuery, current);
            Assert.Equal(last.Query.SqlServer, current);
            Assert.Equal(string.IsNullOrEmpty(last.Query.SqlServerLegacy) ? pinnedQuery : last.Query.SqlServerLegacy, legacy);
            Assert.Equal("TimeSeries", type);
            Assert.Equal(last.PanelType, type);
            Assert.False(retains);
            Assert.Equal(last.RetainHistory && string.Equals(last.PanelType, "TimeSeries", StringComparison.OrdinalIgnoreCase), retains);
            Assert.Equal("SQLWATCH", database);
            Assert.Equal(first.GetEffectiveDefaultDatabase(firstDashboard.DefaultDatabase), database);
            Assert.Equal(first.RequiresDatabase, requires);
        }

        // ── M12: the database the SQLWATCH-reading panels on master connect to (XD-D2) ───────

        /// <summary>
        /// The ten shipped panels whose SQL reads SQLWATCH tables while their own defaultDatabase said
        /// master: nine on the Repository dashboard and the Instance Overview's disabled "More Key Stats"
        /// (instance.ks2). THIS LIST CAME FROM A CHARACTER TRIPWIRE over their SQL (a regex for
        /// sqlwatch_ table names, run by the brief's critic and re-run by the builder), not from
        /// structure. It is a list, not a census: a new SQLWATCH-reading panel on master would not join
        /// it. XD-D2 = (a), ruled 2026-09-25: each names SQLWATCH itself, because a viewer without
        /// run_scripts connects to the panel's own database whenever no other session has retargeted the
        /// connection (DashboardDatabaseResolverTests.A_repository_panel_connects_to_its_own_database_unless_another_session_retargeted_the_connection).
        /// Every_shipped_panel_resolves_its_own_definition cannot see this value: it proves each panel
        /// gets its OWN database, not that the database is the one its query needs.
        /// </summary>
        [Fact]
        public void Repository_panels_resolve_the_database_the_ruling_chose()
        {
            var panels = new[]
            {
                "repo.instance_count", "repo.process_memory", "repo.schedulers", "repo.checks", "repo.cpu",
                "repo.perf_counters", "repo.wait_stats", "repo.file_stats", "repo.long_queries", "instance.ks2",
            };
            var svc = new DashboardConfigService(NullLogger<DashboardConfigService>.Instance, LoadShipped());

            var wrong = panels
                .Select(id => (id, database: svc.GetEffectiveDefaultDatabase(id)))
                .Where(p => p.database != "SQLWATCH")
                .Select(p => $"{p.id}: {p.database}")
                .ToList();

            Assert.True(wrong.Count == 0,
                $"{wrong.Count} of {panels.Length} SQLWATCH-reading panels resolve another database:\n" + string.Join("\n", wrong));
        }

        // ── XD-D3: an installed config that still repeats an id says so at load ──────────────

        private sealed class CapturingLogger : ILogger<DashboardConfigService>
        {
            public List<(MsLogLevel Level, string Message)> Entries { get; } = new();
            public IEnumerable<string> Warnings => Entries.Where(e => e.Level == MsLogLevel.Warning).Select(e => e.Message);
            public IDisposable BeginScope<TState>(TState state) where TState : notnull => new Scope();
            public bool IsEnabled(MsLogLevel logLevel) => true;
            public void Log<TState>(MsLogLevel logLevel, EventId eventId, TState state, Exception? exception,
                                    Func<TState, Exception?, string> formatter)
                => Entries.Add((logLevel, formatter(state, exception)));
            private sealed class Scope : IDisposable { public void Dispose() { } }
        }

        /// <summary>
        /// One warning per repeated id. For copies that differ it names every copy, the copy whose query
        /// all of them run (the last), the copy whose database all of them use (the first), the
        /// dashboard showing another panel's data and the Settings control that restores it. Copies that
        /// agree (the three within-dashboard repeats on Adrian's install, NEW-dash-save-dup-id's shape)
        /// are called identical.
        /// </summary>
        [Fact]
        public void The_load_warns_once_per_repeated_id_and_names_the_restore()
        {
            var instance = Dashboard("instance", Panel("repo.file_stats", "SELECT 1 /*instance*/", "SQLWATCH"), Panel("instance.cpu"));
            instance.Title = "Instance Overview";
            var repository = Dashboard("repository", Panel("repo.file_stats", "SELECT 2 /*repository*/"), Panel("repo.schedulers"), Panel("repo.schedulers"));
            repository.Title = "Repository";
            var logger = new CapturingLogger();

            _ = new DashboardConfigService(logger, new DashboardConfigRoot { Dashboards = { instance, repository } });

            var warnings = logger.Warnings.ToList();
            Assert.Equal(2, warnings.Count);

            var different = Assert.Single(warnings, w => w.Contains("'repo.file_stats'"));
            Assert.Contains("\"Instance Overview\" (instance, panel 1)", different);
            Assert.Contains("\"Repository\" (repository, panel 1)", different);
            Assert.Contains("runs the query of the copy on \"Repository\"", different);
            Assert.Contains("uses the database of the copy on \"Instance Overview\"", different);
            Assert.Contains("\"Instance Overview\" is showing another panel's data", different);
            Assert.Contains("Restore a Dashboard", different);

            var identical = Assert.Single(warnings, w => w.Contains("'repo.schedulers'"));
            Assert.Contains("same definition", identical);
            Assert.Contains("Restore a Dashboard", identical);
            Assert.Contains("\"Repository\"", identical);
        }

        /// <summary>The negative control for the warning: the shipped config repeats no id beyond
        /// DashboardPanelIds.RuledSharedIds, which the walk leaves out, so a stock install logs none.</summary>
        [Fact]
        public void The_shipped_config_loads_without_a_repeated_id_warning()
        {
            var logger = new CapturingLogger();

            _ = new DashboardConfigService(logger, LoadShipped());

            Assert.DoesNotContain(logger.Warnings, w => w.StartsWith("Panel id '", StringComparison.Ordinal));
        }

        // ── Installs the migrator cannot reach (stage 2): the warning, and the reset that fixes them ──

        private static readonly (string Dashboard, string NewId, string OldId)[] Renamed =
        {
            ("instance", "instance.file_io_throughput", "repo.file_stats"),
            ("instance", "instance.health_checks", "repo.checks"),
            ("longqueries", "longqueries.trend", "repo.long_queries"),
        };

        /// <summary>The embedded shipped config with each renamed panel put back under its OLD id and its
        /// title edited, the shape of an install whose operator edited those panels before this release.
        /// The edit is what keeps the migrator away from them, as it keeps away from any edited panel.</summary>
        private static string ShippedWithEditedOldIds(params string[] oldIds)
        {
            var root = System.Text.Json.Nodes.JsonNode.Parse(DashboardConfigMigrator.ReadShippedDefaults()!)!.AsObject();
            foreach (var (dashboardId, newId, oldId) in Renamed.Where(r => oldIds.Contains(r.OldId)))
            {
                var dashboard = root["dashboards"]!.AsArray().Select(d => d!.AsObject()).Single(d => (string)d["id"]! == dashboardId);
                var panel = DashboardConfigMigrator.EnumerateDashboardPanels(dashboard).Single(p => (string)p["id"]! == newId);
                panel["id"] = oldId;
                panel["title"] = (string?)panel["title"] + " (edited by the operator)";
            }
            return root.ToJsonString();
        }

        private sealed class TempConfig : IDisposable
        {
            public string Dir { get; } = Path.Combine(Path.GetTempPath(), "sqlt-panelid-" + Guid.NewGuid().ToString("N")[..10]);
            public string ConfigPath => Path.Combine(Dir, "dashboard-config.json");
            public string BackupPath => Path.Combine(Dir, "dashboard-config.backup.json");
            public TempConfig(string json) { Directory.CreateDirectory(Dir); File.WriteAllText(ConfigPath, json); }
            public void Dispose() { try { Directory.Delete(Dir, recursive: true); } catch { /* best effort */ } }
        }

        /// <summary>
        /// Negative control for the stage-2 re-key: an old copy the operator edited matches no superseded
        /// body, so the startup migrator leaves it exactly as it is, and the load warning names it and the
        /// dashboard to restore.
        /// </summary>
        [Fact]
        public void An_edited_old_copy_is_left_alone_and_the_load_names_it()
        {
            using var dir = new TempConfig(ShippedWithEditedOldIds("repo.file_stats"));
            var logger = new CapturingLogger();

            var svc = new DashboardConfigService(logger, dir.ConfigPath, dir.BackupPath, watchForChanges: false);

            var instance = svc.Config.Dashboards.Single(d => d.Id == "instance");
            var kept = Assert.Single(instance.AllPanels(), p => p.Id == "repo.file_stats");
            Assert.EndsWith("(edited by the operator)", kept.Title);
            Assert.DoesNotContain(instance.AllPanels(), p => p.Id == "instance.file_io_throughput");

            var warning = Assert.Single(logger.Warnings, w => w.StartsWith("Panel id '", StringComparison.Ordinal));
            Assert.Contains("'repo.file_stats'", warning);
            Assert.Contains("\"Instance Overview\" is showing another panel's data", warning);
            Assert.Contains("Restore a Dashboard", warning);
        }

        /// <summary>
        /// The remedy the warning names works: Settings' per-dashboard restore
        /// (DashboardConfigService.ResetDashboardToShipped) on Instance Overview AND Long Running Queries
        /// clears all three repeated ids; Instance Overview alone leaves repo.long_queries, which lives on
        /// Long Running Queries. The ruled shared repo.perf_counters is not reported before or after.
        /// </summary>
        [Fact]
        public void Restoring_the_two_dashboards_clears_every_repeated_id()
        {
            using var dir = new TempConfig(ShippedWithEditedOldIds("repo.file_stats", "repo.checks", "repo.long_queries"));
            var svc = new DashboardConfigService(NullLogger<DashboardConfigService>.Instance, dir.ConfigPath, dir.BackupPath, watchForChanges: false);
            Assert.Equal(new[] { "repo.checks", "repo.file_stats", "repo.long_queries" },
                DashboardPanelIds.FindRepeatedIds(svc.Config).Select(r => r.Id).OrderBy(i => i, StringComparer.Ordinal));

            Assert.True(svc.ResetDashboardToShipped("instance").Success);
            Assert.Equal(new[] { "repo.long_queries" }, DashboardPanelIds.FindRepeatedIds(svc.Config).Select(r => r.Id));

            Assert.True(svc.ResetDashboardToShipped("longqueries").Success);
            Assert.Empty(DashboardPanelIds.FindRepeatedIds(svc.Config));
        }
    }
}
