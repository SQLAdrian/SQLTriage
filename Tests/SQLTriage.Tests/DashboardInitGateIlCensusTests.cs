/* In the name of God, the Merciful, the Compassionate */

using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using SQLTriage.Components.Shared;
using Xunit;
using Xunit.Abstractions;

namespace SQLTriage.Tests;

/// <summary>
/// Every call to <c>DynamicDashboard.InitializeDashboard()</c> in the compiled component branches on
/// <c>ShouldInitializeThisPass(..)</c> first. STRUCTURAL census (reads the product assembly's IL, not
/// characters), lane sweep2-wp1c, 2026-09-25. It replaces
/// <c>DashboardPrerenderWiringTests.Every_initialisation_call_site_is_behind_the_gate</c>, a regex that
/// demanded the gate on the SAME source line and saw only the spelling <c>await InitializeDashboard()</c>,
/// so <c>await this.InitializeDashboard();</c>, <c>_ = InitializeDashboard();</c> or a call split over
/// two lines was never examined (sweep 2 finding C12).
///
/// <para><b>What it checks.</b> Every method of <see cref="DynamicDashboard"/> and of its nested and
/// compiler-generated types (lambdas, local functions, async state machines) is decoded. At each call
/// to <c>InitializeDashboard</c> (offset o) there must be an earlier call to
/// <c>ShouldInitializeThisPass</c> (offset p) in the same body whose RESULT is what a conditional branch
/// (brfalse, short or long, at offset b, p &lt; b &lt; o) tests, with the branch target past o: the jump that
/// skips the call when the gate says no. A brtrue there skips it when the gate says YES, so it is not accepted
/// (gate finding G1, 2026-09-25: <c>if (!ShouldInitializeThisPass(..)) await InitializeDashboard();</c> read green).
/// The result counts as consumed when the branch is the instruction right after the call, or when the
/// call's result is stored (stloc N, or stfld F for a local an async method hoisted) and the instruction
/// right before the branch loads that same slot (ldloc N, or ldfld F). Separately, every ldftn or
/// ldvirtftn of <c>InitializeDashboard</c> is an offender outright: a delegate to it can be invoked with
/// no gate at all.</para>
///
/// <para><b>Its limits.</b> This is an ordering-plus-branch APPROXIMATION of dominance, not a proof.
/// <c>var ok = ShouldInitializeThisPass(..); ... if (ok) await InitializeDashboard();</c> passes only
/// when the load of <c>ok</c> sits immediately before the branch, and is then gated. An unconditional
/// call after a gate call goes red, and so does a branch that tests a slot other than the one the gate's
/// result was stored in. A slot OVERWRITTEN between that store and the branch is NOT detected (gate
/// finding G2: <c>var ok = ShouldInitializeThisPass(..); ok = !_disposed; if (ok) ...</c> reads green). The
/// guard-clause form <c>if (!ShouldInitializeThisPass(..)) return;</c> before the call reads RED (its
/// branch jumps backwards over nothing, to the call). That is conservative by design: use the if-form.
/// It looks only inside <see cref="DynamicDashboard"/> and its nested types; another class calling the
/// private method through reflection is outside it.</para>
///
/// <para>It pins no number: presences, emptinesses and booleans only; counts are printed, never
/// asserted. Every IL token it cannot resolve in a method it decodes is printed and fails the test. It
/// decodes on <see cref="I1ConfigStoreAnalyzer"/>'s decoder (one decoder, not two). NON-Gated: the
/// component compiles on both profiles, so the census runs on community and full.</para>
/// </summary>
// Decodes DynamicDashboard's IL (and its nested closures and state machines) on I1ConfigStoreAnalyzer's
// decoder for every call to InitializeDashboard, and checks each is preceded by a ShouldInitializeThisPass
// call whose result a branch consumes past the call (lane sweep2-wp1c, finding C12). Every assertion is a
// presence, an emptiness or a boolean: both methods resolve, the call sites found are non-empty and include
// both lifecycle state machines, and the unresolved-token and offender lists are empty. Counts are printed,
// never asserted. Deliberately NOT under Gated\.
[PinsNoProductNumber("pins no number: asserts both methods resolve, that the call sites found are non-empty and include "
    + "both lifecycle state machines, and that the unresolved-token and offender lists are empty. Counts "
    + "are printed, never asserted. Nothing frozen, nothing to invalidate.")]
