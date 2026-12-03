/* In the name of God, the Merciful, the Compassionate */

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Data.SqlClient;
// Required for SqlServerConnectionFactory.CreateConnection(initialDatabase)
using SQLTriage.Data;
using SQLTriage.Data.Models;
using SQLTriage.Data.Services;

namespace SQLTriage.Data
{
    /// <summary>
    /// Real-time session data service that queries sys.dm_exec_sessions and
    /// sys.dm_exec_requests directly against the currently selected SQL Server.
    /// This bypasses CachingQueryExecutor — sessions are always live, never cached.
    /// Prefetch cache: unfiltered results are pre-warmed so the Live Monitor page
    /// loads instantly instead of waiting for the first SQL round-trip.
    /// </summary>
    public class SessionDataService
    {
        private readonly IDbConnectionFactory _connectionFactory;
        private readonly BlockingHistoryService? _blockingHistory;

        // Prefetch cache — keyed by server name (empty string = default connection).
        // Stores the last unfiltered result and its age. Max 60s stale before ignored.
        private readonly ConcurrentDictionary<string, (List<SessionInfo> Sessions, DateTime FetchedAt)> _prefetchCache = new(StringComparer.OrdinalIgnoreCase);
        private readonly ConcurrentDictionary<string, SemaphoreSlim> _prefetchLocks = new(StringComparer.OrdinalIgnoreCase);
        private const int PrefetchMaxAgeSeconds = 60;

