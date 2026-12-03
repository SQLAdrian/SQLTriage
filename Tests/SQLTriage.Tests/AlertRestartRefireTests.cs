/* In the name of God, the Merciful, the Compassionate */

// ── lane alert-restart-refire (2026-10-07): a service restart must not repeat notifications ─────────────────────
//
// INV-RR1 (no restart re-send): for every (alert, server) whose history row is open when an engine stops, the next
// engine over the same store sends no firing notification and no escalation that one uninterrupted engine, seeing
// the same measurements, would not have sent. INV-RR2 (no restart silence): a restart never withholds a notification
// the uninterrupted engine would have sent; it may delay one, by at most one cooldown or one check period, whichever is
// longer (INV-RN1 below), never send it early. INV-RR3: the reload writes nothing.
//
// INV-RN1 (lane restart-renotify-frequency, 2026-10-09): after a reload (engine start, or a hand-back after standing
// by) the first re-notify of a continued episode is never sent before L + max(cooldown, EffectiveFrequencySeconds),
// L = its last send. Measured defect: the reload restored L but not the scheduler clock, so an hourly alert with the
// shipped 5-minute cooldown re-sent at its first check after a restart (5 sends on this PC at each of the 4428 and 4450
// deploy restarts, 2026-10-08/09). Product: AlertEvaluationService.NotifyFiringCycle. Tests: HourlyCheckAcrossRestart_*
// and HourlyCheckAcrossHandBack_* below.
//
// THE RESTART, in process: engine A is U3EngineHarness's engine over a temp alert-history.db; it is driven, then
// stopped. Engine B is a NEW AlertEvaluationService over a NEW AlertHistoryService repointed to the SAME store file
// (U3EngineHarness.NewEngineOverThisStore), with the same definitions, channels and toasts. B is driven through
// EvaluateAllAsync, so the reload runs exactly where the product runs it. Dispatches are counted as requests on the
// harness's capturing webhook handler; fires, sends and escalations as B's own log lines.
//
// Measured defect this pins (U3b gate lab, P2b): 78 of 79 active alerts fired again after one restart, 47 were sent
// again. Product: AlertEvaluationService.RehydrateOpenEpisodes, AlertHistoryService.GetOpenEpisodes / StampDelivery.
// The portal urgent-event twin (H1, T14) lives in Portal/AlertRestartRefireUrgentTests (full profile only).

using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using SQLTriage.Data;
using SQLTriage.Data.Models;
using SQLTriage.Data.Scheduling;
using SQLTriage.Data.Services;
using Xunit;

namespace SQLTriage.Tests;

public sealed class AlertRestartRefireTests
{
    private const string Server = U3EngineHarness.Server;
    private const string DeadEndpoint = "127.0.0.1,1";   // U3EngineHarness.SpecialCycleAsync's server: refused at once

    private static AlertGlobalDefaults Defaults(bool quietCause = false) => new() { CooldownMinutes = 30, QuietCauseAlerts = quietCause };

    private static AlertDefinition Clone(AlertDefinition a)
        => System.Text.Json.JsonSerializer.Deserialize<AlertDefinition>(System.Text.Json.JsonSerializer.Serialize(a))!;

    private static int Lines(U3CapturingLogger<AlertEvaluationService> log, string prefix)
        => log.All().Count(l => l.StartsWith(prefix, StringComparison.Ordinal));

    private static AlertState StateOf(AlertEvaluationService engine, string alertId)
        => Assert.Single(engine.ActiveAlerts, s => s.AlertId == alertId);

    private static AlertHistoryService.OpenEpisode OpenRow(U3EngineHarness h, string alertId)
        => Assert.Single(h.History.GetOpenEpisodes(), e => e.AlertId == alertId);

    private static void SetValue(AlertEvaluationService engine, Func<AlertDefinition, double> value)
        => engine.StandardQueryOverrideForTests = (a, _) => Task.FromResult<object?>(value(a));

    // ── T1 / T2: still breaching across the restart ──────────────────────────────────────────────────────────

    [Fact]
    public async Task StillBreachingAcrossRestart_sendsNothing_standardPath()
    {
        var alert = U3EngineHarness.Standard("arr_t1");
        using var h = new U3EngineHarness(Defaults(), U3EngineHarness.WebhookOnly(), alerts: new[] { alert });
        await h.CycleAsync(alert, 15);
        Assert.Equal(1, h.WebhookPosts);   // HARNESS: engine A sent the new episode
        var rowA = OpenRow(h, alert.Id);
        Assert.NotNull(rowA.LastNotifiedUtc);
        h.Engine.Stop();

        var log = new U3CapturingLogger<AlertEvaluationService>();
        using var b = h.NewEngineOverThisStore(h.ConnectionsFor(Server), log);
        SetValue(b, _ => 15);
        await b.EvaluateAllAsync();
        await b.LastFiringDispatch;

        Assert.Equal(1, b.RehydrationPasses);
        Assert.True(h.WebhookPosts == 1 && Lines(log, "Alert fired:") == 0 && Lines(log, "Alert sent:") == 0,
            $"A restart re-sent a still-breaching episode (INV-RR1): webhook posts {h.WebhookPosts} (A alone sent 1), "
            + $"B 'Alert fired:' {Lines(log, "Alert fired:")}, B 'Alert sent:' {Lines(log, "Alert sent:")}. CHECK RehydrateOpenEpisodes and its call in EvaluateAllAsync.");
        var rowB = OpenRow(h, alert.Id);
        Assert.Equal(rowA.Id, rowB.Id);
        Assert.Equal(2, rowB.HitCount);
    }

