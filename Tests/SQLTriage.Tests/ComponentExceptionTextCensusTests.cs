/* In the name of God, the Merciful, the Compassionate */

#nullable enable

// ── INV-LE census (lane bundle-lan-error-text, 2026-10-26) ─────────────────────────────────────────────────────────
//
// INV-LE: no text read from an exception inside a method of a Razor component reaches a toast, a field, a property, a
// collection, JS interop, a callback or markup, except through SafeErrorText (Data/Services/SafeErrorText.cs). A LAN
// caller sees a FixHint or a sentence with a log reference; the raw text goes to the log.
//
// STRUCTURE, not characters. The population is every declared method of every type in the PRODUCT assembly whose
// OUTERMOST declaring type (SessionSafetyAnalyzer.Root) derives from ComponentBase, so closures, render fragments and
// async state machines count as part of the component that declares them. Each method's IL is decoded with the shared
// decoder (I1ConfigStoreAnalyzer.Decode/Resolve) and RESOLVED call targets are matched:
//   * a call to get_Message, ToString, get_StackTrace, get_InnerException, GetBaseException or get_Data declared on a
//     type assignable to System.Exception;
//   * a callvirt Object::ToString whose receiver has an Exception static type (the compiler binds ex.ToString() to the
//     original declaration, Object::ToString), including the ex?.ToString() shape (dup / brtrue to the call);
//   * DefaultInterpolatedStringHandler.AppendFormatted<T> with T assignable to Exception ($"{ex}"), or with T = object
//     where an Exception-typed value is loaded since the previous call ($"{(object)ex}", fix round 2, R2-7);
//   * string.Format / string.Concat / string.Join / StringBuilder.Append(Format) / TextWriter.Write(Line) /
//     Convert.ToString with an object parameter, where an Exception-typed value (or an array or sequence of
//     exceptions) is loaded since the previous call, and string.Join<T> with T an exception (R2-7);
//   * SasRedactor.Describe(ex), which returns the exception's message.
// The exception OBJECT handed to a logger is allowed (it reaches the log, not a person).
//
// Exempt: an allow-list of owner methods, each with its reason (Allowed below). SafeErrorText itself is not a
// component, so it is outside the population.
//
// Residual, declared: text a Data service builds from an exception and RETURNS (a result object, an API body, an audit
// row) is NOT seen: queue item handled-exception-text-in-results-and-api. Shapes the IL cannot show and this census
// does NOT see (R2-7, declared): a `dynamic` receiver (the call goes through the runtime binder), and a SqlError's
// Message (ex.Errors[i].Message, not an Exception member). A grep of Pages/ and Components/ on 2026-10-27 at the
// fix-round-2 base (ec3e0369) found neither shape in a component (the only "dynamic" hits are prose).
//
// Pins no number: every assertion is a presence or an emptiness (its [PinsNoProductNumber] mark says so, read by ProductCountGuardCensusTests).

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using System.Text;
using FluentAssertions;
using Microsoft.AspNetCore.Components;
using SQLTriage.Data.Services;
using Xunit;
using Xunit.Abstractions;

namespace SQLTriage.Tests
{
    // Lane bundle-lan-error-text (2026-10-26, INV-LE): the IL censuses of exception text in components and channel bodies.
    [PinsNoProductNumber("pins no number: asserts an EMPTINESS (component methods reading exception text outside the allow-list) and PRESENCES "
        + "(the population is non-empty, the Servers page is in it, each specimen shape is flagged, the good specimen is clean); "
        + "the sites it prints are information.")]
    public sealed class ComponentExceptionTextCensusTests
    {
        private readonly ITestOutputHelper _out;
        public ComponentExceptionTextCensusTests(ITestOutputHelper output) => _out = output;

        private static Assembly Product => typeof(SafeErrorText).Assembly;

        /// <summary>Owner methods allowed to read exception text, each with its reason. Keys are "Type.Method" after folding.</summary>
        internal static readonly Dictionary<string, string> Allowed = new(StringComparer.Ordinal)
        {
            ["SQLTriage.Components.Layout.MainLayout.BuildRenderTree"] =
                "the page ErrorBoundary's ErrorContent prints ex.ToString() only inside @if (ShowsTechnicalDetails), the "
                + "desktop window (INV-8e); guard MainLayoutErrorBoundaryTests",
            ["SQLTriage.Components.Layout.MainLayout.LogErrorToConsole"] =
                "the WebView2 console mirror; its only caller, TrackError, calls it only when ShowsTechnicalDetails (INV-8e); "
                + "the fallback hands ex.ToString() to ILogger only; guard MainLayoutErrorBoundaryTests",
        };

        [Fact]
        public void No_component_method_reads_exception_text_outside_SafeErrorText()
        {
            var types = I1ConfigStoreAnalyzer.TypesOf(Product).Where(t => t != null).ToList();
            var population = types.Where(IsComponentType).ToList();
            population.Should().NotBeEmpty("the census must see the product's Razor components, or its silence means nothing");

            var sites = ExceptionTextIl.Sites(population);
            foreach (var s in sites) _out.WriteLine(s.ToString());

            // Liveness: a page known to log an exception object is seen (the walk reads component IL at all).
            population.Should().Contain(t => t.FullName == "SQLTriage.Pages.Servers", "the Servers page is a component");

            var unused = Allowed.Keys.Where(k => !sites.Any(s => s.Owner == k)).ToList();
            foreach (var k in unused) _out.WriteLine("allow-list entry with no site (information): " + k);

            var offenders = sites.Where(s => !Allowed.ContainsKey(s.Owner)).Select(s => s.ToString()).ToList();
            offenders.Should().BeEmpty("these component methods read exception text themselves, so a LAN caller can see a "
                + "raw message, stack or inner exception: " + string.Join(" | ", offenders)
                + ". WHAT TO CHECK: show SafeErrorText.For(ex, UserState, Logger) (or ForOwnQuery for the caller's own "
                + "batch), toast with Toast.ShowError(title, ex), and log with Logger.LogX(ex, ...), never ex.Message.");
        }

