/* In the name of God, the Merciful, the Compassionate */

// ── B0-1 (lane b0-1-alert-settings-fix, 2026-12-03): the engine never purges or auto-acknowledges on a bad value ──
//
// The definitions FILE can hold a retention or auto-acknowledge value outside its range: an older build saved an
// emptied Global Settings box as 0, or someone edited the file. 0 retention purges every resolved alert, 0
// auto-acknowledge acknowledges every active one. INVARIANT: the engine SKIPS that action for the cycle, logs ONE
// Warning per distinct value, and never clamps. Ranges: AlertGlobalRanges. The rows are seeded dated 2000-01-01,
// so any unguarded purge or acknowledge changes them. We believe the fact goes red without the guard in
// EvaluateAllAsync (read from PurgeOldRecords and AutoAcknowledge; a light lane runs no mutant).

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging.Abstractions;
using SQLTriage.Data;
using SQLTriage.Data.Models;
using SQLTriage.Data.Services;
using Xunit;

namespace SQLTriage.Tests;

public sealed class AlertGlobalRangeEngineTests
{
    private static readonly DateTime Y2000 = new(2000, 1, 1, 0, 0, 0, DateTimeKind.Utc);

    [Theory]
    [InlineData("retention")]
    [InlineData("auto-acknowledge")]
    public async Task B0_1_an_out_of_range_value_in_the_file_skips_the_destructive_action(string which)
    {
        var retention = which == "retention";
        var defaults = new AlertGlobalDefaults { RetentionDays = retention ? 0 : 365, AutoAcknowledgeHours = retention ? 24 : 0 };
        var alert = U3EngineHarness.Standard("b0_1_" + Guid.NewGuid().ToString("N")[..10]);
        using var h = new U3EngineHarness(defaults, U3EngineHarness.NoChannels(), alerts: new[] { alert });
        var server = U3EngineHarness.Server;

        // retention: a Resolved row from 2000 (0 days would purge it). auto-acknowledge: an Active row from 2000 on the
        // alert's own server (0 hours would acknowledge it).
        h.History.UpsertAlert(Row(alert, server, Y2000));
        if (retention) h.History.ResolveAlert(alert.Id, server);
        var before = Assert.Single(h.History.GetHistoryByAlert(alert.Id).Value);

        var connections = ConnectionsStore(h.Dir, server);
        var log = new U3CapturingLogger<AlertEvaluationService>();
        using var engine = h.NewEngineOverThisStore(connections, log, history: h.History);
        engine.StandardQueryOverrideForTests = (_, _) => Task.FromResult<object?>(retention ? 0.0 : 15.0);

        await engine.EvaluateAllAsync();
        await engine.EvaluateAllAsync();

        var rows = h.History.GetHistoryByAlert(alert.Id).Value;
        if (retention)
            Assert.True(rows.Any(r => r.Id == before.Id && r.Status == "Resolved"),
                "B0-1: retention 0 in the file purged a resolved alert. The engine must skip the purge (AlertGlobalRanges).");
        else
            Assert.True(rows.All(r => r.Status != "Acknowledged" && r.AcknowledgedAt == null),
                "B0-1: auto-acknowledge 0 in the file acknowledged an active alert. The engine must skip it (AlertGlobalRanges).");

        var warned = log.At(Microsoft.Extensions.Logging.LogLevel.Warning).Where(l => l.Contains(retention ? "retention is 0 days" : "auto-acknowledge is 0 hours", StringComparison.Ordinal)).ToList();
        Assert.True(warned.Count == 1, $"B0-1: expected ONE Warning for the out-of-range value over two cycles, got {warned.Count}: " + string.Join(" | ", warned));
    }

    [Fact]
    public void B0_1_a_global_reminder_below_1_reads_as_1_minute()
    {
        var alert = U3EngineHarness.Standard("b0_1_cd_" + Guid.NewGuid().ToString("N")[..10]);
        using var h = new U3EngineHarness(new AlertGlobalDefaults { CooldownMinutes = 0 }, U3EngineHarness.NoChannels(), alerts: new[] { alert });
        alert.CooldownMinutes = null;
        Assert.Equal(TimeSpan.FromMinutes(1), h.Definitions.GetCooldown(alert));
    }

    private static AlertState Row(AlertDefinition alert, string server, DateTime at) => new()
    {
        AlertId = alert.Id, AlertName = alert.Name, ServerName = server, Severity = "Warning", Status = AlertStatus.Active,
        LastValue = 15, ThresholdValue = 10, BasisKind = "FixedThreshold", HitCount = 1,
        FirstTriggered = at, LastTriggered = at, Message = "seeded by AlertGlobalRangeEngineTests",
    };

    private static ServerConnectionManager ConnectionsStore(string dir, string server)
    {
        var c = new ServerConnection { Id = Guid.NewGuid().ToString(), ServerNames = server, UseWindowsAuthentication = true, ConnectionTimeout = 2, IsEnabled = true };
        var path = Path.Combine(dir, Guid.NewGuid().ToString("N") + "-server-connections.json");
        File.WriteAllText(path, System.Text.Json.JsonSerializer.Serialize(new List<ServerConnection> { c }));
        return new ServerConnectionManager(NullLogger<ServerConnectionManager>.Instance, seats: null, connectionsFilePath: path);
    }
}
