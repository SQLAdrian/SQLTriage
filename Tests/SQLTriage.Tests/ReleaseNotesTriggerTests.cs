/* In the name of God, the Merciful, the Compassionate */

using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using SQLTriage.Components.Layout;
using SQLTriage.Components.Shared;
using SQLTriage.Data;
using SQLTriage.Data.Models;
using SQLTriage.Data.Services;
using Xunit;

namespace SQLTriage.Tests
{
    /// <summary>
    /// When MainLayout opens the What's new window (lane bundle-whats-new-kit, ruling M3: a content key). The window
    /// opens when the stored LastSeenVersion differs from <see cref="ReleaseNotesKey.Current"/>, and closing it stores
    /// that same key. All three MainLayout sites (OnInitializedAsync, OnOnboardingComplete, OnReleaseNotesClosed) call
    /// <see cref="ReleaseNotesKey.Current"/>; the last two tests prove the key one stores is the key the others compare.
    ///
    /// <para>The shell rig is MainLayoutErrorBoundaryTests' (the REAL MainLayout over the real DI graph, static
    /// HtmlRenderer), pinned to a route with no page so the Router renders NotFound and no page runs, with one server
    /// configured so the What's new branch (not first-run setup) is the one taken. The installed version.json comes from
    /// <see cref="ReleaseNotesKey.InstalledJsonForThisAsyncFlow"/>, set inside the dispatcher: several licensing tests
    /// write the test host's own config/version.json, so the real file cannot be the fixture. A fixture that did not
    /// reach the layout fails loudly both ways: the open cases assert the fixture's own marker text, and the shut cases
    /// store the fixture's key, which the host's file would not match.</para>
    ///
    /// Rows: S1 (fresh install, after onboarding), S2 (old stored form, same version), S3 (stored = current), S4 (same
    /// version, new text), S10 (Don't show again), S11 (no settings permission), S20/S21 (any other stored key opens, by
    /// equality), S22 (fresh install with servers already configured).
    /// </summary>
    public sealed class ReleaseNotesTriggerTests : IDisposable
    {
        private const string Marker = "Trigger marker item.";
        private const string ModalClass = "release-notes-modal";
        private static readonly string FixtureJson =
            ReleaseNotesFixtures.Json("0.99.5", new[] { Marker + " Body of the marker item." },
                ("0.99.4", new[] { "Trigger earlier item. Body of the earlier item." }));

        private readonly List<string> _dirs = new();

        public void Dispose()
        {
            foreach (var dir in _dirs)
            {
                try { if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true); }
                catch { /* a locked temp file is not a test failure */ }
            }
        }

        private string NewDir()
        {
            var dir = Path.Combine(Path.GetTempPath(), "_sqlt_whatsnew_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(dir);
            _dirs.Add(dir);
            return dir;
        }

        private UserSettingsService NewSettings(string dir, string? lastSeen, bool showOnUpdate = true)
        {
            var settings = new UserSettingsService(Path.Combine(dir, "user-settings.json"));
            if (lastSeen != null) settings.SetLastSeenVersion(lastSeen);
            if (!showOnUpdate) settings.SetShowReleaseNotesOnUpdate(false);
            return settings;
        }

        /// <summary>Renders the shell with one server configured, the given stored key, and the fixture as the installed file.</summary>
        private async Task<string> RenderShellAsync(string? lastSeen, HostEnvironmentInfo host, bool showOnUpdate = true)
        {
            var services = new ServiceCollection();
            services.AddLogging(b => b.SetMinimumLevel(Microsoft.Extensions.Logging.LogLevel.None));
            var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>()).Build();
            services.AddSingleton<IConfiguration>(configuration);

            services.AddScoped<NavigationManager>(_ => new BootstrapPostureBannerRenderTests.FixedNavigationManager("/__whats-new-trigger-test"));
            services.AddScoped<Microsoft.JSInterop.IJSRuntime>(_ => new FakeJsRuntime());
            services.AddSingleton<Microsoft.AspNetCore.Components.Routing.INavigationInterception, BootstrapPostureBannerRenderTests.StubNavigationInterception>();
            services.AddSingleton<Microsoft.AspNetCore.Components.Routing.IScrollToLocationHash, BootstrapPostureBannerRenderTests.StubScrollToLocationHash>();
            services.AddSingleton<IErrorBoundaryLogger, BootstrapPostureBannerRenderTests.StubErrorBoundaryLogger>();

            services.AddSharedServices(configuration);

            // Registered AFTER AddSharedServices: the last registration wins in MS.DI.
            var dir = NewDir();
            services.AddSingleton(NewSettings(dir, lastSeen, showOnUpdate));
            services.AddSingleton(new InstallProvenanceService(dir));
            services.AddSingleton(host);

            var connections = new ServerConnectionManager(NullLogger<ServerConnectionManager>.Instance,
                seats: null, connectionsFilePath: Path.Combine(dir, "server-connections.json"));
            connections.AddConnection(new ServerConnection
            {
                Id = Guid.NewGuid().ToString(), ServerNames = @"WHATSNEW-TRIGGER\SQL1", UseWindowsAuthentication = true, IsEnabled = true,
            });
            Assert.Single(connections.GetConnections());
            services.AddSingleton(connections);

            await using var provider = services.BuildServiceProvider();
            var scope = provider.CreateScope();
            await using var renderer = new HtmlRenderer(scope.ServiceProvider, provider.GetRequiredService<ILoggerFactory>());

            return await renderer.Dispatcher.InvokeAsync(async () =>
            {
                using var seam = ReleaseNotesKey.InstalledJsonForThisAsyncFlow(FixtureJson);
                var output = await renderer.RenderComponentAsync<MainLayout>();
                return output.ToHtmlString();
            });
        }

