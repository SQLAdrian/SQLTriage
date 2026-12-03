/* In the name of God, the Merciful, the Compassionate */

using System.IO;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Logging.Abstractions;
using SQLTriage.Data;
using SQLTriage.Data.Models;
using SQLTriage.Data.Services;

namespace SQLTriage.Tests;

/// <summary>
/// I7 (lane alert-cadence-tiers, 2026-10-15): on start the migrator moves an installed alert's frequencySeconds and
/// cooldownMinutes, and globalDefaults.cooldownMinutes, to the shipped value ONLY where the installed value is one this
/// product has shipped (AlertDefinitionMigrator.SupersededSettingValues, derived from git); any other value is an
/// operator's and is kept and named. It adds cadenceTier where absent, clears the delay+cooldown pair the edit form writes
/// (A3), and a second start changes nothing.
/// </summary>
public sealed class AlertCadenceMigratorTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "acm-" + Guid.NewGuid().ToString("N"));
    public AlertCadenceMigratorTests() => Directory.CreateDirectory(_dir);
    public void Dispose() { try { Directory.Delete(_dir, recursive: true); } catch { /* best effort */ } }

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

    /// <summary>Every prior shipped frequency of every alert moves to the shipped one (the whole derived table, not a sample).</summary>
    [Fact]
    public void An_install_at_each_prior_shipped_frequency_moves_to_the_shipped_frequency()
    {
        var cases = 0;
        foreach (var (id, moves) in AlertDefinitionMigrator.SupersededSettingValues)
        {
            var frequency = moves.Single(m => m.Property == "frequencySeconds");
            foreach (var prior in frequency.PriorShipped.Where(p => p != null && p != frequency.NewValueJson))
            {
                var installed = Edit(r => AlertIn(r, id)["frequencySeconds"] = JsonNode.Parse(prior!));
                var (merged, moved, _, changed) = Move(installed);
                Assert.True(changed, $"{id} at its prior shipped frequency {prior} did not move");
                Assert.Contains(id + ".frequencySeconds", moved);
                Assert.Equal(frequency.NewValueJson, Token(AlertIn(Root(merged!), id), "frequencySeconds"));
                cases++;
            }
        }
        Assert.True(cases >= 70, $"the derived table should hold a prior frequency for nearly every alert; it held {cases}");
    }

    [Theory]
    [InlineData("data_file_autogrow", "30")]
    [InlineData("error_log_severity", "15")]
    [InlineData("index_fragmentation", "1440")]
    [InlineData("cpu_sql_usage", "null")]
    public void A_prior_shipped_cooldown_is_removed(string id, string prior)
    {
        var (merged, moved, _, changed) = Move(Edit(r => AlertIn(r, id)["cooldownMinutes"] = JsonNode.Parse(prior)));
        Assert.True(changed);
        Assert.Contains(id + ".cooldownMinutes", moved);
        Assert.Null(Token(AlertIn(Root(merged!), id), "cooldownMinutes"));
    }

    [Fact]
    public void An_operator_frequency_and_cooldown_survive_and_are_named()
    {
        var installed = Edit(r =>
        {
            AlertIn(r, "cpu_sql_usage")["frequencySeconds"] = 120;     // never shipped for this id
            AlertIn(r, "data_file_autogrow")["cooldownMinutes"] = 45;  // never shipped for this id
        });
        var (_, moved, kept, changed) = Move(installed);
        Assert.False(changed);
        Assert.Empty(moved);
        Assert.Contains("cpu_sql_usage.frequencySeconds=120", kept);
        Assert.Contains("data_file_autogrow.cooldownMinutes=45", kept);
    }

    [Fact]
    public void The_global_reminder_moves_from_the_shipped_5_and_an_operator_global_survives()
    {
        var (merged, moved, _, changed) = Move(Edit(r => r["globalDefaults"]!["cooldownMinutes"] = 5));
        Assert.True(changed);
        Assert.Contains("globalDefaults.cooldownMinutes", moved);
        Assert.Equal("360", Token(Root(merged!)["globalDefaults"]!.AsObject(), "cooldownMinutes"));

        var (_, _, kept, operatorChanged) = Move(Edit(r => r["globalDefaults"]!["cooldownMinutes"] = 15));
        Assert.False(operatorChanged);
        Assert.Contains("globalDefaults.cooldownMinutes=15", kept);
    }

    /// <summary>A3: the edit form writes nextAlertDelayMinutes = cooldownMinutes; a pair at a shipped cooldown moves (both
    /// cleared to the shipped state), a delay that differs is an operator edit and both of its values stay.</summary>
    [Fact]
    public void The_delay_and_cooldown_pair_the_edit_form_writes_moves_and_an_operator_delay_survives()
    {
        var (merged, moved, _, changed) = Move(Edit(r =>
        {
            AlertIn(r, "data_file_autogrow")["nextAlertDelayMinutes"] = 30;
            AlertIn(r, "data_file_autogrow")["cooldownMinutes"] = 30;
        }));
        Assert.True(changed);
        Assert.Contains("data_file_autogrow.nextAlertDelayMinutes+cooldownMinutes", moved);
        var moved30 = AlertIn(Root(merged!), "data_file_autogrow");
        Assert.Equal("0", Token(moved30, "nextAlertDelayMinutes"));
        Assert.Null(Token(moved30, "cooldownMinutes"));

        var (_, _, kept, operatorChanged) = Move(Edit(r =>
        {
            AlertIn(r, "data_file_autogrow")["nextAlertDelayMinutes"] = 45;
            AlertIn(r, "data_file_autogrow")["cooldownMinutes"] = 30;
        }));
        Assert.False(operatorChanged);
        Assert.Contains("data_file_autogrow.nextAlertDelayMinutes=45", kept);
        Assert.Contains("data_file_autogrow.cooldownMinutes=30", kept);
    }

    /// <summary>The whole start sequence over a file shaped like the base's (old frequencies, the 14 cooldowns, global 5,
    /// no cadenceTier): after one start it matches the shipped schedule, and a second start writes nothing.</summary>
    [Fact]
    public void A_start_over_a_base_shaped_install_moves_everything_adds_the_tier_and_a_second_start_is_a_no_op()
    {
        var root = Root(Shipped);
        root["globalDefaults"]!["cooldownMinutes"] = 5;
        foreach (var (id, moves) in AlertDefinitionMigrator.SupersededSettingValues)
        {
            var a = AlertIn(root, id);
            a.Remove("cadenceTier");
            var f = moves.Single(m => m.Property == "frequencySeconds");
            a["frequencySeconds"] = JsonNode.Parse(f.PriorShipped.First(p => p != null)!);
            var c = moves.Single(m => m.Property == "cooldownMinutes");
            var priorCooldown = c.PriorShipped.FirstOrDefault(p => p != null && p != "null");
            if (priorCooldown != null) a["cooldownMinutes"] = JsonNode.Parse(priorCooldown);
        }
        var path = Path.Combine(_dir, "alert-definitions.json");
        File.WriteAllText(path, root.ToJsonString());

        var service = new AlertDefinitionService(NullLogger<AlertDefinitionService>.Instance, path);
        Assert.Equal(AlertCadence.ReminderMinutes, service.GetGlobalDefaults().CooldownMinutes);
        var shipped = Root(Shipped)["alerts"]!.AsArray().Select(n => n!.AsObject()).ToDictionary(o => (string)o["id"]!);
        foreach (var alert in service.GetAllAlerts())
        {
            Assert.Equal((int)shipped[alert.Id]["frequencySeconds"]!, alert.FrequencySeconds);
            Assert.Null(alert.CooldownMinutes);
            Assert.Equal((string)shipped[alert.Id]["cadenceTier"]!, alert.CadenceTier);
        }

        var once = File.ReadAllBytes(path);
        Assert.Empty(AlertDefinitionMigrator.MoveShippedSettings(path, NullLogger.Instance));
        _ = new AlertDefinitionService(NullLogger<AlertDefinitionService>.Instance, path);
        Assert.Equal(once, File.ReadAllBytes(path));
    }

    /// <summary>The five JSON event alerts' query as every build before lane bundle-alert-windows shipped it (dev
    /// f74a83de, Config/alert-definitions.json): a fixed 5-minute window, on the job START for the two job alerts.</summary>
    private static readonly System.Collections.Generic.Dictionary<string, string> PreLaneEventQuery = new()
    {
        ["data_file_autogrow"] = "IF HAS_PERMS_BY_NAME(NULL, NULL, N'ALTER TRACE') = 0 THROW 50006, N'SQLTriage cannot read file growth on this server: the monitoring login lacks ALTER TRACE, which reading the default trace needs.', 1; IF NOT EXISTS (SELECT 1 FROM sys.traces WHERE is_default = 1) THROW 50007, N'SQLTriage cannot see file growth on this server: the default trace is not running (server option default trace enabled is 0).', 1; DECLARE @path nvarchar(260) = (SELECT path FROM sys.traces WHERE is_default = 1); SELECT COUNT(*) AS value FROM sys.fn_trace_gettable(@path, DEFAULT) WHERE EventClass = 92 AND StartTime > DATEADD(MINUTE, -5, GETDATE());",
        ["log_file_autogrow"] = "IF HAS_PERMS_BY_NAME(NULL, NULL, N'ALTER TRACE') = 0 THROW 50006, N'SQLTriage cannot read file growth on this server: the monitoring login lacks ALTER TRACE, which reading the default trace needs.', 1; IF NOT EXISTS (SELECT 1 FROM sys.traces WHERE is_default = 1) THROW 50007, N'SQLTriage cannot see file growth on this server: the default trace is not running (server option default trace enabled is 0).', 1; DECLARE @path nvarchar(260) = (SELECT path FROM sys.traces WHERE is_default = 1); SELECT COUNT(*) AS value FROM sys.fn_trace_gettable(@path, DEFAULT) WHERE EventClass = 93 AND StartTime > DATEADD(MINUTE, -5, GETDATE());",
        ["tempdb_autogrow"] = "IF HAS_PERMS_BY_NAME(NULL, NULL, N'ALTER TRACE') = 0 THROW 50006, N'SQLTriage cannot read file growth on this server: the monitoring login lacks ALTER TRACE, which reading the default trace needs.', 1; IF NOT EXISTS (SELECT 1 FROM sys.traces WHERE is_default = 1) THROW 50007, N'SQLTriage cannot see file growth on this server: the default trace is not running (server option default trace enabled is 0).', 1; DECLARE @path nvarchar(260) = (SELECT path FROM sys.traces WHERE is_default = 1); SELECT COUNT(*) AS value FROM sys.fn_trace_gettable(@path, DEFAULT) WHERE EventClass IN (92, 93) AND DatabaseID = 2 AND StartTime > DATEADD(MINUTE, -5, GETDATE());",
        ["agent_job_failure"] = "SELECT COUNT(*) AS value FROM msdb.dbo.sysjobhistory h JOIN msdb.dbo.sysjobs j ON j.job_id = h.job_id WHERE h.step_id = 0 AND h.run_status = 0 AND msdb.dbo.agent_datetime(h.run_date, h.run_time) > DATEADD(MINUTE, -5, GETDATE())",
        ["agent_job_completion"] = "SELECT COUNT(*) AS value FROM msdb.dbo.sysjobhistory h WHERE h.step_id = 0 AND h.run_status = 1 AND msdb.dbo.agent_datetime(h.run_date, h.run_time) > DATEADD(MINUTE, -5, GETDATE())",
    };

    private static string PreLaneEventInstall(Action<JsonObject>? tune = null) => Edit(r =>
    {
        foreach (var (id, query) in PreLaneEventQuery)
        {
            var a = AlertIn(r, id);
            a["query"] = query;
            a["frequencySeconds"] = 300;
            tune?.Invoke(a);
        }
    });

    [Fact]
    public void The_pre_lane_query_table_is_exactly_the_json_event_alerts()
    {
        var declared = AlertCadence.EventWindowAlerts.Where(e => e.Value == AlertCadence.EventWindowReader.ShippedQuery).Select(e => e.Key).OrderBy(x => x).ToList();
        Assert.Equal(declared, PreLaneEventQuery.Keys.OrderBy(x => x).ToList());
    }

    /// <summary>Test 1 (review F2): an install whose operator changed a threshold keeps its own (5-minute) query, so it
    /// must keep frequency 300 too, and is named, for each of the five JSON event alerts.</summary>
    [Fact]
    public void An_operator_tuned_event_query_keeps_its_frequency_and_is_named()
    {
        var installed = PreLaneEventInstall(a => a["thresholds"] = JsonNode.Parse("{\"warning\": 2}"));
        Assert.False(AlertDefinitionMigrator.TryRepairSupersededDefinitions(installed, Shipped, out _, out var repaired) && repaired.Any(id => PreLaneEventQuery.ContainsKey(id)),
            "a threshold-tuned event alert was re-based; the signature hashes the thresholds, so it must not be");
        var (merged, moved, kept, _) = Move(installed);
        var root = Root(merged ?? installed);
        foreach (var id in PreLaneEventQuery.Keys)
        {
            Assert.Equal("300", Token(AlertIn(root, id), "frequencySeconds"));
            Assert.DoesNotContain(id + ".frequencySeconds", moved);
            Assert.Contains(kept, k => k.StartsWith(id + ".frequencySeconds=300 ", StringComparison.Ordinal));
        }
    }

    /// <summary>Test 2 (review F2): the same install with the shipped thresholds is re-based to the current query AND
    /// then moves to its tier, for each of the five; the three error-log scans and deadlock move freely.</summary>
    [Fact]
    public void A_rebased_event_query_moves_to_its_tier()
    {
        var installed = PreLaneEventInstall();
        Assert.True(AlertDefinitionMigrator.TryRepairSupersededDefinitions(installed, Shipped, out var repairedJson, out var repaired),
            "the pre-lane event queries were not re-based; their f74a83de signatures must be registered in SupersededDefinitionSignatures");
        foreach (var id in PreLaneEventQuery.Keys) Assert.Contains(id, repaired);
        var (merged, moved, _, changed) = Move(repairedJson!);
        Assert.True(changed);
        var root = Root(merged!);
        var shipped = Root(Shipped);
        foreach (var id in PreLaneEventQuery.Keys)
        {
            Assert.Contains(id + ".frequencySeconds", moved);
            Assert.Equal(Token(AlertIn(shipped, id), "frequencySeconds"), Token(AlertIn(root, id), "frequencySeconds"));
            Assert.Equal((string?)AlertIn(shipped, id)["query"], (string?)AlertIn(root, id)["query"]);
        }

        var handlerRead = Edit(r => { foreach (var id in new[] { "error_log_fatal", "logon_failure", "error_log_severity", "deadlock" }) AlertIn(r, id)["frequencySeconds"] = 300; });
        var (m2, moved2, _, _) = Move(handlerRead);
        foreach (var id in new[] { "error_log_fatal", "logon_failure", "error_log_severity", "deadlock" })
        {
            Assert.Contains(id + ".frequencySeconds", moved2);
            Assert.Equal(Token(AlertIn(shipped, id), "frequencySeconds"), Token(AlertIn(Root(m2!), id), "frequencySeconds"));
        }
    }
}
