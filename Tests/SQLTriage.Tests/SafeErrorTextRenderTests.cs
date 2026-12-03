/* In the name of God, the Merciful, the Compassionate */

#nullable enable

// ── INV-LE, rendered (lane bundle-lan-error-text, 2026-10-26) ─────────────────────────────────────────────────────
//
// The text rule as a page renders it, over the REAL DI graph (AddSharedServices, the rig of MainLayoutErrorBoundaryTests)
// with the host kind under test registered last: HostEnvironmentInfo.Desktop (the WPF window) or
// HostEnvironmentInfo.HeadlessService (the Windows service and --server). Never HostEnvironmentInfo.BrowserHosted, which
// is a test-only model no shipped host registers (SC-15).
//
// 1. A specimen component that catches and shows SafeErrorText.For, rendered by the static HtmlRenderer: the desktop
//    shows the message; a LAN caller sees the house sentence and its log reference, never the message.
// 2. The REAL Onboarding page (M2): a Quick Check that fails on an untrusted certificate shows the FixHint and the
//    "Trust this server's certificate" offer for the server, and never the raw message. The page instance is built with
//    its [Inject] properties resolved from the container, its private RunQuickCheckAsync driven with a throwing runner,
//    and its render tree built (BuildRenderTree) and read frame by frame. The click itself is UNTESTED here (the gate's
//    live probe (b) exercises it).

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Security.Authentication;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Rendering;
using Microsoft.AspNetCore.Components.RenderTree;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using SQLTriage.Data;
using SQLTriage.Data.Models;
using SQLTriage.Data.Services;
using Xunit;
using Xunit.Abstractions;

namespace SQLTriage.Tests
{
    public sealed class SafeErrorTextRenderTests : IDisposable
    {
        internal const string Canary = "SECRET-CANARY-lan-render";
        private readonly ITestOutputHelper _out;
        private readonly LanErrorTextRig _rig = new();

        public SafeErrorTextRenderTests(ITestOutputHelper output) => _out = output;
        public void Dispose() => _rig.Dispose();

        private async Task<string> RenderSpecimenAsync(HostEnvironmentInfo host)
        {
            await using var provider = _rig.Provider(host);
            var scope = provider.CreateScope();
            await using var renderer = new HtmlRenderer(scope.ServiceProvider, provider.GetRequiredService<ILoggerFactory>());
            return await renderer.Dispatcher.InvokeAsync(async () =>
                (await renderer.RenderComponentAsync<FailingSpecimen>()).ToHtmlString());
        }

        [Fact]
        public async Task The_desktop_window_shows_the_message()
        {
            var html = await RenderSpecimenAsync(HostEnvironmentInfo.Desktop);
            _out.WriteLine(html);
            html.Should().Contain(Canary);
        }

        [Fact]
        public async Task A_lan_caller_sees_the_house_sentence_and_never_the_message()
        {
            var html = await RenderSpecimenAsync(HostEnvironmentInfo.HeadlessService);
            _out.WriteLine(html);
            html.Should().NotContain(Canary);
            html.Should().MatchRegex("That did not work\\. The SQLTriage log has the details under reference [0-9a-f]{8}\\.");
        }

