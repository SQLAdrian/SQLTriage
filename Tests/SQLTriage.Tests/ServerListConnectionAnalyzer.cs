/* In the name of God, the Merciful, the Compassionate */

using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using SQLTriage.Data;
using SQLTriage.Data.Models;
using SQLTriage.Data.Services;

namespace SQLTriage.Tests;

/// <summary>
/// Reads compiled IL for two ways a connection string can name the wrong server, and one way it can be
/// pointed at a new one. <c>ServerListConnectionCensusTests</c> is the census that runs this and pins
/// ZERO offenders of each kind, never a count.
///
/// <para><b>SHAPE 1, the raw list (lane sweep2-wp2b).</b> A call to a connection builder whose SERVER
/// argument is the value of <see cref="ServerConnection.ServerNames"/>. A record's ServerNames can hold a
/// LIST of servers, and a connection string built from the whole list reaches no server; the invariant
/// is that it goes through <see cref="ServerConnection.GetServerList"/> or
/// <see cref="SelectedServerResolver"/> first.</para>
///
/// <para><b>SHAPE 2, a picked record sent to another server (lane sweep2-sec1, the credential
/// boundary stated at <see cref="SelectedServerResolver"/>).</b> A record picked with NO predicate is
/// paired with a server that did not come from that same record's own list. A pick is
/// <c>Enumerable.First</c> or <c>FirstOrDefault</c> (the one-parameter overloads), or an indexer, over a
/// record list, or <c>GetDefaultConnection()</c>. A record list is the return of
/// <c>GetEnabledConnections()</c> or <c>GetConnections()</c> on a connection manager, or a parameter
/// typed as a collection of <see cref="ServerConnection"/>. "Paired" means handed to a connection builder
/// as its receiver, or to a constructor that binds a record to a server (<see cref="ServerTarget"/>,
/// <c>ScheduledTaskEngine.TaskTarget</c>, a <c>(ServerConnection, string)</c> tuple). The server is clean
/// only when it MUST come from the same pick's <c>GetServerList()</c> on every path, through an element
/// read (an indexer, an enumerator, <c>First</c>, <c>Where</c> and the like). That fact is joined with
/// AND at every merge, while the ServerNames fact is joined with OR. Two reads of the same list at the
/// same constant index (<c>enabled[0]</c> twice) are the same pick, so the connection factory's old
/// tail, <c>enabled[0].GetConnectionStringForDashboard(enabled[0].GetServerList()[0])</c>, is clean.</para>
///
/// <para><b>SHAPE 3, a re-target (a plain call census, no dataflow).</b> Every call that points an
/// already-built connection string at a server: <c>SqlConnectionStringBuilder.set_DataSource</c> and
/// <c>set_Item</c> (both SqlClient namespaces) and <c>DbConnectionStringBuilder.set_Item</c>, matched by
/// the DECLARING TYPE of the resolved call (so a <c>Dictionary</c> keyed "Server" is not one, and nor is
/// the SQLite builder, whose data source is a file), and <c>String.Replace</c> within four instructions
/// of a string literal holding <c>Server=</c> or <c>Data Source=</c>. The census checks the SET of
/// methods that do this.</para>
///
/// <para><b>SHAPE 4, a record found BY A SERVER NAME and then sent to its FIRST server (lane gemini-tables-build
/// batch 2, item multi-server-record-acts-on-first-server, finding C3-M1).</b> INVARIANT: code that resolves a
/// server from a multi-server connection record acts on the server it was asked for, or refuses with a
/// sentence; it never silently takes the first. The shape: an OWNER LOOKUP, a record taken from a record
/// collection by <c>List&lt;ServerConnection&gt;.Find</c> or the predicate overload of <c>First</c>,
/// <c>FirstOrDefault</c>, <c>Single</c>, <c>SingleOrDefault</c>, <c>Last</c> or <c>LastOrDefault</c>, whose
/// predicate's own body calls <c>GetServerList()</c> (a server-name predicate; a lookup by id or by
/// <c>ServerNames</c> is not one), handed to a connection builder whose server argument is a POSITIONAL
/// element of that same record's <c>GetServerList()</c> on any path: a constant-index indexer, or the
/// no-predicate <c>First</c>, <c>FirstOrDefault</c>, <c>Last</c>, <c>LastOrDefault</c>, <c>Single</c>,
/// <c>SingleOrDefault</c>, <c>ElementAt</c> or <c>ElementAtOrDefault</c>. The positional fact is OR-joined,
/// so <c>servers.Count &gt; 0 ? servers[0] : name</c> and <c>match ?? servers[0]</c> are both offenders. The
/// element the predicate overload of <c>FirstOrDefault</c> returns (the matched server), the requested name
/// itself, and each element of a loop are clean. An owner, its list or a positional element stored to a field
/// (an async state machine, a closure) is read back as "present, identity unknown" and still flagged when it
/// meets the other half. The shared resolver every such site now calls is <see cref="ServerRecordResolver"/>.</para>
///
/// <para><b>HOW IT READS.</b> A sibling of <see cref="SessionSafetyAnalyzer"/>, on the same decoder
/// (<see cref="SessionSafetyAnalyzer.Decode"/> and <see cref="SessionSafetyAnalyzer.Resolve"/>). It runs
/// its own abstract interpretation: every stack slot, local and argument carries the facts above, branch
/// targets and exception handlers are seeded, and states are merged at every join, so a
/// <c>cond ? x.ServerNames : y</c> or a <c>x?.ServerNames ?? ""</c> reaches the call with the fact intact.
/// A field that is ever stored from the ServerNames getter carries that fact assembly-wide, and a field
/// ever stored from a pick carries "a pick of unknown identity", both to a fixpoint. That is how a value
/// hoisted into an async state machine or a lambda's closure is still seen. A pick read back from a
/// field has lost its identity, so it is flagged whatever server it meets. Each method is walked in two
/// phases, so the AND-joined fact never meets a value computed before a record list reached its pick
/// site (the reason is at <c>Walk</c>).</para>
///
/// <para><b>THE SINKS</b>, matched by resolved method token, never by name: the three
/// <c>ServerConnection</c> connection builders (<c>GetConnectionString(string)</c>,
/// <c>GetConnectionString(string, string)</c>, <c>GetConnectionStringForDashboard(string)</c>),
/// <c>DatabaseAvailabilityService.DatabaseExistsOnServerAsync</c> (shape 1 only: it builds its own
/// <c>Server=...</c> string with no record), and the two pairing constructors. The tuple is matched by
/// its constructed type.</para>
///
/// <para><b>WHAT IT CANNOT SEE</b>, stated so a green run is not read as more than it is:
/// (1) a PARAMETER. Flow between methods is not followed. A method handed the list, or handed a record
/// and a server, by its caller is judged only on what it does with them. So the roughly 45 helpers that
/// take <c>(conn, server)</c> as parameters are outside both shapes; their provenance lives in their
/// callers, and the lane's report enumerates them by hand. The two discovery probes that send a seed
/// record's login to servers found from it are this shape, and a deliberate exception (see
/// <c>SqlTopologyProbe.ProbeAsync</c>). (2) a value changed by ANY call on the way: <c>Trim()</c>,
/// <c>Split(...)[0]</c>, string interpolation or concatenation, or a helper method or property that
/// returns ServerNames. For shape 2 this cuts the other way: a server from the record's own list that
/// passes through <c>Trim()</c> is no longer PROVED to be from the list, so it is flagged. (3) arrays,
/// and a record list that passes through any call (<c>ToList()</c>, <c>Where(...)</c>) before the pick.
/// A pick WITH a predicate is an owner lookup, not a pick, and is not flagged. (4) any other sink: a
/// hand-built <c>Server=...</c> string, or a Razor component parameter bound to ServerNames. (5) code
/// the profile under test does not compile: the community build has no Alerts, ScheduledTasks or
/// XEvents page, so it checks the sites it has. (6) reflection or dynamic dispatch. (7) for shape 3,
/// <c>DbConnectionStringBuilder.Add</c>, a whole <c>ConnectionString</c> reassigned, <c>Regex.Replace</c>,
/// and a literal more than four instructions before its <c>Replace</c>. (8) for shape 2, any OTHER way
/// to take one record: <c>Last()</c>, <c>Single()</c>, <c>ElementAt(n)</c>, or a loop that stops at its
/// first record, and <c>ServerConnectionManager.CurrentServer</c> paired with a server outside its own
/// list. Only the pick shapes named above are read as a pick. (9) for shape 4: a record found by id
/// (<c>GetConnection(id)</c>), by <c>ServerNames</c>, or through a helper method; a predicate that reaches
/// <c>GetServerList()</c> only through another call; a positional element taken through a helper or a
/// non-constant index; and a record and server handed to a helper that is not a sink (the executor's
/// <c>DiskIoService.GetSnapshotAsync(conn, server)</c> is one). <c>Owner_blind_id_lookup</c> and
/// <c>Owner_blind_first_through_a_helper</c> in the census pass list are the measured specimens. <c>Pick_blind_last_record</c> and
/// <c>Pick_blind_current_server</c> in <c>ServerListConnectionCensusTests</c>' pass list are the
/// specimens for the two of those measured, so that list goes red if the analyser ever learns them and
/// this paragraph goes stale. A hit is a real flow; a miss is a statement about the flows above
/// only.</para>
/// </summary>
internal static class ServerListConnectionAnalyzer
{
    /// <summary>How a sink takes its record: as the receiver, as a parameter, or not at all.</summary>
    internal const int RecordIsReceiver = -1;
    internal const int NoRecord = -2;

