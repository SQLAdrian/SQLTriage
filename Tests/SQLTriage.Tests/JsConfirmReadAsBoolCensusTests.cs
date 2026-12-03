/* In the name of God, the Merciful, the Compassionate */

using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using Microsoft.JSInterop;
using SQLTriage.Data;
using Xunit;
using Xunit.Abstractions;

namespace SQLTriage.Tests;

/// <summary>
/// THE INVARIANT: <b>every browser <c>confirm()</c> result the app reads is read as a plain <c>bool</c></b>
/// (and every <c>prompt()</c> as a <c>string</c>). Through the real circuit, <c>JSRuntime</c> deserialises the
/// browser's answer to the caller's type argument, so <c>InvokeAsync&lt;object&gt;("confirm", ...)</c> hands back a
/// <see cref="JsonElement"/>, <c>result is bool b &amp;&amp; b</c> is always false, and OK reads as Cancel. That shipped
/// three times: the Alerts deploys and the Ola deploy (fixed in sweep2-wp2b) and Kill Session (fixed in lane
/// ui-kill-and-shortcuts, 2026-09-23, proved through its handler in <c>Gated/SessionsKillConfirmTests</c>).
///
/// <para><b>How.</b> <see cref="JsConfirmReadAnalyzer"/> reads the compiled product assembly's IL, per profile, on
/// <see cref="SessionSafetyAnalyzer.Decode"/> and <see cref="SessionSafetyAnalyzer.Resolve"/>, with the same
/// abstract-interpretation walk as <see cref="ServerListConnectionAnalyzer"/>, except that each stack slot, local and
/// argument carries the STRING LITERAL it holds (from <c>ldstr</c>) rather than a taint bit. At every call to a JS
/// interop entry point, matched by resolved method DEFINITION and never by name, it reads the argument whose
/// parameter is NAMED <c>identifier</c> and the method's generic argument <c>T</c>. It walks every type the assembly
/// declares, compiler-generated async state machines included, because every confirm site sits in a
/// <c>MoveNext</c>.</para>
///
/// <para><b>The rule on types.</b> <c>confirm</c> must be <c>bool</c>; <c>bool?</c> FAILS, because a null reads as
/// neither OK nor Cancel and the house reading is a plain <c>bool</c>. <c>prompt</c> must be <c>string</c>.
/// <c>InvokeVoidAsync("confirm", ...)</c> FAILS: it throws the answer away, so Cancel does nothing.
/// <c>&lt;dynamic&gt;</c> compiles to <c>&lt;object&gt;</c> and is caught as that, so it is not a separate specimen.</para>
///
/// <para><b>WHAT IT CANNOT SEE</b>, stated so a green run is not read as more than it is: (1) an identifier held in a
/// non-const variable, field or parameter. Such a call is REPORTED as unreadable and, in the product, FAILS the census
/// rather than passing (there were none when it was written: every one of the product's interop calls passed a
/// literal, measured in full and community by lane ui-kill-and-shortcuts); <see cref="Specimens.Blind_identifier_from_parameter"/>
/// measures that the walk reports it (a <c>const</c> compiles to an <c>ldstr</c> and IS read); (2) a JavaScript-side wrapper that calls <c>confirm()</c> itself (none today: no
/// <c>confirm(</c> in any shipped <c>.js</c> or <c>.html</c>, checked by the lane's builder); (3) calls through
/// <see cref="IJSObjectReference"/> or <c>IJSInProcessRuntime</c>, which are not entry points here; (4) code the
/// profile under test does not compile: community compiles out Alerts, ScheduledTasks and Sessions, so its IL holds
/// only DataGrid's confirm, which is why the haystack floor is asserted per profile BY SITE; (5) reflection;
/// (6) a DOTTED identifier that reaches the same function: Blazor resolves identifier segments from <c>window</c>, so
/// <c>"window.confirm"</c> calls the browser's confirm while <c>IsOffender</c> matches the exact strings
/// <c>"confirm"</c> and <c>"prompt"</c>. The product had NO dotted interop identifier when this was written (measured
/// in both profiles by this lane's gate); matching the last segment would be new code in a safety check.</para>
///
/// <para>Pins no number: every assertion is a presence or an emptiness, which is why it sits on
/// a <see cref="PinsNoProductNumberAttribute"/> mark for <c>ProductCountGuardCensusTests</c>. NOT under <c>Gated\</c>, so it runs in community too.</para>
/// </summary>
// Walks the product IL (on SessionSafetyAnalyzer's decoder) for every JS interop call that asks the browser
// to confirm() or prompt(), and the type the answer is read as (lane ui-kill-and-shortcuts). Every assertion
// is a presence or an emptiness: the entry points resolve, the interop calls found are non-empty, each known
// confirm site of this profile is present BY TYPE, the offender list is empty, and each specimen is or is not
// flagged. Counts are printed, never asserted. Deliberately NOT under Gated\.
[PinsNoProductNumber("pins no number: asserts that the interop entry points resolve, that the calls found are non-empty, that "
    + "each known confirm site of the profile is present by type and that the offender list is empty, plus "
    + "specimen presence checks. Counts are printed, never asserted. Nothing frozen, nothing to invalidate.")]