        private string BuildLiveSessionsQuery(int topCount, bool hideSleeping, bool onlyBlocked, bool hideLowIO, string searchText = "")
        {
            var conditions = new List<string> { "s.is_user_process = 1" };

            if (hideSleeping)
                conditions.Add("s.status <> 'sleeping'");

            if (onlyBlocked)
                conditions.Add("(r.blocking_session_id > 0 OR blk.blocked_count > 0)");

            if (!string.IsNullOrWhiteSpace(searchText))
                conditions.Add("(s.login_name LIKE '%' + @SearchText + '%' OR s.host_name LIKE '%' + @SearchText + '%' OR s.program_name LIKE '%' + @SearchText + '%' OR DB_NAME(s.database_id) LIKE '%' + @SearchText + '%')");

            var whereClause = conditions.Any() ? "WHERE " + string.Join(" AND ", conditions) : "";

            // INV-S1 (lane live-pain-now, 2026-09-27): EXACTLY ONE ROW PER session_id. The request side is
            // ONE row per session - a blocked request first, else the longest-running - because a
            // MARS session can hold several requests, and the plain LEFT JOIN this replaced repeated the session
            // once per request (PROVED on OLD2017 and NEW2022; SessionBubbleView then threw on the
            // repeated key).
            // K4 (W3-04, lane antigravity-waves-1-7-land): that one row is picked by ROW_NUMBER() ... rn = 1 over
            // ONE read of sys.dm_exec_requests, joined once. It was an OUTER APPLY of TOP (1), which reads the
            // requests once per session row. Census: CorrelatedExecRequestsEliminationTests. Live proof: SessionsMarsLiveTests. Defence in depth behind it:
            // SessionBubbleLayout.Dedupe (SessionBubbleLayoutTests).
            // INV-S2: LogicalReads is s.logical_reads (it was s.reads, the PHYSICAL count) and
            // MemoryUsageKB is memory_usage x 8 (memory_usage is 8-KB pages).
            // ORDER BY has SessionTriageOrder's groups but ranks inside them by the DIRECT blocked count; the page
            // ranks by the whole chain first (BlockingChainCount.Annotate, after this read), and the chain needs
            // recursion, so it stays out of this SQL. TOP therefore keeps the first rows by direct count: on a server
            // with more than TOP head or blocked rows the kept set can differ from the page's first ranks.
            // SessionTriageOrderTests pins the comparer.
            // Blocked counts are COUNT(DISTINCT session_id): a parallel or MARS request is several rows.
            return $@"
SELECT TOP ({topCount})
    s.session_id AS SPID,
    s.login_name AS LoginName,
    ISNULL(s.host_name, '') AS HostName,
    ISNULL(DB_NAME(s.database_id), '') AS DatabaseName,
    s.status AS SessionStatus,
    s.cpu_time AS CpuTime,
    s.logical_reads AS LogicalReads,
    s.reads AS PhysicalReads,
    s.writes AS Writes,
    s.open_transaction_count AS OpenTransactionCount,
    r.status AS RequestStatus,
    r.command AS Command,
    r.wait_type AS WaitType,
    ISNULL(r.wait_time, 0) AS WaitTime,
    ISNULL(r.blocking_session_id, 0) AS BlockingSessionId,
    ISNULL(r.total_elapsed_time, 0) AS TotalElapsedTime,
    ISNULL(s.program_name, '') AS ProgramName,
    t.text AS QueryText,
    s.memory_usage * 8 AS MemoryUsageKB,
    ISNULL(r.row_count, 0) AS [RowCount],
    CAST(ISNULL(blk.blocked_count, 0) AS int) AS BlockedCount,
    CAST(CASE WHEN ISNULL(blk.blocked_count, 0) > 0 AND ISNULL(r.blocking_session_id, 0) = 0 THEN 1 ELSE 0 END AS bit) AS IsHeadBlocker,
    DATEDIFF(SECOND, tx.tran_begin_time, GETDATE()) AS TranAgeSec,
    CASE WHEN r.session_id IS NULL AND s.last_request_end_time > DATEADD(YEAR, -10, GETDATE())
         THEN DATEDIFF(SECOND, s.last_request_end_time, GETDATE()) END AS IdleSec,
    '(' + CAST(r.wait_time AS nvarchar(12)) + N'ms)' + r.wait_type + ISNULL(N':' + NULLIF(r.wait_resource, N''), N'') AS WaitInfo,
    CAST(r.cpu_time AS bigint) AS RequestCpuMs,
    CAST(r.logical_reads AS bigint) AS RequestLogicalReads,
    CAST(r.percent_complete AS float) AS PercentComplete,
    CAST(mg.requested_memory_kb AS bigint) AS GrantRequestedKB,
    CAST(mg.granted_memory_kb AS bigint) AS GrantGrantedKB,
    CAST(CASE WHEN mg.request_time IS NOT NULL AND mg.grant_time IS NULL THEN 1 ELSE 0 END AS bit) AS WaitingForGrant,
    CAST(tdb.tempdb_alloc_kb AS bigint) AS TempdbAllocKB,
    CAST(tdb.tempdb_current_kb AS bigint) AS TempdbCurrentKB,
    CASE WHEN r.statement_end_offset = -1
             THEN SUBSTRING(t.text, (r.statement_start_offset / 2) + 1, 2147483647)
         WHEN r.statement_end_offset >= r.statement_start_offset
             THEN SUBSTRING(t.text, (r.statement_start_offset / 2) + 1, ((r.statement_end_offset - r.statement_start_offset) / 2) + 1)
    END AS CurrentStatement,
    LEFT(ib.event_info, 4000) AS InputBuffer
FROM sys.dm_exec_sessions s WITH (NOLOCK)
LEFT JOIN (SELECT rq.*, ROW_NUMBER() OVER (PARTITION BY rq.session_id
                      ORDER BY CASE WHEN rq.blocking_session_id > 0 THEN 0 ELSE 1 END, rq.total_elapsed_time DESC) AS rn
           FROM sys.dm_exec_requests rq WITH (NOLOCK)) r ON r.session_id = s.session_id AND r.rn = 1
OUTER APPLY sys.dm_exec_sql_text(r.sql_handle) t
LEFT JOIN (SELECT br.blocking_session_id, COUNT(DISTINCT br.session_id) AS blocked_count
           FROM sys.dm_exec_requests br WITH (NOLOCK)
           WHERE br.blocking_session_id > 0 AND br.session_id <> br.blocking_session_id
           GROUP BY br.blocking_session_id) blk ON blk.blocking_session_id = s.session_id
OUTER APPLY (SELECT MIN(at.transaction_begin_time) AS tran_begin_time
             FROM sys.dm_tran_session_transactions st WITH (NOLOCK)
             JOIN sys.dm_tran_active_transactions at WITH (NOLOCK) ON at.transaction_id = st.transaction_id
             WHERE st.session_id = s.session_id) tx
OUTER APPLY (SELECT SUM(g.requested_memory_kb) AS requested_memory_kb, SUM(g.granted_memory_kb) AS granted_memory_kb,
                    MIN(g.request_time) AS request_time, MAX(g.grant_time) AS grant_time
             FROM sys.dm_exec_query_memory_grants g WITH (NOLOCK)
             WHERE g.session_id = s.session_id AND g.request_id = r.request_id) mg
OUTER APPLY (SELECT SUM(x.alloc) * 8 AS tempdb_alloc_kb, SUM(x.alloc - x.dealloc) * 8 AS tempdb_current_kb
             FROM (SELECT u.user_objects_alloc_page_count + u.internal_objects_alloc_page_count AS alloc,
                          u.user_objects_dealloc_page_count + u.internal_objects_dealloc_page_count AS dealloc
                   FROM sys.dm_db_session_space_usage u WITH (NOLOCK) WHERE u.session_id = s.session_id
                   UNION ALL
                   SELECT k.user_objects_alloc_page_count + k.internal_objects_alloc_page_count,
                          k.user_objects_dealloc_page_count + k.internal_objects_dealloc_page_count
                   FROM sys.dm_db_task_space_usage k WITH (NOLOCK) WHERE k.session_id = s.session_id) x) tdb
OUTER APPLY (SELECT ib0.event_info FROM sys.dm_exec_input_buffer(s.session_id, NULL) ib0
             WHERE r.session_id IS NULL AND s.open_transaction_count > 0) ib
{whereClause}
ORDER BY
    CASE WHEN ISNULL(blk.blocked_count, 0) > 0 AND ISNULL(r.blocking_session_id, 0) = 0 THEN 0
         WHEN ISNULL(r.blocking_session_id, 0) > 0 THEN 1
         WHEN s.status = N'sleeping' AND s.open_transaction_count > 0 THEN 2
         WHEN r.session_id IS NOT NULL THEN 3
         ELSE 4 END,
    ISNULL(blk.blocked_count, 0) DESC,
    DATEDIFF(SECOND, tx.tran_begin_time, GETDATE()) DESC,
    r.total_elapsed_time DESC,
    s.cpu_time + s.logical_reads + s.writes DESC,
    s.session_id";
        }

