// In the name of God, the Merciful, the Compassionate

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Logging.Abstractions;
using SQLTriage.Data;
using SQLTriage.Data.Models;
using Xunit;

namespace SQLTriage.Tests
{
    /// <summary>
    /// THE INVARIANT: a panel fix reaches an install whose dashboards were SAVED FROM THE APP, and a
    /// panel an operator edited is still never re-based.
    ///
    /// <para>WHAT WAS WRONG (lane migrator-saved-shape, 2026-09-25). <c>DashboardConfigService.Save()</c>
    /// re-serialises the whole file through the typed model, so after any edit in the app every panel
    /// carries every property the model declares, nulls included. The superseded catalogue holds the
    /// SPARSE shipped bodies. The migrator compared the two as JSON, so a present-at-default property
    /// on one side and an absent one on the other never matched: an app-saved install received no
    /// panel fix at all. The match now reads both sides through the app's model
    /// (<see cref="DashboardConfigMigrator.MatchKey"/>).</para>
    ///
    /// <para>HOW THE SAVED SHAPE IS MADE. By the REAL save serializer, never by hand: a config is read
    /// into <see cref="DashboardConfigRoot"/> with <see cref="DashboardConfigService.SerializerOptions"/>
    /// and rendered with <see cref="DashboardConfigService.SerializeConfig"/>, the function
    /// <c>Save()</c> calls. Every builder of a saved-shape base asserts, per panel, that it carries as
    /// many properties as the serializer's own type info declares for <see cref="PanelDefinition"/>,
    /// BEFORE any per-case edit, so a change to the shared options that stops writing nulls goes red
    /// here rather than silently turning these tests into sparse-shape tests.</para>
    /// </summary>
    public sealed class DashboardConfigMigratorSavedShapeTests : IDisposable
    {
        private readonly string _dir = Path.Combine(
            Path.GetTempPath(), "sqlt-savedshape-" + Guid.NewGuid().ToString("N")[..10]);

        public DashboardConfigMigratorSavedShapeTests() => Directory.CreateDirectory(_dir);

        public void Dispose()
        {
            try { if (Directory.Exists(_dir)) Directory.Delete(_dir, recursive: true); } catch { /* best effort */ }
            GC.SuppressFinalize(this);
        }

        // ── Fixtures, all derived from the embedded catalogues ──────────────────────────────

        /// <summary>One catalogue entry. <see cref="TargetId"/> is the id of the shipped panel the entry
        /// re-bases onto: its <c>shippedPanelId</c> when the shipped file renamed the panel (lane
        /// crossdash-panel-id-collision), else its own <see cref="PanelId"/>. Look the installed panel up
        /// by PanelId before a re-base and by TargetId after one.</summary>
        private sealed record Entry(string DashboardId, string PanelId, JsonObject Body, string TargetId)
        {
            public string Key => DashboardId + "␟" + PanelId;
        }

        private static string ShippedJson => DashboardConfigMigrator.ReadShippedDefaults()!;
        private static string SupersededJson => DashboardConfigMigrator.ReadSupersededBodies()!;

        /// <summary>Every superseded entry, enumerated from the embedded catalogue by JSON parse.</summary>
        private static List<Entry> Catalogue()
        {
            var root = JsonNode.Parse(SupersededJson)!.AsObject();
            var list = root["supersededPanels"]!.AsArray()
                .Select(e => new Entry(
                    (string)e!["dashboardId"]!,
                    (string)e["panelId"]!,
                    e["panel"]!.AsObject().DeepClone().AsObject(),
                    (string?)e["shippedPanelId"] ?? (string)e["panelId"]!))
                .ToList();
            Assert.NotEmpty(list);
            return list;
        }

        /// <summary>One body per dashboardId/panelId, first in catalogue order.</summary>
        private static List<Entry> OnePerKey() =>
            Catalogue().GroupBy(e => e.Key, StringComparer.OrdinalIgnoreCase).Select(g => g.First()).ToList();