        [Fact]
        public async Task Onboarding_shows_the_FixHint_and_the_trust_offer_after_a_certificate_failure()
        {
            foreach (var host in new[] { HostEnvironmentInfo.Desktop, HostEnvironmentInfo.HeadlessService })
            {
                await using var provider = _rig.Provider(host, s => s.AddSingleton<IQuickCheckRunner>(new ThrowingRunner()));
                var scope = provider.CreateScope();
                var state = scope.ServiceProvider.GetRequiredService<AppUserState>();
                if (host.IsBrowserHosted) state.SetRole("admin");
                var page = LanErrorTextRig.Create<SQLTriage.Pages.Onboarding>(scope.ServiceProvider);
                LanErrorTextRig.SetField(page, "_step", 3);
                LanErrorTextRig.SetField(page, "_selectedInstance", "srv-selfsigned");
                var conn = new ServerConnection { Id = "c-" + Guid.NewGuid().ToString("N"), ServerNames = "srv-selfsigned" };
                await (Task)typeof(SQLTriage.Pages.Onboarding).GetMethod("RunQuickCheckAsync", BindingFlags.Instance | BindingFlags.NonPublic)!
                    .Invoke(page, new object[] { conn })!;

                var tree = LanErrorTextRig.Build(page);
                _out.WriteLine(host.IsBrowserHosted + ": " + tree.Text);
                var hint = FixHints.For(new AuthenticationException(Canary), FixContext.ConnectionTest)!;
                tree.Text.Should().Contain(hint.WhatHappened).And.Contain(hint.TheFix);
                tree.Text.Should().NotContain(Canary, "the raw message never reaches the page, desktop included, when a FixHint is known");
                var offer = tree.Components.Where(c => c.Type == typeof(SQLTriage.Components.Shared.CertificateTrustOffer)).ToList();
                offer.Should().ContainSingle("the trust offer is rendered after a certificate failure");
                (offer[0].Params["Servers"] as IEnumerable<string>).Should().BeEquivalentTo(new[] { "srv-selfsigned" });
            }
        }

        /// <summary>
        /// R2-1, the REAL failure path: the identity probe's sentence for a certificate failure (through
        /// InstanceFingerprintProbe.FailureText and SeatRunGate.Decide) arrives as the runner's NotRunReason, which is how
        /// a self-signed NEW2022 reached a LAN caller live. Onboarding shows that sentence (the FixHint, no driver text)
        /// and offers "Trust this server's certificate" for the server.
        /// </summary>
        [Fact]
        public async Task Onboarding_offers_the_trust_when_the_run_gate_reports_a_certificate_failure()
        {
            foreach (var host in new[] { HostEnvironmentInfo.Desktop, HostEnvironmentInfo.HeadlessService })
            {
                var notRun = SQLTriage.Tests.Editions.ProbeFailureTextTests.CertificateNotRun("srv-selfsigned");
                await using var provider = _rig.Provider(host, s => s.AddSingleton<IQuickCheckRunner>(new NotRunRunner(notRun)));
                var scope = provider.CreateScope();
                var state = scope.ServiceProvider.GetRequiredService<AppUserState>();
                if (host.IsBrowserHosted) state.SetRole("admin");
                var page = LanErrorTextRig.Create<SQLTriage.Pages.Onboarding>(scope.ServiceProvider);
                LanErrorTextRig.SetField(page, "_step", 3);
                LanErrorTextRig.SetField(page, "_selectedInstance", "srv-selfsigned");
                var conn = new ServerConnection { Id = "c-" + Guid.NewGuid().ToString("N"), ServerNames = "srv-selfsigned" };
                await (Task)typeof(SQLTriage.Pages.Onboarding).GetMethod("RunQuickCheckAsync", BindingFlags.Instance | BindingFlags.NonPublic)!
                    .Invoke(page, new object[] { conn })!;

                var tree = LanErrorTextRig.Build(page);
                _out.WriteLine(host.IsBrowserHosted + ": " + tree.Text);
                var hint = FixHints.For(new AuthenticationException("x"), FixContext.CheckRun)!;
                tree.Text.Should().Contain(hint.WhatHappened);
                tree.Text.Should().NotContain(SQLTriage.Tests.Editions.ProbeFailureTextTests.Canary);
                var offer = tree.Components.Where(c => c.Type == typeof(SQLTriage.Components.Shared.CertificateTrustOffer)).ToList();
                offer.Should().ContainSingle("the trust offer is rendered after the run gate reports a certificate failure");
                (offer[0].Params["Servers"] as IEnumerable<string>).Should().BeEquivalentTo(new[] { "srv-selfsigned" });
            }
        }

        private sealed class NotRunRunner : IQuickCheckRunner
        {
            private readonly string _notRun;
            public NotRunRunner(string notRun) => _notRun = notRun;
            public Task<QuickCheckResult> RunAsync(ServerConnection connection, string serverName,
                IProgress<QuickCheckProgress>? progress = null, CancellationToken cancellationToken = default)
                => Task.FromResult(new QuickCheckResult { ServerName = serverName, Summary = new CheckExecutionSummary { NotRunReason = _notRun } });
        }

