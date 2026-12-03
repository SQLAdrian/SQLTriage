/* In the name of God, the Merciful, the Compassionate */

// ── INV-8f: a password travels only over HTTPS or loopback (lane service-first-u8, C7.2) ────────────
//
// LocalPasswordTransport.Allowed is the one decision. The /auth/local endpoint asks it FIRST, before
// the form is read, and the sign-in page asks it before rendering a password form. These rows drive
// the decision table exhaustively, the shipped endpoint over a real socket from this machine's own
// LAN address (a genuinely non-loopback connection, ruling R16), and the shipped page renderer.

using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Text.Json;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using SQLTriage.Data.Models;
using SQLTriage.Data.Services;
using Xunit;

namespace SQLTriage.Tests
{
    public sealed class LocalPasswordTransportTests : IDisposable
    {
        private readonly List<string> _dirs = new();

        public void Dispose()
        {
            foreach (var d in _dirs)
            {
                try { if (Directory.Exists(d)) Directory.Delete(d, recursive: true); } catch { }
            }
        }

        // ── The decision, all four cases ──────────────────────────────────────────────────────────────

        [Theory]
        [InlineData(false, false, false)]   // plain HTTP from the network: refused
        [InlineData(true, false, true)]     // HTTPS from the network
        [InlineData(false, true, true)]     // plain HTTP on the box
        [InlineData(true, true, true)]      // HTTPS on the box
        public void The_decision_table(bool isHttps, bool loopback, bool expected)
            => Assert.Equal(expected, LocalPasswordTransport.Allowed(isHttps, loopback));

        // ── The endpoint, over a real socket ──────────────────────────────────────────────────────────

        private static RbacConfig LocalPasswordOn()
        {
            var config = new RbacConfig();
            config.LocalPassword.Enabled = true;
            return config;
        }

        private static FormUrlEncodedContent APasswordForm() => new(new Dictionary<string, string>
        {
            ["username"] = "someone",
            ["password"] = "not-a-real-password",
        });

        /// <summary>
        /// A network caller on plain HTTP is redirected with error=https_required. The loopback control on
        /// the same host reaches the NEXT check (no antiforgery token: error=expired), so the refusal is
        /// the transport decision and not a host that refuses everyone.
        /// </summary>
        [Fact]
        public async Task The_local_endpoint_refuses_http_from_the_lan()
        {
            await using var host = await ApiSurfaceHost.StartAsync(config: LocalPasswordOn());

            using var lan = ApiSurfaceHost.Client(host.NonLoopbackBase);
            using var refused = await lan.PostAsync("/auth/local", APasswordForm());
            Assert.Equal(HttpStatusCode.Redirect, refused.StatusCode);
            Assert.Equal("/auth/login?error=https_required", refused.Headers.Location?.OriginalString);

            using var onBox = ApiSurfaceHost.Client(host.LoopbackBase);
            using var control = await onBox.PostAsync("/auth/local", APasswordForm());
            Assert.Equal(HttpStatusCode.Redirect, control.StatusCode);
            Assert.Equal("/auth/login?error=expired", control.Headers.Location?.OriginalString);
        }

        /// <summary>
        /// Gate 1 G1-11: a LAN caller on plain HTTP that SAYS it is HTTPS (<c>X-Forwarded-Proto: https</c>) is still
        /// refused. The transport decision reads the socket, never a header the caller writes.
        /// </summary>
        [Fact]
        public async Task A_forwarded_proto_header_from_the_lan_is_still_refused()
        {
            await using var host = await ApiSurfaceHost.StartAsync(config: LocalPasswordOn());

            using var lan = ApiSurfaceHost.Client(host.NonLoopbackBase);
            using var request = new HttpRequestMessage(HttpMethod.Post, "/auth/local") { Content = APasswordForm() };
            request.Headers.TryAddWithoutValidation("X-Forwarded-Proto", "https");
            using var refused = await lan.SendAsync(request);
            Assert.Equal(HttpStatusCode.Redirect, refused.StatusCode);
            Assert.Equal("/auth/login?error=https_required", refused.Headers.Location?.OriginalString);
        }

