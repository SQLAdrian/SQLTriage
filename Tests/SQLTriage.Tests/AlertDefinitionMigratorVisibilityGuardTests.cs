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
    /// Delivery for lane sweep2-class1-1 (2026-09-24). INVARIANT I-2: every existing install receives the
    /// database-visibility guards at startup unless that alert's query, unit, operator or either threshold was
    /// changed. The 13 alerts that read sys.databases now open with guard G1 (THROW 50002 without VIEW ANY
    /// DATABASE); the six that call HAS_DBACCESS add G2 (THROW 50003 when no user database can be entered);
    /// database_unavailable also counts user databases that have files but no visible row (a completeness
    /// improvement, not a guard; brief section 9c). See AlertDatabaseVisibilityGuardCensusTests.
    ///
    /// <para>Editing <c>Config/alert-definitions.json</c> reaches fresh installs only: the file is protected
    /// against overwrite on upgrade, and <see cref="AlertDefinitionMigrator.RepairSupersededDefinitions"/>
    /// re-bases an installed alert only when its signature is REGISTERED. So every body these 13 ever shipped
    /// with, from v0.80.0 a0c9566 to the base 4646c96, is registered, including the eight v0.80.0 bodies that
    /// carry no <c>operator</c> property. The fixture <c>prelane-class1-1-alerts-4646c96.json</c> holds all 34
    /// bodies, extracted from git by script, and these tests drive the REAL migrator over each one against the
    /// real shipped catalogue, so a registration that is present but does not match cannot pass.</para>
    ///
    /// <para>THE LIMIT, stated (critic M3): the signature covers query, unit, operator and both thresholds, so an
    /// install where only a threshold was tuned keeps the OLD, unguarded query.
    /// <see cref="A_threshold_only_edit_keeps_the_old_unguarded_query"/> pins that consequence so it cannot
    /// change silently. Changing it needs a query-only re-base, which is new mechanism and out of scope.</para>
    /// </summary>
    public sealed class AlertDefinitionMigratorVisibilityGuardTests
    {
        private readonly ITestOutputHelper _out;
        public AlertDefinitionMigratorVisibilityGuardTests(ITestOutputHelper output) => _out = output;

        private const string FixtureName = "prelane-class1-1-alerts-4646c96.json";

        private const string CheckTheFixture =
            "CHECK: that alert's body in Config/alert-definitions.json against Tests/SQLTriage.Tests/Fixtures/" + FixtureName
            + ", and its entry in AlertDefinitionMigrator.SupersededDefinitionSignatures.";

        internal static readonly string[] Thirteen =
        {
            "database_unavailable", "page_verify_disabled", "auto_update_stats_async", "public_role_dangerous_permissions",
            "integrity_check_overdue", "database_space_full", "log_space_full", "vlf_count", "filegroup_space",
            "backup_full_overdue", "backup_diff_overdue", "backup_log_overdue", "low_compression_success_rates",
        };

        private static string RepoRoot() => RawPassedScan.RepoRoot().FullName;

        private static string ShippedJson() => File.ReadAllText(Path.Combine(RepoRoot(), "Config", "alert-definitions.json"));

        private static JsonNode Fixture() =>
            JsonNode.Parse(File.ReadAllText(Path.Combine(RepoRoot(), "Tests", "SQLTriage.Tests", "Fixtures", FixtureName)))!;

        /// <summary>Every superseded body in the fixture, labelled: the 13 as at base, then every earlier body.</summary>
        private static IEnumerable<(string Label, JsonObject Body)> SupersededBodies()
        {
            var f = Fixture();
            foreach (var a in f["alerts"]!.AsArray())
                yield return (a!["id"]!.GetValue<string>() + " 4646c96 (base)", a.AsObject());
            foreach (var (label, body) in f["olderBodies"]!.AsObject())
                yield return (label, body!.AsObject());
        }

        public static IEnumerable<object[]> BodyRows() => SupersededBodies().Select(b => new object[] { b.Label });

        public static IEnumerable<object[]> IdRows() => Thirteen.Select(i => new object[] { i });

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

        // ── registrations ─────────────────────────────────────────────────────────────────────────────

        [Theory]
        [MemberData(nameof(BodyRows))]
        public void Every_body_the_thirteen_shipped_since_v080_is_registered(string label)
        {
            var id = IdOf(label);
            var signature = AlertDefinitionMigrator.DefinitionSignature(BodyOf(label));
            _out.WriteLine($"DefinitionSignature({label}) = {signature}");
            Assert.True(AlertDefinitionMigrator.SupersededDefinitionSignatures.TryGetValue(id, out var known),
                id + " has no superseded signature registered, so its guards reach fresh installs only. " + CheckTheFixture);
            Assert.True(known!.Contains(signature),
                $"{label} hashes to {signature}, which is not registered, so an install still carrying it never gets the guards. " + CheckTheFixture);
        }

        [Fact]
        public void The_fixture_holds_every_base_body_and_the_v080_bodies_without_an_operator()
        {
            var bodies = SupersededBodies().ToList();
            foreach (var id in Thirteen)
                Assert.Contains(bodies, b => IdOf(b.Label) == id && b.Label.EndsWith("(base)", StringComparison.Ordinal));
            var v080 = bodies.Where(b => b.Label.Contains("(v0.80.0, no operator)", StringComparison.Ordinal)).ToList();
            _out.WriteLine($"bodies {bodies.Count}; v0.80.0 bodies without an operator {v080.Count}: {string.Join(", ", v080.Select(b => IdOf(b.Label)))}");
            // No count is pinned: nine v0.80.0 bodies are in the fixture, eight of them first registered by this lane (the
            Assert.NotEmpty(v080);
            Assert.All(v080, b => Assert.False(b.Body.ContainsKey("operator"), b.Label + " carries an operator"));
            Assert.Equal(bodies.Count, bodies.Select(b => AlertDefinitionMigrator.DefinitionSignature(b.Body)).Distinct().Count());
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
            Assert.Contains(AlertDatabaseVisibilityGuardCensusTests.G1Text, shipped["query"]!.GetValue<string>());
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
            old["enabled"] = !(old["enabled"]?.GetValue<bool>() ?? true);   // an operator setting, flipped: it must survive
            old["sendEmail"] = "operator-kept";
            var installed = InstallWith(old);

            Assert.True(AlertDefinitionMigrator.TryRepairSupersededDefinitions(installed.ToJsonString(), ShippedJson(), out var merged, out var repaired),
                $"{label}: an unedited install carrying this body was NOT re-based. " + CheckTheFixture);
            Assert.Equal(new[] { id }, repaired.ToArray());

            var after = AlertOf(merged!, id, "merged");
            var shipped = AlertOf(ShippedJson(), id, "shipped");
            foreach (var property in AlertDefinitionMigrator.CatalogueFactProperties)
                Assert.True(Token(after, property) == Token(shipped, property),
                    $"{label}: {property} after the re-base is {Token(after, property) ?? "(absent)"}, shipped {Token(shipped, property) ?? "(absent)"}. " + CheckTheFixture);
            Assert.Contains(AlertDatabaseVisibilityGuardCensusTests.G1Text, after["query"]!.GetValue<string>());
            Assert.Equal(Token(old, "enabled"), Token(after, "enabled"));
            Assert.Equal("\"operator-kept\"", Token(after, "sendEmail"));

            // Idempotent: a second start re-bases nothing.
            Assert.False(AlertDefinitionMigrator.TryRepairSupersededDefinitions(merged!, ShippedJson(), out var again, out _),
                $"{label}: the re-based install was re-based AGAIN on a second pass. " + CheckTheFixture);
            Assert.Null(again);
        }

        [Fact]
        public void An_install_carrying_all_thirteen_base_bodies_is_rebased_on_exactly_those_thirteen()
        {
            var bases = Fixture()["alerts"]!.AsArray().Select(a => (JsonObject)a!.DeepClone()).ToArray();
            Assert.True(AlertDefinitionMigrator.TryRepairSupersededDefinitions(InstallWith(bases).ToJsonString(), ShippedJson(), out _, out var repaired));
            Assert.Equal(Thirteen.OrderBy(x => x, StringComparer.Ordinal), repaired.OrderBy(x => x, StringComparer.Ordinal));
        }

        // ── edited bodies are left alone ──────────────────────────────────────────────────────────────

        public static IEnumerable<object[]> EditRows() =>
            Thirteen.SelectMany(id => new[] { new object[] { id, "query" }, new object[] { id, "unit" }, new object[] { id, "critical" } });

        [Theory]
        [MemberData(nameof(EditRows))]
        public void An_operator_edited_body_is_left_byte_identical(string id, string edit)
        {
            var edited = BodyOf(id + " 4646c96 (base)");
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
            var other = id == "page_verify_disabled" ? "vlf_count" : "page_verify_disabled";
            var install = InstallWith((JsonObject)edited.DeepClone(), BodyOf(other + " 4646c96 (base)"));
            Assert.True(AlertDefinitionMigrator.TryRepairSupersededDefinitions(install.ToJsonString(), ShippedJson(), out var merged, out var repaired));
            Assert.Equal(new[] { other }, repaired.ToArray());
            Assert.Equal(before, AlertOf(merged!, id, "merged").ToJsonString());
        }

        /// <summary>The stated limit (critic M3), pinned: a threshold-only edit keeps the old, unguarded query.</summary>
        [Fact]
        public void A_threshold_only_edit_keeps_the_old_unguarded_query()
        {
            var edited = BodyOf("page_verify_disabled 4646c96 (base)");
            var thresholds = edited["thresholds"] as JsonObject ?? new JsonObject();
            thresholds["warning"] = 7;
            edited["thresholds"] = thresholds;
            var install = InstallWith(edited, BodyOf("vlf_count 4646c96 (base)"));
            Assert.True(AlertDefinitionMigrator.TryRepairSupersededDefinitions(install.ToJsonString(), ShippedJson(), out var merged, out _));
            var query = AlertOf(merged!, "page_verify_disabled", "merged")["query"]!.GetValue<string>();
            Assert.DoesNotContain("THROW 50002", query);
            Assert.StartsWith("SELECT COUNT(*) AS value FROM sys.databases", query);
        }

        // ── the live install, read from a COPY (never the live file) ─────────────────────────────────

        /// <summary>
        /// THE LIVE PROOF. Armed by SQLTRIAGE_INSTALLED_ALERT_DEFINITIONS = the path of a COPY of an installed
        /// alert-definitions.json (this lane copied C:/SQLTriage-Service/config/alert-definitions.json to
        /// C:/temp/sweep2-class1-1/; the live file is read once, never written). The REAL migrator over that copy
        /// must re-base all 13. Read-only: the merged text is not written anywhere.
        /// </summary>
        [LiveFact("SQLTRIAGE_INSTALLED_ALERT_DEFINITIONS")]
        public void An_installed_copy_is_rebased_on_all_thirteen()
        {
            var path = Environment.GetEnvironmentVariable("SQLTRIAGE_INSTALLED_ALERT_DEFINITIONS");
            Assert.False(string.IsNullOrWhiteSpace(path), "the attribute skips an unarmed run; this makes a weakened attribute fail");
            Assert.False(path!.Replace('\\', '/').StartsWith("C:/SQLTriage-Service", StringComparison.OrdinalIgnoreCase),
                "point this at a COPY of the installed file, never the live service's own file");
            var installed = File.ReadAllText(path);
            foreach (var id in Thirteen)
            {
                var signature = AlertDefinitionMigrator.DefinitionSignature(AlertOf(installed, id, "installed copy"));
                _out.WriteLine($"{id}: installed signature {signature} registered={AlertDefinitionMigrator.SupersededDefinitionSignatures[id].Contains(signature)}");
            }
            Assert.True(AlertDefinitionMigrator.TryRepairSupersededDefinitions(installed, ShippedJson(), out var merged, out var repaired));
            _out.WriteLine("re-based: " + string.Join(", ", repaired));
            foreach (var id in Thirteen)
            {
                Assert.Contains(id, repaired);
                Assert.Contains(AlertDatabaseVisibilityGuardCensusTests.G1Text, AlertOf(merged!, id, "merged")["query"]!.GetValue<string>());
            }
        }
    }
}
