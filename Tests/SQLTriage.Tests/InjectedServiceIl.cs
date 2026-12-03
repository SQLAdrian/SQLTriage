/* In the name of God, the Merciful, the Compassionate */

#nullable enable

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using SQLTriage.Data;
using SQLTriage.Tests.Build;

namespace SQLTriage.Tests;

/// <summary>
/// What a Razor component does to the services injected into it, read from the PRODUCT IL (lane
/// bundle-census-blind-spots, 2026-11-13; generation rule 2(a): ONE thing the shell census
/// (<see cref="ShellSurfaceRegistry.EdgesOf"/>, M3) and the page census
/// (<c>RbacPageGateCensusTests.IlWrites</c>, M2) both call, and the IL plumbing the certificate-trust census
/// (<c>TrustServerCertificateCensusTests</c>, M1) reads its argument sites with).
///
/// <para>STRUCTURE, not characters: every fact here is a decoded instruction resolved through metadata
/// (<see cref="U3IlGraph"/>'s call graph, <see cref="SessionSafetyAnalyzer.Decode"/> for operands,
/// <see cref="I1ConfigStoreAnalyzer.Decode"/> for branch targets), a reflection lookup, or the real DI registration
/// list (<see cref="SharedContainer"/>). Which FILE is a page or a shell component is still decided by the callers,
/// from characters.</para>
///
/// <para>Stated limits, each deliberate: <see cref="IsCallOn"/> is TYPE-based, so a call on any value of a matching
/// type counts (a local copy <c>var svc = (X)Services.GetService(typeof(X))</c> included: an over-approximation).
/// A call on a member declared by a NON-product base or interface of a PRODUCT type (<c>IDisposable.Dispose</c> on
/// any value) is not counted, and object members never are. Static methods are walked by the callers, never
/// counted as calls on a type, except a static EXTENSION method, which counts as a call on its first parameter's
/// type. <see cref="ArgumentPusher"/> does not cross a branch target: such a site is UNRESOLVED and each caller
/// fails closed on it.</para>
///
/// <para>This type declares no fact, so it is outside ProductCountGuardCensusTests' population; the test types
/// that call it are inside it and carry their own marks or guards.</para>
/// </summary>
internal static class InjectedServiceIl
{
    private static readonly object Gate = new();

    private static Assembly ProductAsm => U3IlGraph.Product().Asm;

    internal static bool IsProduct(Type? t) => t != null && t.Assembly == ProductAsm;

    // ── ComponentType (critic C1) ────────────────────────────────────────────────────────────────

    private static readonly Dictionary<string, Type?> ComponentCache = new(StringComparer.OrdinalIgnoreCase);
    private static HashSet<string>? _removedHere;

