/* In the name of God, the Merciful, the Compassionate */

#nullable enable

using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using FluentAssertions;
using SQLTriage.Data;
using SQLTriage.Data.Models;
using SQLTriage.Tests.Editions;
using Xunit;
using Xunit.Abstractions;

namespace SQLTriage.Tests
{
    /// <summary>
    /// INV-8q (lane service-first-u8-stage2b, ruling R4, critic C-06), STRUCTURE over the product IL (Release-frozen):
    /// on /fullaudit no path reaches DiagnosticScriptRunner.ExecuteScriptAsync except through a *Confirmed method, and
    /// those run only from the confirm dialog's "Install and run". Names are PINNED, never a suffix match (OnPdfConfirmed
    /// exists). Each row asserts an exact set or an exact absence, with a liveness floor, so an empty walk fails.
    /// </summary>
    public class FullAuditEntryPointCensusTests
    {
        private readonly ITestOutputHelper _out;
        public FullAuditEntryPointCensusTests(ITestOutputHelper output) => _out = output;

        private const string Page = "SQLTriage.Pages.FullAudit";
        private static readonly string[] Confirmed =
        {
            "RunSelectedScriptsConfirmed", "RunScriptConfirmed", "RunAgainstAllServersConfirmed", "RunAgainstAllServersParallelConfirmed",
        };
        private static readonly string[] EntryHandlers = { "RunSelectedScripts", "RunScript", "RequestRunAllServers" };

        private static Type FullAudit => ProductIl.Product.GetType(Page, throwOnError: true)!;

        private void Frozen() => ProductAssemblyBuildConfiguration.RequireTheBuildConfigurationTheseNumbersWereFrozenIn(
            ProductIl.Product, _out, "the exact caller set of ExecuteScriptAsync and the ldftn/call shape of FullAudit's entry points (2026-10-12, Release)");

        /// <summary>Every (owner, opcode, callee) in the product: call/callvirt/newobj/ldftn/ldvirtftn with the opcode kept.</summary>
        private static IEnumerable<(ProductIl.Owner Owner, MethodBase Body, OpCode Op, MethodBase Callee)> Ops()
        {
            foreach (var t in ProductIl.Types(ProductIl.Product))
                foreach (var m in ProductIl.Methods(t))
                {
                    byte[]? il = null;
                    try { il = m.GetMethodBody()?.GetILAsByteArray(); } catch { }
                    if (il is not { Length: > 0 }) continue;
                    ProductIl.Owner? owner = null;
                    foreach (var ins in SessionSafetyAnalyzer.Decode(il))
                    {
                        if (ins.Op.OperandType != OperandType.InlineMethod) continue;
                        var callee = SessionSafetyAnalyzer.Resolve(m.Module, ins.Token, m);
                        if (callee is null) continue;
                        owner ??= ProductIl.OwnerOf(m);
                        yield return (owner, m, ins.Op, callee);
                    }
                }
        }

        private static bool IsConfirmed(MethodBase c) => c.DeclaringType?.FullName == Page && Confirmed.Contains(c.Name);

        /// <summary>(1)+(2) The owners that call ExecuteScriptAsync are EXACTLY the four *Confirmed methods and
        /// ExecuteAllEnabledScriptsAsync, which itself has no product caller.</summary>
        [Fact]
        public void Only_the_Confirmed_methods_reach_the_runner()
        {
            Frozen();
            var callers = ProductIl.AllCalls()
                .Where(x => ProductIl.Is(x.Callee, typeof(DiagnosticScriptRunner), nameof(DiagnosticScriptRunner.ExecuteScriptAsync)))
                .Select(x => ProductIl.OwnerOf(x.Caller).Key).Distinct().OrderBy(k => k, StringComparer.Ordinal).ToList();
            foreach (var c in callers) _out.WriteLine("caller: " + c);
            callers.Should().BeEquivalentTo(Confirmed.Select(n => Page + "." + n)
                .Append("SQLTriage.Data.DiagnosticScriptRunner.ExecuteAllEnabledScriptsAsync"));

            ProductIl.AllCalls().Where(x => ProductIl.Is(x.Callee, typeof(DiagnosticScriptRunner), nameof(DiagnosticScriptRunner.ExecuteAllEnabledScriptsAsync)))
                .Select(x => ProductIl.OwnerOf(x.Caller).Key).Should().BeEmpty("ExecuteAllEnabledScriptsAsync has no product caller, so it is no unconfirmed path");
        }

        /// <summary>(3) No call/callvirt of a *Confirmed method exists anywhere; a pointer to one (ldftn, the delegate handed
        /// to AskThenRun) is taken only in the three entry handlers, never in a BuildRenderTree-owned body.</summary>
        [Fact]
        public void Confirmed_methods_are_only_handed_to_AskThenRun()
        {
            Frozen();
            var ops = Ops().Where(x => IsConfirmed(x.Callee)).ToList();
            foreach (var x in ops) _out.WriteLine($"{x.Op.Name} {x.Callee.Name} in {x.Owner.Key} ({x.Body.Name})");
            ops.Should().NotBeEmpty("liveness: the *Confirmed methods are referenced");
            ops.Where(x => x.Op == OpCodes.Call || x.Op == OpCodes.Callvirt).Should().BeEmpty(
                "nothing calls a *Confirmed method directly; only the parked delegate runs it");
            var ldftn = ops.Where(x => x.Op == OpCodes.Ldftn || x.Op == OpCodes.Ldvirtftn).ToList();
            ldftn.Select(x => x.Owner.Name).Distinct().Should().BeEquivalentTo(EntryHandlers);
            ldftn.Select(x => x.Callee.Name).Distinct().Should().BeEquivalentTo(Confirmed, "each *Confirmed is parked by an entry handler");

            foreach (var h in EntryHandlers)
                Ops().Where(x => x.Owner.Key == Page + "." + h)
                    .Should().Contain(x => x.Callee.DeclaringType!.FullName == Page && x.Callee.Name == "AskThenRun", $"{h} asks first");
        }