        [Fact]
        public void Specimens_prove_the_detector_sees_each_shape()
        {
            string S(string name) => typeof(CensusSpecimens.BadComponent).FullName + "." + name;
            var bad = ExceptionTextIl.Sites(new[] { typeof(CensusSpecimens.BadComponent) }.Concat(typeof(CensusSpecimens.BadComponent).GetNestedTypes(BindingFlags.NonPublic | BindingFlags.Public)).ToList())
                .Select(s => s.Owner).Distinct().ToList();
            foreach (var b in bad) _out.WriteLine("seen: " + b);
            foreach (var name in new[] { "ReadsMessage", "ReadsMessageAsync", "CallsToString", "CallsToStringConditional",
                         "Interpolates", "FormatsObject", "ReadsInner", "Describes", "InClosure",
                         "ConvertsToString", "UpcastsThenToString", "InterpolatesUpcast", "JoinsExceptions", "JoinsExceptionArray" })
                bad.Should().Contain(S(name), $"specimen {name} reads exception text and must be flagged");

            var good = ExceptionTextIl.Sites(new[] { typeof(CensusSpecimens.GoodComponent) }.Concat(typeof(CensusSpecimens.GoodComponent).GetNestedTypes(BindingFlags.NonPublic | BindingFlags.Public)).ToList());
            good.Select(s => s.ToString()).Should().BeEmpty("the good specimen uses SafeErrorText and logs the exception object only");

            IsComponentType(typeof(CensusSpecimens.BadComponent)).Should().BeTrue();
            IsComponentType(typeof(CensusSpecimens.BadComponent).GetNestedTypes(BindingFlags.NonPublic).First()).Should().BeTrue(
                "a nested compiler-generated type folds into its component by SessionSafetyAnalyzer.Root");
        }

        internal static bool IsComponentType(Type t)
        {
            try { return typeof(ComponentBase).IsAssignableFrom(SessionSafetyAnalyzer.Root(t)); }
            catch { return false; }
        }
    }

    /// <summary>
    /// IL reading shared by the INV-LE and INV-RA censuses (ComponentExceptionTextCensusTests, ChannelBodyCensusTests,
    /// DataExceptionTextCensusTests): the READS (TextReads) and the ONE sink walk (FollowRead).
    /// </summary>
    internal static class ExceptionTextIl
    {
        internal sealed record Site(string Owner, string Method, int Offset, string What)
        {
            public override string ToString() => $"{Owner} [{Method} IL_{Offset:X4}] {What}";
        }

        private static readonly HashSet<string> TextMembers = new(StringComparer.Ordinal)
        {
            "get_Message", "ToString", "get_StackTrace", "get_InnerException", "GetBaseException", "get_Data",
        };

        internal static Dictionary<Type, MethodBase> Machines(IEnumerable<Type> types)
        {
            var machines = new Dictionary<Type, MethodBase>();
            foreach (var t in types)
                foreach (var m in I1ConfigStoreAnalyzer.DeclaredMethods(t))
                {
                    try
                    {
                        if (m.GetCustomAttribute<AsyncStateMachineAttribute>()?.StateMachineType is { } a) machines[a] = m;
                        if (m.GetCustomAttribute<IteratorStateMachineAttribute>()?.StateMachineType is { } i) machines[i] = m;
                    }
                    catch { /* an attribute that does not load is not a state machine we can fold */ }
                }
            return machines;
        }

        internal static string OwnerKey(MethodBase m, IReadOnlyDictionary<Type, MethodBase> machines)
        {
            var owner = CredentialProtectionCallerCensusTests.Census.OwnerOf(m, machines);
            var t = owner.DeclaringType;
            while (t != null && t.DeclaringType != null && t.IsDefined(typeof(CompilerGeneratedAttribute), false)) t = t.DeclaringType;
            return (t?.FullName ?? "?") + "." + owner.Name;
        }

        internal static bool IsException(Type? t) => t != null && typeof(Exception).IsAssignableFrom(t);

        /// <summary>An exception, an array of exceptions, or a generic sequence of exceptions (string.Join(",", exceptions)).</summary>
        internal static bool CarriesException(Type? t) =>
            IsException(t)
            || (t is { IsArray: true } && IsException(t.GetElementType()))
            || (t is { IsGenericType: true } && t.GetGenericArguments().Any(IsException)
                && typeof(System.Collections.IEnumerable).IsAssignableFrom(t));

        internal static List<Site> Sites(IReadOnlyCollection<Type> types)
        {
            var machines = Machines(types);
            var list = new List<Site>();
            foreach (var t in types)
                foreach (var m in I1ConfigStoreAnalyzer.DeclaredMethods(t))
                    foreach (var (offset, what) in TextReads(m))
                        list.Add(new Site(OwnerKey(m, machines), (m.DeclaringType?.Name ?? "?") + "::" + m.Name, offset, what));
            return list;
        }