        public SessionDataService(
            IDbConnectionFactory connectionFactory,
            BlockingHistoryService? blockingHistory = null)
        {
            _connectionFactory = connectionFactory;
            _blockingHistory = blockingHistory;
        }

        /// <summary>
        /// Pre-warms the session cache for the given server so the first page load is instant.
        /// Safe to call fire-and-forget. No-ops if a prefetch is already in progress for this server.
        /// </summary>
        public async Task PrefetchAsync(string serverName = "")
        {
            var lockObj = _prefetchLocks.GetOrAdd(serverName, _ => new SemaphoreSlim(1, 1));
            if (!await lockObj.WaitAsync(0))
                return; // already prefetching — skip

            try
            {
                var sessions = await FetchSessionsAsync(100, false, false, false, "");
                _prefetchCache[serverName] = (sessions, DateTime.UtcNow);
            }
            catch
            {
                // Prefetch failures are silent — page will just do a live fetch
            }
            finally
            {
                lockObj.Release();
            }
        }

        /// <summary>
        /// Fetches all live user sessions from the currently connected SQL Server instance.
        /// Returns prefetched data immediately (if fresh) and kicks off a background refresh.
        /// Uses master database for live session DMVs which are server-scoped.
        /// ENHANCEMENT: Added server-side filtering, memory usage, row count, and search.
        /// </summary>
        public async Task<List<SessionInfo>> GetLiveSessionsAsync(
            int topCount = 100,
            bool hideSleeping = false,
            bool onlyBlocked = false,
            bool hideLowIO = false,
            string searchText = "")
        {
            // For the default unfiltered query, return cached data instantly if fresh,
            // then schedule a background refresh to update the cache for next time.
            bool isDefaultQuery = !hideSleeping && !onlyBlocked && !hideLowIO && string.IsNullOrEmpty(searchText) && topCount == 100;
            if (isDefaultQuery && _prefetchCache.TryGetValue("", out var cached)
                && (DateTime.UtcNow - cached.FetchedAt).TotalSeconds <= PrefetchMaxAgeSeconds)
            {
                // Return cached data immediately; refresh in background for next call
                _ = Task.Run(async () => await PrefetchAsync(""));
                return cached.Sessions;
            }

            return await FetchSessionsAsync(topCount, hideSleeping, onlyBlocked, hideLowIO, searchText);
        }

