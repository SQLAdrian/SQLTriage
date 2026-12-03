/* In the name of God, the Merciful, the Compassionate */

using System.Collections.Concurrent;
using System.Reflection;
using SQLTriage.Data.Models;
using SQLTriage.Data.Services;

namespace SQLTriage.Tests;

/// <summary>
/// Lane alert-cadence-tiers (2026-10-15): I3 (one notification when an episode opens, then a reminder every 6 h while it
/// stays open, nothing in between), I4 (exactly one resolved note to the opening's routing when an episode that notified
/// a channel closes, whichever path closed it; none for a withheld or event episode), I5 (the Kind label, applied once
/// before the channels), A2 (the one-tick tolerance), A7 (acknowledge stops reminders), A8 (PagerDuty and ServiceNow take
/// openings only; since lane bundle-alert-channels-and-sealed-secrets A4 every channel takes every kind and they keep one
/// incident per episode) and A9 (a severity rise is sent at once). Time is compressed with
/// <see cref="AlertEvaluationService.NotifyClockForTests"/>; every send is a real HTTP request caught by the harness.
/// </summary>
public sealed class AlertReminderCadenceTests
{
    private const string Server = U3EngineHarness.Server;

    private DateTime _t0;
    private DateTime _now;

    /// <summary>A harness whose notify clock is <see cref="_now"/>, starting at the real instant. The global defaults are
    /// the MODEL default (the 6 h reminder, AlertCadence.ReminderMinutes) unless a test passes its own.</summary>
    private U3EngineHarness Harness(AlertDefinition alert, AlertGlobalDefaults? defaults = null, NotificationChannelConfig? channels = null)
    {
        var h = new U3EngineHarness(defaults ?? new AlertGlobalDefaults(), channels ?? U3EngineHarness.WebhookOnly(), alerts: new[] { alert });
        _t0 = _now = DateTime.UtcNow;
        h.Engine.NotifyClockForTests = () => _now;
        return h;
    }

    private static AlertDefinition Alert(string id, int frequencySeconds = 3600)
    {
        var a = U3EngineHarness.Standard(id);
        a.FrequencySeconds = frequencySeconds;
        return a;
    }

    private static List<string> WebhookBodies(U3EngineHarness h)
        => h.Handler.Requests.Where(r => r.Url.Contains("u3-webhook", StringComparison.Ordinal)).Select(r => r.Body).ToList();

    /// <summary>One measured CLEAR on the standard path; waits for the resolved note it started, if any.</summary>
    private static async Task ClearAsync(U3EngineHarness h, AlertDefinition alert)
    {
        await h.Engine.ObserveAndApplyAsync(alert, Server, 0, DateTime.UtcNow);
        await h.Engine.LastResolvedDispatch;
    }

    private static bool IsReminder(string body, AlertDefinition a) => body.Contains(AlertCadence.ReminderSubjectPrefix + a.Name, StringComparison.Ordinal);
    private static bool IsResolved(string body, AlertDefinition a) => body.Contains(AlertCadence.ResolvedSubjectPrefix + a.Name, StringComparison.Ordinal);
    private static bool IsOpened(string body, AlertDefinition a) => !IsReminder(body, a) && !IsResolved(body, a) && body.Contains(a.Name, StringComparison.Ordinal);

    // ── I3 / I4 / I5: the whole cadence of one episode, standard path ─────────────────────────────────────────

