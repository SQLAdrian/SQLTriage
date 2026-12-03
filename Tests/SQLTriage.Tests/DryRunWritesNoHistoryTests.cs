/* In the name of God, the Merciful, the Compassionate */

// ── INV-R11a (ledger row 11, lane service-first-U2, 2026-09-29): dry run writes no alert history ────────
//
// In dry run the evaluator measures and keeps its in-memory state, and writes NOTHING to the alert history
// store: no upsert on a fire or re-fire, no resolve on a measured clear, a reap or a prune, no retention
// purge and no auto-acknowledge. Every one of those passes a guarded wrapper (HistoryUpsert, HistoryResolve,
// HistoryEnforceRetention, HistoryAutoAcknowledge); HistoryWriteCensusTests keeps that set closed.
//
// THE STORE IS A TEMP ONE (lane alert-restart-refire, H2, 2026-10-07): a real encrypted history database in this
// class's own temp folder, through U3EngineHarness.IsolatedHistory. It used to be the shared database beside the
// test assembly; an engine's first EvaluateAllAsync now RELOADS the open rows of its store, so a shared store would
// hand this engine other tests' rows. Unique alert ids and servers are kept, and its rows are still resolved in
// finally. Rows are seeded BEFORE dry run goes on, including an Active
// row older than the auto-acknowledge cutoff and a Resolved row older than the retention cutoff, so an
// unguarded retention or auto-ack WOULD change something. The cutoffs are set decades out (retention 7,300
// days, auto-ack 175,200 hours) and the old rows are dated 2000-01-01, so even an unguarded run touches no
// other test's rows. Columns are compared per row, never a row count.
//
// HARNESS: the engine, the connection store and the inline orchestrator follow AlertStampKeyPerServerTests
// (BuildEngine, ConnectionsStore, CycleDefinitionsFileContaining, InlineOrchestrator).

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging.Abstractions;
using SQLTriage.Data;
using SQLTriage.Data.Caching;
using SQLTriage.Data.Models;
using SQLTriage.Data.Scheduling;
using SQLTriage.Data.Services;
using Xunit;

namespace SQLTriage.Tests;

public sealed class DryRunWritesNoHistoryTests : IDisposable
{
    private readonly string _dir;

    public DryRunWritesNoHistoryTests()
    {
        _dir = Path.Combine(Path.GetTempPath(), "dryrun-history-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_dir);
    }

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch { /* test cleanup */ }
    }

    private static readonly DateTime Y2000 = new(2000, 1, 1, 0, 0, 0, DateTimeKind.Utc);

    [Fact]
    public async Task FireClearPruneReapAndHousekeeping_leaveHistoryUntouched()
    {
        var run = Guid.NewGuid().ToString("N")[..12];
        var alert = new AlertDefinition
        {
            Id = "r11a_" + run, Name = "R11a dry run probe", Query = "SELECT 1", QueryMode = "standard",
            Operator = "greater_than", Thresholds = new AlertThresholds { Warning = 0 },
            FrequencySeconds = 1, AlwaysAlert = true, Escalate = false,
        };
        var oldAlertId = "r11a_old_" + run;
        string Srv(string s) => $"R11A-{s}-{run}";
        var live = Srv("LIVE"); var reap = Srv("REAP"); var gone = Srv("GONE"); var ack = Srv("ACK"); var old = Srv("OLD");

        using var history = U3EngineHarness.IsolatedHistory(Path.Combine(_dir, "history"));
        var seeded = new List<(string AlertId, string Server)> { (alert.Id, live), (alert.Id, reap), (alert.Id, gone), (oldAlertId, ack), (oldAlertId, old) };
        try
        {
            // ── seed, dry run OFF ──────────────────────────────────────────────────────────────
            var now = DateTime.UtcNow;
            foreach (var s in new[] { live, reap, gone }) history.UpsertAlert(Row(alert.Id, s, now.AddMinutes(-10)));
            history.UpsertAlert(Row(oldAlertId, ack, Y2000));
            history.UpsertAlert(Row(oldAlertId, old, Y2000));
            history.ResolveAlert(oldAlertId, old);

            var before = Snapshot(history, seeded);
            Assert.True(before.Count == seeded.Count, "HARNESS: not every seeded row reads back: " + string.Join(", ", before.Keys));
            Assert.Equal("Active", before[(alert.Id, live)].Status);
            Assert.Equal("Resolved", before[(oldAlertId, old)].Status);

            // ── the engine, dry run ON ─────────────────────────────────────────────────────────
            var (connections, _) = ConnectionsStore(live);
            using var svc = BuildEngine(CycleDefinitionsFile(alert), connections, history);
            svc.DryRun = true;
            svc.StandardQueryOverrideForTests = (_, _) => Task.FromResult<object?>(5.0);

            // fire (new in-memory state: the upsert would UPDATE the seeded Active row) then a measured clear
            await svc.ObserveAndApplyAsync(alert, live, 5, DateTime.UtcNow);
            Assert.Contains(svc.ActiveAlerts, s => s.AlertId == alert.Id && s.ServerName == live);
            await svc.ObserveAndApplyAsync(alert, live, 0, DateTime.UtcNow);
            Assert.DoesNotContain(svc.ActiveAlerts, s => s.AlertId == alert.Id && s.ServerName == live);

            // reap: a state whose clock is fresh and whose last fire is past the 3 s window
            await svc.ObserveAndApplyAsync(alert, reap, 5, DateTime.UtcNow);
            foreach (var s in svc.ActiveAlerts.Where(s => s.AlertId == alert.Id && s.ServerName == reap))
                s.LastTriggered = DateTime.UtcNow.AddSeconds(-20);
            svc.ResolveCleared();
            Assert.DoesNotContain(svc.ActiveAlerts, s => s.AlertId == alert.Id && s.ServerName == reap);

            // prune + retention + auto-ack + a re-fire: one whole cycle with only LIVE enabled
            await svc.ObserveAndApplyAsync(alert, gone, 5, DateTime.UtcNow);
            await svc.EvaluateAllAsync();
            Assert.DoesNotContain(svc.ActiveAlerts, s => s.AlertId == alert.Id && s.ServerName == gone);
            Assert.Contains(svc.ActiveAlerts, s => s.AlertId == alert.Id && s.ServerName == live);

            // ── SUBJECT: every seeded row, column for column ───────────────────────────────────
            var after = Snapshot(history, seeded);
            var changed = seeded.Where(k => !after.ContainsKey(k) || after[k] != before[k])
                .Select(k => $"{k.AlertId}@{k.Server}: before {before[k]}, after {(after.TryGetValue(k, out var a) ? a.ToString() : "(row gone)")}")
                .ToList();
            Assert.True(changed.Count == 0,
                "Dry run wrote the alert history (INV-R11a). CHECK the four wrappers HistoryUpsert, HistoryResolve, "
                + "HistoryEnforceRetention and HistoryAutoAcknowledge:" + Environment.NewLine + string.Join(Environment.NewLine, changed));
        }
        finally
        {
            foreach (var (id, s) in seeded) history.ResolveAlert(id, s);
        }
    }

