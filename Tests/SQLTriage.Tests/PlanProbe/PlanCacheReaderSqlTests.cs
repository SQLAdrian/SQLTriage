/* In the name of God, the Merciful, the Compassionate */
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Microsoft.SqlServer.TransactSql.ScriptDom;
using Cs = Microsoft.CodeAnalysis.CSharp.Syntax;
using CSharpSyntaxTree = Microsoft.CodeAnalysis.CSharp.CSharpSyntaxTree;
using RoslynNode = Microsoft.CodeAnalysis.SyntaxNode;
using SQLTriage.Data.Services;
using SQLTriage.Data.Services.PlanProbe;
using Xunit;
using Xunit.Abstractions;

namespace SQLTriage.Tests.PlanProbe;

/// <summary>
/// The plan-cache reader's batch (<see cref="PlanCacheReader"/>) read as a T-SQL SYNTAX TREE (ScriptDom TSql160Parser,
/// precedent CodeHotspotsMonitoringFilterTests), lane plan-warnings-per-query, invariants S1-I2 and S1-I4:
/// <list type="bullet">
/// <item>the monitoring flag is computed by the shared rule (<see cref="MonitoringStatementRule.IsMonitoring"/>: a CASE of
/// LIKEs over <c>st.stmt</c>) where the plan cache is read, and EVERY TOP query of BOTH working sets filters on
/// <c>is_monitoring = 0</c>;</item>
/// <item>every TOP is a literal no larger than <see cref="PlanCacheReader.StatementTop"/>;</item>
/// <item>no LIKE, CHARINDEX or PATINDEX touches anything but the statement text, and nothing casts a plan to xml.</item>
/// </list>
/// It reads structure, so formatting cannot fool it. It pins no count beyond "both working sets are present".
/// </summary>
public sealed class PlanCacheReaderSqlTests
{
    private readonly ITestOutputHelper _out;
    public PlanCacheReaderSqlTests(ITestOutputHelper output) => _out = output;

    private static TSqlFragment Parse(string sql)
    {
        var tree = new TSql160Parser(initialQuotedIdentifiers: true).Parse(new StringReader(sql), out var errors);
        Assert.True(errors.Count == 0, "the batch must parse: " + string.Join("; ", errors.Select(e => $"line {e.Line}: {e.Message}")));
        return tree;
    }

    private sealed class Collector<T> : TSqlFragmentVisitor where T : TSqlFragment
    {
        public readonly List<T> Found = new();
        public override void Visit(TSqlFragment node)
        {
            if (node is T t) Found.Add(t);
            base.Visit(node);
        }
    }

    private static List<T> All<T>(TSqlFragment tree) where T : TSqlFragment
    {
        var c = new Collector<T>();
        tree.Accept(c);
        return c.Found;
    }

    private static string Name(ColumnReferenceExpression c)
        => c.MultiPartIdentifier is null ? "" : string.Join(".", c.MultiPartIdentifier.Identifiers.Select(i => i.Value));

    private static bool ReadsTableVariable(QuerySpecification q) =>
        q.FromClause?.TableReferences.OfType<VariableTableReference>().Any(v => v.Variable.Name == "@r") == true;

    private static bool FiltersNonMonitoring(QuerySpecification q) =>
        q.WhereClause is not null && All<BooleanComparisonExpression>(q.WhereClause).Any(b =>
            b.ComparisonType == BooleanComparisonType.Equals
            && b.FirstExpression is ColumnReferenceExpression c && Name(c).EndsWith("is_monitoring")
            && b.SecondExpression is IntegerLiteral { Value: "0" });

