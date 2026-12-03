/* In the name of God, the Merciful, the Compassionate */

using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging.Abstractions;
using SQLTriage.Components.Shared;
using SQLTriage.Data.Models;
using SQLTriage.Data.Services;
using Xunit;

namespace SQLTriage.Tests;

/// <summary>
/// Lane live-sessions-timeline-lanes (step 2b), section 4.2 of meta
/// evidence/live-sessions-timeline-2026-11-19/BRIEF-step2b-live-timeline-lanes.md with critic rulings F7, F12, S14, S15, X8:
/// the cursor's rows K1 to K5 on <see cref="LiveCursor"/>, and U1 (the cursor never queries the monitored server) as an IL
/// reach over the product assembly from the cursor, the geometry and the page's cursor handlers.
/// </summary>
[PinsNoProductNumber("cursor rows over synthetic rings and an IL reach; it pins no product count")]
public sealed class LiveCursorTests
{
    private static readonly DateTime T0 = new(2026, 11, 21, 6, 0, 0, DateTimeKind.Utc);

    /// <summary><paramref name="n"/> Data samples 2 s apart, the newest at T0 + 2 (n - 1) s.</summary>
    private static LiveSample[] Ring(int n, int first = 0) => Enumerable.Range(first, n).Select(i => new LiveSample
    {
        Kind = LiveSampleKind.Data, Server = "MSI\\NEW2022", TickSeconds = 2, ServerUtc = T0.AddSeconds(2 * i),
        ServerLocal = T0.AddSeconds(2 * i).AddHours(13),
    }).ToArray();

    [Fact]
    public void K1_a_click_pins_the_nearest_sample_and_ignores_what_is_not_a_fraction()
    {
        var ring = Ring(450);   // 898 s: the window's left edge is 2 s before the oldest
        var c = new LiveCursor();
        Assert.False(c.Pin(ring, 0.5));                        // nothing rendered yet
        c.Rendered(ring);
        Assert.True(c.Pin(ring, 0));
        Assert.Equal(ring[0].ServerUtc, c.PinnedUtc);          // the oldest
        Assert.True(c.Pin(ring, 1));
        Assert.Equal(ring[^1].ServerUtc, c.PinnedUtc);         // the newest
        Assert.True(c.Pin(ring, 0.5));
        var middle = ring[^1].ServerUtc!.Value - TimeSpan.FromSeconds(450);
        Assert.Equal(middle, c.PinnedUtc);                     // nearest to the middle time
        foreach (var bad in new[] { double.NaN, double.PositiveInfinity, double.NegativeInfinity, -0.1, 1.1 })
        {
            Assert.False(c.Pin(ring, bad));
            Assert.Equal(middle, c.PinnedUtc);
        }
        Assert.False(new LiveCursor().Pin(Array.Empty<LiveSample>(), 0.5));
    }

    [Fact]
    public void K1_F12_a_click_maps_against_the_window_of_the_last_render()
    {
        var ring = Ring(100);
        var c = new LiveCursor();
        c.Rendered(ring);
        var later = Ring(101);   // a sample arrived after the render: the click still means the rendered window
        Assert.True(c.Pin(later, 1));
        Assert.Equal(ring[^1].ServerUtc, c.PinnedUtc);
    }

    [Fact]
    public void K2_the_arrow_keys_step_and_stop_at_the_ends()
    {
        var ring = Ring(10);
        var c = new LiveCursor();
        c.Step(ring, -1);
        Assert.Equal(ring[8].ServerUtc, c.PinnedUtc);           // from Live, left pins the one before the newest
        for (int i = 0; i < 20; i++) c.Step(ring, -1);
        Assert.Equal(ring[0].ServerUtc, c.PinnedUtc);           // stays at the oldest
        for (int i = 0; i < 20; i++) c.Step(ring, 1);
        Assert.Equal(ring[9].ServerUtc, c.PinnedUtc);           // stays at the newest, still pinned
        c.Reset();
        Assert.Null(c.PinnedUtc);                               // End or Live
        Assert.Equal((null, false), c.Resolve(ring));
    }

