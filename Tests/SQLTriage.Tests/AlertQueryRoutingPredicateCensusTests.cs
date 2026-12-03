/* In the name of God, the Merciful, the Compassionate */

using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using Microsoft.AspNetCore.Components;
using SQLTriage.Data.Models;
using SQLTriage.Data.Services;
using Xunit;
using Xunit.Abstractions;

namespace SQLTriage.Tests;

/// <summary>
/// Every component that touches an alert's query consults the runtime routing predicate. Written in
/// lane sweep2-wp2a (2026-09-22) as fact 5 of Gated/AlertsPagerAndRoutedQueryRenderTests, MOVED OUT
/// before that lane landed (a Gated type broke ProductCountGuardCensusTests' ghost check on community),
/// and landed here in lane sweep2-wp1c (2026-09-25) in a class BOTH profiles compile.
///
/// <para>A NON-Gated class cannot bind <c>SQLTriage.Pages.Alerts</c> or
/// <c>SQLTriage.Pages.CheckValidator</c> by type: a community build Content-Removes both pages
/// (operations off; dev-tools never). So the assembly is taken from <see cref="AlertDefinition"/>,
/// the two pages are looked up by NAME, and each one that is compiled must be found. On community,
/// where neither is, the census still walks every compiled component, and a detector specimen over
/// <see cref="AlertEvaluationService"/> (which compiles on both profiles and reads the query) proves
/// the accessor match still works.</para>
/// </summary>
// Decodes every Razor component's IL (closures and state machines included) on I1ConfigStoreAnalyzer's
// decoder for calls to AlertDefinition.Query's accessors and to AlertEvaluationService.IsRoutedToBuiltInHandler
// (lane sweep2-wp2a's moved census, landed by lane sweep2-wp1c). Every assertion is a presence, an emptiness
// or a boolean: the predicate resolves, the components walked are non-empty, the detector specimen over
// AlertEvaluationService is detected, each compiled specimen page is found, and the unresolved-token and
// offender lists are empty. Deliberately NOT under Gated\.
[PinsNoProductNumber("pins no number: asserts the predicate resolves, that the components walked are non-empty, that the "
    + "detector specimen is detected and each compiled specimen page is found, and that the unresolved-token "
    + "and offender lists are empty. Counts are printed, never asserted. Nothing frozen, nothing to invalidate.")]
public class AlertQueryRoutingPredicateCensusTests
{
    private readonly ITestOutputHelper _out;

    public AlertQueryRoutingPredicateCensusTests(ITestOutputHelper output) => _out = output;