    [Fact]
    public async Task StandardPath_opensOnce_remindsAt6hAnd12h_thenOneResolvedNote()
    {
        var a = Alert("arc_standard");
        using var h = Harness(a);

        await h.CycleAsync(a, 15);
        Assert.Equal(1, h.WebhookPosts);
        Assert.True(IsOpened(WebhookBodies(h)[0], a), "the opening carries no label: " + WebhookBodies(h)[0]);

        _now = _t0 + TimeSpan.FromHours(6) - TimeSpan.FromMinutes(1);   // +5 h 59 m
        await h.CycleAsync(a, 15);
        Assert.True(h.WebhookPosts == 1, $"I3: nothing between the opening and the 6 h reminder; posts {h.WebhookPosts}");

        _now = _t0 + TimeSpan.FromHours(6);
        await h.CycleAsync(a, 15);
        Assert.Equal(2, h.WebhookPosts);
        var reminder = WebhookBodies(h)[1];
        Assert.True(IsReminder(reminder, a), "the 6 h send is a reminder: " + reminder);
        Assert.Contains("Still open since ", reminder);
        Assert.Contains("(6 h). Next reminder in 6 h unless it clears. ", reminder);

        _now = _t0 + TimeSpan.FromHours(12);
        await h.CycleAsync(a, 15);
        Assert.Equal(3, h.WebhookPosts);
        Assert.True(IsReminder(WebhookBodies(h)[2], a));

        _now = _t0 + TimeSpan.FromHours(12) + TimeSpan.FromMinutes(1);
        await ClearAsync(h, a);
        Assert.Equal(4, h.WebhookPosts);
        var resolved = WebhookBodies(h)[3];
        Assert.True(IsResolved(resolved, a), "I4: one resolved note: " + resolved);
        Assert.Contains("Cleared after 12 h 1 min. ", resolved);

        // A second resolve path on the same, already-closed episode sends nothing (A5: one TryRemove winner).
        h.Engine.ResolveCleared();
        await ClearAsync(h, a);
        Assert.Equal(4, h.WebhookPosts);

        // Toasts: the opening and the two reminders; no toast for a resolved note.
        Assert.Equal(3, h.AlertToasts(a.Name));
    }

    // ── A2: one base tick of tolerance ──────────────────────────────────────────────────────────────────────

    /// <summary>The opening cycle notified 5 s after its due stamp and the 6 h cycle 1 s after its own, so the reminder
    /// cycle measures 6 h minus 4 s. Without the tick of tolerance the reminder slips a whole period (to 7 h or 12 h).</summary>
    [Theory]
    [InlineData(3600)]
    [InlineData(21600)]
    public async Task Reminder_isDueOneTickEarly_soCycleLatencyCannotSlipItAPeriod(int frequencySeconds)
    {
        var a = Alert("arc_tolerance_" + frequencySeconds, frequencySeconds);
        using var h = Harness(a);
        _now = _t0 + TimeSpan.FromSeconds(5);
        await h.CycleAsync(a, 15);
        Assert.Equal(1, h.WebhookPosts);

        _now = _t0 + TimeSpan.FromHours(6) + TimeSpan.FromSeconds(1);
        await h.CycleAsync(a, 15);
        Assert.True(h.WebhookPosts == 2 && IsReminder(WebhookBodies(h)[1], a),
            $"A2: the reminder is due at the 6 h evaluation (elapsed 6 h - 4 s); posts {h.WebhookPosts}");
    }

    // ── A7: acknowledge ─────────────────────────────────────────────────────────────────────────────────────

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AnAcknowledgedEpisode_remindsOnlyWhenTheFlagSaysSo_andStillSendsItsResolvedNote(bool acknowledgeStops)
    {
        Assert.True(AlertCadence.AcknowledgeStopsReminders, "A7 default: acknowledge stops reminders");
        var a = Alert("arc_ack_" + acknowledgeStops);
        using var h = Harness(a);
        h.Engine.AcknowledgeStopsReminders = acknowledgeStops;
        await h.CycleAsync(a, 15);
        h.Engine.AcknowledgeAlert(a.Id, Server);
        Assert.Equal(AlertStatus.Acknowledged, Assert.Single(h.Engine.ActiveAlerts, s => s.AlertId == a.Id).Status);

        _now = _t0 + TimeSpan.FromHours(6);
        await h.CycleAsync(a, 15);
        Assert.Equal(acknowledgeStops ? 1 : 2, h.WebhookPosts);

        _now = _t0 + TimeSpan.FromHours(7);
        await ClearAsync(h, a);
        Assert.Equal(acknowledgeStops ? 2 : 3, h.WebhookPosts);
        Assert.True(IsResolved(WebhookBodies(h).Last(), a));
    }

    // ── I4: who gets no resolved note ───────────────────────────────────────────────────────────────────────