public class DashboardInitGateIlCensusTests
{
    private readonly ITestOutputHelper _out;

    public DashboardInitGateIlCensusTests(ITestOutputHelper output) => _out = output;

    private const BindingFlags All = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance
                                   | BindingFlags.Static | BindingFlags.DeclaredOnly;

    [Fact]
    public void Every_InitializeDashboard_call_branches_on_the_gate_first()
    {
        var root = typeof(DynamicDashboard);
        var init = root.GetMethod("InitializeDashboard", BindingFlags.NonPublic | BindingFlags.Instance);
        var gate = root.GetMethod("ShouldInitializeThisPass", BindingFlags.NonPublic | BindingFlags.Instance);
        Assert.True(init != null && gate != null,
            "DynamicDashboard.InitializeDashboard or DynamicDashboard.ShouldInitializeThisPass was not found by name, "
            + "so this census cannot see the call it guards. A rename goes RED here, never green: update the names.");

        var callSites = new List<string>();
        var callSiteMethods = new HashSet<MethodBase>();
        var offenders = new List<string>();
        var unresolved = new List<string>();
        int decoded = 0;

        foreach (var t in I1ConfigStoreAnalyzer.TypesOf(root.Assembly))
        {
            var outer = t;
            while (outer.DeclaringType != null) outer = outer.DeclaringType;
            if (outer != root) continue;

            foreach (var m in t.GetMethods(All).Cast<MethodBase>().Concat(t.GetConstructors(All)))
            {
                var il = I1ConfigStoreAnalyzer.IlOf(m);
                if (il == null)
                {
                    if (!m.IsAbstract && (m.MethodImplementationFlags & (MethodImplAttributes.InternalCall | MethodImplAttributes.Runtime)) == 0)
                        unresolved.Add($"{Name(m)}: its IL body could not be read");
                    continue;
                }
                decoded++;
                var ins = I1ConfigStoreAnalyzer.Decode(il);
                var resolved = new MethodBase?[ins.Count];
                for (int i = 0; i < ins.Count; i++)
                {
                    var x = ins[i];
                    if (x.Op.OperandType == OperandType.InlineMethod)
                    {
                        resolved[i] = I1ConfigStoreAnalyzer.Resolve(m.Module, x.Token, m);
                        if (resolved[i] == null) unresolved.Add($"{Name(m)} +0x{x.Offset:X4} {x.Op.Name} method token 0x{x.Token:X8}");
                    }
                    else if (x.Op.OperandType == OperandType.InlineField && ResolveField(m.Module, x.Token, m) == null)
                        unresolved.Add($"{Name(m)} +0x{x.Offset:X4} {x.Op.Name} field token 0x{x.Token:X8}");
                }

                for (int i = 0; i < ins.Count; i++)
                {
                    if (!Same(resolved[i], init!)) continue;
                    var x = ins[i];
                    var site = $"{Name(m)} +0x{x.Offset:X4} {x.Op.Name}";
                    if (x.Op == OpCodes.Ldftn || x.Op == OpCodes.Ldvirtftn)
                    {
                        offenders.Add($"  {site}: takes a DELEGATE to InitializeDashboard, which can then be invoked with no gate");
                        continue;
                    }
                    callSites.Add(site);
                    callSiteMethods.Add(m);
                    if (!Gated(ins, resolved, il, i, gate!))
                        offenders.Add($"  {site}: calls InitializeDashboard with no earlier ShouldInitializeThisPass whose result branches past the call");
                }
            }
        }

        foreach (var s in callSites) _out.WriteLine("CALL SITE " + s);
        foreach (var o in offenders) _out.WriteLine("OFFENDER " + o.Trim());
        foreach (var u in unresolved) _out.WriteLine("UNRESOLVED " + u);
        _out.WriteLine($"methods decoded in DynamicDashboard and its nested types: {decoded}");

        // ── Haystack: the census must see the two lifecycle call sites it exists for ──
        Assert.True(callSites.Count > 0, "No call to InitializeDashboard was found, so the census is not reading the component.");
        foreach (var lifecycle in new[] { "OnInitializedAsync", "OnParametersSetAsync" })
        {
            var sm = root.GetMethod(lifecycle, All)?.GetCustomAttribute<AsyncStateMachineAttribute>()?.StateMachineType;
            var seen = sm != null && callSiteMethods.Any(cm => cm.DeclaringType == sm && cm.Name == "MoveNext");
            _out.WriteLine($"SPECIMEN {lifecycle}: {(seen ? "call site seen in its state machine " + sm!.Name : "NOT SEEN")}");
            Assert.True(seen,
                $"{lifecycle} calls InitializeDashboard inside its async state machine, and the census did not find that call. "
                + "Its IL reading is broken, so its silence about offenders means nothing.");
        }

        Assert.True(unresolved.Count == 0,
            "The census could not resolve these IL tokens in the methods it decodes, so it cannot say what they call. "
            + "A green over a dropped edge would be a false green. Widening the resolver is a change to a safety "
            + "check: take it back to a brief.\n" + string.Join("\n", unresolved));

        Assert.True(offenders.Count == 0,
            "DynamicDashboard runs a full initialisation - discovery, preload, LoadData over every panel, and the "
            + "arming of the shared refresh timer - so every call must branch on ShouldInitializeThisPass first. Write "
            + "it as `if (ShouldInitializeThisPass(\"<lifecycle>\")) await InitializeDashboard();` and never pass "
            + "InitializeDashboard as a delegate.\n" + string.Join("\n", offenders));
    }

