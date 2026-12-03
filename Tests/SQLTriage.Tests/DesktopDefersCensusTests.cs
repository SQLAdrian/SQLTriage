/* In the name of God, the Merciful, the Compassionate */

using System.Reflection;
using System.Reflection.Emit;
using SQLTriage.Data.Services;
using Xunit.Abstractions;

namespace SQLTriage.Tests;

/// <summary>
/// T2 (lane desktop-defers-to-service, INV-DS1/DS4/DS5, F2, F5, F8, F10). Reads STRUCTURE: the product IL through the
/// house decoder and owner fold (<see cref="U3IlGraph"/>), the same instrument as CommunityBackgroundQueryCensusTests and
/// NotifyPolicyCensusTests. Sets only, never a count. (1) The twin set the host publishes equals Gated ∩ the types
/// WindowsServiceHost.InitializeBackgroundServices reaches. (2) Every twin type implements IDeferrableEngine. (3) Every
/// Gate/MayRun overload reaches HostRole.ShouldRunBackgroundEngines. (4) Every gated tick's gate call names its OWN type
/// (the decision is per type, so a tick that names another type is a tick the deferral misses). (5) Every product call
/// that starts, runs or acknowledges a twin engine comes from a host start/stop method, the engine's own type, a method
/// whose start DEPENDS on the decision (stage 2, S2-5: the decision's result feeds a conditional branch before the start;
/// a decision read and discarded does not count), or a named exception with its reason. (6) The headless host takes its
/// lease before its engines start and releases it after they stop, on the stop hook and on the finally. (7) Stage 2,
/// S2-1: every twin type stamps its own live tick (HostRole.StampLiveTick) after its gate, and no other type stamps.
/// </summary>
// Lane desktop-defers-to-service (T2, T5): IL reads that assert sets and presences only.
[PinsNoProductNumber("pins no number: asserts the twin set EQUALS Gated ∩ host-started (a set), that each twin type implements an "
    + "interface, that each gate overload REACHES the decision, that each tick's gate names its own type, that each "
    + "engine-start site is allowed (its start BRANCHES on the decision), that each twin type STAMPS its live tick after "
    + "its gate and no other type does (sets), and the ORDER of calls in the host.")]
public sealed class DesktopDefersCensusTests
{
    private readonly ITestOutputHelper _out;
    public DesktopDefersCensusTests(ITestOutputHelper output) => _out = output;

    private static U3IlGraph G => U3IlGraph.Product();
    private const string Wsh = "SQLTriage.Data.Services.WindowsServiceHost";

    private static bool IsDecision(MethodBase m)
        => m.DeclaringType == typeof(HostRole) && m.Name is nameof(HostRole.ShouldRunBackgroundEngines) or nameof(HostRole.DefersToHost);

    private static bool IsGate(MethodBase m)
        => m.DeclaringType == typeof(AlertEngineGate) && m.Name is "Gate" or "MayRun";

    [Fact]
    public void TwinSet_isGatedIntersectHostStarted()
    {
        var g = G;
        var universe = CommunityBackgroundQueryCensusTests.Universe(g, out _);
        var hostStarted = universe
            .Where(kv => kv.Value.Any(site => site.StartsWith(CommunityBackgroundQueryCensusTests.ServiceHostStart + " -> ", StringComparison.Ordinal)))
            .Select(kv => kv.Key.FullName!)
            .ToHashSet(StringComparer.Ordinal);
        var fromIl = CommunityBackgroundQueryCensusTests.Gated.Keys.Where(hostStarted.Contains).OrderBy(x => x, StringComparer.Ordinal).ToList();
        _out.WriteLine("Gated ∩ host-started (IL): " + string.Join(", ", fromIl));
        // Harness controls: the host starts the alert engine and (lane bundle-hotspots-collector, I1) the CodeHotspots
        // cache, and does NOT start the Sessions pre-warm, a type that is gated and still desktop-only (F2), so the
        // intersection is a real filter and not every gated type.
        Assert.Contains("SQLTriage.Data.Services.AlertEvaluationService", fromIl);
        Assert.Contains("SQLTriage.Data.Services.CodeHotspotsCacheService", fromIl);
        Assert.Contains("SQLTriage.Data.SessionDataService", CommunityBackgroundQueryCensusTests.Gated.Keys);
        Assert.DoesNotContain("SQLTriage.Data.SessionDataService", fromIl);
        Assert.Equal(fromIl, HostRole.TwinSet.OrderBy(x => x, StringComparer.Ordinal).ToList());
    }

