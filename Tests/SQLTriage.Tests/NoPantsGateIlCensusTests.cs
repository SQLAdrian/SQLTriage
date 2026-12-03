/* In the name of God, the Merciful, the Compassionate */

using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Components;
using SQLTriage.Data.Services;
using Xunit;
using Xunit.Abstractions;

namespace SQLTriage.Tests;

/// <summary>
/// Invariant I2 of lane server-capture-nopants-gate (2026-10-09): no UI control can send SQL that writes to,
/// starts a capture on, or puts load on a monitored client server unless it first calls
/// <see cref="INoPantsGate.TryPass"/>. STRUCTURAL census over the compiled app assembly (generation rule 2b).
///
/// <para><b>The graph.</b> Every method of the app assembly is a node. Edges: call / callvirt / newobj and
/// ldftn / ldvirtftn (as <see cref="SessionSafetyAnalyzer"/> builds them), one edge from every async or iterator
/// method to its state machine's <c>MoveNext</c>, and the interface / override dispatch map (the CLR's own
/// <c>GetInterfaceMap</c> and <c>GetBaseDefinition</c>, as SessionSafetyAnalyzer.BuildDispatchTargets reads it).</para>
///
/// <para><b>The rule (critic C4).</b> Roots are every method declared in a <see cref="ComponentBase"/>-derived
/// type or in any type nested in one (closures, lambdas, state machines), so <c>@onclick="M"</c>,
/// <c>() =&gt; M(x)</c>, <c>EventCallback.Factory.Create(this, M)</c> and a <c>Func</c> handed to a child all land
/// on a root in the PARENT. Every method that calls the gate is DELETED from the graph, together with its async
/// kickoff when the call sits in a state machine. Then no root may reach a sink.</para>
///
/// <para><b>Limit (gate F2, PROVED 2026-10-09 by mutation g2).</b> The census checks that a handler CALLS
/// <c>TryPass</c>; it does not check that the answer controls the SQL, nor that the call comes first. A handler that
/// calls the gate and ignores its result stays GREEN. Order and use are enforced by review and by
/// NoPantsGateHandlerTests / Gated.NoPantsGateGatedHandlerTests for the sites they cover, not by this census.</para>
///
/// <para><b>The sinks (critic C8).</b> The rows of <see cref="SessionSafetyAnalyzer.Census"/> (every method that
/// sets a command's text on a monitored-server connection, read from the IL). Every row reachable from a root is
/// classified in ONE table, <see cref="Classified"/>: Write, Load or FreeText are sinks; Read carries a one-line
/// reason. An unclassified reachable row is RED. Within a row, the sink nodes are the methods that set the command
/// text. Out-of-scope sinks are allowlisted BY NAME with a reason in <see cref="Allowlisted"/>.</para>
///
/// <para><b>The tripwire.</b> <see cref="Read_rows_hold_no_write_literal"/> scans the string literals (ldstr) of
/// the rows classified Read for write tokens. It scans CHARACTERS, so it is a TRIPWIRE and not the guarantee
/// (ruled 2026-09-11): SQL assembled from a resource, a file or another method passes it. The graph test above is
/// the guarantee.</para>
///
/// <para>It pins no count: the enumerated sinks and handlers are printed for the gate to read. Positive control:
/// <see cref="A_two_hop_async_chain_without_the_gate_is_found"/> (compiled specimens below, critic C4 / m4).</para>
/// </summary>
// Lane server-capture-nopants-gate (2026-10-09): IL reads that assert presences and sets only.
[PinsNoProductNumber("pins no number: asserts that no component root reaches an unclassified or ungated sink (a set, printed), that every reachable census row is classified, and that Read rows hold no write literal (a tripwire); every count it prints is information.")]
public class NoPantsGateIlCensusTests
{
    private readonly ITestOutputHelper _out;
    public NoPantsGateIlCensusTests(ITestOutputHelper output) => _out = output;

    internal enum Kind { Write, Load, FreeText, Read }

