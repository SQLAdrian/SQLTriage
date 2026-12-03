/* In the name of God, the Merciful, the Compassionate */

#nullable enable

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using FluentAssertions;
using Microsoft.SqlServer.TransactSql.ScriptDom;
using Xunit;
using Xunit.Abstractions;

namespace SQLTriage.Tests
{
    /// <summary>
    /// Lane bundle-sp-triage-fixes-a (2026-10-16): structural censuses over scripts/SQLDBA.ORG.sp_triage.sql, one per
    /// bundle invariant that the tree can carry. They share the parse of <see cref="SpTriageHostCommandCensusTests"/>
    /// (<c>ParseBatches</c>, TSql160Parser over the GO batches). Each walk asserts it FOUND its sites, because a census
    /// that matches nothing is green on nothing. Dynamic SQL text is a string to ScriptDom: these rows check how that
    /// text is BUILT, and the lane's live run (an AG2 database named <c>sptl_O'Brien]x</c>) checks what it does.
    /// </summary>
    public class SpTriageDbNameQuotingCensusTests
    {
        private readonly ITestOutputHelper _out;
        public SpTriageDbNameQuotingCensusTests(ITestOutputHelper output) => _out = output;

        private static string Script() =>
            File.ReadAllText(Path.Combine(RawPassedScan.RepoRoot().FullName, "scripts", "SQLDBA.ORG.sp_triage.sql"));

        /// <summary>The variables that hold a database name inside sp_triage's per-database loops. @DatabaseNameShown (lane
        /// bundle-client-run-scripts-and-client-asks, 2026-11-28) is the name the messages print: the real name, or its
        /// @Anonymise token; it is listed so a later concatenation of it into executed SQL is held to the same quoting.</summary>
        internal static readonly HashSet<string> DbNameVariables = new(StringComparer.OrdinalIgnoreCase) { "@DatabaseName", "@dbname", "@DatabaseNameShown" };

        internal static readonly string[] ExportNameVariables ={ "@ExportSchema", "@ExportDBName", "@ExportTableName" };

        internal sealed class AllNodes : TSqlFragmentVisitor
        {
            public readonly List<TSqlFragment> Nodes = new();
            public override void Visit(TSqlFragment node) { Nodes.Add(node); base.Visit(node); }
        }

        internal static bool Within(TSqlFragment outer, TSqlFragment inner) =>
            inner.StartOffset >= outer.StartOffset && inner.StartOffset + inner.FragmentLength <= outer.StartOffset + outer.FragmentLength;

        internal static List<List<TSqlFragment>> Trees()
        {
            var trees = SpTriageHostCommandCensusTests.ParseBatches(Script(), out var parseErrors);
            parseErrors.Should().Be(0, "a census over a tree with parse errors can miss a site");
            return trees.Select(t => { var v = new AllNodes(); t.Accept(v); return v.Nodes; }).ToList();
        }

        private static bool IsQuoteDoublingReplace(FunctionCall f) =>
            string.Equals(f.FunctionName.Value, "REPLACE", StringComparison.OrdinalIgnoreCase)
            && f.Parameters.Count == 3
            && f.Parameters[1] is StringLiteral { Value: "'" }
            && f.Parameters[2] is StringLiteral { Value: "''" };

        private static bool IsQuoteName(FunctionCall f) => string.Equals(f.FunctionName.Value, "QUOTENAME", StringComparison.OrdinalIgnoreCase);

        /// <summary>(target variable, assigned expression) for SET @v = e, SELECT @v = e and DECLARE @v ... = e.</summary>
        private static List<(string Target, TSqlFragment Expr)> Assignments(List<TSqlFragment> nodes)
        {
            var list = new List<(string, TSqlFragment)>();
            foreach (var n in nodes)
            {
                switch (n)
                {
                    case SetVariableStatement { Expression: not null } s: list.Add((s.Variable.Name, s.Expression)); break;
                    case SelectSetVariable s: list.Add((s.Variable.Name, s.Expression)); break;
                    case DeclareVariableElement { Value: not null } d: list.Add((d.VariableName.Value, d.Value)); break;
                }
            }
            return list;
        }