        private sealed class ThrowingRunner : IQuickCheckRunner
        {
            public Task<QuickCheckResult> RunAsync(ServerConnection connection, string serverName,
                IProgress<QuickCheckProgress>? progress = null, CancellationToken cancellationToken = default)
                => throw new AuthenticationException(Canary);
        }

        /// <summary>Catches in its lifecycle and shows what SafeErrorText says, as every converted page does.</summary>
        private sealed class FailingSpecimen : ComponentBase
        {
            [Inject] private AppUserState UserState { get; set; } = default!;
            [Inject] private ILogger<FailingSpecimen> Logger { get; set; } = default!;
            private string? _error;

            protected override void OnInitialized()
            {
                try { throw new InvalidOperationException(Canary); }
                catch (Exception ex) { _error = SafeErrorText.For(ex, UserState, Logger); }
            }

            protected override void BuildRenderTree(RenderTreeBuilder builder)
            {
                builder.OpenElement(0, "p");
                builder.AddContent(1, _error);
                builder.CloseElement();
            }
        }
    }

    /// <summary>
    /// For a render rig that builds its own small container: registers the caller state every component that shows
    /// failure text through SafeErrorText now injects (INV-LE). Desktop by default, so existing facts keep reading the
    /// full text; a rig that registered its own HostEnvironmentInfo or AppUserState keeps it (TryAdd).
    /// </summary>
    internal static class LanCallerTestServices
    {
        private static readonly string RbacDir = CreateRbacDir();

        private static string CreateRbacDir()
        {
            var dir = Path.Combine(Path.GetTempPath(), "_sqlt_lanerr_rbac_" + Environment.ProcessId);
            Directory.CreateDirectory(dir);
            return dir;
        }

        public static IServiceCollection AddCallerState(this IServiceCollection services, HostEnvironmentInfo? host = null)
        {
            Microsoft.Extensions.DependencyInjection.Extensions.ServiceCollectionDescriptorExtensions.TryAddSingleton(services, host ?? HostEnvironmentInfo.Desktop);
            Microsoft.Extensions.DependencyInjection.Extensions.ServiceCollectionDescriptorExtensions.TryAddSingleton(services,
                new RbacService(Microsoft.Extensions.Logging.Abstractions.NullLogger<RbacService>.Instance,
                    Path.Combine(RbacDir, "rbac-config.json"), Path.Combine(RbacDir, "rbac-users.json")));
            Microsoft.Extensions.DependencyInjection.Extensions.ServiceCollectionDescriptorExtensions.TryAddScoped(services,
                sp => new AppUserState(sp.GetRequiredService<HostEnvironmentInfo>(), sp.GetRequiredService<RbacService>(), sp,
                    Microsoft.Extensions.Logging.Abstractions.NullLogger<AppUserState>.Instance));
            return services;
        }
    }

    /// <summary>
    /// The DI rig of MainLayoutErrorBoundaryTests (AddSharedServices over temp files, host registered last), plus a
    /// frame reader for a component instance whose render tree is built directly. Shared by the INV-LE render tests.
    /// </summary>
    internal sealed class LanErrorTextRig : IDisposable
    {
        private readonly List<string> _dirs = new();

        public void Dispose()
        {
            foreach (var d in _dirs)
                try { if (Directory.Exists(d)) Directory.Delete(d, recursive: true); } catch { /* a locked temp file is not a failure */ }
        }

        public string NewDir()
        {
            var dir = Path.Combine(Path.GetTempPath(), "_sqlt_lanerr_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(dir);
            _dirs.Add(dir);
            return dir;
        }

        public ServiceProvider Provider(HostEnvironmentInfo host, Action<IServiceCollection>? more = null)
        {
            var services = new ServiceCollection();
            services.AddLogging(b => b.SetMinimumLevel(Microsoft.Extensions.Logging.LogLevel.None));
            var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>()).Build();
            services.AddSingleton<IConfiguration>(configuration);
            services.AddScoped<NavigationManager>(_ => new FixedNavigation());
            services.AddScoped<Microsoft.JSInterop.IJSRuntime>(_ => new FakeJsRuntime());
            services.AddSharedServices(configuration);

            // Registered AFTER AddSharedServices: the last registration wins in MS.DI.
            var dir = NewDir();
            services.AddSingleton(new UserSettingsService(Path.Combine(dir, "user-settings.json")));
            services.AddSingleton(new InstallProvenanceService(dir));
            services.AddSingleton(new ServerConnectionManager(
                Microsoft.Extensions.Logging.Abstractions.NullLogger<ServerConnectionManager>.Instance,
                seats: null, connectionsFilePath: Path.Combine(dir, "server-connections.json")));
            services.AddSingleton(host);
            more?.Invoke(services);
            return services.BuildServiceProvider();
        }