    [Fact]
    public void EveryTwinType_implementsIDeferrableEngine()
    {
        var missing = new List<string>();
        foreach (var name in HostRole.TwinSet)
        {
            var t = G.Asm.GetType(name);
            if (t == null) { missing.Add(name + " (type not found)"); continue; }
            if (!typeof(IDeferrableEngine).IsAssignableFrom(t)) missing.Add(name);
        }
        Assert.True(missing.Count == 0, "F5: every twin-set engine implements IDeferrableEngine, so a flip of the decision "
            + "reaches its memory: " + string.Join(", ", missing));
    }

    [Fact]
    public void EveryGateOverload_reachesTheDecision()
    {
        var gates = I1ConfigStoreAnalyzer.DeclaredMethods(typeof(AlertEngineGate)).Where(m => m.Name is "Gate" or "MayRun").ToList();
        Assert.True(gates.Count >= 2, "CHECK the walk: no Gate/MayRun overloads found.");
        var problems = new List<string>();
        foreach (var m in gates)
        {
            var path = G.PathToReach(m, IsDecision);
            _out.WriteLine($"{m}: " + (path == null ? "DOES NOT REACH" : string.Join(" -> ", path.Select(U3IlGraph.Name))));
            if (path == null) problems.Add(m.ToString()!);
        }
        // Harness control: the switch-only helper must NOT reach it, or the walk proves nothing.
        var helper = I1ConfigStoreAnalyzer.DeclaredMethods(typeof(AlertEngineGate)).First(m => m.Name == nameof(AlertEngineGate.CommunitySwitchAllows));
        Assert.Null(G.PathToReach(helper, IsDecision));
        Assert.True(problems.Count == 0, "INV-DS4: every gate overload consults HostRole.ShouldRunBackgroundEngines: " + string.Join("; ", problems));
    }

    /// <summary>The gate call inside each gated tick (directly, or through the type's MayRunNow getter) is generic, and its
    /// type argument is the tick's own type.</summary>
    [Fact]
    public void EveryGatedTick_namesItsOwnTypeAtTheGate()
    {
        var problems = new List<string>();
        foreach (var (typeName, tickName) in CommunityBackgroundQueryCensusTests.Gated)
        {
            var tick = NotifyPolicyCensusTests.FindTick(typeName, tickName);
            if (tick == null) { problems.Add($"{typeName}.{tickName} not found"); continue; }
            var gateCalls = new List<MethodBase>();
            foreach (var c in G.BodyCalls(tick))
            {
                if (IsGate(c.Callee)) gateCalls.Add(c.Callee);
                else if (c.Callee.Name == "get_MayRunNow" && G.IsProduct(c.Callee))
                    gateCalls.AddRange(G.BodyCalls(c.Callee).Where(x => IsGate(x.Callee)).Select(x => x.Callee));
            }
            if (gateCalls.Count == 0) { problems.Add($"{typeName}.{tickName}: no AlertEngineGate.Gate/MayRun call"); continue; }
            foreach (var callee in gateCalls)
            {
                var arg = callee is MethodInfo mi && mi.IsGenericMethod ? mi.GetGenericArguments()[0] : null;
                _out.WriteLine($"{typeName}.{tickName}: gate names {arg?.FullName ?? "(not generic)"}");
                if (arg == null || U3IlGraph.Root(arg).FullName != typeName)
                    problems.Add($"{typeName}.{tickName}: its gate call names {arg?.FullName ?? "no type"}, not {typeName}, so HostRole decides for the wrong type.");
            }
        }
        Assert.True(problems.Count == 0, "F2/INV-DS4: " + string.Join(Environment.NewLine, problems));
    }