        /// <summary>
        /// The variables whose text sp_triage EXECUTES: the first argument of every <c>EXEC sp_executesql @v</c> and every
        /// variable in an <c>EXEC (@v)</c> string list, closed over assignment (a variable concatenated into an executed
        /// variable is executed too). Read from the tree, not from a name list.
        /// </summary>
        private static HashSet<string> ExecutedVariables(List<TSqlFragment> nodes, List<(string Target, TSqlFragment Expr)> asg)
        {
            var exec = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var es in nodes.OfType<ExecuteSpecification>())
            {
                if (es.ExecutableEntity is ExecutableProcedureReference pr
                    && string.Equals(pr.ProcedureReference?.ProcedureReference?.Name?.BaseIdentifier?.Value, "sp_executesql", StringComparison.OrdinalIgnoreCase)
                    && pr.Parameters.Count > 0 && pr.Parameters[0].ParameterValue is VariableReference v)
                    exec.Add(v.Name);
                if (es.ExecutableEntity is ExecutableStringList sl)
                    foreach (var sv in sl.Strings.OfType<VariableReference>()) exec.Add(sv.Name);
            }
            var refs = nodes.OfType<VariableReference>().ToList();
            for (var grew = true; grew;)
            {
                grew = false;
                foreach (var (_, expr) in asg.Where(a => exec.Contains(a.Target)).ToList())
                    foreach (var r in refs.Where(r => Within(expr, r)))
                        grew |= exec.Add(r.Name);
            }
            return exec;
        }

        /// <summary>
        /// Invariant (member 1): every database name that sp_triage concatenates into SQL it later EXECUTES goes through
        /// QUOTENAME when it is an identifier, and through REPLACE(x, N'''', N'''''') when it sits inside a string literal
        /// of the executed SQL (fix text uses REPLACE(QUOTENAME(x), ...)). STRUCTURE: every reference to a database-name
        /// variable inside an expression assigned to an executed variable has a QUOTENAME or quote-doubling REPLACE call
        /// as an ancestor. A database named <c>O'Brien]x</c> broke 8 per-database sections at ee46d45a (35 raw sites).
        /// </summary>
        [Fact]
        public void Every_database_name_in_executed_sql_goes_through_QUOTENAME_or_quote_doubling()
        {
            var carrying = 0;
            var guardedRefs = 0;
            var offenders = new List<string>();
            foreach (var nodes in Trees())
            {
                var asg = Assignments(nodes);
                var exec = ExecutedVariables(nodes, asg);
                var guards = nodes.OfType<FunctionCall>().Where(f => IsQuoteName(f) || IsQuoteDoublingReplace(f)).ToList();
                var refs = nodes.OfType<VariableReference>().Where(r => DbNameVariables.Contains(r.Name)).ToList();
                foreach (var (target, expr) in asg.Where(a => exec.Contains(a.Target)))
                {
                    var hits = refs.Where(r => Within(expr, r)).ToList();
                    if (hits.Count == 0) continue;
                    carrying++;
                    foreach (var h in hits)
                    {
                        if (guards.Any(g => Within(g, h))) guardedRefs++;
                        else offenders.Add($"{h.Name} in {target} at batch line {h.StartLine}");
                    }
                }
            }
            carrying.Should().BeGreaterThan(0, "the walk must find executed SQL that carries a database name; no match is green on nothing");
            guardedRefs.Should().BeGreaterThan(0, "the per-database sections quote the name; finding none means the walk is blind");
            offenders.Should().BeEmpty("a database name concatenated raw into executed SQL breaks on a quote or a bracket in the name");
        }

        /// <summary>
        /// Invariant (member 1, F1.2): the export schema, database and table names, which feed the export table's dynamic
        /// CREATE, DELETE, ALTER and INSERT, are bracketed with QUOTENAME. STRUCTURE: every SET of one of the three variables
        /// assigns a QUOTENAME call, and each of the three is set that way at least once.
        /// </summary>
        [Fact]
        public void Export_target_names_are_bracketed_with_QUOTENAME()
        {
            var sets = Trees().SelectMany(n => n.OfType<SetVariableStatement>())
                .Where(s => ExportNameVariables.Contains(s.Variable.Name, StringComparer.OrdinalIgnoreCase)).ToList();
            foreach (var v in ExportNameVariables)
                sets.Count(s => string.Equals(s.Variable.Name, v, StringComparison.OrdinalIgnoreCase)).Should().BeGreaterThan(0, v + " is bracketed once before use");
            sets.Where(s => s.Expression is not FunctionCall f || !IsQuoteName(f))
                .Select(s => $"{s.Variable.Name} at batch line {s.StartLine}")
                .Should().BeEmpty("'[' + name + ']' leaves a ] inside the name unescaped");
        }