        private static JsonObject? FindPanel(JsonObject root, string dashboardId, string panelId)
        {
            foreach (var d in root["dashboards"]!.AsArray())
            {
                if (d is not JsonObject dashboard) continue;
                if (!string.Equals((string?)dashboard["id"], dashboardId, StringComparison.OrdinalIgnoreCase)) continue;
                foreach (var p in DashboardConfigMigrator.EnumerateDashboardPanels(dashboard))
                    if (string.Equals((string?)p["id"], panelId, StringComparison.OrdinalIgnoreCase))
                        return p;
            }
            return null;
        }

        private static JsonObject ShippedPanel(string dashboardId, string panelId)
        {
            var panel = FindPanel(JsonNode.Parse(ShippedJson)!.AsObject(), dashboardId, panelId);
            Assert.True(panel is not null, $"the shipped config defines no {dashboardId}/{panelId}");
            return panel!;
        }

        /// <summary>A config in the sparse shipped shape holding exactly these panels, grouped into one
        /// dashboard per dashboardId in first-seen order.</summary>
        private static string SparseConfig(IEnumerable<Entry> entries)
        {
            var dashboards = new JsonArray();
            foreach (var group in entries.GroupBy(e => e.DashboardId, StringComparer.OrdinalIgnoreCase))
            {
                var panels = new JsonArray();
                foreach (var e in group) panels.Add(e.Body.DeepClone());
                dashboards.Add(new JsonObject { ["id"] = group.Key, ["panels"] = panels });
            }
            return new JsonObject { ["dashboards"] = dashboards }.ToJsonString();
        }

        /// <summary>How many properties the save serializer writes for one panel, from its own type info.</summary>
        private static int PanelPropertyCount =>
            DashboardConfigService.SerializerOptions.GetTypeInfo(typeof(PanelDefinition)).Properties.Count;

        /// <summary>Renders a config the way <c>Save()</c> writes it, and asserts the result really is
        /// the app-saved shape: every panel carries every property the model declares.</summary>
        private static string SavedShape(string configJson)
        {
            var model = JsonSerializer.Deserialize<DashboardConfigRoot>(configJson, DashboardConfigService.SerializerOptions)!;
            var saved = DashboardConfigService.SerializeConfig(model);
            AssertSavedShape(saved);
            return saved;
        }

        private static void AssertSavedShape(string savedJson)
        {
            var expected = PanelPropertyCount;
            var root = JsonNode.Parse(savedJson)!.AsObject();
            var panels = root["dashboards"]!.AsArray()
                .SelectMany(d => DashboardConfigMigrator.EnumerateDashboardPanels(d!.AsObject()))
                .ToList();
            Assert.NotEmpty(panels);
            foreach (var p in panels)
                Assert.True(p.Count == expected,
                    $"saved-shape precondition: panel {(string?)p["id"]} carries {p.Count} properties, the save "
                    + $"serializer declares {expected}. The fixture is no longer the app-saved shape.");
        }

        private static bool Repair(string installed, out string? merged, out IReadOnlyList<string> repaired) =>
            DashboardConfigMigrator.TryRepairSupersededPanels(installed, ShippedJson, SupersededJson, out merged, out repaired);

        // ── 1. the census, both shapes ───────────────────────────────────────────────────────

        /// <summary>
        /// Every superseded entry (not one per key: each generation), ALONE in its own config, re-bases
        /// to the current shipped body from the sparse catalogue shape AND from the app-saved shape. The
        /// sparse half goes red if the installed-side key stops reading sparse bodies; the saved half goes
        /// red if either side stops reading through the model.
        /// </summary>
        [Fact]
        public void Every_superseded_body_rebases_from_the_app_saved_shape()
        {
            var failures = new List<string>();
            var entries = Catalogue();

            foreach (var entry in entries)
            {
                var sparse = SparseConfig(new[] { entry });
                foreach (var (shape, installed) in new[] { ("sparse", sparse), ("saved", SavedShape(sparse)) })
                {
                    if (!Repair(installed, out var merged, out var repaired) || merged is null)
                    {
                        failures.Add($"{shape} {entry.Key}: not re-based");
                        continue;
                    }
                    if (repaired.Count != 1 || !string.Equals(repaired[0], entry.Key, StringComparison.OrdinalIgnoreCase))
                        failures.Add($"{shape} {entry.Key}: re-based [{string.Join(", ", repaired)}]");

                    var after = FindPanel(JsonNode.Parse(merged)!.AsObject(), entry.DashboardId, entry.TargetId)!;
                    if (DashboardConfigMigrator.CanonicalPanel(after)
                        != DashboardConfigMigrator.CanonicalPanel(ShippedPanel(entry.DashboardId, entry.TargetId)))
                        failures.Add($"{shape} {entry.Key}: re-based to something other than the current shipped body");
                }
            }

            Assert.True(failures.Count == 0,
                $"{failures.Count} of {entries.Count * 2} entry-shape runs failed:\n" + string.Join("\n", failures));
        }

