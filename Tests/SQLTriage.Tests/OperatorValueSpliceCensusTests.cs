/* In the name of God, the Merciful, the Compassionate */

#nullable enable

using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using FluentAssertions;
using Microsoft.Data.SqlClient;
using Xunit;
using Xunit.Abstractions;

namespace SQLTriage.Tests;

/// <summary>
/// INV-8a (lane service-first-u8, narrowed by ruling R5b): no value an operator types into the Best Practice page
/// or the Ola deploy reaches a monitored server as SQL text; it reaches it only as a bound parameter or a typed
/// variable. STRUCTURAL census over the compiled product assembly (generation rule 2b; critic B-10's form).
///
/// <para><b>The rule.</b> In <c>SQLTriage.Pages.BestPractice</c> and <c>SQLTriage.Pages.ScheduledTasks</c> and every
/// type nested in them (closures, lambdas, async state machines), every <c>SqlCommand.set_CommandText</c> call and
/// every <c>newobj SqlCommand(string, ...)</c> takes a value whose producing instruction, after at most ONE
/// stloc/ldloc or stfld/ldfld hop, is <c>ldstr</c>, <c>BestPracticeBatchBuilder.BatchPlan::get_SetupSql</c>, a
/// <c>get_Current</c> over strings whose ENUMERATOR was stored (one hop) from <c>GetEnumerator</c> called directly on
/// <c>BatchPlan::get_Batches</c> (gate 1 G1-01: a projection over the batches no longer passes), or a <c>get_Item</c>
/// over strings in a method that reads <c>BatchPlan::get_Batches</c>. In the two
/// builders (<c>BestPracticeBatchBuilder</c>, <c>OlaHeaderBinder</c>) the only command text is
/// <c>BestPracticeBatchBuilder.SeedSqlFor</c>, whose parameters are all <c>int</c>, so no value can reach it.
/// Anything the backward stack walk cannot trace (a branch inside the expression) is an offender: fail closed.</para>
///
/// <para><b>Profiles.</b> Both legs, never skipped. FULL: both page types present, each with at least one site and at
/// least one batch-loop site. COMMUNITY: BestPractice absent (premium); ScheduledTasks absent unless the operations
/// module is compiled in, and if it is, its sites are held to the same rule. Module flags are read off the product's
/// <c>BuildModules</c> constants, as CommunitySurfaceCensusTests does.</para>
///
/// <para><b>Limits.</b> It reads SqlCommand sinks only, in the two pages and the two builders; other SQL sinks and
/// other pages are change U8c's census. The TRIPWIRE twin over the page sources is <c>OperatorValueSpliceTripwireTests</c>.</para>
/// </summary>
// Lane service-first-u8 (INV-8a, INV-8b): IL reads that assert sets, presences and emptiness only.
[PinsNoProductNumber("pins no number: asserts which page and builder types are present per profile (booleans), that each present "
    + "page has at least one SqlCommand site and a batch-loop site (presences), and that the offender list is empty; "
    + "every site it prints is information.")]
public sealed class OperatorValueSpliceCensusTests
{
    private readonly ITestOutputHelper _out;
    public OperatorValueSpliceCensusTests(ITestOutputHelper output) => _out = output;

    private static Assembly Product => typeof(SQLTriage.Data.BuildModules).Assembly;

    internal const string PlanTypeName = "SQLTriage.Data.Services.BestPracticeBatchBuilder+BatchPlan";
    internal const string BuilderTypeName = "SQLTriage.Data.Services.BestPracticeBatchBuilder";
    internal const string OlaTypeName = "SQLTriage.Data.Services.OlaHeaderBinder";

    private static bool Module(string name)
    {
        var f = typeof(SQLTriage.Data.BuildModules).GetField(name, BindingFlags.Public | BindingFlags.Static);
        (f is { IsLiteral: true } && f.GetRawConstantValue() is bool).Should().BeTrue($"BuildModules.{name} must be a literal bool");
        return (bool)f!.GetRawConstantValue()!;
    }

