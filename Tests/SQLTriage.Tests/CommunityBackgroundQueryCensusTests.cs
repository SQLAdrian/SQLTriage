/* In the name of God, the Merciful, the Compassionate */

using System.Reflection;
using System.Runtime.CompilerServices;
using SQLTriage.Data.Services;
using Xunit.Abstractions;

namespace SQLTriage.Tests;

/// <summary>
/// T19 (lane service-first-U3, INV-N1; Q12 a, Q4-5 a). In a community build nothing a host starts contacts a server
/// until "Watch my servers and pop up alerts" is on. This census reads STRUCTURE (the IL of every method of
/// <c>App</c> and <c>WindowsServiceHost</c>, compiler-generated lambdas, local functions and state machines folded to
/// their owner by the house OwnerOf rule) and keeps the call instructions whose owner is <c>App.OnStartupAsync</c> or
/// <c>WindowsServiceHost.InitializeBackgroundServices</c>. Every product type those instructions call a method of, or
/// resolve with <c>GetService&lt;T&gt;</c>/<c>GetRequiredService&lt;T&gt;</c>, must be in exactly one of
/// <see cref="Gated"/>, <see cref="Exempt"/> or <see cref="NotAService"/>, and each list is checked against the IL:
/// an EXEMPT type reaches no server from any of its methods, a NOT-A-SERVICE type holds no timer and the host calls
/// nothing on it that reaches a server. It never pins a count.
/// </summary>
[PinsNoProductNumber("pins no number: asserts every product type the two hosts start is on exactly one of three named lists, that "
    + "no EXEMPT or NOT-A-SERVICE type reaches a server, and that the two harness specimens are seen. Types are "
    + "printed, never counted. Nothing frozen, nothing to invalidate.")]
public sealed class CommunityBackgroundQueryCensusTests
{
    private readonly ITestOutputHelper _out;
    public CommunityBackgroundQueryCensusTests(ITestOutputHelper output) => _out = output;

    internal const string AppOnStartup = "SQLTriage.App.OnStartupAsync";
    internal const string ServiceHostStart = "SQLTriage.Data.Services.WindowsServiceHost.InitializeBackgroundServices";

    /// <summary>GATED: type full name -> the method whose FIRST act is <c>AlertEngineGate.MayRun</c>. For
    /// SessionDataService the gate sits at the desktop's call site, the local function TriggerPrefetch.
    /// NotifyPolicyCensusTests item (7) reads this set and checks the gate precedes the first reaching call.</summary>
    internal static readonly IReadOnlyDictionary<string, string> Gated = new Dictionary<string, string>(StringComparer.Ordinal)
    {
        ["SQLTriage.Data.Services.AlertEvaluationService"] = "EvaluateAllAsync",
        ["SQLTriage.Data.Services.AlertBaselineService"] = "RunSeedCycleAsync",
        ["SQLTriage.Data.Services.HealthMetricsCollectorService"] = "CollectAllAsync",
        ["SQLTriage.Data.Services.ResourceHistoryCollectorService"] = "CollectAllAsync",
        ["SQLTriage.Data.Services.OwnImpactCollectorService"] = "CollectAllAsync",
        ["SQLTriage.Data.Services.BlockingForensicsService"] = "CollectAllAsync",
        ["SQLTriage.Data.Services.ConnectionHealthService"] = "CheckAllAsync",
        ["SQLTriage.Data.Services.WaitStatsService"] = "LoopAsync",
        ["SQLTriage.Data.Services.MetricHistoryCollectorService"] = "CollectAllAsync",
        ["SQLTriage.Data.Services.CodeHotspotsCacheService"] = "CaptureAllAsync",
        ["SQLTriage.Data.Services.ScheduledTaskEngine"] = "ExecuteAllDueAsync",
        ["SQLTriage.Data.Services.Capacity.ConsolidationCollector"] = "TickAsync",
        ["SQLTriage.Data.Services.MissingIndexSnapshotCollector"] = "TickAsync",
        ["SQLTriage.Data.SessionDataService"] = "App.TriggerPrefetch",
    };