        // ── 2. the edit survives ─────────────────────────────────────────────────────────────

        /// <summary>A saved-shape entry to edit: the first catalogue entry whose saved panel leaves each
        /// field test 2 edits at a value the edit moves it away from.</summary>
        private static (Entry Entry, string SavedConfig) EditableBase()
        {
            foreach (var entry in OnePerKey())
            {
                var saved = SavedShape(SparseConfig(new[] { entry }));
                var p = FindPanel(JsonNode.Parse(saved)!.AsObject(), entry.DashboardId, entry.PanelId)!;
                if (p["requiresDatabase"] is null
                    && p["retainHistory"]!.GetValue<bool>() == false
                    && p["dataGridColumns"] is null
                    && !string.IsNullOrEmpty((string?)p["query"]!["sqlServer"]))
                    return (entry, saved);
            }
            throw new InvalidOperationException("no catalogue entry fits the edit fixture's preconditions");
        }

        [Theory]
        [InlineData("query.sqlServer")]
        [InlineData("title")]
        [InlineData("description")]
        [InlineData("height")]
        [InlineData("layout.order")]
        [InlineData("layout.column")]
        [InlineData("retainHistory")]
        [InlineData("valueFormat")]
        [InlineData("requiresDatabase")]
        [InlineData("dataGridColumns")]
        [InlineData("colorThresholds")]
        public void A_saved_panel_the_operator_edited_is_left_exactly_as_it_is(string field)
        {
            var (entry, saved) = EditableBase();
            Assert.True(Repair(saved, out _, out _), $"control: the unedited saved {entry.Key} must re-base");

            var root = JsonNode.Parse(saved)!.AsObject();
            var p = FindPanel(root, entry.DashboardId, entry.PanelId)!;
            switch (field)
            {
                case "query.sqlServer": p["query"]!["sqlServer"] = (string)p["query"]!["sqlServer"]! + " "; break;
                case "title": p["title"] = (string?)p["title"] + " (edited)"; break;
                case "description": p["description"] = (string?)p["description"] + " (edited)"; break;
                case "height": p["height"] = p["height"]!.GetValue<int>() + 1; break;
                case "layout.order": p["layout"]!["order"] = p["layout"]!["order"]!.GetValue<int>() + 1; break;
                case "layout.column": p["layout"]!["column"] = p["layout"]!["column"]!.GetValue<int>() == 1 ? 2 : 1; break;
                case "retainHistory": p["retainHistory"] = true; break;
                case "valueFormat":
                    Assert.NotEqual("0.###", (string?)p["valueFormat"]);
                    p["valueFormat"] = "0.###";
                    break;
                // "" is distinct from null: it opts the panel OUT of the dashboard's database gate
                // (PanelDefinition.RequiresDatabase), so it is an edit, not a spelling of the default.
                case "requiresDatabase": p["requiresDatabase"] = ""; break;
                case "dataGridColumns": p["dataGridColumns"] = new JsonArray(); break;
                case "colorThresholds":
                    p["colorThresholds"]!.AsArray().Add(new JsonObject
                    {
                        ["operator"] = ">=", ["value"] = 99, ["color"] = "#ff0000", ["label"] = "operator rule"
                    });
                    break;
                default: throw new ArgumentOutOfRangeException(nameof(field), field, null);
            }
            var edited = root.ToJsonString();
            Assert.NotEqual(JsonNode.Parse(saved)!.ToJsonString(), edited);   // the edit landed

            var ok = Repair(edited, out var merged, out var repaired);

            Assert.False(ok, $"{entry.Key} with {field} edited was re-based: [{string.Join(", ", repaired)}]");
            Assert.Null(merged);
        }