        /// <summary>Every exception-text read in one method body, with its IL offset.</summary>
        internal static IEnumerable<(int Offset, string What)> TextReads(MethodBase m)
        {
            var il = I1ConfigStoreAnalyzer.IlOf(m);
            if (il == null || il.Length == 0) yield break;
            var code = I1ConfigStoreAnalyzer.Decode(il);
            var lastCall = -1;
            for (var i = 0; i < code.Count; i++)
            {
                var x = code[i];
                if (x.Op != OpCodes.Call && x.Op != OpCodes.Callvirt && x.Op != OpCodes.Newobj) continue;
                var called = I1ConfigStoreAnalyzer.Resolve(m.Module, x.Token, m);
                var since = lastCall;
                lastCall = i;
                if (called == null) continue;
                var dt = called.DeclaringType;

                if (TextMembers.Contains(called.Name) && IsException(dt))
                { yield return (x.Offset, dt!.Name + "." + called.Name); continue; }

                if (called.Name == "ToString" && dt == typeof(object) && called.GetParameters().Length == 0
                    && IsException(ReceiverType(m, il, code, i)))
                { yield return (x.Offset, "Object.ToString on an exception"); continue; }

                if (dt == typeof(SasRedactor) && called.Name == nameof(SasRedactor.Describe))
                { yield return (x.Offset, "SasRedactor.Describe(ex)"); continue; }

                if (called is MethodInfo { IsGenericMethod: true } gm && called.Name.StartsWith("AppendFormatted", StringComparison.Ordinal)
                    && (gm.GetGenericArguments().Any(IsException)
                        || (gm.GetGenericArguments().Any(a => a == typeof(object)) && LoadsExceptionBetween(m, il, code, since + 1, i))))
                { yield return (x.Offset, "interpolated exception object"); continue; }

                if (called is MethodInfo { IsGenericMethod: true } gj && dt == typeof(string) && called.Name == "Join"
                    && gj.GetGenericArguments().Any(IsException))
                { yield return (x.Offset, "string.Join over exceptions"); continue; }

                if (IsObjectFormatter(called) && LoadsExceptionBetween(m, il, code, since + 1, i))
                { yield return (x.Offset, dt?.Name + "." + called.Name + " with an exception object"); continue; }
            }
        }

        private static bool IsObjectFormatter(MethodBase called)
        {
            var dt = called.DeclaringType;
            if (dt == null) return false;
            var takesObject = called.GetParameters().Any(p => p.ParameterType == typeof(object) || p.ParameterType == typeof(object[]));
            if (!takesObject) return false;
            if (dt == typeof(string)) return called.Name is "Format" or "Concat" or "Join";
            if (dt == typeof(StringBuilder)) return called.Name is "Append" or "AppendFormat" or "AppendLine" or "Insert";
            if (typeof(TextWriter).IsAssignableFrom(dt) || dt == typeof(Console)) return called.Name is "Write" or "WriteLine";
            if (dt == typeof(Convert)) return called.Name == "ToString";
            return false;
        }

        private static bool LoadsExceptionBetween(MethodBase m, byte[] il, List<I1ConfigStoreAnalyzer.Instr> code, int from, int to)
        {
            for (var k = Math.Max(0, from); k < to; k++)
                if (CarriesException(LoadedType(m, il, code, k))) return true;
            return false;
        }

        /// <summary>The static type of the value the instruction before <paramref name="i"/> leaves on the stack (the receiver of a no-argument call).</summary>
        internal static Type? ReceiverType(MethodBase m, byte[] il, List<I1ConfigStoreAnalyzer.Instr> code, int i)
        {
            if (i == 0) return null;
            var direct = LoadedType(m, il, code, i - 1);
            if (direct != null) return direct;
            // ex?.ToString(): ldloc ex; dup; brtrue(.s) CALL; pop; ldnull; br END; CALL: callvirt Object::ToString
            var target = code[i].Offset;
            for (var k = 1; k < code.Count; k++)
            {
                var b = code[k];
                if ((b.Op == OpCodes.Brtrue || b.Op == OpCodes.Brtrue_S) && b.Targets.Contains(target) && code[k - 1].Op == OpCodes.Dup && k >= 2)
                {
                    var t = LoadedType(m, il, code, k - 2);
                    if (t != null) return t;
                }
            }
            return null;
        }

        /// <summary>The static type an instruction pushes, for loads, calls and casts; null when unknown.</summary>
        internal static Type? LoadedType(MethodBase m, byte[] il, List<I1ConfigStoreAnalyzer.Instr> code, int k)
        {
            var x = code[k];
            var op = x.Op;
            try
            {
                if (op == OpCodes.Dup && k > 0) return LoadedType(m, il, code, k - 1);
                int? local = op == OpCodes.Ldloc_0 ? 0 : op == OpCodes.Ldloc_1 ? 1 : op == OpCodes.Ldloc_2 ? 2 : op == OpCodes.Ldloc_3 ? 3
                    : op == OpCodes.Ldloc_S ? il[x.Offset + 1] : op == OpCodes.Ldloc ? BitConverter.ToUInt16(il, x.Offset + 2) : null;
                if (local is int li)
                {
                    var locals = m.GetMethodBody()?.LocalVariables;
                    return locals != null && li < locals.Count ? locals[li].LocalType : null;
                }
                int? arg = op == OpCodes.Ldarg_0 ? 0 : op == OpCodes.Ldarg_1 ? 1 : op == OpCodes.Ldarg_2 ? 2 : op == OpCodes.Ldarg_3 ? 3
                    : op == OpCodes.Ldarg_S ? il[x.Offset + 1] : op == OpCodes.Ldarg ? BitConverter.ToUInt16(il, x.Offset + 2) : null;
                if (arg is int ai)
                {
                    if (!m.IsStatic) { if (ai == 0) return m.DeclaringType; ai--; }
                    var ps = m.GetParameters();
                    return ai < ps.Length ? ps[ai].ParameterType : null;
                }
                if (op == OpCodes.Ldfld || op == OpCodes.Ldsfld)
                    return ResolveField(m, x.Token)?.FieldType;
                if (op == OpCodes.Call || op == OpCodes.Callvirt)
                    return (I1ConfigStoreAnalyzer.Resolve(m.Module, x.Token, m) as MethodInfo)?.ReturnType;
                if (op == OpCodes.Castclass || op == OpCodes.Isinst || op == OpCodes.Unbox_Any)
                    return ResolveType(m, x.Token);
            }
            catch { /* an operand that does not resolve is unknown, not an exception */ }
            return null;
        }

