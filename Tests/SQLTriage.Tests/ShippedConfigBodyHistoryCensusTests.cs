/* In the name of God, the Merciful, the Compassionate */

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using SQLTriage.Data;
using Xunit;
using Xunit.Abstractions;

namespace SQLTriage.Tests
{
    /// <summary>
    /// build of this product shipped, for an alert, a dashboard panel or a diagnostic script's output query
    /// that still ships, is registered where its migrator can re-base it. An install upgraded from build 3301
    /// (dev <c>a7be881</c>) kept the old bodies of alert <c>deadlock_rate</c> and panels
    /// <c>livequerystats/livequerystats.plan_cache_hit</c> and <c>correlation/queryperf.batch_requests</c>,
    /// because each lane that changed a shipped body registered only the bodies IT replaced. The set was
    /// completed as instances; this census holds the set.
    ///
    /// <para><b>WHERE A BODY IS REGISTERED.</b> Alerts: its <see cref="AlertDefinitionMigrator.DefinitionSignature"/>
    /// in <c>AlertDefinitionMigrator.SupersededDefinitionSignatures</c> when its measurement differs from the
    /// current one; its <see cref="AlertDefinitionMigrator.CatalogueFactsSignature"/> in
    /// <c>AlertDefinitionMigrator.SupersededCatalogueFacts</c> when only its prose or routing differs (ruling
    /// W1, Adrian, 2026-09-26). An alert body is checked in two shapes: as it shipped, and as the app
    /// SAVES it (<see cref="AlertSavedSignature"/>, fix round 1 A1-2), because an app-saved file carries
    /// model defaults the shipped body lacked. Panels: the body itself in <c>Config/dashboard-config.superseded.json</c>,
    /// matched by <see cref="DashboardConfigMigrator.MatchKey"/>. Scripts: the SHA-256 of its
    /// <c>SqlQueryForOutput</c> (<see cref="ScriptConfigurationMigrator.Sha256OfNormalised"/>) in
    /// <c>ScriptConfigurationMigrator.SupersededOutputQueries</c> under its ScriptPath.</para>
    ///
    /// <para><b>THE HISTORY FILE</b>, <c>Tests/SQLTriage.Tests/Fixtures/shipped-config-body-history.json</c>,
    /// records every distinct body each shipped key has carried in any commit reachable from its base that
    /// touched the file (not first-parent only: registering a body no client had is harmless, so the walk is
    /// the superset). Per key it holds a SET of bodies, each with the first and last commit that carried it,
    /// never a sequence: one commit can carry two bodies under one key (the disabled duplicates removed at
    /// 9f6e506; alert config_change at e15cb4e and ea00b7d). <see cref="Generate_the_history_file_from_git"/>
    /// rebuilds it from git. The census itself needs NO git at test time: CI's suite checkout is shallow
    /// (.github/workflows/build.yml, actions/checkout@v4 with no fetch-depth).</para>
    ///
    /// <para><b>STRUCTURE, NOT CHARACTERS.</b> Every hash is computed by the PRODUCT's own functions
    /// (internal, reached through InternalsVisibleTo) over parsed JSON: the EMBEDDED copies the migrators
    /// read at runtime and the parsed history file. No regex over JSON, no re-implemented hash. This census
    /// SHA-256 of <see cref="DashboardConfigMigrator.CanonicalPanel"/> (the JSON as written, model-free),
    /// which T1 compares, and <c>key</c>, the SHA-256 of the MatchKey, which T2 compares. A change to
    /// PanelDefinition or to DashboardConfigService.SerializerOptions therefore cannot turn T1 red, and T2
    /// names it as a model change rather than as hundreds of unregistered bodies.</para>
    ///
    /// <para><b>OUT OF SCOPE, named.</b> Keys that shipped once and no longer ship (0 alert ids; 53 panel
    /// keys, among them sessions/sessions.bubble and sessions/sessions.top, which stay on an old install
    /// as they were): there is nothing to re-base them onto. The three renamed panel keys
    /// (instance/repo.file_stats, instance/repo.checks, longqueries/repo.long_queries) re-base through their
    /// <c>shippedPanelId</c> entries and are complete, but are outside a census that iterates shipped keys.
    /// Dashboard-level metadata (titles, navigation), the removed dashboards and <c>supportQueries</c>: no
    /// migrator reaches them, with one narrow exception, a dashboard description equal to a string registered
    /// for it (DashboardConfigMigrator.TryRepairSupersededDashboardDescriptions). That has no body history
    /// here; DashboardTextNamesNoRefreshCadenceTests holds it.</para>
    /// </summary>
    public class ShippedConfigBodyHistoryCensusTests
    {
        internal const string HistoryRelativePath = "Tests/SQLTriage.Tests/Fixtures/shipped-config-body-history.json";
        private const string AlertsFile = "Config/alert-definitions.json";
        private const string PanelsFile = "Config/dashboard-config.json";
        private const string ScriptsFile = "Config/script-configurations.json";
        private const string Regenerate =
            "Commit the config change, then run ShippedConfigBodyHistoryCensusTests.Generate_the_history_file_from_git "
            + "with SQLTRIAGE_GENERATE_BODY_HISTORY=<repo root> to rebuild " + HistoryRelativePath + ".";

        /// <summary>The one id whose CURRENT signature is registered, deliberately, before this lane: it
        /// carried a carry-only correction (see its comment in
        /// SupersededDefinitionSignatures). Ruling W1 declined that route for any other id: a new entry here
        /// would reset every operator's own rename of that alert.</summary>
        private static readonly HashSet<string> CurrentSignatureRegisteredPrecedents =
            new(StringComparer.OrdinalIgnoreCase) { "sql_response_time" };

        private static readonly JsonNodeOptions NodeOptions = new() { PropertyNameCaseInsensitive = true };

        private readonly ITestOutputHelper _out;
        public ShippedConfigBodyHistoryCensusTests(ITestOutputHelper output) => _out = output;

        // ── Inputs ─────────────────────────────────────────────────────────────────────────────────

        private static string HistoryPath() =>
            Path.Combine(RawPassedScan.RepoRoot().FullName, HistoryRelativePath.Replace('/', Path.DirectorySeparatorChar));

        internal static JsonObject ReadHistory()
        {
            var path = HistoryPath();
            Assert.True(File.Exists(path), $"The history file {path} is missing, so the census has nothing to check. " + Regenerate);
            return JsonNode.Parse(File.ReadAllText(path))!.AsObject();
        }

        private static string Embedded(string? text, string what)
        {
            Assert.False(string.IsNullOrEmpty(text),
                $"The embedded {what} could not be read from the product assembly, so the census has nothing to check.");
            return text!;
        }

        internal static string ShippedAlertsJson() => Embedded(AlertDefinitionMigrator.ReadShippedDefaults(), AlertsFile);
        internal static string ShippedPanelsJson() => Embedded(DashboardConfigMigrator.ReadShippedDefaults(), PanelsFile);
        internal static string SupersededPanelsJson() => Embedded(DashboardConfigMigrator.ReadSupersededBodies(), "Config/dashboard-config.superseded.json");
        internal static string ShippedScriptsJson() => Embedded(ScriptConfigurationMigrator.ReadShippedDefaults(), ScriptsFile);

