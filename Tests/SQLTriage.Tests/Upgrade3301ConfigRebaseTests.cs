/* In the name of God, the Merciful, the Compassionate */

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using SQLTriage.Data;
using Xunit;
using Xunit.Abstractions;

namespace SQLTriage.Tests
{
    /// <summary>
    /// ratchet. An install upgraded from build 3301 (dev <c>a7be881</c>) kept the old bodies of alert
    /// <c>deadlock_rate</c> and panels <c>livequerystats/livequerystats.plan_cache_hit</c> and
    /// <c>correlation/queryperf.batch_requests</c> (release gate of client build 4215, F1 and F2). These tests run
    /// the migrators the way an upgrade runs them (AlertDefinitionService: EnsureShippedProperties, then
    /// RepairSupersededDefinitions; DashboardConfigService: RepairSupersededPanels) over the WHOLE a7be881 files.
    ///
    /// <para>FIXTURES, extracted by script with <c>git show a7be881:Config/alert-definitions.json</c> and
    /// <c>git show a7be881:Config/dashboard-config.json</c> and compared back to those blobs byte for byte:
    /// <c>prelane-3301-alert-definitions-a7be881.json</c> and <c>prelane-3301-dashboard-config-a7be881.json</c>.
    /// <c>prelane-3301-script-configurations-c3e91cd.json</c> is <c>git show c3e91cd:Config/script-configurations.json</c>,
    /// the only version that carried the two script output queries this lane registers.
    /// <c>prelane-3301-alert-definitions-a0c9566.json</c> is <c>git show a0c9566:Config/alert-definitions.json</c>
    /// (blob <c>1a5eca4e</c>, byte-identical; fix round 1, A1-2): 58 of its 61 alerts shipped with no operator.
    /// <c>prelane-3301-prose-only-alerts.json</c> holds every old alert body registered in
    /// <c>AlertDefinitionMigrator.SupersededCatalogueFacts</c> whose signature is STILL the current shipped one,
    /// each as the generator read it from <c>git show &lt;last commit&gt;:Config/alert-definitions.json</c> (values
    /// unchanged; re-serialised). A lane that changes an alert's measurement removes that alert from the fixture: an
    /// upgrade over its old body is then a signature re-base, which moves the name and description too (ruling G3).
    /// os_paging left it in lane service-first-U2 (2026-09-29); its old body's signature is registered in
    /// <c>SupersededDefinitionSignatures</c>, guarded by <c>SupersededDefinitionRebaseTests</c> and
    /// <c>ShippedConfigBodyHistoryCensusTests.T2_every_non_current_history_body_is_registered</c>.
    /// <c>An_old_install_comes_out_on_the_current_alerts_as_shipped_and_as_the_app_saved_it</c> re-bases the exact
    /// a7be881 body by either rule, so it is not the guard of that registration.</para>
    /// </summary>
    public class Upgrade3301ConfigRebaseTests
    {
        private readonly ITestOutputHelper _out;
        public Upgrade3301ConfigRebaseTests(ITestOutputHelper output) => _out = output;

        /// <summary>Panel keys a7be881 carried that no longer ship: they stay on an old install as they were.</summary>
        private static readonly string[] RemovedPanelKeys = { "sessions/sessions.bubble", "sessions/sessions.top" };

        /// <summary>Panel keys the shipped file renamed; the re-base gives each its shippedPanelId.</summary>
        private static readonly string[] RenamedPanelKeys = { "instance/repo.file_stats", "instance/repo.checks", "longqueries/repo.long_queries" };

        private static string Fixture(string name) =>
            Path.Combine(RawPassedScan.RepoRoot().FullName, "Tests", "SQLTriage.Tests", "Fixtures", name);

        private static string Facts(JsonObject alert) => AlertDefinitionMigrator.CatalogueFactsSignature(alert);
        private static string Sig(JsonObject alert) => AlertDefinitionMigrator.DefinitionSignature(alert);

