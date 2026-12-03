/* In the name of God, the Merciful, the Compassionate */
/*
 * MissingIndexSnapshotReader: THE read of the missing-index DMVs for the Remediation panel and the missing-index history
 * (lane missing-index-dmv-snapshots-survive-restart, design D2). One batch, one round trip, prefixed with
 * SqlSessionSafety.DefaultPrefix: statement 1 reads the instance's run id (SqlServerRun.IdSql), its start (UTC, display
 * only) and its uptime (both from the tick counters, never the server's current UTC offset: row M2-12b), the server's UTC clock, the number of index groups held and the number of user-database rows whose
 * object name does not resolve; statement 2 reads the suggestions, ranked by avg_total_user_cost * avg_user_impact *
 * (user_seeks + user_scans). It only READS.
 *
 * Rows are filtered HERE, before they are returned (row M2-11): a blank database, schema or table, no key column, or any
 * name outside SqlSafeIdentifier is dropped. RawRowCount counts the rows read BEFORE that filter, so
 * MissingIndexSnapshot.Complete (the one rule) sees a read that hit its TOP. The merge's case folding relies on this
 * filter (MissingIndexKey: ASCII-only names). Both editions. Proved in Tests/SQLTriage.Tests/MissingIndexSnapshotReaderTests.cs.
 */

#nullable enable

using System;
using System.Collections.Generic;
using System.Data;
using System.Data.Common;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Data.SqlClient;

namespace SQLTriage.Data.Services;

public static class MissingIndexSnapshotReader
{
    /// <summary>The most rows one read asks for: above the 600-group limit PROVED on NEW2022, so a server that keeps more
    /// reads as not Complete rather than retiring what it did not return (C1-08). Must stay at or under
    /// <see cref="MissingIndexHistory.MaxEntriesPerServer"/> (row M2-6d, pinned by MissingIndexSnapshotReaderTests).</summary>
    internal const int MaxReadTop = 1000;

    /// <summary>The batch after the prefix: statement 1 (the instance and the counts), statement 2 (the suggestions).</summary>
    internal const string Sql =
        "SELECT " + SqlServerRun.IdSql + " AS StartRaw, "
        + "DATEADD(SECOND, -CAST((si.ms_ticks - si.sqlserver_start_time_ms_ticks) / 1000 AS int), SYSUTCDATETIME()) AS StartUtc, "
        + "CAST((si.ms_ticks - si.sqlserver_start_time_ms_ticks) / 60000 AS int) AS UptimeMinutes, "
        + "SYSUTCDATETIME() AS ServerUtcNow, "
        + "(SELECT COUNT(*) FROM sys.dm_db_missing_index_group_stats) AS GroupCount, "
        + "(SELECT COUNT(*) FROM sys.dm_db_missing_index_details d WHERE d.database_id > 4 "
        + "AND OBJECT_NAME(d.[object_id], d.database_id) IS NULL) AS UnresolvedCount "
        + "FROM sys.dm_os_sys_info si;\n"
        + "SELECT TOP (@top) "
        + "DB_NAME(mid.database_id) AS DatabaseName, "
        + "OBJECT_SCHEMA_NAME(mid.[object_id], mid.database_id) AS SchemaName, "
        + "OBJECT_NAME(mid.[object_id], mid.database_id) AS TableName, "
        + "ISNULL(mid.equality_columns, '') AS EqualityColumns, "
        + "ISNULL(mid.inequality_columns, '') AS InequalityColumns, "
        + "ISNULL(mid.included_columns, '') AS IncludedColumns, "
        + "migs.user_seeks AS UserSeeks, "
        + "migs.user_scans AS UserScans, "
        + "migs.avg_user_impact AS AvgImpact, "
        + "migs.avg_total_user_cost AS AvgTotalUserCost, "
        + "(migs.avg_total_user_cost * migs.avg_user_impact * (migs.user_seeks + migs.user_scans)) AS Score "
        + "FROM sys.dm_db_missing_index_group_stats migs "
        + "JOIN sys.dm_db_missing_index_groups mig ON migs.group_handle = mig.index_group_handle "
        + "JOIN sys.dm_db_missing_index_details mid ON mig.index_handle = mid.index_handle "
        + "WHERE mid.database_id > 4 "
        + "AND OBJECT_NAME(mid.[object_id], mid.database_id) IS NOT NULL "
        + "ORDER BY Score DESC;";

    /// <summary>
    /// One read of <paramref name="connectionString"/>'s server: <paramref name="top"/> clamped to 1..<see cref="MaxReadTop"/>
    /// is sent, and returned as <see cref="MissingIndexSnapshot.ReadTop"/>. Throws on a failed connection or read (the
    /// caller decides what a failure means).
    /// </summary>
    public static async Task<MissingIndexSnapshot> ReadAsync(string connectionString, int top, CancellationToken ct = default)
    {
        var sent = ClampTop(top);
        await using var sql = new SqlConnection(connectionString);
        await sql.OpenAsync(ct).ConfigureAwait(false);
        await using var cmd = sql.CreateCommand();
        cmd.CommandText = SqlSessionSafety.DefaultPrefix + Sql;
        cmd.CommandTimeout = 30;
        cmd.Parameters.Add(new SqlParameter("@top", SqlDbType.Int) { Value = sent });
        await using var r = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
        return await MapAsync(r, sent, ct).ConfigureAwait(false);
    }