        internal static string Sha256(string text) =>
            Convert.ToHexString(SHA256.HashData(new UTF8Encoding(false).GetBytes(text))).ToLowerInvariant();

        // ── Body identities, all through the product's own functions ──────────────────────────────

        /// <summary>An alert body's identity: its signature, its signature as the app SAVES it
        /// (<see cref="AlertSavedSignature"/>; null when a history entry predates it), its catalogue facts, and
        /// its valueKind token (null when absent), which the facts hash leaves out because
        /// EnsureShippedProperties fills it.</summary>
        internal sealed record AlertBody(string Signature, string? SavedSignature, string Facts, string? ValueKind)
        {
            /// <summary>The same SHIPPED body: signature, facts and valueKind. The saved-shape signature is
            /// left out, so a change to the AlertDefinition model cannot turn T1 red.</summary>
            public bool SameShippedBody(AlertBody other) =>
                Signature == other.Signature && Facts == other.Facts && ValueKind == other.ValueKind;
        }

        internal static AlertBody AlertIdentity(JsonObject alert) => new(
            AlertDefinitionMigrator.DefinitionSignature(alert),
            AlertSavedSignature(alert),
            AlertDefinitionMigrator.CatalogueFactsSignature(alert),
            alert.TryGetPropertyValue("valueKind", out var vk) && vk is not null ? vk.ToJsonString() : null);

        /// <summary>
        /// Fix round 1, A1-2 (2026-09-26): an alert body's <see cref="AlertDefinitionMigrator.DefinitionSignature"/>
        /// after a round trip through the app's alert model, the way the app saves the file (any enable/disable
        /// or threshold save rewrites the whole file through <see cref="SQLTriage.Data.Models.AlertDefinition"/> with
        /// <see cref="SQLTriage.Data.Services.AlertDefinitionService.JsonOptions"/>). That writes defaults into
        /// a body that shipped without them: a0c9566 shipped most alerts with no operator, and the model writes
        /// "greater_than", so 7 ids on an app-saved a0c9566 file hashed to nothing registered and kept their old
        /// queries (gate G2, verifier V2). The round trip uses the CURRENT model: that a0c9566's own model gives
        /// the same shape is BELIEVE (same defaults, read at a0c9566), and whether any client ran a0c9566
        /// (untagged, v0.80.0) is UNTESTED.
        /// </summary>
        internal static string AlertSavedSignature(JsonObject alert)
        {
            var options = SQLTriage.Data.Services.AlertDefinitionService.JsonOptions;
            var model = JsonSerializer.Deserialize<SQLTriage.Data.Models.AlertDefinition>(alert.ToJsonString(), options)
                ?? throw new InvalidOperationException("The alert model read null from a shipped alert body.");
            var saved = JsonNode.Parse(JsonSerializer.Serialize(model, options), NodeOptions)!.AsObject();
            return AlertDefinitionMigrator.DefinitionSignature(saved);
        }

        /// <summary>A whole alert-definitions.json as the app saves it: the same model and options as
        /// <see cref="AlertSavedSignature"/>, over the file root.</summary>
        internal static string AlertsSavedShape(string fileJson)
        {
            var options = SQLTriage.Data.Services.AlertDefinitionService.JsonOptions;
            var model = JsonSerializer.Deserialize<SQLTriage.Data.Models.AlertDefinitionsFile>(fileJson, options)
                ?? throw new InvalidOperationException("The alert model read null from an alert-definitions file.");
            return JsonSerializer.Serialize(model, options);
        }

        /// <summary>A panel body's identity: raw = SHA-256 of CanonicalPanel, key = SHA-256 of MatchKey, or
        /// null when the current model cannot read the body.</summary>
        internal sealed record PanelBody(string Raw, string? Key);

        internal static PanelBody PanelIdentity(JsonObject panel)
        {
            var matchKey = DashboardConfigMigrator.MatchKey(panel);
            return new(Sha256(DashboardConfigMigrator.CanonicalPanel(panel)), matchKey is null ? null : Sha256(matchKey));
        }

        /// <summary>A script's output-query identity: the migrator's own hash, or null when the entry has no
        /// output query.</summary>
        internal static string? ScriptIdentity(string? query) =>
            query is null ? null : ScriptConfigurationMigrator.Sha256OfNormalised(query);

        // ── Enumerating a config document the way its migrator does (first wins on a duplicate) ─────

        internal static Dictionary<string, JsonObject> AlertsById(string json)
        {
            var result = new Dictionary<string, JsonObject>(StringComparer.OrdinalIgnoreCase);
            var root = JsonNode.Parse(json, NodeOptions) as JsonObject;
            if (root?["alerts"] is not JsonArray alerts) return result;
            foreach (var node in alerts)
                if (node is JsonObject alert && alert["id"] is JsonValue idValue
                    && idValue.TryGetValue<string>(out var id) && !string.IsNullOrWhiteSpace(id))
                    result.TryAdd(id, alert);
            return result;
        }

        /// <summary>Every (key, body) pair the document carries, duplicates included, in document order.</summary>
        internal static IEnumerable<(string Key, JsonObject Alert)> AllAlerts(string json)
        {
            var root = JsonNode.Parse(json, NodeOptions) as JsonObject;
            if (root?["alerts"] is not JsonArray alerts) yield break;
            foreach (var node in alerts)
                if (node is JsonObject alert && alert["id"] is JsonValue idValue
                    && idValue.TryGetValue<string>(out var id) && !string.IsNullOrWhiteSpace(id))
                    yield return (id, alert);
        }

        internal static IEnumerable<(string Key, JsonObject Panel)> AllPanels(string json)
        {
            var root = JsonNode.Parse(json, NodeOptions) as JsonObject;
            if (root?["dashboards"] is not JsonArray dashboards) yield break;
            foreach (var dashboardNode in dashboards)
            {
                if (dashboardNode is not JsonObject dashboard) continue;
                var dashboardId = dashboard["id"] is JsonValue d && d.TryGetValue<string>(out var did) ? did : "";
                foreach (var panel in DashboardConfigMigrator.EnumerateDashboardPanels(dashboard))
                    if (panel["id"] is JsonValue p && p.TryGetValue<string>(out var pid) && !string.IsNullOrWhiteSpace(pid))
                        yield return (dashboardId + "/" + pid, panel);
            }
        }

        internal static Dictionary<string, JsonObject> PanelsByKey(string json)
        {
            var result = new Dictionary<string, JsonObject>(StringComparer.OrdinalIgnoreCase);
            foreach (var (key, panel) in AllPanels(json)) result.TryAdd(key, panel);
            return result;
        }

        internal static IEnumerable<(string Key, string? Query)> AllScripts(string json)
        {
            if (JsonNode.Parse(json) is not JsonArray entries) yield break;
            foreach (var node in entries)
            {
                if (node is not JsonObject entry) continue;
                if (entry["ScriptPath"] is not JsonValue sp || !sp.TryGetValue<string>(out var path) || string.IsNullOrWhiteSpace(path)) continue;
                string? query = entry["SqlQueryForOutput"] is JsonValue q && q.TryGetValue<string>(out var qs) ? qs : null;
                yield return (path, query);
            }
        }

