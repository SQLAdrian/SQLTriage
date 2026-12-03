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
    /// The delivery half of sweep 2's caption set: <c>correlation/queryperf.wait_stats</c> (C23),
    /// <c>correlation/queryperf.plan_cache</c> (NEW-wp1-plancache) and <c>memory/pmemory.memory_stats</c>
    /// (C24), three panels whose description named a measurement or a source their query does not take.
    /// Editing <c>Config/dashboard-config.json</c> reaches FRESH installs only (see
    /// <see cref="DashboardConfigMigratorCluster3Tests"/> for the three mechanisms that protect an
    /// installed copy), so each correction is registered in the superseded set, and that registration
    /// is what these tests hold.
    ///
    /// <para>C23 IS THE REASON THIS CLASS EXISTS. Its shipped caption was fixed by 6ab1957 with no
    /// superseded entry, so the fix reached fresh installs and no existing one. The same test shape that
    /// would have caught that is here for all three keys.</para>
    ///
    /// <para>TWO GENERATIONS. The fixture <c>prelane-cluster4-panels-3d14feb.json</c> holds five bodies
    /// read out of git, grouped as two installed configs: <c>60e18cb</c>, what every tagged release from
    /// v0.85.3 to v0.98.0-build3899 shipped (all three keys), and <c>8f3b30f</c>, v0.85.2-build1046 (the
    /// two correlation keys; that release filed memory_stats under dashboard <c>pmemory_analysis</c>, a
    /// key the shipped file no longer has). <c>DashboardConfigMigratorTests.Every_superseded_panel_rebases_to_a_current_shipped_body</c>
    /// replays ONE body per key, so the older generation is exercised only here. Every test runs the
    /// real migrator against the real EMBEDDED catalogues, so a registration present in the working
    /// tree and absent from the shipped binary cannot pass.</para>
    /// </summary>
    public class DashboardConfigMigratorCluster4Tests
    {
        private static readonly IReadOnlyDictionary<string, string[]> KeysByGeneration =
            new Dictionary<string, string[]>(StringComparer.Ordinal)
            {
                ["60e18cb"] = new[]
                {
                    "correlation/queryperf.wait_stats",
                    "correlation/queryperf.plan_cache",
                    "memory/pmemory.memory_stats",
                },
                ["8f3b30f"] = new[]
                {
                    "correlation/queryperf.wait_stats",
                    "correlation/queryperf.plan_cache",
                },
            };

        public static TheoryData<string> Generations()
        {
            var data = new TheoryData<string>();
            foreach (var g in KeysByGeneration.Keys) data.Add(g);
            return data;
        }

        public static TheoryData<string, string> Bodies()
        {
            var data = new TheoryData<string, string>();
            foreach (var (g, keys) in KeysByGeneration)
                foreach (var k in keys) data.Add(g, k);
            return data;
        }

        private static string RepoRoot() => RawPassedScan.RepoRoot().FullName;

        private static JsonObject Fixture() =>
            JsonNode.Parse(File.ReadAllText(Path.Combine(RepoRoot(), "Tests", "SQLTriage.Tests", "Fixtures",
                "prelane-cluster4-panels-3d14feb.json")))!.AsObject();

        /// <summary>One generation as an installed config. Asserts the fixture holds exactly the keys
        /// this class expects for it, so a fixture that lost a body cannot shrink a theory to nothing.</summary>
        private static string InstalledJson(string generation)
        {
            var installed = Fixture()["generations"]![generation]!.AsObject();
            Assert.Equal(
                KeysByGeneration[generation].OrderBy(k => k, StringComparer.Ordinal),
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
                if (dashboard["panels"] is JsonArray flat)
                    foreach (var p in flat) yield return (dashboardId, p!.AsObject());
                if (dashboard["tabs"] is JsonArray tabs)
                    foreach (var tab in tabs)
                        if (tab!.AsObject()["panels"] is JsonArray tabPanels)
                            foreach (var p in tabPanels) yield return (dashboardId, p!.AsObject());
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

        // ── 1. The fixture is genuinely the OLD text, not a copy of the new ────────────────

        [Theory]
        [MemberData(nameof(Bodies))]
        public void The_fixture_holds_the_pre_fix_body_and_the_shipped_file_no_longer_does(string generation, string key)
        {
            var before = PanelsOf(InstalledJson(generation))[key];
            var after = PanelsOf(ShippedJson())[key];

            Assert.NotEqual(
                DashboardConfigMigrator.CanonicalPanel(before),
                DashboardConfigMigrator.CanonicalPanel(after));

            // All five corrections are to the description. A fixture that had drifted into agreement
            // with the shipped file would make every other test here pass while proving nothing.
            Assert.NotEqual(
                before["description"]?.GetValue<string>(),
                after["description"]?.GetValue<string>());
        }

        // ── 2. The registration matches, exactly ──────────────────────────────────────────

        [Theory]
        [MemberData(nameof(Bodies))]
        public void The_prefix_body_is_registered_in_the_embedded_superseded_set(string generation, string key)
        {
            var parts = key.Split('/', 2);
            var wanted = DashboardConfigMigrator.CanonicalPanel(PanelsOf(InstalledJson(generation))[key]);

            var registered = JsonNode.Parse(SupersededJson())!.AsObject()["supersededPanels"]!.AsArray()
                .Select(e => e!.AsObject())
                .Where(e => e["dashboardId"]?.GetValue<string>() == parts[0]
                            && e["panelId"]?.GetValue<string>() == parts[1])
                .Select(e => DashboardConfigMigrator.CanonicalPanel(e["panel"]!.AsObject()))
                .ToList();

            Assert.True(registered.Count > 0,
                key + " has no superseded entry at all, so its correction reaches fresh installs only.");

            Assert.True(registered.Contains(wanted),
                key + " has " + registered.Count + " superseded entr(ies) but none of them is the " + generation
                    + " body. The migrator matches on an exact canonical form and silently skips what it "
                    + "does not recognise, so a near-miss here is indistinguishable from no registration.");
        }

        // ── 3. End to end: an install carrying the old bodies is actually re-based ─────────

        [Theory]
        [MemberData(nameof(Generations))]
        public void An_install_still_carrying_the_prefix_panels_is_rebased_onto_the_shipped_ones(string generation)
        {
            var keys = KeysByGeneration[generation];

            var ok = DashboardConfigMigrator.TryRepairSupersededPanels(
                InstalledJson(generation), ShippedJson(), SupersededJson(), out var merged, out var repaired);

            Assert.True(ok, "the migrator repaired nothing in the " + generation + " generation");
            Assert.NotNull(merged);
            Assert.Equal(keys.Length, repaired.Count);
            foreach (var key in keys)
                Assert.Contains(Reported(key), repaired);

            var after = PanelsOf(merged!);
            var shipped = PanelsOf(ShippedJson());
            foreach (var key in keys)
                Assert.Equal(
                    DashboardConfigMigrator.CanonicalPanel(shipped[key]),
                    DashboardConfigMigrator.CanonicalPanel(after[key]));
        }

        // ── 4. The operator's own toggle survives the repair ──────────────────────────────

        [Theory]
        [MemberData(nameof(Generations))]
        public void A_repair_preserves_the_operators_enable_toggle_in_both_directions(string generation)
        {
            var keys = KeysByGeneration[generation];
            var shipped = PanelsOf(ShippedJson());

            // Off where it ships on: all three ship enabled, which this asserts so the case stays meaningful.
            var installed = JsonNode.Parse(InstalledJson(generation))!.AsObject();
            foreach (var key in keys)
            {
                Assert.True(shipped[key]["enabled"]!.GetValue<bool>(), key + " no longer ships enabled");
                Mutate(installed, key, p => p["enabled"] = false);
            }

            Assert.True(DashboardConfigMigrator.TryRepairSupersededPanels(
                installed.ToJsonString(), ShippedJson(), SupersededJson(), out var merged, out _));
            var after = PanelsOf(merged!);
            foreach (var key in keys)
            {
                Assert.False(after[key]["enabled"]!.GetValue<bool>(),
                    "the migrator re-enabled " + key + ", which the operator had turned off");
                Assert.Equal(shipped[key]["description"]!.GetValue<string>(), after[key]["description"]!.GetValue<string>());
            }

            // On where it ships off. None of the three ships disabled, so this direction runs against a
            // copy of the shipped catalogue with them switched off: a re-base that copied the shipped
            // toggle would turn the operator's panels off here.
            var shippedOff = JsonNode.Parse(ShippedJson())!.AsObject();
            foreach (var key in keys) Mutate(shippedOff, key, p => p["enabled"] = false);

            var onInstalled = JsonNode.Parse(InstalledJson(generation))!.AsObject();
            foreach (var key in keys) Mutate(onInstalled, key, p => p["enabled"] = true);

            Assert.True(DashboardConfigMigrator.TryRepairSupersededPanels(
                onInstalled.ToJsonString(), shippedOff.ToJsonString(), SupersededJson(), out var mergedOn, out _));
            var afterOn = PanelsOf(mergedOn!);
            foreach (var key in keys)
            {
                Assert.True(afterOn[key]["enabled"]!.GetValue<bool>(),
                    "the migrator turned off " + key + ", which the operator had left on");
                Assert.Equal(shipped[key]["description"]!.GetValue<string>(), afterOn[key]["description"]!.GetValue<string>());
            }
        }

        // ── 5. A panel the operator edited is left exactly as it is ───────────────────────

        [Theory]
        [MemberData(nameof(Generations))]
        public void A_panel_the_operator_edited_is_not_touched(string generation)
        {
            const string editedKey = "correlation/queryperf.wait_stats";
            var keys = KeysByGeneration[generation];

            var installed = JsonNode.Parse(InstalledJson(generation))!.AsObject();
            var edited = PanelsOf(installed.ToJsonString())[editedKey];
            Mutate(installed, editedKey, p => p["height"] = 999);

            var ok = DashboardConfigMigrator.TryRepairSupersededPanels(
                installed.ToJsonString(), ShippedJson(), SupersededJson(), out var merged, out var repaired);

            Assert.True(ok);   // every other key in the generation still repairs
            Assert.DoesNotContain(Reported(editedKey), repaired);
            Assert.Equal(keys.Length - 1, repaired.Count);

            var after = PanelsOf(merged!)[editedKey];
            Assert.Equal(999, after["height"]!.GetValue<int>());
            Assert.Equal(
                edited["description"]!.GetValue<string>(),
                after["description"]!.GetValue<string>());
        }

        // ── 6. Running it twice changes nothing the second time ──────────────────────────

        [Theory]
        [MemberData(nameof(Generations))]
        public void The_repair_is_idempotent(string generation)
        {
            var ok = DashboardConfigMigrator.TryRepairSupersededPanels(
                InstalledJson(generation), ShippedJson(), SupersededJson(), out var merged, out _);
            Assert.True(ok);

            var again = DashboardConfigMigrator.TryRepairSupersededPanels(
                merged!, ShippedJson(), SupersededJson(), out _, out _);

            Assert.False(again,
                "a second pass repaired something again, so a re-based install is still matching a "
                + "superseded body and would be rewritten on every start.");
        }
    }
}
