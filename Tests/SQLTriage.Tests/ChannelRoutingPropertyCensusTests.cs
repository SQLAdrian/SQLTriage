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
/// THE INVARIANT (I-4 of lane alert-routing-wiring, 2026-09-25): <b>every channel-routing property on
/// <see cref="AlertDefinition"/> is wired or knowingly not, and only <see cref="AlertRouting"/> reads
/// it.</b> Today that is two properties, <see cref="AlertDefinition.PrimaryChannel"/> and
/// EscalationChannel wired on 2026-09-10 (lane special-alerts-escalation-parity) and PrimaryChannel
/// wired on 2026-09-22 (G-C1), built in this lane. The only other product code allowed to call either
/// getter is the Alerts page component's render method, which binds the two pickers.
///
/// <para><b>Moved here from EscalationChannelRoutingTests, and why.</b> Until this lane the census
/// was a CHARACTER scan over product source (<c>"alert.PrimaryChannel"</c> absent,
/// <c>"alert.EscalationChannel"</c> present), which a rename of the receiver or a line wrap walks
/// through. It now reads the compiled product assembly's IL on <see cref="I1ConfigStoreAnalyzer"/>'s
/// decoder (the same one <c>CredentialProtectionCallerCensusTests</c> and
/// <c>AlertQueryRoutingPredicateCensusTests</c> use), and a class that reads product IL is in
/// <c>ProductCountGuardCensusTests</c>' population. EscalationChannelRoutingTests pins channel
/// COUNTS, so it could not carry the exemption; this class pins no number and does.</para>
///
/// <para><b>⚠ IL IS CONFIGURATION-SPECIFIC.</b> Debug and Release emit different IL (memory
/// a-count-measured-off-il-is-configuration-specific, proved 2026-09-16). This class asserts SETS,
/// presences and emptinesses only, never a count, so the answer does not move with the
/// configuration; the lane that wrote it ran it under <c>-c Release</c> on both profiles.
/// Compiler-generated lambdas, local functions and async/iterator state machines are folded into the
/// method a person wrote, with <c>CredentialProtectionCallerCensusTests.Census.OwnerOf</c>.</para>
///
/// <para><b>Its limits, named.</b> It sees a getter CALL (<c>call</c>, <c>callvirt</c>,
/// <c>ldftn</c>, <c>ldvirtftn</c>). A read by reflection or by the JSON serializer is not a call and
/// is not seen (the serializer's round-trip is not routing). An expression tree naming the property
/// carries it as a token, not a call, and is not seen either. The behaviour guarantee is the engine
/// pins in EscalationChannelRoutingTests (<c>TheEngineHandsTheAlertsPrimaryChannelToTheFiringDispatcher</c>,
/// <c>ABlankEscalationChannel_followsThePrimaryPick</c>); this census guarantees there is one reader.</para>
/// </summary>
// Walks the product IL (on I1ConfigStoreAnalyzer's decoder, lambdas and state machines folded with
// CredentialProtectionCallerCensusTests.Census.OwnerOf) for every caller of AlertDefinition's
// channel-routing getters (lane alert-routing-wiring). Every assertion is a set, a presence or an
// emptiness: the property-name set, the AlertRouting readers present, the Alerts page render method
// present where the page is compiled, and the unresolved-token and offender lists empty. Reader sets
// are printed, never counted. Deliberately NOT under Gated\.
[PinsNoProductNumber("pins no number: asserts the channel-routing property-name set, that the AlertRouting readers and "
    + "(where compiled) the Alerts page render method are present, and that the unresolved-token and "
    + "offender lists are empty. Reader sets are printed, never counted. Nothing frozen, nothing to invalidate.")]
public sealed class ChannelRoutingPropertyCensusTests
{
    private readonly ITestOutputHelper _out;

    public ChannelRoutingPropertyCensusTests(ITestOutputHelper output) => _out = output;

    /// <summary>The only product methods, besides <see cref="AlertRouting"/>'s own, allowed to call a
    /// channel-routing getter: the Alerts page's render method, which binds the two pickers. That
    /// page is not compiled in the community profile.</summary>
    private const string AlertsPageRender = "SQLTriage.Pages.Alerts.BuildRenderTree";

