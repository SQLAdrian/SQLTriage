/* In the name of God, the Merciful, the Compassionate */
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json.Nodes;
using SQLTriage.Data;
using Xunit;
using Xunit.Abstractions;

namespace SQLTriage.Tests
{
    /// <summary>
    /// Delivery for lane vss-blind-alerts (2026-09-25). INVARIANT I-V3: every existing install receives guard G4
    /// (THROW 50005 when the login lacks VIEW SERVER STATE) at startup unless that alert's query, unit, operator or
    /// either threshold was changed. The three alerts that read other sessions (long_running_query,
    /// blocked_sessions_count, blocking_process) open with G4, and failed_login_xevent_session, which reads the event
    /// sessions, opens with G5 (THROW 50008; lane gemini-tables-build batch 3, critic B3-D5), as required by
    /// AlertServerStateGuardCensusTests (GuardFor). Its G4 body, shipped 17bfeeb..88cb2dc, is registered too and re-based
    /// by <see cref="An_install_carrying_the_G4_event_session_body_is_rebased_onto_G5"/>.
    ///
    /// <para>Editing <c>Config/alert-definitions.json</c> reaches fresh installs only: the file is protected against
    /// overwrite on upgrade, and <see cref="AlertDefinitionMigrator.RepairSupersededDefinitions"/> re-bases an
    /// installed alert only when its signature is REGISTERED. So every body these four shipped with before G4 is
    /// registered: the v0.80.0 a0c9566..23bc0a1 body (no operator property) of the three request alerts, and the body
    /// all four shipped 6f15efe..7a7d22f (failed_login_xevent_session from 25e6754; its older 40ebd27..2a4bd5e body is
    /// registered and tested by AlertDefinitionMigratorGateTests). The fixture
    /// <c>prelane-vss-blind-alerts-7a6b71a.json</c> holds those seven bodies, extracted from git by script, and these
    /// tests drive the REAL migrator over each one against the real shipped catalogue.</para>
    ///
    /// <para>THE LIMIT, stated: the signature covers query, unit, operator and both thresholds, so an install where only
    /// a threshold was tuned keeps the OLD, unguarded query.
    /// <see cref="A_threshold_only_edit_keeps_the_old_unguarded_query"/> pins that consequence.</para>
    /// </summary>
    public sealed class AlertDefinitionMigratorServerStateGuardTests
    {
        private readonly ITestOutputHelper _out;
        public AlertDefinitionMigratorServerStateGuardTests(ITestOutputHelper output) => _out = output;

        private const string FixtureName = "prelane-vss-blind-alerts-7a6b71a.json";

        private const string CheckTheFixture =
            "CHECK: that alert's body in Config/alert-definitions.json against Tests/SQLTriage.Tests/Fixtures/" + FixtureName
            + ", and its entry in AlertDefinitionMigrator.SupersededDefinitionSignatures.";

        /// <summary>The signatures the lane brief (section 2) computed from git with an independent re-implementation
        /// of DefinitionSignature. The REAL migrator must reproduce each from the fixture.</summary>
        private static readonly IReadOnlyDictionary<string, string> BriefSignatures = new Dictionary<string, string>
        {
            ["long_running_query 7a6b71a (base)"] = "cf86e10b9f3fffe6623b03787f9cb17d35a94ba1a4d4e7075e52a8101f7ca80a",
            ["blocked_sessions_count 7a6b71a (base)"] = "f9f1b0fe12555e65e09a651fbe30bac3960cfd1b922363c80f033cf236091051",
            ["blocking_process 7a6b71a (base)"] = "fd899ee6b58d65614c49bd09c0a34139b2ae9c7a4f68003edb445696e91f42d6",
            ["failed_login_xevent_session 7a6b71a (base)"] = "51f1c1edba5f921c82eb352a8a707e12e1038b46cb37b1f7438e4c50debb460e",
            ["long_running_query a0c9566..23bc0a1 (v0.80.0, no operator)"] = "76be85e8ddc6cefdd75b54881d19de0e0dc6b978eb318dd7f8715d222aa28d25",
            ["blocked_sessions_count a0c9566..23bc0a1 (v0.80.0, no operator)"] = "998bcdf31d2935f5152969497f76f0961c704e4ae3ff4fb5d1f09824bcea2988",
            ["blocking_process a0c9566..23bc0a1 (v0.80.0, no operator)"] = "c5217e6320fef03268800473e7a6036df84c735f0e07a83016c454e1d4b122fe",
        };

        private static string RepoRoot() => RawPassedScan.RepoRoot().FullName;