    [Fact]
    public void Page_command_text_comes_only_from_the_batch_builder()
    {
        var premium = Module("Premium");
        var operations = Module("Operations");
        var bp = Product.GetType("SQLTriage.Pages.BestPractice");
        var st = Product.GetType("SQLTriage.Pages.ScheduledTasks");
        var builder = Product.GetType(BuilderTypeName);
        var ola = Product.GetType(OlaTypeName);
        _out.WriteLine($"Premium={premium} Operations={operations} BestPractice={bp is not null} ScheduledTasks={st is not null} builder={builder is not null} ola={ola is not null}");

        (bp is null).Should().Be(!premium, "Pages/BestPractice.razor is Content-Removed exactly when Premium is off");
        (builder is null).Should().Be(!premium, "BestPracticeBatchBuilder.cs is Compile-Removed exactly when Premium is off");
        (ola is null).Should().Be(!premium, "OlaHeaderBinder.cs is Compile-Removed exactly when Premium is off");
        (st is null).Should().Be(!operations, "Pages/ScheduledTasks.razor is Content-Removed exactly when Operations is off");

        var offenders = new List<string>();
        foreach (var page in new[] { bp, st }.Where(t => t is not null))
        {
            var sites = SpliceIl.Scan(page!, allowSeed: false);
            foreach (var s in sites) _out.WriteLine($"{page!.Name}: {s}");
            sites.Should().NotBeEmpty($"{page!.Name} must have at least one SqlCommand site, or the census is vacuous");
            if (premium)
                sites.Should().Contain(s => s.Ok && s.Producer.Contains("get_Current"),
                    $"{page!.Name} must run the builder's batches in a loop on the full build");
            offenders.AddRange(sites.Where(s => !s.Ok).Select(s => $"{page!.Name}: {s}"));
        }

        if (premium)
        {
            var seed = builder!.GetMethod("SeedSqlFor", BindingFlags.NonPublic | BindingFlags.Public | BindingFlags.Static);
            seed.Should().NotBeNull("the seed text has one source, BestPracticeBatchBuilder.SeedSqlFor");
            seed!.GetParameters().Should().OnlyContain(p => p.ParameterType == typeof(int),
                "SeedSqlFor takes only counts, so no operator value can reach the seed INSERT's text");
            var builderSites = SpliceIl.Scan(builder, allowSeed: true).Concat(SpliceIl.Scan(ola!, allowSeed: true)).ToList();
            foreach (var s in builderSites) _out.WriteLine($"builder: {s}");
            builderSites.Should().Contain(s => s.Ok && s.Producer.Contains("SeedSqlFor"), "the seed site must be found");
            offenders.AddRange(builderSites.Where(s => !s.Ok).Select(s => $"builder: {s}"));
        }

        offenders.Should().BeEmpty("every command text in the Best Practice and Ola deploy paths must come from the batch builder " +
            "(INV-8a). Offenders:\n" + string.Join("\n", offenders));
    }

    /// <summary>The rule's own red: specimens compiled into THIS assembly that splice a value.</summary>
    [Fact]
    public void Census_flags_splice_specimens_and_passes_the_constant_one()
    {
        var sites = SpliceIl.Scan(typeof(SpliceSpecimens), allowSeed: false);
        foreach (var s in sites) _out.WriteLine(s.ToString());
        sites.Where(s => !s.Ok).Select(s => s.Where).Distinct().Should().BeEquivalentTo(new[]
        {
            "SpliceSpecimens.Replaced", "SpliceSpecimens.Interpolated", "SpliceSpecimens.CtorReplaced", "SpliceSpecimens.ViaLocal",
        });
        sites.Where(s => s.Ok).Select(s => s.Where).Should().BeEquivalentTo(new[] { "SpliceSpecimens.Constant" });
    }

    /// <summary>
    /// Gate 1 G1-01: a <c>get_Current</c> passes only when its enumerator comes straight from the plan's batches.
    /// A LINQ projection over the batches (gate 1's G01 shape) is red; the plain loop is green. Uses a specimen plan
    /// type, because the real BatchPlan is Compile-Removed from the community build.
    /// </summary>
    [Fact]
    public void Census_flags_a_projection_over_the_batches_and_passes_the_plain_loop()
    {
        var sites = SpliceIl.Scan(typeof(BatchLoopSpecimens), allowSeed: false, planTypeName: typeof(BatchLoopSpecimens.SpecimenPlan).FullName!);
        foreach (var s in sites) _out.WriteLine(s.ToString());
        sites.Where(s => !s.Ok).Select(s => s.Where).Distinct().Should().BeEquivalentTo(new[] { "BatchLoopSpecimens.ProjectedBatches" });
        sites.Where(s => s.Ok).Select(s => s.Where).Distinct().Should().BeEquivalentTo(new[] { "BatchLoopSpecimens.PlainLoop" });
        sites.Single(s => s.Ok).Producer.Should().Contain("get_Current");
    }