        //
        // ONE walker, shared by DataExceptionTextCensusTests (every exception-text read in a non-component method) and
        // ChannelBodyCensusTests (every channel response body). It follows the value a read leaves on the stack, over the
        // control-flow graph, to every place it is CONSUMED:
        //   * stack traffic is sized exactly (AuthoredRefusalCensusTests.StackOf), so the consumer is the instruction that
        //     pops the value, not merely the next call;
        //   * a local that receives the value is tracked path by path (a later store of something else releases it); a
        //     field of a COMPILER-GENERATED type (a hoisted local of an async state machine or a closure) is followed
        //     wherever it is loaded in the declaring type's family (Root and every nested type);
        //   * string builders are TRANSPARENT and the walk continues with their result: string.Concat/Format/Join and any
        //     string member returning a string (Trim, Replace, Substring), SasRedactor.Redact, LogAnon.S, StringBuilder
        //     (the builder that received the text is tracked too), and an interpolation handler (the handler LOCAL is
        //     tracked from AppendFormatted to its ToStringAndClear and on from there);
        //   * ALLOWED sinks: a Microsoft.Extensions.Logging or Serilog call; a SafeErrorText composer (Composers); a
        //     classifier (a bool or int answer from string, Regex, Enumerable, MemoryExtensions or char, a product static
        //     "Is*" method returning bool, a compare or a conditional branch); JsonDocument.Parse; a new exception (a
        //     rethrow-wrap: its catcher's read is a site of its own); a discard (pop);
        //   * ChannelErrorText.Body is transparent but its result may reach ONLY a logger (R2-2, kept);
        //   * anything else is an OFFENDER: a store into a field, a static, an array the walk cannot follow, a parameter
        //     or through a reference; a return; a throw; a new object; any other call.
        // It FAILS CLOSED: an unresolved call, an unknown stack effect while the value is on the stack, a builder or
        // handler whose slot cannot be found, or a walk past MaxSteps is an offender.
        // Declared blind spots: an exception OBJECT handed on (get_InnerException, GetBaseException, get_Data and the
        // exception itself) is not followed, because its own text reads are sites of their own wherever they happen; a
        // reused interpolation-handler local stays tracked after its next constructor (over-reports, never under); a
        // value stored into an array that was loaded from a local (not the compiler's newarr/dup shape) is followed
        // through that local only; exception filters and handler entry are not edges of the walk.

        internal sealed record Sink(bool Allowed, string Use);

        /// <summary>SafeErrorText members that compose user-safe text from what they are given (ToStore and ForStored are not).</summary>
        internal static readonly HashSet<string> Composers = new(StringComparer.Ordinal)
        {
            "For", "ForResult", "ForSharedStore", "DetailFor", "ForOwnQuery", "ForPersisted", "ForExport", "ForExportMessage",
            "Compose", "ComposeText", "IsComposed", "IsHouseSentence",
        };

        private const int MaxSteps = 50_000;
        private const string BodyPrefix = "ChannelErrorText.Body -> ";

        private sealed class WalkContext
        {
            internal readonly List<Sink> Sinks = new();
            internal readonly HashSet<string> Seen = new(StringComparer.Ordinal);
            internal readonly HashSet<(FieldInfo Field, bool BodyOnly)> FieldsFollowed = new();
            internal int Steps;
            internal void Add(bool allowed, string use) => Sinks.Add(new Sink(allowed, use));
        }

        private sealed class Body
        {
            internal readonly MethodBase M; internal readonly byte[] Il; internal readonly List<I1ConfigStoreAnalyzer.Instr> Code;
            internal readonly Dictionary<int, int> At = new();
            internal Body(MethodBase m, byte[] il, List<I1ConfigStoreAnalyzer.Instr> code)
            {
                M = m; Il = il; Code = code;
                for (var i = 0; i < code.Count; i++) At[code[i].Offset] = i;
            }
        }

        /// <summary>
        /// Every sink the value produced by the read at <paramref name="read"/> (a call: a text read, an
        /// AppendFormatted of an exception, a builder append, or an awaited string) reaches.
        /// </summary>
        internal static List<Sink> FollowRead(MethodBase m, byte[] il, List<I1ConfigStoreAnalyzer.Instr> code, int read)
        {
            var ctx = new WalkContext();
            var body = new Body(m, il, code);
            var x = code[read];
            var c = I1ConfigStoreAnalyzer.Resolve(m.Module, x.Token, m);
            if (c == null) { ctx.Add(false, "unresolved read"); return ctx.Sinks; }
            var ret = (c as MethodInfo)?.ReturnType;
            var dt = c.DeclaringType;
            var copies = new List<(int D, bool L)>();
            var locals = new Dictionary<int, bool>();
            if (ret == typeof(string))
                copies.Add((0, false));
            else if (dt == typeof(StringBuilder))
            {
                if (ret == typeof(StringBuilder)) copies.Add((0, false));
                if (!TaintReceiver(ctx, body, read, c, false, locals, handler: false)) return ctx.Sinks;
            }
            else if (dt != null && dt.Name.EndsWith("InterpolatedStringHandler", StringComparison.Ordinal))
            {
                if (!TaintReceiver(ctx, body, read, c, false, locals, handler: true)) return ctx.Sinks;
            }
            else if (ret != null && (IsException(ret) || typeof(System.Collections.IDictionary).IsAssignableFrom(ret)))
            {
                ctx.Add(true, "the exception object, not text (its own text reads are sites of their own)");
                return ctx.Sinks;
            }
            else
            {
                ctx.Add(false, "written by " + (dt?.Name ?? "?") + "." + c.Name);
                return ctx.Sinks;
            }
            Run(ctx, body, read + 1, copies, locals);
            return ctx.Sinks;
        }