    /// <summary>EXEMPT: a started service that opens no server connection, with the reason.</summary>
    internal static readonly IReadOnlyDictionary<string, string> Exempt = new Dictionary<string, string>(StringComparer.Ordinal)
    {
        ["SQLTriage.Data.LogCleanupService"] = "local log files only; opens no server connection",
        ["SQLTriage.Data.Caching.CacheEvictionService"] = "the local cache only; opens no server connection",
        ["SQLTriage.Data.Caching.liveQueriesMaintenanceService"] = "local SQLite maintenance only; opens no server connection",
        ["SQLTriage.Data.Services.AcceptedFindingsService"] = "prunes the local accepted-findings store only; opens no server connection",
        ["SQLTriage.Data.Scheduling.IQueryOrchestrator"] = "a transport: executes only work a page, the engine or a gated service enqueues; starts no query of its own and opens no server connection",
        ["SQLTriage.Data.Services.DevBridgeService"] = "local debug listener; opens no server connection",
        ["SQLTriage.Data.MemoryMonitorService"] = "reads this process's memory only; opens no server connection",
        ["SQLTriage.Data.Services.HistoricalPerformanceService"] = "rolls up samples already in the local store; opens no server connection",
        ["SQLTriage.Data.Services.UptimeTrackerService"] = "records this process's own uptime locally; opens no server connection",
        ["SQLTriage.Data.AuditLogService"] = "writes the local audit log; its timer flushes to local files; opens no server connection",
        ["SQLTriage.Data.Services.Licensing.LicenseService"] = "licence lease recheck (hourly timer, OnLeaseRecheckTick): reads local lease files and the local clock store only; opens no server connection; must run in every profile so a lapse or revocation applies",
    };

    /// <summary>NOT-A-SERVICE: no timer of its own, and the host calls nothing on it that reaches a server.</summary>
    internal static readonly IReadOnlyDictionary<string, string> NotAService = new Dictionary<string, string>(StringComparer.Ordinal)
    {
        ["SQLTriage.Data.ConfigurationValidator"] = "validates local configuration once; no timer, no server",
        ["SQLTriage.Data.UserSettingsService"] = "reads local settings; no timer, no server",
        ["SQLTriage.Data.AutoUpdateService"] = "reads the local version for the startup line; no server",
        ["SQLTriage.Data.ServerConnectionManager"] = "the local server list; the host reads it and subscribes to changes",
        ["SQLTriage.Data.Caching.ICacheHotTier"] = "the in-memory cache; compacted on memory pressure",
        ["SQLTriage.Data.Services.PerformanceInspectorService"] = "a local on/off switch",
        ["SQLTriage.Data.Services.ConfigBaselineService"] = "compares local configuration files once at startup",
        ["SQLTriage.Data.Services.ShortcutIconService"] = "rewrites local shortcuts once at startup",
        ["SQLTriage.Data.SqliteCipherHelper"] = "ConvertStoresAtStart rewrites the local encrypted store files once at start (lane bundle-history-stores-honest, D2'); no timer, no server",
        ["SQLTriage.Data.Services.HostRole"] = "HostOfThisInstallIsLiveAtStart reads this install's local host lease file and lock once at start, before the store rewrite (lane bundle-history-stores-honest, fix round 1, rows S8/S9); no timer, no server",
        ["SQLTriage.Data.Services.ChangeItemService"] = "evaluated only after an audit the user ran completes (the scan-completion event)",
        ["SQLTriage.Data.CheckExecutionService"] = "the host reads stored results (GetResults) after an audit completes",
        ["SQLTriage.Data.WebView2Helper"] = "checks the local WebView2 runtime; no server",
        ["SQLTriage.Data.WebView2Status"] = "WebView2 runtime status data",
        ["SQLTriage.Data.Services.AlertDefinitionService"] = "the alert definitions store; the desktop reads the community switch from it before the session pre-warm",
        ["SQLTriage.Data.Services.AlertEngineGate"] = "the INV-N1 gate itself",
        ["SQLTriage.Data.ServiceCollectionExtensions"] = "registers services with the container; runs nothing",
        ["SQLTriage.Data.Services.FeatureRegistrar"] = "registers feature gates; runs nothing",
        ["SQLTriage.Data.BuildMode"] = "a build-mode flag",
        ["SQLTriage.Data.NoServerIdleNotice"] = "writes the one no-server idle log line",
        ["SQLTriage.Data.SqlServerConnectionFactory"] = "the service host reads IsUnconfigured (is any server configured); that call opens nothing",
        ["SQLTriage.Data.MemoryPressureEventArgs"] = "event data",
        ["SQLTriage.Data.Services.AssessmentRunCompletedEventArgs"] = "event data",
        ["SQLTriage.Data.Services.ShortcutIconReport"] = "a report object",
        ["SQLTriage.Data.CancellationClassifier"] = "a static pure classifier (K5, lane antigravity-waves-1-7-land, W2R2 tail 2): the desktop start block's exit-token catch asks IsCancelled and writes LogCoincident's one Debug line; no timer, no server",
    };

