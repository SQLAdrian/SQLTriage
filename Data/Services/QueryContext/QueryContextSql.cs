/* In the name of God, the Merciful, the Compassionate */
using SQLTriage.Data.Services.PlanProbe;

namespace SQLTriage.Data.Services.QueryContext;

/// <summary>
/// The query-context reads that are not plan-cache statistics (those are <see cref="CodeHotspotsSql.TopStatements"/>,
/// over the shared <see cref="CodeHotspotsSql.Rows"/>). INVARIANT (I7, bounded cost): every read is TOP-bounded or bounded
/// by the rows shown, runs with an explicit CommandTimeout and the <see cref="SqlSessionSafety"/> preamble, reads
/// statement-level plans only for the rows shown, capped at <see cref="PlanCacheReader.MaxPlanBytes"/> each, and reads
/// the per-hash missing-index statistics ONCE for all shown hashes. Guard: QueryContextSqlTests.
/// </summary>
public static class QueryContextSql
{
    /// <summary>The most rows the list shows, and so the most plans one read fetches.</summary>
    public const int ListTop = 25;

    /// <summary>The most current requests read (blocked, or blocking another request).</summary>
    public const int CurrentBlockingTop = 200;

    /// <summary>The most per-hash missing-index rows read.</summary>
    public const int ByHashTop = 200;

    /// <summary>Statement-level plans for the rows shown: one VALUES row (i, @h{i}, @s{i}, @e{i}) per statement, built by
    /// <see cref="PlanValues"/>. A plan over the cap returns its size and no XML (the "too large" state).</summary>
    public static readonly string PlanHead =
        "SELECT v.i, DATALENGTH(p.query_plan) AS plan_bytes,\n"
        + "       CASE WHEN DATALENGTH(p.query_plan) <= " + PlanCacheReader.MaxPlanBytes + " THEN p.query_plan END AS query_plan\n"
        + "FROM (VALUES ";

    public const string PlanTail = ") AS v(i, h, s, e)\nOUTER APPLY sys.dm_exec_text_query_plan(v.h, v.s, v.e) p;";

    /// <summary>The VALUES list for <paramref name="count"/> statements (count is at most <see cref="ListTop"/>).</summary>
    public static string PlanValues(int count)
    {
        if (count < 1 || count > ListTop) throw new ArgumentOutOfRangeException(nameof(count));
        return string.Join(", ", Enumerable.Range(0, count).Select(i =>
            string.Create(System.Globalization.CultureInfo.InvariantCulture, $"({i}, @h{i}, @s{i}, @e{i})")));
    }

    /// <summary>Current blocking (QC-4): requests that are blocked, or that block another request, with the query_hash
    /// that matches them to the list exactly. Persists nothing (unlike BlockingForensicsService.GetLiveBlockingAsync).</summary>
    public static readonly string CurrentBlocking = @"
SELECT TOP (" + CurrentBlockingTop + @")
    r.session_id, r.blocking_session_id, r.wait_type, r.wait_time,
    CONVERT(varchar(20), r.query_hash, 1) AS query_hash,
    CONVERT(varchar(200), r.sql_handle, 1) AS sql_handle,
    r.statement_start_offset, r.statement_end_offset
FROM sys.dm_exec_requests r
LEFT JOIN (
    SELECT DISTINCT b.blocking_session_id
    FROM sys.dm_exec_requests b
    WHERE b.blocking_session_id <> 0
) blk ON blk.blocking_session_id = r.session_id
WHERE r.blocking_session_id <> 0
   OR blk.blocking_session_id IS NOT NULL
ORDER BY r.wait_time DESC;";

    /// <summary>Missing indexes by query hash (QC-9): SQL Server 2019 and later only, gated IN THE SAME BATCH by
    /// OBJECT_ID, so an older server answers "not supported" instead of failing. One read for every shown hash
    /// (@hashes, comma-separated "0x..." text).</summary>
    public static readonly string ByHash = @"SET NOCOUNT ON;
IF OBJECT_ID(N'sys.dm_db_missing_index_group_stats_query') IS NULL
    SELECT CAST(0 AS int) AS supported;
ELSE
BEGIN
    SELECT CAST(1 AS int) AS supported;
    EXEC sys.sp_executesql N'SELECT TOP (" + ByHashTop + @") CONVERT(varchar(20), q.query_hash, 1) AS query_hash, q.avg_user_impact,
       DB_NAME(mid.database_id) AS db, OBJECT_SCHEMA_NAME(mid.object_id, mid.database_id) AS sch,
       OBJECT_NAME(mid.object_id, mid.database_id) AS tbl,
       mid.equality_columns, mid.inequality_columns, mid.included_columns
FROM sys.dm_db_missing_index_group_stats_query q
JOIN sys.dm_db_missing_index_groups g ON g.index_group_handle = q.group_handle
JOIN sys.dm_db_missing_index_details mid ON mid.index_handle = g.index_handle
WHERE CONVERT(varchar(20), q.query_hash, 1) IN (SELECT value FROM STRING_SPLIT(@hashes, N'',''))
ORDER BY q.avg_user_impact DESC;', N'@hashes nvarchar(max)', @hashes = @hashes;
END;";
}
