/* In the name of God, the Merciful, the Compassionate */

#nullable enable

using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using SQLTriage.Data;
using SQLTriage.Data.Services;
using SQLTriage.Data.Services.Licensing;
using Xunit;
using Xunit.Abstractions;

namespace SQLTriage.Tests.Editions;

/// <summary>
/// M2 (lane bundle-licence-seats), STRUCTURAL (IL over the built product assembly, ProductIl: every call resolved BY
/// SYMBOL to its declaring type and member, razor components included because they compile into the same assembly).
/// The invariant: every surface that works on registered servers reads them through the seat rule. The builder measured
/// 150 call lines in about 100 files on the four enumerators (GetConnections 78/58, GetEnabledConnections 65/50,
/// GetEnabledServerNames 7/6, GetConnection 26/15; grep, a pattern count, at dev e7860ecd) and so INVERTED the default
/// (brief option ii): the four enumerators ARE the work view, and only management reads the whole register, through
/// GetRegisteredConnections / GetRegisteredConnection. So this census guards the UNFILTERED members:
/// <list type="number">
/// <item>every product caller of GetRegisteredConnections / GetRegisteredConnection is on <see cref="Unfiltered"/> with
///   its reason (by owner TYPE), and no entry is stale;</item>
/// <item>each of the four enumerators and GetWorkableServers in ServerConnectionManager calls WorkView, the one place
///   the seat rule is asked; WorkView is the only product caller of ISeatRegister.WorkableOf;</item>
/// <item>ServerConnectionManager is the only product IServerConnectionManager (a second one could hand out the raw
///   register);</item>
/// <item>the named surfaces (alert engine, dashboard data, a collector, the scheduled engine, the page-query factory, the
///   selector) call a work-view member and no unfiltered member.</item>
/// </list>
/// A trimmed work view is never written back: ServerConnectionManager.AddConnection / UpdateConnection refuse
/// IsMonitoringView (behaviour: FreeTierWorkableServersTests).
/// </summary>
public sealed class ServerEnumerationCensusTests
{
    private readonly ITestOutputHelper _out;
    public ServerEnumerationCensusTests(ITestOutputHelper output) => _out = output;

    /// <summary>Every fact here reads the product IL and holds a floor or an exact set (the >= 3 management-reader liveness
    /// floor, the one implementer, the one asker), so each first refuses a foreign build configuration
    /// (ProductCountGuardCensusTests).</summary>
    private void RequireTheMeasuredBuild(string whatIsFrozen) =>
        ProductAssemblyBuildConfiguration.RequireTheBuildConfigurationTheseNumbersWereFrozenIn(
            typeof(ServerConnectionManager).Assembly, _out, whatIsFrozen);

    private static readonly string[] UnfilteredMembers =
        { nameof(ServerConnectionManager.GetRegisteredConnections), nameof(ServerConnectionManager.GetRegisteredConnection) };

    private static readonly string[] WorkMembers =
    {
        nameof(ServerConnectionManager.GetConnections), nameof(ServerConnectionManager.GetEnabledConnections),
        nameof(ServerConnectionManager.GetEnabledServerNames), nameof(ServerConnectionManager.GetConnection),
        nameof(ServerConnectionManager.GetWorkableServers),
        // R11: the current server is the work view by id, so no page reaches a refused server through it.
        "get_" + nameof(ServerConnectionManager.CurrentServer),
    };

    /// <summary>THE ALLOW-LIST: the product types that may read the whole register, each with its reason.</summary>
    internal static readonly IReadOnlyDictionary<string, string> Unfiltered = new Dictionary<string, string>(StringComparer.Ordinal)
    {
        ["SQLTriage.Pages.Servers"] = "the Servers page adds, edits, removes and tests every registered server (management)",
        ["SQLTriage.Pages.EnvironmentView"] = "the catalogue of what is registered, judged before discovered servers are added (management)",
        ["SQLTriage.Pages.Settings"] = "the credential export and import carry and de-duplicate against the whole register (backup)",
        ["SQLTriage.Data.Services.ApiEndpoints"] = "the config routes /servers and /servers/{id} list the register (management)",
        ["SQLTriage.Data.Services.ServerCertificateTrust"] = "a certificate-trust grant reloads the LIVE record and saves it (write-back)",
        ["SQLTriage.Components.Shared.LicenceRequestPanel"] = "the licence request lists every registered server for the operator to tick (M3)",
    };

    private static bool IsConnMember(MethodBase callee, IEnumerable<string> names) =>
        names.Any(n => ProductIl.Is(callee, typeof(ServerConnectionManager), n) || ProductIl.Is(callee, typeof(IServerConnectionManager), n));

