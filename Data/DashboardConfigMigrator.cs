/* In the name of God, the Merciful, the Compassionate */

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using Microsoft.Extensions.Logging;
using SQLTriage.Data.Models;

namespace SQLTriage.Data
{
    /// <summary>
    /// Re-bases a panel in an INSTALLED dashboard-config.json to the shipped body, but ONLY when the
    /// installed panel equals, field for field as the app reads it and in every property except its
    /// <c>enabled</c> toggle, a panel body this product shipped and has since corrected. It carries a corrected panel to an
    /// existing install without touching a panel an operator has edited.
    ///
    /// <para>WHY THIS EXISTS. An upgraded install keeps its own Config/dashboard-config.json by four
    /// independent mechanisms — installer/SQLTriage.iss ships it <c>onlyifdoesntexist</c>;
    /// AutoUpdateService lists it in ProtectedConfigFiles and restores the operator's copy over the
    /// package's; tools/SQLTriageUpdater lists it in ProtectedConfig; and the service deploy script
    /// never copies the publish config folder. That is correct for the operator's enable/disable and
    /// layout edits, and wrong for a query the SOFTWARE shipped broken. The only prior merge path,
    /// DashboardConfigService.PatchMissingDashboards, adds a whole DASHBOARD absent by id from
    /// DefaultConfigGenerator's three generated dashboards — all three always already present — so it
    /// is a proved no-op on every real install and never reaches a single panel, description or query.
    /// A content-only fix to dashboard-config.json therefore reaches fresh installs alone. This closes
    /// that gap for the panels the honesty-hunt dashboards lane corrected. Same shape, same discipline
    /// as AlertDefinitionMigrator.RepairSupersededDefinitions and
    /// ScriptConfigurationMigrator.TryRepairSupersededOutputQueries.</para>
    ///
    /// <para>THE MATCH IS EXACT AND THE OPERATOR ALWAYS WINS. <see cref="SupersededResourceSuffix"/>
    /// embeds the exact pre-fix bodies of only the panels this lane changed (from the base the lane
    /// forked and from the real installed config on record, where they differ). A re-base fires for an
    /// installed panel only when its match key equals one of those superseded bodies' keys. The key
    /// (<see cref="MatchKey"/>) is the canonical form — every property but <c>enabled</c>, keys sorted,
    /// numbers normalised — taken AFTER reading the panel through the app's own model with the app's
    /// own serializer options, so a file the app re-saved (every property written, nulls included)
    /// matches the sparse body it was saved from. A property the model does not bind blocks the match.
    /// An operator who edited ANY of a panel's fields (its SQL, a threshold, a title, its layout), or
    /// added a property of their own, produces a key that matches nothing here and the panel is left
    /// exactly as they left it. The one field a match ignores, and a re-base
    /// preserves, is <c>enabled</c>: a panel the operator disabled is corrected in place and stays
    /// disabled.</para>
    ///
    /// <para>PANELS ARE NEVER ADDED, AND ONE KIND ONLY IS REMOVED. A panel absent from the installed file
    /// stays absent; a panel the lane did not change matches nothing in the superseded set and is never
    /// rewritten. The one removal is <see cref="TryDropDisabledDuplicatePanels"/>: a DISABLED panel whose
    /// id repeats an ENABLED panel's id on the SAME dashboard (SMALL-D6 = B, ruled by Adrian 2026-09-25,
    /// lane small-followups-0924). Every id-keyed cache keeps one copy per id, and the query cache keeps
    /// the LAST, so a disabled copy listed after the enabled one decided what the enabled panel ran. Two
    /// ENABLED copies are both kept, and a panel on another dashboard is never touched. Pinned by
    /// DashboardConfigMigratorTests.A_disabled_copy_of_an_enabled_panels_id_is_removed and its two
    /// siblings. Bringing a stock install wholesale up to the current catalogue would be a ruling, not
    /// a migration — this delivers a reviewed, enumerated set of corrections and nothing else.</para>
    ///
    /// <para>A RE-BASE CAN RENAME A PANEL, AND ONLY THIS WAY. A superseded entry may carry
    /// <c>shippedPanelId</c>; the re-base then gives the installed panel that id, from the shipped body it
    /// is re-based onto. It is the only case where a re-base changes a panel's identity. It exists for
    /// panels the shipped file renamed because another dashboard used the same id, where every id-keyed
    /// lookup kept one copy and the other panel ran its query (lane crossdash-panel-id-collision; the
    /// shipped ids are held unique by DashboardPanelIdUniquenessTests). The match is unchanged: the
    /// installed panel's dashboard, its OLD id and its match key. Every entry under one key names the same
    /// target. Guarded by DashboardConfigMigratorTests.A_renamed_panel_is_rekeyed_and_the_other_dashboards_copy_is_untouched
    /// and DashboardConfigMigratorTests.Every_entry_under_one_key_names_the_same_shipped_panel_id.</para>
    ///
    /// <para>ONE DASHBOARD-LEVEL FIELD, ON AN EXACT MATCH ONLY. A panel re-base never reaches a dashboard's
    /// own text, so a sentence the product shipped there and later corrected would stay on every upgraded
    /// install. <see cref="TryRepairSupersededDashboardDescriptions"/> replaces a dashboard's description
    /// only when the installed value equals, ordinal, an old shipped string registered for that dashboard id.
    /// Any other value is the operator's and is left alone. No other dashboard field is touched. Guarded by
    /// DashboardTextNamesNoRefreshCadenceTests.</para>
    ///
    /// <para>THE WHOLE FILE IS RE-SERIALISED when at least one panel is re-based — the same weaker
    /// promise AlertDefinitionMigrator makes, and for the same reason: DashboardConfigService.Save
    /// already rewrites this file end to end through the typed model on every operator edit, so a
    /// JsonNode round-trip that preserves every property (including any the model does not carry) is
    /// strictly safer than the app's own writer. It does not promise byte-identical whitespace, and it
    /// matches the file's existing line endings.</para>
    ///
    /// <para>AN UNREADABLE OR UNPARSEABLE STORE IS NEVER REPLACED WITH DEFAULTS (the config-store
    /// write-guard convention). Missing, unreadable, not a JSON object, or carrying no dashboards: it
    /// announces at Warning and returns having written nothing, and never throws — the caller is a
    /// constructor. A corrupt installed file is left for DashboardConfigService.Load to back up and
    /// report.</para>
    /// </summary>
    internal static class DashboardConfigMigrator
    {
        /// <summary>The corrected shipped config, embedded so the re-base has a source even though the
        /// installer keeps the operator's older copy on disk. SQLTriage.csproj embeds
        /// Config\dashboard-config.json; the name is resolved by suffix because MSBuild's logical-name
        /// mangling is an implementation detail.</summary>
        /// <remarks>internal since 2026-09-11: DashboardConfigService names it in the message it
        /// logs when the resource cannot be read, so the operator sees what was looked for.</remarks>
        internal const string ShippedResourceSuffix = "Config.dashboard-config.json";