    [Fact]
    public async Task StillBreachingAcrossRestart_sendsNothing_specialPath()
    {
        var alert = U3EngineHarness.Special("arr_t2");
        using var h = new U3EngineHarness(Defaults(), U3EngineHarness.WebhookOnly(), alerts: new[] { alert });
        await h.SpecialCycleAsync(alert);
        Assert.Equal(1, h.WebhookPosts);   // HARNESS: engine A sent the new episode
        var rowA = OpenRow(h, alert.Id);
        h.Engine.Stop();

        var log = new U3CapturingLogger<AlertEvaluationService>();
        using var b = h.NewEngineOverThisStore(h.ConnectionsFor(DeadEndpoint), log);
        await b.EvaluateAllAsync();   // the special handler measures the dead endpoint again: still breaching
        await b.LastFiringDispatch;

        Assert.Contains(b.ActiveAlerts, s => s.AlertId == alert.Id);   // HARNESS: B measured it (still breaching)
        Assert.True(h.WebhookPosts == 1 && Lines(log, "Alert fired:") == 0 && Lines(log, "Alert sent:") == 0,
            $"A restart re-sent a still-breaching special-path episode (INV-RR1): webhook posts {h.WebhookPosts}, "
            + $"B 'Alert fired:' {Lines(log, "Alert fired:")}, B 'Alert sent:' {Lines(log, "Alert sent:")}.");
        Assert.Equal(rowA.Id, OpenRow(h, alert.Id).Id);
    }

    // ── T3: the cooldown is continued, not restarted ─────────────────────────────────────────────────────────

    [Fact]
    public async Task CooldownElapsedAcrossRestart_sendsExactlyOneReNotify()
    {
        var alert = U3EngineHarness.Standard("arr_t3");
        using var h = new U3EngineHarness(Defaults(), U3EngineHarness.WebhookOnly(), alerts: new[] { alert });
        await h.CycleAsync(alert, 15);
        Assert.Equal(1, h.WebhookPosts);
        h.Engine.Stop();
        // The last send was two hours ago: the 30-minute cooldown elapsed during the downtime.
        h.History.StampDelivery(alert.Id, Server, DateTime.UtcNow.AddHours(-2), null, null);

        var log = new U3CapturingLogger<AlertEvaluationService>();
        using var b = h.NewEngineOverThisStore(h.ConnectionsFor(Server), log);
        SetValue(b, _ => 15);
        await b.EvaluateAllAsync();
        await b.LastFiringDispatch;

        var sent = log.All().Where(l => l.StartsWith("Alert sent:", StringComparison.Ordinal)).ToList();
        Assert.True(h.WebhookPosts == 2 && sent.Count == 1 && sent[0].EndsWith(" - re-notify", StringComparison.Ordinal)
                    && Lines(log, "Alert fired:") == 0,
            $"After a restart longer than the cooldown, exactly one re-notify is due (INV-RR2): webhook posts {h.WebhookPosts} "
            + $"(expected 2), B sends [{string.Join(" | ", sent)}], B 'Alert fired:' {Lines(log, "Alert fired:")}.");
    }

    // ── INV-RN1: an alert checked less often than its cooldown (the shipped hourly checks, 5-minute cooldown) ──────

    /// <summary>The shipped shape: FrequencySeconds 3600, global cooldown 5 minutes. Built BEFORE the harness so the
    /// definitions file carries it.</summary>
    private static AlertDefinition Hourly(string id, int? nextAlertDelayMinutes)
    {
        var a = U3EngineHarness.Standard(id);
        a.FrequencySeconds = 3600;
        a.NextAlertDelayMinutes = nextAlertDelayMinutes;
        return a;
    }

    // lane alert-cadence-tiers (2026-10-15): 5 was the SHIPPED global cooldown, and the settings migrator now moves a file holding it to 360 (I7); 
    // INV-RN1 is about a cooldown SHORTER than the check period, so this pins 6, an operator value the migrator keeps.
    private static AlertGlobalDefaults ShippedCooldown() => new() { CooldownMinutes = 6 };

    /// <summary>Sends in this engine's log, each asserted to be a continued episode (" - re-notify").</summary>
    private static int ReNotifies(U3CapturingLogger<AlertEvaluationService> log)
    {
        var sent = log.All().Where(l => l.StartsWith("Alert sent:", StringComparison.Ordinal)).ToList();
        Assert.All(sent, l => Assert.EndsWith(" - re-notify", l));
        return sent.Count;
    }

