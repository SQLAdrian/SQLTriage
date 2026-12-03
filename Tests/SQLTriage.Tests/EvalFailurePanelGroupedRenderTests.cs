/* In the name of God, the Merciful, the Compassionate */

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using SQLTriage.Components.Shared;
using SQLTriage.Data;
using SQLTriage.Data.Caching;
using SQLTriage.Data.Models;
using SQLTriage.Data.Services;
using Xunit;

namespace SQLTriage.Tests
{
    /// <summary>
    /// The "N alerts cannot be evaluated" panel, rendered through the house static HtmlRenderer (lane
    /// eval-failure-panel-groups-by-server-and-cause, 2026-11-16). INVARIANT: the panel opens collapsed at any count,
    /// every row names its cause, alerts that share a server and a cause are ONE row with a count, and nothing the
    /// panel showed before is lost when it is expanded. The grouping itself is unit-tested by
    /// EvalFailurePanelGroupingTests.
    ///
    /// <para>Not under Gated/: the panel ships in every profile. This file names only types that existed before the
    /// lane (the component, the engine, its record and its back-off sentence), so the same file on the lane's base
    /// compiles and goes red there (73 rows where one is asserted).</para>
    ///
    /// <para>Failures are planted through the engine's own RecordEvaluationFailure, the one writer of the record. The
    /// engine is built as AlertMarkersRenderTests builds it, every path the engine is given under a temp folder this
    /// class deletes, and DryRun is switched on before planting, so the durable store and the audit are never written.
    /// One file is the exception: AlertHistoryService's default constructor opens alert-history.db beside the test
    /// binaries, exactly as AlertMarkersRenderTests' harness does; DryRun keeps alert rows out of it.</para>
    ///
    /// <para>BO is the engine's own back-off sentence, read from its constant. LR and TO are P4-SHAPED texts
    /// (<c>ExceptionTypeName: sentence</c>) written here, free of characters the renderer encodes; they are not output
    /// of DescribeEvaluationFailure. The house-sentence case plants the REAL DescribeEvaluationFailure output, one
    /// call per alert, because the producer gives every call its own reference (gate round 1, G1).</para>
    /// </summary>
    public sealed class EvalFailurePanelGroupedRenderTests : IDisposable
    {
        private const string BO = AlertEvaluationService.BreakerBackOffReason;
        private const string Sep = " Last error: ";
        private const string LR = "SqlException: Login was refused for the monitoring account";
        private const string TO = "TaskCanceledException: The check timed out before the server answered";

        private readonly string _dir = Path.Combine(Path.GetTempPath(), "efp-grouped-" + Guid.NewGuid().ToString("N"));
        private readonly List<IDisposable> _disposables = new();

        public EvalFailurePanelGroupedRenderTests() => Directory.CreateDirectory(_dir);

        public void Dispose()
        {
            foreach (var d in _disposables) { try { d.Dispose(); } catch { /* best effort */ } }
            try { Directory.Delete(_dir, recursive: true); } catch { /* best effort */ }
        }

