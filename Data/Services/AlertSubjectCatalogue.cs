/* In the name of God, the Merciful, the Compassionate */
#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;

namespace SQLTriage.Data.Services
{
    /// <summary>What a fired alert is ABOUT, when it is about one thing a DBA can go and look at.</summary>
    internal enum AlertSubjectKind
    {
        /// <summary>The alert is about the instance, the host or a service as a whole: there is no object to name.</summary>
        None,
        Session,
        Database,
        File,
        Filegroup,
        Volume,
        Job,
        AvailabilityGroup,
        Replica,
        Listener,
        ClusterNode,
        Index,
        LinkedServer,
        ConfigOption,
        ErrorLogLine,
        Login,
        Connection,
        /// <summary>A cached query plan (implicit conversions; owned by lane plan-warnings-per-query).</summary>
        QueryPlan,
    }

    /// <summary>Which resolver names the subject. <see cref="None"/> = no resolver is built.</summary>
    internal enum AlertSubjectResolverKey
    {
        None,
        /// <summary>The newest deadlock in the system_health EVENT FILE (never the ring buffer): object, victim, other sessions.</summary>
        Deadlock,
        /// <summary>The worst head blocker: its database, the chain beneath it, the longest wait, the object waited on.</summary>
        Blocking,
        /// <summary>The databases with the most VLFs, under the vlf_count alert's own database filter.</summary>
        VlfCount,
        /// <summary>The databases (log_space_full) or data files (database_space_full) the space alert measured, by the
        /// alert's OWN per-file expression (I6, census WorstDatabaseResolverSqlCensusTests), worst first; and the databases the
        /// three backup_*_overdue alerts measured, by each alert's OWN per-database value (I3, the same census's flat theory).</summary>
        WorstDatabase,
        /// <summary>The hottest non-monitoring plans among the implicit_column_conversions alert's OWN sample (its TOP (50) by CPU)
        /// that carry PlanAffectingConvert[@ConvertIssue="Seek Plan"]: the converted columns, read by the shared PlanXmlParser,
        /// and the converting statement (lane bundle-alerts-small M1; AlertSubjectPlanConvertTests).</summary>
        PlanConvert,
        /// <summary>The active SQL Agent job history limiter session (msdb.dbo.sp_jobhistory_row_limiter) from sys.dm_exec_requests,
        /// with elapsed time and any blocked waiters.</summary>
        JobHistoryLimiter,
    }

    /// <summary>One alert's subject: its kind, and EITHER a resolver plus a one-clause advice, OR the reason no resolver
    /// is built yet. A <see cref="AlertSubjectKind.None"/> entry has neither. An entry whose alert maps to a
    /// <see cref="SQLTriage.Data.Services.FixText.FixClass"/> carries <see cref="Fix"/> and NO constant advice: its advice is
    /// the fix composer's one-sentence Summary for the named object (lane sqltriage-fix-text-for-named-objects, I-1, F12;
    /// census FixTextInvariantCensusTests).</summary>
    internal sealed record AlertSubjectEntry(AlertSubjectKind Kind, AlertSubjectResolverKey Resolver, string? Advice, string? UnresolvedReason,
        SQLTriage.Data.Services.FixText.FixClass? Fix = null)
    {
        internal bool IsUnresolved => UnresolvedReason != null;
    }