    /// <summary>INV-RN1 at engine start. The row's last send is <paramref name="lastSentMinutesAgo"/> before the restart.
    /// <paramref name="firstCycleSends"/>: what B's first check sends (never early: in the 0-rows the hourly check period
    /// has not passed since the last send). <paramref name="secondCheckSends"/>: what B's NEXT check sends, one check
    /// period later (the due stamp moved through the RecordEvaluationAttempt seam): late, never silent (INV-RR2), unless
    /// the alert's own delay is still running. Rows 32 and 53 are the measured restarts (4428: 32 min; 4450: 53 min).</summary>
    [Theory]
    [InlineData(32, null, 0, 1)]
    [InlineData(53, null, 0, 1)]
    [InlineData(61, null, 1, 0)]
    [InlineData(32, 10, 0, 1)]    // the alert's own 10-minute delay is raised to the check period as well
    [InlineData(61, 90, 0, 0)]    // a delay ABOVE the check period is kept as it is: 61 < 90 on both checks
    public async Task HourlyCheckAcrossRestart_firstReNotifyIsNeverEarly(int lastSentMinutesAgo, int? nextAlertDelayMinutes,
                                                                        int firstCycleSends, int secondCheckSends)
    {
        var alert = Hourly("arr_rn1_" + lastSentMinutesAgo + "_" + (nextAlertDelayMinutes?.ToString() ?? "n"), nextAlertDelayMinutes);
        using var h = new U3EngineHarness(ShippedCooldown(), U3EngineHarness.WebhookOnly(), alerts: new[] { alert });
        await h.CycleAsync(alert, 15);
        Assert.Equal(1, h.WebhookPosts);   // HARNESS: engine A sent the new episode
        h.Engine.Stop();
        h.History.StampDelivery(alert.Id, Server, DateTime.UtcNow.AddMinutes(-lastSentMinutesAgo), null, null);
        var postsA = h.WebhookPosts;

        var log = new U3CapturingLogger<AlertEvaluationService>();
        using var b = h.NewEngineOverThisStore(h.ConnectionsFor(Server), log);
        SetValue(b, _ => 15);
        await b.EvaluateAllAsync();
        await b.LastFiringDispatch;

        Assert.Equal(1, b.RehydrationPasses);
        Assert.Null(StateOf(b, alert.Id).RehydratedAtUtc);   // HARNESS: B's first cycle measured the reloaded episode
        var first = ReNotifies(log);
        Assert.True(first == firstCycleSends && h.WebhookPosts - postsA == firstCycleSends && Lines(log, "Alert fired:") == 0,
            $"INV-RN1: an hourly alert last sent {lastSentMinutesAgo} min before a restart (delay {nextAlertDelayMinutes?.ToString() ?? "none"}, "
            + $"cooldown 5 min) must send {firstCycleSends} on the first check after it: B sends {first}, webhook posts after A's "
            + $"{h.WebhookPosts - postsA}, B 'Alert fired:' {Lines(log, "Alert fired:")}. CHECK AlertEvaluationService.NotifyFiringCycle's firstSinceReload raise.");

        // One check period later: the next normal check.
        b.RecordEvaluationAttempt(alert.Id, DateTime.UtcNow.AddSeconds(-3601));
        await b.EvaluateAllAsync();
        await b.LastFiringDispatch;
        var second = ReNotifies(log) - first;
        Assert.True(second == secondCheckSends && h.WebhookPosts - postsA == firstCycleSends + secondCheckSends,
            $"INV-RR2 (late, never silent): the check one period after the restart must send {secondCheckSends}: B sends {second}, "
            + $"webhook posts after A's {h.WebhookPosts - postsA}.");
    }