        /// <summary>The guard each member ships with (B3-D5): G5 for the one event-session reader, G4 for the other three.</summary>
        private static string GuardTextFor(string id) =>
            id == "failed_login_xevent_session" ? AlertServerStateGuardCensusTests.G5Text : AlertServerStateGuardCensusTests.G4Text;

        /// <summary>DefinitionSignature of the G4 body failed_login_xevent_session shipped 17bfeeb..88cb2dc (the body history
        /// file's current entry before lane gemini-tables-build batch 3).</summary>
        private const string FailedLoginG4Signature = "94b698ba06c69cf70943c8f3888a4836664474b93cdc91b1a736635438f05454";

        private static string ShippedJson() => File.ReadAllText(Path.Combine(RepoRoot(), "Config", "alert-definitions.json"));

        private static JsonNode Fixture() =>
            JsonNode.Parse(File.ReadAllText(Path.Combine(RepoRoot(), "Tests", "SQLTriage.Tests", "Fixtures", FixtureName)))!;

        /// <summary>The four alerts the fixture holds at base, in fixture order.</summary>
        private static string[] Members() =>
            Fixture()["alerts"]!.AsArray().Select(a => a!["id"]!.GetValue<string>()).ToArray();

        /// <summary>Every superseded body in the fixture, labelled: the four as at 7a6b71a, then every earlier body.</summary>
        private static IEnumerable<(string Label, JsonObject Body)> SupersededBodies()
        {
            var f = Fixture();
            foreach (var a in f["alerts"]!.AsArray())
                yield return (a!["id"]!.GetValue<string>() + " 7a6b71a (base)", a.AsObject());
            foreach (var (label, body) in f["olderBodies"]!.AsObject())
                yield return (label, body!.AsObject());
        }

        public static IEnumerable<object[]> BodyRows() => SupersededBodies().Select(b => new object[] { b.Label });

        public static IEnumerable<object[]> IdRows() => Members().Select(i => new object[] { i });

        private static JsonObject BodyOf(string label) =>
            (JsonObject)SupersededBodies().Single(b => b.Label == label).Body.DeepClone();

        private static string IdOf(string label) => label.Split(' ')[0];

        private static JsonObject AlertOf(string json, string id, string where)
        {
            var match = JsonNode.Parse(json)!["alerts"]!.AsArray().Select(n => n!.AsObject())
                .SingleOrDefault(o => string.Equals(o["id"]?.GetValue<string>(), id, StringComparison.OrdinalIgnoreCase));
            Assert.True(match != null, $"{id}: no alert with this id in the {where} document. " + CheckTheFixture);
            return match!;
        }

        private static string? Token(JsonObject alert, string property) =>
            alert.TryGetPropertyValue(property, out var value) ? (value?.ToJsonString() ?? "null") : null;

        /// <summary>The shipped catalogue with only <paramref name="replacements"/> put back as given.</summary>
        private static JsonNode InstallWith(params JsonObject[] replacements)
        {
            var root = JsonNode.Parse(ShippedJson())!;
            var alerts = root["alerts"]!.AsArray();
            foreach (var r in replacements)
            {
                var id = r["id"]!.GetValue<string>();
                var index = alerts.Select((n, i) => (n, i))
                    .Where(p => string.Equals(p.n!["id"]!.GetValue<string>(), id, StringComparison.OrdinalIgnoreCase))
                    .Select(p => p.i).DefaultIfEmpty(-1).Single();
                Assert.True(index >= 0, $"{id}: the shipped catalogue has no alert with this id. " + CheckTheFixture);
                alerts[index] = r;
            }
            return root;
        }

        // ── the fixture and the registrations ─────────────────────────────────────────────────────────

        [Fact]
        public void The_real_migrator_reproduces_the_briefs_signature_for_every_fixture_body()
        {
            var bodies = SupersededBodies().ToList();
            Assert.NotEmpty(bodies);
            foreach (var (label, body) in bodies)
            {
                var signature = AlertDefinitionMigrator.DefinitionSignature(body);
                _out.WriteLine($"DefinitionSignature({label}) = {signature}");
                Assert.True(BriefSignatures.TryGetValue(label, out var expected), $"{label}: a fixture body the brief's table does not list. " + CheckTheFixture);
                Assert.Equal(expected, signature);
            }
            Assert.Equal(BriefSignatures.Keys.OrderBy(k => k, StringComparer.Ordinal), bodies.Select(b => b.Label).OrderBy(k => k, StringComparer.Ordinal));
            Assert.All(bodies.Where(b => b.Label.Contains("(v0.80.0, no operator)", StringComparison.Ordinal)),
                b => Assert.False(b.Body.ContainsKey("operator"), b.Label + " carries an operator"));
        }

