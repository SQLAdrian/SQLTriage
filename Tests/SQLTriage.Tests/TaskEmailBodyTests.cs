/* In the name of God, the Merciful, the Compassionate */

// -- A3, a scheduled task's email reads like a task report (lane bundle-alert-channels-and-sealed-secrets) ---------------
//
// THE INVARIANT. A completed scheduled task's note (ScheduledTaskEngine.BuildTaskCompletionNotification, the ONLY producer
// of AlertNotification.TaskRun) renders as a task report on every surface, in Adrian's layout (W2, widget 2026-11-13, "Own
// task layout"): subject "Scheduled task: {task} completed on {server}" ("... completed" with no server), a neutral header
// "Scheduled task completed", and the rows Task, Server, Rows returned, Duration ("{s:F1} s"), Completed (UTC)
// ("yyyy-MM-dd HH:mm:ss"), Machine, every value HTML-encoded, an empty server reading "not recorded". No Severity, Metric,
// Current Value, Threshold or Hit Count. Teams and Slack show exactly those six facts. An ALERT note renders exactly as
// before, through the operator's (possibly customised) email template.
//
// WHAT IS REAL HERE. The production note, through the methods the engine calls (SendTaskEmailAsync for the email,
// DispatchAsync for the other channels), captured on the wire: the Graph transport through the service's own HttpClient
// repointed at a capturing handler, and the SMTP transport through MailKit against a one-message SMTP listener on
// loopback. Nothing leaves the box. RED on the base: A3-1 printed the alert template's Current Value row.
// MUTANT M-A3: route a task note back to the alert template (RenderEmail) -> A3-1 RED.

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Reflection;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging.Abstractions;
using MimeKit;
using SQLTriage.Data;
using SQLTriage.Data.Models;
using SQLTriage.Data.Services;
using Xunit;

namespace SQLTriage.Tests
{
    public sealed class TaskEmailBodyTests : IDisposable
    {
        // This file's OWN copies of W2's words (the product literals are compared against them, never against themselves).
        private const string Header = "Scheduled task completed";
        private const string NoServer = "not recorded";
        private static readonly string[] SixLabels = { "Task", "Server", "Rows returned", "Duration", "Completed (UTC)", "Machine" };
        private static readonly string[] AlertOnlyRows = { "Severity", "Metric", "Current Value", "Threshold", "Hit Count" };

        private readonly string _dir;
        private readonly AlertTemplateService _templates;
        private readonly NotificationChannelService _channels;
        private readonly CapturingHandler _handler = new();