        /// <summary>The pre-fix panel bodies this lane superseded, embedded from
        /// Config\dashboard-config.superseded.json.
        /// <para><b>INVARIANT (change 3301-signatures-fix, 2026-09-26): every non-current body any shipped build
        /// carried for a shipped dashboardId/panelId must be registered in that file</b>, unless its
        /// <see cref="MatchKey"/> equals the current panel's. ShippedConfigBodyHistoryCensusTests enforces it
        /// from Tests/SQLTriage.Tests/Fixtures/shipped-config-body-history.json, and
        /// ShippedConfigBodyHistoryCensusTests.Generate_the_history_file_from_git rebuilds that file from
        /// git.</para></summary>
        private const string SupersededResourceSuffix = "Config.dashboard-config.superseded.json";
        private const string SupersededDescriptionsProperty = "supersededDashboardDescriptions";

        /// <summary>The one panel property a match ignores and a re-base preserves: the operator's
        /// enable/disable toggle. Everything else must match exactly for a re-base to fire, and
        /// everything else is replaced when it does.</summary>
        private const string EnabledProperty = "enabled";

        private static readonly JsonNodeOptions NodeOptions = new()
        {
            // The reader that consumes this file (DashboardConfigService.SerializerOptions) is
            // case-insensitive, so the lookups here match it.
            PropertyNameCaseInsensitive = true
        };

        private static readonly JsonDocumentOptions DocumentOptions = new()
        {
            // The safe direction: a commented or trailing-comma file is announced and left as it is
            // rather than silently re-serialised without its comments.
            CommentHandling = JsonCommentHandling.Disallow,
            AllowTrailingCommas = false
        };

        private static readonly JsonSerializerOptions WriteOptions = new() { WriteIndented = true };

        // ── Embedded-resource readers ───────────────────────────────────────────────────────

        internal static byte[]? ReadResourceBytes(string suffix)
        {
            var asm = Assembly.GetExecutingAssembly();
            var name = asm.GetManifestResourceNames()
                .FirstOrDefault(n => n.EndsWith(suffix, StringComparison.OrdinalIgnoreCase));
            if (name is null) return null;

            using var stream = asm.GetManifestResourceStream(name);
            if (stream is null) return null;

            using var buffer = new MemoryStream();
            stream.CopyTo(buffer);
            return buffer.ToArray();
        }

        internal static string? ReadResourceText(string suffix)
        {
            var bytes = ReadResourceBytes(suffix);
            if (bytes is null) return null;
            var text = new UTF8Encoding(false).GetString(bytes);
            return text.Length > 0 && text[0] == '\uFEFF' ? text.Substring(1) : text;
        }

        internal static string? ReadShippedDefaults() => ReadResourceText(ShippedResourceSuffix);

        internal static string? ReadSupersededBodies() => ReadResourceText(SupersededResourceSuffix);