    /// <summary>A connection builder or pairing constructor, the index of its server parameter, and
    /// where its record comes from.</summary>
    internal sealed record Sink(MethodBase Method, int ServerParameter, int RecordParameter)
    {
        public string Name => Method is ConstructorInfo
            ? "new " + Method.DeclaringType!.Name + "(" + string.Join(", ", Method.GetParameters().Select(p => p.ParameterType.Name)) + ")"
            : Method.DeclaringType!.Name + "." + Method.Name
              + "(" + string.Join(", ", Method.GetParameters().Select(p => p.ParameterType.Name)) + ")";
    }

    /// <summary>One call to a sink: where it is, which sink, and which shape, if any, it breaks.</summary>
    internal sealed record SinkCall(string Method, string Sink, int Offset, bool FromServerNames, bool PickedRecordElsewhere = false,
        bool OwnerSentToPosition = false)
    {
        public override string ToString() =>
            $"{Method} IL_{Offset:X4} -> {Sink}"
            + (FromServerNames ? "  <- server argument is ServerNames" : "")
            + (PickedRecordElsewhere ? "  <- record picked with no predicate, server not from that record's own list" : "")
            + (OwnerSentToPosition ? "  <- record found by a server name, server is a positional element of its list" : "");
    }

    /// <summary>One call that re-targets a connection string (shape 3).</summary>
    internal sealed record RetargetCall(string Method, int Offset, string What)
    {
        public override string ToString() => $"{Method} IL_{Offset:X4} -> {What}";
    }

