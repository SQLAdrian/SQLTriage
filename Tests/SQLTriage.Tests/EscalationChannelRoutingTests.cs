/* In the name of God, the Merciful, the Compassionate */

// -- special-alerts-escalation-parity (2026-09-11): EscalationChannel, wired ---------------------
//
// WHAT THIS FILE PINS. Until this lane AlertDefinition.EscalationChannel had exactly TWO references
// in the whole tree: its own declaration (AlertDefinition.EscalationChannel in
// Data/Models/AlertConfiguration.cs) and the Alerts page's escalation <select> that binds it. Nothing
// read it. The Alerts page therefore offered every
// one of the 80 shipped alerts an escalation-channel picker the dispatcher could not honour -
// invariant 2 of this lane, "the engine must never offer an operator a control it cannot honour".
//
// THE FAIL-CLOSED TRAP, WHICH IS THE ENTIRE RISK OF THE CHANGE. The property's own documented
// semantics are "Empty = same as primary". escalationChannel ships NULL on all 80 seeded alerts.
// A naive wiring that reads null as "no channel selected" would route EVERY escalation on EVERY
// alert to nowhere, and would do it silently - a strictly worse defect than the inert picker, and
// invisible because nothing escalates today so nobody would notice for months. So the null case is
// pinned first, hardest, and at both layers.
//
// TWO LAYERS ON PURPOSE, because they can fail independently:
//   LAYER 1, the predicate: NotificationChannelService.DispatchAsync's fan-out honours the
//     restriction. Driven through the real DispatchAsync with all seven channels enabled against a
//     capturing HttpClient - the same harness shape as ChannelPayloadReachCensusTests, so nothing
//     leaves the box.
//   LAYER 2, the wiring: the ENGINE actually hands alert.EscalationChannel to that fan-out. A
//     perfect predicate nobody calls with the right argument is exactly this lane's original
//     defect wearing a different hat, so layer 2 drives a real special-path escalation through
//     AlertEvaluationService and reads what came out of the socket.
//
// NON-VACUITY. Every count assertion here has a control that produces a DIFFERENT count on the same
// harness (memory: a-control-that-cannot-reproduce-cannot-refute). Six for a blank pick, one for a
// named pick, five for a fallback past a disabled or below-severity pick (2026-09-25; an unknown pick
// was zero until ARW-D2=A made it the six of the global route) - all from one instrument, in one class.
//
//
// -- alert-routing-wiring (2026-09-25): PrimaryChannel, wired -------------------------------------
//
// The same two layers now hold the FIRING pick (AlertDefinition.PrimaryChannel), read only by
// Data/Services/AlertRouting.cs. Adrian's rulings, each pinned below by name: a pick = that channel
// only (ARW-D1=A, APrimaryPick_routesTheFiringNotificationToThatChannelOnly); a pick that cannot
// deliver falls back to the global route with a Warning, never sent less widely than a blank pick
// would be (ARW-D2=A,
// APickThatAdmitsNothing_fallsBackToTheGlobalRouteAndSaysWhy, and the inverted
// AnUnknownChannel_fallsBackToTheGlobalRouteAndSaysSoAtWarning_neverSilently); the email tick and an
// smtp pick each mean what they say (ARW-D3=A, TheEmailTickAndTheSmtpPick_eachMeanWhatTheirCaptionSays);
// a blank escalation pick follows the primary pick (ARW-D4=A, ABlankEscalationChannel_followsThePrimaryPick);
// and an old pick going live on upgrade is announced (ARW-D8=A, APickThatGoesLiveOnUpgrade_isAnnouncedAtStartup).
// The IL census that says only AlertRouting reads either property lives in
// ChannelRoutingPropertyCensusTests, a class of its own because it reads product IL and pins no
// number (ProductCountGuardCensusTests' [PinsNoProductNumber] rule; this class pins counts).
//
// SAFETY. Every channel points at an .invalid hostname AND the service's HttpClient is repointed at
// a capturing handler that answers before DNS is consulted, so no request can reach a real
// endpoint. SMTP would be the one channel that could bypass an HttpClient, and it is configured
// UseOAuth2 (Graph sendMail over the same HttpClient). An UNRESTRICTED escalation still never sets
// SendEmail and never emails, which the first test measures rather than assumes; an escalation whose
// pick is smtp DOES select SMTP since ARW-D3=A (2026-09-25), and that row goes through the same
// capturing handler, so no mail leaves the box either way.

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Reflection;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using SQLTriage.Data;
using SQLTriage.Data.Caching;
using SQLTriage.Data.Models;
using SQLTriage.Data.Scheduling;
using SQLTriage.Data.Services;
using Xunit;

using LogLevel = Microsoft.Extensions.Logging.LogLevel;

namespace SQLTriage.Tests
{
    public sealed class EscalationChannelRoutingTests : IDisposable
    {
        /// <summary>The six an UNRESTRICTED escalation (blank pick) reaches. SMTP is absent BY
        /// MEASUREMENT, not by list: BuildEscalationNotification never sets SendEmail and DispatchAsync
        /// admits SMTP on the email tick or an smtp pick (NotificationChannelService.EmailWanted). An
        /// escalation whose pick is smtp does reach SMTP since ARW-D3=A (2026-09-25); that row is in
        /// TheEmailTickAndTheSmtpPick_eachMeanWhatTheirCaptionSays. The same six are also the blank
        /// route of a FIRING notification whose email tick is clear.</summary>
        private static readonly string[] SixEscalationChannels =
            { "Teams", "Slack", "Webhook", "PagerDuty", "ServiceNow", "WhatsApp" };

        private readonly string _dir;
        private readonly CapturingHandler _handler = new();
        private readonly CapturingLogger<NotificationChannelService> _channelLog = new();
        private readonly NotificationChannelService _channels;