        private async Task<List<SessionInfo>> FetchSessionsAsync(
            int topCount, bool hideSleeping, bool onlyBlocked, bool hideLowIO, string searchText)
        {
            var sessions = new List<SessionInfo>();

            using var conn = _connectionFactory is SqlServerConnectionFactory sqlFactory
                ? (SqlConnection)sqlFactory.CreateConnection("master")
                : (SqlConnection)_connectionFactory.CreateConnection();
            await conn.OpenAsync();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = SqlSessionSafety.DefaultPrefix + BuildLiveSessionsQuery(topCount, hideSleeping, onlyBlocked, hideLowIO, searchText);
            cmd.CommandTimeout = 30;

            if (!string.IsNullOrWhiteSpace(searchText))
            {
                var searchParam = cmd.CreateParameter();
                searchParam.ParameterName = "@SearchText";
                searchParam.Value = searchText;
                cmd.Parameters.Add(searchParam);
            }

            using var reader = await cmd.ExecuteReaderAsync();
            while (await reader.ReadAsync())
            {
                sessions.Add(new SessionInfo
                {
                    SPID = reader.GetInt16(reader.GetOrdinal("SPID")),
                    LoginName = reader.GetString(reader.GetOrdinal("LoginName")),
                    HostName = reader.GetString(reader.GetOrdinal("HostName")),
                    DatabaseName = reader.GetString(reader.GetOrdinal("DatabaseName")),
                    SessionStatus = reader.GetString(reader.GetOrdinal("SessionStatus")),
                    CpuTime = reader.GetInt32(reader.GetOrdinal("CpuTime")),
                    LogicalReads = reader.GetInt64(reader.GetOrdinal("LogicalReads")),
                    PhysicalReads = reader.GetInt64(reader.GetOrdinal("PhysicalReads")),
                    Writes = reader.GetInt64(reader.GetOrdinal("Writes")),
                    OpenTransactionCount = reader.GetInt32(reader.GetOrdinal("OpenTransactionCount")),
                    RequestStatus = reader.IsDBNull(reader.GetOrdinal("RequestStatus")) ? null : reader.GetString(reader.GetOrdinal("RequestStatus")),
                    Command = reader.IsDBNull(reader.GetOrdinal("Command")) ? null : reader.GetString(reader.GetOrdinal("Command")),
                    WaitType = reader.IsDBNull(reader.GetOrdinal("WaitType")) ? null : reader.GetString(reader.GetOrdinal("WaitType")),
                    WaitTime = reader.GetInt32(reader.GetOrdinal("WaitTime")),
                    BlockingSessionId = reader.GetInt16(reader.GetOrdinal("BlockingSessionId")),
                    TotalElapsedTime = reader.GetInt32(reader.GetOrdinal("TotalElapsedTime")),
                    ProgramName = reader.GetString(reader.GetOrdinal("ProgramName")),
                    QueryText = reader.IsDBNull(reader.GetOrdinal("QueryText")) ? null : reader.GetString(reader.GetOrdinal("QueryText")),
                    MemoryUsageKB = reader.GetInt32(reader.GetOrdinal("MemoryUsageKB")),
                    RowCount = reader.GetInt64(reader.GetOrdinal("RowCount")),
                    BlockedCount = reader.GetInt32(reader.GetOrdinal("BlockedCount")),
                    IsHeadBlocker = reader.GetBoolean(reader.GetOrdinal("IsHeadBlocker")),
                    TranAgeSec = NullableInt32(reader, "TranAgeSec"),
                    IdleSec = NullableInt32(reader, "IdleSec"),
                    WaitInfo = NullableString(reader, "WaitInfo"),
                    RequestCpuMs = NullableInt64(reader, "RequestCpuMs"),
                    RequestLogicalReads = NullableInt64(reader, "RequestLogicalReads"),
                    PercentComplete = reader.IsDBNull(reader.GetOrdinal("PercentComplete")) ? null : reader.GetDouble(reader.GetOrdinal("PercentComplete")),
                    GrantRequestedKB = NullableInt64(reader, "GrantRequestedKB"),
                    GrantGrantedKB = NullableInt64(reader, "GrantGrantedKB"),
                    WaitingForGrant = reader.GetBoolean(reader.GetOrdinal("WaitingForGrant")),
                    TempdbAllocKB = NullableInt64(reader, "TempdbAllocKB"),
                    TempdbCurrentKB = NullableInt64(reader, "TempdbCurrentKB"),
                    CurrentStatement = NullableString(reader, "CurrentStatement"),
                    InputBuffer = NullableString(reader, "InputBuffer")
                });
            }

            // One meaning of "blocks N sessions" on every page (fix round 2 C3): the chain beneath each head.
            BlockingChainCount.Annotate(sessions);
            return sessions;
        }

