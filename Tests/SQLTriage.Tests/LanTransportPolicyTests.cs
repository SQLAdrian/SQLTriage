/* In the name of God, the Merciful, the Compassionate */

// ── INV-8n: no plain-HTTP traffic from the network while HTTPS is Live (lane service-first-u8-stage4b, B3/B4) ──
//
// LanTransportPolicy.Decide is table 3.6, driven here over all 48 concrete rows against an oracle written from
// the table. The pipeline rows run the SHIPPED front door (ApiSurfaceHost composes UseSqlTriageFrontDoor, the
// API key reader, UseSqlTriageAuth and the REST surface in ServerModeService's order) on a real Kestrel socket,
// from this machine's own LAN address (a genuinely non-loopback connection), with WebListenerInfo set Live,
// Absent or Unknown. A spy after authentication counts every request that got past the policy.

using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using SQLTriage.Data.Models;
using SQLTriage.Data.Services;
using Xunit;
using static SQLTriage.Data.Services.LanTransportPolicy;

namespace SQLTriage.Tests
{
    public sealed class LanTransportPolicyTests
    {
        // ── 3.6, all 48 rows ────────────────────────────────────────────────────────────────────────────

        /// <summary>The table as written in the brief (first matching row wins), independent of the product code.</summary>
        private static Decision Oracle(bool loopback, bool isHttps, bool httpsLive, bool requireHttps, bool getOrHead, PathClass path)
        {
            if (loopback) return Decision.Pass;                                   // row 1
            if (isHttps) return Decision.Pass;                                    // row 2
            if (path == PathClass.Health) return Decision.Pass;                   // row 3
            if (!httpsLive || !requireHttps) return Decision.Pass;                // row 4 (SB-13 b, SC-21; setting OFF, Adrian 10-14)
            if (path == PathClass.Api) return Decision.Refuse403Json;             // row 5
            if (getOrHead) return Decision.Redirect;                              // row 6 (307, SC-01)
            return Decision.Refuse403Text;                                        // row 7
        }

        public static IEnumerable<object[]> AllRows()
        {
            foreach (var loopback in new[] { false, true })
            foreach (var https in new[] { false, true })
            foreach (var live in new[] { false, true })
            foreach (var require in new[] { false, true })
            foreach (var getOrHead in new[] { false, true })
            foreach (var path in new[] { PathClass.Health, PathClass.Api, PathClass.Other })
                yield return new object[] { loopback, https, live, require, getOrHead, path };
        }

        [Theory]
        [MemberData(nameof(AllRows))]
        public void Decide_matches_the_table(bool loopback, bool isHttps, bool httpsLive, bool requireHttps, bool getOrHead, PathClass path)
            => Assert.Equal(Oracle(loopback, isHttps, httpsLive, requireHttps, getOrHead, path),
                Decide(loopback, isHttps, httpsLive, requireHttps, getOrHead, path));

        [Fact]
        public void Only_the_lan_http_live_rows_do_not_pass()
        {
            var rows = AllRows().ToList();
            var notPassing = rows.Where(r => Decide((bool)r[0], (bool)r[1], (bool)r[2], (bool)r[3], (bool)r[4], (PathClass)r[5]) != Decision.Pass)
                .Select(r => $"{r[0]}/{r[1]}/{r[2]}/{r[3]}/{r[4]}/{r[5]}").OrderBy(s => s, StringComparer.Ordinal);
            Assert.Equal(
                "False/False/True/True/False/Api,False/False/True/True/False/Other,False/False/True/True/True/Api,False/False/True/True/True/Other",
                string.Join(",", notPassing));
        }