    [Fact]
    public async Task AWithheldEpisodeThatNeverNotifiedAChannel_sendsNoResolvedNote()
    {
        var cause = U3EngineHarness.Standard("cpu_sql_usage");   // a catalogue cause alert, withheld while quiet cause alerts is on
        using var h = Harness(cause, new AlertGlobalDefaults { QuietCauseAlerts = true });
        await h.CycleAsync(cause, 15);                          // Warning: withheld
        Assert.Equal(0, h.WebhookPosts);
        Assert.Equal(1, h.AlertToasts(cause.Name));
        await ClearAsync(h, cause);
        Assert.Equal(0, h.WebhookPosts);
    }

    [Fact]
    public async Task AnEventAlert_sendsNoResolvedNote()
    {
        Assert.Contains("data_file_autogrow", AlertCadence.EventAlertIds);
        var ev = U3EngineHarness.Standard("data_file_autogrow");
        using var h = Harness(ev);
        await h.CycleAsync(ev, 15);
        Assert.Equal(1, h.WebhookPosts);
        await ClearAsync(h, ev);
        Assert.Equal(1, h.WebhookPosts);
    }

    // ── A9: a severity rise ─────────────────────────────────────────────────────────────────────────────────

    [Fact]
    public async Task ASeverityRise_isSentAtOnceAsAnOpening_andRestartsTheReminderClock()
    {
        var a = Alert("arc_rise");
        using var h = Harness(a);
        await h.CycleAsync(a, 15);                              // Warning
        _now = _t0 + TimeSpan.FromHours(1);
        await h.CycleAsync(a, 25);                              // Critical
        Assert.Equal(2, h.WebhookPosts);
        Assert.True(IsOpened(WebhookBodies(h)[1], a) && WebhookBodies(h)[1].Contains("critical", StringComparison.OrdinalIgnoreCase),
            "A9: the rise is an opening with the new severity: " + WebhookBodies(h)[1]);

        _now = _t0 + TimeSpan.FromHours(6) + TimeSpan.FromMinutes(1);   // 6 h after the opening, 5 h 1 m after the rise
        await h.CycleAsync(a, 25);
        Assert.Equal(2, h.WebhookPosts);
        _now = _t0 + TimeSpan.FromHours(7);                     // 6 h after the rise
        await h.CycleAsync(a, 25);
        Assert.True(h.WebhookPosts == 3 && IsReminder(WebhookBodies(h)[2], a));
    }

    // ── I3 across a restart: the reminder clock survives through alert_history.last_notified_at ───────────

    [Fact]
    public async Task ARestartAt3h_remindsAt6h_notAtTheRestart()
    {
        var a = Alert("arc_restart");
        using var h = Harness(a);
        await h.CycleAsync(a, 15);
        Assert.Equal(1, h.WebhookPosts);
        h.Engine.Stop();
        var restart = DateTime.UtcNow;
        h.History.StampDelivery(a.Id, Server, restart.AddHours(-3), null, null);   // the opening was sent 3 h before the restart

        var log = new U3CapturingLogger<AlertEvaluationService>();
        using var b = h.NewEngineOverThisStore(h.ConnectionsFor(Server), log);
        var clock = restart;
        b.NotifyClockForTests = () => clock;
        b.StandardQueryOverrideForTests = (_, _) => Task.FromResult<object?>(15.0);
        await b.EvaluateAllAsync();
        await b.LastFiringDispatch;
        Assert.Equal(1, b.RehydrationPasses);
        Assert.True(h.WebhookPosts == 1, $"nothing at the restart; posts {h.WebhookPosts}");

        clock = restart + TimeSpan.FromHours(3) - TimeSpan.FromMinutes(1);   // 5 h 59 m after the opening
        b.RecordEvaluationAttempt(a.Id, DateTime.UtcNow.AddSeconds(-3601));
        await b.EvaluateAllAsync();
        await b.LastFiringDispatch;
        Assert.Equal(1, h.WebhookPosts);

        clock = restart + TimeSpan.FromHours(3);                // 6 h after the opening
        b.RecordEvaluationAttempt(a.Id, DateTime.UtcNow.AddSeconds(-3601));
        await b.EvaluateAllAsync();
        await b.LastFiringDispatch;
        Assert.True(h.WebhookPosts == 2 && IsReminder(WebhookBodies(h)[1], a), $"the reminder at 6 h; posts {h.WebhookPosts}");
    }

    // ── R5 / A5: one test per resolve path ──────────────────────────────────────────────────────────────────

