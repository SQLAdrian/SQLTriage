/* In the name of God, the Merciful, the Compassionate */

using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using SQLTriage.Data.Services;
using Xunit;
using Xunit.Abstractions;

namespace SQLTriage.Tests;

/// <summary>
/// THE INVARIANT (INV-B1 of L1, lane service-first-U2, 2026-09-29): <b>a learned or trend fire is decided in
/// ONE place.</b> <see cref="AdaptiveBounds.Decide"/> decides; <see cref="AlertBaselineService.EvaluateAdaptive"/>
/// is its only product caller; the evaluator's standard path (<c>ApplyObservedValueAsync</c>) is the only
/// product caller of that; the data views <c>GetThresholds</c> and <c>GetTrendSignal</c> have NO product
/// caller (a second reader of a learned number would be a second, un-floored decision); and the special
/// path (<c>EvaluateSpecialAlertAsync</c>) calls no <see cref="AlertBaselineService"/> member at all, which is
/// why INV-B3 needs no severity cap there.
///
/// <para><b>Structure, not characters.</b> It reads the compiled product assembly's IL on
/// <see cref="I1ConfigStoreAnalyzer"/>'s decoder (the one <c>ChannelRoutingPropertyCensusTests</c> uses);
/// async state machines, lambdas and local functions are folded into the method a person wrote with
/// <c>CredentialProtectionCallerCensusTests.Census.OwnerOf</c>. It asserts SETS, presences and emptinesses,
/// never a count (IL is configuration-specific), so it carries [PinsNoProductNumber] for ProductCountGuardCensusTests.</para>
///
/// <para><b>Its limits, named.</b> It sees a call (<c>call</c>, <c>callvirt</c>, <c>ldftn</c>,
/// <c>ldvirtftn</c>). A call made by reflection is not seen.</para>
/// </summary>
// Walks the product IL (on I1ConfigStoreAnalyzer's decoder, state machines and lambdas folded with
// CredentialProtectionCallerCensusTests.Census.OwnerOf) for every caller of AlertBaselineService's learned
// members and of AdaptiveBounds.Decide (lane service-first-U2, L1 INV-B1). Every assertion is a set, a
// presence or an emptiness: the caller sets equal one named method each, the data views have no product
// caller, the special path calls no AlertBaselineService member, the specimen call is seen and the
// unresolved-token list is empty. Deliberately NOT under Gated\.
[PinsNoProductNumber("pins no number: asserts that the EvaluateAdaptive and AdaptiveBounds.Decide caller sets each equal one "
    + "named method, that the GetThresholds/GetTrendSignal and special-path offender lists are empty, that the "
    + "specimen call is seen and that no token is unresolved. Nothing counted, nothing frozen, nothing to invalidate.")]
public sealed class EvaluatorAdaptiveCallCensusTests
{
    private readonly ITestOutputHelper _out;
    public EvaluatorAdaptiveCallCensusTests(ITestOutputHelper output) => _out = output;

    private static readonly string Evaluator = typeof(AlertEvaluationService).FullName!;
    private static readonly string Baseline = typeof(AlertBaselineService).FullName!;

    [Fact]
    public void OnlyApplyObservedValueCallsEvaluateAdaptive()
    {
        var calls = Walk();
        var toEvaluate = CallersOf(calls, Baseline + ".EvaluateAdaptive");
        var toDecide = CallersOf(calls, typeof(AdaptiveBounds).FullName + ".Decide");
        _out.WriteLine("CALLERS of EvaluateAdaptive: " + string.Join(", ", toEvaluate));
        _out.WriteLine("CALLERS of AdaptiveBounds.Decide: " + string.Join(", ", toDecide));

        Assert.True(toEvaluate.SetEquals(new[] { Evaluator + ".ApplyObservedValueAsync" }),
            "AlertBaselineService.EvaluateAdaptive must have exactly one product caller, "
            + "AlertEvaluationService.ApplyObservedValueAsync (INV-B1). Found: [" + string.Join(", ", toEvaluate) + "]");
        Assert.True(toDecide.SetEquals(new[] { Baseline + ".EvaluateAdaptive" }),
            "AdaptiveBounds.Decide must have exactly one product caller, AlertBaselineService.EvaluateAdaptive "
            + "(INV-B1). Found: [" + string.Join(", ", toDecide) + "]");
    }

    [Fact]
    public void NoProductCallerOfGetThresholdsOrGetTrendSignal()
    {
        var calls = Walk();
        var offenders = CallersOf(calls, Baseline + ".GetThresholds")
            .Select(c => c + " calls GetThresholds")
            .Concat(CallersOf(calls, Baseline + ".GetTrendSignal").Select(c => c + " calls GetTrendSignal"))
            .ToList();
        Assert.True(offenders.Count == 0,
            "The learned data views are for tests and display, never a firing decision (INV-B1): "
            + "the evaluator calls AlertBaselineService.EvaluateAdaptive. Offenders:" + Environment.NewLine
            + string.Join(Environment.NewLine, offenders));
    }

