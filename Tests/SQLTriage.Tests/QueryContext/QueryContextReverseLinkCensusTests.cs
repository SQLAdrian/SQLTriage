/* In the name of God, the Merciful, the Compassionate */
using System.Reflection;
using System.Reflection.Emit;
using FluentAssertions;
using Microsoft.AspNetCore.Components;
using SQLTriage.Data;
using SQLTriage.Data.Services.QueryContext;
using SQLTriage.Tests.Editions;
using Xunit;
using Xunit.Abstractions;

namespace SQLTriage.Tests;

/// <summary>
/// I4 (lane query-centric-drilldown, 2026-10-14): reverse links are a SET. Every surface that renders a deadlock
/// resource's object name offers one link to the Top queries view of that table, through the one helper
/// <see cref="QueryContextLinks.ForTable"/>; and every component that hosts the deadlock viewer tells it which server
/// the deadlocks came from, or the viewer has nothing to link with.
///
/// <para>STRUCTURAL, not a character scan: the set is enumerated from the compiled PRODUCT assembly's IL by
/// <see cref="ProductIl"/>, whose call operands are resolved through the metadata tokens. A "surface" is every member of a
/// <see cref="ComponentBase"/> type whose body (its render method, its lambdas, its state machines, mapped back to the
/// owning member) calls the getter of <see cref="DeadlockReportResource.ObjectName"/> or
/// <see cref="DeadlockReportResource.QualifiedObjectName"/>; it must also call <see cref="QueryContextLinks.ForTable"/>.
/// A "host" is every component member that opens the <c>DeadlockViewer</c> component; its bodies must load the
/// parameter name <c>ServerName</c> INSIDE the viewer's open..close span (the Razor compiler emits a component parameter's
/// name as a string literal; scoped to the span since gate mutation g1, 2026-10-15).</para>
///
/// <para>LIMITS, stated: it sees a name rendered from the parser's record, not one copied into another record first
/// (DeadlockViewer's SVG writer renders <c>GraphResourceNode.ObjectName</c>, whose link BuildGraph builds through the
/// helper; the census sees BuildGraph). It does not see a service that names an object in free text (alerts: out of
/// scope by ruling QC-5). It asserts sets and presences only and pins no number; counts it prints are information.</para>
/// </summary>
// Lane query-centric-drilldown (2026-10-14, I4): an IL read of call tokens and string literals that asserts sets and presences only.
[PinsNoProductNumber("pins no number: asserts that every component member rendering a deadlock resource's object name also calls "
    + "QueryContextLinks.ForTable (an emptiness of offenders), that every host of the deadlock viewer loads the "
    + "ServerName parameter name (an emptiness), and that DeadlockViewer, Blocking Forensics and the dashboard panel are "
    + "seen (liveness presences); every site it prints is information.")]
public sealed class QueryContextReverseLinkCensusTests
{
    private readonly ITestOutputHelper _out;
    public QueryContextReverseLinkCensusTests(ITestOutputHelper output) => _out = output;

    private static readonly MethodInfo ForTable = typeof(QueryContextLinks).GetMethod(nameof(QueryContextLinks.ForTable))!;

    private static bool ReadsResourceName(MethodBase callee) =>
        callee.DeclaringType == typeof(DeadlockReportResource)
        && callee.Name is "get_ObjectName" or "get_QualifiedObjectName";

    private static bool OpensDeadlockViewer(MethodBase callee) =>
        callee is MethodInfo { IsGenericMethod: true } mi
        && mi.Name == "OpenComponent"
        && mi.GetGenericArguments().Any(a => a.Name == "DeadlockViewer");

    private static bool IsComponent(Type t) => typeof(ComponentBase).IsAssignableFrom(t);

    /// <summary>Every body in the product, keyed by the member that owns it (ProductIl.OwnerOf).</summary>
    private static Dictionary<string, List<MethodBase>> BodiesByOwner()
    {
        var map = new Dictionary<string, List<MethodBase>>(StringComparer.Ordinal);
        foreach (var t in ProductIl.Types(ProductIl.Product))
        {
            if (!IsComponent(ProductIl.OuterType(t))) continue;
            foreach (var m in ProductIl.Methods(t))
            {
                var key = ProductIl.OwnerOf(m).Key;
                if (!map.TryGetValue(key, out var list)) map[key] = list = new List<MethodBase>();
                list.Add(m);
            }
        }
        return map;
    }

