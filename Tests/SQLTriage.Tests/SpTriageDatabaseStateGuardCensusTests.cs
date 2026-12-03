/* In the name of God, the Merciful, the Compassionate */

#nullable enable

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using FluentAssertions;
using Microsoft.SqlServer.TransactSql.ScriptDom;
using Xunit;

namespace SQLTriage.Tests
{
    /// <summary>
    /// Invariant 3 (lane sp-triage-offline-database-aborts-run, 2026-10-20): NO DATABASE STATE MAKES sp_triage ABORT.
    /// Every statement in scripts/SQLDBA.ORG.sp_triage.sql that OPENS a database other than the current one takes its
    /// databases from ONE guard, declared next to #sp_triage_skipped: <c>#sp_triage_readable_db</c> (online, MULTI_USER,
    /// HAS_DBACCESS, not an AG secondary that refuses connections) and <c>#sp_triage_readable_plan</c> (captured plan
    /// handles whose plan dbid is in that list). These rows enumerate the database-opening statements FROM THE PARSE
    /// (ScriptDom, generation rule 2b) and go red when one does not use the guard or is not inside a TRY.
    /// <para>What the walk sees (STRUCTURE): plan/sql-handle TVFs (dm_exec_query_plan, dm_exec_sql_text,
    /// dm_exec_text_query_plan); database-id functions (OBJECT_NAME / OBJECT_SCHEMA_NAME / OBJECT_DEFINITION with a
    /// database argument, FILEPROPERTY, dm_os_volume_stats, dm_db_* and dm_io_virtual_file_stats with a non-NULL database
    /// argument); static three-part names; HAS_DBACCESS; and, for dynamic SQL, the VARIABLE that is concatenated in as a
    /// database name (after a literal ending <c>USE </c> or <c>DBCC x (N'</c>, or before a literal starting <c>.</c>),
    /// traced to the lists it is read from and from those to the guard.</para>
    /// <para>What it CANNOT see: the text inside a dynamic string is not parsed. A database-opening call written wholly
    /// inside a literal (for example <c>sys.dm_db_index_physical_stats(DB_ID(), ...)</c> after a <c>USE</c>) is covered only
    /// because the <c>USE</c> variable is traced. A list filled by INSERT ... EXEC of a dynamic string is accepted when the
    /// literals that build that string mention the guard: that one check reads CHARACTERS and is a TRIPWIRE, not the
    /// guarantee. Static three-part names to master, msdb and tempdb are allowed (a system database in a non-online state
    /// is out of this lane's scope). Statements LEGAL by measurement (they read rows or cache attributes and do not open
    /// the database): sys.databases and sys.master_files rows, dm_exec_plan_attributes, dm_io_virtual_file_stats(NULL,
    /// NULL), DATABASEPROPERTYEX, DB_NAME, DB_ID.</para>
    /// </summary>
    public class SpTriageDatabaseStateGuardCensusTests
    {
        internal const string DbGuard = "#sp_triage_readable_db";
        internal const string PlanGuard = "#sp_triage_readable_plan";

        internal static readonly Regex HandleTvf = new(@"^(dm_exec_query_plan|dm_exec_sql_text|dm_exec_text_query_plan)$", RegexOptions.IgnoreCase);
        internal static readonly Regex DbIdTvf = new(@"^(dm_os_volume_stats|dm_db_\w+|dm_io_virtual_file_stats)$", RegexOptions.IgnoreCase);
        internal static readonly Regex DbArgFunction = new(@"^(OBJECT_NAME|OBJECT_SCHEMA_NAME|OBJECT_DEFINITION)$", RegexOptions.IgnoreCase);
        internal static readonly Regex FileFunction = new(@"^(FILEPROPERTY|FILEPROPERTYEX)$", RegexOptions.IgnoreCase);
        internal static readonly Regex UseOrDbccBefore = new(@"(\bUSE\s*\[?|\bDBCC\s+\w+\s*\(\s*N?'*)$", RegexOptions.IgnoreCase);
        internal static readonly Regex ThreePartAfter = new(@"^\]?\.", RegexOptions.None);
        internal static readonly HashSet<string> SystemDatabases = new(StringComparer.OrdinalIgnoreCase) { "master", "msdb", "tempdb" };