    [Fact]
    public void TheSpecialPathConsultsNoBaseline()
    {
        var calls = Walk();
        var special = Evaluator + ".EvaluateSpecialAlertAsync";
        Assert.True(calls.Any(c => c.Caller == special),
            "HARNESS: the walk saw no call made from " + special + ", so it cannot say what that path calls. "
            + "CHECK the state-machine fold (Census.OwnerOf) and the method name.");
        var offenders = calls.Where(c => c.Caller == special && c.CalleeType == Baseline)
            .Select(c => c.Callee).Distinct().OrderBy(x => x, StringComparer.Ordinal).ToList();
        Assert.True(offenders.Count == 0,
            "The special path is fixed-only, which is why INV-B3 needs no severity cap on it (E8). It now calls "
            + "AlertBaselineService: " + string.Join(", ", offenders));
    }

    // ── the walk ─────────────────────────────────────────────────────────────────────────────

    private sealed record Call(string Caller, string CalleeType, string Callee);

    private static HashSet<string> CallersOf(List<Call> calls, string callee)
        => calls.Where(c => c.Callee == callee).Select(c => c.Caller).ToHashSet(StringComparer.Ordinal);

    private static readonly Lazy<List<Call>> Walked = new(WalkOnce);

    private static List<Call> Walk() => Walked.Value;

    private static List<Call> WalkOnce()
    {
        var asm = typeof(AlertEvaluationService).Assembly;
        var types = I1ConfigStoreAnalyzer.TypesOf(asm);
        var machines = StateMachines(types);
        var calls = new List<Call>();
        var unresolved = new List<string>();
        var decoded = false;

        foreach (var t in types)
            foreach (var m in I1ConfigStoreAnalyzer.DeclaredMethods(t))
            {
                var il = I1ConfigStoreAnalyzer.IlOf(m);
                if (il == null || il.Length == 0) continue;
                decoded = true;
                foreach (var ins in I1ConfigStoreAnalyzer.Decode(il))
                {
                    if (ins.Op.OperandType != OperandType.InlineMethod || !CallOps.Contains(ins.Op.Value)) continue;
                    var callee = I1ConfigStoreAnalyzer.Resolve(m.Module, ins.Token, m);
                    if (callee == null) { unresolved.Add($"{t.FullName}.{m.Name} +0x{ins.Offset:X4}"); continue; }
                    var calleeType = callee.DeclaringType?.FullName ?? "?";
                    if (calleeType != Baseline && calleeType != typeof(AdaptiveBounds).FullName) continue;
                    var owner = CredentialProtectionCallerCensusTests.Census.OwnerOf(m, machines);
                    calls.Add(new Call(Root(owner.DeclaringType ?? t).FullName + "." + owner.Name, calleeType, calleeType + "." + callee.Name));
                }
                // Record that the special path's own body was reached, whatever it calls.
                var self = CredentialProtectionCallerCensusTests.Census.OwnerOf(m, machines);
                if ((Root(self.DeclaringType ?? t).FullName + "." + self.Name) == Evaluator + ".EvaluateSpecialAlertAsync")
                    calls.Add(new Call(Evaluator + ".EvaluateSpecialAlertAsync", "(body)", "(body)"));
            }

        Assert.True(decoded, "No product method body was decoded, so this census is reading nothing.");
        Assert.True(unresolved.Count == 0,
            "Unresolved IL method tokens; a dropped edge could hide a caller. Widening the resolver is a change "
            + "to a safety check: take it back to a brief." + Environment.NewLine + string.Join(Environment.NewLine, unresolved));
        // Specimen: the evaluator's own call to EvaluateAdaptive must be seen, or the walk sees nothing.
        Assert.True(calls.Any(c => c.Callee == Baseline + ".EvaluateAdaptive"),
            "HARNESS: the walk did not see ANY call to AlertBaselineService.EvaluateAdaptive. CHECK the walk.");
        return calls;
    }

    private static readonly HashSet<short> CallOps = new()
    {
        OpCodes.Call.Value, OpCodes.Callvirt.Value, OpCodes.Ldftn.Value, OpCodes.Ldvirtftn.Value,
    };

    private static Type Root(Type t)
    {
        var cur = t;
        while (cur.DeclaringType != null) cur = cur.DeclaringType;
        return cur;
    }

    private static Dictionary<Type, MethodBase> StateMachines(IEnumerable<Type> types)
    {
        var map = new Dictionary<Type, MethodBase>();
        foreach (var t in types)
            foreach (var m in I1ConfigStoreAnalyzer.DeclaredMethods(t))
            {
                try
                {
                    var a = m.GetCustomAttribute<AsyncStateMachineAttribute>();
                    if (a?.StateMachineType != null) map[a.StateMachineType] = m;
                    var i = m.GetCustomAttribute<IteratorStateMachineAttribute>();
                    if (i?.StateMachineType != null) map[i.StateMachineType] = m;
                }
                catch (Exception) { /* a type that cannot report its attributes folds nothing; its own body is still walked */ }
            }
        return map;
    }
}
