/* In the name of God, the Merciful, the Compassionate */
using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Configuration;

namespace SQLTriage.Data.Services.PlanProbe;

/// <summary>The one plan-cache read of a plan-probe run. An interface so the single-flight rule (one read per server per
/// audit run, invariant S1-I3) can be proved with a counting fake (PlanProbeSingleFlightTests).</summary>
public interface IPlanCacheReader
{
    Task<PlanCacheSnapshot> ReadAsync(string connectionString, CancellationToken ct);
}

/// <summary>
/// Reads the plan cache ONCE for all plan-probe checks of a run (lane plan-warnings-per-query, 2026-10-14). One batch:
/// every cached statement is cut from its batch once and flagged by <see cref="MonitoringStatementRule.IsMonitoring"/>
/// (the one shared rule, over the column <c>st.stmt</c>, invariant S1-I4) into a table variable; then
/// <list type="bullet">
/// <item>the count the rule left out;</item>
/// <item>working set A: the top <see cref="StatementTop"/> statements by worker time, with each statement's own plan
/// (<c>sys.dm_exec_text_query_plan</c> with its offsets, as nvarchar: T-SQL cannot cast plans over 128 levels to xml);</item>
/// <item>working set B: the distinct plans of the top <see cref="CursorTop"/> by worker time, logical reads, executions and
/// elapsed time, unioned (sp_Blitz 66's set), each plan whole;</item>
/// <item><c>sys.dm_exec_function_stats</c> (2016+), when the server has it.</item>
/// </list>
/// Both working sets filter on the monitoring flag (guard: PlanCacheReaderSqlTests, a ScriptDom syntax tree). No plan text
/// is filtered or searched in SQL; plans are parsed in the app by <see cref="PlanXmlParser"/>.
/// <para><b>No memory grant where plan text is read</b> (lane bundle-our-own-footprint-on-the-client-s-server, invariant I1,
/// rulings C1-05 and C2-12). A sort over rows that carry plan text asks for a memory grant, and under memory pressure a grant
/// can queue on RESOURCE_SEMAPHORE (measured 2026-10-16 on OLD2017: 69.6 s and 79.7 s waits); the base batch's two
/// variable keyed by its rank (<c>@a</c>, <c>@b</c>: <c>rn</c> = ROW_NUMBER, worst CPU first, ties by plan handle), with no
/// plan text; the plan-text statements read it in key order (<c>ORDER BY a.rn</c>: the clustered key, no Sort), so the
/// stream order the total cap meets is still worst CPU first. Guard (a TRIPWIRE: it reads the syntax, not the plan):
/// PlanCacheReaderSqlTests.Every_statement_that_reads_plan_text_sorts_nothing_and_orders_only_by_a_table_variable_key; the
/// guarantee is the lane's D1 showplan proof (GrantedMemory 0 on both plan-text statements). Both statements also return
/// the plan handle (and set A the statement offset): a converted check names its plans by handle (C2-03). Set B also
/// returns <c>no_whole_plan</c> (no plan content: a NULL test and an EXISTS over <c>sys.dm_exec_cached_plans</c>), so a
/// plan still cached with no whole-batch plan is its own gap (<see cref="NoWholeBatchPlanGap"/>, brief row W1).</para>
/// Bounded by
/// <see cref="CommandTimeoutSeconds"/>, <see cref="MaxPlanBytes"/> and <see cref="MaxTotalPlanBytes"/>; a plan over a cap is a
/// counted coverage gap. Cost MEASURED 2026-10-14 on OLD2017 by the lane's gate (meta evidence
/// plan-warnings-per-query-2026-10-14/gate/cost-*.out): the app's own read 311-329 ms CPU, 432-474 ms elapsed, 19,256-22,940
/// logical reads over 3,014-3,599 cached statements; plan text sent 4.25-4.85 MB (sets A and B together).
/// </summary>
public sealed class PlanCacheReader : IPlanCacheReader
{
    /// <summary>Working set A size: the top statements by worker time (the parent design, section 1).</summary>
    public const int StatementTop = 50;

