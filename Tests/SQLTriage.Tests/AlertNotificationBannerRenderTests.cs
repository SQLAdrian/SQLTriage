/* In the name of God, the Merciful, the Compassionate */

using System.IO;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using SQLTriage.Components.Shared;
using SQLTriage.Data;
using SQLTriage.Data.Models;
using SQLTriage.Data.Services;

namespace SQLTriage.Tests;

/// <summary>
/// T13 (lane service-first-U3; INV-E2, INV-N1, E27, E28a, E29a). The REAL banner component and the REAL free pages,
/// rendered through the house static <see cref="HtmlRenderer"/> (there is no bUnit). The rows are per build profile,
/// because the parts are pruned by BuildModules constants: the lane runs this class on BOTH profiles, so the full rows
/// run in the full build and the community rows in the community build, each against the real constants.
/// </summary>
public sealed class AlertNotificationBannerRenderTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "u3-bannerrender-" + Guid.NewGuid().ToString("N"));
    private readonly List<IDisposable> _dispose = new();

    private const string Recommended = "Recommended notification settings.";
    private const string NoChannel = "no notification channel is switched on";
    /// <summary>A1 (lane bundle-alert-channels-and-sealed-secrets): channels are on, but enabled alerts reach none of them.
    /// Rendered by NowhereToGoRoutingBannerTests.</summary>
    internal const string NAlerts = "enabled alert reaches no notification channel, so nobody is told when it fires.";
    private const string CommunityNotice = "Background checks and pop-up alerts are now off in the free edition until you switch them on.";
    private const string LiveDataOff = "Live data is off. Turn on Watch my servers and pop up alerts in Settings &gt; General.";

    public AlertNotificationBannerRenderTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        foreach (var d in _dispose) { try { d.Dispose(); } catch { /* best effort */ } }
        try { Directory.Delete(_dir, recursive: true); } catch { /* best effort */ }
    }

    // One enabled alert, as every real install has (lane bundle-alert-channels-and-sealed-secrets A1): the nowhere part
    // counts enabled alerts that reach no channel, so a store with no alert has nothing to warn about.
    private Task<string> RenderBannerAsync(AlertGlobalDefaults defaults, bool channel, bool serverConfigured, string role)
        => RenderAsync(_dir, _dispose, defaults, channel ? U3EngineHarness.WebhookOnly() : U3EngineHarness.NoChannels(),
                       new[] { U3EngineHarness.Standard("cpu_sql_usage") }, serverConfigured, role);

    /// <summary>The REAL banner, rendered over its own definitions file (these global defaults and alerts) and channel
    /// store (this config), in a new folder under <paramref name="dir"/>. Shared with NowhereToGoRoutingBannerTests.</summary>
    internal static async Task<string> RenderAsync(string dir, List<IDisposable> dispose, AlertGlobalDefaults defaults,
        NotificationChannelConfig channelConfig, AlertDefinition[] alerts, bool serverConfigured, string role)
    {
        var sub = Path.Combine(dir, Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(sub);
        var defsPath = Path.Combine(sub, "alert-definitions.json");
        U3DefinitionsFiles.Write(defsPath, defaults, alerts);

        var channels = new NotificationChannelService(NullLogger<NotificationChannelService>.Instance,
            new AlertTemplateService(NullLogger<AlertTemplateService>.Instance, Path.Combine(sub, "alert-templates.json")));
        U3EngineHarness.Repoint(channels, "_configFilePath", Path.Combine(sub, "notification-channels.json"));
        typeof(NotificationChannelService).GetMethod("LoadConfig", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!
            .Invoke(channels, null);
        Assert.Equal(StoreWriteOutcome.Saved, channels.UpdateConfig(channelConfig));

        var connections = new ServerConnectionManager(NullLogger<ServerConnectionManager>.Instance, null, Path.Combine(sub, "connections.json"));
        if (serverConfigured)
            connections.AddConnection(new ServerConnection
            {
                Id = Guid.NewGuid().ToString(), ServerNames = @"U3-BANNER\SQL1", UseWindowsAuthentication = true, IsEnabled = true,
            });

        var services = new ServiceCollection();
        services.AddLogging(b => b.SetMinimumLevel(Microsoft.Extensions.Logging.LogLevel.None));
        services.AddSingleton(new AlertDefinitionService(NullLogger<AlertDefinitionService>.Instance, defsPath));
        services.AddSingleton(channels);
        services.AddSingleton(connections);
        services.AddSingleton(new AuditLogService(Path.Combine(sub, "audit"), startFlushTimer: false));
        services.AddSingleton(new ToastService());
        services.AddSingleton(HostEnvironmentInfo.BrowserHosted);
        services.AddSingleton(new RbacService(NullLogger<RbacService>.Instance, Path.Combine(sub, "rbac-config.json"), Path.Combine(sub, "rbac-users.json")));
        services.AddScoped<AppUserState>();

        var provider = services.BuildServiceProvider();
        dispose.Add(provider);
        var scope = provider.CreateScope();
        dispose.Add(scope);
        var user = scope.ServiceProvider.GetRequiredService<AppUserState>();
        user.SetRole(role);
        user.SetLoopbackForTests(false);

        await using var renderer = new HtmlRenderer(scope.ServiceProvider, provider.GetRequiredService<ILoggerFactory>());
        return await renderer.Dispatcher.InvokeAsync(async () =>
            (await renderer.RenderComponentAsync<AlertNotificationBanner>()).ToHtmlString());
    }

    [Fact]
    public async Task ForManageAlerts_theRightPartsRender_forThisBuildsProfile()
    {
        var undecided = await RenderBannerAsync(new AlertGlobalDefaults(), channel: true, serverConfigured: true, AppRoles.Admin);
        var noChannel = await RenderBannerAsync(new AlertGlobalDefaults { QuietCauseAlerts = true, EmailNotifyingAlerts = true },
            channel: false, serverConfigured: true, AppRoles.Admin);
        var keptOff = await RenderBannerAsync(new AlertGlobalDefaults { CommunityAlertChecks = false }, channel: true, serverConfigured: true, AppRoles.Admin);
        var freshInstall = await RenderBannerAsync(new AlertGlobalDefaults(), channel: true, serverConfigured: false, AppRoles.Admin);

        if (!BuildModules.Community)
        {
            Assert.Contains(Recommended, undecided);
            Assert.Contains(NoChannel, noChannel);
            Assert.DoesNotContain(Recommended, noChannel);
            Assert.DoesNotContain(CommunityNotice, undecided);
        }
        else
        {
            // The recommended and no-channel parts belong to the Operations module, which community does not have.
            Assert.DoesNotContain(Recommended, undecided);
            Assert.DoesNotContain(NoChannel, noChannel);
            Assert.Contains(CommunityNotice, undecided);          // existing install, switch undecided
            Assert.DoesNotContain(CommunityNotice, keptOff);      // Keep off: never again
            Assert.DoesNotContain(CommunityNotice, freshInstall); // no server yet
        }
    }

    [Fact]
    public async Task AViewer_seesNothing()
    {
        var html = await RenderBannerAsync(new AlertGlobalDefaults(), channel: false, serverConfigured: true, AppRoles.Viewer);
        Assert.DoesNotContain(Recommended, html);
        Assert.DoesNotContain(NoChannel, html);
        Assert.DoesNotContain(CommunityNotice, html);
    }

    // ── E29a: the free pages that lose live data while the switch is off (r6, B-04) ─────────────────────────────

    private async Task<string> RenderPageAsync<TPage>() where TPage : IComponent
    {
        var sub = Path.Combine(_dir, Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(sub);
        var defsPath = Path.Combine(sub, "alert-definitions.json");
        U3DefinitionsFiles.Write(defsPath, new AlertGlobalDefaults());     // the switch absent

        var services = new ServiceCollection();
        services.AddLogging(b => b.SetMinimumLevel(Microsoft.Extensions.Logging.LogLevel.None));
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>()).Build();
        services.AddSingleton<IConfiguration>(configuration);
        services.AddScoped<NavigationManager>(_ => new FixedNavigationManager());
        services.AddScoped<Microsoft.JSInterop.IJSRuntime>(_ => new FakeJsRuntime());
        services.AddSharedServices(configuration);
        services.AddSingleton(new UserSettingsService(Path.Combine(sub, "user-settings.json")));
        services.AddSingleton(new InstallProvenanceService(sub));
        services.AddSingleton(new ServerConnectionManager(NullLogger<ServerConnectionManager>.Instance, null, Path.Combine(sub, "connections.json")));
        services.AddSingleton(new AlertDefinitionService(NullLogger<AlertDefinitionService>.Instance, defsPath));

        var provider = services.BuildServiceProvider();
        _dispose.Add(provider);
        var scope = provider.CreateScope();
        _dispose.Add(scope);
        await using var renderer = new HtmlRenderer(scope.ServiceProvider, provider.GetRequiredService<ILoggerFactory>());
        return await renderer.Dispatcher.InvokeAsync(async () => (await renderer.RenderComponentAsync<TPage>()).ToHtmlString());
    }

    private static void AssertNotice(string html)
    {
        if (BuildModules.Community) Assert.Contains(LiveDataOff, html);
        else Assert.DoesNotContain(LiveDataOff, html);
    }

    [Fact] public async Task BlockingForensics_saysLiveDataIsOff() => AssertNotice(await RenderPageAsync<SQLTriage.Pages.BlockingForensics>());
    [Fact] public async Task CioDashboard_saysLiveDataIsOff() => AssertNotice(await RenderPageAsync<SQLTriage.Pages.CioDashboard>());
    [Fact] public async Task DbaDashboard_saysLiveDataIsOff() => AssertNotice(await RenderPageAsync<SQLTriage.Pages.DbaDashboard>());
    [Fact] public async Task Health_saysLiveDataIsOff() => AssertNotice(await RenderPageAsync<SQLTriage.Pages.Health>());

    private sealed class FixedNavigationManager : NavigationManager
    {
        public FixedNavigationManager() => Initialize("http://localhost/", "http://localhost/");
        protected override void NavigateToCore(string uri, bool forceLoad) { }
    }
}
