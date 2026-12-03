/* In the name of God, the Merciful, the Compassionate */
namespace SQLTriage.Data.Services;

/// <summary>
/// THE ONE SQL SOURCE for Code Hotspots (lane code-hotspots-unknown-database, 2026-10-12, invariants I2-I4).
/// <see cref="CodeHotspotsService"/> (live view) and <see cref="CodeHotspotsCacheService"/> (delta view) both read
/// statements ONLY through <see cref="Rows"/>, so they share one rule for which statements count and which database
/// id each counts under.
///
/// <para>INVARIANT: every statement in sys.dm_exec_query_stats is READ, system databases included; nothing is
/// filtered by database id. A statement whose sys.dm_exec_sql_text dbid is NULL (ad-hoc, prepared, or any batch,
/// even one that runs USE) counts under its plan's dbid attribute, which is the database the CONNECTION was in when
/// it compiled, not the database a three-part name reaches (measured on NEW2022 and AG2, lane evidence). Statements
/// with no object id form the "Ad-hoc and prepared statements" pseudo-object of their database. -1 means no id was
/// recorded. Drills go by id, never by name and never by USE. Guard: CodeHotspotsSharedRuleTests (each reader's SQL
/// holds this source once and reads no DMV and no dbid outside it).</para>
///
/// <para>MONITORING (lane hotspots-own-queries, 2026-10-13): <see cref="Rows"/> cuts each statement from its batch
/// ONCE (<c>st.stmt</c>) and flags it with <see cref="MonitoringStatementRule.IsMonitoring"/>, the one shared rule.
/// The ranking grains (<see cref="Objects"/>, <see cref="Statements"/>, and the database grain of
/// <see cref="DatabasesAndLeftOut"/>) leave flagged statements out by statement, never by database; the reveal (the
/// flagged half of <see cref="DatabasesAndLeftOut"/>) counts exactly what they left out, over the same <see cref="Rows"/>,
/// so the page can say it; <see cref="Capture"/> keeps every row with its flag so the delta view does the same. Guard:
/// CodeHotspotsMonitoringFilterTests.</para>
/// </summary>
public static class CodeHotspotsSql
{
    /// <summary>The derived table <c>s</c>: one row per cached statement with the database id it counts under, its
    /// statement text (cut once from the batch) and its monitoring flag (read from that cut).</summary>
    public const string Rows = @"(
    SELECT COALESCE(t.dbid, pa.dbid, -1) AS db_id,
           t.objectid                    AS object_id,
           st.stmt                       AS stmt_text,
           " + MonitoringStatementRule.IsMonitoring + @" AS is_monitoring,
           qs.sql_handle, qs.statement_start_offset, qs.statement_end_offset,
           qs.execution_count, qs.total_worker_time, qs.total_logical_reads, qs.total_logical_writes,
           qs.query_hash, qs.plan_handle, qs.total_elapsed_time
    FROM sys.dm_exec_query_stats qs
    CROSS APPLY sys.dm_exec_sql_text(qs.sql_handle) t
    CROSS APPLY (SELECT SUBSTRING(t.text,
                     (qs.statement_start_offset/2)+1,
                     ((CASE qs.statement_end_offset
                           WHEN -1 THEN DATALENGTH(t.text)
                           ELSE qs.statement_end_offset
                       END - qs.statement_start_offset)/2) + 1) AS stmt) st
    OUTER APPLY (SELECT CONVERT(int, a.value) AS dbid
                 FROM sys.dm_exec_plan_attributes(qs.plan_handle) a
                 WHERE a.attribute = N'dbid') pa
) AS s";

    /// <summary>The statement's own text, cut from its batch by the statement offsets inside <see cref="Rows"/>.</summary>
    public const string StatementText = "s.stmt_text";

    /// <summary>"schema.object" from master via the two-argument overloads, NULL when the login cannot see it.</summary>
    public const string ObjectName = "OBJECT_SCHEMA_NAME(s.object_id, s.db_id) + N'.' + OBJECT_NAME(s.object_id, s.db_id)";

    /// <summary>Label of the pseudo-object holding a database's statements that belong to no object.</summary>
    public const string AdHocLabel = "Ad-hoc and prepared statements";

    /// <summary>
    /// Database grain AND the reveal (live view) in ONE pass over <see cref="Rows"/> (lane bundle-hotspots-collector,
    /// Work 3, 2026-10-26). Until then the page read the plan cache twice: a Databases query (WHERE is_monitoring = 0)
    /// and a LeftOut query (WHERE is_monitoring = 1), each paying for the DMV read and the monitoring rule. Here the
    /// rows are grouped by (db_id, is_monitoring) and nothing is filtered: the reader
    /// (<see cref="CodeHotspotsService.GetDatabasesAndLeftOutAsync"/>) puts flag 0 rows in the database grain and flag 1
    /// rows in the reveal. Measured (median of 7, CPU ms): two queries 124 (NEW2022) and 141 (OLD2017), this one 62 and
    /// 63; the I3 check (EXCEPT both ways over one materialised Rows) found 0 differing rows in either half on both
    /// instances (lane evidence sqlprobe/measurements.json). Guards: CodeHotspotsMonitoringFilterTests (the flag is a
    /// grouping key here and filters nothing), CodeHotspotsServiceSplitTests (the reader's split).
    /// </summary>
    public const string DatabasesAndLeftOut = @"
