/* In the name of God, the Merciful, the Compassionate */

using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;

namespace SQLTriage.Tests;

/// <summary>
/// The product assembly's call graph, read from IL with the house decoder (<see cref="I1ConfigStoreAnalyzer"/>) and
/// folded with the house owner rule (<see cref="CredentialProtectionCallerCensusTests.Census.OwnerOf"/>): a state
/// machine's MoveNext and a lambda or local function count as the method a person wrote. STRUCTURE, not characters:
/// every edge is a decoded call/callvirt/newobj/ldftn instruction resolved to a method. Shared by the two lane
/// service-first-U3 censuses, NotifyPolicyCensusTests and CommunityBackgroundQueryCensusTests.
/// </summary>
internal sealed class U3IlGraph
{
    internal sealed record Call(MethodBase Caller, int Offset, MethodBase Callee);

    internal Assembly Asm { get; }
    internal IReadOnlyList<Type> Types { get; }
    internal IReadOnlyDictionary<Type, MethodBase> Machines { get; }
    internal List<string> Unresolved { get; } = new();

    private readonly Dictionary<MethodBase, List<Call>> _callsOf = new();
    private readonly Dictionary<MethodBase, List<MethodBase>> _moveNextOf = new();

    private static readonly HashSet<short> CallOps = new()
    {
        OpCodes.Call.Value, OpCodes.Callvirt.Value, OpCodes.Newobj.Value, OpCodes.Ldftn.Value, OpCodes.Ldvirtftn.Value,
    };

    private static readonly Dictionary<Assembly, U3IlGraph> ByAssembly = new();
    private static readonly object CacheLock = new();

    /// <summary>The product assembly's graph, built once per test process (<see cref="For"/> of the product).</summary>
    internal static U3IlGraph Product() => For(typeof(SQLTriage.Data.Services.AlertRouting).Assembly);

    /// <summary>Any assembly's graph, built once per test process and assembly. Additive (lane bundle-census-blind-spots
    /// fix round 1, FR2): the IL write arm's specimen facts (<c>RbacPageGateCensusTests.IlWriteArmSpecimens</c>) read the
    /// TEST assembly's graph through it; every existing user still reads <see cref="Product"/>.</summary>
    internal static U3IlGraph For(Assembly asm)
    {
        lock (CacheLock)
        {
            if (!ByAssembly.TryGetValue(asm, out var g)) ByAssembly[asm] = g = new U3IlGraph(asm);
            return g;
        }
    }

    private U3IlGraph(Assembly asm)
    {
        Asm = asm;
        Types = I1ConfigStoreAnalyzer.TypesOf(asm);
        var machines = new Dictionary<Type, MethodBase>();
        foreach (var t in Types)
            foreach (var m in I1ConfigStoreAnalyzer.DeclaredMethods(t))
            {
                try
                {
                    var a = m.GetCustomAttribute<AsyncStateMachineAttribute>();
                    if (a?.StateMachineType != null) machines[a.StateMachineType] = m;
                    var i = m.GetCustomAttribute<IteratorStateMachineAttribute>();
                    if (i?.StateMachineType != null) machines[i.StateMachineType] = m;
                }
                catch (Exception) { /* a method that cannot report its attributes folds nothing */ }
            }
        Machines = machines;

        foreach (var kv in machines)
        {
            if (!_moveNextOf.TryGetValue(kv.Value, out var list)) _moveNextOf[kv.Value] = list = new List<MethodBase>();
            list.AddRange(I1ConfigStoreAnalyzer.DeclaredMethods(kv.Key).Where(x => x.Name == "MoveNext"));
        }

        foreach (var t in Types)
            foreach (var m in I1ConfigStoreAnalyzer.DeclaredMethods(t))
            {
                var il = I1ConfigStoreAnalyzer.IlOf(m);
                if (il == null || il.Length == 0) continue;
                var calls = new List<Call>();
                foreach (var ins in I1ConfigStoreAnalyzer.Decode(il))
                {
                    if (ins.Op.OperandType != OperandType.InlineMethod || !CallOps.Contains(ins.Op.Value)) continue;
                    var callee = I1ConfigStoreAnalyzer.Resolve(m.Module, ins.Token, m);
                    if (callee == null)
                    {
                        Unresolved.Add($"{t.FullName}.{m.Name} +0x{ins.Offset:X4} {ins.Op.Name} 0x{ins.Token:X8}");
                        continue;
                    }
                    calls.Add(new Call(m, ins.Offset, callee));
                }
                _callsOf[m] = calls;
            }
    }

