/* In the name of God, the Merciful, the Compassionate */

using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using Xunit.Abstractions;

namespace SQLTriage.Tests;

/// <summary>
/// Lane boot-splash-real-progress (S-INV-1, S-INV-2, S-INV-6). The desktop start block, the background services that
/// <c>App.OnStartupAsync</c> resolves and starts, runs as ONE lambda passed to <c>Task.Run</c>, so the UI thread is free
/// to create the window and the start screen while they start. Before this lane the block ran on the UI thread and the
/// window could not appear until every service had started.
///
/// <para>STRUCTURE, not characters (CLAUDE.md generation rule 2(b)): this reads the product IL with the house decoder
/// (<see cref="U3IlGraph"/> over <see cref="I1ConfigStoreAnalyzer"/>). Every step is a decoded call, callvirt, newobj or
/// ldftn instruction resolved to a method; a lambda is followed by its metadata token at the ldftn that creates it,
/// never by its text. IL is configuration-specific, so run it on both profiles.</para>
///
/// <para>The committed fixture <see cref="BaseBlock"/> is the block as the base (dev main 6c827575, build 4293) made it,
/// read by this same walk from that build's IL: the lane's evidence folder holds that run's output.</para>
/// </summary>
// Lane boot-splash-real-progress (S-INV-1, S-INV-2, S-INV-6): the desktop start block read from the IL through
// U3IlGraph. Asserts one Task.Run lambda holds the block and nothing else references it, that the block's steps
// equal a named base sequence in order, that the UI path resolves only named types, and an order in OnExit.
[PinsNoProductNumber("pins no number: asserts that exactly one Task.Run lambda holds the start block and only that ldftn references "
    + "it, that the block's steps equal a named base sequence in order (names, never a total), that the UI path "
    + "resolves only named types, and that OnExit cancels and waits before it stops the services. Nothing frozen, "
    + "nothing to invalidate.")]
public sealed class DesktopStartBlockCensusTests
{
    private readonly ITestOutputHelper _out;
    public DesktopStartBlockCensusTests(ITestOutputHelper output) => _out = output;

    private static U3IlGraph G => U3IlGraph.Product();
    private static readonly Type AppType = typeof(SQLTriage.App);

    /// <summary>The first step of the block: its first statement resolves this. Finds the block lambda.</summary>
    private const string BlockMarker = "resolve SQLTriage.Data.LogCleanupService";

