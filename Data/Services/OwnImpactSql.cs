/* In the name of God, the Merciful, the Compassionate */

#nullable enable

// as replaced by critic rulings C1-03, C1-04, C2-06 and C2-07). The SQL the own-impact sampler sends, as consts.
//
// INVARIANTS:
//  - The product creates NO object on a monitored server: no XE session, table, temp table, procedure or TYPE (Adrian's third
//    answer, C2-06). Guard: OwnImpactSqlTests.No_const_creates_alters_drops_or_selects_into_anything (a TRIPWIRE on text).
//  - The T-SQL program-name rule is the twin of LiveSampleMath.IsSqlTriageApp, and the C# side re-applies IsSqlTriageApp to
//    every row (the guarantee, OwnImpactMathTests.Only_SQLTriage_program_names_are_counted). Guard on the text:
//    OwnImpactSqlTests.The_program_name_rule_is_the_twin_of_IsSqlTriageApp (a TRIPWIRE on text).
//  - Every batch is sent with SqlSessionSafety.DefaultPrefix (SessionSafetyCensusTests).

namespace SQLTriage.Data.Services
{
    /// <summary>The own-impact sampler's SQL (Part G). Read-only DMV reads; nothing is created on the server.</summary>
    internal static class OwnImpactSql
    {
        /// <summary>The sampler's own application name (I3): one held, non-pooled connection per server carries it, so its cost
        /// is inside every SQLTriage figure and is also stored on its own as the method cost.</summary>
        internal const string ApplicationName = LiveSampleMath.OwnApplicationName + "-OwnImpact";

        /// <summary>The T-SQL twin of <see cref="LiveSampleMath.IsSqlTriageApp"/> (C1-18). The server's collation may match
        /// more (case); the app re-filters every row with IsSqlTriageApp (Ordinal), which is the guarantee.</summary>
        internal const string ProgramNameRule = "s.program_name = N'SQLTriage' OR s.program_name LIKE N'SQLTriage-%'";

        /// <summary>
        /// SAMPLE (every sample, C2-07). Result set 1 reads NO DMV (C1-03): engine edition, major version, the server's UTC
        /// clock and whether the login may read server state: on SQL Server 2022 and later (major 16) BOTH VIEW SERVER
        /// PERFORMANCE STATE and VIEW SERVER SECURITY STATE (GR-5, row S3b; VIEW SERVER STATE holds both), before 2022 VIEW
        /// SERVER STATE (SB-2: 2016-2019 have neither newer permission). Guard: OwnImpactSqlTests.S3b_on_2022_and_later_can_read_needs_performance_and_security_state
        /// (a TRIPWIRE on text). Only when the edition is not Azure SQL Database (5), the major version is 13 (2016) or later and
        /// the login may read, it runs <see cref="SampleSets"/> (sent as the parameter <c>@sets</c>) inside
        /// <c>sys.sp_executesql</c>, so a server that lacks a column never compiles them, and a login that may not read gets the
        /// hourly standing reason, never a per-minute SQL error.
        /// </summary>
        internal const string Sample =
            "DECLARE @ee int = CAST(SERVERPROPERTY('EngineEdition') AS int), @major int = CAST(SERVERPROPERTY('ProductMajorVersion') AS int);\n"
            + "DECLARE @can int = CASE WHEN @major >= 16 THEN CASE WHEN HAS_PERMS_BY_NAME(NULL, NULL, 'VIEW SERVER PERFORMANCE STATE') = 1 "
            + "AND HAS_PERMS_BY_NAME(NULL, NULL, 'VIEW SERVER SECURITY STATE') = 1 THEN 1 ELSE 0 END "
            + "WHEN HAS_PERMS_BY_NAME(NULL, NULL, 'VIEW SERVER STATE') = 1 THEN 1 ELSE 0 END;\n"
            + "SELECT @ee AS engine_edition, @major AS major, SYSUTCDATETIME() AS now_utc, @can AS can_read;\n"
            + "IF @ee <> 5 AND @major >= 13 AND @can = 1 EXEC sys.sp_executesql @sets;";

