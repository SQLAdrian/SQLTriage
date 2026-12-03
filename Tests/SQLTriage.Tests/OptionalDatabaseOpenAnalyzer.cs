/* In the name of God, the Merciful, the Compassionate */

using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using System.Text.RegularExpressions;
using SQLTriage.Data;
using SQLTriage.Data.Models;

namespace SQLTriage.Tests;

/// <summary>
/// Reads compiled IL for every call that can set the INITIAL DATABASE of a SQL Server connection, and says
/// what database each one names. <c>OptionalDatabaseOpenCensusTests</c> runs it and pins ZERO unexplained
/// sites, never a count (lane dashboards-sqlwatch-absent-db, invariant I3; modelled on
/// <see cref="ServerListConnectionAnalyzer.RetargetCalls"/>).
///
/// <para><b>THE SINKS</b>, matched by the resolved call, never by a name in source text:
/// <c>ServerConnection.GetConnectionString(String, String)</c> (database = parameter 1),
/// <c>SqlServerConnectionFactory.CreateConnection(String)</c> (parameter 0),
/// <c>SqlConnectionStringBuilder.set_InitialCatalog</c> (both SqlClient namespaces), the builder indexer
/// <c>set_Item</c> when its key is <c>"Initial Catalog"</c> or <c>"Database"</c> (a key that is not a literal
/// is reported too, because it could be either), and <c>ChangeDatabase</c> / <c>ChangeDatabaseAsync</c> on
/// <c>DbConnection</c>, <c>IDbConnection</c> and both <c>SqlConnection</c>s. <b>DERIVED SINKS:</b> a method
/// whose database argument at a sink is one of its OWN parameters on every path (a pass-through such as
/// <c>ServerConnection.GetConnectionString</c> itself, or a helper that forwards <c>database</c>) becomes a
/// sink for that parameter, to a fixpoint, so the site that is judged is the one that CHOSE the name.</para>
///
/// <para><b>WHAT EACH SITE'S DATABASE IS</b>, by an abstract interpretation over the stack, locals and
/// arguments, joined at every branch target and exception handler: <c>System</c> (a literal
/// <c>master</c>, <c>msdb</c>, <c>tempdb</c> or <c>model</c> on every path); <c>Literal</c> (a string literal
/// that is not a system database on some path: an optional database named in code); <c>Param</c> (one of the
/// method's own parameters, with system literals allowed on other paths: a pass-through); <c>Unknown</c>
/// (anything else: a field, a call's result, a loop variable, a value hoisted into an async state machine).
/// A site inside <see cref="OptionalDatabaseGuard"/> is <c>Guarded</c>: the guard is the one place a
/// non-system name may be set, because it sets it only after its <c>master</c> read said yes.</para>
///
/// <para><b>WHAT IT CANNOT SEE</b> (so a green run is not read as more than it is): (1) a connection STRING
/// that already names a database, handed in as a parameter or built by hand (<c>"...;Database=x;..."</c>,
/// <c>DatabaseAvailabilityService.DatabaseExistsOnServerAsync</c>): the census's literal scan and
/// <c>String.Replace</c> scan are CHARACTER scans over <c>ldstr</c> operands and are TRIPWIRES, not the
/// guarantee; (2) <c>DbConnectionStringBuilder.Add</c>, <c>ConnectionString</c> reassigned whole, and a
/// <c>SqlConnection.Database</c> reached any other way; (3) reflection and dynamic dispatch; (4) code the
/// profile under test does not compile. A <c>Param</c> hoisted into an async state machine or a closure is
/// <c>Unknown</c>, which errs towards reporting.</para>
/// </summary>
internal static class OptionalDatabaseOpenAnalyzer
{
    internal enum Kind { None = 0, System, Literal, Param, Unknown }