    /// <summary>
    /// Every census row reachable from a component root, classified. Key: "Owner.Method" as
    /// <see cref="SessionSafetyAnalyzer.MethodCensus"/> folds it. A row the profile does not compile is simply absent.
    /// </summary>
    internal static readonly Dictionary<string, (Kind Kind, string Why)> Classified = new(StringComparer.Ordinal)
    {
        // ── XE capture lifecycle (S1-S3) ──
        ["SQLTriage.Data.Services.XEventService.CreateSessionAsync"] = (Kind.Write, "CREATE EVENT SESSION"),
        ["SQLTriage.Data.Services.XEventService.StartSessionAsync"] = (Kind.Write, "ALTER EVENT SESSION ... STATE = START: starts a capture"),
        ["SQLTriage.Data.Services.XEventService.StopSessionAsync"] = (Kind.Write, "ALTER EVENT SESSION ... STATE = STOP"),
        ["SQLTriage.Data.Services.XEventService.DropSessionAsync"] = (Kind.Write, "DROP EVENT SESSION"),
        ["SQLTriage.Data.Services.XEventService.SetStartupStateAsync"] = (Kind.Write, "ALTER EVENT SESSION ... STARTUP_STATE"),
        // ── Kill, Benchmark, free text (S4-S6) ──
        ["SQLTriage.Data.SessionDataService.KillSessionAsync"] = (Kind.Write, "KILL <spid>"),
        ["SQLTriage.Data.Services.BenchmarkService.RunBenchmarkAsync"] = (Kind.Load, "CPU / IO / tempdb loops on the client"),
        ["SQLTriage.Pages.QueryExecutor.ExecuteQuery"] = (Kind.FreeText, "operator SQL"),
        ["SQLTriage.Pages.BestPractice.ExecuteScript"] = (Kind.Write, "runs a best-practice fix script (S10)"),
        ["SQLTriage.Components.Shared.DynamicDashboard.ExecuteActionSqlAsync"] = (Kind.Write, "runs a dashboard panel's action SQL (DDL/DML) on the server"),
        ["SQLTriage.Components.Shared.DynamicDashboard.RunAgentJobAsync"] = (Kind.Write, "msdb.dbo.sp_start_job"),
        ["SQLTriage.Components.Shared.QueryPlanModal.ExecuteSingleIndex"] = (Kind.Write, "CREATE INDEX from a plan operator"),
        ["SQLTriage.Pages.Alerts.TestQuery"] = (Kind.FreeText, "runs the alert's operator-supplied SQL (C3 twin)"),
        ["SQLTriage.Pages.ScheduledTasks.DeployOlaMaintenanceAsync"] = (Kind.Write, "deploys Ola Hallengren's procedures and Agent jobs"),
        ["SQLTriage.Data.Services.AgentJobControlService.ExecuteJobSpAsync"] = (Kind.Write, "sp_start_job / sp_stop_job"),
        ["SQLTriage.Data.Services.AgentJobControlService.UpdateJobEnabledAsync"] = (Kind.Write, "sp_update_job @enabled"),
        ["SQLTriage.Data.Services.AgentMailChainProbe.SendTestNotificationWithAsync"] = (Kind.Write, "msdb.dbo.sp_notify_operator: sends a test mail from the client server"),
        ["SQLTriage.Data.Services.BenchmarkService.RunCpuIntegerBenchmarkAsync"] = (Kind.Load, "CPU loop on the client"),
        ["SQLTriage.Data.Services.BenchmarkService.RunMemoryAccessBenchmarkAsync"] = (Kind.Load, "memory-access loop on the client"),
        ["SQLTriage.Data.Services.BenchmarkService.RunStringOpsBenchmarkAsync"] = (Kind.Load, "string-operation loop on the client"),
        ["SQLTriage.Data.Services.Remediation.DbatoolsRemediationExecutor.ExecuteMaintenanceSolutionInstallAsync"] = (Kind.Write, "installs the maintenance solution"),
        ["SQLTriage.Data.Services.Remediation.DbatoolsRemediationExecutor.ExecuteNonQueryAsync"] = (Kind.Write, "remediation create / drop statements"),
        ["SQLTriage.Data.Services.ScheduledTaskEngine.ExecuteOnServerAsync"] = (Kind.FreeText, "runs a scheduled task's operator SQL (reached from ScheduledTasks.RunNow; the timer root is out of scope)"),
        ["SQLTriage.Data.Services.ScheduledTaskEngine.RunSingleVerifyAsync"] = (Kind.Load, "RESTORE VERIFYONLY reads a whole backup on the client"),
        ["SQLTriage.Data.Services.ServerConfigScriptService.RunAsync"] = (Kind.Write, "Server Configuration and Hardening script (S11)"),
        ["SQLTriage.Data.Services.ServerConfigScriptService.RunScriptCoreAsync"] = (Kind.Write, "Server Configuration and Hardening script (S11)"),
        ["SQLTriage.Components.Shared.DynamicDashboard.LoadQueryStoreDatabases"] = (Kind.Read, "SELECT of databases with Query Store on"),
        ["SQLTriage.Components.Shared.DynamicDashboard.ShowJobDetails"] = (Kind.Read, "msdb job-history SELECT"),
        ["SQLTriage.Data.CheckExecutionService.DetectEngineEditionAsync"] = (Kind.Read, "SERVERPROPERTY read"),
        ["SQLTriage.Data.CheckExecutionService.ExecuteSingleCheckAsync"] = (Kind.Read, "runs a check's SQL; a check the safety validator blocks is not executed"),
        // Lane plan-warnings-per-query (2026-10-14): the ONE plan-cache read of a run, shared by every plan-probe check.
        ["SQLTriage.Data.Services.PlanProbe.PlanCacheReader.ReadAsync"] = (Kind.Read, "one plan-cache SELECT per server per audit run (dm_exec_query_stats into a table variable, top 50 statement plans and the cursor set as text, dm_exec_function_stats); cost measured in S2 of the lane on OLD2017"),
        ["SQLTriage.Data.DatabaseAvailabilityService.DatabaseExistsAsync"] = (Kind.Read, "sys.databases read"),
        // Lane service-first-u8-stage3 (landing-1): NEWLY VISIBLE, not new code. U8 C10.6/C10.7 replaced raw
        // "Server=...;TrustServerCertificate=..." literals with the server's record (GetConnectionString), which the
        // census recognises as a monitored-server source; the same three are frozen in SessionSafetyCensusTests.
        ["SQLTriage.Data.DatabaseAvailabilityService.DatabaseExistsOnServerAsync"] = (Kind.Read, "sys.databases read (twin of DatabaseExistsAsync)"),
        ["SQLTriage.Pages.CheckValidator.RunModalTest"] = (Kind.Read, "runs the check under test's SQL; IsDangerous (a write-pattern regex) refuses it outside No-Pants mode"),
        ["SQLTriage.Pages.CheckValidator.TestRowAsync"] = (Kind.Read, "runs a check row's SQL; IsDangerous (a write-pattern regex) refuses it outside No-Pants mode"),
        ["SQLTriage.Data.DiagnosticScriptRunner.ProcedureExistsAsync"] = (Kind.Read, "existence probe"),
        ["SQLTriage.Data.Services.DiagnosticProcedureInstallCheck.ReadDefinitionAsync"] = (Kind.Read, "reads one diagnostic procedure's definition from master.sys.sql_modules before and after its install (lane bundle-client-reported-sqltriage-bugs, D2)"),
        ["SQLTriage.Data.Services.DiagnosticProcedureInstallCheck.DropAsync"] = (Kind.Write, "drops a diagnostic procedure so it can be re-created from the shipped script, after a failed install or on the operator's reinstall tick"),
        ["SQLTriage.Data.Services.DiagnosticProcedureCleanup.ExistingAsync"] = (Kind.Read, "the Full Diagnostics clean-up's existence read: which candidate procedures exist in master.sys.procedures (names bound as JSON); lane service-first-u8-stage2b R6"),
        ["SQLTriage.Data.Services.RawDiagnosticsSettingGuard.ReadOnAsync"] = (Kind.Read, "reads three sys.configurations rows before and after a Full Diagnostics script"),
        ["SQLTriage.Data.Services.RawDiagnosticsSettingGuard.WaitForRunSessionAsync"] = (Kind.Read, "reads sys.dm_exec_requests for the run's own session"),
        ["SQLTriage.Data.Services.RawDiagnosticsSettingGuard.RestoreAsync"] = (Kind.Write, "puts xp_cmdshell, Ole Automation Procedures and show advanced options back to the values read before the same Full Diagnostics script"),
        // Lane healthcheck-online (2026-10-23): the eight round trips and the SQLWATCH reads became ONE batch.
        ["SQLTriage.Data.HealthCheckService.ReadBatchAsync"] = (Kind.Read, "one batched DMV read per poll, session-safety prefix"),
        ["SQLTriage.Data.OptionalDatabaseGuard.ReadFromMasterAsync"] = (Kind.Read, "master catalog read"),
        ["SQLTriage.Data.QueryExecutor.GetSqlWatchInstanceNamesAsync"] = (Kind.Read, "SQLWATCH catalog read"),
        ["SQLTriage.Data.Services.AccessSurfaceCollector.DbReadOrFlagPartialAsync"] = (Kind.Read, "access-surface catalog reads"),
        ["SQLTriage.Data.Services.AccessSurfaceCollector.ServerReadOrFlagPartialAsync"] = (Kind.Read, "access-surface catalog reads"),
        ["SQLTriage.Data.Services.AccessSurfaceCollector.TraceDbReadOrRecordGapAsync"] = (Kind.Read, "principal trace reads"),
        ["SQLTriage.Data.Services.AccessSurfaceCollector.TraceServerReadOrRecordGapAsync"] = (Kind.Read, "principal trace reads"),
        ["SQLTriage.Data.Services.AccessSurfaceCollector.ProbePrivilegeAsync"] = (Kind.Read, "HAS_PERMS_BY_NAME probe"),
        ["SQLTriage.Data.Services.AccessSurfaceCollector.ReadWindowsGroupMembersAsync"] = (Kind.Read, "xp_logininfo lists group members (read)"),
        ["SQLTriage.Data.Services.AgentMailChainProbe.ReadOrRecordGapAsync"] = (Kind.Read, "msdb mail-chain reads"),
        ["SQLTriage.Data.Services.AlertSubjectResolver.ResolveDeadlockAsync"] = (Kind.Read, "system_health event-file read, TOP (1), last 10 minutes (findings-name-the-object)"),
        ["SQLTriage.Data.Services.AlertSubjectResolver.ResolveBlockingAsync"] = (Kind.Read, "dm_exec_requests / dm_exec_sessions, then sys.partitions or OBJECT_NAME for the waited-on object"),
        ["SQLTriage.Data.Services.AlertSubjectResolver.ResolveVlfAsync"] = (Kind.Read, "sys.dm_db_log_info per database, the vlf_count alert's own filter"),
        ["SQLTriage.Data.Services.AlertSubjectResolver.ResolvePlanConvertAsync"] = (Kind.Read, "the implicit_column_conversions alert's own TOP (50) plan sample, XQuery exist() on the convert warning, TOP (3) plans (bundle-alerts-small M1)"),
        ["SQLTriage.Data.Services.AlertSubjectResolver.ResolveJobHistoryLimiterAsync"] = (Kind.Read, "sys.dm_exec_requests read, TOP (1), for msdb.dbo.sp_jobhistory_row_limiter (wave3-queue-fixes)"),
        ["SQLTriage.Data.Services.AlertSubjectResolver.ReadSpaceAsync"] = (Kind.Read, "the space alerts' own per-file query (framework-m1-stage-a1); INSERT into a table variable only"),
        ["SQLTriage.Data.Services.Assessment.SqlCheckExecutor.RunAsync"] = (Kind.Read, "shipped assessment check SQL"),
        ["SQLTriage.Data.Services.BenchmarkService.GetCpuSchedulerDelayAsync"] = (Kind.Read, "DMV read"),
        ["SQLTriage.Data.Services.BenchmarkService.GetSignalWaitPercentageAsync"] = (Kind.Read, "wait-stats DMV read"),
        ["SQLTriage.Data.Services.BlockingForensicsService.CaptureBlockingAsync"] = (Kind.Read, "DMV read"),
        ["SQLTriage.Data.Services.BlockingForensicsService.GetLivePlanForSpidAsync"] = (Kind.Read, "DMV read"),
        ["SQLTriage.Data.Services.BlockingForensicsService.GetQueryStoreLockWaitsAsync"] = (Kind.Read, "Query Store read"),
        ["SQLTriage.Data.Services.BlockingForensicsService.ReadAndRecordDeadlocksAsync"] = (Kind.Read, "system_health read; records locally"),
        ["SQLTriage.Data.Services.ChangedObjectsService.CollectDatabaseInventoryAsync"] = (Kind.Read, "catalog read"),
        ["SQLTriage.Data.Services.ChangedObjectsService.ListAccessibleDatabasesAsync"] = (Kind.Read, "catalog read"),
        ["SQLTriage.Data.Services.CodeHotspotsService.GetDatabasesAndLeftOutAsync"] = (Kind.Read, "query-stats DMV read (database grain and what the monitoring rule left out, one pass; lane bundle-hotspots-collector replaced the GetDatabasesAsync and GetLeftOutAsync rows)"),
        ["SQLTriage.Data.Services.CodeHotspotsService.GetObjectsAsync"] = (Kind.Read, "query-stats DMV read"),
        ["SQLTriage.Data.Services.CodeHotspotsService.GetStatementsAsync"] = (Kind.Read, "query-stats DMV read"),
        // Lane query-centric-drilldown (2026-10-15): the Query drill-down page's reads (QueryContextSql). The by-hash read wraps a
        // SELECT in sp_executesql only so the SQL 2019+ DMV name binds where it exists.
        ["SQLTriage.Data.Services.QueryContext.QueryContextService.GetRowsAsync"] = (Kind.Read, "query-stats DMV read (top statements by query hash)"),
        ["SQLTriage.Data.Services.QueryContext.QueryContextService.GetPlansAsync"] = (Kind.Read, "statement-level plan read (dm_exec_text_query_plan)"),
        ["SQLTriage.Data.Services.QueryContext.QueryContextService.GetByHashAsync"] = (Kind.Read, "missing-index-by-query-hash DMV read (2019+, SELECT inside sp_executesql)"),
        ["SQLTriage.Data.Services.QueryContext.QueryContextService.GetCurrentBlockingAsync"] = (Kind.Read, "dm_exec_requests read (blocking now)"),
        // Lane top-queries-s2-query-store-trend (2026-10-16): the one Query Store runtime-stats reader's executor. Both of its
        // commands are reads: a sys.databases pre-check in master, then per database a SELECT inside that database's sp_executesql.
        ["SQLTriage.Data.Services.QueryContext.QueryStoreRuntimeStatsExecutor.ReadAsync"] = (Kind.Read, "Query Store runtime-stats SELECT per database inside sp_executesql (sys.query_store_*), read only; sys.databases pre-check in master"),
        ["SQLTriage.Data.Services.ConsolidationAnalysisService.GatherWorkloadTelemetryAsync"] = (Kind.Read, "DMV / Query Store read"),
        ["SQLTriage.Data.Services.ConsolidationAnalysisService.ProbeServerAsync"] = (Kind.Read, "SERVERPROPERTY / DMV read"),
        ["SQLTriage.Data.Services.Discovery.SqlTopologyProbe.ProbeAsync"] = (Kind.Read, "INSERT into a table VARIABLE only, then SELECT"),
        ["SQLTriage.Data.Services.DiskIoService.GetInventoryAsync"] = (Kind.Read, "DMV read"),
        ["SQLTriage.Data.Services.DiskIoService.SampleVfsAsync"] = (Kind.Read, "virtual-file-stats read"),
        ["SQLTriage.Data.Services.HintOverrideScriptService.ReadFactsAsync"] = (Kind.Read, "Query Store read; the script it builds is text, never run"),
        ["SQLTriage.Data.Services.IndexAnalysisService.ReadDatabaseRankingAsync"] = (Kind.Read, "INSERT into a table VARIABLE only, then SELECT"),
        ["SQLTriage.Data.Services.IndexAnalysisService.ReadFragmentedIndexesAsync"] = (Kind.Read, "index physical-stats read"),
        ["SQLTriage.Data.Services.IndexAnalysisService.ReadMissingIndexesAsync"] = (Kind.Read, "missing-index DMV read"),
        ["SQLTriage.Data.Services.IndexAnalysisService.ReadUnusedIndexesAsync"] = (Kind.Read, "index-usage DMV read"),
        ["SQLTriage.Data.Services.IndexAnalysisService.ReadUsageWindowAsync"] = (Kind.Read, "sqlserver_start_time read"),
        ["SQLTriage.Data.Services.Jobs.AgRoleResolverService.GetReplicaRolesAsync"] = (Kind.Read, "AG DMV read"),
        ["SQLTriage.Data.Services.Jobs.JobInventoryService.GetJobsAsync"] = (Kind.Read, "msdb job read"),
        ["SQLTriage.Data.Services.Licensing.InstanceFingerprintProbe.ProbeAsync"] = (Kind.Read, "SERVERPROPERTY read"),
        ["SQLTriage.Data.Services.LicensingEstimator.ProbeAgReplicasAsync"] = (Kind.Read, "AG DMV read"),
        ["SQLTriage.Data.Services.LicensingEstimator.ProbeServerAsync"] = (Kind.Read, "SERVERPROPERTY / DMV read"),
        ["SQLTriage.Data.Services.MaintenanceScriptService.GenerateCheckDbScriptAsync"] = (Kind.Read, "reads databases; the DBCC script is text the operator copies, never run here"),
        ["SQLTriage.Data.Services.MaintenanceScriptService.GenerateIndexMaintenanceScriptAsync"] = (Kind.Read, "reads index stats; the script is text, never run here"),
        ["SQLTriage.Data.Services.MaintenanceScriptService.GenerateStatisticsUpdateScriptAsync"] = (Kind.Read, "reads stats; the script is text, never run here"),
        // MissingIndexService's own read row DELETED 2026-11-26 (lane missing-index-dmv-snapshots-survive-restart, D2): it moved here.
        ["SQLTriage.Data.Services.MissingIndexSnapshotReader.ReadAsync"] = (Kind.Read, "missing-index DMV read, one batch, session-safety prefix"),
        ["SQLTriage.Data.Services.MonitoringPermissionProbe.ProbeAsync"] = (Kind.Read, "permission probe (HAS_PERMS_BY_NAME)"),
        ["SQLTriage.Data.Services.Portal.BackupCollector.QueryBackupSnapshot"] = (Kind.Read, "msdb backup-history read"),
        ["SQLTriage.Data.Services.Portal.CapacityCollector.QueryDiskSnapshot"] = (Kind.Read, "volume-stats DMV read"),
        ["SQLTriage.Data.Services.Portal.IdentityManifestExporter.ReadIdentitiesAsync"] = (Kind.Read, "SERVERPROPERTY read"),
        ["SQLTriage.Data.Services.PowerEstimateService.ProbeAsync"] = (Kind.Read, "DMV read"),
        ["SQLTriage.Data.Services.Remediation.DbatoolsRemediationExecutor.RowsAsync"] = (Kind.Read, "pre-state probes (offenders query, provenance snapshot); the writes are ExecuteNonQueryAsync"),
        ["SQLTriage.Data.Services.Remediation.DbatoolsRemediationExecutor.ScalarAsync"] = (Kind.Read, "existence / value probes before and after a write"),
        ["SQLTriage.Data.Services.Remediation.DeferredVerificationService.VerifyNowAsync"] = (Kind.Read, "post-remediation verification SELECT"),
        ["SQLTriage.Data.Services.Remediation.ServerSizingService.ReadAsync"] = (Kind.Read, "sizing DMV read"),
        ["SQLTriage.Data.Services.RestoreVerifyService.QueryMostRecentFullTargets"] = (Kind.Read, "msdb backupset read"),
        ["SQLTriage.Data.Services.RiskReport.LiveRiskAssessmentSource.LoadHeaderAsync"] = (Kind.Read, "SERVERPROPERTY read"),
        ["SQLTriage.Data.Services.RiskReport.LiveRiskAssessmentSource.LoadRowsAsync"] = (Kind.Read, "assessment reads"),
        ["SQLTriage.Data.Services.ServerConfigBaselineService.FetchLiveConfigAsync"] = (Kind.Read, "sys.configurations read (the show-advanced-options toggle was deleted, R4)"),
        ["SQLTriage.Data.Services.ServerConfigReviewService.RunReviewForInstanceAsync"] = (Kind.Read, "configuration review reads"),
        ["SQLTriage.Data.Services.SqlAssessmentService.GetServerInfoAsync"] = (Kind.Read, "INSERT into a table variable from xp_regread; read only"),
        ["SQLTriage.Data.Services.SqlAssessmentService.GetServerNameAsync"] = (Kind.Read, "@@SERVERNAME"),
        ["SQLTriage.Data.Services.SqlAssessmentService.RunMissingIndexAuditAsync"] = (Kind.Read, "missing-index read; CREATE INDEX appears only in the text it builds"),
        ["SQLTriage.Data.Services.SqlAssessmentService.RunServerAssessmentAsync"] = (Kind.Read, "session SET statements only (SqlSessionSafety.BuildPrefix + SET LOCK_TIMEOUT -1): puts the session back to the server defaults before the assessment engine reads the catalogue (K10, W5-03)"),
        ["SQLTriage.Data.Services.ServerDocumentationService.CaptureAsync"] = (Kind.Read, "sends SqlSessionSafety.DefaultPrefix alone (session SET options) before the SMO documentation reads (K10)"),
        ["SQLTriage.Data.Services.XEventService.GetAllSessionsAsync"] = (Kind.Read, "sys.server_event_sessions + sys.dm_xe_sessions read (DR-1)"),
        ["SQLTriage.Data.Services.XEventService.GetSessionsAsync"] = (Kind.Read, "sys.server_event_sessions + sys.dm_xe_sessions read (DR-1)"),
        ["SQLTriage.Data.SessionDataService.FetchSessionsAsync"] = (Kind.Read, "sessions DMV read"),
        // Lane live-session-sampler (2026-11-20): the same kind as the old live fetch above (orchestrator's ruling F7); its batch is lighter.
        ["SQLTriage.Data.Services.LiveSessionSampler.ReadBatchAsync"] = (Kind.Read, "live session DMV read, one batch per tick while a viewer is subscribed and watching"),
        ["SQLTriage.Data.Services.LiveSessionSampler.ReadTextAsync"] = (Kind.Read, "statement text read, once per statement key while a viewer is subscribed"),
        ["SQLTriage.Data.Services.LiveSessionSampler.ReadCardAsync"] = (Kind.Read, "the session card's Full query or Plan read, one batch per button press"),
        ["SQLTriage.Data.Services.LiveSessionSampler.ReadQueryStatsAsync"] = (Kind.Read, "the busiest-statements panel's probe, read A, read B or details batch: plan-cache SELECTs only, one batch per press, confirm or window end"),
        ["SQLTriage.Data.SessionDataService.GetBlockingChainAsync"] = (Kind.Read, "blocking DMV read"),
        ["SQLTriage.Data.SessionDataService.GetQueryPlanAsync"] = (Kind.Read, "plan DMV read"),
        ["SQLTriage.Pages.AgentJobTimeline.FetchJobHistoryAsync"] = (Kind.Read, "msdb job-history read"),
        ["SQLTriage.Pages.CapacityPlanning.LoadDiskForecastsFromServer"] = (Kind.Read, "volume-stats read"),
        ["SQLTriage.Pages.EnvironmentView.ScanServerAsync"] = (Kind.Read, "DMV read"),
        ["SQLTriage.Pages.ReplicationMap.ScanAsync"] = (Kind.Read, "INSERT into a table VARIABLE from replication metadata; read only"),
        ["SQLTriage.Pages.ScheduledTasks.CheckOlaJobsAsync"] = (Kind.Read, "msdb job read"),
        ["SQLTriage.Pages.Servers.CheckPerformanceMonitorDatabase"] = (Kind.Read, "catalog read"),
        ["SQLTriage.Pages.Servers.CheckSqlWatchDatabase"] = (Kind.Read, "catalog read"),
        // Private build only (-p:SQLTriagePrivate=true compiles Data/Services/PerformanceReport/**); absent from every other
        // profile. Unclassified since at least 932d8126 (gate GT-08, lane service-first-u8-stage2b) and unseen because no gate
        // ran this census on full+private until lane private-profile-tests-run-by-no-gate (2026-10-16) added that leg.
        ["SQLTriage.Data.Services.PerformanceReport.PerformanceReportComposer.ResolveCanonicalAsync"] = (Kind.Read, "SELECT SERVERPROPERTY('ServerName'), one scalar, 15 s timeout"),
    };