        /// <summary>Per renamed key, the shippedPanelId its superseded entries name.</summary>
        private static Dictionary<string, string> ShippedPanelIds()
        {
            var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var node in JsonNode.Parse(ShippedConfigBodyHistoryCensusTests.SupersededPanelsJson())!["supersededPanels"]!.AsArray())
            {
                var e = node!.AsObject();
                if (e["shippedPanelId"] is JsonValue v && v.TryGetValue<string>(out var target))
                    result.TryAdd((string)e["dashboardId"]! + "/" + (string)e["panelId"]!, (string)e["dashboardId"]! + "/" + target);
            }
            return result;
        }

        [Fact]
        public void A_3301_install_comes_out_on_the_current_bodies()
        {
            var dir = Path.Combine(Path.GetTempPath(), "sqlt-upgrade3301-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(dir);
            try
            {
                var alertsPath = Path.Combine(dir, "alert-definitions.json");
                var panelsPath = Path.Combine(dir, "dashboard-config.json");
                File.Copy(Fixture("prelane-3301-alert-definitions-a7be881.json"), alertsPath);
                File.Copy(Fixture("prelane-3301-dashboard-config-a7be881.json"), panelsPath);
                var fixturePanels = ShippedConfigBodyHistoryCensusTests.AllPanels(File.ReadAllText(panelsPath)).ToList();
                var fixtureAlertIds = ShippedConfigBodyHistoryCensusTests.AlertsById(File.ReadAllText(alertsPath)).Keys.ToList();

                // The upgrade's own order (AlertDefinitionService, DashboardConfigService).
                AlertDefinitionMigrator.EnsureShippedProperties(alertsPath, NullLogger.Instance);
                var rebasedAlerts = AlertDefinitionMigrator.RepairSupersededDefinitions(alertsPath, NullLogger.Instance);
                var rebasedPanels = DashboardConfigMigrator.RepairSupersededPanels(panelsPath, NullLogger.Instance);
                _out.WriteLine($"re-based {rebasedAlerts.Count} alerts and {rebasedPanels.Count} panels out of {fixtureAlertIds.Count} alerts and {fixturePanels.Count} panels");

                Assert.Contains("deadlock_rate", rebasedAlerts, StringComparer.OrdinalIgnoreCase);
                Assert.Contains("livequerystats/livequerystats.plan_cache_hit", rebasedPanels.Select(k => k.Replace('␟', '/')), StringComparer.OrdinalIgnoreCase);
                Assert.Contains("correlation/queryperf.batch_requests", rebasedPanels.Select(k => k.Replace('␟', '/')), StringComparer.OrdinalIgnoreCase);

                // Every alert ends signature- AND facts-equal to the current shipped one.
                var shippedAlerts = ShippedConfigBodyHistoryCensusTests.AlertsById(ShippedConfigBodyHistoryCensusTests.ShippedAlertsJson());
                var after = ShippedConfigBodyHistoryCensusTests.AlertsById(File.ReadAllText(alertsPath));
                var failures = new List<string>();
                Assert.True(after.Count == fixtureAlertIds.Count && after.Count > 0,
                    $"the upgraded file holds {after.Count} alerts, the fixture {fixtureAlertIds.Count}; a migrator never adds or removes one");
                foreach (var (id, alert) in after)
                {
                    if (!shippedAlerts.TryGetValue(id, out var shipped)) { failures.Add($"alert {id}: no longer ships"); continue; }
                    if (Sig(alert) != Sig(shipped)) failures.Add($"alert {id}: signature {Sig(alert)} is not the current {Sig(shipped)}");
                    else if (Facts(alert) != Facts(shipped)) failures.Add($"alert {id}: catalogue facts {Facts(alert)} are not the current {Facts(shipped)}");
                }

                // Every panel ends MatchKey-equal to the current shipped one, except the removed and renamed keys.
                var shippedPanels = ShippedConfigBodyHistoryCensusTests.PanelsByKey(ShippedConfigBodyHistoryCensusTests.ShippedPanelsJson());
                var afterPanels = ShippedConfigBodyHistoryCensusTests.AllPanels(File.ReadAllText(panelsPath)).ToList();
                var afterByKey = afterPanels.GroupBy(p => p.Key, StringComparer.OrdinalIgnoreCase).ToDictionary(g => g.Key, g => g.First().Panel, StringComparer.OrdinalIgnoreCase);
                var renamedTo = ShippedPanelIds();
                var fixtureByKey = fixturePanels.GroupBy(p => p.Key, StringComparer.OrdinalIgnoreCase).ToDictionary(g => g.Key, g => g.First().Panel, StringComparer.OrdinalIgnoreCase);
                Assert.True(fixtureByKey.Count > 0, "the a7be881 dashboard fixture enumerated zero panels");
                var exemptedPanels = ShippedConfigBodyHistoryCensusTests.Exemptions(ShippedConfigBodyHistoryCensusTests.ReadHistory(), "panel");
                var removedSeen = 0;
                var renamedSeen = 0;
                foreach (var (key, before) in fixtureByKey)
                {
                    if (RemovedPanelKeys.Contains(key, StringComparer.OrdinalIgnoreCase))
                    {
                        removedSeen++;
                        if (!afterByKey.TryGetValue(key, out var kept)
                            || DashboardConfigMigrator.CanonicalPanel(kept) != DashboardConfigMigrator.CanonicalPanel(before))
                            failures.Add($"panel {key}: removed from the shipped file, so it must stay exactly as it was");
                        continue;
                    }
                    if (RenamedPanelKeys.Contains(key, StringComparer.OrdinalIgnoreCase))
                    {
                        renamedSeen++;
                        if (afterByKey.ContainsKey(key)) failures.Add($"panel {key}: still under its old id after the re-base");
                        if (!renamedTo.TryGetValue(key, out var target)) { failures.Add($"panel {key}: no shippedPanelId in the catalogue"); continue; }
                        if (!afterByKey.TryGetValue(target, out var moved) || !shippedPanels.TryGetValue(target, out var shippedTarget)
                            || DashboardConfigMigrator.MatchKey(moved) != DashboardConfigMigrator.MatchKey(shippedTarget))
                            failures.Add($"panel {key}: did not end as the current {target}");
                        continue;
                    }
                    if (!shippedPanels.TryGetValue(key, out var shippedPanel)) { failures.Add($"panel {key}: at a7be881 but not shipped now, and not a named removal or rename"); continue; }
                    if (!afterByKey.TryGetValue(key, out var result)) { failures.Add($"panel {key}: missing after the upgrade"); continue; }
                    // A body the history names as a REVIEWED panel exemption is deliberately NOT re-based: it must come out
                    // exactly as it went in, and it is checked BEFORE the current-body test, so a re-base of an exempt body
                    // fails here even though it ends current (gate B1). 2026-10-12, app-querystore-exclude-tooling: the Query
                    // Store panels' tooling filter is held back from existing installs, because the panels that show what it
                    // leaves out can never be added to one; queue item app-config-migrator-add-panels.
                    if (exemptedPanels.Contains(("panel", key, ShippedConfigBodyHistoryCensusTests.PanelIdentity(before).Raw)))
                    {
                        if (DashboardConfigMigrator.CanonicalPanel(result) != DashboardConfigMigrator.CanonicalPanel(before))
                            failures.Add($"panel {key}: a reviewed history exemption, so it must come out exactly as it went in");
                        else _out.WriteLine($"panel {key}: kept as it was, a reviewed history exemption");
                        continue;
                    }
                    if (DashboardConfigMigrator.MatchKey(result) != DashboardConfigMigrator.MatchKey(shippedPanel))
                        failures.Add($"panel {key}: not the current shipped body after the upgrade");
                }
                Assert.True(failures.Count == 0, $"{failures.Count} item(s) not current after upgrading a 3301 install:\n" + string.Join("\n", failures));
                Assert.Equal(RemovedPanelKeys.Length, removedSeen);
                Assert.Equal(RenamedPanelKeys.Length, renamedSeen);

                // A second start rewrites nothing.
                Assert.Empty(AlertDefinitionMigrator.RepairSupersededDefinitions(alertsPath, NullLogger.Instance));
                Assert.Empty(DashboardConfigMigrator.RepairSupersededPanels(panelsPath, NullLogger.Instance));
            }
            finally
            {
                Directory.Delete(dir, recursive: true);
            }
        }

        /// <summary>F8: one Stopwatch reading of the panel re-base over the a7be881 file, with the catalogue this
        /// build embeds. It runs on EVERY start (the DashboardConfigService constructor), not only on upgrade.
        /// Reported, not asserted against a budget.</summary>
        [Fact]
        public void The_panel_rebase_over_a_3301_install_is_timed()
        {
            var installed = File.ReadAllText(Fixture("prelane-3301-dashboard-config-a7be881.json"));
            var shipped = ShippedConfigBodyHistoryCensusTests.ShippedPanelsJson();
            var superseded = ShippedConfigBodyHistoryCensusTests.SupersededPanelsJson();
            var sw = Stopwatch.StartNew();
            var ok = DashboardConfigMigrator.TryRepairSupersededPanels(installed, shipped, superseded, out _, out var repaired);
            sw.Stop();
            _out.WriteLine($"F8 TryRepairSupersededPanels over a7be881: {sw.ElapsedMilliseconds} ms, re-based {repaired.Count}");
            Assert.True(ok);
        }

        /// <summary>Fix round 1, A1-2 (gate G2, verifier V2): an old install's alerts come out current whether the
        /// file is as it shipped or as the app SAVED it. Any enable/disable or threshold save rewrites the whole file
        /// through the alert model, which writes operator "greater_than" into the a0c9566 bodies that shipped with
        /// none; before A1-2, 7 ids on such a file kept their a0c9566 queries. Same shape as
        /// DashboardConfigMigratorSavedShapeTests for panels. The saved shape uses the CURRENT model
        /// (ShippedConfigBodyHistoryCensusTests.AlertsSavedShape; that a0c9566's own model gives the same shape is
        /// believed, not run). ONE reviewed exception (fix round 2, A2-1, gate 2 R2-1): an alert whose signature after
        /// the upgrade is a REVIEWED alert exemption of the history is kept as it is, and named in the output; today
        /// that is only tempdb_files_unequal's app-saved a0c9566 shape, which keeps warning 10.</summary>
        [Theory]
        [InlineData("prelane-3301-alert-definitions-a0c9566.json")]
        [InlineData("prelane-3301-alert-definitions-a7be881.json")]
        public void An_old_install_comes_out_on_the_current_alerts_as_shipped_and_as_the_app_saved_it(string fixture)
        {
            var shippedAlerts = ShippedConfigBodyHistoryCensusTests.AlertsById(ShippedConfigBodyHistoryCensusTests.ShippedAlertsJson());
            var exempted = ShippedConfigBodyHistoryCensusTests.Exemptions(ShippedConfigBodyHistoryCensusTests.ReadHistory(), "alert");
            var raw = File.ReadAllText(Fixture(fixture));
            var failures = new List<string>();
            var checkedCount = 0;
            foreach (var (shape, text) in new[] { ("as shipped", raw), ("as the app saved it", ShippedConfigBodyHistoryCensusTests.AlertsSavedShape(raw)) })
            {
                var dir = Path.Combine(Path.GetTempPath(), "sqlt-upgrade3301-" + Guid.NewGuid().ToString("N"));
                Directory.CreateDirectory(dir);
                try
                {
                    var path = Path.Combine(dir, "alert-definitions.json");
                    File.WriteAllText(path, text);
                    AlertDefinitionMigrator.EnsureShippedProperties(path, NullLogger.Instance);
                    var rebased = AlertDefinitionMigrator.RepairSupersededDefinitions(path, NullLogger.Instance);
                    var after = ShippedConfigBodyHistoryCensusTests.AlertsById(File.ReadAllText(path));
                    _out.WriteLine($"{fixture} {shape}: re-based {rebased.Count} of {after.Count} alerts");
                    Assert.True(after.Count > 0, $"{fixture} {shape}: zero alerts enumerated");
                    foreach (var (id, alert) in after)
                    {
                        if (!shippedAlerts.TryGetValue(id, out var shipped)) { failures.Add($"{shape}: alert {id} no longer ships"); continue; }
                        checkedCount++;
                        if (Sig(alert) != Sig(shipped) && exempted.Contains(("alert", id, Sig(alert))))
                            _out.WriteLine($"{fixture} {shape}: alert {id} kept at signature {Sig(alert)}, a reviewed history exemption (A2-1)");
                        else if (Sig(alert) != Sig(shipped)) failures.Add($"{shape}: alert {id} signature {Sig(alert)} is not the current {Sig(shipped)}");
                        else if (Facts(alert) != Facts(shipped)) failures.Add($"{shape}: alert {id} catalogue facts {Facts(alert)} are not the current {Facts(shipped)}");
                    }
                    var second = AlertDefinitionMigrator.RepairSupersededDefinitions(path, NullLogger.Instance);
                    if (second.Count > 0) failures.Add($"{shape}: a second start re-based [{string.Join(", ", second)}] again");
                }
                finally
                {
                    Directory.Delete(dir, recursive: true);
                }
            }
            Assert.True(checkedCount > 0);
            Assert.True(failures.Count == 0, $"{fixture}: {failures.Count} alert(s) not current after the upgrade:\n" + string.Join("\n", failures));
        }

        /// <summary>Fix round 2, A2-1 (gate 2, R2-1): an operator who sets tempdb_files_unequal's warning to 10 on the
        /// CURRENT query, saved through the app, keeps 10 on every start. That saved file is byte-identical to the
        /// app-saved a0c9566 body, so its signature is a REVIEWED exemption in the history and is NOT registered in
        /// SupersededDefinitionSignatures (registered at 8a29fc3, it reverted this edit to 1). Control: the RAW a0c9566
        /// body, whose signature is registered, is re-based in the same harness.</summary>
        [Fact]
        public void An_operator_warning_of_10_on_tempdb_files_unequal_saved_through_the_app_is_kept()
        {
            const string id = "tempdb_files_unequal";
            var shippedJson = ShippedConfigBodyHistoryCensusTests.ShippedAlertsJson();

            JsonObject Catalogue(Action<JsonArray, int> change)
            {
                var root = JsonNode.Parse(shippedJson)!.AsObject();
                var list = root["alerts"]!.AsArray();
                var index = list.Select((n, i) => (n, i)).Single(x => string.Equals((string?)x.n!["id"], id, StringComparison.OrdinalIgnoreCase)).i;
                change(list, index);
                return root;
            }

            (IReadOnlyList<string> Rebased, JsonObject After) Start(string text)
            {
                var dir = Path.Combine(Path.GetTempPath(), "sqlt-upgrade3301-a2-" + Guid.NewGuid().ToString("N"));
                Directory.CreateDirectory(dir);
                try
                {
                    var path = Path.Combine(dir, "alert-definitions.json");
                    File.WriteAllText(path, text);
                    var rebased = new List<string>();
                    for (var start = 1; start <= 2; start++)
                    {
                        AlertDefinitionMigrator.EnsureShippedProperties(path, NullLogger.Instance);
                        rebased.AddRange(AlertDefinitionMigrator.RepairSupersededDefinitions(path, NullLogger.Instance));
                    }
                    return (rebased, ShippedConfigBodyHistoryCensusTests.AlertsById(File.ReadAllText(path))[id]);
                }
                finally
                {
                    Directory.Delete(dir, recursive: true);
                }
            }

            var edited = Catalogue((list, i) => list[i]!["thresholds"]!.AsObject()["warning"] = 10);
            var saved = ShippedConfigBodyHistoryCensusTests.AlertsSavedShape(edited.ToJsonString());
            var savedSig = Sig(ShippedConfigBodyHistoryCensusTests.AlertsById(saved)[id]);
            Assert.Contains(("alert", id, savedSig), ShippedConfigBodyHistoryCensusTests.Exemptions(ShippedConfigBodyHistoryCensusTests.ReadHistory(), "alert"));
            Assert.False(AlertDefinitionMigrator.SupersededDefinitionSignatures.TryGetValue(id, out var set) && set.Contains(savedSig),
                $"{id}: the operator's warning=10 shape {savedSig} is registered in SupersededDefinitionSignatures, so it reverts on every start (R2-1)");

            var (rebased, after) = Start(saved);
            _out.WriteLine($"{id} warning=10 saved through the app (signature {savedSig}): re-based [{string.Join(", ", rebased)}], after thresholds {after["thresholds"]?.ToJsonString()}");
            Assert.DoesNotContain(id, rebased, StringComparer.OrdinalIgnoreCase);
            Assert.Equal(10.0, after["thresholds"]!["warning"]!.GetValue<double>());

            var a0c9566 = ShippedConfigBodyHistoryCensusTests.AlertsById(File.ReadAllText(Fixture("prelane-3301-alert-definitions-a0c9566.json")))[id];
            var old = Catalogue((list, i) => list[i] = a0c9566.DeepClone());
            var (controlRebased, controlAfter) = Start(old.ToJsonString());
            _out.WriteLine($"control: raw a0c9566 body (signature {Sig(a0c9566)}): re-based [{string.Join(", ", controlRebased)}], after thresholds {controlAfter["thresholds"]?.ToJsonString()}");
            Assert.Contains(id, controlRebased, StringComparer.OrdinalIgnoreCase);
            Assert.Equal(Sig(ShippedConfigBodyHistoryCensusTests.AlertsById(shippedJson)[id]), Sig(controlAfter));
        }

        // ── Ruling W1: the catalogue-facts match rule ─────────────────────────────────────────────

        private static List<JsonObject> ProseOnlyBodies()
        {
            var bodies = JsonNode.Parse(File.ReadAllText(Fixture("prelane-3301-prose-only-alerts.json")))!["alerts"]!.AsArray()
                .Select(n => JsonNode.Parse(n!.ToJsonString(), new JsonNodeOptions { PropertyNameCaseInsensitive = true })!.AsObject()).ToList();
            Assert.NotEmpty(bodies);
            return bodies;
        }

        private static string Id(JsonObject alert) => (string)alert["id"]!;

        /// <summary>The shipped catalogue as an install, with ONE alert replaced, run through the upgrade's two
        /// pure steps (TryMerge as EnsureShippedProperties, then the re-base).</summary>
        private static (bool Rebased, JsonObject After) Upgrade(JsonObject alert)
        {
            var shippedJson = ShippedConfigBodyHistoryCensusTests.ShippedAlertsJson();
            var root = JsonNode.Parse(shippedJson)!.AsObject();
            var list = root["alerts"]!.AsArray();
            var index = list.Select((n, i) => (n, i)).Single(x => string.Equals((string)x.n!["id"]!, Id(alert), StringComparison.OrdinalIgnoreCase)).i;
            list[index] = alert.DeepClone();
            var installed = root.ToJsonString();
            if (AlertDefinitionMigrator.TryMerge(installed, shippedJson, out var merged, out _) && merged is not null) installed = merged;
            var rebased = AlertDefinitionMigrator.TryRepairSupersededDefinitions(installed, shippedJson, out var repaired, out var ids);
            Assert.Equal(rebased, ids.Contains(Id(alert), StringComparer.OrdinalIgnoreCase));
            Assert.True(!rebased || ids.Count == 1, $"{Id(alert)}: the re-base touched [{string.Join(", ", ids)}]; only the replaced alert may move");
            var afterJson = repaired ?? installed;
            return (rebased, ShippedConfigBodyHistoryCensusTests.AlertsById(afterJson)[Id(alert)]);
        }

        /// <summary>W1 (i): an installed alert whose catalogue facts equal an old SHIPPED version is re-based, and a
        /// second pass does nothing (WouldChange idempotence).</summary>
        [Fact]
        public void An_old_shipped_prose_body_is_rebased_by_its_catalogue_facts()
        {
            var shipped = ShippedConfigBodyHistoryCensusTests.AlertsById(ShippedConfigBodyHistoryCensusTests.ShippedAlertsJson());
            foreach (var old in ProseOnlyBodies())
            {
                var id = Id(old);
                Assert.True(AlertDefinitionMigrator.SupersededCatalogueFacts.TryGetValue(id, out var set) && set.Contains(Facts(old)),
                    $"{id}: the fixture body's catalogue facts {Facts(old)} are not registered in SupersededCatalogueFacts");
                // The prose-only case: the measurement was current when this fixture was cut. A later lane may have
                // re-based the query (live-wait-stats 2026-10-12: wait_time_anomaly's idle list); then the old body's
                // signature must be a registered superseded signature, and the re-base below still holds.
                if (Sig(shipped[id]) != Sig(old))
                    Assert.True(AlertDefinitionMigrator.SupersededDefinitionSignatures.TryGetValue(id, out var sigs) && sigs.Contains(Sig(old)),
                        $"{id}: the fixture body's query is no longer current and its signature is not registered as superseded");
                var (rebased, after) = Upgrade(old);
                Assert.True(rebased, $"{id}: an untouched old shipped body was not re-based");
                Assert.Equal(Facts(shipped[id]), Facts(after));
                var (again, _) = Upgrade(after);
                Assert.False(again, $"{id}: a re-based alert was re-based again");
            }
        }

        /// <summary>W1 (ii): an operator-renamed alert or an operator-rewritten description is KEPT while its query
        /// and thresholds are current (the facts rule), whether the rest of it is an old shipped body or the
        /// current one. Not always: when the signature rule re-bases an alert's query, its name and description
        /// move to the current wording too, over an operator's rename (ruling G3 by Adrian, 2026-09-26).</summary>
        [Fact]
        public void An_operator_rename_or_rewritten_description_over_a_current_query_is_kept()
        {
            var shipped = ShippedConfigBodyHistoryCensusTests.AlertsById(ShippedConfigBodyHistoryCensusTests.ShippedAlertsJson());
            var cases = 0;
            foreach (var old in ProseOnlyBodies())
            {
                var id = Id(old);
                foreach (var (property, value) in new[] { ("name", "Our own name for this alert"), ("description", "Our own words for this alert.") })
                {
                    foreach (var (shape, body) in new[] { ("old", old), ("current", shipped[id]) })
                    {
                        // An old body whose query a later lane re-based is no longer "over a current query": the
                        // signature rule re-bases it and its wording with it (ruling G3), which the test above covers.
                        // (live-wait-stats 2026-10-12: wait_time_anomaly's idle list.) The current shape still runs.
                        if (shape == "old" && Sig(shipped[id]) != Sig(old)) continue;
                        var edited = body.DeepClone().AsObject();
                        edited[property] = value;
                        var (rebased, after) = Upgrade(edited);
                        cases++;
                        Assert.False(rebased, $"{id}: an operator's own {property} over the {shape} body was re-based");
                        Assert.Equal(value, (string)after[property]!);
                    }
                }
            }
            Assert.True(cases > 0);
        }

        /// <summary>W1 (iii): an install already on the current catalogue is not rewritten.</summary>
        [Fact]
        public void A_current_catalogue_is_not_rewritten()
        {
            var shippedJson = ShippedConfigBodyHistoryCensusTests.ShippedAlertsJson();
            Assert.False(AlertDefinitionMigrator.TryRepairSupersededDefinitions(shippedJson, shippedJson, out var merged, out var ids),
                $"the current catalogue re-based [{string.Join(", ", ids)}]");
            Assert.Null(merged);
        }

        // ── Scripts (ruling S1) ────────────────────────────────────────────────────────────────────

        /// <summary>S1: the c3e91cd script configurations come out with every shipped ScriptPath's current output
        /// query, including SQLDBA.ORG.sp_triage.sql and stpChecklist_Seguranca.sql, registered by this lane.</summary>
        [Fact]
        public void A_c3e91cd_script_configuration_comes_out_on_the_current_output_queries()
        {
            var installed = File.ReadAllText(Fixture("prelane-3301-script-configurations-c3e91cd.json"));
            var shippedJson = ShippedConfigBodyHistoryCensusTests.ShippedScriptsJson();
            Assert.True(ScriptConfigurationMigrator.TryRepairSupersededOutputQueries(installed, shippedJson, out var repaired, out var paths));
            Assert.Contains("SQLDBA.ORG.sp_triage.sql", paths, StringComparer.OrdinalIgnoreCase);
            Assert.Contains("stpChecklist_Seguranca.sql", paths, StringComparer.OrdinalIgnoreCase);
            var shipped = ShippedConfigBodyHistoryCensusTests.ScriptsByPath(shippedJson);
            var checkedCount = 0;
            foreach (var (path, query) in ShippedConfigBodyHistoryCensusTests.AllScripts(repaired!))
            {
                if (!shipped.TryGetValue(path, out var current)) continue;
                checkedCount++;
                Assert.True(query == current, $"{path}: its output query is not the current shipped one after the re-base");
            }
            Assert.True(checkedCount > 0);
            Assert.False(ScriptConfigurationMigrator.TryRepairSupersededOutputQueries(repaired!, shippedJson, out _, out _));
        }

        /// <summary>Fix round 1, A1-1 (gate G1, verifier V1): the log line for a re-based output query claims no
        /// defect. SQLDBA.ORG.sp_triage.sql's and stpChecklist_Seguranca.sql's old queries differed from today's only
        /// in master.dbo qualification (bebc91d), so "it produced a CSV the Export Pack could not read" was false for
        /// them; it was true only for sp_Blitz.sql.</summary>
        [Fact]
        public void A_non_sp_Blitz_output_query_rebase_logs_no_Export_Pack_claim()
        {
            var dir = Path.Combine(Path.GetTempPath(), "sqlt-upgrade3301-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(dir);
            try
            {
                var path = Path.Combine(dir, "script-configurations.json");
                File.Copy(Fixture("prelane-3301-script-configurations-c3e91cd.json"), path);
                var logger = new CapturingLogger();
                var replaced = ScriptConfigurationMigrator.RepairSupersededOutputQueries(path, logger);
                foreach (var script in new[] { "SQLDBA.ORG.sp_triage.sql", "stpChecklist_Seguranca.sql" })
                {
                    Assert.Contains(script, replaced, StringComparer.OrdinalIgnoreCase);
                    var lines = logger.Lines.Where(l => l.Contains(script, StringComparison.OrdinalIgnoreCase)).ToList();
                    Assert.True(lines.Count > 0, $"{script}: re-based, and no log line names it");
                    foreach (var line in lines)
                        Assert.DoesNotContain("Export Pack", line, StringComparison.OrdinalIgnoreCase);
                }
            }
            finally
            {
                Directory.Delete(dir, recursive: true);
            }
        }

        private sealed class CapturingLogger : ILogger
        {
            public List<string> Lines { get; } = new();
            public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
            public bool IsEnabled(Microsoft.Extensions.Logging.LogLevel logLevel) => true;
            public void Log<TState>(Microsoft.Extensions.Logging.LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
                => Lines.Add(formatter(state, exception));
        }
    }
}