        /// <summary>
        /// Invariant (member 2): the query-stats capture selects each column after max_elapsed_time from ONE list, as itself
        /// when COL_LENGTH finds it and as NULL otherwise. STRUCTURE: the literal assigned to @qsOptionalColumns names exactly
        /// the INSERT INTO #dadatafor_exec_query_stats columns after max_elapsed_time, in the same order, so the SELECT and
        /// the INSERT cannot drift apart.
        /// </summary>
        [Fact]
        public void Query_stats_optional_column_list_matches_the_insert_column_order()
        {
            var nodes = Trees().SelectMany(n => n).ToList();
            var lists = nodes.OfType<SetVariableStatement>()
                .Where(s => string.Equals(s.Variable.Name, "@qsOptionalColumns", StringComparison.OrdinalIgnoreCase) && s.Expression is StringLiteral)
                .Select(s => ((StringLiteral)s.Expression).Value).ToList();
            lists.Should().ContainSingle("ONE column list drives the query-stats SELECT");
            var listed = lists[0].Split(',', StringSplitOptions.RemoveEmptyEntries).ToList();

            var inserts = nodes.OfType<InsertStatement>()
                .Where(i => i.InsertSpecification.Target is NamedTableReference t
                    && string.Equals(t.SchemaObject.BaseIdentifier.Value, "#dadatafor_exec_query_stats", StringComparison.OrdinalIgnoreCase)
                    && i.InsertSpecification.Columns.Count > 0).ToList();
            inserts.Should().ContainSingle("the snapshot is loaded by one INSERT ... EXEC");
            var cols = inserts[0].InsertSpecification.Columns
                .Select(c => c.MultiPartIdentifier.Identifiers[^1].Value).ToList();
            var k = cols.FindIndex(c => string.Equals(c, "max_elapsed_time", StringComparison.OrdinalIgnoreCase));
            k.Should().BeGreaterThan(0);
            listed.Should().Equal(cols.Skip(k + 1), (a, b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase));
        }

        /// <summary>
        /// Invariant (member 4): no debug result set reaches the client unless @Debug = 1. STRUCTURE: every SELECT statement
        /// that returns rows (no INTO, not a variable assignment, not the source of an INSERT or a cursor) and is not in the
        /// THEN branch of <c>IF @Debug = 1</c> reads only the output table. Dynamic SQL text is not parsed: the per-database
        /// sections run it through INSERT ... EXEC.
        /// </summary>
        [Fact]
        public void Only_the_output_table_reaches_the_client_as_a_result_set()
        {
            var found = 0;
            var offenders = new List<string>();
            foreach (var nodes in Trees())
            {
                var debugThen = nodes.OfType<IfStatement>()
                    .Where(i => i.Predicate is BooleanComparisonExpression { FirstExpression: VariableReference { Name: var n }, SecondExpression: IntegerLiteral { Value: "1" } }
                        && string.Equals(n, "@Debug", StringComparison.OrdinalIgnoreCase))
                    .Select(i => (TSqlFragment)i.ThenStatement).ToList();
                var containers = nodes.Where(n => n is InsertStatement || n is DeclareCursorStatement).ToList();
                foreach (var s in nodes.OfType<SelectStatement>())
                {
                    if (s.Into is not null) continue;
                    if (s.QueryExpression is QuerySpecification q && q.SelectElements.Count > 0 && q.SelectElements.All(e => e is SelectSetVariable)) continue;
                    if (containers.Any(c => Within(c, s)) || debugThen.Any(d => Within(d, s))) continue;
                    found++;
                    var tables = nodes.OfType<NamedTableReference>().Where(t => Within(s, t)).Select(t => t.SchemaObject.BaseIdentifier.Value).Distinct().ToList();
                    if (tables.Count == 0 || tables.Any(t => !string.Equals(t, "#output_sqldba_org_sp_triage", StringComparison.OrdinalIgnoreCase)))
                        offenders.Add($"batch line {s.StartLine}: {(tables.Count == 0 ? "(no table, or a table variable)" : string.Join(",", tables))}");
                }
            }
            found.Should().BeGreaterThan(0, "the screen output itself is a client result set; finding none means the walk is blind");
            offenders.Should().BeEmpty("a SELECT outside IF @Debug = 1 sends the client an extra result set its contract does not name");
        }

