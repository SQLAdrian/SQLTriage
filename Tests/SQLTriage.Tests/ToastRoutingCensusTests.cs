/* In the name of God, the Merciful, the Compassionate */

using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using Microsoft.AspNetCore.Components;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using SQLTriage.Data;
using SQLTriage.Data.Services;
using Xunit;
using Xunit.Abstractions;

namespace SQLTriage.Tests;

/// <summary>
/// Lane toast-broadcast-to-every-circuit (2026-10-27): the ROUTE census for toasts. INV-T1: a toast raised in a circuit is
/// painted only in that circuit (ToastService is scoped). INV-T2: a toast raised outside any circuit goes through the one
/// singleton <see cref="ToastBroadcast"/> and is admitted per circuit only by <see cref="ToastService.AdmitsBroadcast"/>.
/// INV-T3: there is no third route.
///
/// <para><b>INSTRUMENTS, named (critic C9).</b> STRUCTURE, never characters: the product assembly's IL through
/// <see cref="U3IlGraph"/> (it sees compiled .razor components, which Roslyn over .cs cannot), reflection over the product
/// types, and the REAL registrations of the three hosts read as <see cref="ServiceDescriptor"/>s from
/// <c>AddSharedServices</c> (desktop), <c>WindowsServiceHost.RegisterAllServices</c> (--server / --service) and
/// <c>ServerModeService.RegisterSharedSingletons</c> (desktop server mode). No regex, no count pinned from a pattern;
/// every set has a liveness control so an empty walk fails.</para>
///
/// <para>(1) no non-component type holds a ToastService (ctor parameter, field or property) unless it is itself scoped,
/// and ToastService is scoped in every host; (2) the callers of ToastBroadcast.Show* are exactly the engine list, only
/// ToastService subscribes to the broadcast, and its handler asks AdmitsBroadcast; (3) component injections are counted;
/// (4) no singleton exposes an event whose component subscriber raises a toast from its handler (the
/// DiagnosticScriptRunner.OnBlobUploadResult shape, critic C2).</para>
/// </summary>
// Lane toast-broadcast-to-every-circuit (2026-10-27, INV-T1..T3): the IL/reflection census of toast routing.
[PinsNoProductNumber("pins no number: asserts EMPTINESSES (non-component types holding a ToastService outside a scoped registration; "
    + "ToastBroadcast callers off the engine list; stale engine-list entries; singleton events whose component handler "
    + "toasts) and PRESENCES (each specimen shape is seen; the product walk reaches ToastService and ToastBroadcast; every "
    + "host registers ToastService scoped and ToastBroadcast singleton); the counts it prints are information.")]
public sealed class ToastRoutingCensusTests
{
    private readonly ITestOutputHelper _out;
    public ToastRoutingCensusTests(ITestOutputHelper output) => _out = output;

    private static U3IlGraph G => U3IlGraph.Product();

    // ── The engine list (item 2). Every type here raises toasts with no circuit to own them. A stale entry is red. ──
    private static readonly Dictionary<string, string> EngineList = new(StringComparer.Ordinal)
    {
        ["SQLTriage.Data.Services.AlertEvaluationService"] =
            "The alert engine: firing and escalation toasts, raised on its own evaluation thread through ShowEngineToast.",
        ["SQLTriage.Data.Services.ScheduledTaskEngine"] =
            "The scheduled-task engine: every task result, raised on its timer or from a Run Now; the run belongs to no circuit.",
        ["SQLTriage.Data.Services.AzureBlobExportService"] =
            "NoteSkippedUpload: the once-per-process 'SQLDBA.ORG upload is unavailable' install notice, reached from pages AND "
            + "from the scheduled-task engine (critic C3), so it cannot be one caller's.",
    };

    // ── Item 4's allowlist: singleton events whose component subscriber toasts BY DESIGN. Empty at close (critic C2). ──
    private static readonly Dictionary<string, string> BroadcastByDesign = new(StringComparer.Ordinal);

    // ── registrations of the three hosts ───────────────────────────────────────────────────────────────────────────

    private sealed class NoWpf : IServiceProvider
    {
        public object? GetService(Type serviceType) => null;
    }