    internal sealed class Report
    {
        public List<SinkCall> SinkCalls { get; } = new();
        /// <summary>Shape 1 offenders.</summary>
        public List<SinkCall> Offenders => SinkCalls.Where(c => c.FromServerNames).ToList();
        /// <summary>Shape 2 offenders.</summary>
        public List<SinkCall> PickOffenders => SinkCalls.Where(c => c.PickedRecordElsewhere).ToList();
        /// <summary>Shape 4 offenders.</summary>
        public List<SinkCall> OwnerOffenders => SinkCalls.Where(c => c.OwnerSentToPosition).ToList();
        public int MethodsWithIl { get; set; }
        public int Passes { get; set; }
        /// <summary>False when the field fixpoint was cut off by the pass cap, so the result may be short.</summary>
        public bool Converged { get; set; }
        public int CarryingFields { get; set; }
        public int PickCarryingFields { get; set; }
    }

    internal const int PassCap = 20;

    /// <summary>The ServerNames getter, the only source. Null only if the property was renamed.</summary>
    internal static MethodInfo? Source() =>
        typeof(ServerConnection).GetProperty(nameof(ServerConnection.ServerNames))?.GetGetMethod();

    /// <summary>The GetServerList method, the one list a pick's server may come from.</summary>
    internal static MethodInfo? ServerListMethod() =>
        typeof(ServerConnection).GetMethod(nameof(ServerConnection.GetServerList), Type.EmptyTypes);

    /// <summary>
    /// Every sink, by reflection over the declaring types. Each builder must have a string server
    /// parameter named <c>serverName</c>; a sink that stops matching drops out, which the census checks
    /// by name.
    /// </summary>
    internal static IReadOnlyList<Sink> Sinks()
    {
        var sinks = new List<Sink>();
        foreach (var m in typeof(ServerConnection).GetMethods(BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly))
        {
            if (m.Name != nameof(ServerConnection.GetConnectionString)
                && m.Name != nameof(ServerConnection.GetConnectionStringForDashboard)) continue;
            var ps = m.GetParameters();
            if (ps.Length > 0 && ps[0].ParameterType == typeof(string) && ps[0].Name == "serverName")
                sinks.Add(new Sink(m, 0, RecordIsReceiver));
        }
        var exists = typeof(DatabaseAvailabilityService).GetMethod(nameof(DatabaseAvailabilityService.DatabaseExistsOnServerAsync));
        if (exists != null)
        {
            var ps = exists.GetParameters();
            if (ps.Length > 0 && ps[0].ParameterType == typeof(string) && ps[0].Name == "serverName")
                sinks.Add(new Sink(exists, 0, NoRecord));
        }
        foreach (var pairing in new[] { typeof(ServerTarget), typeof(ScheduledTaskEngine.TaskTarget) })
        {
            var ctor = pairing.GetConstructor(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance,
                null, new[] { typeof(ServerConnection), typeof(string) }, null);
            if (ctor != null) sinks.Add(new Sink(ctor, 1, 0));
        }
        return sinks;
    }

    /// <summary>The <c>(ServerConnection, string)</c> tuple constructor, matched by constructed type.</summary>
    private static bool IsPairingTuple(MethodBase called) =>
        called is ConstructorInfo
        && called.DeclaringType is { IsGenericType: true } t
        && t.GetGenericTypeDefinition() == typeof(ValueTuple<,>)
        && t.GetGenericArguments()[0] == typeof(ServerConnection)
        && t.GetGenericArguments()[1] == typeof(string);

    private const string TupleSinkName = "new ValueTuple(ServerConnection, String)";

    /// <summary>Walks every method declared on <paramref name="types"/> (nested types included when
    /// the caller passes them, as <see cref="SessionSafetyAnalyzer.TypesOf"/> does).</summary>
    internal static Report Analyze(IEnumerable<Type> types)
    {
        var ctx = new Context(Source(), ServerListMethod(), Sinks());
        var methods = Bodies(types);

        Report report;
        int passes = 0;
        bool grew;
        while (true)
        {
            passes++;
            report = new Report { MethodsWithIl = methods.Count };
            grew = false;
            foreach (var (m, il, ins, body) in methods)
                grew |= Walk(m, il, ins, body, ctx, report);
            if (!grew || passes >= PassCap) break;
        }
        report.Passes = passes;
        report.Converged = !grew;
        report.CarryingFields = ctx.Carrying.Count;
        report.PickCarryingFields = ctx.PickCarrying.Count;
        return report;
    }