SELECT
    s.db_id,
    s.is_monitoring,
    COUNT(*) AS stmt_count,
    DB_NAME(s.db_id) AS db,
    " + DatabaseLabel.ViewAnyDatabaseSql + @" AS vad,
    COUNT(DISTINCT s.object_id) + MAX(CASE WHEN s.object_id IS NULL THEN 1 ELSE 0 END) AS objs,
    SUM(s.execution_count) AS execs,
    SUM(s.total_worker_time) / 1000.0 AS total_cpu_ms,
    SUM(s.total_worker_time) / NULLIF(SUM(s.execution_count), 0) / 1000.0 AS avg_cpu_ms,
    SUM(s.total_logical_reads) AS reads,
    SUM(s.total_logical_writes) AS writes
FROM " + Rows + @"
GROUP BY s.db_id, s.is_monitoring
ORDER BY total_cpu_ms DESC;";

    /// <summary>Object grain (live view) for database id @dbid. Object kinds come from that database's sys.objects
    /// only when the login can enter it; otherwise the kind is unknown and the row still shows. Monitoring statements
    /// are left out.</summary>
    public const string Objects = @"
SET NOCOUNT ON;
DECLARE @kinds TABLE (object_id int PRIMARY KEY, type char(2));
DECLARE @db sysname = DB_NAME(@dbid);
IF @db IS NOT NULL AND HAS_DBACCESS(@db) = 1
BEGIN
    DECLARE @q nvarchar(max) = N'SELECT object_id, type FROM ' + QUOTENAME(@db)
        + N'.sys.objects WHERE type IN (''P'', ''PC'', ''FN'', ''FS'', ''TF'', ''FT'', ''IF'', ''TR'', ''TA'', ''V'');';
    INSERT INTO @kinds (object_id, type) EXEC sys.sp_executesql @q;
END;
SELECT
    s.object_id,
    " + ObjectName + @" AS obj_name,
    k.type AS otype,
    COUNT(*) AS stmt_count,
    SUM(s.execution_count) AS execs,
    SUM(s.total_worker_time) / 1000.0 AS total_cpu_ms,
    SUM(s.total_worker_time) / NULLIF(SUM(s.execution_count), 0) / 1000.0 AS avg_cpu_ms,
    SUM(s.total_logical_reads) AS reads,
    SUM(s.total_logical_writes) AS writes
FROM " + Rows + @"
LEFT JOIN @kinds k ON k.object_id = s.object_id
WHERE s.db_id = @dbid
  AND s.is_monitoring = 0
GROUP BY s.object_id, s.db_id, k.type
ORDER BY total_cpu_ms DESC;";

    /// <summary>Statement grain (live view) for database id @dbid and object id @oid; @oid NULL is the ad-hoc
    /// pseudo-object. Monitoring statements are left out, so pct_of_total is each statement's share of this object's
    /// statements that are not monitoring.</summary>
    public const string Statements = @"
SELECT
    " + StatementText + @" AS stmt_text,
    s.query_hash,
    s.execution_count,
    s.total_worker_time / 1000.0 AS total_cpu_ms,
    (s.total_worker_time + 0.0) / NULLIF(s.execution_count, 0) / 1000.0 AS avg_cpu_ms,
    s.total_logical_reads AS reads,
    s.total_logical_writes AS writes,
    100.0 * s.total_worker_time / NULLIF(SUM(s.total_worker_time) OVER (), 0) AS pct_of_total
FROM " + Rows + @"
WHERE s.db_id = @dbid
  AND ((@oid IS NULL AND s.object_id IS NULL) OR s.object_id = @oid)
  AND s.is_monitoring = 0
ORDER BY total_cpu_ms DESC;";

    /// <summary>Top queries grain (lane query-centric-drilldown, 2026-10-14, QC-6/QC-7): server-wide, the top 25
    /// statements grouped by (query_hash, database id), ranked by @sort (0 total CPU, 1 total duration, 2 logical
    /// reads, 3 executions). Each row carries the totals of its group and ONE representative statement, the one with
    /// the most CPU: its sql_handle, plan_handle, offsets and text, so the page can fetch that statement's plan.
    /// @hash and @dbid (both nullable) narrow it to one query, for the one-query view of a statement outside the top 25.
    /// Monitoring statements are left out exactly as every other grain leaves them out; <see cref="DatabasesAndLeftOut"/> counts
    /// them. Read by <c>QueryContextService.GetTopQueriesAsync</c>. Guards: CodeHotspotsMonitoringFilterTests,
    /// CodeHotspotsSharedRuleTests.</summary>
    public const string TopStatements = @"