        /// <summary>(4) The parked run (_pendingRun) is invoked (ldfld _pendingRun and Func`2.Invoke in one body) only in
        /// OnConfirmInstallAndRun, and BuildRenderTree wires that handler (ldftn) to the dialog.</summary>
        [Fact]
        public void The_parked_run_is_invoked_only_by_Install_and_run()
        {
            Frozen();
            var field = FullAudit.GetField("_pendingRun", BindingFlags.Instance | BindingFlags.NonPublic)!;
            field.Should().NotBeNull();
            var invokers = new HashSet<string>(StringComparer.Ordinal);
            var loaders = 0;
            foreach (var t in ProductIl.Types(ProductIl.Product))
                foreach (var m in ProductIl.Methods(t))
                {
                    var loads = ProductIl.Fields(m).Any(f => f.Op == OpCodes.Ldfld && f.Field == field);
                    if (!loads) continue;
                    loaders++;
                    if (ProductIl.Callees(m).Any(c => c.Name == "Invoke" && c.DeclaringType is { IsGenericType: true } dt
                            && dt.GetGenericTypeDefinition() == typeof(Func<,>)))
                        invokers.Add(ProductIl.OwnerOf(m).Name);
                }
            loaders.Should().BeGreaterThan(0, "liveness: the field is read");
            invokers.Should().BeEquivalentTo(new[] { "OnConfirmInstallAndRun" });

            Ops().Where(x => x.Owner.Key == Page + ".BuildRenderTree" && (x.Op == OpCodes.Ldftn || x.Op == OpCodes.Ldvirtftn))
                .Select(x => x.Callee.Name).Should().Contain("OnConfirmInstallAndRun", "the dialog's OnInstallAndRun is wired to it");
        }

        /// <summary>Gate GT-03 (fix-1), mutation GA2: OnConfirmInstallAndRun runs the parked delegate, so calling it IS
        /// running the scripts. It is referenced ONLY as a pointer (ldftn) taken in BuildRenderTree for the dialog's
        /// "Install and run"; a call/callvirt anywhere, or a pointer taken in any other body, is an unconfirmed path.</summary>
        [Fact]
        public void Install_and_run_is_only_wired_to_the_dialog()
        {
            Frozen();
            var refs = Ops().Where(x => x.Callee.DeclaringType?.FullName == Page && x.Callee.Name == "OnConfirmInstallAndRun").ToList();
            foreach (var x in refs) _out.WriteLine($"{x.Op.Name} OnConfirmInstallAndRun in {x.Owner.Key} ({x.Body.Name})");
            refs.Should().NotBeEmpty("liveness: the dialog is wired to OnConfirmInstallAndRun");
            refs.Should().OnlyContain(x => (x.Op == OpCodes.Ldftn || x.Op == OpCodes.Ldvirtftn) && x.Owner.Key == Page + ".BuildRenderTree",
                "only the dialog's Install and run may reach the parked run");
        }

        /// <summary>Gate GT-03 (fix-1), mutation GA1: a *Confirmed method held in a LOCAL delegate escapes the ldftn rule
        /// (the pointer is taken in an entry handler, which is allowed). So on the page, the ONLY body that invokes a
        /// delegate shaped like a *Confirmed method (Task Invoke(bool)) is OnConfirmInstallAndRun.</summary>
        [Fact]
        public void Only_Install_and_run_invokes_a_run_delegate()
        {
            Frozen();
            static bool IsRunDelegateInvoke(MethodBase c) =>
                c.Name == "Invoke" && c.DeclaringType is { } dt && dt.IsSubclassOf(typeof(MulticastDelegate))
                && c is MethodInfo mi && mi.ReturnType == typeof(System.Threading.Tasks.Task)
                && mi.GetParameters() is { Length: 1 } ps && ps[0].ParameterType == typeof(bool);
            var invokers = Ops().Where(x => x.Owner.Key.StartsWith(Page + ".", StringComparison.Ordinal) && IsRunDelegateInvoke(x.Callee))
                .Select(x => x.Owner.Name).Distinct().ToList();
            foreach (var i in invokers) _out.WriteLine("run-delegate invoker: " + i);
            invokers.Should().BeEquivalentTo(new[] { "OnConfirmInstallAndRun" },
                "no entry handler, and nothing else on the page, runs a *Confirmed delegate itself");
        }

        /// <summary>(5) Every *Confirmed method checks MayRun and still reads NotRunReason or RefusalOf (INV-U5a-12).</summary>
        [Fact]
        public void Every_Confirmed_method_checks_MayRun_and_reads_the_refusal()
        {
            Frozen();
            var mayRun = FullAudit.GetProperty("MayRun", BindingFlags.Instance | BindingFlags.NonPublic)!.GetMethod!;
            var notRun = typeof(ScriptExecutionResult).GetProperty(nameof(ScriptExecutionResult.NotRunReason))!.GetMethod!;
            foreach (var name in Confirmed)
            {
                var callees = Ops().Where(x => x.Owner.Key == Page + "." + name).Select(x => x.Callee).ToList();
                callees.Should().NotBeEmpty($"liveness: {name} exists");
                callees.Should().Contain(mayRun, $"{name} checks MayRun");
                callees.Should().Contain(c => c == notRun || c.Name == "RefusalOf", $"{name} reads the refusal");
            }
        }
    }
}
