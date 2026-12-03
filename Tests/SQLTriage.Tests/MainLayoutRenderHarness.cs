/* In the name of God, the Merciful, the Compassionate */

// Lane bundle-u8-lan-sign-in: ONE rig that renders the REAL MainLayout over a REAL RbacService (temp paths),
// a chosen host model and a chosen circuit principal. Two renderers:
//  - HtmlRenderer (static): the markup. OnAfterRenderAsync never runs there (BootstrapPostureBannerRenderTests).
//  - AfterRenderRenderer: a minimal interactive-style Renderer whose UpdateDisplayAsync completes, so the
//    framework DOES call OnAfterRenderAsync; used only to observe the layout's navigation.
// Used by MainLayoutSignedOutRenderTests, RecoveryTextsTests, EffectiveRoleTests and HttpsRequirementNoticeTests.

#pragma warning disable BL0006 // RenderTree types: a test renderer, not product code

using System;
using System.Collections.Generic;
using System.IO;
using System.Security.Claims;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.AspNetCore.Components.RenderTree;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using SQLTriage.Data;
using SQLTriage.Data.Services;

namespace SQLTriage.Tests
{
    internal static class MainLayoutRenderHarness
    {
        /// <summary>A NavigationManager that records every navigation (uri, forceLoad).</summary>
        internal sealed class RecordingNavigationManager : NavigationManager
        {
            public readonly List<(string Uri, bool ForceLoad)> Navigations = new();

            public RecordingNavigationManager(string route)
                => Initialize("http://localhost/", "http://localhost" + (route.StartsWith('/') ? route : "/" + route));

            protected override void NavigateToCore(string uri, NavigationOptions options)
            {
                lock (Navigations) Navigations.Add((uri, options.ForceLoad));
            }

            protected override void NavigateToCore(string uri, bool forceLoad)
            {
                lock (Navigations) Navigations.Add((uri, forceLoad));
            }
        }

        private sealed class FixedAuthState : AuthenticationStateProvider
        {
            private readonly ClaimsPrincipal _principal;
            public FixedAuthState(ClaimsPrincipal principal) => _principal = principal;
            public override Task<AuthenticationState> GetAuthenticationStateAsync() => Task.FromResult(new AuthenticationState(_principal));
        }

        /// <summary>
        /// The container a browser host builds for the layout: AddSharedServices, then (last registration wins) THIS
        /// RbacService (so AppUserState and the posture accessor read the store under test), the host flags, the
        /// circuit principal, the recording navigation, and an optional WebListenerInfo. Profile paths under
        /// <paramref name="dir"/>, never the operator's.
        /// </summary>
        internal static ServiceProvider Build(
            string dir, RbacService rbac, HostEnvironmentInfo host, ClaimsPrincipal? principal,
            RecordingNavigationManager navigation, WebListenerInfo? listener = null)
        {
            var services = new ServiceCollection();
            services.AddLogging(b => b.SetMinimumLevel(Microsoft.Extensions.Logging.LogLevel.None));
            var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>()).Build();
            services.AddSingleton<IConfiguration>(configuration);
            services.AddSingleton<NavigationManager>(navigation);
            services.AddScoped<Microsoft.JSInterop.IJSRuntime>(_ => new FakeJsRuntime());
            services.AddSingleton<Microsoft.AspNetCore.Components.Routing.INavigationInterception, BootstrapPostureBannerRenderTests.StubNavigationInterception>();
            services.AddSingleton<Microsoft.AspNetCore.Components.Routing.IScrollToLocationHash, BootstrapPostureBannerRenderTests.StubScrollToLocationHash>();
            services.AddSingleton<IErrorBoundaryLogger, BootstrapPostureBannerRenderTests.StubErrorBoundaryLogger>();

            services.AddSharedServices(configuration);

            var profileDir = Path.Combine(dir, "profile");
            Directory.CreateDirectory(profileDir);
            services.AddSingleton(new UserSettingsService(Path.Combine(profileDir, "user-settings.json")));
            services.AddSingleton(new InstallProvenanceService(profileDir));
            services.AddSingleton(new ServerConnectionManager(Microsoft.Extensions.Logging.Abstractions.NullLogger<ServerConnectionManager>.Instance,
                seats: null, connectionsFilePath: Path.Combine(profileDir, "server-connections.json")));
            services.AddSingleton(rbac);
            services.AddSingleton<IRbacEnforcementPostureAccessor>(rbac);
            services.AddSingleton(host);
            if (principal != null) services.AddSingleton<AuthenticationStateProvider>(new FixedAuthState(principal));
            if (listener != null) services.AddSingleton(listener);
            return services.BuildServiceProvider();
        }

        /// <summary>Static render of MainLayout in <paramref name="scope"/> (one circuit: its AppUserState is scoped).</summary>
        internal static async Task<string> RenderHtmlAsync(IServiceProvider scope)
        {
            await using var renderer = new HtmlRenderer(scope, scope.GetRequiredService<ILoggerFactory>());
            return await renderer.Dispatcher.InvokeAsync(async () =>
                (await renderer.RenderComponentAsync<SQLTriage.Components.Layout.MainLayout>()).ToHtmlString());
        }

        /// <summary>Renders MainLayout in a renderer that runs OnAfterRenderAsync; returns the renderer's errors.</summary>
        internal static async Task<IReadOnlyList<Exception>> RenderWithAfterRenderAsync(IServiceProvider scope)
        {
            var renderer = new AfterRenderRenderer(scope, scope.GetRequiredService<ILoggerFactory>());
            try
            {
                await renderer.RenderAsync<SQLTriage.Components.Layout.MainLayout>();
                return renderer.Errors;
            }
            finally
            {
                try { await renderer.DisposeAsync(); } catch { /* the render under test is over */ }
            }
        }

        /// <summary>
        /// The visible text: tags removed (replaced by nothing, so "open &lt;code&gt;url&lt;/code&gt;, sign" reads
        /// "open url, sign"), entities decoded, whitespace collapsed. Adjacent paragraphs run together, so assert one
        /// sentence or paragraph at a time.
        /// </summary>
        internal static string VisibleText(string html)
            => Regex.Replace(System.Net.WebUtility.HtmlDecode(Regex.Replace(html, "<[^>]+>", "")), @"\s+", " ").Trim();

        /// <summary>
        /// A minimal Renderer whose display update completes, so the framework calls OnAfterRenderAsync (the static
        /// HtmlRenderer does not). Nothing is drawn; exceptions are collected, not thrown.
        /// </summary>
        internal sealed class AfterRenderRenderer : Renderer
        {
            private readonly List<Exception> _errors = new();

            public AfterRenderRenderer(IServiceProvider services, ILoggerFactory loggerFactory) : base(services, loggerFactory) { }

            public override Dispatcher Dispatcher { get; } = Dispatcher.CreateDefault();

            public IReadOnlyList<Exception> Errors { get { lock (_errors) return _errors.ToArray(); } }

            protected override void HandleException(Exception exception) { lock (_errors) _errors.Add(exception); }

            protected override Task UpdateDisplayAsync(in RenderBatch renderBatch) => Task.CompletedTask;

            public Task RenderAsync<TComponent>() where TComponent : IComponent
                => Dispatcher.InvokeAsync(async () =>
                {
                    var component = InstantiateComponent(typeof(TComponent));
                    var id = AssignRootComponentId(component);
                    await RenderRootComponentAsync(id);
                });
        }
    }
}
