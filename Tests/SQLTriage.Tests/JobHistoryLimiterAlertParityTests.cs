/* In the name of God, the Merciful, the Compassionate */

// ── JobHistoryLimiterAlertParityTests (lane bundle-sp-triage-and-alerts, 2026-11-25; member
//    agent-job-history-limiter-background-alert, brief section 5 with rulings C1-01, C1-04, C1-05, C1-06, C1-21, C2-09,
//    C2-13 and C2-14) ──
//
// THE INVARIANT. The alert agent_job_history_limiter_long and the Pain Now limiter item judge the same thing with the same
// predicate, thresholds and words: the limiter request is st.dbid = DB_ID(N'msdb') AND st.objectid =
// OBJECT_ID(N'msdb.dbo.sp_jobhistory_row_limiter') AND r.session_id <> @@SPID (PainNowSampler.Batch); the value is the longer
// of its elapsed time and its longest waiter's wait, in seconds; Warning at PainNowAnalyzer.LimiterWarningSeconds, Critical
// at LimiterCriticalSeconds; the advice is PainNowAnalyzer.LimiterDoNotKill. The one known difference (C1-05): the panel
// fires at >= 30 s and the alert at > 30 s (AlertEvaluationService.IsThresholdBreached is strict); they differ only at
// exactly 30.000 s. Every shape the panel reports as not visible or not proved is a THROW in the alert, never a silent
// no-reading (C1-06, C2-13).
//
// STRUCTURE: both texts are parsed with ScriptDom; the predicates are compared as generated script text. Fresh installs
// only (Adrian 2026-11-19; AlertDefinitionMigrator never adds an alert on upgrade): row 10 proves it on an installed file
// without the alert.
//
// K4 (lane antigravity-waves-1-7-land, 2026-12-01, S3-06): no query reads sys.dm_exec_requests once per limiter row. The
// alert reads the limiter's waiters from ONE grouped derived table (GROUP BY blocking_session_id) joined once (LEFT JOIN
// ... ON w.blocking_session_id = r.session_id), never a correlated OUTER APPLY or scalar subquery. GroupedWaiterJoin holds
// that shape from the syntax tree. AlertSubjectResolver.JobHistoryLimiterSql is the alert's twin and takes the same shape
// in stage A2 of that lane: The_subject_resolver_reads_the_limiters_waiters_by_the_same_grouped_join_as_the_alert is RED
// until A2 converts the resolver.

using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;
using System.Threading.Tasks;
using Microsoft.SqlServer.TransactSql.ScriptDom;
using SQLTriage.Data;
using SQLTriage.Data.Models;
using SQLTriage.Data.Services;
using Xunit;

namespace SQLTriage.Tests;

public sealed class JobHistoryLimiterAlertParityTests
{
    private const string Id = "agent_job_history_limiter_long";
    private const string LimiterProc = "msdb.dbo.sp_jobhistory_row_limiter";

    /// <summary>The sampler's limiter @err messages and the alert THROW number that reports each one (C2-13).</summary>
    private static readonly IReadOnlyDictionary<string, int> ErrToThrow = new Dictionary<string, int>(StringComparer.Ordinal)
    {
        ["not visible to this login: needs VIEW SERVER STATE"] = 50005,
        ["not proved on Azure SQL Managed Instance"] = 50009,
        ["not proved on SQL Server on Linux"] = 50010,
        ["msdb.dbo.sp_jobhistory_row_limiter is not visible to this login"] = 50011,
        ["not proved on this engine edition"] = 50012,
    };

    private static AlertDefinition Alert() =>
        AlertQueryCensusSource.Shipped().Single(a => string.Equals(a.Id, Id, StringComparison.Ordinal));

    private static TSqlFragment Parse(string sql, string what)
    {
        var script = AlertQueryCensusSource.Parse(sql, out var errors);
        Assert.True(script != null && errors.Count == 0, $"{what} does not parse: {AlertQueryCensusSource.DescribeParseErrors(errors)}");
        return script!;
    }

    private static string Script(TSqlFragment f)
    {
        new Sql160ScriptGenerator().GenerateScript(f, out var text);
        return text;
    }