        internal static Dictionary<string, string?> ScriptsByPath(string json)
        {
            var result = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
            foreach (var (key, query) in AllScripts(json)) result.TryAdd(key, query);
            return result;
        }

        /// <summary>The registered panel bodies, as SHA-256 of MatchKey per dashboardId/panelId: the same
        /// set DashboardConfigMigrator.BuildSupersededIndex builds.</summary>
        internal static Dictionary<string, HashSet<string>> RegisteredPanelKeys(string supersededJson)
        {
            var result = new Dictionary<string, HashSet<string>>(StringComparer.OrdinalIgnoreCase);
            var root = JsonNode.Parse(supersededJson, NodeOptions)!.AsObject();
            foreach (var node in root["supersededPanels"]!.AsArray())
            {
                var entry = node!.AsObject();
                var key = (string)entry["dashboardId"]! + "/" + (string)entry["panelId"]!;
                var matchKey = DashboardConfigMigrator.MatchKey(entry["panel"]!.AsObject());
                if (!result.TryGetValue(key, out var set)) result[key] = set = new HashSet<string>(StringComparer.Ordinal);
                if (matchKey is not null) set.Add(Sha256(matchKey));
            }
            return result;
        }

        // ── The checks, pure over their inputs so the non-vacuity controls can feed them ───────────

        private static JsonObject Section(JsonObject history, string name, List<string> failures)
        {
            if (history[name] is JsonObject section && section.Count > 0) return section;
            failures.Add($"The history file has no '{name}' entries (empty or missing section), so nothing could be checked. " + Regenerate);
            return new JsonObject();
        }

        private static string? Str(JsonNode? node) => node is JsonValue v && v.TryGetValue<string>(out var s) ? s : null;

        private static string? Token(JsonNode? node) => node?.ToJsonString();

        private static AlertBody HistoryAlertBody(JsonNode node) =>
            new(Str(node["signature"])!, Str(node["savedSignature"]), Str(node["facts"])!, Token(node["valueKind"]));

        /// <summary>T1 for alerts: every shipped id's current body is its history's recorded current body.
        /// Returns the failures and the number of ids checked.</summary>
        internal static List<string> CheckAlertsCurrent(JsonObject history, string shippedJson, out int enumerated, out int checkedCount)
        {
            var failures = new List<string>();
            var shipped = AlertsById(shippedJson);
            enumerated = shipped.Count;
            checkedCount = 0;
            if (enumerated == 0) failures.Add("The shipped alert catalogue enumerated ZERO alerts, so nothing could be checked.");
            var section = Section(history, "alerts", failures);
            foreach (var (id, alert) in shipped.OrderBy(kv => kv.Key, StringComparer.Ordinal))
            {
                var now = AlertIdentity(alert);
                checkedCount++;
                if (section[id] is not JsonObject entry)
                {
                    failures.Add($"{id}: a shipped alert with no history. {Regenerate} (or add \"{id}\" with current "
                        + $"{{\"signature\": \"{now.Signature}\", \"facts\": \"{now.Facts}\"}} by hand).");
                    continue;
                }
                var recorded = HistoryAlertBody(entry["current"]!);
                if (!recorded.SameShippedBody(now))
                    failures.Add($"{id}: its shipped body changed (signature {now.Signature}, facts {now.Facts}, valueKind "
                        + $"{now.ValueKind ?? "absent"}; recorded current signature {recorded.Signature}, facts {recorded.Facts}). "
                        + Regenerate + " Then register the previous current body as superseded; T2 names where.");
            }
            return failures;
        }

        /// <summary>T2 for alerts: every non-current history body of a shipped id is re-basable.</summary>
        internal static List<string> CheckAlertsRegistered(JsonObject history, string shippedJson, out int bodiesChecked)
        {
            var failures = new List<string>();
            var shipped = AlertsById(shippedJson);
            bodiesChecked = 0;
            if (shipped.Count == 0) failures.Add("The shipped alert catalogue enumerated ZERO alerts, so nothing could be checked.");
            var section = Section(history, "alerts", failures);
            var exemptions = Exemptions(history, "alert");
            foreach (var (id, alert) in shipped.OrderBy(kv => kv.Key, StringComparer.Ordinal))
            {
                var now = AlertIdentity(alert);
                AlertDefinitionMigrator.SupersededDefinitionSignatures.TryGetValue(id, out var bySignature);
                AlertDefinitionMigrator.SupersededCatalogueFacts.TryGetValue(id, out var byFacts);

                if (byFacts != null && byFacts.Contains(now.Facts))
                    failures.Add($"{id}: its CURRENT catalogue facts {now.Facts} are registered in "
                        + "Data/AlertDefinitionMigrator.cs SupersededCatalogueFacts. Remove it: a current body is never superseded.");
                if (bySignature != null && bySignature.Contains(now.Signature) && !CurrentSignatureRegisteredPrecedents.Contains(id))
                    failures.Add($"{id}: its CURRENT signature {now.Signature} is registered in SupersededDefinitionSignatures. "
                        + "That resets every operator's own rename or description of this alert (the route ruling W1 declined); "
                        + "register the old body's catalogue facts in SupersededCatalogueFacts instead.");
                // A1-2: "equal to current" below compares a saved shape with the SHIPPED signature, which holds only
                // while the app saves the current body unchanged. If it does not, an app-saved current install never
                // reads as current, and registering that shape would re-base it on every start.
                if (now.SavedSignature != now.Signature)
                    failures.Add($"{id}: the app saves its CURRENT body with signature {now.SavedSignature}, not the shipped "
                        + $"{now.Signature} (the AlertDefinition model or AlertDefinitionService.JsonOptions changed how it writes "
                        + "query, unit, operator or thresholds). That needs a design ruling, not a registration.");

                if (section[id] is not JsonObject entry || entry["bodies"] is not JsonArray bodies) continue;   // T1 names it
                foreach (var node in bodies)
                {
                    var body = HistoryAlertBody(node!);
                    if (body.SameShippedBody(now)) continue;
                    bodiesChecked++;
                    var where = $"(first {Str(node!["first"])}, last {Str(node["last"])})";

                    // A1-2: the same body as the app SAVES it must be re-basable too (or already current).
                    if (body.SavedSignature is null)
                        failures.Add($"{id}: history body {body.Signature} {where} records no savedSignature. " + Regenerate);
                    else if (body.SavedSignature != body.Signature && body.SavedSignature != now.Signature
                        && (bySignature == null || !bySignature.Contains(body.SavedSignature))
                        && !exemptions.Contains(("alert", id, body.SavedSignature)))
                        failures.Add($"{id}: shipped body {body.Signature} {where}, as the app saves it (signature {body.SavedSignature}, "
                            + "a round trip through the current AlertDefinition model), is not registered. Add it to "
                            + $"Data/AlertDefinitionMigrator.cs SupersededDefinitionSignatures[\"{id}\"] (into the existing set when the id has one).");

                    if (body.Signature != now.Signature)
                    {
                        if (bySignature != null && bySignature.Contains(body.Signature)) continue;
                        if (exemptions.Contains(("alert", id, body.Signature))) continue;
                        failures.Add($"{id}: shipped body {body.Signature} {where} is not registered. Add it to "
                            + $"Data/AlertDefinitionMigrator.cs SupersededDefinitionSignatures[\"{id}\"] (into the existing set when the id has one).");
                    }
                    else if (body.Facts != now.Facts)
                    {
                        if (byFacts != null && byFacts.Contains(body.Facts)) continue;
                        if (bySignature != null && bySignature.Contains(body.Signature)) continue;   // a precedent id
                        if (exemptions.Contains(("alert", id, body.Facts))) continue;
                        failures.Add($"{id}: shipped body with the current measurement but older prose or routing, facts {body.Facts} "
                            + $"{where}, is not registered. Add it to Data/AlertDefinitionMigrator.cs SupersededCatalogueFacts[\"{id}\"].");
                    }
                    else if (body.ValueKind is not null)
                    {
                        // Absent valueKind is delivered by EnsureShippedProperties. A DIFFERENT present one is
                        // delivered by nothing: no rule matches a body whose only change is its valueKind.
                        if (exemptions.Contains(("alert", id, body.Facts))) continue;
                        failures.Add($"{id}: shipped body {where} differs from the current one only in valueKind "
                            + $"({body.ValueKind} -> {now.ValueKind ?? "absent"}). No migrator rule delivers that to an install; "
                            + "it needs a design ruling, not a registration.");
                    }
                }
            }
            return failures;
        }

