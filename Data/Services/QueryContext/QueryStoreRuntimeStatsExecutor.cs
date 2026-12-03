/* In the name of God, the Merciful, the Compassionate */
using System.Data;
using System.Globalization;
using Microsoft.Data.SqlClient;
using SQLTriage.Data.Models;

namespace SQLTriage.Data.Services.QueryContext;

/// <summary>
/// The SQL of <see cref="QueryStoreRuntimeStatsReader"/> (I7, bounded cost). INVARIANTS: one pre-check in master for
/// every database; one command per database carrying all of its hashes as binary(8) PARAMETERS in a VALUES list (C2;
/// never STRING_SPLIT or OPENJSON, which need compatibility level 130 in the database the command runs in); the
/// database is named by id, resolved in SQL with DB_NAME and QUOTENAME (C17; no database name is ever concatenated in
/// C#); the Query Store state is read INSIDE the database and an OFF or ERROR store returns no rows (O1); both result
/// sets are summed in SQL (C4) and TOP-capped one row past the cap, so a hit cap is reported as Truncated.
/// Guard: QueryStoreTrendSqlTests.
/// </summary>
internal static class QueryStoreRuntimeStatsSql
{
    /// <summary>The most (query_hash, interval) rows one database command returns. Sized from the design review's
    /// measurement: a 1-minute store gave 9,824 rows for 25 hashes over 7 days on OLD2017.</summary>
    public const int IntervalRowCap = 20000;

    /// <summary>The most (query_hash, plan) rows one database command returns.</summary>
    public const int PlanRowCap = 2000;

    /// <summary>The pre-check, in master: the major version and, for the asked database ids (@d0..), sys.databases'
    /// state and the login's access. Nothing in it needs SQL Server 2016, so it compiles on any version (C8).</summary>
    public static string Precheck(int count)
    {
        // One parameter per database id; SQL Server takes at most 2,100 parameters per request.
        if (count < 1 || count > 2000) throw new ArgumentOutOfRangeException(nameof(count));
        return "SET NOCOUNT ON;\n"
            + "SELECT ISNULL(CONVERT(int, SERVERPROPERTY('ProductMajorVersion')), 0) AS major;\n"
            + "SELECT d.database_id, d.name, d.state_desc, HAS_DBACCESS(d.name) AS has_access\n"
            + "FROM (VALUES " + string.Join(", ", Enumerable.Range(0, count).Select(i => "(@d" + I(i) + ")")) + ") AS v(id)\n"
            + "JOIN sys.databases d ON d.database_id = v.id;";
    }

    /// <summary>The outer per-database batch, run on the master connection: result set 0 says whether the id still
    /// names a database; then the statement runs through that database's own sp_executesql.</summary>
    public static string DatabaseBatch(int count) =>
        "SET NOCOUNT ON;\n"
        + "DECLARE @db sysname = DB_NAME(@dbid);\n"
        + "SELECT CASE WHEN @db IS NULL THEN 0 ELSE 1 END AS db_found;\n"
        + "IF @db IS NOT NULL\n"
        + "BEGIN\n"
        + "    DECLARE @proc nvarchar(300) = QUOTENAME(@db) + N'.sys.sp_executesql';\n"
        + "    EXEC @proc @stmt, @params, @from = @from, @to = @to, "
        + string.Join(", ", Enumerable.Range(0, Check(count)).Select(i => "@h" + I(i) + " = @h" + I(i))) + ";\n"
        + "END;";

    /// <summary>sp_executesql's parameter list for <see cref="DatabaseStatement"/>.</summary>
    public static string StatementParams(int count) =>
        "@from datetimeoffset(7), @to datetimeoffset(7), "
        + string.Join(", ", Enumerable.Range(0, Check(count)).Select(i => "@h" + I(i) + " binary(8)"));

    private const string Joins =
        "FROM (SELECT DISTINCT v.h FROM (VALUES {0}) AS v(h)) AS hv\n"
        + "JOIN sys.query_store_query q ON q.query_hash = hv.h\n"
        + "JOIN sys.query_store_plan p ON p.query_id = q.query_id\n"
        + "JOIN sys.query_store_runtime_stats rs ON rs.plan_id = p.plan_id\n"
        + "JOIN sys.query_store_runtime_stats_interval i ON i.runtime_stats_interval_id = rs.runtime_stats_interval_id\n"
        + "WHERE i.start_time >= @from AND i.start_time < @to\n";