    /// <summary>
    /// The ONE product type compiled from a <c>.razor</c> file: namespace <c>SQLTriage</c> plus the folders, name the file
    /// stem (a generic arity <c>`1</c> allowed); else the unique <c>ComponentBase</c> subclass of that name. NULL only
    /// when this build Content-Removes the file (<see cref="RemovedPagesInThisBuild"/>; in full+private an upper bound).
    /// Any other miss, or more than one type, THROWS: a census that cannot find the type it reads must fail, never skip.
    /// </summary>
    internal static Type? ComponentType(string relativeRazorPath)
    {
        var rel = relativeRazorPath.Replace('\\', '/');
        lock (Gate)
            if (ComponentCache.TryGetValue(rel, out var hit)) return hit;

        var stem = Path.GetFileNameWithoutExtension(rel);
        var dir = (Path.GetDirectoryName(rel) ?? "").Replace('\\', '/').Trim('/');
        var ns = dir.Length == 0 ? "SQLTriage" : "SQLTriage." + dir.Replace('/', '.');

        bool NameMatches(Type t) =>
            t.Name == stem
            || (t.Name.StartsWith(stem + "`", StringComparison.Ordinal) && int.TryParse(t.Name[(stem.Length + 1)..], out _));

        var named = U3IlGraph.Product().Types.Where(t => t.DeclaringType == null && NameMatches(t)).ToList();
        var exact = named.Where(t => t.Namespace == ns).ToList();
        if (exact.Count > 1)
            throw new InvalidOperationException($"{rel}: {exact.Count} product types named {stem} in {ns}; the IL arm cannot tell which one the file compiles to.");

        Type? found = exact.Count == 1 ? exact[0] : null;
        if (found == null)
        {
            var components = named.Where(IsComponent).ToList();
            if (components.Count > 1)
                throw new InvalidOperationException($"{rel}: {components.Count} ComponentBase types named {stem} ({string.Join(", ", components.Select(c => c.FullName))}) and none in {ns}.");
            found = components.Count == 1 ? components[0] : null;
        }

        if (found == null && !RemovedPagesInThisBuild().Contains(rel))
            throw new InvalidOperationException(
                $"{rel} is on disk and in no Content Remove of this build ({ProductBuildProfile.Edition}), yet the product "
                + $"assembly holds no type {ns}.{stem}. WHAT TO CHECK: the file's @namespace, a stale SQLTriage.dll, or a "
                + "Remove this evaluator does not read (ProfileGateModel.Surface).");

        lock (Gate) ComponentCache[rel] = found;
        return found;
    }

    private static bool IsComponent(Type t)
    {
        try { return typeof(Microsoft.AspNetCore.Components.ComponentBase).IsAssignableFrom(t); }
        catch (Exception) { return false; }
    }

    /// <summary>The <c>.razor</c> files THIS build may Content-Remove, by the product's own profile stamp: community ->
    /// <see cref="ProfileGateModel.CommunitySeed"/>; full (with or without private) -> <see cref="ProfileGateModel.FullSeed"/>.
    ///
    /// <para>Full+private is an UPPER BOUND, measured 2026-11-13 (lane bundle-census-blind-spots builder; the brief's row
    /// "full+private -> no removes" was refuted): the private build still removes the full build's Preview pages
    /// (Pages/Documentation.razor and Pages/InstallationHelper.razor, which have no type there), and
    /// <see cref="ProfileGateModel"/> answers for full and community only, never full+private. A page the private build
    /// does compile is FOUND before this list is read, so only a page that is both missing and on the full build's list
    /// reads null; every other miss still throws.</para></summary>
    internal static IReadOnlyCollection<string> RemovedPagesInThisBuild()
    {
        lock (Gate)
        {
            if (_removedHere != null) return _removedHere;
            var removed = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var seed = ProductBuildProfile.IsCommunity ? ProfileGateModel.CommunitySeed : ProfileGateModel.FullSeed;
            foreach (var p in ProfileGateModel.Surface(RawPassedScan.RepoRoot(), seed).RemovedPages)
                removed.Add(p.Replace('\\', '/'));
            return _removedHere = removed;
        }
    }

    // ── Injected services ────────────────────────────────────────────────────────────────────────

    /// <summary>Every <c>[Inject]</c> property on the component and its bases in <paramref name="graph"/>'s assembly (the
    /// product when null): (alias, declared type).</summary>
    internal static IReadOnlyList<(string Alias, Type Declared)> Injected(Type component, U3IlGraph? graph = null)
    {
        const BindingFlags F = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly;
        var asm = (graph ?? U3IlGraph.Product()).Asm;
        var list = new List<(string, Type)>();
        for (var t = component; t != null && t.Assembly == asm; t = t.BaseType)
        {
            PropertyInfo[] props;
            try { props = t.GetProperties(F); } catch (Exception) { continue; }
            foreach (var p in props)
                if (p.IsDefined(typeof(Microsoft.AspNetCore.Components.InjectAttribute), true))
                    list.Add((p.Name, p.PropertyType));
        }
        return list;
    }

    // ── Calls on a type ──────────────────────────────────────────────────────────────────────────