    private sealed class All<T> : TSqlFragmentVisitor where T : TSqlFragment
    {
        public readonly List<T> Items = new();
        public override void Visit(TSqlFragment node)
        {
            if (node is T t) Items.Add(t);
            base.Visit(node);
        }
    }

    private static List<T> Find<T>(TSqlFragment f) where T : TSqlFragment
    {
        var v = new All<T>();
        f.Accept(v);
        return v.Items;
    }

    /// <summary>The WHERE of the one query that matches a request by st.objectid = OBJECT_ID(N'msdb.dbo.sp_jobhistory_row_limiter').</summary>
    private static string LimiterPredicate(TSqlFragment script, string what) =>
        Script(LimiterQuery(script, what).WhereClause.SearchCondition);

    /// <summary>The one query that matches a request by st.objectid = OBJECT_ID(N'msdb.dbo.sp_jobhistory_row_limiter').</summary>
    private static QuerySpecification LimiterQuery(TSqlFragment script, string what)
    {
        var matches = Find<QuerySpecification>(script).Where(q => q.WhereClause?.SearchCondition is { } c
            && Find<BooleanComparisonExpression>(c).Any(b => b.SecondExpression is FunctionCall { FunctionName.Value: var fn } call
                && string.Equals(fn, "OBJECT_ID", StringComparison.OrdinalIgnoreCase)
                && call.Parameters.Count == 1 && call.Parameters[0] is StringLiteral { Value: LimiterProc })).ToList();
        Assert.True(matches.Count == 1, $"{what}: {matches.Count} queries match a request to {LimiterProc}, not 1");
        return matches[0];
    }

    private static ScalarExpression Unwrap(ScalarExpression e)
    {
        while (e is ParenthesisExpression p) e = p.Expression;
        return e;
    }

    private static bool IsMax(ScalarExpression e) =>
        Unwrap(e) is FunctionCall { FunctionName.Value: var fn } && string.Equals(fn, "MAX", StringComparison.OrdinalIgnoreCase);

    private static bool IsExecRequests(TableReference t) =>
        t is NamedTableReference { SchemaObject: { SchemaIdentifier: { Value: var schema }, BaseIdentifier: { Value: var name } } }
        && string.Equals(schema, "sys", StringComparison.OrdinalIgnoreCase)
        && string.Equals(name, "dm_exec_requests", StringComparison.OrdinalIgnoreCase);

    /// <summary>The column a reference names, without its table alias ("" when the expression is not a column).</summary>
    private static string ColumnOf(ScalarExpression e) =>
        Unwrap(e) is ColumnReferenceExpression { MultiPartIdentifier: { Count: > 0 } m } ? m.Identifiers.Last().Value : "";

    private static List<SelectScalarExpression> MaxColumns(QuerySpecification q) =>
        q.SelectElements.OfType<SelectScalarExpression>().Where(s => IsMax(s.Expression)).ToList();

    /// <summary>What a longest-waiter query measures, free of aliases: MAX(CAST(column AS type)) over its one table,
    /// which must be sys.dm_exec_requests. The alert, the sampler and the resolver must agree on it.</summary>
    private static string LongestWaiterMeasure(QuerySpecification q, string what)
    {
        var max = MaxColumns(q);
        Assert.True(max.Count == 1, $"{what} selects {max.Count} MAX values, not 1");
        var call = (FunctionCall)Unwrap(max[0].Expression);
        Assert.True(call.Parameters.Count == 1, $"{what}: MAX takes {call.Parameters.Count} arguments, not 1");
        var cast = Assert.IsType<CastCall>(Unwrap(call.Parameters[0]));
        var type = Assert.IsType<SqlDataTypeReference>(cast.DataType);
        Assert.True(q.FromClause is { TableReferences: { Count: 1 } tables } && IsExecRequests(tables[0]),
            $"{what} does not read sys.dm_exec_requests alone");
        return $"MAX(CAST({ColumnOf(cast.Parameter)} AS {type.SqlDataTypeOption})) FROM sys.dm_exec_requests";
    }