        private static int? NullableInt32(SqlDataReader reader, string column)
        {
            var i = reader.GetOrdinal(column);
            return reader.IsDBNull(i) ? null : reader.GetInt32(i);
        }

        private static long? NullableInt64(SqlDataReader reader, string column)
        {
            var i = reader.GetOrdinal(column);
            return reader.IsDBNull(i) ? null : reader.GetInt64(i);
        }

        private static string? NullableString(SqlDataReader reader, string column)
        {
            var i = reader.GetOrdinal(column);
            return reader.IsDBNull(i) ? null : reader.GetString(i);
        }

        /// <summary>
        /// Gets detailed blocking information from sys.dm_os_waiting_tasks for more accurate chain.
        /// When <paramref name="serverName"/> is supplied and <see cref="BlockingHistoryService"/>
        /// is registered, each pair is persisted for forensics (noise threshold: 5 s).
        /// </summary>
        public async Task<List<BlockingInfo>> GetBlockingChainAsync(string? serverName = null)
        {
            var blockers = new List<BlockingInfo>();

            // Use SqlConnection for async support
            using var conn = await _connectionFactory.CreateConnectionAsync();
            if (conn is not SqlConnection sqlConn)
                throw new InvalidOperationException("GetBlockingChainAsync requires a SQL Server connection.");

            await sqlConn.OpenAsync();
            sqlConn.ChangeDatabase("master");
            using var cmd = sqlConn.CreateCommand();
            cmd.CommandText = SqlSessionSafety.DefaultPrefix + @"
                SELECT
                    CAST(wt.blocking_session_id AS INT) AS BlockingSPID,
                    CAST(wt.session_id AS INT)          AS BlockedSPID,
                    wt.wait_duration_ms             AS WaitDurationMs,
                    wt.wait_type                    AS WaitType,
                    s_blocker.login_name            AS BlockerLogin,
                    s_blocked.login_name            AS BlockedLogin,
                    DB_NAME(r_blocker.database_id)  AS BlockerDatabase,
                    DB_NAME(r_blocked.database_id)  AS BlockedDatabase,
                    LEFT(CONVERT(NVARCHAR(MAX), ib_blocker.[event_info]), 2000) AS BlockerSqlText,
                    LEFT(CONVERT(NVARCHAR(MAX), ib_blocked.[event_info]),  2000) AS BlockedSqlText
                FROM sys.dm_os_waiting_tasks wt WITH (NOLOCK)
                -- blocker session info
                LEFT JOIN sys.dm_exec_sessions   s_blocker WITH (NOLOCK) ON s_blocker.session_id = wt.blocking_session_id
                LEFT JOIN sys.dm_exec_requests   r_blocker WITH (NOLOCK) ON r_blocker.session_id = wt.blocking_session_id
                -- blocked session info
                LEFT JOIN sys.dm_exec_sessions   s_blocked WITH (NOLOCK) ON s_blocked.session_id = wt.session_id
                LEFT JOIN sys.dm_exec_requests   r_blocked WITH (NOLOCK) ON r_blocked.session_id = wt.session_id
                -- SQL text via dm_exec_input_buffer (works for sleeping blockers with no active request)
                OUTER APPLY sys.dm_exec_input_buffer(wt.blocking_session_id, NULL) ib_blocker
                OUTER APPLY sys.dm_exec_input_buffer(wt.session_id,          NULL) ib_blocked
                WHERE wt.blocking_session_id IS NOT NULL
                  AND wt.blocking_session_id > 0";
            cmd.CommandTimeout = 15;

            using var reader = await cmd.ExecuteReaderAsync();
            while (await reader.ReadAsync())
            {
                blockers.Add(new BlockingInfo
                {
                    BlockingSPID = reader.GetInt32(reader.GetOrdinal("BlockingSPID")),
                    BlockedSPID = reader.GetInt32(reader.GetOrdinal("BlockedSPID")),
                    WaitDurationMs = reader.GetInt64(reader.GetOrdinal("WaitDurationMs")),
                    WaitType = reader.IsDBNull(reader.GetOrdinal("WaitType")) ? null : reader.GetString(reader.GetOrdinal("WaitType")),
                    BlockerLogin = reader.IsDBNull(reader.GetOrdinal("BlockerLogin")) ? null : reader.GetString(reader.GetOrdinal("BlockerLogin")),
                    BlockedLogin = reader.IsDBNull(reader.GetOrdinal("BlockedLogin")) ? null : reader.GetString(reader.GetOrdinal("BlockedLogin")),
                    BlockerDatabase = reader.IsDBNull(reader.GetOrdinal("BlockerDatabase")) ? null : reader.GetString(reader.GetOrdinal("BlockerDatabase")),
                    BlockedDatabase = reader.IsDBNull(reader.GetOrdinal("BlockedDatabase")) ? null : reader.GetString(reader.GetOrdinal("BlockedDatabase")),
                    BlockerSqlText = reader.IsDBNull(reader.GetOrdinal("BlockerSqlText")) ? null : reader.GetString(reader.GetOrdinal("BlockerSqlText")),
                    BlockedSqlText = reader.IsDBNull(reader.GetOrdinal("BlockedSqlText")) ? null : reader.GetString(reader.GetOrdinal("BlockedSqlText")),
                });
            }

            // Persist for forensics history — fire-and-forget, never blocks the caller.
            if (_blockingHistory != null && !string.IsNullOrEmpty(serverName) && blockers.Count > 0)
            {
                var capturedUtc = DateTime.UtcNow;
                _ = Task.Run(async () =>
                {
                    foreach (var b in blockers)
                    {
                        await _blockingHistory.RecordBlockingEventAsync(new BlockingEvent
                        {
                            ServerName = serverName,
                            CapturedUtc = capturedUtc,
                            BlockerSpid = b.BlockingSPID,
                            BlockedSpid = b.BlockedSPID,
                            WaitType = b.WaitType,
                            DurationSeconds = (int)(b.WaitDurationMs / 1000),
                            BlockerLogin = b.BlockerLogin,
                            BlockedLogin = b.BlockedLogin,
                            BlockerDatabase = b.BlockerDatabase,
                            BlockedDatabase = b.BlockedDatabase,
                            BlockerSqlText = b.BlockerSqlText,
                            BlockedSqlText = b.BlockedSqlText,
                        });
                    }
                });
            }

            return blockers;
        }

