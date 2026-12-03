/* In the name of God, the Merciful, the Compassionate */

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json.Nodes;
using SQLTriage.Data;
using Xunit;

namespace SQLTriage.Tests
{
    /// <summary>
    /// The delivery half of lane live-pain-now stage C (2026-09-27, INV-C2): twelve shipped panels whose query or
    /// description was corrected (live.deadlocks, live.blocking, corr.waits, queryperf.wait_stats, bp.wait_stats,
    /// dbh.security_overview, dbh.compression_candidates, dbh.enterprise_features, the two backuphealth cards and
    /// the two liveindexes panels; the query shapes are held by DashboardPanelQueryCorrectionTests and the idle
    /// lists by DashboardWaitIdleListCensusTests). Editing <c>Config/dashboard-config.json</c> reaches FRESH
    /// installs only (see <see cref="DashboardConfigMigratorCluster3Tests"/> for the mechanisms that protect an
    /// installed copy), so each pre-change body is registered in the superseded set, and that registration is
    /// what these tests hold.
    ///
    /// <para>ONE GENERATION. The fixture <c>prelane-cluster5-panels-40c2026.json</c> holds the twelve bodies read
    /// out of git at the lane base <c>40c2026</c> (build 4226), grouped as one installed config. Older bodies of
    /// the same keys were registered by earlier lanes and are held by ShippedConfigBodyHistoryCensusTests. Every
    /// test runs the real migrator against the real EMBEDDED catalogues, so a registration present in the
    /// working tree and absent from the shipped binary cannot pass.</para>
    /// </summary>
    public class DashboardConfigMigratorCluster5Tests
    {
        private const string Generation = "40c2026";

        private static readonly string[] Keys =
        {
            "live/live.deadlocks",
            "live/live.blocking",
            "correlation/corr.waits",
            "correlation/queryperf.wait_stats",
            "bpcheck/bp.wait_stats",
            "livedbhealth/dbh.security_overview",
            "livedbhealth/dbh.compression_candidates",
            "livedbhealth/dbh.enterprise_features",
            "backuphealth/backuphealth.no_full_backup",
            "backuphealth/backuphealth.no_log_backup",
            "liveindexes/liveindexes.fragmentation",
            "liveindexes/liveindexes.unused",
        };

        public static TheoryData<string> AllKeys()
        {
            var data = new TheoryData<string>();
            foreach (var k in Keys) data.Add(k);
            return data;
        }

        private static string RepoRoot() => RawPassedScan.RepoRoot().FullName;

        /// <summary>The installed config. Asserts the fixture holds exactly the twelve keys, so a fixture that lost
        /// a body cannot shrink a theory to nothing.</summary>
        private static string InstalledJson()
        {
            var fixture = JsonNode.Parse(File.ReadAllText(Path.Combine(RepoRoot(), "Tests", "SQLTriage.Tests", "Fixtures",
                "prelane-cluster5-panels-" + Generation + ".json")))!.AsObject();
            var installed = fixture["generations"]![Generation]!.AsObject();
            Assert.Equal(
                Keys.OrderBy(k => k, StringComparer.Ordinal),
                PanelsOf(installed.ToJsonString()).Keys.OrderBy(k => k, StringComparer.Ordinal));
            return installed.ToJsonString();
        }

        private static string ShippedJson() =>
            DashboardConfigMigrator.ReadShippedDefaults()
            ?? throw new InvalidOperationException("the shipped dashboard catalogue is not embedded");

        private static string SupersededJson() =>
            DashboardConfigMigrator.ReadSupersededBodies()
            ?? throw new InvalidOperationException("the superseded bodies are not embedded");

        private static IEnumerable<(string DashboardId, JsonObject Panel)> Walk(JsonObject root)
        {
            foreach (var dashboardNode in root["dashboards"]!.AsArray())
            {
                var dashboard = dashboardNode!.AsObject();
                var dashboardId = dashboard["id"]?.GetValue<string>() ?? "";
                foreach (var panel in DashboardConfigMigrator.EnumerateDashboardPanels(dashboard))
                    yield return (dashboardId, panel);
            }
        }

