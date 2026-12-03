/* In the name of God, the Merciful, the Compassionate */

#nullable enable

// ── INV-LE, the channel half (lane bundle-lan-error-text, M3, 2026-10-26) ─────────────────────────────────────────
//
// A remote channel's response body never reaches ChannelDispatchResult.Detail, a channel test result or a thrown
// message (fix round 2, R2-2): those carry the status form only. The body goes to the LOG only, through
// ChannelErrorText.Body: configured secrets removed, SAS redacted, capped at 200 characters plus "...".
//
// Behaviour, through the REAL NotificationChannelService over a fake HTTP handler (its HttpClient field repointed, as
// ChannelPayloadReachCensusTests does): a 5,000-character error body that echoes the configured secret leaves the
// dispatch result as exactly "HTTP 500" (or the channel's status sentence) and reaches the log capped, without the
// secret. ChannelBodyCensusTests is the structural half.

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Reflection;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using SQLTriage.Data;
using SQLTriage.Data.Models;
using SQLTriage.Data.Services;
using Xunit;
using Xunit.Abstractions;

namespace SQLTriage.Tests
{
    public sealed class ChannelErrorTextTests : IDisposable
    {
        private const string ClientSecret = "CLIENT-SECRET-lan-error-text-9f3a";
        private const string WebhookKey = "WEBHOOK-KEY-lan-error-text-77c1";
        private const string WebhookUrl = "https://hooks.example.invalid/services/T000/" + WebhookKey + "?code=" + WebhookKey + "Q";
        private const string SnowPassword = "SNOW-PASSWORD-lan-error-text-12ab";

        private readonly ITestOutputHelper _out;
        private readonly string _dir;
        private readonly EchoHandler _handler = new();
        private readonly NotificationChannelService _svc;
        private readonly SqldbaUploadTestKit.RecordingLogger<NotificationChannelService> _log = new();