    internal static class BatchLoopSpecimens
    {
        internal sealed record SpecimenPlan(string SetupSql, IReadOnlyList<string> Batches);

        internal static void PlainLoop(SqlCommand cmd, SpecimenPlan plan)
        {
            foreach (var batch in plan.Batches) cmd.CommandText = batch;
        }

        internal static void ProjectedBatches(SqlCommand cmd, SpecimenPlan plan, string v)
        {
            foreach (var batch in plan.Batches.Select(b => string.Concat("DECLARE @sqlt_v nvarchar(4000) = N'", v, "'; ", b)))
                cmd.CommandText = batch;
        }
    }

    internal static class SpliceSpecimens
    {
        internal static void Replaced(SqlCommand cmd, string sql, string v) => cmd.CommandText = sql.Replace("{{@P}}", v);
        internal static void Interpolated(SqlCommand cmd, string v) => cmd.CommandText = $"SELECT {v}";
        internal static SqlCommand CtorReplaced(string sql, SqlConnection c, string v) => new SqlCommand(sql.Replace("x", v), c);
        internal static void ViaLocal(SqlCommand cmd, string v) { var s = "SELECT " + v; cmd.CommandText = s; }
        internal static void Constant(SqlCommand cmd) => cmd.CommandText = "SELECT 1";
    }
}

/// <summary>The IL reading behind <see cref="OperatorValueSpliceCensusTests"/>: a backward stack walk from each sink.</summary>
internal static class SpliceIl
{
    internal sealed record Site(string Where, int Offset, string Sink, string Producer, bool Ok)
    {
        public override string ToString() => $"{Where} +0x{Offset:X4} {Sink} <- {Producer} : {(Ok ? "ok" : "OFFENDER")}";
    }

    internal static List<Site> Scan(Type root, bool allowSeed, string planTypeName = OperatorValueSpliceCensusTests.PlanTypeName)
    {
        var family = Family(root).ToList();
        var methods = family.SelectMany(I1ConfigStoreAnalyzer.DeclaredMethods)
            .Select(m => (M: m, Il: I1ConfigStoreAnalyzer.IlOf(m)))
            .Where(x => x.Il is not null)
            .Select(x => (x.M, Ins: SessionSafetyAnalyzer.Decode(x.Il!)))
            .ToList();
        var sites = new List<Site>();
        foreach (var (m, ins) in methods)
        {
            for (int i = 0; i < ins.Count; i++)
            {
                var x = ins[i];
                if (x.Op != OpCodes.Call && x.Op != OpCodes.Callvirt && x.Op != OpCodes.Newobj) continue;
                var callee = SessionSafetyAnalyzer.Resolve(m.Module, x.Token, m);
                if (callee is null) continue;
                int need;
                string sink;
                if (callee.Name == "set_CommandText" && IsCommand(callee.DeclaringType)) { need = 0; sink = "set_CommandText"; }
                else if (x.Op == OpCodes.Newobj && callee is ConstructorInfo && callee.DeclaringType == typeof(SqlCommand)
                         && callee.GetParameters() is { Length: > 0 } ps && ps[0].ParameterType == typeof(string))
                { need = ps.Length - 1; sink = "new SqlCommand(string, ...)"; }
                else continue;

                var where = root.Name + "." + SessionSafetyAnalyzer.OriginName(m);
                var p = Producer(ins, i, need, m);
                var (ok, why) = Judge(p, ins, m, methods, allowSeed, planTypeName, hop: true);
                sites.Add(new Site(where, x.Offset, sink, why, ok));
            }
        }
        return sites;
    }

    private static IEnumerable<Type> Family(Type t)
    {
        yield return t;
        foreach (var n in t.GetNestedTypes(BindingFlags.Public | BindingFlags.NonPublic))
            foreach (var x in Family(n)) yield return x;
    }

    private static bool IsCommand(Type? t) =>
        t is not null && (typeof(System.Data.IDbCommand).IsAssignableFrom(t) || t == typeof(System.Data.Common.DbCommand));

