/* In the name of God, the Merciful, the Compassionate */

// ── livewaits.verdict: "What the waits mean" (lane live-wait-stats, 2026-10-12) ─────────────────────────────────
//
// WHAT IT IS NOW. The panel keeps its id and its place at the top of the live wait stats tab and became panelType
// WaitAnalysis (brief R2). Its SQL returns raw cumulative rows (wait_type, waiting_tasks_count, wait_time_ms,
// signal_wait_time_ms) filtered by the canonical idle NOT IN (C1; DashboardWaitIdleListCensusTests pins the list),
// plus the core count (sys.dm_os_schedulers VISIBLE ONLINE and is_online = 1, C4) and the uptime. ALL judging is in
// WaitAnalyzer (WaitAnalyzerTests); thresholds live in WaitThresholds.Rows (WaitThresholdsCensusTests); notes in
// WaitNotes (WaitNotesCensusTests); the window sums in WaitStatsHistoryService.GetWindowTotals (WaitWindowReaderTests).
//
// WHAT IT WAS. Until this lane it was a DRAFT DataGrid (rulings D1(a)/D3(a), 2026-08-24): sp_PerfCheck's allow-list,
// % of uptime, a Verdict column coloured High/Medium. The tests that pinned that grid, and their captured fixture
// Fixtures/captured-wait-verdict-rows.json, are retired with it. Installs that never edited the panel are re-based by
// DashboardConfigMigrator.TryRepairSupersededPanels from the shipped body registered in
// Config/dashboard-config.superseded.json; an install that edited it keeps its DataGrid (accepted, brief C9).
//
// THE RENDERER FIX THAT LANE MADE STAYS PINNED. DataGrid.GetCellColor once took FirstOrDefault over a column's rules,
// so a second text-match rule never fired. The two regression tests below keep that pinned on a synthetic table now
// that no shipped panel stacks two rules on this column.

using System;
using System.Collections.Generic;
using System.Data;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using FluentAssertions;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using SQLTriage.Components.Shared;
using SQLTriage.Data;
using SQLTriage.Data.Models;
using SQLTriage.Data.Services;
using SQLTriage.Data.Services.WaitAnalysis;
using Xunit;
using Xunit.Abstractions;

namespace SQLTriage.Tests
{
    public class WaitVerdictPanelTests
    {
        private const string PanelId = "livewaits.verdict";
        private const string TargetVar = "WAITVERDICT_LIVE_TARGET";

        private readonly ITestOutputHelper _out;
        public WaitVerdictPanelTests(ITestOutputHelper output) => _out = output;

        /// <summary>Inert unless armed, and SKIPPED rather than passed when it is not.</summary>
        public sealed class LiveFactAttribute : FactAttribute
        {
            public LiveFactAttribute(params string[] required)
            {
                var missing = required
                    .Where(v => string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable(v)))
                    .ToList();
                if (missing.Count > 0)
                    Skip = "live harness not armed; set " + string.Join(", ", missing);
            }
        }

        private static string Require(string name) =>
            Environment.GetEnvironmentVariable(name)
            ?? throw new InvalidOperationException(name + " must be set; LiveFact should have skipped this test");

        // The REPO SOURCE config, anchored on the solution file (the build-output copy is only as fresh as the build).
        private static string ConfigPath(string fileName)
        {
            var dir = new DirectoryInfo(AppContext.BaseDirectory);
            for (var i = 0; i < 12 && dir is not null; i++, dir = dir.Parent)
            {
                if (!File.Exists(Path.Combine(dir.FullName, "SQLTriage.sln"))) continue;
                var candidate = Path.Combine(dir.FullName, "Config", fileName);
                if (File.Exists(candidate)) return candidate;
                throw new InvalidOperationException($"Found the repo root at {dir.FullName} but no Config/{fileName} beneath it.");
            }
            throw new InvalidOperationException($"Could not locate the repo root (SQLTriage.sln) above {AppContext.BaseDirectory}.");
        }

        private static JsonElement FindPanel(string fileName, string panelId)
        {
            using var doc = JsonDocument.Parse(File.ReadAllText(ConfigPath(fileName)));
            var hit = Search(doc.RootElement.Clone(), panelId);
            hit.Should().NotBeNull("{0} must contain the panel {1}", fileName, panelId);
            return hit!.Value;
        }

