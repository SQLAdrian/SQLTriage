/* In the name of God, the Merciful, the Compassionate */

using SQLTriage.Data.Models;
using SQLTriage.Data.Services;

namespace SQLTriage.Tests;

/// <summary>
/// A1, the rows that call the verdict and the pure tally directly (lane bundle-alert-channels-and-sealed-secrets; R-H1,
/// R-H2). <c>NotificationChannelService.RouteVerdict</c> is read from the same <c>AdmittedChannels</c> dispatch sends by,
/// over the same channel table; this file pins its four answers on the shapes the producer sends, and the banner's pure
/// half (<see cref="AlertNotificationDefaults.Compute"/>) on the dismissed row A1-8.
/// </summary>
public sealed partial class NowhereToGoRoutingBannerTests
{
    private static NowhereVerdict Verdict(NotificationChannelConfig channels, string severity, bool sendEmail, string? pick,
        AlertNotificationKind kind = AlertNotificationKind.Opened)
    {
        using var h = new U3EngineHarness(new AlertGlobalDefaults(), channels);
        return h.Channels.RouteVerdict(severity, sendEmail, pick, kind);
    }

    [Fact]
    public void TheVerdict_onEachShapeTheProducerSends()
    {
        Assert.Equal(NowhereVerdict.NoChannelOn, Verdict(U3EngineHarness.NoChannels(), "warning", sendEmail: false, pick: null));       // A1-1
        Assert.Equal(NowhereVerdict.SmtpOnlyEmailNotWanted, Verdict(SmtpOnly(), "warning", sendEmail: false, pick: null));             // A1-2
        Assert.Equal(NowhereVerdict.Reaches, Verdict(TeamsAt("warning"), "critical", sendEmail: false, pick: null));                   // A1-3
        Assert.Equal(NowhereVerdict.OperatorExcluded, Verdict(TeamsAt("critical"), "warning", sendEmail: false, pick: null));          // A1-4
        Assert.Equal(NowhereVerdict.Reaches, Verdict(TeamsAt("warning"), "warning", sendEmail: false, pick: "pagerduty"));             // A1-5
        Assert.Equal(NowhereVerdict.SmtpOnlyEmailNotWanted, Verdict(SmtpOnly(), "warning", sendEmail: false, pick: "pagerduty"));      // A1-5b
        Assert.Equal(NowhereVerdict.Reaches, Verdict(SmtpOnly(), "warning", sendEmail: true, pick: null));                             // A1-9
        Assert.Equal(NowhereVerdict.Reaches, Verdict(SmtpOnly(), "warning", sendEmail: false, pick: "smtp"));                          // a pick of Email is the route
    }

    /// <summary>Every kind reaches PagerDuty now (A4 deleted the Opened-only exemption, which was the only source of the old
    /// "not on their route" verdict R-H1 removed).</summary>
    [Theory]
    [InlineData(AlertNotificationKind.Opened)]
    [InlineData(AlertNotificationKind.Reminder)]
    [InlineData(AlertNotificationKind.Resolved)]
    public void PagerDutyOnly_everyKindReaches(AlertNotificationKind kind)
    {
        var channels = new NotificationChannelConfig
        {
            PagerDuty = new PagerDutyChannelConfig { Enabled = true, RoutingKey = "a1-routing-key", MinimumSeverity = "info" },
        };
        Assert.Equal(NowhereVerdict.Reaches, Verdict(channels, "warning", sendEmail: false, pick: null, kind));
    }

    [Fact]
    public void A1_8_dismissedThisCircuit_hidden_andTheTallyIsCarried()
    {
        var shown = AlertNotificationDefaults.Compute(new AlertGlobalDefaults(), new NowhereTally(3, false), false, nowhereDismissed: false);
        Assert.True(shown.ShowNowhereToGo);
        Assert.Equal(3, shown.AlertsReachingNowhere);
        Assert.False(shown.NoChannelOn);
        Assert.False(AlertNotificationDefaults.Compute(new AlertGlobalDefaults(), new NowhereTally(3, false), false, nowhereDismissed: true).ShowNowhereToGo);
        Assert.False(AlertNotificationDefaults.Compute(new AlertGlobalDefaults(), NowhereTally.None, false, nowhereDismissed: false).ShowNowhereToGo);
    }

    [Fact]
    public void TheTally_countsAnAlertOnce_andReadsBothRuntimeSeverities()
    {
        var seen = new List<string?>();
        NowhereVerdict Fake(string? severity, bool email, string? pick, AlertNotificationKind kind)
        {
            seen.Add(severity);
            return severity == "critical" ? NowhereVerdict.SmtpOnlyEmailNotWanted : NowhereVerdict.Reaches;
        }

        var withCritical = Alert("a1_c", critical: 20);
        var withoutCritical = Alert("a1_w", critical: null);
        var tally = AlertNotificationDefaults.CountReachingNowhere(new[] { withCritical, withoutCritical }, null, Fake);

        Assert.Equal(new NowhereTally(1, false), tally);                     // only the alert that can fire at Critical
        Assert.Equal(new string?[] { "warning", "critical", "warning" }, seen); // RuntimeSeverity, lowercased as the note carries it
        Assert.Equal(OneAlertText, AlertNotificationDefaults.NowhereText(1));
        Assert.Equal(TwoAlertsText, AlertNotificationDefaults.NowhereText(2));
    }
}