    /// <summary>
    /// Sinks deliberately outside this lane, BY NAME, each with the reason. They are printed on every run.
    /// </summary>
    internal static readonly Dictionary<string, string> Allowlisted = new(StringComparer.Ordinal)
    {
        ["SQLTriage.Data.QueryExecutor.ExecuteQueryAsync"] =
            "dashboard panels run operator-editable SQL on every refresh; the save check (SqlSafetyValidator) and the load check (DangerousExecGuard) both pass plain DML (gate F1, PROVED 2026-10-09), so this is NOT a read. Gating every render is a scope call: meta queue item scheduled-task-engine-nopants (operator SQL outside a control; Adrian 2026-10-09 hold-explain-ask)",
        ["SQLTriage.Components.Shared.PanelEditorModal.TestQuery"] =
            "UN-GATED by Adrian 2026-10-09 (ruling 2026-10-09-0346 item 2): the same operator SQL runs ungated on every dashboard refresh, so gating the test is no barrier; the class is queue item scheduled-task-engine-nopants",
        ["SQLTriage.Components.Shared.PanelEditorModal.DetectColumns"] =
            "UN-GATED by Adrian 2026-10-09, twin of TestQuery (same decision file, item 2)",
        // Lane alerts-blind-under-load (2026-10-14): every alert query of the evaluator and the baseline seeder now runs
        // in ONE executor, so the row that carries the command moved from AlertEvaluationService.ExecuteAlertQueryAsync
        // (and the six special handlers, which were Read rows) to AlertQueryBudget.ExecuteScalarAsync. Same reason.
        ["SQLTriage.Data.Services.AlertQueryBudget.ExecuteScalarAsync"] =
            "the alert engine runs operator-defined alert queries on its own timer; a twin of ScheduledTaskEngine's timer, not a control. Folded into meta queue item scheduled-task-engine-nopants (Adrian 2026-10-09: hold, say why, ask; ruling 2026-10-09-0345 item 4). Since lane alerts-blind-under-load (2026-10-14) this one executor also runs the six special handlers' fixed reads (SELECT 1, the power-plan registry read, the error-log scans, suspect_pages, the deadlock counter), which were Read rows of their own",
        // Lane bundle-alert-round-trips (2026-10-26): the batch executor is a twin of ExecuteScalarAsync above: it runs the
        // same operator-defined standard alert queries (the members of one shared-DMV group, AlertBatchGroups) as ONE
        // command, each in its own sp_executesql scope. Same reason, same queue item.
        ["SQLTriage.Data.Services.AlertQueryBudget.ExecuteBatchAsync"] =
            "twin of AlertQueryBudget.ExecuteScalarAsync: the alert engine's own timer runs the SAME operator-defined standard alert queries, batched per shared-DMV group (lane bundle-alert-round-trips); folded into meta queue item scheduled-task-engine-nopants with it",
        ["SQLTriage.Data.DiagnosticScriptRunner.ExecuteScriptAsync"] =
            "Full Audit installs its diagnostic procedures behind run_scripts; EXEMPT by Adrian's ruling 2026-10-09 (\"Exempt it, record why\"): it is the product's core audit and its disclosed footprint (ruling 2026-10-09-0345 item 3)",
        ["SQLTriage.Data.Services.DiagnosticProcedureInstallCheck.DropAsync"] =
            "the install half of the EXEMPT Full Audit run above, reached only through DiagnosticScriptRunner.ExecuteScriptAsync: it drops only a procedure the script it runs for is about to re-create, journalled, with the name bound (lane bundle-client-reported-sqltriage-bugs, D2 and Adrian's reinstall option, 2026-11-02)",
        ["SQLTriage.Data.Services.RawDiagnosticsSettingGuard.RestoreAsync"] =
            "the restore half of the EXEMPT Full Audit run above, reached only through DiagnosticScriptRunner.ExecuteScriptAsync: it writes back only values the same script changed (orchestrator ruling, lane service-first-u8-stage2 2026-10-10, on that lane's overrule list)",
    };