        [Theory]
        [MemberData(nameof(BodyRows))]
        public void Every_body_the_four_shipped_before_G4_is_registered(string label)
        {
            var id = IdOf(label);
            var signature = AlertDefinitionMigrator.DefinitionSignature(BodyOf(label));
            _out.WriteLine($"DefinitionSignature({label}) = {signature}");
            Assert.True(AlertDefinitionMigrator.SupersededDefinitionSignatures.TryGetValue(id, out var known),
                id + " has no superseded signature registered, so its guard reaches fresh installs only. " + CheckTheFixture);
            Assert.True(known!.Contains(signature),
                $"{label} hashes to {signature}, which is not registered, so an install still carrying it never gets guard G4. " + CheckTheFixture);
        }

        [Theory]
        [MemberData(nameof(IdRows))]
        public void The_shipped_guarded_body_is_not_registered_and_differs_from_every_old_body(string id)
        {
            var shipped = AlertOf(ShippedJson(), id, "shipped");
            var now = AlertDefinitionMigrator.DefinitionSignature(shipped);
            _out.WriteLine($"DefinitionSignature(shipped {id}) = {now}");
            Assert.False(AlertDefinitionMigrator.SupersededDefinitionSignatures[id].Contains(now),
                $"the shipped {id} body's own signature {now} is registered as superseded, so every start would re-base it again. " + CheckTheFixture);
            Assert.StartsWith(GuardTextFor(id) + " ", shipped["query"]!.GetValue<string>(), StringComparison.Ordinal);
            foreach (var (label, body) in SupersededBodies().Where(b => IdOf(b.Label) == id))
                Assert.NotEqual(AlertDefinitionMigrator.DefinitionSignature(body), now);
        }

        // ── re-base ───────────────────────────────────────────────────────────────────────────────────

        [Theory]
        [MemberData(nameof(BodyRows))]
        public void An_install_carrying_an_old_body_is_rebased_onto_the_guarded_body_and_keeps_its_settings(string label)
        {
            var id = IdOf(label);
            var old = BodyOf(label);
            // Operator settings, each set away from the shipped value: all four must survive the re-base.
            old["enabled"] = !(old["enabled"]?.GetValue<bool>() ?? true);
            old["sendEmail"] = "operator-kept";
            old["primaryChannel"] = "operator-channel";   // AlertRouting.FiringPick reads PrimaryChannel
            old["excludeFromDailySummary"] = true;        // the portal daily summary honours it
            var installed = InstallWith(old);

            Assert.True(AlertDefinitionMigrator.TryRepairSupersededDefinitions(installed.ToJsonString(), ShippedJson(), out var merged, out var repaired),
                $"{label}: an unedited install carrying this body was NOT re-based. " + CheckTheFixture);
            Assert.Equal(new[] { id }, repaired.ToArray());

            var after = AlertOf(merged!, id, "merged");
            var shipped = AlertOf(ShippedJson(), id, "shipped");
            foreach (var property in AlertDefinitionMigrator.CatalogueFactProperties)
                Assert.True(Token(after, property) == Token(shipped, property),
                    $"{label}: {property} after the re-base is {Token(after, property) ?? "(absent)"}, shipped {Token(shipped, property) ?? "(absent)"}. " + CheckTheFixture);
            Assert.StartsWith(GuardTextFor(id) + " ", after["query"]!.GetValue<string>(), StringComparison.Ordinal);
            Assert.Equal(Token(old, "enabled"), Token(after, "enabled"));
            Assert.Equal("\"operator-kept\"", Token(after, "sendEmail"));
            Assert.Equal("\"operator-channel\"", Token(after, "primaryChannel"));
            Assert.Equal("true", Token(after, "excludeFromDailySummary"));

            // Idempotent: a second start re-bases nothing.
            Assert.False(AlertDefinitionMigrator.TryRepairSupersededDefinitions(merged!, ShippedJson(), out var again, out _),
                $"{label}: the re-based install was re-based AGAIN on a second pass. " + CheckTheFixture);
            Assert.Null(again);
        }