    /// <summary>
    /// The K4 shape, read from the syntax tree: the limiter query reads its waiters from exactly ONE derived table over
    /// sys.dm_exec_requests, grouped by blocking_session_id, naming no outer row, LEFT JOINed once ON
    /// [derived].blocking_session_id = r.session_id. No APPLY over a derived table and no scalar subquery over
    /// sys.dm_exec_requests (each of those reads the DMV once per limiter row). Returns the derived table.
    /// </summary>
    private static QueryDerivedTable GroupedWaiterJoin(QuerySpecification limiter, string what)
    {
        var applies = Find<UnqualifiedJoin>(limiter.FromClause).Where(j => j.SecondTableReference is QueryDerivedTable).ToList();
        Assert.True(applies.Count == 0, $"{what}: {applies.Count} APPLY over a derived table, not 0: that reads "
            + "sys.dm_exec_requests once per limiter row (K4); join one grouped derived table instead");
        var scalar = Find<ScalarSubquery>(limiter).Where(s => Find<NamedTableReference>(s).Any(IsExecRequests)).ToList();
        Assert.True(scalar.Count == 0, $"{what}: {scalar.Count} scalar subqueries over sys.dm_exec_requests, not 0 (K4)");

        var joins = Find<QualifiedJoin>(limiter.FromClause).Where(j => j.SecondTableReference is QueryDerivedTable).ToList();
        Assert.True(joins.Count == 1, $"{what}: {joins.Count} joins to a derived table, not 1");
        var join = joins[0];
        Assert.Equal(QualifiedJoinType.LeftOuter, join.QualifiedJoinType);
        var derived = (QueryDerivedTable)join.SecondTableReference;
        var q = Assert.IsType<QuerySpecification>(derived.QueryExpression);
        Assert.True(q.FromClause is { TableReferences: { Count: 1 } tables } && IsExecRequests(tables[0]),
            $"{what}: the joined derived table does not read sys.dm_exec_requests alone");

        var groups = q.GroupByClause?.GroupingSpecifications;
        Assert.True(groups is { Count: 1 } && groups[0] is ExpressionGroupingSpecification g
                && string.Equals(ColumnOf(g.Expression), "blocking_session_id", StringComparison.OrdinalIgnoreCase),
            $"{what}: the joined derived table is not grouped by blocking_session_id alone");

        // It names no outer row: every qualified column inside it is its own table's.
        var own = ((NamedTableReference)q.FromClause!.TableReferences[0]).Alias?.Value;
        foreach (var c in Find<ColumnReferenceExpression>(q))
            if (c.MultiPartIdentifier is { Count: > 1 } m)
                Assert.True(string.Equals(own, m.Identifiers[0].Value, StringComparison.OrdinalIgnoreCase),
                    $"{what}: the joined derived table names {Script(c)}, a row outside it (correlated)");

        var on = Assert.IsType<BooleanComparisonExpression>(join.SearchCondition);
        Assert.Equal(BooleanComparisonType.Equals, on.ComparisonType);
        var sides = new[] { Script(Unwrap(on.FirstExpression)), Script(Unwrap(on.SecondExpression)) };
        Assert.Contains(derived.Alias.Value + ".blocking_session_id", sides);
        Assert.Contains("r.session_id", sides);
        return derived;
    }

    [Fact]
    public void The_alert_and_the_sampler_match_the_limiter_request_by_the_same_predicate()
    {
        var alert = LimiterPredicate(Parse(Alert().Query!, "the alert query"), "the alert");
        var sampler = LimiterPredicate(Parse(PainNowSampler.Batch, "PainNowSampler.Batch"), "PainNowSampler.Batch");
        Assert.Equal(sampler, alert);
        Assert.Contains("@@SPID", alert, StringComparison.OrdinalIgnoreCase);
    }

    // ── FR8 (gate G-R2): the value is the longer of the limiter's elapsed time and its longest waiter's wait, in seconds,
    //    and the longest waiter is the sampler's own measure. K4 (2026-12-01): the alert reads it from one grouped
    //    derived table joined once (GroupedWaiterJoin), no longer from a correlated OUTER APPLY ──