        private static JsonElement? Search(JsonElement el, string panelId)
        {
            switch (el.ValueKind)
            {
                case JsonValueKind.Object:
                    if (el.TryGetProperty("id", out var id) && id.ValueKind == JsonValueKind.String
                        && id.GetString() == panelId && el.TryGetProperty("panelType", out _))
                        return el;
                    foreach (var p in el.EnumerateObject())
                    {
                        var found = Search(p.Value, panelId);
                        if (found is not null) return found;
                    }
                    break;
                case JsonValueKind.Array:
                    foreach (var item in el.EnumerateArray())
                    {
                        var found = Search(item, panelId);
                        if (found is not null) return found;
                    }
                    break;
            }
            return null;
        }

        private static string PanelSql() =>
            FindPanel("dashboard-config.json", PanelId).GetProperty("query").GetProperty("sqlServer").GetString()!;

        // ══ The config ══════════════════════════════════════════════════════════════════════════════════════════

        [Fact]
        public void The_panel_keeps_its_id_and_place_and_ships_enabled_as_WaitAnalysis()
        {
            var panel = FindPanel("dashboard-config.json", PanelId);
            panel.GetProperty("panelType").GetString().Should().Be("WaitAnalysis");
            panel.GetProperty("enabled").GetBoolean().Should().BeTrue();
            panel.GetProperty("layout").GetProperty("column").GetInt32().Should().Be(2);
            panel.GetProperty("layout").GetProperty("order").GetInt32().Should().Be(0);

            // ASSERTED, NOT EDITED (brief C8): DynamicDashboard's _chartPanelsCache takes any panel whose type is not
            // StatCard, CheckStatus, BarGauge or TextCard when Layout.Column > 0. That catch-all is what places this
            // panel; these are its two inputs.
            panel.GetProperty("layout").GetProperty("column").GetInt32().Should().BeGreaterThan(0);
            new[] { "StatCard", "CheckStatus", "BarGauge", "TextCard" }.Should().NotContain(panel.GetProperty("panelType").GetString());
        }

        [Fact]
        public void The_title_and_description_are_plain_and_name_the_data_source()
        {
            var panel = FindPanel("dashboard-config.json", PanelId);
            var title = panel.GetProperty("title").GetString()!;
            var description = panel.GetProperty("description").GetString()!;
            title.Should().Be("What the waits mean");
            (title + description).Should().NotContain("DRAFT").And.NotContain("—");
            Regex.IsMatch(title + " " + description, @"(?i)\bbut\b").Should().BeFalse();
            description.Should().Contain("window you picked").And.Contain("since the last restart").And.Contain("Idle waits are left out");
        }

        [Fact]
        public void The_query_returns_the_columns_the_analyzer_reads()
        {
            var sql = PanelSql();
            foreach (var column in new[] { "w.wait_type", "w.waiting_tasks_count", "w.wait_time_ms", "w.signal_wait_time_ms", "[cores]", "[uptime_seconds]", "[sqlserver_start_time]" })
                sql.Should().Contain(column);
            sql.Should().Contain("sys.dm_os_schedulers").And.Contain("N'VISIBLE ONLINE'").And.Contain("is_online = 1");
            sql.Should().Contain("w.wait_type NOT IN (");
            sql.Should().NotContain("CASE", "all judging is in WaitAnalyzer, never a SQL CASE taxonomy (brief R2)");
        }

        [Fact]
        public void The_panel_sql_passes_the_safety_validator_the_config_loader_runs()
        {
            var result = SqlSafetyValidator.Validate(PanelSql());
            result.IsSafe.Should().BeTrue(
                "DashboardConfigService.UpdateConfig throws SqlSafetyException on any unsafe panel query, which would "
                + "reject the entire configuration: {0}", result.Reason);
        }

