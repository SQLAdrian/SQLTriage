/* In the name of God, the Merciful, the Compassionate */

using System.Text.Json;
using SQLTriage.Data;
using SQLTriage.Data.Models;
using SQLTriage.Data.Services;

namespace SQLTriage.Tests;

/// <summary>
/// T2-T5 and T4b (lane service-first-U3; INV-Q1, Q2, Q2a, Q3), through the real engine: the standard path driven by
/// <c>ObserveAndApplyAsync</c>, one channel (Webhook) switched on, so one dispatch is one captured request.
/// cpu_sql_usage is a catalogue cause, instance_unreachable a symptom.
/// </summary>
public sealed class QuietCauseDispatchTests
{
    // lane alert-cadence-tiers (2026-10-15): 5 was the SHIPPED global cooldown, and the settings migrator now moves a file holding it to 360 (I7); 
    // these tests want a short cooldown, so they pin 6, an operator value the migrator keeps.
    private static AlertGlobalDefaults Quiet(bool? on = true) => new() { QuietCauseAlerts = on, CooldownMinutes = 6 };

    [Fact]
    public async Task QuietOn_aCauseWarningReachesNoChannel_butHasAStateAHistoryRowAndAToast()
    {
        using var h = new U3EngineHarness(Quiet(), U3EngineHarness.WebhookOnly());
        var cause = U3EngineHarness.Standard("cpu_sql_usage");

        await h.CycleAsync(cause, 15);

        var state = Assert.Single(h.Engine.ActiveAlerts);
        Assert.True(state.NotifyWithheld);
        Assert.Equal(0, h.WebhookPosts);
        Assert.Equal(1, h.AlertToasts(cause.Name));
        Assert.Contains(h.History.GetActiveAlerts().Value, r => r.AlertId == cause.Id);
        Assert.Single(h.LinesStarting("Alert not sent:"));
    }

    [Fact]
    public async Task QuietOn_aCauseCrossingItsOwnFixedCritical_reachesTheChannels()
    {
        using var h = new U3EngineHarness(Quiet(), U3EngineHarness.WebhookOnly());
        await h.CycleAsync(U3EngineHarness.Standard("cpu_sql_usage"), 25);
        Assert.Equal(1, h.WebhookPosts);
        Assert.False(Assert.Single(h.Engine.ActiveAlerts).NotifyWithheld);
    }

    [Fact]
    public async Task QuietOn_aSymptomWarning_isSentAsBefore()
    {
        using var h = new U3EngineHarness(Quiet(), U3EngineHarness.WebhookOnly());
        await h.CycleAsync(U3EngineHarness.Standard("instance_unreachable"), 15);
        Assert.Equal(1, h.WebhookPosts);
    }

    [Fact]
    public async Task QuietOn_anOptedInCause_isSent()
    {
        using var h = new U3EngineHarness(Quiet(), U3EngineHarness.WebhookOnly());
        var cause = U3EngineHarness.Standard("cpu_sql_usage");
        cause.NotifyEvenIfCause = true;
        await h.CycleAsync(cause, 15);
        Assert.Equal(1, h.WebhookPosts);
    }

    [Fact]
    public async Task QuietUndecided_aCauseWarning_isSentAsBefore()
    {
        using var h = new U3EngineHarness(Quiet(on: null), U3EngineHarness.WebhookOnly());
        await h.CycleAsync(U3EngineHarness.Standard("cpu_sql_usage"), 15);
        Assert.Equal(1, h.WebhookPosts);
    }

    /// <summary>T3 (INV-Q2): a withheld cause alert that crosses its numeric Critical is sent on that same cycle,
    /// inside the cooldown, never after it.</summary>
    [Fact]
    public async Task QuietThenCriticalBreaksThroughAtOnce()
    {
        using var h = new U3EngineHarness(Quiet(), U3EngineHarness.WebhookOnly());
        var cause = U3EngineHarness.Standard("cpu_sql_usage");

        await h.CycleAsync(cause, 15);             // cycle 1: Warning, withheld
        Assert.Equal(0, h.WebhookPosts);
        await h.CycleAsync(cause, 25);             // cycle 2, well inside the 5-minute cooldown: Critical
        Assert.Equal(1, h.WebhookPosts);
        var sent = Assert.Single(h.LinesStarting("Alert sent:"));
        Assert.Contains("tier: Critical", sent);
        Assert.Contains("basis: FixedThreshold", sent);
        Assert.Contains("breakthrough", sent);
    }