        // ── The pure half ───────────────────────────────────────────────────────────────────

        /// <summary>
        /// Re-bases every installed panel whose canonical body (ignoring <c>enabled</c>) matches a
        /// superseded body for its dashboard+panel id, replacing all of its properties except
        /// <c>enabled</c> with the shipped body's: the shipped panel of the same id, or of the entry's
        /// <c>shippedPanelId</c> when the shipped file renamed it. Reports what it changed as "dashboardId/panelId".
        /// Returns false, with <paramref name="mergedJson"/> null, when nothing matched OR any input
        /// is not a usable config document — the caller writes only on true.
        /// </summary>
        internal static bool TryRepairSupersededPanels(
            string installedJson,
            string shippedJson,
            string supersededJson,
            out string? mergedJson,
            out IReadOnlyList<string> repaired)
        {
            mergedJson = null;
            repaired = Array.Empty<string>();

            var installedRoot = ParseObject(installedJson);
            var shippedRoot = ParseObject(shippedJson);
            if (installedRoot is null || shippedRoot is null) return false;

            var superseded = BuildSupersededIndex(supersededJson, out var shippedIds);
            if (superseded.Count == 0) return false;

            var shippedPanels = IndexShippedPanels(shippedRoot);
            if (shippedPanels.Count == 0) return false;

            var repairedKeys = new List<string>();

            foreach (var (dashboardId, panel) in EnumerateInstalledPanels(installedRoot))
            {
                var panelId = ReadString(panel, "id");
                if (panelId is null) continue;

                var key = PanelKey(dashboardId, panelId);
                if (!superseded.TryGetValue(key, out var oldBodies)) continue;
                var installedKey = MatchKey(panel);
                if (installedKey is null || !oldBodies.Contains(installedKey)) continue;   // edited, unreadable, or already current
                // The shipped panel to re-base onto: the same id, or the entry's shippedPanelId when the
                // shipped file renamed the panel (the one case where a re-base changes a panel's identity).
                var shippedKey = shippedIds.TryGetValue(key, out var shippedId) ? PanelKey(dashboardId, shippedId) : key;
                if (!shippedPanels.TryGetValue(shippedKey, out var shippedPanel)) continue; // shipped no longer defines it

                RebasePanel(panel, shippedPanel);
                repairedKeys.Add(key);
            }

            if (repairedKeys.Count == 0) return false;

            mergedJson = SerializeMatchingLineEndings(installedRoot, installedJson);
            repaired = repairedKeys;
            return true;
        }

        /// <summary>
        /// Replaces the description of every installed dashboard whose value equals, ordinal, an old shipped
        /// string registered in <c>supersededDashboardDescriptions</c> for that dashboard id, with the shipped
        /// dashboard's description. Any other value is the operator's and stays. Reports the dashboard ids it
        /// changed. Returns false, with <paramref name="mergedJson"/> null, when nothing matched or any input is
        /// not a usable config document, so a re-run over a corrected file is a no-op and the caller writes
        /// only on true.
        /// </summary>
        internal static bool TryRepairSupersededDashboardDescriptions(
            string installedJson,
            string shippedJson,
            string supersededJson,
            out string? mergedJson,
            out IReadOnlyList<string> repaired)
        {
            mergedJson = null;
            repaired = Array.Empty<string>();

            var installedRoot = ParseObject(installedJson);
            var shippedRoot = ParseObject(shippedJson);
            var supersededRoot = ParseObject(supersededJson);
            if (installedRoot is null || shippedRoot is null || supersededRoot is null) return false;

            if (!supersededRoot.TryGetPropertyValue(SupersededDescriptionsProperty, out var listNode) || listNode is not JsonArray list)
                return false;
            if (!installedRoot.TryGetPropertyValue("dashboards", out var installedNode) || installedNode is not JsonArray installedDashboards)
                return false;
            if (!shippedRoot.TryGetPropertyValue("dashboards", out var shippedNode) || shippedNode is not JsonArray shippedDashboards)
                return false;

            var superseded = new Dictionary<string, HashSet<string>>(StringComparer.OrdinalIgnoreCase);
            foreach (var entry in list.OfType<JsonObject>())
            {
                var dashboardId = ReadString(entry, "dashboardId");
                var description = ReadString(entry, "description");
                if (dashboardId is null || description is null) continue;
                if (!superseded.TryGetValue(dashboardId, out var oldDescriptions))
                    superseded[dashboardId] = oldDescriptions = new HashSet<string>(StringComparer.Ordinal);
                oldDescriptions.Add(description);
            }

            var repairedIds = new List<string>();
            foreach (var dashboard in installedDashboards.OfType<JsonObject>())
            {
                var dashboardId = ReadString(dashboard, "id");
                if (dashboardId is null || !superseded.TryGetValue(dashboardId, out var oldDescriptions)) continue;
                var installedDescription = ReadString(dashboard, "description");
                if (installedDescription is null || !oldDescriptions.Contains(installedDescription)) continue;   // the operator's, or already current

                var shippedDashboard = shippedDashboards.OfType<JsonObject>().FirstOrDefault(d =>
                    string.Equals(ReadString(d, "id"), dashboardId, StringComparison.OrdinalIgnoreCase));
                var shippedDescription = shippedDashboard is null ? null : ReadString(shippedDashboard, "description");
                if (shippedDescription is null || oldDescriptions.Contains(shippedDescription)) continue;   // shipped no longer defines a corrected one

                dashboard["description"] = shippedDescription;
                repairedIds.Add(dashboardId);
            }

            if (repairedIds.Count == 0) return false;

            mergedJson = SerializeMatchingLineEndings(installedRoot, installedJson);
            repaired = repairedIds;
            return true;
        }

