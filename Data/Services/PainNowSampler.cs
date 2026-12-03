/* In the name of God, the Merciful, the Compassionate */

using System;
using System.Collections.Generic;
using System.Data;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Data.SqlClient;

namespace SQLTriage.Data.Services
{
    /// <summary>
    /// Reads a server's live state for "What hurts now" in ONE read-only batch (lane live-pain-now, stage B,
    /// 2026-09-27). INV-P3: one round trip; no WAITFOR, no Task.Delay window, no per-database loop, no
    /// dm_db_index_physical_stats, no dm_os_buffer_descriptors; SQL 2016+. Each section INSERTs into its own
    /// table variable inside its own TRY and records a failure into <c>@err</c>, then ONE fixed set of SELECTs
    /// returns the same fourteen result sets every time (R-M5: a CATCH output has a different shape, and a
    /// compile error aborts a whole batch, so the msdb and HADR reads are dynamic SQL). A permission failure
    /// (229, 300) therefore blanks only its own signal. Live proof: PainNowLiveTests (cost per run on OLD2017
    /// and NEW2022, and low-privilege isolation via EXECUTE AS LOGIN) and PainNowBlockingLiveTests (AG2).
    /// The batch starts with <see cref="SqlSessionSafety.DefaultPrefix"/> (SessionSafetyCensusTests).
    /// The change verification loop does NOT send this batch: it calls <see cref="SampleForChangeCheckAsync"/>, a second,
    /// smaller batch built from the same fragments (four result sets, no input buffer; lane change-plan-painnow-ib).
    /// </summary>
    public static class PainNowSampler
    {
        /// <summary>Section names as they appear in <c>@err</c> and <see cref="PainNowSnapshot.Unavailable"/>.</summary>
        public static class Sections
        {
            public const string Startup = "startup";
            public const string Waits = "waits";
            public const string Blocking = "blocking";
            public const string Workers = "workers";
            public const string Grants = "grants";
            public const string Storage = "storage";
            public const string Tempdb = "tempdb";
            public const string Log = "log";
            public const string Jobs = "jobs";
            public const string Ag = "ag";
            /// <summary>The SQL Agent job history limiter (lane bundle-agent-job-history-limiter-checks, 2026-11-19).</summary>
            public const string Limiter = "limiter";
        }

        // The SHARED fragments (lane change-plan-painnow-ib, R2): ONE source for the startup, waits and tempdb reads and their
        // result sets, which both batches send. Batch is built from them by constant concatenation, cut on line boundaries, and
        // its compiled text is the string it was before the split, byte for byte. ChangeCheckBatch is built from these pieces
        // and nothing else. PainNowChangeCheckSampleTests pins the order of the pieces inside Batch.
        /// <summary>SET NOCOUNT; the sample time; the scalars; the @err and @waits tables.</summary>
        internal const string HeadSql = @"SET NOCOUNT ON;
DECLARE @now datetime2(3) = SYSUTCDATETIME();
DECLARE @start datetime = NULL, @hadr int = NULL;
DECLARE @err TABLE (section nvarchar(16) NOT NULL, number int NOT NULL, message nvarchar(2048) NULL);
DECLARE @waits TABLE (wait_type nvarchar(60) NOT NULL, tasks bigint NOT NULL, wait_ms bigint NOT NULL, signal_ms bigint NOT NULL);
";
        /// <summary>The tempdb waiters table.</summary>
        internal const string DeclareTempdbSql = @"DECLARE @tdb TABLE (tasks int NOT NULL);
";
        /// <summary>sqlserver_start_time (a change means a restart).</summary>
        internal const string StartupSql = @"BEGIN TRY
    SELECT @start = sqlserver_start_time FROM sys.dm_os_sys_info;
END TRY BEGIN CATCH INSERT @err VALUES (N'startup', ERROR_NUMBER(), ERROR_MESSAGE()); END CATCH;

";
        /// <summary>sys.dm_os_wait_stats, raw and cumulative (INV-P1).</summary>
        internal const string WaitsSql = @"BEGIN TRY
    INSERT @waits (wait_type, tasks, wait_ms, signal_ms)
    SELECT wait_type, waiting_tasks_count, wait_time_ms, signal_wait_time_ms
    FROM sys.dm_os_wait_stats WHERE wait_time_ms > 0;
END TRY BEGIN CATCH INSERT @err VALUES (N'waits', ERROR_NUMBER(), ERROR_MESSAGE()); END CATCH;

";
        /// <summary>Tasks waiting on a tempdb page latch now.</summary>
        internal const string TempdbSql = @"BEGIN TRY
    INSERT @tdb (tasks)
    SELECT COUNT(*) FROM sys.dm_os_waiting_tasks
    WHERE wait_type LIKE N'PAGELATCH[_]%' AND resource_description LIKE N'2:%';
END TRY BEGIN CATCH INSERT @err VALUES (N'tempdb', ERROR_NUMBER(), ERROR_MESSAGE()); END CATCH;

";
        /// <summary>Result sets 1-3: the scalars, @err, the waits.</summary>
        internal const string SelectScalarsErrWaitsSql = @"SELECT @now AS sampled_utc, @start AS start_time, @hadr AS hadr;
SELECT section, number, message FROM @err;
SELECT wait_type, tasks, wait_ms, signal_ms FROM @waits;
";
        /// <summary>The tempdb waiters result set.</summary>
        internal const string SelectTempdbSql = @"SELECT tasks FROM @tdb;
";