        // ── 3. a hand-added property blocks the match ────────────────────────────────────────

        [Theory]
        [InlineData("top")]
        [InlineData("nested")]
        public void A_hand_added_property_blocks_the_match(string where)
        {
            var entry = OnePerKey()[0];
            var saved = SavedShape(SparseConfig(new[] { entry }));
            Assert.True(Repair(saved, out _, out _), $"control: the unedited saved {entry.Key} must re-base");

            var root = JsonNode.Parse(saved)!.AsObject();
            var p = FindPanel(root, entry.DashboardId, entry.PanelId)!;
            if (where == "top") p["notes"] = "kept by the operator";
            else p["query"]!["comment"] = "kept by the operator";

            var ok = Repair(root.ToJsonString(), out var merged, out _);

            Assert.False(ok, $"{entry.Key} carrying a hand-added {where}-level property was re-based");
            Assert.Null(merged);
        }

        // ── 4. the enable toggle ─────────────────────────────────────────────────────────────

        [Fact]
        public void A_saved_panel_keeps_its_enabled_toggle()
        {
            var entry = OnePerKey()[0];
            var root = JsonNode.Parse(SavedShape(SparseConfig(new[] { entry })))!.AsObject();
            FindPanel(root, entry.DashboardId, entry.PanelId)!["enabled"] = false;

            Assert.True(Repair(root.ToJsonString(), out var merged, out var repaired));
            Assert.Equal(new[] { entry.Key }, repaired);
            var after = FindPanel(JsonNode.Parse(merged!)!.AsObject(), entry.DashboardId, entry.TargetId)!;
            Assert.False(after["enabled"]!.GetValue<bool>());
            Assert.Equal(
                DashboardConfigMigrator.CanonicalPanel(ShippedPanel(entry.DashboardId, entry.TargetId)),
                DashboardConfigMigrator.CanonicalPanel(after));
        }

        // ── 5. fail closed, and the rest still re-base ───────────────────────────────────────

        /// <summary>
        /// Both bad panels carry a REGISTERED superseded dashboardId/panelId, so the matcher reaches the
        /// key for them (an unregistered id is skipped before the key is ever taken, and this could not
        /// go red). Calls the pure half, which has no catch of its own: an exception out of the key would
        /// reach this test.
        /// </summary>
        [Fact]
        public void A_panel_the_model_cannot_read_is_skipped_and_the_rest_still_rebase()
        {
            var three = OnePerKey().Take(3).ToList();
            Assert.Equal(3, three.Count);
            var root = JsonNode.Parse(SavedShape(SparseConfig(three)))!.AsObject();

            var typeError = FindPanel(root, three[0].DashboardId, three[0].PanelId)!;
            var nullValue = FindPanel(root, three[1].DashboardId, three[1].PanelId)!;
            typeError["height"] = "abc";
            nullValue["height"] = null;
            var typeErrorBefore = typeError.ToJsonString();
            var nullValueBefore = nullValue.ToJsonString();

            var ok = Repair(root.ToJsonString(), out var merged, out var repaired);

            Assert.True(ok);
            Assert.Equal(new[] { three[2].Key }, repaired);
            var after = JsonNode.Parse(merged!)!.AsObject();
            Assert.Equal(typeErrorBefore, FindPanel(after, three[0].DashboardId, three[0].PanelId)!.ToJsonString());
            Assert.Equal(nullValueBefore, FindPanel(after, three[1].DashboardId, three[1].PanelId)!.ToJsonString());
        }

        // ── 6. the catalogue census: every body keyed, none equal to its current body ─────────