        public EscalationChannelRoutingTests()
        {
            _dir = Path.Combine(Path.GetTempPath(), "esc-routing-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(_dir);

            var templates = new AlertTemplateService(NullLogger<AlertTemplateService>.Instance,
                Path.Combine(_dir, "alert-templates.json"));
            _channels = new NotificationChannelService(_channelLog, templates);
            Repoint(_channels, "_configFilePath", Path.Combine(_dir, "notification-channels.json"));
            Invoke(_channels, "LoadConfig");
            Repoint(_channels, "_httpClient", new HttpClient(_handler));

            Assert.Equal(StoreWriteOutcome.Saved, _channels.UpdateConfig(AllSevenChannels()));
        }

        public void Dispose()
        {
            try { if (Directory.Exists(_dir)) Directory.Delete(_dir, recursive: true); } catch { /* best effort */ }
        }

        // -- LAYER 0: the instrument, proved before anything is claimed from it ------

        /// <summary>
        /// THE INSTRUMENT CHECK, and the shape of every escalation this file sends. With every
        /// channel enabled and no restriction at all, an escalation notification selects exactly
        /// SIX channels and SMTP is not among them - measured here, not taken from the brief.
        ///
        /// <para>This runs first for the same reason builder 1's preflight does: an absence is
        /// evidence only once the instrument is proved able to display a positive. If this harness
        /// could not dispatch, every "routed to nowhere" claim below would be vacuous.</para>
        /// </summary>
        [Fact]
        public async Task Instrument_anUnrestrictedEscalationSelectsExactlySixChannelsAndNeverSmtp()
        {
            var results = await _channels.DispatchAsync(Escalation());

            Assert.Equal(6, results.Count);
            Assert.Equal(SixEscalationChannels.OrderBy(x => x, StringComparer.Ordinal),
                         results.Select(r => r.Channel).OrderBy(x => x, StringComparer.Ordinal));
            Assert.DoesNotContain(results, r => r.Channel == "SMTP");

            // And SMTP's absence really is the SendEmail gate, not a disabled channel: the same
            // config sends SEVEN when the notification asks for email.
            var withEmail = Escalation();
            withEmail.SendEmail = true;
            Assert.Equal(7, (await _channels.DispatchAsync(withEmail)).Count);
        }

        // -- LAYER 1, PIN 4: THE FAIL-CLOSED TRAP -----------------------------------

        /// <summary>
        /// PIN 4. <b>Blank means EVERY channel, never none.</b> null, "", "   " and a tab must all
        /// leave the fan-out exactly as it was before this lane, because that is the path all 80
        /// shipped alerts take - every one of them carries <c>escalationChannel: null</c>.
        ///
        /// <para>RED without the change in the sense that matters: the naive wiring this test
        /// exists to forbid returns 0 here, and this test then reads 0 != 6 and names the trap.
        /// Verified by mutation - see the lane report.</para>
        /// </summary>
        [Theory]
        [InlineData(null)]
        [InlineData("")]
        [InlineData("   ")]
        [InlineData("\t")]
        public async Task NullEmptyAndWhitespace_stillFanOutToEveryChannel_theFailClosedTrap(string? pick)
        {
            var results = await _channels.DispatchAsync(Escalation(), pick);

            Assert.Equal(6, results.Count);
            Assert.Equal(SixEscalationChannels.OrderBy(x => x, StringComparer.Ordinal),
                         results.Select(r => r.Channel).OrderBy(x => x, StringComparer.Ordinal));

            // Blank is not "unknown": it must not warn either, or every one of the 80 shipped
            // alerts would log a spurious routing warning on every escalation.
            Assert.DoesNotContain(_channelLog.At(LogLevel.Warning),
                t => t.Contains("Alert routing:", StringComparison.Ordinal));
        }

        // -- LAYER 1, PIN 5: a named pick routes to that channel ONLY ---------------

        /// <summary>
        /// PIN 5. A non-empty pick selects that channel and nothing else. Every one of the six is
        /// exercised, so this cannot pass on one lucky branch of a seven-way predicate.
        /// </summary>
        [Theory]
        [InlineData("teams", "Teams")]
        [InlineData("slack", "Slack")]
        [InlineData("webhook", "Webhook")]
        [InlineData("pagerduty", "PagerDuty")]
        [InlineData("servicenow", "ServiceNow")]
        [InlineData("whatsapp", "WhatsApp")]
        public async Task ANonEmptyChannel_routesToThatChannelOnly(string pick, string expected)
        {
            var results = await _channels.DispatchAsync(Escalation(), pick);

            var only = Assert.Single(results);
            Assert.Equal(expected, only.Channel);
        }

        /// <summary>
        /// The picker stores LOWERCASE keys ("pagerduty"); the dispatcher stamps DISPLAY names
        /// ("PagerDuty"). Those two ends agreeing is the only reason a pick resolves at all, so the
        /// case-insensitivity is pinned rather than left to a reader to notice. A surrounding-space
        /// value is accepted too - a hand-edited alert-definitions.json is a supported way to set
        /// this, and " pagerduty " routing to nowhere would be silent.
        /// </summary>
        [Theory]
        [InlineData("PagerDuty")]
        [InlineData("pagerduty")]
        [InlineData("PAGERDUTY")]
        [InlineData("  pagerduty  ")]
        public async Task AChannelPickIsMatchedCaseInsensitivelyAndTrimmed_becauseThePickerStoresLowercaseKeys(string pick)
        {
            var only = Assert.Single(await _channels.DispatchAsync(Escalation(), pick));
            Assert.Equal("PagerDuty", only.Channel);
        }

        /// <summary>
        /// INVERTED 2026-09-25 (lane alert-routing-wiring, ARW-D2=A; it was
        /// <c>AnUnknownChannel_sendsNothingAndSaysSoAtWarning_neverSilently</c> and asserted ZERO
        /// channels). A pick naming no channel we have now goes on the GLOBAL route - every enabled
        /// channel that meets its minimum severity, here the six an escalation reaches - because
        /// asked for one channel and got the global route, so the Warning names the pick, the reason
        /// and the channels that DO exist, and is asserted in the same test.
        /// </summary>
        [Fact]
        public async Task AnUnknownChannel_fallsBackToTheGlobalRouteAndSaysSoAtWarning_neverSilently()
        {
            var results = await _channels.DispatchAsync(Escalation(), "pagerduty-eu");

            Assert.Equal(SixEscalationChannels.OrderBy(x => x, StringComparer.Ordinal),
                         results.Select(r => r.Channel).OrderBy(x => x, StringComparer.Ordinal));

            var warning = Assert.Single(
                _channelLog.At(LogLevel.Warning).Where(t => t.Contains("Alert routing:", StringComparison.Ordinal)));
            Assert.Contains("pagerduty-eu", warning, StringComparison.Ordinal);
            Assert.Contains("(unknown)", warning, StringComparison.Ordinal);
            Assert.Contains("PagerDuty", warning, StringComparison.Ordinal);   // it names what DOES exist
            Assert.Contains("as a blank pick would: every enabled channel that meets its minimum severity, and email only when Send email on trigger is ticked.",
                            warning, StringComparison.Ordinal);   // G-5: the Warning states when email goes
        }

        // -- THE CENSUS: every picker key must select exactly one channel -----------

        /// <summary>
        /// THE CENSUS, derived FROM THE SOURCE and not from a count. The option values the operator
        /// picker offers are read out of <c>Pages/Alerts.razor</c>; each one is then DISPATCHED WITH
        /// and must select exactly one channel. A key that matches nothing routes to nowhere,
        /// silently, on whatever alert an operator picks it for - which is the defect this whole
        /// lane is about, one layer down.
        ///
        /// <para>Note what is enumerated: the picker's real option values, and the live behaviour of
        /// the real fan-out. Not a regex over the dispatcher, which would measure the pattern rather
        /// than the code (Generation-discipline rule 2).</para>
        ///
        /// <para>NON-VACUITY is a NAMED guard, not a number: the parse must find "smtp" and
        /// "pagerduty" among the keys, and must find at least seven of them, and prints what it did
        /// find if not. A regex that stops matching fails loudly here instead of passing empty.</para>
        /// </summary>
        [Fact]
        public async Task EveryChannelIdThePickerOffers_selectsExactlyOneChannel()
        {
            var keys = PickerChannelKeys();

            Assert.True(keys.Count >= 7,
                "the picker parse found only [" + string.Join(", ", keys) +
                "] - Pages/Alerts.razor's _enabledChannels block has moved and this census is measuring nothing");
            Assert.Contains("smtp", keys);
            Assert.Contains("pagerduty", keys);

            var orphans = new List<string>();
            foreach (var key in keys)
            {
                // SendEmail stays FALSE, deliberately (ARW-D3=A, 2026-09-25). An smtp pick now means
                // email IS the route, so "smtp" resolves to SMTP without the tick; and a ticked email
                // is sent WHATEVER the pick, so with the tick set every non-SMTP key would select two
                // channels (the pick plus SMTP) and this census would measure the email rule instead
                // of the key. With the tick clear, exactly one channel per key is the right answer.
                var n = Escalation();

                var results = await _channels.DispatchAsync(n, key);
                if (results.Count != 1)
                    orphans.Add(key + " -> " + results.Count + " channel(s) ["
                                + string.Join(", ", results.Select(r => r.Channel)) + "]");
            }

            Assert.True(orphans.Count == 0,
                "these operator-selectable channel ids do not select exactly one dispatch channel, so "
                + "picking one does not route the alert to that channel: " + string.Join("; ", orphans));
        }

        // -- PRIMARY CHANNEL, LAYER 1: the dispatcher (alert-routing-wiring, 2026-09-25) -----------

        /// <summary>
        /// T1 (ARW-D1=A). A FIRING notification, shaped by the production factory
        /// <c>AlertEvaluationService.BuildFiringNotification</c> with the email tick clear, reaches
        /// the picked channel and nothing else, for every one of the seven. The control is
        /// <see cref="Instrument_anUnrestrictedEscalationSelectsExactlySixChannelsAndNeverSmtp"/>:
        /// the same harness with no pick selects six. A pick that CAN deliver logs no routing Warning.
        /// </summary>
        [Theory]
        [InlineData("smtp", "SMTP")]
        [InlineData("teams", "Teams")]
        [InlineData("slack", "Slack")]
        [InlineData("webhook", "Webhook")]
        [InlineData("pagerduty", "PagerDuty")]
        [InlineData("servicenow", "ServiceNow")]
        [InlineData("whatsapp", "WhatsApp")]
        public async Task APrimaryPick_routesTheFiringNotificationToThatChannelOnly(string pick, string expected)
        {
            var results = await _channels.DispatchAsync(Firing(sendEmail: false), pick);

            var only = Assert.Single(results);
            Assert.Equal(expected, only.Channel);
            Assert.True(only.Success, expected + ": " + only.Detail);
            Assert.DoesNotContain(_channelLog.At(LogLevel.Warning),
                t => t.Contains("Alert routing:", StringComparison.Ordinal));
        }

        /// <summary>
        /// T2 (ARW-D2=A, invariant I-3). A pick that cannot deliver - unknown id, channel disabled,
        /// or below that channel's minimum severity - sends the alert on the BLANK route and logs ONE
        /// Warning naming the alert, the pick and the reason. Never sent less widely than a blank pick
        /// would be, never silently.
        ///
        /// <para><b>The SendEmail=true rows are the point of the Theory.</b> A ticked email keeps SMTP
        /// in the final channel set whatever happens to the pick, so a failure detector keyed on "the
        /// restricted fan-out selected nothing" would see one channel (SMTP), stay quiet and skip the
        /// fallback. The pick is judged on the PICKED channel alone; these rows go red if it is not.
        /// And SMTP appears exactly once: the fallback route and the email tick do not add it twice.</para>
        ///
        /// <para>NON-VACUITY: the blank route differs by case (six for unknown, five past a disabled
        /// Teams, five past a below-severity PagerDuty), each computed from the config this test
        /// sets, so a fallback that ignored the channel gates could not pass all three.</para>
        /// </summary>
        [Theory]
        [InlineData("unknown", false)]
        [InlineData("unknown", true)]
        [InlineData("disabled", false)]
        [InlineData("disabled", true)]
        [InlineData("below minimum severity", false)]
        [InlineData("below minimum severity", true)]
        public async Task APickThatAdmitsNothing_fallsBackToTheGlobalRouteAndSaysWhy(string reason, bool sendEmail)
        {
            var cfg = AllSevenChannels();
            var n = Firing(sendEmail);
            string pick;
            string[] blankRoute;
            switch (reason)
            {
                case "unknown":
                    pick = "pagerduty-eu";
                    blankRoute = SixEscalationChannels;
                    break;
                case "disabled":
                    pick = "teams";
                    cfg.TeamsWebhook.Enabled = false;
                    blankRoute = new[] { "Slack", "Webhook", "PagerDuty", "ServiceNow", "WhatsApp" };
                    break;
                case "below minimum severity":
                    pick = "pagerduty";
                    cfg.PagerDuty.MinimumSeverity = "critical";
                    n.Severity = "warning";
                    blankRoute = new[] { "Teams", "Slack", "Webhook", "ServiceNow", "WhatsApp" };
                    break;
                default:
                    throw new ArgumentOutOfRangeException(nameof(reason), reason, "no such row");
            }
            Assert.Equal(StoreWriteOutcome.Saved, _channels.UpdateConfig(cfg));

            var results = await _channels.DispatchAsync(n, pick);

            var expected = sendEmail ? blankRoute.Append("SMTP").ToArray() : blankRoute;
            Assert.Equal(expected.OrderBy(x => x, StringComparer.Ordinal),
                         results.Select(r => r.Channel).OrderBy(x => x, StringComparer.Ordinal));

            var warning = Assert.Single(
                _channelLog.At(LogLevel.Warning).Where(t => t.Contains("Alert routing:", StringComparison.Ordinal)));
            Assert.Contains("'" + pick + "'", warning, StringComparison.Ordinal);
            Assert.Contains("(" + reason + ")", warning, StringComparison.Ordinal);
            Assert.Contains(n.AlertName, warning, StringComparison.Ordinal);
        }

        /// <summary>
        /// T2b (ARW-D3=A). "Send email on trigger" and a pick of Email (SMTP) each mean what their
        /// caption says: the tick emails whatever the pick, an smtp pick emails without the tick, and
        /// a non-SMTP pick never suppresses a ticked email. The last row is the escalation, shaped by
        /// the production factory <c>BuildEscalationNotification</c> (which never sets SendEmail),
        /// routed to smtp: it now sends the email, where before this ruling it sent nothing and
        /// logged nothing. Each row checks the one pure rule
        /// (<see cref="NotificationChannelService.EmailWanted"/>) and the real fan-out.
        /// </summary>
        [Theory]
        [InlineData(false, false, "smtp", "SMTP")]
        [InlineData(false, true, "smtp", "SMTP")]
        [InlineData(false, false, "teams", "Teams")]
        [InlineData(false, true, "teams", "SMTP,Teams")]
        [InlineData(true, false, "smtp", "SMTP")]
        public async Task TheEmailTickAndTheSmtpPick_eachMeanWhatTheirCaptionSays(
            bool escalation, bool sendEmail, string pick, string expectedCsv)
        {
            var n = escalation
                ? AlertEvaluationService.BuildEscalationNotification(
                    new AlertDefinition { Id = "routing_subject", Name = "Routing Subject" },
                    new AlertState { ServerName = "routing-test", Message = "routing test" }, "escalated")
                : Firing(sendEmail);
            if (escalation) Assert.False(n.SendEmail, "the escalation shape must leave SendEmail unset for this row to mean anything");

            var expected = expectedCsv.Split(',');
            Assert.Equal(expected.Contains("SMTP"), NotificationChannelService.EmailWanted(n.SendEmail, pick));

            var results = await _channels.DispatchAsync(n, pick);

            Assert.Equal(expected.OrderBy(x => x, StringComparer.Ordinal),
                         results.Select(r => r.Channel).OrderBy(x => x, StringComparer.Ordinal));
            Assert.All(results, r => Assert.True(r.Success, r.Channel + ": " + r.Detail));
        }

        // -- LAYER 2: the WIRING. The engine hands the pick to the dispatcher -------

        /// <summary>
        /// THE WIRING PIN, and the one that would catch a perfect predicate nobody calls. A real
        /// special-path escalation is driven through <see cref="AlertEvaluationService"/> with all
        /// seven channels live against the capturing handler, and the assertion is read off the
        /// REQUESTS THAT WENT ON THE WIRE - not off a return value, not off a log line.
        ///
        /// <para>Two arms on one instrument. Blank pick (what all 80 shipped alerts carry) must
        /// reach SIX channels; a "pagerduty" pick on the SAME alert shape must reach exactly one,
        /// and it must be PagerDuty. If DispatchEscalation stops passing
        /// <c>alert.EscalationChannel</c>, arm 2 reads six and names the regression.</para>
        ///
        /// <para><b>Why the assertion is not a count of sockets, which is what it was first written
        /// as.</b> The FIRING notification on the same cycle is fire-and-forget too, so its requests
        /// interleave with the escalation's and are still in flight when the escalation finishes:
        /// the first draft of this test asserted six URLs on the handler and measured twelve. A
        /// socket count cannot separate the two dispatches and would be racy even if it could. So
        /// the escalation's OWN dispatch is awaited and read through
        /// <c>AlertEvaluationService.LastEscalationDispatch</c> - exact, and with no sleep in it -
        /// while the handler is used for what it can honestly say: real HTTP was attempted, and
        /// none of it left the box.</para>
        /// </summary>
        [Fact]
        public async Task TheEngineHandsTheAlertsEscalationChannelToTheDispatcher()
        {
            var log = new CapturingLogger<AlertEvaluationService>();
            using var svc = BuildEngine(log);
            svc.DryRun = false;                     // the escalation block is gated on !_dryRun

            var (connection, endpoint) = DeadEndpoint();

            // -- ARM 1: blank pick, the shipped case. Must still fan out. ------------
            var blank = SpecialEscalating(Guid.NewGuid().ToString("N"));
            Assert.Null(blank.EscalationChannel);    // the shipped value on all 80, asserted not assumed

            await svc.EvaluateSpecialAlertAsync(blank, connection, endpoint, new AlertGlobalDefaults());
            await svc.EvaluateSpecialAlertAsync(blank, connection, endpoint, new AlertGlobalDefaults());
            var fannedOut = await svc.LastEscalationDispatch;

            Assert.True(svc.ActiveAlerts.Single(s => s.AlertId == blank.Id).IsEscalated,
                "the escalation never happened, so nothing below measures routing");
            Assert.Equal(SixEscalationChannels.OrderBy(x => x, StringComparer.Ordinal),
                         fannedOut.Select(r => r.Channel).OrderBy(x => x, StringComparer.Ordinal));

            // NON-VACUITY: real HTTP was attempted, so "six channels" is not six no-ops.
            //
            // A note on how the safety claim is actually made, because the first draft of this line
            // got it wrong: it asserted no URL contained ".com", and four of twelve did. PagerDuty
            // (events.pagerduty.com) and WhatsApp (graph.facebook.com) have HARD-CODED endpoints
            // that no config can point at .invalid. Nothing leaves the box all the same, and the
            // reason is structural rather than textual: the service's HttpClient IS this capturing
            // handler, so every request lands here and none reaches a socket. Seeing the requests
            // recorded below is the proof of that, not a lucky hostname.
            Assert.NotEmpty(_handler.Urls);

            // -- ARM 2: the same alert shape with a pick. Must reach ONE. ------------
            var picked = SpecialEscalating(Guid.NewGuid().ToString("N"));
            picked.EscalationChannel = "pagerduty";

            _handler.Reset();

            await svc.EvaluateSpecialAlertAsync(picked, connection, endpoint, new AlertGlobalDefaults());
            await svc.EvaluateSpecialAlertAsync(picked, connection, endpoint, new AlertGlobalDefaults());
            var routed = await svc.LastEscalationDispatch;

            Assert.True(svc.ActiveAlerts.Single(s => s.AlertId == picked.Id).IsEscalated);

            var only = Assert.Single(routed);
            Assert.Equal("PagerDuty", only.Channel);
            Assert.True(only.Success, "PagerDuty: " + only.Detail);

            // And PagerDuty really was reached over HTTP on this arm, not merely selected.
            Assert.Contains(_handler.Urls, u => u.Contains("pagerduty", StringComparison.OrdinalIgnoreCase));
        }

        // -- PRIMARY CHANNEL, LAYER 2: the engine hands the pick over (alert-routing-wiring) -------

        /// <summary>
        /// T3, THE FIRING WIRING PIN. A real fire is driven through <see cref="AlertEvaluationService"/>
        /// with all seven channels live against the capturing handler, and the firing notification's
        /// OWN dispatch is read through <c>AlertEvaluationService.LastFiringDispatch</c> (the mirror of
        /// <c>LastEscalationDispatch</c>, for the same reason: a socket count cannot separate two
        /// fire-and-forget dispatches).
        ///
        /// <para>Three arms. (1) Blank pick, the shipped case, on the special path: the six of the
        /// global route. (2) "pagerduty" on the special path: PagerDuty only. (3) "pagerduty" on the
        /// STANDARD path (<c>ThrottledEvaluateAsync</c> down to <c>ApplyObservedValueAsync</c>, with
        /// only the SQL scalar supplied by <c>StandardQueryOverrideForTests</c>, the seam
        /// <c>AlertBreachHoldTests</c> drives): PagerDuty only. Both paths reach the one
        /// <c>DispatchNotification</c>, which is where the pick is resolved; arm 3 proves the
        /// standard path's call sites are among them. If <c>DispatchNotification</c> stops passing
        /// <c>AlertRouting.FiringPick</c>, arms 2 and 3 read six and name the regression.</para>
        /// </summary>
        [Fact]
        public async Task TheEngineHandsTheAlertsPrimaryChannelToTheFiringDispatcher()
        {
            var log = new CapturingLogger<AlertEvaluationService>();
            using var svc = BuildEngine(log);
            svc.DryRun = false;                     // DispatchNotification is gated on !_dryRun

            var (connection, endpoint) = DeadEndpoint();

            // -- ARM 1: blank pick, the shipped case. Must still fan out. ------------
            var blank = SpecialFiring(Guid.NewGuid().ToString("N"));
            Assert.Null(blank.PrimaryChannel);      // the shipped value on all 80, asserted not assumed

            await svc.EvaluateSpecialAlertAsync(blank, connection, endpoint, new AlertGlobalDefaults());
            Assert.True(svc.ActiveAlerts.Any(s => s.AlertId == blank.Id),
                "the special-path alert never fired, so nothing below measures routing");
            var fannedOut = await svc.LastFiringDispatch;

            Assert.Equal(SixEscalationChannels.OrderBy(x => x, StringComparer.Ordinal),
                         fannedOut.Select(r => r.Channel).OrderBy(x => x, StringComparer.Ordinal));
            Assert.NotEmpty(_handler.Urls);         // real HTTP was attempted, and none of it left the box

            // -- ARM 2: the same shape with a pick, special path. Must reach ONE. ----
            var picked = SpecialFiring(Guid.NewGuid().ToString("N"));
            picked.PrimaryChannel = "pagerduty";
            _handler.Reset();

            await svc.EvaluateSpecialAlertAsync(picked, connection, endpoint, new AlertGlobalDefaults());
            Assert.True(svc.ActiveAlerts.Any(s => s.AlertId == picked.Id));
            var routed = await svc.LastFiringDispatch;

            var only = Assert.Single(routed);
            Assert.Equal("PagerDuty", only.Channel);
            Assert.True(only.Success, "PagerDuty: " + only.Detail);
            Assert.Contains(_handler.Urls, u => u.Contains("pagerduty", StringComparison.OrdinalIgnoreCase));

            // -- ARM 3: the STANDARD path, pick pagerduty. Must reach ONE. -----------
            const string standardServer = @"ARW-STANDARD\SQL1,1433";
            svc.StandardQueryOverrideForTests = (_, _) => Task.FromResult<object?>(25.0);   // breaches Critical 20
            var standard = StandardFiring(Guid.NewGuid().ToString("N"));
            standard.PrimaryChannel = "pagerduty";

            await svc.ThrottledEvaluateAsync(standard, new ServerConnection
            {
                Id = Guid.NewGuid().ToString(),
                ServerNames = standardServer,
                UseWindowsAuthentication = true,
                ConnectionTimeout = 2,
                IsEnabled = true,
            }, standardServer, new AlertGlobalDefaults(), CancellationToken.None);
            Assert.True(svc.ActiveAlerts.Any(s => s.AlertId == standard.Id),
                "the standard-path alert never fired, so arm 3 measures nothing");
            var standardRouted = await svc.LastFiringDispatch;

            var standardOnly = Assert.Single(standardRouted);
            Assert.Equal("PagerDuty", standardOnly.Channel);
        }

        /// <summary>
        /// T4 (ARW-D4=A). An alert with a Primary Channel and NO Escalation Channel escalates to its
        /// Primary Channel: the model's "Empty = same as primary" made literally true. Engine level,
        /// read through <c>LastEscalationDispatch</c>. The control on the same engine: an explicit
        /// Escalation Channel still wins over the primary pick. And the resolver's own rule is
        /// checked first, on whitespace, so a blank escalation pick cannot pass for a real one.
        /// </summary>
        [Fact]
        public async Task ABlankEscalationChannel_followsThePrimaryPick()
        {
            Assert.Equal("teams", AlertRouting.EscalationPick(new AlertDefinition { PrimaryChannel = " teams ", EscalationChannel = "   " }));
            Assert.Equal("slack", AlertRouting.EscalationPick(new AlertDefinition { PrimaryChannel = "teams", EscalationChannel = "slack" }));
            Assert.Null(AlertRouting.EscalationPick(new AlertDefinition { PrimaryChannel = "", EscalationChannel = null }));

            var log = new CapturingLogger<AlertEvaluationService>();
            using var svc = BuildEngine(log);
            svc.DryRun = false;
            var (connection, endpoint) = DeadEndpoint();

            var follows = SpecialEscalating(Guid.NewGuid().ToString("N"));
            follows.PrimaryChannel = "pagerduty";
            Assert.Null(follows.EscalationChannel);

            await svc.EvaluateSpecialAlertAsync(follows, connection, endpoint, new AlertGlobalDefaults());
            await svc.EvaluateSpecialAlertAsync(follows, connection, endpoint, new AlertGlobalDefaults());
            Assert.True(svc.ActiveAlerts.Single(s => s.AlertId == follows.Id).IsEscalated,
                "the escalation never happened, so nothing below measures routing");
            var only = Assert.Single(await svc.LastEscalationDispatch);
            Assert.Equal("PagerDuty", only.Channel);

            var own = SpecialEscalating(Guid.NewGuid().ToString("N"));
            own.PrimaryChannel = "pagerduty";
            own.EscalationChannel = "slack";

            await svc.EvaluateSpecialAlertAsync(own, connection, endpoint, new AlertGlobalDefaults());
            await svc.EvaluateSpecialAlertAsync(own, connection, endpoint, new AlertGlobalDefaults());
            Assert.True(svc.ActiveAlerts.Single(s => s.AlertId == own.Id).IsEscalated);
            var slack = Assert.Single(await svc.LastEscalationDispatch);
            Assert.Equal("Slack", slack.Channel);
        }

        /// <summary>
        /// T8 (I-8, ARW-D8=A). Before this lane a Primary Channel pick was saved and did nothing, so
        /// an upgraded install can carry picks that go live the moment it starts. The engine
        /// announces each one once, at construction: ONE Information line per alert with a
        /// non-blank pick, naming the alert and the pick, and NONE when every pick is blank. The
        /// file here is a real definitions file loaded through the store's own path seam; the last
        /// arm is the shipped catalogue, which carries no pick, so a fresh install says nothing. That
        /// arm reads a COPY in this test's own folder, through the same seam, never the shared
        /// default-path catalogue in the test bin (fix round 1, G-3: read once as empty there).
        /// </summary>
        [Fact]
        public void APickThatGoesLiveOnUpgrade_isAnnouncedAtStartup()
        {
            var withPicks = WriteDefinitions("with-picks.json",
                ("arw_pick_teams", "Pick Teams", "teams"),
                ("arw_pick_pd", "Pick PagerDuty", "  PagerDuty "),
                ("arw_blank", "Blank Pick", null),
                ("arw_whitespace", "Whitespace Pick", "   "));
            var allBlank = WriteDefinitions("all-blank.json",
                ("arw_blank_a", "Blank A", null),
                ("arw_blank_b", "Blank B", ""));

            var log = new CapturingLogger<AlertEvaluationService>();
            using (BuildEngine(log, new AlertDefinitionService(NullLogger<AlertDefinitionService>.Instance, withPicks))) { }
            var announced = Announcements(log);

            Assert.Equal(2, announced.Count);
            Assert.Contains(announced, t => t.Contains("Pick Teams", StringComparison.Ordinal)
                                         && t.Contains("now go to teams, and to email as well when Send email on trigger is ticked; if teams cannot deliver", StringComparison.Ordinal));
            Assert.Contains(announced, t => t.Contains("Pick PagerDuty", StringComparison.Ordinal)
                                         && t.Contains("now go to PagerDuty, and to email as well when Send email on trigger is ticked; if PagerDuty cannot deliver", StringComparison.Ordinal));
            Assert.DoesNotContain(announced, t => t.Contains("Blank Pick", StringComparison.Ordinal)
                                               || t.Contains("Whitespace Pick", StringComparison.Ordinal));

            var quiet = new CapturingLogger<AlertEvaluationService>();
            using (BuildEngine(quiet, new AlertDefinitionService(NullLogger<AlertDefinitionService>.Instance, allBlank))) { }
            Assert.Empty(Announcements(quiet));

            var shipped = new CapturingLogger<AlertEvaluationService>();
            var shippedCopy = Path.Combine(_dir, "shipped-alert-definitions.json");
            File.Copy(ShippedConfig.Path("alert-definitions.json"), shippedCopy);
            var shippedDefinitions = new AlertDefinitionService(NullLogger<AlertDefinitionService>.Instance, shippedCopy);
            Assert.NotEmpty(shippedDefinitions.GetAllAlerts());   // the catalogue loaded, so "none" is evidence
            using (BuildEngine(shipped, shippedDefinitions)) { }
            Assert.Empty(Announcements(shipped));

            static List<string> Announcements(CapturingLogger<AlertEvaluationService> l) =>
                l.At(LogLevel.Information).Where(t => t.Contains("is now honoured", StringComparison.Ordinal)).ToList();
        }

        // -- helpers ----------------------------------------------------------------

        /// <summary>A FIRING notification exactly as the production factory
        /// <c>AlertEvaluationService.BuildFiringNotification</c> shapes one: critical, with the alert's
        /// own email tick carried into SendEmail.</summary>
        private static AlertNotification Firing(bool sendEmail) =>
            AlertEvaluationService.BuildFiringNotification(
                new AlertDefinition { Id = "routing_subject", Name = "Routing Subject (firing)", SendEmail = sendEmail },
                new AlertState { ServerName = "routing-test", Severity = "Critical", Message = "routing test" });

        /// <summary>The special-path fixture, not escalating, so the only dispatch is the fire.</summary>
        private static AlertDefinition SpecialFiring(string suffix)
        {
            var a = SpecialEscalating(suffix);
            a.Id = "primary_channel_" + suffix;
            a.Name = "Primary Channel Subject " + suffix;
            a.Escalate = false;
            return a;
        }

        /// <summary>A standard (query) alert with no hold, so its first breaching value fires.</summary>
        private static AlertDefinition StandardFiring(string suffix) => new()
        {
            Id = "primary_channel_std_" + suffix,
            Name = "Primary Channel Standard Subject " + suffix,
            Enabled = true,
            Severity = "Warning",
            Thresholds = new AlertThresholds { Warning = 10, Critical = 20 },
            Operator = "greater_than",
            Unit = "milliseconds",
            FrequencySeconds = 60,
            Query = "SELECT 1 AS value",
        };

        /// <summary>Writes a definitions file with the given alerts into this test's own folder.</summary>
        private string WriteDefinitions(string name, params (string Id, string Name, string? Pick)[] alerts)
        {
            var file = new AlertDefinitionsFile
            {
                Alerts = alerts.Select(a => new AlertDefinition
                {
                    Id = a.Id,
                    Name = a.Name,
                    PrimaryChannel = a.Pick,
                    QueryMode = "connectivity_check",
                    Operator = "greater_than",
                    Thresholds = new AlertThresholds { Warning = 0 },
                }).ToList(),
            };
            var path = Path.Combine(_dir, name);
            File.WriteAllText(path, System.Text.Json.JsonSerializer.Serialize(file));
            return path;
        }

        /// <summary>An escalation exactly as <c>BuildEscalationNotification</c> shapes one: critical,
        /// and SendEmail left at its default false.</summary>
        private static AlertNotification Escalation() => new()
        {
            AlertName = "[ESCALATED] Routing Subject",
            Metric = "routing_subject",
            Severity = "critical",
            InstanceName = "routing-test",
            Message = "routing test",
            TriggeredAt = DateTime.UtcNow,
        };

        private static AlertDefinition SpecialEscalating(string suffix) => new()
        {
            Id = "esc_channel_" + suffix,
            Name = "Escalation Channel Subject " + suffix,
            QueryMode = "connectivity_check",
            Operator = "greater_than",
            Thresholds = new AlertThresholds { Warning = 0 },
            Severity = "Critical",
            Escalate = true,
            EscalationAfterMinutes = 0,
            EscalationThresholdEvents = 0,
            EscalationWindowMinutes = 0,
        };

        private static (ServerConnection, string) DeadEndpoint()
        {
            const string deadEndpoint = "127.0.0.1,1"; // nothing listens here - refused immediately
            return (new ServerConnection
            {
                Id = Guid.NewGuid().ToString(),
                ServerNames = deadEndpoint,
                UseWindowsAuthentication = true,
                ConnectionTimeout = 2,
                IsEnabled = true,
            }, deadEndpoint);
        }

        private AlertEvaluationService BuildEngine(ILogger<AlertEvaluationService> logger,
                                                   AlertDefinitionService? definitions = null)
            => new(
                logger,
                // Lane service-first-U3: a definitions file of this test's own (absent, so every global default is
                // undecided). The shipped file now turns "email every alert that notifies" on, and whether the test
                // host's bin held a seeded copy depended on test order; the route-on case is EmailRouteTests'.
                definitions ?? new AlertDefinitionService(NullLogger<AlertDefinitionService>.Instance,
                    Path.Combine(_dir, "no-alert-definitions.json")),
                new AlertHistoryService(NullLogger<AlertHistoryService>.Instance),
                new AlertingService(NullLogger<AlertingService>.Instance),
                new ServerConnectionManager(NullLogger<ServerConnectionManager>.Instance),
                new ToastBroadcast(),
                _channels,
                new liveQueriesCacheStore(),
                new InlineOrchestrator(),
                evalFailureStorePath: Path.Combine(_dir, Guid.NewGuid().ToString("N") + ".json"));

        /// <summary>The option values the escalation-channel picker offers, read out of the razor
        /// source. Both pickers on that page are built from the same _enabledChannels list, so this
        /// is the operator's whole vocabulary.</summary>
        private static List<string> PickerChannelKeys()
        {
            var razor = File.ReadAllText(Path.Combine(RepoRoot().FullName, "Pages", "Alerts.razor"));
            return Regex.Matches(razor, "_enabledChannels\\.Add\\(new\\(\\s*\"([^\"]+)\"")
                        .Select(m => m.Groups[1].Value)
                        .Distinct(StringComparer.Ordinal)
                        .ToList();
        }

        private static DirectoryInfo RepoRoot() => RawPassedScan.RepoRoot();

        private static void Repoint(object target, string field, object value)
        {
            var f = target.GetType().GetField(field, BindingFlags.Instance | BindingFlags.NonPublic);
            Assert.NotNull(f);
            f!.SetValue(target, value);
        }

        private static void Invoke(object target, string method)
        {
            var m = target.GetType().GetMethod(method, BindingFlags.Instance | BindingFlags.NonPublic);
            Assert.NotNull(m);
            m!.Invoke(target, null);
        }

        /// <summary>Every channel on, at "info" so nothing is filtered by severity, every hostname
        /// .invalid, and the whole lot answered by the capturing handler before DNS is consulted.</summary>
        private static NotificationChannelConfig AllSevenChannels() => new()
        {
            Smtp = new SmtpChannelConfig
            {
                Enabled = true,
                UseOAuth2 = true,
                TenantId = "contoso.example",
                ClientId = "00000000-0000-0000-0000-000000000001",
                ClientSecret = "not-a-real-secret",
                FromAddress = "alerts@example.invalid",
                ToAddresses = new List<string> { "dba@example.invalid" },
                MinimumSeverity = "info"
            },
            TeamsWebhook = new TeamsWebhookChannelConfig
            {
                Enabled = true,
                WebhookUrl = "https://teams.example.invalid/hook",
                MinimumSeverity = "info"
            },
            Slack = new SlackChannelConfig
            {
                Enabled = true,
                WebhookUrl = "https://slack.example.invalid/hook",
                MinimumSeverity = "info"
            },
            Webhook = new WebhookChannelConfig
            {
                Enabled = true,
                Url = "https://webhook.example.invalid/hook",
                MinimumSeverity = "info"
            },
            PagerDuty = new PagerDutyChannelConfig
            {
                Enabled = true,
                RoutingKey = "not-a-real-routing-key",
                MinimumSeverity = "info"
            },
            ServiceNow = new ServiceNowChannelConfig
            {
                Enabled = true,
                InstanceUrl = "https://snow.example.invalid",
                Username = "svc_sqltriage",
                Password = "not-a-real-password",
                Table = "incident",
                MinimumSeverity = "info"
            },
            WhatsApp = new WhatsAppChannelConfig
            {
                Enabled = true,
                PhoneNumberId = "123456789012345",
                AccessToken = "not-a-real-token",
                RecipientNumbers = new List<string> { "+6421000000" },
                MinimumSeverity = "info"
            }
        };

        /// <summary>Answers every request 200 and records the URL. Nothing reaches the network.</summary>
        private sealed class CapturingHandler : HttpMessageHandler
        {
            private readonly List<string> _urls = new();

            public List<string> Urls { get { lock (_urls) return _urls.ToList(); } }
            public void Reset() { lock (_urls) _urls.Clear(); }

            protected override async Task<HttpResponseMessage> SendAsync(
                HttpRequestMessage request, CancellationToken cancellationToken)
            {
                if (request.Content is not null) await request.Content.ReadAsStringAsync(cancellationToken);
                lock (_urls) _urls.Add(request.RequestUri?.ToString() ?? string.Empty);

                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(
                        "{\"access_token\":\"t\",\"expires_in\":3600,\"result\":{\"sys_id\":\"1\",\"number\":\"INC1\"},\"messages\":[{\"id\":\"m\"}]}",
                        System.Text.Encoding.UTF8, "application/json")
                };
            }
        }