        private static void Run(WalkContext ctx, Body b, int startPc, List<(int D, bool L)> startCopies, Dictionary<int, bool> startLocals)
        {
            var work = new Stack<(int Pc, List<(int D, bool L)> Copies, Dictionary<int, bool> Locals)>();
            work.Push((startPc, startCopies, startLocals));
            var code = b.Code;
            while (work.Count > 0)
            {
                var (pc, copies, locals) = work.Pop();
                while (pc >= 0 && pc < code.Count && (copies.Count > 0 || locals.Count > 0))
                {
                    var key = b.M.MetadataToken + "|" + b.M.Module.Name + "|" + pc + "|"
                        + string.Join(",", copies.OrderBy(c => c.D).Select(c => c.D + (c.L ? "L" : "")))
                        + "|" + string.Join(",", locals.OrderBy(l => l.Key).Select(l => l.Key + (l.Value ? "L" : "")));
                    if (!ctx.Seen.Add(key)) break;
                    if (++ctx.Steps > MaxSteps) { ctx.Add(false, "the walk did not finish within " + MaxSteps + " steps"); return; }
                    var x = code[pc];
                    var op = x.Op;

                    // Loads of a tracked local push a copy (ldloc and ldloca alike).
                    var loaded = LocalLoaded(b.Il, x) ?? LocalAddressed(b.Il, x);
                    if (loaded is int ll)
                    {
                        var next = copies.Select(c => (c.D + 1, c.L)).ToList();
                        if (locals.TryGetValue(ll, out var lf)) next.Add((0, lf));
                        copies = next; pc++; continue;
                    }
                    if (LocalStored(b.Il, x) is int sl)
                    {
                        var top = copies.Where(c => c.D == 0).ToList();
                        copies = copies.Where(c => c.D > 0).Select(c => (c.D - 1, c.L)).ToList();
                        locals = new Dictionary<int, bool>(locals);
                        if (top.Count > 0) locals[sl] = top.Any(t => t.L); else locals.Remove(sl);
                        pc++; continue;
                    }
                    if (op == OpCodes.Ret)
                    {
                        var returnsValue = b.M is MethodInfo mi && mi.ReturnType != typeof(void);
                        if (returnsValue && copies.Any(c => c.D == 0)) ctx.Add(false, Prefix(copies.First(c => c.D == 0).L) + "returned");
                        break;
                    }
                    if (op == OpCodes.Throw)
                    {
                        if (copies.Any(c => c.D == 0)) ctx.Add(false, "thrown");
                        break;
                    }
                    if (op == OpCodes.Rethrow || op == OpCodes.Endfinally || op == OpCodes.Endfilter) break;
                    if (op == OpCodes.Leave || op == OpCodes.Leave_S)
                    {
                        copies = new List<(int D, bool L)>();     // leave empties the evaluation stack
                        if (!b.At.TryGetValue(x.Targets[0], out pc)) break;
                        continue;
                    }
                    if (op == OpCodes.Br || op == OpCodes.Br_S)
                    {
                        if (!b.At.TryGetValue(x.Targets[0], out pc)) break;
                        continue;
                    }

                    var (pop, push) = AuthoredRefusalCensusTests.StackOf(b.M, x);
                    if (pop < 0 || push < 0)
                    {
                        if (copies.Count > 0) { ctx.Add(false, "unknown stack effect at " + op.Name + " while the value is on the stack"); break; }
                        pop = 0; push = 0;
                    }
                    var consumed = copies.Where(c => c.D < pop).ToList();
                    var after = copies.Where(c => c.D >= pop).Select(c => (c.D - pop + push, c.L)).ToList();
                    if (consumed.Count > 0)
                    {
                        locals = new Dictionary<int, bool>(locals);
                        foreach (var cp in consumed)
                            Consume(ctx, b, pc, x, pop, push, cp, after, locals);
                    }
                    copies = after.GroupBy(c => c.Item1).Select(g => (g.Key, g.Any(c => c.Item2))).ToList();

                    if (x.Targets.Length > 0)
                    {
                        foreach (var t in x.Targets)
                            if (b.At.TryGetValue(t, out var ti))
                                work.Push((ti, new List<(int D, bool L)>(copies), new Dictionary<int, bool>(locals)));
                    }
                    pc++;
                }
            }
        }

        private static string Prefix(bool bodyOnly) => bodyOnly ? BodyPrefix : string.Empty;