        /// <summary>
        /// "Before any form read": a body that cannot be parsed as a form (multipart with no boundary)
        /// still gets the clean refusal from the network, because nothing reads it first.
        /// </summary>
        [Fact]
        public async Task The_refusal_comes_before_the_form_is_read()
        {
            await using var host = await ApiSurfaceHost.StartAsync(config: LocalPasswordOn());

            using var lan = ApiSurfaceHost.Client(host.NonLoopbackBase);
            using var content = new ByteArrayContent(new byte[] { 1, 2, 3 });
            content.Headers.TryAddWithoutValidation("Content-Type", "multipart/form-data");
            using var refused = await lan.PostAsync("/auth/local", content);

            Assert.Equal(HttpStatusCode.Redirect, refused.StatusCode);
            Assert.Equal("/auth/login?error=https_required", refused.Headers.Location?.OriginalString);
        }

        // ── The sign-in page ──────────────────────────────────────────────────────────────────────────

        private RbacService RbacWithLocalPassword()
        {
            var dir = Path.Combine(Path.GetTempPath(), "_sqlt_u8_lpt_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(dir);
            _dirs.Add(dir);
            var configPath = Path.Combine(dir, "rbac-config.json");
            File.WriteAllText(configPath, JsonSerializer.Serialize(LocalPasswordOn()));
            return new RbacService(NullLogger<RbacService>.Instance, configPath, Path.Combine(dir, "rbac-users.json"));
        }

        // U8 4b: the link needs the MEASURED state (HttpsState Live), not just a configured port; a host
        // with no listener measured is Absent. Unknown and an unregistered WebListenerInfo are
        // HttpsListenerStateTests' rows.
        private static HttpContext Ctx(bool https, IPAddress remote, WebListenerInfo? listener = null)
        {
            var ctx = new DefaultHttpContext();
            ctx.Request.Scheme = https ? "https" : "http";
            ctx.Request.Host = new HostString("sqltriage.example", 5150);
            ctx.Connection.RemoteIpAddress = remote;
            if (listener != null)
                ctx.RequestServices = new ServiceCollection().AddSingleton(listener).BuildServiceProvider();
            return ctx;
        }

        private static readonly IPAddress Lan = IPAddress.Parse("192.168.10.32");

        [Fact]
        public void A_lan_caller_on_http_gets_no_password_form_and_a_link_to_https()
        {
            var html = SqlTriageAuth.RenderLoginPage(
                Ctx(https: false, Lan, new WebListenerInfo { HttpPort = 5150, HttpsPort = 5151, HttpsState = HttpsListenerState.Live }),
                RbacWithLocalPassword(), null);

            Assert.DoesNotContain("type='password'", html, StringComparison.Ordinal);
            Assert.DoesNotContain("action='/auth/local'", html, StringComparison.Ordinal);
            Assert.Contains("href='https://sqltriage.example:5151/auth/login'", html, StringComparison.Ordinal);
        }

        [Fact]
        public void A_lan_caller_on_http_with_no_https_listener_is_told_so()
        {
            var html = SqlTriageAuth.RenderLoginPage(
                Ctx(https: false, Lan, new WebListenerInfo { HttpPort = 5150, HttpsState = HttpsListenerState.Absent }),
                RbacWithLocalPassword(), null);

            Assert.DoesNotContain("type='password'", html, StringComparison.Ordinal);
            Assert.Contains("Password sign-in needs HTTPS, which is not running on this server.", html, StringComparison.Ordinal);
        }

        [Theory]
        [InlineData(true, "192.168.10.32")]    // HTTPS from the network
        [InlineData(false, "127.0.0.1")]       // plain HTTP on the box
        [InlineData(false, "::ffff:127.0.0.1")] // the same, as a dual-stack listener reports it
        public void The_form_renders_over_https_or_on_the_box(bool https, string remote)
        {
            var html = SqlTriageAuth.RenderLoginPage(Ctx(https, IPAddress.Parse(remote)), RbacWithLocalPassword(), null);

            Assert.Contains("action='/auth/local'", html, StringComparison.Ordinal);
            Assert.Contains("type='password'", html, StringComparison.Ordinal);
        }
    }
}