    /// <summary>Shape 3: every re-targeting call in the methods declared on <paramref name="types"/>.</summary>
    internal static List<RetargetCall> RetargetCalls(IEnumerable<Type> types)
    {
        var found = new List<RetargetCall>();
        foreach (var (m, _, ins, _) in Bodies(types))
        {
            var where = Root(m.DeclaringType!).FullName + "." + OriginName(m);
            for (int i = 0; i < ins.Count; i++)
            {
                var x = ins[i];
                if (x.Op != OpCodes.Call && x.Op != OpCodes.Callvirt) continue;
                var called = SessionSafetyAnalyzer.Resolve(m.Module, x.Token, m);
                var owner = called?.DeclaringType;
                if (called == null || owner == null) continue;

                if (IsConnectionStringBuilder(owner) && (called.Name == "set_DataSource" || called.Name == "set_Item"))
                {
                    found.Add(new RetargetCall(where, x.Offset, owner.Name + "." + called.Name));
                    continue;
                }
                if (owner == typeof(string) && called.Name == nameof(string.Replace))
                {
                    for (int k = Math.Max(0, i - 4); k < i; k++)
                    {
                        if (ins[k].Op != OpCodes.Ldstr) continue;
                        string? literal;
                        try { literal = m.Module.ResolveString(ins[k].Token); } catch { literal = null; }
                        if (literal != null
                            && (literal.Contains("server=", StringComparison.OrdinalIgnoreCase)
                                || literal.Contains("data source=", StringComparison.OrdinalIgnoreCase)))
                        {
                            found.Add(new RetargetCall(where, x.Offset, "String.Replace near \"" + literal + "\""));
                            break;
                        }
                    }
                }
            }
        }
        return found;
    }

    // Matched by the DECLARING type of the resolved call, exactly: the two SQL Server builders, and the
    // base class whose indexer any builder's "Data Source" key can land on. A subclass for another
    // provider (SqliteConnectionStringBuilder, whose DataSource is a file path and carries no SQL
    // login) is out: measured 2026-09-22, SqliteCipherHelper sets it three times.
    private static bool IsConnectionStringBuilder(Type t) => t.FullName is
        "Microsoft.Data.SqlClient.SqlConnectionStringBuilder"
        or "System.Data.SqlClient.SqlConnectionStringBuilder"
        or "System.Data.Common.DbConnectionStringBuilder";

    private static List<(MethodBase M, byte[] Il, List<SessionSafetyAnalyzer.Instr> Ins, MethodBody Body)> Bodies(IEnumerable<Type> types)
    {
        var methods = new List<(MethodBase, byte[], List<SessionSafetyAnalyzer.Instr>, MethodBody)>();
        foreach (var t in types.Distinct())
            foreach (var m in DeclaredMethods(t))
            {
                MethodBody? body;
                byte[]? il;
                try { body = m.GetMethodBody(); il = body?.GetILAsByteArray(); } catch { continue; }
                if (body == null || il == null || il.Length == 0) continue;
                methods.Add((m, il, SessionSafetyAnalyzer.Decode(il), body));
            }
        return methods;
    }

    private sealed class Context
    {
        public Context(MethodInfo? source, MethodInfo? serverList, IReadOnlyList<Sink> sinks)
        {
            Source = source;
            ServerList = serverList;
            SinkByToken = sinks.ToDictionary(s => (s.Method.Module, s.Method.MetadataToken));
        }
        public MethodInfo? Source { get; }
        public MethodInfo? ServerList { get; }
        public Dictionary<(Module, int), Sink> SinkByToken { get; }
        /// <summary>Fields ever stored from the ServerNames getter.</summary>
        public HashSet<(Module, int)> Carrying { get; } = new();
        /// <summary>Fields ever stored from a pick.</summary>
        public HashSet<(Module, int)> PickCarrying { get; } = new();
        /// <summary>Shape 4: fields ever stored from an owner lookup, its server list, or a positional element of it.</summary>
        public HashSet<(Module, int)> OwnerCarrying { get; } = new();
        public HashSet<(Module, int)> OwnerListCarrying { get; } = new();
        public HashSet<(Module, int)> PositionalCarrying { get; } = new();
        /// <summary>Shape 4: whether a delegate's target method calls GetServerList() in its own body, by method.</summary>
        public Dictionary<(Module, int), bool> ReadsServerList { get; } = new();
    }

    private const int Conflict = -1;

    /// <summary>
    /// The abstract value of one slot. <c>Names</c>: came from the ServerNames getter (OR-joined).
    /// <c>Records</c>: a record list, by identity. <c>Pick</c>: a record picked with no predicate, by
    /// identity. Both identities join to <c>Conflict</c> when two paths disagree. <c>ListOf</c>: a list,
    /// enumerator or element of the <c>GetServerList()</c> of the pick with that identity (AND-joined:
    /// any disagreement clears it).
    /// </summary>
    /// Shape 4 (all OR-joined through <c>JoinId</c>, so a fact on ANY path survives): <c>Owner</c>, a record
    /// found by a server-name predicate, by identity; <c>OwnerList</c>, that owner's <c>GetServerList()</c>;
    /// <c>Positional</c>, a positional element of that list; <c>ServerPredicate</c>, a delegate whose target
    /// calls <c>GetServerList()</c>.
    private readonly record struct V(bool Names, int Records, int Pick, int ListOf,
        int Owner = 0, int OwnerList = 0, int Positional = 0, bool ServerPredicate = false)
    {
        public static V Join(V a, V b) => new(
            a.Names || b.Names,
            JoinId(a.Records, b.Records),
            JoinId(a.Pick, b.Pick),
            a.ListOf == b.ListOf ? a.ListOf : 0,
            JoinId(a.Owner, b.Owner),
            JoinId(a.OwnerList, b.OwnerList),
            JoinId(a.Positional, b.Positional),
            a.ServerPredicate || b.ServerPredicate);

        public static int JoinId(int a, int b) => a == b ? a : a == 0 ? b : b == 0 ? a : Conflict;
    }