        /// <summary>
        /// Invariant (member 3): a run whose @Export does not select the table never deletes from the export table. There is
        /// exactly ONE assignment of a DELETE on the export table, and it sits inside <c>IF UPPER(LEFT(@Export,1)) = 'T'</c>.
        /// The position is STRUCTURE; spotting the DELETE matches a literal's CHARACTERS ("DELETE FROM" in an assignment that
        /// also names @ExportTableName), so that half is a TRIPWIRE. The live SCREEN/TABLE runs on a scratch table are the proof.
        /// </summary>
        [Fact]
        public void The_one_export_table_delete_sits_inside_the_table_export_block()
        {
            var deletes = new List<(SetVariableStatement S, bool InTableBlock)>();
            foreach (var nodes in Trees())
            {
                var tableBlocks = nodes.OfType<IfStatement>().Where(i => IsExportTableTest(i.Predicate)).Select(i => (TSqlFragment)i.ThenStatement).ToList();
                foreach (var s in nodes.OfType<SetVariableStatement>().Where(s => s.Expression is not null))
                {
                    var lits = nodes.OfType<StringLiteral>().Where(l => Within(s.Expression, l)).ToList();
                    var vars = nodes.OfType<VariableReference>().Where(v => Within(s.Expression, v)).ToList();
                    if (lits.Any(l => l.Value.Contains("DELETE FROM", StringComparison.OrdinalIgnoreCase))
                        && vars.Any(v => string.Equals(v.Name, "@ExportTableName", StringComparison.OrdinalIgnoreCase)))
                        deletes.Add((s, tableBlocks.Any(b => Within(b, s))));
                }
            }
            deletes.Should().ContainSingle("ONE delete keeps the export table's retention rule in one place: "
                + string.Join("; ", deletes.Select(d => $"batch line {d.S.StartLine}")));
            deletes[0].InTableBlock.Should().BeTrue("a SCREEN run must not delete export rows");
        }

        /// <summary>The predicate <c>UPPER(LEFT(@Export,1)) = 'T'</c>.</summary>
        private static bool IsExportTableTest(BooleanExpression p) =>
            p is BooleanComparisonExpression { FirstExpression: FunctionCall upper, SecondExpression: StringLiteral { Value: "T" } }
            && string.Equals(upper.FunctionName.Value, "UPPER", StringComparison.OrdinalIgnoreCase)
            && upper.Parameters.Count == 1 && upper.Parameters[0] is LeftFunctionCall
            && ContainsExportVariable(upper);

        private static bool ContainsExportVariable(TSqlFragment f)
        {
            var v = new AllNodes();
            f.Accept(v);
            return v.Nodes.OfType<VariableReference>().Any(r => string.Equals(r.Name, "@Export", StringComparison.OrdinalIgnoreCase));
        }

        /// <summary>
        /// Invariant (member 5): every sys.dm_os_buffer_descriptors read sits behind the ONE @BufferScanMaxGB gate. STRUCTURE:
        /// the DMV is named exactly once, inside the THEN branch of an IF whose predicate reads @BufferScanMaxGB.
        /// </summary>
        [Fact]
        public void The_buffer_descriptor_scan_is_read_once_behind_the_BufferScanMaxGB_gate()
        {
            var reads = new List<(NamedTableReference T, bool Gated)>();
            foreach (var nodes in Trees())
            {
                var gates = nodes.OfType<IfStatement>()
                    .Where(i => { var v = new AllNodes(); i.Predicate.Accept(v); return v.Nodes.OfType<VariableReference>().Any(r => string.Equals(r.Name, "@BufferScanMaxGB", StringComparison.OrdinalIgnoreCase)); })
                    .Select(i => (TSqlFragment)i.ThenStatement).ToList();
                foreach (var t in nodes.OfType<NamedTableReference>().Where(t => string.Equals(t.SchemaObject.BaseIdentifier.Value, "dm_os_buffer_descriptors", StringComparison.OrdinalIgnoreCase)))
                    reads.Add((t, gates.Any(g => Within(g, t))));
            }
            reads.Should().ContainSingle("the DMV enumerates every buffer-pool page; it is read once and both sections share the result");
            reads[0].Gated.Should().BeTrue("an ungated read takes minutes on a big-memory server");
        }