public sealed class JsConfirmReadAsBoolCensusTests
{
    private readonly ITestOutputHelper _out;

    public JsConfirmReadAsBoolCensusTests(ITestOutputHelper output) => _out = output;

    private static Assembly Product => typeof(BuildModules).Assembly;

    // Each confirm site the haystack must see, by declaring type (generic arity stripped), and the profiles that
    // compile it. A site that stops being seen goes red naming itself, which is what makes an empty offender list
    private static readonly (string Type, bool CommunityToo)[] KnownConfirmSites =
    {
        ("SQLTriage.Components.Shared.DataGrid", true),
        // 2026-10-07 (lane index-ddl-guardrails, critic C6): the plan viewer's CREATE INDEX confirm.
        // QueryPlanModal compiles in community, so deleting its confirm is RED in both profiles.
        ("SQLTriage.Components.Shared.QueryPlanModal", true),
        ("SQLTriage.Pages.Alerts", false),
        ("SQLTriage.Pages.ScheduledTasks", false),
        ("SQLTriage.Pages.Sessions", false),
    };

    [Fact]
    public void Every_confirm_the_product_reads_is_read_as_bool()
    {
        var edition = Edition();
        var sinks = JsConfirmReadAnalyzer.Sinks();
        var report = JsConfirmReadAnalyzer.Analyze(SessionSafetyAnalyzer.TypesOf(Product));

        _out.WriteLine($"PRODUCT: {Product.Location}  EDITION: {edition}");
        _out.WriteLine("SINKS: " + string.Join(" | ", sinks.Select(JsConfirmReadAnalyzer.Describe)));
        _out.WriteLine($"WALK: methods with IL={report.MethodsWithIl} interop calls={report.Calls.Count}");
        foreach (var c in report.Calls.Where(c => c.Identifier is "confirm" or "prompt")) _out.WriteLine("    DIALOG " + c);
        foreach (var c in report.Calls.Where(c => c.Identifier == null)) _out.WriteLine("    UNREADABLE " + c);

        sinks.Should().Contain(m => m.DeclaringType == typeof(JSRuntimeExtensions) && m.Name == "InvokeAsync",
            "the JSRuntimeExtensions.InvokeAsync<T> overloads are the entry points every confirm site calls. WHAT TO "
            + "CHECK: whether Microsoft.JSInterop renamed them or dropped the parameter named identifier.");
        sinks.Should().Contain(m => m.DeclaringType == typeof(IJSRuntime) && m.Name == "InvokeAsync",
            "IJSRuntime.InvokeAsync<T> is an entry point. WHAT TO CHECK: the same as above, on the interface.");

        // The haystack, asserted before the needle: a walk that sees no interop call reports no offenders.
        report.Calls.Should().NotBeEmpty("the walk found no JS interop call anywhere in the product assembly. WHAT TO "
            + "CHECK: SessionSafetyAnalyzer.Decode and Resolve against this build, and the sink list printed above.");
        foreach (var (type, communityToo) in KnownConfirmSites)
        {
            if (edition == "community" && !communityToo) continue;
            report.Calls.Should().Contain(c => c.Type == type && c.Identifier == "confirm",
                $"known site: {type} asks the browser to confirm() in the {edition} build, and the walk must SEE that "
                + "call before its silence about the others means anything. WHAT TO CHECK: whether the confirm moved "
                + "to another type, whether its identifier stopped being a literal (the walk reads only ldstr values; "
                + "see UNREADABLE in the output), or whether the page left this profile (buildprofile.targets).");
        }

        var offenders = report.Offenders;
        foreach (var o in offenders) _out.WriteLine("OFFENDER " + o);

        // An identifier the walk cannot read is not a pass: it may be "confirm".
        var unreadable = report.Calls.Where(c => c.Identifier == null).ToList();
        unreadable.Should().BeEmpty(
            "these JS interop calls pass an identifier the walk cannot read as a literal (a variable, field or parameter), "
            + "so this census cannot tell whether they ask the browser to confirm(): " + string.Join("; ", unreadable)
            + ". WHAT TO CHECK, for each: pass the identifier as a literal or a const at the call; or, if it is a wrapper "
            + "that can be handed \"confirm\", make the wrapper read the answer as bool, prove it with the wire fake, and "
            + "name it in this class's blind-spot list before exempting it here.");

        offenders.Should().BeEmpty(
            "these calls ask the browser to confirm() or prompt() and read the answer as some type other than bool "
            + "(resp. string), or throw the answer away: " + string.Join("; ", offenders) + ". Through the real circuit "
            + "the answer arrives as JSON and is deserialised to the type argument, so <object> gives a JsonElement, "
            + "which is never a bool, and OK reads as Cancel. WHAT TO CHECK, for each: change the call to "
            + "InvokeAsync<bool>(\"confirm\", ...) and read the result directly, then prove the handler with the wire "
            + "fake Gated/AlertsSessionDeployTargetTests.WireConfirmJs, which answers the way a circuit does.");
    }

