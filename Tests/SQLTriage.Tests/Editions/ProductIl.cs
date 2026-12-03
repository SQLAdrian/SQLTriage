/* In the name of God, the Merciful, the Compassionate */

#nullable enable

using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;

namespace SQLTriage.Tests.Editions;

/// <summary>
/// STRUCTURAL IL reader over the built product assembly for the lane-U5a censuses
/// (ExecuteChecksCapGateCensusTests, FixTextCensusTests). It decodes each method body with
/// SessionSafetyAnalyzer.Decode and resolves every call, callvirt, newobj, ldftn and ldvirtftn operand
/// to the MethodBase it names, so the declaring type of a callee is read from the member reference,
/// never from its name. ⚠ IL is configuration-specific: the censuses built on this pin ZERO offenders
/// and a liveness floor, never an exact count (memory "a count measured off IL is
/// configuration-specific").
///
/// Compiler-generated members are mapped back to the member that owns them: an async or iterator
/// state machine through the kickoff method's [AsyncStateMachine]/[IteratorStateMachine] attribute
/// (exact, per overload); a lambda, display-class or local-function body through the
/// "&lt;Owner&gt;b__" / "&lt;Owner&gt;g__" name the compiler gives it (by NAME, so two overloads that
/// share a name share their lambdas).
/// </summary>
internal static class ProductIl
{
    internal const BindingFlags All = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance
                                    | BindingFlags.Static | BindingFlags.DeclaredOnly;

    internal static Assembly Product => typeof(SQLTriage.Data.Services.Editions.SeatRunGate).Assembly;

    internal static IReadOnlyList<Type> Types(Assembly asm)
    {
        try { return asm.GetTypes(); }
        catch (ReflectionTypeLoadException ex) { return ex.Types.Where(t => t is not null).Select(t => t!).ToList(); }
    }

    internal static IEnumerable<MethodBase> Methods(Type t)
    {
        MethodBase[] ms, cs;
        try { ms = t.GetMethods(All); } catch { ms = Array.Empty<MethodBase>(); }
        try { cs = t.GetConstructors(All); } catch { cs = Array.Empty<MethodBase>(); }
        return ms.Concat(cs);
    }

    private static readonly Dictionary<MethodBase, List<MethodBase>> _calleeCache = new();

    /// <summary>Every method this body calls or takes a pointer to (resolved from the metadata token).</summary>
    internal static IReadOnlyList<MethodBase> Callees(MethodBase m)
    {
        lock (_calleeCache)
            if (_calleeCache.TryGetValue(m, out var hit)) return hit;

        var list = new List<MethodBase>();
        byte[]? il = null;
        try { il = m.GetMethodBody()?.GetILAsByteArray(); } catch { }
        if (il is { Length: > 0 })
        {
            foreach (var ins in SessionSafetyAnalyzer.Decode(il))
            {
                if (ins.Op.OperandType != OperandType.InlineMethod) continue;
                var callee = SessionSafetyAnalyzer.Resolve(m.Module, ins.Token, m);
                if (callee is not null) list.Add(callee);
            }
        }
        lock (_calleeCache) _calleeCache[m] = list;
        return list;
    }

    /// <summary>Every field this body loads or stores, with the opcode (ldfld, ldsfld, stfld, ldflda, ...), resolved
    /// from the metadata token (fix round 1: SeatRegisterLockCensusTests, Refused_run_copy_is_wired).</summary>
    internal static IReadOnlyList<(OpCode Op, FieldInfo Field)> Fields(MethodBase m)
    {
        var list = new List<(OpCode, FieldInfo)>();
        byte[]? il = null;
        try { il = m.GetMethodBody()?.GetILAsByteArray(); } catch { }
        if (il is not { Length: > 0 }) return list;
        Type[]? ta = null, ma = null;
        try { if (m.DeclaringType?.IsGenericType == true) ta = m.DeclaringType.GetGenericArguments(); } catch { }
        try { if (m.IsGenericMethodDefinition) ma = m.GetGenericArguments(); } catch { }
        foreach (var ins in SessionSafetyAnalyzer.Decode(il))
        {
            if (ins.Op.OperandType != OperandType.InlineField) continue;
            FieldInfo? f = null;
            try { f = m.Module.ResolveField(ins.Token, ta, ma); } catch { }
            if (f is not null) list.Add((ins.Op, f));
        }
        return list;
    }

