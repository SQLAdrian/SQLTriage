/* In the name of God, the Merciful, the Compassionate */

// ── INV-8h census: every loopback privilege goes through LoopbackTrust (STRUCTURE: IL) ─────────────
//
// Lane service-first-u8-stage4, stage 4a (C12). This reads the PRODUCT assembly's IL through
// SessionSafetyAnalyzer.Decode (the test project has no Roslyn) — instructions and resolved method
// tokens, not characters. So a line-wrapped or reformatted call cannot hide from it, and a new call
// site anywhere in the assembly is enumerated FROM THE CODE rather than from a list.
//
// The inline rule (ruling SC-17): the argument of every RbacService.IsBootstrapEligible(bool) call
// must be produced by the instruction IMMEDIATELY before it, a call to LoopbackTrust.Qualifies or to
// AppUserState.get_IsLoopbackTrusted. No stloc/ldloc hop is allowed, because async lambdas hoist
// locals to state-machine fields and the hop's shape differs between Debug and Release. And NO branch,
// leave or switch in the method may target the IsBootstrapEligible call itself (fix-1, gate G1-01): a
// conditional whose one arm is Qualifies and whose other arm is the bare loopback fact compiles to a
// `br` that lands on the call with the bare value on the stack, while the instruction before the call
// is still Qualifies. With no jump landing on it, the call is reached ONLY by falling through from
// Qualifies / get_IsLoopbackTrusted, so its argument is that call's result. Branch targets are read
// from the operand bytes (IL structure), not from source.

using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using SQLTriage.Data.Services;
using Xunit;
using Xunit.Abstractions;

namespace SQLTriage.Tests
{
    /// <summary>IL helpers shared by the INV-8h censuses (LoopbackTrustCensusTests, HostFlagCensusTests).</summary>
    internal static class LoopbackTrustIl
    {
        internal sealed record Site(MethodBase Method, string Key, List<SessionSafetyAnalyzer.Instr> Il, int Index, MethodBase Callee);

        internal static Assembly App => typeof(RbacService).Assembly;

        /// <summary><c>OuterType::AuthoredMethod</c>: compiler-generated lambdas and state machines map to the method a developer wrote.</summary>
        internal static string KeyOf(MethodBase m)
            => SessionSafetyAnalyzer.Root(m.DeclaringType!).Name + "::" + SessionSafetyAnalyzer.OriginName(m);

        internal static IEnumerable<MethodBase> Methods(Type t)
        {
            const BindingFlags F = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance
                                 | BindingFlags.Static | BindingFlags.DeclaredOnly;
            MethodBase[] ms, cs;
            try { ms = t.GetMethods(F); } catch { ms = Array.Empty<MethodBase>(); }
            try { cs = t.GetConstructors(F); } catch { cs = Array.Empty<MethodBase>(); }
            return ms.Concat(cs);
        }

        /// <summary>Every call/callvirt/newobj in the product assembly whose callee matches.</summary>
        internal static List<Site> CallsTo(Func<MethodBase, bool> callee) => CallsTo(App, callee);

        /// <summary>The same walk over any assembly (a census's positive specimen lives in the test assembly;
        /// HealthCheckOnlineWriterCensusTests).</summary>
        internal static List<Site> CallsTo(Assembly assembly, Func<MethodBase, bool> callee)
        {
            var sites = new List<Site>();
            foreach (var type in SessionSafetyAnalyzer.TypesOf(assembly))
            foreach (var method in Methods(type))
            {
                byte[]? bytes;
                try { bytes = method.GetMethodBody()?.GetILAsByteArray(); } catch { bytes = null; }
                if (bytes == null) continue;

                var il = SessionSafetyAnalyzer.Decode(bytes);
                for (var i = 0; i < il.Count; i++)
                {
                    var op = il[i].Op;
                    if (op != OpCodes.Call && op != OpCodes.Callvirt && op != OpCodes.Newobj) continue;
                    var resolved = SessionSafetyAnalyzer.Resolve(method.Module, il[i].Token, method);
                    if (resolved != null && callee(resolved))
                        sites.Add(new Site(method, KeyOf(method), il, i, resolved));
                }
            }
            return sites;
        }

        internal static MethodBase? CalleeAt(Site site, int index)
        {
            var ins = site.Il[index];
            if (ins.Op != OpCodes.Call && ins.Op != OpCodes.Callvirt && ins.Op != OpCodes.Newobj) return null;
            return SessionSafetyAnalyzer.Resolve(site.Method.Module, ins.Token, site.Method);
        }