    /// <summary>The ONE exact host-called method allowed to touch the REACH set from a NOT-A-SERVICE type, with the reason:
    /// it reads the server LIST (GetEnabledConnections, a REACH member because a loop over it is how a service reaches
    /// servers) to answer "is any server configured", and opens nothing. Allowed only when nothing ELSE the method
    /// reaches is in the REACH set.</summary>
    internal static readonly IReadOnlyDictionary<string, string> ListReadOnly = new Dictionary<string, string>(StringComparer.Ordinal)
    {
        ["SQLTriage.Data.SqlServerConnectionFactory.get_IsUnconfigured"] =
            "the service host asks whether any server is configured before it logs the idle line; reads the list, opens nothing",
    };

    /// <summary>Host-called methods that only REGISTER services: the lambdas they hold are DI factories, run when a
    /// service is first resolved, not at startup, so their bodies are not walked from the host. Every service a host
    /// actually resolves or starts is in the universe through its own call and classified there.</summary>
    internal static readonly IReadOnlyDictionary<string, string> RegistrationOnly = new Dictionary<string, string>(StringComparer.Ordinal)
    {
        ["SQLTriage.Data.ServiceCollectionExtensions.AddSharedServices"] =
            "builds the DI container; its factory lambdas run on first resolve (a page read or a started service), not here",
    };

    /// <summary>THE REACH SET (brief r6, B-09 with A-12): a call to one of these opens, or is about to open, a
    /// connection to a monitored server.</summary>
    internal static bool Reach(MethodBase callee)
    {
        var t = callee.DeclaringType;
        if (t == null) return false;
        var tn = t.FullName ?? "";
        if (tn == "SQLTriage.Data.IDbConnectionFactory") return true;
        if (tn == "SQLTriage.Data.SqlServerConnectionFactory" && callee.Name == "CreateConnection") return true;
        if (tn == "Microsoft.Data.SqlClient.SqlConnection"
            && (callee is ConstructorInfo || callee.Name is "Open" or "OpenAsync")) return true;
        if ((tn == "SQLTriage.Data.ServerConnectionManager" || tn == "SQLTriage.Data.IServerConnectionManager")
            && callee.Name == "GetEnabledConnections") return true;
        if (callee.Name == "ExecuteQueryAsync" && tn.StartsWith("SQLTriage.", StringComparison.Ordinal)) return true;
        return false;
    }

    private static readonly string[] HostTypes = { "SQLTriage.App", "SQLTriage.Data.Services.WindowsServiceHost" };