    // ── Specimen controls: the analyser's claims, measured on code compiled into this assembly ────────────────

    [Fact]
    public void Specimens_the_analyser_must_flag_are_flagged()
    {
        var report = JsConfirmReadAnalyzer.Analyze(SpecimenTypes());
        foreach (var c in report.Calls) _out.WriteLine("SPECIMEN " + c);

        foreach (var name in new[]
        {
            nameof(Specimens.Offender_confirm_as_object),
            nameof(Specimens.Offender_confirm_as_JsonElement),
            nameof(Specimens.Offender_confirm_as_nullable_bool),
            nameof(Specimens.Offender_confirm_discarded_by_InvokeVoidAsync),
            nameof(Specimens.Offender_prompt_as_object),
            // The interface method, not the extension: IJSRuntime.InvokeAsync<T>(identifier, args).
            nameof(Specimens.Offender_interface_call_as_object),
            // The CancellationToken and TimeSpan overloads: the identifier is found by parameter NAME.
            nameof(Specimens.Offender_cancellation_overload_as_object),
            nameof(Specimens.Offender_timeout_overload_as_object),
            // The identifier copied into a local first: locals carry the literal, so it is still read.
            nameof(Specimens.Offender_identifier_via_local),
            // A const identifier compiles to ldstr at the use, so it is read like a literal.
            nameof(Specimens.Offender_identifier_from_const),
            // Kill Session's old shape, across an await inside an async state machine.
            nameof(Specimens.Offender_async_state_machine_kill_shape),
        })
            report.Offenders.Should().Contain(c => c.Method.EndsWith("." + name, StringComparison.Ordinal),
                $"specimen {name} reads a confirm() or prompt() answer as the wrong type and the analyser must flag it. "
                + "WHAT TO CHECK: the sink list (JsConfirmReadAnalyzer.Sinks), the identifier-by-name lookup, and the "
                + "transfer rule for the shape this specimen uses in JsConfirmReadAnalyzer.Walk.");
    }