    /// <summary>INV-RN1's twin: the desktop taking the checks back from the service (ApplyResumeIfPending resets the
    /// reload latch and clears the per-pair state, but not the per-alert scheduler clock). The flow is
    /// DesktopDefersHandBackTests.T4_HandBackAfterTheWindowRanLiveFirst_reloadsAgain_andSendsNothingTheServiceSent with
    /// an hourly alert; Verified()/Lapsed are copied from that class (outside this lane's lock: a recorded duplication).
    /// The due stamp is moved through the RecordEvaluationAttempt seam, not by reflection.</summary>
    [Fact]
    public async Task HourlyCheckAcrossHandBack_firstReNotifyWaitsForTheNextCheck()
    {
        var alert = Hourly("arr_rn1_handback", null);
        using var h = new U3EngineHarness(ShippedCooldown(), U3EngineHarness.WebhookOnly(), alerts: new[] { alert });
        var log = new U3CapturingLogger<AlertEvaluationService>();
        using var b = h.NewEngineOverThisStore(h.ConnectionsFor(Server), log);
        var breaching = false;
        var queries = 0;
        b.StandardQueryOverrideForTests = (_, _) => { System.Threading.Interlocked.Increment(ref queries); return Task.FromResult<object?>(breaching ? 15.0 : 0.0); };
        try
        {
            // 1. The window runs alone and measures live (not breaching); its first pass rehydrates.
            HostRole.StatusForTests.Value = Lapsed;
            await b.EvaluateAllAsync();
            Assert.True(queries > 0 && b.RehydrationPasses == 1, "HARNESS: the window measured live first.");

            // 2. The service starts: the window stands down. 3. The service sends the hourly alert's new episode.
            HostRole.StatusForTests.Value = Verified();
            await b.EvaluateAllAsync();
            Assert.True(b.DeferredToHost);
            HostRole.StatusForTests.Value = Lapsed;
            await h.CycleAsync(alert, 15);
            Assert.Equal(1, h.WebhookPosts);   // HARNESS: the service sent it
            HostRole.StatusForTests.Value = Verified();
            await b.EvaluateAllAsync();
            // Its last send was 32 minutes ago (the shape of the 4428 restart).
            h.History.StampDelivery(alert.Id, Server, DateTime.UtcNow.AddMinutes(-32), null, null);

            // 4. The service stops with the alert still breaching; the window's check is due.
            breaching = true;
            b.RecordEvaluationAttempt(alert.Id, DateTime.UtcNow.AddSeconds(-3601));
            var queriesBefore = queries;
            HostRole.StatusForTests.Value = Lapsed;
            await b.EvaluateAllAsync();
            await b.LastFiringDispatch;

            Assert.False(b.DeferredToHost);
            Assert.True(queries > queriesBefore && b.RehydrationPasses == 2, $"HARNESS: the hand-back reloads and measures again; passes {b.RehydrationPasses}.");
            Assert.Null(StateOf(b, alert.Id).RehydratedAtUtc);   // HARNESS: the reloaded episode was measured breaching
            Assert.True(h.WebhookPosts == 1 && ReNotifies(log) == 0 && Lines(log, "Alert fired:") == 0,
                $"INV-RN1 (hand-back): an hourly alert last sent 32 min ago must not re-send on the window's first check after it "
                + $"takes the checks back: webhook posts {h.WebhookPosts} (the service sent 1), window sends {ReNotifies(log)}, "
                + $"'Alert fired:' {Lines(log, "Alert fired:")}. CHECK AlertEvaluationService.NotifyFiringCycle's firstSinceReload raise.");

            // 5. The next check, one period later: exactly one re-notify (late, never silent).
            b.RecordEvaluationAttempt(alert.Id, DateTime.UtcNow.AddSeconds(-3601));
            await b.EvaluateAllAsync();
            await b.LastFiringDispatch;
            Assert.True(h.WebhookPosts == 2 && ReNotifies(log) == 1,
                $"INV-RR2 after a hand-back: the next check must send exactly one re-notify: webhook posts {h.WebhookPosts} (expected 2), window sends {ReNotifies(log)}.");
        }
        finally
        {
            HostRole.StatusForTests.Value = null;
        }
    }

    /// <summary>Copied from DesktopDefersHandBackTests: a verified lease with every twin live.</summary>
    private static HostLeaseStatus Verified() => new(LeaseVerdict.Verified, new HostEngineLease
    {
        Pid = 1, HostKind = HostEngineLease.KindService, ExePath = "x", Build = 1, HostRuns = HostRole.TwinSet.ToArray(),
        LiveTicks = HostRole.TwinSet.ToDictionary(n => n, _ => new TwinLiveTick { LastLiveTickUtc = DateTime.UtcNow, TickSeconds = 3600 }, StringComparer.Ordinal),
    }, "test: verified");

    /// <summary>Copied from DesktopDefersHandBackTests.</summary>
    private static readonly HostLeaseStatus Lapsed = new(LeaseVerdict.NotHeld, null, "test: the service stopped");

    // ── T4: an escalated episode never pages again ───────────────────────────────────────────────────────────

    [Fact]
    public async Task EscalatedEpisodeAcrossRestart_neverPagesAgain_timeBased()
    {
        var alert = U3EngineHarness.Standard("arr_t4t");
        alert.Escalate = true;
        alert.EscalationAfterMinutes = 0;   // escalates on its first firing cycle
        await AssertEscalatedEpisodeDoesNotPageAgain(alert);
    }

    [Fact]
    public async Task EscalatedEpisodeAcrossRestart_neverPagesAgain_eventCount()
    {
        var alert = U3EngineHarness.Standard("arr_t4e");
        alert.Escalate = true;
        alert.EscalationThresholdEvents = 1;
        alert.EscalationWindowMinutes = 60;
        await AssertEscalatedEpisodeDoesNotPageAgain(alert);
    }