    /// <summary>
    /// Whether <paramref name="callee"/> is a call on a value of type <paramref name="t"/>: an INSTANCE member declared
    /// on t, on a base or interface of t, or on a type assignable to t; or a static EXTENSION method whose first
    /// parameter's type t is assignable to. Type-based, so a local copy counts (deliberate over-approximation).
    /// Never an object member; for a product t, never a member a NON-product base or interface declares (see the class
    /// note).
    /// </summary>
    internal static bool IsCallOn(MethodBase callee, Type t)
    {
        var d = callee.DeclaringType;
        if (d == null || d == typeof(object) || t == typeof(object)) return false;

        if (callee.IsStatic)
        {
            if (!callee.IsDefined(typeof(ExtensionAttribute), false)) return false;
            ParameterInfo[] ps;
            try { ps = callee.GetParameters(); } catch (Exception) { return false; }
            return ps.Length > 0 && ps[0].ParameterType != typeof(object) && Assignable(ps[0].ParameterType, t);
        }

        if (Same(d, t)) return true;
        if (IsProduct(t) && !IsProduct(d)) return false;
        return Assignable(d, t) || Assignable(t, d);
    }

    private static bool Same(Type a, Type b) =>
        a == b || (a.IsGenericType && b.IsGenericType && a.GetGenericTypeDefinition() == b.GetGenericTypeDefinition()
                   && (a.ContainsGenericParameters || b.ContainsGenericParameters));

    /// <summary><paramref name="to"/> is assignable from <paramref name="from"/>, open generics matched by definition.</summary>
    private static bool Assignable(Type to, Type from)
    {
        try
        {
            if (to.IsAssignableFrom(from)) return true;
            if (!to.IsGenericType) return false;
            var def = to.GetGenericTypeDefinition();
            for (var b = from; b != null; b = b.BaseType)
                if (b.IsGenericType && b.GetGenericTypeDefinition() == def) return true;
            return from.GetInterfaces().Any(i => i.IsGenericType && i.GetGenericTypeDefinition() == def);
        }
        catch (Exception) { return false; }
    }

    /// <summary><c>set_P</c> -> <c>P=</c>, <c>get_P</c> -> <c>P</c>, <c>add_E</c>/<c>remove_E</c> -> <c>E</c>, else the
    /// method name: the member part of <see cref="ShellSurfaceRegistry.Key"/>'s <c>Type.Member</c>.</summary>
    internal static string Member(MethodBase callee)
    {
        var n = callee.Name;
        if (callee.IsSpecialName)
        {
            if (n.StartsWith("set_", StringComparison.Ordinal)) return n[4..] + "=";
            if (n.StartsWith("get_", StringComparison.Ordinal)) return n[4..];
            if (n.StartsWith("add_", StringComparison.Ordinal)) return n[4..];
            if (n.StartsWith("remove_", StringComparison.Ordinal)) return n[7..];
        }
        return n;
    }

    internal static bool IsSetter(MethodBase m) => m.IsSpecialName && m.Name.StartsWith("set_", StringComparison.Ordinal);

    internal static bool IsGetterOrAccessor(MethodBase m) =>
        m.IsSpecialName && (m.Name.StartsWith("get_", StringComparison.Ordinal) || m.Name.StartsWith("add_", StringComparison.Ordinal)
                            || m.Name.StartsWith("remove_", StringComparison.Ordinal));

    /// <summary>The type name the register uses: <c>Name</c> without its generic arity, generic arguments written
    /// <c>&lt;ArgName&gt;</c> (<c>ILogger&lt;ServerModeToggle&gt;</c>), the same string
    /// <c>ShellSurfaceRegistry.ShortName</c> gives for the <c>@inject</c> text.</summary>
    internal static string ShortName(Type t)
    {
        var name = t.Name;
        var tick = name.IndexOf('`');
        if (tick >= 0) name = name[..tick];
        if (!t.IsGenericType) return name;
        return name + "<" + string.Join(",", t.GetGenericArguments().Select(ShortName)) + ">";
    }

