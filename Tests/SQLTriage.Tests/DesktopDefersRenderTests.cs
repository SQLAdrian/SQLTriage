/* In the name of God, the Merciful, the Compassionate */

using System.IO;
using System.Reflection;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using SQLTriage.Components.Shared;
using SQLTriage.Data;
using SQLTriage.Data.Models;
using SQLTriage.Data.Services;
using SQLTriage.Data.Services.Licensing;
using SQLTriage.Tests.Licensing;

namespace SQLTriage.Tests;

/// <summary>
/// T5 (lane desktop-defers-to-service, INV-DS5, F6, F12, A2). The REAL shared notice rendered through the house static
/// <see cref="HtmlRenderer"/>, with the host status driven by HostRole.StatusForTests (an AsyncLocal, this flow only). Run
/// on BOTH profiles: in the community build the free-edition switch still wins over the service line (T6). Then, from the
/// IL, every page F8 names as reading a deferred engine's memory renders the notice. Stage 2: T5b keeps ONE notice open and
/// flips the host state under it (S2-2: the notice follows HostRole.StateChanged), and the S2-3 rows name the host from the
/// lease's kind (the service, or a server console started with --server) in the notice, the mismatch line and the refusals.
/// </summary>
[PinsNoProductNumber("pins no number: asserts that each named reader page's render code OPENS LiveDataOffNotice (a presence), and "
    + "renders the notice's text, including after the host state flips under an open notice.")]