    // ── (7) S2-1: every twin stamps its own live tick after its gate ─────────────────────────────────────────────

    private static bool IsStamp(MethodBase m) => m.DeclaringType == typeof(HostRole) && m.Name == nameof(HostRole.StampLiveTick);

    /// <summary>The stamp is the ONE way a host publishes that a twin is live (HostRole.StampLiveTick). Every twin type
    /// must call it from a method whose body consults its gate first (AlertEngineGate.Gate/MayRun, directly or through the
    /// type's MayRunNow getter), and no type outside the twin set may call it: a stamp from anywhere else would make a
    /// desktop defer an engine that is not running.</summary>
    [Fact]
    public void EveryTwinType_stampsItsLiveTickAfterItsGate()
    {
        var twins = HostRole.TwinSet.Select(n => G.Asm.GetType(n)).Where(t => t != null).Select(t => t!).ToHashSet();
        Assert.Empty(HostRole.TwinSet.Where(n => G.Asm.GetType(n) == null));   // every twin name resolves to a type (a set, not a count)
        var problems = new List<string>();
        var stamped = new SortedSet<string>(StringComparer.Ordinal);
        foreach (var (owner, call) in G.CallersOf(IsStamp))
        {
            var ownerName = U3IlGraph.Name(owner);
            var root = owner.DeclaringType == null ? null : U3IlGraph.Root(owner.DeclaringType);
            _out.WriteLine("STAMP " + ownerName);
            if (root == null || !twins.Contains(root)) { problems.Add($"{ownerName} stamps a live tick but is not a twin engine."); continue; }
            if (!GateComesFirst(owner, call)) { problems.Add($"{ownerName} stamps its live tick without consulting its gate first."); continue; }
            stamped.Add(root.FullName!);
        }
        foreach (var t in twins.Select(t => t.FullName!).OrderBy(x => x, StringComparer.Ordinal))
            if (!stamped.Contains(t)) problems.Add($"{t} never stamps its live tick after its gate, so its host copy is never measured (S2-1).");
        // Harness control: the alert engine stamps (both profiles).
        Assert.Contains("SQLTriage.Data.Services.AlertEvaluationService", stamped);
        Assert.True(problems.Count == 0, "S2-1: " + Environment.NewLine + string.Join(Environment.NewLine, problems));
    }

    private static bool GateComesFirst(MethodBase owner, U3IlGraph.Call site)
    {
        var body = G.BodyCalls(owner).ToList();
        var at = body.FindIndex(c => c.Caller == site.Caller && c.Offset == site.Offset);
        for (var i = 0; i < at; i++)
        {
            var c = body[i].Callee;
            if (IsGate(c)) return true;
            if (c.Name == "get_MayRunNow" && G.IsProduct(c) && G.BodyCalls(c).Any(x => IsGate(x.Callee))) return true;
        }
        return false;
    }

    // ── (5) the engine-start sites (F8) ───────────────────────────────────────────────────────────────────────────

    private static readonly HashSet<string> StartNames = new(StringComparer.Ordinal)
    {
        "Start", "Stop", "EnsureStarted", "StartBackgroundLoop", "StartAsync", "EvaluateAllAsync", "RunTaskNowAsync", "TickAsync",
        "AcknowledgeAlert", "AcknowledgeAll",   // F7: acknowledgement belongs to whoever runs the engine
    };

    /// <summary>Allowed callers with their reason. Host start and stop methods, and each named exception.</summary>
    internal static readonly IReadOnlyDictionary<string, string> AllowedCallers = new Dictionary<string, string>(StringComparer.Ordinal)
    {
        [CommunityBackgroundQueryCensusTests.AppOnStartup] = "the desktop start block: engines start and idle at their gated tick, which is what makes the hand-back work",
        [CommunityBackgroundQueryCensusTests.ServiceHostStart] = "the headless host's start method (it never defers) and its captured stop closures",
        ["SQLTriage.App.StopBackgroundServices"] = "the desktop's shutdown (OnExit) stops what it started",
        ["SQLTriage.Data.Services.ScheduledTaskEngine.RunTaskNowAsync"] = "the engine's own method",
        ["SQLTriage.Pages.ScheduledTasks.RunNow"] = "a user's explicit Run now of ONE task: an on-demand action, like a page read; it runs in this window by request",
    };