    [Fact]
    public void K3_K4_a_pinned_sample_that_leaves_the_ring_moves_to_the_oldest_and_a_new_sample_does_not_move_it()
    {
        var ring = Ring(10);
        var c = new LiveCursor();
        c.Rendered(ring);
        c.Step(ring, -1);
        var pinned = c.PinnedUtc;
        var grown = Ring(11);                                   // K4: a new sample arrives
        Assert.Equal(pinned, c.Resolve(grown).Sample!.ServerUtc);
        Assert.False(c.Resolve(grown).MovedToOldest);
        var c2 = new LiveCursor();
        c2.Rendered(ring);
        c2.Pin(ring, 0);                                        // the oldest
        var shifted = Ring(10, first: 5);                       // K3: the oldest five left the ring
        var (s, moved) = c2.Resolve(shifted);
        Assert.Same(shifted[0], s);
        Assert.True(moved);
        Assert.True(c2.Resolve(shifted).MovedToOldest);         // the label stays until the next pin, step or reset
        c2.Step(shifted, 1);
        Assert.False(c2.Resolve(shifted).MovedToOldest);
    }

    [Fact]
    public void K5_a_reset_returns_to_live()
    {
        var ring = Ring(5);
        var c = new LiveCursor();
        c.Rendered(ring);
        c.Pin(ring, 0.5);
        c.Reset();
        Assert.Null(c.PinnedUtc);
    }

    [Fact]
    public void Lanes_draw_the_cursor_at_the_pinned_sample_in_both_lanes()
    {
        var ring = Ring(450);
        var shape = LiveLaneGeometry.Build(ring, ring[225].ServerUtc);
        Assert.NotNull(shape.Work.Cursor);
        Assert.Equal(shape.Work.Cursor!.X1, shape.Cpu.Cursor!.X1);
        Assert.Null(LiveLaneGeometry.Build(ring).Work.Cursor);                                 // Live: no cursor
        Assert.Null(LiveLaneGeometry.Build(ring, ring[0].ServerUtc!.Value.AddHours(-1)).Work.Cursor);   // outside the window
    }


    /// <summary>X8: the page's cursor handlers, by name; a name with no method on the page fails the test (stale).</summary>
    private const string PageType = "SQLTriage.Pages.SessionsTimeline";
    private static readonly string[] CursorHandlers = { "OnLanesClick", "OnLanesKey", "GoLive", "OnMarkClick", "SelectSession", "CloseCard" };   // step 3 (F2): selecting and closing read nothing; the bubble, chip and row clicks all call SelectSession
    /// <summary>Step 4a (V1): what a cursor move re-runs for the tile strip: the time on show and the alert rules (the tiles add no handler).</summary>
    private static readonly string[] TileMembers = { "get_TileShownUtc", "get_TileRules", "get_ChipRules" };   // step 4b: the chips' rules

    [Fact]
    public void U1_X8_the_cursor_and_the_pages_handlers_reach_no_server_batch()
    {
        var asm = typeof(LiveCursor).Assembly;
        var a = NoPantsGateIlCensusTests.Build(asm, t => t == typeof(LiveCursor) || t == typeof(LiveLaneGeometry) || t == typeof(LiveBubbleLayout)
                                                         || t == typeof(LiveSessionHistory) || t == typeof(LiveCardText)
                                                         || t == typeof(LiveTileLayout) || t == typeof(LiveTimeAxis)   // S8; step 4a V1: the tiles too
                                                         || t == typeof(LiveChipLayout) || t == typeof(LiveChipMath) || t == typeof(LiveChipRules));   // step 4b C2 (C2-L1)
        var page = asm.GetType(PageType, throwOnError: true)!;
        var roots = new List<MethodBase>(a.Roots);
        foreach (var name in CursorHandlers.Concat(TileMembers))
        {
            var m = page.GetMethods(BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly)
                .Where(x => x.Name == name).ToList();
            Assert.True(m.Count > 0, $"stale CursorHandlers entry: {PageType} has no method {name}");
            roots.AddRange(m);
        }
        var reach = Reach(a, roots);
        Assert.Contains(reach, m => m.DeclaringType == typeof(LiveCursor) && m.Name == nameof(LiveCursor.Pin));   // positive control
        // The page's async handlers run in state machines: the reach follows MoveNext (NoPants' edges include it).
        var sites = SessionSafetyAnalyzer.Census(asm).Where(r => r.Sites > 0)
            .Select(r => (r.Owner, r.Method)).ToHashSet();
        var offenders = reach.Where(m => m.DeclaringType != null && sites.Contains((Root(m.DeclaringType).FullName ?? "", OriginName(m))))
            .Select(m => m.DeclaringType!.FullName + "." + m.Name).ToList();
        Assert.Empty(offenders);
        Assert.DoesNotContain(reach, m => m.DeclaringType == typeof(BlockingHistoryService));
        Assert.DoesNotContain(reach, m => m.DeclaringType == typeof(LiveSessionSampler) && m.Name == nameof(LiveSessionSampler.Subscribe));
    }

    // ── Step 3 (lane live-sessions-timeline-bubbles): the card's reads and its reset ──