    [Fact]
    public void Both_working_sets_rank_only_after_the_monitoring_rule_and_every_TOP_is_bounded()
    {
        var tree = Parse(PlanCacheReader.Sql);
        var tops = All<QuerySpecification>(tree).Where(q => q.TopRowFilter != null).ToList();
        Assert.NotEmpty(tops);

        foreach (var q in tops)
        {
            Assert.True(ReadsTableVariable(q), "every TOP reads the flagged rows (@r), never the DMV directly");
            Assert.True(FiltersNonMonitoring(q), $"a TOP query at line {q.StartLine} ranks without the monitoring filter");
            var lit = Assert.IsType<IntegerLiteral>(q.TopRowFilter!.Expression is ParenthesisExpression p ? p.Expression : q.TopRowFilter.Expression);
            Assert.InRange(int.Parse(lit.Value), 1, PlanCacheReader.StatementTop);
        }

        int TopOf(QuerySpecification q) =>
            int.Parse(((IntegerLiteral)(q.TopRowFilter!.Expression is ParenthesisExpression p ? p.Expression : q.TopRowFilter.Expression)).Value);
        string OrderOf(QuerySpecification q) =>
            Name((ColumnReferenceExpression)q.OrderByClause!.OrderByElements[0].Expression);

        // Working set A: the top statements by worker time. Working set B: the top N by four metrics (sp_Blitz 66).
        Assert.Contains(tops, q => TopOf(q) == PlanCacheReader.StatementTop && OrderOf(q).EndsWith("total_worker_time"));
        var b = tops.Where(q => TopOf(q) == PlanCacheReader.CursorTop).Select(OrderOf).Select(n => n.Split('.').Last()).ToHashSet();
        Assert.Equal(new HashSet<string> { "total_worker_time", "total_logical_reads", "execution_count", "total_elapsed_time" }, b);
        foreach (var q in tops) _out.WriteLine($"TOP ({TopOf(q)}) by {OrderOf(q)} filtered={FiltersNonMonitoring(q)}");
    }

    [Fact]
    public void The_cursor_set_leaves_out_every_batch_with_a_monitoring_statement()
    {
        // Working set B reads whole plans: a batch with ANY monitoring statement is a monitoring batch (live 2026-10-14 06:44,
        // OLD2017: SQLTriage's own batch and Redgate's were named as client cursors without this).
        var tree = Parse(PlanCacheReader.Sql);
        var setB = All<QuerySpecification>(tree).Where(q => q.TopRowFilter != null
            && q.TopRowFilter.Expression is ParenthesisExpression { Expression: IntegerLiteral { Value: var v } }
            && int.Parse(v) == PlanCacheReader.CursorTop).ToList();
        Assert.Equal(4, setB.Count);
        foreach (var q in setB)
        {
            var notExists = All<BooleanNotExpression>(q.WhereClause!).Select(n => n.Expression).OfType<ExistsPredicate>()
                .Concat(All<BooleanNotExpression>(q.WhereClause!).Select(n => n.Expression).OfType<BooleanParenthesisExpression>()
                    .Select(p => p.Expression).OfType<ExistsPredicate>()).ToList();
            var sub = Assert.Single(notExists).Subquery.QueryExpression as QuerySpecification;
            Assert.NotNull(sub);
            Assert.True(ReadsTableVariable(sub!), "the batch test reads the flagged rows (@r)");
            var cmps = All<BooleanComparisonExpression>(sub!.WhereClause!).ToList();
            Assert.Contains(cmps, b => b.FirstExpression is ColumnReferenceExpression c && Name(c).EndsWith("is_monitoring")
                                       && b.SecondExpression is IntegerLiteral { Value: "1" });
            Assert.Contains(cmps, b => b.FirstExpression is ColumnReferenceExpression a && Name(a).EndsWith("plan_handle")
                                       && b.SecondExpression is ColumnReferenceExpression c2 && Name(c2).EndsWith("plan_handle"));
        }
    }

    [Fact]
    public void The_flag_is_the_shared_rule_over_the_cut_statement_where_the_cache_is_read()
    {
        var tree = Parse(PlanCacheReader.Sql);
        var dmvReads = All<QuerySpecification>(tree)
            .Where(q => q.FromClause != null && All<NamedTableReference>(q.FromClause).Any(t =>
                t.SchemaObject.SchemaIdentifier?.Value == "sys" && t.SchemaObject.BaseIdentifier.Value == "dm_exec_query_stats"))
            .ToList();
        var read = Assert.Single(dmvReads);   // the plan cache's statement list is scanned ONCE

        var cases = All<SearchedCaseExpression>(read);
        var flag = Assert.Single(cases);
        var likes = All<LikePredicate>(flag);
        Assert.Equal(
            new[] { MonitoringStatementRule.SysTerm, MonitoringStatementRule.MarkerTerm }.OrderBy(x => x),
            likes.Select(l => ((StringLiteral)l.SecondExpression).Value).OrderBy(x => x));
        Assert.All(likes, l => Assert.Equal("st.stmt", Name((ColumnReferenceExpression)l.FirstExpression)));
    }