    /// <summary>
    /// Non-component roots that are out of scope, recorded by name. The census never treats them as roots
    /// (only component methods are), so this list is documentation the test prints, not an exemption it applies.
    /// </summary>
    internal static readonly Dictionary<string, string> OutOfScopeRoots = new(StringComparer.Ordinal)
    {
        ["SQLTriage.Data.Services.ScheduledTaskEngine (60 s timer)"] =
            "runs scheduled SqlQuery and restore-verify tasks with no No-Pants check; not a control, a scope call (brief section 3, needs-adrian queue item)",
    };

    private const BindingFlags All = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance
                                   | BindingFlags.Static | BindingFlags.DeclaredOnly;

    private static readonly MethodInfo GateEntry = typeof(INoPantsGate).GetMethod(nameof(INoPantsGate.TryPass))!;

    // ── the analysis, shared by the product census and the compiled specimens ──

    internal sealed class Analysis
    {
        public readonly Dictionary<MethodBase, HashSet<MethodBase>> Edges = new(MethodComparer.I);
        public readonly HashSet<MethodBase> Gated = new(MethodComparer.I);
        public readonly HashSet<MethodBase> Roots = new(MethodComparer.I);
        public readonly List<string> Unresolved = new();
        public int Decoded;
    }

    internal static Analysis Build(Assembly asm, Func<Type, bool> isRootType)
    {
        var a = new Analysis();
        var types = SessionSafetyAnalyzer.TypesOf(asm);
        var kickoffOf = new Dictionary<Type, MethodBase>();
        var dispatch = new Dictionary<MethodBase, List<MethodBase>>(MethodComparer.I);

        foreach (var t in types)
        {
            if (t == null) continue;
            var rootType = isRootType(SessionSafetyAnalyzer.Root(t));
            foreach (var m in I1ConfigStoreAnalyzer.DeclaredMethods(t))
            {
                if (!a.Edges.TryGetValue(m, out var outs)) a.Edges[m] = outs = new HashSet<MethodBase>(MethodComparer.I);
                if (rootType) a.Roots.Add(m);

                var sm = m.GetCustomAttribute<StateMachineAttribute>()?.StateMachineType;
                if (sm != null)
                {
                    kickoffOf[sm] = m;
                    var mn = sm.GetMethod("MoveNext", All);
                    if (mn != null) outs.Add(mn);
                }

                var il = I1ConfigStoreAnalyzer.IlOf(m);
                if (il == null) continue;
                a.Decoded++;
                foreach (var x in I1ConfigStoreAnalyzer.Decode(il))
                {
                    if (x.Op != OpCodes.Call && x.Op != OpCodes.Callvirt && x.Op != OpCodes.Newobj
                        && x.Op != OpCodes.Ldftn && x.Op != OpCodes.Ldvirtftn) continue;
                    var called = I1ConfigStoreAnalyzer.Resolve(m.Module, x.Token, m);
                    if (called == null) { a.Unresolved.Add($"{Name(m)} +0x{x.Offset:X4} {x.Op.Name} 0x{x.Token:X8}"); continue; }
                    if (Same(called, GateEntry) || (called.Name == GateEntry.Name && called.DeclaringType != null
                        && typeof(INoPantsGate).IsAssignableFrom(called.DeclaringType)))
                        a.Gated.Add(m);
                    outs.Add(called);
                }
            }

            // The dispatch map, from metadata (as SessionSafetyAnalyzer.BuildDispatchTargets reads it).
            if (t.IsInterface) continue;
            Type[] itfs;
            try { itfs = t.GetInterfaces(); } catch { itfs = Array.Empty<Type>(); }
            foreach (var itf in itfs)
            {
                if (itf.Assembly != asm) continue;
                try
                {
                    var map = t.GetInterfaceMap(itf);
                    for (int i = 0; i < Math.Min(map.InterfaceMethods.Length, map.TargetMethods.Length); i++)
                        AddDispatch(dispatch, map.InterfaceMethods[i], map.TargetMethods[i]);
                }
                catch { }
            }
            foreach (var m in t.GetMethods(All))
            {
                if (!m.IsVirtual || m.IsAbstract) continue;
                MethodInfo? b;
                try { b = m.GetBaseDefinition(); } catch { continue; }
                if (b == null || Same(b, m) || b.DeclaringType?.Assembly != asm) continue;
                AddDispatch(dispatch, b, m);
            }
        }

        // A call to a declaration reaches every body the CLR can dispatch it to.
        foreach (var outs in a.Edges.Values)
            foreach (var d in outs.ToList())
                if (dispatch.TryGetValue(d, out var impls)) outs.UnionWith(impls);

        // A compiler-generated method (closure, lambda, state machine) is reached through the method that created it
        // (ldftn / newobj / the state-machine edge), so it is a root of its own only when NOTHING in the graph reaches
        // it. Without this, a lambda written inside a gated handler would be a root that skips its own gate.
        // Measured 2026-10-09 (builder): PanelEditorModal.TestQuery runs its SQL in `<TestQuery>b__0`, created after
        // the gate call. A lambda created in an UNGATED method is still found, through that method (specimen
        // UngatedLambdaClick below). Deviation from critic C4's wording, reported in the lane notes.
        var reached = new HashSet<MethodBase>(a.Edges.Values.SelectMany(v => v), MethodComparer.I);
        a.Roots.RemoveWhere(m => IsCompilerGenerated(m) && reached.Contains(m));

        // A gate call inside a state machine gates the async method that owns it.
        foreach (var g in a.Gated.ToList())
            for (var t = g.DeclaringType; t != null; t = t.DeclaringType)
                if (g.Name == "MoveNext" && kickoffOf.TryGetValue(t, out var kick)) { a.Gated.Add(kick); break; }

        return a;
    }