    private static async Task AssertEscalatedEpisodeDoesNotPageAgain(AlertDefinition alert)
    {
        using var h = new U3EngineHarness(Defaults(), U3EngineHarness.WebhookOnly(), alerts: new[] { alert });
        await h.CycleAsync(alert, 15);
        Assert.True(Assert.Single(h.Engine.ActiveAlerts).IsEscalated, "HARNESS: engine A did not escalate");
        Assert.Contains(h.Log.All(), l => l.StartsWith("Alert escalated:", StringComparison.Ordinal));
        Assert.NotNull(OpenRow(h, alert.Id).EscalatedAtUtc);
        var postsAfterA = h.WebhookPosts;
        h.Engine.Stop();

        var log = new U3CapturingLogger<AlertEvaluationService>();
        using var b = h.NewEngineOverThisStore(h.ConnectionsFor(Server), log);
        SetValue(b, _ => 15);
        await b.EvaluateAllAsync();
        await b.LastFiringDispatch;
        await b.LastEscalationDispatch;

        Assert.True(Lines(log, "Alert escalated:") == 0 && h.WebhookPosts == postsAfterA,
            $"A restart paged an already-escalated episode again (INV-RR1): B 'Alert escalated:' {Lines(log, "Alert escalated:")}, "
            + $"webhook posts {postsAfterA} -> {h.WebhookPosts}. CHECK the escalation stamp and the reload of escalated_at.");
        Assert.True(StateOf(b, alert.Id).IsEscalated);
    }

    // ── T5: an acknowledgement survives ──────────────────────────────────────────────────────────────────────

    [Fact]
    public async Task AcknowledgedAcrossRestart_staysAcknowledged_andDoesNotEscalate()
    {
        var alert = U3EngineHarness.Standard("arr_t5");
        alert.Escalate = true;
        alert.EscalationAfterMinutes = 0;   // B would page at once if it lost the acknowledgement
        using var h = new U3EngineHarness(Defaults(), U3EngineHarness.WebhookOnly(), alerts: new[] { alert });
        var noEscalation = Clone(alert);
        noEscalation.Escalate = false;      // engine A only fires; the operator acknowledges before any escalation
        await h.CycleAsync(noEscalation, 15);
        h.Engine.AcknowledgeAlert(alert.Id, Server);
        Assert.Equal("Acknowledged", OpenRow(h, alert.Id).Status);
        var postsAfterA = h.WebhookPosts;
        h.Engine.Stop();

        var log = new U3CapturingLogger<AlertEvaluationService>();
        using var b = h.NewEngineOverThisStore(h.ConnectionsFor(Server), log);
        SetValue(b, _ => 15);
        await b.EvaluateAllAsync();
        await b.LastFiringDispatch;
        await b.LastEscalationDispatch;

        Assert.Equal(AlertStatus.Acknowledged, StateOf(b, alert.Id).Status);
        Assert.True(Lines(log, "Alert escalated:") == 0 && h.WebhookPosts == postsAfterA,
            $"A restart lost an acknowledgement and paged (INV-RR1): B 'Alert escalated:' {Lines(log, "Alert escalated:")}, webhook posts {postsAfterA} -> {h.WebhookPosts}.");
    }

    // ── T6: a measured clear after the restart closes the open row ───────────────────────────────────────────

    [Fact]
    public async Task MeasuredClearAfterRestart_resolvesTheOpenRow()
    {
        var alert = U3EngineHarness.Standard("arr_t6");
        using var h = new U3EngineHarness(Defaults(), U3EngineHarness.WebhookOnly(), alerts: new[] { alert });
        await h.CycleAsync(alert, 15);
        var rowA = OpenRow(h, alert.Id);
        h.Engine.Stop();

        var log = new U3CapturingLogger<AlertEvaluationService>();
        using var b = h.NewEngineOverThisStore(h.ConnectionsFor(Server), log);
        SetValue(b, _ => 0);   // measured, not breaching
        await b.EvaluateAllAsync();

        Assert.DoesNotContain(h.History.GetOpenEpisodes(), e => e.AlertId == alert.Id);
        var row = Assert.Single(h.History.GetHistoryByAlert(alert.Id).Value, r => r.Id == rowA.Id);
        Assert.Equal("Resolved", row.Status);
        Assert.Equal(1, Lines(log, "Alert resolved:"));
    }

    // ── T7: never reaped unmeasured; closed by the prune only once it leaves monitoring in this process ─────

    [Fact]
    public async Task UnmeasuredAfterRestart_isNeverReaped()
    {
        var alert = U3EngineHarness.Standard("arr_t7a");
        using var h = new U3EngineHarness(Defaults(), U3EngineHarness.WebhookOnly(), alerts: new[] { alert });
        await h.CycleAsync(alert, 15);
        h.Engine.Stop();

        var log = new U3CapturingLogger<AlertEvaluationService>();
        using var b = h.NewEngineOverThisStore(h.ConnectionsFor(Server), log);
        b.StandardQueryOverrideForTests = (_, _) => throw new InvalidOperationException("lab: the server did not answer");
        await b.EvaluateAllAsync();   // the reload, then an attempt that measured nothing

        var state = StateOf(b, alert.Id);
        Assert.NotNull(state.RehydratedAtUtc);   // HARNESS: reloaded and not measured
        state.LastTriggered = DateTime.UtcNow.AddHours(-1);   // far past 3 x frequency: only a measurement may reap it
        b.ResolveCleared();

        Assert.Contains(b.ActiveAlerts, s => s.AlertId == alert.Id);
        Assert.Contains(h.History.GetOpenEpisodes(), e => e.AlertId == alert.Id);
    }

