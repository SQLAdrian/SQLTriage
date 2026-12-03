/* In the name of God, the Merciful, the Compassionate */

#nullable enable

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Logging.Abstractions;
using SQLTriage.Data;
using Xunit;

namespace SQLTriage.Tests
{
    /// <summary>
    /// INVARIANT: no shipped dashboard text names a refresh interval. Dashboards refresh on the one
    /// Auto-Refresh Interval in Settings, so a sentence naming a number is false on any install that set
    /// another (the per-panel refreshIntervalSeconds value is inert; DashboardRefreshCensusTests guards it).
    /// An upgraded install gets the corrected words too: a panel through the superseded re-base, a dashboard
    /// description through DashboardConfigMigrator.TryRepairSupersededDashboardDescriptions.
    ///
    /// <para><b>SCOPE AND HONESTY.</b> The walk is structural: it reads the embedded shipped config as a JSON
    /// tree, recursively, through every string named description, title or navTitle, so no depth can hide.
    /// The phrase match is a TRIPWIRE on text, not a guarantee: a sentence with a refresh word and a digit.
    /// "Refreshes every five seconds" stays green, and so does a verb it does not list. It pins no count.</para>
    ///
    /// <para>Page and component text (.razor) is the twin census RazorTextNamesNoUnbackedRefreshCadenceTests.</para>
    /// </summary>
    public class DashboardTextNamesNoRefreshCadenceTests
    {
        private static readonly Regex RefreshWord = new(
            @"\b(?:refresh|reload|re-read|re-run|updat|poll|tick)",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

        private static readonly Regex SentenceBreak = new(@"(?<=[.!?])\s+", RegexOptions.CultureInvariant);

        private static readonly HashSet<string> ProseFields = new(StringComparer.Ordinal) { "description", "title", "navTitle" };

        private static bool NamesARefreshCadence(string text) =>
            SentenceBreak.Split(text).Any(sentence => RefreshWord.IsMatch(sentence) && sentence.Any(char.IsAsciiDigit));

        private static void WalkProse(JsonNode? node, string path, List<(string Path, string Field, string Text)> found)
        {
            switch (node)
            {
                case JsonObject obj:
                    foreach (var property in obj)
                    {
                        var child = path + "/" + property.Key;
                        if (ProseFields.Contains(property.Key) && property.Value is JsonValue value && value.TryGetValue<string>(out var text))
                            found.Add((child, property.Key, text));
                        WalkProse(property.Value, child, found);
                    }
                    break;
                case JsonArray array:
                    for (var i = 0; i < array.Count; i++)
                        WalkProse(array[i], path + "/" + i, found);
                    break;
            }
        }

        private static List<string> Offenders(string configJson)
        {
            var found = new List<(string Path, string Field, string Text)>();
            WalkProse(JsonNode.Parse(configJson), "", found);
            return found.Where(f => NamesARefreshCadence(f.Text)).Select(f => f.Path + ": " + f.Text).ToList();
        }

        private static string Shipped() =>
            DashboardConfigMigrator.ReadShippedDefaults() ?? throw new InvalidOperationException("The shipped dashboard config is not embedded.");

        private static string Superseded() =>
            DashboardConfigMigrator.ReadSupersededBodies() ?? throw new InvalidOperationException("The superseded catalogue is not embedded.");

        // ── The shipped text ─────────────────────────────────────────────────────────────────

        [Fact]
        public void Shipped_text_names_no_refresh_cadence()
        {
            var shipped = Shipped();

            var walked = new List<(string Path, string Field, string Text)>();
            WalkProse(JsonNode.Parse(shipped), "", walked);
            Assert.True(walked.Any(w => w.Field == "description"), "The walk saw no description, so it proves nothing.");

            var offenders = Offenders(shipped);
            Assert.True(offenders.Count == 0,
                "Say the interval is the one in Settings, not a number:" + Environment.NewLine + string.Join(Environment.NewLine, offenders));
        }

        [Fact]
        public void The_matcher_flags_planted_cadence_text_at_every_depth()
        {
            const string planted =
                "{\"dashboards\":[{" +
                "\"id\":\"d\",\"title\":\"Reloads every 10 seconds.\",\"navTitle\":\"Polls every 15 s\"," +
                "\"description\":\"Refreshes every 5 seconds.\"," +
                "\"panels\":[{\"id\":\"p\",\"description\":\"The tile refreshes every 10 seconds.\",\"query\":{\"sqlServer\":\"-- refresh every 10 seconds\"}}]," +
                "\"tabs\":[{\"panels\":[{\"id\":\"t\",\"description\":\"Updated every 30 seconds.\"}]}]" +
                "}]}";

            var hits = Offenders(planted).Select(h => h[..h.IndexOf(':')]).OrderBy(h => h, StringComparer.Ordinal).ToList();

            Assert.Equal(new[]
            {
                "/dashboards/0/description",
                "/dashboards/0/navTitle",
                "/dashboards/0/panels/0/description",
                "/dashboards/0/tabs/0/panels/0/description",
                "/dashboards/0/title",
            }, hits);
        }

        [Theory]
        [InlineData("Every 5 minutes the system_health session records I/O issues.")]
        [InlineData("CPU % from ring buffer (60s samples).")]
        [InlineData("Refreshes on the Auto-Refresh Interval set in Settings.")]
        [InlineData("Refreshes on the Auto-Refresh Interval set in Settings. Covers the last 24 hours.")]
        public void The_matcher_leaves_server_facts_and_the_new_wording_alone(string text)
        {
            Assert.False(NamesARefreshCadence(text), "Expected no refresh cadence in: " + text);
        }

        // ── An upgraded install: the panel ───────────────────────────────────────────────────

        [Fact]
        public void An_install_on_the_old_top_queries_body_gets_the_new_text()
        {
            var shipped = Shipped();
            var superseded = Superseded();

            var oldBody = JsonNode.Parse(superseded)!["supersededPanels"]!.AsArray()
                .Where(e => (string?)e!["dashboardId"] == "correlation" && (string?)e!["panelId"] == "queryperf.top_queries")
                .Select(e => e!["panel"]!)
                .Single(p => ((string?)p["description"] ?? "").Contains("the tile refreshes every 10 seconds", StringComparison.Ordinal));

            var installedRoot = JsonNode.Parse(shipped)!.AsObject();
            var panels = Correlation(installedRoot)["panels"]!.AsArray();
            var at = panels.Select((p, i) => (p, i)).Single(x => (string?)x.p!["id"] == "queryperf.top_queries").i;
            panels[at] = oldBody.DeepClone();

            Assert.True(DashboardConfigMigrator.TryRepairSupersededPanels(
                installedRoot.ToJsonString(), shipped, superseded, out var merged, out var repaired));
            Assert.NotEmpty(repaired);

            var after = Correlation(JsonNode.Parse(merged!)!.AsObject())["panels"]!.AsArray()
                .Single(p => (string?)p!["id"] == "queryperf.top_queries")!;
            var wanted = Correlation(JsonNode.Parse(shipped)!.AsObject())["panels"]!.AsArray()
                .Single(p => (string?)p!["id"] == "queryperf.top_queries")!;
            Assert.Equal((string?)wanted["description"], (string?)after["description"]);
            Assert.DoesNotContain("refreshes every", (string?)after["description"], StringComparison.OrdinalIgnoreCase);
        }

        // ── An upgraded install: the dashboard description ───────────────────────────────────

        [Fact]
        public void An_install_on_the_old_dashboard_description_gets_the_new_text()
        {
            var shipped = Shipped();
            var superseded = Superseded();
            var wanted = (string?)Correlation(JsonNode.Parse(shipped)!.AsObject())["description"];

            var registered = JsonNode.Parse(superseded)!["supersededDashboardDescriptions"]!.AsArray()
                .Where(e => (string?)e!["dashboardId"] == "correlation")
                .Select(e => (string?)e!["description"])
                .ToList();
            Assert.NotEmpty(registered);

            foreach (var old in registered)
            {
                var installed = JsonNode.Parse(shipped)!.AsObject();
                Correlation(installed)["description"] = old;

                Assert.True(DashboardConfigMigrator.TryRepairSupersededDashboardDescriptions(
                    installed.ToJsonString(), shipped, superseded, out var merged, out var repaired), "Not matched: " + old);
                Assert.Equal(new[] { "correlation" }, repaired);
                Assert.Equal(wanted, (string?)Correlation(JsonNode.Parse(merged!)!.AsObject())["description"]);
            }
        }

        private const string TinyShipped =
            "{\"dashboards\":[{\"id\":\"d1\",\"description\":\"New text.\"},{\"id\":\"d2\",\"description\":\"Other.\"}]}";

        private const string TinySuperseded =
            "{\"supersededDashboardDescriptions\":[{\"dashboardId\":\"d1\",\"description\":\"Old text every 5 seconds.\"}]}";

        private static string TinyInstall(string? d1Description) =>
            "{\"dashboards\":[{\"id\":\"d1\""
            + (d1Description is null ? "" : ",\"description\":\"" + d1Description + "\"")
            + "},{\"id\":\"d2\",\"description\":\"Old text every 5 seconds.\"}]}";

        [Fact]
        public void An_exact_match_is_replaced_and_no_other_dashboard_moves()
        {
            Assert.True(DashboardConfigMigrator.TryRepairSupersededDashboardDescriptions(
                TinyInstall("Old text every 5 seconds."), TinyShipped, TinySuperseded, out var merged, out var repaired));

            Assert.Equal(new[] { "d1" }, repaired);
            var after = JsonNode.Parse(merged!)!["dashboards"]!.AsArray();
            Assert.Equal("New text.", (string?)after[0]!["description"]);
            Assert.Equal("Old text every 5 seconds.", (string?)after[1]!["description"]);
        }

        [Fact]
        public void An_edited_dashboard_description_is_left_alone()
        {
            Assert.False(DashboardConfigMigrator.TryRepairSupersededDashboardDescriptions(
                TinyInstall("Old text every 5 seconds. Mine."), TinyShipped, TinySuperseded, out var merged, out _));
            Assert.Null(merged);
        }

        [Fact]
        public void A_dashboard_description_differing_only_by_case_is_left_alone()
        {
            Assert.False(DashboardConfigMigrator.TryRepairSupersededDashboardDescriptions(
                TinyInstall("OLD TEXT every 5 seconds."), TinyShipped, TinySuperseded, out var merged, out _));
            Assert.Null(merged);
        }

        [Theory]
        [InlineData("New text.")]   // already corrected: a re-run writes nothing
        [InlineData(null)]          // no description at all: nothing is added
        public void A_description_that_is_not_an_old_string_causes_no_write(string? description)
        {
            Assert.False(DashboardConfigMigrator.TryRepairSupersededDashboardDescriptions(
                TinyInstall(description), TinyShipped, TinySuperseded, out var merged, out _));
            Assert.Null(merged);
        }

        [Fact]
        public void A_shipped_file_that_no_longer_defines_it_changes_nothing()
        {
            Assert.False(DashboardConfigMigrator.TryRepairSupersededDashboardDescriptions(
                TinyInstall("Old text every 5 seconds."), "{\"dashboards\":[{\"id\":\"d2\",\"description\":\"Other.\"}]}", TinySuperseded, out var merged, out _));
            Assert.Null(merged);
        }

        [Fact]
        public void A_stock_install_file_gets_the_new_description_once_and_keeps_its_crlf()
        {
            var shipped = Shipped();
            var superseded = Superseded();
            var old = (string?)JsonNode.Parse(superseded)!["supersededDashboardDescriptions"]!.AsArray()
                .First(e => (string?)e!["dashboardId"] == "correlation")!["description"];
            var wanted = (string?)Correlation(JsonNode.Parse(shipped)!.AsObject())["description"];

            var installed = JsonNode.Parse(shipped)!.AsObject();
            Correlation(installed)["description"] = old;
            var text = DashboardConfigMigrator.SerializeMatchingLineEndings(installed, "{\r\n}");
            Assert.Contains("\r\n", text, StringComparison.Ordinal);

            var dir = Path.Combine(Path.GetTempPath(), "dash-prose-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(dir);
            try
            {
                var path = Path.Combine(dir, "dashboard-config.json");
                File.WriteAllText(path, text, new UTF8Encoding(false));

                DashboardConfigMigrator.RepairSupersededPanels(path, NullLogger.Instance);

                var written = File.ReadAllText(path);
                Assert.Equal(wanted, (string?)Correlation(JsonNode.Parse(written)!.AsObject())["description"]);
                Assert.DoesNotContain("\r\r\n", written, StringComparison.Ordinal);
                Assert.Contains("\r\n", written, StringComparison.Ordinal);
                Assert.DoesNotMatch("(?<!\r)\n", written);

                var stamp = new DateTime(2020, 1, 1, 0, 0, 0, DateTimeKind.Utc);
                File.SetLastWriteTimeUtc(path, stamp);
                DashboardConfigMigrator.RepairSupersededPanels(path, NullLogger.Instance);
                Assert.Equal(stamp, File.GetLastWriteTimeUtc(path));
            }
            finally
            {
                Directory.Delete(dir, recursive: true);
            }
        }

        private static JsonObject Correlation(JsonObject root) =>
            root["dashboards"]!.AsArray().Single(d => (string?)d!["id"] == "correlation")!.AsObject();
    }
}