    private static bool IsCompilerGenerated(MethodBase m)
    {
        if (m.Name.StartsWith("<", StringComparison.Ordinal)) return true;
        for (var t = m.DeclaringType; t != null; t = t.DeclaringType)
            if (t.Name.StartsWith("<", StringComparison.Ordinal)) return true;
        return false;
    }

    private static void AddDispatch(Dictionary<MethodBase, List<MethodBase>> d, MethodBase? decl, MethodBase? impl)
    {
        if (decl == null || impl == null) return;
        if (!d.TryGetValue(decl, out var l)) d[decl] = l = new List<MethodBase>();
        if (!l.Contains(impl, MethodComparer.I)) l.Add(impl);
    }

    /// <summary>Roots that still reach a sink once every gated method is deleted, each with one path.</summary>
    internal static List<string> Offenders(Analysis a, ISet<MethodBase> sinks)
    {
        var reverse = new Dictionary<MethodBase, List<MethodBase>>(MethodComparer.I);
        foreach (var (from, outs) in a.Edges)
        {
            if (a.Gated.Contains(from)) continue;
            foreach (var to in outs)
            {
                if (!reverse.TryGetValue(to, out var l)) reverse[to] = l = new List<MethodBase>();
                l.Add(from);
            }
        }
        var next = new Dictionary<MethodBase, MethodBase?>(MethodComparer.I);
        var q = new Queue<MethodBase>();
        foreach (var s in sinks) if (!a.Gated.Contains(s) && next.TryAdd(s, null)) q.Enqueue(s);
        while (q.Count > 0)
        {
            var cur = q.Dequeue();
            if (!reverse.TryGetValue(cur, out var callers)) continue;
            foreach (var c in callers)
                if (!a.Gated.Contains(c) && next.TryAdd(c, cur)) q.Enqueue(c);
        }

        var result = new List<string>();
        foreach (var r in a.Roots.Where(next.ContainsKey).OrderBy(Name, StringComparer.Ordinal))
        {
            var path = new List<string>();
            for (MethodBase? p = r; p != null && path.Count < 40; p = next[p]) path.Add(Name(p));
            result.Add(string.Join(" -> ", path));
        }
        return result;
    }