        /// <summary>
        /// Renders <typeparamref name="T"/> as a root with the static HtmlRenderer (lifecycle included) over this rig's
        /// container for <paramref name="host"/>; <paramref name="plant"/> runs on the scope first (seed a singleton's
        /// state), and a browser caller is given the admin role so the page renders past its own gate.
        /// </summary>
        public async Task<string> RenderHtmlAsync<T>(HostEnvironmentInfo host, Action<IServiceProvider>? plant = null) where T : IComponent
        {
            await using var provider = Provider(host);
            var scope = provider.CreateScope();
            var state = scope.ServiceProvider.GetRequiredService<AppUserState>();
            if (host.IsBrowserHosted) state.SetRole("admin");
            plant?.Invoke(scope.ServiceProvider);
            await using var renderer = new HtmlRenderer(scope.ServiceProvider, provider.GetRequiredService<ILoggerFactory>());
            return await renderer.Dispatcher.InvokeAsync(async () => (await renderer.RenderComponentAsync<T>()).ToHtmlString());
        }

        /// <summary>A component instance with every [Inject] property resolved from <paramref name="sp"/>.</summary>
        public static T Create<T>(IServiceProvider sp) where T : ComponentBase, new()
        {
            var c = new T();
            foreach (var p in typeof(T).GetProperties(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic))
                if (p.IsDefined(typeof(InjectAttribute), inherit: true))
                    p.SetValue(c, sp.GetService(p.PropertyType));
            return c;
        }

        public static void SetField(object target, string name, object? value)
        {
            var f = target.GetType().GetField(name, BindingFlags.Instance | BindingFlags.NonPublic);
            Assert.NotNull(f);
            f!.SetValue(target, value);
        }

        internal sealed record ComponentFrame(Type Type, Dictionary<string, object?> Params);
        internal sealed record Tree(string Text, List<(string Name, object? Value)> Attributes, List<ComponentFrame> Components);

        /// <summary>The component's own render tree (children are frames, not rendered): its text, attributes and child components.</summary>
        public static Tree Build(ComponentBase c)
        {
            var b = new RenderTreeBuilder();
            typeof(ComponentBase).GetMethod("BuildRenderTree", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(c, new object[] { b });
            var frames = b.GetFrames();
            var text = new List<string>();
            var attrs = new List<(string, object?)>();
            var comps = new List<ComponentFrame>();
            ComponentFrame? open = null;
            for (var i = 0; i < frames.Count; i++)
            {
                var f = frames.Array[i];
                switch (f.FrameType)
                {
                    case RenderTreeFrameType.Text: text.Add(f.TextContent); open = null; break;
                    case RenderTreeFrameType.Markup: text.Add(f.MarkupContent); open = null; break;
                    case RenderTreeFrameType.Component: open = new ComponentFrame(f.ComponentType, new()); comps.Add(open); break;
                    case RenderTreeFrameType.Attribute:
                        attrs.Add((f.AttributeName, f.AttributeValue));
                        if (open != null) open.Params[f.AttributeName] = f.AttributeValue;
                        break;
                    default: open = null; break;
                }
            }
            return new Tree(string.Join(" ", text), attrs, comps);
        }

        private sealed class FixedNavigation : NavigationManager
        {
            public FixedNavigation() => Initialize("http://localhost/", "http://localhost/");
            protected override void NavigateToCore(string uri, NavigationOptions options) { }
            protected override void NavigateToCore(string uri, bool forceLoad) { }
        }
    }
}
