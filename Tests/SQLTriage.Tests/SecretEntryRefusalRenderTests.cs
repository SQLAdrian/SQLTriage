/* In the name of God, the Merciful, the Compassionate */

// ── INV-8f widened: a page with password fields is refused at the router (lane service-first-u8-stage4b, B5) ──
//
// SecretEntryGate is what MainLayout's router Found template renders for every route; it runs on the prerender
// AND on every in-circuit navigation, which no request-path check can see (SC-08). These rows render the gate
// with the house HtmlRenderer (there is no bUnit) over a REAL AppUserState resolved through InitAsync from the
// claims the per-request middleware stamps (sqltriage:loopback, sqltriage:https), around two test pages: one
// marked [CarriesSecretInput] that renders <input type="password">, one unmarked. The last row renders the REAL
// MainLayout at /settings for a LAN caller on plain HTTP, so the wiring (MainLayout -> SecretEntryGate) is
// exercised, not assumed. The rig for that row is MainLayoutErrorBoundaryTests'.

using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Security.Claims;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.AspNetCore.Components.Rendering;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using SQLTriage.Data;
using SQLTriage.Data.Services;
using Xunit;

namespace SQLTriage.Tests
{
    public sealed class SecretEntryRefusalRenderTests : IDisposable
    {
        private const string Refusal = "This page has password fields, so it opens only over HTTPS or on the server itself.";
        private const string NotRunning = "HTTPS is not running on this server.";
        private const string Warning = "This connection is not encrypted. Passwords you type on this page can be read by others on your network. Use HTTPS, or work on the server itself.";
        private const string MarkedBody = "MARKED-TEST-PAGE-BODY";
        private const string UnmarkedBody = "UNMARKED-TEST-PAGE-BODY";

        private readonly List<string> _dirs = new();

        public void Dispose()
        {
            foreach (var d in _dirs)
            {
                try { if (Directory.Exists(d)) Directory.Delete(d, recursive: true); } catch { }
            }
        }

        // ── Test pages ──────────────────────────────────────────────────────────────────────────────────

        [CarriesSecretInput]
        public sealed class MarkedPasswordPage : ComponentBase
        {
            protected override void BuildRenderTree(RenderTreeBuilder builder)
            {
                builder.OpenElement(0, "input");
                builder.AddAttribute(1, "type", "password");
                builder.CloseElement();
                builder.AddMarkupContent(2, "<p>" + MarkedBody + "</p>");
            }
        }

        public sealed class UnmarkedPage : ComponentBase
        {
            protected override void BuildRenderTree(RenderTreeBuilder builder)
                => builder.AddMarkupContent(0, "<p>" + UnmarkedBody + "</p>");
        }

        private sealed class FixedAuthState : AuthenticationStateProvider
        {
            private readonly ClaimsPrincipal _principal;
            internal FixedAuthState(ClaimsPrincipal principal) => _principal = principal;
            public override Task<AuthenticationState> GetAuthenticationStateAsync() => Task.FromResult(new AuthenticationState(_principal));
        }

        private sealed class PinnedNavigation : NavigationManager
        {
            public PinnedNavigation(string uri) => Initialize(new Uri(new Uri(uri), "/").ToString(), uri);
            protected override void NavigateToCore(string uri, NavigationOptions options) { }
            protected override void NavigateToCore(string uri, bool forceLoad) { }
        }

        private sealed class FixedHttpContextAccessor : IHttpContextAccessor
        {
            public HttpContext? HttpContext { get; set; }
        }