        internal static bool Is(MethodBase? m, Type declaring, string name)
            => m != null && m.DeclaringType == declaring && m.Name == name;

        /// <summary>
        /// Every IL offset a branch, leave or switch in <paramref name="method"/> can jump to, read from the
        /// operand bytes (SessionSafetyAnalyzer.Decode skips branch operands, so they are re-read here).
        /// </summary>
        internal static HashSet<int> BranchTargets(MethodBase method, List<SessionSafetyAnalyzer.Instr> il)
        {
            var bytes = method.GetMethodBody()!.GetILAsByteArray()!;
            var targets = new HashSet<int>();
            foreach (var ins in il)
            {
                switch (ins.Op.OperandType)
                {
                    case OperandType.ShortInlineBrTarget:
                        targets.Add(ins.Next + (sbyte)bytes[ins.Next - 1]);
                        break;
                    case OperandType.InlineBrTarget:
                        targets.Add(ins.Next + BitConverter.ToInt32(bytes, ins.Next - 4));
                        break;
                    case OperandType.InlineSwitch:
                        var at = ins.Offset + ins.Op.Size;
                        var n = BitConverter.ToInt32(bytes, at);
                        for (var k = 0; k < n; k++) targets.Add(ins.Next + BitConverter.ToInt32(bytes, at + 4 + 4 * k));
                        break;
                }
            }
            return targets;
        }

        /// <summary>
        /// The instruction that pushes argument <paramref name="arg"/> (0-based) of the STATIC call at
        /// <paramref name="site"/>, found by walking the evaluation stack backward through straight-line IL.
        /// Null when the walk meets a branch, return, throw, calli, dup, an opcode whose stack effect it does
        /// not model, or an instruction a jump can land on: the producer is then not provable from
        /// structure, and every caller treats null as a failure.
        /// </summary>
        internal static SessionSafetyAnalyzer.Instr? ProducerOfStaticArg(Site site, int arg)
        {
            if (!site.Callee.IsStatic) return null;
            var targets = BranchTargets(site.Method, site.Il);
            var need = site.Callee.GetParameters().Length - 1 - arg;     // 0 = top of the stack at the call
            for (var j = site.Index - 1; j >= 0; j--)
            {
                if (targets.Contains(site.Il[j + 1].Offset)) return null;
                var ins = site.Il[j];
                var flow = ins.Op.FlowControl;
                if (flow == FlowControl.Branch || flow == FlowControl.Cond_Branch || flow == FlowControl.Return
                    || flow == FlowControl.Throw || ins.Op == OpCodes.Calli || ins.Op == OpCodes.Dup) return null;
                var (pop, push) = StackEffect(site.Method, ins);
                if (pop < 0 || push < 0) return null;
                if (push == 1 && need == 0) return ins;
                need = need - push + pop;
            }
            return null;
        }

        private static (int Pop, int Push) StackEffect(MethodBase method, SessionSafetyAnalyzer.Instr ins)
        {
            MethodBase? callee = null;
            if (ins.Op.StackBehaviourPop == StackBehaviour.Varpop || ins.Op.StackBehaviourPush == StackBehaviour.Varpush)
            {
                if (ins.Op != OpCodes.Call && ins.Op != OpCodes.Callvirt && ins.Op != OpCodes.Newobj) return (-1, -1);
                callee = SessionSafetyAnalyzer.Resolve(method.Module, ins.Token, method);
                if (callee == null) return (-1, -1);
            }
            int pop = ins.Op.StackBehaviourPop switch
            {
                StackBehaviour.Pop0 => 0,
                StackBehaviour.Pop1 or StackBehaviour.Popi or StackBehaviour.Popref => 1,
                StackBehaviour.Pop1_pop1 or StackBehaviour.Popi_pop1 or StackBehaviour.Popi_popi or StackBehaviour.Popi_popi8
                    or StackBehaviour.Popi_popr4 or StackBehaviour.Popi_popr8 or StackBehaviour.Popref_pop1 or StackBehaviour.Popref_popi => 2,
                StackBehaviour.Popi_popi_popi or StackBehaviour.Popref_popi_popi or StackBehaviour.Popref_popi_popi8
                    or StackBehaviour.Popref_popi_popr4 or StackBehaviour.Popref_popi_popr8 or StackBehaviour.Popref_popi_popref
                    or StackBehaviour.Popref_popi_pop1 => 3,
                StackBehaviour.Varpop => callee!.GetParameters().Length + (!callee.IsStatic && ins.Op != OpCodes.Newobj ? 1 : 0),
                _ => -1,
            };
            int push = ins.Op.StackBehaviourPush switch
            {
                StackBehaviour.Push0 => 0,
                StackBehaviour.Push1 or StackBehaviour.Pushi or StackBehaviour.Pushi8 or StackBehaviour.Pushr4
                    or StackBehaviour.Pushr8 or StackBehaviour.Pushref => 1,
                StackBehaviour.Varpush => ins.Op == OpCodes.Newobj || (callee is MethodInfo mi && mi.ReturnType != typeof(void)) ? 1 : 0,
                _ => -1,
            };
            return (pop, push);
        }