    /// <summary>A product generic method instantiation folded to its definition, so its body can be read.</summary>
    internal static MethodBase Def(MethodBase m) =>
        m is MethodInfo mi && mi.IsGenericMethod && !mi.IsGenericMethodDefinition ? mi.GetGenericMethodDefinition() : m;

    internal static bool IsCompilerGenerated(MethodBase m)
    {
        if (m.Name.Contains('<')) return true;
        try { return m.DeclaringType?.IsDefined(typeof(CompilerGeneratedAttribute), false) == true; }
        catch (Exception) { return false; }
    }

    /// <summary>
    /// The body a person wrote for <paramref name="m"/>: <see cref="U3IlGraph.BodyCalls"/> (its own IL plus its state
    /// machine's MoveNext) plus every compiler-generated method it references (a lambda or local function by ldftn or
    /// call) that folds to the same owner (<see cref="U3IlGraph.OwnerOf"/>), recursively. Each piece once. Read from
    /// <paramref name="graph"/> (the product's when null).
    /// </summary>
    internal static IReadOnlyList<MethodBase> Pieces(MethodBase m, U3IlGraph? graph = null)
    {
        var g = graph ?? U3IlGraph.Product();
        var owner = g.OwnerOf(m);
        var seen = new List<MethodBase>();
        var stack = new Stack<MethodBase>();
        stack.Push(m);
        while (stack.Count > 0)
        {
            var cur = stack.Pop();
            if (seen.Contains(cur)) continue;
            seen.Add(cur);
            foreach (var mv in g.MoveNextsOf(cur)) if (!seen.Contains(mv)) stack.Push(mv);
            foreach (var c in g.CallsOf(cur))
            {
                var callee = Def(c.Callee);
                if (callee != cur && g.IsProduct(callee) && IsCompilerGenerated(callee) && g.OwnerOf(callee) == owner)
                    stack.Push(callee);
            }
        }
        return seen;
    }

    /// <summary>The calls in <see cref="Pieces"/>, in piece order.</summary>
    internal static IEnumerable<U3IlGraph.Call> Body(MethodBase m)
    {
        var g = U3IlGraph.Product();
        foreach (var p in Pieces(m))
            foreach (var c in g.CallsOf(p))
                yield return c;
    }

    /// <summary>Whether <paramref name="callee"/> takes a parameter typed <paramref name="t"/> or a base or interface of t
    /// (never object).</summary>
    internal static bool TakesT(MethodBase callee, Type t)
    {
        ParameterInfo[] ps;
        try { ps = callee.GetParameters(); } catch (Exception) { return false; }
        return ps.Any(p => p.ParameterType != typeof(object) && Assignable(p.ParameterType, t));
    }

    // ── HelperEdges (M3, critic C12) ─────────────────────────────────────────────────────────────

    internal sealed record HelperEdge(string Edge, string Via);

    /// <summary>
    /// Every call made on an injected service INSIDE a product method the service was handed to. For every method the
    /// component owns (its own declared methods and their compiler-generated pieces), each call to a PRODUCT method with
    /// a parameter typed T (an injected declared type, or a base or interface of it, never object) is followed: inside
    /// that callee's <see cref="Body"/>, every call <see cref="IsCallOn"/> T is an edge <c>ShortName(T).Member</c>.
    /// Product callees that again take a T-typed parameter are followed too, depth at most 3, cycles cut. The
    /// component's OWN methods count as helpers (FreeStateBanner's BorrowedPillText -> HiddenCount shape before
    /// 637f97a2). One row per distinct (edge, path): <see cref="HelperEdge.Via"/> names the path, so a failure names the
    /// helper (an edge reached through two helpers appears twice). Stated limits: a
    /// framework (non-product) method handed the service is not followed; a parameter typed object is not followed.
    /// </summary>
    internal static List<HelperEdge> HelperEdges(Type component)
    {
        var g = U3IlGraph.Product();
        var injected = Injected(component).Select(i => i.Declared).Distinct().ToList();
        var found = new SortedSet<(string Edge, string Via)>();
        if (injected.Count == 0) return new List<HelperEdge>();

        var owned = g.Types.Where(t => U3IlGraph.Root(t) == component)
            .SelectMany(I1ConfigStoreAnalyzer.DeclaredMethods).ToList();

        foreach (var m in owned)
            foreach (var c in g.CallsOf(m))
            {
                var callee = Def(c.Callee);
                if (!g.IsProduct(callee) || IsCompilerGenerated(callee)) continue;
                foreach (var t in injected)
                {
                    if (!TakesT(callee, t)) continue;
                    var visited = new HashSet<MethodBase>();
                    Follow(g, callee, t, 1, U3IlGraph.Name(g.OwnerOf(m)) + " -> " + U3IlGraph.Name(callee), visited, found);
                }
            }
        return found.Select(f => new HelperEdge(f.Edge, f.Via)).ToList();
    }