    /// <summary>
    /// THE BASE BLOCK, in IL order, lambdas inlined where they are created: "resolve T" is a
    /// <c>GetService&lt;T&gt;</c>/<c>GetRequiredService&lt;T&gt;</c>, anything else is a call to a method of a product type.
    /// Read at dev main 6c827575 from <c>App.xaml.cs</c> lines 284-461 (from "Starting background services" to the
    /// UptimeTrackerService resolve).
    /// </summary>
    internal static readonly string[] BaseBlock =
    {
        "resolve SQLTriage.Data.LogCleanupService",
        "SQLTriage.Data.LogCleanupService.Start",
        "resolve SQLTriage.Data.MemoryMonitorService",
        "resolve SQLTriage.Data.Caching.ICacheHotTier",
        "SQLTriage.Data.MemoryPressureEventArgs.get_IsUnderPressure",
        "SQLTriage.Data.Caching.ICacheHotTier.Compact",
        "SQLTriage.Data.MemoryMonitorService.add_MemoryPressureChanged",
        "resolve SQLTriage.Data.Caching.CacheEvictionService",
        "SQLTriage.Data.Caching.CacheEvictionService.Start",
        "resolve SQLTriage.Data.Caching.liveQueriesMaintenanceService",
        "SQLTriage.Data.Caching.liveQueriesMaintenanceService.Start",
        "resolve SQLTriage.Data.Services.MetricHistoryCollectorService",
        "SQLTriage.Data.Services.MetricHistoryCollectorService.Start",
        "resolve SQLTriage.Data.Services.AlertBaselineService",
        "SQLTriage.Data.Services.AlertBaselineService.StartAsync",
        "resolve SQLTriage.Data.Scheduling.IQueryOrchestrator",
        "SQLTriage.Data.Scheduling.IQueryOrchestrator.Start",
        "resolve SQLTriage.Data.Services.AlertEvaluationService",
        "SQLTriage.Data.Services.AlertEvaluationService.Start",
        "resolve SQLTriage.Data.Services.BlockingForensicsService",
        "SQLTriage.Data.Services.BlockingForensicsService.Start",
        "resolve SQLTriage.Data.Services.HealthMetricsCollectorService",
        "SQLTriage.Data.Services.HealthMetricsCollectorService.Start",
        "resolve SQLTriage.Data.Services.ResourceHistoryCollectorService",
        "SQLTriage.Data.Services.ResourceHistoryCollectorService.Start",
        "resolve SQLTriage.Data.Services.OwnImpactCollectorService",
        "SQLTriage.Data.Services.OwnImpactCollectorService.Start",
        "resolve SQLTriage.Data.Services.ScheduledTaskEngine",
        "SQLTriage.Data.Services.ScheduledTaskEngine.Start",
        "resolve SQLTriage.Data.Services.ConnectionHealthService",
        "SQLTriage.Data.Services.ConnectionHealthService.Start",
        "resolve SQLTriage.Data.Services.WaitStatsService",
        "SQLTriage.Data.Services.WaitStatsService.StartBackgroundLoop",
        "resolve SQLTriage.Data.Services.HistoricalPerformanceService",
        "SQLTriage.Data.Services.HistoricalPerformanceService.RunRollupAsync",
        "resolve SQLTriage.Data.Services.CodeHotspotsCacheService",
        "SQLTriage.Data.Services.CodeHotspotsCacheService.Start",
        "resolve SQLTriage.Data.Services.AcceptedFindingsService",
        "SQLTriage.Data.Services.AcceptedFindingsService.Start",
        "resolve SQLTriage.Data.Services.ScheduledTaskEngine",
        "resolve SQLTriage.Data.Services.ChangeItemService",
        "resolve SQLTriage.Data.CheckExecutionService",
        "SQLTriage.Data.Services.AssessmentRunCompletedEventArgs.get_ServerName",
        "SQLTriage.Data.CheckExecutionService.GetResults",
        "SQLTriage.Data.Services.AssessmentRunCompletedEventArgs.get_ServerName",
        "SQLTriage.Data.Services.ChangeItemService.EvaluateFollowUpsAsync",
        "SQLTriage.Data.Services.AssessmentRunCompletedEventArgs.get_ServerName",   // the catch's log line
        "SQLTriage.Data.Services.ScheduledTaskEngine.add_AssessmentRunCompleted",
        "resolve SQLTriage.Data.Services.Capacity.ConsolidationCollector",
        "SQLTriage.Data.Services.Capacity.ConsolidationCollector.EnsureStarted",
        "resolve SQLTriage.Data.Services.MissingIndexSnapshotCollector",
        "SQLTriage.Data.Services.MissingIndexSnapshotCollector.EnsureStarted",
        "resolve SQLTriage.Data.Services.PerformanceInspectorService",
        "resolve SQLTriage.Data.UserSettingsService",
        "SQLTriage.Data.UserSettingsService.GetEnablePerfInspector",
        "SQLTriage.Data.Services.PerformanceInspectorService.SetEnabled",
        "resolve SQLTriage.Data.AuditLogService",
        "SQLTriage.Data.AuditLogService.LogApplicationStart",
        "resolve SQLTriage.Data.Services.ConfigBaselineService",
        "SQLTriage.Data.Services.ConfigBaselineService.RunStartupCheck",
        "resolve SQLTriage.Data.Services.ShortcutIconService",
        "SQLTriage.Data.Services.ShortcutIconService.ApplyCurrent",
        "SQLTriage.Data.Services.ShortcutIconReport.Summary",
        "resolve SQLTriage.Data.Services.UptimeTrackerService",
        // ADDED 2026-12-01 on purpose (lane antigravity-waves-1-7-land, K5 / W2R2 tail 2), NOT in the 6c827575 base: the
        // block's exit-token catch, `catch (Exception cancelEx) when (CancellationClassifier.IsCancelled(cancelEx, startToken))`
        // with `CancellationClassifier.LogCoincident(null, cancelEx)` in its body. The filter and the handler sit after
        // the try body in IL, so they are the last two steps. Both are pure (no service started, no server reached).
        "SQLTriage.Data.CancellationClassifier.IsCancelled",
        "SQLTriage.Data.CancellationClassifier.LogCoincident",
    };