    [Fact]
    public void EveryEngineStartSite_isAHostTheEngineOrDecisionFirst()
    {
        var twins = HostRole.TwinSet.Select(n => G.Asm.GetType(n)).Where(t => t != null).ToHashSet();
        var sites = G.CallersOf(c => c.DeclaringType != null && twins.Contains(U3IlGraph.Root(c.DeclaringType)) && StartNames.Contains(c.Name)).ToList();
        var problems = new List<string>();
        var seen = new SortedSet<string>(StringComparer.Ordinal);
        foreach (var (owner, call) in sites)
        {
            var ownerName = U3IlGraph.Name(owner);
            var callee = U3IlGraph.Name(call.Callee);
            seen.Add(ownerName + " -> " + callee);
            if (owner.DeclaringType != null && twins.Contains(U3IlGraph.Root(owner.DeclaringType))) continue;   // the engine's own loop or Dispose
            if (AllowedCallers.ContainsKey(ownerName)) continue;
            if (DecisionComesFirst(owner, call)) continue;
            problems.Add($"{ownerName} calls {callee} without consulting HostRole first. Call HostRole.DefersToHost<T>() before it, or name the site in AllowedCallers with its reason.");
        }
        foreach (var s in seen) _out.WriteLine("SITE " + s);
        // Harness control: the desktop start block starts the alert engine (both profiles).
        Assert.Contains(CommunityBackgroundQueryCensusTests.AppOnStartup + " -> SQLTriage.Data.Services.AlertEvaluationService.Start", seen);
        // In the full build the Alerts page's controls are sites, and must be decision-first.
        if (G.Asm.GetType("SQLTriage.Pages.Alerts") != null)
        {
            Assert.Contains("SQLTriage.Pages.Alerts.ToggleEngine -> SQLTriage.Data.Services.AlertEvaluationService.Start", seen);
            Assert.Contains("SQLTriage.Pages.Alerts.RunNow -> SQLTriage.Data.Services.AlertEvaluationService.EvaluateAllAsync", seen);
        }
        Assert.True(problems.Count == 0, "INV-DS4 (F8): " + Environment.NewLine + string.Join(Environment.NewLine, problems.Distinct()));
    }

    /// <summary>The owner's body consults the decision (HostRole directly, or a getter whose body does) before this call,
    /// AND the start depends on it (S2-5, gate G3b): the decision's result feeds a conditional branch before the start.</summary>
    private static bool DecisionComesFirst(MethodBase owner, U3IlGraph.Call site)
    {
        var body = G.BodyCalls(owner).ToList();
        var at = body.FindIndex(c => c.Caller == site.Caller && c.Offset == site.Offset);
        if (at < 0) return false;
        for (var i = 0; i < at; i++)
        {
            var c = body[i].Callee;
            var isDecision = IsDecision(c)
                || (c.Name.StartsWith("get_", StringComparison.Ordinal) && G.IsProduct(c) && G.BodyCalls(c).Any(x => IsDecision(x.Callee)));
            if (isDecision && FeedsABranchBefore(body[i], site)) return true;
        }
        return false;
    }

    /// <summary>
    /// STRUCTURE, from the decoded IL of the one body holding both calls: after the decision call, only local stores and
    /// loads, constants and comparisons may come before a conditional branch, and that branch comes before the start call.
    /// A result that is popped, passed to another call, or never branched on does not count. LIMIT, stated: this proves the
    /// decision's result is BRANCHED ON before the start, not that every path through that branch skips the start.
    /// </summary>
    private static bool FeedsABranchBefore(U3IlGraph.Call decision, U3IlGraph.Call start)
    {
        if (decision.Caller != start.Caller) return false;
        var il = I1ConfigStoreAnalyzer.IlOf(decision.Caller);
        if (il == null) return false;
        var ins = I1ConfigStoreAnalyzer.Decode(il);
        var k = ins.FindIndex(x => x.Offset == decision.Offset);
        if (k < 0) return false;
        for (var j = k + 1; j < ins.Count && j <= k + 8; j++)
        {
            if (ins[j].Offset >= start.Offset) return false;
            var op = ins[j].Op;
            if (op.FlowControl == FlowControl.Cond_Branch) return true;
            var name = op.Name ?? "";
            var passThrough = name.StartsWith("stloc", StringComparison.Ordinal) || name.StartsWith("ldloc", StringComparison.Ordinal)
                || name.StartsWith("ldc.i4", StringComparison.Ordinal) || name is "ceq" or "cgt" or "cgt.un" or "clt" or "clt.un" or "not" or "nop" or "dup";
            if (!passThrough) return false;
        }
        return false;
    }

