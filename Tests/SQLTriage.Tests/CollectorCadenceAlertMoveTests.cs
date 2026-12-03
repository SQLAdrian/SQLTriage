/* In the name of God, the Merciful, the Compassionate */

using System.Text.Json.Nodes;
using SQLTriage.Data;
using SQLTriage.Data.Services;

namespace SQLTriage.Tests;

/// <summary>
/// Lane collector-cadence-and-report, rows A1-A3 and A5-A7 (Adrian 2026-11-17, "Stricter"; CC3, CC6, CC10). Six alerts
/// move hourly -> hygiene (21600 s) and low_compression_success_rates 21600 -> 86400 s through the migrator's settings
/// moves, never by hand: an installed value SQLTriage once shipped moves; any other value is an operator's and is kept. The
/// three autogrow alerts carry their window in their own query, so an untouched 18fe9a50 body is re-based (its signature is
/// registered) and then moves; a body whose thresholds an operator tuned keeps its query, its 3600 and its window, named.
/// </summary>
public sealed class CollectorCadenceAlertMoveTests
{
    private static string Shipped => AlertDefinitionMigrator.ReadShippedDefaults()!;

    private static JsonObject Root(string json) => JsonNode.Parse(json)!.AsObject();

    private static JsonObject AlertIn(JsonObject root, string id)
        => root["alerts"]!.AsArray().Select(n => n!.AsObject()).Single(o => (string?)o["id"] == id);

    private static string? Token(JsonObject o, string property) => o.TryGetPropertyValue(property, out var v) ? (v?.ToJsonString() ?? "null") : null;

    private static string Edit(Action<JsonObject> change)
    {
        var root = Root(Shipped);
        change(root);
        return root.ToJsonString();
    }

    private static (string? Merged, IReadOnlyList<string> Moved, IReadOnlyList<string> Kept, bool Changed) Move(string installed)
    {
        var changed = AlertDefinitionMigrator.TryMoveShippedSettings(installed, Shipped, out var merged, out var moved, out var kept);
        return (merged, moved, kept, changed);
    }

    private static readonly string[] Autogrow = { "data_file_autogrow", "log_file_autogrow", "tempdb_autogrow" };

    /// <summary>The 18fe9a50 install of the three autogrow alerts: the shipped body with the hourly window (-3660), at 3600 s
    /// on the hourly tier.</summary>
    private static string BaseAutogrowInstall(Action<JsonObject>? tune = null) => Edit(r =>
    {
        foreach (var id in Autogrow)
        {
            var a = AlertIn(r, id);
            var query = (string)a["query"]!;
            Assert.Contains("DATEADD(SECOND, -21660, GETDATE())", query);
            a["query"] = query.Replace("DATEADD(SECOND, -21660, GETDATE())", "DATEADD(SECOND, -3660, GETDATE())", StringComparison.Ordinal);
            a["frequencySeconds"] = 3600;
            a["cadenceTier"] = "hourly";
            tune?.Invoke(a);
        }
    });

    /// <summary>A1, A3 and gate G-2 row T1: the 18fe9a50 install (its frequency AND its tier) moves; the tier follows
    /// the moved frequency to the shipped tier, so the page never shows 6 h beside "Hourly".</summary>
    [Theory]
    [InlineData("job_duration_unusual", "3600", "21600", "hourly", "hygiene")]           // A1
    [InlineData("filegroup_space", "3600", "21600", "hourly", "hygiene")]
    [InlineData("database_space_full", "3600", "21600", "hourly", "hygiene")]
    [InlineData("low_compression_success_rates", "21600", "86400", "hygiene", "hygiene")]  // A3: CC6, no new tier
    public void A_prior_shipped_frequency_moves(string id, string prior, string shipped, string priorTier, string shippedTier)
    {
        var (merged, moved, _, changed) = Move(Edit(r =>
        {
            AlertIn(r, id)["frequencySeconds"] = JsonNode.Parse(prior);
            AlertIn(r, id)["cadenceTier"] = priorTier;
        }));
        Assert.True(changed);
        Assert.Contains(id + ".frequencySeconds", moved);
        var alert = AlertIn(Root(merged!), id);
        Assert.Equal(shipped, Token(alert, "frequencySeconds"));
        Assert.Equal(shippedTier, (string?)alert["cadenceTier"]);
    }

    /// <summary>A2 and gate G-2 row T2: an operator's own frequency is kept and named, and the tier beside it stays.</summary>
    [Theory]
    [InlineData("job_duration_unusual")]
    [InlineData("low_compression_success_rates")]
    public void An_operator_frequency_is_kept_and_named(string id)
    {
        var (merged, moved, kept, _) = Move(Edit(r =>
        {
            AlertIn(r, id)["frequencySeconds"] = 1800;
            AlertIn(r, id)["cadenceTier"] = "hourly";
        }));
        Assert.DoesNotContain(id + ".frequencySeconds", moved);
        Assert.DoesNotContain(id + ".cadenceTier", moved);
        Assert.Contains(kept, k => k.StartsWith(id + ".frequencySeconds=1800", StringComparison.Ordinal));
        if (merged != null)
        {
            Assert.Equal("1800", Token(AlertIn(Root(merged), id), "frequencySeconds"));
            Assert.Equal("hourly", (string?)AlertIn(Root(merged), id)["cadenceTier"]);
        }
    }