        public TaskEmailBodyTests()
        {
            _dir = Path.Combine(Path.GetTempPath(), "a3-task-email-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(_dir);
            _templates = new AlertTemplateService(NullLogger<AlertTemplateService>.Instance, Path.Combine(_dir, "alert-templates.json"));
            _channels = new NotificationChannelService(NullLogger<NotificationChannelService>.Instance, _templates);
            Repoint(_channels, "_configFilePath", Path.Combine(_dir, "notification-channels.json"));
            Invoke(_channels, "LoadConfig");
            Repoint(_channels, "_httpClient", new HttpClient(_handler));
        }

        public void Dispose()
        {
            try { if (Directory.Exists(_dir)) Directory.Delete(_dir, recursive: true); } catch { /* best effort */ }
        }

        // ── shapes (producer: ScheduledTaskEngine.BuildTaskCompletionNotification) ─────────────────────────────────────

        private static AlertNotification TaskNote(string taskName = "nightly-query", string? server = "srv-test", int rows = 12, double seconds = 3.4)
            => ScheduledTaskEngine.BuildTaskCompletionNotification(taskName, "task-1", server!, rows, seconds);

        /// <summary>An ALERT note as the engine's firing path shapes one (reading, threshold, hit count, a fixed instant).</summary>
        private static AlertNotification AlertNote() => new()
        {
            AlertName = "Buffer Cache Hit Ratio", Metric = "buffer_cache_hit", CurrentValue = 97.5, ThresholdValue = 99,
            BasisKind = "FixedThreshold", HitCount = 3, Severity = "warning", Message = "Buffer cache hit ratio is below the threshold.",
            InstanceName = @".\NEW2022", TriggeredAt = new DateTime(2026, 11, 13, 6, 17, 39, DateTimeKind.Utc), SendEmail = true,
        };

        private static SmtpChannelConfig GraphSmtp() => new()
        {
            Enabled = true, UseOAuth2 = true, TenantId = "contoso.example", ClientId = "00000000-0000-0000-0000-000000000001",
            ClientSecret = "not-a-real-secret", FromAddress = "alerts@example.invalid", ToAddresses = new List<string> { "dba@example.invalid" },
            MinimumSeverity = "info",
        };

        // ── the email, Graph transport ───────────────────────────────────────────────────────────────────────────

        private async Task<(string Subject, string Html)> TaskEmailViaGraphAsync(AlertNotification note)
        {
            Assert.Equal(StoreWriteOutcome.Saved, _channels.UpdateConfig(new NotificationChannelConfig { Smtp = GraphSmtp() }));
            var r = await _channels.SendTaskEmailAsync(note);
            Assert.NotNull(r);
            Assert.True(r!.Success, "send failed: " + r.Detail);
            return SentMail();
        }

        private (string Subject, string Html) SentMail()
        {
            using var doc = JsonDocument.Parse(_handler.Single("/sendMail"));
            var message = doc.RootElement.GetProperty("message");
            return (message.GetProperty("subject").GetString()!, message.GetProperty("body").GetProperty("content").GetString()!);
        }

        /// <summary>The (label, value) rows of a two-cell table, in order.</summary>
        private static List<(string Label, string Value)> Rows(string html)
            => Regex.Matches(html, @"<tr><td[^>]*>([^<]*)</td>\s*<td[^>]*>([^<]*)</td></tr>")
                .Select(m => (m.Groups[1].Value.Trim(), m.Groups[2].Value.Trim())).ToList();

        private static void AssertTaskBody(string html, string task, string server, string rows, string duration, DateTime from, DateTime to)
        {
            var got = Rows(html);
            Assert.Equal(SixLabels, got.Select(r => r.Label).ToArray());
            Assert.Equal(WebUtility.HtmlEncode(task), got[0].Value);
            Assert.Equal(WebUtility.HtmlEncode(server), got[1].Value);
            Assert.Equal(rows, got[2].Value);
            Assert.Equal(duration, got[3].Value);
            var completed = DateTime.ParseExact(got[4].Value, "yyyy-MM-dd HH:mm:ss", System.Globalization.CultureInfo.InvariantCulture);
            Assert.InRange(completed, from.AddSeconds(-1), to.AddSeconds(1));
            Assert.Equal(WebUtility.HtmlEncode(Environment.MachineName), got[5].Value);
            Assert.All(got, r => Assert.False(string.IsNullOrWhiteSpace(r.Value), r.Label + " is a blank cell"));

            Assert.Contains(Header, html);
            Assert.DoesNotContain("[INFO]", html);
            foreach (var label in AlertOnlyRows) Assert.DoesNotContain(">" + label + "<", html);
            Assert.DoesNotContain("not measured", html);
        }

        [Fact]
        public async Task A3_1_aTickedTaskEmail_isTheTaskReport_notTheAlertTemplate()
        {
            var from = DateTime.UtcNow;
            var note = TaskNote();
            var to = DateTime.UtcNow;
            var (subject, html) = await TaskEmailViaGraphAsync(note);

            Assert.Equal("Scheduled task: nightly-query completed on srv-test", subject);
            AssertTaskBody(html, "nightly-query", "srv-test", "12", "3.4 s", from, to);
        }

        [Fact]
        public async Task A3_2_zeroRows_printsZero_notNotMeasured()
        {
            var from = DateTime.UtcNow;
            var (_, html) = await TaskEmailViaGraphAsync(TaskNote(rows: 0, seconds: 0.04));
            AssertTaskBody(html, "nightly-query", "srv-test", "0", "0.0 s", from, DateTime.UtcNow);
        }

        [Theory]
        [InlineData(null)]
        [InlineData("")]
        [InlineData("   ")]
        public async Task A3_3_noServer_saysNotRecorded_andTheSubjectNamesNoServer(string? server)
        {
            var from = DateTime.UtcNow;
            var (subject, html) = await TaskEmailViaGraphAsync(TaskNote(server: server));
            Assert.Equal("Scheduled task: nightly-query completed", subject);
            AssertTaskBody(html, "nightly-query", NoServer, "12", "3.4 s", from, DateTime.UtcNow);
        }

        [Fact]
        public async Task EveryValueIsHtmlEncoded()
        {
            var from = DateTime.UtcNow;
            var (_, html) = await TaskEmailViaGraphAsync(TaskNote(taskName: "Q1 <b>&\"x\"", server: @"SRV<1>\SQL"));
            Assert.DoesNotContain("<b>", html);
            AssertTaskBody(html, "Q1 <b>&\"x\"", @"SRV<1>\SQL", "12", "3.4 s", from, DateTime.UtcNow);
        }

        // ── the email, SMTP transport (MailKit against a one-message listener on loopback) ─────────────────────────

        [Fact]
        public async Task A3_1_theSmtpTransport_sendsTheSameTaskReport()
        {
            var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            try
            {
                var port = ((IPEndPoint)listener.LocalEndpoint).Port;
                var captured = CaptureOneMessageAsync(listener);
                Assert.Equal(StoreWriteOutcome.Saved, _channels.UpdateConfig(new NotificationChannelConfig
                {
                    Smtp = new SmtpChannelConfig
                    {
                        Enabled = true, UseOAuth2 = false, Host = "127.0.0.1", Port = port, UseTls = false,
                        FromAddress = "alerts@example.invalid", ToAddresses = new List<string> { "dba@example.invalid" }, MinimumSeverity = "info",
                    },
                }));

                var from = DateTime.UtcNow;
                var r = await _channels.SendTaskEmailAsync(TaskNote());
                Assert.True(r!.Success, "SMTP send failed: " + r.Detail);
                var raw = await captured.WaitAsync(TimeSpan.FromSeconds(20));

                using var message = MimeMessage.Load(new MemoryStream(Encoding.Latin1.GetBytes(raw)));
                Assert.Equal("Scheduled task: nightly-query completed on srv-test", message.Subject);
                AssertTaskBody(message.HtmlBody, "nightly-query", "srv-test", "12", "3.4 s", from, DateTime.UtcNow);
            }
            finally { listener.Stop(); }
        }

        /// <summary>Speaks just enough SMTP for one MailKit message with no TLS and no auth; returns the DATA, unstuffed.</summary>
        private static async Task<string> CaptureOneMessageAsync(TcpListener listener)
        {
            using var client = await listener.AcceptTcpClientAsync();
            using var stream = client.GetStream();
            var reader = new StreamReader(stream, Encoding.Latin1);
            var writer = new StreamWriter(stream, Encoding.Latin1) { NewLine = "\r\n", AutoFlush = true };
            await writer.WriteLineAsync("220 a3.invalid ESMTP");
            var data = new StringBuilder();
            while (await reader.ReadLineAsync() is { } line)
            {
                var verb = line.Length >= 4 ? line[..4].ToUpperInvariant() : line.ToUpperInvariant();
                if (verb == "DATA")
                {
                    await writer.WriteLineAsync("354 end with <CRLF>.<CRLF>");
                    while (await reader.ReadLineAsync() is { } body && body != ".")
                        data.Append(body.StartsWith("..", StringComparison.Ordinal) ? body[1..] : body).Append("\r\n");
                    await writer.WriteLineAsync("250 queued");
                }
                else if (verb == "QUIT") { await writer.WriteLineAsync("221 bye"); break; }
                else if (verb == "EHLO" || verb == "HELO") await writer.WriteLineAsync("250 a3.invalid");
                else await writer.WriteLineAsync("250 ok");
            }
            return data.ToString();
        }

        // ── an ALERT note is untouched (A3-4 green on the base AND the tip; A3-5) ──────────────────────────────────

        [Fact]
        public async Task A3_4_anAlertNote_rendersTheShippedTemplate_exactly()
        {
            Assert.Equal(StoreWriteOutcome.Saved, _channels.UpdateConfig(new NotificationChannelConfig { Smtp = GraphSmtp() }));
            var note = AlertNote();
            await _channels.DispatchAsync(note);
            var (subject, html) = SentMail();

            var shipped = new AlertTemplateConfig().Email;
            Assert.Equal(AlertTemplateService.Render(shipped.Subject, note), subject);
            Assert.Equal(AlertTemplateService.Render(shipped.Body, note), html);
            Assert.Contains("Current Value", html);          // the alert's own rows, so the equality above is the alert template
        }

        [Fact]
        public async Task A3_5_aCustomisedAlertTemplate_rendersForAnAlert_andNeverForATask()
        {
            var custom = new AlertTemplateConfig();
            custom.Email.Subject = "CUSTOM {{alert_name}}";
            custom.Email.Body = "<p>CUSTOM BODY {{metric}}</p>";
            _templates.Update(custom);
            Assert.Equal(StoreWriteOutcome.Saved, _channels.UpdateConfig(new NotificationChannelConfig { Smtp = GraphSmtp() }));

            await _channels.DispatchAsync(AlertNote());
            var (alertSubject, alertHtml) = SentMail();
            Assert.Equal("CUSTOM Buffer Cache Hit Ratio", alertSubject);
            Assert.Equal("<p>CUSTOM BODY buffer_cache_hit</p>", alertHtml);

            _handler.Clear();
            var r = await _channels.SendTaskEmailAsync(TaskNote());
            Assert.True(r!.Success, r.Detail);
            var (taskSubject, taskHtml) = SentMail();
            Assert.Equal("Scheduled task: nightly-query completed on srv-test", taskSubject);
            Assert.DoesNotContain("CUSTOM", taskHtml);
            Assert.Equal(SixLabels, Rows(taskHtml).Select(x => x.Label).ToArray());
        }

        // ── Teams and Slack: exactly the six task facts ──────────────────────────────────────────────────────────

        private async Task DispatchToTeamsAndSlackAsync(AlertNotification note)
        {
            Assert.Equal(StoreWriteOutcome.Saved, _channels.UpdateConfig(new NotificationChannelConfig
            {
                TeamsWebhook = new TeamsWebhookChannelConfig { Enabled = true, WebhookUrl = "https://a3-teams.example.invalid/hook", MinimumSeverity = "info" },
                Slack = new SlackChannelConfig { Enabled = true, WebhookUrl = "https://a3-slack.example.invalid/hook", MinimumSeverity = "info" },
            }));
            var results = await _channels.DispatchAsync(note);
            Assert.Equal(2, results.Count);
            Assert.All(results, x => Assert.True(x.Success, x.Channel + ": " + x.Detail));
        }

        private static List<(string Title, string Value)> Facts(JsonElement array)
            => array.EnumerateArray().Select(f => (f.GetProperty("title").GetString()!, f.GetProperty("value").GetString()!)).ToList();

        [Fact]
        public async Task A3_1_teamsAndSlack_showExactlyTheSixTaskFacts()
        {
            await DispatchToTeamsAndSlackAsync(TaskNote());

            using var teams = JsonDocument.Parse(_handler.Single("a3-teams"));
            var body = teams.RootElement.GetProperty("attachments")[0].GetProperty("content").GetProperty("body");
            Assert.Equal("Scheduled task: nightly-query completed on srv-test", body[0].GetProperty("text").GetString());
            var teamsFacts = Facts(body[1].GetProperty("facts"));
            Assert.Equal(SixLabels, teamsFacts.Select(f => f.Title).ToArray());
            Assert.Equal(new[] { "nightly-query", "srv-test", "12", "3.4 s" }, teamsFacts.Take(4).Select(f => f.Value).ToArray());

            using var slack = JsonDocument.Parse(_handler.Single("a3-slack"));
            var attachment = slack.RootElement.GetProperty("attachments")[0];
            Assert.Equal("Scheduled task: nightly-query completed on srv-test", attachment.GetProperty("title").GetString());
            var slackFields = Facts(attachment.GetProperty("fields"));
            Assert.Equal(SixLabels, slackFields.Select(f => f.Title).ToArray());
            Assert.Equal(teamsFacts, slackFields);

            foreach (var payload in new[] { _handler.Single("a3-teams"), _handler.Single("a3-slack") })
            {
                Assert.DoesNotContain("[INFO]", payload);
                foreach (var label in AlertOnlyRows.Append("Value")) Assert.DoesNotContain("\"" + label + "\"", payload);
            }
        }

        [Fact]
        public async Task A3_2_and_A3_3_teamsSaysZeroRows_andNotRecordedForNoServer()
        {
            await DispatchToTeamsAndSlackAsync(TaskNote(server: null, rows: 0));
            using var teams = JsonDocument.Parse(_handler.Single("a3-teams"));
            var body = teams.RootElement.GetProperty("attachments")[0].GetProperty("content").GetProperty("body");
            Assert.Equal("Scheduled task: nightly-query completed", body[0].GetProperty("text").GetString());
            var facts = Facts(body[1].GetProperty("facts"));
            Assert.Equal(NoServer, facts[1].Value);
            Assert.Equal("0", facts[2].Value);
        }

        [Fact]
        public async Task A3_4_anAlertNote_keepsItsTeamsAndSlackFacts()
        {
            var note = AlertNote();
            await DispatchToTeamsAndSlackAsync(note);
            using var teams = JsonDocument.Parse(_handler.Single("a3-teams"));
            var facts = Facts(teams.RootElement.GetProperty("attachments")[0].GetProperty("content").GetProperty("body")[1].GetProperty("facts"));
            Assert.Equal(new[] { "Instance", "Metric", "Current Value", "Threshold", "Severity", "Time (UTC)", "Machine" }, facts.Select(f => f.Title).ToArray());
            using var slack = JsonDocument.Parse(_handler.Single("a3-slack"));
            Assert.Equal(new[] { "Metric", "Value", "Threshold", "Machine" },
                Facts(slack.RootElement.GetProperty("attachments")[0].GetProperty("fields")).Select(f => f.Title).ToArray());
        }

        // ── harness ──────────────────────────────────────────────────────────────────────────────────────────────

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

        /// <summary>Answers the Graph token request with a token and every other request 200, recording each URL and body.
        /// Nothing reaches the network.</summary>
        private sealed class CapturingHandler : HttpMessageHandler
        {
            private readonly List<(string Url, string Body)> _requests = new();

            public void Clear() { lock (_requests) _requests.Clear(); }

            public string Single(string urlFragment)
            {
                lock (_requests)
                {
                    var hits = _requests.Where(r => r.Url.Contains(urlFragment, StringComparison.OrdinalIgnoreCase)).ToList();
                    Assert.True(hits.Count == 1, $"expected one request to {urlFragment}; saw: {string.Join(", ", _requests.Select(r => r.Url))}");
                    return hits[0].Body;
                }
            }

            protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            {
                var url = request.RequestUri!.ToString();
                if (url.Contains("/oauth2/v2.0/token", StringComparison.OrdinalIgnoreCase))
                    return new HttpResponseMessage(HttpStatusCode.OK)
                    {
                        Content = new StringContent("{\"access_token\":\"test-token\",\"expires_in\":3600}", Encoding.UTF8, "application/json"),
                    };
                var body = request.Content is null ? string.Empty : await request.Content.ReadAsStringAsync(cancellationToken);
                lock (_requests) _requests.Add((url, body));
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("{}", Encoding.UTF8, "application/json") };
            }
        }
    }
}
