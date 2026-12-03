// In the name of God, the Merciful, the Compassionate

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using Xunit;

namespace SQLTriage.Tests
{
    /// <summary>
    /// Locks down the dashboard database-presence gate: WHICH dashboards get a "this dashboard
    /// requires X" banner, and that there is exactly ONE mechanism deciding it.
    ///
    /// <para><b>The defect this closes.</b> 27 shipped dashboards, 9 of them tagged (in the recon
    /// list this test's data is drawn from) as reading a database that is not always present
    /// (SQLWATCH or PerformanceMonitor), and NONE of the 9 had <c>requiresDatabase</c> armed in
    /// config — so an install without the collector got either a silently blank dashboard or a
    /// dashboard that queried a database that was never there, with no banner explaining why. A
    /// SECOND, unrelated presence check also existed — <c>DynamicDashboard.razor</c>'s
    /// <c>SqlWatchRequiredDashboards</c>, a hardcoded 2-literal <c>HashSet</c> — duplicating (and
    /// silently DISAGREEING with) the config-driven mechanism for two of the nine dashboards.</para>
    ///
    /// <para>This file asserts the config side of the fix, and since lane dashboards-sqlwatch-absent-db
    /// (2026-09-30) the runtime RULE too: the gate census reads every shipped panel through the app's own
    /// model and calls the product's resolver and <see cref="SQLTriage.Data.PanelDatabaseGate"/>, the same
    /// method <c>DynamicDashboard.razor</c>'s <c>PanelDatabaseAvailable</c> calls (that wiring is held by
    /// <c>PanelDatabaseGateTests</c> over the compiled component). Rendering itself is exercised by
    /// hand/live-probe. It reads the SHIPPED config so a future edit cannot silently drop a tag without a
    /// build ever knowing.</para>
    /// </summary>
    public class DashboardPresenceGateTests
    {
        private static string ConfigPath(string fileName) =>
            Path.Combine(RawPassedScan.RepoRoot().FullName, "Config", fileName);

        private static JsonElement? FindDashboard(string fileName, string dashboardId)
        {
            using var doc = JsonDocument.Parse(File.ReadAllText(ConfigPath(fileName)));
            foreach (var d in doc.RootElement.GetProperty("dashboards").EnumerateArray())
            {
                if (d.TryGetProperty("id", out var id) && id.GetString() == dashboardId)
                    return d.Clone();
            }
            return null;
        }

        private static string? RequiresDatabaseOf(JsonElement dashboard) =>
            dashboard.TryGetProperty("requiresDatabase", out var rd) && rd.ValueKind == JsonValueKind.String
                ? rd.GetString()
                : null;

        /// <summary>
        /// The old hardcoded gate (<c>DynamicDashboard.razor</c>'s <c>SqlWatchRequiredDashboards</c>
        /// HashSet, and its <c>RequiresSqlWatch</c> property) must never come back — it duplicated
        /// the config-driven <c>requiresDatabase</c> mechanism and could silently disagree with it.
        /// A test that only checks TODAY'S behaviour cannot catch a regression that re-adds the
        /// literal set with the SAME two names it had before; this greps for the identifier itself.
        /// </summary>
        [Fact]
        public void The_old_two_literal_SqlWatch_set_does_not_come_back()
        {
            var text = File.ReadAllText(Path.Combine(
                RawPassedScan.RepoRoot().FullName, "Components", "Shared", "DynamicDashboard.razor"));

            Assert.DoesNotContain("SqlWatchRequiredDashboards", text, StringComparison.Ordinal);
            Assert.DoesNotContain("RequiresSqlWatch", text, StringComparison.Ordinal);
        }

