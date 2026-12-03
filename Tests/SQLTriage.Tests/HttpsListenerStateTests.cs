/* In the name of God, the Merciful, the Compassionate */

// ── INV-8n's input: HTTPS is MEASURED Live, on both hosts (lane service-first-u8-stage4b, B1) ───────────
//
// WebListenerInfo.HttpsState is written Live by ONE method, SelfSignedTlsCertificate.MeasureHttps, and only
// after a real TLS handshake against the bound listener served the expected thumbprint. The probe dials the
// address the listener is BOUND to (SB-12): a listener on one LAN address is not reachable on 127.0.0.1, so a
// probe that always dialled loopback would call a live listener dead. The LAN row below stands a real TLS
// listener on this machine's own LAN address ONLY. Readers: the sign-in page (AppendHttpsRequired: Live ->
// link, Absent -> not running, Unknown -> reload), ServerModeService.ComposeHttpsUrls (null unless Live).
// Desktop server mode's own call site (Absent before Build when HTTPS is off; the probe in Task.Run after
// StartAsync) is read, not run here: ServerModeService needs the WPF container.

using System;
using System.IO;
using System.Net;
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
    public sealed class HttpsListenerStateTests : IDisposable
    {
        private readonly System.Collections.Generic.List<string> _dirs = new();

        public void Dispose()
        {
            foreach (var d in _dirs)
            {
                try { if (Directory.Exists(d)) Directory.Delete(d, recursive: true); } catch { }
            }
        }

        // ── The state itself ────────────────────────────────────────────────────────────────────────────

        [Fact]
        public void A_fresh_listener_info_is_Unknown_and_not_live()
        {
            var info = new WebListenerInfo { HttpPort = 5150, HttpsPort = 5151 };
            Assert.Equal(HttpsListenerState.Unknown, info.HttpsState);
            Assert.False(info.IsHttpsLive);
        }

        [Theory]
        [InlineData(HttpsListenerState.Live, 5151, true)]
        [InlineData(HttpsListenerState.Live, null, false)]      // Live with nothing to send a caller to is not Live
        [InlineData(HttpsListenerState.Absent, 5151, false)]
        [InlineData(HttpsListenerState.Unknown, 5151, false)]
        public void Live_means_measured_live_and_a_port(HttpsListenerState state, int? port, bool live)
            => Assert.Equal(live, new WebListenerInfo { HttpPort = 5150, HttpsPort = port, HttpsState = state }.IsHttpsLive);

        // ── Which address the probe dials (SB-12) ───────────────────────────────────────────────────────

        [Fact]
        public void The_probe_dials_the_bound_address()
        {
            Assert.Equal(IPAddress.Loopback, SelfSignedTlsCertificate.ProbeAddressFor(null));
            Assert.Equal(IPAddress.Loopback, SelfSignedTlsCertificate.ProbeAddressFor(IPAddress.Any));
            Assert.Equal(IPAddress.IPv6Loopback, SelfSignedTlsCertificate.ProbeAddressFor(IPAddress.IPv6Any));
            Assert.Equal(IPAddress.Loopback, SelfSignedTlsCertificate.ProbeAddressFor(IPAddress.Loopback));
            var lan = IPAddress.Parse("192.168.10.32");
            Assert.Equal(lan, SelfSignedTlsCertificate.ProbeAddressFor(lan));
        }

        /// <summary>
        /// THE LAN-IP BIND ROW. A real TLS listener on this machine's LAN address only, as ServiceBindAddress=&lt;LAN IP&gt;
        /// binds it: the shipped measurement through ProbeAddressFor is Live; the same listener dialled on loopback
        /// is not reachable (the control: a loopback-only probe would have called it dead).
        /// </summary>
        [Fact]
        public async Task A_listener_bound_to_one_lan_address_is_measured_live()
        {
            var lan = InteractiveAppAdmissionHost.FindNonLoopbackIPv4();
            using var cert = SelfSignedTlsCertificate.CreateVerified("SQLTriage HttpsState Test", out var certDetail);
            Assert.True(cert != null, "precondition: a verified certificate (" + certDetail + ")");
            await using var listener = new WindowsServiceHttpsClaimTests.TlsListener(cert!, lan);

            var info = new WebListenerInfo { HttpPort = 1, HttpsPort = listener.Port };
            var live = SelfSignedTlsCertificate.MeasureHttps(info, SelfSignedTlsCertificate.ProbeAddressFor(lan), cert, out var probe);

            Assert.True(live, "the LAN-bound listener must be measured Live: " + probe);
            Assert.Equal(HttpsListenerState.Live, info.HttpsState);
            Assert.True(info.IsHttpsLive);

            Assert.False(SelfSignedTlsCertificate.EndpointServesTls(IPAddress.Loopback, listener.Port, cert!, out var control),
                "control: the listener is bound to " + lan + " only, so loopback must not reach it (" + control + ")");
        }

        [Fact]
        public void No_bound_certificate_or_no_port_is_Absent()
        {
            var noCert = new WebListenerInfo { HttpPort = 1, HttpsPort = 5 };
            Assert.False(SelfSignedTlsCertificate.MeasureHttps(noCert, IPAddress.Loopback, null, out _));
            Assert.Equal(HttpsListenerState.Absent, noCert.HttpsState);

            using var cert = SelfSignedTlsCertificate.Create("SQLTriage HttpsState Test");
            var noPort = new WebListenerInfo { HttpPort = 1 };
            Assert.False(SelfSignedTlsCertificate.MeasureHttps(noPort, IPAddress.Loopback, cert, out _));
            Assert.Equal(HttpsListenerState.Absent, noPort.HttpsState);
        }

        [Fact]
        public void A_dead_https_port_is_measured_Absent()
        {
            var probe = new System.Net.Sockets.TcpListener(IPAddress.Loopback, 0);
            probe.Start();
            var port = ((IPEndPoint)probe.LocalEndpoint).Port;
            probe.Stop();   // nothing listens there now

            using var cert = SelfSignedTlsCertificate.Create("SQLTriage HttpsState Test");
            var info = new WebListenerInfo { HttpPort = 1, HttpsPort = port, HttpsState = HttpsListenerState.Live };
            Assert.False(SelfSignedTlsCertificate.MeasureHttps(info, IPAddress.Loopback, cert, out _));
            Assert.Equal(HttpsListenerState.Absent, info.HttpsState);
        }

        // ── Readers: the sign-in page (stage 1's AppendHttpsRequired) ──────────────────────────────────

        private RbacService RbacWithLocalPassword()
        {
            var dir = Path.Combine(Path.GetTempPath(), "_sqlt_u8_hls_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(dir);
            _dirs.Add(dir);
            var config = new RbacConfig();
            config.LocalPassword.Enabled = true;
            var configPath = Path.Combine(dir, "rbac-config.json");
            File.WriteAllText(configPath, JsonSerializer.Serialize(config));
            return new RbacService(NullLogger<RbacService>.Instance, configPath, Path.Combine(dir, "rbac-users.json"));
        }

        private string LanLoginPage(WebListenerInfo? info)
        {
            var ctx = new DefaultHttpContext();
            ctx.Request.Scheme = "http";
            ctx.Request.Host = new HostString("sqltriage.example", 5150);
            ctx.Connection.RemoteIpAddress = IPAddress.Parse("192.168.10.32");
            if (info != null) ctx.RequestServices = new ServiceCollection().AddSingleton(info).BuildServiceProvider();
            return SqlTriageAuth.RenderLoginPage(ctx, RbacWithLocalPassword(), null);
        }

        private const string Link = "href='https://sqltriage.example:5151/auth/login'";
        private const string NotRunning = "Password sign-in needs HTTPS, which is not running on this server.";
        private const string NotYet = "Password sign-in needs HTTPS, which this server has not yet confirmed is running. Reload this page in a few seconds.";

        [Fact]
        public void Live_links_to_https()
        {
            var html = LanLoginPage(new WebListenerInfo { HttpPort = 5150, HttpsPort = 5151, HttpsState = HttpsListenerState.Live });
            Assert.Contains(Link, html, StringComparison.Ordinal);
            Assert.DoesNotContain("type='password'", html, StringComparison.Ordinal);
        }

        [Fact]
        public void A_configured_port_that_measured_Absent_is_not_running_and_has_no_link()
        {
            var html = LanLoginPage(new WebListenerInfo { HttpPort = 5150, HttpsPort = 5151, HttpsState = HttpsListenerState.Absent });
            Assert.Contains(NotRunning, html, StringComparison.Ordinal);
            Assert.DoesNotContain("href='https://", html, StringComparison.Ordinal);
        }

        [Fact]
        public void Unknown_says_not_yet_confirmed_and_has_no_link()
        {
            var html = LanLoginPage(new WebListenerInfo { HttpPort = 5150, HttpsPort = 5151 });
            Assert.Contains(NotYet, html, StringComparison.Ordinal);
            Assert.DoesNotContain("href='https://", html, StringComparison.Ordinal);
        }

        [Fact]
        public void A_host_without_listener_info_reads_as_Unknown()
        {
            var html = LanLoginPage(null);
            Assert.Contains(NotYet, html, StringComparison.Ordinal);
        }

        // ── The OAuth callback notice (C4B-11 twin, orchestrator addendum) ──

        [Theory]
        [InlineData(false, true, true, true, null)]                 // not Live: nothing to say
        [InlineData(true, false, true, true, null)]                 // Live, setting OFF: LAN stays on http, nothing to say
        [InlineData(true, true, false, false, null)]                // Live and required, no usable provider
        [InlineData(true, true, true, false, "Google")]
        [InlineData(true, true, false, true, "Microsoft")]
        [InlineData(true, true, true, true, "Google and Microsoft")]
        public void OAuth_callback_notice_matches_the_table(bool live, bool require, bool google, bool microsoft, string? expected)
            => Assert.Equal(expected, SqlTriageAuth.OAuthProvidersNeedingHttpsCallback(live, require, google, microsoft));

        // ── Readers: the addresses ServerModeService publishes (SC-11) ─────────────────────────────────

        [Theory]
        [InlineData(HttpsListenerState.Live, 5151, true)]
        [InlineData(HttpsListenerState.Unknown, 5151, false)]
        [InlineData(HttpsListenerState.Absent, 5151, false)]
        [InlineData(HttpsListenerState.Live, null, false)]
        public void Https_addresses_are_published_only_while_live(HttpsListenerState state, int? port, bool published)
        {
            var (local, lan) = ServerModeService.ComposeHttpsUrls(
                new WebListenerInfo { HttpPort = 5150, HttpsPort = port, HttpsState = state }, "SQLBOX");
            if (published)
            {
                Assert.Equal("https://localhost:5151", local);
                Assert.Equal(ServerModeService.ComposeLanUrl("https", "SQLBOX", 5151), lan);
            }
            else
            {
                Assert.Null(local);
                Assert.Null(lan);
            }
        }
    }
}