        private static string Script() =>
            File.ReadAllText(Path.Combine(RawPassedScan.RepoRoot().FullName, "scripts", "SQLDBA.ORG.sp_triage.sql"));

        internal sealed record Site(string Kind, string Name, int Line, string Guard, bool InTry, bool Filtered = true);

        internal sealed class Model
        {
            public readonly List<Site> Sites = new();
            public readonly List<string> ThreePart = new();
            public readonly List<(int Line, bool InGuardFill)> HasDbAccess = new();
            public readonly List<(string Var, int Line)> DynamicDbVars = new();
            public readonly List<string> DynamicFindings = new();
            public readonly List<(int Line, string Verdict, bool InTry)> ObjectIds = new();
            public int GuardCreatesDb, GuardCreatesPlan;
        }

        internal static Model Take(string text)
        {
            var trees = SpTriageHostCommandCensusTests.ParseBatches(text, out var parseErrors);
            parseErrors.Should().Be(0, "a census over a tree with parse errors can miss a site");
            var m = new Model();
            foreach (var t in trees) Analyse(t, m);
            return m;
        }

        private static void Analyse(TSqlFragment tree, Model m)
        {
            var all = new All();
            tree.Accept(all);
            var tries = all.Of<TryCatchStatement>().Select(x => (TSqlFragment)x.TryStatements).ToList();
            var specs = all.Of<QuerySpecification>().ToList();
            var named = all.Of<NamedTableReference>().ToList();
            bool InTry(TSqlFragment f) => tries.Any(t => Contains(t, f));
            string GuardOf(TSqlFragment f)
            {
                var q = specs.Where(s => Contains(s, f)).OrderBy(s => s.FragmentLength).FirstOrDefault();
                if (q is null) return "NO-QUERY";
                var g = named.Where(n => Contains(q, n)).Select(n => n.SchemaObject.BaseIdentifier.Value)
                    .Where(v => v.Equals(DbGuard, StringComparison.OrdinalIgnoreCase) || v.Equals(PlanGuard, StringComparison.OrdinalIgnoreCase))
                    .Distinct(StringComparer.OrdinalIgnoreCase).OrderBy(v => v).ToList();
                return g.Count == 0 ? "NONE" : string.Join("+", g);
            }

            foreach (var c in all.Of<CreateTableStatement>())
            {
                var n = c.SchemaObjectName.BaseIdentifier.Value;
                if (n.Equals(DbGuard, StringComparison.OrdinalIgnoreCase)) m.GuardCreatesDb++;
                if (n.Equals(PlanGuard, StringComparison.OrdinalIgnoreCase)) m.GuardCreatesPlan++;
            }
            foreach (var f in all.Of<SchemaObjectFunctionTableReference>())
            {
                var n = f.SchemaObject.BaseIdentifier.Value;
                if (HandleTvf.IsMatch(n))
                {
                    var viaVar = f.Parameters.Count > 0 && f.Parameters[0] is VariableReference;
                    var filtered = HandleFiltered(f, all, specs);
                    m.Sites.Add(new Site("handle", n, f.StartLine, viaVar && filtered ? PlanGuard + "(variable)" : GuardOf(f), InTry(f), filtered));
                }
                else if (DbIdTvf.IsMatch(n) && f.Parameters.Count > 0 && f.Parameters[0] is not NullLiteral)
                    m.Sites.Add(new Site("dbid", n, f.StartLine, GuardOf(f), InTry(f)));
            }
            var guardFills = all.Of<InsertStatement>().Where(i => TargetName(i) is string t && t.Equals(DbGuard, StringComparison.OrdinalIgnoreCase)).ToList();
            foreach (var f in all.Of<FunctionCall>())
            {
                var n = f.FunctionName.Value;
                if ((DbArgFunction.IsMatch(n) && f.Parameters.Count >= 2) || FileFunction.IsMatch(n))
                    m.Sites.Add(new Site("dbid", n, f.StartLine, GuardOf(f), InTry(f)));
                if (n.Equals("HAS_DBACCESS", StringComparison.OrdinalIgnoreCase))
                    m.HasDbAccess.Add((f.StartLine, guardFills.Any(g => Contains(g, f))));
                if (n.Equals("OBJECT_ID", StringComparison.OrdinalIgnoreCase) && f.Parameters.Count > 0 && f.Parameters[0] is not StringLiteral)
                    m.ObjectIds.Add((f.StartLine, ObjectIdVerdict(f, all), InTry(f)));
            }
            foreach (var n in named.Where(x => x.SchemaObject.DatabaseIdentifier is not null))
                if (!SystemDatabases.Contains(n.SchemaObject.DatabaseIdentifier.Value))
                    m.ThreePart.Add($"{n.SchemaObject.DatabaseIdentifier.Value}.{n.SchemaObject.BaseIdentifier.Value}@{n.StartLine}");
            foreach (var u in all.Of<UseStatement>())
                if (!SystemDatabases.Contains(u.DatabaseName.Value)) m.ThreePart.Add($"USE {u.DatabaseName.Value}@{u.StartLine}");

            DynamicNames(all, m);
        }

