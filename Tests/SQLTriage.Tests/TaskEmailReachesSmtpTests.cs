/* In the name of God, the Merciful, the Compassionate */

// -- task-email-never-reaches-smtp (2026-10-21) ---------------------------------------------------------------------
//
// box is ticked emails the SMTP channel's recipients on every run whose query completes, whenever SMTP is switched on,
// whatever SMTP's MinimumSeverity. I2: SMTP off records exactly one delivery issue, the Adrian-approved I2 text, never a
// plain Success. I3: a failed send keeps today's "Email: <Channel>: <Detail>" entry. I4: the shared dispatcher still
// carries the note to the other channels and never to SMTP, so SMTP is not sent twice. I5: EmailSent means an EMAIL was
// sent; a Teams success no longer lights it.
//
// STAGE 1 measured the premise (RED by design at dev bfbe6d49: DispatchAsync admits SMTP only through EmailWanted and the
// task note is info with SendEmail unset). Its RED test is retired: its claim is now T1's, at the method the engine calls
// (NotificationChannelService.SendTaskEmailAsync). The wiring (only ScheduledTaskEngine.ExecuteOnServerAsync sends and
// judges) is NotifyPolicyCensusTests.Item8_TheTaskEmailIsSentAndJudgedOnlyByTheEngine. The engine's use of the judged
// result is read, not run: ExecuteOnServerAsync needs live SQL.
//
// HARNESS. The shape of EscalationChannelRoutingTests: every hostname .invalid, SMTP via UseOAuth2 (Graph over the
// service's HttpClient) and that HttpClient repointed at a capturing handler that answers 200 before DNS is consulted.
// Nothing leaves the box.

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Reflection;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging.Abstractions;
using SQLTriage.Data;
using SQLTriage.Data.Models;
using SQLTriage.Data.Services;
using Xunit;
using Xunit.Abstractions;

namespace SQLTriage.Tests
{
    public sealed class TaskEmailReachesSmtpTests : IDisposable
    {
        // The I2 text, this file's OWN copy (critic C4): the product literal is compared against it, never against itself.
        private const string SmtpOffIssue = "Email: not sent. The email (SMTP) channel is switched off in Notification Channels.";

        private readonly ITestOutputHelper _out;
        private readonly string _dir;
        private readonly NotificationChannelService _channels;
        private readonly CapturingHandler _handler = new();