        internal static bool IsConstantTrue(SessionSafetyAnalyzer.Instr? ins)
            => ins != null && (ins.Op == OpCodes.Ldc_I4_1
                               || (ins.Op == OpCodes.Ldc_I4_S && ins.Operand == 1)
                               || (ins.Op == OpCodes.Ldc_I4 && ins.Token == 1));
    }

    // Lane service-first-u8-stage4 (C12, INV-8h): IL reads that assert sets, presences and emptiness only.
    [PinsNoProductNumber("asserts that the offender list is empty (every IsBootstrapEligible call takes Qualifies or IsLoopbackTrusted "
        + "inline, and no branch lands on that call), that three named owner methods are present (presences), that "
        + "break-glass calls the trusted getter and never the bare one (presence and absence), that every IsLoopbackAddress "
        + "read in ApiAuthorization.Evaluate reaches Qualifies with no branch (a set), and that the set of loopback readers "
        + "equals the classified set. It DOES pin one kind of number (fix-1, gate G1-02): the IsLoopbackAddress call-site "
        + "count per authored method, read from IL call instructions (structure, not characters), so a new reader inside "
        + "an already-listed method is red until a reviewer classifies it. Those counts are a review trigger, not a "
        + "product claim; every other site it prints is information.")]
    public sealed class LoopbackTrustCensusTests
    {
        private readonly ITestOutputHelper _out;
        public LoopbackTrustCensusTests(ITestOutputHelper output) => _out = output;