        /// <summary>One tracked copy at pre-instruction depth <paramref name="cp"/>.D is consumed by <paramref name="x"/>.</summary>
        private static void Consume(WalkContext ctx, Body b, int pc, I1ConfigStoreAnalyzer.Instr x, int pop, int push,
            (int D, bool L) cp, List<(int D, bool L)> after, Dictionary<int, bool> locals)
        {
            var op = x.Op;
            var n = op.Name ?? "";
            var pre = Prefix(cp.L);
            if (op == OpCodes.Pop) { ctx.Add(true, "discarded"); return; }
            if (op == OpCodes.Dup) { after.Add((0, cp.L)); after.Add((1, cp.L)); return; }
            if (op == OpCodes.Box || op == OpCodes.Unbox_Any || op == OpCodes.Castclass || op == OpCodes.Isinst
                || n.StartsWith("conv", StringComparison.Ordinal))
            { after.Add((0, cp.L)); return; }
            if ((x.Targets.Length > 0 && op != OpCodes.Leave && op != OpCodes.Leave_S) || op == OpCodes.Ceq || op == OpCodes.Cgt
                || op == OpCodes.Cgt_Un || op == OpCodes.Clt || op == OpCodes.Clt_Un)
            { ctx.Add(!cp.L, pre + "classifier " + n); return; }
            if (op == OpCodes.Ldlen) { ctx.Add(!cp.L, pre + "measure ldlen"); return; }
            if (n.StartsWith("ldelem", StringComparison.Ordinal))
            {
                if (cp.D == 1) after.Add((0, cp.L));   // the array itself: its element carries the text
                return;
            }
            if (n.StartsWith("stelem", StringComparison.Ordinal))
            {
                if (cp.D != 0) return;                   // the array or the index: something else is written into it
                var p = ProducerOf(b, pc, 2);
                if (p >= 0 && LocalLoaded(b.Il, b.Code[p]) is int al) { locals[al] = cp.L; return; }
                if (p >= 0 && b.Code[p].Op == OpCodes.Ldfld && ResolveField(b.M, b.Code[p].Token) is { } af && IsHoisted(af))
                { FollowField(ctx, af, cp.L); return; }
                // newarr; dup; index; value; stelem (the compiler's initializer and params shape): the array stays on the
                // stack below. Also assumed when a branch hides the producer (x ?? "y" as an element), which can only
                // over-report: whatever is below is followed to its consumer.
                if (p < 0 || b.Code[p].Op == OpCodes.Dup) { after.Add((0, cp.L)); return; }
                ctx.Add(false, pre + "stored into an array the walk cannot follow");
                return;
            }
            if (op == OpCodes.Stfld)
            {
                if (cp.D != 0) return;
                var f = ResolveField(b.M, x.Token);
                if (f != null && IsHoisted(f)) { FollowField(ctx, f, cp.L); return; }
                ctx.Add(false, pre + "stored into " + (f?.DeclaringType?.Name ?? "?") + "." + (f?.Name ?? "?"));
                return;
            }
            if (op == OpCodes.Stsfld) { ctx.Add(false, pre + "stored into a static field"); return; }
            if (op == OpCodes.Starg || op == OpCodes.Starg_S) { ctx.Add(false, pre + "stored into a parameter"); return; }
            if (op == OpCodes.Stobj || n.StartsWith("stind", StringComparison.Ordinal))
            { if (cp.D == 0) ctx.Add(false, pre + "stored through a reference (out/ref)"); return; }
            if (op == OpCodes.Initobj) return;
            if (op == OpCodes.Call || op == OpCodes.Callvirt || op == OpCodes.Newobj)
            {
                ConsumeByCall(ctx, b, pc, x, cp, after, locals);
                return;
            }
            ctx.Add(false, pre + "escapes by " + n);
        }

        private static void ConsumeByCall(WalkContext ctx, Body b, int pc, I1ConfigStoreAnalyzer.Instr x, (int D, bool L) cp,
            List<(int D, bool L)> after, Dictionary<int, bool> locals)
        {
            var c = I1ConfigStoreAnalyzer.Resolve(b.M.Module, x.Token, b.M);
            var pre = Prefix(cp.L);
            if (c == null) { ctx.Add(false, pre + "unresolved call"); return; }
            var dt = c.DeclaringType;
            var name = (dt?.Name ?? "?") + "." + c.Name;
            var ret = (c as MethodInfo)?.ReturnType;
            var parameters = c.GetParameters().Length;
            var receiver = x.Op != OpCodes.Newobj && !c.IsStatic && cp.D == parameters;
            void Through(bool bodyOnly) { if (x.Op == OpCodes.Newobj || (ret != null && ret != typeof(void))) after.Add((0, bodyOnly)); }

            if (dt?.Namespace is { } ns && (ns.StartsWith("Microsoft.Extensions.Logging", StringComparison.Ordinal)
                                            || ns.StartsWith("Serilog", StringComparison.Ordinal)))
            { ctx.Add(true, pre + "logger " + name); return; }
            if (cp.L) { ctx.Add(false, pre + name); return; }   // R2-2: a body passed through ChannelErrorText.Body reaches a logger only
            if (dt == typeof(ChannelErrorText) && c.Name == nameof(ChannelErrorText.Body)) { Through(true); return; }
            if (dt == typeof(SafeErrorText) && Composers.Contains(c.Name)) { ctx.Add(true, "SafeErrorText." + c.Name); return; }
            if (dt == typeof(System.Text.Json.JsonDocument) && c.Name == nameof(System.Text.Json.JsonDocument.Parse)) { ctx.Add(true, "JsonDocument.Parse"); return; }
            if (x.Op == OpCodes.Newobj && IsException(dt))
            { ctx.Add(true, "wrapped into a new " + dt!.Name + " (its catcher's read is a site of its own)"); return; }
            if (dt == typeof(string))
            {
                if (ret == typeof(string) || ret == typeof(string[])) { Through(false); return; }
                if (IsAnswer(ret)) { ctx.Add(true, "classifier " + name); return; }
                ctx.Add(false, name); return;
            }
            if ((dt == typeof(SasRedactor) && c.Name == nameof(SasRedactor.Redact)) || dt == typeof(SQLTriage.Data.LogAnon)) { Through(false); return; }
            if (dt == typeof(StringBuilder))
            {
                if (ret == typeof(StringBuilder) || ret == typeof(string))
                {
                    Through(false);
                    if (!receiver && ret == typeof(StringBuilder)) TaintReceiver(ctx, b, pc, c, false, locals, handler: false);
                    return;
                }
                if (IsAnswer(ret)) { ctx.Add(true, "measure " + name); return; }
                ctx.Add(false, name); return;
            }
            if (dt != null && dt.Name.EndsWith("InterpolatedStringHandler", StringComparison.Ordinal))
            {
                if (receiver) { if (ret == typeof(string)) Through(false); return; }   // AppendLiteral, .ctor, ToStringAndClear
                TaintReceiver(ctx, b, pc, c, false, locals, handler: true);
                return;
            }
            // A tracked value's own ToString (build round 2, 2026-10-27): sb.ToString() binds to Object::ToString, the
            // original declaration, so a builder's result arrived here as "Object.ToString" and was called an offender,
            // which flagged the specimen Good.BuilderIntoLog. The text goes ON as the result and is followed to its real
            // consumer (over-reports, never under: a ToString whose result is stored is still flagged there).
            if (receiver && dt == typeof(object) && c.Name == nameof(object.ToString) && parameters == 0) { Through(false); return; }
            if (IsAnswer(ret) && (dt == typeof(System.Text.RegularExpressions.Regex) || dt == typeof(Enumerable)
                                  || dt == typeof(MemoryExtensions) || dt == typeof(char) || dt == typeof(object)))
            { ctx.Add(true, "classifier " + name); return; }
            if (ret == typeof(bool) && c.IsStatic && dt?.Namespace?.StartsWith("SQLTriage", StringComparison.Ordinal) == true
                && c.Name.StartsWith("Is", StringComparison.Ordinal))
            { ctx.Add(true, "classifier " + name); return; }
            ctx.Add(false, (x.Op == OpCodes.Newobj ? "new " : "") + name);
        }