        /// <summary>
        /// The signal_pct re-band. Darling's bands for the signal-wait ratio are 50 / 30 / 25
        /// (sp_PerfCheck.sql:2478, :2494-2497); the shipped tile's top band was 25, which is his
        /// BOTTOM band. It now reads 30 / 50. The old mojibake in that description went with the rewrite.
        /// </summary>
        [Theory]
        [InlineData("dashboard-config.json")]
        public void The_signal_pct_tile_uses_Darlings_bands_and_carries_no_mojibake(string fileName)
        {
            var panel = FindPanel(fileName, "livewaits.signal_pct");

            var bands = panel.GetProperty("colorThresholds").EnumerateArray()
                .Select(r => (Op: r.GetProperty("operator").GetString(), Value: r.GetProperty("value").GetDouble()))
                .ToList();

            bands.Should().Equal(new[] { (">=", 30.0), (">=", 50.0) },
                "sp_PerfCheck.sql:2496 is Medium at 30 and :2494 is High at 50; the shipped 10/25 "
                + "topped out below his lowest band");

            var description = panel.GetProperty("description").GetString()!;
            description.Should().Contain("30%").And.Contain("50%");
            description.Should().NotContain("DRAFT", "the internal review marker was removed under ruling 2026-10-07-2105 R12");

            var raw = File.ReadAllText(ConfigPath(fileName));
            raw.Should().NotContain("\\u00e2\\u20ac\\u201d",
                "an em-dash encoded UTF-8 and decoded Latin-1 reaches the client as mangled text");
            raw.Should().NotContain("â€",
                "mojibake as raw text is the same defect in a form the escape-sequence gate misses");
        }

        // ══ The page, rendered by the real component ═══════════════════════════════════════════════════════════

        private static async Task<string> RenderPanelAsync(DataTable? data, WaitWindowTotals? window, bool windowRead)
        {
            var services = new ServiceCollection();
            services.AddLogging(b => b.SetMinimumLevel(Microsoft.Extensions.Logging.LogLevel.None));
            services.AddCallerState();   // INV-LE: the component shows failure text through SafeErrorText (lane bundle-lan-error-text)
            await using var provider = services.BuildServiceProvider();
            await using var renderer = new HtmlRenderer(provider, provider.GetRequiredService<ILoggerFactory>());
            return await renderer.Dispatcher.InvokeAsync(async () =>
            {
                var parameters = ParameterView.FromDictionary(new Dictionary<string, object?>
                {
                    ["Panel"] = new PanelDefinition { Id = PanelId, Title = "What the waits mean", PanelType = "WaitAnalysis" },
                    ["GridData"] = data,
                    ["WaitWindow"] = window,
                    ["WaitWindowRead"] = windowRead,
                });
                var output = await renderer.RenderComponentAsync<WaitAnalysisPanel>(parameters);
                return output.ToHtmlString();
            });
        }

        private static string Text(string html) =>
            System.Net.WebUtility.HtmlDecode(Regex.Replace(html, "<[^>]+>", " "));

        [Fact]
        public async Task Since_restart_the_page_says_so_and_shows_the_verdict_table_and_notes()
        {
            var rows = WaitFixture.Rows.Append(new WaitSample("HADR_SYNC_COMMIT", 10, 100, 1));
            var html = await RenderPanelAsync(WaitFixture.AsPanelTable(rows), null, windowRead: true);
            var text = Text(html);
            _out.WriteLine(text);

            text.Should().Contain("Quiet server. One thing is worth a look: memory grants.");
            text.Should().Contain("These figures are totals since the last restart, 27 hours ago. Idle waits are left out. "
                                  + "No recorded figures cover the window you picked.");
            text.Should().NotContain("PVS_PREALLOCATE").And.NotContain("PREEMPTIVE_XE_DISPATCHER");
            foreach (var header in new[] { "Family", "Status", "Measured", "Threshold", "Source", "Wait s per core per minute", "Avg ms per wait", "% of wait time", "TOTAL" })
                text.Should().Contain(header);
            text.Should().Contain("Tested by corpus check").And.Contain("SQLT-FRONTIER-VLF-WRITELOG");
            text.Should().Contain(WaitNotes.NoNoteText);
            html.Should().Contain("https://www.sqlskills.com/help/waits/hadr_sync_commit/");
            Regex.IsMatch(text, @"(?i)\bbut\b").Should().BeFalse();
            text.Should().NotContain("—");
        }