        [Fact]
        public void Every_loopback_privilege_goes_through_LoopbackTrust()
        {
            // (1) Every IsBootstrapEligible(bool) call takes its argument straight from Qualifies or
            //     get_IsLoopbackTrusted.
            var eligibility = LoopbackTrustIl.CallsTo(m => LoopbackTrustIl.Is(m, typeof(RbacService), nameof(RbacService.IsBootstrapEligible)));
            Assert.NotEmpty(eligibility);

            var offenders = new List<string>();
            foreach (var site in eligibility)
            {
                var previous = site.Index > 0 ? LoopbackTrustIl.CalleeAt(site, site.Index - 1) : null;
                var fromTrust = LoopbackTrustIl.Is(previous, typeof(LoopbackTrust), nameof(LoopbackTrust.Qualifies))
                             || LoopbackTrustIl.Is(previous, typeof(AppUserState), "get_" + nameof(AppUserState.IsLoopbackTrusted));
                // G1-01: a jump that lands ON the call brings a value that did not come from the trust call.
                var jumpedTo = LoopbackTrustIl.BranchTargets(site.Method, site.Il).Contains(site.Il[site.Index].Offset);
                var ok = fromTrust && !jumpedTo;
                _out.WriteLine($"IsBootstrapEligible in {site.Key} ({site.Method.DeclaringType?.Name}.{site.Method.Name}) <- {(previous == null ? site.Il[site.Index - 1].Op.Name : previous.DeclaringType?.Name + "." + previous.Name)}{(jumpedTo ? " [a branch lands on the call]" : "")} : {(ok ? "OK" : "OFFENDER")}");
                if (!ok) offenders.Add(site.Key + (jumpedTo ? " (a branch lands on the call)" : ""));
            }
            Assert.True(offenders.Count == 0,
                "RbacService.IsBootstrapEligible must take LoopbackTrust.Qualifies(...) or AppUserState.IsLoopbackTrusted INLINE "
                + "as its argument, with no conditional choosing another value (INV-8h, ruling SC-17). Offending sites: " + string.Join(", ", offenders));

            // Not vacuous: the three sites the lane wrote are all found, in the methods that own them.
            var keys = eligibility.Select(s => s.Key).ToHashSet(StringComparer.Ordinal);
            Assert.Contains("AppUserState::get_IsBootstrapEligible", keys);
            Assert.Contains("InteractiveAppAdmission::UseSqlTriageAdmission", keys);
            Assert.Contains("SqlTriageAuth::MapAuthEndpoints", keys);

            // (2) Break-glass reads the TRUSTED fact, never the bare loopback fact.
            foreach (var name in new[] { nameof(AppUserState.IsAuthorizedWithBreakGlass), "get_" + nameof(AppUserState.BreakGlassState) })
            {
                var callers = LoopbackTrustIl.CallsTo(m => m.DeclaringType == typeof(AppUserState)
                                                     && (m.Name == "get_" + nameof(AppUserState.IsLoopbackTrusted) || m.Name == "get_" + nameof(AppUserState.IsLoopback)))
                    .Where(s => s.Method.DeclaringType == typeof(AppUserState) && s.Method.Name == name)
                    .ToList();
                Assert.Contains(callers, s => s.Callee.Name == "get_" + nameof(AppUserState.IsLoopbackTrusted));
                Assert.DoesNotContain(callers, s => s.Callee.Name == "get_" + nameof(AppUserState.IsLoopback));
            }

            // (3) The REST API's hatch: EVERY IsLoopbackAddress call in Evaluate (there is one) reaches
            //     Qualifies with no branch instruction between them. A set assertion, not a count.
            var apiReads = LoopbackTrustIl.CallsTo(m => LoopbackTrustIl.Is(m, typeof(AppUserState), nameof(AppUserState.IsLoopbackAddress)))
                .Where(s => s.Method.DeclaringType == typeof(ApiAuthorization) && s.Method.Name == "Evaluate")
                .ToList();
            Assert.NotEmpty(apiReads);
            foreach (var read in apiReads)
            {
                var reached = false;
                for (var i = read.Index + 1; i < read.Il.Count; i++)
                {
                    var flow = read.Il[i].Op.FlowControl;
                    Assert.True(flow != FlowControl.Branch && flow != FlowControl.Cond_Branch && flow != FlowControl.Return,
                        $"ApiAuthorization.Evaluate: an instruction ({read.Il[i].Op.Name}) between IsLoopbackAddress and LoopbackTrust.Qualifies can route around the trust check.");
                    if (LoopbackTrustIl.Is(LoopbackTrustIl.CalleeAt(read, i), typeof(LoopbackTrust), nameof(LoopbackTrust.Qualifies))) { reached = true; break; }
                }
                Assert.True(reached, "ApiAuthorization.Evaluate's IsLoopbackAddress result never reaches LoopbackTrust.Qualifies.");
            }
        }

        /// <summary>
        /// Every call site of <c>AppUserState.IsLoopbackAddress</c> in the product assembly, read from IL
        /// (call/callvirt instructions with resolved tokens, not characters), grouped by
        /// <c>OuterType::AuthoredMethod</c> (lambdas and state machines fold into the method a developer
        /// wrote) and PINNED BY COUNT per method, each with its class. FACT: records the fact. TRANSPORT:
        /// decides how a secret may travel. EXPOSURE: decides whether Negotiate answers. TRUST INPUT: feeds
        /// LoopbackTrust.Qualifies (asserted above). What this proves: a new call site ANYWHERE in the
        /// assembly is red until classified here, INCLUDING one added inside an already-listed method (the
        /// count moves; fix-1, gate G1-02, measured by mutation GM01). What it does not prove: that a site
        /// moved between two lambdas of the same authored method kept its class; the reviewer who updates a
        /// count re-reads that method's sites. A call through a delegate or reflection is not a call site.
        /// </summary>
        private static readonly Dictionary<string, (int Sites, string Class)> Classified = new(StringComparer.Ordinal)
        {
            ["AppUserState::ReadLoopback"] = (1, "FACT: the circuit's loopback fact, prerender fallback"),
            ["SqlTriageAuth::UseSqlTriageAuth"] = (2, "FACT: the per-request Loopback stamp (and proof stamp); EXPOSURE: the Negotiate exposure gate"),
            ["SqlTriageAuth::MapAuthEndpoints"] = (4, "TRANSPORT: /auth/local; TRUST INPUT: /auth/me; EXPOSURE: the Windows challenge mode and /auth/complete's Windows fork"),
            // U8 4b (C4B-02): RenderLoginPage hoists ONE read (2 -> 1) shared by the password form, the
            // not-encrypted banner and the admin link; the LAN transport policy reads it once per request.
            ["SqlTriageAuth::RenderLoginPage"] = (1, "TRANSPORT: the password form (INV-8f) and the not-encrypted banner; display: the local-administrator sign-in link"),
            ["LanTransportPolicy::UseSqlTriageLanTransport"] = (1, "TRANSPORT: the LAN transport policy (INV-8n, C7.3); never a trust input"),
            ["InteractiveAppAdmission::UseSqlTriageAdmission"] = (1, "TRUST INPUT: admission"),
            ["ApiAuthorization::Evaluate"] = (1, "TRUST INPUT: the REST API's tier-3 hatch"),
        };