    [Fact]
    public void The_alert_value_is_the_longer_of_elapsed_and_the_samplers_longest_waiter_in_seconds()
    {
        var alertQuery = LimiterQuery(Parse(Alert().Query!, "the alert query"), "the alert");
        var samplerQuery = LimiterQuery(Parse(PainNowSampler.Batch, "PainNowSampler.Batch"), "PainNowSampler.Batch");

        // (a) the alert's waiters come from the grouped derived table, and what it measures is what the sampler's
        //     longest-waiter query measures. The sampler's query is found whichever shape it has (a scalar subquery
        //     today, a derived table once it is converted): its join shape is not this test's to pin.
        var derived = GroupedWaiterJoin(alertQuery, "the alert");
        var waiterQuery = (QuerySpecification)derived.QueryExpression;
        var longest = Find<QuerySpecification>(samplerQuery)
            .Where(q => !ReferenceEquals(q, samplerQuery) && MaxColumns(q).Count > 0).ToList();
        Assert.True(longest.Count == 1, $"the sampler's limiter query has {longest.Count} nested MAX queries, not 1");
        Assert.Equal(LongestWaiterMeasure(longest[0], "the sampler's longest-waiter query"),
            LongestWaiterMeasure(waiterQuery, "the alert's grouped derived table"));

        // (b) the select-list value: MAX(CASE WHEN r.total_elapsed_time >= ISNULL(<derived>.<longest column>, 0)
        //     THEN r.total_elapsed_time ELSE <derived>.<longest column> END) / 1000.0
        var longestColumn = MaxColumns(waiterQuery)[0].ColumnName?.Value;
        Assert.False(string.IsNullOrEmpty(longestColumn), "the alert's longest-waiter value has no column name");
        var longestRef = derived.Alias.Value + "." + longestColumn;

        Assert.True(alertQuery.SelectElements.Count == 1 && alertQuery.SelectElements[0] is SelectScalarExpression,
            "the alert does not select one value");
        var value = Unwrap(((SelectScalarExpression)alertQuery.SelectElements[0]).Expression);
        var divide = Assert.IsType<BinaryExpression>(value);
        Assert.Equal(BinaryExpressionType.Divide, divide.BinaryExpressionType);
        var divisor = Assert.IsType<NumericLiteral>(Unwrap(divide.SecondExpression));
        Assert.Equal("1000.0", divisor.Value);
        var cases = Find<SearchedCaseExpression>(divide.FirstExpression);
        Assert.True(cases.Count == 1, $"the alert's value holds {cases.Count} CASE expressions, not 1");
        var pick = cases[0];
        var when = Assert.Single(pick.WhenClauses);
        var compare = Assert.IsType<BooleanComparisonExpression>(when.WhenExpression);
        Assert.True(compare.ComparisonType is BooleanComparisonType.GreaterThanOrEqualTo or BooleanComparisonType.GreaterThan,
            $"the CASE compares with {compare.ComparisonType}, not >= or >");
        Assert.Equal("r.total_elapsed_time", Script(Unwrap(compare.FirstExpression)));
        var isNull = Assert.IsType<FunctionCall>(Unwrap(compare.SecondExpression));
        Assert.Equal("ISNULL", isNull.FunctionName.Value, ignoreCase: true);
        Assert.Equal(2, isNull.Parameters.Count);
        Assert.Equal(longestRef, Script(Unwrap(isNull.Parameters[0])));
        Assert.Equal("0", Script(Unwrap(isNull.Parameters[1])));
        Assert.Equal(Script(Unwrap(compare.FirstExpression)), Script(Unwrap(when.ThenExpression)));   // larger: elapsed
        Assert.NotNull(pick.ElseExpression);
        Assert.Equal(longestRef, Script(Unwrap(pick.ElseExpression)));                                // else: the waiter
    }

    // ── K4 (S3-06): the resolver is the alert's twin. RED UNTIL STAGE A2 of lane antigravity-waves-1-7-land converts
    //    AlertSubjectResolver.JobHistoryLimiterSql from its correlated OUTER APPLY to the alert's grouped join; green
    //    from then on, and red again if either side goes back to a per-row read of sys.dm_exec_requests ──

