/* In the name of God, the Merciful, the Compassionate */

using SQLTriage.Data.Models;
using SQLTriage.Data.Services;

namespace SQLTriage.Tests;

/// <summary>
/// T7 (lane service-first-U3, INV-E1). Email admission is decided in one place: AlertRouting.FiringEmailWanted for a
/// firing notification and AlertRouting.EscalationEmailWanted for an escalation. Through the real engine with Webhook
/// and SMTP (OAuth2, so the send is HTTP on the capturing handler) switched on; the alert's own Send email tick clear.
/// </summary>
public sealed class EmailRouteTests
{
    private static AlertDefinition Unticked(string id)
    {
        var a = U3EngineHarness.Standard(id);
        a.SendEmail = false;
        return a;
    }

    [Fact]
    public async Task RouteOn_anUntickedFiringAlert_reachesSmtp()
    {
        using var h = new U3EngineHarness(new AlertGlobalDefaults { EmailNotifyingAlerts = true }, U3EngineHarness.WebhookAndSmtp());
        await h.CycleAsync(Unticked("instance_unreachable"), 15);
        var results = await h.Engine.LastFiringDispatch;
        Assert.Contains(results, r => r.Channel == "SMTP");
        Assert.Contains(results, r => r.Channel == "Webhook");
    }

    [Fact]
    public async Task RouteUndecided_isTodaysRule_theTickDecides()
    {
        using var h = new U3EngineHarness(new AlertGlobalDefaults(), U3EngineHarness.WebhookAndSmtp());
        await h.CycleAsync(Unticked("instance_unreachable"), 15);
        Assert.DoesNotContain(await h.Engine.LastFiringDispatch, r => r.Channel == "SMTP");

        var ticked = Unticked("log_space_full");
        ticked.SendEmail = true;
        await h.CycleAsync(ticked, 15);
        Assert.Contains(await h.Engine.LastFiringDispatch, r => r.Channel == "SMTP");
    }

    [Theory]
    [InlineData(null, false)]
    [InlineData(false, false)]
    [InlineData(true, true)]
    public void AnEscalationEmailsOnlyWithTheRouteOn(bool? route, bool expected)
    {
        var n = AlertEvaluationService.BuildEscalationNotification(
            new AlertDefinition { Id = "cpu_sql_usage", Name = "SQL Server CPU Usage", SendEmail = true },
            new AlertState { ServerName = "s", Severity = "Critical", Message = "m" }, "escalated", route);
        Assert.Equal(expected, n.SendEmail);
    }

    [Theory]
    [InlineData(false, null, false)]
    [InlineData(true, null, true)]
    [InlineData(false, true, true)]
    [InlineData(false, false, false)]
    public void TheFiringRule(bool ticked, bool? route, bool expected)
        => Assert.Equal(expected, AlertRouting.FiringEmailWanted(new AlertDefinition { SendEmail = ticked }, route));
}