public sealed class DesktopDefersRenderTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "ddts-render-" + Guid.NewGuid().ToString("N"));
    private readonly List<IDisposable> _dispose = new();

    public DesktopDefersRenderTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        HostRole.StatusForTests.Value = null;
        HostRole.CommunityBuildForTests.Value = null;
        foreach (var d in _dispose) { try { d.Dispose(); } catch { /* best effort */ } }
        try { Directory.Delete(_dir, true); } catch { /* best effort */ }
    }

    private static HostEngineLease Lease(int build, string kind = HostEngineLease.KindService) => new()
    {
        Pid = 1, HostKind = kind, ExePath = "x", Build = build, LicenceTier = "Full",
        StartedUtc = new DateTime(2026, 10, 8, 0, 0, 0, DateTimeKind.Utc), HostRuns = HostRole.TwinSet.ToArray(),
        LiveTicks = HostRole.TwinSet.ToDictionary(n => n, _ => new TwinLiveTick { LastLiveTickUtc = DateTime.UtcNow, TickSeconds = 3600 }, StringComparer.Ordinal),
    };

    private async Task<string> RenderAsync(bool switchOn, bool deferredOnly)
    {
        var defsPath = Path.Combine(_dir, Guid.NewGuid().ToString("N") + "-alert-definitions.json");
        U3DefinitionsFiles.Write(defsPath, new AlertGlobalDefaults { CommunityAlertChecks = switchOn });
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton(new AlertDefinitionService(NullLogger<AlertDefinitionService>.Instance, defsPath));
        var provider = services.BuildServiceProvider();
        _dispose.Add(provider);
        await using var renderer = new HtmlRenderer(provider, provider.GetRequiredService<ILoggerFactory>());
        return await renderer.Dispatcher.InvokeAsync(async () =>
            (await renderer.RenderComponentAsync<LiveDataOffNotice>(ParameterView.FromDictionary(
                new Dictionary<string, object?> { [nameof(LiveDataOffNotice.DeferredOnly)] = deferredOnly }))).ToHtmlString());
    }

    private const string ServiceLine = "Monitoring is running in the SQLTriage service (build 4400, running since ";
    private const string FreeLine = "Live data is off.";

    [Fact]
    public async Task Deferred_showsTheServiceLine_withTierAndWhoseSettings()
    {
        HostRole.StatusForTests.Value = new HostLeaseStatus(LeaseVerdict.Verified, Lease(4400), "test");
        var html = await RenderAsync(switchOn: true, deferredOnly: true);
        Assert.Contains(ServiceLine, html, StringComparison.Ordinal);
        Assert.Contains("It runs at the Full tier.", html, StringComparison.Ordinal);   // A2
        Assert.Contains("come from the service&#x27;s Windows account", html, StringComparison.Ordinal);   // A2
        Assert.DoesNotContain(FreeLine, html, StringComparison.Ordinal);
    }

    [Fact]
    public async Task BuildMismatch_saysBothAreWatching()
    {
        HostRole.StatusForTests.Value = new HostLeaseStatus(LeaseVerdict.BuildMismatch, Lease(4399), "test");
        var html = await RenderAsync(switchOn: true, deferredOnly: true);
        Assert.Contains("The SQLTriage service is build 4399, this window is build " + HostRole.OwnBuild + ": both are watching.", html, StringComparison.Ordinal);
        Assert.DoesNotContain(ServiceLine, html, StringComparison.Ordinal);
    }

    [Fact]
    public async Task NoLease_showsNothing()
    {
        HostRole.StatusForTests.Value = new HostLeaseStatus(LeaseVerdict.NoLease, null, "test");
        var html = await RenderAsync(switchOn: true, deferredOnly: false);
        Assert.DoesNotContain("data-host-role", html, StringComparison.Ordinal);
        Assert.DoesNotContain(FreeLine, html, StringComparison.Ordinal);
    }

    /// <summary>T6: in the free edition with the switch off, the switch line wins (the desktop is off anyway), and a
    /// DeferredOnly page shows nothing. In the full edition the switch does not exist, so the service line shows.</summary>
    [Fact]
    public async Task SwitchOff_inTheFreeEdition_theSwitchLineWins()
    {
        HostRole.StatusForTests.Value = new HostLeaseStatus(LeaseVerdict.Verified, Lease(4400), "test");
        var full = await RenderAsync(switchOn: false, deferredOnly: false);
        var deferredOnly = await RenderAsync(switchOn: false, deferredOnly: true);
        if (BuildModules.Community)
        {
            Assert.Contains(FreeLine, full, StringComparison.Ordinal);
            Assert.DoesNotContain(ServiceLine, full, StringComparison.Ordinal);
            Assert.DoesNotContain("free-state-banner", deferredOnly, StringComparison.Ordinal);
        }
        else
        {
            Assert.Contains(ServiceLine, full, StringComparison.Ordinal);
            Assert.Contains(ServiceLine, deferredOnly, StringComparison.Ordinal);
        }
    }

    /// <summary>S2-3: a --server console is named as one, without the service-account clause, in the notice, the mismatch
    /// line and both refusals; the service keeps its own wording.</summary>
    [Fact]
    public async Task AServerConsoleHost_isNamedAsOne_inEveryLine()
    {
        HostRole.StatusForTests.Value = new HostLeaseStatus(LeaseVerdict.Verified, Lease(4400, HostEngineLease.KindServer), "test");
        var html = await RenderAsync(switchOn: true, deferredOnly: true);
        Assert.Contains("Monitoring is running in a SQLTriage server console (--server) (build 4400, running since ", html, StringComparison.Ordinal);
        Assert.Contains("takes over by itself if the server console stops.", html, StringComparison.Ordinal);
        Assert.DoesNotContain("Windows account", html, StringComparison.Ordinal);
        Assert.DoesNotContain("SQLTriage service", html, StringComparison.Ordinal);

        HostRole.StatusForTests.Value = new HostLeaseStatus(LeaseVerdict.BuildMismatch, Lease(4399, HostEngineLease.KindServer), "test");
        html = await RenderAsync(switchOn: true, deferredOnly: true);
        Assert.Contains("A SQLTriage server console (--server) is build 4399, this window is build " + HostRole.OwnBuild + ": both are watching.", html, StringComparison.Ordinal);

        var server = Lease(4400, HostEngineLease.KindServer);
        Assert.Equal("A SQLTriage server console (--server) on this computer runs monitoring for this install, so this window does not start or run it. "
            + "It takes over by itself if the server console stops.", HostRole.HostOwnsMonitoring(server));
        Assert.Equal("A SQLTriage server console (--server) owns acknowledgement while it runs monitoring.", HostRole.HostOwnsAcknowledgement(server));
        var service = Lease(4400);
        Assert.Equal("The SQLTriage service on this computer runs monitoring for this install, so this window does not start or run it. "
            + "It takes over by itself if the service stops.", HostRole.HostOwnsMonitoring(service));
        Assert.Equal("The SQLTriage service owns acknowledgement while it runs monitoring.", HostRole.HostOwnsAcknowledgement(service));
    }

    /// <summary>T5b (S2-2, verifier D1): ONE notice stays open while the host state flips under it. HostRole.StateChanged
    /// is the one change source; the notice must re-render on it both ways, for the deferred line and the mismatch line.</summary>
    [Fact]
    public async Task T5b_AnOpenNotice_followsTheHostStateBothWays()
    {
        var defsPath = Path.Combine(_dir, Guid.NewGuid().ToString("N") + "-alert-definitions.json");
        U3DefinitionsFiles.Write(defsPath, new AlertGlobalDefaults { CommunityAlertChecks = true });
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton(new AlertDefinitionService(NullLogger<AlertDefinitionService>.Instance, defsPath));
        var provider = services.BuildServiceProvider();
        _dispose.Add(provider);
        await using var renderer = new HtmlRenderer(provider, provider.GetRequiredService<ILoggerFactory>());

        var none = new HostLeaseStatus(LeaseVerdict.NoLease, null, "test");
        HostRole.StatusForTests.Value = none;
        var root = await renderer.Dispatcher.InvokeAsync(() => renderer.RenderComponentAsync<LiveDataOffNotice>(ParameterView.FromDictionary(
            new Dictionary<string, object?> { [nameof(LiveDataOffNotice.DeferredOnly)] = true })));
        async Task<string> Now() => await renderer.Dispatcher.InvokeAsync(() => root.ToHtmlString());
        async Task<string> FlipTo(HostLeaseStatus s)
        {
            HostRole.StatusForTests.Value = s;
            HostRole.RaiseStateChanged();
            await renderer.Dispatcher.InvokeAsync(() => { });   // let the re-render the notice queued run
            return await Now();
        }

        Assert.DoesNotContain("data-host-role", await Now(), StringComparison.Ordinal);
        Assert.Contains(ServiceLine, await FlipTo(new HostLeaseStatus(LeaseVerdict.Verified, Lease(4400), "test")), StringComparison.Ordinal);
        Assert.DoesNotContain("data-host-role", await FlipTo(none), StringComparison.Ordinal);
        Assert.Contains("data-host-role=\"build-mismatch\"", await FlipTo(new HostLeaseStatus(LeaseVerdict.BuildMismatch, Lease(4399), "test")), StringComparison.Ordinal);
        Assert.DoesNotContain("data-host-role", await FlipTo(none), StringComparison.Ordinal);
    }

    /// <summary>The pages F8 names as readers of a deferred engine's memory render the one notice (from the IL: their
    /// BuildRenderTree opens the LiveDataOffNotice component). A page pruned from this profile is skipped.</summary>
    [Theory]
    [InlineData("SQLTriage.Pages.Alerts")]
    [InlineData("SQLTriage.Pages.AlertsNoc")]
    [InlineData("SQLTriage.Pages.ScheduledTasks")]
    [InlineData("SQLTriage.Pages.CapacityConsolidation")]
    [InlineData("SQLTriage.Pages.DbaDashboard")]
    [InlineData("SQLTriage.Pages.CioDashboard")]
    public void EveryReaderPage_rendersTheNotice(string page)
    {
        var g = U3IlGraph.Product();
        var t = g.Asm.GetType(page);
        if (t == null) return;   // pruned from this build profile (operations off in community)
        var opens = g.Types.Where(x => U3IlGraph.Root(x) == t).SelectMany(I1ConfigStoreAnalyzer.DeclaredMethods)
            .SelectMany(m => g.BodyCalls(m))
            .Any(c => c.Callee is MethodInfo mi && mi.IsGenericMethod && mi.Name == "OpenComponent"
                      && mi.GetGenericArguments()[0] == typeof(LiveDataOffNotice));
        Assert.True(opens, $"{page} reads a deferred engine's memory but does not render LiveDataOffNotice (INV-DS5).");
    }

    // ── lane desktop-borrows-service-licence-tier: the borrowed labels, rendered (C4, H1, H2, H5) ───────────────────

    /// <summary>A lease a Free window may borrow from: verified by the caller's status, heartbeat fresh NOW.</summary>
    /// <summary>A Full host lease to borrow from. Also pins the FULL-build borrow rules for this flow
    /// (HostRole.CommunityBuildForTests = false): these rows test the borrowed labels a Full build shows, on both test
    /// axes; the Community build borrows nothing (BorrowedLicenceTests.S0_TheCommunityBuild_borrowsNothing).</summary>
    private static HostEngineLease BorrowLease(string kind = HostEngineLease.KindService, string? state = "Available")
    {
        HostRole.CommunityBuildForTests.Value = false;
        return new()
        {
            Pid = 1, HostKind = kind, ExePath = "x", Build = 4400, LicenceTier = "Full", LicenceState = state,
            StartedUtc = new DateTime(2026, 10, 8, 0, 0, 0, DateTimeKind.Utc), HeartbeatUtc = DateTime.UtcNow,
            HostRuns = HostRole.TwinSet.ToArray(),
            LiveTicks = HostRole.TwinSet.ToDictionary(n => n, _ => new TwinLiveTick { LastLiveTickUtc = DateTime.UtcNow, TickSeconds = 3600 }, StringComparer.Ordinal),
        };
    }

    private static FakeBundleAccessor FreeBundle() => new() { Tier = Tier.Free, IsUnlocked = true };

    /// <summary>Every verdict but Verified, from the enum, as names (LeaseVerdict is internal to the product).</summary>
    public static IEnumerable<object[]> EveryVerdictButVerified
        => Enum.GetValues<LeaseVerdict>().Where(v => v != LeaseVerdict.Verified).Select(v => new object[] { v.ToString() });

    /// <summary>B-NOTICE: a Full state says the Full tier, a demo state says "demo" (never a customer licence).</summary>
    [Fact]
    public async Task TheNotice_saysDemoForADemoHost()
    {
        HostRole.CommunityBuildForTests.Value = false;   // the Full-build rules on both axes (see BorrowLease)
        var full = Lease(4400);
        full.LicenceState = "Available";
        HostRole.StatusForTests.Value = new HostLeaseStatus(LeaseVerdict.Verified, full, "test");
        Assert.Contains("It runs at the Full tier.", await RenderAsync(switchOn: true, deferredOnly: true), StringComparison.Ordinal);

        var demo = Lease(4400);
        demo.LicenceState = "DemoLicence";
        HostRole.StatusForTests.Value = new HostLeaseStatus(LeaseVerdict.Verified, demo, "test");
        var html = await RenderAsync(switchOn: true, deferredOnly: true);
        Assert.Contains("It runs a Full demo licence.", html, StringComparison.Ordinal);
        Assert.DoesNotContain("It runs at the Full tier.", html, StringComparison.Ordinal);
    }

    private async Task<(HtmlRenderer Renderer, Microsoft.AspNetCore.Components.Web.HtmlRendering.HtmlRootComponent Root)> OpenPillAsync(
        IBundleAccessor bundle, ServerConnectionManager? connections = null)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton(bundle);
        services.AddSingleton(connections ?? new ServerConnectionManager(NullLogger<ServerConnectionManager>.Instance, null,
            Path.Combine(_dir, Guid.NewGuid().ToString("N") + "-server-connections.json")));
        services.AddSingleton(new CheckRepositoryService(NullLogger<CheckRepositoryService>.Instance));
        services.AddSingleton(new UserSettingsService(Path.Combine(_dir, Guid.NewGuid().ToString("N") + "-user-settings.json")));
        services.AddScoped<NavigationManager>(_ => new FixedNavigationManager());
        services.AddScoped<Microsoft.JSInterop.IJSRuntime>(_ => new FakeJsRuntime());
        var provider = services.BuildServiceProvider();
        _dispose.Add(provider);
        var renderer = new HtmlRenderer(provider, provider.GetRequiredService<ILoggerFactory>());
        _dispose.Insert(0, renderer);   // disposed first: the pill unsubscribes from HostRole.StateChanged
        _lastProvider = provider;
        var root = await renderer.Dispatcher.InvokeAsync(() => renderer.RenderComponentAsync<FreeStateBanner>(ParameterView.FromDictionary(
            new Dictionary<string, object?> { [nameof(FreeStateBanner.HeaderPill)] = true })));
        await root.QuiescenceTask;
        return (renderer, root);
    }

    private async Task<string> RenderPillAsync(IBundleAccessor bundle, ServerConnectionManager? connections = null)
    {
        var (renderer, root) = await OpenPillAsync(bundle, connections);
        return System.Net.WebUtility.HtmlDecode(await renderer.Dispatcher.InvokeAsync(() => root.ToHtmlString()));
    }

    private const string ServiceTierMark = "data-host-role=\"service-tier\"";

    private IServiceProvider? _lastProvider;

    /// <summary>B-PILL: beside a verified Full host the header pill is the host's sentence, naming the host by its kind.</summary>
    [Theory]
    [InlineData(HostEngineLease.KindService, "Available")]
    [InlineData(HostEngineLease.KindServer, "Available")]
    [InlineData(HostEngineLease.KindService, "DemoLicence")]
    public async Task ThePill_besideAVerifiedFullHost_saysTheHostsTier(string kind, string state)
    {
        HostRole.StatusForTests.Value = new HostLeaseStatus(LeaseVerdict.Verified, BorrowLease(kind, state), "test");
        var html = await RenderPillAsync(FreeBundle());
        var tier = state == "DemoLicence" ? ServiceTier.FullDemoService : ServiceTier.FullService;
        Assert.Contains(ServiceTierMark, html, StringComparison.Ordinal);
        Assert.Contains(ServiceTierCopy.PillText(tier, kind, 0), html, StringComparison.Ordinal);
        Assert.Contains(kind == HostEngineLease.KindServer ? "A SQLTriage server console (--server) on this PC" : "The SQLTriage service on this PC",
            html, StringComparison.Ordinal);
    }

    /// <summary>D5/D10/D12 inverted (lane bundle-community-public-download A7): the free edition hides no SQL instance, so
    /// beside a verified Full host a Free window with three servers set up says no count (the count clause is deleted).</summary>
    [Fact]
    public async Task ThePill_saysNoCount_whenTheFreeEditionHidesNothing()
    {
        HostRole.StatusForTests.Value = new HostLeaseStatus(LeaseVerdict.Verified, BorrowLease(), "test");
        var bundle = FreeBundle();
        var connections = WithServers(bundle, "SQL-A", "SQL-B", "SQL-C");
        var html = await RenderPillAsync(bundle, connections);
        Assert.Contains(ServiceTierMark, html, StringComparison.Ordinal);   // HARNESS: the pill renders
        Assert.Contains(ServiceTierCopy.PillText(ServiceTier.FullService, HostEngineLease.KindService, 0), html, StringComparison.Ordinal);
        Assert.DoesNotContain("more SQL instance", html, StringComparison.Ordinal);
    }

    /// <summary>D1: no seat register, no count clause (and the pill still renders).</summary>
    [Fact]
    public async Task ThePill_withNothingLeftOut_saysNoCount()
    {
        HostRole.StatusForTests.Value = new HostLeaseStatus(LeaseVerdict.Verified, BorrowLease(), "test");
        var html = await RenderPillAsync(FreeBundle());
        Assert.Contains(ServiceTierMark, html, StringComparison.Ordinal);
        Assert.DoesNotContain("more SQL instance", html, StringComparison.Ordinal);
    }

    private ServerConnectionManager WithServers(IBundleAccessor bundle, params string[] servers)
    {
        var name = Guid.NewGuid().ToString("N");
        var seats = new SeatRegister(bundle, NullLogger<SeatRegister>.Instance,
            dbPath: Path.Combine(_dir, name + ".db"), keyPath: Path.Combine(_dir, name + ".key"));
        var list = servers.Select(s => new ServerConnection
        {
            Id = Guid.NewGuid().ToString(), ServerNames = s, UseWindowsAuthentication = true, ConnectionTimeout = 2, IsEnabled = true,
        }).ToList();
        var path = Path.Combine(_dir, name + "-server-connections.json");
        File.WriteAllText(path, System.Text.Json.JsonSerializer.Serialize(list));
        return new ServerConnectionManager(NullLogger<ServerConnectionManager>.Instance, seats, path);
    }

    /// <summary>INV-B4: under every non-verified verdict the pill is the window's own (no host sentence).</summary>
    [Theory]
    [MemberData(nameof(EveryVerdictButVerified))]
    public async Task ThePill_underAnyOtherVerdict_isTheWindowsOwn(string verdict)
    {
        HostRole.StatusForTests.Value = new HostLeaseStatus(LeaseVerdict.Verified, BorrowLease(), "test");
        Assert.Contains(ServiceTierMark, await RenderPillAsync(FreeBundle()), StringComparison.Ordinal);   // HARNESS
        HostRole.StatusForTests.Value = new HostLeaseStatus(Enum.Parse<LeaseVerdict>(verdict), BorrowLease(), "test");
        Assert.DoesNotContain(ServiceTierMark, await RenderPillAsync(FreeBundle()), StringComparison.Ordinal);
    }

    /// <summary>H2: ONE open pill follows the host both ways (HostRole.StateChanged, as T5b for the notice).</summary>
    [Fact]
    public async Task AnOpenPill_followsTheHostBothWays()
    {
        var none = new HostLeaseStatus(LeaseVerdict.NoLease, null, "test");
        HostRole.StatusForTests.Value = none;
        var (renderer, root) = await OpenPillAsync(FreeBundle());
        async Task<string> FlipTo(HostLeaseStatus s)
        {
            HostRole.StatusForTests.Value = s;
            HostRole.RaiseStateChanged();
            await renderer.Dispatcher.InvokeAsync(() => { });
            return await renderer.Dispatcher.InvokeAsync(() => root.ToHtmlString());
        }

        Assert.DoesNotContain(ServiceTierMark, await renderer.Dispatcher.InvokeAsync(() => root.ToHtmlString()), StringComparison.Ordinal);
        Assert.Contains(ServiceTierMark, await FlipTo(new HostLeaseStatus(LeaseVerdict.Verified, BorrowLease(), "test")), StringComparison.Ordinal);
        Assert.DoesNotContain(ServiceTierMark, await FlipTo(none), StringComparison.Ordinal);
    }

    /// <summary>B-BADGE: the badge's two display members, per host kind and tier; null (the own badge) for every other
    /// verdict, a stale heartbeat and a window with its own Full licence.</summary>
    [Fact]
    public void TheBadge_saysTheHostsTier_onlyBesideAVerifiedFreshFullHost()
    {
        var free = FreeBundle();
        HostRole.StatusForTests.Value = new HostLeaseStatus(LeaseVerdict.Verified, BorrowLease(), "test");
        Assert.Equal("Full (service)", SQLTriage.Components.Layout.NavMenu.BorrowedBadgeText(free));
        Assert.Equal(ServiceTierCopy.BadgeTitle(ServiceTier.FullService, HostEngineLease.KindService), SQLTriage.Components.Layout.NavMenu.BorrowedBadgeTitle(free));
        Assert.Null(SQLTriage.Components.Layout.NavMenu.BorrowedBadgeText(new FakeBundleAccessor { Tier = Tier.Full }));   // own Full keeps its own

        HostRole.StatusForTests.Value = new HostLeaseStatus(LeaseVerdict.Verified, BorrowLease(HostEngineLease.KindServer), "test");
        Assert.Equal("Full (server console)", SQLTriage.Components.Layout.NavMenu.BorrowedBadgeText(free));
        HostRole.StatusForTests.Value = new HostLeaseStatus(LeaseVerdict.Verified, BorrowLease(state: "DemoLicence"), "test");
        Assert.Equal("Full demo (service)", SQLTriage.Components.Layout.NavMenu.BorrowedBadgeText(free));

        var stale = BorrowLease();
        stale.HeartbeatUtc = DateTime.UtcNow - HostRole.MinStaleWindow - TimeSpan.FromMinutes(1);
        HostRole.StatusForTests.Value = new HostLeaseStatus(LeaseVerdict.Verified, stale, "test");
        Assert.Null(SQLTriage.Components.Layout.NavMenu.BorrowedBadgeText(free));

        foreach (var v in Enum.GetValues<LeaseVerdict>().Where(v => v != LeaseVerdict.Verified))
        {
            HostRole.StatusForTests.Value = new HostLeaseStatus(v, BorrowLease(), "test");
            Assert.Null(SQLTriage.Components.Layout.NavMenu.BorrowedBadgeText(free));
            Assert.Null(SQLTriage.Components.Layout.NavMenu.BorrowedBadgeTitle(free));
        }
    }

    /// <summary>NavMenu is not rendered here (seventeen injected services): from the IL, the badge's markup properties read
    /// the two display members, and the component subscribes to HostRole.StateChanged (H2). ActivateFullAuditCard (full
    /// profile only) subscribes too.</summary>
    [Fact]
    public void TheBadgeMarkup_readsTheDisplayMembers_andFollowsTheHost()
    {
        var g = U3IlGraph.Product();
        bool Calls(Type t, string method, Func<MethodBase, bool> callee)
            => I1ConfigStoreAnalyzer.DeclaredMethods(t).Where(m => m.Name == method).SelectMany(m => g.BodyCalls(m)).Any(c => callee(c.Callee));
        var nav = typeof(SQLTriage.Components.Layout.NavMenu);
        Assert.True(Calls(nav, "get__badgeText", m => m.DeclaringType == nav && m.Name == nameof(SQLTriage.Components.Layout.NavMenu.BorrowedBadgeText)));
        Assert.True(Calls(nav, "get__badgeTitle", m => m.DeclaringType == nav && m.Name == nameof(SQLTriage.Components.Layout.NavMenu.BorrowedBadgeTitle)));
        Assert.True(Calls(nav, "get__badgeClass", m => m.DeclaringType == nav && m.Name == nameof(SQLTriage.Components.Layout.NavMenu.BorrowedBadgeText)));
        static bool Subscribes(MethodBase m) => m.DeclaringType == typeof(HostRole) && m.Name == "add_StateChanged";
        Assert.True(Calls(nav, "OnInitialized", Subscribes), "NavMenu must follow HostRole.StateChanged (H2).");
        var card = g.Asm.GetType("SQLTriage.Components.Shared.ActivateFullAuditCard");
        if (card != null) Assert.True(Calls(card, "OnInitialized", Subscribes), "ActivateFullAuditCard must follow HostRole.StateChanged (H2).");
    }

    private sealed class FixedNavigationManager : NavigationManager
    {
        public FixedNavigationManager() => Initialize("http://localhost/", "http://localhost/");
        // D12: a navigation raises LocationChanged, as the real router does.
        protected override void NavigateToCore(string uri, bool forceLoad) { Uri = ToAbsoluteUri(uri).ToString(); NotifyLocationChanged(false); }
    }
}