        public TaskEmailReachesSmtpTests(ITestOutputHelper output)
        {
            _out = output;
            _dir = Path.Combine(Path.GetTempPath(), "task-email-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(_dir);
            var templates = new AlertTemplateService(NullLogger<AlertTemplateService>.Instance,
                Path.Combine(_dir, "alert-templates.json"));
            _channels = new NotificationChannelService(NullLogger<NotificationChannelService>.Instance, templates);
            Repoint(_channels, "_configFilePath", Path.Combine(_dir, "notification-channels.json"));
            Invoke(_channels, "LoadConfig");
            Repoint(_channels, "_httpClient", new HttpClient(_handler));
        }

        public void Dispose()
        {
            try { if (Directory.Exists(_dir)) Directory.Delete(_dir, recursive: true); } catch { /* best effort */ }
        }

        private static AlertNotification TaskNotification() =>
            ScheduledTaskEngine.BuildTaskCompletionNotification("nightly-query", "task-1", "srv-test", 3, 0.5);

        /// <summary>T1 (I1). SMTP on at its DEFAULT minimum severity (warning) and at critical: the production task note,
        /// an info note, still reaches SMTP through the method the engine calls. Exactly one Graph sendMail request; the
        /// delivery-health map records it. The rendered subject and body go to the test output (critic C7).</summary>
        [Fact]
        public Task T1_aTickedTaskNote_reachesSmtp_atTheDefaultMinimumSeverity() => ReachesSmtpAt(null);

        /// <summary>T1 (I1), the strictest setting: SMTP at critical still takes the ticked info note.</summary>
        [Fact]
        public Task T1_aTickedTaskNote_reachesSmtp_atCritical() => ReachesSmtpAt("critical");

        private async Task ReachesSmtpAt(string? minimumSeverity)
        {
            var min = minimumSeverity ?? new SmtpChannelConfig().MinimumSeverity;
            if (minimumSeverity == null) Assert.Equal("warning", min);
            Assert.Equal(StoreWriteOutcome.Saved, _channels.UpdateConfig(SmtpOnly(min)));

            var r = await _channels.SendTaskEmailAsync(TaskNotification());

            Assert.NotNull(r);
            Assert.Equal(ChannelNames.Smtp, r!.Channel);
            Assert.Equal("SMTP", r.Channel);
            Assert.True(r.Success, "SMTP send failed: " + r.Detail);

            var sends = _handler.Requests.Where(q => q.Uri.EndsWith("/sendMail", StringComparison.Ordinal)).ToList();
            Assert.Equal(new[] { true }, sends.Select(q =>
                q.Uri.StartsWith("https://graph.microsoft.com/v1.0/users/", StringComparison.Ordinal)).ToArray());
            Assert.Contains(_channels.DeliveryHealth, h => h.Channel == ChannelNames.Smtp && h.LastSuccess);

            using var doc = JsonDocument.Parse(sends[0].Body);
            var message = doc.RootElement.GetProperty("message");
            _out.WriteLine("SUBJECT: " + message.GetProperty("subject").GetString());
            _out.WriteLine("BODY-HTML-BEGIN");
            _out.WriteLine(message.GetProperty("body").GetProperty("content").GetString());
            _out.WriteLine("BODY-HTML-END");
        }

        /// <summary>T2 (I2). SMTP switched off: no send, null back, and the judge records exactly the I2 text.</summary>
        [Fact]
        public async Task T2_smtpOff_sendsNothing_andRecordsExactlyTheI2Text()
        {
            var cfg = SmtpOnly("info");
            cfg.Smtp.Enabled = false;
            Assert.Equal(StoreWriteOutcome.Saved, _channels.UpdateConfig(cfg));

            Assert.Null(await _channels.SendTaskEmailAsync(TaskNotification()));
            Assert.Empty(_handler.Requests);

            var judged = ScheduledTaskEngine.JudgeTaskEmail(Array.Empty<ChannelDispatchResult>(), null);
            Assert.False(judged.EmailSent);
            Assert.Equal(new[] { SmtpOffIssue }, judged.Issues);
        }

        /// <summary>T3 (I3, critic C5). A failed SMTP send keeps today's shape; with a channel failure too it is ONE
        /// entry, channel results then SMTP; and SMTP off after a channel failure is [the failure entry, the I2 text].</summary>
        [Fact]
        public void T3_failuresKeepTodaysShape_channelsThenSmtp_andI2Last()
        {
            var smtpFail = new ChannelDispatchResult("SMTP", false, "x");
            var teamsFail = new ChannelDispatchResult("Teams", false, "t");

            Assert.Equal(new[] { "Email: SMTP: x" },
                ScheduledTaskEngine.JudgeTaskEmail(Array.Empty<ChannelDispatchResult>(), smtpFail).Issues);
            Assert.Equal(new[] { "Email: Teams: t; SMTP: x" },
                ScheduledTaskEngine.JudgeTaskEmail(new[] { teamsFail }, smtpFail).Issues);
            Assert.Equal(new[] { "Email: Teams: t", SmtpOffIssue },
                ScheduledTaskEngine.JudgeTaskEmail(new[] { teamsFail }, null).Issues);
        }

        /// <summary>T4 (I5). EmailSent is the SMTP result alone: a Teams success with SMTP off is NOT an email.</summary>
        [Fact]
        public void T4_emailSent_isTheSmtpResultAlone()
        {
            var teamsOk = new ChannelDispatchResult("Teams", true, "Sent.");
            var both = ScheduledTaskEngine.JudgeTaskEmail(new[] { teamsOk }, new ChannelDispatchResult("SMTP", true, "Sent to a"));
            Assert.True(both.EmailSent);
            Assert.Empty(both.Issues);

            var teamsOnly = ScheduledTaskEngine.JudgeTaskEmail(new[] { teamsOk }, null);
            Assert.False(teamsOnly.EmailSent);
            Assert.Equal(new[] { SmtpOffIssue }, teamsOnly.Issues);
        }

        /// <summary>T5 (I4). The shared dispatcher, every channel on at info: the production task note reaches the other
        /// channels and NOT SMTP, so the engine's separate SMTP send is never a second one.</summary>
        [Fact]
        public async Task T5_theDispatcher_carriesTheTaskNoteToOtherChannels_neverToSmtp()
        {
            Assert.Equal(StoreWriteOutcome.Saved, _channels.UpdateConfig(AllChannelsAtInfo()));
            var results = await _channels.DispatchAsync(TaskNotification());
            Assert.Contains(results, r => r.Channel == ChannelNames.Teams);
            Assert.DoesNotContain(results, r => r.Channel == ChannelNames.Smtp);
        }

        /// <summary>CONTROL (stage 1, kept). The instrument can display a positive: with SMTP on at info, a task-shaped
        /// note that asks for email IS taken by SMTP at the dispatcher. Without this, T5's absence proves nothing.</summary>
        [Fact]
        public async Task Instrument_smtpOnAtInfo_takesATaskNotificationThatAsksForEmail()
        {
            Assert.Equal(StoreWriteOutcome.Saved, _channels.UpdateConfig(SmtpOnly("info")));
            var n = TaskNotification();
            n.SendEmail = true;
            var results = await _channels.DispatchAsync(n);
            Assert.Contains(results, r => r.Channel == ChannelNames.Smtp);
        }

        private static SmtpChannelConfig Smtp(string minimumSeverity) => new()
        {
            Enabled = true,
            UseOAuth2 = true,
            TenantId = "contoso.example",
            ClientId = "00000000-0000-0000-0000-000000000001",
            ClientSecret = "not-a-real-secret",
            FromAddress = "alerts@example.invalid",
            ToAddresses = new List<string> { "dba@example.invalid" },
            MinimumSeverity = minimumSeverity
        };

        private static NotificationChannelConfig SmtpOnly(string minimumSeverity) => new() { Smtp = Smtp(minimumSeverity) };

        private static NotificationChannelConfig AllChannelsAtInfo() => new()
        {
            Smtp = Smtp("info"),
            TeamsWebhook = new TeamsWebhookChannelConfig { Enabled = true, WebhookUrl = "https://teams.example.invalid/hook", MinimumSeverity = "info" },
            Slack = new SlackChannelConfig { Enabled = true, WebhookUrl = "https://slack.example.invalid/hook", MinimumSeverity = "info" },
            Webhook = new WebhookChannelConfig { Enabled = true, Url = "https://webhook.example.invalid/hook", MinimumSeverity = "info" },
            PagerDuty = new PagerDutyChannelConfig { Enabled = true, RoutingKey = "not-a-real-routing-key", MinimumSeverity = "info" },
            ServiceNow = new ServiceNowChannelConfig
            {
                Enabled = true, InstanceUrl = "https://snow.example.invalid", Username = "svc_sqltriage",
                Password = "not-a-real-password", Table = "incident", MinimumSeverity = "info"
            },
            WhatsApp = new WhatsAppChannelConfig
            {
                Enabled = true, PhoneNumberId = "123456789012345", AccessToken = "not-a-real-token",
                RecipientNumbers = new List<string> { "+6421000000" }, MinimumSeverity = "info"
            }
        };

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

        /// <summary>Answers every request 200 before DNS is consulted, recording each URI and body. Nothing reaches the network.</summary>
        private sealed class CapturingHandler : HttpMessageHandler
        {
            private readonly List<(string Uri, string Body)> _requests = new();

            public List<(string Uri, string Body)> Requests { get { lock (_requests) return _requests.ToList(); } }

            protected override async Task<HttpResponseMessage> SendAsync(
                HttpRequestMessage request, CancellationToken cancellationToken)
            {
                var body = request.Content is null ? string.Empty : await request.Content.ReadAsStringAsync(cancellationToken);
                lock (_requests) _requests.Add((request.RequestUri?.ToString() ?? string.Empty, body));
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(
                        "{\"access_token\":\"t\",\"expires_in\":3600,\"result\":{\"sys_id\":\"1\",\"number\":\"INC1\"},\"messages\":[{\"id\":\"m\"}]}",
                        System.Text.Encoding.UTF8, "application/json")
                };
            }
        }
    }
}