    private static void Follow(U3IlGraph g, MethodBase helper, Type t, int depth, string via, HashSet<MethodBase> visited,
                               SortedSet<(string Edge, string Via)> found)
    {
        if (!visited.Add(helper)) return;
        foreach (var c in Body(helper))
        {
            var callee = c.Callee;
            if (IsCallOn(callee, t))
            {
                found.Add((ShortName(t) + "." + Member(callee), via));
                continue;
            }
            if (depth >= 3) continue;
            var next = Def(callee);
            if (g.IsProduct(next) && !IsCompilerGenerated(next) && TakesT(next, t))
                Follow(g, next, t, depth + 1, via + " -> " + U3IlGraph.Name(next), visited, found);
        }
    }

    // ── One method body, decoded with operands AND branch targets (M1, M2) ───────────────────────

    internal sealed class IlBody
    {
        internal MethodBase Method { get; }
        internal List<SessionSafetyAnalyzer.Instr> Ins { get; }
        internal HashSet<int> Targets { get; }   // instruction INDEXES control can reach other than by falling through

        internal IlBody(MethodBase m, List<SessionSafetyAnalyzer.Instr> ins, HashSet<int> targets)
        {
            Method = m; Ins = ins; Targets = targets;
        }

        internal MethodBase? CalleeAt(int k)
        {
            var i = Ins[k];
            if (i.Op.OperandType != OperandType.InlineMethod) return null;
            return SessionSafetyAnalyzer.Resolve(Method.Module, i.Token, Method);
        }

        internal FieldInfo? FieldAt(int k)
        {
            var i = Ins[k];
            if (i.Op.OperandType != OperandType.InlineField) return null;
            try
            {
                Type[]? ta = null, ma = null;
                try { if (Method.DeclaringType?.IsGenericType == true) ta = Method.DeclaringType.GetGenericArguments(); } catch { }
                try { if (Method.IsGenericMethodDefinition) ma = Method.GetGenericArguments(); } catch { }
                return Method.Module.ResolveField(i.Token, ta, ma);
            }
            catch (Exception) { return null; }
        }

        internal Type? TypeAt(int k)
        {
            var i = Ins[k];
            if (i.Op.OperandType != OperandType.InlineTok && i.Op.OperandType != OperandType.InlineType) return null;
            try
            {
                Type[]? ta = null, ma = null;
                try { if (Method.DeclaringType?.IsGenericType == true) ta = Method.DeclaringType.GetGenericArguments(); } catch { }
                try { if (Method.IsGenericMethodDefinition) ma = Method.GetGenericArguments(); } catch { }
                return Method.Module.ResolveType(i.Token, ta, ma);
            }
            catch (Exception) { return null; }
        }
    }