    private const BindingFlags Any = BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly;

    private static Type Page => typeof(LiveCursor).Assembly.GetType(PageType, throwOnError: true)!;

    private static List<MethodBase> PageMethods()
    {
        var list = new List<MethodBase>();
        void Add(Type t)
        {
            list.AddRange(t.GetMethods(Any));
            list.AddRange(t.GetConstructors(Any));
            foreach (var n in t.GetNestedTypes(Any)) Add(n);
        }
        Add(Page);
        return list;
    }

    /// <summary>The source member a compiler-generated method belongs to, for nested names too ("&lt;&lt;StartTrendRead&gt;b__0&gt;d").</summary>
    private static string Origin(MethodBase m)
    {
        static string Strip(string n) { n = n.TrimStart('<'); var i = n.IndexOf('>'); return i > 0 ? n[..i] : n; }
        for (var t = m.DeclaringType; t != null && t != Page; t = t.DeclaringType)
            if (t.Name.StartsWith('<')) return Strip(t.Name);
        return m.Name.StartsWith('<') ? Strip(m.Name) : m.Name;
    }

    /// <summary>BFS over the analysis' edges, never entering a node <paramref name="cut"/> names.</summary>
    private static HashSet<MethodBase> ReachWithout(NoPantsGateIlCensusTests.Analysis a, IEnumerable<MethodBase> from, Func<MethodBase, bool> cut)
    {
        var seen = new HashSet<MethodBase>(NoPantsGateIlCensusTests.MethodComparer.I);
        var q = new Queue<MethodBase>();
        foreach (var f in from) if (!cut(f) && seen.Add(f)) q.Enqueue(f);
        while (q.Count > 0)
            if (a.Edges.TryGetValue(q.Dequeue(), out var outs))
                foreach (var o in outs) if (!cut(o) && seen.Add(o)) q.Enqueue(o);
        return seen;
    }

    private static readonly string[] ReadNodes = { "StartTrendRead", "OnFullQueryAsync", "OnPlanAsync", "OnLookUpStatement",
                                                   "OnTopQueriesAsync", "OnTopQueriesConfirmAsync", "RunTopQueriesAsync", "OnTopQueryPlanAsync" };   // the busiest statements (T5's CENSUS, Z-TQ1)

    /// <summary>
    /// Critic rulings F2, S8, C3-M5 (B1, B3); the busiest statements (TQ1; T5's CENSUS; Z-TQ1: the press, the confirm, the
    /// window's run and the row's plan join the read paths, ReadQueryStatsAsync the reads): STRUCTURE (IL reach). With the read paths removed from the page's edge map
    /// (and their compiler-generated members, by origin name), the reach from EVERY other method of the page and of its
    /// nested types holds neither the Query Store reader's ReadAsync nor the sampler's ReadCardAsync. Positive controls:
    /// StartTrendRead reaches ReadAsync, OnPlanAsync and OnFullQueryAsync reach ReadCardAsync.
    /// </summary>
    [Fact]
    public void S8_the_card_reads_start_only_from_their_four_methods()
    {
        var asm = typeof(LiveCursor).Assembly;
        var a = NoPantsGateIlCensusTests.Build(asm, t => false);
        bool IsRead(MethodBase m) =>
            (m.DeclaringType == typeof(SQLTriage.Data.Services.QueryContext.QueryStoreRuntimeStatsReader) && m.Name == "ReadAsync")
            || (m.DeclaringType == typeof(LiveSessionSampler) && m.Name == nameof(LiveSessionSampler.ReadCardAsync))
            || (m.DeclaringType == typeof(LiveSessionSampler) && m.Name == nameof(LiveSessionSampler.ReadQueryStatsAsync));
        var methods = PageMethods();
        bool Removed(MethodBase m) => m.DeclaringType != null && (m.DeclaringType == Page || IsNested(m.DeclaringType)) && ReadNodes.Contains(Origin(m));
        var reach = ReachWithout(a, methods.Where(m => !Removed(m)), Removed);
        Assert.DoesNotContain(reach, IsRead);
        foreach (var (root, target) in new[] { ("StartTrendRead", "ReadAsync"), ("OnPlanAsync", "ReadCardAsync"), ("OnFullQueryAsync", "ReadCardAsync"),
                                               ("OnTopQueriesAsync", "ReadQueryStatsAsync"), ("OnTopQueriesConfirmAsync", "ReadQueryStatsAsync"),
                                               ("RunTopQueriesAsync", "ReadQueryStatsAsync"), ("OnTopQueryPlanAsync", "ReadCardAsync") })
        {
            var from = methods.Where(m => Origin(m) == root).ToList();
            Assert.True(from.Count > 0, "stale read node " + root);
            Assert.Contains(ReachWithout(a, from, _ => false), m => IsRead(m) && m.Name == target);   // positive controls
        }

        static bool IsNested(Type t) { for (var x = t; x != null; x = x.DeclaringType) if (x == Page) return true; return false; }
    }