    [Fact]
    public void No_plan_text_is_searched_or_cast_in_SQL()
    {
        var tree = Parse(PlanCacheReader.Sql);
        Assert.All(All<LikePredicate>(tree), l => Assert.Equal("st.stmt", Name((ColumnReferenceExpression)l.FirstExpression)));

        var calls = All<FunctionCall>(tree).Select(f => f.FunctionName.Value.ToUpperInvariant()).ToList();
        Assert.DoesNotContain("CHARINDEX", calls);
        Assert.DoesNotContain("PATINDEX", calls);

        // query_plan reaches only DATALENGTH (the cap) and the CASE that withholds an over-cap plan.
        foreach (var f in All<FunctionCall>(tree))
            if (f.Parameters.OfType<ColumnReferenceExpression>().Any(c => Name(c).EndsWith("query_plan")))
                Assert.Equal("DATALENGTH", f.FunctionName.Value.ToUpperInvariant());

        Assert.DoesNotContain(All<CastCall>(tree), c => c.DataType.Name.BaseIdentifier.Value.Equals("xml", System.StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(All<TryCastCall>(tree), c => c.DataType.Name.BaseIdentifier.Value.Equals("xml", System.StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(All<ConvertCall>(tree), c => c.DataType.Name.BaseIdentifier.Value.Equals("xml", System.StringComparison.OrdinalIgnoreCase));
    }

    // ───────── no memory grant where plan text is read (lane bundle-our-own-footprint-on-the-client-s-server, I1) ─────────

    /// <summary>The plan sources of invariant I1: a statement that names one reads plan content.</summary>
    private static readonly HashSet<string> PlanSources = new(System.StringComparer.OrdinalIgnoreCase)
    {
        "dm_exec_text_query_plan", "dm_exec_query_plan", "dm_exec_query_plan_stats", "dm_exec_query_statistics_xml",
    };

    private static bool ReadsPlanSource(TSqlFragment f) =>
        All<SchemaObjectFunctionTableReference>(f).Any(t => PlanSources.Contains(t.SchemaObject.BaseIdentifier.Value))
        || All<NamedTableReference>(f).Any(t => PlanSources.Contains(t.SchemaObject.BaseIdentifier.Value));

    /// <summary>Each table variable declared in the batch whose PRIMARY KEY is ONE column: its name (no @) -> that column.</summary>
    private static Dictionary<string, string> SingleColumnKeys(TSqlFragment tree)
    {
        var keys = new Dictionary<string, string>(System.StringComparer.OrdinalIgnoreCase);
        foreach (var d in All<DeclareTableVariableBody>(tree))
        {
            var pk = d.Definition.ColumnDefinitions
                .Where(c => c.Constraints.OfType<UniqueConstraintDefinition>().Any(u => u.IsPrimaryKey))
                .Select(c => c.ColumnIdentifier.Value)
                .Concat(d.Definition.TableConstraints.OfType<UniqueConstraintDefinition>().Where(u => u.IsPrimaryKey)
                    .SelectMany(u => u.Columns.Select(c => c.Column.MultiPartIdentifier.Identifiers.Last().Value)))
                .ToList();
            if (pk.Count == 1) keys[d.VariableName.Value.TrimStart('@')] = pk[0];
        }
        return keys;
    }

    /// <summary>
    /// Census (f), invariant I1 (rulings C1-05, C2-12): every statement of the reader's batch that reads a plan source holds
    /// no DISTINCT, no GROUP BY, no UNION without ALL, no window and no TOP, at any depth, and its only ORDER BY is ONE
    /// column that is the single-column PRIMARY KEY of a table variable declared in the same batch (the rank key: rows come
    /// back in clustered-key order, with no Sort). Those are the operators that ask for a memory grant beside plan text; a
    /// grant can queue on RESOURCE_SEMAPHORE under memory pressure (measured 2026-10-16, OLD2017: 69.6 s and 79.7 s).
    /// <para><b>A TRIPWIRE, not the guarantee:</b> it reads the SYNTAX for the clauses that usually mean a sort or a hash; it
    /// cannot see a sort, hash or spool the optimizer adds on its own. The guarantee is the lane's D1 showplan proof (meta
    /// evidence of lane bundle-our-own-footprint-on-the-client-s-server, d1_showplan.py: GrantedMemory 0 and no Sort on both
    /// plan-text statements, NEW2022 2026-11-25).</para>
    /// </summary>
    [Fact]
    public void Every_statement_that_reads_plan_text_sorts_nothing_and_orders_only_by_a_table_variable_key()
    {
        var tree = Parse(PlanCacheReader.Sql);
        var keys = SingleColumnKeys(tree);
        var reads = All<TSqlStatement>(tree)
            .Where(s => s is not (BeginEndBlockStatement or IfStatement or TryCatchStatement or WhileStatement) && ReadsPlanSource(s))
            .ToList();
        Assert.True(reads.Count >= 2, $"both working sets read plan text; found {reads.Count} statement(s)");

        foreach (var s in reads)
        {
            var at = $"the plan-text statement at line {s.StartLine}";
            Assert.False(All<QuerySpecification>(s).Any(q => q.UniqueRowFilter == UniqueRowFilter.Distinct), $"{at} holds a DISTINCT");
            Assert.False(All<GroupByClause>(s).Any(), $"{at} holds a GROUP BY");
            Assert.False(All<BinaryQueryExpression>(s).Any(b => b.BinaryQueryExpressionType == BinaryQueryExpressionType.Union && !b.All),
                $"{at} holds a UNION without ALL");
            Assert.False(All<OverClause>(s).Any(), $"{at} holds a window (OVER)");
            Assert.False(All<TopRowFilter>(s).Any(), $"{at} holds a TOP");
            var orders = All<OrderByClause>(s);
            Assert.True(orders.Count <= 1, $"{at} holds {orders.Count} ORDER BY clauses");
            if (orders.Count == 0) continue;
            var element = Assert.Single(orders[0].OrderByElements);
            var col = Assert.IsType<ColumnReferenceExpression>(element.Expression);
            var ids = col.MultiPartIdentifier.Identifiers;
            Assert.True(ids.Count == 2, $"{at} orders by {Name(col)}, not alias.column");
            var tableVar = All<VariableTableReference>(s).SingleOrDefault(v => v.Alias?.Value == ids[0].Value);
            Assert.True(tableVar != null, $"{at} orders by {Name(col)}, whose alias is not a table variable it reads");
            Assert.True(keys.TryGetValue(tableVar!.Variable.Name.TrimStart('@'), out var key) && key == ids[1].Value,
                $"{at} orders by {Name(col)}, which is not the PRIMARY KEY of {tableVar.Variable.Name}");
            _out.WriteLine($"{at}: ORDER BY {Name(col)} (key of {tableVar.Variable.Name})");
        }
    }

    private static string Text(ScalarExpression e) => e switch
    {
        ColumnReferenceExpression c => c.MultiPartIdentifier.Identifiers.Last().Value,
        FunctionCall f => f.FunctionName.Value.ToUpperInvariant() + "(" + string.Join(", ", f.Parameters.Select(Text)) + ")",
        _ => e.GetType().Name,
    };

    /// <summary>T4-2 / T4-5 (C2-12): each working set's rank key orders worst CPU first, ties by plan handle (set A then by
    /// statement offset), so the plan-text statements stream plans in the order the total cap (PlanBudget) expects.</summary>
    [Fact]
    public void The_rank_key_orders_worst_CPU_first_with_a_stable_tie_break()
    {
        var tree = Parse(PlanCacheReader.Sql);
        string RankOrder(string tableVar)
        {
            var insert = All<InsertStatement>(tree).Single(i => i.InsertSpecification.Target is VariableTableReference v && v.Variable.Name == tableVar);
            var over = Assert.Single(All<OverClause>(insert));
            return string.Join(", ", over.OrderByClause.OrderByElements.Select(o =>
                Text(o.Expression) + (o.SortOrder == Microsoft.SqlServer.TransactSql.ScriptDom.SortOrder.Descending ? " DESC" : "")));
        }
        Assert.Equal("total_worker_time DESC, plan_handle, sso", RankOrder("@a"));
        Assert.Equal("MAX(total_worker_time) DESC, plan_handle", RankOrder("@b"));
    }

    /// <summary>T4-4: plans past the 32 MB total cap are gaps in the order the stream brings them (worst CPU first, the rank
    /// key), so the cheapest plans are the ones left out, as before the split.</summary>
    [Fact]
    public void Plans_past_the_total_cap_are_gaps_in_stream_order()
    {
        var xml = File.ReadAllText(Path.Combine(System.AppContext.BaseDirectory, "Fixtures", "PlanProbe", "P06.sqlplan"));
        var budget = new PlanCacheReader.PlanBudget();
        long perPlan = PlanCacheReader.MaxPlanBytes;   // each plan reports the per-plan cap as its size
        var fits = (int)(PlanCacheReader.MaxTotalPlanBytes / perPlan);
        var results = Enumerable.Range(0, fits + 2).Select(_ => budget.Parse(perPlan, xml)).ToList();
        Assert.All(results.Take(fits), r => { Assert.NotNull(r.Findings); Assert.Null(r.Gap); });
        Assert.All(results.Skip(fits), r => { Assert.Null(r.Findings); Assert.Equal("past the 32 MB total cap", r.Gap); });
    }

    /// <summary>
    /// Brief row W1 (gate finding R1): a working-set-B plan SQL Server still holds but returned no whole-batch plan for (the
    /// batch's <c>no_whole_plan</c> flag) is the gap <see cref="PlanCacheReader.NoWholeBatchPlanGap"/>; a NULL plan without
    /// the flag is still "no plan in the cache"; a plan that came back is parsed whatever the flag (the flag is only ever 1 when
    /// the plan is NULL). And the set-B plan-text statement projects that flag from <c>sys.dm_exec_cached_plans</c> with no plan
    /// content (a TRIPWIRE on the syntax; the grant guarantee is D1, fix round 1: GrantedMemory 0 on both rigs).
    /// </summary>
    [Fact]
    public void A_cached_plan_with_no_whole_batch_plan_is_its_own_gap()
    {
        var budget = new PlanCacheReader.PlanBudget();
        var cached = budget.ParseWhole(null, null, cachedWithNoWholePlan: true);
        Assert.Null(cached.Findings);
        Assert.Equal(PlanCacheReader.NoWholeBatchPlanGap, cached.Gap);
        var gone = budget.ParseWhole(null, null, cachedWithNoWholePlan: false);
        Assert.Null(gone.Findings);
        Assert.Equal("no plan in the cache for this statement", gone.Gap);
        var xml = File.ReadAllText(Path.Combine(System.AppContext.BaseDirectory, "Fixtures", "PlanProbe", "P06.sqlplan"));
        var parsed = budget.ParseWhole(xml.Length * 2L, xml, cachedWithNoWholePlan: false);
        Assert.NotNull(parsed.Findings);
        Assert.Null(parsed.Gap);

        var tree = Parse(PlanCacheReader.Sql);
        var setB = All<SelectStatement>(tree).Single(s => ReadsPlanSource(s)
            && All<VariableTableReference>(s).Any(v => v.Variable.Name == "@b"));
        var flag = ((QuerySpecification)setB.QueryExpression).SelectElements.OfType<SelectScalarExpression>()
            .Single(e => e.ColumnName?.Value == "no_whole_plan");
        var exists = Assert.Single(All<ExistsPredicate>(flag));
        Assert.Contains(All<NamedTableReference>(exists), t => t.SchemaObject.BaseIdentifier.Value == "dm_exec_cached_plans");
        Assert.Contains(All<BooleanIsNullExpression>(flag), n => !n.IsNot && n.Expression is ColumnReferenceExpression c && Name(c) == "p.query_plan");
    }

    /// <summary>
    /// Re-check finding N1 (lane bundle-our-own-footprint-on-the-client-s-server, part 1b): the set-B reader hands
    /// <c>PlanBudget.ParseWhole</c> the batch's <c>no_whole_plan</c> flag from the ordinal the SQL puts it at. Both halves read
    /// STRUCTURE: (i) ScriptDom over <see cref="PlanCacheReader.Sql"/>: the set-B plan-text SELECT's select element at index 8
    /// is aliased <c>no_whole_plan</c>; (ii) Roslyn over <c>Data/Services/PlanProbe/PlanCacheReader.cs</c>: the one call to
    /// <c>ParseWhole</c>, inside a read loop, passes as its flag an expression that reads that same ordinal from the method's
    /// data reader (GetInt32, GetBoolean, IsDBNull and the like, or the indexer, with the literal 8 or a const of 8), never a
    /// constant. Without (ii) the read site could drop the flag and every other test stayed green: the re-check gate's mutant
    /// G1 (the read replaced by <c>false</c>) proved that gap, and this test is red under G1.
    /// </summary>
    [Fact]
    public void The_set_B_reader_passes_the_no_whole_plan_column_to_ParseWhole()
    {
        const int flagOrdinal = 8;

        // (i) the SQL side: the set-B SELECT projects no_whole_plan at ordinal 8.
        var tree = Parse(PlanCacheReader.Sql);
        var setB = All<SelectStatement>(tree).Single(s => ReadsPlanSource(s)
            && All<VariableTableReference>(s).Any(v => v.Variable.Name == "@b"));
        var elements = ((QuerySpecification)setB.QueryExpression).SelectElements;
        Assert.True(elements.Count > flagOrdinal, $"the set-B SELECT has {elements.Count} columns");
        var column = Assert.IsType<SelectScalarExpression>(elements[flagOrdinal]);
        Assert.Equal("no_whole_plan", column.ColumnName?.Value);

        // (ii) the C# side: the ParseWhole call reads ordinal 8 from the reader for its flag.
        var path = Path.Combine(RawPassedScan.RepoRoot().FullName, "Data", "Services", "PlanProbe", "PlanCacheReader.cs");
        var root = CSharpSyntaxTree.ParseText(File.ReadAllText(path)).GetRoot();
        var call = Assert.Single(root.DescendantNodes().OfType<Cs.InvocationExpressionSyntax>()
            .Where(i => i.Expression is Cs.MemberAccessExpressionSyntax m && m.Name.Identifier.ValueText == "ParseWhole"));
        Assert.True(call.Ancestors().OfType<Cs.WhileStatementSyntax>().Any(), "ParseWhole is called inside the set-B read loop");
        var method = call.Ancestors().OfType<Cs.MethodDeclarationSyntax>().First();
        var readers = method.ParameterList.Parameters
            .Where(p => p.Type?.ToString() is "SqlDataReader" or "DbDataReader" or "IDataReader")
            .Select(p => p.Identifier.ValueText)
            .ToHashSet();
        Assert.True(readers.Count == 1, $"{method.Identifier.ValueText} takes one data reader; found {readers.Count}");

        var args = call.ArgumentList.Arguments;
        var flagArg = args.FirstOrDefault(a => a.NameColon?.Name.Identifier.ValueText == "cachedWithNoWholePlan")
                      ?? (args.Count >= 3 ? args[2] : null);
        Assert.NotNull(flagArg);
        var expr = flagArg!.Expression;
        Assert.False(expr is Cs.LiteralExpressionSyntax, $"ParseWhole's flag is the constant `{expr}`, not a read of the row");
        Assert.True(expr.DescendantNodesAndSelf().Any(n => ReadsOrdinal(n, readers, flagOrdinal, root)),
            $"ParseWhole's flag `{expr}` reads no column {flagOrdinal} (no_whole_plan) from the reader");
        _out.WriteLine($"set-B column {flagOrdinal} = no_whole_plan; ParseWhole flag = {expr}");
    }

    private static readonly HashSet<string> ReaderGetters = new(System.StringComparer.Ordinal)
    {
        "GetInt32", "GetInt16", "GetInt64", "GetByte", "GetBoolean", "GetValue", "GetFieldValue", "GetFieldValueAsync",
        "IsDBNull", "IsDBNullAsync",
    };

    /// <summary>True when <paramref name="n"/> reads column <paramref name="ordinal"/> from one of <paramref name="readers"/>:
    /// a getter call or the indexer, its first argument the literal ordinal or a const declared in the file with that value.</summary>
    private static bool ReadsOrdinal(RoslynNode n, HashSet<string> readers, int ordinal, RoslynNode root)
    {
        if (n is Cs.InvocationExpressionSyntax inv && inv.Expression is Cs.MemberAccessExpressionSyntax m
            && ReaderGetters.Contains(m.Name.Identifier.ValueText))
            return m.Expression is Cs.IdentifierNameSyntax id && readers.Contains(id.Identifier.ValueText)
                   && inv.ArgumentList.Arguments.Count >= 1 && IsOrdinal(inv.ArgumentList.Arguments[0].Expression, ordinal, root);
        if (n is Cs.ElementAccessExpressionSyntax ea)
            return ea.Expression is Cs.IdentifierNameSyntax rid && readers.Contains(rid.Identifier.ValueText)
                   && ea.ArgumentList.Arguments.Count == 1 && IsOrdinal(ea.ArgumentList.Arguments[0].Expression, ordinal, root);
        return false;
    }

    private static bool IsOrdinal(Cs.ExpressionSyntax e, int ordinal, RoslynNode root)
    {
        if (e is Cs.LiteralExpressionSyntax lit) return lit.Token.Value is int v && v == ordinal;
        string? name = e is Cs.IdentifierNameSyntax id ? id.Identifier.ValueText
                     : e is Cs.MemberAccessExpressionSyntax ma ? ma.Name.Identifier.ValueText : null;
        if (name is null) return false;
        return root.DescendantNodes().OfType<Cs.VariableDeclaratorSyntax>().Any(d =>
            d.Identifier.ValueText == name
            && (d.Parent?.Parent is Cs.FieldDeclarationSyntax f && f.Modifiers.Any(t => t.Text == "const")
                || d.Parent?.Parent is Cs.LocalDeclarationStatementSyntax l && l.IsConst)
            && d.Initializer?.Value is Cs.LiteralExpressionSyntax c && c.Token.Value is int cv && cv == ordinal);
    }

    /// <summary>sha256 (UTF-8, no BOM, lowercase hex) of the RUNTIME value of <see cref="PlanCacheReader.Sql"/>, measured
    /// 2026-11-25 on dev 4b42091f (6,433 bytes, 108 CRLF line ends, no bare LF).</summary>
    internal const string ReaderSqlSha256 = "ce266b312868fba3ae3c7607d274eb769b0bdf5004da6b6f156dabef557ad6db";

    /// <summary>When set to a path, <see cref="Reader_sql_sha_is_pinned_for_the_corpus_cost_census"/> ALSO writes the runtime
    /// value of <see cref="PlanCacheReader.Sql"/> there (UTF-8, no BOM). Unset or blank, it writes nothing.</summary>
    internal const string DumpReaderSqlVariable = "SQLT_DUMP_READER_SQL";

    /// <summary>
    /// C2-09 / C2-09a (lane bundle-our-own-footprint-on-the-client-s-server, rest part 3): the corpus cost census
    /// (<c>corpus-v2/tools/cost_census.ps1</c>) measures this reader's batch, as row PLAN-PROBE-READER, from a COPY
    /// (<c>corpus-v2/tools/cost_census_reader.sql</c>) whose header names the landed dev SHA and this sha256. The pin is over the
    /// RUNTIME value (the literal with <c>Rows</c>, <c>TopBy</c> and every constant folded in: what <see cref="PlanCacheReader.ReadAsync"/>
    /// sends after the session-safety prefix), so a change to any of them goes red here until the corpus copy and its budget
    /// row follow. The verbatim strings carry the checkout's line ends: CRLF under core.autocrlf=true, which this box uses (we
    /// believe the windows-latest CI runner does too); a tree checked out with LF compiles a different value and goes red.
    /// When <see cref="DumpReaderSqlVariable"/> names a path the test also writes the runtime value there, BEFORE it asserts,
    /// so a red run still dumps: that file is the only source of the corpus copy (C2-09b <c>reader_copy.py</c>). The read
    /// arms nothing (registered in <c>LiveHarnessArmingIlCensusTests.NonArmingEnvironmentReads</c>): the pin is asserted
    /// either way.
    /// </summary>
    [Fact]
    public void Reader_sql_sha_is_pinned_for_the_corpus_cost_census()
    {
        var bytes = new System.Text.UTF8Encoding(encoderShouldEmitUTF8Identifier: false).GetBytes(PlanCacheReader.Sql);
        var dump = System.Environment.GetEnvironmentVariable(DumpReaderSqlVariable);
        if (!string.IsNullOrWhiteSpace(dump))
        {
            File.WriteAllBytes(dump, bytes);
            _out.WriteLine($"{DumpReaderSqlVariable}: wrote {bytes.Length} bytes to {dump}");
        }
        var hex = System.Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(bytes)).ToLowerInvariant();
        _out.WriteLine($"PlanCacheReader.Sql sha256 {hex} ({bytes.Length} bytes)");
        Assert.True(hex == ReaderSqlSha256,
            $"PlanCacheReader.Sql sha256 is {hex}, pinned {ReaderSqlSha256}: update the corpus cost-census reader copy and its "
            + "PLAN-PROBE-READER budget row (C2-09: dump the new value with " + DumpReaderSqlVariable + "=<path>), then this pin.");
    }
}