    /// <summary>The method plus its compiler-generated state machine's MoveNext, when it has one.</summary>
    internal static IEnumerable<MethodBase> WithStateMachine(MethodBase m)
    {
        yield return m;
        var sm = m.GetCustomAttribute<AsyncStateMachineAttribute>()?.StateMachineType
              ?? (Type?)m.GetCustomAttribute<IteratorStateMachineAttribute>()?.StateMachineType;
        if (sm is null) yield break;
        foreach (var x in Methods(sm)) yield return x;
    }

    /// <summary>
    /// The owning member of a body: (outermost declared type, owner name, the kickoff method when the
    /// body is a state machine or the method itself). Lambdas resolve to the owner NAME only.
    /// </summary>
    internal sealed record Owner(Type Type, string Name, MethodBase? Kickoff)
    {
        public string Key => $"{Type.FullName}.{Name}";
    }

    private static Dictionary<Type, MethodBase>? _kickoffs;

    private static Dictionary<Type, MethodBase> Kickoffs()
    {
        if (_kickoffs is not null) return _kickoffs;
        var d = new Dictionary<Type, MethodBase>();
        foreach (var t in Types(Product))
            foreach (var m in Methods(t))
            {
                Type? sm = null;
                try
                {
                    sm = m.GetCustomAttribute<AsyncStateMachineAttribute>()?.StateMachineType
                      ?? (Type?)m.GetCustomAttribute<IteratorStateMachineAttribute>()?.StateMachineType;
                }
                catch { }
                if (sm is not null) d[sm.IsGenericType ? sm.GetGenericTypeDefinition() : sm] = m;
            }
        return _kickoffs = d;
    }

    internal static Owner OwnerOf(MethodBase m)
    {
        // Lambda / local function: the method name carries its owner.
        if (m.Name.StartsWith("<", StringComparison.Ordinal))
        {
            var n = Inner(m.Name);
            if (n.Length > 0) return OwnerByName(OuterType(m.DeclaringType!), n);
        }
        // A state machine (or a type nested in one): the kickoff method, exactly.
        for (var t = m.DeclaringType; t is not null; t = t.DeclaringType)
        {
            var key = t.IsGenericType ? t.GetGenericTypeDefinition() : t;
            if (Kickoffs().TryGetValue(key, out var kick))
                return kick.Name.StartsWith("<", StringComparison.Ordinal) ? OwnerOf(kick) : new Owner(OuterType(kick.DeclaringType!), kick.Name, kick);
            if (t.Name.StartsWith("<", StringComparison.Ordinal))
            {
                var n = Inner(t.Name);
                if (n.Length > 0) return OwnerByName(OuterType(t), n);
            }
        }
        return new Owner(OuterType(m.DeclaringType!), m.Name, m);
    }

    private static Owner OwnerByName(Type outer, string name) => new(outer, name, null);

    internal static Type OuterType(Type t)
    {
        while (t.Name.StartsWith("<", StringComparison.Ordinal) && t.DeclaringType is not null) t = t.DeclaringType;
        return t;
    }

    /// <summary>"&lt;&lt;Run&gt;b__5_0&gt;d" -> "Run"; "&lt;BuildRenderTree&gt;b__12_0" -> "BuildRenderTree"; "&lt;&gt;c" -> "".</summary>
    internal static string Inner(string name)
    {
        while (name.StartsWith("<", StringComparison.Ordinal))
        {
            int depth = 0, end = -1;
            for (int i = 0; i < name.Length; i++)
            {
                if (name[i] == '<') depth++;
                else if (name[i] == '>' && --depth == 0) { end = i; break; }
            }
            if (end < 0) return "";
            name = name.Substring(1, end - 1);
        }
        return name;
    }

    /// <summary>Every (caller body, callee) pair in the product assembly.</summary>
    internal static IEnumerable<(MethodBase Caller, MethodBase Callee)> AllCalls()
    {
        foreach (var t in Types(Product))
            foreach (var m in Methods(t))
                foreach (var c in Callees(m))
                    yield return (m, c);
    }

    internal static bool Is(MethodBase callee, Type declaring, string name) =>
        callee.DeclaringType == declaring && callee.Name == name;
}