        /// <summary>
        /// Renders <paramref name="root"/> indented, with the line endings <paramref name="installedJson"/>
        /// already uses.
        ///
        /// <para>System.Text.Json emits Environment.NewLine between tokens (CRLF on Windows), so this first
        /// collapses whatever the serializer produced to a bare LF, then matches the installed file's own
        /// line endings. Collapsing first is what keeps a CRLF install from being handed doubled CRs
        /// (<c>\r\r\n</c>) when the serializer already emitted CRLF — the defect fixed at 0848ec8. Raw CR/LF
        /// never appear inside a JSON string value (the serializer escapes them), so this only ever touches
        /// indentation breaks. Shared with <see cref="DashboardFactoryReset"/> so that fix cannot be
        /// re-broken by a second hand-written copy of the rule.</para>
        /// </summary>
        internal static string SerializeMatchingLineEndings(JsonObject root, string installedJson)
        {
            var text = root.ToJsonString(WriteOptions).Replace("\r\n", "\n", StringComparison.Ordinal);
            return installedJson.Contains("\r\n", StringComparison.Ordinal)
                ? text.Replace("\n", "\r\n", StringComparison.Ordinal)
                : text;
        }

        /// <summary>Replaces every property of <paramref name="installed"/> except <c>enabled</c> with
        /// the shipped panel's, preserving the operator's exact enable state (present-or-absent and
        /// value).</summary>
        private static void RebasePanel(JsonObject installed, JsonObject shipped)
        {
            var hadEnabled = installed.TryGetPropertyValue(EnabledProperty, out var enabledValue);
            var enabledClone = hadEnabled ? enabledValue?.DeepClone() : null;

            foreach (var propertyName in installed.Select(kv => kv.Key).ToList())
                installed.Remove(propertyName);

            foreach (var kv in shipped)
            {
                if (string.Equals(kv.Key, EnabledProperty, StringComparison.OrdinalIgnoreCase)) continue;
                installed[kv.Key] = kv.Value?.DeepClone();
            }

            if (hadEnabled)
                installed[EnabledProperty] = enabledClone;
        }

        // ── The IO half ─────────────────────────────────────────────────────────────────────

        /// <summary>
        /// Called from the loader before it reads the file. Announces and returns rather than throwing
        /// or overwriting; writes only when at least one panel was re-based, a dashboard description was
        /// corrected (<see cref="TryRepairSupersededDashboardDescriptions"/>) or a disabled duplicate copy
        /// was removed (<see cref="TryDropDisabledDuplicatePanels"/>), so a second run is a no-op.
        /// Returns the "dashboardId/panelId" list of panels re-based only; a removed copy is logged, not
        /// returned.
        /// </summary>
        internal static IReadOnlyList<string> RepairSupersededPanels(string configPath, ILogger logger)
        {
            try
            {
                if (!File.Exists(configPath)) return Array.Empty<string>();

                var shipped = ReadShippedDefaults();
                var superseded = ReadSupersededBodies();
                if (shipped is null || superseded is null)
                {
                    logger.LogWarning(
                        "The shipped dashboard config or its superseded-panel catalogue is not embedded in this build, so a panel this product shipped broken and has since corrected cannot be delivered to {Path}. The installed file is left exactly as it is",
                        configPath);
                    return Array.Empty<string>();
                }

                string installed;
                Encoding encoding;
                try
                {
                    using var reader = new StreamReader(
                        configPath, new UTF8Encoding(false), detectEncodingFromByteOrderMarks: true);
                    installed = reader.ReadToEnd();
                    encoding = reader.CurrentEncoding;
                }
                catch (Exception ex)
                {
                    logger.LogWarning(ex,
                        "Could not read {Path} to check it for superseded dashboard panels. It has NOT been replaced or rewritten - whatever is in it is still what runs",
                        configPath);
                    return Array.Empty<string>();
                }

                if (ParseObject(installed) is null)
                {
                    logger.LogWarning(
                        "{Path} is not a plain JSON object this migration can read, so a superseded panel cannot be re-based in it. It has NOT been replaced with the shipped defaults; DashboardConfigService.Load will back up and report a corrupt file",
                        configPath);
                    return Array.Empty<string>();
                }

                var rebased = TryRepairSupersededPanels(installed, shipped, superseded, out var merged, out var repaired)
                              && merged is not null;
                var afterPanels = rebased ? merged! : installed;
                var described = TryRepairSupersededDashboardDescriptions(afterPanels, shipped, superseded, out var withDescriptions, out var redescribed)
                                && withDescriptions is not null;
                var afterDescriptions = described ? withDescriptions! : afterPanels;
                var pruned = TryDropDisabledDuplicatePanels(afterDescriptions, out var withoutCopies, out var dropped)
                             && withoutCopies is not null;
                if (!rebased && !described && !pruned)
                    return Array.Empty<string>();

                File.WriteAllText(configPath, pruned ? withoutCopies! : afterDescriptions, encoding);

                if (described)
                    logger.LogInformation(
                        "Corrected the description of {Count} dashboard(s) in {Path}: {Dashboards}. Each equalled, exactly, a sentence this product shipped and has since corrected; a description an operator edited is left as it is",
                        redescribed.Count, configPath, string.Join(", ", redescribed));
                if (rebased)
                    logger.LogInformation(
                        "Re-based {Count} superseded dashboard panel(s) in {Path} to the shipped catalogue: {Panels}. Each matched, field for field as the app reads it, a panel this product shipped and has since corrected; a panel an operator has edited matches no shipped body and was left exactly as it is, and every enable/disable is preserved",
                        repaired.Count, configPath, string.Join(", ", repaired));
                if (pruned)
                    logger.LogInformation(
                        "Removed {Count} disabled duplicate dashboard panel(s) from {Path}: {Panels}. Each was a DISABLED panel with the same id as an ENABLED panel on the same dashboard; the enabled panel is kept as it was",
                        dropped.Count, configPath, string.Join(", ", dropped));

                return rebased ? repaired : Array.Empty<string>();
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex,
                    "Could not check {Path} for superseded dashboard panels. The installed file is unchanged",
                    configPath);
                return Array.Empty<string>();
            }
        }