    internal static IServiceCollection DesktopRegistrations()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        var configuration = new ConfigurationBuilder().Build();
        services.AddSingleton<IConfiguration>(configuration);
        services.AddSharedServices(configuration);
        return services;
    }

    internal static IServiceCollection ServiceHostRegistrations()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        var configuration = new ConfigurationBuilder().Build();
        services.AddSingleton<IConfiguration>(configuration);
        WindowsServiceHost.RegisterAllServices(services, configuration);
        return services;
    }

    internal static IServiceCollection ServerModeRegistrations(IServiceProvider? wpf = null)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        ServerModeService.RegisterSharedSingletons(services, wpf ?? new NoWpf());
        return services;
    }

    private static IEnumerable<(string Host, IServiceCollection Services)> Hosts()
    {
        yield return ("desktop (AddSharedServices)", DesktopRegistrations());
        yield return ("WindowsServiceHost.RegisterAllServices", ServiceHostRegistrations());
        yield return ("ServerModeService.RegisterSharedSingletons", ServerModeRegistrations());
    }

    // Keyed descriptors are skipped: their ImplementationType/ImplementationInstance getters throw, and no toast type is keyed.
    private static bool Registers(ServiceDescriptor d, Type t)
        => !d.IsKeyedService && (d.ServiceType == t || d.ImplementationType == t || d.ImplementationInstance?.GetType() == t);

    private static IEnumerable<Type> TypesOf(ServiceDescriptor d)
    {
        if (d.IsKeyedService) yield break;
        yield return d.ServiceType;
        if (d.ImplementationType != null) yield return d.ImplementationType;
        if (d.ImplementationInstance != null) yield return d.ImplementationInstance.GetType();
    }

    // ── shared structure helpers ───────────────────────────────────────────────────────────────────────────────────

    private static bool IsComponent(Type t) => typeof(IComponent).IsAssignableFrom(U3IlGraph.Root(t));

    private static bool IsCompilerGenerated(MethodBase m)
        => m.Name.StartsWith("<", StringComparison.Ordinal)
           || (m.DeclaringType is { } d && (d.Name.StartsWith("<", StringComparison.Ordinal)
                                            || d.IsDefined(typeof(CompilerGeneratedAttribute), false)));

    private static bool IsToastShow(MethodBase m)
        => m.DeclaringType == typeof(ToastService) && m.Name.StartsWith("Show", StringComparison.Ordinal);

    private static bool SameMethod(MethodBase a, MethodBase b) => a.Module == b.Module && a.MetadataToken == b.MetadataToken;

    internal sealed record Subscription(MethodBase Subscriber, MethodBase Handler, MethodInfo Accessor);

    /// <summary>
    /// Every event subscription in the product IL whose subscribing method's root type satisfies <paramref name="where"/>:
    /// the call sequence <c>ldftn|ldvirtftn handler; newobj &lt;delegate&gt;::.ctor; call|callvirt add_X</c>, which is
    /// what C# emits for <c>x.E += handler</c> and <c>x.E += lambda</c> (a cached static lambda included: its ldsfld/dup
    /// are not calls). A subscription whose delegate comes from anywhere else is not this shape and is not listed.
    /// </summary>
    internal static List<Subscription> Subscriptions(Func<Type, bool> where)
    {
        var list = new List<Subscription>();
        foreach (var t in G.Types)
        {
            if (!where(t)) continue;
            foreach (var m in I1ConfigStoreAnalyzer.DeclaredMethods(t))
            {
                var calls = G.CallsOf(m);
                for (var i = 2; i < calls.Count; i++)
                {
                    if (calls[i].Callee is not MethodInfo add || !add.IsSpecialName
                        || !add.Name.StartsWith("add_", StringComparison.Ordinal)) continue;
                    if (calls[i - 1].Callee is not ConstructorInfo ctor || ctor.DeclaringType == null
                        || !typeof(Delegate).IsAssignableFrom(ctor.DeclaringType)) continue;
                    list.Add(new Subscription(m, calls[i - 2].Callee, add));
                }
            }
        }
        return list;
    }

    /// <summary>The path by which a HANDLER itself raises a toast: its own body, plus the lambdas and local functions it
    /// creates (compiler-generated, entered), but never another named method (walled). A handler that calls LoadData,
    /// which toasts its own load failure, is this circuit reporting its own work and is NOT this shape.</summary>
    private static List<MethodBase>? HandlerToastPath(MethodBase handler)
        => G.PathToReach(handler, IsToastShow, depth: 6, wall: m => !SameMethod(m, handler) && !IsCompilerGenerated(m));

    // ── (1) no non-component type holds a ToastService; ToastService is scoped in every host ──────────────────────

    /// <summary>Where a type holds a ToastService: constructor parameters, fields and properties (declared, any access).</summary>
    internal static List<string> ToastServiceHoldings(Type t)
    {
        const BindingFlags All = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static
                                 | BindingFlags.DeclaredOnly;
        var found = new List<string>();
        try
        {
            foreach (var c in t.GetConstructors(All))
                foreach (var p in c.GetParameters())
                    if (p.ParameterType == typeof(ToastService)) found.Add("ctor parameter " + p.Name);
            foreach (var f in t.GetFields(All))
                if (f.FieldType == typeof(ToastService)) found.Add("field " + f.Name);
            foreach (var p in t.GetProperties(All))
                if (p.PropertyType == typeof(ToastService)) found.Add("property " + p.Name);
        }
        catch (Exception ex)   // a type whose members cannot be loaded is reported, never skipped silently
        {
            found.Add("UNREADABLE: " + ex.GetType().Name);
        }
        return found;
    }

    private sealed class SpecimenHolder
    {
        public SpecimenHolder(ToastService toast) => Toast = toast;
        public ToastService Toast { get; }
    }

    [Fact]
    public void Item1_NoNonComponentTypeHoldsAToastServiceUnlessItIsScoped()
    {
        // Control: the detector sees all three shapes on a type built to have them.
        // Presences, not a count (ProductCountGuardCensusTests: an IL reader that pins a number must name its build configuration).
        var specimen = ToastServiceHoldings(typeof(SpecimenHolder));
        Assert.Contains("ctor parameter toast", specimen);
        Assert.Contains("property Toast", specimen);
        Assert.Contains(specimen, h => h.StartsWith("field ", StringComparison.Ordinal));
        Assert.DoesNotContain(specimen, h => h.StartsWith("UNREADABLE", StringComparison.Ordinal));
        // Liveness: the product walk reached the two types this census is about.
        Assert.Contains(typeof(ToastService), G.Types);
        Assert.Contains(typeof(ToastBroadcast), G.Types);

        var scoped = new HashSet<Type>(DesktopRegistrations()
            .Where(d => d.Lifetime == ServiceLifetime.Scoped)
            .SelectMany(TypesOf));

        var offenders = new List<string>();
        foreach (var t in G.Types)
        {
            if (U3IlGraph.Root(t) == typeof(ToastService) || IsComponent(t)) continue;
            var holds = ToastServiceHoldings(t);
            if (holds.Count == 0) continue;
            var root = U3IlGraph.Root(t);
            _out.WriteLine($"{t.FullName} holds a ToastService: {string.Join(", ", holds)}; root scoped={scoped.Contains(root)}");
            if (!scoped.Contains(root)) offenders.Add(t.FullName + " (" + string.Join(", ", holds) + ")");
        }

        Assert.True(offenders.Count == 0,
            "INV-T1/INV-T3: these non-component types hold a ToastService and are not scoped. A singleton (or anything built "
            + "outside a circuit) that holds one gets the ROOT scope's instance, which no circuit's ToastContainer listens to, "
            + "so its toasts are painted nowhere; and if ToastService were made a singleton again they would be painted "
            + "everywhere. Raise engine toasts through ToastBroadcast, or take a per-call sink from the caller:\n  "
            + string.Join("\n  ", offenders));
    }

    [Fact]
    public void Item1b_ToastServiceIsScopedAndToastBroadcastSingletonInEveryHost()
    {
        foreach (var (host, services) in Hosts())
        {
            var toast = services.Where(d => Registers(d, typeof(ToastService))).ToList();
            var bus = services.Where(d => Registers(d, typeof(ToastBroadcast))).ToList();
            _out.WriteLine($"{host}: ToastService [{string.Join(", ", toast.Select(d => d.Lifetime))}] "
                           + $"ToastBroadcast [{string.Join(", ", bus.Select(d => d.Lifetime))}]");

            Assert.True(toast.Count > 0, $"{host}: registers no ToastService (liveness)");
            Assert.True(toast.All(d => d.Lifetime == ServiceLifetime.Scoped && d.ImplementationInstance == null),
                $"{host}: every ToastService registration must be AddScoped (INV-T1). A singleton, or a forwarded instance, "
                + "paints one browser's toasts in every circuit.");
            Assert.True(bus.Count > 0 && bus.All(d => d.Lifetime == ServiceLifetime.Singleton),
                $"{host}: ToastBroadcast must be a singleton (INV-T2: one engine bus per process).");
        }
    }

    // ── (2) the broadcast's callers, its subscribers, and the one audience method ─────────────────────────────────

    [Fact]
    public void Item2_TheCallersOfToastBroadcastAreExactlyTheEngineList()
    {
        var callers = G.CallersOf(c => c.DeclaringType == typeof(ToastBroadcast) && c.Name.StartsWith("Show", StringComparison.Ordinal))
            .Where(x => x.Owner.DeclaringType != null && G.IsProduct(x.Owner))
            .Select(x => U3IlGraph.Root(x.Owner.DeclaringType!).FullName!)
            .Distinct(StringComparer.Ordinal).OrderBy(x => x, StringComparer.Ordinal).ToList();
        foreach (var c in callers) _out.WriteLine("ToastBroadcast.Show* caller: " + c);

        var unlisted = callers.Where(c => !EngineList.ContainsKey(c)).ToList();
        var stale = EngineList.Keys.Where(k => !callers.Contains(k)).ToList();
        Assert.True(unlisted.Count == 0,
            "INV-T2: these types raise toasts on ToastBroadcast (painted in EVERY admitted circuit) and are not on the engine "
            + "list. A toast that reports one caller's action belongs on that caller's own ToastService (INV-T1); a genuine "
            + "no-circuit source goes on EngineList with its reason:\n  " + string.Join("\n  ", unlisted));
        Assert.True(stale.Count == 0,
            "EngineList entries that no longer call ToastBroadcast (a stale allowlist is a hole waiting for a new caller):\n  "
            + string.Join("\n  ", stale));
    }

    [Fact]
    public void Item2b_OnlyToastServiceSubscribesToTheBroadcast_AndItsHandlerAsksAdmitsBroadcast()
    {
        var all = Subscriptions(_ => true);   // every product type (G.Types is the product assembly's)
        var onBus = all.Where(s => s.Accessor.DeclaringType == typeof(ToastBroadcast)).ToList();
        foreach (var s in onBus) _out.WriteLine($"ToastBroadcast subscriber: {U3IlGraph.Name(s.Subscriber)} handler {U3IlGraph.Name(s.Handler)}");

        Assert.True(all.Count > 20, $"liveness: the subscription walk found only {all.Count} subscriptions in the product");
        Assert.NotEmpty(onBus);
        Assert.All(onBus, s => Assert.Equal(typeof(ToastService), U3IlGraph.Root(s.Subscriber.DeclaringType!)));

        var onBroadcast = typeof(ToastService).GetMethod("OnBroadcast", BindingFlags.Instance | BindingFlags.NonPublic);
        Assert.NotNull(onBroadcast);
        Assert.All(onBus, s => Assert.True(SameMethod(s.Handler, onBroadcast!),
            $"ToastService subscribes {U3IlGraph.Name(s.Handler)} to the broadcast; the one admitted route is OnBroadcast"));

        var admits = typeof(ToastService).GetMethod(nameof(ToastService.AdmitsBroadcast))!;
        Assert.True(G.BodyCalls(onBroadcast!).Any(c => SameMethod(c.Callee, admits)),
            "INV-T2: ToastService.OnBroadcast must ask AdmitsBroadcast, the ONE audience method, before it paints anything.");
    }

    // ── (3) component injections: fine by construction (scoped), counted ─────────────────────────────────────────

    [Fact]
    public void Item3_EveryComponentInjectionIsPerCircuit_Counted()
    {
        var injecting = G.Types
            .Where(t => typeof(IComponent).IsAssignableFrom(t) && !t.IsAbstract)
            .Where(t => t.GetProperties(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly)
                .Any(p => p.PropertyType == typeof(ToastService) && p.IsDefined(typeof(InjectAttribute), true)))
            .Select(t => t.FullName!).OrderBy(x => x, StringComparer.Ordinal).ToList();
        _out.WriteLine($"{injecting.Count} components inject ToastService (each gets ITS circuit's scoped instance)");
        foreach (var n in injecting) _out.WriteLine("  " + n);

        Assert.Contains("SQLTriage.Components.Shared.ToastContainer", injecting);
        Assert.Contains("SQLTriage.Components.Shared.AlertMuteNotice", injecting);
        Assert.True(injecting.Count >= 20, $"liveness: only {injecting.Count} injecting components were seen");
    }

    // ── (4) no singleton event carries one caller's toast to every circuit ────────────────────────────────────────

    [Fact]
    public void Item4_NoSingletonEventWhoseComponentSubscriberToasts()
    {
        var singletons = new HashSet<Type>(Hosts()
            .SelectMany(h => h.Services)
            .Where(d => d.Lifetime == ServiceLifetime.Singleton)
            .SelectMany(TypesOf));

        var fromComponents = Subscriptions(IsComponent);
        _out.WriteLine($"{fromComponents.Count} event subscriptions made by components");

        // Control 1: the walk sees a known shell subscription on a known singleton (every profile renders ServerSelector).
        Assert.Contains(fromComponents, s => U3IlGraph.Root(s.Subscriber.DeclaringType!).FullName == "SQLTriage.Components.Shared.ServerSelector"
                                             && s.Accessor.DeclaringType == typeof(GlobalInstanceSelector)
                                             && s.Accessor.Name == "add_OnInstanceChanged");
        Assert.True(singletons.Contains(typeof(GlobalInstanceSelector)), "control: GlobalInstanceSelector must read as a singleton registration");
        // Control 2: the reach detector sees a REAL handler that toasts: ToastContainer.ShowToast raises the suppression
        // notice from inside its InvokeAsync lambda. Were ToastService a singleton again, this pair would be the offender.
        var container = fromComponents.Where(s => U3IlGraph.Root(s.Subscriber.DeclaringType!).FullName == "SQLTriage.Components.Shared.ToastContainer"
                                                  && s.Accessor.DeclaringType == typeof(ToastService)
                                                  && s.Accessor.Name == "add_OnShow").ToList();
        Assert.NotEmpty(container);
        Assert.NotNull(HandlerToastPath(container[0].Handler));

        var offenders = new List<string>();
        var allowedSeen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var s in fromComponents)
        {
            var owner = s.Accessor.DeclaringType;
            if (owner == null || !singletons.Contains(owner)) continue;
            if (!G.IsProduct(s.Handler)) continue;
            var path = HandlerToastPath(s.Handler);
            if (path == null) continue;
            var key = U3IlGraph.Root(s.Subscriber.DeclaringType!).FullName + " -> " + owner.Name + "." + s.Accessor.Name.Substring(4);
            _out.WriteLine($"TOASTING SUBSCRIBER {key} via {string.Join(" > ", path.Select(U3IlGraph.Name))}");
            if (BroadcastByDesign.ContainsKey(key)) { allowedSeen.Add(key); continue; }
            offenders.Add(key + "   (" + string.Join(" > ", path.Select(U3IlGraph.Name)) + ")");
        }

        Assert.True(offenders.Count == 0,
            "INV-T3: a component handler on a SINGLETON's event raises a toast. The event fires in every circuit that has the "
            + "component open, so one caller's result is painted in every circuit (DiagnosticScriptRunner.OnBlobUploadResult "
            + "until 2026-10-27). Pass the result back to the caller through a per-call sink instead, or, if every circuit "
            + "SHOULD see it, add it to BroadcastByDesign with the reason:\n  " + string.Join("\n  ", offenders));
        var stale = BroadcastByDesign.Keys.Where(k => !allowedSeen.Contains(k)).ToList();
        Assert.True(stale.Count == 0, "BroadcastByDesign entries that match nothing any more:\n  " + string.Join("\n  ", stale));
    }

    /// <summary>The C2 twin, closed by construction: the runner has no upload-result event, and its run method takes the
    /// caller's sink. (Reflection over the declared members, not a text search.)</summary>
    [Fact]
    public void Item4b_TheDiagnosticRunnerReportsUploadsPerCall()
    {
        Assert.DoesNotContain(typeof(DiagnosticScriptRunner).GetEvents(BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic),
            e => e.Name == "OnBlobUploadResult");
        var run = typeof(DiagnosticScriptRunner).GetMethod(nameof(DiagnosticScriptRunner.ExecuteScriptAsync))!;
        Assert.Contains(run.GetParameters(), p => p.ParameterType == typeof(Action<string, bool, string>));
        var assess = typeof(SqlAssessmentService).GetMethod(nameof(SqlAssessmentService.RunServerAssessmentAsync))!;
        Assert.Contains(assess.GetParameters(), p => p.ParameterType == typeof(Action<string, string>));
        Assert.DoesNotContain(typeof(SqlAssessmentService).GetConstructors().SelectMany(c => c.GetParameters()),
            p => p.ParameterType == typeof(ToastService));
    }
}