        internal static List<string> CheckPanelsCurrent(JsonObject history, string shippedJson, out int enumerated, out int checkedCount)
        {
            var failures = new List<string>();
            var shipped = PanelsByKey(shippedJson);
            enumerated = shipped.Count;
            checkedCount = 0;
            if (enumerated == 0) failures.Add("The shipped dashboard config enumerated ZERO panels, so nothing could be checked.");
            var section = Section(history, "panels", failures);
            foreach (var (key, panel) in shipped.OrderBy(kv => kv.Key, StringComparer.Ordinal))
            {
                var now = PanelIdentity(panel);
                checkedCount++;
                if (section[key] is not JsonObject entry)
                {
                    failures.Add($"{key}: a shipped panel with no history. {Regenerate} (or add \"{key}\" with current "
                        + $"{{\"raw\": \"{now.Raw}\", \"key\": \"{now.Key}\"}} by hand).");
                    continue;
                }
                var recordedRaw = Str(entry["current"]!["raw"]);
                if (recordedRaw != now.Raw)
                    failures.Add($"{key}: its shipped body changed (raw {now.Raw}; recorded current raw {recordedRaw}). "
                        + Regenerate + " Then register the previous current body in Config/dashboard-config.superseded.json; T2 names it.");
            }
            return failures;
        }

        internal const string ModelChangedText =
            "PanelDefinition or DashboardConfigService.SerializerOptions changed: the recorded match keys no longer match the "
            + "model's, though the panels' JSON did not change. Re-run the generator; this is not a set of unregistered bodies.";

        internal static List<string> CheckPanelsRegistered(JsonObject history, string shippedJson, string supersededJson, out int bodiesChecked)
        {
            var failures = new List<string>();
            var shipped = PanelsByKey(shippedJson);
            bodiesChecked = 0;
            if (shipped.Count == 0) failures.Add("The shipped dashboard config enumerated ZERO panels, so nothing could be checked.");
            var section = Section(history, "panels", failures);
            var registered = RegisteredPanelKeys(supersededJson);
            var exemptions = Exemptions(history, "panel");

            // A model change first: the recorded current key disagrees with the live one while the JSON agrees.
            var modelChanged = new List<string>();
            foreach (var (key, panel) in shipped)
            {
                if (section[key] is not JsonObject entry) continue;
                var now = PanelIdentity(panel);
                if (Str(entry["current"]!["raw"]) == now.Raw && Str(entry["current"]!["key"]) != now.Key) modelChanged.Add(key);
            }
            if (modelChanged.Count > 0)
            {
                failures.Add(ModelChangedText + $" ({modelChanged.Count} of {shipped.Count} shipped panels, e.g. {modelChanged.OrderBy(k => k, StringComparer.Ordinal).First()}.)");
                return failures;
            }

            foreach (var (key, panel) in shipped.OrderBy(kv => kv.Key, StringComparer.Ordinal))
            {
                if (section[key] is not JsonObject entry || entry["bodies"] is not JsonArray bodies) continue;   // T1 names it
                var now = PanelIdentity(panel);
                registered.TryGetValue(key, out var set);
                if (set != null && now.Key != null && set.Contains(now.Key))
                    failures.Add($"{key}: a registered body in Config/dashboard-config.superseded.json has the CURRENT panel's match key; "
                        + "every start would rewrite it. Remove that entry.");
                foreach (var node in bodies)
                {
                    var raw = Str(node!["raw"])!;
                    var bodyKey = Str(node["key"]);
                    if (raw == now.Raw || (bodyKey != null && bodyKey == now.Key)) continue;   // current, or current to the model
                    bodiesChecked++;
                    if (exemptions.Contains(("panel", key, raw)))
                    {
                        // A reviewed exemption means the body is deliberately NOT re-based; registering its match key as well
                        // would re-base it anyway, silently (gate B1, app-querystore-exclude-tooling 2026-10-12).
                        if (bodyKey != null && set != null && set.Contains(bodyKey))
                            failures.Add($"{key}: shipped body raw {raw} is a REVIEWED exemption (kept as it is on an install) but its "
                                + $"match key {bodyKey} is ALSO registered in Config/dashboard-config.superseded.json, which re-bases it. "
                                + "Remove the superseded entry or the exemption.");
                        continue;
                    }
                    if (bodyKey != null && set != null && set.Contains(bodyKey)) continue;
                    failures.Add($"{key}: shipped body raw {raw} (match key {bodyKey ?? "NONE"}; first {Str(node["first"])}, last "
                        + $"{Str(node["last"])}) is not registered. Append it, verbatim from its last commit, to "
                        + $"Config/dashboard-config.superseded.json under dashboardId/panelId {key}.");
                }
            }
            return failures;
        }

        internal static List<string> CheckScriptsCurrent(JsonObject history, string shippedJson, out int enumerated, out int checkedCount)
        {
            var failures = new List<string>();
            var shipped = ScriptsByPath(shippedJson);
            enumerated = shipped.Count;
            checkedCount = 0;
            if (enumerated == 0) failures.Add("The shipped script configurations enumerated ZERO entries, so nothing could be checked.");
            var section = Section(history, "scripts", failures);
            foreach (var (path, query) in shipped.OrderBy(kv => kv.Key, StringComparer.Ordinal))
            {
                var now = ScriptIdentity(query);
                checkedCount++;
                if (section[path] is not JsonObject entry)
                {
                    failures.Add($"{path}: a shipped script with no history. {Regenerate} (or add \"{path}\" with current {{\"hash\": \"{now}\"}} by hand).");
                    continue;
                }
                var recorded = Str(entry["current"]!["hash"]);
                if (recorded != now)
                    failures.Add($"{path}: its shipped SqlQueryForOutput changed (hash {now ?? "none"}; recorded {recorded ?? "none"}). "
                        + Regenerate + " Then register the previous one in ScriptConfigurationMigrator.SupersededOutputQueries; T2 names it.");
            }
            return failures;
        }

