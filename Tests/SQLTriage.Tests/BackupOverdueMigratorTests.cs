/* In the name of God, the Merciful, the Compassionate */

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json.Nodes;
using SQLTriage.Data;
using Xunit;
using Xunit.Abstractions;

namespace SQLTriage.Tests;

/// <summary>
/// I2 (lane backup-overdue-alerts-measure-oldest-backup, 2026-10-19): <b>an upgraded install gets the fix</b> when its
/// backup bodies are ones this product shipped. The three backup_*_overdue bodies shipped 4646c96..bb3e3c9c read
/// MAX(DATEDIFF(...)) per database, the age of the OLDEST retained backupset row (I1, OverdueAlertAgesNewestEventCensusTests).
/// Their signatures are registered in <see cref="AlertDefinitionMigrator.SupersededDefinitionSignatures"/>, and these
/// tests drive the REAL migrator over each body from the fixture <c>prelane-backup-overdue-alerts-bb3e3c9c.json</c>
/// (extracted from git at bb3e3c9c by script, never hand-typed) against the real shipped catalogue, so a registration that
/// is present but does not match cannot pass. backup_diff_overdue's description is a catalogue fact and is re-based too.
///
/// <para>THE LIMIT, stated (the class pinned by AlertDefinitionMigratorVisibilityGuardTests.A_threshold_only_edit_keeps_the_old_unguarded_query):
/// the signature covers the thresholds, so an install where only a backup alert's threshold was tuned keeps the OLD,
/// oldest-row query. <see cref="A_threshold_only_edit_keeps_the_old_oldest_row_query"/> pins that for the backup case.</para>
/// </summary>
public sealed class BackupOverdueMigratorTests
{
    private readonly ITestOutputHelper _out;
    public BackupOverdueMigratorTests(ITestOutputHelper output) => _out = output;

    private const string FixtureName = "prelane-backup-overdue-alerts-bb3e3c9c.json";

    private const string CheckTheFixture =
        "CHECK: that alert's body in Config/alert-definitions.json against Tests/SQLTriage.Tests/Fixtures/" + FixtureName
        + ", and its entry in AlertDefinitionMigrator.SupersededDefinitionSignatures.";

    internal static readonly string[] Three = { "backup_full_overdue", "backup_diff_overdue", "backup_log_overdue" };

    public static IEnumerable<object[]> IdRows() => Three.Select(i => new object[] { i });

    private static string RepoRoot() => RawPassedScan.RepoRoot().FullName;

    private static string ShippedJson() => File.ReadAllText(Path.Combine(RepoRoot(), "Config", "alert-definitions.json"));

    private static JsonObject PrelaneBody(string id)
    {
        var f = JsonNode.Parse(File.ReadAllText(Path.Combine(RepoRoot(), "Tests", "SQLTriage.Tests", "Fixtures", FixtureName)))!;
        var a = f["alerts"]!.AsArray().Select(n => n!.AsObject()).SingleOrDefault(o => o["id"]!.GetValue<string>() == id);
        Assert.True(a != null, $"{id}: not in the fixture. " + CheckTheFixture);
        return (JsonObject)a!.DeepClone();
    }

    private static JsonObject AlertOf(string json, string id, string where)
    {
        var match = JsonNode.Parse(json)!["alerts"]!.AsArray().Select(n => n!.AsObject())
            .SingleOrDefault(o => string.Equals(o["id"]?.GetValue<string>(), id, StringComparison.OrdinalIgnoreCase));
        Assert.True(match != null, $"{id}: no alert with this id in the {where} document. " + CheckTheFixture);
        return match!;
    }

    private static string? Token(JsonObject alert, string property) =>
        alert.TryGetPropertyValue(property, out var value) ? (value?.ToJsonString() ?? "null") : null;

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

    [Theory]
    [MemberData(nameof(IdRows))]
    public void The_prelane_body_is_registered_and_the_shipped_body_is_not(string id)
    {
        var old = AlertDefinitionMigrator.DefinitionSignature(PrelaneBody(id));
        var now = AlertDefinitionMigrator.DefinitionSignature(AlertOf(ShippedJson(), id, "shipped"));
        _out.WriteLine($"{id}: pre-lane {old}, shipped {now}");
        Assert.True(AlertDefinitionMigrator.SupersededDefinitionSignatures[id].Contains(old),
            $"{id}: the bb3e3c9c body hashes to {old}, which is not registered, so an upgraded install keeps the oldest-row query. " + CheckTheFixture);
        Assert.False(AlertDefinitionMigrator.SupersededDefinitionSignatures[id].Contains(now),
            $"{id}: the shipped body's own signature {now} is registered as superseded, so every start would re-base it again. " + CheckTheFixture);
        Assert.NotEqual(old, now);
    }