    [Fact]
    public void Specimens_the_analyser_must_pass_are_seen_and_passed_and_its_blind_spot_is_reported_unreadable()
    {
        var report = JsConfirmReadAnalyzer.Analyze(SpecimenTypes());
        foreach (var c in report.Calls) _out.WriteLine("SPECIMEN " + c);

        foreach (var name in new[]
        {
            nameof(Specimens.Clean_confirm_as_bool),
            nameof(Specimens.Clean_confirm_as_bool_async),
            nameof(Specimens.Clean_prompt_as_string),
            // Not a dialog at all: other identifiers are outside the rule whatever their type.
            nameof(Specimens.Clean_other_identifier_as_object),
        })
        {
            report.Calls.Should().Contain(c => c.Method.EndsWith("." + name, StringComparison.Ordinal) && c.Identifier != null,
                $"specimen {name} calls a JS interop entry point with a literal identifier, so the walk must SEE and "
                + "READ the call before its silence about it means anything. WHAT TO CHECK: the decoder and the sink list.");
            report.Offenders.Should().NotContain(c => c.Method.EndsWith("." + name, StringComparison.Ordinal),
                $"specimen {name} must not be flagged. WHAT TO CHECK: the type rule in JsConfirmReadAnalyzer.IsOffender.");
        }

        // BLIND SPOT, measured: the identifier arrives as a PARAMETER, so the walk cannot know it is "confirm". It
        // must be REPORTED unreadable (Identifier null), never read as some other identifier and passed.
        var blind = nameof(Specimens.Blind_identifier_from_parameter);
        report.Calls.Should().Contain(c => c.Method.EndsWith("." + blind, StringComparison.Ordinal) && c.Identifier == null,
            $"specimen {blind} passes its identifier in from a parameter and must be reported UNREADABLE. If it is now "
            + "read, the analyser has learned to follow parameters: WHAT TO CHECK is the blind-spot list in this "
            + "class's summary, which would then be stale.");
    }

    // The edition comes from the product's own AssemblyMetadata stamp (ProductBuildProfile), not from a module const
    // (lane bundle-private-tier-gating, 2026-10-27): "PerfReport is on" used to mean "full+private", which a plain full
    // build given -p:SQLTPerfReport=true also satisfied.
    private static string Edition() => ProductBuildProfile.Edition;

    private static IEnumerable<Type> SpecimenTypes()
    {
        var all = new List<Type>();
        void Add(Type t)
        {
            all.Add(t);
            foreach (var n in t.GetNestedTypes(BindingFlags.Public | BindingFlags.NonPublic)) Add(n);
        }
        Add(typeof(Specimens));
        return all;
    }

    /// <summary>Compiled, never run. Each method is one shape the analyser claims to classify.</summary>
    internal static class Specimens
    {
        private const string ConfirmConst = "confirm";

        public static ValueTask<object> Offender_confirm_as_object(IJSRuntime js) => js.InvokeAsync<object>("confirm", "sure?");

        public static ValueTask<JsonElement> Offender_confirm_as_JsonElement(IJSRuntime js) => js.InvokeAsync<JsonElement>("confirm", "sure?");

        public static ValueTask<bool?> Offender_confirm_as_nullable_bool(IJSRuntime js) => js.InvokeAsync<bool?>("confirm", "sure?");

        public static ValueTask Offender_confirm_discarded_by_InvokeVoidAsync(IJSRuntime js) => js.InvokeVoidAsync("confirm", "sure?");

        public static ValueTask<object> Offender_prompt_as_object(IJSRuntime js) => js.InvokeAsync<object>("prompt", "name?");

        public static ValueTask<object> Offender_interface_call_as_object(IJSRuntime js) => js.InvokeAsync<object>("confirm", new object?[] { "sure?" });

        public static ValueTask<object> Offender_cancellation_overload_as_object(IJSRuntime js, CancellationToken ct) =>
            js.InvokeAsync<object>("confirm", ct, new object?[] { "sure?" });

        public static ValueTask<object> Offender_timeout_overload_as_object(IJSRuntime js) =>
            js.InvokeAsync<object>("confirm", TimeSpan.FromSeconds(5), "sure?");

        public static ValueTask<object> Offender_identifier_via_local(IJSRuntime js)
        {
            var identifier = "confirm";
            var question = "sure?";
            return js.InvokeAsync<object>(identifier, question);
        }

        public static ValueTask<object> Offender_identifier_from_const(IJSRuntime js) => js.InvokeAsync<object>(ConfirmConst, "sure?");

        public static async Task<bool> Offender_async_state_machine_kill_shape(IJSRuntime js, int spid)
        {
            await Task.Yield();
            var confirmResult = await js.InvokeAsync<object>("confirm", $"Kill session {spid}?");
            return confirmResult is bool b && b;
        }