        [Fact]
        public void Every_catalogue_body_has_a_match_key_and_none_matches_its_current_shipped_panel()
        {
            var failures = new List<string>();
            var entries = Catalogue();

            foreach (var entry in entries)
            {
                var key = DashboardConfigMigrator.MatchKey(entry.Body);
                if (key is null) { failures.Add($"superseded {entry.Key}: no match key"); continue; }
                var shippedKey = DashboardConfigMigrator.MatchKey(ShippedPanel(entry.DashboardId, entry.TargetId));
                if (key == shippedKey)
                    failures.Add($"superseded {entry.Key}: same key as the current shipped body, so every start would rewrite it");
            }

            var shippedPanels = JsonNode.Parse(ShippedJson)!.AsObject()["dashboards"]!.AsArray()
                .SelectMany(d => DashboardConfigMigrator.EnumerateDashboardPanels(d!.AsObject())
                    .Select(p => ((string?)d!["id"], p)))
                .ToList();
            Assert.NotEmpty(shippedPanels);
            foreach (var (dashboardId, panel) in shippedPanels)
                if (DashboardConfigMigrator.MatchKey(panel) is null)
                    failures.Add($"shipped {dashboardId}/{(string?)panel["id"]}: no match key");

            Assert.True(failures.Count == 0,
                $"{failures.Count} failures over {entries.Count} superseded entries and {shippedPanels.Count} shipped panels:\n"
                + string.Join("\n", failures));
        }

        // ── 7. the real startup path ─────────────────────────────────────────────────────────

        /// <summary>
        /// The FULL embedded shipped config (all its dashboards, so <c>Load()</c>'s
        /// <c>PatchMissingDashboards</c> finds nothing missing and does not save), with one superseded
        /// body substituted for every registered key but one, and that one substituted AND edited by the
        /// operator, rendered by the real save serializer and opened through the internal disk constructor
        /// (the production order: migrator, then load).
        /// </summary>
        [Fact]
        public void A_saved_config_is_rebased_through_the_real_startup_path()
        {
            var keys = OnePerKey();
            var substituted = keys.Take(keys.Count - 1).ToList();
            var edited = keys[^1];

            var root = JsonNode.Parse(ShippedJson)!.AsObject();
            foreach (var entry in keys)
            {
                var body = entry.Body.DeepClone().AsObject();
                if (entry == edited) body["title"] = "OPERATOR EDITED THIS PANEL";
                var target = FindPanel(root, entry.DashboardId, entry.TargetId);
                Assert.True(target is not null, $"the shipped config has no {entry.Key} to substitute");
                var array = (JsonArray)target!.Parent!;
                array[array.IndexOf(target)] = body;
            }
            var saved = SavedShape(root.ToJsonString());

            var configPath = Path.Combine(_dir, "dashboard-config.json");
            var backupPath = Path.Combine(_dir, "dashboard-config.backup.json");
            File.WriteAllText(configPath, saved, new UTF8Encoding(false));
            var sentinel = Encoding.UTF8.GetBytes("backup sentinel: Save() would overwrite this");
            File.WriteAllBytes(backupPath, sentinel);

            var editedBefore = DashboardConfigMigrator.CanonicalNode(
                FindPanel(JsonNode.Parse(saved)!.AsObject(), edited.DashboardId, edited.PanelId));

            var svc = new DashboardConfigService(
                NullLogger<DashboardConfigService>.Instance, configPath, backupPath, watchForChanges: false);

            var after = JsonNode.Parse(File.ReadAllText(configPath))!.AsObject();
            foreach (var entry in substituted)
            {
                var shipped = ShippedPanel(entry.DashboardId, entry.TargetId);
                Assert.Equal(DashboardConfigMigrator.MatchKey(shipped),
                    DashboardConfigMigrator.MatchKey(FindPanel(after, entry.DashboardId, entry.TargetId)!));

                var shippedModel = shipped.Deserialize<PanelDefinition>(DashboardConfigService.SerializerOptions)!;
                var served = svc.Config.Dashboards
                    .Single(d => string.Equals(d.Id, entry.DashboardId, StringComparison.OrdinalIgnoreCase))
                    .AllPanels()
                    .First(p => string.Equals(p.Id, entry.TargetId, StringComparison.OrdinalIgnoreCase));
                Assert.Equal(shippedModel.Title, served.Title);
                Assert.Equal(shippedModel.Description, served.Description);
                Assert.Equal(shippedModel.Query.SqlServer, served.Query.SqlServer);
            }
            Assert.Equal(editedBefore, DashboardConfigMigrator.CanonicalNode(
                FindPanel(after, edited.DashboardId, edited.PanelId)));
            Assert.Equal(sentinel, File.ReadAllBytes(backupPath));

            var bytesAfterFirst = File.ReadAllBytes(configPath);
            _ = new DashboardConfigService(
                NullLogger<DashboardConfigService>.Instance, configPath, backupPath, watchForChanges: false);

            Assert.Equal(bytesAfterFirst, File.ReadAllBytes(configPath));
            Assert.Equal(sentinel, File.ReadAllBytes(backupPath));
        }