        private RbacService Rbac()
        {
            var dir = Path.Combine(Path.GetTempPath(), "_sqlt_u8_secret_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(dir);
            _dirs.Add(dir);
            return new RbacService(NullLogger<RbacService>.Instance, Path.Combine(dir, "rbac-config.json"), Path.Combine(dir, "rbac-users.json"));
        }

        /// <summary>The circuit's facts as the per-request middleware stamps them; null = no claim at all.</summary>
        private static ClaimsPrincipal Stamped(bool? loopback, bool? https)
        {
            var claims = new List<Claim>();
            if (loopback is bool l) claims.Add(new Claim(SqlTriageAuthClaims.Loopback, l ? "true" : "false"));
            if (https is bool h) claims.Add(new Claim(SqlTriageAuthClaims.Https, h ? "true" : "false"));
            return new ClaimsPrincipal(new ClaimsIdentity(claims));   // not authenticated, as the stamp identity is
        }

        private async Task<string> RenderGateAsync(
            Type page, HostEnvironmentInfo host, ClaimsPrincipal? principal, bool resolve = true,
            HttpContext? prerender = null, WebListenerInfo? listener = null, string uri = "http://sqlbox:5191/settings",
            bool? requireHttps = null)
        {
            var services = new ServiceCollection();
            services.AddLogging(b => b.SetMinimumLevel(Microsoft.Extensions.Logging.LogLevel.None));
            services.AddSingleton<NavigationManager>(new PinnedNavigation(uri));
            if (principal != null) services.AddSingleton<AuthenticationStateProvider>(new FixedAuthState(principal));
            if (prerender != null) services.AddSingleton<IHttpContextAccessor>(new FixedHttpContextAccessor { HttpContext = prerender });
            if (listener == null && requireHttps is bool require)
                listener = new WebListenerInfo { HttpPort = 5191, RequireHttpsFromOtherMachines = require };
            if (listener != null) services.AddSingleton(listener);
            var rbac = Rbac();
            services.AddSingleton(rbac);
            services.AddSingleton(host);
            services.AddScoped<AppUserState>();

            await using var provider = services.BuildServiceProvider();
            using var scope = provider.CreateScope();
            var state = scope.ServiceProvider.GetRequiredService<AppUserState>();
            if (resolve) await state.InitAsync();

            await using var renderer = new HtmlRenderer(scope.ServiceProvider, provider.GetRequiredService<ILoggerFactory>());
            return await renderer.Dispatcher.InvokeAsync(async () =>
            {
                var parameters = ParameterView.FromDictionary(new Dictionary<string, object?>
                {
                    [nameof(SQLTriage.Components.Shared.SecretEntryGate.RouteData)] = new RouteData(page, new Dictionary<string, object?>()),
                    [nameof(SQLTriage.Components.Shared.SecretEntryGate.Resolved)] = state.IsResolved,
                });
                var output = await renderer.RenderComponentAsync<SQLTriage.Components.Shared.SecretEntryGate>(parameters);
                return output.ToHtmlString();
            });
        }

        private static void AssertRefused(string html)
        {
            Assert.Contains(Refusal, html, StringComparison.Ordinal);
            Assert.DoesNotContain("type=\"password\"", html, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain(MarkedBody, html, StringComparison.Ordinal);
        }

        private static void AssertPage(string html)
        {
            Assert.Contains(MarkedBody, html, StringComparison.Ordinal);
            Assert.Contains("type=\"password\"", html, StringComparison.Ordinal);
            Assert.DoesNotContain(Refusal, html, StringComparison.Ordinal);
            Assert.DoesNotContain(Warning, html, StringComparison.Ordinal);
        }

        private static void AssertPageWithWarning(string html)
        {
            Assert.Contains(MarkedBody, html, StringComparison.Ordinal);
            Assert.Contains("type=\"password\"", html, StringComparison.Ordinal);
            Assert.Contains(Warning, html, StringComparison.Ordinal);
            Assert.True(html.IndexOf(Warning, StringComparison.Ordinal) < html.IndexOf(MarkedBody, StringComparison.Ordinal),
                "the warning must be ABOVE the page");
            Assert.DoesNotContain(Refusal, html, StringComparison.Ordinal);
        }

        // ── The rows ────────────────────────────────────────────────────────────────────────────────────

        [Fact]
        public async Task A_browser_on_the_lan_over_http_is_refused_with_the_setting_on()
            => AssertRefused(await RenderGateAsync(typeof(MarkedPasswordPage), HostEnvironmentInfo.BrowserHosted,
                Stamped(loopback: false, https: false), requireHttps: true));

        [Fact]
        public async Task A_browser_on_the_lan_over_http_gets_the_page_and_the_warning_with_the_setting_off()
            => AssertPageWithWarning(await RenderGateAsync(typeof(MarkedPasswordPage), HostEnvironmentInfo.BrowserHosted,
                Stamped(loopback: false, https: false), requireHttps: false));

        [Fact]
        public async Task A_host_without_listener_info_reads_the_setting_as_off()
            => AssertPageWithWarning(await RenderGateAsync(typeof(MarkedPasswordPage), HostEnvironmentInfo.BrowserHosted,
                Stamped(loopback: false, https: false)));

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task A_browser_on_the_box_gets_the_page_without_a_warning(bool requireHttps)
            => AssertPage(await RenderGateAsync(typeof(MarkedPasswordPage), HostEnvironmentInfo.BrowserHosted,
                Stamped(loopback: true, https: false), requireHttps: requireHttps));

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task A_browser_on_the_lan_over_https_gets_the_page_without_a_warning(bool requireHttps)
            => AssertPage(await RenderGateAsync(typeof(MarkedPasswordPage), HostEnvironmentInfo.BrowserHosted,
                Stamped(loopback: false, https: true), requireHttps: requireHttps));

        [Fact]
        public async Task The_desktop_window_gets_the_page()
            => AssertPage(await RenderGateAsync(typeof(MarkedPasswordPage), HostEnvironmentInfo.Desktop, principal: null, requireHttps: true));

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task An_unmarked_page_is_never_refused_or_warned(bool requireHttps)
        {
            var html = await RenderGateAsync(typeof(UnmarkedPage), HostEnvironmentInfo.BrowserHosted,
                Stamped(loopback: false, https: false), requireHttps: requireHttps);
            Assert.Contains(UnmarkedBody, html, StringComparison.Ordinal);
            Assert.DoesNotContain(Refusal, html, StringComparison.Ordinal);
            Assert.DoesNotContain(Warning, html, StringComparison.Ordinal);
        }

        [Fact]
        public async Task Before_the_facts_resolve_a_marked_page_renders_nothing()
        {
            var html = await RenderGateAsync(typeof(MarkedPasswordPage), HostEnvironmentInfo.BrowserHosted, Stamped(false, false), resolve: false, requireHttps: false);
            Assert.DoesNotContain(MarkedBody, html, StringComparison.Ordinal);
            Assert.DoesNotContain(Warning, html, StringComparison.Ordinal);
            Assert.DoesNotContain("type=\"password\"", html, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain(Refusal, html, StringComparison.Ordinal);
        }

        [Fact]
        public async Task Before_the_facts_resolve_an_unmarked_page_is_not_delayed()
        {
            var html = await RenderGateAsync(typeof(UnmarkedPage), HostEnvironmentInfo.BrowserHosted, Stamped(false, false), resolve: false);
            Assert.Contains(UnmarkedBody, html, StringComparison.Ordinal);
        }

        [Fact]
        public async Task No_https_signal_at_all_refuses()
        {
            // A loopback=false claim and NO https claim, no HttpContext: an unknown transport is plain HTTP (AppUserState.ReadHttps).
            AssertRefused(await RenderGateAsync(typeof(MarkedPasswordPage), HostEnvironmentInfo.BrowserHosted, Stamped(loopback: false, https: null), requireHttps: true));
        }

        [Fact]
        public async Task The_prerender_reads_https_from_the_request_when_no_claim_is_stamped()
        {
            var ctx = new DefaultHttpContext();
            ctx.Request.Scheme = "https";
            ctx.Connection.RemoteIpAddress = IPAddress.Parse("192.168.10.32");
            AssertPage(await RenderGateAsync(typeof(MarkedPasswordPage), HostEnvironmentInfo.BrowserHosted, principal: null, prerender: ctx));
        }

        [Fact]
        public async Task The_refusal_links_to_https_only_while_live()
        {
            var live = await RenderGateAsync(typeof(MarkedPasswordPage), HostEnvironmentInfo.BrowserHosted, Stamped(false, false),
                listener: new WebListenerInfo { HttpPort = 5191, HttpsPort = 5192, HttpsState = HttpsListenerState.Live, RequireHttpsFromOtherMachines = true });
            AssertRefused(live);
            Assert.Contains("href=\"https://sqlbox:5192/settings\"", live, StringComparison.Ordinal);

            var absent = await RenderGateAsync(typeof(MarkedPasswordPage), HostEnvironmentInfo.BrowserHosted, Stamped(false, false),
                listener: new WebListenerInfo { HttpPort = 5191, HttpsPort = 5192, HttpsState = HttpsListenerState.Absent, RequireHttpsFromOtherMachines = true });
            AssertRefused(absent);
            Assert.Contains(NotRunning, absent, StringComparison.Ordinal);
            Assert.DoesNotContain("https://", absent, StringComparison.Ordinal);
        }

        // ── The wiring: the REAL MainLayout routes /settings through the gate ──────────────────────────

        [Fact]
        public async Task The_real_shell_refuses_settings_to_a_lan_browser_over_http_with_the_setting_on()
        {
            var services = new ServiceCollection();
            services.AddLogging(b => b.SetMinimumLevel(Microsoft.Extensions.Logging.LogLevel.None));
            var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>()).Build();
            services.AddSingleton<IConfiguration>(configuration);
            services.AddScoped<NavigationManager>(_ => new PinnedNavigation("http://sqlbox:5191/settings"));
            services.AddScoped<Microsoft.JSInterop.IJSRuntime>(_ => new FakeJsRuntime());
            services.AddSingleton<Microsoft.AspNetCore.Components.Routing.INavigationInterception, BootstrapPostureBannerRenderTests.StubNavigationInterception>();
            services.AddSingleton<Microsoft.AspNetCore.Components.Routing.IScrollToLocationHash, BootstrapPostureBannerRenderTests.StubScrollToLocationHash>();
            services.AddSingleton<IErrorBoundaryLogger, BootstrapPostureBannerRenderTests.StubErrorBoundaryLogger>();
            services.AddSharedServices(configuration);

            var dir = Path.Combine(Path.GetTempPath(), "_sqlt_u8_secretshell_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(dir);
            _dirs.Add(dir);
            services.AddSingleton(new UserSettingsService(Path.Combine(dir, "user-settings.json")));
            services.AddSingleton(new InstallProvenanceService(dir));
            services.AddSingleton(new ServerConnectionManager(NullLogger<ServerConnectionManager>.Instance,
                seats: null, connectionsFilePath: Path.Combine(dir, "server-connections.json")));
            services.AddSingleton(HostEnvironmentInfo.BrowserHosted);
            services.AddSingleton<AuthenticationStateProvider>(new FixedAuthState(Stamped(loopback: false, https: false)));
            services.AddSingleton(new WebListenerInfo { HttpPort = 5191, RequireHttpsFromOtherMachines = true });

            await using var provider = services.BuildServiceProvider();
            using var scope = provider.CreateScope();
            await using var renderer = new HtmlRenderer(scope.ServiceProvider, provider.GetRequiredService<ILoggerFactory>());
            var html = await renderer.Dispatcher.InvokeAsync(async () =>
                (await renderer.RenderComponentAsync<SQLTriage.Components.Layout.MainLayout>()).ToHtmlString());

            Assert.Contains(Refusal, html, StringComparison.Ordinal);
            Assert.DoesNotContain("type=\"password\"", html, StringComparison.OrdinalIgnoreCase);
        }
    }
}