    /// <summary>Owners whose bodies call <paramref name="isTrigger"/>, mapped to the owner's whole body set.</summary>
    internal static Dictionary<string, List<MethodBase>> OwnersCalling(Func<MethodBase, bool> isTrigger)
        => BodiesByOwner()
            .Where(kv => kv.Value.Any(b => ProductIl.Callees(b).Any(isTrigger)))
            .ToDictionary(kv => kv.Key, kv => kv.Value, StringComparer.Ordinal);

    [Fact]
    public void Every_component_that_renders_a_deadlock_resource_name_links_it_through_the_one_helper()
    {
        var surfaces = OwnersCalling(ReadsResourceName);
        foreach (var s in surfaces.Keys.OrderBy(k => k, StringComparer.Ordinal)) _out.WriteLine("surface: " + s);

        surfaces.Should().NotBeEmpty("the IL reader must find the deadlock viewer before an empty offender list means anything");
        surfaces.Keys.Should().Contain(k => k.Contains("DeadlockViewer.BuildRenderTree", StringComparison.Ordinal),
            "liveness: the resource table is rendered by DeadlockViewer's render method");
        surfaces.Keys.Should().Contain(k => k.Contains("DeadlockViewer.BuildGraph", StringComparison.Ordinal),
            "liveness: the deadlock graph's resource nodes are built by DeadlockViewer.BuildGraph");

        var offenders = surfaces
            .Where(kv => !kv.Value.Any(b => ProductIl.Callees(b).Any(c => c == ForTable)))
            .Select(kv => kv.Key).OrderBy(k => k, StringComparer.Ordinal).ToList();
        offenders.Should().BeEmpty("every surface naming a deadlocked table must link it to the queries that touch it (I4)");
    }

    [Fact]
    public void Every_host_of_the_deadlock_viewer_passes_the_server_name()
    {
        var hosts = OwnersCalling(OpensDeadlockViewer);
        foreach (var h in hosts.Keys.OrderBy(k => k, StringComparer.Ordinal)) _out.WriteLine("host: " + h);

        hosts.Should().NotBeEmpty("liveness: Blocking Forensics and the dashboard Deadlock panel host the viewer");
        hosts.Keys.Should().Contain(k => k.Contains("BlockingForensics", StringComparison.Ordinal));
        hosts.Keys.Should().Contain(k => k.Contains("DynamicPanel", StringComparison.Ordinal));

        var offenders = hosts
            .Where(kv => !kv.Value.All(PassesServerNameInsideEveryViewerSpan))
            .Select(kv => kv.Key).OrderBy(k => k, StringComparer.Ordinal).ToList();
        offenders.Should().BeEmpty("a host that does not say which server the deadlocks came from gets no table links");
    }

    /// <summary>Ordered IL walk of one body: every OpenComponent&lt;DeadlockViewer&gt; .. CloseComponent span loads the
    /// literal "ServerName". A body that opens no viewer passes. Gate mutation g1 (2026-10-15) proved the owner-wide
    /// literal check blind: BlockingForensics loads "ServerName" for another component, so dropping it from the viewer
    /// stayed green.</summary>
    private static bool PassesServerNameInsideEveryViewerSpan(MethodBase body)
    {
        byte[]? il = null;
        try { il = body.GetMethodBody()?.GetILAsByteArray(); } catch { }
        if (il is not { Length: > 0 }) return true;
        bool inSpan = false, sawName = false, ok = true;
        foreach (var ins in SessionSafetyAnalyzer.Decode(il))
        {
            if (ins.Op.OperandType == OperandType.InlineMethod)
            {
                var callee = SessionSafetyAnalyzer.Resolve(body.Module, ins.Token, body);
                if (callee is null) continue;
                if (OpensDeadlockViewer(callee))
                {
                    if (inSpan && !sawName) ok = false;
                    inSpan = true; sawName = false;
                }
                else if (inSpan && callee.Name == "CloseComponent")
                {
                    if (!sawName) ok = false;
                    inSpan = false;
                }
            }
            else if (inSpan && ins.Op == OpCodes.Ldstr)
            {
                string? s = null;
                try { s = body.Module.ResolveString(ins.Token); } catch { }
                if (s == DeadlockViewerParameterName.ServerName) sawName = true;
            }
        }
        return ok && !(inSpan && !sawName);
    }

    // The census's RED is proved by mutation m2 (lane-check): one surface drops its ForTable call and the first fact fails.

    /// <summary>Names the viewer's parameter at compile time so a rename breaks this file, not silently the census.</summary>
    private static class DeadlockViewerParameterName
    {
        public const string ServerName = nameof(SQLTriage.Components.Shared.DeadlockViewer.ServerName);
    }
}