    /// <summary>
    /// Invariant B1, the gate round 1 census row (ruling R3): STRUCTURE (IL over every method of the page and its nested
    /// types, compiler-generated included). S8 removes the read paths from the edge map, so a call INTO one of them from a
    /// row, chip or bubble lambda is unseen there; this test reads every call and every method pointer that names one.
    /// StartTrendRead is called only by OnAfterRenderAsync and never taken as a pointer; each of OnFullQueryAsync,
    /// OnPlanAsync, OnViewPlanAsync and OnLookUpStatement has EXACTLY ONE site, a pointer in BuildRenderTree (the card's
    /// EventCallback), and no call site (gate round 2 ruling N1: a row's method-group @onclick is a second pointer in
    /// BuildRenderTree). Mutations: a row @onclick lambda that calls StartTrendRead (gate mutant gm12, RED); one that calls
    /// OnPlanAsync (RED); a row @onclick="OnPlanAsync" and a row @onclick="OnLookUpStatement" (method groups, RED).
    /// </summary>
    [Fact]
    public void B1_the_read_starters_are_called_only_from_their_one_caller()
    {
        var starters = new[] { "StartTrendRead", "OnFullQueryAsync", "OnPlanAsync", "OnViewPlanAsync", "OnLookUpStatement",
                               "OnTopQueriesAsync", "OnTopQueriesConfirmAsync", "OnTopQueriesCancel", "OnTopQueryPlanAsync", "RunTopQueriesAsync" };
        var sites = new List<(string Callee, string Kind, string Origin)>();
        foreach (var m in PageMethods())
            foreach (var ins in Il(m))
            {
                if (ins.Op.OperandType != OperandType.InlineMethod) continue;
                var callee = I1ConfigStoreAnalyzer.Resolve(m.Module, ins.Token, m);
                if (callee?.DeclaringType != Page || !starters.Contains(callee.Name)) continue;
                var kind = ins.Op == OpCodes.Call || ins.Op == OpCodes.Callvirt ? "call"
                    : ins.Op == OpCodes.Ldftn || ins.Op == OpCodes.Ldvirtftn ? "pointer" : ins.Op.Name!;
                sites.Add((callee.Name, kind, Origin(m)));
            }
        var trend = sites.Where(s => s.Callee == "StartTrendRead").ToList();
        Assert.NotEmpty(trend);   // positive control: OnAfterRenderAsync's call is seen
        Assert.All(trend, s => Assert.True(s.Kind == "call" && s.Origin == "OnAfterRenderAsync", $"StartTrendRead: {s.Kind} from {s.Origin}"));
        foreach (var name in starters.Skip(1).Where(n => n != "RunTopQueriesAsync"))
        {
            var own = sites.Where(s => s.Callee == name).ToList();
            Assert.True(own.Count == 1, $"{name}: {own.Count} sites, exactly one (the card's EventCallback) expected: "
                + string.Join(", ", own.Select(s => s.Kind + " from " + s.Origin)));
            Assert.True(own[0].Kind == "pointer" && own[0].Origin == "BuildRenderTree", $"{name}: {own[0].Kind} from {own[0].Origin}");
        }
        // Z-TQ1 point 4: the window's run (read A, the wait, read B) is called by the press and by the confirm, once each, and
        // is never a pointer (a row or a tick cannot start it). Mutation: OnSampleAsync calls RunTopQueriesAsync (RED).
        var run = sites.Where(s => s.Callee == "RunTopQueriesAsync").Select(s => s.Kind + " from " + s.Origin).OrderBy(x => x, StringComparer.Ordinal).ToList();
        Assert.Equal(new[] { "call from OnTopQueriesAsync", "call from OnTopQueriesConfirmAsync" }, run);
    }

    /// <summary>
    /// one writer, and formats nothing of its own. Mutation: RateText given its own current-culture writer (RED). It lives
    /// here, not in LiveCardTests, because this class already reads the product's IL under its PinsNoProductNumber mark
    /// (ProductCountGuardCensusTests).
    /// </summary>
    [Fact]
    public void C3_M3_the_page_rate_cell_calls_the_one_writer()
    {
        var callees = SQLTriage.Tests.Editions.ProductIl.Callees(Page.GetMethod("RateText", Any)!);
        Assert.Contains(callees, c => c.DeclaringType == typeof(LiveCardText) && c.Name == nameof(LiveCardText.Rate));
        Assert.DoesNotContain(callees, c => c.Name == nameof(ToString));
    }