    /// <summary>The universe: product type -> the host-owned call sites that name it (folded owner + callee).</summary>
    internal static Dictionary<Type, List<string>> Universe(U3IlGraph g, out HashSet<string> seenCallees)
    {
        var universe = new Dictionary<Type, List<string>>();
        seenCallees = new HashSet<string>(StringComparer.Ordinal);
        foreach (var t in g.Types)
        {
            var root = U3IlGraph.Root(t);
            if (!HostTypes.Contains(root.FullName)) continue;
            foreach (var m in I1ConfigStoreAnalyzer.DeclaredMethods(t))
            {
                var owner = g.OwnerOf(m);
                var ownerName = U3IlGraph.Name(owner);
                if (ownerName != AppOnStartup && ownerName != ServiceHostStart) continue;
                foreach (var c in g.CallsOf(m))
                {
                    seenCallees.Add(U3IlGraph.Name(c.Callee));
                    var named = new List<Type>();
                    if (c.Callee.DeclaringType != null) named.Add(U3IlGraph.Root(c.Callee.DeclaringType));
                    if (c.Callee is MethodInfo mi && mi.IsGenericMethod
                        && mi.Name is "GetService" or "GetRequiredService")
                        named.AddRange(mi.GetGenericArguments().Select(U3IlGraph.Root));
                    foreach (var n in named)
                    {
                        if (n.Assembly != g.Asm) continue;
                        if (HostTypes.Contains(n.FullName)) continue;
                        if (n.IsDefined(typeof(CompilerGeneratedAttribute), false)) continue;
                        if (!universe.TryGetValue(n, out var sites)) universe[n] = sites = new List<string>();
                        sites.Add(ownerName + " -> " + U3IlGraph.Name(c.Callee));
                    }
                }
            }
        }
        return universe;
    }

    [Fact]
    public void EveryServiceAHostStarts_isGatedOrAReasonedExemption()
    {
        var g = U3IlGraph.Product();
        var universe = Universe(g, out var seen);

        foreach (var kv in universe.OrderBy(k => k.Key.FullName, StringComparer.Ordinal))
            _out.WriteLine($"UNIVERSE {kv.Key.FullName}: {string.Join("; ", kv.Value.Distinct().Take(4))}");

        // Harness controls: a census that sees nothing passes everything. Both calls sit inside lambdas or a local
        // function, which is exactly what a Start-name grep misses.
        Assert.True(seen.Contains("SQLTriage.Data.Services.AlertBaselineService.StartAsync"),
            "The walk did not see AlertBaselineService.StartAsync, which both hosts call inside a Task.Run lambda. CHECK the walk.");
        Assert.True(seen.Contains("SQLTriage.Data.SessionDataService.PrefetchAsync"),
            "The walk did not see SessionDataService.PrefetchAsync, which the desktop calls inside the local function TriggerPrefetch. CHECK the walk.");

        var problems = new List<string>();
        foreach (var (type, sites) in universe)
        {
            var name = type.FullName!;
            var lists = new[] { Gated.ContainsKey(name), Exempt.ContainsKey(name), NotAService.ContainsKey(name) }.Count(x => x);
            if (lists == 0)
                problems.Add($"UNCLASSIFIED {name} (called as {string.Join("; ", sites.Distinct().Take(3))}): put it in Gated (it reaches a server: add AlertEngineGate.MayRun as the first statement of its tick), Exempt (no server connection, with that reason) or NotAService.");
            else if (lists > 1)
                problems.Add($"{name} is on more than one list.");
        }

        // EXEMPT: no method of the type (or, for an interface, of any product type implementing it) reaches.
        foreach (var name in Exempt.Keys)
        {
            var type = g.Asm.GetType(name);
            if (type == null) continue;
            foreach (var impl in ImplementationsOf(g, type))
                foreach (var m in AllMethods(impl))
                {
                    var path = g.PathToReach(m, Reach);
                    if (path != null)
                        problems.Add($"EXEMPT {name} reaches a server: {string.Join(" -> ", path.Select(U3IlGraph.Name))}. Gate it instead.");
                }
        }

        // NOT-A-SERVICE: no timer field, and nothing the host calls on it reaches.
        foreach (var (type, sites) in universe)
        {
            if (!NotAService.ContainsKey(type.FullName!)) continue;
            if (AllTypes(type).Any(HoldsATimer))
                problems.Add($"NOT-A-SERVICE {type.FullName} holds a timer, so it is a service: classify it as Gated or Exempt.");
            foreach (var site in sites.Distinct())
            {
                var calleeName = site.Substring(site.IndexOf("-> ", StringComparison.Ordinal) + 3);
                foreach (var m in AllMethods(type).Where(m => U3IlGraph.Name(m) == calleeName))
                {
                    if (RegistrationOnly.ContainsKey(calleeName)) continue;
                    var path = g.PathToReach(m, Reach);
                    if (path != null && ListReadOnly.ContainsKey(calleeName)
                        && g.PathToReach(m, c => Reach(c) && c.Name != "GetEnabledConnections") == null) continue;   // the named list read, and nothing else
                    if (path != null)
                        problems.Add($"NOT-A-SERVICE {type.FullName}: the host calls {calleeName}, which reaches a server: {string.Join(" -> ", path.Select(U3IlGraph.Name))}.");
                }
            }
        }

        Assert.True(problems.Count == 0, "INV-N1: in a community build nothing a host starts may contact a server until the switch is on."
            + Environment.NewLine + string.Join(Environment.NewLine, problems));
    }

