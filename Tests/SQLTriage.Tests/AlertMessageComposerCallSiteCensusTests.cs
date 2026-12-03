/* In the name of God, the Merciful, the Compassionate */

using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using SQLTriage.Data.Models;
using SQLTriage.Data.Services;
using Xunit;
using Xunit.Abstractions;

namespace SQLTriage.Tests;

/// <summary>
/// THE INVARIANT (lane findings-name-the-object, 2026-10-14, brief R2): <b>a fired alert's message is composed in ONE
/// place</b>, <c>AlertEvaluationService.ComposeAlertMessage</c>. Before it, four firing sites each called
/// <c>FormatMessage</c> by hand, so a subject added at one would be missing at three (generation-discipline rule 2).
///
/// <para><b>The instrument: the compiled IL, not a Roslyn tree</b> (the test project carries no Microsoft.CodeAnalysis
/// and must not gain one), on <see cref="I1ConfigStoreAnalyzer"/>'s decoder, as AlertQueryConnectionPhaseCensusTests reads
/// it. Two facts, each a PRESENCE or an ADJACENCY, never a count (IL is configuration-specific):</para>
/// <list type="number">
/// <item>Across the whole product assembly, every call to either <c>FormatMessage</c> overload comes from
/// <c>ComposeAlertMessage</c>, or from the 5-argument <c>FormatMessage</c> forwarding to the 6-argument one; and
/// <c>ComposeAlertMessage</c> does call it.</item>
/// <item>In each firing method (<c>EvaluateSpecialAlertAsync</c>, <c>ApplyObservedValueAsync</c>, read through their
/// async state machines) <see cref="AlertState.Message"/> is set at least once, and every set's value is the result of
/// the call immediately before it, which must be <c>ComposeAlertMessage</c>.</item>
/// </list>
/// <para>Limit: it sees direct calls only. A message built through a lambda or a helper that then calls the composer
/// would read as "not the composer" here and fail loudly, which is the safe direction.</para>
/// </summary>
// Lane findings-name-the-object (2026-10-14): an IL read of call tokens and field stores that asserts presences and emptiness only.
[PinsNoProductNumber("pins no number: asserts that the composer calls FormatMessage (a presence), that no other product method does "
    + "(an emptiness), and that each firing method sets AlertState.Message (a presence) only from ComposeAlertMessage "
    + "(an emptiness); every site it prints is information.")]
public sealed class AlertMessageComposerCallSiteCensusTests
{
    private readonly ITestOutputHelper _out;
    public AlertMessageComposerCallSiteCensusTests(ITestOutputHelper output) => _out = output;

    private static readonly HashSet<short> CallOps = new() { OpCodes.Call.Value, OpCodes.Callvirt.Value, OpCodes.Newobj.Value };

    private static IEnumerable<(MethodBase Caller, int Offset, MethodBase Callee)> Calls(MethodBase m)
    {
        var il = I1ConfigStoreAnalyzer.IlOf(m);
        if (il == null || il.Length == 0) yield break;
        foreach (var ins in I1ConfigStoreAnalyzer.Decode(il))
        {
            if (ins.Op.OperandType != OperandType.InlineMethod || !CallOps.Contains(ins.Op.Value)) continue;
            MethodBase? callee;
            try { callee = I1ConfigStoreAnalyzer.Resolve(m.Module, ins.Token, m); } catch { callee = null; }
            if (callee != null) yield return (m, ins.Offset, callee);
        }
    }

    private static bool IsFormatMessage(MethodBase c) => c.DeclaringType == typeof(AlertEvaluationService) && c.Name == "FormatMessage";
    private static bool IsComposer(MethodBase c) => c.DeclaringType == typeof(AlertEvaluationService) && c.Name == "ComposeAlertMessage";

    [Fact]
    public void EveryFormatMessageCall_comesFromTheComposer()
    {
        var asm = typeof(AlertEvaluationService).Assembly;
        var callers = new List<string>();
        var composerCalls = 0;
        foreach (var t in I1ConfigStoreAnalyzer.TypesOf(asm))
        {
            if (t == null) continue;
            foreach (var m in I1ConfigStoreAnalyzer.DeclaredMethods(t))
                foreach (var c in Calls(m).Where(c => IsFormatMessage(c.Callee)))
                {
                    var origin = (SessionSafetyAnalyzer.Root(t).FullName ?? "?") + "." + SessionSafetyAnalyzer.OriginName(m);
                    _out.WriteLine($"{origin} +0x{c.Offset:X4} -> FormatMessage({c.Callee.GetParameters().Length} args)");
                    var forwarding = IsFormatMessage(m) && m.GetParameters().Length == 5 && c.Callee.GetParameters().Length == 6;
                    if (IsComposer(m)) composerCalls++;
                    else if (!forwarding) callers.Add(origin);
                }
        }
        Assert.True(composerCalls > 0, "HARNESS/INVARIANT: ComposeAlertMessage no longer calls FormatMessage, so its no-subject "
            + "output can no longer be FormatMessage's sentence byte for byte (brief R2).");
        Assert.True(callers.Count == 0, "FormatMessage is called outside the composer, so a fired alert can reach the user "
            + "without its subject: " + string.Join(", ", callers.Distinct()) + ". Call AlertEvaluationService.ComposeAlertMessage.");
    }

    [Theory]
    [InlineData("EvaluateSpecialAlertAsync")]
    [InlineData("ApplyObservedValueAsync")]
    public void EveryFiringSiteSetsMessage_fromTheComposer(string firingMethod)
    {
        var method = typeof(AlertEvaluationService).GetMethod(firingMethod, BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);
        Assert.True(method != null, $"HARNESS: AlertEvaluationService.{firingMethod} not found");
        var machine = method!.GetCustomAttribute<AsyncStateMachineAttribute>()?.StateMachineType;
        Assert.True(machine != null, $"HARNESS: {firingMethod} is not an async state machine any more");
        var moveNext = machine!.GetMethod("MoveNext", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public)!;

        var calls = Calls(moveNext).ToList();
        var setMessage = typeof(AlertState).GetProperty(nameof(AlertState.Message))!.GetSetMethod()!;
        var sets = Enumerable.Range(0, calls.Count).Where(i => calls[i].Callee == setMessage).ToList();
        foreach (var i in sets)
            _out.WriteLine($"{firingMethod} +0x{calls[i].Offset:X4} set_Message <- {(i > 0 ? calls[i - 1].Callee.Name : "(nothing)")}");

        Assert.True(sets.Count > 0, $"{firingMethod} never sets AlertState.Message: the census has stopped seeing the firing site "
            + "(renamed property, moved code), which is a SILENT hole, not a pass.");
        Assert.True(calls.Any(c => IsComposer(c.Callee)), $"{firingMethod} never calls ComposeAlertMessage.");
        var bad = sets.Where(i => i == 0 || !IsComposer(calls[i - 1].Callee))
            .Select(i => $"+0x{calls[i].Offset:X4} (value from {(i > 0 ? calls[i - 1].Callee.Name : "nothing")})").ToList();
        Assert.True(bad.Count == 0, $"{firingMethod} sets AlertState.Message from something other than ComposeAlertMessage at "
            + string.Join(", ", bad) + ". The fired alert would not name its object (brief R2).");
    }
}