    /// <summary>Working set B: top N per metric, four metrics unioned (sp_Blitz check 66's set).</summary>
    public const int CursorTop = 20;

    /// <summary>Rows of sys.dm_exec_function_stats read, by worker time. The plans name few functions; this bounds the read
    /// on a server with many cached functions.</summary>
    public const int FunctionStatsTop = 500;

    /// <summary>The read is one batch over the whole plan cache: give it at least 60 s before calling it a timeout, which is
    /// a SKIP with the reason, not a hang of the audit. A QueryTimeoutSeconds above 60 raises it (CheckTimeout.Resolve).</summary>
    public const int CommandTimeoutSeconds = 60;

    /// <summary>
    /// The Timeout skip's sentence, a constant (INV-RA: CheckOutcome.Error's string overload takes literals only, and
    /// SafeErrorText.ForPersisted passes it as a closed-set member). ResultTextTests pins that it names
    /// <see cref="CommandTimeoutSeconds"/>.
    /// </summary>
    /// <summary>K8: the skip reason when the -2 came from the CONNECT (the connection never opened): the server was
    /// not reached, so nothing here "timed out at its limit". Guard: A2Tail2SiteTests.</summary>
    public const string ConnectTimeoutSentence = "the server could not be reached in time to read the plan cache (the connection attempt timed out)";

    public const string TimeoutSentence = "the plan-cache read timed out at its limit (60 s, or QueryTimeoutSeconds when that is higher)";

    /// <summary>Per-plan cap, in bytes of nvarchar plan text. Measured 2026-10-14 on OLD2017: 50 statement plans were
    /// 1,510,422 bytes in all, so 2 MB for ONE plan is far above a normal plan and still bounds memory and parse time. A
    /// plan over it is not sent by the server (the CASE in the SQL) and is counted as a coverage gap.</summary>
    public const int MaxPlanBytes = 2 * 1024 * 1024;

    /// <summary>Total cap over every plan this read accepts, in bytes: about 7 times the 4.25-4.85 MB the gate measured for
    /// sets A and B together (OLD2017, 2026-10-14), so it bounds the app's memory for one server's read. It bounds what the app
    /// KEEPS, not what the server sends (at most StatementTop + 4 x CursorTop plans, each under MaxPlanBytes). Plans past it
    /// are counted as coverage gaps.</summary>
    public const long MaxTotalPlanBytes = 32L * 1024 * 1024;

    /// <summary>Statement text kept for the snippet, in characters (the message shows at most 60).</summary>
    public const int SnippetChars = 200;

    private const string Rows = @"
SELECT qs.sql_handle, qs.plan_handle, qs.statement_start_offset, qs.statement_end_offset,
       t.objectid, t.dbid, qs.execution_count, qs.total_worker_time, qs.total_logical_reads, qs.total_elapsed_time,
       " + MonitoringStatementRule.IsMonitoring + @"
FROM sys.dm_exec_query_stats qs
CROSS APPLY sys.dm_exec_sql_text(qs.sql_handle) t
CROSS APPLY (SELECT SUBSTRING(t.text,
                 (qs.statement_start_offset/2)+1,
                 ((CASE qs.statement_end_offset
                       WHEN -1 THEN DATALENGTH(t.text)
                       ELSE qs.statement_end_offset
                   END - qs.statement_start_offset)/2) + 1) AS stmt) st";

    // Working set B reads WHOLE plans, so a batch is left out when ANY of its statements is a monitoring statement (the same
    // rule, at the grain this set reads). Proved 2026-10-14 06:44 on OLD2017: without it, SQLTriage's own batch (opening with
    // the SqlSessionSafety preamble) and Redgate's `--RedGateIgnore` batch entered through their unflagged statements and
    // were named as client cursors. Guard: PlanCacheReaderSqlTests.The_cursor_set_leaves_out_every_batch_with_a_monitoring_statement.
    private static string TopBy(string metric) => @"
        SELECT x.plan_handle, x.object_id, x.batch_dbid, x.total_worker_time
        FROM (SELECT TOP (" + CursorTop + @") r.plan_handle, r.object_id, r.batch_dbid, r.total_worker_time
              FROM @r r WHERE r.is_monitoring = 0
                AND NOT EXISTS (SELECT 1 FROM @r m WHERE m.plan_handle = r.plan_handle AND m.is_monitoring = 1)
              ORDER BY r." + metric + @" DESC) x";