    /// <summary>
    /// Gate round 2 ruling N2 (rows Q7r-c extended and Q7r-d), the re-check's finding G2-1 (fix round 3): STRUCTURE (IL over
    /// every method of the page and its nested types). The card's ShowLookUp parameter is the page's one bool: wherever the
    /// page names the parameter (in BuildRenderTree, seen at least once), the IL from that name to the AddComponentParameter
    /// (or AddAttribute) that takes it calls the page's ShowLookUp and no other page method. No count is pinned
    /// (ProductCountGuardCensusTests: this class is marked PinsNoProductNumber). Mutation: ShowLookUp="@(EarlierHash(sel) != null)"
    /// (the old rule, RED). The card's side is LiveCardTests.N2_the_look_up_button_is_the_page_bool_on_every_trend_path_and_in_the_card.
    /// </summary>
    [Fact]
    public void N2_the_page_passes_the_card_its_one_ShowLookUp_bool()
    {
        var sites = new List<(string Origin, List<string> PageCalls)>();
        foreach (var m in PageMethods())
        {
            var il = Il(m);
            for (var i = 0; i < il.Count; i++)
            {
                if (il[i].Op != OpCodes.Ldstr || m.Module.ResolveString(il[i].Token) != "ShowLookUp") continue;
                var calls = new List<string>();
                for (var j = i + 1; j < il.Count; j++)
                {
                    if (il[j].Op.OperandType != OperandType.InlineMethod) continue;
                    var callee = I1ConfigStoreAnalyzer.Resolve(m.Module, il[j].Token, m);
                    if (callee?.Name is "AddComponentParameter" or "AddAttribute") break;
                    if (callee == null || callee.DeclaringType == Page) calls.Add(callee?.Name ?? "?");
                }
                sites.Add((Origin(m), calls));
            }
        }
        Assert.NotEmpty(sites);   // positive control: the card's parameter is seen
        Assert.All(sites, s => Assert.True(s.Origin == "BuildRenderTree" && s.PageCalls.SequenceEqual(new[] { "ShowLookUp" }),
            $"ShowLookUp parameter from {s.Origin} calls [{string.Join(", ", s.PageCalls)}], only the page's ShowLookUp expected"));
    }

    private static List<I1ConfigStoreAnalyzer.Instr> Il(MethodBase m) =>
        I1ConfigStoreAnalyzer.IlOf(m) is { } il ? I1ConfigStoreAnalyzer.Decode(il) : new List<I1ConfigStoreAnalyzer.Instr>();

    private static IEnumerable<MethodBase> Bodies(string name) =>
        PageMethods().Where(m => Origin(m) == name);

    private static FieldInfo? FieldOf(MethodBase m, I1ConfigStoreAnalyzer.Instr ins)
    {
        if (ins.Op.OperandType != OperandType.InlineField) return null;
        try { return m.Module.ResolveField(ins.Token, m.DeclaringType?.IsGenericType == true ? m.DeclaringType.GetGenericArguments() : null, null); }
        catch { return null; }
    }

