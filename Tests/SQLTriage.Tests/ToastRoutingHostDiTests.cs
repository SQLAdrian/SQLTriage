/* In the name of God, the Merciful, the Compassionate */

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using SQLTriage.Data;
using SQLTriage.Data.Services;
using Xunit;
using Xunit.Abstractions;

namespace SQLTriage.Tests;

/// <summary>
/// Lane toast-broadcast-to-every-circuit (2026-10-27): the toast lifetimes in the REAL registrations of all three hosts,
/// resolved inside scopes with <c>ValidateScopes = true</c> (a scoped service resolved from the root, or captured by a
/// singleton, throws). The desktop window (AddSharedServices), the installed service and <c>--server</c>
/// (WindowsServiceHost.RegisterAllServices), and desktop server mode (ServerModeService.RegisterSharedSingletons, which
/// must forward the desktop's ToastBroadcast INSTANCE and must NOT forward a ToastService). Whole-graph ValidateOnBuild
/// of the two Kestrel hosts has never been run (critic C5), so it is deliberately not the assertion here.
///
/// <para>Test-only plumbing: RbacService and UserSettingsService are re-registered over temp files AFTER the host's own
/// registration (the last one wins in MS.DI), so resolving a circuit's AppUserState never reads the real install's RBAC
/// store or the operator's real profile (RealUserProfileGuard).</para>
/// </summary>
public sealed class ToastRoutingHostDiTests : IDisposable
{
    private readonly ITestOutputHelper _out;
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "toast-routing-di-" + Guid.NewGuid().ToString("N"));

    public ToastRoutingHostDiTests(ITestOutputHelper output)
    {
        _out = output;
        Directory.CreateDirectory(_dir);
    }

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch { /* best-effort */ }
    }

    /// <summary>The desktop container's own instances, as server mode reads them through TryAdd.</summary>
    private sealed class SeededWpf : IServiceProvider
    {
        public readonly ToastBroadcast Bus = new();
        public readonly ToastService DesktopToast = new();
        public object? GetService(Type serviceType)
            => serviceType == typeof(ToastBroadcast) ? Bus
             : serviceType == typeof(ToastService) ? DesktopToast
             : null;
    }

    public static IEnumerable<object[]> Hosts() => new[]
    {
        new object[] { "desktop" },
        new object[] { "service-host" },
        new object[] { "server-mode" },
    };

    private (ServiceProvider Provider, SeededWpf? Wpf, IServiceCollection Services) Build(string host)
    {
        SeededWpf? wpf = null;
        IServiceCollection services = host switch
        {
            "desktop" => ToastRoutingCensusTests.DesktopRegistrations(),
            "service-host" => ToastRoutingCensusTests.ServiceHostRegistrations(),
            "server-mode" => ToastRoutingCensusTests.ServerModeRegistrations(wpf = new SeededWpf()),
            _ => throw new ArgumentOutOfRangeException(nameof(host)),
        };
        services.AddSingleton(new RbacService(NullLogger<RbacService>.Instance,
            Path.Combine(_dir, "rbac-config.json"), Path.Combine(_dir, "rbac-users.json")));
        services.AddSingleton(new UserSettingsService(Path.Combine(_dir, "user-settings.json")));
        var provider = services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true });
        return (provider, wpf, services);
    }

    [Theory]
    [MemberData(nameof(Hosts))]
    public void Each_scope_gets_its_own_ToastService_and_all_share_one_ToastBroadcast(string host)
    {
        var (provider, wpf, _) = Build(host);
        using var _p = provider;
        using var circuitA = provider.CreateScope();
        using var circuitB = provider.CreateScope();

        var a = circuitA.ServiceProvider.GetRequiredService<ToastService>();
        var b = circuitB.ServiceProvider.GetRequiredService<ToastService>();
        var bus = provider.GetRequiredService<ToastBroadcast>();

        Assert.Same(a, circuitA.ServiceProvider.GetRequiredService<ToastService>());
        Assert.NotSame(a, b);
        Assert.Same(bus, circuitA.ServiceProvider.GetRequiredService<ToastBroadcast>());
        if (wpf != null)
        {
            Assert.Same(wpf.Bus, bus);               // the engine bus IS the desktop's: forwarded by instance
            Assert.NotSame(wpf.DesktopToast, a);     // the desktop window's own toast host is NOT forwarded
            Assert.NotSame(wpf.DesktopToast, b);
        }

        var seenA = new List<ToastNotification>();
        var seenB = new List<ToastNotification>();
        a.OnShow += n => seenA.Add(n);
        b.OnShow += n => seenB.Add(n);

        a.ShowError("Only A", "raised in circuit A");   // Error: independent of the Notifications switch
        Assert.Single(seenA);
        Assert.Empty(seenB);

        bus.ShowError("Engine", "raised outside any circuit");
        _out.WriteLine($"{host}: A admits={a.AdmitsBroadcast()} B admits={b.AdmitsBroadcast()}");
        Assert.Equal(2, seenA.Count);
        Assert.Single(seenB);
    }

    [Theory]
    [MemberData(nameof(Hosts))]
    public void Ending_a_circuit_unsubscribes_its_ToastService_from_the_broadcast(string host)
    {
        var (provider, _, _) = Build(host);
        using var _p = provider;
        var bus = provider.GetRequiredService<ToastBroadcast>();
        var seen = new List<ToastNotification>();

        var circuit = provider.CreateScope();
        var t = circuit.ServiceProvider.GetRequiredService<ToastService>();
        t.OnShow += n => seen.Add(n);
        bus.ShowError("Engine", "while the circuit is open");
        Assert.Single(seen);

        circuit.Dispose();   // DI disposes the scoped ToastService
        bus.ShowError("Engine", "after the circuit ended");
        Assert.Single(seen);
    }

    [Theory]
    [MemberData(nameof(Hosts))]
    public void ToastService_cannot_be_resolved_from_the_root(string host)
    {
        var (provider, _, services) = Build(host);
        using var _p = provider;
        Assert.All(services.Where(d => !d.IsKeyedService && d.ServiceType == typeof(ToastService)),
            d => Assert.Equal(ServiceLifetime.Scoped, d.Lifetime));
        // ValidateScopes: a singleton that asks for a ToastService (the pre-lane engines) would get this exception.
        Assert.Throws<InvalidOperationException>(() => provider.GetRequiredService<ToastService>());
    }
}