    /// <summary>The whole batch (without the session-safety prefix, which <see cref="ReadAsync"/> adds).</summary>
    internal static readonly string Sql = @"SET NOCOUNT ON;
DECLARE @r TABLE (
    sql_handle varbinary(64) NOT NULL, plan_handle varbinary(64) NOT NULL,
    sso int NOT NULL, seo int NOT NULL, object_id int NULL, batch_dbid int NULL,
    execution_count bigint NOT NULL, total_worker_time bigint NOT NULL,
    total_logical_reads bigint NOT NULL, total_elapsed_time bigint NOT NULL, is_monitoring int NOT NULL);

INSERT INTO @r (sql_handle, plan_handle, sso, seo, object_id, batch_dbid, execution_count, total_worker_time,
                total_logical_reads, total_elapsed_time, is_monitoring)" + Rows + @";

SELECT COUNT_BIG(*) AS left_out FROM @r WHERE is_monitoring = 1;

DECLARE @a TABLE (rn int NOT NULL PRIMARY KEY, sql_handle varbinary(64) NOT NULL, plan_handle varbinary(64) NOT NULL,
    sso int NOT NULL, seo int NOT NULL, object_id int NULL, batch_dbid int NULL,
    execution_count bigint NOT NULL, total_worker_time bigint NOT NULL);
INSERT INTO @a (rn, sql_handle, plan_handle, sso, seo, object_id, batch_dbid, execution_count, total_worker_time)
SELECT ROW_NUMBER() OVER (ORDER BY x.total_worker_time DESC, x.plan_handle, x.sso),
       x.sql_handle, x.plan_handle, x.sso, x.seo, x.object_id, x.batch_dbid, x.execution_count, x.total_worker_time
FROM (SELECT TOP (" + StatementTop + @") r.sql_handle, r.plan_handle, r.sso, r.seo, r.object_id, r.batch_dbid,
             r.execution_count, r.total_worker_time
      FROM @r r WHERE r.is_monitoring = 0 ORDER BY r.total_worker_time DESC) x;

SELECT DB_NAME(COALESCE(a.batch_dbid, pa.dbid)) AS database_name,
       OBJECT_SCHEMA_NAME(a.object_id, a.batch_dbid) AS object_schema,
       OBJECT_NAME(a.object_id, a.batch_dbid) AS object_name,
       SUBSTRING(t.text, (a.sso/2)+1, " + SnippetChars + @") AS snippet,
       a.execution_count, a.total_worker_time,
       DATALENGTH(p.query_plan) AS plan_bytes,
       CASE WHEN DATALENGTH(p.query_plan) <= " + MaxPlanBytes + @" THEN p.query_plan END AS query_plan,
       a.plan_handle, a.sso
FROM @a a
OUTER APPLY sys.dm_exec_sql_text(a.sql_handle) t
OUTER APPLY (SELECT CONVERT(int, x.value) AS dbid FROM sys.dm_exec_plan_attributes(a.plan_handle) x
             WHERE x.attribute = N'dbid') pa
OUTER APPLY sys.dm_exec_text_query_plan(a.plan_handle, a.sso, a.seo) p
ORDER BY a.rn;

DECLARE @b TABLE (rn int NOT NULL PRIMARY KEY, plan_handle varbinary(64) NOT NULL, object_id int NULL, batch_dbid int NULL,
    total_worker_time bigint NOT NULL);
INSERT INTO @b (rn, plan_handle, object_id, batch_dbid, total_worker_time)
SELECT ROW_NUMBER() OVER (ORDER BY MAX(u.total_worker_time) DESC, u.plan_handle),
       u.plan_handle, MAX(u.object_id), MAX(u.batch_dbid), MAX(u.total_worker_time)
FROM (" + TopBy("total_worker_time") + @"
        UNION ALL" + TopBy("total_logical_reads") + @"
        UNION ALL" + TopBy("execution_count") + @"
        UNION ALL" + TopBy("total_elapsed_time") + @"
      ) u
GROUP BY u.plan_handle;

SELECT DB_NAME(COALESCE(b.batch_dbid, pa.dbid)) AS database_name,
       OBJECT_SCHEMA_NAME(b.object_id, b.batch_dbid) AS object_schema,
       OBJECT_NAME(b.object_id, b.batch_dbid) AS object_name,
       b.total_worker_time,
       DATALENGTH(p.query_plan) AS plan_bytes,
       CASE WHEN DATALENGTH(p.query_plan) <= " + MaxPlanBytes + @" THEN p.query_plan END AS query_plan,
       SUBSTRING(bt.text, 1, " + SnippetChars + @") AS snippet,
       b.plan_handle,
       CASE WHEN p.query_plan IS NULL
                 AND EXISTS (SELECT 1 FROM sys.dm_exec_cached_plans cp WHERE cp.plan_handle = b.plan_handle)
            THEN 1 ELSE 0 END AS no_whole_plan
FROM @b b
OUTER APPLY (SELECT CONVERT(int, x.value) AS dbid FROM sys.dm_exec_plan_attributes(b.plan_handle) x
             WHERE x.attribute = N'dbid') pa
OUTER APPLY sys.dm_exec_text_query_plan(b.plan_handle, 0, -1) p
OUTER APPLY sys.dm_exec_sql_text(b.plan_handle) bt
ORDER BY b.rn;

IF OBJECT_ID(N'sys.dm_exec_function_stats') IS NULL
    SELECT CAST(0 AS int) AS has_function_stats;
ELSE
BEGIN
    SELECT CAST(1 AS int) AS has_function_stats;
    EXEC (N'SELECT TOP (" + FunctionStatsTop + @") DB_NAME(fs.database_id) AS database_name,
       OBJECT_SCHEMA_NAME(fs.object_id, fs.database_id) AS object_schema,
       OBJECT_NAME(fs.object_id, fs.database_id) AS object_name,
       fs.execution_count, fs.total_worker_time
FROM sys.dm_exec_function_stats fs ORDER BY fs.total_worker_time DESC;');
END;";

    private readonly bool _readUncommitted;
    private readonly int _lockTimeoutMs;
    private readonly IConfiguration? _configuration;

    public PlanCacheReader(bool readUncommitted = SqlSessionSafety.DefaultReadUncommitted,
                           int lockTimeoutMs = SqlSessionSafety.DefaultLockTimeoutMs,
                           IConfiguration? configuration = null)
    {
        _readUncommitted = readUncommitted;
        _lockTimeoutMs = lockTimeoutMs;
        _configuration = configuration;
    }

    /// <summary>Opens its own connection, runs the batch once, parses every plan. A permission denial (VIEW SERVER STATE,
    /// Msg 300) or a timeout returns a SKIP snapshot with the reason; any other failure throws to the caller.</summary>
    public async Task<PlanCacheSnapshot> ReadAsync(string connectionString, CancellationToken ct)
    {
        // K8: SqlClient's -2 is BOTH a connect timeout and a command timeout. Only one that arrives after the open is
        // the read running out of time.
        var connectionOpened = false;
        try
        {
            await using var conn = new SqlConnection(connectionString);
            await conn.OpenAsync(ct).ConfigureAwait(false);
            connectionOpened = true;
            await using var cmd = conn.CreateCommand();
            // S-1: the session-safety preamble is built HERE, in the method that sets the command text
            // (SessionSafetyAnalyzer.PrefixMembers counts only a BuildPrefix/DefaultPrefix in this method's own body).
            cmd.CommandText = SqlSessionSafety.BuildPrefix(_readUncommitted, _lockTimeoutMs) + Sql;
            // D4 (CheckTimeoutCensusTests): at least its own 60 s, and a configured value above that reaches this read too.
            cmd.CommandTimeout = CheckTimeout.Resolve(_configuration, minimumSeconds: CommandTimeoutSeconds);
            await using var reader = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
            return await ReadResultsAsync(reader, ct).ConfigureAwait(false);
        }
        catch (Exception cex) when (CancellationClassifier.IsCancelled(cex, ct)) { CancellationClassifier.LogCoincident(null, cex); throw; }
        catch (SqlException ex) when (ex.Number == -2)
        {
            return connectionOpened
                ? PlanCacheSnapshot.Skip(TimeoutSentence, PlanProbeSkipKind.Timeout)
                : PlanCacheSnapshot.Skip(ConnectTimeoutSentence, PlanProbeSkipKind.NotReachable);
        }
        catch (SqlException ex) when (CheckExecutionService.TryMapExpectedConditionSkip(ex, out var reason, out var state))
        {
            return PlanCacheSnapshot.Skip($"{reason} to read the plan cache (SQL error {ex.Number})",
                state == SQLTriage.Data.Services.CannotSeeState.NotReachable ? PlanProbeSkipKind.NotReachable : PlanProbeSkipKind.NotPermitted);
        }
    }

    private static async Task<PlanCacheSnapshot> ReadResultsAsync(SqlDataReader r, CancellationToken ct)
    {
        long leftOut = 0;
        if (await r.ReadAsync(ct).ConfigureAwait(false)) leftOut = r.IsDBNull(0) ? 0 : r.GetInt64(0);

        var budget = new PlanBudget();
        var statements = new List<PlanStatement>();
        await r.NextResultAsync(ct).ConfigureAwait(false);
        while (await r.ReadAsync(ct).ConfigureAwait(false))
        {
            var (findings, gap) = budget.Parse(NullableLong(r, 6), StringOrNull(r, 7));
            statements.Add(new PlanStatement(
                StringOrNull(r, 0), ObjectNameOf(StringOrNull(r, 1), StringOrNull(r, 2)),
                StringOrNull(r, 3) ?? string.Empty, r.GetInt64(4), r.GetInt64(5), findings, gap,
                BytesOrNull(r, 8), r.GetInt32(9)));
        }

        var cursors = new List<CursorPlanEntry>();
        await r.NextResultAsync(ct).ConfigureAwait(false);
        while (await r.ReadAsync(ct).ConfigureAwait(false))
        {
            var (findings, gap) = budget.ParseWhole(NullableLong(r, 4), StringOrNull(r, 5), r.GetInt32(8) == 1);
            cursors.Add(new CursorPlanEntry(
                StringOrNull(r, 0), ObjectNameOf(StringOrNull(r, 1), StringOrNull(r, 2)), r.GetInt64(3),
                findings?.CursorTypes ?? Array.Empty<string>(), gap, StringOrNull(r, 6) ?? string.Empty, BytesOrNull(r, 7), findings));
        }

        Dictionary<string, FunctionCost>? fstats = null;
        await r.NextResultAsync(ct).ConfigureAwait(false);
        var hasStats = await r.ReadAsync(ct).ConfigureAwait(false) && r.GetInt32(0) == 1;
        if (hasStats && await r.NextResultAsync(ct).ConfigureAwait(false))
        {
            // sys.dm_exec_function_stats has one row PER CACHED PLAN of a function (other SET options, other callers), so
            // the rows are SUMMED per function. Gate 2026-10-14, finding 1: keeping the last row showed "200 executions,
            // 2 ms CPU" for a function at 342,332 executions.
            var frows = new List<(string Key, long Executions, long WorkerTimeUs)>();
            while (await r.ReadAsync(ct).ConfigureAwait(false))
            {
                var key = string.Join(".", StringOrNull(r, 0) ?? "?", StringOrNull(r, 1) ?? "?", StringOrNull(r, 2) ?? "?");
                frows.Add((key, r.GetInt64(3), r.GetInt64(4)));
            }
            fstats = SumFunctionStats(frows);
        }

        return new PlanCacheSnapshot
        {
            LeftOut = leftOut, Statements = statements, CursorPlans = cursors, FunctionStats = fstats,
        };
    }

    /// <summary>The per-plan and total caps, and the parse, in one place so every plan is counted the same way.</summary>
    internal sealed class PlanBudget
    {
        private long _accepted;

        public (PlanFindings? Findings, string? Gap) Parse(long? planBytes, string? planXml)
        {
            if (planBytes is null) return (null, "no plan in the cache for this statement");
            if (planBytes > MaxPlanBytes || planXml is null) return (null, $"plan over the {MaxPlanBytes / (1024 * 1024)} MB cap");
            if (_accepted + planBytes.Value > MaxTotalPlanBytes)
                return (null, $"past the {MaxTotalPlanBytes / (1024 * 1024)} MB total cap");
            _accepted += planBytes.Value;
            try { return (PlanXmlParser.Parse(planXml), null); }
            catch (PlanParseException ex) { return (null, "plan not parseable: " + SafeErrorText.ForResult(ex, null)); } // INV-RA
        }

        /// <summary>A working-set-B plan, read whole: as <see cref="Parse"/>, except that a plan SQL Server still holds in
        /// <c>sys.dm_exec_cached_plans</c> but returned no whole-batch plan for (<paramref name="cachedWithNoWholePlan"/>, the
        /// batch's <c>no_whole_plan</c> flag) is the gap <see cref="NoWholeBatchPlanGap"/>, never "no plan in the cache".
        /// Guard: PlanCacheReaderSqlTests.A_cached_plan_with_no_whole_batch_plan_is_its_own_gap.</summary>
        public (PlanFindings? Findings, string? Gap) ParseWhole(long? planBytes, string? planXml, bool cachedWithNoWholePlan) =>
            planBytes is null && cachedWithNoWholePlan ? (null, NoWholeBatchPlanGap) : Parse(planBytes, planXml);
    }

    /// <summary>
    /// The gap of a working-set-B plan that is still in <c>sys.dm_exec_cached_plans</c> while
    /// <c>sys.dm_exec_text_query_plan(plan_handle, 0, -1)</c> returns NULL for it (lane
    /// bundle-our-own-footprint-on-the-client-s-server, brief row W1, gate finding R1). PROVED 2026-11-25: 13 of 341 such
    /// plans on NEW2022 and 4 of 50 on OLD2017, among them msdb <c>sp_sqlagent_has_server_access</c>; their statement text
    /// plans exist. <see cref="PlanProbeEvaluator"/> counts it in the tail apart from a plan that is gone. Row W2 (RECORDED,
    /// not built): the app does not read such a plan, while a check's T-SQL fallback reads its statement plans, so a lookup or
    /// missing-index group in it is counted by the T-SQL only.
    /// </summary>
    internal const string NoWholeBatchPlanGap = "SQL Server returned no whole-batch plan for it";

    /// <summary>Sums sys.dm_exec_function_stats rows per function: the DMV has one row PER CACHED PLAN of a function.
    /// Guard: PlanProbeEvaluatorTests.Function_stats_are_summed_over_every_cached_plan_of_a_function.</summary>
    internal static Dictionary<string, FunctionCost> SumFunctionStats(IEnumerable<(string Key, long Executions, long WorkerTimeUs)> rows)
    {
        var sums = new Dictionary<string, FunctionCost>(StringComparer.OrdinalIgnoreCase);
        foreach (var (key, executions, workerTimeUs) in rows)
            sums[key] = FunctionCost.Add(sums.TryGetValue(key, out var prior) ? prior : null, executions, workerTimeUs);
        return sums;
    }

    private static string? ObjectNameOf(string? schema, string? name) =>
        string.IsNullOrEmpty(name) ? null : (string.IsNullOrEmpty(schema) ? name : schema + "." + name);

    private static string? StringOrNull(SqlDataReader r, int i) => r.IsDBNull(i) ? null : r.GetString(i);

    private static long? NullableLong(SqlDataReader r, int i) => r.IsDBNull(i) ? null : r.GetInt64(i);

    private static byte[]? BytesOrNull(SqlDataReader r, int i) => r.IsDBNull(i) ? null : (byte[])r.GetValue(i);
}