        public ChannelErrorTextTests(ITestOutputHelper output)
        {
            _out = output;
            _dir = Path.Combine(Path.GetTempPath(), "chan-errtext-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(_dir);
            var templates = new AlertTemplateService(NullLogger<AlertTemplateService>.Instance, Path.Combine(_dir, "alert-templates.json"));
            _svc = new NotificationChannelService(_log, templates);
            Repoint(_svc, "_configFilePath", Path.Combine(_dir, "notification-channels.json"));
            typeof(NotificationChannelService).GetMethod("LoadConfig", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(_svc, null);
            Repoint(_svc, "_httpClient", new HttpClient(_handler));
        }

        public void Dispose()
        {
            try { if (Directory.Exists(_dir)) Directory.Delete(_dir, recursive: true); } catch { /* best effort */ }
        }

        private static void Repoint(object target, string field, object value)
        {
            var f = target.GetType().GetField(field, BindingFlags.Instance | BindingFlags.NonPublic);
            Assert.NotNull(f);
            f!.SetValue(target, value);
        }

        private static AlertNotification Firing() => new()
        {
            AlertName = "lan-error-text probe", Metric = "probe", Severity = "critical", Message = "probe",
            InstanceName = ".\\NEW2022", TriggeredAt = new DateTime(2026, 10, 26, 7, 0, 0, DateTimeKind.Utc), SendEmail = true,
        };

        /// <summary>A body of 5,000 characters that quotes the secret near its start, middle and end.</summary>
        private static string Echo(string secret)
            => ("{\"error\":\"echo " + secret + "\",\"pad\":\"" + new string('p', 2400) + secret + new string('q', 2400) + "\"}")
                .PadRight(5000 - secret.Length, 'z') + secret;

        /// <summary>
        /// R2-2: client-visible text is EXACTLY the status form; the body reaches the log only, capped (at most 203
        /// characters after the log line's own prefix) and without any configured secret.
        /// </summary>
        private void AssertStatusOnlyAndLogged(string detail, string expected, params string[] secrets)
        {
            detail.Should().Be(expected, "a remote error body never reaches client-visible text (R2-2)");
            var logged = _log.Entries.Select(e => e.Message).Where(l => l.Contains("echo ", StringComparison.Ordinal)).ToList();
            foreach (var l in logged) _out.WriteLine("log: " + l);
            logged.Should().NotBeEmpty("the body goes to the log, through ChannelErrorText.Body");
            foreach (var l in logged)
            {
                foreach (var secret in secrets) l.Should().NotContain(secret);
                l.Length.Should().BeLessOrEqualTo(120 + ChannelErrorText.MaxChars + 3, "the logged body is capped");
            }
        }


        [Fact]
        public void Body_removes_each_configured_secret_redacts_SAS_and_caps()
        {
            var body = Echo(ClientSecret) + " sig=abc123";
            body.Length.Should().BeGreaterOrEqualTo(5000);
            var safe = ChannelErrorText.Body(body, new[] { ClientSecret, null, "" });
            safe.Should().NotContain(ClientSecret).And.EndWith("...");
            safe.Length.Should().Be(ChannelErrorText.MaxChars + 3);
            ChannelErrorText.Body("x sig=abc123", null).Should().Be("x sig=REDACTED");
            ChannelErrorText.Body(null, null).Should().BeEmpty();
            ChannelErrorText.Body("hook " + WebhookUrl + " failed", ChannelErrorText.UrlSecrets(WebhookUrl)).Should().NotContain(WebhookKey);
        }

        [Fact]
        public async Task A_Graph_token_failure_echoing_the_client_secret_reaches_the_dispatch_result_as_its_status_only()
        {
            _svc.UpdateConfig(new NotificationChannelConfig
            {
                Smtp = new SmtpChannelConfig
                {
                    Enabled = true, UseOAuth2 = true, TenantId = "contoso.example", ClientId = "00000000-0000-0000-0000-000000000001",
                    ClientSecret = ClientSecret, FromAddress = "alerts@example.invalid",
                    ToAddresses = new List<string> { "dba@example.invalid" }, MinimumSeverity = "info",
                },
            }).Should().Be(StoreWriteOutcome.Saved);
            _handler.TokenStatus = HttpStatusCode.InternalServerError;
            _handler.TokenBody = Echo(ClientSecret);

            var results = await _svc.DispatchAsync(Firing());
            var smtp = results.Single(r => r.Channel == ChannelNames.Smtp);
            _out.WriteLine(smtp.Detail);
            smtp.Success.Should().BeFalse();
            AssertStatusOnlyAndLogged(smtp.Detail, "Token request failed 500", ClientSecret);
        }

        [Fact]
        public async Task A_Graph_sendMail_failure_echoing_the_bearer_token_and_secret_shows_its_status_only_and_logs_the_body_without_them()
        {
            _svc.UpdateConfig(new NotificationChannelConfig
            {
                Smtp = new SmtpChannelConfig
                {
                    Enabled = true, UseOAuth2 = true, TenantId = "contoso.example", ClientId = "00000000-0000-0000-0000-000000000001",
                    ClientSecret = ClientSecret, FromAddress = "alerts@example.invalid",
                    ToAddresses = new List<string> { "dba@example.invalid" }, MinimumSeverity = "info",
                },
            }).Should().Be(StoreWriteOutcome.Saved);
            _handler.SendStatus = HttpStatusCode.InternalServerError;
            _handler.SendBody = Echo(EchoHandler.Token + " " + ClientSecret);

            var results = await _svc.DispatchAsync(Firing());
            var smtp = results.Single(r => r.Channel == ChannelNames.Smtp);
            _out.WriteLine(smtp.Detail);
            AssertStatusOnlyAndLogged(smtp.Detail, "Graph API returned 500", ClientSecret, EchoHandler.Token);
        }

        [Fact]
        public async Task A_webhook_failure_echoing_its_own_url_shows_its_status_only_and_logs_the_body_without_it()
        {
            _svc.UpdateConfig(new NotificationChannelConfig
            {
                Webhook = new WebhookChannelConfig { Enabled = true, Url = WebhookUrl, MinimumSeverity = "info" },
                TeamsWebhook = new TeamsWebhookChannelConfig { Enabled = true, WebhookUrl = WebhookUrl, MinimumSeverity = "info" },
            }).Should().Be(StoreWriteOutcome.Saved);
            _handler.SendStatus = HttpStatusCode.InternalServerError;
            _handler.SendBody = Echo(WebhookUrl);

            var results = await _svc.DispatchAsync(Firing());
            foreach (var r in results.Where(r => r.Channel is ChannelNames.Webhook or ChannelNames.Teams))
            {
                _out.WriteLine(r.Channel + ": " + r.Detail);
                AssertStatusOnlyAndLogged(r.Detail, "HTTP 500", WebhookUrl, WebhookKey);
            }
            results.Should().Contain(r => r.Channel == ChannelNames.Webhook).And.Contain(r => r.Channel == ChannelNames.Teams);
        }

        [Fact]
        public async Task A_webhook_success_detail_names_the_host_not_the_url()
        {
            _svc.UpdateConfig(new NotificationChannelConfig
            {
                Webhook = new WebhookChannelConfig { Enabled = true, Url = WebhookUrl, MinimumSeverity = "info" },
            }).Should().Be(StoreWriteOutcome.Saved);
            var results = await _svc.DispatchAsync(Firing());
            var hook = results.Single(r => r.Channel == ChannelNames.Webhook);
            hook.Success.Should().BeTrue();
            hook.Detail.Should().Be("Sent to hooks.example.invalid");
        }

        [Fact]
        public async Task A_ServiceNow_test_failure_echoing_the_password_shows_its_status_only_and_logs_the_body_without_it()
        {
            _svc.UpdateConfig(new NotificationChannelConfig
            {
                ServiceNow = new ServiceNowChannelConfig
                {
                    Enabled = true, InstanceUrl = "https://snow.example.invalid", Username = "svc_sqltriage", Password = SnowPassword,
                    Table = "incident", MinimumSeverity = "info",
                },
            }).Should().Be(StoreWriteOutcome.Saved);
            _handler.SendStatus = HttpStatusCode.Unauthorized;
            _handler.SendBody = Echo("svc_sqltriage:" + SnowPassword);

            var (ok, message) = await _svc.TestServiceNowAsync();
            _out.WriteLine(message);
            ok.Should().BeFalse();
            AssertStatusOnlyAndLogged(message, "ServiceNow returned 401", SnowPassword);
        }

        /// <summary>Answers the Graph token endpoint and every other request with the configured status and body.</summary>
        private sealed class EchoHandler : HttpMessageHandler
        {
            public const string Token = "BEARER-TOKEN-lan-error-text-5d5d";
            public HttpStatusCode TokenStatus { get; set; } = HttpStatusCode.OK;
            public string? TokenBody { get; set; }
            public HttpStatusCode SendStatus { get; set; } = HttpStatusCode.OK;
            public string SendBody { get; set; } = "{}";

            protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            {
                var url = request.RequestUri!.ToString();
                if (url.Contains("/oauth2/v2.0/token", StringComparison.OrdinalIgnoreCase))
                    return Task.FromResult(new HttpResponseMessage(TokenStatus)
                    {
                        Content = new StringContent(TokenBody ?? "{\"access_token\":\"" + Token + "\",\"expires_in\":3600}", Encoding.UTF8, "application/json"),
                    });
                return Task.FromResult(new HttpResponseMessage(SendStatus) { Content = new StringContent(SendBody, Encoding.UTF8, "application/json") });
            }
        }
    }
}