        /// <summary>K14 (W2R2): the TOP of the failed-job read in <see cref="Batch"/>. A list that reaches it is worded
        /// "at least N" by PainNowAnalyzer.Jobs, never as the count. Guard: A2Tail2SiteTests (the SQL carries this number).</summary>
        internal const int JobFailureCap = 50;

        internal const string Batch = HeadSql + @"DECLARE @blk TABLE (blocked_spid int NOT NULL, blocker_spid int NOT NULL, wait_ms bigint NULL, wait_type nvarchar(60) NULL);
DECLARE @head TABLE (spid int NOT NULL, status nvarchar(30) NULL, open_tran int NULL, has_request bit NOT NULL,
    login_name nvarchar(128) NULL, host_name nvarchar(128) NULL, program_name nvarchar(128) NULL, db nvarchar(128) NULL,
    idle_sec int NULL, input_buffer nvarchar(200) NULL);
DECLARE @wrk TABLE (threadpool_waiters int NOT NULL, schedulers int NOT NULL, runnable bigint NOT NULL);
DECLARE @grant TABLE (session_id int NOT NULL, wait_ms bigint NULL, requested_kb bigint NULL);
DECLARE @io TABLE (database_id int NOT NULL, file_id int NOT NULL, db nvarchar(128) NULL, file_name nvarchar(128) NULL,
    is_log bit NOT NULL, reads bigint NOT NULL, read_stall_ms bigint NOT NULL, writes bigint NOT NULL, write_stall_ms bigint NOT NULL);
" + DeclareTempdbSql + @"DECLARE @log TABLE (db nvarchar(128) NOT NULL, pct int NOT NULL, reuse_wait nvarchar(60) NULL, can_grow bit NOT NULL);
DECLARE @jobs TABLE (job_name nvarchar(128) NOT NULL, ended datetime NOT NULL, message nvarchar(512) NULL);
DECLARE @ag TABLE (ag_name nvarchar(128) NULL, replica nvarchar(256) NULL, db nvarchar(128) NULL, health nvarchar(60) NULL, state nvarchar(60) NULL);
DECLARE @lim TABLE (history_rows bigint NULL, executions bigint NULL, cpu_us bigint NULL, cached_time datetime NULL);
DECLARE @limreq TABLE (session_id int NOT NULL, elapsed_ms bigint NOT NULL, cpu_ms bigint NOT NULL, blocker_spid int NOT NULL,
    wait_type nvarchar(60) NULL, open_tran int NOT NULL, waiters int NOT NULL, longest_waiter_ms bigint NOT NULL);

" + StartupSql + WaitsSql + @"BEGIN TRY
    INSERT @blk (blocked_spid, blocker_spid, wait_ms, wait_type)
    SELECT w.session_id, w.blocking_session_id, MAX(w.wait_duration_ms), MAX(w.wait_type)
    FROM sys.dm_os_waiting_tasks w
    WHERE w.blocking_session_id > 0 AND w.session_id IS NOT NULL AND w.blocking_session_id <> w.session_id
    GROUP BY w.session_id, w.blocking_session_id;