        // ── Disabled duplicate copies (SMALL-D6 = B) ────────────────────────────────────────

        /// <summary>
        /// Removes every DISABLED panel whose id (OrdinalIgnoreCase) repeats an ENABLED panel's id on the
        /// SAME dashboard, across its flat panels and its tabs. The enabled copy, and a second ENABLED copy,
        /// are kept; copies that are all disabled are kept; nothing on another dashboard is touched. The
        /// repeats come from the ONE walk, <see cref="DashboardPanelIds.FindRepeatedIds"/>, run on each
        /// dashboard alone (so a cross-dashboard id, ruled or not, is never a candidate), over the file read
        /// through the app's own model and options. Reports "dashboardId/panelId" per copy removed. Returns
        /// false, with <paramref name="mergedJson"/> null, when nothing was removed or the file cannot be
        /// read through the model; a dashboard whose JSON and model walks do not pair up one to one is left
        /// alone. Pinned by DashboardConfigMigratorTests.A_disabled_copy_of_an_enabled_panels_id_is_removed,
        /// Two_enabled_copies_of_one_id_are_both_kept and A_disabled_panel_with_a_unique_id_is_kept.
        /// </summary>
        internal static bool TryDropDisabledDuplicatePanels(
            string installedJson,
            out string? mergedJson,
            out IReadOnlyList<string> dropped)
        {
            mergedJson = null;
            dropped = Array.Empty<string>();

            var root = ParseObject(installedJson);
            if (root is null) return false;
            if (!root.TryGetPropertyValue("dashboards", out var dashboardsNode) || dashboardsNode is not JsonArray dashboards)
                return false;

            DashboardConfigRoot? typed;
            try
            {
                typed = JsonSerializer.Deserialize<DashboardConfigRoot>(installedJson, DashboardConfigService.SerializerOptions);
            }
            catch (Exception)
            {
                return false;   // the app could not read it either; DashboardConfigService.Load reports that
            }
            if (typed?.Dashboards is null || typed.Dashboards.Count != dashboards.Count) return false;

            var removed = new List<string>();
            for (var d = 0; d < dashboards.Count; d++)
            {
                if (dashboards[d] is not JsonObject jsonDashboard || typed.Dashboards[d] is not { } dashboard) continue;

                var modelPanels = dashboard.AllPanels().ToList();
                var jsonPanels = EnumerateDashboardPanels(jsonDashboard).ToList();
                if (modelPanels.Count != jsonPanels.Count) continue;   // a non-object entry: the walks cannot be paired

                var toRemove = new List<JsonObject>();
                foreach (var repeat in DashboardPanelIds.FindRepeatedIds(new DashboardConfigRoot { Dashboards = { dashboard } }))
                {
                    var copies = repeat.Sites.Select(s => (Model: modelPanels[s.Index], Json: jsonPanels[s.Index])).ToList();
                    if (!copies.All(c => string.Equals(ReadString(c.Json, "id"), c.Model.Id, StringComparison.OrdinalIgnoreCase)))
                        continue;   // the pairing is not what it should be: touch nothing on this id
                    if (!copies.Any(c => c.Model.Enabled)) continue;

                    foreach (var copy in copies.Where(c => !c.Model.Enabled))
                    {
                        toRemove.Add(copy.Json);
                        removed.Add(dashboard.Id + "/" + copy.Model.Id);
                    }
                }

                foreach (var panel in toRemove)
                    (panel.Parent as JsonArray)?.Remove(panel);
            }

            if (removed.Count == 0) return false;

            mergedJson = SerializeMatchingLineEndings(root, installedJson);
            dropped = removed;
            return true;
        }