    // ── the product census ──

    private static bool IsComponent(Type t) => typeof(ComponentBase).IsAssignableFrom(t);

    [Fact]
    public void Every_component_method_that_reaches_a_client_write_sink_calls_the_gate()
    {
        var asm = typeof(INoPantsGate).Assembly;
        var a = Build(asm, IsComponent);
        var rows = SessionSafetyAnalyzer.Census(asm).Select(r => r.Owner + "." + r.Method).ToHashSet(StringComparer.Ordinal);

        // Group every node under the census row it folds into (Owner = outermost type, Method = authored name).
        var byRow = new Dictionary<string, List<MethodBase>>(StringComparer.Ordinal);
        foreach (var m in a.Edges.Keys)
        {
            if (m.DeclaringType == null) continue;
            var key = (SessionSafetyAnalyzer.Root(m.DeclaringType).FullName ?? "?") + "." + SessionSafetyAnalyzer.OriginName(m);
            if (!rows.Contains(key)) continue;
            if (!byRow.TryGetValue(key, out var l)) byRow[key] = l = new List<MethodBase>();
            l.Add(m);
        }

        // Rows reachable from any root in the UNGATED graph: these are the rows that must be classified.
        var reach = Reach(a, a.Roots);
        var reachable = byRow.Where(kv => kv.Value.Any(reach.Contains)).Select(kv => kv.Key).OrderBy(k => k, StringComparer.Ordinal).ToList();

        var sinks = new HashSet<MethodBase>(MethodComparer.I);
        var unclassified = new List<string>();
        foreach (var row in reachable)
        {
            if (Allowlisted.TryGetValue(row, out var why)) { _out.WriteLine($"ALLOWLISTED {row}: {why}"); continue; }
            if (!Classified.TryGetValue(row, out var c))
            {
                unclassified.Add(row);
                _out.WriteLine($"UNCLASSIFIED {row} | literals with a write-ish word: {string.Join(" ; ", WriteHints(byRow[row]))}");
                continue;
            }
            _out.WriteLine($"ROW {c.Kind,-8} {row}: {c.Why}");
            if (c.Kind == Kind.Read) continue;
            var setters = byRow[row].Where(SetsCommandText).ToList();
            foreach (var m in setters.Count > 0 ? setters : byRow[row]) sinks.Add(m);
        }
        foreach (var r in OutOfScopeRoots) _out.WriteLine($"OUT-OF-SCOPE ROOT {r.Key}: {r.Value}");

        // The handler list: every root that reaches a sink in the ungated graph, gated or not.
        var handlers = Offenders(new Analysis_NoGates(a).Value, sinks);
        foreach (var h in handlers) _out.WriteLine("HANDLER-PATH " + h);
        var offenders = Offenders(a, sinks);
        foreach (var o in offenders) _out.WriteLine("OFFENDER " + o);
        foreach (var u in a.Unresolved) _out.WriteLine("UNRESOLVED " + u);
        _out.WriteLine($"methods decoded {a.Decoded}; roots {a.Roots.Count}; census rows {rows.Count}; reachable rows {reachable.Count}; "
                       + $"sink nodes {sinks.Count}; gated methods {a.Gated.Count}; handler paths {handlers.Count}; offenders {offenders.Count}");

        // Haystack: a census that sees no sink or no gated method is not reading the code.
        Assert.True(sinks.Count > 0, "No sink node was found, so the census is not reading the assembly.");
        Assert.True(a.Gated.Count > 0, "No method calls INoPantsGate.TryPass, so the census cannot tell gated from ungated.");
        Assert.True(unclassified.Count == 0,
            "These census rows (SQL sent to a monitored server) are reachable from a UI component and are not classified in "
            + "NoPantsGateIlCensusTests.Classified. Classify each as Write, Load, FreeText (a sink) or Read (with the reason):\n"
            + string.Join("\n", unclassified));
        Assert.True(offenders.Count == 0,
            "These component methods reach SQL that writes to, starts a capture on, or loads a client server, and no method on "
            + "the path calls INoPantsGate.TryPass. Call it first in the handler and show its reason (lane server-capture-nopants-gate, I1):\n"
            + string.Join("\n", offenders));
    }