    /// <summary>
    /// active before any dashboard loads" (a dashboard injects it; its switch defaults off). These four steps leave the
    /// block in this order; every other step of <see cref="BaseBlock"/> stays in the block, in the base order.
    /// </summary>
    internal static readonly string[] MovedToUiPath =
    {
        "resolve SQLTriage.Data.Services.PerformanceInspectorService",
        "resolve SQLTriage.Data.UserSettingsService",
        "SQLTriage.Data.UserSettingsService.GetEnablePerfInspector",
        "SQLTriage.Data.Services.PerformanceInspectorService.SetEnabled",
    };

    /// <summary>
    /// What the UI path of OnStartupAsync may still resolve, with the reason. The UI path is the method's own body and
    /// the local functions it calls directly, NOT the lambdas it hands to Task.Run or to an event. A new resolve on the
    /// UI path runs before the window can draw: add it here only with a reason, or move it into the block.
    /// </summary>
    internal static readonly IReadOnlyDictionary<string, string> UiPathMayResolve = new Dictionary<string, string>(StringComparer.Ordinal)
    {
        ["SQLTriage.Data.UserSettingsService"] = "local settings: the saved update proxy and the perf-inspector switch (F7); the MainWindow constructor reads it too",
        ["SQLTriage.Data.AutoUpdateService"] = "the saved update proxy is applied before the background update check",
        ["SQLTriage.Data.Services.DevBridgeService"] = "DEBUG builds with --devbridge only; a local debug listener",
        ["SQLTriage.Data.Services.Licensing.LicenseService"] = "Initialize must run before any service or render reads the bundle (F7)",
        ["SQLTriage.Data.ConfigurationValidator"] = "validates local configuration once",
        ["SQLTriage.Data.Services.PerformanceInspectorService"] = "F7: active before any dashboard loads",
        ["SQLTriage.Data.SessionDataService"] = "after the block finishes (the code after the await): the gated session pre-warm",
        ["SQLTriage.Data.ServerConnectionManager"] = "after the block finishes: the pre-warm subscribes to connection changes",
        ["SQLTriage.Data.Services.AlertDefinitionService"] = "after the block finishes: TriggerPrefetch reads the community switch (AlertEngineGate.MayRun)",
    };

    internal sealed record Step(string Text, MethodBase Site, int Offset, MethodBase? Lambda);

    private static readonly Dictionary<MethodBase, Dictionary<int, OpCode>> OpCache = new();

    private static OpCode OpAt(MethodBase m, int offset)
    {
        lock (OpCache)
        {
            if (!OpCache.TryGetValue(m, out var map))
            {
                map = new Dictionary<int, OpCode>();
                var il = I1ConfigStoreAnalyzer.IlOf(m);
                if (il != null)
                    foreach (var ins in I1ConfigStoreAnalyzer.Decode(il)) map[ins.Offset] = ins.Op;
                OpCache[m] = map;
            }
            return map.TryGetValue(offset, out var op) ? op : OpCodes.Nop;
        }
    }

    private static bool Same(MethodBase a, MethodBase b) => a.Module == b.Module && a.MetadataToken == b.MetadataToken;