    INSERT @head (spid, status, open_tran, has_request, login_name, host_name, program_name, db, idle_sec, input_buffer)
    SELECT s.session_id, s.status, s.open_transaction_count,
           CASE WHEN req.session_id IS NOT NULL THEN 1 ELSE 0 END,
           s.login_name, s.host_name, s.program_name, DB_NAME(s.database_id),
           CASE WHEN s.last_request_end_time > DATEADD(YEAR, -10, GETDATE())
                THEN DATEDIFF(SECOND, s.last_request_end_time, GETDATE()) END,
           LEFT(ib.event_info, 200)
    FROM sys.dm_exec_sessions s
    LEFT JOIN (SELECT DISTINCT r.session_id FROM sys.dm_exec_requests r) req
      ON req.session_id = s.session_id
    OUTER APPLY (SELECT ib0.event_info FROM sys.dm_exec_input_buffer(s.session_id, NULL) ib0
                 WHERE req.session_id IS NULL) ib
    WHERE s.session_id IN (SELECT b.blocker_spid FROM @blk b)
      AND s.session_id NOT IN (SELECT b.blocked_spid FROM @blk b);
END TRY BEGIN CATCH INSERT @err VALUES (N'blocking', ERROR_NUMBER(), ERROR_MESSAGE()); END CATCH;

BEGIN TRY
    INSERT @wrk (threadpool_waiters, schedulers, runnable)
    SELECT (SELECT COUNT(*) FROM sys.dm_os_waiting_tasks WHERE wait_type = N'THREADPOOL'),
           COUNT(*), ISNULL(SUM(CAST(runnable_tasks_count AS bigint)), 0)
    FROM sys.dm_os_schedulers WHERE status = N'VISIBLE ONLINE';
END TRY BEGIN CATCH INSERT @err VALUES (N'workers', ERROR_NUMBER(), ERROR_MESSAGE()); END CATCH;

BEGIN TRY
    INSERT @grant (session_id, wait_ms, requested_kb)
    SELECT session_id, wait_time_ms, requested_memory_kb FROM sys.dm_exec_query_memory_grants WHERE grant_time IS NULL;
END TRY BEGIN CATCH INSERT @err VALUES (N'grants', ERROR_NUMBER(), ERROR_MESSAGE()); END CATCH;

BEGIN TRY
    INSERT @io (database_id, file_id, db, file_name, is_log, reads, read_stall_ms, writes, write_stall_ms)
    SELECT v.database_id, v.file_id, DB_NAME(v.database_id), mf.name, CASE WHEN mf.type = 1 THEN 1 ELSE 0 END,
           v.num_of_reads, v.io_stall_read_ms, v.num_of_writes, v.io_stall_write_ms
    FROM sys.dm_io_virtual_file_stats(NULL, NULL) v
    JOIN sys.master_files mf ON mf.database_id = v.database_id AND mf.file_id = v.file_id;
    -- A login without the permission sys.master_files documents sees fewer rows and NO error (PROVED 2026-09-27 as
    -- sqlt_novad: 0 files). Say so rather than judge part of the server as the whole. The PERMISSION is tested, not
    -- a row count: SQL 2022 lists 4 files in dm_io_virtual_file_stats that no sys.master_files row names even for a
    -- sysadmin (internal databases, PROVED the same day), so a count cannot tell a hidden file from an internal one.
    IF HAS_PERMS_BY_NAME(NULL, NULL, 'VIEW ANY DEFINITION') = 0
       AND HAS_PERMS_BY_NAME(NULL, NULL, 'ALTER ANY DATABASE') = 0
       AND HAS_PERMS_BY_NAME(N'master', N'DATABASE', N'CREATE DATABASE') = 0
        INSERT @err VALUES (N'storage', 0, N'not every database file is visible to this login; sys.master_files needs VIEW ANY DEFINITION');
END TRY BEGIN CATCH INSERT @err VALUES (N'storage', ERROR_NUMBER(), ERROR_MESSAGE()); END CATCH;

" + TempdbSql + @"BEGIN TRY
    INSERT @log (db, pct, reuse_wait, can_grow)
    SELECT d.name, CAST(pc.cntr_value AS int), d.log_reuse_wait_desc,
           CASE WHEN EXISTS (SELECT 1 FROM sys.master_files mf
                             WHERE mf.database_id = d.database_id AND mf.type = 1 AND mf.growth <> 0
                               AND (mf.max_size = -1 OR mf.size < mf.max_size)) THEN 1 ELSE 0 END
    FROM sys.dm_os_performance_counters pc
    JOIN sys.databases d ON d.name COLLATE DATABASE_DEFAULT = RTRIM(pc.instance_name) COLLATE DATABASE_DEFAULT
    WHERE pc.counter_name = N'Percent Log Used' AND pc.object_name LIKE N'%:Databases%';
    -- sys.databases hides databases a login without VIEW ANY DATABASE does not own, again with NO error
    -- (PROVED 2026-09-27 as sqlt_novad: 2 of 11 databases visible). Partial is not checked.
    IF HAS_PERMS_BY_NAME(NULL, NULL, 'VIEW ANY DATABASE') = 0
        INSERT @err VALUES (N'log', 0, N'only the databases this login owns are visible (sys.databases needs VIEW ANY DATABASE)');
END TRY BEGIN CATCH INSERT @err VALUES (N'log', ERROR_NUMBER(), ERROR_MESSAGE()); END CATCH;

BEGIN TRY
    INSERT @jobs (job_name, ended, message)
    EXEC sys.sp_executesql N'
        SELECT TOP (50) j.name, x.ended, LEFT(h.message, 512)
        FROM msdb.dbo.sysjobhistory h
        JOIN msdb.dbo.sysjobs j ON j.job_id = h.job_id
        CROSS APPLY (SELECT DATEADD(SECOND,
                         (h.run_duration / 10000) * 3600 + ((h.run_duration / 100) % 100) * 60 + h.run_duration % 100,
                         DATEADD(SECOND, (h.run_time / 10000) * 3600 + ((h.run_time / 100) % 100) * 60 + h.run_time % 100,
                                 CONVERT(datetime, CONVERT(char(8), h.run_date), 112))) AS ended) x
        WHERE h.step_id = 0 AND h.run_status = 0
          AND h.run_date >= CONVERT(int, CONVERT(char(8), DATEADD(DAY, -2, GETDATE()), 112))
          AND x.ended >= DATEADD(MINUTE, -@window, GETDATE())
        ORDER BY x.ended DESC', N'@window int', @window = @jobWindowMin;
END TRY BEGIN CATCH INSERT @err VALUES (N'jobs', ERROR_NUMBER(), ERROR_MESSAGE()); END CATCH;

BEGIN TRY
    SET @hadr = ISNULL(CONVERT(int, SERVERPROPERTY('IsHadrEnabled')), 0);
    IF @hadr = 1
        INSERT @ag (ag_name, replica, db, health, state)
        EXEC sys.sp_executesql N'
            SELECT ag.name, ar.replica_server_name, DB_NAME(drs.database_id),
                   drs.synchronization_health_desc, drs.synchronization_state_desc
            FROM sys.dm_hadr_database_replica_states drs
            JOIN sys.availability_groups ag ON ag.group_id = drs.group_id
            JOIN sys.availability_replicas ar ON ar.replica_id = drs.replica_id
            WHERE drs.synchronization_health <> 2';
END TRY BEGIN CATCH SET @hadr = NULL; INSERT @err VALUES (N'ag', ERROR_NUMBER(), ERROR_MESSAGE()); END CATCH;

BEGIN TRY
    -- The SQL Agent job history limiter (lane bundle-agent-job-history-limiter-checks, 2026-11-19). One @lim row means
    -- the section was read on an engine it applies to. No row and no @err row means not applicable: Express (4) and
    -- Azure SQL Database (5) have no SQL Server Agent, so that test comes first, before the permission test (a character
    -- tripwire: PainNowJobHistoryLimiterTests.The_limiter_section_tests_the_engine_edition_before_the_permission).
    -- A request counts as the limiter when the statement it runs belongs to msdb.dbo.sp_jobhistory_row_limiter.
    -- PROVED 2026-11-19 on SQL Server 2017 and 2022: SQL Agent's own call, nested inside sp_sqlagent_log_jobhistory,
    -- matches. The row count comes from partition statistics, never a count of the table, and the msdb name is
    -- dynamic SQL like the jobs read above.
    IF ISNULL(CONVERT(int, SERVERPROPERTY('EngineEdition')), -1) NOT IN (4, 5)
    BEGIN
        IF HAS_PERMS_BY_NAME(NULL, NULL, 'VIEW SERVER STATE') = 0
            INSERT @err VALUES (N'limiter', 0, N'not visible to this login: needs VIEW SERVER STATE');
        ELSE IF CONVERT(int, SERVERPROPERTY('EngineEdition')) = 8
            INSERT @err VALUES (N'limiter', 0, N'not proved on Azure SQL Managed Instance');
        ELSE IF CONVERT(int, SERVERPROPERTY('EngineEdition')) IN (2, 3) AND @@VERSION LIKE N'%on Linux%'
            INSERT @err VALUES (N'limiter', 0, N'not proved on SQL Server on Linux');
        ELSE IF ISNULL(CONVERT(int, SERVERPROPERTY('EngineEdition')), -1) NOT IN (2, 3, 4, 5)
            INSERT @err VALUES (N'limiter', 0, N'not proved on this engine edition');
        ELSE IF CONVERT(int, SERVERPROPERTY('EngineEdition')) IN (2, 3)
        BEGIN
            IF OBJECT_ID(N'msdb.dbo.sp_jobhistory_row_limiter') IS NULL
                INSERT @err VALUES (N'limiter', 0, N'msdb.dbo.sp_jobhistory_row_limiter is not visible to this login');
            ELSE
            BEGIN
                INSERT @limreq (session_id, elapsed_ms, cpu_ms, blocker_spid, wait_type, open_tran, waiters, longest_waiter_ms)
                SELECT r.session_id, r.total_elapsed_time, r.cpu_time, ISNULL(r.blocking_session_id, 0), r.wait_type,
                       ISNULL(r.open_transaction_count, 0),
                       ISNULL(w.waiters, 0),
                       ISNULL(w.longest_waiter_ms, 0)
                FROM sys.dm_exec_requests r
                CROSS APPLY sys.dm_exec_sql_text(r.sql_handle) st
                LEFT JOIN (SELECT w.blocking_session_id, COUNT(*) AS waiters, MAX(CAST(w.wait_time AS bigint)) AS longest_waiter_ms
                           FROM sys.dm_exec_requests w
                           WHERE w.blocking_session_id <> 0
                           GROUP BY w.blocking_session_id) w ON w.blocking_session_id = r.session_id
                WHERE st.dbid = DB_ID(N'msdb') AND st.objectid = OBJECT_ID(N'msdb.dbo.sp_jobhistory_row_limiter')
                  AND r.session_id <> @@SPID;