        // ── 8. idempotent ────────────────────────────────────────────────────────────────────

        [Fact]
        public void Is_idempotent_on_a_saved_config()
        {
            var keys = OnePerKey();
            var saved = SavedShape(SparseConfig(keys));

            Assert.True(Repair(saved, out var merged, out var repaired));
            Assert.Equal(keys.Count, repaired.Count);
            Assert.False(Repair(merged!, out var second, out _));
            Assert.Null(second);
        }

        // ── 9. the app's own list edits do not block the fix ─────────────────────────────────

        /// <summary>
        /// Applies to the MODEL exactly what DynamicDashboard's edit handlers do (DashMoveUp's
        /// RemoveAt/Insert, DashDeletePanel's Remove, DashHandlePanelAdded's Add with a fresh id,
        /// DashTogglePanel's Enabled flip), then renders with the save serializer. Every remaining
        /// superseded panel still re-bases, and the toggled one stays off.
        /// </summary>
        [Fact]
        public void Reordering_adding_removing_and_toggling_panels_does_not_block_the_fix()
        {
            var keys = OnePerKey();
            var model = JsonSerializer.Deserialize<DashboardConfigRoot>(
                SparseConfig(keys), DashboardConfigService.SerializerOptions)!;

            var dashboard = model.Dashboards.FirstOrDefault(d => d.Panels.Count >= 3);
            Assert.True(dashboard is not null, "no dashboard in the catalogue carries three superseded panels");
            var panels = dashboard!.Panels;

            var moved = panels[1];                       // DashMoveUp
            panels.RemoveAt(1);
            panels.Insert(0, moved);

            var removed = panels[^1];                    // DashDeletePanel
            panels.Remove(removed);

            panels.Add(new PanelDefinition             // DashHandlePanelAdded
            {
                Id = Guid.NewGuid().ToString("N")[..8],
                Title = "Added by the operator",
                Layout = new PanelLayout { Column = 1, Order = panels.Count }
            });

            var toggled = panels.First(p => p != moved && p.Enabled && keys.Any(k =>
                string.Equals(k.DashboardId, dashboard.Id, StringComparison.OrdinalIgnoreCase)
                && string.Equals(k.PanelId, p.Id, StringComparison.OrdinalIgnoreCase)));
            toggled.Enabled = !toggled.Enabled;          // DashTogglePanel
            Assert.False(toggled.Enabled);

            var saved = DashboardConfigService.SerializeConfig(model);
            AssertSavedShape(saved);

            Assert.True(Repair(saved, out var merged, out var repaired));
            var expected = keys
                .Where(k => !(string.Equals(k.DashboardId, dashboard.Id, StringComparison.OrdinalIgnoreCase)
                              && string.Equals(k.PanelId, removed.Id, StringComparison.OrdinalIgnoreCase)))
                .Select(k => k.Key)
                .OrderBy(k => k, StringComparer.Ordinal)
                .ToList();
            Assert.Equal(expected, repaired.OrderBy(k => k, StringComparer.Ordinal).ToList());

            var after = FindPanel(JsonNode.Parse(merged!)!.AsObject(), dashboard.Id, toggled.Id)!;
            Assert.False(after["enabled"]!.GetValue<bool>());
        }
    }
}