        [Theory]
        [InlineData("/_server/health", PathClass.Health)]
        [InlineData("/_server/health/", PathClass.Other)]   // any other spelling is not the probe: treated as any path
        [InlineData("/_SERVER/health", PathClass.Other)]
        [InlineData("/_server/healthz", PathClass.Other)]
        [InlineData("/_server/diag", PathClass.Other)]
        [InlineData("/api", PathClass.Api)]
        [InlineData("/api/v1/alerts", PathClass.Api)]
        [InlineData("/API/v1/alerts", PathClass.Api)]
        [InlineData("/apix", PathClass.Other)]
        [InlineData("/", PathClass.Other)]
        [InlineData("/_blazor", PathClass.Other)]
        [InlineData("/auth/local", PathClass.Other)]
        public void Classify_matches(string path, PathClass expected) => Assert.Equal(expected, Classify(new PathString(path)));

        [Fact]
        public void The_redirect_target_keeps_host_path_and_query()
        {
            var ctx = new DefaultHttpContext();
            ctx.Request.Host = new HostString("sqlbox", 5191);
            ctx.Request.Path = "/settings";
            ctx.Request.QueryString = new QueryString("?x=1");
            Assert.Equal("https://sqlbox:5192/settings?x=1", RedirectTarget(ctx.Request, 5192));
        }

        [Fact]
        public void The_redirect_target_brackets_an_ipv6_host()
        {
            var ctx = new DefaultHttpContext();
            ctx.Request.Host = new HostString("[fe80::1]:5191");
            ctx.Request.PathBase = "/base";
            ctx.Request.Path = "/a b";
            Assert.Equal("https://[fe80::1]:5192/base/a%20b", RedirectTarget(ctx.Request, 5192));
        }

        // ── The pipeline: the shipped front door on a real socket ──────────────────────────────────────

        private const int FakeHttpsPort = 5299;

        private static WebListenerInfo Info(HttpsListenerState state, bool requireHttps) =>
            new() { HttpPort = 1, HttpsPort = FakeHttpsPort, HttpsState = state, RequireHttpsFromOtherMachines = requireHttps };

        private sealed class Spy { internal int Reached; }

        /// <summary>The brief's Live rows run with the setting ON (<paramref name="requireHttps"/>, default true here).</summary>
        private static async Task<(ApiSurfaceHost Host, Spy Spy)> StartAsync(HttpsListenerState? state, RbacConfig? config = null, bool requireHttps = true)
        {
            var spy = new Spy();
            var host = await ApiSurfaceHost.StartAsync(
                config: config,
                listenerInfo: state is null ? null : Info(state.Value, requireHttps),
                configure: app =>
                {
                    // Runs after the front door, the API key reader and authentication: anything counted here got
                    // past the policy.
                    app.Use(async (ctx, next) => { Interlocked.Increment(ref spy.Reached); await next(); });
                    app.MapGet("/_server/health", () => Results.Ok(new { status = "ok" }));
                });
            return (host, spy);
        }

        private static string? Header(HttpResponseMessage r, string name)
            => r.Headers.TryGetValues(name, out var v) ? string.Join(",", v)
             : r.Content.Headers.TryGetValues(name, out var c) ? string.Join(",", c) : null;

        private static IEnumerable<string> SetCookies(HttpResponseMessage r)
            => r.Headers.TryGetValues("Set-Cookie", out var v) ? v : Array.Empty<string>();