    /// <summary>Gate G-2 row T4: a tier text SQLTriage never ships is the operator's; the frequency still moves and the
    /// text is kept as it is.</summary>
    [Fact]
    public void A_tier_text_SQLTriage_never_ships_is_kept_when_the_frequency_moves()
    {
        const string id = "job_duration_unusual";
        var (merged, moved, _, changed) = Move(Edit(r =>
        {
            AlertIn(r, id)["frequencySeconds"] = 3600;
            AlertIn(r, id)["cadenceTier"] = "night shift";
        }));
        Assert.True(changed);
        Assert.Contains(id + ".frequencySeconds", moved);
        Assert.DoesNotContain(id + ".cadenceTier", moved);
        Assert.Equal("21600", Token(AlertIn(Root(merged!), id), "frequencySeconds"));
        Assert.Equal("night shift", (string?)AlertIn(Root(merged!), id)["cadenceTier"]);
    }

    /// <summary>Gate G-2 row T5: a second start over the moved file changes nothing (no frequency moves, so no tier).</summary>
    [Fact]
    public void A_second_start_changes_nothing()
    {
        var first = Move(Edit(r =>
        {
            foreach (var id in new[] { "job_duration_unusual", "filegroup_space", "database_space_full" })
            {
                AlertIn(r, id)["frequencySeconds"] = 3600;
                AlertIn(r, id)["cadenceTier"] = "hourly";
            }
        }));
        Assert.True(first.Changed);
        var second = Move(first.Merged!);
        Assert.False(second.Changed);
        Assert.Empty(second.Moved);
        Assert.Null(second.Merged);
    }

    /// <summary>Gate G-5: the three autogrow descriptions end their first sentence before the default-trace sentence
    /// (shipped, client-visible text).</summary>
    [Fact]
    public void The_autogrow_descriptions_are_whole_sentences()
    {
        var root = Root(Shipped);
        foreach (var id in Autogrow)
        {
            var description = (string)AlertIn(root, id)["description"]!;
            var at = description.IndexOf(" Read from the default trace", StringComparison.Ordinal);
            Assert.True(at > 0, $"{id}: no default-trace sentence");
            Assert.Equal('.', description[at - 1]);
        }
    }

    /// <summary>A6 + A5: an untouched 18fe9a50 autogrow body is re-based to the 21660 s window and then moves to 21600 s.</summary>
    [Fact]
    public void An_untouched_autogrow_install_is_rebased_and_moves_to_six_hours()
    {
        var installed = BaseAutogrowInstall();
        Assert.True(AlertDefinitionMigrator.TryRepairSupersededDefinitions(installed, Shipped, out var repairedJson, out var repaired),
            "the 18fe9a50 autogrow bodies were not re-based; their signatures must be registered in SupersededDefinitionSignatures");
        foreach (var id in Autogrow) Assert.Contains(id, repaired);
        var (merged, moved, _, changed) = Move(repairedJson!);
        Assert.True(changed);
        var root = Root(merged!);
        foreach (var id in Autogrow)
        {
            Assert.Contains(id + ".frequencySeconds", moved);
            Assert.Equal("21600", Token(AlertIn(root, id), "frequencySeconds"));
            Assert.Equal(AlertCadence.Hygiene, (string?)AlertIn(root, id)["cadenceTier"]);   // gate G-2, T1
            Assert.Contains("DATEADD(SECOND, -21660, GETDATE())", (string)AlertIn(root, id)["query"]!);
            Assert.Equal(AlertCadence.LookbackSeconds(21600), 21660);
        }
    }

    /// <summary>A7: an autogrow body whose thresholds an operator tuned is not re-based; it keeps its query (the hourly
    /// window) and its 3600 s, and the kept list names why.</summary>
    [Fact]
    public void A_tuned_autogrow_install_keeps_its_query_its_frequency_and_its_window()
    {
        var installed = BaseAutogrowInstall(a => a["thresholds"] = JsonNode.Parse("{\"warning\": 3}"));
        Assert.False(AlertDefinitionMigrator.TryRepairSupersededDefinitions(installed, Shipped, out _, out var repaired)
                     && repaired.Any(id => Autogrow.Contains(id)),
            "a threshold-tuned autogrow alert was re-based; the signature hashes the thresholds, so it must not be");
        var (merged, moved, kept, _) = Move(installed);
        var root = Root(merged ?? installed);
        foreach (var id in Autogrow)
        {
            Assert.Equal("3600", Token(AlertIn(root, id), "frequencySeconds"));
            Assert.Equal(AlertCadence.Hourly, (string?)AlertIn(root, id)["cadenceTier"]);   // gate G-2, T2: a kept frequency keeps its tier
            Assert.Contains("DATEADD(SECOND, -3660, GETDATE())", (string)AlertIn(root, id)["query"]!);
            Assert.DoesNotContain(id + ".frequencySeconds", moved);
            Assert.Contains(kept, k => k.StartsWith(id + ".frequencySeconds=3600 ", StringComparison.Ordinal));
        }
    }
}