    /// <summary>
    /// Is the call at <paramref name="call"/> preceded by a gate call whose result a conditional branch
    /// consumes, the branch lying between them and jumping past the call?
    /// </summary>
    private static bool Gated(List<I1ConfigStoreAnalyzer.Instr> ins, MethodBase?[] resolved, byte[] il, int call, MethodInfo gate)
    {
        int o = ins[call].Offset;
        for (int j = call - 1; j >= 0; j--)
        {
            if (!Same(resolved[j], gate) || j + 1 >= call) continue;
            var after = ins[j + 1];

            // Form 1: the branch is the instruction right after the gate call.
            if (IsCondBranch(after)) { if (after.Targets[0] > o) return true; continue; }

            // Form 2: the result is stored, and the instruction right before a branch loads the same slot.
            var slot = StoreSlot(after, il);
            if (slot == null) continue;
            for (int b = j + 2; b < call; b++)
            {
                if (!IsCondBranch(ins[b]) || ins[b].Targets[0] <= o) continue;
                if (LoadSlot(ins[b - 1], il) == slot) return true;
            }
        }
        return false;
    }

    private static bool IsCondBranch(I1ConfigStoreAnalyzer.Instr x) =>
        x.Op == OpCodes.Brfalse || x.Op == OpCodes.Brfalse_S;

    /// <summary>"loc:N" for a stloc, "fld:token" for a stfld; null for anything else. The decoder keeps
    /// no variable index, so the operand byte(s) are read from the IL at the instruction's offset.</summary>
    private static string? StoreSlot(I1ConfigStoreAnalyzer.Instr x, byte[] il)
    {
        if (x.Op == OpCodes.Stloc_0) return "loc:0";
        if (x.Op == OpCodes.Stloc_1) return "loc:1";
        if (x.Op == OpCodes.Stloc_2) return "loc:2";
        if (x.Op == OpCodes.Stloc_3) return "loc:3";
        if (x.Op == OpCodes.Stloc_S) return "loc:" + il[x.Offset + 1];
        if (x.Op == OpCodes.Stloc) return "loc:" + BitConverter.ToUInt16(il, x.Offset + 2);
        if (x.Op == OpCodes.Stfld) return "fld:" + x.Token;
        return null;
    }

    private static string? LoadSlot(I1ConfigStoreAnalyzer.Instr x, byte[] il)
    {
        if (x.Op == OpCodes.Ldloc_0) return "loc:0";
        if (x.Op == OpCodes.Ldloc_1) return "loc:1";
        if (x.Op == OpCodes.Ldloc_2) return "loc:2";
        if (x.Op == OpCodes.Ldloc_3) return "loc:3";
        if (x.Op == OpCodes.Ldloc_S) return "loc:" + il[x.Offset + 1];
        if (x.Op == OpCodes.Ldloc) return "loc:" + BitConverter.ToUInt16(il, x.Offset + 2);
        if (x.Op == OpCodes.Ldfld) return "fld:" + x.Token;
        return null;
    }

    private static bool Same(MethodBase? a, MethodBase b) =>
        a != null && a.Module == b.Module && a.MetadataToken == b.MetadataToken;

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

    private static string Name(MethodBase m) => (m.DeclaringType?.Name ?? "?") + "." + m.Name;
}