    /// <summary>
    /// THE INVARIANT (lane findings-name-the-object, 2026-10-14): <b>every alert that is about a specific database
    /// object or session carries that object's NAME in the text the user sees, and that text says why it matters and
    /// what to do.</b> This catalogue is the one product-owned place that says, for EVERY shipped alert id in
    /// <c>Config/alert-definitions.json</c>, what the alert is about and which resolver names it (the
    /// <see cref="ProductSignalKinds"/> pattern: keyed by alert id, owned by the product, so an operator's file cannot
    /// switch it off). The resolver runs only when the alert fires (<see cref="AlertSubjectResolver"/>), and the ONE
    /// composer, <c>AlertEvaluationService.ComposeAlertMessage</c>, appends its sentence and the advice below.
    ///
    /// <para><b>Census: AlertSubjectCatalogueCensusTests</b> reads the shipped JSON as a tree and goes red when an id is
    /// missing here, when an id here is not shipped, when a subject-bearing entry has neither a resolver nor a reason,
    /// or when a resolver key has no implementation. It PINS the <see cref="AlertSubjectEntry.UnresolvedReason"/> set,
    /// so that list can only shrink: resolving one means deleting it from the pin. The call sites are pinned by
    /// AlertMessageComposerCallSiteCensusTests (IL).</para>
    ///
    /// <para>Advice text follows dev/VOICE_GUIDE.md: one imperative clause, straight quotes, no em dash. It ends with a
    /// full stop because the composer prints it last.</para>
    /// </summary>
    internal static class AlertSubjectCatalogue
    {
        private static AlertSubjectEntry None() => new(AlertSubjectKind.None, AlertSubjectResolverKey.None, null, null);
        private static AlertSubjectEntry Unresolved(AlertSubjectKind kind, string reason) => new(kind, AlertSubjectResolverKey.None, null, reason);
        private static AlertSubjectEntry Resolved(AlertSubjectKind kind, AlertSubjectResolverKey key, string advice) => new(kind, key, advice, null);
        private static AlertSubjectEntry ResolvedByComposer(AlertSubjectKind kind, AlertSubjectResolverKey key, SQLTriage.Data.Services.FixText.FixClass fix)
            => new(kind, key, null, null, fix);

        internal const string DeadlockAdvice =
            "Open Blocking Forensics, Deadlocks tab, to see both statements. Make both touch that object in the same order, or add the index that lets them seek.";
        internal const string LogSpaceAdvice =
            "Check log_reuse_wait_desc in sys.databases for the database named, back up its log or end the open transaction holding it, then add log space if it is still full.";
        internal const string PlanConvertAdvice =
            "Make the value the query compares with the column the column's own type (fix the parameter or variable type in the calling code), so the index seek comes back.";
        internal const string DataSpaceAdvice =
            "Grow or add a data file for the file named, or free space in it, before inserts start to fail.";
        internal const string JobHistoryLimiterAdvice =
            "Check msdb log space and the blocked sessions first, then lower job history retention with msdb.dbo.sp_set_sqlagent_properties. Do not KILL it blind.";
        // Lane backup-overdue-alerts-measure-oldest-backup (2026-10-19), ruled advice (brief 2.5).
        internal const string BackupFullAdvice =
            "Take a full backup of each database named, then fix the job or schedule that missed it.";
        internal const string BackupDiffAdvice =
            "Take a differential or full backup of each database named, then fix the job or schedule that missed it.";
        internal const string BackupLogAdvice =
            "Take a full backup of any database named that has none, then a log backup of each, then fix the log backup job.";

        /// <summary>
        /// THE ONE MAP from a subject kind to the corpus contract's kind word (finding-contract.json <c>kinds</c>; the
        /// contract's <c>alert_subject_kinds</c> object states the same map). A resolver whose row is of the entry's kind
        /// takes the word from here. Census: AlertSubjectKindContractCensusTests (both ways, from reflection over this
        /// enum and the JSON as a tree). <see cref="AlertSubjectKind.None"/> has no word and throws.
        /// </summary>
        internal static string ContractKind(AlertSubjectKind kind) => kind switch
        {
            AlertSubjectKind.Session => "session",
            AlertSubjectKind.Database => "database",
            AlertSubjectKind.File => "file",
            AlertSubjectKind.Filegroup => "filegroup",
            AlertSubjectKind.Volume => "volume",
            AlertSubjectKind.Job => "job",
            AlertSubjectKind.AvailabilityGroup => "availability-group",
            AlertSubjectKind.Replica => "replica",
            AlertSubjectKind.Listener => "listener",
            AlertSubjectKind.ClusterNode => "cluster-node",
            AlertSubjectKind.Index => "index",
            AlertSubjectKind.LinkedServer => "linked-server",
            AlertSubjectKind.ConfigOption => "config-option",
            AlertSubjectKind.ErrorLogLine => "error-log-line",
            AlertSubjectKind.Login => "login",
            AlertSubjectKind.Connection => "connection",
            AlertSubjectKind.QueryPlan => "query-plan",
            _ => throw new ArgumentOutOfRangeException(nameof(kind), kind, "this subject kind has no contract kind"),
        };