        // ---- Lane bundle-sp-triage-fixes-b (2026-10-26), members 4 and 2 ----

        /// <summary>Variables that hold text for the DBA's message tab, never SQL: a bracket there is decoration.</summary>
        internal static readonly Dictionary<string, string> MessageVariables = new(StringComparer.OrdinalIgnoreCase)
        {
            ["@CustomErrorText"] = "the per-step progress and error line, printed with RAISERROR severity 0",
            ["@ErrorMessage"] = "the 'Looping Database n of m: [name]' progress line",
            ["@ReadSkippedMsg"] = "the severity-0 notice that a per-database read was skipped",
        };

        private static readonly HashSet<string> NameFunctions = new(StringComparer.OrdinalIgnoreCase) { "OBJECT_NAME", "DB_NAME", "OBJECT_SCHEMA_NAME", "SCHEMA_NAME" };
        private static readonly HashSet<string> PassThroughFunctions = new(StringComparer.OrdinalIgnoreCase) { "ISNULL", "LTRIM", "RTRIM" };

        /// <summary>An operand that carries an object or database NAME: a column, a variable, a name function, or one of those
        /// under ISNULL/LTRIM/RTRIM/COALESCE. A CONVERT of a number or a REPLICATE bar is not a name.</summary>
        private static bool NameLike(ScalarExpression? e) => e switch
        {
            ColumnReferenceExpression c => c.ColumnType == ColumnType.Regular,
            VariableReference => true,
            FunctionCall f when NameFunctions.Contains(f.FunctionName.Value) => true,
            FunctionCall f when PassThroughFunctions.Contains(f.FunctionName.Value) && f.Parameters.Count > 0 => NameLike(f.Parameters[0]),
            CoalesceExpression c => c.Expressions.Any(NameLike),
            ParenthesisExpression p => NameLike(p.Expression),
            _ => false,
        };

        internal static void FlattenAdd(ScalarExpression e, List<ScalarExpression> acc)
        {
            if (e is BinaryExpression { BinaryExpressionType: BinaryExpressionType.Add } b) { FlattenAdd(b.FirstExpression, acc); FlattenAdd(b.SecondExpression, acc); }
            else acc.Add(e);
        }

        /// <summary>The maximal + chains of a tree (an Add that is not itself an operand of another Add), flattened in order.</summary>
        internal static List<(BinaryExpression Root, List<ScalarExpression> Ops)> AddChains(List<TSqlFragment> nodes)
        {
            var adds = nodes.OfType<BinaryExpression>().Where(b => b.BinaryExpressionType == BinaryExpressionType.Add).ToList();
            var operands = new HashSet<TSqlFragment>(ReferenceEqualityComparer.Instance);
            foreach (var b in adds) { operands.Add(b.FirstExpression); operands.Add(b.SecondExpression); }
            return adds.Where(b => !operands.Contains(b)).Select(b => { var l = new List<ScalarExpression>(); FlattenAdd(b, l); return (b, l); }).ToList();
        }

        /// <summary>'[' + name + ']' in a + chain: a literal ending in [, a NAME, a literal starting with ]. Chains assigned to a
        /// message variable are counted apart.</summary>
        private static void BracketHits(List<TSqlFragment> nodes, string where, List<string> offenders, ref int chains, ref int exempt)
        {
            var asg = Assignments(nodes);
            // The Section column of an output row is a LABEL the report shows, never text a DBA runs.
            var labels = new List<TSqlFragment>();
            foreach (var ins in nodes.OfType<InsertStatement>())
            {
                if (ins.InsertSpecification?.Target is not NamedTableReference t
                    || !string.Equals(t.SchemaObject?.BaseIdentifier?.Value, "#output_sqldba_org_sp_triage", StringComparison.OrdinalIgnoreCase)
                    || ins.InsertSpecification.InsertSource is not SelectInsertSource { Select: QuerySpecification q }) continue;
                var k = ins.InsertSpecification.Columns.ToList().FindIndex(c => string.Equals(c.MultiPartIdentifier.Identifiers[^1].Value, "Section", StringComparison.OrdinalIgnoreCase));
                if (k >= 0 && k < q.SelectElements.Count) labels.Add(q.SelectElements[k]);
            }
            foreach (var (root, ops) in AddChains(nodes))
            {
                chains++;
                for (var k = 1; k + 1 < ops.Count; k++)
                {
                    if (ops[k - 1] is not StringLiteral open || !open.Value.EndsWith("[", StringComparison.Ordinal)) continue;
                    if (ops[k + 1] is not StringLiteral close || !close.Value.StartsWith("]", StringComparison.Ordinal)) continue;
                    if (!NameLike(ops[k])) continue;
                    var target = asg.Where(a => Within(a.Expr, root)).Select(a => a.Target).FirstOrDefault();
                    if (target is not null && MessageVariables.ContainsKey(target)) { exempt++; continue; }
                    if (labels.Any(l => Within(l, root))) { exempt++; continue; }
                    offenders.Add($"{where} batch line {ops[k].StartLine}: '[' + {Text(ops[k])} + ']'" + (target is null ? "" : " in " + target));
                }
            }
        }