    [Fact]
    public async Task UnmonitoredAfterRestart_closedByPrune()
    {
        var alert = U3EngineHarness.Standard("arr_t7b_subject");
        var bystander = U3EngineHarness.Standard("arr_t7b_bystander");
        using var h = new U3EngineHarness(Defaults(), U3EngineHarness.WebhookOnly(), alerts: new[] { alert, bystander });
        await h.CycleAsync(alert, 15);
        h.Engine.Stop();

        var log = new U3CapturingLogger<AlertEvaluationService>();
        using var b = h.NewEngineOverThisStore(h.ConnectionsFor(Server), log);
        SetValue(b, a => a.Id == alert.Id ? 15 : 0);
        await b.EvaluateAllAsync();
        Assert.Contains(b.ActiveAlerts, s => s.AlertId == alert.Id);   // HARNESS: reloaded and continued

        Assert.Equal(StoreWriteOutcome.Saved, h.Definitions.SetAlertEnabled(alert.Id, false));
        await b.EvaluateAllAsync();

        Assert.DoesNotContain(b.ActiveAlerts, s => s.AlertId == alert.Id);
        Assert.DoesNotContain(h.History.GetOpenEpisodes(), e => e.AlertId == alert.Id);
    }

    /// <summary>T7b (ruling H3): a row whose key is NOT in the live set at reload is not loaded and stays open
    /// exactly as before this lane; its close belongs to lane client-visible-triage, which can label it.</summary>
    [Fact]
    public async Task OpenRowOutsideTheLiveSet_isNotLoaded_andStaysOpen()
    {
        var alert = U3EngineHarness.Standard("arr_t7b_outside");
        using var h = new U3EngineHarness(Defaults(), U3EngineHarness.WebhookOnly(), alerts: new[] { alert });
        await h.CycleAsync(alert, 15);   // the row is on U3-HARNESS\SQL1
        var rowA = OpenRow(h, alert.Id);
        h.Engine.Stop();

        var log = new U3CapturingLogger<AlertEvaluationService>();
        using var b = h.NewEngineOverThisStore(h.ConnectionsFor(@"ARR-OTHER\SQL2"), log);   // that server is no longer monitored
        SetValue(b, _ => 0);
        await b.EvaluateAllAsync();

        Assert.Equal(1, b.RehydrationPasses);
        Assert.DoesNotContain(b.ActiveAlerts, s => s.AlertId == alert.Id && s.ServerName == Server);
        var row = OpenRow(h, alert.Id);
        Assert.True(row.Id == rowA.Id && row.Status == "Active",
            $"An open row outside the live set was loaded and closed (ruling H3: it must stay open; its close is triage's). Row {row.Id} status {row.Status}.");
    }

    // ── T8: a new outbreak after the restart still sends ─────────────────────────────────────────────────────

    [Fact]
    public async Task NewOutbreakAfterRestart_stillSends()
    {
        var alert = U3EngineHarness.Standard("arr_t8");
        using var h = new U3EngineHarness(Defaults(), U3EngineHarness.WebhookOnly(), alerts: new[] { alert });
        await h.CycleAsync(alert, 15);
        await h.CycleAsync(alert, 0);   // the episode ended before the restart: its row is Resolved
        var resolvedId = Assert.Single(h.History.GetHistoryByAlert(alert.Id).Value).Id;
        Assert.Empty(h.History.GetOpenEpisodes().Where(e => e.AlertId == alert.Id));
        var postsAfterA = h.WebhookPosts;
        h.Engine.Stop();

        var log = new U3CapturingLogger<AlertEvaluationService>();
        using var b = h.NewEngineOverThisStore(h.ConnectionsFor(Server), log);
        SetValue(b, _ => 15);
        await b.EvaluateAllAsync();
        await b.LastFiringDispatch;

        Assert.True(h.WebhookPosts == postsAfterA + 1 && Lines(log, "Alert fired:") == 1,
            $"A new outbreak after a restart was silenced (INV-RR2): webhook posts {postsAfterA} -> {h.WebhookPosts}, B 'Alert fired:' {Lines(log, "Alert fired:")}.");
        Assert.NotEqual(resolvedId, OpenRow(h, alert.Id).Id);
    }

    // ── T9: a withheld quiet cause alert keeps its breakthrough ──────────────────────────────────────────────

    [Fact]
    public async Task QuietCauseWithheldAcrossRestart_breaksThroughAtOnce()
    {
        var cause = U3EngineHarness.Standard("cpu_sql_usage");   // a catalogue cause alert
        using var h = new U3EngineHarness(Defaults(quietCause: true), U3EngineHarness.WebhookOnly(), alerts: new[] { cause });
        await h.CycleAsync(cause, 15);   // Warning: withheld
        Assert.Equal(0, h.WebhookPosts);
        Assert.True(OpenRow(h, cause.Id).NotifyWithheld, "HARNESS: engine A's withheld decision was not stamped");
        h.Engine.Stop();

        var log = new U3CapturingLogger<AlertEvaluationService>();
        using var b = h.NewEngineOverThisStore(h.ConnectionsFor(Server), log);
        SetValue(b, _ => 25);   // Critical: breaks through
        await b.EvaluateAllAsync();
        await b.LastFiringDispatch;

        var sent = log.All().Where(l => l.StartsWith("Alert sent:", StringComparison.Ordinal)).ToList();
        Assert.True(h.WebhookPosts == 1 && sent.Count == 1 && sent[0].Contains(" - breakthrough", StringComparison.Ordinal)
                    && Lines(log, "Alert fired:") == 0,
            $"A withheld quiet cause alert lost its breakthrough across a restart (INV-RR2): webhook posts {h.WebhookPosts}, "
            + $"B sends [{string.Join(" | ", sent)}], B 'Alert fired:' {Lines(log, "Alert fired:")}.");
    }