        // ── Indexing ────────────────────────────────────────────────────────────────────────

        /// <summary>The shipped (corrected) panel bodies keyed by dashboardId/panelId, walking both the
        /// flat panels list and every tab's panels.</summary>
        private static Dictionary<string, JsonObject> IndexShippedPanels(JsonObject shippedRoot)
        {
            var index = new Dictionary<string, JsonObject>(StringComparer.OrdinalIgnoreCase);
            foreach (var (dashboardId, panel) in EnumerateInstalledPanels(shippedRoot))
            {
                var panelId = ReadString(panel, "id");
                if (panelId is null) continue;
                var key = PanelKey(dashboardId, panelId);
                if (!index.ContainsKey(key)) index[key] = panel;   // first wins; duplicate ids are an authoring mistake
            }
            return index;
        }

        /// <summary>The superseded (pre-fix) bodies as a set of match keys (<see cref="MatchKey"/>) per
        /// dashboardId/panelId. A body with no key is a catalogue defect: it is left out, and
        /// DashboardConfigMigratorSavedShapeTests.Every_catalogue_body_has_a_match_key_and_none_matches_its_current_shipped_panel
        /// goes red on it. <paramref name="shippedIds"/> holds, per key, the <c>shippedPanelId</c> its entries
        /// name (the first one seen; DashboardConfigMigratorTests.Every_entry_under_one_key_names_the_same_shipped_panel_id
        /// holds them equal); a key with none re-bases onto the shipped panel of its own id.</summary>
        private static Dictionary<string, HashSet<string>> BuildSupersededIndex(string supersededJson, out Dictionary<string, string> shippedIds)
        {
            var index = new Dictionary<string, HashSet<string>>(StringComparer.OrdinalIgnoreCase);
            shippedIds = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            var root = ParseObject(supersededJson);
            if (root is null) return index;
            if (!root.TryGetPropertyValue("supersededPanels", out var listNode) || listNode is not JsonArray list)
                return index;

            foreach (var node in list)
            {
                if (node is not JsonObject entry) continue;
                var dashboardId = ReadString(entry, "dashboardId");
                var panelId = ReadString(entry, "panelId");
                if (dashboardId is null || panelId is null) continue;
                if (!entry.TryGetPropertyValue("panel", out var panelNode) || panelNode is not JsonObject panel) continue;

                var key = PanelKey(dashboardId, panelId);
                var shippedPanelId = ReadString(entry, "shippedPanelId");
                if (shippedPanelId is not null && !shippedIds.ContainsKey(key)) shippedIds[key] = shippedPanelId;
                if (!index.TryGetValue(key, out var set))
                {
                    set = new HashSet<string>(StringComparer.Ordinal);
                    index[key] = set;
                }
                var bodyKey = MatchKey(panel);
                if (bodyKey is not null) set.Add(bodyKey);
            }
            return index;
        }

        /// <summary>Every panel in the config, paired with the id of the dashboard that owns it, across
        /// the flat panels list and every tab's panels.</summary>
        private static IEnumerable<(string dashboardId, JsonObject panel)> EnumerateInstalledPanels(JsonObject root)
        {
            if (!root.TryGetPropertyValue("dashboards", out var dashboardsNode) || dashboardsNode is not JsonArray dashboards)
                yield break;

            foreach (var dashboardNode in dashboards)
            {
                if (dashboardNode is not JsonObject dashboard) continue;
                var dashboardId = ReadString(dashboard, "id") ?? "";

                foreach (var panel in EnumerateDashboardPanels(dashboard))
                    yield return (dashboardId, panel);
            }
        }

        /// <summary>Every panel one dashboard owns, across its flat <c>panels</c> list and every
        /// <c>tabs[].panels</c> entry. Shared with <see cref="DashboardFactoryReset"/> so "how many panels
        /// does this dashboard have" is answered by one walk, not two that can disagree.</summary>
        internal static IEnumerable<JsonObject> EnumerateDashboardPanels(JsonObject dashboard)
        {
            if (dashboard.TryGetPropertyValue("panels", out var panelsNode) && panelsNode is JsonArray panels)
                foreach (var p in panels)
                    if (p is JsonObject panel) yield return panel;

            if (dashboard.TryGetPropertyValue("tabs", out var tabsNode) && tabsNode is JsonArray tabs)
                foreach (var tabNode in tabs)
                    if (tabNode is JsonObject tab
                        && tab.TryGetPropertyValue("panels", out var tabPanelsNode)
                        && tabPanelsNode is JsonArray tabPanels)
                        foreach (var p in tabPanels)
                            if (p is JsonObject panel) yield return panel;
        }

