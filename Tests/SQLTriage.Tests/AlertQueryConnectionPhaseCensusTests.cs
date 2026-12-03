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
/// THE INVARIANT (INV-R11b, ledger row 11, lane service-first-U2, 2026-09-29): <b>the standard query marks its
/// connection OPEN only once the rent has returned an open connection.</b> The mark decides how an error is
/// classified (<c>ServerAnswerClassifier.ServerAnswered(cause, connectionWasOpen)</c>): after it, an error the
/// server raised running our statement is an answer. A mark placed BEFORE the rent would classify a login
/// failure (18456, severity 14) as answered and stop the breaker backing off a bad credential
/// (ConnectionHealthService). ServerAnswerClassifierTests and AlertStampKeyPerServerTests.R11_* cannot see this:
/// they all raise their error after a real or simulated open.
///
/// <para><b>The instrument: the compiled IL, not a Roslyn tree.</b> The brief (T22b) named a Roslyn syntax
/// tree; the test project carries no Microsoft.CodeAnalysis package and adding one would change the lock
/// file, so this reads STRUCTURE from the IL instead, on <see cref="I1ConfigStoreAnalyzer"/>'s decoder: in the
/// async state machine of <c>AlertEvaluationService.ExecuteAlertQueryAsync</c>, the first call, callvirt or
/// newobj after the <c>GetResult</c> that completes the <c>RentConnectionAsync</c> await must be
/// <c>ServerReachabilityProbe.MarkConnectionOpened</c>, and no MarkConnectionOpened call may sit between
/// <c>GetConnectionString</c> and <c>RentConnectionAsync</c>. Since fix round 1 (gate M1) it also sees the WHOLE
/// set of marks: every one must be either the seam arm's (its next call is the seam delegate's <c>Invoke</c>) or
/// the one right after the rent's <c>GetResult</c>, one of each, and any other mark fails naming its offset. It
/// asserts presences, an order and where each mark sits, never a total (IL is configuration-specific), so it is
/// marked [PinsNoProductNumber] for ProductCountGuardCensusTests. Its limit: it reads Release IL of this compiler; a
/// reordering the compiler did on its own would fail loudly here. It sees only DIRECT calls in
/// ExecuteAlertQueryAsync's MoveNext: a mark reached through a lambda, local function or helper is
/// invisible to it (U2 re-gate N1).</para>
/// </summary>
[PinsNoProductNumber("pins no number: asserts that GetConnectionString, RentConnectionAsync and MarkConnectionOpened are present, "
    + "that no mark sits before the rent, that the first call after the rent's await is the mark and that "
    + "every other mark is the seam arm's (fix round 1). An order, presences and positions, never a total. Nothing frozen, nothing to invalidate.")]
public sealed class AlertQueryConnectionPhaseCensusTests
{
    private readonly ITestOutputHelper _out;
    public AlertQueryConnectionPhaseCensusTests(ITestOutputHelper output) => _out = output;