    /// <summary>
    /// GATE-U3-1 (fix round 1). The Gated list names each type's tick, and NotifyPolicyCensusTests item (7) shows
    /// <c>AlertEngineGate.MayRun</c> comes before the first reaching call INSIDE that tick. Alone, that let a host-called
    /// method reach a server BESIDE the tick: gate mutation G09 gave <c>HealthMetricsCollectorService.Start</c> a direct
    /// <c>CollectServerAsync</c> call and every census stayed green. So every call a host start method makes on a GATED
    /// type (a method of it, or its constructors when the host resolves it with GetService/GetRequiredService) is walked
    /// with <see cref="U3IlGraph.PathToReach"/>, the tick as a wall: the walk may reach the REACH set only by passing
    /// through the tick, where item (7) has shown the gate comes first. A host call that sits inside the tick itself
    /// (SessionDataService's tick is the desktop's local function TriggerPrefetch, and its lambda calls PrefetchAsync) is
    /// item (7)'s to check, not this walk's. STRUCTURE, the same IL walk as the rest of this census; it pins no count.
    /// </summary>
    [Fact]
    public void EveryHostCallOnAGatedService_reachesAServerOnlyThroughItsTick()
    {
        var g = U3IlGraph.Product();
        var hostCalls = HostCalls(g).ToList();
        var problems = new List<string>();
        var walked = new HashSet<string>(StringComparer.Ordinal);

        foreach (var (typeName, tickName) in Gated)
        {
            var type = g.Asm.GetType(typeName);
            var tick = NotifyPolicyCensusTests.FindTick(typeName, tickName);
            if (type == null || tick == null) { problems.Add($"{typeName}: the type or its gated method {tickName} was not found."); continue; }
            var insideTick = TickCalls(g, tick);
            bool IsTick(MethodBase m) => m.Module == tick.Module && m.MetadataToken == tick.MetadataToken;

            foreach (var c in hostCalls)
            {
                var entries = new List<MethodBase>();
                if (c.Callee.DeclaringType != null && U3IlGraph.Root(c.Callee.DeclaringType) == type)
                    entries.Add(c.Callee is MethodInfo gm && gm.IsGenericMethod && !gm.IsGenericMethodDefinition ? gm.GetGenericMethodDefinition() : c.Callee);
                if (c.Callee is MethodInfo mi && mi.IsGenericMethod && mi.Name is "GetService" or "GetRequiredService"
                    && mi.GetGenericArguments().Any(a => U3IlGraph.Root(a) == type))
                    entries.AddRange(type.GetConstructors(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic));
                if (entries.Count == 0 || insideTick.Contains(c)) continue;

                foreach (var entry in entries)
                {
                    var name = U3IlGraph.Name(entry);
                    walked.Add(name);
                    var path = g.PathToReach(entry, Reach, wall: IsTick);
                    _out.WriteLine($"WALK {name} (tick {tickName}): " + (path == null ? "reaches only through the tick" : "REACHES " + string.Join(" -> ", path.Select(U3IlGraph.Name))));
                    if (path != null)
                        problems.Add($"GATED {typeName}: the host calls {name}, which reaches a server without passing through {tickName}: {string.Join(" -> ", path.Select(U3IlGraph.Name))}. Move the reaching call into {tickName}, after its AlertEngineGate.MayRun.");
                }
            }
        }

        // Harness control: a walk that sees nothing passes everything. The host starts this collector by calling Start.
        Assert.True(walked.Contains("SQLTriage.Data.Services.HealthMetricsCollectorService.Start"),
            "The walk did not see HealthMetricsCollectorService.Start, which both hosts call. CHECK the walk. Walked: " + string.Join(", ", walked));
        Assert.True(problems.Count == 0, "INV-N1: a gated service reaches a server only through its gated tick."
            + Environment.NewLine + string.Join(Environment.NewLine, problems));
    }