    /// <summary>The decoded body, or null when the method has none. Branch targets come from the branch-target
    /// decoder; every exception clause's try, handler and filter start is a target too (control enters it with a
    /// stack this walk cannot see).</summary>
    internal static IlBody? Decode(MethodBase m)
    {
        byte[]? il;
        MethodBody? mb;
        try { mb = m.GetMethodBody(); il = mb?.GetILAsByteArray(); } catch (Exception) { return null; }
        if (mb == null || il is not { Length: > 0 }) return null;

        var ins = SessionSafetyAnalyzer.Decode(il);
        var indexOf = new Dictionary<int, int>();
        for (var k = 0; k < ins.Count; k++) indexOf[ins[k].Offset] = k;

        var targets = new HashSet<int>();
        foreach (var t in I1ConfigStoreAnalyzer.Decode(il))
            foreach (var off in t.Targets)
                if (indexOf.TryGetValue(off, out var k)) targets.Add(k);
        try
        {
            foreach (var clause in mb.ExceptionHandlingClauses)
            {
                if (indexOf.TryGetValue(clause.TryOffset, out var a)) targets.Add(a);
                if (indexOf.TryGetValue(clause.HandlerOffset, out var b)) targets.Add(b);
                if (clause.Flags == ExceptionHandlingClauseOptions.Filter && indexOf.TryGetValue(clause.FilterOffset, out var c)) targets.Add(c);
            }
        }
        catch (Exception) { /* no clauses readable: none added */ }
        return new IlBody(m, ins, targets);
    }

    // ── ArgumentPusher (critic C3) ───────────────────────────────────────────────────────────────

    /// <summary>
    /// The index of the instruction that pushes the <paramref name="n"/>-th value from the top of the stack (0 = the
    /// top) as instruction <paramref name="k"/> starts, by a backward stack-depth walk (each OpCode's StackBehaviour; a
    /// call's pops and pushes from its resolved signature; <c>dup</c> pushes 2). NULL (UNRESOLVED) when the walk
    /// crosses a branch target (instruction k itself being one included) or meets an instruction it cannot size.
    /// </summary>
    internal static int? ArgumentPusher(IlBody b, int k, int n)
    {
        if (k < 0 || k >= b.Ins.Count || b.Targets.Contains(k)) return null;
        var need = n;
        for (var j = k - 1; j >= 0; j--)
        {
            if (Size(b, j) is not { } size) return null;
            if (size.Pushes > need) return j;
            need = need - size.Pushes + size.Pops;
            if (b.Targets.Contains(j)) return null;
        }
        return null;
    }

    private static (int Pops, int Pushes)? Size(IlBody b, int j)
    {
        var op = b.Ins[j].Op;
        if (op == OpCodes.Call || op == OpCodes.Callvirt || op == OpCodes.Newobj)
        {
            var callee = b.CalleeAt(j);
            if (callee == null) return null;
            int args;
            try { args = callee.GetParameters().Length; } catch (Exception) { return null; }
            if (op == OpCodes.Newobj) return (args, 1);
            var pops = args + (callee.IsStatic ? 0 : 1);
            var pushes = callee is MethodInfo mi && mi.ReturnType != typeof(void) ? 1 : 0;
            return (pops, pushes);
        }
        if (op == OpCodes.Ret || op == OpCodes.Calli || op == OpCodes.Jmp) return null;
        var p = PopCount(op);
        var q = PushCount(op);
        if (p is null || q is null) return null;
        return (p.Value, q.Value);
    }

    private static int? PopCount(OpCode op) => op.StackBehaviourPop switch
    {
        StackBehaviour.Pop0 => 0,
        StackBehaviour.Pop1 or StackBehaviour.Popi or StackBehaviour.Popref => 1,
        StackBehaviour.Pop1_pop1 or StackBehaviour.Popi_pop1 or StackBehaviour.Popi_popi
            or StackBehaviour.Popi_popi8 or StackBehaviour.Popi_popr4 or StackBehaviour.Popi_popr8
            or StackBehaviour.Popref_pop1 or StackBehaviour.Popref_popi => 2,
        StackBehaviour.Popi_popi_popi or StackBehaviour.Popref_popi_pop1 or StackBehaviour.Popref_popi_popi
            or StackBehaviour.Popref_popi_popi8 or StackBehaviour.Popref_popi_popr4
            or StackBehaviour.Popref_popi_popr8 or StackBehaviour.Popref_popi_popref => 3,
        _ => null,
    };