    /// <summary>
    /// T13 (lane alert-restart-refire, INV-RR3 + INV-R11a): in dry run a NOTIFY stamps no delivery fact on the open row
    /// and an Escalate alert escalates nothing (dry run never escalates), while the reload of open rows - a READ - still
    /// happens. The row is seeded with dry run OFF and has no stamps; the engine reloads it on its first cycle, the
    /// cooldown is expired so the next breach is a real notify decision (one that reaches HistoryStampDelivery), and
    /// last_notified_at and escalated_at must still be NULL afterwards. Drop the <c>if (!_dryRun)</c> from
    /// HistoryStampDelivery and this goes red.
    /// </summary>
    [Fact]
    public async Task DryRunNotifyAndEscalation_stampNothing_butTheReloadStillHappens()
    {
        var run = Guid.NewGuid().ToString("N")[..12];
        var alert = new AlertDefinition
        {
            Id = "r11a_stamp_" + run, Name = "R11a stamp probe", Query = "SELECT 1", QueryMode = "standard",
            Operator = "greater_than", Thresholds = new AlertThresholds { Warning = 0 },
            FrequencySeconds = 1, AlwaysAlert = true, Escalate = true, EscalationAfterMinutes = 0,
        };
        var server = $"R11A-STAMP-{run}";
        var firstTriggered = DateTime.UtcNow.AddMinutes(-30);

        using var history = U3EngineHarness.IsolatedHistory(Path.Combine(_dir, "history-stamp"));
        history.UpsertAlert(Row(alert.Id, server, firstTriggered));
        var seeded = Assert.Single(history.GetOpenEpisodes(), e => e.AlertId == alert.Id);
        Assert.Null(seeded.LastNotifiedUtc);
        Assert.Null(seeded.EscalatedAtUtc);

        var (connections, _) = ConnectionsStore(server);
        using var svc = BuildEngine(CycleDefinitionsFile(alert), connections, history);
        svc.DryRun = true;
        svc.StandardQueryOverrideForTests = (_, _) => Task.FromResult<object?>(5.0);

        await svc.EvaluateAllAsync();   // the reload (a read), then a breaching measurement of the reloaded pair
        Assert.Equal(1, svc.RehydrationPasses);
        var state = Assert.Single(svc.ActiveAlerts, s => s.AlertId == alert.Id);
        Assert.True(Math.Abs((state.FirstTriggered - firstTriggered).TotalMilliseconds) < 1,
            $"HARNESS: the dry-run engine did not continue the seeded row (FirstTriggered {state.FirstTriggered:o}, seeded {firstTriggered:o}), so the reload did not happen in dry run.");

        // A real notify decision on the reloaded pair: expire its cooldown, measure it breaching again.
        var f = typeof(AlertEvaluationService).GetField("_lastNotified", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!;
        var stamps = (System.Collections.Concurrent.ConcurrentDictionary<string, DateTime>)f.GetValue(svc)!;
        foreach (var k in stamps.Keys.ToList()) stamps[k] = DateTime.UtcNow.AddDays(-1);
        await svc.ObserveAndApplyAsync(alert, server, 5, DateTime.UtcNow);
        Assert.True(stamps.Values.All(v => v > DateTime.UtcNow.AddMinutes(-1)),
            "HARNESS: the second breach made no notify decision (the cooldown stamp did not move), so nothing below is measured.");

        var after = Assert.Single(history.GetOpenEpisodes(), e => e.AlertId == alert.Id);
        Assert.True(after.LastNotifiedUtc == null && after.EscalatedAtUtc == null && !after.NotifyWithheld && after.HitCount == seeded.HitCount,
            $"Dry run stamped the delivery facts on the history row (INV-R11a): last_notified_at {after.LastNotifiedUtc:o}, "
            + $"escalated_at {after.EscalatedAtUtc:o}, withheld {after.NotifyWithheld}, hit_count {seeded.HitCount} -> {after.HitCount}. "
            + "CHECK HistoryStampDelivery's `if (!_dryRun)`.");
    }

    private static AlertState Row(string alertId, string server, DateTime at) => new()
    {
        AlertId = alertId, AlertName = "R11a", ServerName = server, Severity = "Warning", Status = AlertStatus.Active,
        LastValue = 1, ThresholdValue = 0, BasisKind = "FixedThreshold", HitCount = 1,
        FirstTriggered = at, LastTriggered = at, Message = "seeded by DryRunWritesNoHistoryTests",
    };

    private sealed record RowState(string Status, DateTime? ResolvedAt, DateTime? AcknowledgedAt, int HitCount, DateTime LastTriggered);

    private static Dictionary<(string AlertId, string Server), RowState> Snapshot(AlertHistoryService history, IEnumerable<(string AlertId, string Server)> keys)
    {
        var map = new Dictionary<(string, string), RowState>();
        foreach (var id in keys.Select(k => k.AlertId).Distinct())
            foreach (var r in history.GetHistoryByAlert(id).Value)
            {
                var k = (id, r.ServerName);
                if (keys.Contains(k)) map[k] = new RowState(r.Status, r.ResolvedAt, r.AcknowledgedAt, r.HitCount, r.LastTriggered);
            }
        return map;
    }

    private string CycleDefinitionsFile(AlertDefinition alert)
    {
        var file = new AlertDefinitionsFile
        {
            Alerts = new List<AlertDefinition> { alert },
            GlobalDefaults = new AlertGlobalDefaults { RetentionDays = 7300, AutoAcknowledgeHours = 175200 },
        };
        var path = Path.Combine(_dir, Guid.NewGuid().ToString("N") + "-alert-definitions.json");
        File.WriteAllText(path, System.Text.Json.JsonSerializer.Serialize(file));
        return path;
    }

    private (ServerConnectionManager, ServerConnection) ConnectionsStore(string server)
    {
        var c = new ServerConnection { Id = Guid.NewGuid().ToString(), ServerNames = server, UseWindowsAuthentication = true, ConnectionTimeout = 2, IsEnabled = true };
        var path = Path.Combine(_dir, Guid.NewGuid().ToString("N") + "-server-connections.json");
        File.WriteAllText(path, System.Text.Json.JsonSerializer.Serialize(new List<ServerConnection> { c }));
        return (new ServerConnectionManager(NullLogger<ServerConnectionManager>.Instance, seats: null, connectionsFilePath: path), c);
    }

    private AlertEvaluationService BuildEngine(string definitionsFilePath, ServerConnectionManager connections, AlertHistoryService history)
    {
        var templates = new AlertTemplateService(NullLogger<AlertTemplateService>.Instance);
        return new AlertEvaluationService(
            NullLogger<AlertEvaluationService>.Instance,
            new AlertDefinitionService(NullLogger<AlertDefinitionService>.Instance, definitionsFilePath),
            history,
            new AlertingService(NullLogger<AlertingService>.Instance),
            connections,
            new ToastBroadcast(),
            new NotificationChannelService(NullLogger<NotificationChannelService>.Instance, templates),
            new liveQueriesCacheStore(),
            new InlineOrchestrator(),
            evalFailureStorePath: Path.Combine(_dir, Guid.NewGuid().ToString("N") + ".json"))
        { CommunityBuildForTests = false };   // lane service-first-U3: the INV-N1 gate is tested elsewhere; here it stays open in community too
    }

    private sealed class InlineOrchestrator : IQueryOrchestrator
    {
        public async Task<QueryResult> EnqueueAsync(QueryRequest request, QueryPriority priority, CancellationToken cancellationToken = default)
        {
            try { await request.Work(cancellationToken); return new QueryResult { QueryId = request.QueryId, Success = true }; }
            catch (Exception ex) { return new QueryResult { QueryId = request.QueryId, Success = false, Exception = ex }; }
        }
        public Task<OrchestratorHealth> GetHealthAsync(CancellationToken cancellationToken = default) => Task.FromResult(new OrchestratorHealth());
        public Task<OrchestratorMetrics> GetMetricsAsync(CancellationToken cancellationToken = default) => Task.FromResult(new OrchestratorMetrics());
        public void UpdateLimits(int globalConcurrency, int perServerConcurrency) { }
        public void Start() { }
        public Task StopAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
    }
}