        private static string Text(TSqlFragment f) =>
            string.Concat(Enumerable.Range(f.FirstTokenIndex, f.LastTokenIndex - f.FirstTokenIndex + 1).Select(k => f.ScriptTokenStream[k].Text));

        private const string Placeholder = "sptl_ph";

        /// <summary>
        /// The text each executed variable is BUILT from, one assignment at a time: string literal values in order, every
        /// non-literal operand replaced by a placeholder identifier. Only assignments holding at least one literal.
        /// </summary>
        internal static List<(string Target, int Line, string Sql)> InnerTexts(List<TSqlFragment> nodes)
        {
            var asg = Assignments(nodes);
            var exec = ExecutedVariables(nodes, asg);
            var list = new List<(string, int, string)>();
            foreach (var (target, expr) in asg.Where(a => exec.Contains(a.Target)))
            {
                var ops = new List<ScalarExpression>();
                if (expr is ScalarExpression se) FlattenAdd(se, ops); else continue;
                if (!ops.Any(o => o is StringLiteral)) continue;
                list.Add((target, expr.StartLine, string.Concat(ops.Select(o => o is StringLiteral s ? s.Value : Placeholder))));
            }
            return list;
        }

        /// <summary>TRIPWIRE, not the guarantee: for an executed text that does not parse with the placeholder, a CHARACTER scan
        /// for '[' + identifier + ']'. Formatting can defeat it; the structural walk over the texts that parse is the guard.</summary>
        private static readonly System.Text.RegularExpressions.Regex InnerBracketTripwire =
            new(@"'\[\s*'\s*\+\s*[\w\.\[\]]+\s*\+\s*'\s*\]", System.Text.RegularExpressions.RegexOptions.Compiled);

        /// <summary>
        /// Invariant (member 4): every identifier in fix text sp_triage hands a DBA goes through QUOTENAME, so a name with ] or '
        /// gives text that runs. STRUCTURE, two levels: (a) the script's own tree: no + chain holds a literal ending in [, then a
        /// NAME (a column, a variable, OBJECT_NAME/DB_NAME/OBJECT_SCHEMA_NAME/SCHEMA_NAME, or one under ISNULL/LTRIM/RTRIM/COALESCE),
        /// then a literal starting with ]; chains assigned to a message variable (<see cref="MessageVariables"/>) and chains in
        /// the Section column of an output row (a label the report shows) are exempt and counted.
        /// (b) the dynamic SQL: each executed variable's text is rebuilt from its literal parts (non-literals as a placeholder
        /// identifier), parsed with TSql160Parser, and (a) applied to that tree. A text that does not parse is listed, counted and
        /// scanned by a character TRIPWIRE only. A name inside a string literal of the fix text (the quote- and %-doubling) is
        /// a third level this census does not parse: the lane's live run executes that text for a table named O'Brien]x.
        /// </summary>
        [Fact]
        public void Fix_text_brackets_every_identifier_with_QUOTENAME()
        {
            var offenders = new List<string>();
            int outerChains = 0, outerExempt = 0, innerChains = 0, innerExempt = 0, parsed = 0;
            var failed = new List<string>();
            foreach (var nodes in Trees())
            {
                BracketHits(nodes, "outer", offenders, ref outerChains, ref outerExempt);
                foreach (var (target, line, sql) in InnerTexts(nodes))
                {
                    var tree = new TSql160Parser(initialQuotedIdentifiers: true).Parse(new StringReader(sql), out var errors);
                    if (errors.Count > 0 || tree is null)
                    {
                        failed.Add($"{target} at batch line {line}: {(errors.Count > 0 ? errors[0].Message : "no tree")}");
                        foreach (System.Text.RegularExpressions.Match m in InnerBracketTripwire.Matches(sql))
                            offenders.Add($"inner (tripwire, unparsed) {target} at batch line {line}: {m.Value}");
                        continue;
                    }
                    parsed++;
                    var v = new AllNodes();
                    tree.Accept(v);
                    BracketHits(v.Nodes, $"inner {target} (built at batch line {line}),", offenders, ref innerChains, ref innerExempt);
                }
            }
            _out.WriteLine($"outer chains {outerChains} (message-variable exempt {outerExempt}); executed texts parsed {parsed}, inner chains {innerChains} (exempt {innerExempt}); unparsed {failed.Count}:");
            foreach (var f in failed) _out.WriteLine("  " + f);
            outerChains.Should().BeGreaterThan(100, "sp_triage concatenates text everywhere; finding few chains means the walk is blind");
            outerExempt.Should().BeGreaterThan(0, "the per-database progress lines carry '[' + @DatabaseName + ']'; finding none means the walk is blind");
            parsed.Should().BeGreaterThan(20, "most per-database dynamic SQL parses with the placeholder; finding few means the rebuild is broken");
            innerChains.Should().BeGreaterThan(0);
            offenders.Should().BeEmpty("'[' + name + ']' leaves a ] inside the name unescaped, so the DBA's fix text fails for that object; use QUOTENAME(name)");
        }