    [Fact]
    public void The_subject_resolver_reads_the_limiters_waiters_by_the_same_grouped_join_as_the_alert()
    {
        var alertQuery = LimiterQuery(Parse(Alert().Query!, "the alert query"), "the alert");
        var resolverQuery = LimiterQuery(Parse(AlertSubjectResolver.JobHistoryLimiterSql, "AlertSubjectResolver.JobHistoryLimiterSql"),
            "AlertSubjectResolver.JobHistoryLimiterSql");

        var alertWaiters = (QuerySpecification)GroupedWaiterJoin(alertQuery, "the alert").QueryExpression;
        var resolverWaiters = (QuerySpecification)GroupedWaiterJoin(resolverQuery, "AlertSubjectResolver.JobHistoryLimiterSql").QueryExpression;
        Assert.Equal(LongestWaiterMeasure(alertWaiters, "the alert's grouped derived table"),
            LongestWaiterMeasure(resolverWaiters, "the resolver's grouped derived table"));
    }

    [Fact]
    public void The_alert_thresholds_and_advice_are_the_panels()
    {
        var a = Alert();
        Assert.True(a.Thresholds.Warning == PainNowAnalyzer.LimiterWarningSeconds,
            $"the alert warns at {a.Thresholds.Warning}, the panel at {PainNowAnalyzer.LimiterWarningSeconds}");
        Assert.True(a.Thresholds.Critical == PainNowAnalyzer.LimiterCriticalSeconds,
            $"the alert is critical at {a.Thresholds.Critical}, the panel at {PainNowAnalyzer.LimiterCriticalSeconds}");
        Assert.Equal("seconds", a.Unit);
        var advice = PainNowAnalyzer.LimiterDoNotKill;
        var firstSentence = advice[..(advice.IndexOf(". ", StringComparison.Ordinal) + 1)];
        Assert.Contains(firstSentence, a.Description ?? "", StringComparison.Ordinal);
    }

    [Fact]
    public void Every_shape_the_sampler_reports_as_not_visible_or_not_proved_is_a_throw_in_the_alert()
    {
        var sampler = Parse(PainNowSampler.Batch, "PainNowSampler.Batch");
        var inCatch = new HashSet<TSqlFragment>(Find<TryCatchStatement>(sampler)
            .SelectMany(t => Find<InsertStatement>(t.CatchStatements)), ReferenceEqualityComparer.Instance);
        var messages = new List<string>();
        foreach (var insert in Find<InsertStatement>(sampler).Where(i => !inCatch.Contains(i)))
        {
            if (insert.InsertSpecification.Target is not VariableTableReference { Variable.Name: var target }
                || !string.Equals(target, "@err", StringComparison.OrdinalIgnoreCase)) continue;
            if (insert.InsertSpecification.InsertSource is not ValuesInsertSource values) continue;
            foreach (var row in values.RowValues)
                if (row.ColumnValues.Count == 3 && row.ColumnValues[0] is StringLiteral { Value: "limiter" }
                    && row.ColumnValues[2] is StringLiteral message)
                    messages.Add(message.Value);
        }
        Assert.Equal(ErrToThrow.Keys.OrderBy(k => k, StringComparer.Ordinal), messages.OrderBy(k => k, StringComparer.Ordinal));

        var throws = Find<ThrowStatement>(Parse(Alert().Query!, "the alert query"))
            .Select(t => t.ErrorNumber is IntegerLiteral n ? int.Parse(n.Value, System.Globalization.CultureInfo.InvariantCulture) : -1).ToList();
        foreach (var (message, number) in ErrToThrow)
        {
            Assert.True(throws.Contains(number), $"the sampler reports '{message}', and the alert has no THROW {number} for it");
            Assert.True(AlertEvaluationService.ProductThrowSentences.ContainsKey(number), $"THROW {number} has no ProductThrowSentences entry");
        }
    }

    // ── rows 2, 3, 5: the engine fires on value > threshold (C1-05), value in fractional seconds (/ 1000.0) ──