        [Fact]
        public async Task While_live_lan_http_is_redirected_or_refused_and_nothing_reaches_an_endpoint()
        {
            var (host, spy) = await StartAsync(HttpsListenerState.Live);
            await using var _ = host;
            using var lan = ApiSurfaceHost.Client(host.NonLoopbackBase);
            var cookies = new List<string>();

            // POST /auth/local: 403 text, never re-sent, and the endpoint did not run (its own answer is a 302).
            using (var post = await lan.PostAsync("/auth/local", new FormUrlEncodedContent(new Dictionary<string, string>
                   { ["username"] = "someone", ["password"] = "not-a-real-password" })))
            {
                cookies.AddRange(SetCookies(post));
                Assert.Equal(HttpStatusCode.Forbidden, post.StatusCode);
                Assert.Equal("Send this over HTTPS: https://" + host.NonLoopbackAddress + ":" + FakeHttpsPort + "/auth/local",
                    await post.Content.ReadAsStringAsync());
                Assert.Null(post.Headers.Location);
            }

            // GET /settings?x=1: 307 to the same Host on the HTTPS port, query kept, not cacheable.
            using (var get = await lan.GetAsync("/settings?x=1"))
            {
                cookies.AddRange(SetCookies(get));
                Assert.Equal(HttpStatusCode.TemporaryRedirect, get.StatusCode);
                Assert.Equal("https://" + host.NonLoopbackAddress + ":" + FakeHttpsPort + "/settings?x=1", get.Headers.Location?.OriginalString);
                Assert.Equal("no-store", Header(get, "Cache-Control"));
            }

            // HEAD is redirected like GET.
            using (var head = await lan.SendAsync(new HttpRequestMessage(HttpMethod.Head, "/auth/login")))
            {
                cookies.AddRange(SetCookies(head));
                Assert.Equal(HttpStatusCode.TemporaryRedirect, head.StatusCode);
            }

            // The sign-in page itself, the Windows challenge and the Blazor endpoints: redirected, never served.
            foreach (var path in new[] { "/auth/login", "/auth/challenge/windows", "/_blazor", "/_framework/blazor.web.js", "/" })
            {
                using var r = await lan.GetAsync(path);
                cookies.AddRange(SetCookies(r));
                Assert.Equal(HttpStatusCode.TemporaryRedirect, r.StatusCode);
            }
            using (var negotiate = await lan.PostAsync("/_blazor/negotiate?negotiateVersion=1", new StringContent("")))
            {
                cookies.AddRange(SetCookies(negotiate));
                Assert.Equal(HttpStatusCode.Forbidden, negotiate.StatusCode);
            }

            // /api: 403 json for GET and POST.
            foreach (var method in new[] { HttpMethod.Get, HttpMethod.Post })
            {
                using var api = await lan.SendAsync(new HttpRequestMessage(method, "/api/v1/alerts"));
                cookies.AddRange(SetCookies(api));
                Assert.Equal(HttpStatusCode.Forbidden, api.StatusCode);
                Assert.Equal("{\"error\":\"https_required\"}", await api.Content.ReadAsStringAsync());
            }

            // A caller that SAYS it came over HTTPS is still on plain HTTP: the socket decides.
            using (var forwarded = new HttpRequestMessage(HttpMethod.Get, "/settings"))
            {
                forwarded.Headers.TryAddWithoutValidation("X-Forwarded-Proto", "https");
                forwarded.Headers.TryAddWithoutValidation("X-Forwarded-For", "127.0.0.1");
                using var r = await lan.SendAsync(forwarded);
                Assert.Equal(HttpStatusCode.TemporaryRedirect, r.StatusCode);
            }
            using (var forwardedPost = new HttpRequestMessage(HttpMethod.Post, "/auth/local") { Content = new StringContent("") })
            {
                forwardedPost.Headers.TryAddWithoutValidation("X-Forwarded-Proto", "https");
                using var r = await lan.SendAsync(forwardedPost);
                Assert.Equal(HttpStatusCode.Forbidden, r.StatusCode);
            }

            Assert.Equal(0, spy.Reached);

            // No session or proof cookie was issued on any of these rows (the antiforgery cookie is not asserted).
            var sessionName = host.SessionCookieName;
            Assert.False(cookies.Any(c => c.StartsWith(sessionName + "=", StringComparison.Ordinal)
                                                || c.Contains("LocalAdminProof", StringComparison.Ordinal)), "a refused LAN request issued a session or proof cookie: " + SetCookieText.Describe(cookies));

            // The health probe passes, and the control: loopback over http reaches the pipeline.
            using (var health = await lan.GetAsync("/_server/health"))
                Assert.Equal(HttpStatusCode.OK, health.StatusCode);
            Assert.Equal(1, spy.Reached);

            using var onBox = ApiSurfaceHost.Client(host.LoopbackBase);
            using (var local = await onBox.GetAsync("/auth/login"))
                Assert.Equal(HttpStatusCode.OK, local.StatusCode);
            Assert.Equal(2, spy.Reached);
        }

