/* In the name of God, the Merciful, the Compassionate */

using System.IO;
using SQLTriage.Data;
using SQLTriage.Data.Models;
using SQLTriage.Data.Services;
using LogLevel = Microsoft.Extensions.Logging.LogLevel;

namespace SQLTriage.Tests;

/// <summary>
/// Lane bundle-alert-channels-and-sealed-secrets, member A1 (INV-E2; rulings R-H1, R-H2). THE INVARIANT: the banner's
/// "nowhere to go" part and the engine's nowhere-to-go log read ONE routing judgement, the one dispatch sends by
/// (<c>NotificationChannelService.AdmittedChannels</c>, classified by <c>RouteVerdict</c>). So the banner shows when an
/// ENABLED alert's firing route reaches no channel, not merely when no channel is switched on: an SMTP-only install whose
/// alerts do not go by email warned nobody (row A1-2, RED on the base).
/// <para>This file holds the rows that run on the base API too (the REAL banner rendered through
/// <see cref="AlertNotificationBannerRenderTests.RenderAsync"/>, and the REAL engine through <see cref="U3EngineHarness"/>);
/// <c>NowhereToGoRoutingBannerTests.Verdict.cs</c> holds the rows that call the verdict and the pure tally directly.
/// The banner's nowhere part belongs to the Operations module, so in a community build every row asserts it is absent.</para>
/// </summary>
public sealed partial class NowhereToGoRoutingBannerTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "a1-nowhere-" + Guid.NewGuid().ToString("N"));
    private readonly List<IDisposable> _dispose = new();

    // This file's OWN copies of the product texts (the product literal is compared against them, never against itself).
    private const string NoChannelText = "Alerts are running and no notification channel is switched on, so nobody is told when one fires.";
    private const string OneAlertText = "Alerts are running, but 1 enabled alert reaches no notification channel, so nobody is told when it fires.";
    private const string TwoAlertsText = "Alerts are running, but 2 enabled alerts reach no notification channel, so nobody is told when they fire.";
    private const string AnyNowhereText = "no notification channel";
    private const string NoChannelLog = "but no notification channel is switched on";
    private const string SmtpOnlyLog = "Email (SMTP) is the only channel switched on for their severity";

    public NowhereToGoRoutingBannerTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        foreach (var d in _dispose) { try { d.Dispose(); } catch { /* best effort */ } }
        try { Directory.Delete(_dir, recursive: true); } catch { /* best effort */ }
    }

    // ── shapes (producers: the alert definitions file and the channel store) ───────────────────────────────────────

    /// <summary>Email (SMTP) alone switched on, at info (the U3 gate probe P2 shape, as NowhereToGoTests builds it).</summary>
    private static NotificationChannelConfig SmtpOnly()
    {
        var c = U3EngineHarness.WebhookAndSmtp();
        c.Webhook.Enabled = false;
        return c;
    }

    private static NotificationChannelConfig TeamsAt(string minimumSeverity) => new()
    {
        TeamsWebhook = new TeamsWebhookChannelConfig { Enabled = true, WebhookUrl = "https://a1-teams.example.invalid/hook", MinimumSeverity = minimumSeverity },
    };

    /// <summary>A standard alert: Warning, warning threshold 10, critical threshold 20 unless said otherwise.</summary>
    private static AlertDefinition Alert(string id = "a1_alert", double? critical = 20) => U3EngineHarness.Standard(id, critical);

    private Task<string> BannerAsync(AlertGlobalDefaults defaults, NotificationChannelConfig channels, params AlertDefinition[] alerts)
        => AlertNotificationBannerRenderTests.RenderAsync(_dir, _dispose, defaults, channels, alerts, serverConfigured: true, AppRoles.Admin);

    private static void AssertShows(string html, string text)
    {
        if (BuildModules.Operations) Assert.Contains(text, html);
        else Assert.DoesNotContain(AnyNowhereText, html);
    }

    private static void AssertHidden(string html) => Assert.DoesNotContain(AnyNowhereText, html);

    /// <summary>One firing cycle of the REAL engine at <paramref name="value"/>; the nowhere lines and every URL sent to.</summary>
    private static async Task<(List<string> Nowhere, List<string> Urls)> EngineAsync(AlertGlobalDefaults defaults,
        NotificationChannelConfig channels, AlertDefinition alert, double value)
    {
        using var h = new U3EngineHarness(defaults, channels);
        await h.CycleAsync(alert, value);
        var lines = h.Log.At(LogLevel.Warning)
            .Where(l => l.StartsWith("Alert notifications have nowhere to go", StringComparison.Ordinal)).ToList();
        return (lines, h.Handler.Urls);
    }

    // ── A1-1: no channel switched on ───────────────────────────────────────────────────────────────────────────────

    [Fact]
    public async Task A1_1_noChannelOn_showsTodaysText_andTheEngineSaysNoChannel()
    {
        AssertShows(await BannerAsync(new AlertGlobalDefaults(), U3EngineHarness.NoChannels(), Alert()), NoChannelText);
        var (nowhere, urls) = await EngineAsync(new AlertGlobalDefaults(), U3EngineHarness.NoChannels(), Alert(), 15);
        Assert.Contains(NoChannelLog, Assert.Single(nowhere));
        Assert.Empty(urls);
    }

    // ── A1-2: SMTP only, the alert does not go by email (RED on the base: the banner said nothing) ────────────────────

    [Fact]
    public async Task A1_2_smtpOnly_untickedAlert_undecidedRoute_showsTheNAlertsText()
    {
        var html = await BannerAsync(new AlertGlobalDefaults(), SmtpOnly(), Alert());
        AssertShows(html, OneAlertText);
        if (BuildModules.Operations) Assert.Contains(AlertNotificationBannerRenderTests.NAlerts, html);
        Assert.DoesNotContain(NoChannelText, html);
    }

    [Fact]
    public async Task A1_2_smtpOnly_untickedAlert_theEngineSaysSmtpOnly()
    {
        var (nowhere, urls) = await EngineAsync(new AlertGlobalDefaults(), SmtpOnly(), Alert(), 15);
        Assert.Contains(SmtpOnlyLog, Assert.Single(nowhere));
        Assert.Empty(urls);
    }

    [Fact]
    public async Task A1_2_twoAlertsReachNowhere_thePluralIsRight()
        => AssertShows(await BannerAsync(new AlertGlobalDefaults(), SmtpOnly(), Alert("a1_one"), Alert("a1_two")), TwoAlertsText);

    // ── A1-3, A1-4, A1-4b: minimum severity ──────────────────────────────────────────────────────────────────────

    [Fact]
    public async Task A1_3_teamsAtWarning_criticalAlert_reaches_hidden_andNoLog()
    {
        var alert = Alert();
        alert.Severity = "Critical";
        AssertHidden(await BannerAsync(new AlertGlobalDefaults(), TeamsAt("warning"), alert));
        var (nowhere, urls) = await EngineAsync(new AlertGlobalDefaults(), TeamsAt("warning"), alert, 15);
        Assert.Empty(nowhere);
        Assert.Contains(urls, u => u.Contains("a1-teams", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A1_4_teamsAtCritical_warningAlertWithNoCriticalThreshold_operatorExcluded_hidden_andNoLog()
    {
        var alert = Alert(critical: null);
        AssertHidden(await BannerAsync(new AlertGlobalDefaults(), TeamsAt("critical"), alert));
        var (nowhere, urls) = await EngineAsync(new AlertGlobalDefaults(), TeamsAt("critical"), alert, 15);
        Assert.Empty(nowhere);
        Assert.Empty(urls);
    }

    [Fact]
    public async Task A1_4b_teamsAtCritical_warningAlertWithACriticalThreshold_reachesAtCritical_hidden()
        => AssertHidden(await BannerAsync(new AlertGlobalDefaults(), TeamsAt("critical"), Alert(critical: 20)));

    // ── A1-5, A1-5b: a pick that cannot deliver falls back to the global route (R-H1) ─────────────────────────────

    [Fact]
    public async Task A1_5_teamsAtWarning_pickedToADisabledPagerDuty_fallsBackAndReachesTeams_hidden_andNoLog()
    {
        var alert = Alert();
        alert.PrimaryChannel = "pagerduty";
        AssertHidden(await BannerAsync(new AlertGlobalDefaults(), TeamsAt("warning"), alert));
        var (nowhere, urls) = await EngineAsync(new AlertGlobalDefaults(), TeamsAt("warning"), alert, 15);
        Assert.Empty(nowhere);
        Assert.Contains(urls, u => u.Contains("a1-teams", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A1_5b_smtpOnly_pickedToADisabledPagerDuty_untickedAndRouteOff_showsTheNAlertsText_andTheEngineSaysSmtpOnly()
    {
        var alert = Alert();
        alert.PrimaryChannel = "pagerduty";
        var off = new AlertGlobalDefaults { EmailNotifyingAlerts = false };
        AssertShows(await BannerAsync(off, SmtpOnly(), alert), OneAlertText);
        var (nowhere, urls) = await EngineAsync(off, SmtpOnly(), alert, 15);
        Assert.Contains(SmtpOnlyLog, Assert.Single(nowhere));
        Assert.Empty(urls);
    }

    // ── A1-6, A1-7, A1-9 ─────────────────────────────────────────────────────────────────────────────────────────

    [Fact]
    public async Task A1_6_theA1_2Shape_withTheAlertDisabled_hidden()
    {
        var alert = Alert();
        alert.Enabled = false;
        AssertHidden(await BannerAsync(new AlertGlobalDefaults(), SmtpOnly(), alert));
    }

    [Fact]
    public async Task A1_7_theA1_2Shape_withAlertsSwitchedOffGlobally_hidden()
        => AssertHidden(await BannerAsync(new AlertGlobalDefaults { Enabled = false }, SmtpOnly(), Alert()));

    [Fact]
    public async Task A1_9_smtpOnly_withTheEmailRouteOn_hidden_andTheEmailGoes()
    {
        var on = new AlertGlobalDefaults { EmailNotifyingAlerts = true };
        AssertHidden(await BannerAsync(on, SmtpOnly(), Alert()));
        var (nowhere, urls) = await EngineAsync(on, SmtpOnly(), Alert(), 15);
        Assert.Empty(nowhere);
        Assert.Contains(urls, u => u.EndsWith("/sendMail", StringComparison.Ordinal));
    }
}