    /// <summary>The statement that runs INSIDE the database: the options row (state, capture mode, interval length),
    /// then, only when the store is readable, result set 1 (one row per query_hash and interval, summed across plans,
    /// query ids and execution types; microseconds) and result set 2 (one row per query_hash and plan, first and last
    /// interval start). Newest first, so a hit cap drops the oldest.</summary>
    public static string DatabaseStatement(int count)
    {
        var joins = string.Format(CultureInfo.InvariantCulture, Joins,
            string.Join(", ", Enumerable.Range(0, Check(count)).Select(i => "(@h" + I(i) + ")")));
        return "SET NOCOUNT ON;\n"
            + "DECLARE @has int = 0, @state int, @state_desc nvarchar(60), @ro bigint, @capture nvarchar(60), @interval bigint;\n"
            + "SELECT @has = 1, @state = actual_state, @state_desc = actual_state_desc, @ro = readonly_reason,\n"
            + "       @capture = query_capture_mode_desc, @interval = interval_length_minutes\n"
            + "FROM sys.database_query_store_options;\n"
            + "SELECT @has AS has_row, @state AS actual_state, @state_desc AS actual_state_desc, @ro AS readonly_reason,\n"
            + "       @capture AS capture_mode, @interval AS interval_minutes;\n"
            + "IF @has = 0 OR @state IS NULL OR @state IN (0, 3) RETURN;\n"
            + "SELECT TOP (" + I(IntervalRowCap + 1) + ") q.query_hash, i.start_time, i.end_time,\n"
            + "       SUM(rs.count_executions) AS executions,\n"
            + "       SUM(rs.avg_duration * rs.count_executions) AS duration_us,\n"
            + "       SUM(rs.avg_cpu_time * rs.count_executions) AS cpu_us,\n"
            + "       SUM(rs.avg_logical_io_reads * rs.count_executions) AS logical_reads\n"
            + joins
            + "GROUP BY q.query_hash, i.start_time, i.end_time\n"
            + "ORDER BY i.start_time DESC;\n"
            + "SELECT TOP (" + I(PlanRowCap + 1) + ") q.query_hash, p.plan_id, MIN(i.start_time) AS first_start, MAX(i.start_time) AS last_start\n"
            + joins
            + "GROUP BY q.query_hash, p.plan_id\n"
            + "ORDER BY MIN(i.start_time) DESC;";
    }

    private static int Check(int count) =>
        count is >= 1 and <= QueryContextSql.ListTop ? count : throw new ArgumentOutOfRangeException(nameof(count));

    private static string I(int i) => i.ToString(CultureInfo.InvariantCulture);
}

/// <summary>
/// The REAL executor behind <see cref="IQueryStoreRuntimeStatsExecutor"/> (critic C3): it opens its OWN connection from
/// <see cref="ServerConnection.GetConnectionString(string, string)"/> inside <see cref="ReadAsync"/> and runs the
/// pre-check and every per-database command on that one connection, each command carrying
/// <see cref="SqlSessionSafety.DefaultPrefix"/> in this method (SessionSafetyCensusTests lists it as a row; the
/// NoPantsGateIlCensusTests Classified table names it as a read).
/// </summary>
internal sealed class QueryStoreRuntimeStatsExecutor : IQueryStoreRuntimeStatsExecutor
{
    /// <summary>TEST ONLY (C7): runs right after Open, e.g. EXECUTE AS LOGIN for a no-permission reading.</summary>
    internal Func<SqlConnection, CancellationToken, Task>? AfterOpenForTest { get; set; }

    /// <summary>TEST ONLY (C7): an impersonated connection must never return to the pool.</summary>
    internal bool DisablePoolingForTest { get; set; }

