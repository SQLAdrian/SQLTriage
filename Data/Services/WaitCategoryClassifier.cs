/* In the name of God, the Merciful, the Compassionate */
/*
 * WaitCategoryClassifier — stateless mapping of wait_type → WaitCategory.
 * Single source of truth for wait classification; replaces the duplicated
 * CASE WHEN ... blocks scattered through dashboard-config.json's livewaits
 * panels. v1 of the WAIT_STATS_DESIGN.md P1 ship.
 *
 * No DI, no DB, no I/O. Pure function plus two readonly sets.
 */

using System;
using System.Collections.Generic;

namespace SQLTriage.Data.Services;

public enum WaitCategory
{
    Cpu,
    Io,
    Memory,
    Lock,
    Latch,
    Buffer,
    Network,
    Replication,
    Tempdb,
    Other,
    IdleBenign,
}

public static class WaitCategoryClassifier
{
    /// <summary>
    /// Idle / benign wait types that should be excluded from "top waits" lists.
    /// Sourced from Paul Randal's filtered wait stats query + Microsoft guidance, and a superset of the
    /// app extras (ruling R-2, 2026-10-08): 94 names as of 2026-10-12.
    /// <para>THIS IS THE CANONICAL IDLE LIST (lane live-pain-now, 2026-09-27; every site, lane
    /// live-wait-stats, 2026-10-12). Every shipped dashboard panel, alert and generated panel whose SQL
    /// reads sys.dm_os_wait_stats must exclude EXACTLY this set or select only named non-idle types.
    /// C# sites render the list with <see cref="IdleWaitsNotInSql"/>; the JSON catalogues carry it
    /// literally. DashboardWaitIdleListCensusTests holds that: it goes red when a type added here is
    /// missing from a site, when a site excludes a type not here, and when this set stops covering the
    /// corpus list (its fixture Fixtures/corpus-benign-waits.tsv). A type added here also leaves
    /// WaitStatsService's persisted deltas and PerformanceTrends' top-series pick. Adding a type means
    /// re-listing every JSON site, registering the superseded bodies and regenerating the body history.</para>
    /// </summary>
    public static readonly IReadOnlySet<string> BenignWaitTypes = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        "BROKER_EVENTHANDLER", "BROKER_RECEIVE_WAITFOR", "BROKER_TASK_STOP",
        "BROKER_TO_FLUSH", "BROKER_TRANSMITTER", "CHECKPOINT_QUEUE",
        "CHKPT", "CLR_AUTO_EVENT", "CLR_MANUAL_EVENT", "CLR_SEMAPHORE",
        "DBMIRROR_DBM_EVENT", "DBMIRROR_EVENTS_QUEUE", "DBMIRROR_WORKER_QUEUE",
        "DBMIRRORING_CMD", "DIRTY_PAGE_POLL", "DISPATCHER_QUEUE_SEMAPHORE",
        "EXECSYNC", "FSAGENT", "FT_IFTS_SCHEDULER_IDLE_WAIT", "FT_IFTSHC_MUTEX",
        "HADR_CLUSAPI_CALL", "HADR_FILESTREAM_IOMGR_IOCOMPLETION",
        "HADR_LOGCAPTURE_WAIT", "HADR_NOTIFICATION_DEQUEUE", "HADR_TIMER_TASK",
        "HADR_WORK_QUEUE", "KSOURCE_WAKEUP", "LAZYWRITER_SLEEP",
        "LOGMGR_QUEUE", "MEMORY_ALLOCATION_EXT", "ONDEMAND_TASK_QUEUE",
        "PARALLEL_REDO_DRAIN_WORKER", "PARALLEL_REDO_LOG_CAPTURE",
        "PARALLEL_REDO_TRAN_LIST", "PARALLEL_REDO_WORKER_SYNC",
        "PARALLEL_REDO_WORKER_WAIT_WORK", "POPULATE_LOCK_ORDINALS",
        "PREEMPTIVE_OS_FLUSHFILEBUFFERS",
        "PREEMPTIVE_XE_GETTARGETSTATE", "PWAIT_ALL_COMPONENTS_INITIALIZED",
        "PWAIT_DIRECTLOGCONSUMER_GETNEXT", "PWAIT_EXTENSIBILITY_CLEANUP_TASK",
        "QDS_PERSIST_TASK_MAIN_LOOP_SLEEP",
        "QDS_ASYNC_QUEUE", "QDS_CLEANUP_STALE_QUERIES_TASK_MAIN_LOOP_SLEEP",
        "QDS_SHUTDOWN_QUEUE", "REDO_THREAD_PENDING_WORK", "REQUEST_FOR_DEADLOCK_SEARCH",
        "RESOURCE_QUEUE", "SERVER_IDLE_CHECK", "SLEEP_BPOOL_FLUSH",
        "SLEEP_BUFFERPOOL_HELPLW", "SLEEP_DBSTARTUP", "SLEEP_DCOMSTARTUP",
        "SLEEP_DIAG", "SLEEP_MASTERDBREADY",
        "SLEEP_MASTERMDREADY", "SLEEP_MASTERUPGRADED", "SLEEP_MSDBSTARTUP",
        "SLEEP_SYSTEMTASK", "SLEEP_TASK", "SLEEP_TEMPDBSHRINK",
        "SLEEP_TEMPDBSTARTUP", "SLEEP_WORKER", "SLEEP_WORKSPACE_MANAGER",
        "STARTUP_DEPENDENCY_MANAGER", "VDI_CLIENT_OTHER",
        "SNI_HTTP_ACCEPT", "SOS_WORK_DISPATCHER", "SP_SERVER_DIAGNOSTICS_SLEEP",
        "SQLTRACE_BUFFER_FLUSH", "SQLTRACE_INCREMENTAL_FLUSH_SLEEP",
        "SQLTRACE_WAIT_ENTRIES", "WAIT_FOR_RESULTS", "WAITFOR",
        "WAITFOR_TASKSHUTDOWN", "WAIT_XTP_RECOVERY", "WAIT_XTP_HOST_WAIT",
        "WAIT_XTP_OFFLINE_CKPT_NEW_LOG", "WAIT_XTP_CKPT_CLOSE",
        "XE_DISPATCHER_JOIN", "XE_DISPATCHER_WAIT", "XE_TIMER_EVENT",
        // Extended Events target readers (the TVF that reads a file or live target waiting for
        // events), benign by the same reasoning as XE_DISPATCHER_WAIT. Added 2026-09-27 (lane
        // live-pain-now, REV §3 H2: they led real panels). CXCONSUMER stays CPU by ruling R-H6.
        "XE_FILE_TARGET_TVF", "XE_LIVE_TARGET_TVF",
        // Added 2026-09-28 (lane live-pain-now, stage D). It is on the published ignore lists: sp_Blitz
        // #IgnorableWaits (First Responder Kit sp_Blitz.sql:1141, vendored here at scripts/sp_Blitz.sql:1237 and
        // BPScripts/Install-All-Scripts.sql:1651), DarlingData sp_HealthParser.sql:1511, and
        // Deploy/PerformanceMonitor_db/install/01_install_database.sql:734. "Benign" rests on those lists; no
        // mechanism is claimed. Measured on this box: 613 to 1,010 ms/s on the idle SQL Server 2025 default
        // instance (ADR databases present), 0 on NEW2022 and AG2 (none). Other PVS_ types (PVS_CLEANUP_LOCK) are
        // real waits and stay out. Pinned by WaitCategoryClassifierTests.PVS_PREALLOCATE_is_idle_and_PVS_CLEANUP_LOCK_is_not
        // and PainNowAnalyzerTests.PVS_PREALLOCATE_at_the_measured_rate_raises_nothing_and_PVS_CLEANUP_LOCK_does.
        "PVS_PREALLOCATE",
        // Added 2026-10-12 (lane live-wait-stats, ruling R1): the eight names on the corpus canonical list
        // set lacked. PREEMPTIVE_XE_DISPATCHER led the live-stats top-waits panel on this box (scout §H).
        // Pinned by DashboardWaitIdleListCensusTests.The_classifier_covers_the_corpus_benign_wait_list.
        "DBMIRROR_DBM_MUTEX", "HADR_FABRIC_CALLBACK", "PARALLEL_REDO_LOG_CACHE",
        "PREEMPTIVE_HADR_LEASE_MECHANISM", "PREEMPTIVE_SP_SERVER_DIAGNOSTICS", "PREEMPTIVE_XE_DISPATCHER",
        "SLEEP_MASTERDBUPGRADED_ISDONE", "UCS_SESSION_REGISTRATION",
    };

    public static bool IsIdleBenign(string waitType) =>
        !string.IsNullOrEmpty(waitType) && BenignWaitTypes.Contains(waitType);

    /// <summary>
    /// The canonical idle list as a T-SQL predicate: <c>{column} NOT IN (N'A',N'B',...)</c>, names in ordinal
    /// order, rendered from <see cref="BenignWaitTypes"/> on every call. Every C# site that builds wait-stats SQL
    /// calls this; the JSON catalogues cannot, so they carry the same names literally and
    /// DashboardWaitIdleListCensusTests holds them equal to this set.
    /// </summary>
    public static string IdleWaitsNotInSql(string column = "wait_type")
    {
        if (string.IsNullOrWhiteSpace(column)) throw new ArgumentException("a column name is required", nameof(column));
        var names = new List<string>(BenignWaitTypes);
        names.Sort(StringComparer.Ordinal);
        return column + " NOT IN (N'" + string.Join("',N'", names) + "')";
    }

    public static WaitCategory Classify(string waitType)
    {
        if (string.IsNullOrEmpty(waitType)) return WaitCategory.Other;
        if (BenignWaitTypes.Contains(waitType)) return WaitCategory.IdleBenign;

        // Prefix matches first (most common), then exact matches.
        if (waitType.StartsWith("PAGEIOLATCH_", StringComparison.Ordinal)) return WaitCategory.Io;
        if (waitType.StartsWith("PAGELATCH_", StringComparison.Ordinal)) return WaitCategory.Buffer;
        if (waitType.StartsWith("LATCH_", StringComparison.Ordinal)) return WaitCategory.Latch;
        if (waitType.StartsWith("LCK_", StringComparison.Ordinal)) return WaitCategory.Lock;
        if (waitType.StartsWith("WRITELOG", StringComparison.Ordinal)) return WaitCategory.Io;
        if (waitType.StartsWith("BACKUP", StringComparison.Ordinal)) return WaitCategory.Io;
        if (waitType.StartsWith("HADR_", StringComparison.Ordinal)) return WaitCategory.Replication;
        if (waitType.StartsWith("PREEMPTIVE_HADR_", StringComparison.Ordinal)) return WaitCategory.Replication;
        if (waitType.StartsWith("DBMIRROR_", StringComparison.Ordinal)) return WaitCategory.Replication;

        return waitType switch
        {
            "SOS_SCHEDULER_YIELD" or "CXPACKET" or "CXCONSUMER" or "THREADPOOL"
                or "WORKER_BOUND" => WaitCategory.Cpu,
            "ASYNC_IO_COMPLETION" or "IO_COMPLETION" or "IO_QUEUE_LIMIT" => WaitCategory.Io,
            "RESOURCE_SEMAPHORE" or "RESOURCE_SEMAPHORE_QUERY_COMPILE"
                or "CMEMPARTITIONED" or "EE_PMOLIST"
                or "MEMORYBROKER_FOR_CACHE" or "CMEMTHREAD"
                or "SLEEP_BPOOL_STEAL" => WaitCategory.Memory,
            "ASYNC_NETWORK_IO" or "NET_WAITFOR_PACKET"
                or "EXTERNAL_SCRIPT_NETWORK_IOF" => WaitCategory.Network,
            _ => WaitCategory.Other,
        };
    }
}