        private static bool IsAnswer(Type? t) => t == typeof(bool) || t == typeof(int) || t == typeof(long) || t == typeof(char);

        private static bool IsHoisted(FieldInfo f) =>
            f.DeclaringType != null && f.DeclaringType.IsDefined(typeof(CompilerGeneratedAttribute), false);

        /// <summary>The builder or interpolation handler that received the text becomes tracked (its local, or its hoisted field).</summary>
        private static bool TaintReceiver(WalkContext ctx, Body b, int callIndex, MethodBase c, bool bodyOnly,
            Dictionary<int, bool> locals, bool handler)
        {
            var depth = c.GetParameters().Length;
            var p = ProducerOf(b, callIndex, depth);
            // A chained builder (sb.Append(a).Append(text)): walk back along the chain to the builder at its root.
            while (!handler && p >= 0 && (b.Code[p].Op == OpCodes.Call || b.Code[p].Op == OpCodes.Callvirt)
                   && I1ConfigStoreAnalyzer.Resolve(b.M.Module, b.Code[p].Token, b.M) is MethodInfo chained
                   && chained.DeclaringType == typeof(StringBuilder) && chained.ReturnType == typeof(StringBuilder))
                p = ProducerOf(b, p, chained.GetParameters().Length);
            if (p >= 0)
            {
                var px = b.Code[p];
                if (LocalLoaded(b.Il, px) is int l) { locals[l] = bodyOnly; return true; }
                if (LocalAddressed(b.Il, px) is int a) { locals[a] = bodyOnly; return true; }
                if ((px.Op == OpCodes.Ldfld || px.Op == OpCodes.Ldflda) && ResolveField(b.M, px.Token) is { } f && IsHoisted(f))
                { FollowField(ctx, f, bodyOnly); return true; }
                if (!handler && (px.Op == OpCodes.Newobj || px.Op == OpCodes.Dup))
                    return true;   // a fresh builder used as an expression: the returned builder carries the text on
            }
            if (handler)
            {
                // ex?.Message inside a hole puts a branch between the handler's address and the call: the handler is the
                // nearest earlier ldloca of a local whose type is an interpolation handler.
                var locs = SafeLocals(b.M);
                for (var k = callIndex - 1; k >= 0; k--)
                    if (LocalAddressed(b.Il, b.Code[k]) is int a && a < locs.Count
                        && locs[a].LocalType.Name.EndsWith("InterpolatedStringHandler", StringComparison.Ordinal))
                    { locals[a] = bodyOnly; return true; }
            }
            ctx.Add(false, "the " + (handler ? "interpolation handler" : "builder") + " that received the text cannot be followed");
            return false;
        }

        private static IList<LocalVariableInfo> SafeLocals(MethodBase m)
        {
            try { return m.GetMethodBody()?.LocalVariables ?? (IList<LocalVariableInfo>)Array.Empty<LocalVariableInfo>(); }
            catch { return Array.Empty<LocalVariableInfo>(); }
        }

        /// <summary>A hoisted field (async state machine or closure): every load of it in the declaring family is a new start.</summary>
        private static void FollowField(WalkContext ctx, FieldInfo f, bool bodyOnly)
        {
            if (!ctx.FieldsFollowed.Add((f, bodyOnly))) return;
            var root = f.DeclaringType!;
            while (root.DeclaringType != null) root = root.DeclaringType;
            foreach (var t in WithNested(root))
                foreach (var m in I1ConfigStoreAnalyzer.DeclaredMethods(t))
                {
                    var il = I1ConfigStoreAnalyzer.IlOf(m);
                    if (il == null || il.Length == 0) continue;
                    var code = I1ConfigStoreAnalyzer.Decode(il);
                    Body? body = null;
                    for (var i = 0; i < code.Count; i++)
                    {
                        if (code[i].Op != OpCodes.Ldfld && code[i].Op != OpCodes.Ldflda) continue;
                        var lf = ResolveField(m, code[i].Token);
                        if (lf == null || lf.MetadataToken != f.MetadataToken || lf.Module != f.Module) continue;
                        body ??= new Body(m, il, code);
                        Run(ctx, body, i + 1, new List<(int D, bool L)> { (0, bodyOnly) }, new Dictionary<int, bool>());
                    }
                }
        }

        internal static IEnumerable<Type> WithNested(Type t)
        {
            yield return t;
            Type[] nested;
            try { nested = t.GetNestedTypes(BindingFlags.Public | BindingFlags.NonPublic); } catch { nested = Type.EmptyTypes; }
            foreach (var n in nested)
                foreach (var x in WithNested(n)) yield return x;
        }

        /// <summary>
        /// Walks back over straight-line code from <paramref name="at"/> to the instruction that pushed the value at
        /// <paramref name="depth"/> (0 = top) just before it. A dup is the producer of both its copies. -1 when a branch,
        /// an instruction of unknown size, or the method start is met.
        /// </summary>
        private static int ProducerOf(Body b, int at, int depth)
        {
            for (var k = at - 1; k >= 0; k--)
            {
                var (pop, push) = AuthoredRefusalCensusTests.StackOf(b.M, b.Code[k]);
                if (pop < 0 || push < 0) return -1;
                if (b.Code[k].Targets.Length > 0) return -1;
                if (depth < push) return k;
                depth = depth - push + pop;
            }
            return -1;
        }