        private async Task<string> RenderAsync(Action<AlertEvaluationService>? plant)
        {
            var dir = Path.Combine(_dir, Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(dir);
            var defsPath = Path.Combine(dir, "alert-definitions.json");
            File.Copy(Path.Combine(RawPassedScan.RepoRoot().FullName, "Config", "alert-definitions.json"), defsPath);

            var broadcast = new ToastBroadcast();
            var manager = new ServerConnectionManager(NullLogger<ServerConnectionManager>.Instance, seats: null,
                connectionsFilePath: Path.Combine(dir, "server-connections.json"));
            var definitions = new AlertDefinitionService(NullLogger<AlertDefinitionService>.Instance, defsPath);
            var templates = new AlertTemplateService(NullLogger<AlertTemplateService>.Instance, Path.Combine(dir, "alert-templates.json"));
            var channels = new NotificationChannelService(NullLogger<NotificationChannelService>.Instance, templates);
            var cache = new liveQueriesCacheStore();
            _disposables.Add(cache);
            var history = new AlertHistoryService(NullLogger<AlertHistoryService>.Instance);
            var alerting = new AlertingService(NullLogger<AlertingService>.Instance, Path.Combine(dir, "alert-thresholds.json"));
            var engine = new AlertEvaluationService(NullLogger<AlertEvaluationService>.Instance, definitions, history, alerting,
                manager, broadcast, channels, cache, orchestrator: null!, evalFailureStorePath: Path.Combine(dir, "eval-failures.json"));
            _disposables.Add(engine);

            // In-memory only: RecordEvaluationFailure still fills the dictionary the panel reads, and skips the store and the audit.
            engine.DryRun = true;
            plant?.Invoke(engine);

            var services = new ServiceCollection();
            services.AddLogging(b => b.SetMinimumLevel(Microsoft.Extensions.Logging.LogLevel.None));
            services.AddSingleton(engine);
            services.AddSingleton(definitions);
            var provider = services.BuildServiceProvider();
            _disposables.Add(provider);

            await using var renderer = new HtmlRenderer(provider, provider.GetRequiredService<ILoggerFactory>());
            return await renderer.Dispatcher.InvokeAsync(async () => (await renderer.RenderComponentAsync<EvalFailurePanel>()).ToHtmlString());
        }

        private static void Plant(AlertEvaluationService engine, string alertId, string server, string reason) =>
            engine.RecordEvaluationFailure(AlertEvaluationService.StateKey(alertId, server), alertId, server, reason);

        private static void PlantMany(AlertEvaluationService engine, int count, string server, Func<int, string> reason, string prefix = "efp-alert-")
        {
            for (var i = 1; i <= count; i++) Plant(engine, $"{prefix}{i:000}", server, reason(i));
        }

        private static int Count(string html, string pattern) => Regex.Matches(html, pattern, RegexOptions.Singleline).Count;

        private static string Flat(string html) => Regex.Replace(html, @"\s+", " ");

        private static string Text(string markup) => Flat(Regex.Replace(markup, "<[^>]+>", " ")).Trim();

        /// <summary>The markup of each group row: from the exact row tag to the first row end (a row holds no nested table).</summary>
        private static List<string> Rows(string html) =>
            Regex.Matches(html, "<tr class=\"efp-row\"[^>]*>(.*?)</tr>", RegexOptions.Singleline).Select(m => m.Groups[1].Value).ToList();

        /// <summary>The inner markup of the row's cell that carries the given class; empty when the row has no such cell.</summary>
        private static string Cell(string row, string cellClass)
        {
            var m = Regex.Match(row, "<td class=\"[^\"]*\\b" + Regex.Escape(cellClass) + "\\b[^\"]*\"[^>]*>(.*?)</td>", RegexOptions.Singleline);
            return m.Success ? m.Groups[1].Value : string.Empty;
        }

        private static string OuterSummary(string html)
        {
            var m = Regex.Match(html, "<summary class=\"efp-head\"[^>]*>(.*?)</summary>", RegexOptions.Singleline);
            return m.Success ? m.Groups[1].Value : string.Empty;
        }

        /// <summary>R1 (S15): collapsed at any count, and the collapsed line shows that it expands.</summary>
        [Theory]
        [InlineData(1)]
        [InlineData(6)]
        [InlineData(73)]
        public async Task Collapsed_by_default_at_any_count(int count)
        {
            var html = await RenderAsync(e => PlantMany(e, count, "SRV-A", i => i % 2 == 0 ? BO : BO + Sep + LR));

            Assert.Equal(1, Count(html, "<details class=\"efp-banner\""));
            Assert.Equal(0, Count(html, "<details[^>]*\\bopen\\b"));
            Assert.Equal(1, Count(html, "<summary class=\"efp-head\""));

            var summary = OuterSummary(html);
            Assert.Contains("efp-chevron", summary);
            Assert.Contains("role=\"alert\"", summary);
            Assert.Contains($"{count} alert{(count == 1 ? "" : "s")} cannot be evaluated", Text(summary));
            Assert.DoesNotContain("efp-row", summary);
        }

        /// <summary>R2 (S4, the live screenshot): 73 alerts on one server in back-off are one row.</summary>
        [Fact]
        public async Task Seventy_three_on_one_server_in_back_off_is_one_row()
        {
            DateTime earliest = default;
            var html = await RenderAsync(e =>
            {
                PlantMany(e, 73, "SRV-A", i => i <= 6 ? BO + Sep + LR : BO);
                earliest = e.EvaluationFailures.Min(f => f.FirstFailureUtc);
            });

            var rows = Rows(html);
            Assert.True(rows.Count == 1, $"expected ONE row for 73 alerts on one server in back-off, the panel rendered {rows.Count} rows");
            Assert.Contains("73 alerts", Text(Cell(rows[0], "efp-td-alerts")));
            Assert.Contains("SRV-A", Text(Cell(rows[0], "efp-td-server")));

            // The row's failing-since is a date, and it is the earliest member's (the panel's own format).
            var since = Text(Cell(rows[0], "efp-td-since"));
            Assert.Matches(@"\d{1,2}, \d{2}:\d{2}$", since);
            Assert.Equal(earliest.ToLocalTime().ToString("MMM d, HH:mm"), since);

            Assert.Equal(1, Count(html, Regex.Escape(LR)));
            var cause = Text(Cell(rows[0], "efp-td-cause"));
            Assert.Contains(BO, cause);
            Assert.Contains("Last error: " + LR, cause);
        }

        /// <summary>R3 (S6): one row per server, and the summary line counts servers, not alerts, in back-off.</summary>
        [Fact]
        public async Task Two_servers_in_back_off_are_two_rows()
        {
            var html = await RenderAsync(e =>
            {
                PlantMany(e, 10, "SRV-A", _ => BO);
                PlantMany(e, 4, "SRV-B", _ => BO);
            });

            var rows = Rows(html);
            Assert.Equal(2, rows.Count);
            Assert.Contains(rows, r => Text(Cell(r, "efp-td-server")) == "SRV-A" && Text(Cell(r, "efp-td-alerts")).StartsWith("10 alerts", StringComparison.Ordinal));
            Assert.Contains(rows, r => Text(Cell(r, "efp-td-server")) == "SRV-B" && Text(Cell(r, "efp-td-alerts")).StartsWith("4 alerts", StringComparison.Ordinal));

            var summary = Text(OuterSummary(html));
            Assert.Contains("14 alerts cannot be evaluated", summary);
            Assert.Contains("on 2 servers, 2 in back-off. Some conditions", Flat(html));
            Assert.DoesNotContain("Last error:", html);   // S5: no member carries one
        }

        /// <summary>S2: one failure reads in the singular and names no back-off.</summary>
        [Fact]
        public async Task One_failure_on_one_server_reads_in_the_singular()
        {
            var html = await RenderAsync(e => Plant(e, "efp-alert-001", "SRV-A", LR));

            var row = Assert.Single(Rows(html));
            Assert.Equal(LR, Text(Cell(row, "efp-td-cause")));
            Assert.StartsWith("1 alert ", Text(Cell(row, "efp-td-alerts")) + " ", StringComparison.Ordinal);
            Assert.Contains("1 alert cannot be evaluated", Text(OuterSummary(html)));
            Assert.Contains("on 1 server. Some", Flat(html));
            Assert.DoesNotContain("in back-off", html);
        }

        /// <summary>R4 (S7): back-off and another cause on one server are two rows.</summary>
        [Fact]
        public async Task Mixed_causes_on_one_server_are_one_row_per_cause()
        {
            var html = await RenderAsync(e =>
            {
                PlantMany(e, 3, "SRV-A", _ => BO + Sep + LR);
                PlantMany(e, 2, "SRV-A", _ => TO, prefix: "efp-other-");
            });

            var rows = Rows(html);
            Assert.Equal(2, rows.Count);
            Assert.Contains(rows, r => Text(Cell(r, "efp-td-cause")).StartsWith(BO, StringComparison.Ordinal) && Text(Cell(r, "efp-td-alerts")).StartsWith("3 alerts", StringComparison.Ordinal));
            Assert.Contains(rows, r => Text(Cell(r, "efp-td-cause")) == TO && Text(Cell(r, "efp-td-alerts")).StartsWith("2 alerts", StringComparison.Ordinal));
            Assert.Contains("on 1 server, 1 in back-off. Some conditions", Flat(html));
        }

        /// <summary>R5: every row names its cause (S4, S5, S7 and S13 inputs).</summary>
        [Theory]
        [InlineData("S4")]
        [InlineData("S5")]
        [InlineData("S7")]
        [InlineData("S13")]
        public async Task Every_row_names_its_cause(string shape)
        {
            var html = await RenderAsync(e =>
            {
                switch (shape)
                {
                    case "S4": PlantMany(e, 73, "SRV-A", i => i <= 6 ? BO + Sep + LR : BO); break;
                    case "S5": PlantMany(e, 5, "SRV-A", _ => BO); break;
                    case "S7":
                        PlantMany(e, 3, "SRV-A", _ => BO + Sep + LR);
                        PlantMany(e, 2, "SRV-A", _ => TO, prefix: "efp-other-");
                        break;
                    default:
                        Plant(e, "efp-alert-001", "SRV-A", "   ");
                        Plant(e, "efp-alert-002", "SRV-A", LR);
                        break;
                }
            });

            var rows = Rows(html);
            Assert.NotEmpty(rows);
            Assert.All(rows, r => Assert.False(string.IsNullOrWhiteSpace(Text(Cell(r, "efp-td-cause"))), "a row names no cause: " + Flat(r)));
            if (shape == "S13")
            {
                Assert.Equal(2, rows.Count);
                Assert.Contains(rows, r => Text(Cell(r, "efp-td-cause")) == "No reason was recorded.");
            }
        }

        /// <summary>R6 (S8, S14): every alert, and a member's own reason where it differs from the row, are in the markup.</summary>
        [Fact]
        public async Task Nothing_is_lost_when_expanded()
        {
            var odd = BO + " The breaker note changed shape.";
            var html = await RenderAsync(e =>
            {
                Plant(e, "efp-s8-1", "SRV-A", BO + Sep + TO);
                Plant(e, "efp-s8-2", "SRV-A", BO + Sep + LR);
                Plant(e, "efp-s8-3", "SRV-A", BO + Sep + LR);
                Plant(e, "efp-s8-4", "SRV-A", BO + Sep + LR);
                Plant(e, "efp-s8-5", "SRV-A", BO + Sep + LR);
                Plant(e, "efp-s8-6", "SRV-A", BO + Sep + TO);
                Plant(e, "efp-s14-1", "SRV-B", odd);
                Plant(e, "efp-s14-2", "SRV-B", BO);
            });

            var rows = Rows(html);
            Assert.Equal(2, rows.Count);
            foreach (var id in new[] { "efp-s8-1", "efp-s8-2", "efp-s8-3", "efp-s8-4", "efp-s8-5", "efp-s8-6", "efp-s14-1", "efp-s14-2" })
                Assert.Equal(1, Count(html, ">" + Regex.Escape(id) + "<"));
            Assert.Equal(8, Count(html, "\\(1 check\\)"));

            // Each alert keeps its own failing-since, and each row carries one.
            var memberSince = Regex.Matches(html, "<span class=\"efp-member-since\">([^<]*)</span>");
            Assert.Equal(8, memberSince.Count);
            Assert.All(memberSince, m => Assert.False(string.IsNullOrWhiteSpace(m.Groups[1].Value), "a member line has an empty failing-since"));
            Assert.All(rows, r => Assert.False(string.IsNullOrWhiteSpace(Text(Cell(r, "efp-td-since"))), "a row has an empty failing-since: " + Flat(r)));

            var a = rows.Single(r => Text(Cell(r, "efp-td-server")) == "SRV-A");
            var cause = Text(Cell(a, "efp-td-cause"));
            Assert.Contains("Last error: " + LR, cause);
            Assert.Contains("(and 1 other error; expand the alerts to see each)", cause);
            Assert.DoesNotContain(TO, cause);
            // The two members whose last error is not the row's show their own reason; the four that share it do not.
            Assert.Equal(2, Count(Cell(a, "efp-td-alerts"), Regex.Escape(BO + Sep + TO)));
            Assert.Equal(0, Count(Cell(a, "efp-td-alerts"), Regex.Escape(LR)));

            var b = rows.Single(r => Text(Cell(r, "efp-td-server")) == "SRV-B");
            Assert.DoesNotContain("Last error:", Cell(b, "efp-td-cause"));
            Assert.Equal(1, Count(Cell(b, "efp-td-alerts"), Regex.Escape(odd)));
            Assert.Equal(1, Count(Cell(b, "efp-td-alerts"), Regex.Escape(BO)));   // only inside the odd member's reason
        }

        /// <summary>
        /// S17 (gate round 1, G1): the producer words an exception that has no fix hint with the house sentence and a
        /// NEW reference on every call, so five alerts failing for one cause carry five different texts. They are one
        /// row, and each alert's own reference (the operator's pointer into the log) is in the row's list. The words
        /// shown in the reference's place are written out here, not read from the grouping class, so this file still
        /// names only types that existed before the lane.
        /// </summary>
        [Fact]
        public async Task House_sentence_failures_on_one_server_are_one_row()
        {
            var planted = new List<string>();
            var html = await RenderAsync(e => PlantMany(e, 5, "SRV-A", _ =>
            {
                var text = AlertEvaluationService.DescribeEvaluationFailure(new InvalidOperationException("x"));
                planted.Add(text);
                return text;
            }));
            Assert.Equal(5, planted.Distinct(StringComparer.Ordinal).Count());   // the premise: one reference per call

            var rows = Rows(html);
            Assert.True(rows.Count == 1, $"expected ONE row for 5 alerts failing for one cause on one server, the panel rendered {rows.Count} rows");
            Assert.Equal("InvalidOperationException: " + string.Format(SafeErrorText.HouseSentenceFormat, "(one per alert, listed below)"),
                Text(Cell(rows[0], "efp-td-cause")));
            Assert.StartsWith("5 alerts", Text(Cell(rows[0], "efp-td-alerts")), StringComparison.Ordinal);

            var alerts = Cell(rows[0], "efp-td-alerts");
            foreach (var text in planted)
            {
                Assert.Equal(1, Count(html, Regex.Escape(text)));
                Assert.Equal(1, Count(alerts, "<span class=\"efp-member-reason\">" + Regex.Escape(text) + "</span>"));
            }
            var references = Regex.Matches(alerts, "under reference ([0-9a-f]{8})\\.").Select(m => m.Groups[1].Value).Distinct(StringComparer.Ordinal).Count();
            Assert.Equal(5, references);
        }

        /// <summary>G2 (c): the four column headers, in order. "Reason" is the word the panel always used for the cause.</summary>
        [Fact]
        public async Task Headers_are_server_reason_alerts_and_failing_since()
        {
            var html = await RenderAsync(e => Plant(e, "efp-alert-001", "SRV-A", LR));

            var headers = Regex.Matches(html, "<th class=\"efp-th\">(.*?)</th>", RegexOptions.Singleline).Select(m => Text(m.Groups[1].Value)).ToList();
            Assert.Equal(new[] { "Server", "Reason", "Alerts", "Failing since" }, headers);
        }

        /// <summary>
        /// G2 (d): the table is INSIDE the body element that carries the height cap, as its first child, and the body
        /// closes straight after it. Panel_body_caps_its_height_and_scrolls only proves the class and its rule are written.
        /// </summary>
        [Fact]
        public async Task The_table_sits_inside_the_capped_body()
        {
            var html = await RenderAsync(e => PlantMany(e, 3, "SRV-A", _ => BO));

            Assert.Equal(1, Count(html, "<table class=\"efp-table\""));
            Assert.Equal(1, Count(html, "<div class=\"efp-body\">\\s*<table class=\"efp-table\""));
            Assert.Equal(1, Count(html, "</table>\\s*</div>\\s*</details>\\s*$"));
        }

        /// <summary>G2 (e): the summary line counts servers the way the engine compares them, ignoring case.</summary>
        [Fact]
        public async Task Server_names_that_differ_only_by_case_count_as_one_server()
        {
            // Two rows (back-off and another cause), whose server names are spelled SRV-A and srv-a.
            var html = await RenderAsync(e =>
            {
                PlantMany(e, 2, "SRV-A", _ => BO);
                Plant(e, "efp-other-001", "srv-a", LR);
            });

            Assert.Equal(2, Rows(html).Count);
            Assert.Contains("3 alerts cannot be evaluated", Text(OuterSummary(html)));
            Assert.Contains("on 1 server, 1 in back-off. Some conditions", Flat(html));
        }

        /// <summary>R7 (S1): no failures, no panel.</summary>
        [Fact]
        public async Task No_failures_renders_nothing()
        {
            var html = await RenderAsync(plant: null);

            Assert.DoesNotContain("efp-", html);
            Assert.DoesNotContain("cannot be evaluated", html);
            Assert.DoesNotContain("<details", html);
        }

        /// <summary>
        /// The expanded panel cannot take the page: its body has a height cap and scrolls. This is a TRIPWIRE, not the
        /// guarantee: it scans the CHARACTERS of the stylesheet and the component, so it proves the declarations are
        /// written, not what a browser lays out.
        /// </summary>
        [Fact]
        public void Panel_body_caps_its_height_and_scrolls()
        {
            var root = RawPassedScan.RepoRoot().FullName;
            var css = File.ReadAllText(Path.Combine(root, "wwwroot", "css", "EvalFailurePanel.css"));
            var razor = File.ReadAllText(Path.Combine(root, "Components", "Shared", "EvalFailurePanel.razor"));

            var rule = Regex.Match(css, @"(?<![\w-])\.efp-body\s*\{([^}]*)\}");
            Assert.True(rule.Success, "wwwroot/css/EvalFailurePanel.css has no .efp-body rule");
            Assert.Matches(@"(?<![\w-])max-height\s*:\s*[^;\s][^;]*;", rule.Groups[1].Value);
            Assert.Matches(@"(?<![\w-])overflow-y\s*:\s*auto\s*;", rule.Groups[1].Value);
            Assert.Contains("class=\"efp-body\"", razor);
        }
    }
}