        public static ValueTask<bool> Clean_confirm_as_bool(IJSRuntime js) => js.InvokeAsync<bool>("confirm", "sure?");

        public static async Task<bool> Clean_confirm_as_bool_async(IJSRuntime js, int spid)
        {
            await Task.Yield();
            return await js.InvokeAsync<bool>("confirm", $"Kill session {spid}?");
        }

        public static ValueTask<string> Clean_prompt_as_string(IJSRuntime js) => js.InvokeAsync<string>("prompt", "name?");

        public static ValueTask<object> Clean_other_identifier_as_object(IJSRuntime js) => js.InvokeAsync<object>("sqltriage.getThing");

        public static ValueTask<object> Blind_identifier_from_parameter(IJSRuntime js, string identifier) =>
            js.InvokeAsync<object>(identifier, "sure?");
    }
}

/// <summary>
/// Finds every call to a JS interop entry point in compiled IL, with the literal identifier it passes and the type
/// argument it reads the answer as. <see cref="JsConfirmReadAsBoolCensusTests"/> is the census that runs it and pins
/// ZERO offenders; its summary lists what this cannot see. The walk is <see cref="ServerListConnectionAnalyzer"/>'s,
/// on the shared decoder, with a string-literal slot instead of a taint bit: the join of two different literals (or
/// a literal and anything else) is "unknown", so a merged value is never read as either literal.
/// </summary>
internal static class JsConfirmReadAnalyzer
{
    /// <summary>One interop call. <c>Identifier</c> is null when the walk could not read it as a literal.</summary>
    internal sealed record Call(string Method, string Type, string Sink, string? Identifier, Type? TypeArgument, int Offset)
    {
        public override string ToString() =>
            $"{Method} IL_{Offset:X4} -> {Sink}<{(TypeArgument == null ? "void" : TypeArgument.Name)}>("
            + (Identifier == null ? "?unreadable?" : "\"" + Identifier + "\"") + ")";
    }

    internal sealed class Report
    {
        public List<Call> Calls { get; } = new();
        public List<Call> Offenders => Calls.Where(IsOffender).ToList();
        public int MethodsWithIl { get; set; }
    }

    /// <summary>confirm must be read as bool, prompt as string; a void invoke of either throws the answer away.</summary>
    internal static bool IsOffender(Call c) => c.Identifier switch
    {
        "confirm" => c.TypeArgument != typeof(bool),
        "prompt" => c.TypeArgument != typeof(string),
        _ => false,
    };

    internal static string Describe(MethodInfo m) =>
        m.DeclaringType!.Name + "." + m.Name + "(" + string.Join(", ", m.GetParameters().Select(p => p.ParameterType.Name)) + ")";

    /// <summary>
    /// The entry points, by reflection over their declaring types: every <c>InvokeAsync</c> and
    /// <c>InvokeVoidAsync</c> on <see cref="JSRuntimeExtensions"/> and <see cref="IJSRuntime"/> that has a string
    /// parameter NAMED <c>identifier</c>. Matched later by definition token, so a rename drops the sink and the
    /// census's sink assertions go red rather than the walk going quiet.
    /// </summary>
    internal static IReadOnlyList<MethodInfo> Sinks()
    {
        var sinks = new List<MethodInfo>();
        foreach (var t in new[] { typeof(JSRuntimeExtensions), typeof(IJSRuntime) })
            foreach (var m in t.GetMethods(BindingFlags.Public | BindingFlags.Static | BindingFlags.Instance | BindingFlags.DeclaredOnly))
            {
                if (m.Name != "InvokeAsync" && m.Name != "InvokeVoidAsync") continue;
                if (m.GetParameters().Any(p => p.Name == "identifier" && p.ParameterType == typeof(string))) sinks.Add(m);
            }
        return sinks;
    }

    internal static Report Analyze(IEnumerable<Type> types)
    {
        var sinkByToken = Sinks().ToDictionary(s => (s.Module, s.MetadataToken));
        var report = new Report();
        foreach (var t in types.Distinct())
            foreach (var m in DeclaredMethods(t))
            {
                MethodBody? body;
                byte[]? il;
                try { body = m.GetMethodBody(); il = body?.GetILAsByteArray(); } catch { continue; }
                if (body == null || il == null || il.Length == 0) continue;
                report.MethodsWithIl++;
                Walk(m, il, SessionSafetyAnalyzer.Decode(il), body, sinkByToken, report);
            }
        return report;
    }