        internal static List<string> CheckScriptsRegistered(JsonObject history, string shippedJson, out int bodiesChecked)
        {
            var failures = new List<string>();
            var shipped = ScriptsByPath(shippedJson);
            bodiesChecked = 0;
            if (shipped.Count == 0) failures.Add("The shipped script configurations enumerated ZERO entries, so nothing could be checked.");
            var section = Section(history, "scripts", failures);
            var exemptions = Exemptions(history, "script");
            foreach (var (path, query) in shipped.OrderBy(kv => kv.Key, StringComparer.Ordinal))
            {
                var now = ScriptIdentity(query);
                if (now != null && ScriptConfigurationMigrator.SupersededOutputQueries.TryGetValue(now, out var currentOwner))
                    failures.Add($"{path}: its CURRENT output query {now} is registered in SupersededOutputQueries (for {currentOwner}). Remove it.");
                if (section[path] is not JsonObject entry || entry["bodies"] is not JsonArray bodies) continue;
                foreach (var node in bodies)
                {
                    var hash = Str(node!["hash"]);
                    if (hash == now || hash is null) continue;   // current, or an entry with no output query (nothing to re-base)
                    bodiesChecked++;
                    if (exemptions.Contains(("script", path, hash))) continue;
                    if (ScriptConfigurationMigrator.SupersededOutputQueries.TryGetValue(hash, out var owner)
                        && string.Equals(owner, path, StringComparison.OrdinalIgnoreCase)) continue;
                    failures.Add($"{path}: shipped SqlQueryForOutput {hash} (first {Str(node["first"])}, last {Str(node["last"])}) is not "
                        + $"registered. Add [\"{hash}\"] = \"{path}\" to Data/ScriptConfigurationMigrator.cs SupersededOutputQueries.");
                }
            }
            return failures;
        }

        internal static HashSet<(string Kind, string Key, string Hash)> Exemptions(JsonObject history, string kind)
        {
            var result = new HashSet<(string, string, string)>();
            if (history["exemptions"] is not JsonArray list) return result;
            foreach (var node in list)
            {
                if (node is not JsonObject e || Str(e["kind"]) != kind) continue;
                Assert.False(string.IsNullOrWhiteSpace(Str(e["cite"])),
                    $"An exemption in {HistoryRelativePath} ({Str(e["key"])}, {Str(e["hash"])}) has no cite. Every exemption names why.");
                result.Add((kind, Str(e["key"])!, Str(e["hash"])!));
            }
            return result;
        }

        /// <summary>A1-8 (gate G10, fix round 1): the prefix a person writes at the start of an exemption's cite
        /// after reviewing it. The generator never writes it (<see cref="GeneratedExemptionCite"/>), so an exemption
        /// a regeneration adds fails <see cref="Every_exemption_cite_was_reviewed_by_hand"/> until someone reads it
        /// and replaces the generated prefix with this marker and their reason.</summary>
        internal const string ReviewedCiteMarker = "REVIEWED BY HAND:";

        /// <summary>The prefix the generator writes on every exemption it adds: not <see cref="ReviewedCiteMarker"/>.</summary>
        internal const string GeneratedCitePrefix = "GENERATED, NOT REVIEWED:";

        internal static string GeneratedExemptionCite(string reason) => GeneratedCitePrefix + " " + reason;

        /// <summary>Every exemption in the history whose cite does not start with <see cref="ReviewedCiteMarker"/>.</summary>
        internal static List<string> CheckExemptionsReviewed(JsonObject history, out int exemptionCount)
        {
            var failures = new List<string>();
            exemptionCount = 0;
            if (history["exemptions"] is not JsonArray list) return failures;
            foreach (var node in list)
            {
                exemptionCount++;
                var cite = node is JsonObject e ? Str(e["cite"]) : null;
                if (cite is null || !cite.StartsWith(ReviewedCiteMarker, StringComparison.Ordinal))
                    failures.Add($"An exemption in {HistoryRelativePath} ({(node is JsonObject o ? $"{Str(o["kind"])} {Str(o["key"])} {Str(o["hash"])}" : "not an object")}) "
                        + $"has no hand-written cite: its cite does not start with \"{ReviewedCiteMarker}\". A generated exemption must be "
                        + "read and justified by a person before the census accepts it.");
            }
            return failures;
        }

        private void Report(string what, List<string> failures, int enumerated, int checkedCount)
        {
            _out.WriteLine($"{what}: enumerated {enumerated}, checked {checkedCount}, failures {failures.Count}");
            Assert.True(failures.Count == 0, $"{what}: {failures.Count} failure(s):\n" + string.Join("\n", failures));
            Assert.True(checkedCount > 0 && checkedCount == enumerated,
                $"{what}: checked {checkedCount} of {enumerated} enumerated. The census must check every shipped key and at least one.");
        }

        // ── T1 and T2 ──────────────────────────────────────────────────────────────────────────────

        /// <summary>T1: every shipped alert, panel and script output query is the recorded CURRENT body of its
        /// history. Red on any change to a shipped body (wording included, for alerts) until the history
        /// records it, which is what makes T2 see the body it replaced.</summary>
        [Fact]
        public void T1_every_shipped_body_is_the_current_entry_of_its_history()
        {
            var history = ReadHistory();
            var a = CheckAlertsCurrent(history, ShippedAlertsJson(), out var ae, out var ac);
            var p = CheckPanelsCurrent(history, ShippedPanelsJson(), out var pe, out var pc);
            var s = CheckScriptsCurrent(history, ShippedScriptsJson(), out var se, out var sc);
            Report("alerts", a, ae, ac);
            Report("panels", p, pe, pc);
            Report("scripts", s, se, sc);
        }

        /// <summary>T2: every NON-CURRENT body in the history of a shipped key is registered where its migrator
        /// re-bases it (or exempted with a cite), and no CURRENT body is registered.</summary>
        [Fact]
        public void T2_every_non_current_history_body_is_registered()
        {
            var history = ReadHistory();
            var shippedAlerts = ShippedAlertsJson();
            var shippedPanels = ShippedPanelsJson();
            var shippedScripts = ShippedScriptsJson();
            var a = CheckAlertsRegistered(history, shippedAlerts, out var ab);
            var p = CheckPanelsRegistered(history, shippedPanels, SupersededPanelsJson(), out var pb);
            var s = CheckScriptsRegistered(history, shippedScripts, out var sb);
            _out.WriteLine($"non-current bodies checked: alerts {ab}, panels {pb}, scripts {sb}");
            var savedDiffering = history["alerts"] is JsonObject alertSection
                ? alertSection.Sum(kv => kv.Value!["bodies"] is JsonArray bodies
                    ? bodies.Count(b => Str(b!["savedSignature"]) != Str(b!["signature"])) : 0)
                : 0;
            _out.WriteLine($"alert history bodies whose app-saved signature differs from the raw one (A1-2): {savedDiffering}");
            var all = a.Concat(p).Concat(s).ToList();
            Assert.True(all.Count == 0, $"{all.Count} failure(s):\n" + string.Join("\n", all));
            Assert.True(ab > 0 && pb > 0 && sb > 0,
                $"T2 checked alerts {ab}, panels {pb}, scripts {sb} non-current bodies. Each history has some; a zero means the census read nothing.");
        }