    /// <summary>
    /// TRIPWIRE (it scans characters, so it is not the guarantee): a row classified Read holds no write token in
    /// its string literals. Scoped to the census rows reachable from a component (critic C8). CREATE INDEX is not a
    /// token: the shipped readers hold it inside IF NOT EXISTS probes (critic C8).
    /// </summary>
    [Fact]
    public void Read_rows_hold_no_write_literal()
    {
        var tokens = new[] { "EVENT SESSION", "KILL ", "sp_start_job", "sp_stop_job", "sp_update_job", "sp_add_job",
                             "sp_delete_job", "RECONFIGURE", "sp_configure" };
        var asm = typeof(INoPantsGate).Assembly;
        var reads = Classified.Where(kv => kv.Value.Kind == Kind.Read).Select(kv => kv.Key).ToHashSet(StringComparer.Ordinal);
        var hits = new List<string>();
        int scanned = 0;
        foreach (var t in SessionSafetyAnalyzer.TypesOf(asm))
        {
            if (t == null) continue;
            foreach (var m in I1ConfigStoreAnalyzer.DeclaredMethods(t))
            {
                var key = (SessionSafetyAnalyzer.Root(t).FullName ?? "?") + "." + SessionSafetyAnalyzer.OriginName(m);
                if (!reads.Contains(key)) continue;
                var il = I1ConfigStoreAnalyzer.IlOf(m);
                if (il == null) continue;
                scanned++;
                foreach (var x in I1ConfigStoreAnalyzer.Decode(il))
                {
                    if (x.Op != OpCodes.Ldstr) continue;
                    string s;
                    try { s = m.Module.ResolveString(x.Token); } catch { continue; }
                    foreach (var tok in tokens)
                        if (s.Contains(tok, StringComparison.OrdinalIgnoreCase)) hits.Add($"{key} ({Name(m)}) holds \"{tok}\"");
                }
            }
        }
        _out.WriteLine($"TRIPWIRE scanned {scanned} methods in {reads.Count} Read rows; hits {hits.Count}");
        foreach (var h in hits) _out.WriteLine("HIT " + h);
        Assert.True(hits.Count == 0, "A row classified Read holds a write token in a literal. Reclassify it as a sink, or "
                                     + "say in its reason why the literal is not sent:\n" + string.Join("\n", hits));
    }