        private static IReadOnlyDictionary<string, JsonObject> PanelsOf(string json)
        {
            var map = new Dictionary<string, JsonObject>(StringComparer.Ordinal);
            foreach (var (dashboardId, panel) in Walk(JsonNode.Parse(json)!.AsObject()))
            {
                var id = panel["id"]?.GetValue<string>();
                if (id is not null) map[dashboardId + "/" + id] = panel;
            }
            return map;
        }

        private static void Mutate(JsonObject root, string key, Action<JsonObject> change)
        {
            foreach (var (dashboardId, panel) in Walk(root))
                if (dashboardId + "/" + panel["id"]?.GetValue<string>() == key)
                {
                    change(panel);
                    return;
                }

            throw new InvalidOperationException(key + " is not in this config");
        }

        // The migrator reports repaired keys joined by U+241F, not by a slash (see Cluster3's note).
        private static string Reported(string key) => key.Replace('/', '␟');

        // ── 1. The fixture is genuinely the OLD body, not a copy of the new ───────────────────

        [Theory]
        [MemberData(nameof(AllKeys))]
        public void The_fixture_holds_the_pre_change_body_and_the_shipped_file_no_longer_does(string key)
        {
            var before = PanelsOf(InstalledJson())[key];
            var after = PanelsOf(ShippedJson())[key];

            Assert.NotEqual(
                DashboardConfigMigrator.CanonicalPanel(before),
                DashboardConfigMigrator.CanonicalPanel(after));

            // Every change is to the query or to the description; a fixture that drifted into agreement with
            // the shipped file on both would make every other test here pass while proving nothing.
            Assert.True(
                before["query"]?["sqlServer"]?.GetValue<string>() != after["query"]?["sqlServer"]?.GetValue<string>()
                || before["description"]?.GetValue<string>() != after["description"]?.GetValue<string>(),
                key + ": the fixture and the shipped panel carry the same query and the same description.");
        }

        // ── 2. The registration matches, exactly ──────────────────────────────────────────

        [Theory]
        [MemberData(nameof(AllKeys))]
        public void The_pre_change_body_is_registered_in_the_embedded_superseded_set(string key)
        {
            var parts = key.Split('/', 2);
            var wanted = DashboardConfigMigrator.CanonicalPanel(PanelsOf(InstalledJson())[key]);

            var registered = JsonNode.Parse(SupersededJson())!.AsObject()["supersededPanels"]!.AsArray()
                .Select(e => e!.AsObject())
                .Where(e => e["dashboardId"]?.GetValue<string>() == parts[0]
                            && e["panelId"]?.GetValue<string>() == parts[1])
                .Select(e => DashboardConfigMigrator.CanonicalPanel(e["panel"]!.AsObject()))
                .ToList();

            Assert.True(registered.Count > 0,
                key + " has no superseded entry at all, so its correction reaches fresh installs only.");
            Assert.True(registered.Contains(wanted),
                key + " has " + registered.Count + " superseded entr(ies) but none of them is the " + Generation
                    + " body. The migrator matches on an exact canonical form and silently skips what it "
                    + "does not recognise, so a near-miss here is indistinguishable from no registration.");
        }

        // ── 3. End to end: an install carrying the old bodies is actually re-based ─────────

        [Fact]
        public void An_install_still_carrying_the_pre_change_panels_is_rebased_onto_the_shipped_ones()
        {
            var ok = DashboardConfigMigrator.TryRepairSupersededPanels(
                InstalledJson(), ShippedJson(), SupersededJson(), out var merged, out var repaired);

            Assert.True(ok, "the migrator repaired nothing in the " + Generation + " generation");
            Assert.NotNull(merged);
            Assert.Equal(Keys.Length, repaired.Count);
            foreach (var key in Keys)
                Assert.Contains(Reported(key), repaired);

            var after = PanelsOf(merged!);
            var shipped = PanelsOf(ShippedJson());
            foreach (var key in Keys)
                Assert.Equal(
                    DashboardConfigMigrator.CanonicalPanel(shipped[key]),
                    DashboardConfigMigrator.CanonicalPanel(after[key]));
        }