    [Theory]
    [InlineData(29.9, false, false)]
    [InlineData(30.0, false, false)]   // the one known difference: the panel warns at exactly 30.000 s, the alert does not
    [InlineData(30.5, true, false)]
    [InlineData(300.0, true, false)]
    [InlineData(300.5, true, true)]
    public void Rows_2_3_5_the_alert_breaches_above_its_thresholds(double value, bool warning, bool critical)
    {
        var a = Alert();
        Assert.Equal(warning, AlertEvaluationService.IsThresholdBreached(value, a.Thresholds.Warning, a.Operator));
        Assert.Equal(critical, AlertEvaluationService.IsThresholdBreached(value, a.Thresholds.Critical, a.Operator));
        Assert.Contains("/ 1000.0", a.Query!, StringComparison.Ordinal);
    }

    // ── row 1 (and row 8's Azure SQL Database shape): no limiter request is a NULL scalar: no reading, no state; a fired
    //    state is closed by the stale-state reaper (noData clears, INV-S3), never by an Ok row (C1-21) ──

    [Fact]
    public async Task Row_1_a_null_reading_opens_no_state()
    {
        var alert = Alert();
        using var h = new U3EngineHarness(new AlertGlobalDefaults(), U3EngineHarness.NoChannels(), alerts: new[] { alert });
        var log = new U3CapturingLogger<AlertEvaluationService>();
        using var b = h.NewEngineOverThisStore(h.ConnectionsFor(U3EngineHarness.Server), log);
        b.StandardQueryOverrideForTests = (_, _) => Task.FromResult<object?>(null);
        await b.EvaluateAllAsync();
        Assert.DoesNotContain(b.ActiveAlerts, s => s.AlertId == Id);
        Assert.DoesNotContain(h.History.GetOpenEpisodes(), e => e.AlertId == Id);
    }

    [Fact]
    public async Task Row_1_a_fired_state_is_resolved_by_the_reaper_after_a_null_reading()
    {
        var alert = Alert();
        using var h = new U3EngineHarness(new AlertGlobalDefaults(), U3EngineHarness.NoChannels(), alerts: new[] { alert });
        await h.CycleAsync(alert, 45);   // row 3: a limiter running 45 s fires Warning
        Assert.Contains(h.Engine.ActiveAlerts, s => s.AlertId == Id);
        h.Engine.Stop();

        var log = new U3CapturingLogger<AlertEvaluationService>();
        using var b = h.NewEngineOverThisStore(h.ConnectionsFor(U3EngineHarness.Server), log);
        b.StandardQueryOverrideForTests = (_, _) => Task.FromResult<object?>(null);
        await b.EvaluateAllAsync();      // a completed query with no value: a measurement, no new reading
        var state = Assert.Single(b.ActiveAlerts, s => s.AlertId == Id);
        state.LastTriggered = DateTime.UtcNow.AddHours(-1);   // far past 3 x frequency
        b.ResolveCleared();

        Assert.DoesNotContain(b.ActiveAlerts, s => s.AlertId == Id);
        Assert.DoesNotContain(h.History.GetOpenEpisodes(), e => e.AlertId == Id);
    }

    // ── row 10: an upgrade never adds the alert (fresh installs only) ──

    [Fact]
    public void Row_10_an_installed_catalogue_without_the_alert_does_not_gain_it_on_upgrade()
    {
        var shipped = AlertDefinitionMigrator.ReadShippedDefaults();
        Assert.False(string.IsNullOrEmpty(shipped), "the embedded catalogue could not be read");
        var root = JsonNode.Parse(shipped!)!.AsObject();
        var alerts = root["alerts"]!.AsArray();
        var mine = alerts.Single(a => (string?)a!["id"] == Id);
        alerts.Remove(mine);
        var installed = root.ToJsonString();   // the catalogue as a 7856dced install holds it: every alert but this one

        static bool Holds(string? json) => json != null && json.Contains("\"" + Id + "\"", StringComparison.Ordinal);
        Assert.False(Holds(installed));
        if (AlertDefinitionMigrator.TryMerge(installed, shipped!, out var merged, out _)) Assert.False(Holds(merged));
        if (AlertDefinitionMigrator.TryRepairSupersededDefinitions(installed, shipped!, out var repaired, out _)) Assert.False(Holds(repaired));
        if (AlertDefinitionMigrator.TryMoveShippedSettings(installed, shipped!, out var moved, out _, out _)) Assert.False(Holds(moved));
    }
}