SELECT TOP (25)
    x.query_hash,
    x.db_id,
    DB_NAME(x.db_id) AS db,
    " + DatabaseLabel.ViewAnyDatabaseSql + @" AS vad,
    x.stmt_count,
    x.execs,
    x.total_cpu_ms,
    x.total_elapsed_ms,
    x.reads,
    x.writes,
    x.sql_handle,
    x.plan_handle,
    x.statement_start_offset,
    x.statement_end_offset,
    LEFT(x.stmt_text, 4000) AS stmt_text,
    x.object_id
FROM (
    SELECT s.query_hash, s.db_id, s.object_id, s.stmt_text, s.sql_handle, s.plan_handle,
           s.statement_start_offset, s.statement_end_offset,
           COUNT(*) OVER (PARTITION BY s.query_hash, s.db_id) AS stmt_count,
           SUM(s.execution_count) OVER (PARTITION BY s.query_hash, s.db_id) AS execs,
           SUM(s.total_worker_time) OVER (PARTITION BY s.query_hash, s.db_id) / 1000.0 AS total_cpu_ms,
           SUM(s.total_elapsed_time) OVER (PARTITION BY s.query_hash, s.db_id) / 1000.0 AS total_elapsed_ms,
           SUM(s.total_logical_reads) OVER (PARTITION BY s.query_hash, s.db_id) AS reads,
           SUM(s.total_logical_writes) OVER (PARTITION BY s.query_hash, s.db_id) AS writes,
           ROW_NUMBER() OVER (PARTITION BY s.query_hash, s.db_id ORDER BY s.total_worker_time DESC) AS rn
    FROM " + Rows + @"
    WHERE s.is_monitoring = 0
      AND (@hash IS NULL OR s.query_hash = @hash)
      AND (@dbid IS NULL OR s.db_id = @dbid)
) AS x
WHERE x.rn = 1
ORDER BY CASE @sort
             WHEN 1 THEN x.total_elapsed_ms
             WHEN 2 THEN CONVERT(decimal(38, 3), x.reads)
             WHEN 3 THEN CONVERT(decimal(38, 3), x.execs)
             ELSE x.total_cpu_ms
         END DESC;";

    /// <summary>HASH ONLY (lane change-plan-4 fix round 1, gate finding G-H1). INVARIANT: no read made for the change
    /// verification loop or the guarded capture brings statement text, a plan or a handle back from the server. This is
    /// <see cref="TopStatements"/> narrowed to what those callers keep: for ONE database id @dbid, the top 25
    /// (query_hash, database id) groups by total duration, returning only query_hash, db_id and total_elapsed_ms. Same
    /// groups, same monitoring rule and same order as TopStatements with @sort = 1 (measured on NEW2022 and OLD2017,
    /// 28 databases, identical ordered hash lists). The statement text is still READ ON THE SERVER, inside
    /// <see cref="Rows"/>, because the shared monitoring rule needs it; it never reaches the result set. Read by
    /// <c>QueryContextService.ReadTopHashesAsync</c>. Guards: SQLTriage.Tests.Gated.FreezeReadHashOnlyTests (the result
    /// set holds these three columns only; no plan DMF, no SELECT *; the loop and the capture call no text-returning
    /// QueryContextService member), CodeHotspotsMonitoringFilterTests, CodeHotspotsSharedRuleTests.</summary>
    public const string TopHashes = @"
SELECT TOP (25)
    x.query_hash,
    x.db_id,
    x.total_elapsed_ms
FROM (
    SELECT s.query_hash, s.db_id,
           SUM(s.total_elapsed_time) / 1000.0 AS total_elapsed_ms
    FROM " + Rows + @"
    WHERE s.is_monitoring = 0
      AND s.db_id = @dbid
    GROUP BY s.query_hash, s.db_id
) AS x
ORDER BY x.total_elapsed_ms DESC;";

    /// <summary>Statement-grain snapshot (delta view's capture). Keeps every row, with its monitoring flag, so the
    /// delta view leaves out and counts the same statements the live view does.</summary>
    public const string Capture = @"
SELECT
    CONVERT(VARCHAR(MAX), s.sql_handle, 1) AS sql_handle_hex,
    s.statement_start_offset,
    s.statement_end_offset,
    s.db_id,
    DB_NAME(s.db_id)                       AS db_name,
    s.object_id,
    " + ObjectName + @" AS schema_qualified,
    LEFT(" + StatementText + @", 200) AS snippet_first200,
    s.execution_count,
    s.total_worker_time                    AS total_worker_time_us,
    s.total_logical_reads,
    s.total_logical_writes,
    " + DatabaseLabel.ViewAnyDatabaseSql + @" AS vad,
    s.is_monitoring
FROM " + Rows + @";";
}