                INSERT @lim (history_rows, executions, cpu_us, cached_time)
                EXEC sys.sp_executesql N'
                    SELECT (SELECT SUM(ps.row_count) FROM msdb.sys.dm_db_partition_stats ps
                            WHERE ps.object_id = OBJECT_ID(N''msdb.dbo.sysjobhistory'') AND ps.index_id IN (0, 1)),
                           x.executions, x.cpu_us, x.cached_time
                    FROM (SELECT SUM(p.execution_count) AS executions, SUM(p.total_worker_time) AS cpu_us, MIN(p.cached_time) AS cached_time
                          FROM sys.dm_exec_procedure_stats p
                          WHERE p.database_id = DB_ID(N''msdb'')
                            AND p.object_id = OBJECT_ID(N''msdb.dbo.sp_jobhistory_row_limiter'')) x';
            END
        END
    END
END TRY BEGIN CATCH INSERT @err VALUES (N'limiter', ERROR_NUMBER(), ERROR_MESSAGE()); END CATCH;

" + SelectScalarsErrWaitsSql + @"SELECT blocked_spid, blocker_spid, wait_ms, wait_type FROM @blk;
SELECT spid, status, open_tran, has_request, login_name, host_name, program_name, db, idle_sec, input_buffer FROM @head;
SELECT threadpool_waiters, schedulers, runnable FROM @wrk;
SELECT session_id, wait_ms, requested_kb FROM @grant;
SELECT database_id, file_id, db, file_name, is_log, reads, read_stall_ms, writes, write_stall_ms FROM @io;
" + SelectTempdbSql + @"SELECT db, pct, reuse_wait, can_grow FROM @log;
SELECT job_name, ended, message FROM @jobs;
SELECT ag_name, replica, db, health, state FROM @ag;
SELECT history_rows, executions, cpu_us, cached_time FROM @lim;
SELECT session_id, elapsed_ms, cpu_ms, blocker_spid, wait_type, open_tran, waiters, longest_waiter_ms FROM @limreq;";