        /// <summary>
        /// THE INVARIANT (I4, lane dashboards-sqlwatch-absent-db, 2026-09-30): every shipped panel whose query runs
        /// in a NON-SYSTEM database is gated on exactly that database, at dashboard level or by its own
        /// <c>requiresDatabase</c>, and the runtime rule (<see cref="PanelDatabaseGate.IsAvailable"/>, which
        /// <c>DynamicDashboard.PanelDatabaseAvailable</c> calls) keeps it from running once that database is known
        /// unavailable.
        ///
        /// <para><b>ENUMERATED FROM THE CONFIG, NOT A HAND LIST.</b> This test used to check a hand list of nine
        /// dashboard ids drawn from a 2026-08-20 recon (<c>NineDashboardsData</c>), so it never saw <c>livewaits</c>,
        /// whose Wait Events tab ran two SQLWATCH panels with no gate on every load and refresh; on an instance
        /// without SQLWATCH each run was a login failure in the client's error log. Now every panel of every
        /// dashboard is read through the app's own model (<see cref="DashboardConfigService.SerializerOptions"/>),
        /// and its database is the one the RUNTIME resolves, got by CALLING the product:
        /// <see cref="DashboardDatabaseResolver.Resolve"/> over the panel's own requirement, its effective default
        /// and the dashboard's default (the value the dashboard forces onto <c>CurrentServer.Database</c> on load,
        /// <c>DynamicDashboard.razor</c> InitializeDashboard). A JSON-field parse gets this wrong: a panel's own
        /// <c>defaultDatabase</c> defaults to master, and <c>pm</c>/<c>pevents</c>/<c>pquery</c>/<c>memory</c> reached
        /// PerformanceMonitor only through that load override (critic C6: 72 panels resolve non-system, a naive
        /// parse finds 48). Counts are derived from the scan and printed, never pinned. ⚠ The model here assumes the
        /// override ALWAYS applies; DynamicDashboard runs it only for a user with run_scripts. Since lane
        /// bundle-new2022-panel-cost (2026-10-29) the eighteen panels of those four dashboards that read collect./report.
        /// objects name PerformanceMonitor themselves, and <c>PerformanceMonitorPanelDatabaseCensusTests</c> holds that with
        /// NO override.</para>
        ///
        /// <para>Out of scope, named: <c>Data/DefaultConfigGenerator.cs</c> emits no <c>livewaits</c>; its stub
        /// <c>repository</c> dashboard runs SQLWATCH tables in master (an object error, not a login failure), and
        /// resolves to master here, so it is not in this set. The guard under every open is
        /// <c>OptionalDatabaseOpenCensusTests</c>' subject, not this one's.</para>
        /// </summary>
        [Fact]
        public void Every_panel_that_runs_in_a_non_system_database_is_gated_on_it_by_the_runtime_rule()
        {
            var root = LoadShippedThroughTheModel();
            var failures = GateFailures(root.Dashboards, out var nonSystem, out var dashboardGated, out var panelGated, out var enumerated);

            Assert.True(enumerated > 0, "no panel was read from the shipped config; a census that reads nothing proves nothing");
            Assert.True(nonSystem > 0 && dashboardGated > 0 && panelGated > 0,
                $"the scan found {nonSystem} non-system panels ({dashboardGated} dashboard-gated, {panelGated} panel-gated). "
                + "Each kind exists in the shipped config today; a zero means the resolver or the model read changed.");
            Assert.True(failures.Count == 0,
                $"{failures.Count} of {nonSystem} panels (of {enumerated}) run in a database they are not gated on. "
                + "WHAT TO DO: tag the panel with requiresDatabase naming that database (or tag its dashboard, if the "
                + "WHOLE dashboard needs it: that hides it from the nav on servers without the database), and if the "
                + "panel shipped before, register its pre-fix body in dashboard-config.superseded.json:\n  "
                + string.Join("\n  ", failures));
        }