    // ── T10: reloaded times are UTC ──────────────────────────────────────────────────────────────────────────

    [Fact]
    public async Task RehydratedTimesAreUtc()
    {
        var alert = U3EngineHarness.Standard("arr_t10");
        alert.Escalate = true;
        alert.EscalationAfterMinutes = 0;   // so escalated_at is written and must come back as UTC too (G-L1)
        using var h = new U3EngineHarness(Defaults(), U3EngineHarness.WebhookOnly(), alerts: new[] { alert });
        await h.CycleAsync(alert, 15);
        var written = Assert.Single(h.Engine.ActiveAlerts).FirstTriggered;
        var escalatedWritten = Assert.Single(h.Engine.ActiveAlerts).EscalatedAt;
        Assert.NotNull(escalatedWritten);   // HARNESS: engine A escalated
        h.Engine.Stop();

        var log = new U3CapturingLogger<AlertEvaluationService>();
        using var b = h.NewEngineOverThisStore(h.ConnectionsFor(Server), log);
        b.StandardQueryOverrideForTests = (_, _) => throw new InvalidOperationException("lab: no answer");
        await b.EvaluateAllAsync();

        var state = StateOf(b, alert.Id);
        Assert.True(state.FirstTriggered.Kind == DateTimeKind.Utc && state.FirstTriggered == written,
            $"The reloaded FirstTriggered is {state.FirstTriggered:o} (Kind {state.FirstTriggered.Kind}); engine A wrote {written:o} (Kind {written.Kind}). "
            + "CHECK GetOpenEpisodes' parse (DateTimeStyles.RoundtripKind, never QueryRecords' DateTime.Parse).");
        Assert.Equal(DateTimeKind.Utc, state.LastTriggered.Kind);
        Assert.True(state.EscalatedAt is { Kind: DateTimeKind.Utc } e && e == escalatedWritten!.Value,
            $"The reloaded EscalatedAt is {state.EscalatedAt:o} (Kind {state.EscalatedAt?.Kind}); engine A escalated at {escalatedWritten:o}. "
            + "CHECK GetOpenEpisodes' parse of escalated_at (G-L1).");
    }

    // ── G-M1 / G-M2 (gate of this lane, fix round 1) ─────────────────────────────────────────────────────────

    /// <summary>G-M1: an episode that had NOT escalated before the restart still escalates after it when its
    /// condition is met (ruling M3: a missing escalated_at is never inferred as "already escalated"; a duplicate page
    /// beats a silence). Gate mutation G7 (infer escalated for a NULL escalated_at) turns this red.</summary>
    [Fact]
    public async Task NonEscalatedEpisodeAcrossRestart_stillEscalatesWhenDue()
    {
        var alert = U3EngineHarness.Standard("arr_gm1");
        alert.Escalate = true;
        alert.EscalationAfterMinutes = 0;   // due on B's first firing cycle
        using var h = new U3EngineHarness(Defaults(), U3EngineHarness.WebhookOnly(), alerts: new[] { alert });
        var noEscalation = Clone(alert);
        noEscalation.Escalate = false;      // engine A fires and does not escalate
        await h.CycleAsync(noEscalation, 15);
        Assert.Null(OpenRow(h, alert.Id).EscalatedAtUtc);   // HARNESS: nothing escalated before the restart
        h.Engine.Stop();

        var log = new U3CapturingLogger<AlertEvaluationService>();
        using var b = h.NewEngineOverThisStore(h.ConnectionsFor(Server), log);
        SetValue(b, _ => 15);
        await b.EvaluateAllAsync();
        await b.LastEscalationDispatch;

        Assert.True(Lines(log, "Alert escalated:") == 1 && OpenRow(h, alert.Id).EscalatedAtUtc != null && StateOf(b, alert.Id).IsEscalated,
            $"A reloaded episode that never escalated was silenced after the restart (INV-RR2, M3): B 'Alert escalated:' {Lines(log, "Alert escalated:")}, "
            + $"row escalated_at {OpenRow(h, alert.Id).EscalatedAtUtc:o}. CHECK that RehydrateOpenEpisodes never infers escalation from a NULL escalated_at.");
    }