        [Fact]
        public void Every_loopback_read_is_classified()
        {
            var sites = LoopbackTrustIl.CallsTo(m => LoopbackTrustIl.Is(m, typeof(AppUserState), nameof(AppUserState.IsLoopbackAddress)));
            foreach (var s in sites.OrderBy(s => s.Key, StringComparer.Ordinal).ThenBy(s => s.Method.DeclaringType?.FullName, StringComparer.Ordinal))
                _out.WriteLine($"{s.Key} <- {s.Method.DeclaringType?.FullName}::{s.Method.Name} @IL_{s.Il[s.Index].Offset:x4}");

            var readers = sites.GroupBy(s => s.Key, StringComparer.Ordinal).ToDictionary(g => g.Key, g => g.Count(), StringComparer.Ordinal);

            var unclassified = readers.Keys.Except(Classified.Keys).ToList();
            var stale = Classified.Keys.Except(readers.Keys).ToList();
            var moved = readers.Where(r => Classified.TryGetValue(r.Key, out var c) && c.Sites != r.Value)
                .Select(r => $"{r.Key} has {r.Value} call site(s), classified {Classified[r.Key].Sites}").ToList();
            Assert.True(unclassified.Count == 0,
                "New reader(s) of AppUserState.IsLoopbackAddress: " + string.Join(", ", unclassified)
                + ". Classify each (FACT / TRANSPORT / EXPOSURE / TRUST INPUT). A TRUST INPUT must decide through LoopbackTrust.Qualifies (INV-8h).");
            Assert.True(moved.Count == 0,
                "The number of IsLoopbackAddress call sites in a classified method changed: " + string.Join("; ", moved)
                + ". Classify the new site (a TRUST INPUT must decide through LoopbackTrust.Qualifies, INV-8h), then update the count.");
            Assert.True(stale.Count == 0, "Classified readers no longer present (remove them): " + string.Join(", ", stale));
        }
    }

    /// <summary>
    /// INV-8h, ruling SC-15: the name <c>HostEnvironmentInfo.BrowserHosted</c> was KEPT (no 23-file rename)
    /// as a TEST-ONLY model, so this census proves no shipped code registers it, and that each shipped
    /// browser host registers its flagged static. STRUCTURE: IL.
    /// </summary>
    [PinsNoProductNumber("pins no number: asserts that no product method calls HostEnvironmentInfo.get_BrowserHosted (an emptiness), "
        + "that the callers of get_HeadlessService and get_DesktopServerMode are exactly the two shipped hosts (sets of names), "
        + "that each host passes a constant true as loopbackAdminProof (a presence per call), and that nothing outside "
        + "HostEnvironmentInfo constructs or flags a host (an emptiness; fix-1, gate G1-05/G1-06).")]
    public sealed class HostFlagCensusTests
    {
        private static List<string> CallersOf(string getter)
            => LoopbackTrustIl.CallsTo(m => LoopbackTrustIl.Is(m, typeof(HostEnvironmentInfo), getter))
                .Select(s => SessionSafetyAnalyzer.Root(s.Method.DeclaringType!).Name)
                .Distinct(StringComparer.Ordinal).OrderBy(n => n, StringComparer.Ordinal).ToList();

        [Fact]
        public void No_shipped_host_registers_BrowserHosted()
        {
            var callers = CallersOf("get_" + nameof(HostEnvironmentInfo.BrowserHosted));
            Assert.True(callers.Count == 0,
                "HostEnvironmentInfo.BrowserHosted is a TEST-ONLY model (no local administrator required on loopback); "
                + "product code reads it in: " + string.Join(", ", callers));
        }