    [Fact]
    public void MarkConnectionOpened_followsTheRent()
    {
        var subject = typeof(AlertEvaluationService);
        var method = subject.GetMethod("ExecuteAlertQueryAsync", BindingFlags.Instance | BindingFlags.NonPublic);
        Assert.True(method != null, "HARNESS: AlertEvaluationService.ExecuteAlertQueryAsync not found");
        var machine = method!.GetCustomAttribute<AsyncStateMachineAttribute>()?.StateMachineType;
        Assert.True(machine != null, "HARNESS: ExecuteAlertQueryAsync is not an async state machine any more");
        var moveNext = machine!.GetMethod("MoveNext", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);
        var il = I1ConfigStoreAnalyzer.IlOf(moveNext!);
        Assert.True(il != null && il.Length > 0, "HARNESS: no IL for ExecuteAlertQueryAsync's MoveNext");

        var calls = new List<(int Offset, string Name, MethodBase Callee)>();
        foreach (var ins in I1ConfigStoreAnalyzer.Decode(il!))
        {
            if (ins.Op.OperandType != OperandType.InlineMethod || !CallOps.Contains(ins.Op.Value)) continue;
            var callee = I1ConfigStoreAnalyzer.Resolve(moveNext!.Module, ins.Token, moveNext);
            Assert.True(callee != null, $"HARNESS: unresolved method token at +0x{ins.Offset:X4}");
            calls.Add((ins.Offset, (callee!.DeclaringType?.Name ?? "?") + "." + callee.Name, callee));
        }
        foreach (var c in calls) _out.WriteLine($"+0x{c.Offset:X4} {c.Name}");

        int Find(Func<string, bool> pred, int after = -1) => calls.FindIndex(c => c.Offset > after && pred(c.Name));
        const string Mark = "ServerReachabilityProbe.MarkConnectionOpened";
        var g = Find(n => n.EndsWith(".GetConnectionString", StringComparison.Ordinal));
        var r = Find(n => n.EndsWith(".RentConnectionAsync", StringComparison.Ordinal));
        Assert.True(g >= 0 && r > g, "HARNESS: GetConnectionString then RentConnectionAsync not found in that order");
        Assert.True(calls.Any(c => c.Name == Mark), "ExecuteAlertQueryAsync never calls " + Mark + " (INV-R11b)");

        var between = calls.Skip(g).Take(r - g).Where(c => c.Name == Mark).ToList();
        Assert.True(between.Count == 0, "MarkConnectionOpened is called between GetConnectionString and RentConnectionAsync, "
            + "before the connection is open: a login failure would then read as answered (INV-R11b).");

        var getResult = Find(n => n.EndsWith("Awaiter`1.GetResult", StringComparison.Ordinal), calls[r].Offset);
        Assert.True(getResult > r, "HARNESS: no awaiter GetResult after RentConnectionAsync");
        var next = getResult + 1 < calls.Count ? calls[getResult + 1].Name : "(nothing)";
        Assert.True(next == Mark,
            "The first call after the RentConnectionAsync await completes must be " + Mark + " (INV-R11b, E22); found "
            + next + ". A mark moved later misclassifies nothing but covers less; a mark moved earlier misclassifies a "
            + "login failure as an answer.");

        // Lane bundle-alert-round-trips (member B, 2026-10-26): the THIRD legal place. A grouped alert may take its answer
        // from its group's batch (TakeBatchedAnswerAsync); an answer exists only if the batch's rent returned an OPEN
        // connection and its query completed, and a failed batch rent is rethrown BEFORE this mark. So that mark must be the
        // first call after the batch await completes, the batch must be consulted before the single arm's
        // GetConnectionString, and the helper must not be able to mark on its own (it takes no ServerReachabilityProbe).
        var b = Find(n => n.EndsWith(".TakeBatchedAnswerAsync", StringComparison.Ordinal));
        Assert.True(b >= 0 && b < g, "HARNESS: TakeBatchedAnswerAsync not found before GetConnectionString in ExecuteAlertQueryAsync");
        var batchGetResult = Find(n => n.EndsWith("Awaiter`1.GetResult", StringComparison.Ordinal), calls[b].Offset);
        Assert.True(batchGetResult > b && batchGetResult < g, "HARNESS: no awaiter GetResult between TakeBatchedAnswerAsync and GetConnectionString");
        var afterBatch = batchGetResult + 1 < calls.Count ? calls[batchGetResult + 1].Name : "(nothing)";
        Assert.True(afterBatch == Mark, "The first call after the batch await completes must be " + Mark + " (INV-R11b); found " + afterBatch);
        var helper = subject.GetMethod("TakeBatchedAnswerAsync", BindingFlags.Instance | BindingFlags.NonPublic);
        Assert.True(helper != null, "HARNESS: AlertEvaluationService.TakeBatchedAnswerAsync not found");
        Assert.True(helper!.GetParameters().All(p => p.ParameterType != typeof(AlertEvaluationService.ServerReachabilityProbe)),
            "TakeBatchedAnswerAsync must not take a ServerReachabilityProbe: a mark inside it would be invisible to this census");

        // Fix round 1 (gate M1): the WHOLE set of marks, not the first one after the rent. The gate's control put a
        // second mark at the top of the else arm, before GetConnectionString, kept the post-rent one, and every
        // check above stayed green. Each mark must be the seam arm's or the post-rent one; nothing else.
        var seamType = subject.GetProperty("StandardQueryOverrideForTests", BindingFlags.Instance | BindingFlags.NonPublic)?.PropertyType;
        Assert.True(seamType != null, "HARNESS: AlertEvaluationService.StandardQueryOverrideForTests not found");
        var marks = Enumerable.Range(0, calls.Count).Where(i => calls[i].Name == Mark).ToList();
        var seamMarks = marks.Where(i => i + 1 < calls.Count && calls[i + 1].Callee.Name == "Invoke"
            && calls[i + 1].Callee.DeclaringType == seamType).ToList();
        Assert.True(seamMarks.Count == 1, "Expected exactly one " + Mark + " whose next call is the seam delegate's "
            + "Invoke (the test-seam arm, which stands for a command on an OPEN connection); found " + seamMarks.Count + ".");
        var stray = marks.Where(i => !seamMarks.Contains(i) && i != getResult + 1 && i != batchGetResult + 1)
            .Select(i => $"+0x{calls[i].Offset:X4} (next: {(i + 1 < calls.Count ? calls[i + 1].Name : "(nothing)")})").ToList();
        Assert.True(stray.Count == 0, Mark + " is called outside its three places (the seam arm, first after the "
            + "rent's await, and first after the batch's await) at " + string.Join(", ", stray) + ". A mark before the rent classifies a login failure as "
            + "an answer (INV-R11b).");
    }

    private static readonly HashSet<short> CallOps = new()
    {
        OpCodes.Call.Value, OpCodes.Callvirt.Value, OpCodes.Newobj.Value,
    };
}
