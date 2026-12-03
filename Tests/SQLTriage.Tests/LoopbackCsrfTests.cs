/* In the name of God, the Merciful, the Compassionate */

// ── INV-8i: a state-changing API call from a browser page on another origin is refused ─────────────
// (lane service-first-u8, C8; E7)
//
// ApiEndpoints.IsLocalOrSameOriginRequest is the CSRF check UseApiKeyAuth applies to POST/PUT/DELETE
// under /api when no API key is configured (the default). It used to return true FIRST whenever the
// Host header said localhost, so a page on evil.example open in the operator's browser, which sends
// Host: localhost:5150 and Origin: http://evil.example, got through. The decision table below is the
// brief's rows (a)-(e) plus critic B-18's rows (f)-(l), and row (m) drives the SHIPPED pipeline over a
// real socket to prove the middleware actually asks the check.
//
// The desktop window does not call the REST API at all (it is a BlazorWebView, in-process; no
// wwwroot script, page or component references /api/v1), so this check cannot break it.

using System;
using System.Net;
using System.Net.Http;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using SQLTriage.Data.Services;
using Xunit;

namespace SQLTriage.Tests
{
    public sealed class LoopbackCsrfTests
    {
        private static HttpContext Request(string scheme, string host, string? origin = null,
            string? referer = null, string? secFetchSite = null)
        {
            var ctx = new DefaultHttpContext();
            ctx.Request.Method = "POST";
            ctx.Request.Path = "/api/v1/alerts/acknowledge-all";
            ctx.Request.Scheme = scheme;
            ctx.Request.Host = new HostString(host);
            if (origin != null) ctx.Request.Headers["Origin"] = origin;
            if (referer != null) ctx.Request.Headers["Referer"] = referer;
            if (secFetchSite != null) ctx.Request.Headers["Sec-Fetch-Site"] = secFetchSite;
            return ctx;
        }

        [Theory]
        // (a) the E7 attack: Host says localhost, Origin is a foreign page
        [InlineData("a", "http", "localhost:5150", "http://evil.example", null, null, false)]
        // (b) the browser says the page is on another site
        [InlineData("b", "http", "localhost:5150", null, null, "cross-site", false)]
        // (c) no browser context at all: curl, PowerShell, an RMM agent
        [InlineData("c", "http", "localhost:5150", null, null, null, true)]
        // (d) the app's own page
        [InlineData("d", "http", "localhost:5150", "http://localhost:5150", null, null, true)]
        // (e) another port on the same host is another origin
        [InlineData("e", "http", "localhost:5150", "http://localhost:3000", null, null, false)]
        // (f) Origin: null (a sandboxed or file page)
        [InlineData("f", "http", "localhost:5150", "null", null, null, false)]
        // (g) same-site is not same-origin: a page on another localhost port
        [InlineData("g", "http", "localhost:5150", null, null, "same-site", false)]
        // (h) scheme mismatch: an https page posting to the http listener
        [InlineData("h", "http", "localhost:5150", "https://localhost:5150", null, null, false)]
        // (i) IPv6 loopback, equal
        [InlineData("i", "http", "[::1]:5150", "http://[::1]:5150", null, null, true)]
        // (j) host comparison ignores case
        [InlineData("j", "http", "localhost:5150", "http://LOCALHOST:5150", null, null, true)]
        // (k) no Origin, a foreign Referer
        [InlineData("k", "http", "localhost:5150", null, "http://evil.example/x", null, false)]
        // (l) an Origin that is not a URL
        [InlineData("l", "http", "localhost:5150", "not a url", null, null, false)]
        // same-origin and none pass through to the Origin check
        [InlineData("sfs-same-origin", "http", "localhost:5150", "http://localhost:5150", null, "same-origin", true)]
        [InlineData("sfs-none", "http", "localhost:5150", null, null, "none", true)]
        [InlineData("sfs-same-origin-foreign", "http", "localhost:5150", "http://evil.example", null, "same-origin", false)]
        // a same-origin Referer passes; the default port applies when the Host carries none
        [InlineData("referer-same", "http", "localhost:5150", null, "http://localhost:5150/settings", null, true)]
        [InlineData("default-port", "https", "box.example", "https://box.example", null, null, true)]
        public void The_decision_table(string row, string scheme, string host, string? origin, string? referer,
            string? secFetchSite, bool expected)
        {
            var ctx = Request(scheme, host, origin, referer, secFetchSite);
            Assert.True(expected == ApiEndpoints.IsLocalOrSameOriginRequest(ctx),
                $"row ({row}): expected {expected} for Host {host}, Origin {origin ?? "-"}, Referer {referer ?? "-"}, "
                + $"Sec-Fetch-Site {secFetchSite ?? "-"}");
        }

        /// <summary>
        /// (m) The pipeline: the shipped composition (front door, UseApiKeyAuth, auth, the API), no API
        /// key configured. A POST to acknowledge-all whose Host header says localhost and whose Origin is
        /// evil.example gets the CSRF refusal, and the endpoint never runs. The control, the same request
        /// with no Origin, passes the CSRF check and is stopped by the permission instead (401: an
        /// anonymous network caller), so nothing is acknowledged in either case.
        /// </summary>
        [Fact]
        public async Task The_pipeline_refuses_a_foreign_origin_before_the_endpoint_runs()
        {
            await using var host = await ApiSurfaceHost.StartAsync();
            using var client = ApiSurfaceHost.Client(host.NonLoopbackBase);

            using var attack = new HttpRequestMessage(HttpMethod.Post, "/api/v1/alerts/acknowledge-all");
            attack.Headers.Host = "localhost:" + host.Port;
            attack.Headers.TryAddWithoutValidation("Origin", "http://evil.example");
            using var refused = await client.SendAsync(attack);
            var refusedBody = await refused.Content.ReadAsStringAsync();

            Assert.Equal(HttpStatusCode.Forbidden, refused.StatusCode);
            Assert.Contains("Cross-origin state-changing request blocked", refusedBody, StringComparison.Ordinal);

            using var control = new HttpRequestMessage(HttpMethod.Post, "/api/v1/alerts/acknowledge-all");
            control.Headers.Host = "localhost:" + host.Port;
            using var passed = await client.SendAsync(control);
            var passedBody = await passed.Content.ReadAsStringAsync();

            Assert.Equal(HttpStatusCode.Unauthorized, passed.StatusCode);
            Assert.DoesNotContain("Cross-origin", passedBody, StringComparison.Ordinal);
        }
    }
}