    /// <summary>
    /// DisposeAsync and CloseCard call ResetCard(false) (ldc.i4.0 right before the call), SelectSession calls ResetCard(true);
    /// in ResetCard every card field is set to its reset value (stfld after ldnull or ldc.i4.0, or initobj on its address).
    /// Mutations: Follow skips the call (RED: no call); Follow passes true (RED); "_selected = _selected" in ResetCard (RED).
    /// </summary>
    [Fact]
    public void C3_H1_the_card_resets_in_one_place()
    {
        foreach (var (caller, arg) in new[] { ("Follow", OpCodes.Ldc_I4_0), ("DisposeAsync", OpCodes.Ldc_I4_0), ("CloseCard", OpCodes.Ldc_I4_0), ("SelectSession", OpCodes.Ldc_I4_1) })
        {
            bool found = false;
            foreach (var m in Bodies(caller))
            {
                var ins = Il(m);
                for (int i = 1; i < ins.Count; i++)
                    if ((ins[i].Op == OpCodes.Call || ins[i].Op == OpCodes.Callvirt)
                        && I1ConfigStoreAnalyzer.Resolve(m.Module, ins[i].Token, m)?.Name == "ResetCard")
                    {
                        Assert.True(ins[i - 1].Op == arg, $"{caller} calls ResetCard with {ins[i - 1].Op.Name}, not {arg.Name}");
                        found = true;
                    }
            }
            Assert.True(found, caller + " does not call ResetCard");
        }
        var reset = Page.GetMethod("ResetCard", Any)!;
        var il = Il(reset);
        var fields = new[] { "_selected", "_cardCts", "_textBusy", "_planBusy", "_trendBusy", "_cardText", "_cardPlans", "_planIdle",
                             "_trend", "_trendElapsedMs", "_trendKey", "_trendTried", "_trendWanted" };   // gate round 1: _trendTried (R2) replaced the unused _earlierHash (R9)
        foreach (var f in fields)
        {
            Assert.True(Page.GetField(f, Any) != null, "stale field " + f);
            bool ok = false;
            for (int i = 1; i < il.Count; i++)
            {
                var fi = FieldOf(reset, il[i]);
                if (fi?.Name != f) continue;
                if (il[i].Op == OpCodes.Stfld && (il[i - 1].Op == OpCodes.Ldnull || il[i - 1].Op == OpCodes.Ldc_I4_0)) ok = true;
                if (il[i].Op == OpCodes.Ldflda && i + 1 < il.Count && il[i + 1].Op == OpCodes.Initobj) ok = true;
            }
            Assert.True(ok, "ResetCard does not set " + f + " to its reset value");
        }
    }

    /// <summary>
    /// _trendWanted (ldfld _trendWanted, a branch, then the call), and the only methods that set _trendWanted to anything but
    /// false are SelectSession and OnLookUpStatement (a tick that changes the hash starts no read). Mutations: the guard
    /// removed (RED); OnSampleAsync sets _trendWanted = true (RED).
    /// </summary>
    [Fact]
    public void Q6r_F4_the_trend_is_read_once_per_opening_and_never_from_a_tick()
    {
        bool guarded = false;
        foreach (var m in Bodies("OnAfterRenderAsync"))
        {
            var ins = Il(m);
            for (int i = 0; i < ins.Count; i++)
                if ((ins[i].Op == OpCodes.Call || ins[i].Op == OpCodes.Callvirt) && I1ConfigStoreAnalyzer.Resolve(m.Module, ins[i].Token, m)?.Name == "StartTrendRead")
                {
                    var before = ins.Skip(Math.Max(0, i - 5)).Take(Math.Min(5, i)).ToList();
                    Assert.Contains(before, x => FieldOf(m, x)?.Name == "_trendWanted" && x.Op == OpCodes.Ldfld);
                    Assert.Contains(before, x => x.Op.FlowControl == FlowControl.Cond_Branch);
                    guarded = true;
                }
        }
        Assert.True(guarded, "OnAfterRenderAsync does not call StartTrendRead");
        var setters = new HashSet<string>();
        foreach (var m in PageMethods())
        {
            var ins = Il(m);
            for (int i = 1; i < ins.Count; i++)
                if (ins[i].Op == OpCodes.Stfld && FieldOf(m, ins[i])?.Name == "_trendWanted" && ins[i - 1].Op != OpCodes.Ldc_I4_0)
                    setters.Add(Origin(m));
        }
        Assert.Equal(new[] { "OnLookUpStatement", "SelectSession" }, setters.OrderBy(x => x, StringComparer.Ordinal));
    }

    /// <summary>
    /// B3 (a card read without the prefix, acceptance 7): STRUCTURE (IL). The card batch is prefixed in the method that runs
    /// census note), so it does not see one site lose its prefix; this test does. Positive control: ReadTextAsync.
    /// Mutation: the prefix dropped from ReadCardAsync (RED).
    /// </summary>
    [Fact]
    public void B3_the_card_batch_is_prefixed_where_it_runs()
    {
        foreach (var name in new[] { nameof(LiveSessionSampler.ReadCardAsync), nameof(LiveSessionSampler.ReadQueryStatsAsync), "ReadTextAsync" })
        {
            var bodies = typeof(LiveSessionSampler).GetMethods(Any).Where(m => m.Name == name)
                .SelectMany(SQLTriage.Tests.Editions.ProductIl.WithStateMachine).ToList();
            Assert.True(bodies.Count > 0, "stale method " + name);
            bool prefix = bodies.Any(m => SQLTriage.Tests.Editions.ProductIl.Fields(m)
                .Any(f => f.Op == OpCodes.Ldsfld && f.Field.Name == nameof(SQLTriage.Data.SqlSessionSafety.DefaultPrefix)
                          && f.Field.DeclaringType == typeof(SQLTriage.Data.SqlSessionSafety)));
            bool text = bodies.Any(m => SQLTriage.Tests.Editions.ProductIl.Callees(m).Any(c => c.Name == "set_CommandText"));
            Assert.True(prefix, name + " does not load SqlSessionSafety.DefaultPrefix");
            Assert.True(text, name + " sets no command text");
        }
    }