        /// <summary>
        /// Result sets 2 to 4, run by <see cref="Sample"/> through sys.sp_executesql. 2: SQL Server's CPU, the scheduler sum
        /// and the PROCESS CPU (C1-04), the start time (a restart changes it; it is server local time and only compared
        /// with itself) and the server's logical CPU count (SB-11: the machine figure's capacity; in set 2, not set 1, because
        /// sys.dm_os_sys_info needs the permission set 1 tests). 3: every SQLTriage session's counters (cpu_time, logical_reads, total_elapsed_time, tempdb pages,
        /// the current memory grant) and its most recent statement handle. 4: SQLTriage's running requests' handles.
        /// </summary>
        internal const string SampleSets =
            "SELECT (SELECT SUM(CAST(total_cpu_usage_ms AS bigint)) FROM sys.dm_os_schedulers WHERE status = N'VISIBLE ONLINE') AS sched_cpu_ms, "
            + "CAST(i.process_kernel_time_ms + i.process_user_time_ms AS bigint) AS process_cpu_ms, i.sqlserver_start_time, i.cpu_count "
            + "FROM sys.dm_os_sys_info i;\n"
            + "SELECT s.session_id, s.login_time, s.host_name, s.host_process_id, s.program_name, "
            + "CAST(s.cpu_time AS bigint) AS cpu_time, CAST(s.logical_reads AS bigint) AS logical_reads, CAST(s.total_elapsed_time AS bigint) AS total_elapsed_time, "
            + "CAST(ISNULL(su.user_objects_alloc_page_count, 0) + ISNULL(su.internal_objects_alloc_page_count, 0) AS bigint) AS tempdb_pages, "
            + "g.granted_kb, c.most_recent_sql_handle "
            + "FROM sys.dm_exec_sessions s "
            + "LEFT JOIN sys.dm_db_session_space_usage su ON su.session_id = s.session_id "
            + "LEFT JOIN (SELECT session_id, SUM(CAST(granted_memory_kb AS bigint)) AS granted_kb FROM sys.dm_exec_query_memory_grants GROUP BY session_id) g ON g.session_id = s.session_id "
            + "LEFT JOIN sys.dm_exec_connections c ON c.session_id = s.session_id AND c.parent_connection_id IS NULL "
            + "WHERE " + ProgramNameRule + ";\n"
            + "SELECT r.session_id, r.sql_handle, r.statement_start_offset, r.statement_end_offset, CAST(r.cpu_time AS bigint) AS cpu_time "
            + "FROM sys.dm_exec_requests r JOIN sys.dm_exec_sessions s ON s.session_id = r.session_id "
            + "WHERE (" + ProgramNameRule + ") AND r.sql_handle IS NOT NULL;";

        /// <summary>The most handles one statement-stats read sends (S21: the seen set holds at most this many).</summary>
        internal const int MaxHandles = 256;

        /// <summary>
        /// STATEMENT STATS (result set 5, C2-07): plan-cache rows of the handles the sampler has SEEN on this server, sent on
        /// the same held connection on the first sample at or after each whole minute. <c>{0}</c> is the VALUES list of N
        /// parameters <c>(@h0),(@h1),...</c>, N from 1 to 256, each varbinary(64) (C2-06; never a table-valued parameter, which
        /// needs a TYPE on the server, and never a handle written into the text). The statement text is cut to 200 characters.
        /// </summary>
        internal const string StatementStats =
            "SELECT qs.sql_handle, qs.statement_start_offset, qs.statement_end_offset, qs.creation_time, "
            + "CAST(qs.execution_count AS bigint) AS execution_count, CAST(qs.total_worker_time AS bigint) AS total_worker_time, "
            + "CAST(qs.total_logical_reads AS bigint) AS total_logical_reads, CAST(qs.total_elapsed_time AS bigint) AS total_elapsed_time, qs.query_hash, "
            + "SUBSTRING(t.text, qs.statement_start_offset / 2 + 1, 200) AS statement_text "
            + "FROM sys.dm_exec_query_stats qs JOIN (VALUES {0}) v(h) ON qs.sql_handle = v.h "
            + "OUTER APPLY sys.dm_exec_sql_text(qs.sql_handle) t;";

        /// <summary>SB-9: the number of parameters a read of <paramref name="count"/> handles (1 to <see cref="MaxHandles"/>)
        /// is sent with: the next power of two (1, 2, 4 ... 256), so a server's plan cache holds at most 9 texts of the read,
        /// not up to 256. Census: OwnImpactSqlTests.SB9_statement_stats_has_exactly_9_texts_for_1_to_256_handles (it calls
        /// <see cref="StatementStatsFor"/> for every count, not a regex).</summary>
        internal static int HandleBucket(int count)
        {
            if (count < 1 || count > MaxHandles) throw new ArgumentOutOfRangeException(nameof(count));
            var bucket = 1;
            while (bucket < count) bucket <<= 1;
            return bucket;
        }

        /// <summary>SB-9: the values of the parameters @h0, @h1 ...: the handles, then NULL fillers up to
        /// <see cref="HandleBucket"/>. A NULL filler matches no row (<c>qs.sql_handle = NULL</c> is never true). Test:
        /// OwnImpactSqlTests.SB9_handles_are_padded_with_null_fillers_to_the_next_power_of_two.</summary>
        internal static IReadOnlyList<byte[]?> PaddedHandles(IReadOnlyList<byte[]> handles)
        {
            var bucket = HandleBucket(handles.Count);
            var padded = new List<byte[]?>(bucket);
            padded.AddRange(handles);
            while (padded.Count < bucket) padded.Add(null);
            return padded;
        }

        /// <summary><see cref="StatementStats"/> for <paramref name="count"/> handles (1 to <see cref="MaxHandles"/>), with
        /// <see cref="HandleBucket"/> parameters (SB-9): only parameter NAMES are written into the text.</summary>
        internal static string StatementStatsFor(int count)
        {
            var bucket = HandleBucket(count);
            var values = new System.Text.StringBuilder();
            for (var i = 0; i < bucket; i++)
            {
                if (i > 0) values.Append(',');
                values.Append("(@h").Append(i.ToString(System.Globalization.CultureInfo.InvariantCulture)).Append(')');
            }
            return string.Format(System.Globalization.CultureInfo.InvariantCulture, StatementStats, values);
        }
    }
}