        /// <summary>
        /// The change verification loop's sample (lane change-plan-painnow-ib, 2026-10-23).
        ///
        /// <para><b>INVARIANT: no read made for the change verification loop returns statement or query text</b> (no input
        /// buffer, no event_info, no text or stmt_text, no plan, no handle), and this sample reads ONLY what the loop
        /// consumes: the server's UTC time (it bounds the Query Store, autogrowth and backup windows), sqlserver_start_time,
        /// the waits and the tempdb page-latch waiters, each with its own @err row. It is built from the shared fragments
        /// above and nothing else, so it is one round trip with fixed result sets like <see cref="Batch"/> (INV-P3), and it
        /// never reads the head blocker's input buffer that the panel shows. Census: ChangeCheckSampleNoTextCensusTests
        /// (the parse tree of this text, and the loop's calls read from the product IL); the unread sections are pinned by
        /// PainNowChangeCheckSampleTests.</para>
        /// </summary>
        internal const string ChangeCheckBatch = HeadSql + DeclareTempdbSql + StartupSql + WaitsSql + TempdbSql
            + SelectScalarsErrWaitsSql + SelectTempdbSql;

        /// <summary>The sections <see cref="ChangeCheckBatch"/> reads (each records its own failure into @err).</summary>
        internal static readonly string[] ChangeCheckReadSections = { Sections.Startup, Sections.Waits, Sections.Tempdb };