    [Fact]
    public void EveryChannelRoutingPropertyIsEitherWiredOrKnowinglyNot()
    {
        var asm = typeof(AlertDefinition).Assembly;

        // -- 1. The property set, by reflection. A third one needs a recorded decision. ------------
        var routing = typeof(AlertDefinition).GetProperties()
            .Where(p => p.PropertyType == typeof(string) && p.Name.EndsWith("Channel", StringComparison.Ordinal))
            .OrderBy(p => p.Name, StringComparer.Ordinal)
            .ToList();
        var names = string.Join(", ", routing.Select(p => p.Name));
        Assert.True(names == "EscalationChannel, PrimaryChannel",
            "AlertDefinition's channel-routing properties are now [" + names + "], not [EscalationChannel, PrimaryChannel]. "
            + "A new channel picker is a routing decision: record whether it is wired (read only through "
            + "Data/Services/AlertRouting.cs and pinned by an engine-level test) or knowingly not, then update this census.");

        // -- 2. Every product method that calls one of their getters, from the IL. ------------------
        var getters = routing.ToDictionary(p => Key(p.GetMethod!), p => p.Name, StringComparer.Ordinal);
        var readers = routing.ToDictionary(p => p.Name, _ => new SortedSet<string>(StringComparer.Ordinal), StringComparer.Ordinal);
        var unresolved = new List<string>();
        var types = I1ConfigStoreAnalyzer.TypesOf(asm);
        var machines = StateMachines(types);
        var bodiesDecoded = false;

        foreach (var t in types)
            foreach (var m in I1ConfigStoreAnalyzer.DeclaredMethods(t))
            {
                var il = I1ConfigStoreAnalyzer.IlOf(m);
                if (il == null || il.Length == 0) continue;
                bodiesDecoded = true;
                foreach (var ins in I1ConfigStoreAnalyzer.Decode(il))
                {
                    if (ins.Op.OperandType != OperandType.InlineMethod || !CallOps.Contains(ins.Op.Value)) continue;
                    var callee = I1ConfigStoreAnalyzer.Resolve(m.Module, ins.Token, m);
                    if (callee == null)
                    {
                        unresolved.Add($"{t.FullName}.{m.Name} +0x{ins.Offset:X4} {ins.Op.Name} method token 0x{ins.Token:X8}");
                        continue;
                    }
                    if (!getters.TryGetValue(Key(callee), out var property)) continue;
                    var owner = CredentialProtectionCallerCensusTests.Census.OwnerOf(m, machines);
                    readers[property].Add(Root(owner.DeclaringType ?? t).FullName + "." + owner.Name);
                }
            }

        foreach (var kv in readers)
            _out.WriteLine($"READERS of AlertDefinition.{kv.Key}: {(kv.Value.Count == 0 ? "(none)" : string.Join(", ", kv.Value))}");
        var alertsPageCompiled = asm.GetType("SQLTriage.Pages.Alerts") != null;
        _out.WriteLine($"SPECIMEN SQLTriage.Pages.Alerts: {(alertsPageCompiled ? "compiled in this build" : "absent from this build")}");
        foreach (var u in unresolved) _out.WriteLine("UNRESOLVED " + u);

        // -- 3. Haystack and specimen controls: a census that sees nothing passes everything. -------
        Assert.True(bodiesDecoded, "No product method body was decoded, so this census is reading nothing.");
        var routingType = typeof(AlertRouting).FullName!;
        Assert.True(readers["PrimaryChannel"].Contains(routingType + ".FiringPick"),
            "AlertRouting.FiringPick reads PrimaryChannel and the IL walk did not see it, so it cannot see any other "
            + "reader either (PrimaryChannel would be UNWIRED if this is really gone). CHECK the walk and the resolver name.");
        Assert.True(readers["EscalationChannel"].Contains(routingType + ".EscalationPick"),
            "AlertRouting.EscalationPick reads EscalationChannel and the IL walk did not see it. CHECK the walk and the resolver name.");
        if (alertsPageCompiled)
            Assert.True(readers.Values.All(r => r.Contains(AlertsPageRender)),
                "The Alerts page is compiled in this build and binds both pickers, but the walk did not find "
                + AlertsPageRender + " reading both getters, so it is not seeing component code. CHECK the fold of "
                + "render-fragment lambdas into their declaring method.");

        Assert.True(unresolved.Count == 0,
            "The census could not resolve these IL method tokens, so it cannot say what they call; a dropped edge "
            + "could hide a reader. Widening the resolver is a change to a safety check: take it back to a brief."
            + Environment.NewLine + string.Join(Environment.NewLine, unresolved));

        // -- 4. THE GUARD: no reader outside AlertRouting and the page's picker binding. -------------
        var offenders = readers
            .SelectMany(kv => kv.Value
                .Where(r => !r.StartsWith(routingType + ".", StringComparison.Ordinal) && r != AlertsPageRender)
                .Select(r => $"  {r} reads AlertDefinition.{kv.Key}"))
            .ToList();
        Assert.True(offenders.Count == 0,
            "These product methods read an alert's channel pick outside Data/Services/AlertRouting.cs. Invariant I-1: "
            + "every notification for an alert definition is routed by ONE resolver, so a second reader is a second "
            + "route (for example one that treats a blank pick as \"no channel\" and sends nothing). Route it through "
            + "AlertRouting.FiringPick / EscalationPick instead." + Environment.NewLine + string.Join(Environment.NewLine, offenders));
    }

    private static readonly HashSet<short> CallOps = new()
    {
        OpCodes.Call.Value, OpCodes.Callvirt.Value, OpCodes.Ldftn.Value, OpCodes.Ldvirtftn.Value,
    };

    /// <summary>A method's identity that does not depend on which reflection object came back.</summary>
    private static string Key(MethodBase m) => m.Module.ModuleVersionId.ToString("N") + ":" + m.MetadataToken;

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