        // ------------------------------------------------------------------ dynamic SQL: database-name variables
        private static void DynamicNames(All all, Model m)
        {
            var vars = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            // The operand lists: every + chain, and every EXEC (...) string list, whose parts ScriptDom keeps as a list and not
            // as a + chain (gate g4 of lane sp-triage-offline-database-aborts-run: EXEC (N'USE ' + @v + N'; ...') was unseen).
            var chains = all.Of<BinaryExpression>().Where(b => b.BinaryExpressionType == BinaryExpressionType.Add)
                .Select(b => { var l = new List<ScalarExpression>(); Flatten(b, l); return l; })
                .Concat(all.Of<ExecutableStringList>().Select(s => s.Strings.Cast<ScalarExpression>().ToList()));
            foreach (var ops in chains)
            {
                for (var i = 0; i < ops.Count; i++)
                {
                    var v = NamedVariable(ops[i]);
                    if (v is null) continue;
                    // The export target (@ExportDBName/@ExportSchema/@ExportTableName) is the caller's chosen output database,
                    // written to, never read per database: its quoting is guarded by SpTriageDbNameQuotingCensusTests.
                    if (SpTriageDbNameQuotingCensusTests.ExportNameVariables.Contains(v.Name, StringComparer.OrdinalIgnoreCase)) continue;
                    var before = i > 0 && ops[i - 1] is StringLiteral sb && UseOrDbccBefore.IsMatch(sb.Value);
                    var after = i + 1 < ops.Count && ops[i + 1] is StringLiteral sa && ThreePartAfter.IsMatch(sa.Value);
                    if (before || after) { if (!vars.ContainsKey(v.Name)) vars[v.Name] = ops[i].StartLine; }
                }
            }
            foreach (var kv in vars) m.DynamicDbVars.Add((kv.Key, kv.Value));

            var lists = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);
            foreach (var kv in vars)
            {
                var sources = new List<(string Table, int Line)>();
                var assignments = 0;
                foreach (var q in all.Of<QuerySpecification>())
                    foreach (var sv in q.SelectElements.OfType<SelectSetVariable>().Where(s => Same(s.Variable, kv.Key)))
                    {
                        assignments++;
                        if (sv.Expression is NullLiteral) continue;
                        var tabs = Tables(q.FromClause);
                        if (tabs.Count == 0) m.DynamicFindings.Add($"{kv.Key} assigned at line {sv.StartLine} from no table");
                        sources.AddRange(tabs.Select(t => (t, sv.StartLine)));
                    }
                foreach (var st in all.Of<SetVariableStatement>().Where(s => Same(s.Variable, kv.Key)))
                {
                    assignments++;
                    if (st.Expression is NullLiteral) continue;
                    var tabs = Tables(st.Expression);
                    if (tabs.Count == 0) m.DynamicFindings.Add($"{kv.Key} set at line {st.StartLine} from no table");
                    sources.AddRange(tabs.Select(t => (t, st.StartLine)));
                }
                foreach (var fe in all.Of<FetchCursorStatement>().Where(f => f.IntoVariables.Any(v => Same(v, kv.Key))))
                {
                    assignments++;
                    var cname = fe.Cursor?.Name?.Identifier?.Value;
                    var decl = all.Of<DeclareCursorStatement>().FirstOrDefault(d => d.Name.Value.Equals(cname, StringComparison.OrdinalIgnoreCase));
                    var tabs = decl is null ? new List<string>() : Tables(decl.CursorDefinition.Select);
                    if (tabs.Count == 0) m.DynamicFindings.Add($"{kv.Key} fetched at line {fe.StartLine} from cursor {cname} with no table");
                    sources.AddRange(tabs.Select(t => (t, fe.StartLine)));
                }
                if (assignments == 0) m.DynamicFindings.Add($"{kv.Key} is never assigned (a parameter?)");
                foreach (var (table, line) in sources)
                    if (!Guarded(table, all, lists, new HashSet<string>(StringComparer.OrdinalIgnoreCase), m))
                        m.DynamicFindings.Add($"{kv.Key} read at line {line} from {table}, which is not filled from {DbGuard}");
            }
        }