        [Fact]
        public void Each_shipped_host_registers_its_flagged_host()
        {
            Assert.Equal(new[] { "WindowsServiceHost" }, CallersOf("get_" + nameof(HostEnvironmentInfo.HeadlessService)));
            Assert.Equal(new[] { "ServerModeService" }, CallersOf("get_" + nameof(HostEnvironmentInfo.DesktopServerMode)));
        }

        /// <summary>
        /// Fix-1, gate G1-06 (mutation GM07): the getter census above sees which statics a host READS, not
        /// what it registers, so <c>new HostEnvironmentInfo { IsBrowserHosted = true }</c> slipped past it.
        /// Only HostEnvironmentInfo itself (its flagged statics) may construct one or set its flags. IL:
        /// every newobj/call of an instance constructor and every call of a flag setter in the product
        /// assembly. Not covered: a DI container constructing the type by reflection.
        /// </summary>
        [Fact]
        public void Only_HostEnvironmentInfo_constructs_or_flags_a_host()
        {
            var setters = new[]
            {
                "set_" + nameof(HostEnvironmentInfo.IsBrowserHosted),
                "set_" + nameof(HostEnvironmentInfo.LoopbackRequiresLocalAdministrator),
                "set_" + nameof(HostEnvironmentInfo.SharesProcessWithDesktopWindow),
            };
            var sites = LoopbackTrustIl.CallsTo(m => m.DeclaringType == typeof(HostEnvironmentInfo)
                                                    && ((m is ConstructorInfo && !m.IsStatic) || setters.Contains(m.Name)));
            Assert.Contains(sites, s => s.Callee is ConstructorInfo);          // not vacuous: the statics construct

            var outside = sites.Where(s => SessionSafetyAnalyzer.Root(s.Method.DeclaringType!) != typeof(HostEnvironmentInfo))
                .Select(s => $"{s.Key} ({s.Method.DeclaringType?.Name}.{s.Method.Name}) -> {s.Callee.Name}")
                .Distinct(StringComparer.Ordinal).ToList();
            Assert.True(outside.Count == 0,
                "Only HostEnvironmentInfo may construct a HostEnvironmentInfo or set its flags; a shipped host registers "
                + "HeadlessService or DesktopServerMode (INV-8h, ruling SC-15). Found: " + string.Join("; ", outside));
        }

        /// <summary>
        /// Fix-1, gate G1-05 (mutation GM06): both shipped browser hosts pass a CONSTANT true for
        /// <c>loopbackAdminProof</c> to AddSqlTriageAuth (registers the proof scheme and Negotiate) and to
        /// ApplyNegotiateProtocolConstraint (pins the HTTPS listener to HTTP/1.1). Dropping it locks the
        /// administrators out of the hatch with Windows sign-in off. IL: every call site in the product
        /// assembly, the argument's producer found by a backward stack walk through straight-line IL; a
        /// producer the walk cannot prove is a failure, never a pass.
        /// </summary>
        [Fact]
        public void Each_shipped_host_passes_loopbackAdminProof_true()
        {
            foreach (var name in new[] { nameof(SqlTriageAuth.AddSqlTriageAuth), nameof(SqlTriageAuth.ApplyNegotiateProtocolConstraint) })
            {
                var sites = LoopbackTrustIl.CallsTo(m => LoopbackTrustIl.Is(m, typeof(SqlTriageAuth), name));
                Assert.Equal(new[] { "ServerModeService", "WindowsServiceHost" },
                    sites.Select(s => SessionSafetyAnalyzer.Root(s.Method.DeclaringType!).Name)
                         .Distinct(StringComparer.Ordinal).OrderBy(n => n, StringComparer.Ordinal).ToArray());

                foreach (var site in sites)
                {
                    var arg = Array.FindIndex(site.Callee.GetParameters(), p => p.Name == "loopbackAdminProof");
                    Assert.True(arg >= 0, $"{name} has no loopbackAdminProof parameter");
                    var producer = LoopbackTrustIl.ProducerOfStaticArg(site, arg);
                    Assert.True(LoopbackTrustIl.IsConstantTrue(producer),
                        $"{name} in {site.Key} ({site.Method.DeclaringType?.Name}.{site.Method.Name}): loopbackAdminProof is "
                        + (producer == null ? "not a provable constant" : producer.Op.Name) + ", expected ldc.i4.1 (INV-8h).");
                }
            }
        }
    }
}