        [Fact]
        public async Task The_wait_table_shows_the_largest_twenty_and_the_total_counts_all()
        {
            // Orchestrator page render (lane live-wait-stats): a 2025 instance listed about 160 non-idle waits.
            var many = WaitFixture.Rows.Concat(Enumerable.Range(1, 25).Select(i => new WaitSample("LCK_M_TEST" + i, 1, i, 0)));
            var html = await RenderPanelAsync(WaitFixture.AsPanelTable(many), null, windowRead: false);
            var text = Text(html);
            Regex.Matches(html, "class=\"wait-row\"").Count.Should().Be(WaitAnalysisPanel.MaxWaitRows);
            text.Should().MatchRegex(@"Showing the 20 largest of \d+ waits\. The TOTAL row counts all of them\.");
            text.Should().Contain("TOTAL");
        }

        [Fact]
        public async Task With_window_data_the_page_names_the_window_and_judges_it()
        {
            var window = new WaitWindowTotals(
                new[] { new WaitSample("WRITELOG", 100, 1_200, 0), new WaitSample("PREEMPTIVE_XE_DISPATCHER", 1, 99_999, 0) },
                60, 121, DateTime.UtcNow.AddHours(-1), DateTime.UtcNow);
            var text = Text(await RenderPanelAsync(WaitFixture.AsPanelTable(), window, windowRead: true));
            text.Should().Contain("These figures cover the last 60 minutes, from the waits Watch my servers recorded.");
            text.Should().Contain("One thing is worth a look: log writes.");
            text.Should().NotContain("PREEMPTIVE_XE_DISPATCHER").And.NotContain("since the last restart");
        }

        [Fact]
        public async Task A_window_that_read_compacted_rows_says_once_that_small_waits_are_not_kept()
        {
            // I5/F19 (lane wait-history-five-minute-sums): a window older than the hot tier read 5-minute rows, where a
            // missing wait type could be read as "no waits". Shown once, only then.
            var waits = new[] { new WaitSample("WRITELOG", 100, 1_200, 0) };
            var compacted = new WaitWindowTotals(waits, 360, 80, DateTime.UtcNow.AddHours(-6), DateTime.UtcNow) { HasCompacted = true };
            var live = new WaitWindowTotals(waits, 60, 121, DateTime.UtcNow.AddHours(-1), DateTime.UtcNow);
            var withNote = Text(await RenderPanelAsync(WaitFixture.AsPanelTable(), compacted, windowRead: true));
            var without = Text(await RenderPanelAsync(WaitFixture.AsPanelTable(), live, windowRead: true));
            var sinceRestart = Text(await RenderPanelAsync(WaitFixture.AsPanelTable(), null, windowRead: true));
            Regex.Matches(withNote, Regex.Escape(WaitAnalysisPanel.CompactedNote)).Count.Should().Be(1);
            WaitAnalysisPanel.CompactedNote.Should().Be("Older than about four hours, waits under 10 ms in a 5-minute period are not kept.");
            without.Should().NotContain(WaitAnalysisPanel.CompactedNote);
            sinceRestart.Should().NotContain(WaitAnalysisPanel.CompactedNote);
            Regex.IsMatch(withNote, @"(?i)\bbut\b").Should().BeFalse();
            withNote.Should().NotContain("\u2014");
        }

        [Fact]
        public async Task Before_the_window_read_the_since_restart_line_makes_no_claim_about_monitoring()
        {
            var text = Text(await RenderPanelAsync(WaitFixture.AsPanelTable(), null, windowRead: false));
            text.Should().Contain("since the last restart").And.NotContain("Watch my servers");
            Text(await RenderPanelAsync(null, null, windowRead: false)).Should().Contain("No wait data yet.");
        }

        // ══ The DataGrid renderer fix, kept pinned on a synthetic table ═══════════════════════════════════════

        private static readonly List<DataGridColumnColorRule> TwoRules = new()
        {
            new DataGridColumnColorRule { Column = "Verdict", Mode = "text-match", MatchValue = "High", MatchColor = "#f44336" },
            new DataGridColumnColorRule { Column = "Verdict", Mode = "text-match", MatchValue = "Medium", MatchColor = "#ff9800" },
        };

        private static DataTable Verdicts(params string[] verdicts)
        {
            var dt = new DataTable();
            dt.Columns.Add("Wait Type", typeof(string));
            dt.Columns.Add("Verdict", typeof(string));
            for (var i = 0; i < verdicts.Length; i++) dt.Rows.Add("W" + i, verdicts[i]);
            return dt;
        }