    /// <summary>The abstract value of one slot. <c>Param</c> carries the DECLARED parameter index.</summary>
    internal readonly record struct V(Kind K, int Param, string? Text)
    {
        public static readonly V None = default;
        public static readonly V Unknown = new(Kind.Unknown, -1, null);

        public static V Join(V a, V b)
        {
            if (a.K == Kind.None) return b;
            if (b.K == Kind.None) return a;
            if (a == b) return a;
            if (a.K == Kind.Unknown || b.K == Kind.Unknown) return Unknown;
            if (a.K == Kind.System && b.K == Kind.System) return new(Kind.System, -1, a.Text);
            if (a.K == Kind.System && b.K == Kind.Param) return b;
            if (b.K == Kind.System && a.K == Kind.Param) return a;
            if (a.K == Kind.Literal && b.K == Kind.System) return a;
            if (b.K == Kind.Literal && a.K == Kind.System) return b;
            if (a.K == Kind.Literal && b.K == Kind.Literal) return a; // either names an optional database
            return Unknown;                                          // two params, or a param and a literal
        }
    }

    /// <summary>A method that sets an initial database from its parameter <see cref="DbParameter"/>.</summary>
    internal sealed record Sink(MethodBase Method, int DbParameter, bool Derived)
    {
        public string Name => Method.DeclaringType!.Name + "." + Method.Name
            + "(" + string.Join(", ", Method.GetParameters().Select(p => p.ParameterType.Name)) + ")";
    }

    /// <summary>One call that sets an initial database: where, which sink, and what it names.</summary>
    internal sealed record Site(string Method, int Offset, string Sink, Kind Database, string? Text, bool Guarded)
    {
        public override string ToString() =>
            $"{Method} IL_{Offset:X4} -> {Sink} database={Database}" + (Text != null ? $" '{Text}'" : "")
            + (Guarded ? " (inside OptionalDatabaseGuard)" : "");
    }

    internal sealed class Report
    {
        public List<Site> Sites { get; } = new();
        public List<Sink> Sinks { get; } = new();
        public int MethodsWithIl { get; set; }
        public int Passes { get; set; }
        public bool Converged { get; set; }
    }

    internal const int PassCap = 12;

    internal static bool IsSystem(string? s) => OptionalDatabaseGuard.IsSystemDatabase(s);

    /// <summary>The two product sinks, by reflection. Null entries mean a rename, which the census names.</summary>
    internal static IReadOnlyList<Sink> RootSinks()
    {
        var sinks = new List<Sink>();
        var gcs = typeof(ServerConnection).GetMethod(nameof(ServerConnection.GetConnectionString), new[] { typeof(string), typeof(string) });
        if (gcs != null) sinks.Add(new Sink(gcs, 1, false));
        var cc = typeof(SqlServerConnectionFactory).GetMethod(nameof(SqlServerConnectionFactory.CreateConnection), new[] { typeof(string) });
        if (cc != null) sinks.Add(new Sink(cc, 0, false));
        return sinks;
    }

    private static bool IsConnectionStringBuilder(Type t) => t.FullName is
        "Microsoft.Data.SqlClient.SqlConnectionStringBuilder"
        or "System.Data.SqlClient.SqlConnectionStringBuilder"
        or "System.Data.Common.DbConnectionStringBuilder";

    private static bool IsConnection(Type t) => t.FullName is
        "System.Data.Common.DbConnection"
        or "System.Data.IDbConnection"
        or "Microsoft.Data.SqlClient.SqlConnection"
        or "System.Data.SqlClient.SqlConnection";

    private static readonly HashSet<string> CatalogKeys = new(StringComparer.OrdinalIgnoreCase)
    {
        "Initial Catalog", "Database", "InitialCatalog",
    };

    internal static Report Analyze(IEnumerable<Type> types)
    {
        var bodies = Bodies(types);
        var sinks = RootSinks().ToDictionary(s => (s.Method.Module, s.Method.MetadataToken));
        Report report;
        int passes = 0;
        bool grew;
        while (true)
        {
            passes++;
            report = new Report { MethodsWithIl = bodies.Count };
            grew = false;
            foreach (var b in bodies)
                grew |= Walk(b.M, b.Il, b.Ins, b.Body, sinks, report);
            if (!grew || passes >= PassCap) break;
        }
        report.Passes = passes;
        report.Converged = !grew;
        report.Sinks.AddRange(sinks.Values);
        return report;
    }