        /// <summary>
        /// Resolves a live plan from the request's own plan_handle, so callers never have to
        /// carry a handle around. Shared verbatim with
        /// <c>BlockingForensicsService.GetLivePlanForSpidAsync</c>, which runs the same text
        /// against a specific instance rather than the ambient connection — one const so the
        /// two can never drift (pinned by SessionPlanSqlParityTests).
        /// Takes a single <c>@Spid</c> parameter.
        /// </summary>
        internal const string LivePlanForSpidSql = @"
                SELECT CONVERT(NVARCHAR(MAX), qp.query_plan) AS PlanXml
                FROM sys.dm_exec_requests r WITH (NOLOCK)
                CROSS APPLY sys.dm_exec_query_plan(r.plan_handle) qp
                WHERE r.session_id = @Spid
                  AND qp.query_plan IS NOT NULL";

        /// <summary>
        /// Returns the XML query execution plan for a session that currently has an active request.
        /// Returns null if the session is sleeping or has no plan handle (plan not yet compiled).
        /// </summary>
        public async Task<string?> GetQueryPlanAsync(int spid)
        {
            using var conn = await _connectionFactory.CreateConnectionAsync();
            conn.ChangeDatabase("master");
            using var cmd = ((SqlConnection)conn).CreateCommand();
            cmd.CommandText = SqlSessionSafety.DefaultPrefix + LivePlanForSpidSql;
            cmd.CommandTimeout = 10;

            var p = cmd.CreateParameter();
            p.ParameterName = "@Spid";
            p.Value = spid;
            cmd.Parameters.Add(p);

            var result = await cmd.ExecuteScalarAsync();
            return result as string;
        }