    public async Task<QsRawRead> ReadAsync(ServerConnection conn, string server, QsReadPlan plan, CancellationToken ct)
    {
        var ids = plan.PrecheckDbIds;
        var cs = conn.GetConnectionString(server, "master");
        if (DisablePoolingForTest) cs += ";Pooling=false";
        await using var c = new SqlConnection(cs);
        await c.OpenAsync(ct);
        if (AfterOpenForTest is not null) await AfterOpenForTest(c, ct);

        int major;
        var pre = new List<QsPrecheckRow>();
        await using (var cmd = new SqlCommand(SqlSessionSafety.DefaultPrefix + QueryStoreRuntimeStatsSql.Precheck(ids.Count), c)
                     { CommandTimeout = QueryContextService.CommandTimeoutSeconds })
        {
            for (int i = 0; i < ids.Count; i++) cmd.Parameters.Add("@d" + i, SqlDbType.Int).Value = ids[i];
            await using var rdr = await cmd.ExecuteReaderAsync(ct);
            major = await rdr.ReadAsync(ct) ? Convert.ToInt32(rdr.GetValue(0)) : 0;
            if (await rdr.NextResultAsync(ct))
                while (await rdr.ReadAsync(ct))
                    pre.Add(new QsPrecheckRow(Convert.ToInt32(rdr.GetValue(0)), rdr.GetString(1), rdr.GetString(2),
                        rdr.IsDBNull(3) ? null : Convert.ToInt32(rdr.GetValue(3))));
        }

        var dbs = new List<QsRawDatabase>();
        if (major < QueryStoreTrendMap.MinMajorVersion)
            return new QsRawRead { MajorVersion = major, Precheck = pre, Databases = dbs };

        foreach (var command in plan.Commands)
        {
            // The pre-check decides offline / no access / gone: those databases get no command.
            if (QueryStoreTrendMap.PrecheckState(pre.FirstOrDefault(p => p.DbId == command.DbId)) is not null) continue;
            var raw = new QsRawDatabase { DbId = command.DbId };
            dbs.Add(raw);
            var n = command.Hashes.Count;
            try
            {
                await using var cmd = new SqlCommand(SqlSessionSafety.DefaultPrefix + QueryStoreRuntimeStatsSql.DatabaseBatch(n), c)
                { CommandTimeout = QueryContextService.CommandTimeoutSeconds };
                cmd.Parameters.Add("@dbid", SqlDbType.Int).Value = command.DbId;
                cmd.Parameters.Add("@stmt", SqlDbType.NVarChar, -1).Value = QueryStoreRuntimeStatsSql.DatabaseStatement(n);
                cmd.Parameters.Add("@params", SqlDbType.NVarChar, 4000).Value = QueryStoreRuntimeStatsSql.StatementParams(n);
                cmd.Parameters.Add("@from", SqlDbType.DateTimeOffset).Value = plan.Window.FromUtc;
                cmd.Parameters.Add("@to", SqlDbType.DateTimeOffset).Value = plan.Window.ToUtc;
                for (int i = 0; i < n; i++) cmd.Parameters.Add("@h" + i, SqlDbType.Binary, 8).Value = command.Hashes[i];

                await using var rdr = await cmd.ExecuteReaderAsync(ct);
                raw.DbFound = await rdr.ReadAsync(ct) && Convert.ToInt32(rdr.GetValue(0)) == 1;
                if (!raw.DbFound || !await rdr.NextResultAsync(ct)) continue;
                if (await rdr.ReadAsync(ct))
                    raw.Options = new QsOptionsRow(
                        Convert.ToInt32(rdr.GetValue(0)) == 1,
                        rdr.IsDBNull(1) ? null : Convert.ToInt32(rdr.GetValue(1)),
                        rdr.IsDBNull(2) ? null : rdr.GetString(2),
                        rdr.IsDBNull(3) ? null : Convert.ToInt64(rdr.GetValue(3)),
                        rdr.IsDBNull(4) ? null : rdr.GetString(4),
                        rdr.IsDBNull(5) ? null : Convert.ToInt32(rdr.GetValue(5)));
                if (!await rdr.NextResultAsync(ct)) continue;
                while (await rdr.ReadAsync(ct))
                    raw.Intervals.Add(new QsIntervalRow(QueryContextLinks.HashText((byte[])rdr.GetValue(0)),
                        rdr.GetDateTimeOffset(1), rdr.GetDateTimeOffset(2), Convert.ToInt64(rdr.GetValue(3)),
                        Convert.ToDouble(rdr.GetValue(4)), Convert.ToDouble(rdr.GetValue(5)), Convert.ToDouble(rdr.GetValue(6))));
                if (await rdr.NextResultAsync(ct))
                    while (await rdr.ReadAsync(ct))
                        raw.Plans.Add(new QsPlanRow(QueryContextLinks.HashText((byte[])rdr.GetValue(0)), Convert.ToInt64(rdr.GetValue(1)),
                            rdr.GetDateTimeOffset(2), rdr.GetDateTimeOffset(3)));
                if (raw.Intervals.Count > QueryStoreRuntimeStatsSql.IntervalRowCap)
                {
                    raw.Intervals.RemoveRange(QueryStoreRuntimeStatsSql.IntervalRowCap, raw.Intervals.Count - QueryStoreRuntimeStatsSql.IntervalRowCap);
                    raw.Truncated = true;
                }
                if (raw.Plans.Count > QueryStoreRuntimeStatsSql.PlanRowCap)
                {
                    raw.Plans.RemoveRange(QueryStoreRuntimeStatsSql.PlanRowCap, raw.Plans.Count - QueryStoreRuntimeStatsSql.PlanRowCap);
                    raw.Truncated = true;
                }
            }
            catch (Exception cex) when (CancellationClassifier.IsCancelled(cex, ct)) { CancellationClassifier.LogCoincident(null, cex); throw; }
            catch (SqlException ex)
            {
                raw.ErrorNumber = ex.Number;
                raw.ErrorMessage = SafeErrorText.ForSharedStore(ex, null);
                if (c.State != ConnectionState.Open) throw;   // the session is gone: every later database would fail too
            }
        }
        return new QsRawRead { MajorVersion = major, Precheck = pre, Databases = dbs };
    }
}