        /// <summary>B3-D5: the G4 body is rebuilt from the shipped G5 body (the lane changed only the guard), its signature is
        /// the registered third key, and an install carrying it is re-based onto G5 with its settings kept.</summary>
        [Fact]
        public void An_install_carrying_the_G4_event_session_body_is_rebased_onto_G5()
        {
            const string id = "failed_login_xevent_session";
            var shipped = AlertOf(ShippedJson(), id, "shipped");
            var shippedQuery = shipped["query"]!.GetValue<string>();
            Assert.StartsWith(AlertServerStateGuardCensusTests.G5Text + " ", shippedQuery, StringComparison.Ordinal);
            var old = (JsonObject)shipped.DeepClone();
            old["query"] = AlertServerStateGuardCensusTests.G4Text + shippedQuery.Substring(AlertServerStateGuardCensusTests.G5Text.Length);
            Assert.Equal(FailedLoginG4Signature, AlertDefinitionMigrator.DefinitionSignature(old));
            Assert.Contains(FailedLoginG4Signature, AlertDefinitionMigrator.SupersededDefinitionSignatures[id]);

            old["enabled"] = true;
            old["sendEmail"] = "operator-kept";
            Assert.True(AlertDefinitionMigrator.TryRepairSupersededDefinitions(InstallWith(old).ToJsonString(), ShippedJson(), out var merged, out var repaired),
                "an unedited install carrying the G4 event-session body was NOT re-based. " + CheckTheFixture);
            Assert.Equal(new[] { id }, repaired.ToArray());
            var after = AlertOf(merged!, id, "merged");
            Assert.Equal(shippedQuery, after["query"]!.GetValue<string>());
            Assert.Equal("true", Token(after, "enabled"));
            Assert.Equal("\"operator-kept\"", Token(after, "sendEmail"));
        }

        [Fact]
        public void An_install_carrying_all_four_base_bodies_is_rebased_on_exactly_those_four()
        {
            var bases = Fixture()["alerts"]!.AsArray().Select(a => (JsonObject)a!.DeepClone()).ToArray();
            Assert.True(AlertDefinitionMigrator.TryRepairSupersededDefinitions(InstallWith(bases).ToJsonString(), ShippedJson(), out _, out var repaired));
            Assert.Equal(Members().OrderBy(x => x, StringComparer.Ordinal), repaired.OrderBy(x => x, StringComparer.Ordinal));
        }

        // ── edited bodies are left alone ──────────────────────────────────────────────────────────────

        public static IEnumerable<object[]> EditRows() =>
            Members().SelectMany(id => new[] { new object[] { id, "query" }, new object[] { id, "unit" }, new object[] { id, "critical" } });

        [Theory]
        [MemberData(nameof(EditRows))]
        public void An_operator_edited_body_is_left_byte_identical(string id, string edit)
        {
            var edited = BodyOf(id + " 7a6b71a (base)");
            switch (edit)
            {
                case "query": edited["query"] = edited["query"]!.GetValue<string>() + " -- operator edit"; break;
                case "unit": edited["unit"] = "operator-unit"; break;
                case "critical":
                    var thresholds = edited["thresholds"] as JsonObject ?? new JsonObject();
                    thresholds["critical"] = 424242;
                    edited["thresholds"] = thresholds;
                    break;
            }
            var before = edited.ToJsonString();

            // Alone: nothing is re-based, so the migrator writes nothing at all.
            Assert.False(AlertDefinitionMigrator.TryRepairSupersededDefinitions(InstallWith((JsonObject)edited.DeepClone()).ToJsonString(), ShippedJson(), out var none, out _),
                $"{id} with an operator {edit} edit was re-based over the operator's change. " + CheckTheFixture);
            Assert.Null(none);

            // Beside a re-based alert: the edited one comes back byte-identical in the rewritten file.
            var other = id == "blocked_sessions_count" ? "long_running_query" : "blocked_sessions_count";
            var install = InstallWith((JsonObject)edited.DeepClone(), BodyOf(other + " 7a6b71a (base)"));
            Assert.True(AlertDefinitionMigrator.TryRepairSupersededDefinitions(install.ToJsonString(), ShippedJson(), out var merged, out var repaired));
            Assert.Equal(new[] { other }, repaired.ToArray());
            Assert.Equal(before, AlertOf(merged!, id, "merged").ToJsonString());
        }

        /// <summary>The stated limit, pinned: a threshold-only edit keeps the old, unguarded query.</summary>
        [Fact]
        public void A_threshold_only_edit_keeps_the_old_unguarded_query()
        {
            var edited = BodyOf("blocked_sessions_count 7a6b71a (base)");
            var oldQuery = edited["query"]!.GetValue<string>();
            var thresholds = edited["thresholds"] as JsonObject ?? new JsonObject();
            thresholds["warning"] = 7;
            edited["thresholds"] = thresholds;
            var install = InstallWith(edited, BodyOf("long_running_query 7a6b71a (base)"));
            Assert.True(AlertDefinitionMigrator.TryRepairSupersededDefinitions(install.ToJsonString(), ShippedJson(), out var merged, out var repaired));
            Assert.Equal(new[] { "long_running_query" }, repaired.ToArray());
            var query = AlertOf(merged!, "blocked_sessions_count", "merged")["query"]!.GetValue<string>();
            Assert.DoesNotContain("THROW 50005", query);
            Assert.Equal(oldQuery, query);
        }
    }
}
