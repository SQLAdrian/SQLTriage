/* In the name of God, the Merciful, the Compassionate */

// ── INV-8h on the service host: loopback alone is not admitted to the bootstrap hatch ───────────────
//
// Lane service-first-u8-stage4, stage 4a (C12). The shipped front door and auth pipeline over a real
// socket (InteractiveAppAdmissionHost), with the service host's flags (HostEnvironmentInfo.HeadlessService)
// on an unconfigured install. The proof is minted through the shipped LocalAdministratorProof.MintAsync on
// the shipped scheme (a test-only /auth path stands in for the Windows sign-in; the probe is
// LocalAdministratorProofTests' job and the challenge outcomes are CompleteWindowsSignInTests').

using System;
using System.Net;
using System.Net.Http;
using System.Threading.Tasks;
using SQLTriage.Data.Services;
using Xunit;

namespace SQLTriage.Tests
{
    public sealed class ServiceHostLoopbackAdminTests
    {
        private static HttpRequestMessage Navigation(string path)
        {
            var request = new HttpRequestMessage(HttpMethod.Get, path);
            request.Headers.TryAddWithoutValidation("Accept", "text/html,application/xhtml+xml");
            return request;
        }

        [Fact]
        public async Task Loopback_without_the_proof_is_sent_to_sign_in_and_with_it_is_admitted()
        {
            await using var host = await InteractiveAppAdmissionHost.StartForHostAsync(HostEnvironmentInfo.HeadlessService);

            using (var anonymous = InteractiveAppAdmissionHost.AnonymousClient(host.LoopbackBase))
            {
                using var refused = await anonymous.SendAsync(Navigation("/"));
                Assert.Equal(HttpStatusCode.Redirect, refused.StatusCode);
                Assert.Equal(InteractiveAppAdmission.SignInPath + "?error=" + InteractiveAppAdmission.SignInRequiredError,
                    refused.Headers.Location?.OriginalString);

                // The circuit is refused too, not only the document.
                using var circuit = await anonymous.PostAsync("/_blazor/negotiate", new StringContent(""));
                Assert.Equal(HttpStatusCode.Unauthorized, circuit.StatusCode);
            }

            using var admin = InteractiveAppAdmissionHost.CookieClient(host.LoopbackBase);
            using (var minted = await admin.GetAsync(InteractiveAppAdmissionHost.TestProofPath))
                Assert.Equal(HttpStatusCode.OK, minted.StatusCode);

            using var admitted = await admin.SendAsync(Navigation("/"));
            Assert.Equal(HttpStatusCode.OK, admitted.StatusCode);
            Assert.Contains(InteractiveAppAdmissionHost.InteractiveAppMarker, await admitted.Content.ReadAsStringAsync(), StringComparison.Ordinal);
        }

        /// <summary>The flag decides: the test-only model with no requirement admits loopback as before.</summary>
        [Fact]
        public async Task The_host_flag_decides_and_the_test_only_model_admits_bare_loopback()
        {
            await using var host = await InteractiveAppAdmissionHost.StartForHostAsync(HostEnvironmentInfo.BrowserHosted);
            using var anonymous = InteractiveAppAdmissionHost.AnonymousClient(host.LoopbackBase);
            using var admitted = await anonymous.SendAsync(Navigation("/"));
            Assert.Equal(HttpStatusCode.OK, admitted.StatusCode);
        }

        /// <summary>A proof is not a network credential: from the LAN the same cookie admits nothing.</summary>
        [Fact]
        public async Task A_proof_does_not_admit_a_network_caller()
        {
            await using var host = await InteractiveAppAdmissionHost.StartForHostAsync(HostEnvironmentInfo.HeadlessService);

            using var lan = InteractiveAppAdmissionHost.CookieClient(host.NonLoopbackBase);
            using (var minted = await lan.GetAsync(InteractiveAppAdmissionHost.TestProofPath))
                Assert.Equal(HttpStatusCode.OK, minted.StatusCode);

            using var refused = await lan.SendAsync(Navigation("/"));
            Assert.Equal(HttpStatusCode.Redirect, refused.StatusCode);
        }

        /// <summary>The sign-in page offers the administrators' Windows sign-in on this machine only, with Windows sign-in off.</summary>
        [Fact]
        public async Task The_sign_in_page_offers_the_local_administrator_sign_in_on_loopback_only()
        {
            const string Link = "Sign in with Windows (this computer's administrators)";
            await using var host = await InteractiveAppAdmissionHost.StartForHostAsync(HostEnvironmentInfo.HeadlessService);

            using var local = InteractiveAppAdmissionHost.AnonymousClient(host.LoopbackBase);
            var localPage = WebUtility.HtmlDecode(await local.GetStringAsync("/auth/login"));
            Assert.Contains(Link, localPage, StringComparison.Ordinal);
            Assert.Contains("href='/auth/challenge/windows'", localPage, StringComparison.Ordinal);

            using var lan = InteractiveAppAdmissionHost.AnonymousClient(host.NonLoopbackBase);
            var lanPage = WebUtility.HtmlDecode(await lan.GetStringAsync("/auth/login"));
            Assert.DoesNotContain(Link, lanPage, StringComparison.Ordinal);

            // From the network the challenge is Disabled (Windows sign-in is off): no Negotiate, no proof.
            using var challenge = await lan.GetAsync("/auth/challenge/windows");
            Assert.Equal(HttpStatusCode.Redirect, challenge.StatusCode);
            Assert.Equal("/auth/login?error=windows_disabled", challenge.Headers.Location?.OriginalString);

            // The two refusal texts render (SB-10).
            var svc = WebUtility.HtmlDecode(await local.GetStringAsync("/auth/login?error=not_local_admin"));
            Assert.Contains("Only members of this computer's Administrators group can manage SQLTriage from this machine", svc, StringComparison.Ordinal);
            var desk = WebUtility.HtmlDecode(await local.GetStringAsync("/auth/login?error=not_local_admin_desktop"));
            Assert.Contains("use the SQLTriage window instead", desk, StringComparison.Ordinal);
        }
    }
}