    // ── (6) the lease order in the headless host (F10, T3) ──────────────────────────────────────────────────────────

    [Fact]
    public void TheHostTakesTheLeaseBeforeItsEnginesAndReleasesItAfter()
    {
        var wsh = G.Asm.GetType(Wsh)!;
        var run = I1ConfigStoreAnalyzer.DeclaredMethods(wsh).Single(m => m.Name == "RunServer");
        var body = G.BodyCalls(run).ToList();
        int First(Func<MethodBase, bool> f) => body.FindIndex(c => f(c.Callee));
        int Last(Func<MethodBase, bool> f) => body.FindLastIndex(c => f(c.Callee));

        // Lane bundle-history-stores-honest (SV0, Adrian's ruling A2): the lease and the engines start in RunServer's start
        // block, the local function StartWorkersAfterStoreFormat that StoreFormatStartService runs after the store rewrite.
        // RunServer creates that block (its ldftn) after MarkHeadlessHost; inside it the lease still precedes the engines.
        var mark = First(m => m.DeclaringType == typeof(HostRole) && m.Name == nameof(HostRole.MarkHeadlessHost));
        var blockRef = First(m => m.Name.Contains("g__StartWorkersAfterStoreFormat", StringComparison.Ordinal));
        Assert.True(blockRef >= 0, "RunServer no longer creates its start block StartWorkersAfterStoreFormat: re-anchor this guard.");
        var blockBody = G.BodyCalls(body[blockRef].Callee).ToList();
        var acquire = blockBody.FindIndex(c => c.Callee.DeclaringType == typeof(HostEngineLeaseWriter) && c.Callee.Name == nameof(HostEngineLeaseWriter.TryAcquire));
        var start = blockBody.FindIndex(c => c.Callee.Name == "InitializeBackgroundServices");
        var stopOnce = Last(m => m.Name.Contains("StopBackgroundServicesOnce", StringComparison.Ordinal));
        var release = Last(m => m.DeclaringType == typeof(HostEngineLeaseWriter) && m.Name == "Dispose");
        _out.WriteLine($"RunServer: mark #{mark}, start block #{blockRef}; block: acquire #{acquire}, start #{start}; RunServer: last stop-once #{stopOnce}, last release #{release}");
        Assert.True(mark >= 0 && mark < blockRef, "MarkHeadlessHost must come before the lease (the host never defers).");
        Assert.True(acquire >= 0 && acquire < start, "The lease must be taken BEFORE InitializeBackgroundServices (F10 phase one).");
        Assert.True(stopOnce >= 0 && release > stopOnce, "The finally must release the lease AFTER it stops the engines.");

        var once = I1ConfigStoreAnalyzer.DeclaredMethods(wsh).Concat(wsh.GetNestedTypes(BindingFlags.NonPublic).SelectMany(I1ConfigStoreAnalyzer.DeclaredMethods))
            .Single(m => m.Name.Contains("g__StopBackgroundServicesOnce", StringComparison.Ordinal));
        var onceBody = G.BodyCalls(once).ToList();
        var stops = onceBody.FindIndex(c => c.Callee.Name == "StopBackgroundServices");
        var rel = onceBody.FindIndex(c => c.Callee.DeclaringType == typeof(HostEngineLeaseWriter) && c.Callee.Name == "Dispose");
        Assert.True(stops >= 0 && rel > stops, "The stop hook must release the lease AFTER StopBackgroundServices.");
    }
}