    [Theory]
    [MemberData(nameof(IdRows))]
    public void An_install_carrying_the_prelane_body_is_rebased_onto_the_newest_backup_body_and_keeps_its_settings(string id)
    {
        var old = PrelaneBody(id);
        old["enabled"] = !(old["enabled"]?.GetValue<bool>() ?? true);   // an operator setting, flipped: it must survive
        old["sendEmail"] = "operator-kept";

        Assert.True(AlertDefinitionMigrator.TryRepairSupersededDefinitions(InstallWith(old).ToJsonString(), ShippedJson(), out var merged, out var repaired),
            $"{id}: an unedited install carrying the bb3e3c9c body was NOT re-based. " + CheckTheFixture);
        Assert.Equal(new[] { id }, repaired.ToArray());

        var after = AlertOf(merged!, id, "merged");
        var shipped = AlertOf(ShippedJson(), id, "shipped");
        foreach (var property in AlertDefinitionMigrator.CatalogueFactProperties)
            Assert.True(Token(after, property) == Token(shipped, property),
                $"{id}: {property} after the re-base is {Token(after, property) ?? "(absent)"}, shipped {Token(shipped, property) ?? "(absent)"}. " + CheckTheFixture);
        Assert.Contains("MAX(b.backup_finish_date)", after["query"]!.GetValue<string>());
        Assert.DoesNotContain("SELECT MAX(ISNULL(DATEDIFF(", after["query"]!.GetValue<string>());
        Assert.Equal(Token(old, "enabled"), Token(after, "enabled"));
        Assert.Equal("\"operator-kept\"", Token(after, "sendEmail"));
        if (id == "backup_diff_overdue")
            Assert.Equal("A user database has had neither a differential nor a full backup within the threshold period",
                after["description"]!.GetValue<string>());

        Assert.False(AlertDefinitionMigrator.TryRepairSupersededDefinitions(merged!, ShippedJson(), out var again, out _),
            $"{id}: the re-based install was re-based AGAIN on a second pass. " + CheckTheFixture);
        Assert.Null(again);
    }

    [Fact]
    public void An_install_carrying_all_three_prelane_bodies_is_rebased_on_exactly_those_three()
    {
        var install = InstallWith(Three.Select(PrelaneBody).ToArray());
        Assert.True(AlertDefinitionMigrator.TryRepairSupersededDefinitions(install.ToJsonString(), ShippedJson(), out _, out var repaired));
        Assert.Equal(Three.OrderBy(x => x, StringComparer.Ordinal), repaired.OrderBy(x => x, StringComparer.Ordinal));
    }

    /// <summary>The stated limit, pinned for the backup case: a threshold-only edit keeps the old, oldest-row query.</summary>
    [Theory]
    [MemberData(nameof(IdRows))]
    public void A_threshold_only_edit_keeps_the_old_oldest_row_query(string id)
    {
        var edited = PrelaneBody(id);
        var thresholds = edited["thresholds"] as JsonObject ?? new JsonObject();
        thresholds["warning"] = 7;
        edited["thresholds"] = thresholds;
        var before = edited.ToJsonString();

        Assert.False(AlertDefinitionMigrator.TryRepairSupersededDefinitions(InstallWith((JsonObject)edited.DeepClone()).ToJsonString(), ShippedJson(), out var none, out _),
            $"{id} with an operator threshold edit was re-based over the operator's change. " + CheckTheFixture);
        Assert.Null(none);

        var other = Three.First(x => x != id);
        Assert.True(AlertDefinitionMigrator.TryRepairSupersededDefinitions(InstallWith((JsonObject)edited.DeepClone(), PrelaneBody(other)).ToJsonString(),
            ShippedJson(), out var merged, out var repaired));
        Assert.Equal(new[] { other }, repaired.ToArray());
        var kept = AlertOf(merged!, id, "merged");
        Assert.Equal(before, kept.ToJsonString());
        Assert.Contains("SELECT MAX(ISNULL(DATEDIFF(", kept["query"]!.GetValue<string>());
    }
}