        private static string PanelKey(string dashboardId, string panelId)
            => dashboardId + "␟" + panelId;   // unit separator: dashboard and panel ids can each carry dots

        // ── Canonical form ──────────────────────────────────────────────────────────────────

        /// <summary>The strict reader behind <see cref="MatchKey"/>: a COPY of the options the app loads
        /// and saves this file with (<see cref="DashboardConfigService.SerializerOptions"/>), built once
        /// from that shared instance so a change to it reaches both, plus one setting the app does not
        /// use: a property the model does not bind, at any depth, is an error rather than ignored.</summary>
        private static readonly JsonSerializerOptions MatchReadOptions =
            new(DashboardConfigService.SerializerOptions)
            {
                UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow
            };

        /// <summary>
        /// THE MATCH KEY, and the ONE comparison both sides of the migrator use: the installed panel in
        /// <see cref="TryRepairSupersededPanels"/> and every superseded body in
        /// <see cref="BuildSupersededIndex"/>. Never compare panels through a second copy of this.
        ///
        /// <para>HOW. The panel is read into <see cref="PanelDefinition"/> with
        /// <see cref="MatchReadOptions"/>, written back to a string with the options <c>Save()</c> writes
        /// with, re-parsed, and rendered by <see cref="CanonicalPanel"/> (so <c>enabled</c> is still the
        /// one field ignored). A sparse shipped body and the same panel after the app re-saved the whole
        /// file (every property written, nulls included) therefore give the same key.</para>
        ///
        /// <para>THE INVARIANTS, guarded by DashboardConfigMigratorSavedShapeTests.
        /// (1) A panel whose content an operator changed is never re-based: content is every value the
        /// app reads from the panel other than <c>enabled</c>, plus any property the app does not read at
        /// all, because a hand-added property fails the strict read. (2) A panel whose content equals a
        /// superseded shipped body is re-based whichever shape the file was written in. (3) No
        /// superseded body has the same key as the current shipped body for its panel, or every startup
        /// would rewrite the file. (4) Fail closed: a panel the model cannot read (a type error, a null
        /// in a value field, an unbound property) gets NO key (null) and is never re-based; this never
        /// throws, so the other panels still re-base.</para>
        ///
        /// <para>A match key widens today's matches and narrows them only for a panel the model cannot
        /// read that the old text comparison could match: <c>enabled</c> holding <c>null</c> or a string
        /// (the old comparison ignored <c>enabled</c>), or an integer field written with a decimal point
        /// (<c>"height": 250.0</c>, which the old number normalisation read as 250). Under the key such a
        /// panel is skipped (fail closed). <c>Load()</c> rejects such a file too.</para>
        /// </summary>
        internal static string? MatchKey(JsonObject panel) => ModelKey<PanelDefinition>(panel, EnabledProperty);

        /// <summary>
        /// The shared model-read key behind <see cref="MatchKey"/> (a panel, <c>enabled</c> excluded) and
        /// <see cref="DashboardFactoryReset"/>'s "already at the shipped state" test (a whole
        /// <see cref="DashboardDefinition"/>, nothing excluded). The node is read into
        /// <typeparamref name="T"/> with <see cref="MatchReadOptions"/>, written back to a STRING with the
        /// options <c>Save()</c> writes with, re-parsed, and rendered canonically with
        /// <paramref name="excludeTopKey"/> (if any) left out at the top level only.
        ///
        /// <para>NULL IN, NULL OUT, and null means "no key": a null node (a missing or JSON-null
        /// property), a node the model reads as null, and a node the model cannot read (a type error, a
        /// null in a value field, an unbound property at any depth) all return null, and this never
        /// throws. Every caller treats null as "does not match": the migrator does not re-base, and a
        /// factory reset does not report the dashboard as already shipped.</para>
        /// </summary>
        internal static string? ModelKey<T>(JsonNode? node, string? excludeTopKey) where T : class
        {
            if (node is null) return null;
            try
            {
                var model = node.Deserialize<T>(MatchReadOptions);
                if (model is null) return null;
                // Written to a STRING and re-parsed, never SerializeToNode: node values built in code are
                // not JsonElement-backed, so AppendCanonicalValue would take its ToJsonString fallback on
                // this side only.
                var written = JsonSerializer.Serialize(model, DashboardConfigService.SerializerOptions);
                var reparsed = ParseObject(written);
                if (reparsed is null) return null;
                var sb = new StringBuilder();
                WriteCanonical(reparsed, sb, excludeTopKey);
                return sb.ToString();
            }
            catch (Exception)
            {
                return null;
            }
        }