        /// <summary>A list is guarded when it is the guard, or EVERY insert into it reads the guard or another guarded
        /// list, or inserts only the literal 'tempdb', or (TRIPWIRE, characters) is INSERT ... EXEC of a variable whose
        /// building literals, since its last fresh assignment before that insert, mention the guard.</summary>
        private static bool Guarded(string table, All all, Dictionary<string, bool> memo, HashSet<string> seen, Model m)
        {
            if (table.Equals(DbGuard, StringComparison.OrdinalIgnoreCase)) return true;
            if (memo.TryGetValue(table, out var known)) return known;
            if (!seen.Add(table)) return false;
            var inserts = all.Of<InsertStatement>().Where(i => TargetName(i) is string t && t.Equals(table, StringComparison.OrdinalIgnoreCase)).ToList();
            var ok = inserts.Count > 0;
            foreach (var ins in inserts)
            {
                switch (ins.InsertSpecification.InsertSource)
                {
                    case SelectInsertSource sel:
                        var tabs = Tables(sel.Select);
                        if (tabs.Count == 0)
                        {
                            var lits = new List<string>();
                            var allLiteral = sel.Select is QuerySpecification qs && qs.SelectElements.All(e => e is SelectScalarExpression sse && sse.Expression is StringLiteral sl && Add(lits, sl.Value));
                            if (!(allLiteral && lits.All(l => l.Equals("tempdb", StringComparison.OrdinalIgnoreCase))))
                            { ok = false; m.DynamicFindings.Add($"insert into {table} at line {ins.StartLine} reads no table and is not the literal 'tempdb'"); }
                        }
                        else if (!tabs.Any(t => t.Equals(DbGuard, StringComparison.OrdinalIgnoreCase)) && !tabs.All(t => Guarded(t, all, memo, seen, m)))
                        { ok = false; m.DynamicFindings.Add($"insert into {table} at line {ins.StartLine} reads {string.Join(",", tabs)} and not {DbGuard}"); }
                        break;
                    case ExecuteInsertSource ex:
                        var v = ExecutedVariable(ex.Execute);
                        var built = v is null ? "" : BuildingLiterals(v, ins.StartOffset, all);
                        if (built.IndexOf(DbGuard, StringComparison.OrdinalIgnoreCase) < 0)
                        { ok = false; m.DynamicFindings.Add($"insert into {table} at line {ins.StartLine} executes {v ?? "<not a variable>"}, whose building literals never mention {DbGuard} (tripwire)"); }
                        break;
                    default:
                        ok = false; m.DynamicFindings.Add($"insert into {table} at line {ins.StartLine} has a source this census does not read");
                        break;
                }
            }
            memo[table] = ok;
            return ok;
        }