    [Fact]
    public async Task SpecialPath_measuredClear_sendsOneResolvedNote()
    {
        var a = U3EngineHarness.Special("arc_special");
        using var h = Harness(a);
        h.Engine.SubjectResolverOverrideForTests = (_, _) => Task.FromResult<AlertSubject?>(null);
        var reading = 1.0;
        h.Engine.SpecialValueOverrideForTests = (_, _) => Task.FromResult(reading);
        await h.SpecialCycleAsync(a);
        Assert.Equal(1, h.WebhookPosts);

        _now = _t0 + TimeSpan.FromMinutes(10);
        reading = 0;
        await h.SpecialCycleAsync(a);
        await h.Engine.LastResolvedDispatch;
        Assert.Equal(2, h.WebhookPosts);
        Assert.True(IsResolved(WebhookBodies(h)[1], a), WebhookBodies(h)[1]);
        Assert.Contains("Cleared after 10 min. ", WebhookBodies(h)[1]);
    }

    [Fact]
    public async Task StaleSweep_sendsOneResolvedNote_andAMeasuredClearAfterItSendsNone()
    {
        var a = Alert("arc_sweep", 60);
        using var h = Harness(a);
        await h.CycleAsync(a, 15);
        MakeStale(h, a);
        h.Engine.ResolveCleared();
        await h.Engine.LastResolvedDispatch;
        Assert.Equal(2, h.WebhookPosts);
        Assert.True(IsResolved(WebhookBodies(h)[1], a));

        await ClearAsync(h, a);                                 // the other path, after: it wins no TryRemove
        Assert.Equal(2, h.WebhookPosts);
    }

    [Fact]
    public async Task Prune_closesWithoutAResolvedNote()
    {
        var a = Alert("arc_prune");
        using var h = Harness(a);
        await h.CycleAsync(a, 15);
        typeof(AlertEvaluationService).GetMethod("PruneUnmonitoredAlertKeys", BindingFlags.Instance | BindingFlags.NonPublic)!
            .Invoke(h.Engine, new object[] { new List<AlertDefinition>(), new List<ServerConnection>() });
        await h.Engine.LastResolvedDispatch;
        Assert.Empty(h.Engine.ActiveAlerts);
        Assert.Equal(1, h.WebhookPosts);
    }

    /// <summary>The episode last fired 10 minutes ago and its server answered a moment ago: ResolveCleared's stale case.</summary>
    private static void MakeStale(U3EngineHarness h, AlertDefinition a)
    {
        var state = Assert.Single(h.Engine.ActiveAlerts, s => s.AlertId == a.Id);
        state.LastTriggered = DateTime.UtcNow.AddMinutes(-10);
        var f = typeof(AlertEvaluationService).GetField("_lastServerEvaluation", BindingFlags.Instance | BindingFlags.NonPublic)!;
        ((ConcurrentDictionary<string, DateTime>)f.GetValue(h.Engine)!)[AlertEvaluationService.StateKey(a.Id, Server)] = DateTime.UtcNow;
    }

    // ── A8: the label, applied once, at the dispatch boundary ───────────────────────────────────────────────