    /// <summary>The index of the instruction that pushed the value <paramref name="need"/> slots below the top of the
    /// stack as it stands just before instruction <paramref name="at"/>; -1 when untraceable.</summary>
    internal static int Producer(List<SessionSafetyAnalyzer.Instr> ins, int at, int need, MethodBase ctx)
    {
        for (int j = at - 1; j >= 0; j--)
        {
            var x = ins[j];
            var fc = x.Op.FlowControl;
            if (fc is FlowControl.Branch or FlowControl.Cond_Branch or FlowControl.Return or FlowControl.Throw) return -1;
            int pop, push;
            if (x.Op == OpCodes.Call || x.Op == OpCodes.Callvirt || x.Op == OpCodes.Newobj)
            {
                var c = SessionSafetyAnalyzer.Resolve(ctx.Module, x.Token, ctx);
                if (c is null) return -1;
                var n = c.GetParameters().Length;
                if (x.Op == OpCodes.Newobj) { pop = n; push = 1; }
                else
                {
                    pop = n + (c.IsStatic ? 0 : 1);
                    push = c is MethodInfo mi && mi.ReturnType != typeof(void) ? 1 : 0;
                }
            }
            else if (x.Op.StackBehaviourPop == StackBehaviour.Varpop || x.Op.StackBehaviourPush == StackBehaviour.Varpush) return -1;
            else { pop = Pop(x.Op); push = Push(x.Op); }

            if (need < push)
                return x.Op == OpCodes.Dup ? Producer(ins, j, 0, ctx) : j;
            need = need - push + pop;
        }
        return -1;
    }

    private static (bool Ok, string Why) Judge(int p, List<SessionSafetyAnalyzer.Instr> ins, MethodBase m,
        List<(MethodBase M, List<SessionSafetyAnalyzer.Instr> Ins)> methods, bool allowSeed, string plan, bool hop)
    {
        if (p < 0) return (false, "untraceable");
        var x = ins[p];
        if (x.Op == OpCodes.Ldstr) return (true, "ldstr");
        // A STORE of null (an async state machine clears its hoisted locals on completion) carries no value.
        if (x.Op == OpCodes.Ldnull && !hop) return (true, "ldnull");
        if (x.Op == OpCodes.Call || x.Op == OpCodes.Callvirt)
        {
            var c = SessionSafetyAnalyzer.Resolve(m.Module, x.Token, m);
            var name = (c?.DeclaringType?.FullName ?? "?") + "::" + c?.Name;
            if (c is null) return (false, "unresolved call");
            if (c.Name == "get_SetupSql" && c.DeclaringType?.FullName == plan) return (true, name);
            if (allowSeed && c.Name == "SeedSqlFor" && c.DeclaringType?.FullName == OperatorValueSpliceCensusTests.BuilderTypeName) return (true, name);
            if (c.Name == "get_Current" && c is MethodInfo cur && cur.ReturnType == typeof(string)
                && EnumeratorFromBatches(ins, p, m, methods, plan))
                return (true, name + " over Plan::get_Batches");
            if (c.Name == "get_Item" && c is MethodInfo mi && mi.ReturnType == typeof(string)
                && ReadsBatches(ins, m, plan))
                return (true, name + " over Plan::get_Batches");
            return (false, name);
        }
        if (hop && LocalIndex(x, load: true) is { } loc)
        {
            var stores = Enumerable.Range(0, ins.Count).Where(k => LocalIndex(ins[k], load: false) == loc).ToList();
            if (stores.Count == 0) return (false, $"ldloc {loc} with no store");
            foreach (var k in stores)
            {
                var (ok, why) = Judge(Producer(ins, k, 0, m), ins, m, methods, allowSeed, plan, hop: false);
                if (!ok) return (false, $"ldloc {loc} <- {why}");
            }
            return (true, $"ldloc {loc} <- " + Judge(Producer(ins, stores[0], 0, m), ins, m, methods, allowSeed, plan, false).Why);
        }
        if (hop && (x.Op == OpCodes.Ldfld || x.Op == OpCodes.Ldsfld))
        {
            var f = ResolveField(m, x.Token);
            if (f is null) return (false, "unresolved field");
            var whys = new List<string>();
            foreach (var (om, oins) in methods)
                for (int k = 0; k < oins.Count; k++)
                {
                    if (oins[k].Op != OpCodes.Stfld && oins[k].Op != OpCodes.Stsfld) continue;
                    if (ResolveField(om, oins[k].Token) is not { } g || g != f) continue;
                    var (ok, why) = Judge(Producer(oins, k, 0, om), oins, om, methods, allowSeed, plan, hop: false);
                    if (!ok) return (false, $"ldfld {f.Name} <- {why}");
                    if (why != "ldnull") whys.Add(why);
                }
            return whys.Count == 0 ? (false, $"ldfld {f.Name} with no store") : (true, $"ldfld {f.Name} <- {whys[0]}");
        }
        return (false, x.Op.Name);
    }

