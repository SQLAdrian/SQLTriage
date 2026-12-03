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
    /// Invariant (lane bundle-client-run-scripts-and-client-asks, member sp-triage-debug-anonymise-parameter, 2026-11-28): when
    /// <c>@Anonymise = 1</c> no result set sp_triage sends holds a name its map seeds, an anonymised run writes NOTHING to the
    /// export table, and with the default 0 the run is unchanged. STRUCTURE (ScriptDom: the GO batches of
    /// scripts/SQLDBA.ORG.sp_triage.sql parsed by <see cref="SpTriageHostCommandCensusTests.ParseBatches"/>, TSql160Parser):
    /// <para>C1: <c>@Anonymise</c> is the LAST parameter of the procedure, BIT, default the literal 0, not OUTPUT, declared once,
    /// so positional callers do not shift and the default path is readable without running it.</para>
    /// <para>C3: the NULL fold <c>SET @Anonymise = ISNULL(@Anonymise, 0)</c> is the first statement that reads
    /// <c>@Anonymise</c>; <c>IF @Anonymise = 1 SET @Export = N'SCREEN'</c> follows it and comes before the first read of
    /// <c>@Export</c>; and the ONE tokenising TRY (<c>IF @Anonymise = 1</c> whose THEN is a TRY that UPDATEs
    /// #output_sqldba_org_sp_triage, whose CATCH starts with a DELETE of that table) sits after the output sanitise EXEC and
    /// before the first <c>@Export</c> branch. It ends with <c>SET @AnonDone = 1</c>, and every screen SELECT of the output table
    /// reads <c>@AnonDone</c> in its WHERE (v4 F1: a caller's doomed transaction defeats the CATCH's DELETE).</para>
    /// <para>C2 (messages): from every RAISERROR substitution argument and PRINT operand (not those under
    /// <c>IF @Anonymise = 0</c>), the walk follows each variable's assignments TRANSITIVELY; it stops at
    /// <c>@DatabaseNameShown</c> and inside the two canonical CASEs (hidden error text, shown database name). Red when a reached
    /// assignment holds ERROR_MESSAGE() outside the hidden-error CASE, reads @DatabaseName or @dbname directly, or takes its
    /// value from a table and is not in <see cref="FromClauseHand"/> (a hand table, so that half is a TRIPWIRE).</para>
    /// <para>C2b: every assignment of <c>@DatabaseNameShown</c> is the shown-name CASE, and every assignment of @DatabaseName or
    /// @dbname (FETCH INTO included) is followed, as the next statement, by that CASE over the same variable.</para>
    /// Each fact has a mutant row (the real script with ONE edit) that must go red, so no row is green on nothing.
    /// What this class CANNOT see: whether the tokenising works on a server. That is the lane's live proof (proofA.ps1 rows
    /// R1-R4 and R7, meta evidence/bundle-client-run-scripts-and-client-asks-2026-11-28/).
    /// </summary>
    public class SpTriageAnonymiseCensusTests
    {
        private const string OutputTable = "#output_sqldba_org_sp_triage";
        private const string ProcName = "sp_triage®";

        private static string Script() =>
            File.ReadAllText(Path.Combine(RawPassedScan.RepoRoot().FullName, "scripts", "SQLDBA.ORG.sp_triage.sql"));

        private sealed class AllNodes : TSqlFragmentVisitor
        {
            public readonly List<TSqlFragment> Nodes = new();
            public override void Visit(TSqlFragment node) { Nodes.Add(node); base.Visit(node); }
        }

        private static bool Is(string? a, string b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);

        private static bool Within(TSqlFragment outer, TSqlFragment inner) =>
            inner.StartOffset >= outer.StartOffset && inner.StartOffset + inner.FragmentLength <= outer.StartOffset + outer.FragmentLength;

        /// <summary>The ONE sp_triage® procedure statement and every node under it.</summary>
        private static (ProcedureStatementBody Proc, List<TSqlFragment> Nodes) Procedure(string text)
        {
            var trees = SpTriageHostCommandCensusTests.ParseBatches(text, out var parseErrors);
            parseErrors.Should().Be(0, "a census over a tree with parse errors can miss a site");
            var procs = new List<(ProcedureStatementBody, List<TSqlFragment>)>();
            foreach (var t in trees)
            {
                var v = new AllNodes();
                t.Accept(v);
                foreach (var p in v.Nodes.OfType<ProcedureStatementBody>()
                             .Where(p => p.ProcedureReference?.Name?.BaseIdentifier?.Value == ProcName))
                    procs.Add((p, v.Nodes.Where(n => Within(p, n)).ToList()));
            }
            procs.Should().ContainSingle("the script holds ONE " + ProcName + " procedure");
            return procs[0];
        }

        /// <summary>A predicate that is exactly <c>@Anonymise = 1</c>.</summary>
        private static bool IsAnonymiseOn(BooleanExpression e) =>
            e is BooleanComparisonExpression
            {
                ComparisonType: BooleanComparisonType.Equals,
                FirstExpression: VariableReference { Name: var n },
                SecondExpression: IntegerLiteral { Value: "1" },
            } && Is(n, "@Anonymise");

        private static bool UpdatesOutput(TSqlFragment scope, List<TSqlFragment> nodes) =>
            nodes.OfType<UpdateStatement>().Any(u => Within(scope, u)
                && nodes.OfType<NamedTableReference>().Any(t => Within(u, t) && Is(t.SchemaObject?.BaseIdentifier?.Value, OutputTable)));

        /// <summary>C1, the findings (empty = holds).</summary>
        internal static List<string> C1(string text)
        {
            var (proc, _) = Procedure(text);
            var f = new List<string>();
            var ps = proc.Parameters;
            var named = ps.Where(p => Is(p.VariableName?.Value, "@Anonymise")).ToList();
            if (named.Count != 1) f.Add($"@Anonymise is declared {named.Count} times, not once");
            if (ps.Count == 0) { f.Add("the procedure has no parameters"); return f; }
            var last = ps[^1];
            if (!Is(last.VariableName?.Value, "@Anonymise"))
            {
                f.Add($"the last parameter is {last.VariableName?.Value}, not @Anonymise: a positional caller would shift");
                return f;
            }
            if (last.DataType is not SqlDataTypeReference { SqlDataTypeOption: SqlDataTypeOption.Bit })
                f.Add("@Anonymise is not BIT");
            if (last.Value is not IntegerLiteral { Value: "0" })
                f.Add("@Anonymise does not default to the literal 0");
            if (last.Modifier != ParameterModifier.None)
                f.Add("@Anonymise carries a modifier (" + last.Modifier + ")");
            return f;
        }

        /// <summary>C3, the findings (empty = holds).</summary>
        internal static List<string> C3(string text)
        {
            var (_, nodes) = Procedure(text);
            var f = new List<string>();
            var assignTargets = new HashSet<TSqlFragment>(nodes.OfType<SetVariableStatement>().Select(s => (TSqlFragment)s.Variable)
                .Concat(nodes.OfType<SelectSetVariable>().Select(s => (TSqlFragment)s.Variable)));

            var fold = nodes.OfType<SetVariableStatement>()
                .Where(s => Is(s.Variable.Name, "@Anonymise") && s.Expression is FunctionCall { FunctionName.Value: var fn } fc
                    && Is(fn, "ISNULL") && fc.Parameters.Count == 2 && fc.Parameters[0] is VariableReference { Name: var a } && Is(a, "@Anonymise")
                    && fc.Parameters[1] is IntegerLiteral { Value: "0" })
                .ToList();
            if (fold.Count != 1) { f.Add($"SET @Anonymise = ISNULL(@Anonymise, 0) found {fold.Count} times, not once"); return f; }
            var firstAnonRead = nodes.OfType<VariableReference>().Where(v => Is(v.Name, "@Anonymise") && !assignTargets.Contains(v))
                .OrderBy(v => v.StartOffset).First();
            if (!Within(fold[0], firstAnonRead))
                f.Add($"@Anonymise is read at line {firstAnonRead.StartLine} before its NULL fold (line {fold[0].StartLine})");

            var screen = nodes.OfType<IfStatement>()
                .Where(i => IsAnonymiseOn(i.Predicate) && i.ElseStatement is null
                    && i.ThenStatement is SetVariableStatement { Variable.Name: var n, Expression: StringLiteral { Value: var v } }
                    && Is(n, "@Export") && Is(v, "SCREEN"))
                .ToList();
            if (screen.Count != 1) { f.Add($"IF @Anonymise = 1 SET @Export = N'SCREEN' found {screen.Count} times, not once"); return f; }
            if (screen[0].StartOffset < fold[0].StartOffset) f.Add("the forced SCREEN comes before the NULL fold");
            var exportReads = nodes.OfType<VariableReference>().Where(v => Is(v.Name, "@Export") && !assignTargets.Contains(v))
                .OrderBy(v => v.StartOffset).ToList();
            if (exportReads.Count == 0) { f.Add("no read of @Export found: the census is green on nothing"); return f; }
            if (screen[0].StartOffset > exportReads[0].StartOffset)
                f.Add($"@Export is read at line {exportReads[0].StartLine} before the forced SCREEN (line {screen[0].StartLine})");

            var sanitise = nodes.OfType<ExecuteStatement>()
                .Where(e => nodes.OfType<VariableReference>().Any(v => Within(e, v) && Is(v.Name, "@OutputSanitiseSQL"))).ToList();
            if (sanitise.Count != 1) { f.Add($"the output sanitise EXEC found {sanitise.Count} times, not once"); return f; }
            var firstBranch = nodes.OfType<IfStatement>()
                .Where(i => nodes.OfType<VariableReference>().Any(v => Within(i.Predicate, v) && Is(v.Name, "@Export")))
                .OrderBy(i => i.StartOffset).FirstOrDefault();
            if (firstBranch is null) { f.Add("no IF branches on @Export"); return f; }
            var tokenise = nodes.OfType<IfStatement>()
                .Where(i => IsAnonymiseOn(i.Predicate) && i.ThenStatement is TryCatchStatement t && UpdatesOutput(t.TryStatements, nodes))
                .ToList();
            if (tokenise.Count != 1) { f.Add($"the tokenising TRY (IF @Anonymise = 1 + TRY that UPDATEs {OutputTable}) found {tokenise.Count} times, not once"); return f; }
            var tok = tokenise[0];
            if (!(sanitise[0].StartOffset < tok.StartOffset && tok.StartOffset < firstBranch.StartOffset))
                f.Add($"the tokenising TRY (line {tok.StartLine}) is not between the sanitise EXEC (line {sanitise[0].StartLine}) "
                    + $"and the first @Export branch (line {firstBranch.StartLine})");
            var first = ((TryCatchStatement)tok.ThenStatement).CatchStatements.Statements.FirstOrDefault();
            if (!(first is DeleteStatement d && d.DeleteSpecification.Target is NamedTableReference nt && Is(nt.SchemaObject?.BaseIdentifier?.Value, OutputTable)))
                f.Add($"the tokenising CATCH does not start with DELETE {OutputTable}: a failure would show raw rows");

            // F1 (v4): a variable survives a doomed caller transaction, the CATCH's DELETE does not (Msg 3930). So the TRY ends
            // with SET @AnonDone = 1 and every screen SELECT of the output table reads @AnonDone in its WHERE.
            var tryStmts = ((TryCatchStatement)tok.ThenStatement).TryStatements.Statements;
            if (!(tryStmts.Count > 0 && tryStmts[^1] is SetVariableStatement { Variable.Name: var dn, Expression: IntegerLiteral { Value: "1" } } && Is(dn, "@AnonDone")))
                f.Add("the tokenising TRY does not end with SET @AnonDone = 1: under a doomed caller transaction raw rows would show");
            var screenSelects = nodes.OfType<SelectStatement>().Where(s => Within(firstBranch.ThenStatement, s)
                && nodes.OfType<NamedTableReference>().Any(t => Within(s, t) && Is(t.SchemaObject?.BaseIdentifier?.Value, OutputTable))).ToList();
            if (screenSelects.Count == 0) f.Add($"no SELECT of {OutputTable} in the first @Export branch (line {firstBranch.StartLine})");
            foreach (var s in screenSelects)
                if (!(s.QueryExpression is QuerySpecification { WhereClause: not null } qs
                      && NodesOf(qs.WhereClause).OfType<VariableReference>().Any(v => Is(v.Name, "@AnonDone"))))
                    f.Add($"the screen SELECT at line {s.StartLine} does not read @AnonDone in its WHERE: a hiding step that failed "
                        + "under a doomed caller transaction would show raw rows");
            return f;
        }

        /// <summary>The variables that hold a real database name (the same two as
        /// <see cref="SpTriageDbNameQuotingCensusTests.DbNameVariables"/> before @DatabaseNameShown joined that list).</summary>
        internal static readonly HashSet<string> DbVars = new(StringComparer.OrdinalIgnoreCase) { "@DatabaseName", "@dbname" };

        private const string Shown = "@DatabaseNameShown";

        /// <summary>The names the shown-name CASE shows as themselves when the map holds no token for them: the system
        /// databases and the product's own database, none of them ever seeded (v5 G4).</summary>
        internal static readonly string[] ShownAsItself = { "master", "model", "msdb", "tempdb", "SQLDBA.ORG" };
        private const string HiddenErrorText = " (message text hidden by @Anonymise)";

        /// <summary>
        /// HAND TABLE, a TRIPWIRE and not the guarantee: a printed variable whose value comes from a FROM clause, a cursor FETCH
        /// or an EXEC OUTPUT cannot be followed by the walk, so a person read each one. Key: the variable; value: why it carries
        /// no seeded name when @Anonymise = 1. A new printed variable read from a table makes C2 red until it is read and listed
        /// here (or tokenised where it is assigned).
        /// </summary>
        internal static readonly Dictionary<string, string> FromClauseHand = new(StringComparer.OrdinalIgnoreCase)
        {
            ["@PerDbSkipName"] = "QUOTENAME of the canonical shown-name CASE over the column s.dbname (tokenised where it is assigned)",
            ["@pcs_Msg"] = "numbers and step text only: counter sample counts and seconds",
            ["@pcs_Runs"] = "a count: SELECT COUNT(*) FROM #pcs_runs",
            ["@pcs_RunsRead"] = "a count: SELECT COUNT(*) FROM #pcs_runs WHERE HasCounters = 1",
            ["@Databasei_Max"] = "a count of the databases left to check (COUNT(1) or MAX(id) FROM @Databases)",
            ["@PerDbUserCount"] = "a count: SELECT COUNT(1) FROM @Databases",
            ["@PerDbSkipCount"] = "a count: SELECT COUNT(1) FROM @PerDbSkipped",
            ["@PerDbHead"] = "counts and fixed text; its one subquery is EXISTS (SELECT 1 FROM @master_filesTable), which only picks a fixed phrase",
        };

        private static List<TSqlFragment> NodesOf(TSqlFragment f)
        {
            var v = new AllNodes();
            f.Accept(v);
            return v.Nodes;
        }

        private static bool IsCall(TSqlFragment n, string name) =>
            n is FunctionCall { FunctionName.Value: var fn } && Is(fn, name);

        /// <summary>The ONE hidden-error expression: <c>CASE WHEN @Anonymise = 1 THEN N'Error ' + CONVERT(NVARCHAR(12),
        /// ERROR_NUMBER()) + N' (message text hidden by @Anonymise)' ELSE ERROR_MESSAGE() END</c>.</summary>
        internal static bool IsHiddenErrorCase(TSqlFragment e)
        {
            if (e is not SearchedCaseExpression { WhenClauses.Count: 1 } c || !IsAnonymiseOn(c.WhenClauses[0].WhenExpression)) return false;
            if (c.ElseExpression is not FunctionCall { Parameters.Count: 0 } el || !IsCall(el, "ERROR_MESSAGE")) return false;
            var then = NodesOf(c.WhenClauses[0].ThenExpression);
            return then.Any(n => IsCall(n, "ERROR_NUMBER"))
                && then.OfType<StringLiteral>().Any(l => l.Value == HiddenErrorText)
                && !then.Any(n => IsCall(n, "ERROR_MESSAGE") || n is VariableReference || n is ColumnReferenceExpression);
        }

        /// <summary>The ONE shown-name expression over a database-name source <paramref name="over"/> (a variable or a column):
        /// <c>CASE WHEN @Anonymise = 1 THEN ISNULL((SELECT TOP 1 m.Token FROM #sp_triage_anon_map m WHERE m.Kind = N'DB' AND
        /// m.Base = X), CASE WHEN X IN (N'master', N'model', N'msdb', N'tempdb', N'SQLDBA.ORG') THEN X ELSE N'DB_?' END) ELSE X
        /// END</c>, the same X in every place (v5 G4: a never-seeded system name shows as itself in a message, any other name
        /// without a token as DB_?).</summary>
        internal static bool IsShownNameCase(TSqlFragment e, out string over)
        {
            over = "";
            if (e is not SearchedCaseExpression { WhenClauses.Count: 1 } c || !IsAnonymiseOn(c.WhenClauses[0].WhenExpression)) return false;
            string Key(TSqlFragment x) => x switch
            {
                VariableReference v => v.Name.ToUpperInvariant(),
                ColumnReferenceExpression col => string.Join(".", col.MultiPartIdentifier.Identifiers.Select(i => i.Value)).ToUpperInvariant(),
                _ => "",
            };
            var elseKey = Key(c.ElseExpression);
            if (elseKey == "") return false;
            if (c.WhenClauses[0].ThenExpression is not FunctionCall { Parameters.Count: 2 } isn || !IsCall(isn, "ISNULL")
                || isn.Parameters[0] is not ScalarSubquery sub) return false;
            // The fallback: CASE WHEN X IN (the five names shown as themselves) THEN X ELSE N'DB_?' END, nothing more.
            if (isn.Parameters[1] is not SearchedCaseExpression { WhenClauses.Count: 1, ElseExpression: StringLiteral { Value: "DB_?" } } fb
                || fb.WhenClauses[0].WhenExpression is not InPredicate { NotDefined: false, Subquery: null } inp
                || Key(inp.Expression) != elseKey || Key(fb.WhenClauses[0].ThenExpression) != elseKey
                || inp.Values.Count != ShownAsItself.Length || !inp.Values.All(v => v is StringLiteral)
                || !new HashSet<string>(inp.Values.Cast<StringLiteral>().Select(l => l.Value), StringComparer.Ordinal).SetEquals(ShownAsItself)) return false;
            var sn = NodesOf(sub);
            if (!sn.OfType<NamedTableReference>().Any(t => Is(t.SchemaObject?.BaseIdentifier?.Value, "#sp_triage_anon_map"))) return false;
            if (!sn.OfType<StringLiteral>().Any(l => l.Value == "DB")) return false;
            var outside = sn.Where(n => n is VariableReference || (n is ColumnReferenceExpression col && col.MultiPartIdentifier.Identifiers.Count > 0
                && !Is(col.MultiPartIdentifier.Identifiers[0].Value, "m"))).Select(Key).Distinct().ToList();
            if (outside.Count != 1 || outside[0] != elseKey) return false;
            over = c.ElseExpression is VariableReference ev ? ev.Name : elseKey;
            return true;
        }

        /// <summary>A datepart keyword (DATEDIFF(MILLISECOND, ...)) that ScriptDom reads as a column reference.</summary>
        private static bool IsDatePart(ColumnReferenceExpression c, List<TSqlFragment> all) =>
            all.OfType<FunctionCall>().Any(f => f.Parameters.Count > 0 && ReferenceEquals(f.Parameters[0], c)
                && new[] { "DATEADD", "DATEDIFF", "DATEPART", "DATENAME", "DATEDIFF_BIG" }.Any(n => Is(f.FunctionName.Value, n)));

        private sealed record Asg(string Target, TSqlFragment Site, TSqlFragment? Expr, string How);

        /// <summary>Every assignment in the procedure: SET, SELECT @v = (with the FROM clause noted), DECLARE ... = , FETCH
        /// ... INTO, EXEC ... @p = @v OUTPUT and UPDATE ... SET @v = .</summary>
        private static List<Asg> Assignments(List<TSqlFragment> nodes)
        {
            var specs = nodes.OfType<QuerySpecification>().ToList();
            var list = new List<Asg>();
            foreach (var n in nodes)
            {
                switch (n)
                {
                    case SetVariableStatement { Expression: not null } s: list.Add(new Asg(s.Variable.Name, s, s.Expression, "SET")); break;
                    case SelectSetVariable s:
                        var q = specs.Where(x => Within(x, s)).OrderBy(x => x.FragmentLength).FirstOrDefault();
                        list.Add(new Asg(s.Variable.Name, s, s.Expression, q?.FromClause is null ? "SELECT" : "SELECT FROM"));
                        break;
                    case DeclareVariableElement { Value: not null } d: list.Add(new Asg(d.VariableName.Value, d, d.Value, "DECLARE")); break;
                    case FetchCursorStatement f:
                        foreach (var v in f.IntoVariables) list.Add(new Asg(v.Name, f, null, "FETCH INTO"));
                        break;
                    case ExecuteParameter { IsOutput: true, ParameterValue: VariableReference ov } p: list.Add(new Asg(ov.Name, p, null, "EXEC OUTPUT")); break;
                    case AssignmentSetClause { Variable: not null } a: list.Add(new Asg(a.Variable.Name, a, a.NewValue, "UPDATE SET")); break;
                }
            }
            return list;
        }

        /// <summary>C2, the findings (empty = holds). Walks from every RAISERROR substitution argument and PRINT operand back
        /// through the assignments of each variable they read, transitively; the walk stops at @DatabaseNameShown and inside
        /// the two canonical CASEs.</summary>
        internal static List<string> C2(string text)
        {
            var (_, nodes) = Procedure(text);
            var f = new List<string>();
            var asg = Assignments(nodes);
            var canon = nodes.Where(n => IsHiddenErrorCase(n) || IsShownNameCase(n, out _)).ToList();
            bool Exempt(TSqlFragment n) => canon.Any(c => Within(c, n));
            var queue = new Queue<(string Var, string From)>();
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            void Check(string where, TSqlFragment expr, bool fromLike)
            {
                var en = NodesOf(expr);
                foreach (var e in en.Where(x => IsCall(x, "ERROR_MESSAGE") && !Exempt(x)))
                    f.Add($"{where}: ERROR_MESSAGE() at line {e.StartLine} is not the hidden-error CASE");
                var cols = en.OfType<ColumnReferenceExpression>().Where(c => c.ColumnType == ColumnType.Regular && !Exempt(c) && !IsDatePart(c, en)).ToList();
                var reads = en.OfType<QueryExpression>().Any(x => !Exempt(x));
                if (fromLike || cols.Count > 0 || reads)
                    f.Add($"{where}: the value comes from a table (FROM, FETCH, OUTPUT, a column or a subquery): tokenise it where it is "
                        + "assigned, or read it and list it in FromClauseHand with the reason");
                foreach (var r in en.OfType<VariableReference>().Where(x => !Exempt(x)))
                {
                    if (DbVars.Contains(r.Name)) f.Add($"{where}: reads {r.Name} at line {r.StartLine}: a message reads " + Shown);
                    else if (!Is(r.Name, "@Anonymise") && !Is(r.Name, Shown) && seen.Add(r.Name)) queue.Enqueue((r.Name, where));
                }
            }

            // A print in the THEN branch of IF @Anonymise = 0 never runs on an anonymised run (PRINT @dynamicSQL).
            var offThen = nodes.OfType<IfStatement>()
                .Where(i => i.Predicate is BooleanComparisonExpression
                {
                    ComparisonType: BooleanComparisonType.Equals,
                    FirstExpression: VariableReference { Name: var n },
                    SecondExpression: IntegerLiteral { Value: "0" },
                } && Is(n, "@Anonymise"))
                .Select(i => (TSqlFragment)i.ThenStatement).ToList();
            bool Off(TSqlFragment x) => offThen.Any(t => Within(t, x));

            var printed = 0;
            foreach (var r in nodes.OfType<RaiseErrorStatement>().Where(r => !Off(r)))
                foreach (var p in r.OptionalParameters)
                {
                    printed++;
                    Check($"RAISERROR at batch line {r.StartLine}", p, false);
                }
            foreach (var p in nodes.OfType<PrintStatement>().Where(p => !Off(p)))
            {
                printed++;
                Check($"PRINT at batch line {p.StartLine}", p.Expression, false);
            }
            if (offThen.Count == 0) f.Add("no IF @Anonymise = 0 branch found: PRINT @dynamicSQL is no longer gated");
            if (printed < 300) f.Add($"only {printed} printed operands found: the walk is blind");

            while (queue.Count > 0)
            {
                var (v, from) = queue.Dequeue();
                if (FromClauseHand.ContainsKey(v)) continue;
                foreach (var a in asg.Where(a => Is(a.Target, v)))
                {
                    var where = $"{v} (printed via {from}) assigned by {a.How} at line {a.Site.StartLine}";
                    if (a.Expr is null) { f.Add(where + ": the value comes from a table: tokenise it, or read it and list it in FromClauseHand"); continue; }
                    Check(where, a.Expr, a.How == "SELECT FROM" && !IsShownNameCase(a.Expr, out _) && !IsHiddenErrorCase(a.Expr));
                }
            }
            return f;
        }

        /// <summary>C2b, the findings (empty = holds): every assignment of @DatabaseNameShown is the shown-name CASE over
        /// @DatabaseName or @dbname, and every assignment of @DatabaseName or @dbname (FETCH INTO included) is followed, as the
        /// NEXT statement of the same statement list, by that CASE over the same variable, so a message never shows a stale
        /// name, with @Anonymise = 0 as well.</summary>
        internal static List<string> C2b(string text)
        {
            var (proc, nodes) = Procedure(text);
            var f = new List<string>();
            var asg = Assignments(nodes);
            var shown = asg.Where(a => Is(a.Target, Shown)).ToList();
            if (shown.Count == 0) { f.Add("no assignment of " + Shown + ": the census is green on nothing"); return f; }
            foreach (var a in shown)
                if (a.How != "SET" || a.Expr is null || !IsShownNameCase(a.Expr, out var over) || !DbVars.Contains(over))
                    f.Add($"{Shown} at line {a.Site.StartLine} is not the shown-name CASE over @DatabaseName or @dbname");

            // Each statement that sits directly in a statement list, with its list and place there. The lists are read from
            // their owners: a StatementList carries no source position of its own, so it is not among the nodes.
            var owners = new List<StatementList?> { proc.StatementList };
            owners.AddRange(nodes.OfType<BeginEndBlockStatement>().Select(b => b.StatementList));
            owners.AddRange(nodes.OfType<TryCatchStatement>().SelectMany(t => new[] { t.TryStatements, t.CatchStatements }));
            var place = new Dictionary<TSqlStatement, (StatementList List, int Index)>();
            foreach (var l in owners.Where(l => l is not null))
                for (var i = 0; i < l!.Statements.Count; i++) place[l.Statements[i]] = (l, i);
            var dbAsg = asg.Where(a => DbVars.Contains(a.Target)).ToList();
            if (dbAsg.Count < 6) f.Add($"only {dbAsg.Count} assignments of @DatabaseName or @dbname found: the walk is blind");
            foreach (var a in dbAsg)
            {
                // The smallest listed statement holding the assignment (the SET, SELECT or FETCH itself when it is listed).
                var stmt = place.Keys.Where(s => Within(s, a.Site)).OrderBy(s => s.FragmentLength).FirstOrDefault();
                if (stmt is null)
                {
                    f.Add($"{a.Target} assigned at line {a.Site.StartLine} sits in no statement list");
                    continue;
                }
                var (list, k) = place[stmt];
                var next = k + 1 < list.Statements.Count ? list.Statements[k + 1] : null;
                if (!(next is SetVariableStatement { Expression: not null } s && Is(s.Variable.Name, Shown)
                      && IsShownNameCase(s.Expression, out var o) && Is(o, a.Target)))
                    f.Add($"{a.Target} assigned by {a.How} at line {a.Site.StartLine} is not followed by SET {Shown} = the shown-name CASE over {a.Target} (next: {next?.GetType().Name ?? "none"} at batch line {next?.StartLine})");
            }
            return f;
        }

        private static string Mutate(string text, string pattern, string replacement)
        {
            var rx = new Regex(pattern);
            rx.Matches(text).Count.Should().Be(1, "the mutant's anchor must occur exactly once, or the mutant proves nothing: " + pattern);
            return rx.Replace(text, replacement, 1);
        }

        /// <summary>A mutant that edits the FIRST of several occurrences (the anchor must occur at least once).</summary>
        private static string MutateFirst(string text, string pattern, string replacement)
        {
            var rx = new Regex(pattern);
            rx.Matches(text).Count.Should().BeGreaterThan(0, "the mutant's anchor must occur, or the mutant proves nothing: " + pattern);
            return rx.Replace(text, replacement, 1);
        }

        [Fact]
        public void C1_Anonymise_is_the_last_parameter_bit_default_0() =>
            C1(Script()).Should().BeEmpty("@Anonymise is appended LAST, BIT, default 0 (positional callers must not shift)");

        [Fact]
        public void C1_goes_red_when_a_parameter_follows_Anonymise() =>
            C1(Mutate(Script(), @"\r?\nWITH RECOMPILE", "\r\n, @ZzAfter BIT = 0\r\nWITH RECOMPILE")).Should().NotBeEmpty();

        [Fact]
        public void C1_goes_red_when_the_default_is_not_0() =>
            C1(Mutate(Script(), @", @Anonymise BIT = 0 ", ", @Anonymise BIT = 1 ")).Should().NotBeEmpty();

        [Fact]
        public void C3_the_forced_screen_and_the_choke_point_sit_where_they_must() =>
            C3(Script()).Should().BeEmpty("an anonymised run must never reach the export table, and the tokenising must run on "
                + "every row before any result set is sent");

        [Fact]
        public void C3_goes_red_when_the_forced_screen_is_deleted() =>
            C3(Mutate(Script(), @"\tIF @Anonymise = 1 SET @Export = N'SCREEN';\r?\n", "")).Should().NotBeEmpty();

        [Fact]
        public void C3_goes_red_when_the_catch_does_not_empty_the_output() =>
            C3(Mutate(Script(), @"\tDELETE #output_sqldba_org_sp_triage;\r?\n\tINSERT #output_sqldba_org_sp_triage \(SectionID, Section, Summary, Severity\)\r?\n\tVALUES \(0, N'Anonymise failed'",
                "\tSET @AnonI = 0;\r\n\tINSERT #output_sqldba_org_sp_triage (SectionID, Section, Summary, Severity)\r\n\tVALUES (0, N'Anonymise failed'"))
                .Should().NotBeEmpty();

        [Fact]
        public void C3_goes_red_when_the_choke_point_moves_after_the_first_export_branch()
        {
            var text = Script().Replace("\r\n", "\n");
            var start = text.IndexOf("\nIF @Anonymise = 1\nBEGIN TRY\n\tIF EXISTS (SELECT 1 FROM #sp_triage_anon_map", StringComparison.Ordinal);
            start.Should().BeGreaterThan(0, "the choke point's opening text is the mutant's anchor");
            var end = text.IndexOf("END CATCH\n", start, StringComparison.Ordinal) + "END CATCH\n".Length;
            var block = text[start..end];
            var cut = text.Remove(start, block.Length);
            var branch = cut.IndexOf("\nIF UPPER(LEFT(@Export,1)) = 'T'", StringComparison.Ordinal);
            branch.Should().BeGreaterThan(start, "the TABLE branch is the mutant's landing place");
            C3(cut.Insert(branch, block)).Should().NotBeEmpty();
        }

        [Fact]
        public void C3_goes_red_when_the_screen_select_does_not_read_AnonDone() =>
            C3(Mutate(Script(), @" AND \(@Anonymise = 0 OR @AnonDone = 1 OR T1\.Section = N'Anonymise failed'\)", ""))
                .Should().Contain(x => x.Contains("@AnonDone in its WHERE"));

        [Fact]
        public void C3_goes_red_when_the_choke_point_does_not_set_AnonDone() =>
            C3(Mutate(Script(), @"\r?\n\tSET @AnonDone = 1;", "")).Should().Contain(x => x.Contains("SET @AnonDone = 1"));

        /// <summary>The anchor every C2 chain mutant is inserted after (the forced SCREEN line, after the NULL fold).</summary>
        private const string AfterFold = @"\tIF @Anonymise = 1 SET @Export = N'SCREEN';\r?\n";

        private static string InsertAfterFold(string sql) =>
            Mutate(Script(), AfterFold, "\tIF @Anonymise = 1 SET @Export = N'SCREEN';\r\n" + sql);

        [Fact]
        public void C2_every_printed_text_hides_the_error_text_and_reads_only_the_shown_database_name() =>
            C2(Script()).Should().BeEmpty("with @Anonymise = 1 a RAISERROR or PRINT must not carry SQL error text (it names databases, "
                + "files and logins) or a real database name; the walk follows every printed variable back through its assignments");

        [Fact]
        public void C2_goes_red_when_one_catch_prints_the_plain_error_text() =>
            C2(MutateFirst(Script(), Regex.Escape("CASE WHEN @Anonymise = 1 THEN N'Error ' + CONVERT(NVARCHAR(12), ERROR_NUMBER()) + N'"
                + HiddenErrorText + "' ELSE ERROR_MESSAGE() END"), "ERROR_MESSAGE()"))
                .Should().Contain(x => x.Contains("is not the hidden-error CASE"));

        [Fact]
        public void C2_goes_red_on_a_chain_from_the_error_text_to_a_printed_variable() =>
            C2(InsertAfterFold("\tDECLARE @ZzA [NVARCHAR] (4000), @ZzB [NVARCHAR] (4000);\r\n\tSET @ZzA = ERROR_MESSAGE();\r\n"
                + "\tSET @ZzB = @ZzA;\r\n\tRAISERROR (N'%s', 0, 1, @ZzB) WITH NOWAIT;\r\n"))
                .Should().Contain(x => x.StartsWith("@ZzA") && x.Contains("is not the hidden-error CASE"));

        [Fact]
        public void C2_goes_red_when_a_message_reads_the_real_database_name() =>
            C2(InsertAfterFold("\tRAISERROR (N'%s', 0, 1, @dbname) WITH NOWAIT;\r\n")).Should().Contain(x => x.Contains("reads @dbname"));

        [Fact]
        public void C2_goes_red_when_a_printed_variable_is_read_from_a_table_and_not_in_the_hand_table() =>
            C2(InsertAfterFold("\tDECLARE @ZzC [NVARCHAR] (128);\r\n\tSELECT @ZzC = d.name FROM sys.databases AS d;\r\n"
                + "\tRAISERROR (N'%s', 0, 1, @ZzC) WITH NOWAIT;\r\n"))
                .Should().Contain(x => x.StartsWith("@ZzC") && x.Contains("comes from a table"));

        [Fact]
        public void C2b_every_shown_name_is_the_canonical_case_beside_every_database_name_assignment() =>
            C2b(Script()).Should().BeEmpty("a message reads @DatabaseNameShown, so it must be the shown-name CASE and be set right "
                + "after every assignment of @DatabaseName or @dbname (a stale name would change the @Anonymise = 0 run too)");

        [Fact]
        public void C2b_goes_red_when_the_shown_name_is_the_real_name() =>
            C2b(MutateFirst(Script(), @"SET @DatabaseNameShown = CASE WHEN [^\r\n]*", "SET @DatabaseNameShown = @DatabaseName;"))
                .Should().Contain(x => x.Contains("is not the shown-name CASE"));

        [Fact]
        public void C2b_goes_red_when_a_user_database_shows_as_itself() =>
            C2b(MutateFirst(Script(), @"N'tempdb', N'SQLDBA\.ORG'\)", "N'tempdb', N'SQLDBA.ORG', N'Sales')"))
                .Should().Contain(x => x.Contains("is not the shown-name CASE"));

        [Fact]
        public void C2b_goes_red_when_the_fallback_shows_the_real_name() =>
            C2b(MutateFirst(Script(), @"THEN (@\w+) ELSE N'DB_\?' END", "THEN $1 ELSE $1 END"))
                .Should().Contain(x => x.Contains("is not the shown-name CASE"));

        [Fact]
        public void C2b_goes_red_when_an_assignment_has_no_shown_name_beside_it() =>
            C2b(MutateFirst(Script(), @"\r?\n[ \t]*SET @DatabaseNameShown = CASE WHEN [^\r\n]*", ""))
                .Should().Contain(x => x.Contains("is not followed by SET @DatabaseNameShown"));
    }
}