        /// <summary>A deterministic, whitespace-free rendering of a panel with its <c>enabled</c> toggle
        /// removed, object keys sorted ordinally at every level and JSON numbers normalised (so a config
        /// saved with <c>0.10</c> matches one shipped with <c>0.1</c>). It compares the JSON as written,
        /// so a property absent on one side and present at the model's default on the other differs
        /// here. The migrator's matcher does not call this directly: it calls <see cref="MatchKey"/>,
        /// which reads the panel through the app's model first and then renders it with this.</summary>
        internal static string CanonicalPanel(JsonObject panel)
        {
            var sb = new StringBuilder();
            WriteCanonical(panel, sb, EnabledProperty);
            return sb.ToString();
        }

        /// <summary>The same deterministic rendering as <see cref="CanonicalPanel"/> but with NOTHING
        /// excluded, so <c>enabled</c> counts. It compares the JSON as written. <see cref="DashboardFactoryReset"/>
        /// used to compare whole dashboards with it and now uses <see cref="ModelKey{T}"/> with
        /// <see cref="DashboardDefinition"/> and nothing excluded, which counts <c>enabled</c> the same way
        /// but reads both sides through the app's model first, so an app-saved dashboard at the shipped
        /// state is recognised as such.</summary>
        internal static string CanonicalNode(JsonNode? node)
        {
            var sb = new StringBuilder();
            WriteCanonical(node, sb);
            return sb.ToString();
        }

        private static void WriteCanonical(JsonNode? node, StringBuilder sb, string? excludeTopKey = null)
        {
            switch (node)
            {
                case JsonObject obj:
                    sb.Append('{');
                    var first = true;
                    foreach (var kv in obj.OrderBy(p => p.Key, StringComparer.Ordinal))
                    {
                        if (excludeTopKey is not null && string.Equals(kv.Key, excludeTopKey, StringComparison.OrdinalIgnoreCase))
                            continue;
                        if (!first) sb.Append(',');
                        first = false;
                        AppendJsonString(kv.Key, sb);
                        sb.Append(':');
                        WriteCanonical(kv.Value, sb);
                    }
                    sb.Append('}');
                    break;

                case JsonArray arr:
                    sb.Append('[');
                    for (var i = 0; i < arr.Count; i++)
                    {
                        if (i > 0) sb.Append(',');
                        WriteCanonical(arr[i], sb);
                    }
                    sb.Append(']');
                    break;

                case JsonValue value:
                    AppendCanonicalValue(value, sb);
                    break;

                default: // null node
                    sb.Append("null");
                    break;
            }
        }

        private static void AppendCanonicalValue(JsonValue value, StringBuilder sb)
        {
            if (value.TryGetValue<JsonElement>(out var element))
            {
                switch (element.ValueKind)
                {
                    case JsonValueKind.String:
                        AppendJsonString(element.GetString() ?? "", sb);
                        return;
                    case JsonValueKind.Number:
                        sb.Append(NormalizeNumber(element));
                        return;
                    case JsonValueKind.True:
                        sb.Append("true");
                        return;
                    case JsonValueKind.False:
                        sb.Append("false");
                        return;
                    case JsonValueKind.Null:
                        sb.Append("null");
                        return;
                }
            }
            // Fallback for values not backed by a JsonElement (e.g. constructed in code).
            sb.Append(value.ToJsonString());
        }

        private static string NormalizeNumber(JsonElement element)
        {
            var raw = element.GetRawText();
            if (raw.IndexOf('.') < 0 && raw.IndexOf('e') < 0 && raw.IndexOf('E') < 0)
                return raw;   // integer literal: JSON forbids leading zeros, so the raw text is canonical
            return element.GetDouble().ToString("R", CultureInfo.InvariantCulture);
        }

        private static void AppendJsonString(string s, StringBuilder sb)
        {
            // JsonSerializer.Serialize gives a spec-correct, deterministic escaping of the string.
            sb.Append(JsonSerializer.Serialize(s));
        }

        // ── Shared helpers ──────────────────────────────────────────────────────────────────

        /// <summary>Parses a config document, returning null for anything that is not a plain JSON object
        /// (missing, empty, an array, malformed, or carrying comments/trailing commas). Internal so
        /// <see cref="DashboardFactoryReset"/> refuses on exactly the same inputs this does — the
        /// config-store write guard is only a guard if every writer shares one definition of "unreadable".
        /// </summary>
        internal static JsonObject? ParseObject(string json)
        {
            if (string.IsNullOrWhiteSpace(json)) return null;
            try
            {
                return JsonNode.Parse(json, NodeOptions, DocumentOptions) as JsonObject;
            }
            catch (JsonException)
            {
                return null;
            }
        }

        internal static string? ReadString(JsonObject obj, string property)
        {
            if (!obj.TryGetPropertyValue(property, out var value) || value is null) return null;
            try
            {
                var text = value.GetValue<string>();
                return string.IsNullOrWhiteSpace(text) ? null : text;
            }
            catch (Exception)
            {
                return null;
            }
        }
    }
}