        /// <summary>Every other section: the change check's snapshot marks each one unavailable with <see cref="NotReadByTheChangeCheck"/>.</summary>
        internal static readonly string[] ChangeCheckUnreadSections =
            { Sections.Blocking, Sections.Workers, Sections.Grants, Sections.Storage, Sections.Log, Sections.Jobs, Sections.Ag, Sections.Limiter };

        /// <summary>The ONE reason an unread section carries, so <c>Has(section)</c> is false by construction.</summary>
        internal const string NotReadByTheChangeCheck = "not read by the change check";

        /// <summary>
        /// Opens nothing yet: resolves the connection the panels use so the caller can key its state by
        /// <c>DataSource</c> BEFORE sampling.
        ///
        /// <para><b>INV-F3 (fix round 1, 2026-09-28): ONE source of truth for the target.</b> Every panel of the
        /// dashboard beneath this one opens its connection in <c>QueryExecutor</c> with exactly this call,
        /// <c>SqlServerConnectionFactory.CreateConnection(database)</c>, which resolves the instance picked in
        /// <c>GlobalInstanceSelector</c> first (from the enabled record that owns it) and the current record's
        /// first server only after that. Never resolve the target any other way here (not
        /// <c>SqlServerConnectionFactory.ServerName</c>, which reads only the current record). Pinned by
        /// PainNowServiceTests.The_panel_samples_the_instance_the_selector_picked_not_the_current_record.</para>
        /// </summary>
        internal static PainNowProbe Open(IDbConnectionFactory factory)
        {
            var conn = factory is SqlServerConnectionFactory sqlFactory
                ? (SqlConnection)sqlFactory.CreateConnection("master")
                : (SqlConnection)factory.CreateConnection();
            return new PainNowProbe(conn.DataSource, ct => SampleAsync(conn, ct), conn);
        }

        /// <summary>Runs the batch on <paramref name="conn"/> (opened here if it is not open yet).</summary>
        public static async Task<PainNowSnapshot> SampleAsync(SqlConnection conn, CancellationToken ct = default)
        {
            if (conn.State != ConnectionState.Open) await conn.OpenAsync(ct);

            using var cmd = conn.CreateCommand();
            cmd.CommandText = SqlSessionSafety.DefaultPrefix + Batch;
            cmd.CommandTimeout = 15;
            cmd.Parameters.Add(new SqlParameter("@jobWindowMin", SqlDbType.Int) { Value = PainNowAnalyzer.JobWindowMinutes });

            using var r = await cmd.ExecuteReaderAsync(ct);

            // 1. scalars
            var (sampled, start, hadr) = await ReadScalarsAsync(r, ct);

            await Next(r, ct);
            var unavailable = await ReadErrAsync(r, ct);

            await Next(r, ct);
            var waits = await ReadWaitsAsync(r, ct);

            var blocked = new List<BlockedTaskRow>();
            await Next(r, ct);
            while (await r.ReadAsync(ct)) blocked.Add(new BlockedTaskRow((int)I64(r, 0), (int)I64(r, 1), I64(r, 2), Str(r, 3)));

            var heads = new List<HeadSessionRow>();
            await Next(r, ct);
            while (await r.ReadAsync(ct))
                heads.Add(new HeadSessionRow((int)I64(r, 0), Str(r, 1), (int)I64(r, 2), I64(r, 3) == 1, Str(r, 4), Str(r, 5),
                    Str(r, 6), Str(r, 7), r.IsDBNull(8) ? null : (int)I64(r, 8), Str(r, 9)));

            WorkerRow? workers = null;
            await Next(r, ct);
            while (await r.ReadAsync(ct)) workers = new WorkerRow((int)I64(r, 0), (int)I64(r, 1), I64(r, 2));

            var grants = new List<GrantWaiterRow>();
            await Next(r, ct);
            while (await r.ReadAsync(ct)) grants.Add(new GrantWaiterRow((int)I64(r, 0), I64(r, 1), I64(r, 2)));

            var files = new List<FileIoRow>();
            await Next(r, ct);
            while (await r.ReadAsync(ct))
                files.Add(new FileIoRow((int)I64(r, 0), (int)I64(r, 1), Str(r, 2) ?? "", Str(r, 3) ?? "", I64(r, 4) == 1,
                    I64(r, 5), I64(r, 6), I64(r, 7), I64(r, 8)));

            await Next(r, ct);
            var tempdb = await ReadTempdbAsync(r, ct);

            var logs = new List<LogSpaceRow>();
            await Next(r, ct);
            while (await r.ReadAsync(ct)) logs.Add(new LogSpaceRow(Str(r, 0) ?? "", (int)I64(r, 1), Str(r, 2), I64(r, 3) == 1));

            var jobs = new List<JobFailureRow>();
            await Next(r, ct);
            while (await r.ReadAsync(ct)) jobs.Add(new JobFailureRow(Str(r, 0) ?? "", r.GetDateTime(1), Str(r, 2)));

            var ag = new List<AgHealthRow>();
            await Next(r, ct);
            while (await r.ReadAsync(ct)) ag.Add(new AgHealthRow(Str(r, 0) ?? "", Str(r, 1) ?? "", Str(r, 2) ?? "", Str(r, 3) ?? "", Str(r, 4)));

            // The job history limiter: the last two result sets. One @lim row = the section was read on an engine it
            // applies to; no row = not applicable (or failed, and then @err says why). The sums are nullable ("no row in
            // sys.dm_exec_procedure_stats" is no data, not zero), so they are read with NullableI64, never I64.
            var limiterRead = false;
            long? historyRows = null, limiterRuns = null, limiterCpuUs = null;
            DateTime? limiterCached = null;
            await Next(r, ct);
            while (await r.ReadAsync(ct))
            {
                limiterRead = true;
                historyRows = NullableI64(r, 0);
                limiterRuns = NullableI64(r, 1);
                limiterCpuUs = NullableI64(r, 2);
                limiterCached = r.IsDBNull(3) ? null : r.GetDateTime(3);
            }

            var limiterRequests = new List<LimiterRequestRow>();
            await Next(r, ct);
            while (await r.ReadAsync(ct))
                limiterRequests.Add(new LimiterRequestRow((int)I64(r, 0), I64(r, 1), I64(r, 2), (int)I64(r, 3), Str(r, 4),
                    (int)I64(r, 5), (int)I64(r, 6), I64(r, 7)));

            var limiter = limiterRead && !unavailable.ContainsKey(Sections.Limiter)
                ? new LimiterRow(historyRows, limiterRuns, limiterCpuUs, limiterCached, limiterRequests)
                : null;

            return new PainNowSnapshot
            {
                Server = conn.DataSource,
                SampledUtc = sampled,
                SqlServerStartTime = start,
                HadrEnabled = unavailable.ContainsKey(Sections.Ag) ? null : hadr,
                Unavailable = unavailable,
                Waits = waits,
                Blocked = blocked,
                Heads = heads,
                Workers = workers,
                GrantWaiters = grants,
                Files = files,
                Tempdb = tempdb,
                Logs = logs,
                JobFailures = jobs,
                AgUnhealthy = ag,
                Limiter = limiter,
            };
        }