        private static bool Add(List<string> l, string s) { l.Add(s); return true; }

        private static string? ExecutedVariable(ExecuteSpecification e) => e.ExecutableEntity switch
        {
            ExecutableProcedureReference p when p.ProcedureReference?.ProcedureReference?.Name?.BaseIdentifier?.Value is string n
                && n.Equals("sp_executesql", StringComparison.OrdinalIgnoreCase) && p.Parameters.Count > 0
                && p.Parameters[0].ParameterValue is VariableReference vr => vr.Name,
            ExecutableStringList s when s.Strings.Count == 1 && s.Strings[0] is VariableReference vr2 => vr2.Name,
            _ => null,
        };

        /// <summary>CHARACTERS (tripwire): the string literals of every assignment to <paramref name="v"/> from its last
        /// fresh assignment (one whose right side does not read the variable itself) before <paramref name="before"/>.</summary>
        private static string BuildingLiterals(string v, int before, All all)
        {
            var asg = new List<(int Off, ScalarExpression Expr)>();
            foreach (var s in all.Of<SetVariableStatement>().Where(s => Same(s.Variable, v) && s.StartOffset < before)) asg.Add((s.StartOffset, s.Expression));
            foreach (var s in all.Of<SelectSetVariable>().Where(s => Same(s.Variable, v) && s.StartOffset < before)) asg.Add((s.StartOffset, s.Expression));
            asg.Sort((a, b) => a.Off.CompareTo(b.Off));
            var start = asg.FindLastIndex(a => !ReadsVar(a.Expr, v));
            if (start < 0) return "";
            var lits = new LiteralCollector();
            foreach (var a in asg.Skip(start)) a.Expr.Accept(lits);
            return string.Join("\n", lits.Values);
        }

        private static bool ReadsVar(TSqlFragment f, string v) { var c = new VarCollector(); f.Accept(c); return c.Names.Contains(v); }

        private static VariableReference? NamedVariable(ScalarExpression e) => e switch
        {
            VariableReference v => v,
            ParenthesisExpression p => NamedVariable(p.Expression),
            FunctionCall f when (f.FunctionName.Value.Equals("QUOTENAME", StringComparison.OrdinalIgnoreCase)
                || f.FunctionName.Value.Equals("REPLACE", StringComparison.OrdinalIgnoreCase)) && f.Parameters.Count > 0 => NamedVariable(f.Parameters[0]),
            _ => null,
        };

        private static void Flatten(ScalarExpression e, List<ScalarExpression> acc)
        {
            if (e is BinaryExpression b && b.BinaryExpressionType == BinaryExpressionType.Add) { Flatten(b.FirstExpression, acc); Flatten(b.SecondExpression, acc); }
            else if (e is ParenthesisExpression p && p.Expression is BinaryExpression) Flatten(p.Expression, acc);
            else acc.Add(e);
        }

        private static bool Same(VariableReference? v, string name) => v is not null && v.Name.Equals(name, StringComparison.OrdinalIgnoreCase);