    /// <summary>Rewritten by lane bundle-alert-channels-and-sealed-secrets (A4, rulings R-H4/R-H6): its meaning flipped.
    /// PagerDuty and ServiceNow used to take openings only; every channel now takes every kind and the incident channels
    /// hold ONE incident per episode. PagerDuty gets each kind under the opening's own dedup key, triggering an opening and
    /// a reminder and resolving on the resolved note. ServiceNow first looks for the episode's open incident; this
    /// harness's handler answers that lookup with no row, so the opening creates the incident (with the episode's
    /// correlation ID) and the reminder and the resolved note send nothing more and never create a second one. The full
    /// incident lifecycle is IncidentChannelLifecycleTests'. The note is the engine's own (BuildEpisodeNotification).</summary>
    [Theory]
    [InlineData(AlertNotificationKind.Opened)]
    [InlineData(AlertNotificationKind.Reminder)]
    [InlineData(AlertNotificationKind.Resolved)]
    public async Task EachKind_reachesTheChannelsLabelled_andPagerDutyAndServiceNowKeepOneIncidentPerEpisode(AlertNotificationKind kind)
    {
        var channels = U3EngineHarness.WebhookOnly();
        channels.PagerDuty = new PagerDutyChannelConfig { Enabled = true, RoutingKey = "u3-routing-key", MinimumSeverity = "info" };
        channels.ServiceNow = new ServiceNowChannelConfig
        {
            Enabled = true, InstanceUrl = "https://u3-servicenow.example.invalid", Username = "u3", Password = "not-a-real-secret",
            MinimumSeverity = "info",
        };
        var a = Alert("arc_kinds");
        using var h = Harness(a, channels: channels);
        var state = new AlertState
        {
            AlertId = a.Id, AlertName = a.Name, ServerName = Server, Severity = "Warning", Message = "the alert's own message",
            FirstTriggered = _t0, LastTriggered = _t0, BasisKind = "FixedThreshold", ThresholdValue = 10, LastValue = 15,
        };
        var n = AlertEvaluationService.BuildEpisodeNotification(a, state, null, kind, _t0 + TimeSpan.FromHours(6),
            kind == AlertNotificationKind.Reminder ? TimeSpan.FromMinutes(AlertCadence.ReminderMinutes) : null);
        await h.Channels.DispatchAsync(n);

        var requests = h.Handler.Requests;
        int To(string fragment) => requests.Count(r => r.Url.Contains(fragment, StringComparison.Ordinal));
        Assert.Equal(1, To("u3-webhook"));

        var pd = Assert.Single(requests, r => r.Url.Contains("events.pagerduty.com", StringComparison.Ordinal));
        using (var doc = System.Text.Json.JsonDocument.Parse(pd.Body))
        {
            Assert.Equal(kind == AlertNotificationKind.Resolved ? "resolve" : "trigger", doc.RootElement.GetProperty("event_action").GetString());
            Assert.Equal($"sqlhealth-{a.Name}-{Server}", doc.RootElement.GetProperty("dedup_key").GetString());
        }

        Assert.Equal(1, To("u3-servicenow.example.invalid/api/now/table/incident?sysparm_query="));   // the lookup, every kind
        var creates = requests.Where(r => r.Url == "https://u3-servicenow.example.invalid/api/now/table/incident").ToList();
        Assert.Equal(kind == AlertNotificationKind.Opened ? 1 : 0, creates.Count);
        Assert.Equal(0, To("u3-servicenow.example.invalid/api/now/table/incident/"));                  // no row found: nothing to update
        if (kind == AlertNotificationKind.Opened)
            Assert.Contains("\"correlation_id\":\"sqltriage-" + a.Name, creates[0].Body);

        var body = requests.Single(r => r.Url.Contains("u3-webhook", StringComparison.Ordinal)).Body;
        switch (kind)
        {
            case AlertNotificationKind.Opened:
                Assert.Contains("\"" + a.Name + "\"", body);
                Assert.Contains("\"the alert's own message\"", body.Replace("\\u0027", "'"));
                break;
            case AlertNotificationKind.Reminder:
                Assert.Contains("[REMINDER] " + a.Name, body);
                Assert.Contains("(6 h). Next reminder in 6 h unless it clears. the alert", body.Replace("\\u0027", "'"));
                break;
            default:
                Assert.Contains("[RESOLVED] " + a.Name, body);
                Assert.Contains("Cleared after 6 h. the alert", body.Replace("\\u0027", "'"));
                break;
        }
        Assert.Equal(kind, n.Kind);
        Assert.Equal(a.Name, n.AlertName);              // the caller's notification is never rewritten in place
    }

    [Fact]
    public void FormatDuration_saysItTheWayAPersonWould()
    {
        Assert.Equal("6 h", AlertCadence.FormatDuration(TimeSpan.FromHours(6)));
        Assert.Equal("45 min", AlertCadence.FormatDuration(TimeSpan.FromMinutes(45)));
        Assert.Equal("12 h 1 min", AlertCadence.FormatDuration(TimeSpan.FromMinutes(721)));
        Assert.Equal("1 d 3 h", AlertCadence.FormatDuration(TimeSpan.FromHours(27)));
        Assert.Equal("under 1 min", AlertCadence.FormatDuration(TimeSpan.FromSeconds(10)));
    }
}
