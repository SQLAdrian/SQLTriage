/* In the name of God, the Merciful, the Compassionate */

#nullable enable

// ── Invariant A (lane bundle-lan-error-text, BRIEF-v3 addendum, 2026-10-26) ───────────────────────────────────────
//
// SafeErrorText shows an AUTHORED refusal's message to every caller, LAN included, for the app-owned exception types on
// SafeErrorText.AuthoredRefusals. That is safe only while every construction of those types passes CONSTANT text, so the
// message can never carry a path, a server's reply or another exception's text. This census enforces it.
//
// STRUCTURE, over IL. Every `newobj` of an allow-listed type's constructors in the PRODUCT assembly is found; for each
// string parameter of the constructor, the instruction that produced that argument is located by walking back over the
// straight-line code with each instruction's stack pops and pushes (call signatures resolved). The producer must be:
//   * ldstr (a literal; a const field is compiled to ldstr), or ldnull;
//   * string.Concat over string arguments that are themselves constant by this rule (judged recursively);
//   * a call to a CONSTANT-VALUED method: one that has no string parameter and contains no call, newobj, field load,
//     indirect load or array element load, so the only strings it can return come from ldstr (CredentialProtector.CauseOf);
//   * (build round 3, 2026-10-27) a string PARAMETER of a PRIVATE method that never assigns a parameter and is never
//     taken as a delegate (no ldftn/ldvirtftn of it anywhere in its assembly), when the argument at EVERY call site of
//     that method in its assembly is constant by this same rule (judged recursively, so a helper that passes its own
//     parameter on is followed to its callers). OffenderContract.Req(e, "column") is the shape: the attribute NAME is a
//     literal at each reader, the server's VALUE never enters the message. No caller at all fails closed.
// Anything else (a parameter, a local, a field, ex.Message, any other call) is an offender, and so is a site whose producer
// cannot be located (fails closed). A constant-valued method may test types (isinst on an exception, as CauseOf does) but
// may not cast or test anything AS a string (castclass/isinst to string, fix round 2 R2-7): that is how a non-string
// argument would turn into returned text without a call.
//
// Declared, not read (R2-7): this census does NOT read the allow-listed type's CONSTRUCTOR BODY, so a constructor that
// appends its inner exception's text to the base message is invisible here. The behavioural fact
// An_authored_refusal_reaches_every_caller_and_any_other_exception_does_not covers it (an INNER-CANARY must not appear),
// proved by the gate's mutation G2. Liveness: each allow-listed type has at least one construction site; specimens prove a
// constant construction is clean and a non-constant one is flagged.
//
// Pins no number: every assertion is a presence or an emptiness (its [PinsNoProductNumber] mark says so, read by ProductCountGuardCensusTests).

using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using FluentAssertions;
using SQLTriage.Data;
using SQLTriage.Data.Services;
using Xunit;
using Xunit.Abstractions;

namespace SQLTriage.Tests
{
    [PinsNoProductNumber("pins no number: asserts an EMPTINESS (constructions of an allow-listed refusal type whose message argument is not "
        + "constant) and PRESENCES (each allow-listed type is built somewhere; each specimen is judged as written).")]
    public sealed class AuthoredRefusalCensusTests
    {
        private readonly ITestOutputHelper _out;
        public AuthoredRefusalCensusTests(ITestOutputHelper output) => _out = output;

        internal sealed record Site(string Method, int Offset, string Type, string Verdict, bool Constant)
        {
            public override string ToString() => $"{Method} IL_{Offset:X4} new {Type}: {Verdict}";
        }

        [Fact]
        public void Every_construction_of_an_authored_refusal_type_passes_constant_text()
        {
            SafeErrorText.AuthoredRefusals.Should().NotBeEmpty("the allow-list is what this census guards");
            var types = SafeErrorText.AuthoredRefusals.Keys.ToHashSet();
            var sites = Sites(I1ConfigStoreAnalyzer.TypesOf(typeof(SafeErrorText).Assembly).Where(t => t != null), types);
            foreach (var s in sites) _out.WriteLine(s.ToString());

            foreach (var t in types)
                sites.Should().Contain(s => s.Type == t.FullName, $"{t.Name} is allow-listed, so the census must see where it is built");

            var offenders = sites.Where(s => !s.Constant).Select(s => s.ToString()).ToList();
            offenders.Should().BeEmpty("an allow-listed refusal's message is shown to every caller, LAN included, so it must be "
                + "built only from constant text: " + string.Join(" | ", offenders)
                + ". WHAT TO CHECK: pass a literal or a fixed sentence, or drop the type from SafeErrorText.AuthoredRefusals.");
        }