        private sealed class CapturingLogger<T> : ILogger<T>
        {
            private readonly List<(LogLevel Level, string Text)> _lines = new();

            public IDisposable BeginScope<TState>(TState state) where TState : notnull => Scope.Instance;
            public bool IsEnabled(LogLevel logLevel) => true;

            public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
                Func<TState, Exception?, string> formatter)
            {
                lock (_lines) _lines.Add((logLevel, formatter(state, exception)));
            }

            public List<string> At(LogLevel level)
            {
                lock (_lines) return _lines.Where(l => l.Level == level).Select(l => l.Text).ToList();
            }

            private sealed class Scope : IDisposable
            {
                public static readonly Scope Instance = new();
                public void Dispose() { }
            }
        }

        /// <summary>Runs the work inline, exactly as the real orchestrator does on the happy path.</summary>
        private sealed class InlineOrchestrator : IQueryOrchestrator
        {
            public async Task<QueryResult> EnqueueAsync(
                QueryRequest request, QueryPriority priority, CancellationToken cancellationToken = default)
            {
                try
                {
                    await request.Work(cancellationToken);
                    return new QueryResult { QueryId = request.QueryId, Success = true };
                }
                catch (Exception ex)
                {
                    return new QueryResult { QueryId = request.QueryId, Success = false, Exception = ex };
                }
            }

            public Task<OrchestratorHealth> GetHealthAsync(CancellationToken cancellationToken = default)
                => Task.FromResult(new OrchestratorHealth());
            public Task<OrchestratorMetrics> GetMetricsAsync(CancellationToken cancellationToken = default)
                => Task.FromResult(new OrchestratorMetrics());
            public void UpdateLimits(int globalConcurrency, int perServerConcurrency) { }
            public void Start() { }
            public Task StopAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
        }
    }
}