        /// <summary>An empty history object must FAIL every check by name, never pass by finding nothing.</summary>
        [Fact]
        public void An_empty_history_fails_the_census_by_name()
        {
            var empty = new JsonObject();
            var checks = new List<List<string>>
            {
                CheckAlertsCurrent(empty, ShippedAlertsJson(), out _, out _),
                CheckAlertsRegistered(empty, ShippedAlertsJson(), out _),
                CheckPanelsCurrent(empty, ShippedPanelsJson(), out _, out _),
                CheckPanelsRegistered(empty, ShippedPanelsJson(), SupersededPanelsJson(), out _),
                CheckScriptsCurrent(empty, ShippedScriptsJson(), out _, out _),
                CheckScriptsRegistered(empty, ShippedScriptsJson(), out _),
            };
            foreach (var failures in checks)
                Assert.Contains(failures, f => f.Contains("empty or missing section", StringComparison.Ordinal));
        }

        /// <summary>A shipped set filtered to zero entries must FAIL, naming the empty input.</summary>
        [Fact]
        public void A_shipped_set_with_zero_entries_fails_the_census_by_name()
        {
            var history = ReadHistory();
            Assert.Contains(CheckAlertsCurrent(history, "{\"alerts\": []}", out _, out _), f => f.Contains("ZERO alerts", StringComparison.Ordinal));
            Assert.Contains(CheckAlertsRegistered(history, "{\"alerts\": []}", out _), f => f.Contains("ZERO alerts", StringComparison.Ordinal));
            Assert.Contains(CheckPanelsCurrent(history, "{\"dashboards\": []}", out _, out _), f => f.Contains("ZERO panels", StringComparison.Ordinal));
            Assert.Contains(CheckPanelsRegistered(history, "{\"dashboards\": []}", SupersededPanelsJson(), out _), f => f.Contains("ZERO panels", StringComparison.Ordinal));
            Assert.Contains(CheckScriptsCurrent(history, "[]", out _, out _), f => f.Contains("ZERO entries", StringComparison.Ordinal));
            Assert.Contains(CheckScriptsRegistered(history, "[]", out _), f => f.Contains("ZERO entries", StringComparison.Ordinal));
        }

        /// <summary>A model change (every recorded match key stale, every raw body unchanged) leaves T1 green and
        /// makes T2 name the model, not hundreds of bodies. Simulated by perturbing every recorded key.</summary>
        [Fact]
        public void A_model_change_is_named_as_a_model_change_and_leaves_T1_green()
        {
            var history = ReadHistory();
            foreach (var (_, node) in history["panels"]!.AsObject())
            {
                var current = node!["current"]!.AsObject();
                current["key"] = Sha256("perturbed" + Str(current["key"]));
                foreach (var body in node["bodies"]!.AsArray())
                    body!["key"] = Sha256("perturbed" + Str(body["key"]));
            }
            Assert.Empty(CheckPanelsCurrent(history, ShippedPanelsJson(), out _, out _));
            var t2 = CheckPanelsRegistered(history, ShippedPanelsJson(), SupersededPanelsJson(), out _);
            Assert.Single(t2);
            Assert.StartsWith(ModelChangedText, t2[0], StringComparison.Ordinal);
        }

        /// <summary>A1-8: an exemption counts only once a person has reviewed it. Today the history holds one, the
        /// reviewed alert exemption of fix round 2 (A2-1); the control half proves a generated exemption fails.</summary>
        [Fact]
        public void Every_exemption_cite_was_reviewed_by_hand()
        {
            var failures = CheckExemptionsReviewed(ReadHistory(), out var count);
            _out.WriteLine($"exemptions {count}, unreviewed {failures.Count}");
            Assert.True(failures.Count == 0, string.Join("\n", failures));

            var generated = new JsonObject
            {
                ["exemptions"] = new JsonArray(new JsonObject
                {
                    ["kind"] = "panel", ["key"] = "specimen/specimen.panel", ["hash"] = "0",
                    ["cite"] = GeneratedExemptionCite("specimen"),
                }),
            };
            Assert.Single(CheckExemptionsReviewed(generated, out var one));
            Assert.Equal(1, one);
            var reviewed = JsonNode.Parse(generated.ToJsonString())!.AsObject();
            reviewed["exemptions"]![0]!["cite"] = ReviewedCiteMarker + " specimen";
            Assert.Empty(CheckExemptionsReviewed(reviewed, out _));
        }

        // ── The generator ─────────────────────────────────────────────────────────────────────────