        internal const string BlockingAdvice =
            "Open Live Sessions, find what the head blocker is doing, then commit or roll back its transaction, or end the session if it was abandoned.";

        /// <summary>Every shipped alert id. Order follows the JSON.</summary>
        internal static readonly IReadOnlyDictionary<string, AlertSubjectEntry> Entries =
            new Dictionary<string, AlertSubjectEntry>(StringComparer.OrdinalIgnoreCase)
            {
                ["cpu_sql_usage"] = None(),
                ["cpu_os_usage"] = None(),
                ["long_running_query"] = Unresolved(AlertSubjectKind.Session, "session resolver not built (R5 stretch); dm_exec_requests holds session_id and database_id"),
                ["agent_job_history_limiter_long"] = Resolved(AlertSubjectKind.Session, AlertSubjectResolverKey.JobHistoryLimiter, JobHistoryLimiterAdvice),
                ["query_recompilations"] = None(),
                ["batch_requests"] = None(),
                ["io_stall_time"] = Unresolved(AlertSubjectKind.File, "file resolver not built; dm_io_virtual_file_stats holds database_id and file_id"),
                ["page_splits"] = None(),
                ["wait_time_anomaly"] = None(),
                ["sql_response_time"] = None(),
                ["page_life_expectancy"] = None(),
                ["buffer_cache_hit"] = None(),
                ["os_memory_usage"] = None(),
                ["sql_memory_usage"] = None(),
                ["os_paging"] = None(),
                ["database_space_full"] = Resolved(AlertSubjectKind.File, AlertSubjectResolverKey.WorstDatabase, DataSpaceAdvice),
                ["log_space_full"] = Resolved(AlertSubjectKind.Database, AlertSubjectResolverKey.WorstDatabase, LogSpaceAdvice),
                ["disk_space_low"] = Unresolved(AlertSubjectKind.Volume, "volume resolver not built; dm_os_volume_stats holds volume_mount_point"),
                ["data_file_autogrow"] = Unresolved(AlertSubjectKind.File, "autogrow resolver not built; each default-trace row carries DatabaseID and FileName"),
                ["log_file_autogrow"] = Unresolved(AlertSubjectKind.File, "autogrow resolver not built; each default-trace row carries DatabaseID and FileName"),
                // Advice: ObjectFixComposer's Summary for the worst database's log (AlertSubjectResolver.VlfAdvice).
                ["vlf_count"] = ResolvedByComposer(AlertSubjectKind.Database, AlertSubjectResolverKey.VlfCount, SQLTriage.Data.Services.FixText.FixClass.LogGrowth),
                ["filegroup_space"] = Unresolved(AlertSubjectKind.Filegroup, "filegroup resolver not built; the query groups by dbid and data_space_id"),
                ["disk_latency_read"] = Unresolved(AlertSubjectKind.File, "file-latency resolver not built; the query reads per-file stall deltas"),
                ["disk_latency_write"] = Unresolved(AlertSubjectKind.File, "file-latency resolver not built; the query reads per-file stall deltas"),
                ["tempdb_space_used"] = None(),
                ["tempdb_contention"] = Unresolved(AlertSubjectKind.Session, "tempdb page-latch resolver not built; dm_os_waiting_tasks holds session_id and resource_description"),
                ["tempdb_autogrow"] = None(),
                ["tempdb_files_unequal"] = Unresolved(AlertSubjectKind.File, "tempdb file resolver not built; tempdb.sys.database_files holds the names"),
                ["tempdb_version_store"] = None(),
                ["deadlock"] = Resolved(AlertSubjectKind.Session, AlertSubjectResolverKey.Deadlock, DeadlockAdvice),
                // Twin [C-10]: the counter carries no identity, so it shares the deadlock resolver, which reads the
                // event file on its own and assumes nothing about how the alert measured.
                ["deadlock_rate"] = Resolved(AlertSubjectKind.Session, AlertSubjectResolverKey.Deadlock, DeadlockAdvice),
                ["blocking_process"] = Resolved(AlertSubjectKind.Session, AlertSubjectResolverKey.Blocking, BlockingAdvice),
                ["blocked_sessions_count"] = Resolved(AlertSubjectKind.Session, AlertSubjectResolverKey.Blocking, BlockingAdvice),
                ["instance_unreachable"] = None(),
                ["database_unavailable"] = Unresolved(AlertSubjectKind.Database, "database-state resolver not built; sys.databases holds name and state_desc"),
                ["agent_stopped"] = None(),
                ["agent_job_failure"] = Unresolved(AlertSubjectKind.Job, "job resolver not built; msdb.dbo.sysjobs holds the name"),
                ["agent_job_long_running"] = Unresolved(AlertSubjectKind.Job, "job resolver not built; msdb.dbo.sysjobactivity holds job_id"),
                ["agent_job_completion"] = Unresolved(AlertSubjectKind.Job, "job resolver not built; msdb.dbo.sysjobhistory holds job_id"),
                ["fulltext_stopped"] = None(),
                ["dtc_stopped"] = None(),
                ["browser_stopped"] = None(),
                ["ssis_stopped"] = None(),
                // Lane backup-overdue-alerts-measure-oldest-backup: the alert's own query per database (I3,
                // WorstDatabaseResolverSqlCensusTests.TheBackupResolverIsTheAlertsOwnQuery).
                ["backup_full_overdue"] = Resolved(AlertSubjectKind.Database, AlertSubjectResolverKey.WorstDatabase, BackupFullAdvice),
                ["backup_diff_overdue"] = Resolved(AlertSubjectKind.Database, AlertSubjectResolverKey.WorstDatabase, BackupDiffAdvice),
                ["backup_log_overdue"] = Resolved(AlertSubjectKind.Database, AlertSubjectResolverKey.WorstDatabase, BackupLogAdvice),
                ["integrity_check_overdue"] = Unresolved(AlertSubjectKind.Database, "CHECKDB-age resolver not built; the query's table holds each database and its last good date"),
                ["ag_failover"] = Unresolved(AlertSubjectKind.AvailabilityGroup, "AG resolver not built; dm_hadr_availability_group_states holds group_id"),
                ["ag_replica_unhealthy"] = Unresolved(AlertSubjectKind.Replica, "replica resolver not built; dm_hadr_availability_replica_states holds replica_id"),
                ["ag_sync_behind"] = Unresolved(AlertSubjectKind.Replica, "AG database resolver not built; dm_hadr_database_replica_states holds database_id"),
                ["ag_estimated_data_loss"] = Unresolved(AlertSubjectKind.Replica, "AG database resolver not built; dm_hadr_database_replica_states holds database_id"),
                ["ag_redo_queue"] = Unresolved(AlertSubjectKind.Replica, "AG database resolver not built; dm_hadr_database_replica_states holds database_id"),
                ["ag_listener_offline"] = Unresolved(AlertSubjectKind.Listener, "listener resolver not built; sys.availability_group_listeners holds dns_name"),
                ["cluster_failover"] = Unresolved(AlertSubjectKind.ClusterNode, "cluster-node resolver not built; dm_os_cluster_nodes holds NodeName"),
                ["mirror_status_change"] = Unresolved(AlertSubjectKind.Database, "mirroring resolver not built; sys.database_mirroring holds database_id"),
                ["error_log_severity"] = Unresolved(AlertSubjectKind.ErrorLogLine, "error-log line resolver not built; the scan's table holds the line text"),
                ["error_log_fatal"] = Unresolved(AlertSubjectKind.ErrorLogLine, "error-log line resolver not built; the scan's table holds the line text"),
                ["logon_failure"] = Unresolved(AlertSubjectKind.Login, "login names are excluded from alert text pending Adrian's ruling (brief R8)"),
                ["config_change"] = Unresolved(AlertSubjectKind.ConfigOption, "config-option resolver not built; sys.configurations holds the name"),
                ["io_error"] = Unresolved(AlertSubjectKind.Database, "suspect-page resolver not built; msdb.dbo.suspect_pages holds database_id, file_id and page_id"),
                ["index_fragmentation"] = Unresolved(AlertSubjectKind.Index, "index resolver not built; the query keeps only the value per database"),
                ["connection_count"] = None(),
                ["job_duration_unusual"] = Unresolved(AlertSubjectKind.Job, "job resolver not built; the query reads job names"),
                ["page_verify_disabled"] = Unresolved(AlertSubjectKind.Database, "database resolver not built; sys.databases holds name and page_verify_option"),
                ["sql_analysis_service_stopped"] = None(),
                ["sql_reporting_service_stopped"] = None(),
                ["ag_query_slowdown_primary"] = Unresolved(AlertSubjectKind.Replica, "AG database resolver not built; dm_hadr_database_replica_states holds database_id"),
                ["ag_not_ready_automatic_failover"] = Unresolved(AlertSubjectKind.AvailabilityGroup, "AG resolver not built; sys.availability_groups holds the name"),
                ["processor_under_utilization"] = None(),
                ["failed_login_xevent_session"] = None(),
                ["unencrypted_tcp_connections"] = Unresolved(AlertSubjectKind.Connection, "connection resolver not built; a client address is personal data pending Adrian's ruling (brief R8)"),
                ["windows_power_plan"] = None(),
                ["database_mail_not_configured"] = None(),
                ["high_risk_linked_servers"] = Unresolved(AlertSubjectKind.LinkedServer, "linked-server resolver not built; sys.servers holds the name"),
                ["public_role_dangerous_permissions"] = Unresolved(AlertSubjectKind.Database, "permission resolver not built; the query's per-database table keeps only a count"),
                ["implicit_column_conversions"] = Resolved(AlertSubjectKind.QueryPlan, AlertSubjectResolverKey.PlanConvert, PlanConvertAdvice),
                ["orphaned_sql_agent_jobs"] = Unresolved(AlertSubjectKind.Job, "job resolver not built; msdb.dbo.sysjobs holds the name"),
                ["low_compression_success_rates"] = Unresolved(AlertSubjectKind.Index, "compression resolver not built; the query's per-database table keeps only sums"),
                ["sql_agent_jobs_without_notifications"] = Unresolved(AlertSubjectKind.Job, "job resolver not built; msdb.dbo.sysjobs holds the name"),
                ["auto_update_stats_async"] = Unresolved(AlertSubjectKind.Database, "database resolver not built; sys.databases holds the name"),
                ["machine_unreachable"] = None(),
            };

        /// <summary>The entry for an alert id, or null for a custom (operator-defined) alert: those get no subject.</summary>
        internal static AlertSubjectEntry? EntryFor(string? alertId)
            => alertId != null && Entries.TryGetValue(alertId, out var e) ? e : null;

        /// <summary>True when a resolver is built for this alert id.</summary>
        internal static bool HasResolver(string? alertId)
            => EntryFor(alertId) is { Resolver: not AlertSubjectResolverKey.None };

        /// <summary>The ids that are about an object but have no resolver yet (pinned by the census).</summary>
        internal static IEnumerable<string> UnresolvedIds
            => Entries.Where(kv => kv.Value.IsUnresolved).Select(kv => kv.Key);
    }
}