    /// <summary>A lambda or local function the compiler generated inside App (named &lt;Owner&gt;b__N or &lt;Owner&gt;g__Name|N).</summary>
    private static bool IsAppGenerated(MethodBase m)
        => m.DeclaringType != null && U3IlGraph.Root(m.DeclaringType) == AppType && m.Name.StartsWith("<", StringComparison.Ordinal);

    /// <summary>"resolve T" for GetService/GetRequiredService&lt;T&gt;; "Type.Method" for a method of a product type
    /// outside App; null for anything else (Serilog, Stopwatch, the token checks, App's own members and closures).</summary>
    private static string? Element(MethodBase callee)
    {
        if (callee is MethodInfo mi && mi.IsGenericMethod && mi.Name is "GetService" or "GetRequiredService")
            return "resolve " + string.Join(",", mi.GetGenericArguments().Select(a => a.FullName));
        var t = callee.DeclaringType;
        if (t == null || !G.IsProduct(callee)) return null;
        var root = U3IlGraph.Root(t);
        if (root == AppType || root.IsDefined(typeof(CompilerGeneratedAttribute), false)) return null;
        return root.FullName + "." + callee.Name;
    }

    /// <summary>The steps of <paramref name="m"/> in IL order. A local function called directly is inlined at the call.
    /// A lambda (ldftn) is recorded as a "LAMBDA" step and, when <paramref name="followLambdas"/>, inlined there.</summary>
    private static void Walk(MethodBase m, bool followLambdas, HashSet<MethodBase> seen, List<Step> into)
    {
        if (!seen.Add(m)) return;
        foreach (var c in G.BodyCalls(m))
        {
            var callee = c.Callee;
            if (IsAppGenerated(callee))
            {
                var op = OpAt(c.Caller, c.Offset);
                if (op == OpCodes.Ldftn || op == OpCodes.Ldvirtftn)
                {
                    into.Add(new Step("LAMBDA " + callee.Name, c.Caller, c.Offset, callee));
                    if (followLambdas) Walk(callee, true, seen, into);
                }
                else Walk(callee, followLambdas, seen, into);
                continue;
            }
            var e = Element(callee);
            if (e != null) into.Add(new Step(e, c.Caller, c.Offset, null));
        }
    }

    private static List<Step> Steps(MethodBase m, bool followLambdas)
    {
        var list = new List<Step>();
        Walk(m, followLambdas, new HashSet<MethodBase>(), list);
        return list;
    }

    private static List<string> Texts(IEnumerable<Step> steps)
        => steps.Where(s => !s.Text.StartsWith("LAMBDA ", StringComparison.Ordinal)).Select(s => s.Text).ToList();

    private static MethodBase OnStartupAsync()
        => I1ConfigStoreAnalyzer.DeclaredMethods(AppType).Single(m => m.Name == "OnStartupAsync");

    /// <summary>True when the ldftn at <paramref name="s"/> makes a delegate that goes straight to Task.Run: in the
    /// site's call instructions the ldftn is followed by the delegate's constructor and then by Task.Run.</summary>
    private static bool GoesToTaskRun(Step s)
    {
        var calls = G.CallsOf(s.Site);
        var i = calls.ToList().FindIndex(c => c.Offset == s.Offset);
        if (i < 0 || i + 2 >= calls.Count) return false;
        var ctor = calls[i + 1].Callee;
        var run = calls[i + 2].Callee;
        return ctor is ConstructorInfo && ctor.DeclaringType != null && typeof(Delegate).IsAssignableFrom(ctor.DeclaringType)
            && run.DeclaringType == typeof(Task) && run.Name == "Run";
    }

    /// <summary>The UI path of OnStartupAsync, and the one lambda on it that goes to Task.Run and holds the block.</summary>
    private (List<Step> Ui, Step? Block, List<string> Why) FindBlock()
    {
        var ui = Steps(OnStartupAsync(), followLambdas: false);
        var why = new List<string>();
        var candidates = ui.Where(s => s.Lambda != null && GoesToTaskRun(s)
                                       && Texts(Steps(s.Lambda!, followLambdas: true)).Contains(BlockMarker)).ToList();
        if (candidates.Count != 1)
            why.Add($"{candidates.Count} Task.Run lambdas on OnStartupAsync's UI path hold '{BlockMarker}'; exactly one must.");
        return (ui, candidates.Count == 1 ? candidates[0] : null, why);
    }