        /// <summary>
        /// GENERATOR, not a guard: rebuilds <see cref="HistoryRelativePath"/> from git. Armed by
        /// SQLTRIAGE_GENERATE_BODY_HISTORY=&lt;repo root&gt; and SKIPPED otherwise (LiveFact computes Skip at
        /// discovery; LiveHarnessArmingIlCensusTests requires that gate on any test that reads the environment,
        /// and RequireArmed fails the body if the gate is ever removed). It walks every commit reachable from
        /// the repo's HEAD that touched each config file (<c>git log --topo-order</c>, no --first-parent), reads
        /// each version with <c>git show</c>, and hashes every body with the product's own functions. The file
        /// is written with LF line endings and no timestamp, so the same history gives the same bytes; compare
        /// a regeneration with the committed BLOB (<c>git show HEAD:&lt;path&gt;</c>), not the checkout, which
        /// core.autocrlf may hold as CRLF. Optional SQLTRIAGE_GENERATE_BODY_HISTORY_REPORT=&lt;directory&gt;
        /// receives unregistered.json: every non-current body T2 would name, panel bodies verbatim from their
        /// last commit, for the registration step.
        /// </summary>
        [LiveFact("SQLTRIAGE_GENERATE_BODY_HISTORY")]
        public void Generate_the_history_file_from_git()
        {
            var repo = LiveFactAttribute.RequireArmed("SQLTRIAGE_GENERATE_BODY_HISTORY");
            var reportDir = Environment.GetEnvironmentVariable("SQLTRIAGE_GENERATE_BODY_HISTORY_REPORT");

            var baseSha = Git(repo, "log", "-1", "--format=%H", "HEAD", "--", AlertsFile, PanelsFile, ScriptsFile).Trim();
            Assert.Matches("^[0-9a-f]{40}$", baseSha);

            var alerts = Walk(repo, AlertsFile, text => AllAlerts(text).Select(x => (x.Key, (object)x.Alert)));
            var panels = Walk(repo, PanelsFile, text => AllPanels(text).Select(x => (x.Key, (object)x.Panel)));
            var scripts = Walk(repo, ScriptsFile, text => AllScripts(text).Select(x => (x.Key, (object?)x.Query ?? NoQuery)));

            var sb = new StringBuilder();
            sb.Append("{\n");
            sb.Append("  \"_comment\": ").Append(Q("Every distinct body each shipped alert, dashboard panel and script output query "
                + "has carried in any commit reachable from base that touched its file. GENERATED by "
                + "ShippedConfigBodyHistoryCensusTests.Generate_the_history_file_from_git; do not hand-edit except to add an "
                + "exemption with a cite. ShippedConfigBodyHistoryCensusTests reads it.")).Append(",\n");
            sb.Append("  \"base\": ").Append(Q(baseSha)).Append(",\n");

            var removed = new List<string>();
            var unregistered = new JsonObject { ["alerts"] = new JsonArray(), ["panels"] = new JsonArray(), ["scripts"] = new JsonArray() };
            var exemptions = new List<string>();
            var totals = new StringBuilder();

            // alerts
            var registeredSig = AlertDefinitionMigrator.SupersededDefinitionSignatures;
            var registeredFacts = AlertDefinitionMigrator.SupersededCatalogueFacts;
            int savedDiffering = 0, savedEqualsCurrent = 0;
            var alertKeys = WriteSection(sb, "alerts", alerts, removed,
                body => { var a = AlertIdentity((JsonObject)body); return (a, $"\"signature\": {Q(a.Signature)}, \"savedSignature\": {Q(a.SavedSignature!)}, \"facts\": {Q(a.Facts)}, \"valueKind\": {a.ValueKind ?? "null"}"); },
                (key, identity, currentIdentity, first, last, lastBody) =>
                {
                    var b = (AlertBody)identity; var now = (AlertBody)currentIdentity;
                    registeredSig.TryGetValue(key, out var s); registeredFacts.TryGetValue(key, out var f);
                    string? rule = null;
                    if (b.Signature != now.Signature) { if (s == null || !s.Contains(b.Signature)) rule = "signature"; }
                    else if (b.Facts != now.Facts) { if ((f == null || !f.Contains(b.Facts)) && (s == null || !s.Contains(b.Signature))) rule = "facts"; }
                    else if (b.ValueKind is not null) rule = "valueKind-only";
                    if (rule != null)
                        unregistered["alerts"]!.AsArray().Add(new JsonObject
                        {
                            ["id"] = key, ["rule"] = rule, ["signature"] = b.Signature, ["facts"] = b.Facts,
                            ["first"] = first, ["last"] = last, ["body"] = ((JsonObject)lastBody).DeepClone(),
                        });
                    // A1-2: the body as the app saves it, when that shape hashes differently from the raw body.
                    if (b.SavedSignature != b.Signature)
                    {
                        savedDiffering++;
                        if (b.SavedSignature == now.Signature) savedEqualsCurrent++;
                        else if (s == null || !s.Contains(b.SavedSignature!))
                            unregistered["alerts"]!.AsArray().Add(new JsonObject
                            {
                                ["id"] = key, ["rule"] = "saved-signature", ["signature"] = b.SavedSignature, ["facts"] = b.Facts,
                                ["first"] = first, ["last"] = last, ["body"] = ((JsonObject)lastBody).DeepClone(),
                            });
                    }
                });
            totals.Append($"alerts: commits {alerts.Commits.Count}, keys ever {alerts.Bodies.Count}, shipped keys {alertKeys.Keys}, "
                + $"distinct bodies (shipped keys) {alertKeys.Bodies}, non-current {alertKeys.NonCurrent}, "
                + $"distinct signatures {alerts.Bodies.Values.Sum(v => v.Select(e => ((AlertBody)e.Identity).Signature).Distinct().Count())}, "
                + $"non-current bodies whose app-saved signature differs from the raw one {savedDiffering} "
                + $"(of which equal to the current signature {savedEqualsCurrent})\n");

            // panels
            var registeredPanels = RegisteredPanelKeys(SupersededPanelsJson());
            var panelKeys = WriteSection(sb, "panels", panels, removed,
                body => { var p = PanelIdentity((JsonObject)body); return (p, $"\"raw\": {Q(p.Raw)}, \"key\": {(p.Key is null ? "null" : Q(p.Key))}"); },
                (key, identity, currentIdentity, first, last, lastBody) =>
                {
                    var b = (PanelBody)identity; var now = (PanelBody)currentIdentity;
                    if (b.Key != null && b.Key == now.Key) return;   // current to the model
                    if (b.Key is null)
                    {
                        exemptions.Add($"    {{\"kind\": \"panel\", \"key\": {Q(key)}, \"hash\": {Q(b.Raw)}, \"cite\": "
                            + $"{Q(GeneratedExemptionCite($"no match key: the current PanelDefinition model cannot read this body (first {first}, last {last}), so no install can hold it and the migrator can never match it"))}}}");
                        return;
                    }
                    registeredPanels.TryGetValue(key, out var set);
                    if (set == null || !set.Contains(b.Key))
                        unregistered["panels"]!.AsArray().Add(new JsonObject
                        {
                            ["key"] = key, ["raw"] = b.Raw, ["matchKey"] = b.Key, ["first"] = first, ["last"] = last,
                            ["panel"] = ((JsonObject)lastBody).DeepClone(),
                        });
                });
            totals.Append($"panels: commits {panels.Commits.Count}, keys ever {panels.Bodies.Count}, shipped keys {panelKeys.Keys}, "
                + $"distinct raw bodies (shipped keys) {panelKeys.Bodies}, non-current raw {panelKeys.NonCurrent}, "
                + $"distinct match keys (shipped keys) {panels.Bodies.Where(kv => panels.AtTip.Contains(kv.Key)).Sum(kv => kv.Value.Select(e => ((PanelBody)e.Identity).Key).Distinct().Count())}, "
                + $"null match keys {exemptions.Count}\n");

            // scripts
            var scriptKeys = WriteSection(sb, "scripts", scripts, removed,
                body => { var h = ReferenceEquals(body, NoQuery) ? null : ScriptIdentity((string)body); return (h ?? "none", $"\"hash\": {(h is null ? "null" : Q(h))}"); },
                (key, identity, currentIdentity, first, last, lastBody) =>
                {
                    var h = (string)identity;
                    if (h == "none") return;
                    if (!ScriptConfigurationMigrator.SupersededOutputQueries.TryGetValue(h, out var owner)
                        || !string.Equals(owner, key, StringComparison.OrdinalIgnoreCase))
                        unregistered["scripts"]!.AsArray().Add(new JsonObject { ["scriptPath"] = key, ["hash"] = h, ["first"] = first, ["last"] = last });
                });
            totals.Append($"scripts: commits {scripts.Commits.Count}, keys ever {scripts.Bodies.Count}, shipped keys {scriptKeys.Keys}, "
                + $"distinct bodies (shipped keys) {scriptKeys.Bodies}, non-current {scriptKeys.NonCurrent}\n");

            sb.Append("  \"exemptions\": [");
            if (exemptions.Count > 0) sb.Append('\n').Append(string.Join(",\n", exemptions)).Append("\n  ");
            sb.Append("]\n}\n");

            var outPath = Path.Combine(repo, HistoryRelativePath.Replace('/', Path.DirectorySeparatorChar));
            File.WriteAllBytes(outPath, new UTF8Encoding(false).GetBytes(sb.ToString()));

            totals.Append($"unregistered: alerts {unregistered["alerts"]!.AsArray().Count} "
                + $"(signature {unregistered["alerts"]!.AsArray().Count(n => Str(n!["rule"]) == "signature")}, "
                + $"facts {unregistered["alerts"]!.AsArray().Count(n => Str(n!["rule"]) == "facts")}, "
                + $"saved-signature {unregistered["alerts"]!.AsArray().Count(n => Str(n!["rule"]) == "saved-signature")}, "
                + $"valueKind-only {unregistered["alerts"]!.AsArray().Count(n => Str(n!["rule"]) == "valueKind-only")}) over "
                + $"{unregistered["alerts"]!.AsArray().Select(n => Str(n!["id"])).Distinct().Count()} ids, "
                + $"panels {unregistered["panels"]!.AsArray().Count} over {unregistered["panels"]!.AsArray().Select(n => Str(n!["key"])).Distinct().Count()} keys, "
                + $"scripts {unregistered["scripts"]!.AsArray().Count}\n");
            totals.Append($"removed keys ({removed.Count}): {string.Join(", ", removed)}\n");
            totals.Append($"history file: {outPath} ({new FileInfo(outPath).Length} bytes), base {baseSha}\n");
            _out.WriteLine(totals.ToString());
            foreach (var n in unregistered["alerts"]!.AsArray())
                _out.WriteLine($"UNREGISTERED alert {Str(n!["id"])} rule={Str(n["rule"])} sig={Str(n["signature"])} facts={Str(n["facts"])} first={Str(n["first"])} last={Str(n["last"])}");
            foreach (var n in unregistered["panels"]!.AsArray())
                _out.WriteLine($"UNREGISTERED panel {Str(n!["key"])} raw={Str(n["raw"])} key={Str(n["matchKey"])} first={Str(n["first"])} last={Str(n["last"])}");
            foreach (var n in unregistered["scripts"]!.AsArray())
                _out.WriteLine($"UNREGISTERED script {Str(n!["scriptPath"])} hash={Str(n["hash"])} first={Str(n["first"])} last={Str(n["last"])}");

            if (!string.IsNullOrWhiteSpace(reportDir))
            {
                Directory.CreateDirectory(reportDir);
                unregistered["totals"] = totals.ToString();
                File.WriteAllText(Path.Combine(reportDir, "unregistered.json"),
                    unregistered.ToJsonString(new JsonSerializerOptions { WriteIndented = true, Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping }),
                    new UTF8Encoding(false));
            }
        }

