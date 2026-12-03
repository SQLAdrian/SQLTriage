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
/// THE INVARIANT (INV-R11a, ledger row 11, lane service-first-U2, 2026-09-29): <b>in dry run the evaluator
/// writes nothing to the alert history store</b>, and the way that holds is that every history MUTATION from
/// <see cref="AlertEvaluationService"/> goes through one of five guarded wrappers (<c>HistoryUpsert</c>,
/// <c>HistoryResolve</c>, <c>HistoryEnforceRetention</c>, <c>HistoryAutoAcknowledge</c> and, since lane
/// alert-restart-refire, <c>HistoryStampDelivery</c>), each of which does nothing in dry run. The behaviour is proved by DryRunWritesNoHistoryTests; this census keeps the SET closed.
///
/// <para><b>An allow-list of READS, not a deny-list of four writers.</b> Every call from the evaluator (and
/// its nested types) to ANY <see cref="AlertHistoryService"/> member must be one of three things: a read (a
/// member whose name starts with <c>Get</c>, property getters included), a call made from inside one of the
/// five wrappers, or a call from <c>AcknowledgeAlert</c> / <c>AcknowledgeAll</c> (exempt by name: a person
/// pressed a button). So a mutator added to AlertHistoryService later, and called directly, is caught here
/// without anyone updating a list.</para>
///
/// <para><b>Structure, not characters.</b> It reads the compiled product assembly's IL on
/// <see cref="I1ConfigStoreAnalyzer"/>'s decoder; async state machines, lambdas and local functions fold into
/// the method a person wrote with <c>CredentialProtectionCallerCensusTests.Census.OwnerOf</c> (pattern:
/// AlertStampKeyCensusTests, EvaluatorAdaptiveCallCensusTests). It asserts sets and emptinesses, never a
/// count (IL is configuration-specific), so it carries [PinsNoProductNumber] for ProductCountGuardCensusTests.</para>
/// </summary>
// Walk the product IL (on I1ConfigStoreAnalyzer's decoder, state machines folded with
// CredentialProtectionCallerCensusTests.Census.OwnerOf) of AlertEvaluationService and its nested types
// (lane service-first-U2, INV-R11a and INV-R11b). Every assertion is a presence, an order or an emptiness:
// the history-store callers are reads, wrappers or operator actions (offender list empty, specimens seen);
// MarkConnectionOpened is the first call after the RentConnectionAsync await. Nothing counted.
// Deliberately NOT under Gated\.
[PinsNoProductNumber("pins no number: asserts that every evaluator call into AlertHistoryService is a read, a wrapper call or an "
    + "operator action (offender list empty), that the specimens are seen and that no token is unresolved. "
    + "Nothing counted, nothing frozen, nothing to invalidate.")]
public sealed class HistoryWriteCensusTests
{
    private readonly ITestOutputHelper _out;
    public HistoryWriteCensusTests(ITestOutputHelper output) => _out = output;

    // HistoryStampDelivery joined on 2026-10-07 (lane alert-restart-refire): it records the delivery facts
    // (last notify, withheld, escalated at) on the open row so a restarted engine continues the episode instead of
    // re-sending it (INV-RR1). It is the same shape as the four before it - one line, `if (!_dryRun)` and one
    // AlertHistoryService call - and dry run stamping nothing is pinned by DryRunWritesNoHistoryTests. A DIRECT
    // _history.StampDelivery call from any other evaluator method is still red here.
    private static readonly HashSet<string> Wrappers = new(StringComparer.Ordinal)
    {
        "HistoryUpsert", "HistoryResolve", "HistoryEnforceRetention", "HistoryAutoAcknowledge", "HistoryStampDelivery",
    };

    private static readonly HashSet<string> OperatorActions = new(StringComparer.Ordinal) { "AcknowledgeAlert", "AcknowledgeAll" };

    [Fact]
    public void EveryEvaluatorCallIntoTheHistoryStoreIsAReadAWrapperOrAnOperatorAction()
    {
        var subject = typeof(AlertEvaluationService);
        var history = typeof(AlertHistoryService);
        var types = new List<Type> { subject };
        types.AddRange(AllNested(subject));
        var machines = StateMachines(types);

        var seen = new List<(string Owner, string Callee)>();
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
                    if (callee.DeclaringType != history) continue;
                    var owner = CredentialProtectionCallerCensusTests.Census.OwnerOf(m, machines);
                    seen.Add((owner.Name, callee.Name));
                }
            }

        foreach (var s in seen.Distinct().OrderBy(x => x.Owner, StringComparer.Ordinal))
            _out.WriteLine($"{s.Owner} -> AlertHistoryService.{s.Callee}");

        Assert.True(decoded, "HARNESS: no method body of AlertEvaluationService was decoded, so this census reads nothing.");
        Assert.True(unresolved.Count == 0, "Unresolved IL method tokens; a dropped edge could hide a writer. Widening the "
            + "resolver is a change to a safety check: take it back to a brief." + Environment.NewLine + string.Join(Environment.NewLine, unresolved));
        // Specimens: the walk must SEE the wrappers' own writes and at least one read, or its silence below is empty.
        Assert.True(seen.Any(s => s.Owner == "HistoryUpsert" && s.Callee == "UpsertAlert"),
            "HARNESS: the walk did not see HistoryUpsert calling AlertHistoryService.UpsertAlert. CHECK the walk.");
        Assert.True(seen.Any(s => s.Callee.StartsWith("Get", StringComparison.OrdinalIgnoreCase)),
            "HARNESS: the walk saw no read of the history store (GetActiveAlerts is called by the stranded-alert pass). CHECK the walk.");

        var offenders = seen.Distinct()
            .Where(s => !s.Callee.StartsWith("Get", StringComparison.OrdinalIgnoreCase)
                        && !Wrappers.Contains(s.Owner) && !OperatorActions.Contains(s.Owner))
            .Select(s => $"  {s.Owner} calls AlertHistoryService.{s.Callee}")
            .ToList();
        Assert.True(offenders.Count == 0,
            "These evaluator methods change the alert history store directly, so dry run would write history "
            + "(INV-R11a). Call HistoryUpsert / HistoryResolve / HistoryEnforceRetention / HistoryAutoAcknowledge / HistoryStampDelivery "
            + "instead, or, for a person's own action, say so by name in this census:" + Environment.NewLine
            + string.Join(Environment.NewLine, offenders));
    }

    private static IEnumerable<Type> AllNested(Type t)
    {
        foreach (var n in t.GetNestedTypes(BindingFlags.Public | BindingFlags.NonPublic))
        {
            yield return n;
            foreach (var d in AllNested(n)) yield return d;
        }
    }

    private static readonly HashSet<short> CallOps = new()
    {
        OpCodes.Call.Value, OpCodes.Callvirt.Value, OpCodes.Ldftn.Value, OpCodes.Ldvirtftn.Value,
    };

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