        internal static int? LocalStored(byte[] il, I1ConfigStoreAnalyzer.Instr x)
        {
            var op = x.Op;
            if (op == OpCodes.Stloc_0) return 0;
            if (op == OpCodes.Stloc_1) return 1;
            if (op == OpCodes.Stloc_2) return 2;
            if (op == OpCodes.Stloc_3) return 3;
            if (op == OpCodes.Stloc_S) return il[x.Offset + 1];
            if (op == OpCodes.Stloc) return BitConverter.ToUInt16(il, x.Offset + 2);
            return null;
        }

        internal static int? LocalLoaded(byte[] il, I1ConfigStoreAnalyzer.Instr x)
        {
            var op = x.Op;
            if (op == OpCodes.Ldloc_0) return 0;
            if (op == OpCodes.Ldloc_1) return 1;
            if (op == OpCodes.Ldloc_2) return 2;
            if (op == OpCodes.Ldloc_3) return 3;
            if (op == OpCodes.Ldloc_S) return il[x.Offset + 1];
            if (op == OpCodes.Ldloc) return BitConverter.ToUInt16(il, x.Offset + 2);
            return null;
        }

        internal static int? LocalAddressed(byte[] il, I1ConfigStoreAnalyzer.Instr x)
        {
            var op = x.Op;
            if (op == OpCodes.Ldloca_S) return il[x.Offset + 1];
            if (op == OpCodes.Ldloca) return BitConverter.ToUInt16(il, x.Offset + 2);
            return null;
        }

        internal static FieldInfo? ResolveField(MethodBase m, int token)
        {
            try
            {
                Type[]? ta = null, ma = null;
                try { if (m.DeclaringType?.IsGenericType == true) ta = m.DeclaringType.GetGenericArguments(); } catch { }
                try { if (m.IsGenericMethod) ma = m.GetGenericArguments(); } catch { }
                return m.Module.ResolveField(token, ta, ma);
            }
            catch { return null; }
        }

        private static Type? ResolveType(MethodBase m, int token)
        {
            try
            {
                Type[]? ta = null, ma = null;
                try { if (m.DeclaringType?.IsGenericType == true) ta = m.DeclaringType.GetGenericArguments(); } catch { }
                try { if (m.IsGenericMethod) ma = m.GetGenericArguments(); } catch { }
                return m.Module.ResolveType(token, ta, ma);
            }
            catch { return null; }
        }
    }

    /// <summary>
    /// Specimens for ComponentExceptionTextCensusTests. Never rendered; only their IL is read. The holder itself derives from
    /// ComponentBase because the census folds a nested type into its OUTERMOST declaring type (SessionSafetyAnalyzer.Root).
    /// </summary>
    internal abstract class CensusSpecimens : ComponentBase
    {
#pragma warning disable CS0169, CS0414, CS1998, CA1822
        internal sealed class BadComponent : ComponentBase
        {
            private string? _text;
            private readonly List<string> _items = new();
            private static void Work() => throw new InvalidOperationException("specimen");

            internal void ReadsMessage() { try { Work(); } catch (Exception ex) { _text = ex.Message; } }
            internal async System.Threading.Tasks.Task ReadsMessageAsync()
            {
                try { await System.Threading.Tasks.Task.Yield(); Work(); } catch (Exception ex) { _text = "failed: " + ex.Message; }
            }
            internal void CallsToString() { try { Work(); } catch (Exception ex) { _text = ex.ToString(); } }
            internal void CallsToStringConditional(Exception? ex) { _text = ex?.ToString(); }
            internal void Interpolates() { try { Work(); } catch (Exception ex) { _text = $"failed: {ex}"; } }
            internal void FormatsObject() { try { Work(); } catch (Exception ex) { _text = string.Format("failed: {0}", ex); } }
            internal void ReadsInner() { try { Work(); } catch (Exception ex) { _text = ex.InnerException?.GetType().Name; } }
            internal void Describes() { try { Work(); } catch (Exception ex) { _text = SasRedactor.Describe(ex); } }
            internal void InClosure() { try { Work(); } catch (Exception ex) { _items.ForEach(_ => _items.Add(ex.Message)); } }
            // R2-7 shapes (fix round 2):
            internal void ConvertsToString() { try { Work(); } catch (Exception ex) { _text = Convert.ToString(ex); } }
            internal void UpcastsThenToString() { try { Work(); } catch (Exception ex) { _text = ((object)ex).ToString(); } }
            internal void InterpolatesUpcast() { try { Work(); } catch (Exception ex) { _text = $"failed: {(object)ex}"; } }
            internal void JoinsExceptions(List<Exception> exceptions) { _text = string.Join(",", exceptions); }
            internal void JoinsExceptionArray(Exception[] exceptions) { _text = string.Join(",", (object[])exceptions); }
        }

        internal sealed class GoodComponent : ComponentBase
        {
            private string? _text;
            private AppUserState? UserState { get; set; }
            private Microsoft.Extensions.Logging.ILogger? Logger { get; set; }
            private static void Work() => throw new InvalidOperationException("specimen");

            internal void UsesHelper() { try { Work(); } catch (Exception ex) { _text = SafeErrorText.For(ex, UserState, Logger); } }
            internal async System.Threading.Tasks.Task UsesHelperAsync()
            {
                try { await System.Threading.Tasks.Task.Yield(); Work(); }
                catch (Exception ex) { _text = "failed: " + SafeErrorText.For(ex, UserState, Logger); }
            }
            internal void LogsTheObject()
            {
                try { Work(); }
                catch (Exception ex) { Microsoft.Extensions.Logging.LoggerExtensions.LogWarning(Logger!, ex, "failed"); _text = ex.GetType().Name; }
            }
        }
#pragma warning restore CS0169, CS0414, CS1998, CA1822
    }
}
