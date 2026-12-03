/* In the name of God, the Merciful, the Compassionate */

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using Xunit;

namespace SQLTriage.Tests
{
    /// <summary>
    /// Guards INV-1 and INV-2 for lane <c>check-catalog-nav-move-and-trend-links</c> (commit 1):
    /// every dynamic dashboard rendering chain in <c>Components/Layout/NavMenu.razor</c> applies
    /// <c>PassesFullTierGate(d)</c>, the raw full-tier clause text appears once (inside that helper),
    /// and the shipped <c>Config/dashboard-config.json</c> places <c>checks-overview</c> under
    /// <c>Audits</c> with <c>fullTierOnly: true</c>.
    ///
    /// <para>This census scans CHARACTERS in <c>NavMenu.razor</c>, so it is a TRIPWIRE, not the
    /// guarantee (CLAUDE.md generation discipline rule 2).</para>
    /// </summary>
    public class NavMenuFullTierGateCensusTests
    {
        [Fact]
        public void Every_dynamic_dashboard_rendering_chain_in_NavMenu_applies_PassesFullTierGate()
        {
            var stripped = StripCommentLines(ReadMarkup("NavMenu.razor"));
            var lines = stripped.Split('\n');
            var chains = new List<string>();

            for (var i = 0; i < lines.Length; i++)
            {
                if (!lines[i].Contains("DashboardConfig.Config.Dashboards", StringComparison.Ordinal))
                    continue;

                // Exclude masterGroupDbNames by name: it collects requiredDatabase names for
                // MasterGroupDbPresent, not dashboards to render in the nav.
                if (lines[i].Contains("masterGroupDbNames", StringComparison.Ordinal))
                    continue;

                var trimmed = lines[i].TrimStart();
                var isIfAnyHeading = trimmed.StartsWith("@if (", StringComparison.Ordinal)
                                     && lines[i].Contains(".Any(", StringComparison.Ordinal);
                var isForeachLoop = trimmed.StartsWith("@foreach (var dashboard in", StringComparison.Ordinal);
                var isVisibleDashboardsBody = i > 0 && lines[i - 1].Contains("VisibleDashboards(", StringComparison.Ordinal);

                Assert.True(
                    isIfAnyHeading || isForeachLoop || isVisibleDashboardsBody,
                    $"Unrecognized DashboardConfig.Config.Dashboards usage at stripped line {i + 1}: {lines[i]}");

                var chainLines = new List<string>();
                if (isIfAnyHeading)
                {
                    for (var j = i; j < lines.Length; j++)
                    {
                        chainLines.Add(lines[j]);
                        if (lines[j].Contains("))", StringComparison.Ordinal))
                            break;
                    }
                }
                else
                {
                    for (var j = i; j < lines.Length; j++)
                    {
                        chainLines.Add(lines[j]);
                        if (lines[j].Contains(".OrderBy(", StringComparison.Ordinal))
                            break;
                    }
                }

                var chain = string.Join("\n", chainLines);
                chains.Add(chain);
                Assert.Contains("PassesFullTierGate(d)", chain, StringComparison.Ordinal);
            }

            Assert.NotEmpty(chains);
        }

        [Fact]
        public void Full_tier_clause_appears_exactly_once_in_stripped_NavMenu_markup_inside_PassesFullTierGate()
        {
            const string clause = "d.FullTierOnly || SQLTriage.Data.Services.Licensing.FullTierGate.IsAvailable(Bundle)";
            var stripped = StripCommentLines(ReadMarkup("NavMenu.razor"));
            var matchingLines = stripped
                .Split('\n')
                .Where(l => l.Contains(clause, StringComparison.Ordinal))
                .ToList();

            var helperLine = Assert.Single(matchingLines);
            Assert.Contains("private bool PassesFullTierGate(DashboardDefinition d)", helperLine, StringComparison.Ordinal);
        }

        [Fact]
        public void Checks_overview_dashboard_is_in_Audits_category_and_marked_fullTierOnly_in_shipped_config()
        {
            var d = FindDashboard("dashboard-config.json", "checks-overview");

            Assert.Equal("Audits", d.GetProperty("navCategory").GetString());
            Assert.True(d.GetProperty("fullTierOnly").GetBoolean());
        }

        private static string ConfigPath(string fileName) =>
            Path.Combine(RawPassedScan.RepoRoot().FullName, "Config", fileName);

        private static JsonElement FindDashboard(string fileName, string dashboardId)
        {
            using var doc = JsonDocument.Parse(File.ReadAllText(ConfigPath(fileName)));
            foreach (var d in doc.RootElement.GetProperty("dashboards").EnumerateArray())
            {
                if (d.TryGetProperty("id", out var id) && id.GetString() == dashboardId)
                    return d.Clone();
            }
            throw new InvalidOperationException($"{fileName}: dashboard '{dashboardId}' not found.");
        }

        private static string ReadMarkup(string fileName)
        {
            var path = Path.Combine(AppContext.BaseDirectory, "Markup", fileName);
            Assert.True(File.Exists(path),
                $"{fileName} is copied to the test output by SQLTriage.Tests.csproj; if this fails the " +
                "assertions on it would vacuously pass");
            return File.ReadAllText(path);
        }

        private static string StripCommentLines(string source) =>
            string.Join("\n", source
                .Split('\n')
                .Where(line =>
                {
                    var t = line.TrimStart();
                    return !t.StartsWith("//", StringComparison.Ordinal)
                           && !t.StartsWith("@*", StringComparison.Ordinal)
                           && !t.StartsWith("*", StringComparison.Ordinal);
                }));
    }
}