    // The abstract state at one instruction: each stack slot, local and argument holds the string literal it is
    // known to carry, or null for "not a known literal".
    private sealed class State
    {
        public List<string?> Stack = new();
        public string?[] Locals = Array.Empty<string?>();
        public string?[] Args = Array.Empty<string?>();

        public State Copy() => new() { Stack = new List<string?>(Stack), Locals = (string?[])Locals.Clone(), Args = (string?[])Args.Clone() };

        private static bool JoinSlot(ref string? mine, string? theirs)
        {
            if (mine == null || string.Equals(mine, theirs, StringComparison.Ordinal)) return false;
            mine = null;
            return true;
        }

        /// <summary>Joins <paramref name="o"/> into this state; true when anything changed.</summary>
        public bool Join(State o)
        {
            bool changed = false;
            int n = Math.Min(Stack.Count, o.Stack.Count);
            for (int k = 1; k <= n; k++)
            {
                var v = Stack[^k];
                if (JoinSlot(ref v, o.Stack[^k])) { Stack[^k] = v; changed = true; }
            }
            for (int k = 0; k < Locals.Length && k < o.Locals.Length; k++) changed |= JoinSlot(ref Locals[k], o.Locals[k]);
            for (int k = 0; k < Args.Length && k < o.Args.Length; k++) changed |= JoinSlot(ref Args[k], o.Args[k]);
            return changed;
        }
    }

