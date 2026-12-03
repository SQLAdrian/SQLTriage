/* In the name of God, the Merciful, the Compassionate */

// ── INV-8e, the page error boundary (lane service-first-u8, C6.5) ─────────────────────────────────
//
// MainLayout wraps the routed page in an ErrorBoundary whose error content printed the caught
// exception's ToString() - message and full stack trace - to EVERY caller, LAN included. Stage 1 of
// U8 shows those technical details only in the desktop window (UserState.IsBrowserHostedCaller is
// false). No HTTP caller sees them, loopback included: an RDS user or a same-box reverse proxy is
// loopback too (critic B-07, ruling R6).
//
// The rig is BootstrapPostureBannerRenderTests's: the REAL MainLayout, which hosts the Router, over the
// real DI graph, rendered by the static HtmlRenderer. The landing page "/" (Pages/Index.razor, both
// editions) redirects to /guide from OnInitialized when there are no connections; the navigation
// manager here throws on exactly that redirect, so the routed PAGE fails in its own lifecycle, inside
// the page ErrorBoundary.
//
// MEASURED 2026-10-09 (lc-1): a dependency that throws while the page is CONSTRUCTED is not routed to
// an ErrorBoundary at all (Blazor instantiates child components while diffing, outside the boundary's
// catch); the exception escaped RenderComponentAsync. A lifecycle exception is routed, which is what an
// operator's page failing at run time looks like.

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using SQLTriage.Data;
using SQLTriage.Data.Services;
using Xunit;
using Xunit.Abstractions;

namespace SQLTriage.Tests
{
    public sealed class MainLayoutErrorBoundaryTests : IDisposable
    {
        /// <summary>The thrown exception's message. Present in ToString(), so its absence is the claim.</summary>
        private const string Canary = "SECRET-CANARY-u8-c65";

        /// <summary>The heading every caller sees when the page boundary fires. Proves the render is not vacuous.</summary>
        private const string BoundaryHeading = "Something went wrong";

        private readonly ITestOutputHelper _out;
        private readonly List<string> _dirs = new();

        public MainLayoutErrorBoundaryTests(ITestOutputHelper output) => _out = output;

        public void Dispose()
        {
            foreach (var dir in _dirs)
            {
                try { if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true); }
                catch { /* a locked temp file is not a test failure */ }
            }
        }

        /// <summary>One render: the HTML, the JS calls the layout made, and the caller's loopback fact as resolved.</summary>
        private sealed record Render(string Html, FakeJsRuntime Js, bool IsLoopback);

        /// <summary>The console mirror's JS function (MainLayout.LogErrorToConsole).</summary>
        private const string ConsoleMirror = "blazorErrorLogger.logError";

        /// <summary>A loopback socket that does not depend on AsyncLocal flowing into the renderer's dispatcher.</summary>
        private sealed class FixedHttpContextAccessor : IHttpContextAccessor
        {
            public HttpContext? HttpContext { get; set; }
        }

        private async Task<string> RenderShellWithAThrowingPageAsync(HostEnvironmentInfo host)
            => (await RenderAsync(host, loopbackSocket: false)).Html;