        /// <summary>
        /// Specimen control: a new dashboard with an ungated SQLWATCH panel, a panel gated on the WRONG database,
        /// and a panel that inherits PerformanceMonitor through the load override with no gate must each be named;
        /// the gated and opted-out ones must not.
        /// </summary>
        [Fact]
        public void The_gate_census_names_an_ungated_specimen_and_passes_the_gated_ones()
        {
            var ungated = new SQLTriage.Data.Models.DashboardDefinition
            {
                Id = "specimen-ungated",
                DefaultDatabase = "master",
                Panels = new()
                {
                    new() { Id = "sp.sqlwatch_no_gate", DefaultDatabase = "SQLWATCH" },
                    new() { Id = "sp.wrong_gate", DefaultDatabase = "SQLWATCH", RequiresDatabase = "distribution" },
                    new() { Id = "sp.gated", DefaultDatabase = "SQLWATCH", RequiresDatabase = "SQLWATCH" },
                    new() { Id = "sp.master", DefaultDatabase = "master" },
                },
            };
            var overrideOnly = new SQLTriage.Data.Models.DashboardDefinition
            {
                Id = "specimen-override",
                DefaultDatabase = "PerformanceMonitor",
                Panels = new()
                {
                    new() { Id = "sp.pm_by_override" },
                    new() { Id = "sp.opted_out", RequiresDatabase = "" },
                },
            };

            var failures = GateFailures(new() { ungated, overrideOnly }, out _, out _, out _, out _);

            Assert.Contains(failures, f => f.Contains("sp.sqlwatch_no_gate", StringComparison.Ordinal));
            Assert.Contains(failures, f => f.Contains("sp.wrong_gate", StringComparison.Ordinal));
            Assert.Contains(failures, f => f.Contains("sp.pm_by_override", StringComparison.Ordinal));
            Assert.DoesNotContain(failures, f => f.Contains("sp.gated", StringComparison.Ordinal));
            Assert.DoesNotContain(failures, f => f.Contains("sp.master", StringComparison.Ordinal));
            Assert.DoesNotContain(failures, f => f.Contains("sp.opted_out", StringComparison.Ordinal));
        }

        /// <summary>The two livewaits panels carry the panel-level tag, and the dashboard carries none (C4: a
        /// dashboard-level tag would hide Live Wait Stats from the nav on every server without SQLWATCH).</summary>
        [Fact]
        public void Livewaits_gates_its_two_SQLWATCH_panels_and_not_the_dashboard()
        {
            var livewaits = LoadShippedThroughTheModel().Dashboards.Single(d => d.Id == "livewaits");
            Assert.Null(livewaits.RequiresDatabase);
            foreach (var id in new[] { "waits.timeseries_category", "waits.details" })
            {
                var panel = livewaits.AllPanels().Single(p => p.Id == id);
                Assert.Equal("SQLWATCH", panel.RequiresDatabase);
            }
        }

        private static SQLTriage.Data.Models.DashboardConfigRoot LoadShippedThroughTheModel() =>
            JsonSerializer.Deserialize<SQLTriage.Data.Models.DashboardConfigRoot>(
                File.ReadAllText(ConfigPath("dashboard-config.json")), SQLTriage.Data.DashboardConfigService.SerializerOptions)
            ?? throw new InvalidOperationException("the shipped dashboard config read as null");

        /// <summary>
        /// The census over any dashboard set, so the shipped config and the specimens run the SAME check. Every
        /// decision is the product's: the resolved database from <see cref="DashboardDatabaseResolver.Resolve"/>,
        /// system-ness from <see cref="OptionalDatabaseGuard.IsSystemDatabase"/>, the gate from
        /// <see cref="PanelDatabaseGate.RequirementOf"/> and the runtime rule from <see cref="PanelDatabaseGate.IsAvailable"/>.
        /// </summary>
        private static List<string> GateFailures(List<SQLTriage.Data.Models.DashboardDefinition> dashboards,
            out int nonSystem, out int dashboardGated, out int panelGated, out int enumerated)
        {
            var failures = new List<string>();
            nonSystem = dashboardGated = panelGated = enumerated = 0;
            foreach (var dashboard in dashboards)
            {
                foreach (var panel in dashboard.AllPanels())
                {
                    enumerated++;
                    var resolved = SQLTriage.Data.DashboardDatabaseResolver.Resolve(
                        panel.RequiresDatabase,
                        panel.GetEffectiveDefaultDatabase(dashboard.DefaultDatabase),
                        dashboard.DefaultDatabase);
                    if (SQLTriage.Data.OptionalDatabaseGuard.IsSystemDatabase(resolved)) continue;
                    nonSystem++;

                    var gate = SQLTriage.Data.PanelDatabaseGate.RequirementOf(panel.RequiresDatabase, dashboard.RequiresDatabase);
                    var where = $"{dashboard.Id}/{panel.Id} runs in {resolved}";
                    if (gate == null)
                    {
                        failures.Add(where + " with NO gate");
                        continue;
                    }
                    if (!string.Equals(gate, resolved, StringComparison.OrdinalIgnoreCase))
                    {
                        failures.Add(where + " but is gated on " + gate);
                        continue;
                    }
                    // The runtime rule, with the gate's database KNOWN unavailable at both levels.
                    if (SQLTriage.Data.PanelDatabaseGate.IsAvailable(panel.RequiresDatabase, dashboard.RequiresDatabase,
                            dashboardRequirementAvailable: false, panelRequirementAvailable: _ => false))
                    {
                        failures.Add(where + ", gated on " + gate + ", yet the runtime rule lets it run when " + gate + " is unavailable");
                        continue;
                    }
                    if (SQLTriage.Data.PanelDatabaseGate.IsDistinctPanelRequirement(panel.RequiresDatabase, dashboard.RequiresDatabase))
                        panelGated++;
                    else
                        dashboardGated++;
                }
            }
            return failures;
        }