        [Fact]
        public async Task A_foreign_host_is_refused_by_the_host_check_never_redirected()
        {
            var (host, spy) = await StartAsync(HttpsListenerState.Live);
            await using var _ = host;
            using var lan = ApiSurfaceHost.Client(host.NonLoopbackBase);
            using var request = new HttpRequestMessage(HttpMethod.Get, "/settings");
            request.Headers.Host = "evil.example";
            using var r = await lan.SendAsync(request);

            Assert.Equal((HttpStatusCode)HostOriginValidation.RefusalStatusCode, r.StatusCode);
            Assert.Null(r.Headers.Location);
            Assert.Equal(0, spy.Reached);
        }

        [Theory]
        [InlineData(HttpsListenerState.Absent)]
        [InlineData(HttpsListenerState.Unknown)]
        public async Task While_not_live_lan_http_passes(HttpsListenerState state)
        {
            var (host, spy) = await StartAsync(state);
            await using var _ = host;
            using var lan = ApiSurfaceHost.Client(host.NonLoopbackBase);

            // The Windows challenge reaches its endpoint (Windows sign-in is off here, so the endpoint's own answer).
            using (var challenge = await lan.GetAsync("/auth/challenge/windows"))
            {
                Assert.Equal(HttpStatusCode.Redirect, challenge.StatusCode);
                Assert.Equal("/auth/login?error=windows_disabled", challenge.Headers.Location?.OriginalString);
            }

            // The sign-in page is served, and says the connection is not encrypted.
            using (var login = await lan.GetAsync("/auth/login"))
            {
                Assert.Equal(HttpStatusCode.OK, login.StatusCode);
                Assert.Contains("This connection is not encrypted. Anyone on your network can read it.",
                    await login.Content.ReadAsStringAsync(), StringComparison.Ordinal);
            }

            Assert.True(spy.Reached >= 2, "both requests must have passed the policy");
        }

        /// <summary>Adrian 2026-10-14: the redirect is a setting, OFF by default. HTTPS Live with the setting OFF: LAN http
        /// passes to the pipeline exactly as while not Live (INV-8f still refuses passwords; the banner still shows).</summary>
        [Fact]
        public async Task While_live_with_the_setting_off_lan_http_passes()
        {
            var (host, spy) = await StartAsync(HttpsListenerState.Live, requireHttps: false);
            await using var _ = host;
            using var lan = ApiSurfaceHost.Client(host.NonLoopbackBase);

            using (var get = await lan.GetAsync("/settings"))
                Assert.NotEqual(HttpStatusCode.TemporaryRedirect, get.StatusCode);

            using (var api = await lan.GetAsync("/api/v1/alerts"))
                Assert.DoesNotContain("https_required", await api.Content.ReadAsStringAsync(), StringComparison.Ordinal);

            using (var post = await lan.PostAsync("/auth/local", new FormUrlEncodedContent(new Dictionary<string, string>
                   { ["username"] = "someone", ["password"] = "not-a-real-password" })))
            {
                // Not the policy's 403: the endpoint's own INV-8f refusal answers instead.
                Assert.NotEqual(HttpStatusCode.Forbidden, post.StatusCode);
                Assert.Equal("/auth/login?error=https_required", post.Headers.Location?.OriginalString);
            }

            using (var login = await lan.GetAsync("/auth/login"))
            {
                Assert.Equal(HttpStatusCode.OK, login.StatusCode);
                var html = await login.Content.ReadAsStringAsync();
                Assert.Contains("This connection is not encrypted. Anyone on your network can read it.", html, StringComparison.Ordinal);
            }

            Assert.True(spy.Reached >= 3, "the /api, /auth/local and /auth/login requests must have passed the policy (admission answers /settings)");
        }