        private static readonly object NoQuery = new();

        private static string Q(string s) => JsonSerializer.Serialize(s);

        /// <summary>One file's walk: per key, every distinct body (by identity) in first-appearance order, with
        /// its first and last commit and its last-seen body; the keys the newest commit carries.</summary>
        private sealed class History
        {
            public List<string> Commits { get; } = new();
            public Dictionary<string, List<(object Identity, string First, string Last, object LastBody, string Line)>> Bodies { get; } = new(StringComparer.Ordinal);
            public Dictionary<string, object> CurrentBody { get; } = new(StringComparer.Ordinal);
            public HashSet<string> AtTip { get; } = new(StringComparer.Ordinal);
            public List<(string Sha, List<(string Key, object Body)> Items)>? Raw { get; set; }
        }

        private static History Walk(string repo, string file, Func<string, IEnumerable<(string Key, object Body)>> enumerate)
        {
            var history = new History();
            var commits = Git(repo, "log", "--topo-order", "--format=%H", "HEAD", "--", file)
                .Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Reverse().ToList();
            Assert.NotEmpty(commits);
            history.Commits.AddRange(commits);
            var perCommit = new List<(string Sha, List<(string Key, object Body)> Items)>();
            foreach (var sha in commits)
            {
                var text = Git(repo, "show", sha + ":" + file);
                if (text.Length > 0 && text[0] == '\uFEFF') text = text.Substring(1);
                perCommit.Add((sha, enumerate(text).ToList()));
            }
            var tip = perCommit[^1];
            foreach (var (key, body) in tip.Items)
            {
                history.AtTip.Add(key);
                history.CurrentBody.TryAdd(key, body);   // first wins, as the migrators index the shipped file
            }
            history.Raw = perCommit;
            return history;
        }

        private static (int Keys, int Bodies, int NonCurrent) WriteSection(
            StringBuilder sb, string name, History history, List<string> removed,
            Func<object, (object Identity, string Line)> identify,
            Action<string, object, object, string, string, object> onNonCurrent)
        {
            // Accumulate identities in commit order.
            foreach (var (sha, items) in history.Raw!)
                foreach (var (key, body) in items)
                {
                    var (identity, line) = identify(body);
                    if (!history.Bodies.TryGetValue(key, out var list)) history.Bodies[key] = list = new();
                    var i = list.FindIndex(e => Equals(e.Identity, identity));
                    if (i < 0) list.Add((identity, sha, sha, body, line));
                    else list[i] = (list[i].Identity, list[i].First, sha, body, line);
                }

            foreach (var key in history.Bodies.Keys.Where(k => !history.AtTip.Contains(k)).OrderBy(k => k, StringComparer.Ordinal))
                removed.Add(name + ":" + key);

            int keys = 0, bodies = 0, nonCurrent = 0;
            sb.Append($"  \"{name}\": {{\n");
            var shippedKeys = history.Bodies.Keys.Where(k => history.AtTip.Contains(k)).OrderBy(k => k, StringComparer.Ordinal).ToList();
            for (var k = 0; k < shippedKeys.Count; k++)
            {
                var key = shippedKeys[k];
                var list = history.Bodies[key];
                var (currentIdentity, currentLine) = identify(history.CurrentBody[key]);
                keys++;
                sb.Append("    ").Append(Q(key)).Append(": {\n");
                sb.Append("      \"current\": {").Append(currentLine).Append("},\n");
                sb.Append("      \"bodies\": [\n");
                for (var b = 0; b < list.Count; b++)
                {
                    var e = list[b];
                    bodies++;
                    if (!Equals(e.Identity, currentIdentity))
                    {
                        nonCurrent++;
                        onNonCurrent(key, e.Identity, currentIdentity, e.First, e.Last, e.LastBody);
                    }
                    sb.Append("        {").Append(e.Line).Append($", \"first\": {Q(e.First)}, \"last\": {Q(e.Last)}}}");
                    sb.Append(b < list.Count - 1 ? ",\n" : "\n");
                }
                sb.Append("      ]\n");
                sb.Append("    }").Append(k < shippedKeys.Count - 1 ? ",\n" : "\n");
            }
            sb.Append("  },\n");
            return (keys, bodies, nonCurrent);
        }

        private static string Git(string repo, params string[] args)
        {
            var psi = new ProcessStartInfo("git")
            {
                WorkingDirectory = repo,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                StandardOutputEncoding = new UTF8Encoding(false),
            };
            psi.ArgumentList.Add("-c");
            psi.ArgumentList.Add("core.quotepath=off");
            foreach (var a in args) psi.ArgumentList.Add(a);
            var git = BoundedProcess.RunOrFail(psi, TimeSpan.FromSeconds(300), "git " + string.Join(' ', args));
            Assert.True(git.ExitCode == 0, $"git {string.Join(' ', args)} exited {git.ExitCode} in {repo}: {git.Stderr}");
            return git.Stdout;
        }
    }
}