    private static bool Walk(MethodBase m, byte[] il, List<SessionSafetyAnalyzer.Instr> ins, MethodBody body,
        Dictionary<(Module, int), Sink> sinks, Report report)
    {
        if (ins.Count == 0) return false;
        var mod = m.Module;
        var index = new Dictionary<int, int>(ins.Count);
        for (int i = 0; i < ins.Count; i++) index[ins[i].Offset] = i;

        int locals;
        try { locals = body.LocalVariables.Count; } catch { locals = 0; }
        var parameters = m.GetParameters();
        int shift = m.IsStatic ? 0 : 1;
        int args = parameters.Length + shift;
        var root = Root(m.DeclaringType!);
        bool inGuard = root == typeof(OptionalDatabaseGuard);
        var where = root.FullName + "." + OriginName(m);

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
            var s = new State { Locals = new V[locals], Args = new V[args] };
            for (int p = 0; p < parameters.Length; p++)
                s.Args[p + shift] = parameters[p].ParameterType == typeof(string) ? new V(Kind.Param, p, null) : V.Unknown;
            if (shift == 1) s.Args[0] = V.Unknown;
            if (exceptionOnStack) s.Stack.Add(V.Unknown);
            return s;
        }

        var observed = new Dictionary<int, (string Sink, V Db)>();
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
        catch { /* walked from its entry only */ }