    private void Print(string title, IEnumerable<Step> steps)
    {
        _out.WriteLine("== " + title);
        foreach (var s in steps) _out.WriteLine($"  {s.Text}   [{s.Site.DeclaringType?.Name}.{s.Site.Name} +0x{s.Offset:X4}]");
    }

    /// <summary>Printed when the block lambda is missing (the base shape): is <see cref="BaseBlock"/> a contiguous run of
    /// the whole method's steps, lambdas inlined? At dev main 6c827575 this is the fixture's derivation.</summary>
    private string BaseShapeReport()
    {
        var all = Texts(Steps(OnStartupAsync(), followLambdas: true));
        for (var i = 0; i + BaseBlock.Length <= all.Count; i++)
            if (all.Skip(i).Take(BaseBlock.Length).SequenceEqual(BaseBlock, StringComparer.Ordinal))
                return $"BASE-SHAPE: BaseBlock ({BaseBlock.Length} steps) IS a contiguous run of OnStartupAsync's steps at index {i} of {all.Count}.";
        return $"BASE-SHAPE: BaseBlock ({BaseBlock.Length} steps) is NOT a contiguous run of OnStartupAsync's {all.Count} steps.";
    }

    /// <summary>
    /// S-INV-1: no statement of the start block runs on the UI thread. The block is one lambda that OnStartupAsync hands
    /// to Task.Run, it is referenced from nowhere else, and the UI path neither resolves nor calls anything the block owns.
    /// </summary>
    [Fact]
    public void TheStartBlockRunsOnlyInsideOneTaskRunLambda()
    {
        var (ui, block, why) = FindBlock();
        Print("UI PATH of App.OnStartupAsync (lambdas not followed)", ui);
        _out.WriteLine(BaseShapeReport());
        Print("WHOLE App.OnStartupAsync (lambdas inlined where created)", Steps(OnStartupAsync(), followLambdas: true));
        Assert.True(block != null, "S-INV-1: " + string.Join(" ", why) + " " + BaseShapeReport());

        var problems = new List<string>();

        // Referenced once, by the ldftn that feeds Task.Run, and never called directly.
        var refs = G.CallersOf(m => Same(m, block!.Lambda!)).ToList();
        if (refs.Count != 1 || refs[0].Call.Offset != block!.Offset || !Same(refs[0].Call.Caller, block.Site))
            problems.Add($"the block lambda {block!.Lambda!.Name} is referenced {refs.Count} time(s): " +
                         string.Join("; ", refs.Select(r => $"{U3IlGraph.Name(r.Call.Caller)} +0x{r.Call.Offset:X4}")) +
                         ". It must be reached only through the one Task.Run in OnStartupAsync.");

        // What the block owns never appears on the UI path.
        var blockTypes = new HashSet<string>(TipBlock().Select(TypeOf), StringComparer.Ordinal);
        foreach (var s in ui.Where(s => !s.Text.StartsWith("LAMBDA ", StringComparison.Ordinal)))
        {
            if (blockTypes.Contains(TypeOf(s.Text)))
                problems.Add($"the UI path {s.Text} (+0x{s.Offset:X4}): that type belongs to the start block; move the statement into the block lambda.");
            if (s.Text.StartsWith("resolve ", StringComparison.Ordinal) && !UiPathMayResolve.ContainsKey(TypeOf(s.Text)))
                problems.Add($"the UI path {s.Text} (+0x{s.Offset:X4}) is not in UiPathMayResolve: it runs before the window can draw. Move it into the block, or list it with a reason.");
        }

        Assert.True(problems.Count == 0, "S-INV-1: " + string.Join(Environment.NewLine, problems));
    }