        /// <summary>
        /// The guard FILTERS a handle TVF (lane bundle-sp-triage-fixes-b; gate g5 survived a mere mention): either its handle is
        /// a variable whose every non-NULL assignment is a SELECT @v = ... whose FROM reads the plan guard (and no SET assigns
        /// it), or the innermost query specification holding the APPLY contains <c>column IN (SELECT ... FROM
        /// #sp_triage_readable_plan ...)</c>. EXISTS, a JOIN that keeps rows (LEFT) or a NOT IN does not count.
        /// </summary>
        private static bool HandleFiltered(SchemaObjectFunctionTableReference f, All all, List<QuerySpecification> specs)
        {
            if (f.Parameters.Count == 0) return false;
            if (f.Parameters[0] is VariableReference v)
            {
                if (all.Of<SetVariableStatement>().Any(s => Same(s.Variable, v.Name) && s.Expression is not NullLiteral)) return false;
                var asg = all.Of<QuerySpecification>()
                    .SelectMany(q => q.SelectElements.OfType<SelectSetVariable>().Where(s => Same(s.Variable, v.Name) && s.Expression is not NullLiteral).Select(s => q))
                    .ToList();
                return asg.Count > 0 && asg.All(q => Tables(q.FromClause).Any(n => n.Equals(PlanGuard, StringComparison.OrdinalIgnoreCase)));
            }
            var spec = specs.Where(s => Contains(s, f)).OrderBy(s => s.FragmentLength).FirstOrDefault();
            if (spec is null) return false;
            return all.Of<InPredicate>().Any(p => Contains(spec, p) && !p.NotDefined && p.Expression is ColumnReferenceExpression
                && p.Subquery is not null && Tables(p.Subquery).Any(n => n.Equals(PlanGuard, StringComparison.OrdinalIgnoreCase)));
        }

        /// <summary>
        /// OBJECT_ID over a computed name opens the database the name points at (942 PROVED on OLD2017, gate live-g3).
        /// "guarded": inside the THEN of a searched CASE whose WHEN reads the database guard. "export": the argument is built
        /// only from the caller's export target (@ExportDBName/@ExportSchema/@ExportTableName, or @pcs_HistTable when its every
        /// SET reads only those), the caller's own output database, never read per database. Anything else is an OFFENDER.
        /// </summary>
        private static string ObjectIdVerdict(FunctionCall f, All all)
        {
            var arg = f.Parameters[0];
            var vars = new VarCollector();
            arg.Accept(vars);
            var cols = all.Of<ColumnReferenceExpression>().Any(c => Contains(arg, c));
            bool OnlyExport(TSqlFragment e)
            {
                var c = new VarCollector();
                e.Accept(c);
                return c.Names.Count > 0 && c.Names.All(x => SpTriageDbNameQuotingCensusTests.ExportNameVariables.Contains(x, StringComparer.OrdinalIgnoreCase));
            }
            bool ExportVar(string name)
            {
                if (SpTriageDbNameQuotingCensusTests.ExportNameVariables.Contains(name, StringComparer.OrdinalIgnoreCase)) return true;
                if (!name.Equals("@pcs_HistTable", StringComparison.OrdinalIgnoreCase)) return false;
                var sets = all.Of<SetVariableStatement>().Where(s => Same(s.Variable, name)).ToList();
                return sets.Count > 0 && sets.All(s => OnlyExport(s.Expression));
            }
            if (!cols && vars.Names.Count > 0 && vars.Names.All(ExportVar)) return "export";
            var guarded = all.Of<SearchedCaseExpression>().Any(c => c.WhenClauses.Any(w => Contains(w.ThenExpression, f)
                && Tables(w.WhenExpression).Any(n => n.Equals(DbGuard, StringComparison.OrdinalIgnoreCase))));
            return guarded ? "guarded" : "OFFENDER";
        }

        private static string? TargetName(InsertStatement i) => i.InsertSpecification.Target switch
        {
            NamedTableReference n => n.SchemaObject.BaseIdentifier.Value,
            VariableTableReference v => v.Variable.Name,
            _ => null,
        };

        private static List<string> Tables(TSqlFragment? f)
        {
            var c = new TableCollector();
            f?.Accept(c);
            return c.Names.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        }

        private static bool Contains(TSqlFragment outer, TSqlFragment inner) =>
            outer.StartOffset <= inner.StartOffset && inner.StartOffset < outer.StartOffset + outer.FragmentLength;

