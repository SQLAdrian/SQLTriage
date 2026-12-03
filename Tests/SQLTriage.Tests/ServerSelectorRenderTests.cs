/* In the name of God, the Merciful, the Compassionate */

#nullable enable

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using SQLTriage.Components.Shared;
using SQLTriage.Data;
using SQLTriage.Data.Models;
using SQLTriage.Data.Services;
using SQLTriage.Data.Services.Editions;
using SQLTriage.Data.Services.Licensing;
using SQLTriage.Tests.Licensing;
using Xunit;

namespace SQLTriage.Tests;

/// <summary>
/// INV-2 / INV-5 (lane one-instance-selector-scales-to-many, 2026-10-15), rendered through the house static
/// <see cref="HtmlRenderer"/> (there is no bUnit, and a static render cannot dispatch events: the keyboard and
/// filter are <see cref="ServerSelectorModelTests"/>'). Closed, 60 servers render ONE trigger and no rows; the
/// trigger names the canonical server; the Global mode lists only enabled records, shows a denied caller the name
/// read-only, and hides itself while a page owns the selector.
/// </summary>
public sealed class ServerSelectorRenderTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "server-selector-render-" + Guid.NewGuid().ToString("N"));
    private readonly RbacRound8GateHarness _rbac = new();
    private readonly List<IAsyncDisposable> _dispose = new();

    public ServerSelectorRenderTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        foreach (var d in _dispose) d.DisposeAsync().AsTask().GetAwaiter().GetResult();
        _rbac.Dispose();
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        try { Directory.Delete(_dir, recursive: true); } catch { /* test cleanup */ }
    }

    private sealed class Nav : NavigationManager
    {
        public Nav() => Initialize("http://localhost/", "http://localhost/");
        protected override void NavigateToCore(string uri, bool forceLoad) { }
    }

    private (IServiceProvider Scope, ServerConnectionManager Manager) Services(string role, params ServerConnection[] records)
    {
        var manager = new ServerConnectionManager(NullLogger<ServerConnectionManager>.Instance, seats: null,
            connectionsFilePath: Path.Combine(_dir, Guid.NewGuid().ToString("N") + ".json"));
        foreach (var r in records) Assert.True(manager.AddConnection(r).Succeeded);
        return (Provide(role, manager), manager);
    }

    /// <summary>The DI scope the selector renders in, around a manager the caller built (R10: one with a seat register).</summary>
    private IServiceProvider Provide(string role, ServerConnectionManager manager)
    {
        var services = new ServiceCollection();
        services.AddLogging(b => b.SetMinimumLevel(Microsoft.Extensions.Logging.LogLevel.None));
        services.AddSingleton(manager);
        services.AddSingleton<IServerConnectionManager>(manager);
        services.AddSingleton(new GlobalInstanceSelector(NullLogger<GlobalInstanceSelector>.Instance));
        services.AddScoped<IServerContextService, ServerContextService>();
        var circuit = _rbac.Circuit(role);
        services.AddScoped(_ => circuit);
        services.AddScoped<NavigationManager, Nav>();
        var provider = services.BuildServiceProvider();
        _dispose.Add(provider);
        var scope = provider.CreateAsyncScope();
        _dispose.Add(scope);
        return scope.ServiceProvider;
    }

    /// <summary>R10: a manager over a seat register, its store PRELOADED (Free refuses a second Add).</summary>
    private (ServerConnectionManager Manager, SeatRegister Seats) WithSeats(IBundleAccessor bundle, params string[] servers)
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
        return (new ServerConnectionManager(NullLogger<ServerConnectionManager>.Instance, seats, path), seats);
    }

    private static InstanceFingerprint Fp(string machine) => new()
    {
        MachineName = machine,
        ServerName = machine,
        MasterCreateDate = new DateTime(2020, 1, 1, 0, 0, 0, DateTimeKind.Utc),
    };

    private static async Task<string> RenderAsync<T>(IServiceProvider sp, Dictionary<string, object?> parameters) where T : IComponent
    {
        await using var renderer = new HtmlRenderer(sp, sp.GetRequiredService<ILoggerFactory>());
        return await renderer.Dispatcher.InvokeAsync(async () =>
            (await renderer.RenderComponentAsync<T>(ParameterView.FromDictionary(parameters))).ToHtmlString());
    }

    private static int Count(string html, string pattern) => Regex.Matches(html, pattern).Count;

    private static ServerConnection Rec(string names, bool enabled = true) =>
        new() { ServerNames = names, IsEnabled = enabled, UseWindowsAuthentication = true };

    [Fact]
    public async Task Sixty_servers_render_closed_as_one_fixed_width_trigger_and_no_rows()
    {
        var (sp, _) = Services(AppRoles.Admin);
        var names = Enumerable.Range(1, 60).Select(i => $"gl-scale-{i:00}.invalid").ToList();
        var html = await RenderAsync<ServerSelector>(sp, new() { ["Servers"] = (IReadOnlyList<string>)names });

        Assert.Equal(1, Count(html, "<button"));
        Assert.Equal(1, Count(html, "class=\"ss-trigger\""));
        Assert.Equal(0, Count(html, "<li"));
        Assert.DoesNotContain("gl-scale-07", html, StringComparison.Ordinal);
        Assert.True(html.Length < 1500, "closed render should be bounded, was " + html.Length + " chars");
        Assert.DoesNotContain("style=", html, StringComparison.Ordinal);
    }

    [Fact]
    public async Task The_trigger_shows_the_canonical_name()
    {
        var (sp, _) = Services(AppRoles.Admin);
        var html = await RenderAsync<ServerSelector>(sp, new()
        {
            ["Servers"] = (IReadOnlyList<string>)new[] { ".", @".\NEW2022" },
            ["Selected"] = ".",
        });
        Assert.Contains("<span class=\"ss-trigger-text\">(local)</span>", html, StringComparison.Ordinal);

        var all = await RenderAsync<ServerSelector>(sp, new()
        {
            ["Servers"] = (IReadOnlyList<string>)new[] { "A", "B" },
            ["AllowAllScope"] = true,
        });
        Assert.Contains("<span class=\"ss-trigger-text\">All servers</span>", all, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Global_mode_names_the_established_selection_canonically_for_an_authorised_caller()
    {
        var (sp, manager) = Services(AppRoles.Admin, Rec(@".\NEW2022"), Rec("SQL-OFF", enabled: false));
        var html = await RenderAsync<ServerSelector>(sp, new() { ["Global"] = true });

        Assert.NotNull(manager.CurrentServer); // the single first-load establish ran
        Assert.Contains("class=\"ss-trigger\"", html, StringComparison.Ordinal);
        Assert.Contains(@"<span class=""ss-trigger-text"">.\NEW2022</span>", html, StringComparison.Ordinal);
        Assert.DoesNotContain("SQL-OFF", html, StringComparison.Ordinal);
        Assert.DoesNotContain("ss-readonly", html, StringComparison.Ordinal);
        Assert.DoesNotContain("ss-coverage", html, StringComparison.Ordinal);   // R10: no seat register, nothing to say
    }

    /// <summary>R10 (lane bundle-licence-seats): on Free the work view hides the registered servers the edition does not
    /// monitor, so the one selector says how many, with Adrian's line 6. Mutation: the line is never rendered: red.</summary>
    [Fact]
    public async Task The_global_selector_hides_no_server_and_says_nothing_on_the_free_edition()
    {
        // A7 (lane bundle-community-public-download): the free edition works on every registered server, so the selector
        // has no "not monitored" count line (this was the free hidden-server count).
        var bundle = new FakeBundleAccessor
        {
            IsUnlocked = true, Tier = Tier.Free, Features = new BundleFeatures(false, true, false, Array.Empty<int>()),
        };
        var (manager, _) = WithSeats(bundle, "SQL-A", "SQL-B", "SQL-C");
        var html = await RenderAsync<ServerSelector>(Provide(AppRoles.Admin, manager), new() { ["Global"] = true });

        Assert.DoesNotContain("class=\"ss-coverage\"", html, StringComparison.Ordinal);
        Assert.Null(manager.SelectorCoverageLine());
        Assert.Equal(new[] { "SQL-A", "SQL-B", "SQL-C" }, manager.GetEnabledServerNames().OrderBy(n => n).ToArray());
    }

    /// <summary>R10: on a paid licence nothing is hidden; a server the deciding v2 lease does not cover is counted with line 4
    /// (a flag: it is still monitored). Covered and never-probed servers are not counted.</summary>
    [Fact]
    public async Task The_global_selector_flags_servers_the_paid_licence_does_not_cover()
    {
        var listed = Fp("LISTED");
        var bundle = new FakeBundleAccessor
        {
            IsUnlocked = true, Tier = Tier.Full,
            Features = new BundleFeatures(false, true, true, Array.Empty<int>(), LeaseRequired: true),
            LeaseCoveredInstances = new[] { new LeaseCoveredInstance(listed.Hash, "LISTED") },
        };
        var (manager, seats) = WithSeats(bundle, "SQL-LISTED", "SQL-UNLISTED", "SQL-NEVER-PROBED");
        Assert.True(seats.AdmitProbed(listed, "SQL-LISTED").Admitted);
        Assert.True(seats.AdmitProbed(Fp("UNLISTED"), "SQL-UNLISTED").Admitted);

        Assert.Equal(new[] { "SQL-LISTED", "SQL-UNLISTED", "SQL-NEVER-PROBED" }, manager.GetEnabledServerNames());
        Assert.Equal("1 registered server: " + EditionCopy.NotCoveredByLicence, manager.SelectorCoverageLine());
        var html = await RenderAsync<ServerSelector>(Provide(AppRoles.Admin, manager), new() { ["Global"] = true });
        Assert.Contains(EditionCopy.SelectorFlagLine(1, EditionCopy.NotCoveredByLicence), html, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Global_mode_shows_a_denied_caller_the_name_read_only()
    {
        var (sp, _) = Services(AppRoles.Viewer, Rec(@"MSI\NEW2022"));
        var html = await RenderAsync<ServerSelector>(sp, new() { ["Global"] = true });

        Assert.DoesNotContain("class=\"ss-trigger\"", html, StringComparison.Ordinal);
        Assert.Contains(@"class=""ss-readonly""", html, StringComparison.Ordinal);
        Assert.Contains(@"MSI\NEW2022", html, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Global_mode_hides_while_a_page_owns_the_selector()
    {
        var (sp, _) = Services(AppRoles.Admin, Rec(@".\NEW2022"));
        sp.GetRequiredService<IServerContextService>().ClaimPageSelector();
        var html = await RenderAsync<ServerSelector>(sp, new() { ["Global"] = true });

        Assert.DoesNotContain("ss-global", html, StringComparison.Ordinal);
        Assert.DoesNotContain("<button", html, StringComparison.Ordinal);
    }

    [Fact]
    public async Task The_open_list_renders_sixty_rows_under_their_group_headers()
    {
        var (sp, _) = Services(AppRoles.Admin);
        var records = Enumerable.Range(1, 60).Select(i => new ServerConnection
        {
            ServerNames = $"gl-scale-{i:00}.invalid",
            Environment = i <= 30 ? "Production" : null,
            IsEnabled = true,
        }).ToList();
        var model = new ServerSelectorModel(ServerSelectorModel.FromRecords(records), allowAll: false);
        var html = await RenderAsync<ServerSelectorList>(sp, new() { ["Model"] = model });

        Assert.Equal(60, Count(html, "role=\"option\""));
        Assert.Equal(2, Count(html, "class=\"ss-group\""));
        Assert.Equal(1, Count(html, "class=\"ss-filter\""));
        Assert.DoesNotContain("style=", html, StringComparison.Ordinal);
    }
}
