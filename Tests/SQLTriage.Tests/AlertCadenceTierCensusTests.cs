/* In the name of God, the Merciful, the Compassionate */

using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using SQLTriage.Data;
using SQLTriage.Data.Services;
using Xunit.Abstractions;

namespace SQLTriage.Tests;

/// <summary>
/// I1, I2, I8 (lane alert-cadence-tiers, 2026-10-15): the SHIPPED alert-definitions.json (the embedded resource, the file
/// that ships) parsed with a JSON parser, every definition enumerated. Each names a known tier; its frequency is the tier
/// period unless allow-listed; it carries no cooldownMinutes; every allow-list entry names a shipped id with a reason;
/// every shipped id has a migrator settings move whose new value is the shipped value; the global reminder is the one
/// constant. Plus the A13 measurement. A1's lookback rule (an event alert runs no slower than the window it reads) moved
/// on 2026-10-26 (lane bundle-alert-windows) to EventWindowLookbackCensusTests, which reads the syntax tree instead of
/// this file's old regex.
/// </summary>
public sealed class AlertCadenceTierCensusTests
{
    private readonly ITestOutputHelper _out;
    public AlertCadenceTierCensusTests(ITestOutputHelper output) => _out = output;

    private static JsonDocument ShippedDocument() => JsonDocument.Parse(AlertDefinitionMigrator.ReadShippedDefaults()!);

    private static List<JsonElement> ShippedAlerts(JsonDocument doc) => doc.RootElement.GetProperty("alerts").EnumerateArray().ToList();

    private static string Id(JsonElement a) => a.GetProperty("id").GetString()!;

    private static string? Raw(JsonElement o, string property) => o.TryGetProperty(property, out var v) ? v.GetRawText() : null;

    [Fact]
    public void Every_shipped_alert_names_a_known_tier_runs_at_its_period_unless_allow_listed_and_carries_no_cooldown()
    {
        using var doc = ShippedDocument();
        var alerts = ShippedAlerts(doc);
        Assert.Equal(81, alerts.Count);   // 81 since lane bundle-sp-triage-and-alerts added agent_job_history_limiter_long (urgent, R-A1)
        var problems = new List<string>();
        foreach (var a in alerts)
        {
            var id = Id(a);
            if (!a.TryGetProperty("cadenceTier", out var tierElement) || tierElement.ValueKind != JsonValueKind.String
                || !AlertCadence.TryGetPeriod(tierElement.GetString(), out var period))
            {
                problems.Add($"{id}: no known cadenceTier ({Raw(a, "cadenceTier") ?? "absent"})");
                continue;
            }
            var frequency = a.GetProperty("frequencySeconds").GetInt32();
            var expected = AlertCadence.FrequencyAllowList.TryGetValue(id, out var exception) ? exception.Seconds : period;
            if (frequency != expected) problems.Add($"{id}: frequencySeconds {frequency}, its tier {tierElement.GetString()} says {expected}");
            if (a.TryGetProperty("cooldownMinutes", out _)) problems.Add($"{id}: carries cooldownMinutes {Raw(a, "cooldownMinutes")}");
        }
        Assert.True(problems.Count == 0, "I2: " + string.Join(Environment.NewLine, problems));
    }

    /// <summary>R2: the tier map is the ruling's (tier-assignment.json, 80 of 80 ids): 13 / 24 / 11 / 32, then 13 / 24 / 5 / 38
    /// once six hourly alerts moved to hygiene (lane collector-cadence-and-report, Adrian 2026-11-17 "Stricter"), then 14 / 24 / 5 / 38
    /// when lane bundle-sp-triage-and-alerts added the urgent agent_job_history_limiter_long (orchestrator ruling R-A1).</summary>
    [Fact]
    public void The_tier_counts_are_the_ruled_ones()
    {
        using var doc = ShippedDocument();
        var counts = ShippedAlerts(doc).GroupBy(a => a.GetProperty("cadenceTier").GetString()!.ToLowerInvariant())
            .ToDictionary(g => g.Key, g => g.Count());
        _out.WriteLine(string.Join(", ", counts.OrderBy(k => k.Key).Select(k => $"{k.Key}={k.Value}")));
        Assert.Equal(14, counts.GetValueOrDefault(AlertCadence.Urgent));
        Assert.Equal(24, counts.GetValueOrDefault(AlertCadence.Performance));
        Assert.Equal(5, counts.GetValueOrDefault(AlertCadence.Hourly));
        Assert.Equal(38, counts.GetValueOrDefault(AlertCadence.Hygiene));
    }