        private sealed class All : TSqlFragmentVisitor
        {
            private readonly List<TSqlFragment> _n = new();
            public override void Visit(TSqlFragment node) { _n.Add(node); base.Visit(node); }
            public IEnumerable<T> Of<T>() where T : TSqlFragment => _n.OfType<T>();
        }
        private sealed class TableCollector : TSqlFragmentVisitor
        {
            public readonly List<string> Names = new();
            public override void Visit(NamedTableReference node) { Names.Add(node.SchemaObject.BaseIdentifier.Value); base.Visit(node); }
            public override void Visit(VariableTableReference node) { Names.Add(node.Variable.Name); base.Visit(node); }
        }
        private sealed class LiteralCollector : TSqlFragmentVisitor
        {
            public readonly List<string> Values = new();
            public override void Visit(StringLiteral node) { Values.Add(node.Value); base.Visit(node); }
        }
        private sealed class VarCollector : TSqlFragmentVisitor
        {
            public readonly HashSet<string> Names = new(StringComparer.OrdinalIgnoreCase);
            public override void Visit(VariableReference node) { Names.Add(node.Name); base.Visit(node); }
        }

        private static string List(IEnumerable<Site> s) => string.Join("; ", s.Select(x => $"{x.Name}@{x.Line} guard={x.Guard} try={x.InTry}"));

        // ------------------------------------------------------------------ the rows

        /// <summary>STRUCTURE: the guard tables are each created once.</summary>
        [Fact]
        public void The_guard_tables_are_created_once()
        {
            var m = Take(Script());
            m.GuardCreatesDb.Should().Be(1, $"{DbGuard} is the ONE readable-database list");
            m.GuardCreatesPlan.Should().Be(1, $"{PlanGuard} is the ONE readable-plan list");
        }

        /// <summary>STRUCTURE: every plan/sql-handle TVF reads its handles from <c>#sp_triage_readable_plan</c>, which FILTERS
        /// them (see <c>HandleFiltered</c>: an IN on a handle column inside the innermost query specification that holds the
        /// APPLY, or a handle variable assigned only from the guard), and sits inside a TRY. Count measured from the tree
        /// 2026-10-26 (lane bundle-sp-triage-fixes-b): 10 (operator-cost calibration 1, missing-index plans 4, stored-proc
        /// workload 1, Top queries 1 and Daily workload 1 (text by SQL handle; the plan is no longer opened for its dbid), the
        /// plan probe 2). A new site must be looked at, not absorbed.</summary>
        [Fact]
        public void Every_plan_handle_read_takes_its_handles_from_the_plan_guard_inside_a_try()
        {
            var m = Take(Script());
            var h = m.Sites.Where(s => s.Kind == "handle").ToList();
            h.Should().HaveCount(10, "a census that finds no site is green on nothing, and a new site must be looked at. Sites: " + List(h));
            h.Where(s => !s.Guard.Contains(PlanGuard)).Should().BeEmpty($"every plan-handle APPLY must read only handles in {PlanGuard}");
            h.Where(s => !s.Filtered).Should().BeEmpty($"{PlanGuard} must FILTER the handles (column IN (SELECT ... FROM {PlanGuard})), not merely be mentioned. Sites: " + List(h.Where(s => !s.Filtered)));
            h.Where(s => !s.InTry).Should().BeEmpty("a plan from an unreadable database opened from another one must fail only its own step");
        }

        /// <summary>STRUCTURE: every function that takes a database id or name and opens that database reads it from the
        /// guard (either table) and sits inside a TRY. Count measured 2026-10-26 (lane bundle-sp-triage-fixes-b): 5
        /// (OBJECT_NAME(id, dbid) in the stored-proc workload and in Top procs, OBJECT_NAME and OBJECT_SCHEMA_NAME(id, dbid) in
        /// the Daily workload, dm_os_volume_stats over sys.master_files). 8 from 2026-11-14 (lane
        /// sp-triage-section-18-index-suggestions): section 18 reads OBJECT_SCHEMA_NAME and OBJECT_NAME(object_id, database_id)
        /// under a CASE on its LEFT JOIN to the guard, and dm_db_missing_index_columns(index_handle) in a query that LEFT JOINs
        /// the guard (unreadable rows keep their columns for the note), all inside its TRY.</summary>
        [Fact]
        public void Every_database_id_function_takes_its_database_from_the_guard_inside_a_try()
        {
            var m = Take(Script());
            var d = m.Sites.Where(s => s.Kind == "dbid").ToList();
            d.Should().HaveCount(8, "a new database-opening function must be looked at. Sites: " + List(d));
            d.Where(s => s.Guard == "NONE" || s.Guard == "NO-QUERY").Should().BeEmpty($"each must read its database from {DbGuard} or {PlanGuard}");
            d.Where(s => !s.InTry).Should().BeEmpty("each must sit inside a TRY whose CATCH records the skip");
        }