    /// <summary>The top a read sends: 1..<see cref="MaxReadTop"/> (row M2-6b).</summary>
    internal static int ClampTop(int top) => Math.Clamp(top, 1, MaxReadTop);

    /// <summary>
    /// The batch's two result sets as a <see cref="MissingIndexSnapshot"/>: the run id (null when NULL or empty, M2-19),
    /// the start (Kind Utc), the uptime, the server's UTC clock, the group and unresolved counts, then the rows, filtered
    /// (M2-11), with NULL cost, impact or score read as 0 (M2-22). <paramref name="sentTop"/> is the top the command sent.
    /// </summary>
    internal static async Task<MissingIndexSnapshot> MapAsync(DbDataReader r, int sentTop, CancellationToken ct)
    {
        if (!await r.ReadAsync(ct).ConfigureAwait(false)) throw new InvalidOperationException("sys.dm_os_sys_info returned no row");
        var startRaw = Text(r["StartRaw"]);
        if (string.IsNullOrEmpty(startRaw)) startRaw = null;
        var startValue = r["StartUtc"];
        DateTime? startUtc = startValue is null or DBNull ? null : AsUtc(Convert.ToDateTime(startValue, CultureInfo.InvariantCulture));
        var uptime = ToInt(r["UptimeMinutes"]);
        var serverUtcNow = AsUtc(Convert.ToDateTime(r["ServerUtcNow"], CultureInfo.InvariantCulture));
        var groupCount = ToInt(r["GroupCount"]);
        var unresolved = ToInt(r["UnresolvedCount"]);

        var rows = new List<MissingIndexSnapshotRow>();
        var raw = 0;
        if (await r.NextResultAsync(ct).ConfigureAwait(false))
        {
            while (await r.ReadAsync(ct).ConfigureAwait(false))
            {
                raw++;
                var row = Filter(Text(r["DatabaseName"]), Text(r["SchemaName"]), Text(r["TableName"]),
                    Text(r["EqualityColumns"]), Text(r["InequalityColumns"]), Text(r["IncludedColumns"]),
                    ToLong(r["UserSeeks"]), ToLong(r["UserScans"]), ToDouble(r["AvgImpact"]), ToDouble(r["AvgTotalUserCost"]),
                    ToDouble(r["Score"]));
                if (row != null) rows.Add(row);
            }
        }
        return new MissingIndexSnapshot(startRaw, startUtc, uptime, serverUtcNow, groupCount, unresolved, raw, sentTop, rows);
    }

    /// <summary>Row M2-11: the row, or null when a name is blank, there is no key column, or any name is outside
    /// <see cref="SqlSafeIdentifier"/> (the guard the gated apply enforces: never keep a row that cannot be applied
    /// faithfully).</summary>
    private static MissingIndexSnapshotRow? Filter(string? db, string? schema, string? table, string? eq, string? ineq,
        string? incl, long seeks, long scans, double impact, double cost, double score)
    {
        if (string.IsNullOrWhiteSpace(db) || string.IsNullOrWhiteSpace(schema) || string.IsNullOrWhiteSpace(table)) return null;
        var equality = MissingIndexColumns.Parse(eq);
        var inequality = MissingIndexColumns.Parse(ineq);
        var included = MissingIndexColumns.Parse(incl);
        if (equality.Count + inequality.Count == 0) return null;
        if (!SqlSafeIdentifier.IsMatch(db) || !SqlSafeIdentifier.IsMatch(schema) || !SqlSafeIdentifier.IsMatch(table)
            || !equality.All(SqlSafeIdentifier.IsMatch) || !inequality.All(SqlSafeIdentifier.IsMatch)
            || !included.All(SqlSafeIdentifier.IsMatch))
            return null;
        return new MissingIndexSnapshotRow
        {
            Database = db,
            Schema = schema,
            Table = table,
            EqualityColumns = equality,
            InequalityColumns = inequality,
            IncludedColumns = included,
            UserSeeks = seeks,
            UserScans = scans,
            AvgImpact = impact,
            AvgTotalUserCost = cost,
            Score = score,
        };
    }

    private static string? Text(object? o) => o is null or DBNull ? null : Convert.ToString(o, CultureInfo.InvariantCulture);
    private static int ToInt(object? o) => o is null or DBNull ? 0 : Convert.ToInt32(o, CultureInfo.InvariantCulture);
    private static long ToLong(object? o) => o is null or DBNull ? 0 : Convert.ToInt64(o, CultureInfo.InvariantCulture);
    private static double ToDouble(object? o) => o is null or DBNull ? 0 : Convert.ToDouble(o, CultureInfo.InvariantCulture);
    private static DateTime AsUtc(DateTime value) => MissingIndexHistory.AsUtc(value);
}