    /// <summary>
    /// S-INV-2: the block makes the same calls, in the same order, as at the base; the only statements that left it are
    /// the four F7 steps, which now run on the UI path before the block's Task.Run, in their base order.
    /// </summary>
    [Fact]
    public void TheStartBlockMakesTheBaseCallsInTheBaseOrder()
    {
        var (ui, block, why) = FindBlock();
        Assert.True(block != null, "S-INV-2: " + string.Join(" ", why) + " " + BaseShapeReport());

        var inside = Steps(block!.Lambda!, followLambdas: true);
        Print("BLOCK LAMBDA " + block.Lambda!.Name + " (lambdas inlined)", inside);
        var got = Texts(inside);
        var want = TipBlock();

        // Harness control: a walk that does not follow the nested Task.Run lambdas would see a shorter list and could
        // still line up with a fixture written to match it. AlertBaselineService is resolved only inside one.
        Assert.Contains("resolve SQLTriage.Data.Services.AlertBaselineService", got);

        var first = Enumerable.Range(0, Math.Max(got.Count, want.Count))
            .FirstOrDefault(i => i >= got.Count || i >= want.Count || got[i] != want[i], -1);
        if (first >= 0)
            Assert.Fail($"S-INV-2: the block's steps differ from the base at step {first}: expected " +
                        $"'{(first < want.Count ? want[first] : "<end>")}', got '{(first < got.Count ? got[first] : "<end>")}'. " +
                        $"Expected {want.Count} steps, got {got.Count}.");

        // F7: the moved steps are on the UI path, in base order, before the Task.Run that starts the block.
        var beforeRun = Texts(ui.TakeWhile(s => s != block));
        var at = -1;
        for (var i = 0; i + MovedToUiPath.Length <= beforeRun.Count; i++)
            if (beforeRun.Skip(i).Take(MovedToUiPath.Length).SequenceEqual(MovedToUiPath, StringComparer.Ordinal)) { at = i; break; }
        Assert.True(at >= 0, "S-INV-2 / F7: the perf-inspector toggle is not on the UI path before the block's Task.Run, in its base order.");
    }

    /// <summary>
    /// S-INV-6: OnExit cancels the start block and waits for it (bounded) before it stops the background services, so a
    /// window closed while services are still starting does not leave a service started after its Stop.
    /// </summary>
    [Fact]
    public void OnExitSettlesTheStartBlockBeforeStoppingServices()
    {
        var onExit = I1ConfigStoreAnalyzer.DeclaredMethods(AppType).Single(m => m.Name == "OnExit");
        var calls = G.BodyCalls(onExit).ToList();
        int IndexOf(Func<MethodBase, bool> f) => calls.FindIndex(c => f(c.Callee));
        var cancel = IndexOf(m => m.DeclaringType == typeof(CancellationTokenSource) && m.Name == "Cancel");
        var wait = IndexOf(m => m.DeclaringType == typeof(Task) && m.Name == "Wait"
                                && m.GetParameters().Select(p => p.ParameterType).SequenceEqual(new[] { typeof(TimeSpan) }));
        var stop = IndexOf(m => m.DeclaringType == AppType && m.Name == "StopBackgroundServices");
        _out.WriteLine($"OnExit call indexes: Cancel={cancel} Wait(TimeSpan)={wait} StopBackgroundServices={stop}");
        Assert.True(stop >= 0, "OnExit no longer calls StopBackgroundServices: re-anchor this guard.");
        Assert.True(cancel >= 0 && wait > cancel && stop > wait,
            "S-INV-6: OnExit must cancel the start block, then wait for it with a timeout, then stop the background services.");
    }

    /// <summary>The raw call instructions of OnStartupAsync's UI path, in IL order: its own body and state machine, plus
    /// the local functions it calls directly (not the lambdas it hands to Task.Run or to an event).</summary>
    private static List<U3IlGraph.Call> UiCalls()
    {
        var list = new List<U3IlGraph.Call>();
        var seen = new HashSet<MethodBase>();
        void Add(MethodBase m)
        {
            if (!seen.Add(m)) return;
            foreach (var c in G.BodyCalls(m))
            {
                list.Add(c);
                var op = OpAt(c.Caller, c.Offset);
                if (IsAppGenerated(c.Callee) && op != OpCodes.Ldftn && op != OpCodes.Ldvirtftn) Add(c.Callee);
            }
        }
        Add(OnStartupAsync());
        return list;
    }