    private static void Walk(MethodBase m, byte[] il, List<SessionSafetyAnalyzer.Instr> ins, MethodBody body,
        Dictionary<(Module, int), MethodInfo> sinkByToken, Report report)
    {
        if (ins.Count == 0) return;
        var mod = m.Module;
        var index = new Dictionary<int, int>(ins.Count);
        for (int i = 0; i < ins.Count; i++) index[ins[i].Offset] = i;

        int locals;
        try { locals = body.LocalVariables.Count; } catch { locals = 0; }
        int args = m.GetParameters().Length + (m.IsStatic ? 0 : 1);

        var states = new State?[ins.Count];
        var work = new Stack<int>();
        void Reach(int offset, State s)
        {
            if (!index.TryGetValue(offset, out var i)) return;
            if (states[i] == null) { states[i] = s.Copy(); work.Push(i); }
            else if (states[i]!.Join(s)) work.Push(i);
        }
        State Fresh(bool exceptionOnStack)
        {
            var s = new State { Locals = new string?[locals], Args = new string?[args] };
            if (exceptionOnStack) s.Stack.Add(null);
            return s;
        }

        Reach(0, Fresh(false));
        try
        {
            foreach (var c in body.ExceptionHandlingClauses)
            {
                if (c.Flags == ExceptionHandlingClauseOptions.Filter) Reach(c.FilterOffset, Fresh(true));
                bool catches = c.Flags == ExceptionHandlingClauseOptions.Clause || c.Flags == ExceptionHandlingClauseOptions.Filter;
                Reach(c.HandlerOffset, Fresh(catches));
            }
        }
        catch { /* a body whose clauses cannot be read is walked from its entry only */ }

        // Keyed by offset and joined, because the worklist can visit one call more than once.
        var observed = new Dictionary<int, Call>();

        while (work.Count > 0)
        {
            int i = work.Pop();
            var x = ins[i];
            var op = x.Op;
            var s = states[i]!.Copy();
            var st = s.Stack;

            string? Pop()
            {
                if (st.Count == 0) return null;
                var v = st[^1];
                st.RemoveAt(st.Count - 1);
                return v;
            }
            string? Local(int k) => k >= 0 && k < s.Locals.Length ? s.Locals[k] : null;
            void SetLocal(int k, string? v) { if (k >= 0 && k < s.Locals.Length) s.Locals[k] = v; }
            string? Arg(int k) => k >= 0 && k < s.Args.Length ? s.Args[k] : null;

            if (op == OpCodes.Ldstr)
            {
                string? lit;
                try { lit = mod.ResolveString(x.Token); } catch { lit = null; }
                st.Add(lit);
            }
            else if (op == OpCodes.Ldarg_0) st.Add(Arg(0));
            else if (op == OpCodes.Ldarg_1) st.Add(Arg(1));
            else if (op == OpCodes.Ldarg_2) st.Add(Arg(2));
            else if (op == OpCodes.Ldarg_3) st.Add(Arg(3));
            else if (op == OpCodes.Ldarg || op == OpCodes.Ldarg_S) st.Add(Arg(x.Operand));
            else if (op == OpCodes.Ldarga || op == OpCodes.Ldarga_S) st.Add(null);
            else if (op == OpCodes.Starg || op == OpCodes.Starg_S) { var v = Pop(); if (x.Operand < s.Args.Length) s.Args[x.Operand] = v; }
            else if (op == OpCodes.Ldloc_0) st.Add(Local(0));
            else if (op == OpCodes.Ldloc_1) st.Add(Local(1));
            else if (op == OpCodes.Ldloc_2) st.Add(Local(2));
            else if (op == OpCodes.Ldloc_3) st.Add(Local(3));
            else if (op == OpCodes.Ldloc || op == OpCodes.Ldloc_S) st.Add(Local(x.Operand));
            else if (op == OpCodes.Ldloca || op == OpCodes.Ldloca_S) { SetLocal(x.Operand, null); st.Add(null); }
            else if (op == OpCodes.Stloc_0) SetLocal(0, Pop());
            else if (op == OpCodes.Stloc_1) SetLocal(1, Pop());
            else if (op == OpCodes.Stloc_2) SetLocal(2, Pop());
            else if (op == OpCodes.Stloc_3) SetLocal(3, Pop());
            else if (op == OpCodes.Stloc || op == OpCodes.Stloc_S) SetLocal(x.Operand, Pop());
            else if (op == OpCodes.Dup) { var v = Pop(); st.Add(v); st.Add(v); }
            else if (op == OpCodes.Castclass || op == OpCodes.Isinst) { var v = Pop(); st.Add(v); }
            else if (op == OpCodes.Call || op == OpCodes.Callvirt || op == OpCodes.Newobj)
            {
                var called = SessionSafetyAnalyzer.Resolve(mod, x.Token, m);
                if (called == null) st.Clear();
                else
                {
                    bool hasThis = op != OpCodes.Newobj && !called.IsStatic;
                    var ps = called.GetParameters();
                    int n = ps.Length + (hasThis ? 1 : 0);
                    var argv = new string?[n];
                    for (int k = n - 1; k >= 0; k--) argv[k] = Pop();

                    var def = called is MethodInfo gm && gm.IsGenericMethod && !gm.IsGenericMethodDefinition
                        ? gm.GetGenericMethodDefinition() : called;
                    if (sinkByToken.TryGetValue((def.Module, def.MetadataToken), out var sink))
                    {
                        var idParam = sink.GetParameters().First(p => p.Name == "identifier");
                        int at = (hasThis ? 1 : 0) + idParam.Position;
                        var identifier = at < argv.Length ? argv[at] : null;
                        Type? typeArg = called is MethodInfo ci && ci.IsGenericMethod ? ci.GetGenericArguments()[0] : null;
                        var call = new Call(Root(m.DeclaringType!) + "." + OriginName(m), Root(m.DeclaringType!),
                            sink.DeclaringType!.Name + "." + sink.Name, identifier, typeArg, x.Offset);
                        observed[x.Offset] = observed.TryGetValue(x.Offset, out var prior)
                            && !string.Equals(prior.Identifier, identifier, StringComparison.Ordinal)
                            ? call with { Identifier = null } : call;
                    }

                    if (op == OpCodes.Newobj) st.Add(null);
                    else if (called is MethodInfo mi && mi.ReturnType != typeof(void)) st.Add(null);
                }
            }
            else if (op == OpCodes.Calli) st.Clear();   // signature not resolved here: forget the stack, do not invent
            else if (op == OpCodes.Leave || op == OpCodes.Leave_S) st.Clear();
            else
            {
                for (int k = PopCount(op); k > 0; k--) Pop();
                for (int k = PushCount(op); k > 0; k--) st.Add(null);
            }

            var flow = op.FlowControl;
            if (flow == FlowControl.Branch || flow == FlowControl.Cond_Branch)
                foreach (var target in Targets(il, x)) Reach(target, s);
            if (flow != FlowControl.Branch && flow != FlowControl.Return && flow != FlowControl.Throw
                && op != OpCodes.Jmp && i + 1 < ins.Count)
                Reach(ins[i + 1].Offset, s);
        }

        foreach (var (_, c) in observed.OrderBy(kv => kv.Key)) report.Calls.Add(c);
    }