        private static async Task<string> RenderGridAsync(DataTable data, List<DataGridColumnColorRule> rules)
        {
            var services = new ServiceCollection();
            services.AddLogging(b => b.SetMinimumLevel(Microsoft.Extensions.Logging.LogLevel.None));
            services.AddCallerState();   // INV-LE: the component shows failure text through SafeErrorText (lane bundle-lan-error-text)
            services.AddSingleton<Microsoft.JSInterop.IJSRuntime>(new FakeJsRuntime());
            await using var provider = services.BuildServiceProvider();
            await using var renderer = new HtmlRenderer(provider, provider.GetRequiredService<ILoggerFactory>());
            return await renderer.Dispatcher.InvokeAsync(async () =>
            {
                var parameters = ParameterView.FromDictionary(new Dictionary<string, object?>
                {
                    ["Data"] = data,
                    ["ColumnColorRules"] = rules,
                });
                var output = await renderer.RenderComponentAsync<DataGrid>(parameters);
                return output.ToHtmlString();
            });
        }

        private static string? StyleOfCellContaining(string html, string text)
        {
            foreach (Match m in Regex.Matches(html, "<td([^>]*)>(.*?)</td>", RegexOptions.Singleline))
            {
                var body = Regex.Replace(m.Groups[2].Value, "<[^>]+>", string.Empty).Trim();
                if (!string.Equals(body, text, StringComparison.Ordinal)) continue;
                var style = Regex.Match(m.Groups[1].Value, @"style\s*=\s*""([^""]*)""");
                return style.Success ? style.Groups[1].Value : string.Empty;
            }
            return null;
        }

        [Fact]
        public async Task The_second_colour_rule_on_a_column_still_colours_its_cells()
        {
            var html = await RenderGridAsync(Verdicts("Medium", "Low"), TwoRules);
            StyleOfCellContaining(html, "Medium").Should().Contain("#ff9800",
                "Medium is the SECOND rule on the Verdict column; the pre-fix FirstOrDefault renderer left it plain");
            StyleOfCellContaining(html, "Low").Should().NotBeNull();
            StyleOfCellContaining(html, "Low").Should().NotContain("#", "Low has no rule and must stay unstyled");
        }

        [Fact]
        public async Task Changing_one_cell_to_High_turns_that_cell_red()
        {
            var before = await RenderGridAsync(Verdicts("Medium", "Low"), TwoRules);
            var after = await RenderGridAsync(Verdicts("High", "Low"), TwoRules);
            before.Should().NotBe(after);
            StyleOfCellContaining(after, "High").Should().Contain("#f44336");
        }

        // ══ Live, on a real instance. Inert unless armed. ═══════════════════════════════════════════════════════

        /// <summary>
        /// THE LIVE SMOKE. Runs the SHIPPED panel SQL unmodified: it executes, returns the columns the analyzer reads,
        /// returns no wait the classifier calls idle, and the analyzer produces a headline from it.
        /// </summary>
        [LiveFact(TargetVar)]
        public void The_shipped_query_runs_and_feeds_the_analyzer()
        {
            var target = Require(TargetVar);
            using var conn = new SqlConnection($"Server={target};Integrated Security=true;TrustServerCertificate=true;Connect Timeout=15");
            conn.Open();
            using var cmd = new SqlCommand(PanelSql(), conn) { CommandTimeout = 60 };
            var dt = new DataTable();
            using (var reader = cmd.ExecuteReader()) dt.Load(reader);

            var since = WaitAnalyzer.ReadSinceRestart(dt);
            since.Should().NotBeNull("the shipped SQL must return the columns WaitAnalyzer.ReadSinceRestart reads");
            since!.Cores.Should().BeGreaterThan(0);
            since.Waits.Where(w => WaitCategoryClassifier.IsIdleBenign(w.WaitType)).Should().BeEmpty();
            var r = WaitAnalyzer.Analyze(since.Waits, since.Cores, since.UptimeMinutes, WaitSourceKind.SinceRestart);
            _out.WriteLine($"{target}: {dt.Rows.Count} rows, {since.Cores} cores, {since.UptimeMinutes:N0} min. {r.Headline}");
            r.Headline.Should().NotBeNullOrWhiteSpace();
        }
    }
}