    // ── positive control (critic C4, m4): compiled specimens in THIS assembly ──

    [Fact]
    public void A_two_hop_async_chain_without_the_gate_is_found()
    {
        var a = Build(typeof(NoPantsGateIlCensusTests).Assembly, t => t == typeof(NoPantsCensusSpecimen));
        var sinks = new HashSet<MethodBase>(MethodComparer.I);
        foreach (var m in I1ConfigStoreAnalyzer.DeclaredMethods(typeof(NoPantsCensusSpecimen))
                     .Where(m => m.Name == nameof(NoPantsCensusSpecimen.SinkTwin) || m.Name == nameof(NoPantsCensusSpecimen.LambdaSink)))
            sinks.Add(m);
        var sm = typeof(NoPantsCensusSpecimen).GetMethod("SinkAsync", All)!.GetCustomAttribute<AsyncStateMachineAttribute>()!.StateMachineType;
        sinks.Add(sm.GetMethod("MoveNext", All)!);

        var offenders = Offenders(a, sinks);
        foreach (var o in offenders) _out.WriteLine("SPECIMEN OFFENDER " + o);
        Assert.Contains(offenders, o => o.StartsWith("NoPantsCensusSpecimen.UngatedClick ", StringComparison.Ordinal));
        Assert.DoesNotContain(offenders, o => o.StartsWith("NoPantsCensusSpecimen.GatedClick ", StringComparison.Ordinal));
        Assert.DoesNotContain(offenders, o => o.Contains("<GatedClick>", StringComparison.Ordinal));
        // A lambda that does the work: found when its creator is ungated, quiet when its creator is gated.
        Assert.Contains(offenders, o => o.StartsWith("NoPantsCensusSpecimen.UngatedLambdaClick ", StringComparison.Ordinal));
        Assert.DoesNotContain(offenders, o => o.StartsWith("NoPantsCensusSpecimen.GatedLambdaClick ", StringComparison.Ordinal));
        Assert.DoesNotContain(offenders, o => o.Contains("<GatedLambdaClick>", StringComparison.Ordinal));
    }

    // ── helpers ──

    private static HashSet<MethodBase> Reach(Analysis a, IEnumerable<MethodBase> from)
    {
        var seen = new HashSet<MethodBase>(MethodComparer.I);
        var q = new Queue<MethodBase>(from);
        foreach (var f in q) seen.Add(f);
        while (q.Count > 0)
            if (a.Edges.TryGetValue(q.Dequeue(), out var outs))
                foreach (var o in outs) if (seen.Add(o)) q.Enqueue(o);
        return seen;
    }

    private sealed class Analysis_NoGates
    {
        public readonly Analysis Value;
        public Analysis_NoGates(Analysis a)
        {
            Value = new Analysis();
            foreach (var kv in a.Edges) Value.Edges[kv.Key] = kv.Value;
            Value.Roots.UnionWith(a.Roots);
        }
    }

    /// <summary>A diagnostic for the classifier, printed beside an UNCLASSIFIED row only. Never a verdict.</summary>
    private static IEnumerable<string> WriteHints(IEnumerable<MethodBase> methods)
    {
        var words = new[] { "INSERT", "UPDATE ", "DELETE", "MERGE", "CREATE ", "ALTER ", "DROP ", "EXEC", "KILL", "sp_",
                            "RECONFIGURE", "TRUNCATE", "BACKUP", "RESTORE", "DBCC", "WAITFOR", "EVENT SESSION" };
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var m in methods)
        {
            var il = I1ConfigStoreAnalyzer.IlOf(m);
            if (il == null) continue;
            foreach (var x in I1ConfigStoreAnalyzer.Decode(il))
            {
                if (x.Op != OpCodes.Ldstr) continue;
                string s;
                try { s = m.Module.ResolveString(x.Token); } catch { continue; }
                foreach (var w in words)
                {
                    int i = s.IndexOf(w, StringComparison.OrdinalIgnoreCase);
                    if (i < 0) continue;
                    var snip = s.Substring(Math.Max(0, i - 10), Math.Min(60, s.Length - Math.Max(0, i - 10))).Replace('\r', ' ').Replace('\n', ' ');
                    if (seen.Add(snip)) yield return snip;
                }
            }
        }
    }

    private static bool SetsCommandText(MethodBase m)
    {
        var il = I1ConfigStoreAnalyzer.IlOf(m);
        if (il == null) return false;
        foreach (var x in I1ConfigStoreAnalyzer.Decode(il))
        {
            if (x.Op != OpCodes.Call && x.Op != OpCodes.Callvirt && x.Op != OpCodes.Newobj) continue;
            var c = I1ConfigStoreAnalyzer.Resolve(m.Module, x.Token, m);
            if (c != null && SessionSafetyAnalyzer.CommandTextSites.Contains(SessionSafetyAnalyzer.KeyOf(c.DeclaringType, c.Name))) return true;
        }
        return false;
    }

    private static bool Same(MethodBase a, MethodBase b) => a.Module == b.Module && a.MetadataToken == b.MetadataToken;

    internal static string Name(MethodBase m) => (m.DeclaringType?.Name ?? "?") + "." + m.Name;

    internal sealed class MethodComparer : IEqualityComparer<MethodBase>
    {
        public static readonly MethodComparer I = new();
        public bool Equals(MethodBase? x, MethodBase? y) => x != null && y != null && Same(x, y);
        public int GetHashCode(MethodBase m) => HashCode.Combine(m.Module.ModuleVersionId, m.MetadataToken);
    }
}

/// <summary>
/// Compiled specimens for <see cref="NoPantsGateIlCensusTests.A_two_hop_async_chain_without_the_gate_is_found"/>:
/// an ungated handler -> async wrapper -> private async sink (must be found), and its gated twin (must not be).
/// Never rendered; the census only reads its IL.
/// </summary>
public sealed class NoPantsCensusSpecimen : ComponentBase
{
    private INoPantsGate? _gate = null;

    public async Task UngatedClick() => await WrapperAsync();

    public async Task GatedClick()
    {
        if (_gate == null || !_gate.TryPass("Specimen", out _)) return;
        await SinkTwin();
    }

    private async Task WrapperAsync() => await SinkAsync();

    private async Task SinkAsync() => await Task.Yield();

    internal async Task SinkTwin() => await Task.Yield();

    public async Task UngatedLambdaClick()
    {
        Func<Task> work = async () => await LambdaSink();
        await work();
    }

    public async Task GatedLambdaClick()
    {
        if (_gate == null || !_gate.TryPass("Specimen", out _)) return;
        Func<Task> work = async () => await LambdaSink();
        await work();
    }

    internal Task LambdaSink() => Task.CompletedTask;
}