    // The abstract state at one instruction: the stack, the locals and the arguments.
    private sealed class State
    {
        public List<V> Stack = new();
        public V[] Locals = Array.Empty<V>();
        public V[] Args = Array.Empty<V>();

        public State Copy() => new() { Stack = new List<V>(Stack), Locals = (V[])Locals.Clone(), Args = (V[])Args.Clone() };

        /// <summary>Joins <paramref name="o"/> into this state; true when anything changed.</summary>
        public bool Join(State o)
        {
            bool changed = false;
            int n = Math.Min(Stack.Count, o.Stack.Count);   // equal in verifiable IL; aligned at the top if not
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

    private static readonly HashSet<string> ElementPreservingLinq = new(StringComparer.Ordinal)
    {
        "First", "FirstOrDefault", "Single", "SingleOrDefault", "Last", "LastOrDefault", "ElementAt",
        "ElementAtOrDefault", "Where", "Take", "Skip", "Distinct", "OrderBy", "OrderByDescending",
        "ToList", "ToArray", "AsEnumerable",
    };

    private static readonly HashSet<string> ElementPreservingMember = new(StringComparer.Ordinal)
    {
        "get_Item", "GetEnumerator", "get_Current", "ToArray",
    };

    private static bool IsManager(Type? t) => t != null && typeof(IServerConnectionManager).IsAssignableFrom(t);

    // Shape 4: the no-predicate element reads that take an element BY POSITION.
    private static readonly HashSet<string> PositionalLinq = new(StringComparer.Ordinal)
    {
        "First", "FirstOrDefault", "Last", "LastOrDefault", "Single", "SingleOrDefault", "ElementAt", "ElementAtOrDefault",
    };

    // Shape 4: calls that leave an owner's list a list of the same servers.
    private static readonly HashSet<string> ListKeepingLinq = new(StringComparer.Ordinal)
    {
        "ToList", "ToArray", "AsEnumerable", "Where", "OrderBy", "OrderByDescending", "Distinct", "Take", "Skip",
    };

    // Shape 4: the predicate overloads that take ONE record out of a record collection.
    private static readonly HashSet<string> PredicateLookups = new(StringComparer.Ordinal)
    {
        "First", "FirstOrDefault", "Single", "SingleOrDefault", "Last", "LastOrDefault",
    };

    /// <summary>
    /// Shape 4: <c>List&lt;ServerConnection&gt;.Find(pred)</c>, or a predicate overload of
    /// <see cref="PredicateLookups"/> over a sequence of <see cref="ServerConnection"/>, whose predicate
    /// argument is a delegate over a method that calls <c>GetServerList()</c>.
    /// </summary>
    private static bool IsOwnerLookup(MethodBase called, V[] argv, bool hasThis)
    {
        var owner = called.DeclaringType;
        if (hasThis && called.Name == "Find" && owner != null && IsRecordCollection(owner) && argv.Length == 2)
            return argv[1].ServerPredicate;
        if (!hasThis && owner == typeof(Enumerable) && PredicateLookups.Contains(called.Name) && argv.Length == 2
            && called is MethodInfo mi && mi.IsGenericMethod && mi.GetGenericArguments()[0] == typeof(ServerConnection)
            && mi.GetParameters()[1].ParameterType.IsGenericType
            && mi.GetParameters()[1].ParameterType.GetGenericTypeDefinition() == typeof(Func<,>))
            return argv[1].ServerPredicate;
        return false;
    }

    /// <summary>Shape 4: whether the method a delegate is built over calls <c>GetServerList()</c> in its own body.</summary>
    private static bool TargetReadsServerList(Module mod, int token, MethodBase ctxMethod, Context ctx)
    {
        if (ctx.ServerList == null) return false;
        if (ctx.ReadsServerList.TryGetValue((mod, token), out var known)) return known;
        bool reads = false;
        try
        {
            var target = SessionSafetyAnalyzer.Resolve(mod, token, ctxMethod);
            var il = target?.GetMethodBody()?.GetILAsByteArray();
            if (target != null && il != null)
                foreach (var x in SessionSafetyAnalyzer.Decode(il))
                {
                    if (x.Op != OpCodes.Call && x.Op != OpCodes.Callvirt) continue;
                    var c = SessionSafetyAnalyzer.Resolve(target.Module, x.Token, target);
                    if (c != null && c.Module == ctx.ServerList.Module && c.MetadataToken == ctx.ServerList.MetadataToken)
                    {
                        reads = true;
                        break;
                    }
                }
        }
        catch { reads = false; }
        ctx.ReadsServerList[(mod, token)] = reads;
        return reads;
    }

    private static bool IsRecordCollection(Type t)
    {
        if (t.IsByRef) t = t.GetElementType()!;
        if (t == typeof(ServerConnection[])) return true;
        return t.IsGenericType && t.Namespace == "System.Collections.Generic"
            && t.GetGenericArguments().Length == 1 && t.GetGenericArguments()[0] == typeof(ServerConnection);
    }

    private static int ConstantIndex(List<SessionSafetyAnalyzer.Instr> ins, int i)
    {
        if (i == 0) return -1;
        var p = ins[i - 1].Op;
        if (p == OpCodes.Ldc_I4_0) return 0;
        if (p == OpCodes.Ldc_I4_1) return 1;
        if (p == OpCodes.Ldc_I4_2) return 2;
        if (p == OpCodes.Ldc_I4_3) return 3;
        if (p == OpCodes.Ldc_I4_S) return ins[i - 1].Operand;
        return -1;
    }

    private static bool Walk(MethodBase m, byte[] il, List<SessionSafetyAnalyzer.Instr> ins, MethodBody body,
        Context ctx, Report report)
    {
        if (ins.Count == 0) return false;
        var mod = m.Module;
        var index = new Dictionary<int, int>(ins.Count);
        for (int i = 0; i < ins.Count; i++) index[ins[i].Offset] = i;

        // Identities, stable within this walk: a record list by where it came from, a pick by
        // (list, constant index) or by call site when the index is not a constant.
        var ids = new Dictionary<(string, int, int), int>();
        int Id(string kind, int a, int b)
        {
            if (!ids.TryGetValue((kind, a, b), out var id)) { id = ids.Count + 1; ids[(kind, a, b)] = id; }
            return id;
        }

        int locals;
        try { locals = body.LocalVariables.Count; } catch { locals = 0; }
        var parameters = m.GetParameters();
        int shift = m.IsStatic ? 0 : 1;
        int args = parameters.Length + shift;

        // TWO PHASES. The "from this pick's own list" fact is AND-joined, so it must never meet a value
        // computed from stale information. It can: a record list that arrives through a join (the
        // factory's `_manager?.GetEnabledConnections()`) is first seen as "not a list" on the path
        // that reaches the join first, the pick site then yields "no pick", its GetServerList yields
        // "not from a pick's list", and that stale value AND-joins the correct one away later. Measured
        // 2026-09-22 on the factory's old tail, a false positive. So phase 1 runs to a fixpoint and
        // records every pick site's converged identity, and phase 2 re-runs from fresh states with each
        // pick site giving that identity from its first visit. Only phase 2 is reported.
        var sitePick = new Dictionary<int, int>();
        int phase = 1;
        int PickAt(int offset, int computed)
        {
            sitePick.TryGetValue(offset, out var known);
            if (phase == 1) { sitePick[offset] = V.JoinId(known, computed); return computed; }
            return V.JoinId(computed, known);
        }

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
                if (IsRecordCollection(parameters[p].ParameterType))
                    s.Args[p + shift] = new V(false, Id("arg", p, 0), 0, 0);
            if (exceptionOnStack) s.Stack.Add(default);
            return s;
        }

        var observed = new Dictionary<int, (string Sink, bool Names, bool Pick, bool Owner)>();
        bool grew = false;

        for (phase = 1; phase <= 2; phase++)
        {
        Array.Clear(states);
        work.Clear();
        observed.Clear();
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

        while (work.Count > 0)
        {
            int i = work.Pop();
            var ins0 = ins[i];
            var op = ins0.Op;
            var s = states[i]!.Copy();
            var st = s.Stack;

            V Pop()
            {
                if (st.Count == 0) return default;
                var v = st[^1];
                st.RemoveAt(st.Count - 1);
                return v;
            }
            V Local(int k) => k >= 0 && k < s.Locals.Length ? s.Locals[k] : default;
            void SetLocal(int k, V v) { if (k >= 0 && k < s.Locals.Length) s.Locals[k] = v; }
            V Arg(int k) => k >= 0 && k < s.Args.Length ? s.Args[k] : default;
            V FieldValue(int token)
            {
                if (FieldId(mod, token, m) is not { } id) return default;
                return new V(ctx.Carrying.Contains(id), 0, ctx.PickCarrying.Contains(id) ? Conflict : 0, 0,
                    Owner: ctx.OwnerCarrying.Contains(id) ? Conflict : 0,
                    OwnerList: ctx.OwnerListCarrying.Contains(id) ? Conflict : 0,
                    Positional: ctx.PositionalCarrying.Contains(id) ? Conflict : 0);
            }

            if (op == OpCodes.Ldarg_0) st.Add(Arg(0));
            else if (op == OpCodes.Ldarg_1) st.Add(Arg(1));
            else if (op == OpCodes.Ldarg_2) st.Add(Arg(2));
            else if (op == OpCodes.Ldarg_3) st.Add(Arg(3));
            else if (op == OpCodes.Ldarg || op == OpCodes.Ldarg_S || op == OpCodes.Ldarga || op == OpCodes.Ldarga_S) st.Add(Arg(ins0.Operand));
            else if (op == OpCodes.Starg || op == OpCodes.Starg_S) { var v = Pop(); if (ins0.Operand < s.Args.Length) s.Args[ins0.Operand] = v; }
            else if (op == OpCodes.Ldloc_0) st.Add(Local(0));
            else if (op == OpCodes.Ldloc_1) st.Add(Local(1));
            else if (op == OpCodes.Ldloc_2) st.Add(Local(2));
            else if (op == OpCodes.Ldloc_3) st.Add(Local(3));
            else if (op == OpCodes.Ldloc || op == OpCodes.Ldloc_S || op == OpCodes.Ldloca || op == OpCodes.Ldloca_S) st.Add(Local(ins0.Operand));
            else if (op == OpCodes.Stloc_0) SetLocal(0, Pop());
            else if (op == OpCodes.Stloc_1) SetLocal(1, Pop());
            else if (op == OpCodes.Stloc_2) SetLocal(2, Pop());
            else if (op == OpCodes.Stloc_3) SetLocal(3, Pop());
            else if (op == OpCodes.Stloc || op == OpCodes.Stloc_S) SetLocal(ins0.Operand, Pop());
            else if (op == OpCodes.Dup) { var v = Pop(); st.Add(v); st.Add(v); }
            else if (op == OpCodes.Castclass || op == OpCodes.Isinst) { var v = Pop(); st.Add(v); }
            else if (op == OpCodes.Ldfld || op == OpCodes.Ldflda) { Pop(); st.Add(FieldValue(ins0.Token)); }
            else if (op == OpCodes.Ldsfld || op == OpCodes.Ldsflda) st.Add(FieldValue(ins0.Token));
            else if (op == OpCodes.Stfld || op == OpCodes.Stsfld)
            {
                var v = Pop();
                if (op == OpCodes.Stfld) Pop();
                if (FieldId(mod, ins0.Token, m) is { } id)
                {
                    if (v.Names && ctx.Carrying.Add(id)) grew = true;
                    if (v.Pick != 0 && ctx.PickCarrying.Add(id)) grew = true;
                    if (v.Owner != 0 && ctx.OwnerCarrying.Add(id)) grew = true;
                    if (v.OwnerList != 0 && ctx.OwnerListCarrying.Add(id)) grew = true;
                    if (v.Positional != 0 && ctx.PositionalCarrying.Add(id)) grew = true;
                }
            }
            else if (op == OpCodes.Call || op == OpCodes.Callvirt || op == OpCodes.Newobj)
            {
                var called = SessionSafetyAnalyzer.Resolve(mod, ins0.Token, m);
                if (called == null) st.Clear();
                else
                {
                    bool hasThis = op != OpCodes.Newobj && !called.IsStatic;
                    int n = called.GetParameters().Length + (hasThis ? 1 : 0);
                    var argv = new V[n];
                    for (int k = n - 1; k >= 0; k--) argv[k] = Pop();
                    int first = hasThis ? 1 : 0;   // index of the first declared parameter in argv

                    var def = called is MethodInfo gm && gm.IsGenericMethod && !gm.IsGenericMethodDefinition
                        ? gm.GetGenericMethodDefinition() : called;

                    Sink? sink = ctx.SinkByToken.TryGetValue((def.Module, def.MetadataToken), out var found) ? found : null;
                    string? sinkName = sink?.Name;
                    int serverAt = -1, recordAt = -1;
                    if (sink != null)
                    {
                        serverAt = first + sink.ServerParameter;
                        recordAt = sink.RecordParameter == RecordIsReceiver ? 0
                                 : sink.RecordParameter == NoRecord ? -1 : first + sink.RecordParameter;
                    }
                    else if (IsPairingTuple(called))
                    {
                        sinkName = TupleSinkName;
                        serverAt = first + 1;
                        recordAt = first;
                    }

                    if (sinkName != null)
                    {
                        var server = serverAt >= 0 && serverAt < argv.Length ? argv[serverAt] : default;
                        var record = recordAt >= 0 && recordAt < argv.Length ? argv[recordAt] : default;
                        bool names = server.Names;
                        bool pick = record.Pick != 0 && !(record.Pick > 0 && server.ListOf == record.Pick);
                        // Shape 4: the record was found by a server name, and the server is a positional
                        // element of that record's own list (Conflict = read back from a field, identity lost).
                        bool owner = record.Owner != 0 && server.Positional != 0
                            && (server.Positional == record.Owner || server.Positional == Conflict || record.Owner == Conflict);
                        observed[ins0.Offset] = observed.TryGetValue(ins0.Offset, out var prior)
                            ? (sinkName, prior.Names || names, prior.Pick || pick, prior.Owner || owner) : (sinkName, names, pick, owner);
                    }

                    if (op == OpCodes.Newobj)
                        // A delegate built over a server-name predicate keeps that fact for Find / First(pred).
                        st.Add(called.DeclaringType != null && typeof(Delegate).IsAssignableFrom(called.DeclaringType)
                            ? new V(false, 0, 0, 0, ServerPredicate: argv.Any(a => a.ServerPredicate))
                            : default);
                    else if (called is MethodInfo mi && mi.ReturnType != typeof(void))
                        st.Add(Result(def, called, argv, hasThis, ins, i, ctx, Id, PickAt));
                }
            }
            else if (op == OpCodes.Ldftn || op == OpCodes.Ldvirtftn)
            {
                if (op == OpCodes.Ldvirtftn) Pop();
                st.Add(new V(false, 0, 0, 0, ServerPredicate: TargetReadsServerList(mod, ins0.Token, m, ctx)));
            }
            else if (op == OpCodes.Calli) st.Clear();   // signature not resolved here: forget the stack, do not invent
            else if (op == OpCodes.Leave || op == OpCodes.Leave_S) st.Clear();
            else
            {
                for (int k = PopCount(op); k > 0; k--) Pop();
                for (int k = PushCount(op); k > 0; k--) st.Add(default);
            }

            // Successors.
            var flow = op.FlowControl;
            if (flow == FlowControl.Branch || flow == FlowControl.Cond_Branch)
                foreach (var target in Targets(il, ins0)) Reach(target, s);
            if (flow != FlowControl.Branch && flow != FlowControl.Return && flow != FlowControl.Throw
                && op != OpCodes.Jmp && i + 1 < ins.Count)
                Reach(ins[i + 1].Offset, s);
        }
        }

        var where = Root(m.DeclaringType!).FullName + "." + OriginName(m);
        foreach (var (offset, o) in observed.OrderBy(kv => kv.Key))
            report.SinkCalls.Add(new SinkCall(where, o.Sink, offset, o.Names, o.Pick, o.Owner));
        return grew;
    }