    /// <summary>Every raw call instruction in a host start method, its lambdas, local functions and state machines
    /// included (folded to the owner by the house OwnerOf rule, as <see cref="Universe"/> does).</summary>
    internal static IEnumerable<U3IlGraph.Call> HostCalls(U3IlGraph g)
    {
        foreach (var t in g.Types)
        {
            if (!HostTypes.Contains(U3IlGraph.Root(t).FullName)) continue;
            foreach (var m in I1ConfigStoreAnalyzer.DeclaredMethods(t))
            {
                var ownerName = U3IlGraph.Name(g.OwnerOf(m));
                if (ownerName != AppOnStartup && ownerName != ServiceHostStart) continue;
                foreach (var c in g.CallsOf(m)) yield return c;
            }
        }
    }

    /// <summary>The call instructions inside a tick: its own body and state machine, plus the compiler-generated
    /// lambdas and local functions of its own type that it reaches (for TriggerPrefetch, the Task.Run lambda).</summary>
    internal static HashSet<U3IlGraph.Call> TickCalls(U3IlGraph g, MethodBase tick)
    {
        var calls = new HashSet<U3IlGraph.Call>();
        var root = tick.DeclaringType == null ? null : U3IlGraph.Root(tick.DeclaringType);
        var todo = new Stack<MethodBase>(new[] { tick });
        var done = new HashSet<MethodBase>();
        while (todo.Count > 0)
        {
            var m = todo.Pop();
            if (!done.Add(m)) continue;
            foreach (var c in g.BodyCalls(m))
            {
                calls.Add(c);
                var callee = c.Callee;
                if (g.IsProduct(callee) && callee.DeclaringType != null && U3IlGraph.Root(callee.DeclaringType) == root
                    && (callee.Name.StartsWith("<", StringComparison.Ordinal) || callee.DeclaringType.IsDefined(typeof(CompilerGeneratedAttribute), false)))
                    todo.Push(callee);
            }
        }
        return calls;
    }

    internal static IEnumerable<Type> ImplementationsOf(U3IlGraph g, Type t)
        => t.IsInterface ? g.Types.Where(x => !x.IsInterface && t.IsAssignableFrom(x)) : new[] { t };

    internal static IEnumerable<Type> AllTypes(Type t)
    {
        yield return t;
        foreach (var n in t.GetNestedTypes(BindingFlags.Public | BindingFlags.NonPublic))
            foreach (var x in AllTypes(n)) yield return x;
    }

    internal static IEnumerable<MethodBase> AllMethods(Type t) => AllTypes(t).SelectMany(I1ConfigStoreAnalyzer.DeclaredMethods);

    private static bool HoldsATimer(Type t)
        => t.GetFields(BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly)
            .Any(f => f.FieldType == typeof(PeriodicTimer) || f.FieldType == typeof(System.Threading.Timer)
                      || f.FieldType == typeof(System.Timers.Timer));
}