    private static int? PushCount(OpCode op) => op.StackBehaviourPush switch
    {
        StackBehaviour.Push0 => 0,
        StackBehaviour.Push1 or StackBehaviour.Pushi or StackBehaviour.Pushi8
            or StackBehaviour.Pushr4 or StackBehaviour.Pushr8 or StackBehaviour.Pushref => 1,
        StackBehaviour.Push1_push1 => 2,
        _ => null,
    };

    // ── Constant sources (M1) ────────────────────────────────────────────────────────────────────

    internal static bool IsLdc(SessionSafetyAnalyzer.Instr i, int value) =>
        (value == 0 && i.Op == OpCodes.Ldc_I4_0) || (value == 1 && i.Op == OpCodes.Ldc_I4_1)
        || (i.Op == OpCodes.Ldc_I4_S && (sbyte)i.Operand == value)
        || (i.Op == OpCodes.Ldc_I4 && i.Operand == value);

    internal static int? StlocIndex(SessionSafetyAnalyzer.Instr i) =>
        i.Op == OpCodes.Stloc_0 ? 0 : i.Op == OpCodes.Stloc_1 ? 1 : i.Op == OpCodes.Stloc_2 ? 2 : i.Op == OpCodes.Stloc_3 ? 3
        : i.Op == OpCodes.Stloc_S || i.Op == OpCodes.Stloc ? i.Operand : null;

    internal static int? LdlocIndex(SessionSafetyAnalyzer.Instr i) =>
        i.Op == OpCodes.Ldloc_0 ? 0 : i.Op == OpCodes.Ldloc_1 ? 1 : i.Op == OpCodes.Ldloc_2 ? 2 : i.Op == OpCodes.Ldloc_3 ? 3
        : i.Op == OpCodes.Ldloc_S || i.Op == OpCodes.Ldloc ? i.Operand : null;

    private static int? LdlocaIndex(SessionSafetyAnalyzer.Instr i) =>
        i.Op == OpCodes.Ldloca_S || i.Op == OpCodes.Ldloca ? i.Operand : null;

    /// <summary>
    /// Whether the value pushed by instruction <paramref name="p"/> is the constant <paramref name="value"/> (1 = true,
    /// 0 = false) by the routes this census reads: <c>ldc.i4.&lt;v&gt;</c> / <c>ldc.i4.s v</c> / <c>ldc.i4 v</c>; a
    /// <c>dup</c> whose own input is; an <c>ldloc</c> of a local whose EVERY store is (a local whose address is taken,
    /// <c>ldloca</c>, has a store this walk cannot see, so it is not); a
    /// <c>Nullable&lt;bool&gt;.GetValueOrDefault(bool)</c> whose argument is (<c>?? true</c>). Anything else, or an
    /// unresolved pusher (null), is not.
    /// </summary>
    internal static bool ConstSource(IlBody b, int? p, int value, int depth = 0)
    {
        if (p is not { } at || depth > 6) return false;
        var i = b.Ins[at];
        if (IsLdc(i, value)) return true;
        if (i.Op == OpCodes.Dup) return ConstSource(b, ArgumentPusher(b, at, 0), value, depth + 1);
        if (LdlocIndex(i) is { } local)
        {
            if (b.Ins.Any(x => LdlocaIndex(x) == local)) return false;
            var stores = Enumerable.Range(0, b.Ins.Count).Where(j => StlocIndex(b.Ins[j]) == local).ToList();
            return stores.Count > 0 && stores.All(j => ConstSource(b, ArgumentPusher(b, j, 0), value, depth + 1));
        }
        if ((i.Op == OpCodes.Call || i.Op == OpCodes.Callvirt) && b.CalleeAt(at) is { } callee
            && callee.Name == "GetValueOrDefault" && callee.DeclaringType is { IsGenericType: true } dt
            && dt.GetGenericTypeDefinition() == typeof(Nullable<>) && callee.GetParameters().Length == 1)
            return ConstSource(b, ArgumentPusher(b, at, 0), value, depth + 1);
        return false;
    }
}

