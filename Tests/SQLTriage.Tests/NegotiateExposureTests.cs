/* In the name of God, the Merciful, the Compassionate */

// ── SB-03: Negotiate, registered for the local-administrator proof, does not answer the network ─────
//
// Lane service-first-u8-stage4, stage 4a (C12). Every shipped host now registers Negotiate, Windows
// sign-in on or off, because the local-administrator proof is a Windows sign-in on this machine. Its
// handler answers ANY request carrying `Authorization: Negotiate|NTLM` inside UseAuthentication, on
// every path. With Windows sign-in OFF, a network caller's token gets 401 with NO WWW-Authenticate and
// never reaches the handler. Table 3.3 plus the pipeline, over a real socket: the LAN origin is this
// machine's own non-loopback IPv4, and the loopback row is the positive control that proves the
// handler WOULD have answered (so the absence on the LAN row is the gate's doing).

using System;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using SQLTriage.Data.Models;
using SQLTriage.Data.Services;
using Xunit;

namespace SQLTriage.Tests
{
    public sealed class NegotiateExposureTests
    {
        /// <summary>An NTLM NEGOTIATE_MESSAGE (type 1). Carries no credential; it asks the server for a challenge.</summary>
        private const string NtlmType1 = "TlRMTVNTUAABAAAAB4IIogAAAAAAAAAAAAAAAAAAAAAKAGFKAAAADw==";

        [Fact]
        public void Allowed_matches_the_table()
        {
            Assert.False(NegotiateExposure.Allowed(windowsEnabled: false, loopback: false));
            Assert.True(NegotiateExposure.Allowed(windowsEnabled: false, loopback: true));
            Assert.True(NegotiateExposure.Allowed(windowsEnabled: true, loopback: false));
            Assert.True(NegotiateExposure.Allowed(windowsEnabled: true, loopback: true));
        }

        [Fact]
        public void Only_a_windows_token_header_is_gated()
        {
            Assert.True(NegotiateExposure.CarriesWindowsToken("Negotiate " + NtlmType1));
            Assert.True(NegotiateExposure.CarriesWindowsToken("negotiate abc"));
            Assert.True(NegotiateExposure.CarriesWindowsToken("NTLM " + NtlmType1));
            Assert.True(NegotiateExposure.CarriesWindowsToken("ntlm abc"));
            Assert.False(NegotiateExposure.CarriesWindowsToken(null));
            Assert.False(NegotiateExposure.CarriesWindowsToken(""));
            Assert.False(NegotiateExposure.CarriesWindowsToken("Negotiate"));      // no token: nothing for the handler
            Assert.False(NegotiateExposure.CarriesWindowsToken("Bearer abc"));
            Assert.False(NegotiateExposure.CarriesWindowsToken("Basic abc"));
        }

        /// <summary>
        /// Fix-1, gate G1-07 (mutation GM08), SB-30: Negotiate cannot ride HTTP/2, so the HTTPS listener is
        /// pinned to HTTP/1.1 whenever Negotiate is registered: Windows sign-in on, OR the local-administrator
        /// proof on (every shipped browser host). Only both off leaves the listener's protocols untouched.
        /// The ListenOptions comes from Kestrel's own Listen, which runs the configure callback at once.
        /// </summary>
        [Theory]
        [InlineData(false, false, false)]
        [InlineData(false, true, true)]
        [InlineData(true, false, true)]
        [InlineData(true, true, true)]
        public void Https_listener_is_pinned_to_http1_whenever_Negotiate_is_registered(bool windowsEnabled, bool loopbackAdminProof, bool pinned)
        {
            var config = new RbacConfig();
            config.Windows.Enabled = windowsEnabled;

            ListenOptions? seen = null;
            HttpProtocols before = default;
            new KestrelServerOptions().Listen(IPAddress.Loopback, 0, o =>
            {
                before = o.Protocols;
                SqlTriageAuth.ApplyNegotiateProtocolConstraint(o, config, loopbackAdminProof);
                seen = o;
            });

            Assert.NotNull(seen);
            Assert.NotEqual(HttpProtocols.Http1, before);                 // not vacuous: the default carries HTTP/2
            Assert.Equal(pinned ? HttpProtocols.Http1 : before, seen!.Protocols);
        }

        private static HttpRequestMessage WithToken(string path, string scheme)
        {
            var request = new HttpRequestMessage(HttpMethod.Get, path);
            request.Headers.TryAddWithoutValidation("Authorization", scheme + " " + NtlmType1);
            return request;
        }

        [Fact]
        public async Task A_network_windows_token_is_refused_before_the_handler_while_windows_sign_in_is_off()
        {
            if (!OperatingSystem.IsWindows()) return;

            await using var host = await InteractiveAppAdmissionHost.StartForHostAsync(HostEnvironmentInfo.HeadlessService);

            foreach (var scheme in new[] { "Negotiate", "NTLM" })
            {
                using var lan = InteractiveAppAdmissionHost.AnonymousClient(host.NonLoopbackBase);
                using var refused = await lan.SendAsync(WithToken("/auth/login", scheme));
                Assert.Equal(HttpStatusCode.Unauthorized, refused.StatusCode);
                Assert.False(refused.Headers.WwwAuthenticate.Any(),
                    $"{scheme}: the Negotiate handler answered a network caller: " + string.Join(" | ", refused.Headers.WwwAuthenticate));
            }

            // A request with no Windows token is untouched: the sign-in page renders.
            using (var plainLan = InteractiveAppAdmissionHost.AnonymousClient(host.NonLoopbackBase))
            using (var page = await plainLan.GetAsync("/auth/login"))
                Assert.Equal(HttpStatusCode.OK, page.StatusCode);

            // POSITIVE CONTROL: the same token from loopback reaches the handler, which answers with a
            // Negotiate continuation. Without this row the LAN assertion could pass because the handler
            // simply never runs on this host.
            using var loopback = InteractiveAppAdmissionHost.AnonymousClient(host.LoopbackBase);
            using var answered = await loopback.SendAsync(WithToken("/auth/login", "Negotiate"));
            Assert.Equal(HttpStatusCode.Unauthorized, answered.StatusCode);
            Assert.Contains(answered.Headers.WwwAuthenticate, h => string.Equals(h.Scheme, "Negotiate", StringComparison.OrdinalIgnoreCase));
        }
    }
}