    private static bool ReadsBatches(List<SessionSafetyAnalyzer.Instr> ins, MethodBase m, string plan) =>
        ins.Any(x => (x.Op == OpCodes.Call || x.Op == OpCodes.Callvirt)
                     && SessionSafetyAnalyzer.Resolve(m.Module, x.Token, m) is { Name: "get_Batches" } c
                     && c.DeclaringType?.FullName == plan);

    /// <summary>
    /// Gate 1 G1-01: true when the receiver of the <c>get_Current</c> at <paramref name="current"/> is an enumerator
    /// held in ONE local or field, and every non-null store into it is <c>GetEnumerator</c> called directly on
    /// <c>Plan::get_Batches</c>. Anything else (a projection, a second hop, a struct enumerator) fails closed.
    /// </summary>
    private static bool EnumeratorFromBatches(List<SessionSafetyAnalyzer.Instr> ins, int current, MethodBase m,
        List<(MethodBase M, List<SessionSafetyAnalyzer.Instr> Ins)> methods, string plan)
    {
        var r = Producer(ins, current, 0, m);
        if (r < 0) return false;
        var stores = new List<(List<SessionSafetyAnalyzer.Instr> Ins, int At, MethodBase M)>();
        if (LocalIndex(ins[r], load: true) is { } loc)
        {
            for (int k = 0; k < ins.Count; k++)
                if (LocalIndex(ins[k], load: false) == loc) stores.Add((ins, k, m));
        }
        else if (ins[r].Op == OpCodes.Ldfld && ResolveField(m, ins[r].Token) is { } f)
        {
            foreach (var (om, oins) in methods)
                for (int k = 0; k < oins.Count; k++)
                    if (oins[k].Op == OpCodes.Stfld && ResolveField(om, oins[k].Token) is { } g && g == f) stores.Add((oins, k, om));
        }
        else return false;

        int fromBatches = 0;
        foreach (var (sins, at, sm) in stores)
        {
            var v = Producer(sins, at, 0, sm);
            if (v < 0) return false;
            if (sins[v].Op == OpCodes.Ldnull) continue;   // an async state machine clears the hoisted enumerator
            if (sins[v].Op != OpCodes.Call && sins[v].Op != OpCodes.Callvirt) return false;
            if (SessionSafetyAnalyzer.Resolve(sm.Module, sins[v].Token, sm) is not { Name: "GetEnumerator" }) return false;
            var src = Producer(sins, v, 0, sm);
            if (src < 0 || (sins[src].Op != OpCodes.Call && sins[src].Op != OpCodes.Callvirt)) return false;
            if (SessionSafetyAnalyzer.Resolve(sm.Module, sins[src].Token, sm) is not { Name: "get_Batches" } gb
                || gb.DeclaringType?.FullName != plan) return false;
            fromBatches++;
        }
        return fromBatches > 0;
    }

    private static FieldInfo? ResolveField(MethodBase m, int token)
    {
        try { return m.Module.ResolveField(token); } catch { return null; }
    }

    private static int? LocalIndex(SessionSafetyAnalyzer.Instr x, bool load)
    {
        var n = x.Op.Name;
        var prefix = load ? "ldloc" : "stloc";
        if (!n.StartsWith(prefix, StringComparison.Ordinal) || n.StartsWith("ldloca", StringComparison.Ordinal)) return null;
        if (n.Length == prefix.Length + 2 && n[prefix.Length] == '.' && char.IsDigit(n[prefix.Length + 1])) return n[prefix.Length + 1] - '0';
        return x.Operand;
    }

    private static int Pop(OpCode op) => op.StackBehaviourPop switch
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

    private static int Push(OpCode op) => op.StackBehaviourPush switch
    {
        StackBehaviour.Push0 => 0,
        StackBehaviour.Push1 or StackBehaviour.Pushi or StackBehaviour.Pushi8
            or StackBehaviour.Pushr4 or StackBehaviour.Pushr8 or StackBehaviour.Pushref => 1,
        StackBehaviour.Push1_push1 => 2,
        _ => 0,
    };
}