        /// <summary>
        /// The memory dashboard's native Overview tab (3 panels reading sys.dm_os_memory_clerks
        /// directly) must NOT inherit the dashboard's PerformanceMonitor requirement — each of its
        /// panels opts out with its own <c>requiresDatabase: ""</c>. Its Analysis tab genuinely needs
        /// PerfMon and is left to inherit (panel-level field absent).
        /// </summary>
        [Fact]
        public void Memory_overview_panels_opt_out_of_the_dashboard_requirement()
        {
            var dashboard = FindDashboard("dashboard-config.json", "memory");
            Assert.True(dashboard.HasValue);

            var overview = dashboard!.Value.GetProperty("tabs").EnumerateArray()
                .Single(t => t.GetProperty("id").GetString() == "overview");
            foreach (var panel in overview.GetProperty("panels").EnumerateArray())
            {
                Assert.True(panel.TryGetProperty("requiresDatabase", out var rd) && rd.GetString() == "",
                    $"pmemory panel '{panel.GetProperty("id").GetString()}' config must declare requiresDatabase=\"\" (opt-out). " +
                    "This is a config-shape check only. It does not prove the panel renders. See DashboardDatabaseResolverTests " +
                    "for the runtime decision and the live re-verify for the render.");
            }

            var analysis = dashboard.Value.GetProperty("tabs").EnumerateArray()
                .Single(t => t.GetProperty("id").GetString() == "analysis");
            foreach (var panel in analysis.GetProperty("panels").EnumerateArray())
            {
                Assert.False(panel.TryGetProperty("requiresDatabase", out var rd) && rd.ValueKind == JsonValueKind.String,
                    $"pmemory analysis panel '{panel.GetProperty("id").GetString()}' should inherit the dashboard's PerformanceMonitor requirement, not carry its own override.");
            }
        }

        /// <summary>
        /// pevents' 5 natively-derivable panels (msdb.dbo.suspect_pages, sys.server_event_sessions /
        /// sys.dm_xe_session_targets — the system_health XEvent session) opt out of the dashboard's
        /// PerformanceMonitor requirement the same way; its 4 genuinely PerfMon-backed panels
        /// (collect.*/report.* schema) inherit it.
        /// </summary>
        [Theory]
        [InlineData("dashboard-config.json")]
        public void Pevents_native_panels_opt_out_of_the_dashboard_requirement(string fileName)
        {
            var native = new[] { "pevents.bad_pages", "pevents.io_issues", "pevents.nonyyielding", "pevents.memory_oom", "pevents.memory_broker" };
            var perfMonBacked = new[] { "pevents.default_trace", "pevents.system_health", "pevents.severe_errors", "pevents.config_changes" };

            var dashboard = FindDashboard(fileName, "pevents");
            Assert.True(dashboard.HasValue);
            var panels = dashboard!.Value.GetProperty("panels").EnumerateArray().ToList();

            foreach (var id in native)
            {
                var panel = panels.Single(p => p.GetProperty("id").GetString() == id);
                Assert.True(panel.TryGetProperty("requiresDatabase", out var rd) && rd.GetString() == "",
                    $"{fileName}: native panel '{id}' config must declare requiresDatabase=\"\" (opt-out). " +
                    "This is a config-shape check only. It does not prove the panel renders. See DashboardDatabaseResolverTests " +
                    "for the runtime decision and the live re-verify for the render.");
            }

            foreach (var id in perfMonBacked)
            {
                var panel = panels.Single(p => p.GetProperty("id").GetString() == id);
                Assert.False(panel.TryGetProperty("requiresDatabase", out var rd) && rd.ValueKind == JsonValueKind.String,
                    $"{fileName}: PerfMon-backed panel '{id}' should inherit the dashboard's requirement, not carry its own override.");
            }
        }