        private static void AssertOpen(string html)
        {
            Assert.Contains(ModalClass, html);
            Assert.Contains("<strong>" + Marker + "</strong>", html);   // the fixture reached the window
        }

        /// <summary>S22 (and S1's comparison): a never-closed install with servers already configured opens on first load.</summary>
        [Fact]
        public async Task S22_AFreshInstallWithServersOpensTheWindow()
            => AssertOpen(await RenderShellAsync(lastSeen: null, HostEnvironmentInfo.Desktop));

        /// <summary>S2: closed on 4997..5254, so it stored "0.99.5". The same version with a content key opens once.</summary>
        [Fact]
        public async Task S2_TheOldStoredFormOfTheSameVersionOpensTheWindow()
            => AssertOpen(await RenderShellAsync(lastSeen: "0.99.5", HostEnvironmentInfo.Desktop));

        /// <summary>S3: the stored key is this file's key, so the window stays shut.</summary>
        [Fact]
        public async Task S3_TheStoredKeyOfThisTextKeepsTheWindowShut()
        {
            var html = await RenderShellAsync(lastSeen: ReleaseNotesKey.From(FixtureJson), HostEnvironmentInfo.Desktop);
            Assert.DoesNotContain(ModalClass, html);
            Assert.Contains("app-layout", html);   // the shell itself rendered
        }

        /// <summary>S4: the install closed the window on an earlier kit of the SAME version, whose list had one item fewer.</summary>
        [Fact]
        public async Task S4_TheKeyOfOlderTextUnderTheSameVersionOpensTheWindow()
        {
            var olderKit = ReleaseNotesFixtures.Json("0.99.5", Array.Empty<string>(),
                ("0.99.4", new[] { "Trigger earlier item. Body of the earlier item." }));
            Assert.StartsWith("0.99.5", ReleaseNotesKey.From(olderKit));
            AssertOpen(await RenderShellAsync(lastSeen: ReleaseNotesKey.From(olderKit), HostEnvironmentInfo.Desktop));
        }

        /// <summary>S4, S20, S21: any other stored key (same version and other text, a newer build after a rollback) opens it once.</summary>
        [Theory]
        [InlineData("0.99.5#000000000000")]
        [InlineData("0.99.6#0123456789ab")]
        [InlineData("0.99.5.5300")]
        public async Task S4_S20_S21_AnyOtherStoredKeyOpensTheWindow(string lastSeen)
            => AssertOpen(await RenderShellAsync(lastSeen, HostEnvironmentInfo.Desktop));

        /// <summary>S10: Don't show this again keeps it shut whatever the key.</summary>
        [Fact]
        public async Task S10_DontShowAgainKeepsTheWindowShut()
            => Assert.DoesNotContain(ModalClass, await RenderShellAsync(lastSeen: "0.99.5", HostEnvironmentInfo.Desktop, showOnUpdate: false));

        /// <summary>S11: a browser caller without the settings permission never sees the window (ShellGate), whatever the key.</summary>
        [Fact]
        public async Task S11_ACallerWithoutTheSettingsPermissionDoesNotSeeTheWindow()
        {
            if (!OperatingSystem.IsWindows()) return;
            var html = await RenderShellAsync(lastSeen: "0.99.5", HostEnvironmentInfo.BrowserHosted);
            Assert.Contains("app-layout", html);
            Assert.DoesNotContain(ModalClass, html);
        }