        /// <summary>
        /// The change verification loop's sample: <see cref="ChangeCheckBatch"/> on <paramref name="conn"/> (opened here if it
        /// is not open yet). Same one-round-trip shape and timeout as <see cref="SampleAsync"/>; it reads the scalars, @err,
        /// the waits and the tempdb waiters through the SAME readers, and returns a snapshot whose other sections are marked
        /// unavailable (<see cref="ChangeCheckSnapshot"/>). It never reads a session's input buffer. The panel keeps
        /// <see cref="SampleAsync"/>.
        /// </summary>
        public static async Task<PainNowSnapshot> SampleForChangeCheckAsync(SqlConnection conn, CancellationToken ct = default)
        {
            if (conn.State != ConnectionState.Open) await conn.OpenAsync(ct);

            using var cmd = conn.CreateCommand();
            cmd.CommandText = SqlSessionSafety.DefaultPrefix + ChangeCheckBatch;
            cmd.CommandTimeout = 15;

            using var r = await cmd.ExecuteReaderAsync(ct);

            var (sampled, start, _) = await ReadScalarsAsync(r, ct);

            await Next(r, ct);
            var unavailable = await ReadErrAsync(r, ct);

            await Next(r, ct);
            var waits = await ReadWaitsAsync(r, ct);

            await Next(r, ct);
            var tempdb = await ReadTempdbAsync(r, ct);

            return ChangeCheckSnapshot(conn.DataSource, sampled, start, unavailable, waits, tempdb);
        }

        /// <summary>
        /// The change check's snapshot. Pure. Every section the change check does not read is marked unavailable with the
        /// ONE reason <see cref="NotReadByTheChangeCheck"/>, so <c>Has(section)</c> is false for it and no loop metric can
        /// read an empty list as "nothing there". A read section's real failure (from @err) is kept as it came.
        /// Pinned by PainNowChangeCheckSampleTests.
        /// </summary>
        internal static PainNowSnapshot ChangeCheckSnapshot(string server, DateTime sampled, DateTime? start,
            Dictionary<string, string> unavailable, List<WaitStatRow> waits, TempdbRow? tempdb)
        {
            foreach (var section in ChangeCheckUnreadSections) unavailable[section] = NotReadByTheChangeCheck;
            return new PainNowSnapshot
            {
                Server = server,
                SampledUtc = sampled,
                SqlServerStartTime = start,
                HadrEnabled = null,
                Unavailable = unavailable,
                Waits = waits,
                Tempdb = tempdb,
            };
        }