        /// <summary>STRUCTURE: every OBJECT_ID whose argument is not a string literal is either guarded (inside the THEN of a
        /// CASE whose WHEN reads the database guard) or names the caller's own export target (see <c>ObjectIdVerdict</c>), and a
        /// guarded one sits inside a TRY. Measured 2026-10-26: 4 static sites (plan insight missing index guarded; the
        /// perf-counter history table and the export table twice: export). Dynamic SQL text is not seen.</summary>
        [Fact]
        public void Every_object_id_over_a_computed_name_takes_its_database_from_the_guard()
        {
            var m = Take(Script());
            var sites = string.Join("; ", m.ObjectIds.Select(o => $"{o.Verdict}@{o.Line} try={o.InTry}"));
            m.ObjectIds.Should().HaveCount(4, "a new OBJECT_ID over a computed name must be looked at. Sites: " + sites);
            m.ObjectIds.Where(o => o.Verdict == "OFFENDER").Should().BeEmpty($"OBJECT_ID over a name in another database opens it; test the database against {DbGuard} in a CASE first. Sites: " + sites);
            m.ObjectIds.Where(o => o.Verdict == "guarded" && !o.InTry).Should().BeEmpty("a guarded OBJECT_ID still sits inside a TRY");
            m.ObjectIds.Count(o => o.Verdict == "guarded").Should().BeGreaterThan(0, "the plan insight section's OBJECT_ID is guarded; finding none means the walk is blind");
        }

        /// <summary>STRUCTURE: HAS_DBACCESS is called only by the guard's own fill; the per-database gates that called it
        /// (VLF counts twice, the per-database loop) now ask the guard.</summary>
        [Fact]
        public void Has_dbaccess_is_called_only_by_the_guard_fill()
        {
            var m = Take(Script());
            m.HasDbAccess.Should().NotBeEmpty("the guard must test database access");
            m.HasDbAccess.Where(x => !x.InGuardFill).Select(x => x.Line).Should().BeEmpty($"a second access test is a second guard; use {DbGuard}");
        }

        /// <summary>STRUCTURE: static three-part names and USE reach only master, msdb and tempdb.</summary>
        [Fact]
        public void Static_cross_database_names_reach_only_system_databases()
        {
            var m = Take(Script());
            m.ThreePart.Should().BeEmpty("a static name of a user database opens it whatever its state");
        }

        /// <summary>STRUCTURE + one TRIPWIRE: every variable concatenated into dynamic SQL as a database name is read only
        /// from lists filled from the guard. The variables are found from the tree, from + chains AND from EXEC (...) string
        /// lists (measured 2026-10-20, re-measured 2026-10-26: @DatabaseName and @dbname); a new one must be looked at. The INSERT ... EXEC list fills are checked by their building literals
        /// (characters: a tripwire, see the class comment).</summary>
        [Fact]
        public void Dynamic_sql_database_names_come_only_from_guarded_lists()
        {
            var m = Take(Script());
            m.DynamicDbVars.Select(v => v.Var).Should().BeEquivalentTo(new[] { "@DatabaseName", "@dbname" },
                "the database-name variables of the dynamic SQL, found from the tree: " + string.Join(", ", m.DynamicDbVars.Select(v => $"{v.Var}@{v.Line}")));
            m.DynamicFindings.Should().BeEmpty();
        }
    }
}