        /// <summary>
        /// querystore's panels are pure sys.query_store_*/sys.databases — it needs neither PerfMon
        /// nor SQLWATCH. It shipped tagged source="PerformanceMonitor" / defaultDatabase="SQLWATCH"
        /// (json) or defaultDatabase="PerformanceMonitor" (default), which put it in the wrong nav
        /// section and, once requiresDatabase started being honoured, would have hidden it behind a
        /// collector that its own queries never touch.
        /// </summary>
        [Theory]
        [InlineData("dashboard-config.json")]
        public void Querystore_needs_no_collector_and_lands_in_the_master_nav_section(string fileName)
        {
            var dashboard = FindDashboard(fileName, "querystore");
            Assert.True(dashboard.HasValue);

            Assert.Equal("master", dashboard!.Value.GetProperty("defaultDatabase").GetString());
            Assert.Null(RequiresDatabaseOf(dashboard.Value));

            var source = dashboard.Value.TryGetProperty("source", out var s) ? s.GetString() : "";
            Assert.NotEqual("PerformanceMonitor", source);
            Assert.NotEqual("SQLWATCH", source, StringComparer.OrdinalIgnoreCase);
        }

        /// <summary>
        /// qs.regressed and qs.regressed_queries (Query Store "regressed" panels) must floor on a
        /// minimum recent execution count — otherwise a query run once, slowly, reads as "regressed"
        /// off pure noise. Text lint over the shipped query, same class of instrument as
        /// <see cref="DashboardCounterArithmeticTests"/>: the fix WAS proven by hand against a live
        /// instance; this only stops the shipped config drifting back to the unfloored query.
        /// </summary>
        [Theory]
        [InlineData("dashboard-config.json", "qs.regressed")]
        [InlineData("dashboard-config.json", "qs.regressed_queries")]
        public void Regressed_query_panels_floor_on_a_minimum_execution_count(string fileName, string panelId)
        {
            using var doc = JsonDocument.Parse(File.ReadAllText(ConfigPath(fileName)));
            var panel = FindPanelAnywhere(doc.RootElement, panelId);
            Assert.True(panel.HasValue, $"{fileName}: panel '{panelId}' not found.");

            var sql = panel!.Value.GetProperty("query").GetProperty("sqlServer").GetString() ?? "";
            Assert.Contains("count_executions", sql, StringComparison.Ordinal);
            Assert.Contains("5", sql.Substring(sql.IndexOf("count_executions", StringComparison.Ordinal)), StringComparison.Ordinal);
        }

        private static JsonElement? FindPanelAnywhere(JsonElement el, string panelId)
        {
            switch (el.ValueKind)
            {
                case JsonValueKind.Object:
                    if (el.TryGetProperty("id", out var id) && id.GetString() == panelId &&
                        el.TryGetProperty("query", out _))
                        return el;
                    foreach (var p in el.EnumerateObject())
                    {
                        var found = FindPanelAnywhere(p.Value, panelId);
                        if (found.HasValue) return found;
                    }
                    break;
                case JsonValueKind.Array:
                    foreach (var item in el.EnumerateArray())
                    {
                        var found = FindPanelAnywhere(item, panelId);
                        if (found.HasValue) return found;
                    }
                    break;
            }
            return null;
        }
    }
}