    /// <summary>Branch targets, read from the raw IL because the shared decoder keeps no operand for them.</summary>
    private static IEnumerable<int> Targets(byte[] il, SessionSafetyAnalyzer.Instr x)
    {
        switch (x.Op.OperandType)
        {
            case OperandType.ShortInlineBrTarget:
                yield return x.Next + (sbyte)il[x.Next - 1];
                break;
            case OperandType.InlineBrTarget:
                yield return x.Next + BitConverter.ToInt32(il, x.Next - 4);
                break;
            case OperandType.InlineSwitch:
                int n = BitConverter.ToInt32(il, x.Offset + 1);
                for (int k = 0; k < n; k++) yield return x.Next + BitConverter.ToInt32(il, x.Offset + 5 + 4 * k);
                break;
        }
    }

    // Stack arithmetic from OpCode.StackBehaviour*, as ServerListConnectionAnalyzer does; call-shaped opcodes are
    // handled above where the callee is resolved.
    private static int PopCount(OpCode op) => op.StackBehaviourPop switch
    {
        StackBehaviour.Pop0 => 0,
        StackBehaviour.Pop1 or StackBehaviour.Popi or StackBehaviour.Popref => 1,
        StackBehaviour.Pop1_pop1 or StackBehaviour.Popi_pop1 or StackBehaviour.Popi_popi
            or StackBehaviour.Popi_popi8 or StackBehaviour.Popi_popr4 or StackBehaviour.Popi_popr8
            or StackBehaviour.Popref_pop1 or StackBehaviour.Popref_popi => 2,
        StackBehaviour.Popi_popi_popi or StackBehaviour.Popref_popi_popi
            or StackBehaviour.Popref_popi_popi8 or StackBehaviour.Popref_popi_popr4
            or StackBehaviour.Popref_popi_popr8 or StackBehaviour.Popref_popi_popref => 3,
        _ => 0,
    };

    private static int PushCount(OpCode op) => op.StackBehaviourPush switch
    {
        StackBehaviour.Push0 => 0,
        StackBehaviour.Push1 or StackBehaviour.Pushi or StackBehaviour.Pushi8
            or StackBehaviour.Pushr4 or StackBehaviour.Pushr8 or StackBehaviour.Pushref => 1,
        StackBehaviour.Push1_push1 => 2,
        _ => 0,
    };

    private static IEnumerable<MethodBase> DeclaredMethods(Type t)
    {
        const BindingFlags F = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance
                             | BindingFlags.Static | BindingFlags.DeclaredOnly;
        MethodBase[] ms, cs;
        try { ms = t.GetMethods(F); } catch { ms = Array.Empty<MethodBase>(); }
        try { cs = t.GetConstructors(F); } catch { cs = Array.Empty<MethodBase>(); }
        return ms.Concat(cs);
    }

    // The outermost declaring type's full name with any generic arity stripped, so a state machine or a lambda
    // closure is reported as the component that declares it.
    private static string Root(Type t)
    {
        var cur = t;
        while (cur.DeclaringType != null) cur = cur.DeclaringType;
        var name = cur.FullName ?? cur.Name;
        int tick = name.IndexOf('`');
        return tick < 0 ? name : name.Substring(0, tick);
    }

    // The authored method name behind an async state machine or a lambda. Same rule as SessionSafetyAnalyzer.OriginName.
    private static string OriginName(MethodBase m)
    {
        var found = Unmangle(m.Name);
        if (found != null) return found;
        for (var t = m.DeclaringType; t != null; t = t.DeclaringType)
        {
            found = Unmangle(t.Name);
            if (found != null) return found;
        }
        return m.Name;
    }

    private static string? Unmangle(string name)
    {
        int i = 0;
        while (i < name.Length && name[i] == '<') i++;
        if (i == 0) return null;
        int end = name.IndexOf('>', i);
        if (end <= i) return null;
        return name.Substring(i, end - i);
    }
}