    private static bool IsTaskType(Type? t)
        => t != null && (t == typeof(Task) || (t.IsGenericType && t.GetGenericTypeDefinition() == typeof(Task<>)));

    private static bool IsTaskAwaiterType(Type? t)
        => t != null && (t == typeof(TaskAwaiter) || (t.IsGenericType && t.GetGenericTypeDefinition() == typeof(TaskAwaiter<>)));

    /// <summary>
    /// S-INV-1, the other half (gate finding G-F1): THE UI THREAD NEVER BLOCKS ON THE START BLOCK. Moving the block into
    /// a Task.Run lambda helps only if the UI thread then yields; <c>startBlock.Wait()</c> in place of
    /// <c>await startBlock</c> would bring the whole stall back with every other assertion here still green. So, read
    /// from the IL of the UI path: (a) the first Task member called after the block's Task.Run is
    /// <c>Task.GetAwaiter</c>, followed at once by <c>TaskAwaiter.get_IsCompleted</c> (the compiler's await pattern);
    /// (b) every GetAwaiter on the UI path is followed at once by get_IsCompleted, so no
    /// <c>GetAwaiter().GetResult()</c> blocks; (c) the UI path calls no <c>Task.Wait*</c>, <c>WaitAll</c>,
    /// <c>WaitAny</c> or <c>Task&lt;T&gt;.Result</c>. STRUCTURE: decoded call instructions, in IL order.
    /// </summary>
    [Fact]
    public void TheUiThreadNeverBlocksOnTheStartBlock()
    {
        var (_, block, why) = FindBlock();
        Assert.True(block != null, "S-INV-1: " + string.Join(" ", why));
        var calls = UiCalls();
        var problems = new List<string>();

        // (a) the block's Task.Run result goes straight into the await pattern.
        var ldftn = calls.FindIndex(c => Same(c.Caller, block!.Site) && c.Offset == block.Offset);
        var run = ldftn < 0 ? -1 : calls.FindIndex(ldftn, c => c.Callee.DeclaringType == typeof(Task) && c.Callee.Name == "Run");
        var next = run < 0 ? -1 : calls.FindIndex(run + 1, c => IsTaskType(c.Callee.DeclaringType) || IsTaskAwaiterType(c.Callee.DeclaringType));
        if (run < 0) problems.Add("the block's Task.Run call was not found after its ldftn on the UI path.");
        else if (next < 0 || calls[next].Callee.Name != "GetAwaiter" || next + 1 >= calls.Count
                 || !IsTaskAwaiterType(calls[next + 1].Callee.DeclaringType) || calls[next + 1].Callee.Name != "get_IsCompleted")
            problems.Add("after the block's Task.Run the UI path calls " +
                         (next < 0 ? "no Task member" : U3IlGraph.Name(calls[next].Callee)) +
                         ", not GetAwaiter then get_IsCompleted: the block must be AWAITED, never waited on.");

        // (b) and (c): nothing on the UI path blocks on a task.
        for (var i = 0; i < calls.Count; i++)
        {
            var m = calls[i].Callee;
            var t = m.DeclaringType;
            if (IsTaskType(t) && (m.Name.StartsWith("Wait", StringComparison.Ordinal) || m.Name == "get_Result"))
                problems.Add($"the UI path calls {t!.Name}.{m.Name} at {calls[i].Caller.Name} +0x{calls[i].Offset:X4}: it blocks the UI thread.");
            if (IsTaskType(t) && m.Name == "GetAwaiter"
                && (i + 1 >= calls.Count || !IsTaskAwaiterType(calls[i + 1].Callee.DeclaringType) || calls[i + 1].Callee.Name != "get_IsCompleted"))
                problems.Add($"the UI path calls GetAwaiter at {calls[i].Caller.Name} +0x{calls[i].Offset:X4} outside an await (no get_IsCompleted next): GetAwaiter().GetResult() blocks the UI thread.");
        }

        Assert.True(problems.Count == 0, "S-INV-1 (the UI thread never blocks on the start block): " + string.Join(Environment.NewLine, problems));
    }