    /// <summary>
    /// OnPlanAsync, OnLookUpStatement, OnViewPlanAsync) and LiveSessionSampler.ReadCardAsync, not entering the shared plan
    /// QueryContext's), the only logging call is LogCardFailure's, and LogCardFailure passes no exception (type name only).
    /// Mutations: Logger.LogDebug(ex, ...) in OnPlanAsync (RED); the full text written to a log line (RED).
    /// </summary>
    [Fact]
    public void C3_M7_the_card_logs_only_a_type_name()
    {
        var asm = typeof(LiveCursor).Assembly;
        var a = NoPantsGateIlCensusTests.Build(asm, t => false);
        static bool IsLog(MethodBase m) => m.DeclaringType is { } t
            && (t.FullName == "Microsoft.Extensions.Logging.LoggerExtensions" || t.FullName == "Microsoft.Extensions.Logging.ILogger"
                || (t.IsGenericType && t.GetGenericTypeDefinition().FullName == "Microsoft.Extensions.Logging.ILogger`1"));
        bool Outside(MethodBase m) => m.DeclaringType is { } t
            && (Root(t) == typeof(QueryPlanModal) || (Root(t).Namespace ?? "").StartsWith("SQLTriage.Data.Services.QueryContext", StringComparison.Ordinal));
        var roots = PageMethods().Where(m => new[] { "StartTrendRead", "OnFullQueryAsync", "OnPlanAsync", "OnLookUpStatement", "OnViewPlanAsync",
                                                     "OnTopQueriesAsync", "OnTopQueriesConfirmAsync", "RunTopQueriesAsync", "OnTopQueryPlanAsync", "OnTopQueriesCancel" }.Contains(Origin(m)))
            .Concat(typeof(LiveSessionSampler).GetMethods(Any).Where(m => m.Name is nameof(LiveSessionSampler.ReadCardAsync) or nameof(LiveSessionSampler.ReadQueryStatsAsync))
                .SelectMany(SQLTriage.Tests.Editions.ProductIl.WithStateMachine))
            .ToList();
        bool IsLogCardFailure(MethodBase m) => m.DeclaringType == Page && m.Name == "LogCardFailure";
        var reach = ReachWithout(a, roots, m => Outside(m) || IsLogCardFailure(m));
        var logs = reach.Where(m => a.Edges.TryGetValue(m, out var outs) && outs.Any(IsLog)).Select(m => m.DeclaringType?.Name + "." + m.Name).ToList();
        Assert.Empty(logs);
        var lcf = Page.GetMethod("LogCardFailure", Any)!;
        var calls = SQLTriage.Tests.Editions.ProductIl.Callees(lcf).Where(IsLog).ToList();
        Assert.NotEmpty(calls);   // positive control: it logs
        Assert.DoesNotContain(calls, c => c.GetParameters().Any(p => typeof(Exception).IsAssignableFrom(p.ParameterType)));
        Assert.Contains(SQLTriage.Tests.Editions.ProductIl.Callees(lcf), c => c.Name == nameof(GetType));
    }

    /// <summary>
    /// TQ1 and critic ruling T14 (Z-TQ1 point 4 moved the wait from OnTopQueriesAsync into RunTopQueriesAsync, which the
    /// press and the confirm both call): STRUCTURE (IL over every method of the page and its nested types, compiler-generated
    /// included). No method creates a System.Threading.Timer, a PeriodicTimer or a System.Timers.Timer, and Task.Delay is
    /// called (or taken as a pointer) only from RunTopQueriesAsync; TQ-9: that run never asks whether the page is watched
    /// (IsWatching, _visible), so a hidden or idle page still reads B once. Mutation: a PeriodicTimer field in the page (RED).
    /// </summary>
    [Fact]
    public void TQ1_the_page_starts_no_timer()
    {
        var timers = new[] { typeof(System.Threading.Timer), typeof(PeriodicTimer), typeof(System.Timers.Timer) };
        var made = new List<string>();
        var delays = new List<string>();
        foreach (var m in PageMethods())
            foreach (var ins in Il(m))
            {
                if (ins.Op.OperandType != OperandType.InlineMethod) continue;
                var callee = I1ConfigStoreAnalyzer.Resolve(m.Module, ins.Token, m);
                if (callee == null) continue;
                if (ins.Op == OpCodes.Newobj && timers.Contains(callee.DeclaringType)) made.Add(callee.DeclaringType!.Name + " in " + Origin(m));
                if (callee.DeclaringType == typeof(Task) && callee.Name == nameof(Task.Delay)) delays.Add(Origin(m));
            }
        Assert.Empty(made);
        Assert.NotEmpty(delays);   // positive control: the window's one wait is seen
        Assert.All(delays, d => Assert.Equal("RunTopQueriesAsync", d));
        var run = PageMethods().Where(m => Origin(m) == "RunTopQueriesAsync").ToList();
        Assert.NotEmpty(run);
        foreach (var m in run)
            foreach (var ins in Il(m))
            {
                Assert.False(FieldOf(m, ins)?.Name == "_visible", "RunTopQueriesAsync reads _visible (TQ-9)");
                if (ins.Op.OperandType == OperandType.InlineMethod)
                    Assert.False(I1ConfigStoreAnalyzer.Resolve(m.Module, ins.Token, m)?.Name == "IsWatching", "RunTopQueriesAsync asks IsWatching (TQ-9)");
            }
    }