        // ── The handlers: the key one stores is the key the others compare ─────────────────────────────────────────

        /// <summary>The real MainLayout with only the two services these handlers read; the desktop host is authorized.</summary>
        private static async Task<MainLayout> NewLayoutAsync(UserSettingsService settings)
        {
            var rbac = new RbacService(NullLogger<RbacService>.Instance,
                Path.Combine(Path.GetTempPath(), "_sqlt_whatsnew_" + Guid.NewGuid().ToString("N") + "-cfg.json"),
                Path.Combine(Path.GetTempPath(), "_sqlt_whatsnew_" + Guid.NewGuid().ToString("N") + "-users.json"));
            var state = new AppUserState(HostEnvironmentInfo.Desktop, rbac, new ServiceCollection().BuildServiceProvider(),
                NullLogger<AppUserState>.Instance);
            await state.InitAsync();
            Assert.True(state.IsAuthorized("settings"));

            var layout = new MainLayout();
            Set(layout, "UserState", state);
            Set(layout, "UserSettings", settings);
            return layout;
        }

        private static void Set(object target, string property, object value)
        {
            var p = target.GetType().GetProperty(property, BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
            Assert.True(p != null, "MainLayout has no property " + property + "; the test moves with the injection.");
            p!.SetValue(target, value);
        }

        /// <summary>
        /// Invokes a private handler. The handler ends with StateHasChanged, which throws on a component that no renderer
        /// has attached ("The render handle is not yet assigned."); that comes after the work under test, so it is the only
        /// exception allowed.
        /// </summary>
        private static void Invoke(MainLayout layout, string handler, params object?[] args)
        {
            var m = typeof(MainLayout).GetMethod(handler, BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
            Assert.True(m != null, "MainLayout has no handler " + handler + "; the test moves with it.");
            try { m!.Invoke(layout, args); }
            catch (TargetInvocationException ex) when (ex.InnerException is InvalidOperationException) { }
        }

        private static bool ShowReleaseNotes(MainLayout layout)
        {
            var f = typeof(MainLayout).GetField("_showReleaseNotes", BindingFlags.Instance | BindingFlags.NonPublic);
            Assert.True(f != null, "MainLayout has no _showReleaseNotes field; the test moves with it.");
            return (bool)f!.GetValue(layout)!;
        }

        /// <summary>
        /// S2 then S3 through the handlers: closing stores the content key (not the bare version), and after that the
        /// post-onboarding check, which reads the same helper, finds nothing pending. Before closing it found the window due (S1).
        /// </summary>
        [Fact]
        public async Task S1_S2_S3_ClosingStoresTheKeyTheOtherSitesCompare()
        {
            using var seam = ReleaseNotesKey.InstalledJsonForThisAsyncFlow(FixtureJson);
            var settings = NewSettings(NewDir(), lastSeen: null);

            var beforeClose = await NewLayoutAsync(settings);
            Invoke(beforeClose, "OnOnboardingComplete");
            Assert.True(ShowReleaseNotes(beforeClose), "S1: a never-closed install did not find What's new due after onboarding");

            Invoke(await NewLayoutAsync(settings), "OnReleaseNotesClosed", false);
            Assert.Equal(ReleaseNotesKey.From(FixtureJson), settings.GetLastSeenVersion());
            Assert.NotEqual("0.99.5", settings.GetLastSeenVersion());
            Assert.True(settings.GetShowReleaseNotesOnUpdate());

            var afterClose = await NewLayoutAsync(settings);
            Invoke(afterClose, "OnOnboardingComplete");
            Assert.False(ShowReleaseNotes(afterClose), "S3: the key stored on close did not match the key compared after onboarding");
        }

        /// <summary>With no installed file (S6) closing stores nothing, as before.</summary>
        [Fact]
        public async Task S6_ClosingWithNoFileStoresNothing()
        {
            using var seam = ReleaseNotesKey.InstalledJsonForThisAsyncFlow(null);
            var settings = NewSettings(NewDir(), lastSeen: "0.99.5");
            Invoke(await NewLayoutAsync(settings), "OnReleaseNotesClosed", false);
            Assert.Equal("0.99.5", settings.GetLastSeenVersion());
        }
    }
}