    /// <summary>The abstract value a call returns.</summary>
    private static V Result(MethodBase def, MethodBase called, V[] argv, bool hasThis,
        List<SessionSafetyAnalyzer.Instr> ins, int i, Context ctx, Func<string, int, int, int> id,
        Func<int, int, int> pickAt)
    {
        bool names = ctx.Source != null && def.Module == ctx.Source.Module && def.MetadataToken == ctx.Source.MetadataToken;
        var owner = called.DeclaringType;
        var receiver = argv.Length > 0 ? argv[0] : default;

        // A record list, straight from a connection manager.
        if ((called.Name == nameof(IServerConnectionManager.GetEnabledConnections)
             || called.Name == nameof(IServerConnectionManager.GetConnections))
            && called.GetParameters().Length == 0 && IsManager(owner))
            return new V(names, id("rec", ins[i].Offset, 0), 0, 0);

        // Picks: the default record, the first of a record list, or a record list's indexer. Each pick
        // site answers through pickAt, which gives phase 2 the identity phase 1 converged on.
        int offset = ins[i].Offset;

        // Shape 4: an OWNER LOOKUP, a record taken by a server-name predicate. Matched on the declared
        // types (a ServerConnection collection), not on the abstract record-list fact, so the identity is
        // stable from the first visit and needs no second phase.
        if (IsOwnerLookup(called, argv, hasThis))
            return new V(names, 0, 0, 0, Owner: id("owner", offset, 0));
        if (called.Name == nameof(IServerConnectionManager.GetDefaultConnection)
            && called.GetParameters().Length == 0 && IsManager(owner))
            return new V(names, 0, pickAt(offset, id("default", 0, 0)), 0);
        if (owner == typeof(Enumerable) && (called.Name == nameof(Enumerable.First) || called.Name == nameof(Enumerable.FirstOrDefault))
            && called.GetParameters().Length == 1)
        {
            int pick = receiver.Records == 0 ? 0
                     : receiver.Records == Conflict ? Conflict : id("pick", receiver.Records, 0);
            pick = pickAt(offset, pick);
            if (pick != 0) return new V(names, 0, pick, 0);
        }
        if (hasThis && called.Name == "get_Item" && argv.Length == 2 && receiver.ListOf == 0)
        {
            int k = ConstantIndex(ins, i);
            int pick = receiver.Records == 0 ? 0
                     : receiver.Records == Conflict ? Conflict
                     : k >= 0 ? id("pick", receiver.Records, k) : id("site", offset, 0);
            pick = pickAt(offset, pick);
            if (pick != 0) return new V(names, 0, pick, 0);
        }

        // A pick's own server list, and element reads that stay inside it. (Shape 4: an owner's list too.)
        if (ctx.ServerList != null && def.Module == ctx.ServerList.Module && def.MetadataToken == ctx.ServerList.MetadataToken)
            return new V(names, 0, 0, receiver.Pick > 0 ? receiver.Pick : 0, OwnerList: receiver.Owner);

        // Shape 4: positional elements of an owner's list, and calls that keep the list a list.
        if (receiver.OwnerList != 0)
        {
            int np = called.GetParameters().Length;
            if (owner == typeof(Enumerable) && PositionalLinq.Contains(called.Name)
                && (np == 1 || (np == 2 && called.Name.StartsWith("ElementAt", StringComparison.Ordinal))))
                return new V(names, 0, 0, 0, Positional: receiver.OwnerList);
            if (hasThis && called.Name == "get_Item" && argv.Length == 2 && ConstantIndex(ins, i) >= 0)
                return new V(names, 0, 0, 0, Positional: receiver.OwnerList);
            if (owner == typeof(Enumerable) && ListKeepingLinq.Contains(called.Name))
                return new V(names, 0, 0, 0, OwnerList: receiver.OwnerList);
        }
        if (receiver.ListOf > 0)
        {
            if (owner == typeof(Enumerable) && ElementPreservingLinq.Contains(called.Name))
                return new V(names, 0, 0, receiver.ListOf);
            if (hasThis && ElementPreservingMember.Contains(called.Name)
                && owner?.Namespace is "System.Collections.Generic" or "System.Collections")
                return new V(names, 0, 0, receiver.ListOf);
        }

        return new V(names, 0, 0, 0);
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

    private static (Module, int)? FieldId(Module mod, int token, MethodBase ctx)
    {
        try
        {
            Type[]? ta = null, ma = null;
            try { if (ctx.DeclaringType?.IsGenericType == true) ta = ctx.DeclaringType.GetGenericArguments(); } catch { }
            try { if (ctx.IsGenericMethodDefinition) ma = ctx.GetGenericArguments(); } catch { }
            var f = mod.ResolveField(token, ta, ma);
            return f == null ? null : (f.Module, f.MetadataToken);
        }
        catch { return null; }
    }

    // Stack arithmetic from OpCode.StackBehaviour*, as SessionSafetyAnalyzer does; call-shaped opcodes
    // (Varpop/Varpush) are handled above where the callee is resolved.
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

    private static Type Root(Type t)
    {
        var cur = t;
        while (cur.DeclaringType != null) cur = cur.DeclaringType;
        return cur;
    }

    // The authored method name behind an async state machine or a lambda, so a finding names a method a
    // developer can search for. Same rule as SessionSafetyAnalyzer.OriginName.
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