        while (work.Count > 0)
        {
            int i = work.Pop();
            var x = ins[i];
            var op = x.Op;
            var s = states[i]!.Copy();
            var st = s.Stack;
            V Pop()
            {
                if (st.Count == 0) return V.Unknown;
                var v = st[^1];
                st.RemoveAt(st.Count - 1);
                return v;
            }
            V Local(int k) => k >= 0 && k < s.Locals.Length ? s.Locals[k] : V.Unknown;
            void SetLocal(int k, V v) { if (k >= 0 && k < s.Locals.Length) s.Locals[k] = v; }
            V Arg(int k) => k >= 0 && k < s.Args.Length ? s.Args[k] : V.Unknown;

            if (op == OpCodes.Ldstr)
            {
                string? lit;
                try { lit = mod.ResolveString(x.Token); } catch { lit = null; }
                st.Add(lit == null ? V.Unknown : new V(IsSystem(lit) ? Kind.System : Kind.Literal, -1, lit));
            }
            else if (op == OpCodes.Ldarg_0) st.Add(Arg(0));
            else if (op == OpCodes.Ldarg_1) st.Add(Arg(1));
            else if (op == OpCodes.Ldarg_2) st.Add(Arg(2));
            else if (op == OpCodes.Ldarg_3) st.Add(Arg(3));
            else if (op == OpCodes.Ldarg || op == OpCodes.Ldarg_S) st.Add(Arg(x.Operand));
            else if (op == OpCodes.Ldarga || op == OpCodes.Ldarga_S) st.Add(V.Unknown);
            else if (op == OpCodes.Starg || op == OpCodes.Starg_S) { var v = Pop(); if (x.Operand < s.Args.Length) s.Args[x.Operand] = v; }
            else if (op == OpCodes.Ldloc_0) st.Add(Local(0));
            else if (op == OpCodes.Ldloc_1) st.Add(Local(1));
            else if (op == OpCodes.Ldloc_2) st.Add(Local(2));
            else if (op == OpCodes.Ldloc_3) st.Add(Local(3));
            else if (op == OpCodes.Ldloc || op == OpCodes.Ldloc_S) st.Add(Local(x.Operand));
            else if (op == OpCodes.Ldloca || op == OpCodes.Ldloca_S) st.Add(V.Unknown);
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
                    var argv = new V[n];
                    for (int k = n - 1; k >= 0; k--) argv[k] = Pop();
                    int first = hasThis ? 1 : 0;

                    var def = called is MethodInfo gm && gm.IsGenericMethod && !gm.IsGenericMethodDefinition
                        ? gm.GetGenericMethodDefinition() : called;
                    var owner = called.DeclaringType;

                    string? sinkName = null;
                    V db = V.None;
                    if (sinks.TryGetValue((def.Module, def.MetadataToken), out var sink))
                    {
                        sinkName = sink.Name;
                        db = first + sink.DbParameter < argv.Length ? argv[first + sink.DbParameter] : V.Unknown;
                    }
                    else if (owner != null && IsConnectionStringBuilder(owner) && called.Name == "set_InitialCatalog" && ps.Length == 1)
                    {
                        sinkName = owner.Name + ".set_InitialCatalog";
                        db = argv[first];
                    }
                    else if (owner != null && IsConnectionStringBuilder(owner) && called.Name == "set_Item" && ps.Length == 2)
                    {
                        var key = argv[first];
                        if (key.K is Kind.System or Kind.Literal)
                        {
                            if (key.Text != null && CatalogKeys.Contains(key.Text))
                            {
                                sinkName = owner.Name + ".set_Item[\"" + key.Text + "\"]";
                                db = argv[first + 1];
                            }
                        }
                        else
                        {
                            sinkName = owner.Name + ".set_Item[<key not a literal>]";
                            db = V.Unknown;
                        }
                    }
                    else if (owner != null && IsConnection(owner)
                             && (called.Name == "ChangeDatabase" || called.Name == "ChangeDatabaseAsync")
                             && ps.Length >= 1 && ps[0].ParameterType == typeof(string))
                    {
                        sinkName = owner.Name + "." + called.Name;
                        db = argv[first];
                    }

                    if (sinkName != null)
                    {
                        if (db.K == Kind.None) db = V.Unknown;
                        observed[x.Offset] = observed.TryGetValue(x.Offset, out var prior)
                            ? (sinkName, V.Join(prior.Db, db)) : (sinkName, db);
                    }

                    if (op == OpCodes.Newobj) st.Add(V.Unknown);
                    else if (called is MethodInfo mi && mi.ReturnType != typeof(void)) st.Add(V.Unknown);
                }
            }
            else if (op == OpCodes.Calli) st.Clear();
            else if (op == OpCodes.Leave || op == OpCodes.Leave_S) st.Clear();
            else
            {
                for (int k = PopCount(op); k > 0; k--) Pop();
                for (int k = PushCount(op); k > 0; k--) st.Add(V.Unknown);
            }

            var flow = op.FlowControl;
            if (flow == FlowControl.Branch || flow == FlowControl.Cond_Branch)
                foreach (var target in Targets(il, x)) Reach(target, s);
            if (flow != FlowControl.Branch && flow != FlowControl.Return && flow != FlowControl.Throw
                && op != OpCodes.Jmp && i + 1 < ins.Count)
                Reach(ins[i + 1].Offset, s);
        }

        bool grew = false;
        foreach (var (offset, o) in observed.OrderBy(kv => kv.Key))
        {
            report.Sites.Add(new Site(where, offset, o.Sink, o.Db.K, o.Db.Text, inGuard));
            // A pass-through becomes a sink for that parameter, so its CALLERS are judged. The guard never
            // does: a call into it is the sanctioned route, not a site.
            if (!inGuard && o.Db.K == Kind.Param && o.Db.Param >= 0
                && !sinks.ContainsKey((m.Module, m.MetadataToken)))
            {
                sinks[(m.Module, m.MetadataToken)] = new Sink(m, o.Db.Param, true);
                grew = true;
            }
        }
        return grew;
    }

    // ── Tripwires: CHARACTER scans over ldstr operands. Not the guarantee; they catch the shapes above's (1). ──

    private static readonly Regex CatalogInLiteral = new(
        @"(?i)(?:^|;)\s*(?:initial\s+catalog|database)\s*=\s*(?<db>[^;]*)", RegexOptions.Compiled);

    /// <summary>A string literal that names a non-system database as a connection-string key.</summary>
    internal static List<(string Method, string Literal)> LiteralCatalogs(IEnumerable<Type> types)
    {
        var found = new List<(string, string)>();
        foreach (var b in Bodies(types))
        {
            var where = Root(b.M.DeclaringType!).FullName + "." + OriginName(b.M);
            foreach (var x in b.Ins)
            {
                if (x.Op != OpCodes.Ldstr) continue;
                string? lit;
                try { lit = b.M.Module.ResolveString(x.Token); } catch { continue; }
                if (lit == null) continue;
                foreach (Match mt in CatalogInLiteral.Matches(lit))
                {
                    var db = mt.Groups["db"].Value.Trim().Trim('\'', '"', '{', '}');
                    if (db.Length > 0 && !IsSystem(db)) found.Add((where, lit));
                }
            }
        }
        return found;
    }

    /// <summary><c>String.Replace</c> within EIGHT instructions of a literal that holds <c>Database=</c> or
    /// <c>Initial Catalog=</c>: a connection string re-pointed at another database by text. Eight, not the
    /// retarget census's four: measured 2026-09-30, <c>connStr.Replace("Database=master", $"Database={db}", ...)</c>
    /// inside an async method puts the literal five instructions before the call, and a window of four missed it.
    /// Still a TRIPWIRE: a literal further back, or built elsewhere, is not seen.</summary>
    internal static List<(string Method, string Literal)> CatalogReplaces(IEnumerable<Type> types)
    {
        var found = new List<(string, string)>();
        foreach (var b in Bodies(types))
        {
            var where = Root(b.M.DeclaringType!).FullName + "." + OriginName(b.M);
            for (int i = 0; i < b.Ins.Count; i++)
            {
                var x = b.Ins[i];
                if (x.Op != OpCodes.Call && x.Op != OpCodes.Callvirt) continue;
                var called = SessionSafetyAnalyzer.Resolve(b.M.Module, x.Token, b.M);
                if (called?.DeclaringType != typeof(string) || called.Name != nameof(string.Replace)) continue;
                for (int k = Math.Max(0, i - 8); k < i; k++)
                {
                    if (b.Ins[k].Op != OpCodes.Ldstr) continue;
                    string? lit;
                    try { lit = b.M.Module.ResolveString(b.Ins[k].Token); } catch { lit = null; }
                    if (lit != null && (lit.Contains("database=", StringComparison.OrdinalIgnoreCase)
                                        || lit.Contains("initial catalog=", StringComparison.OrdinalIgnoreCase)))
                    {
                        found.Add((where, lit));
                        break;
                    }
                }
            }
        }
        return found;
    }

    // ── Machinery, as ServerListConnectionAnalyzer has it ────────────────────────────────────────────

    private sealed class State
    {
        public List<V> Stack = new();
        public V[] Locals = Array.Empty<V>();
        public V[] Args = Array.Empty<V>();

        public State Copy() => new() { Stack = new List<V>(Stack), Locals = (V[])Locals.Clone(), Args = (V[])Args.Clone() };

        public bool Join(State o)
        {
            bool changed = false;
            int n = Math.Min(Stack.Count, o.Stack.Count);
            for (int k = 1; k <= n; k++)
            {
                var j = V.Join(Stack[^k], o.Stack[^k]);
                if (j != Stack[^k]) { Stack[^k] = j; changed = true; }
            }
            changed |= JoinArray(Locals, o.Locals);
            changed |= JoinArray(Args, o.Args);
            return changed;
        }

        private static bool JoinArray(V[] into, V[] from)
        {
            bool changed = false;
            for (int k = 0; k < into.Length && k < from.Length; k++)
            {
                var j = V.Join(into[k], from[k]);
                if (j != into[k]) { into[k] = j; changed = true; }
            }
            return changed;
        }
    }

    private sealed record BodyOf(MethodBase M, byte[] Il, List<SessionSafetyAnalyzer.Instr> Ins, MethodBody Body);

    private static List<BodyOf> Bodies(IEnumerable<Type> types)
    {
        var methods = new List<BodyOf>();
        foreach (var t in types.Distinct())
            foreach (var m in DeclaredMethods(t))
            {
                MethodBody? body;
                byte[]? il;
                try { body = m.GetMethodBody(); il = body?.GetILAsByteArray(); } catch { continue; }
                if (body == null || il == null || il.Length == 0) continue;
                methods.Add(new BodyOf(m, il, SessionSafetyAnalyzer.Decode(il), body));
            }
        return methods;
    }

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

    internal static Type Root(Type t)
    {
        var cur = t;
        while (cur.DeclaringType != null) cur = cur.DeclaringType;
        return cur;
    }

    internal static string OriginName(MethodBase m)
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