    [Fact]
    public void Every_allow_list_entry_names_a_shipped_id_and_a_reason()
    {
        using var doc = ShippedDocument();
        var ids = ShippedAlerts(doc).Select(Id).ToHashSet(StringComparer.OrdinalIgnoreCase);
        Assert.Equal(3, AlertCadence.FrequencyAllowList.Count);   // index_fragmentation, deadlock_rate (the 9 event alerts left 2026-10-26), low_compression_success_rates (2026-11-19)
        foreach (var (id, e) in AlertCadence.FrequencyAllowList)
        {
            Assert.True(ids.Contains(id), $"allow-list entry {id} names no shipped alert");
            Assert.False(string.IsNullOrWhiteSpace(e.Reason), $"allow-list entry {id} has no reason");
            Assert.True(e.Seconds > 0, id);
        }
        Assert.Equal(9, AlertCadence.EventAlertIds.Count);
        Assert.DoesNotContain("deadlock_rate", AlertCadence.EventAlertIds);
        Assert.DoesNotContain("index_fragmentation", AlertCadence.EventAlertIds);
    }

    [Fact]
    public void Every_shipped_alert_has_a_settings_move_whose_new_value_is_the_shipped_value()
    {
        using var doc = ShippedDocument();
        var alerts = ShippedAlerts(doc);
        var problems = new List<string>();
        foreach (var a in alerts)
        {
            var id = Id(a);
            if (!AlertDefinitionMigrator.SupersededSettingValues.TryGetValue(id, out var moves))
            {
                problems.Add($"{id}: no settings move");
                continue;
            }
            foreach (var property in new[] { "frequencySeconds", "cooldownMinutes" })
            {
                var move = moves.SingleOrDefault(m => m.Property == property);
                if (move == null) problems.Add($"{id}: no {property} move");
                else if (move.NewValueJson != Raw(a, property))
                    problems.Add($"{id}.{property}: the move says {move.NewValueJson ?? "absent"}, the shipped file {Raw(a, property) ?? "absent"}");
            }
        }
        var shippedIds = alerts.Select(Id).ToHashSet(StringComparer.OrdinalIgnoreCase);
        problems.AddRange(AlertDefinitionMigrator.SupersededSettingValues.Keys.Where(k => !shippedIds.Contains(k)).Select(k => $"{k}: a move for no shipped alert"));
        Assert.True(problems.Count == 0, "I8: " + string.Join(Environment.NewLine, problems));
    }

    [Fact]
    public void The_shipped_global_reminder_is_the_one_constant()
    {
        using var doc = ShippedDocument();
        var global = doc.RootElement.GetProperty("globalDefaults");
        Assert.Equal(AlertCadence.ReminderMinutes, global.GetProperty("cooldownMinutes").GetInt32());
        Assert.Equal(AlertDefinitionMigrator.GlobalReminderMove.NewValueJson, Raw(global, "cooldownMinutes"));
        Assert.Equal(360, AlertCadence.ReminderMinutes);
    }

    /// <summary>A13: enabled checks per hour per server, from the shipped file (the engine's 300 s log-scan clamp
    /// applied). The base 604d8152 measured 2979 by the same arithmetic (lane evidence checks-per-hour.py). Re-pinned
    /// from 300 s to their tiers (74 enabled alerts; the critic's j2.py and the lane's own arithmetic agree). Re-pinned
    /// 2026-11-19 by lane collector-cadence-and-report: 943.375 -> 938.25 (six alerts 3600 -> 21600 s, -5.0; low_compression
    /// 21600 -> 86400 s, -0.125), printed 938.2 by Math.Round's to-even rule at the exact midpoint. Re-pinned 2026-11-25 by
    /// lane bundle-sp-triage-and-alerts: 938.25 -> 998.25 (agent_job_history_limiter_long, enabled, urgent at 60 s, +60),
    /// printed 998.2 by the same to-even rule; 998.25 / 2979 = 0.335, still about a third of the base.</summary>
    [Fact]
    public void Checks_per_hour_per_server_are_printed_and_fell_by_about_two_thirds()
    {
        var alerts = AlertQueryCensusSource.Shipped().Where(a => a.Enabled).ToList();
        var perHour = alerts.Sum(a => 3600.0 / AlertEvaluationService.EffectiveFrequencySeconds(a));
        _out.WriteLine($"enabled={alerts.Count} checks/hour/server={perHour:F3} (base 604d8152: 2979.0; f74a83de: 1034.2; 18fe9a50: 943.375)");
        Assert.Equal(998.2, Math.Round(perHour, 1));
    }
}