        // The shared result-set READERS (R2): functions over an open reader, called by both SampleAsync and
        // SampleForChangeCheckAsync. Each public method keeps its own CommandText = SqlSessionSafety.DefaultPrefix + <const>
        // in its own body: a shared "run this text" helper would be a site SessionSafetyCensusTests cannot see the prefix at.

        /// <summary>Result set 1: SYSUTCDATETIME(), sqlserver_start_time, IsHadrEnabled.</summary>
        private static async Task<(DateTime Sampled, DateTime? Start, bool? Hadr)> ReadScalarsAsync(SqlDataReader r, CancellationToken ct)
        {
            DateTime sampled = DateTime.UtcNow;
            DateTime? start = null;
            bool? hadr = null;
            if (await r.ReadAsync(ct))
            {
                if (!r.IsDBNull(0)) sampled = DateTime.SpecifyKind(r.GetDateTime(0), DateTimeKind.Utc);
                if (!r.IsDBNull(1)) start = r.GetDateTime(1);
                if (!r.IsDBNull(2)) hadr = Convert.ToInt32(r.GetValue(2)) == 1;
            }
            return (sampled, start, hadr);
        }

        /// <summary>Result set 2: @err, section to reason.</summary>
        private static async Task<Dictionary<string, string>> ReadErrAsync(SqlDataReader r, CancellationToken ct)
        {
            var unavailable = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            while (await r.ReadAsync(ct))
            {
                var section = Str(r, 0) ?? "?";
                // Number 0 = the batch's own "answered, but only part of the server is visible" marker.
                var number = I64(r, 1);
                var reason = number == 0 ? Str(r, 2) ?? "not fully visible" : $"error {number}: {Str(r, 2)}";
                unavailable[section] = unavailable.TryGetValue(section, out var prior) ? prior + "; " + reason : reason;
            }
            return unavailable;
        }

        /// <summary>Result set 3: the raw wait stats.</summary>
        private static async Task<List<WaitStatRow>> ReadWaitsAsync(SqlDataReader r, CancellationToken ct)
        {
            var waits = new List<WaitStatRow>();
            while (await r.ReadAsync(ct)) waits.Add(new WaitStatRow(Str(r, 0) ?? "", I64(r, 1), I64(r, 2), I64(r, 3)));
            return waits;
        }

        /// <summary>The tempdb waiters result set (one row).</summary>
        private static async Task<TempdbRow?> ReadTempdbAsync(SqlDataReader r, CancellationToken ct)
        {
            TempdbRow? tempdb = null;
            while (await r.ReadAsync(ct)) tempdb = new TempdbRow((int)I64(r, 0));
            return tempdb;
        }

        private static async Task Next(SqlDataReader r, CancellationToken ct)
        {
            if (!await r.NextResultAsync(ct))
                throw new InvalidOperationException("The What-hurts-now batch returned fewer result sets than it declares.");
        }

        private static string? Str(SqlDataReader r, int i) => r.IsDBNull(i) ? null : Convert.ToString(r.GetValue(i));

        private static long I64(SqlDataReader r, int i) => r.IsDBNull(i) ? 0 : Convert.ToInt64(r.GetValue(i));

        /// <summary>A nullable number: NULL stays null (I64 maps NULL to 0, which would read "no data" as zero).</summary>
        private static long? NullableI64(SqlDataReader r, int i) => r.IsDBNull(i) ? null : Convert.ToInt64(r.GetValue(i));
    }

    /// <summary>A resolved-but-unopened sampling target: its server name, and how to sample it.</summary>
    internal sealed class PainNowProbe : IDisposable
    {
        private readonly Func<CancellationToken, Task<PainNowSnapshot>> _sample;
        private readonly IDisposable? _owned;

        public PainNowProbe(string server, Func<CancellationToken, Task<PainNowSnapshot>> sample, IDisposable? owned = null)
        {
            Server = server ?? "";
            _sample = sample;
            _owned = owned;
        }

        public string Server { get; }

        public Task<PainNowSnapshot> SampleAsync(CancellationToken ct) => _sample(ct);

        public void Dispose() => _owned?.Dispose();
    }
}
