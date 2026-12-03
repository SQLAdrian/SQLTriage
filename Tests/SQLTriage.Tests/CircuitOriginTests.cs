/* In the name of God, the Merciful, the Compassionate */

// ── INV-8i on the Blazor circuit (lane service-first-u8-stage4b, B6, B-25) ───────────────────────────────────
//
// Table 3.8 through the SHIPPED front door (InteractiveAppAdmissionHost composes UseSqlTriageFrontDoor and
// UseSqlTriageAuth, and maps stand-ins for both halves of the circuit): (path under /_blazor, same-origin?) ->
// (T, F) 403 "Cross-origin connection refused."; (T, T) pass; (F, any) pass. Driven from loopback, where the
// test-only BrowserHosted model admits, so a pass reaches the circuit stand-in and shows its marker.

using System;
using System.Net;
using System.Net.Http;
using System.Threading.Tasks;
using Xunit;

namespace SQLTriage.Tests
{
    public sealed class CircuitOriginTests
    {
        private const string Refusal = "Cross-origin connection refused.";

        private static async Task<(HttpStatusCode Status, string Body)> SendAsync(
            InteractiveAppAdmissionHost host, HttpMethod method, string path, string? origin = null, string? fetchSite = null, string? referer = null)
        {
            using var client = InteractiveAppAdmissionHost.AnonymousClient(host.LoopbackBase);
            using var request = new HttpRequestMessage(method, path);
            if (method == HttpMethod.Post) request.Content = new StringContent("");
            if (origin != null) request.Headers.TryAddWithoutValidation("Origin", origin);
            if (fetchSite != null) request.Headers.TryAddWithoutValidation("Sec-Fetch-Site", fetchSite);
            if (referer != null) request.Headers.TryAddWithoutValidation("Referer", referer);
            using var response = await client.SendAsync(request);
            return (response.StatusCode, await response.Content.ReadAsStringAsync());
        }

        [Fact]
        public async Task A_cross_origin_negotiate_is_refused()
        {
            await using var host = await InteractiveAppAdmissionHost.StartAsync();
            var (status, body) = await SendAsync(host, HttpMethod.Post, "/_blazor/negotiate?negotiateVersion=1", origin: "http://localhost:3000");
            Assert.Equal(HttpStatusCode.Forbidden, status);
            Assert.Equal(Refusal, body);
        }

        [Fact]
        public async Task A_same_site_fetch_from_another_port_is_refused()
        {
            await using var host = await InteractiveAppAdmissionHost.StartAsync();
            var (status, body) = await SendAsync(host, HttpMethod.Post, "/_blazor/negotiate?negotiateVersion=1", fetchSite: "same-site");
            Assert.Equal(HttpStatusCode.Forbidden, status);
            Assert.Equal(Refusal, body);
        }

        [Fact]
        public async Task A_cross_origin_websocket_path_is_refused()
        {
            await using var host = await InteractiveAppAdmissionHost.StartAsync();
            var (status, body) = await SendAsync(host, HttpMethod.Get, "/_blazor?id=x", referer: "http://evil.example/page");
            Assert.Equal(HttpStatusCode.Forbidden, status);
            Assert.Equal(Refusal, body);
        }

        [Fact]
        public async Task A_same_origin_negotiate_passes()
        {
            await using var host = await InteractiveAppAdmissionHost.StartAsync();
            var (status, body) = await SendAsync(host, HttpMethod.Post, "/_blazor/negotiate?negotiateVersion=1",
                origin: host.LoopbackBase, fetchSite: "same-origin");
            Assert.Equal(HttpStatusCode.OK, status);
            Assert.Contains(InteractiveAppAdmissionHost.BlazorCircuitMarker, body, StringComparison.Ordinal);
        }

        [Fact]
        public async Task No_browser_context_passes()
        {
            await using var host = await InteractiveAppAdmissionHost.StartAsync();
            var (status, body) = await SendAsync(host, HttpMethod.Post, "/_blazor/negotiate?negotiateVersion=1");
            Assert.Equal(HttpStatusCode.OK, status);
            Assert.Contains(InteractiveAppAdmissionHost.BlazorCircuitMarker, body, StringComparison.Ordinal);
        }

        /// <summary>
        /// I5 (lane bundle-u8-lan-sign-in): a reverse proxy that rewrites Host to the backend address passes the Host gate,
        /// but the browser's Origin is the public name, so the live connection (/_blazor) is refused, whatever
        /// Sec-Fetch-Site says. Reverse proxies are unsupported (ruled 2026-09-01, re-affirmed by Adrian 2026-11-24,
        /// </summary>
        [Fact]
        public async Task A_host_rewriting_reverse_proxy_is_refused_on_the_live_connection()
        {
            await using var host = await InteractiveAppAdmissionHost.StartAsync();

            // Host = the backend loopback address (what the client sends by default); Origin = the public name.
            var (crossSite, crossSiteBody) = await SendAsync(host, HttpMethod.Post, "/_blazor/negotiate?negotiateVersion=1",
                origin: "https://sqltriage.example.com", fetchSite: "cross-site");
            Assert.Equal(HttpStatusCode.Forbidden, crossSite);
            Assert.Equal(SQLTriage.Data.Services.CircuitOrigin.RefusalBody, crossSiteBody);

            var (sameOrigin, sameOriginBody) = await SendAsync(host, HttpMethod.Post, "/_blazor/negotiate?negotiateVersion=1",
                origin: "https://sqltriage.example.com", fetchSite: "same-origin");
            Assert.Equal(HttpStatusCode.Forbidden, sameOrigin);
            Assert.Equal(SQLTriage.Data.Services.CircuitOrigin.RefusalBody, sameOriginBody);
        }

        [Fact]
        public async Task Other_paths_are_not_this_checks()
        {
            await using var host = await InteractiveAppAdmissionHost.StartAsync();
            var (status, body) = await SendAsync(host, HttpMethod.Get, "/_server/health", origin: "http://localhost:3000");
            Assert.Equal(HttpStatusCode.OK, status);
            Assert.DoesNotContain(Refusal, body, StringComparison.Ordinal);
        }
    }
}
