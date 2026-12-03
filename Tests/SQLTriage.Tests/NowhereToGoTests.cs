/* In the name of God, the Merciful, the Compassionate */

using SQLTriage.Data.Models;
using LogLevel = Microsoft.Extensions.Logging.LogLevel;

namespace SQLTriage.Tests;

/// <summary>
/// T11 (lane service-first-U3, INV-E2). A notification that should go somewhere, with no channel switched on, is said
/// out loud: one Warning, at most once an hour per process, carrying the count since the last notice. Clock seam
/// <c>NowhereClockForTests</c>.
/// <para><b>Widened 2026-10-10 (lane alert-nowhere-to-go-silent, U3 gate probe P2).</b> THE INVARIANT: every due notification
/// that reaches ZERO channels says so, whatever the cause, except when every switched-on channel's own minimum severity
/// excluded it. The SMTP-only cases below were silent until then: a switched-on channel ended the check.</para>
/// </summary>
public sealed class NowhereToGoTests
{
    private static List<string> Nowhere(U3EngineHarness h)
        => h.Log.At(LogLevel.Warning).Where(l => l.StartsWith("Alert notifications have nowhere to go", StringComparison.Ordinal)).ToList();

    [Fact]
    public async Task NoChannel_saysSoOnceAnHour_withTheCount()
    {
        using var h = new U3EngineHarness(new AlertGlobalDefaults(), U3EngineHarness.NoChannels());
        var now = new DateTime(2026, 9, 29, 6, 0, 0, DateTimeKind.Utc);
        h.Engine.NowhereClockForTests = () => now;
        var alert = U3EngineHarness.Standard("instance_unreachable");

        await h.CycleAsync(alert, 15, server: "U3-NOWHERE-1");     // a new episode: due
        var first = Assert.Single(Nowhere(h));
        Assert.Contains("1 alert notification(s)", first);

        now = now.AddMinutes(20);
        await h.CycleAsync(alert, 15, server: "U3-NOWHERE-2");     // due again inside the hour: counted, not said
        Assert.Single(Nowhere(h));

        now = now.AddMinutes(45);
        await h.CycleAsync(alert, 15, server: "U3-NOWHERE-3");     // an hour after the notice: said, with the count
        var lines = Nowhere(h);
        Assert.Equal(2, lines.Count);
        Assert.Contains("2 alert notification(s)", lines[1]);
    }

    [Fact]
    public async Task OneEnabledChannel_saysNothing()
    {
        using var h = new U3EngineHarness(new AlertGlobalDefaults(), U3EngineHarness.WebhookOnly());
        await h.CycleAsync(U3EngineHarness.Standard("instance_unreachable"), 15);
        Assert.Equal(1, h.WebhookPosts);
        Assert.Empty(Nowhere(h));
    }

    /// <summary>Email (SMTP) alone switched on, at info: the U3 gate probe P2 shape.</summary>
    private static NotificationChannelConfig SmtpOnly()
    {
        var c = U3EngineHarness.WebhookAndSmtp();
        c.Webhook.Enabled = false;
        return c;
    }

    [Fact]
    public async Task SmtpOnly_untickedAlert_undecidedRoute_sendsNothing_andSaysSo()
    {
        using var h = new U3EngineHarness(new AlertGlobalDefaults(), SmtpOnly());
        Assert.Null(h.Definitions.GetGlobalDefaults().EmailNotifyingAlerts);
        var alert = U3EngineHarness.Standard("instance_unreachable");
        Assert.False(alert.SendEmail);

        await h.CycleAsync(alert, 15);

        Assert.Empty(await h.Engine.LastFiringDispatch);   // it was due and went nowhere
        Assert.Empty(h.Handler.Urls);
        var line = Assert.Single(Nowhere(h));
        Assert.Contains("1 alert notification(s)", line);
        Assert.Contains("Email (SMTP) is the only channel switched on", line);
    }

    [Fact]
    public async Task SmtpOnly_untickedAlert_routeOff_sendsNothing_andSaysSo()
    {
        using var h = new U3EngineHarness(new AlertGlobalDefaults { EmailNotifyingAlerts = false }, SmtpOnly());
        await h.CycleAsync(U3EngineHarness.Standard("instance_unreachable"), 15);

        Assert.Empty(await h.Engine.LastFiringDispatch);
        Assert.Contains("Email (SMTP) is the only channel switched on", Assert.Single(Nowhere(h)));
    }

    [Fact]
    public async Task SmtpOnly_emailRouteOn_sendsTheEmail_andSaysNothing()
    {
        using var h = new U3EngineHarness(new AlertGlobalDefaults { EmailNotifyingAlerts = true }, SmtpOnly());
        await h.CycleAsync(U3EngineHarness.Standard("instance_unreachable"), 15);

        Assert.NotEmpty(await h.Engine.LastFiringDispatch);
        Assert.NotEmpty(h.Handler.Urls);
        Assert.Empty(Nowhere(h));
    }

    [Fact]
    public async Task SmtpOnly_escalationWithTheRouteNotOn_saysSo_whileTheTickedFiringEmailWent()
    {
        using var h = new U3EngineHarness(new AlertGlobalDefaults(), SmtpOnly());
        var alert = U3EngineHarness.Standard("instance_unreachable");
        alert.SendEmail = true;
        alert.Escalate = true;
        alert.EscalationThresholdEvents = 1;
        alert.EscalationWindowMinutes = 60;

        await h.CycleAsync(alert, 15);

        Assert.NotEmpty(await h.Engine.LastFiringDispatch);       // the ticked firing email went
        Assert.Empty(await h.Engine.LastEscalationDispatch);      // the escalation went nowhere ...
        var line = Assert.Single(Nowhere(h));                     // ... and says so,
        Assert.Contains("Email (SMTP) is the only channel switched on", line);
        Assert.Contains("an escalation or engine notice only when the global email route is on", line);
        Assert.DoesNotContain("is unticked", line);                // without blaming a tick that IS set (gate finding 1)
    }

    [Fact]   // gate finding 2: pins the severity the predicate is given - passing none would read every floor as unmet
    public async Task SmtpOnlyAtWarning_untickedWarningAlert_saysSo()
    {
        var c = SmtpOnly();
        c.Smtp.MinimumSeverity = "warning";
        using var h = new U3EngineHarness(new AlertGlobalDefaults(), c);

        await h.CycleAsync(U3EngineHarness.Standard("instance_unreachable"), 15);   // Warning, exactly at the floor

        Assert.Empty(await h.Engine.LastFiringDispatch);
        Assert.Contains("Email (SMTP) is the only channel switched on", Assert.Single(Nowhere(h)));
    }

    [Fact]
    public async Task EveryChannelAboveTheSeverity_sendsNothing_andSaysNothing_theOperatorsChoice()
    {
        var c = U3EngineHarness.WebhookOnly();
        c.Webhook.MinimumSeverity = "critical";
        using var h = new U3EngineHarness(new AlertGlobalDefaults(), c);

        await h.CycleAsync(U3EngineHarness.Standard("instance_unreachable"), 15);   // Warning, below the floor

        Assert.Empty(await h.Engine.LastFiringDispatch);
        Assert.Equal(0, h.WebhookPosts);
        Assert.Empty(Nowhere(h));
    }
}