    /// <summary>
    /// Critic rulings T7 and T22: ONE busiest-statements reset, apart from the card's. STRUCTURE (IL): Follow, DisposeAsync,
    /// OnTopQueriesAsync and OnTopQueriesCancel call ResetTopQueries, and nothing else does; ResetTopQueries sets _tq and
    /// _tqCts to null (read A goes with _tq); ResetCard touches no _tq field (a bubble click or a closed card never ends a
    /// window, row TQ-15), and C3_H1's card fields are unchanged. Mutations: Follow skips the call (RED); ResetCard resets _tq
    /// (RED).
    /// </summary>
    [Fact]
    public void T7_the_busiest_statements_reset_in_one_place()
    {
        var callers = new HashSet<string>(StringComparer.Ordinal);
        foreach (var m in PageMethods())
            foreach (var ins in Il(m))
                if ((ins.Op == OpCodes.Call || ins.Op == OpCodes.Callvirt) && I1ConfigStoreAnalyzer.Resolve(m.Module, ins.Token, m)?.Name == "ResetTopQueries")
                    callers.Add(Origin(m));
        Assert.Equal(new[] { "DisposeAsync", "Follow", "OnTopQueriesAsync", "OnTopQueriesCancel" }, callers.OrderBy(x => x, StringComparer.Ordinal));
        var reset = Page.GetMethod("ResetTopQueries", Any)!;
        var il = Il(reset);
        foreach (var f in new[] { "_tq", "_tqCts" })
        {
            Assert.True(Page.GetField(f, Any) != null, "stale field " + f);
            bool ok = false;
            for (int i = 1; i < il.Count; i++)
                if (FieldOf(reset, il[i])?.Name == f && il[i].Op == OpCodes.Stfld && il[i - 1].Op == OpCodes.Ldnull) ok = true;
            Assert.True(ok, "ResetTopQueries does not set " + f + " to null");
        }
        Assert.Contains(il, x => FieldOf(reset, x)?.Name == "_tqGeneration");   // the generation moves: a read in flight is dropped
        foreach (var m in Bodies("ResetCard"))
            Assert.DoesNotContain(Il(m), x => FieldOf(m, x)?.Name is { } n && n.StartsWith("_tq", StringComparison.Ordinal));
    }

    /// <summary>The source method a compiler-generated one belongs to (a state machine's MoveNext, a lambda, a local function).</summary>
    private static string OriginName(MethodBase m)
    {
        var t = m.DeclaringType;
        if (t != null && t.Name.StartsWith('<') && t.Name.IndexOf('>') > 1) return t.Name[1..t.Name.IndexOf('>')];
        if (m.Name.StartsWith('<') && m.Name.IndexOf('>') > 1) return m.Name[1..m.Name.IndexOf('>')];
        return m.Name;
    }

    private static Type Root(Type t)
    {
        while (t.DeclaringType != null) t = t.DeclaringType;
        return t;
    }

    private static HashSet<MethodBase> Reach(NoPantsGateIlCensusTests.Analysis a, IEnumerable<MethodBase> from)
    {
        var seen = new HashSet<MethodBase>(NoPantsGateIlCensusTests.MethodComparer.I);
        var q = new Queue<MethodBase>();
        foreach (var f in from) if (seen.Add(f)) q.Enqueue(f);
        while (q.Count > 0)
            if (a.Edges.TryGetValue(q.Dequeue(), out var outs))
                foreach (var o in outs) if (seen.Add(o)) q.Enqueue(o);
        return seen;
    }
}