    /// <summary>G-M2 (ruling M2): the escalation stamp writes escalated_at and withheld=false ONLY, never
    /// last_notified_at. An escalation that is not a notify decision must not move the cooldown the next engine
    /// continues. Gate mutation G6 (the escalation stamp passes a last-notified time) turns this red.</summary>
    [Fact]
    public async Task EscalationStamp_neverWritesLastNotifiedAt()
    {
        var alert = U3EngineHarness.Standard("arr_gm2");
        alert.Escalate = true;
        alert.EscalationAfterMinutes = 0;
        using var h = new U3EngineHarness(Defaults(), U3EngineHarness.WebhookOnly(), alerts: new[] { alert });
        var noEscalation = Clone(alert);
        noEscalation.Escalate = false;
        await h.CycleAsync(noEscalation, 15);   // the notify decision: stamps last_notified_at
        var notified = OpenRow(h, alert.Id).LastNotifiedUtc;
        Assert.NotNull(notified);

        await h.CycleAsync(alert, 15);           // inside the 30-minute cooldown: no notify decision, only the escalation
        Assert.True(Assert.Single(h.Engine.ActiveAlerts).IsEscalated, "HARNESS: engine A did not escalate on the second cycle");
        var row = OpenRow(h, alert.Id);
        Assert.NotNull(row.EscalatedAtUtc);
        Assert.True(row.LastNotifiedUtc == notified,
            $"The escalation stamp moved last_notified_at from {notified:o} to {row.LastNotifiedUtc:o} (ruling M2: escalated_at and withheld only).");
    }

    // ── T11: an unreadable store fails toward sending ────────────────────────────────────────────────────────

    [Fact]
    public async Task UnreadableStore_failsTowardSending()
    {
        var alert = U3EngineHarness.Standard("arr_t11");
        using var h = new U3EngineHarness(Defaults(), U3EngineHarness.WebhookOnly(), alerts: new[] { alert });
        var garbageDir = Path.Combine(h.Dir, "garbage");
        Directory.CreateDirectory(garbageDir);
        File.WriteAllBytes(Path.Combine(garbageDir, "alert-history.db"), Enumerable.Range(0, 8192).Select(i => (byte)(i * 37 + 11)).ToArray());

        var log = new U3CapturingLogger<AlertEvaluationService>();
        using var b = h.NewEngineOverThisStore(h.ConnectionsFor(Server), log,
            history: U3EngineHarness.HistoryOver(U3EngineHarness.HistoryConnectionStringIn(garbageDir)));
        SetValue(b, _ => 15);
        await b.EvaluateAllAsync();
        await b.LastFiringDispatch;
        await b.EvaluateAllAsync();   // the latch: the read is not retried and the Warning is not repeated

        var warnings = log.At(Microsoft.Extensions.Logging.LogLevel.Warning).Where(l => l.StartsWith("Could not reload the open alert episodes", StringComparison.Ordinal)).ToList();
        Assert.Single(warnings);
        Assert.Equal(1, b.RehydrationPasses);
        Assert.True(h.WebhookPosts == 1 && Lines(log, "Alert fired:") == 1,
            $"An unreadable store must fail toward sending (behaviour as before the lane): webhook posts {h.WebhookPosts}, B 'Alert fired:' {Lines(log, "Alert fired:")}.");
    }

    // ── T12: the community switch: no read while off, one reload once on ─────────────────────────────────────

    [Fact]
    public async Task CommunitySwitchOff_readsNothing_thenReloadsOnceWhenOn()
    {
        var alert = U3EngineHarness.Standard("arr_t12");
        using var h = new U3EngineHarness(new AlertGlobalDefaults { CooldownMinutes = 30, CommunityAlertChecks = false },
            U3EngineHarness.WebhookOnly(), alerts: new[] { alert });
        await h.CycleAsync(alert, 15);   // engine A is a full-build engine: it fires and leaves the row open
        h.Engine.Stop();

        var log = new U3CapturingLogger<AlertEvaluationService>();
        using var b = h.NewEngineOverThisStore(h.ConnectionsFor(Server), log);
        b.CommunityBuildForTests = true;
        SetValue(b, _ => 15);
        await b.EvaluateAllAsync();
        Assert.True(b.RehydrationPasses == 0 && b.ActiveAlerts.Count == 0,
            $"A community engine with '{AlertEngineGate.SwitchLabel}' off read the alert history (INV-N1): passes {b.RehydrationPasses}, states {b.ActiveAlerts.Count}. "
            + "CHECK that RehydrateOpenEpisodes runs after AlertEngineGate.MayRun.");

        var on = h.Definitions.GetGlobalDefaults();
        on.CommunityAlertChecks = true;
        Assert.Equal(StoreWriteOutcome.Saved, h.Definitions.UpdateGlobalDefaults(on));
        await b.EvaluateAllAsync();
        await b.LastFiringDispatch;
        await b.EvaluateAllAsync();

        Assert.Equal(1, b.RehydrationPasses);
        Assert.Contains(b.ActiveAlerts, s => s.AlertId == alert.Id);
        Assert.True(h.WebhookPosts == 1 && Lines(log, "Alert fired:") == 0,
            $"After the switch went on, the open episode must be continued, not re-sent: webhook posts {h.WebhookPosts}, B 'Alert fired:' {Lines(log, "Alert fired:")}.");
    }
}