    /// <summary>T4: a withheld alert toasts at the cooldown, not every cycle.</summary>
    [Fact]
    public async Task AWithheldAlertToastsAtTheCooldownNotEveryCycle()
    {
        using var h = new U3EngineHarness(Quiet(), U3EngineHarness.WebhookOnly());
        var cause = U3EngineHarness.Standard("cpu_sql_usage");
        for (var i = 0; i < 3; i++) await h.CycleAsync(cause, 15);
        Assert.Equal(1, h.AlertToasts(cause.Name));
        Assert.Equal(0, h.WebhookPosts);
    }

    /// <summary>T4b (INV-Q2a, r6 A-01): an alert as SHIPPED carries nextAlertDelayMinutes 0, which means "not set".
    /// Three firing cycles inside the global cooldown give one dispatch and one toast; before U3, 0 made the cooldown
    /// zero and the alert re-sent on every evaluation.</summary>
    [Fact]
    public async Task AShippedAlertsZeroNextAlertDelay_fallsToTheCooldown_notToZero()
    {
        var shipped = JsonSerializer.Deserialize<AlertDefinitionsFile>(
            AlertDefinitionMigrator.ReadShippedDefaults()!, AlertDefinitionService.JsonOptions)!;
        var alert = shipped.Alerts.Single(a => a.Id == "instance_unreachable");
        Assert.Equal(0, alert.NextAlertDelayMinutes);          // the premise, measured here rather than assumed
        Assert.Null(alert.CooldownMinutes);

        // Drive it as a standard alert (its shipped mode is a special check; the cooldown decision is shared).
        alert.QueryMode = null;
        alert.Query = "SELECT 1 AS value";
        alert.Thresholds = new AlertThresholds { Warning = 10, Critical = 20 };
        alert.Operator = "greater_than";
        alert.HoldSeconds = 0;

        using var h = new U3EngineHarness(Quiet(), U3EngineHarness.WebhookOnly());
        for (var i = 0; i < 3; i++) await h.CycleAsync(alert, 15);

        Assert.Equal(1, h.WebhookPosts);
        Assert.Equal(1, h.AlertToasts(alert.Name));
    }

    /// <summary>T4b twin: the Alerts edit form used to save the shipped 0 into cooldownMinutes as well; 0 there is
    /// "not set" too, so the global cooldown still holds.</summary>
    [Fact]
    public async Task AZeroPerAlertCooldown_fallsToTheGlobalCooldown()
    {
        var alert = U3EngineHarness.Standard("instance_unreachable");
        alert.NextAlertDelayMinutes = 0;
        alert.CooldownMinutes = 0;
        using var h = new U3EngineHarness(Quiet(), U3EngineHarness.WebhookOnly());
        for (var i = 0; i < 3; i++) await h.CycleAsync(alert, 15);
        Assert.Equal(1, h.WebhookPosts);
    }

    /// <summary>T5 (INV-Q3): one "Alert not sent:" line per withheld run, even across cooldowns.</summary>
    [Fact]
    public async Task OneNotSentLinePerWithheldRun()
    {
        using var h = new U3EngineHarness(Quiet(), U3EngineHarness.WebhookOnly());
        var cause = U3EngineHarness.Standard("cpu_sql_usage");
        await h.CycleAsync(cause, 15);
        h.ExpireCooldown(cause.Id);
        await h.CycleAsync(cause, 15);
        h.ExpireCooldown(cause.Id);
        await h.CycleAsync(cause, 15);
        Assert.Single(h.LinesStarting("Alert not sent:"));
        Assert.Equal(3, h.AlertToasts(cause.Name));   // it acted at each elapsed cooldown: the toast cadence is the cooldown
    }
}