        /// <summary>
        /// Invariant (member 2): no string column is cut shorter than its output column by a CONVERT/CAST of a concatenation.
        /// STRUCTURE: every CONVERT or CAST to VARCHAR/NVARCHAR/CHAR/NCHAR(n), n under 4000, whose operand is a + chain holding a
        /// string literal, in the script's tree and in each executed text that parses (see the member 4 fact). The section 18
        /// Summary was CONVERT(NVARCHAR(40), 'Benefit:' + ...) into a 4000 column, and section 5's was CONVERT(NVARCHAR(500), ...).
        /// </summary>
        [Fact]
        public void No_string_concatenation_is_cut_shorter_than_its_output_column()
        {
            var converts = 0;
            var offenders = new List<string>();
            void Walk(List<TSqlFragment> nodes, string where)
            {
                foreach (var n in nodes)
                {
                    (DataTypeReference? type, ScalarExpression? operand) = n switch
                    {
                        ConvertCall c => (c.DataType, c.Parameter),
                        CastCall c => (c.DataType, c.Parameter),
                        _ => ((DataTypeReference?)null, (ScalarExpression?)null),
                    };
                    if (type is not ParameterizedDataTypeReference p || operand is null) continue;
                    converts++;
                    var name = p.Name?.BaseIdentifier?.Value ?? "";
                    if (!new[] { "varchar", "nvarchar", "char", "nchar" }.Contains(name, StringComparer.OrdinalIgnoreCase)) continue;
                    if (p.Parameters.Count == 0 || p.Parameters[0] is not IntegerLiteral len || !int.TryParse(len.Value, out var size) || size >= 4000) continue;
                    var ops = new List<ScalarExpression>();
                    FlattenAdd(operand, ops);
                    if (ops.Count > 1 && ops.Any(o => o is StringLiteral))
                        offenders.Add($"{where} batch line {n.StartLine}: {name}({size}) over a concatenation");
                }
            }
            foreach (var nodes in Trees())
            {
                Walk(nodes, "outer");
                foreach (var (target, line, sql) in InnerTexts(nodes))
                {
                    var tree = new TSql160Parser(initialQuotedIdentifiers: true).Parse(new StringReader(sql), out var errors);
                    if (errors.Count > 0 || tree is null) continue;
                    var v = new AllNodes();
                    tree.Accept(v);
                    Walk(v.Nodes, $"inner {target} (built at batch line {line})");
                }
            }
            converts.Should().BeGreaterThan(300, "sp_triage converts to strings hundreds of times; finding few means the walk is blind");
            offenders.Should().BeEmpty("a CONVERT/CAST to a short string over a concatenation silently cuts the row; use LEFT(<concatenation>, <column length>)");
        }
    }
}