    /// <summary>The raw (unfolded) call instructions of one method body, in IL order.</summary>
    internal IReadOnlyList<Call> CallsOf(MethodBase m) => _callsOf.TryGetValue(m, out var c) ? c : Array.Empty<Call>();

    /// <summary>A method's own IL plus, for an async or iterator kickoff method, its state machine's MoveNext, in
    /// that order. This is the body a person wrote.</summary>
    internal IEnumerable<Call> BodyCalls(MethodBase m)
    {
        foreach (var c in CallsOf(m)) yield return c;
        if (_moveNextOf.TryGetValue(m, out var moves))
            foreach (var mv in moves)
                foreach (var c in CallsOf(mv)) yield return c;
    }

    internal MethodBase OwnerOf(MethodBase m) => CredentialProtectionCallerCensusTests.Census.OwnerOf(m, Machines);

    /// <summary>An async or iterator kickoff method's state-machine MoveNext(s); empty for any other method. Additive
    /// (lane bundle-census-blind-spots, InjectedServiceIl.Pieces): no existing member changed.</summary>
    internal IReadOnlyList<MethodBase> MoveNextsOf(MethodBase m) =>
        _moveNextOf.TryGetValue(m, out var moves) ? moves : Array.Empty<MethodBase>();

    /// <summary>The outermost declaring type, so a closure or state machine counts as its declaring type.</summary>
    internal static Type Root(Type t)
    {
        var cur = t;
        while (cur.DeclaringType != null) cur = cur.DeclaringType;
        return cur;
    }

    internal static string Name(MethodBase m) => (m.DeclaringType == null ? "?" : Root(m.DeclaringType).FullName) + "." + m.Name;

    /// <summary>Every call instruction in the product whose callee satisfies <paramref name="match"/>, with the
    /// caller folded to the method a person wrote.</summary>
    internal IEnumerable<(MethodBase Owner, Call Call)> CallersOf(Func<MethodBase, bool> match)
    {
        foreach (var kv in _callsOf)
            foreach (var c in kv.Value)
                if (match(c.Callee)) yield return (OwnerOf(kv.Key), c);
    }

    internal bool IsProduct(MethodBase m) => m.Module.Assembly == Asm;

    /// <summary>
    /// Whether <paramref name="root"/> reaches a method that satisfies <paramref name="reach"/>: a transitive walk over
    /// product callees (each method's own body plus its state machine's MoveNext; a lambda or local function passed
    /// by ldftn counts as a callee), depth at most <paramref name="depth"/>, cycles cut. A callee with no body (an
    /// interface or abstract member) ends that branch. A method matching <paramref name="wall"/> is not entered (the
    /// root included), so a path that reaches only through it does not count. Returns the path when it reaches, else null.
    /// </summary>
    internal List<MethodBase>? PathToReach(MethodBase root, Func<MethodBase, bool> reach, int depth = 8, Func<MethodBase, bool>? wall = null)
    {
        var seen = new Dictionary<MethodBase, int>();
        return Walk(root, reach, depth, seen, wall);
    }

    private List<MethodBase>? Walk(MethodBase m, Func<MethodBase, bool> reach, int depth, Dictionary<MethodBase, int> seen,
                                   Func<MethodBase, bool>? wall)
    {
        if (wall != null && wall(m)) return null;
        // Visited with at least this much depth left already: nothing new below it. Cuts cycles too.
        if (seen.TryGetValue(m, out var had) && had >= depth) return null;
        seen[m] = depth;
        foreach (var c in BodyCalls(m))
        {
            if (reach(c.Callee)) return new List<MethodBase> { m, c.Callee };
        }
        if (depth <= 0) return null;
        foreach (var c in BodyCalls(m))
        {
            var callee = c.Callee;
            if (!IsProduct(callee)) continue;
            var target = callee is MethodInfo mi && mi.IsGenericMethod && !mi.IsGenericMethodDefinition ? mi.GetGenericMethodDefinition() : callee;
            var path = Walk(target, reach, depth - 1, seen, wall);
            if (path != null) { path.Insert(0, m); return path; }
        }
        return null;
    }

    /// <summary>True when the call instruction <paramref name="c"/> is itself a REACH member, or its product callee
    /// transitively reaches one.</summary>
    internal bool CallReaches(Call c, Func<MethodBase, bool> reach)
        => reach(c.Callee) || (IsProduct(c.Callee) && PathToReach(c.Callee, reach) != null);
}