        private async Task<Render> RenderAsync(HostEnvironmentInfo host, bool loopbackSocket)
        {
            var services = new ServiceCollection();
            services.AddLogging(b => b.SetMinimumLevel(Microsoft.Extensions.Logging.LogLevel.None));

            var configuration = new ConfigurationBuilder()
                .AddInMemoryCollection(new Dictionary<string, string?>())
                .Build();
            services.AddSingleton<IConfiguration>(configuration);

            services.AddScoped<NavigationManager>(_ => new ThrowsOnGuideRedirect());
            var js = new FakeJsRuntime();
            services.AddScoped<Microsoft.JSInterop.IJSRuntime>(_ => js);
            services.AddSingleton<Microsoft.AspNetCore.Components.Routing.INavigationInterception, BootstrapPostureBannerRenderTests.StubNavigationInterception>();
            services.AddSingleton<Microsoft.AspNetCore.Components.Routing.IScrollToLocationHash, BootstrapPostureBannerRenderTests.StubScrollToLocationHash>();
            services.AddSingleton<IErrorBoundaryLogger, BootstrapPostureBannerRenderTests.StubErrorBoundaryLogger>();

            services.AddSharedServices(configuration);

            // Registered AFTER AddSharedServices: the last registration wins in MS.DI.
            var dir = Path.Combine(Path.GetTempPath(), "_sqlt_u8_boundary_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(dir);
            _dirs.Add(dir);
            services.AddSingleton(new UserSettingsService(Path.Combine(dir, "user-settings.json")));
            services.AddSingleton(new InstallProvenanceService(dir));

            // The host kind under test: the desktop window, or a browser over HTTP.
            services.AddSingleton(host);

            // Gate 1 G1-04: a browser caller on THIS box (RDS, a same-box proxy) is loopback and still gets no details.
            if (loopbackSocket)
            {
                var ctx = new DefaultHttpContext();
                ctx.Connection.RemoteIpAddress = IPAddress.Loopback;
                services.AddSingleton<IHttpContextAccessor>(new FixedHttpContextAccessor { HttpContext = ctx });
            }

            // No connections, over a temp file, so Index.OnInitialized takes its /guide redirect.
            services.AddSingleton(new ServerConnectionManager(
                Microsoft.Extensions.Logging.Abstractions.NullLogger<ServerConnectionManager>.Instance,
                seats: null, connectionsFilePath: Path.Combine(dir, "server-connections.json")));

            await using var provider = services.BuildServiceProvider();
            var scope = provider.CreateScope();
            var loggerFactory = provider.GetRequiredService<ILoggerFactory>();
            await using var renderer = new HtmlRenderer(scope.ServiceProvider, loggerFactory);

            var html = await renderer.Dispatcher.InvokeAsync(async () =>
            {
                var output = await renderer.RenderComponentAsync<SQLTriage.Components.Layout.MainLayout>();
                return output.ToHtmlString();
            });
            return new Render(html, js, scope.ServiceProvider.GetRequiredService<AppUserState>().IsLoopback);
        }

        /// <summary>Pinned to "/", and throws when the landing page redirects to the Guide.</summary>
        private sealed class ThrowsOnGuideRedirect : NavigationManager
        {
            public ThrowsOnGuideRedirect() => Initialize("http://localhost/", "http://localhost/");

            // Index redirects with replace: true, which arrives here (lc-2: the bool overload was never
            // reached; the base class threw its own NotImplementedException instead).
            protected override void NavigateToCore(string uri, NavigationOptions options)
            {
                if (uri.Contains(RouteConstants.Guide, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidOperationException(Canary);
            }

            protected override void NavigateToCore(string uri, bool forceLoad)
                => NavigateToCore(uri, new NavigationOptions { ForceLoad = forceLoad });
        }

        [Fact]
        public async Task A_lan_caller_sees_no_stack_trace()
        {
            if (!OperatingSystem.IsWindows()) return;

            var html = await RenderShellWithAThrowingPageAsync(HostEnvironmentInfo.BrowserHosted);
            _out.WriteLine(html.Length > 4000 ? html[..4000] : html);

            // Non-vacuous: the page boundary DID fire for this caller.
            Assert.Contains(BoundaryHeading, html, StringComparison.Ordinal);

            Assert.DoesNotContain(Canary, html, StringComparison.Ordinal);
            Assert.DoesNotContain("at SQLTriage", html, StringComparison.Ordinal);
            Assert.DoesNotContain("Technical details (for support)", html, StringComparison.Ordinal);
        }

        /// <summary>The positive control: the desktop window still gets the details, for support.</summary>
        [Fact]
        public async Task The_desktop_window_still_sees_the_technical_details()
        {
            if (!OperatingSystem.IsWindows()) return;

            var html = await RenderShellWithAThrowingPageAsync(HostEnvironmentInfo.Desktop);

            Assert.Contains(BoundaryHeading, html, StringComparison.Ordinal);
            Assert.Contains("Technical details (for support)", html, StringComparison.Ordinal);
            Assert.Contains(Canary, html, StringComparison.Ordinal);
            Assert.Contains("at SQLTriage", html, StringComparison.Ordinal);
        }

        /// <summary>
        /// Gate 1 G1-04: a browser-hosted caller on a LOOPBACK socket (an RDS user, a same-box reverse proxy) sees no
        /// details either. Non-vacuous: the circuit really resolved as loopback.
        /// </summary>
        [Fact]
        public async Task A_browser_caller_on_loopback_sees_no_stack_trace()
        {
            if (!OperatingSystem.IsWindows()) return;

            var r = await RenderAsync(HostEnvironmentInfo.BrowserHosted, loopbackSocket: true);

            Assert.True(r.IsLoopback, "the rig did not resolve the caller as loopback, so the row proves nothing");
            Assert.Contains(BoundaryHeading, r.Html, StringComparison.Ordinal);
            Assert.DoesNotContain(Canary, r.Html, StringComparison.Ordinal);
            Assert.DoesNotContain("at SQLTriage", r.Html, StringComparison.Ordinal);
            Assert.DoesNotContain("Technical details (for support)", r.Html, StringComparison.Ordinal);
            Assert.DoesNotContain(r.Js.Calls, c => c.Identifier == ConsoleMirror);
        }

        /// <summary>
        /// Gate 1 G1-03: the console mirror sends the message and stack trace to the CLIENT's devtools, so it is gated
        /// like the details: a LAN caller's runtime gets no call; the desktop window gets one carrying the message.
        /// </summary>
        [Fact]
        public async Task The_console_mirror_reaches_the_desktop_window_only()
        {
            if (!OperatingSystem.IsWindows()) return;

            var lan = await RenderAsync(HostEnvironmentInfo.BrowserHosted, loopbackSocket: false);
            Assert.Contains(BoundaryHeading, lan.Html, StringComparison.Ordinal);
            Assert.DoesNotContain(lan.Js.Calls, c => c.Identifier == ConsoleMirror);

            var desktop = await RenderAsync(HostEnvironmentInfo.Desktop, loopbackSocket: false);
            var mirror = desktop.Js.Calls.Where(c => c.Identifier == ConsoleMirror).ToList();
            Assert.True(mirror.Count == 1, "the desktop window's console mirror was not called once (positive control): " + mirror.Count);
            Assert.Equal(Canary, mirror[0].Args?[0] as string);
        }

        /// <summary>The property MainLayout reads is the host kind, and nothing about loopback.</summary>
        [Fact]
        public void IsBrowserHostedCaller_is_the_host_kind()
        {
            var rbac = new RbacService(
                Microsoft.Extensions.Logging.Abstractions.NullLogger<RbacService>.Instance,
                Path.Combine(Path.GetTempPath(), "_sqlt_u8_" + Guid.NewGuid().ToString("N") + "-cfg.json"),
                Path.Combine(Path.GetTempPath(), "_sqlt_u8_" + Guid.NewGuid().ToString("N") + "-users.json"));
            var sp = new ServiceCollection().BuildServiceProvider();
            var log = Microsoft.Extensions.Logging.Abstractions.NullLogger<AppUserState>.Instance;

            Assert.True(new AppUserState(HostEnvironmentInfo.BrowserHosted, rbac, sp, log).IsBrowserHostedCaller);
            Assert.False(new AppUserState(HostEnvironmentInfo.Desktop, rbac, sp, log).IsBrowserHostedCaller);
        }
    }
}