        [Theory]
        [InlineData(null, false)]       // absent: OFF (the default)
        [InlineData("false", false)]
        [InlineData("False", false)]
        [InlineData("true", true)]
        [InlineData("True", true)]
        [InlineData("yes", false)]      // unparsable: OFF
        [InlineData("1", false)]
        [InlineData("", false)]
        public void The_setting_reader_is_on_only_for_true(string? value, bool expected)
        {
            var values = new Dictionary<string, string?>();
            if (value != null) values[RequireHttpsSettingKey] = value;
            var configuration = new Microsoft.Extensions.Configuration.ConfigurationBuilder().AddInMemoryCollection(values).Build();
            Assert.Equal(expected, ReadRequireHttpsFromOtherMachines(configuration));
        }

        [Fact]
        public void The_shipped_default_is_off()
        {
            var shipped = System.IO.Path.Combine(RawPassedScan.RepoRoot().FullName, "Config", "appsettings.json");
            var configuration = new Microsoft.Extensions.Configuration.ConfigurationBuilder().AddJsonFile(shipped, optional: false).Build();
            Assert.Equal("False", configuration[RequireHttpsSettingKey]);
            Assert.False(ReadRequireHttpsFromOtherMachines(configuration));
        }

        [Fact]
        public async Task A_host_that_never_registered_listener_info_is_not_live()
        {
            var (host, _) = await StartAsync(state: null);
            await using var __ = host;
            using var lan = ApiSurfaceHost.Client(host.NonLoopbackBase);
            using var r = await lan.GetAsync("/auth/challenge/windows");
            Assert.Equal("/auth/login?error=windows_disabled", r.Headers.Location?.OriginalString);
        }

        [Fact]
        public async Task The_sign_in_page_on_the_box_carries_no_banner()
        {
            var (host, _) = await StartAsync(HttpsListenerState.Absent);
            await using var __ = host;
            using var onBox = ApiSurfaceHost.Client(host.LoopbackBase);
            using var login = await onBox.GetAsync("/auth/login");
            Assert.DoesNotContain("This connection is not encrypted.", await login.Content.ReadAsStringAsync(), StringComparison.Ordinal);
        }

        // ── Composition: a host built without the policy refuses to start ──────────────────────────────

        [Fact]
        public void A_host_built_without_the_policy_fails_UseSqlTriageAuth()
        {
            var dir = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "_sqlt_u8_lantp_" + Guid.NewGuid().ToString("N"));
            System.IO.Directory.CreateDirectory(dir);
            try
            {
                var rbac = new RbacService(Microsoft.Extensions.Logging.Abstractions.NullLogger<RbacService>.Instance,
                    System.IO.Path.Combine(dir, "rbac-config.json"), System.IO.Path.Combine(dir, "rbac-users.json"));
                var builder = WebApplication.CreateBuilder(new WebApplicationOptions { ContentRootPath = AppContext.BaseDirectory });
                builder.Services.AddSingleton(rbac);
                builder.Services.AddSingleton(HostEnvironmentInfo.BrowserHosted);
                builder.Services.AddSqlTriageAuth(rbac.Config, loopbackAdminProof: false);
                var app = builder.Build();

                // The front door's two neighbours, by hand, WITHOUT UseSqlTriageLanTransport between them.
                app.UseSqlTriageHostOrigin();
                app.UseSqlTriageAdmission(rbac);

                var ex = Assert.Throws<InvalidOperationException>(() => app.UseSqlTriageAuth(rbac));
                Assert.Contains("LanTransportPolicy must be installed before UseSqlTriageAuth", ex.Message, StringComparison.Ordinal);
            }
            finally
            {
                try { System.IO.Directory.Delete(dir, recursive: true); } catch { }
            }
        }
    }
}