    /// <summary>
    /// S-INV-2 failure behaviour (gate finding G-F2): a throw in the start block is logged and RETHROWN, so the rest of
    /// the block and the session pre-warm after the await are still skipped, as before this lane. Read from the block
    /// lambda's own exception clauses: every handler of its OUTERMOST try (the general catch and the exit-cancellation
    /// filter) ends in the IL <c>rethrow</c> opcode. An inner try inside the block (the change-item wiring, which logs
    /// and carries on by design) is not the outermost and is not checked. STRUCTURE: the method body's clauses and
    /// decoded instructions.
    /// </summary>
    [Fact]
    public void TheStartBlockRethrowsWhatItCatches()
    {
        var (_, block, why) = FindBlock();
        Assert.True(block != null, "S-INV-2: " + string.Join(" ", why));
        var lambda = block!.Lambda!;
        var body = lambda.GetMethodBody();
        Assert.NotNull(body);
        var il = I1ConfigStoreAnalyzer.IlOf(lambda)!;
        var instrs = I1ConfigStoreAnalyzer.Decode(il);
        var clauses = body!.ExceptionHandlingClauses
            .Where(c => c.Flags is ExceptionHandlingClauseOptions.Clause or ExceptionHandlingClauseOptions.Filter).ToList();
        Assert.True(clauses.Count > 0, "The block lambda has no catch: re-anchor this guard.");
        var outer = clauses.Max(c => c.TryLength);
        var handlers = clauses.Where(c => c.TryLength == outer).ToList();
        Assert.Contains(handlers, c => c.Flags == ExceptionHandlingClauseOptions.Clause && c.CatchType == typeof(Exception));

        var problems = new List<string>();
        foreach (var h in handlers)
        {
            var end = h.HandlerOffset + h.HandlerLength;
            var last = instrs.LastOrDefault(x => x.Offset >= h.HandlerOffset && x.Offset < end);
            var what = h.Flags == ExceptionHandlingClauseOptions.Filter ? "the filtered catch" : $"catch ({h.CatchType?.Name})";
            _out.WriteLine($"{what}: handler 0x{h.HandlerOffset:X4}..0x{end:X4} ends in {last?.Op.Name ?? "<nothing>"}");
            if (last == null || last.Op != OpCodes.Rethrow)
                problems.Add($"{what} of the block lambda ends in {last?.Op.Name ?? "<nothing>"}, not rethrow: a failure would no longer stop the code after the await.");
        }
        Assert.True(problems.Count == 0, "S-INV-2: " + string.Join(Environment.NewLine, problems));
    }

    /// <summary><see cref="BaseBlock"/> without the <see cref="MovedToUiPath"/> run, which must be contiguous in it.</summary>
    internal static List<string> TipBlock()
    {
        for (var i = 0; i + MovedToUiPath.Length <= BaseBlock.Length; i++)
            if (BaseBlock.Skip(i).Take(MovedToUiPath.Length).SequenceEqual(MovedToUiPath, StringComparer.Ordinal))
                return BaseBlock.Take(i).Concat(BaseBlock.Skip(i + MovedToUiPath.Length)).ToList();
        throw new InvalidOperationException("MovedToUiPath is not a contiguous run of BaseBlock: fix the fixture.");
    }

    /// <summary>The type a step names: T of "resolve T", the declaring type of "Type.Method".</summary>
    private static string TypeOf(string step)
        => step.StartsWith("resolve ", StringComparison.Ordinal) ? step.Substring(8) : step.Substring(0, step.LastIndexOf('.'));
}