        /// <summary>
        /// The post-KILL re-read. KILL returns when the engine ACCEPTS the request, not when the
        /// session is gone, so the only way to know what happened is to look.
        ///
        /// <para>LEFT JOIN, deliberately: a session that has finished its request but is still
        /// connected has a row in sys.dm_exec_sessions and none in sys.dm_exec_requests. That is
        /// still "not gone", and an INNER JOIN would report it as gone.</para>
        /// </summary>
        internal const string SessionAfterKillSql = @"
SELECT  s.session_id,
        r.status,
        r.percent_complete,
        r.estimated_completion_time
FROM    sys.dm_exec_sessions s
LEFT JOIN sys.dm_exec_requests r ON r.session_id = s.session_id
WHERE   s.session_id = @Spid;";

        /// <summary>
        /// Kill a session by SPID, then re-read it and report what actually happened.
        ///
        /// <para>pages-r1-10 (honesty hunt, 2026-08-28): this used to issue KILL and return, and
        /// the page announced "Session {spid} killed." as a green success on the next line. Proved
        /// live on .\new2022 by both verdict passes: KILL returned in 3-6 ms while the target sat
        /// at status='rollback' with an estimated completion of 1000-1500 seconds and was still in
        /// sys.dm_exec_sessions 18 seconds later. A destructive action was being reported complete
        /// on the strength of the statement returning.</para>
        ///
        /// <para>The KILL itself still throws on failure - that is the caller's error path and is
        /// unchanged. Only the CONFIRMATION is best-effort: if the re-read cannot be done, the
        /// outcome carries the reason and the caller must not claim success.</para>
        /// </summary>
        public async Task<SessionKillOutcome> KillSessionAsync(int spid)
        {
            using var connection = await _connectionFactory.CreateConnectionAsync();
            if (connection is not SqlConnection sqlConn)
                throw new InvalidOperationException("KillSession requires a SQL Server connection");
            using var cmd = new SqlCommand($"KILL {spid}", sqlConn) { CommandTimeout = 30 };
            await cmd.ExecuteNonQueryAsync();

            try
            {
                using var check = new SqlCommand(SessionAfterKillSql, sqlConn) { CommandTimeout = 10 };
                var p = check.CreateParameter();
                p.ParameterName = "@Spid";
                p.Value = spid;
                check.Parameters.Add(p);

                using var reader = await check.ExecuteReaderAsync();
                if (!await reader.ReadAsync())
                    return BuildKillOutcome(spid, hasRow: false, null, null, null);

                return BuildKillOutcome(
                    spid,
                    hasRow: true,
                    reader.IsDBNull(1) ? null : reader.GetValue(1),
                    reader.IsDBNull(2) ? null : reader.GetValue(2),
                    reader.IsDBNull(3) ? null : reader.GetValue(3));
            }
            catch (Exception ex)
            {
                // The KILL was accepted; only the confirmation failed. Saying so is the honest
                // outcome - falling back to "killed." would be the defect this method exists to fix.
                return new SessionKillOutcome(
                    spid, StillPresent: true, null, null, null, ConfirmationError: SafeErrorText.ForSharedStore(ex, null));
            }
        }

        /// <summary>
        /// Turns one row of <see cref="SessionAfterKillSql"/> (or its absence) into an outcome.
        ///
        /// <para>Internal (InternalsVisibleTo SQLTriage.Tests) and separate from the ADO plumbing
        /// so the live probe drives THIS code against a real rolling-back session rather than a
        /// copy of it. estimated_completion_time is milliseconds in the DMV; the outcome carries
        /// seconds, because the operator-facing sentence is written in seconds.</para>
        /// </summary>
        internal static SessionKillOutcome BuildKillOutcome(
            int spid, bool hasRow, object? status, object? percentComplete, object? estimatedMs)
        {
            if (!hasRow)
                return new SessionKillOutcome(spid, StillPresent: false, null, null, null);

            var statusText = status as string;
            double? percent = percentComplete is null ? null : Convert.ToDouble(percentComplete);
            int? etaSeconds = estimatedMs is null
                ? null
                : (int)(Convert.ToInt64(estimatedMs) / 1000);

            return new SessionKillOutcome(spid, StillPresent: true, statusText, percent, etaSeconds);
        }
    }
}
