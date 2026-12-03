/* In the name of God, the Merciful, the Compassionate */

// ── L1 stage B (lane service-first-U2, 2026-09-29): INV-D1, an untouched install is re-based ─────────
//
// Every definition this lane changes shipped in earlier builds. An install that still holds one of those
// bodies, untouched, must be re-based onto the shipped definition at the next start
// (AlertDefinitionMigrator.TryRepairSupersededDefinitions), carrying only the operator-owned fields this
// product declares (SupersededDefinitionCarries), and only where they still hold the value we shipped. An
// install whose operator edited what the alert measures is left exactly as it is.
//
// The old bodies are Fixtures/prelane-u2-alerts-ab5db15a.json, extracted by script from
// git show ab5db15a:Config/alert-definitions.json (the lane's base). Pattern: AlertDefinitionMigratorQ14Tests.

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json.Nodes;
using SQLTriage.Data;
using Xunit;

namespace SQLTriage.Tests;

public sealed class SupersededDefinitionRebaseTests
{
    private const string CheckTheFixture =
        "CHECK: Tests/SQLTriage.Tests/Fixtures/prelane-u2-alerts-ab5db15a.json, the registered signatures in "
        + "AlertDefinitionMigrator.SupersededDefinitionSignatures, and SupersededDefinitionCarries.";

    private static string ShippedJson() =>
        File.ReadAllText(Path.Combine(RawPassedScan.RepoRoot().FullName, "Config", "alert-definitions.json"));

    private static JsonObject Old(string id)
    {
        var node = JsonNode.Parse(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Fixtures", "prelane-u2-alerts-ab5db15a.json")))!
            ["alerts"]!.AsArray().Select(n => n!.AsObject())
            .SingleOrDefault(o => string.Equals(o["id"]?.GetValue<string>(), id, StringComparison.OrdinalIgnoreCase));
        Assert.True(node != null, $"{id}: not in the pre-lane fixture. " + CheckTheFixture);
        return (JsonObject)node!.DeepClone();
    }

    /// <summary>The shipped catalogue with ONE alert put back as it shipped at the lane's base.</summary>
    private static JsonNode InstallWithOld(string id, Action<JsonObject>? tweak = null)
    {
        var root = JsonNode.Parse(ShippedJson())!;
        var alerts = root["alerts"]!.AsArray();
        var index = alerts.Select((n, i) => (n, i))
            .Where(p => string.Equals(p.n!["id"]!.GetValue<string>(), id, StringComparison.OrdinalIgnoreCase))
            .Select(p => p.i).DefaultIfEmpty(-1).Single();
        Assert.True(index >= 0, $"{id}: the shipped catalogue has no alert with this id. " + CheckTheFixture);
        var old = Old(id);
        tweak?.Invoke(old);
        alerts[index] = old;
        return root;
    }

    private static JsonObject AlertIn(string json, string id) =>
        JsonNode.Parse(json)!["alerts"]!.AsArray().Select(n => n!.AsObject())
            .Single(o => string.Equals(o["id"]?.GetValue<string>(), id, StringComparison.OrdinalIgnoreCase));

    private static string? Token(JsonObject alert, string property) =>
        alert.TryGetPropertyValue(property, out var value) ? (value?.ToJsonString() ?? "null") : null;

    private static JsonObject Rebased(string id, Action<JsonObject>? tweak = null)
    {
        var ok = AlertDefinitionMigrator.TryRepairSupersededDefinitions(
            InstallWithOld(id, tweak).ToJsonString(), ShippedJson(), out var merged, out var repaired);
        Assert.True(ok && merged != null && repaired.Contains(id, StringComparer.OrdinalIgnoreCase),
            $"{id}: an untouched install of the pre-lane body was NOT re-based. " + CheckTheFixture);
        return AlertIn(merged!, id);
    }

    public static IEnumerable<object[]> ChangedIds => new[]
    {
        new object[] { "disk_latency_read" }, new object[] { "disk_latency_write" }, new object[] { "io_stall_time" },
        new object[] { "os_paging" }, new object[] { "page_life_expectancy" },
        new object[] { "ag_query_slowdown_primary" }, new object[] { "long_running_query" },
    };

    [Theory]
    [MemberData(nameof(ChangedIds))]
    public void AnUntouchedPreLaneBodyIsRebasedOntoTheShippedDefinition(string id)
    {
        var after = Rebased(id);
        var shipped = AlertIn(ShippedJson(), id);
        Assert.True(AlertDefinitionMigrator.DefinitionSignature(after) == AlertDefinitionMigrator.DefinitionSignature(shipped),
            $"{id}: the re-based body does not measure what ships. " + CheckTheFixture);
        Assert.True(Token(after, "canBaseline") == Token(shipped, "canBaseline"),
            $"{id}: canBaseline is {Token(after, "canBaseline")}, ships {Token(shipped, "canBaseline")}. " + CheckTheFixture);
    }

    [Fact]
    public void OsPagingAndPle_carryCanBaselineFalse_andOsPagingCarriesItsHold()
    {
        var paging = Rebased("os_paging");
        Assert.True(Token(paging, "canBaseline") == "false", "os_paging must carry canBaseline false (Q-c)");
        Assert.True(Token(paging, "holdSeconds") == "300", $"os_paging had no holdSeconds, so the re-base carries 300 (A-01); got {Token(paging, "holdSeconds") ?? "(absent)"}");
        Assert.True(Token(paging, "valueKind") == null, "os_paging is no longer a cumulative counter");

        var ple = Rebased("page_life_expectancy");
        Assert.True(Token(ple, "canBaseline") == "false", "page_life_expectancy must carry canBaseline false (Q-d)");
    }

    [Fact]
    public void AnOperatorsOwnHoldOnOsPaging_isKept()
    {
        var paging = Rebased("os_paging", o => o["holdSeconds"] = 60);
        Assert.True(Token(paging, "holdSeconds") == "60", "an operator who set holdSeconds keeps it; got " + (Token(paging, "holdSeconds") ?? "(absent)"));
    }

    /// <summary>(r4b, Q4-1 a) io_stall_time is re-based onto the gated query and keeps learning, and an
    /// operator who disabled it keeps it disabled.</summary>
    [Fact]
    public void IoStallTime_keepsCanBaselineTrue_andTheOperatorsEnabled()
    {
        var stall = Rebased("io_stall_time", o => o["enabled"] = false);
        Assert.True(Token(stall, "canBaseline") == "true", "io_stall_time keeps learning above its 10 ms floor (Q4-1 a)");
        Assert.True(Token(stall, "enabled") == "false", "the operator's enabled is an operator setting and is never moved");
    }

    [Fact]
    public void AnEditedBodyIsLeftAlone()
    {
        var edited = InstallWithOld("disk_latency_read", o => o["thresholds"]!["warning"] = 45).ToJsonString();
        AlertDefinitionMigrator.TryRepairSupersededDefinitions(edited, ShippedJson(), out _, out var repaired);
        Assert.DoesNotContain("disk_latency_read", repaired, StringComparer.OrdinalIgnoreCase);
    }
}