        [Fact]
        public void An_authored_refusal_reaches_every_caller_and_any_other_exception_does_not()
        {
            var refusal = (Exception)Activator.CreateInstance(typeof(CredentialProtectionException),
                BindingFlags.Instance | BindingFlags.NonPublic, null, new object[] { "a fixed cause", new InvalidOperationException("INNER-CANARY") }, null)!;
            var dir = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "_sqlt_refusal_" + Guid.NewGuid().ToString("N"));
            System.IO.Directory.CreateDirectory(dir);
            try
            {
                var lan = SafeErrorTextTests.State(HostEnvironmentInfo.HeadlessService, dir);
                SafeErrorText.For(refusal, lan, null).Should().Be(refusal.Message).And.Contain("Nothing was saved").And.NotContain("INNER-CANARY");
                SafeErrorText.DetailFor(refusal, lan, null).Should().Be(refusal.Message);
                SafeErrorText.For(new InvalidOperationException("Nothing was saved CANARY"), lan, null).Should().NotContain("CANARY");
            }
            finally { try { System.IO.Directory.Delete(dir, true); } catch { /* best effort */ } }
        }

        /// <summary>
        /// Build round 4 (INV-AUTH, ruling R17): GUIDANCE thrown as a registered SUBTYPE of the framework type it replaced
        /// reaches a LAN caller unchanged, is still that framework type (every existing catch matches; ArgumentException keeps
        /// ParamName), and keeps its measured fact for the log only. The framework type itself stays unregistered, so the same
        /// sentence in a plain ArgumentException or FormatException is still the house sentence. Behaviour, not IL.
        /// </summary>
        [Fact]
        public void A_guidance_refusal_in_a_framework_subtype_reaches_a_lan_caller_and_is_still_that_type()
        {
            var argument = new AuthoredArgumentException("A reason is required to accept a finding.", "reason")
            {
                LogDetail = "DETAIL-CANARY",
            };
            var format = new AuthoredFormatException("Missing salt in .lmcreds file.");
            var dir = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "_sqlt_guidance_" + Guid.NewGuid().ToString("N"));
            System.IO.Directory.CreateDirectory(dir);
            try
            {
                var lan = SafeErrorTextTests.State(HostEnvironmentInfo.HeadlessService, dir);
                foreach (var guidance in new Exception[] { argument, format })
                {
                    SafeErrorText.IsAuthoredRefusal(guidance).Should().BeTrue(guidance.GetType().Name + " is registered");
                    SafeErrorText.For(guidance, lan, null).Should().Be(guidance.Message);
                    SafeErrorText.ForResult(guidance, null).Should().Be(guidance.Message);
                }
                argument.Should().BeAssignableTo<ArgumentException>();
                argument.ParamName.Should().Be("reason");
                argument.Message.Should().StartWith("A reason is required to accept a finding.").And.NotContain("DETAIL-CANARY");
                argument.ToString().Should().Contain("DETAIL-CANARY", "the measured facts go to the log through ToString");
                format.Should().BeAssignableTo<FormatException>();
                SafeErrorText.For(new ArgumentException("A reason is required CANARY"), lan, null).Should().NotContain("CANARY",
                    "the framework ArgumentException is never registered");
                SafeErrorText.For(new FormatException("Missing salt CANARY"), lan, null).Should().NotContain("CANARY",
                    "the framework FormatException is never registered");
            }
            finally { try { System.IO.Directory.Delete(dir, true); } catch { /* best effort */ } }
        }

        /// <summary>
        /// Build round 2 (INV-AUTH): a registered refusal that carries measured facts keeps them in
        /// <see cref="AuthoredRefusalException.LogDetail"/>, which reaches the LOG (ToString) and no caller. Behaviour, not IL:
        /// the census above cannot see what a constructor body or an initializer does with the detail.
        /// </summary>
        [Fact]
        public void A_detailed_refusal_shows_its_sentence_and_keeps_its_detail_for_the_log()
        {
            var refusal = new SQLTriage.Data.Parser.SourceParseException("a constant rule")
            {
                LogDetail = @"C:\Users\someone\corpus\check.md DETAIL-CANARY",
            };
            SafeErrorText.IsAuthoredRefusal(refusal).Should().BeTrue("SourceParseException is registered");
            var dir = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "_sqlt_detail_" + Guid.NewGuid().ToString("N"));
            System.IO.Directory.CreateDirectory(dir);
            try
            {
                var lan = SafeErrorTextTests.State(HostEnvironmentInfo.HeadlessService, dir);
                SafeErrorText.For(refusal, lan, null).Should().Be("a constant rule");
                SafeErrorText.ForResult(refusal, null).Should().Be("a constant rule");
                SafeErrorText.DetailFor(refusal, lan, null).Should().Be("a constant rule");
                refusal.Message.Should().NotContain("DETAIL-CANARY");
                refusal.ToString().Should().Contain("DETAIL-CANARY", "the measured facts go to the log through ToString");
            }
            finally { try { System.IO.Directory.Delete(dir, true); } catch { /* best effort */ } }
        }

        [Fact]
        public void Specimens_prove_the_detector_passes_constant_text_and_flags_anything_else()
        {
            var types = new HashSet<Type> { typeof(RefusalSpecimens.SpecimenRefusal) };
            var sites = Sites(new[] { typeof(RefusalSpecimens) }, types);
            foreach (var s in sites) _out.WriteLine(s.ToString());
            string M(string name) => typeof(RefusalSpecimens).FullName + "." + name;
            foreach (var good in new[] { "Literal", "ConcatOfLiterals", "ConstantValued", "HelperCalledWithLiterals" })
            {
                var key = M(good);   // computed outside the predicate: an expression tree cannot call a local function (CS8110)
                sites.Should().Contain(s => s.Method == key && s.Constant, $"specimen {good} builds the refusal from constant text");
            }
            foreach (var bad in new[] { "FromParameter", "FromInnerMessage", "FromParameterViaConcat", "FromCastToString",
                                        "HelperOnceCalledWithAParameter", "HelperTakenAsADelegate" })
            {
                var key = M(bad);
                sites.Should().Contain(s => s.Method == key && !s.Constant, $"specimen {bad} must be flagged");
            }
        }

        // ── The walk ────────────────────────────────────────────────────────────────────────────────────────────

        internal static List<Site> Sites(IEnumerable<Type> scope, HashSet<Type> refusalTypes)
        {
            var list = new List<Site>();
            foreach (var t in scope)
                foreach (var m in I1ConfigStoreAnalyzer.DeclaredMethods(t))
                {
                    var il = I1ConfigStoreAnalyzer.IlOf(m);
                    if (il == null || il.Length == 0) continue;
                    var code = I1ConfigStoreAnalyzer.Decode(il);
                    for (var i = 0; i < code.Count; i++)
                    {
                        if (code[i].Op != OpCodes.Newobj) continue;
                        if (I1ConfigStoreAnalyzer.Resolve(m.Module, code[i].Token, m) is not ConstructorInfo ctor
                            || ctor.DeclaringType is null || !refusalTypes.Contains(ctor.DeclaringType)) continue;
                        var ps = ctor.GetParameters();
                        var verdicts = new List<string>();
                        var constant = true;
                        for (var p = 0; p < ps.Length; p++)
                        {
                            if (ps[p].ParameterType != typeof(string)) continue;
                            var (ok, why) = Judge(m, code, i, ps.Length - 1 - p, 0);
                            verdicts.Add($"{ps[p].Name}={why}");
                            constant &= ok;
                        }
                        list.Add(new Site((m.DeclaringType?.FullName ?? "?") + "." + m.Name, code[i].Offset, ctor.DeclaringType.FullName!,
                            string.Join(", ", verdicts), constant));
                    }
                }
            return list;
        }

        /// <summary>Is the value at stack depth <paramref name="depth"/> (0 = top) just before instruction <paramref name="at"/> constant text?</summary>
        private static (bool Ok, string Why) Judge(MethodBase m, List<I1ConfigStoreAnalyzer.Instr> code, int at, int depth, int nest)
        {
            if (nest > 6) return (false, "too deep");
            var k = Producer(m, code, at, depth);
            if (k < 0) return (false, "producer not found");
            var x = code[k];
            if (x.Op == OpCodes.Ldstr) return (true, "ldstr");
            if (x.Op == OpCodes.Ldnull) return (true, "ldnull");
            if (x.Op == OpCodes.Ldarg_0 || x.Op == OpCodes.Ldarg_1 || x.Op == OpCodes.Ldarg_2 || x.Op == OpCodes.Ldarg_3
                || x.Op == OpCodes.Ldarg_S || x.Op == OpCodes.Ldarg)
                return JudgeParameter(m, x, nest);
            if (x.Op == OpCodes.Call || x.Op == OpCodes.Callvirt)
            {
                var c = I1ConfigStoreAnalyzer.Resolve(m.Module, x.Token, m);
                if (c is MethodInfo { Name: "Concat" } mi && mi.DeclaringType == typeof(string)
                    && mi.GetParameters().All(q => q.ParameterType == typeof(string)))
                {
                    var n = mi.GetParameters().Length;
                    for (var a = 0; a < n; a++)
                    {
                        var (ok, why) = Judge(m, code, k, n - 1 - a, nest + 1);
                        if (!ok) return (false, "string.Concat arg " + a + ": " + why);
                    }
                    return (true, "string.Concat of constants");
                }
                if (c is MethodInfo cm && cm.ReturnType == typeof(string) && IsConstantValued(cm)) return (true, "constant-valued " + cm.Name);
                return (false, "call " + (c?.DeclaringType?.Name ?? "?") + "." + (c?.Name ?? "?"));
            }
            return (false, x.Op.Name ?? "?");
        }

        /// <summary>
        /// Build round 3: a string parameter of a PRIVATE method is constant when the argument at every call site of the
        /// method in its assembly is (see the header). Fails closed on a non-private method, an assigned parameter, a
        /// delegate use (ldftn/ldvirtftn) or no caller at all.
        /// </summary>
        private static (bool Ok, string Why) JudgeParameter(MethodBase m, I1ConfigStoreAnalyzer.Instr x, int nest)
        {
            if (!m.IsPrivate) return (false, "a parameter of a non-private method");
            var il = I1ConfigStoreAnalyzer.IlOf(m);
            if (il == null) return (false, "no IL");
            int index;
            if (x.Op == OpCodes.Ldarg_0) index = 0;
            else if (x.Op == OpCodes.Ldarg_1) index = 1;
            else if (x.Op == OpCodes.Ldarg_2) index = 2;
            else if (x.Op == OpCodes.Ldarg_3) index = 3;
            else if (x.Op == OpCodes.Ldarg_S) index = il[x.Offset + 1];
            else index = BitConverter.ToUInt16(il, x.Offset + 2);
            if (!m.IsStatic)
            {
                if (index == 0) return (false, "this");
                index--;
            }
            var ps = m.GetParameters();
            if (index >= ps.Length || ps[index].ParameterType != typeof(string)) return (false, "not a string parameter");
            if (I1ConfigStoreAnalyzer.Decode(il).Any(c => c.Op == OpCodes.Starg || c.Op == OpCodes.Starg_S))
                return (false, "the method assigns a parameter");
            var sites = CallSites.Of(m.Module.Assembly);
            var key = CallSites.Key(m);
            if (sites.Delegated.Contains(key)) return (false, "the method is taken as a delegate, so its arguments are unseen");
            if (!sites.Calls.TryGetValue(key, out var calls) || calls.Count == 0) return (false, "no caller (fails closed)");
            foreach (var (caller, callerCode, at) in calls)
            {
                var (ok, why) = Judge(caller, callerCode, at, ps.Length - 1 - index, nest + 1);
                if (!ok) return (false, "caller " + (caller.DeclaringType?.Name ?? "?") + "." + caller.Name + " passes '" + ps[index].Name + "': " + why);
            }
            return (true, "parameter '" + ps[index].Name + "', constant at every call site");
        }

        /// <summary>Every call/callvirt/newobj site of every method of an assembly, and every method taken as a delegate.</summary>
        internal sealed class CallSites
        {
            internal readonly Dictionary<string, List<(MethodBase Caller, List<I1ConfigStoreAnalyzer.Instr> Code, int At)>> Calls = new(StringComparer.Ordinal);
            internal readonly HashSet<string> Delegated = new(StringComparer.Ordinal);

            private static readonly System.Collections.Concurrent.ConcurrentDictionary<Assembly, Lazy<CallSites>> ByAssembly = new();

            internal static string Key(MethodBase m)
                => m.Module.ModuleVersionId.ToString("N") + ":" + m.MetadataToken.ToString(System.Globalization.CultureInfo.InvariantCulture);

            internal static CallSites Of(Assembly asm) => ByAssembly.GetOrAdd(asm, a => new Lazy<CallSites>(() => Build(a))).Value;

            private static CallSites Build(Assembly asm)
            {
                var sites = new CallSites();
                foreach (var t in I1ConfigStoreAnalyzer.TypesOf(asm))
                {
                    if (t == null) continue;
                    foreach (var caller in I1ConfigStoreAnalyzer.DeclaredMethods(t))
                    {
                        var il = I1ConfigStoreAnalyzer.IlOf(caller);
                        if (il == null || il.Length == 0) continue;
                        var code = I1ConfigStoreAnalyzer.Decode(il);
                        for (var i = 0; i < code.Count; i++)
                        {
                            var op = code[i].Op;
                            var call = op == OpCodes.Call || op == OpCodes.Callvirt || op == OpCodes.Newobj;
                            var ftn = op == OpCodes.Ldftn || op == OpCodes.Ldvirtftn;
                            if (!call && !ftn) continue;
                            if (I1ConfigStoreAnalyzer.Resolve(caller.Module, code[i].Token, caller) is not { } target) continue;
                            var k = Key(target);
                            if (ftn) { sites.Delegated.Add(k); continue; }
                            if (!sites.Calls.TryGetValue(k, out var list)) sites.Calls[k] = list = new();
                            list.Add((caller, code, i));
                        }
                    }
                }
                return sites;
            }
        }

        /// <summary>No string parameter and no instruction that could fetch a string from anywhere but ldstr.</summary>
        internal static bool IsConstantValued(MethodInfo mi)
        {
            if (mi.GetParameters().Any(q => q.ParameterType == typeof(string) || q.ParameterType.IsByRef)) return false;
            var il = I1ConfigStoreAnalyzer.IlOf(mi);
            if (il == null) return false;
            foreach (var x in I1ConfigStoreAnalyzer.Decode(il))
            {
                var n = x.Op.Name ?? "";
                if ((x.Op == OpCodes.Castclass || x.Op == OpCodes.Isinst || x.Op == OpCodes.Unbox_Any)
                    && (TypeOperand(mi, x.Token) is not { } target || target == typeof(string) || target == typeof(object)))
                    return false;
                if (x.Op == OpCodes.Call || x.Op == OpCodes.Callvirt || x.Op == OpCodes.Newobj || x.Op == OpCodes.Calli
                    || x.Op == OpCodes.Ldfld || x.Op == OpCodes.Ldsfld || x.Op == OpCodes.Ldobj
                    || n.StartsWith("ldind", StringComparison.Ordinal) || n.StartsWith("ldelem", StringComparison.Ordinal))
                    return false;
            }
            return true;
        }

        private static Type? TypeOperand(MethodBase m, int token)
        {
            try { return m.Module.ResolveType(token, m.DeclaringType?.IsGenericType == true ? m.DeclaringType.GetGenericArguments() : null, null); }
            catch { return null; }
        }

        /// <summary>
        /// Walks back over straight-line code from <paramref name="at"/> to the instruction that pushed the value at
        /// <paramref name="depth"/>. -1 when a branch, a variable-stack instruction it cannot size, or the method start is met.
        /// </summary>
        internal static int Producer(MethodBase m, List<I1ConfigStoreAnalyzer.Instr> code, int at, int depth)
        {
            for (var k = at - 1; k >= 0; k--)
            {
                var (pop, push) = StackOf(m, code[k]);
                if (pop < 0) return -1;
                if (code[k].Targets.Length > 0) return -1;   // a branch: not straight-line any more
                if (push == 1 && depth == 0) return k;
                depth = depth - push + pop;
                if (depth < 0) return -1;
            }
            return -1;
        }

        // internal since 2026-10-27: ExceptionTextIl.FollowRead (the INV-RA sink walk) sizes the stack with this same function.
        internal static (int Pop, int Push) StackOf(MethodBase m, I1ConfigStoreAnalyzer.Instr x)
        {
            var op = x.Op;
            if (op == OpCodes.Call || op == OpCodes.Callvirt || op == OpCodes.Newobj)
            {
                var c = I1ConfigStoreAnalyzer.Resolve(m.Module, x.Token, m);
                if (c == null) return (-1, 0);
                var pops = c.GetParameters().Length + (op != OpCodes.Newobj && !c.IsStatic ? 1 : 0);
                var push = op == OpCodes.Newobj || (c is MethodInfo mi && mi.ReturnType != typeof(void)) ? 1 : 0;
                return (pops, push);
            }
            int Pop(StackBehaviour b) => b switch
            {
                StackBehaviour.Pop0 => 0,
                StackBehaviour.Pop1 or StackBehaviour.Popi or StackBehaviour.Popref => 1,
                StackBehaviour.Pop1_pop1 or StackBehaviour.Popi_pop1 or StackBehaviour.Popi_popi or StackBehaviour.Popi_popi8
                    or StackBehaviour.Popi_popr4 or StackBehaviour.Popi_popr8 or StackBehaviour.Popref_pop1 or StackBehaviour.Popref_popi => 2,
                StackBehaviour.Popi_popi_popi or StackBehaviour.Popref_popi_popi or StackBehaviour.Popref_popi_popi8
                    or StackBehaviour.Popref_popi_popr4 or StackBehaviour.Popref_popi_popr8 or StackBehaviour.Popref_popi_popref
                    or StackBehaviour.Popref_popi_pop1 => 3,
                _ => -1,
            };
            int Push(StackBehaviour b) => b switch
            {
                StackBehaviour.Push0 => 0,
                StackBehaviour.Push1 or StackBehaviour.Pushi or StackBehaviour.Pushi8 or StackBehaviour.Pushr4 or StackBehaviour.Pushr8
                    or StackBehaviour.Pushref => 1,
                StackBehaviour.Push1_push1 => 2,
                _ => -1,
            };
            var pp = Pop(op.StackBehaviourPop);
            var pu = Push(op.StackBehaviourPush);
            if (pp < 0 || pu < 0 || pu > 1 && op != OpCodes.Dup) return (-1, 0);
            if (op == OpCodes.Dup) return (1, 2);
            return (pp, pu);
        }
    }

    /// <summary>Specimens for AuthoredRefusalCensusTests. Never called; only their IL is read.</summary>
    internal static class RefusalSpecimens
    {
        internal sealed class SpecimenRefusal : Exception
        {
            internal SpecimenRefusal(string cause, Exception? inner) : base("Refused: " + cause, inner) { }
        }

        private static string Fixed(int code) => code switch { 1 => "one fixed sentence", _ => "another fixed sentence" };
        private static string CastsToString(object cause) => cause as string ?? "a fixed fallback";

        internal static Exception Literal() => new SpecimenRefusal("a literal", null);
        internal static Exception ConcatOfLiterals() => new SpecimenRefusal(string.Concat("part one, ", "part two"), null);
        internal static Exception ConstantValued(int code) => new SpecimenRefusal(Fixed(code), null);
        internal static Exception FromParameter(string cause) => new SpecimenRefusal(cause, null);
        internal static Exception FromInnerMessage(Exception inner) => new SpecimenRefusal(inner.Message, inner);
        internal static Exception FromParameterViaConcat(string cause) => new SpecimenRefusal(string.Concat("why: ", cause), null);
        internal static Exception FromCastToString(object cause) => new SpecimenRefusal(CastsToString(cause), null);

        // Build round 3: a private helper's string parameter, judged at every call site of the helper.
        private static Exception HelperCalledWithLiterals(string name) => new SpecimenRefusal("attribute '" + name + "' is missing", null);
        internal static Exception CallsTheHelperWithALiteral() => HelperCalledWithLiterals("column");
        internal static Exception CallsTheHelperWithAnotherLiteral() => HelperCalledWithLiterals("query");
        private static Exception HelperOnceCalledWithAParameter(string name) => new SpecimenRefusal("attribute '" + name + "' is missing", null);
        internal static Exception CallsTheSecondHelperWithALiteral() => HelperOnceCalledWithAParameter("column");
        internal static Exception CallsTheSecondHelperWithItsParameter(string value) => HelperOnceCalledWithAParameter(value);
        private static Exception HelperTakenAsADelegate(string name) => new SpecimenRefusal("attribute '" + name + "' is missing", null);
        internal static Exception CallsTheThirdHelperWithALiteral() => HelperTakenAsADelegate("column");
        internal static Func<string, Exception> TakesTheThirdHelperAsADelegate() => HelperTakenAsADelegate;
    }
}