/// <summary>
/// The shared container's REGISTRATIONS, the one place the censuses read a service's lifetime from (critic C17).
/// Extracted from <c>DiLifetimeCensusTests.SharedContainerBuildsWithScopeValidation_AndTheShortcutBusIsPerScope</c>,
/// which now calls <see cref="NewSharedServices"/>. Nothing here resolves a service.
/// </summary>
internal static class SharedContainer
{
    internal enum Sharing { Unregistered, PerCircuit, Singleton }

    /// <summary>A fresh collection holding what the app host would register before AddSharedServices runs (logging,
    /// configuration, the two Blazor host services stubbed), then AddSharedServices itself. Nothing is resolved.</summary>
    internal static ServiceCollection NewSharedServices()
    {
        var services = new ServiceCollection();
        services.AddLogging();

        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>())
            .Build();
        services.AddSingleton<IConfiguration>(configuration);

        // Supplied by the Blazor host in production (Radzen.DialogService and
        // WelcomeTourService both take it). Stubbed here so ValidateOnBuild can walk the whole
        // graph instead of stopping at the first framework service this container lacks.
        services.AddScoped<Microsoft.AspNetCore.Components.NavigationManager, StubNavigationManager>();
        services.AddScoped<Microsoft.JSInterop.IJSRuntime, StubJsRuntime>();

        services.AddSharedServices(configuration);
        return services;
    }

    private static IReadOnlyList<ServiceDescriptor>? _descriptors;
    private static readonly object Gate = new();

    /// <summary>The registrations of <see cref="NewSharedServices"/>, built once per test process.</summary>
    internal static IReadOnlyList<ServiceDescriptor> Descriptors()
    {
        lock (Gate) return _descriptors ??= NewSharedServices().ToList();
    }

    /// <summary>Singleton when ANY descriptor whose ServiceType or ImplementationType is <paramref name="t"/> is a
    /// Singleton (open generics matched by definition); PerCircuit (Scoped or Transient) only when every matching
    /// descriptor is; Unregistered when none matches.</summary>
    internal static Sharing Of(Type t)
    {
        var matching = Descriptors().Where(d => Matches(d.ServiceType, t) || Matches(d.ImplementationType, t)).ToList();
        if (matching.Count == 0) return Sharing.Unregistered;
        return matching.Any(d => d.Lifetime == ServiceLifetime.Singleton) ? Sharing.Singleton : Sharing.PerCircuit;
    }

    private static bool Matches(Type? registered, Type t)
    {
        if (registered == null) return false;
        if (registered == t) return true;
        if (registered.IsGenericTypeDefinition && t.IsGenericType) return t.GetGenericTypeDefinition() == registered;
        if (t.IsGenericTypeDefinition && registered.IsGenericType) return registered.GetGenericTypeDefinition() == t;
        return false;
    }

    /// <summary>Stands in for the host's NavigationManager; navigates nowhere.</summary>
    internal sealed class StubNavigationManager : Microsoft.AspNetCore.Components.NavigationManager
    {
        public StubNavigationManager() => Initialize("http://localhost/", "http://localhost/");
        protected override void NavigateToCore(string uri, bool forceLoad) { }
    }

    /// <summary>Stands in for the host's IJSRuntime; calls nothing.</summary>
    internal sealed class StubJsRuntime : Microsoft.JSInterop.IJSRuntime
    {
        public System.Threading.Tasks.ValueTask<TValue> InvokeAsync<TValue>(string identifier, object?[]? args) => default;
        public System.Threading.Tasks.ValueTask<TValue> InvokeAsync<TValue>(string identifier, System.Threading.CancellationToken cancellationToken, object?[]? args) => default;
    }
}