        // ── 4. The operator's own toggle survives the repair ──────────────────────────────

        [Fact]
        public void A_repair_preserves_the_operators_enable_toggle_in_both_directions()
        {
            var shipped = PanelsOf(ShippedJson());

            // Off where it ships on: all twelve ship enabled, which this asserts so the case stays meaningful.
            var installed = JsonNode.Parse(InstalledJson())!.AsObject();
            foreach (var key in Keys)
            {
                Assert.True(shipped[key]["enabled"]!.GetValue<bool>(), key + " no longer ships enabled");
                Mutate(installed, key, p => p["enabled"] = false);
            }

            Assert.True(DashboardConfigMigrator.TryRepairSupersededPanels(
                installed.ToJsonString(), ShippedJson(), SupersededJson(), out var merged, out _));
            var after = PanelsOf(merged!);
            foreach (var key in Keys)
            {
                Assert.False(after[key]["enabled"]!.GetValue<bool>(),
                    "the migrator re-enabled " + key + ", which the operator had turned off");
                Assert.Equal(
                    shipped[key]["query"]!["sqlServer"]!.GetValue<string>(),
                    after[key]["query"]!["sqlServer"]!.GetValue<string>());
            }

            // On where it ships off: none of the twelve ships disabled, so this direction runs against a copy of
            // the shipped catalogue with them switched off.
            var shippedOff = JsonNode.Parse(ShippedJson())!.AsObject();
            foreach (var key in Keys) Mutate(shippedOff, key, p => p["enabled"] = false);

            var onInstalled = JsonNode.Parse(InstalledJson())!.AsObject();
            foreach (var key in Keys) Mutate(onInstalled, key, p => p["enabled"] = true);

            Assert.True(DashboardConfigMigrator.TryRepairSupersededPanels(
                onInstalled.ToJsonString(), shippedOff.ToJsonString(), SupersededJson(), out var mergedOn, out _));
            var afterOn = PanelsOf(mergedOn!);
            foreach (var key in Keys)
                Assert.True(afterOn[key]["enabled"]!.GetValue<bool>(),
                    "the migrator turned off " + key + ", which the operator had left on");
        }

        // ── 5. A panel the operator edited is left exactly as it is ───────────────────────

        [Fact]
        public void A_panel_the_operator_edited_is_not_touched()
        {
            const string editedKey = "live/live.blocking";

            var installed = JsonNode.Parse(InstalledJson())!.AsObject();
            var edited = PanelsOf(installed.ToJsonString())[editedKey];
            Mutate(installed, editedKey, p => p["height"] = 999);

            var ok = DashboardConfigMigrator.TryRepairSupersededPanels(
                installed.ToJsonString(), ShippedJson(), SupersededJson(), out var merged, out var repaired);

            Assert.True(ok);   // the other eleven still repair
            Assert.DoesNotContain(Reported(editedKey), repaired);
            Assert.Equal(Keys.Length - 1, repaired.Count);

            var after = PanelsOf(merged!)[editedKey];
            Assert.Equal(999, after["height"]!.GetValue<int>());
            Assert.Equal(
                edited["query"]!["sqlServer"]!.GetValue<string>(),
                after["query"]!["sqlServer"]!.GetValue<string>());
        }

        // ── 6. Running it twice changes nothing the second time ──────────────────────────

        [Fact]
        public void The_repair_is_idempotent()
        {
            Assert.True(DashboardConfigMigrator.TryRepairSupersededPanels(
                InstalledJson(), ShippedJson(), SupersededJson(), out var merged, out _));

            var again = DashboardConfigMigrator.TryRepairSupersededPanels(
                merged!, ShippedJson(), SupersededJson(), out _, out _);

            Assert.False(again,
                "a second pass repaired something again, so a re-based install is still matching a "
                + "superseded body and would be rewritten on every start.");
        }
    }
}