    /// <summary>
    /// STRUCTURAL census (reads IL, not characters). Every component type in the app assembly
    /// whose code, including its compiler-generated closures and state machines, calls the
    /// getter or setter of <see cref="AlertDefinition.Query"/> must also call
    /// <c>AlertEvaluationService.IsRoutedToBuiltInHandler</c>. A new editor surface that binds or
    /// runs an alert's query without asking goes red here by name. So does one that restates the
    /// predicate instead of calling it: at lane sweep2-wp2a's base (2026-09-22) neither Pages/Alerts.razor nor
    /// Pages/CheckValidator.razor called it, so both would have been named.
    /// Its limits: it is per COMPONENT, so a component that calls the predicate once passes even
    /// if another of its paths ignores it (the render facts in Gated/AlertsPagerAndRoutedQueryRenderTests
    /// hold those paths, on full); and a surface that reads a COPY of the query (CheckValidatorTable
    /// reads CheckRow.Query) is judged through the component that made the copy, not on its own.
    /// It pins no number: presences, emptinesses and booleans only. Every IL token it cannot resolve
    /// in a method it decodes is printed and fails the test.
    /// </summary>
    [Fact]
    public void Every_component_that_touches_an_alert_query_calls_the_runtime_routing_predicate()
    {
        var asm = typeof(AlertDefinition).Assembly;
        var query = typeof(AlertDefinition).GetProperty(nameof(AlertDefinition.Query))!;
        var accessors = new HashSet<MethodBase> { query.GetMethod!, query.SetMethod! };
        var predicate = typeof(AlertEvaluationService).GetMethod("IsRoutedToBuiltInHandler",
            BindingFlags.NonPublic | BindingFlags.Public | BindingFlags.Static);
        Assert.True(predicate != null,
            "AlertEvaluationService.IsRoutedToBuiltInHandler was not found by name, so this census cannot tell a "
            + "component that asks from one that does not. A rename goes RED here: update the name.");

        var touches = new SortedDictionary<string, SortedSet<string>>(StringComparer.Ordinal);
        var consults = new HashSet<string>(StringComparer.Ordinal);
        var unresolved = new List<string>();
        var componentsWalked = new SortedSet<string>(StringComparer.Ordinal);
        foreach (var t in I1ConfigStoreAnalyzer.TypesOf(asm))
        {
            var root = t;
            while (root.DeclaringType != null) root = root.DeclaringType;
            if (!typeof(IComponent).IsAssignableFrom(root)) continue;
            componentsWalked.Add(root.FullName!);
            Walk(t, accessors, predicate!, unresolved,
                 onTouch: m => { if (!touches.TryGetValue(root.FullName!, out var set)) touches[root.FullName!] = set = new(StringComparer.Ordinal); set.Add(t.Name + "." + m.Name); },
                 onConsult: () => consults.Add(root.FullName!));
        }

        // Detector specimen, on BOTH profiles: the same accessor detection over AlertEvaluationService and its
        // nested closures and state machines, which compiles everywhere and reads AlertDefinition.Query. On
        // community no component touches the query, so without this an accessor match that had gone blind
        // would be indistinguishable from a clean build.
        var detectorHits = new SortedSet<string>(StringComparer.Ordinal);
        foreach (var t in I1ConfigStoreAnalyzer.TypesOf(asm))
        {
            var root = t;
            while (root.DeclaringType != null) root = root.DeclaringType;
            if (root != typeof(AlertEvaluationService)) continue;
            Walk(t, accessors, predicate!, unresolved, onTouch: m => detectorHits.Add(t.Name + "." + m.Name), onConsult: () => { });
        }

        var specimens = new[] { "SQLTriage.Pages.Alerts", "SQLTriage.Pages.CheckValidator" }
            .Select(n => (Name: n, Present: asm.GetType(n) != null)).ToList();
        foreach (var s in specimens) _out.WriteLine($"SPECIMEN {s.Name}: {(s.Present ? "compiled in this build" : "absent from this build")}");
        foreach (var kv in touches)
            _out.WriteLine($"TOUCHES {kv.Key} ({(consults.Contains(kv.Key) ? "calls the predicate" : "DOES NOT call the predicate")}): {string.Join(", ", kv.Value)}");
        _out.WriteLine($"DETECTOR SPECIMEN AlertEvaluationService: {(detectorHits.Count > 0 ? string.Join(", ", detectorHits) : "NOT DETECTED")}");
        _out.WriteLine($"components walked: {componentsWalked.Count}");
        foreach (var u in unresolved) _out.WriteLine("UNRESOLVED " + u);

        // Haystack and specimen controls: a census that sees nothing passes everything.
        Assert.True(componentsWalked.Count > 0, "The census walked no component types, so it is not reading the app assembly.");
        Assert.True(detectorHits.Count > 0,
            "AlertEvaluationService reads AlertDefinition.Query, and the census's accessor match did not see it, so it "
            + "cannot see a component that does either. CHECK the IL walk and the property name.");
        var missing = specimens.Where(s => s.Present && !touches.ContainsKey(s.Name)).Select(s => s.Name).ToList();
        Assert.True(missing.Count == 0,
            $"The census did not find [{string.Join(", ", missing)}] touching AlertDefinition.Query although this build "
            + $"compiles it, so it is not seeing the code it guards. Found: [{string.Join(", ", touches.Keys)}]. CHECK the IL walk and the property name.");

        Assert.True(unresolved.Count == 0,
            "The census could not resolve these IL tokens in the methods it decodes, so it cannot say what they call. "
            + "A green over a dropped edge would be a false green. Widening the resolver is a change to a safety "
            + "check: take it back to a brief." + Environment.NewLine + string.Join(Environment.NewLine, unresolved));

        var bare = touches.Where(kv => !consults.Contains(kv.Key))
            .Select(kv => $"  {kv.Key}: touches AlertDefinition.Query in {string.Join(", ", kv.Value)}")
            .ToList();
        Assert.True(bare.Count == 0,
            "These components read or write an alert's query without calling AlertEvaluationService.IsRoutedToBuiltInHandler. "
            + "For a routed alert that query is never run, so a surface that edits or runs it offers a control that controls nothing. "
            + "CHECK each one: does it edit or run the query of a routed alert, and if it only displays it, does the display say so?"
            + Environment.NewLine + string.Join(Environment.NewLine, bare));
    }

    private static void Walk(Type t, HashSet<MethodBase> accessors, MethodInfo predicate, List<string> unresolved,
                             Action<MethodBase> onTouch, Action onConsult)
    {
        const BindingFlags All = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance
                               | BindingFlags.Static | BindingFlags.DeclaredOnly;
        foreach (var m in t.GetMethods(All).Cast<MethodBase>().Concat(t.GetConstructors(All)))
        {
            var il = I1ConfigStoreAnalyzer.IlOf(m);
            if (il == null)
            {
                if (!m.IsAbstract && (m.MethodImplementationFlags & (MethodImplAttributes.InternalCall | MethodImplAttributes.Runtime)) == 0)
                    unresolved.Add($"{t.Name}.{m.Name}: its IL body could not be read");
                continue;
            }
            foreach (var ins in I1ConfigStoreAnalyzer.Decode(il))
            {
                if (ins.Op.OperandType == OperandType.InlineField)
                {
                    if (ResolveField(m.Module, ins.Token, m) == null)
                        unresolved.Add($"{t.Name}.{m.Name} +0x{ins.Offset:X4} {ins.Op.Name} field token 0x{ins.Token:X8}");
                    continue;
                }
                if (ins.Op.OperandType != OperandType.InlineMethod) continue;
                var callee = I1ConfigStoreAnalyzer.Resolve(m.Module, ins.Token, m);
                if (callee == null) { unresolved.Add($"{t.Name}.{m.Name} +0x{ins.Offset:X4} {ins.Op.Name} method token 0x{ins.Token:X8}"); continue; }
                if (accessors.Contains(callee)) onTouch(m);
                else if (callee == predicate) onConsult();
            }
        }
    }

    private static FieldInfo? ResolveField(Module mod, int token, MethodBase ctx)
    {
        try
        {
            Type[]? ta = null, ma = null;
            if (ctx.DeclaringType?.IsGenericType == true) ta = ctx.DeclaringType.GetGenericArguments();
            if (ctx.IsGenericMethodDefinition) ma = ctx.GetGenericArguments();
            return mod.ResolveField(token, ta, ma);
        }
        catch (Exception) { return null; }   // recorded as UNRESOLVED by the caller, and the test fails
    }
}