    [Fact]
    public void Only_the_allow_list_reads_the_whole_register()
    {
        RequireTheMeasuredBuild("the whole-register readers are a set (the allow-list) with a liveness floor of >= 3 readers");
        var callers = ProductIl.AllCalls().Where(c => IsConnMember(c.Callee, UnfilteredMembers))
            .Select(c => ProductIl.OwnerOf(c.Caller).Type.FullName!)
            .Where(t => t != typeof(ServerConnectionManager).FullName)
            .Distinct().OrderBy(t => t, StringComparer.Ordinal).ToList();
        foreach (var c in callers) _out.WriteLine("whole-register reader: " + c);
        Assert.True(callers.Count >= 3, "liveness: fewer than three management readers were found; the census is not reading the product");

        var offenders = callers.Where(c => !Unfiltered.ContainsKey(c)).ToList();
        Assert.True(offenders.Count == 0, "a surface reads the whole register outside the allow-list (route it through the work view, "
            + "or add it with its reason): " + string.Join(", ", offenders));

        // A stale entry is red, unless its type is not compiled into this profile at all.
        var stale = Unfiltered.Keys.Where(k => ProductIl.Product.GetType(k) is not null && !callers.Contains(k)).ToList();
        foreach (var k in Unfiltered.Keys.Where(k => ProductIl.Product.GetType(k) is null)) _out.WriteLine("not in this profile: " + k);
        Assert.True(stale.Count == 0, "allow-list entries that no longer read the whole register (remove them): " + string.Join(", ", stale));
    }

    [Fact]
    public void Every_work_member_asks_the_seat_rule_through_WorkView()
    {
        RequireTheMeasuredBuild("each work member (6) must reach WorkView in its IL");
        var workView = typeof(ServerConnectionManager).GetMethod("WorkView", ProductIl.All)!;
        Assert.NotNull(workView);
        foreach (var name in WorkMembers)
        {
            var methods = typeof(ServerConnectionManager).GetMethods(ProductIl.All).Where(m => m.Name == name && m.DeclaringType == typeof(ServerConnectionManager)).ToList();
            Assert.True(methods.Count >= 1, "liveness: ServerConnectionManager." + name + " was not found");
            foreach (var m in methods)
                Assert.True(ProductIl.WithStateMachine(m).SelectMany(ProductIl.Callees).Contains(workView),
                    "ServerConnectionManager." + name + " does not ask the seat rule (it must call WorkView)");
        }
        Assert.Contains(ProductIl.Callees(workView), c => ProductIl.Is(c, typeof(ISeatRegister), nameof(ISeatRegister.WorkableOf)));
    }

    [Fact]
    public void The_seat_rule_has_one_asker()
    {
        RequireTheMeasuredBuild("the monitoring gate has exactly one asker (ServerConnectionManager.WorkView)");
        var askers = ProductIl.AllCalls()
            .Where(c => ProductIl.Is(c.Callee, typeof(ISeatRegister), nameof(ISeatRegister.WorkableOf))
                     || ProductIl.Is(c.Callee, typeof(ISeatRegister), nameof(ISeatRegister.MayMonitor))
                     || ProductIl.Is(c.Callee, typeof(SeatRegister), nameof(SeatRegister.WorkableOf)))
            .Select(c => ProductIl.OwnerOf(c.Caller).Key).Distinct().OrderBy(k => k, StringComparer.Ordinal).ToList();
        foreach (var a in askers) _out.WriteLine("asks the monitoring gate: " + a);
        var expected = typeof(ServerConnectionManager).FullName + ".WorkView";
        // ISeatRegister.MayMonitor's own body (a default member) delegates to WorkableOf; it is the rule, not a second asker.
        var others = askers.Where(a => a != expected && a != typeof(ISeatRegister).FullName + ".MayMonitor").ToList();
        Assert.Contains(expected, askers);
        Assert.True(others.Count == 0, "the monitoring gate is asked outside ServerConnectionManager.WorkView: " + string.Join(", ", others));
    }

    [Fact]
    public void Only_ServerConnectionManager_implements_the_connection_manager()
    {
        RequireTheMeasuredBuild("exactly one product implementer of IServerConnectionManager");
        var impls = ProductIl.Types(ProductIl.Product)
            .Where(t => !t.IsInterface && typeof(IServerConnectionManager).IsAssignableFrom(t))
            .Select(t => t.FullName!).ToList();
        Assert.Equal(new[] { typeof(ServerConnectionManager).FullName! }, impls.ToArray());
    }

    public static IEnumerable<object[]> Surfaces() => new[]
    {
        new object[] { typeof(AlertEvaluationService) },
        new object[] { typeof(DashboardDataService) },
        new object[] { typeof(HealthMetricsCollectorService) },
        new object[] { typeof(ScheduledTaskEngine) },
        new object[] { typeof(SqlServerConnectionFactory) },
        new object[] { typeof(SQLTriage.Components.Shared.ServerSelector) },
    };

    /// <summary>Per surface: it reads the work view and never the whole register. Mutation: point the alert engine at
    /// GetRegisteredConnections and this (and the allow-list fact above) go red.</summary>
    [Theory]
    [MemberData(nameof(Surfaces))]
    public void A_named_surface_reads_the_work_view_and_never_the_whole_register(Type surface)
    {
        RequireTheMeasuredBuild("a named surface reads >= 1 work-view member and 0 whole-register members");
        var calls = ProductIl.AllCalls().Where(c => ProductIl.OwnerOf(c.Caller).Type == surface).Select(c => c.Callee).ToList();
        Assert.True(calls.Any(c => IsConnMember(c, WorkMembers)), surface.Name + " no longer reads any work-view member (liveness)");
        var whole = calls.Where(c => IsConnMember(c, UnfilteredMembers)).Select(c => c.Name).Distinct().ToList();
        Assert.True(whole.Count == 0, surface.Name + " reads the whole register: " + string.Join(", ", whole));
    }
}
