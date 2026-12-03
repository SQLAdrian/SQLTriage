/* In the name of God, the Merciful, the Compassionate */
using System.Collections.Generic;
using SQLTriage.Data.Services;

namespace SQLTriage.Tests
{
    /// <summary>A file in this repository and a string that must occur in it: the code a permission's WithoutIt
    /// sentence describes.</summary>
    public sealed record PermissionCite(string File, string Contains);

    /// <summary>
    /// THE CITES of <see cref="MonitoringLoginPermissions.All"/>, keyed by permission name: for each permission,
    /// the code its WithoutIt sentence describes, or, for the behaviour of checks that ship in the corpus bundle
    /// rather than in this repository, the setup doc's measured note.
    ///
    /// <para>They live HERE, in the test project, and not in product code (lane community-leak-accesssurface-cite,
    /// 2026-09-29, invariant L-INV-2). Only tests read them, and every string literal in the always-compiled
    /// MonitoringLoginPermissions.cs ships in the COMMUNITY assembly: the cite naming
    /// Data/Services/AccessSurface/AccessSurfaceCollector.cs put a gated name in the community DLL, and the community
    /// publish verifier (scripts/verify-community-build.ps1) refused every community publish (service-first-U1
    /// gate, G-07). All 14 cites moved byte for byte (same File, same Contains).</para>
    ///
    /// <para>Held to the list by MonitoringLoginPermissionsTests: Every_cite_names_a_file_and_a_string_that_exist (each
    /// cited file exists and still holds its string) and The_cite_table_covers_exactly_the_list (the keys equal
    /// All's names, and each permission has at least one cite). The next gated string in product code is caught by
    /// CommunityAssemblyGatedNeedleCensusTests.</para>
    /// </summary>
    internal static class MonitoringLoginPermissionCites
    {
        public static IReadOnlyDictionary<string, IReadOnlyList<PermissionCite>> ByPermission { get; } =
            new Dictionary<string, IReadOnlyList<PermissionCite>>
            {
                [MonitoringLoginPermissions.ViewServerState] = new[]
                {
                    // SQL Server error 300, "VIEW SERVER STATE permission was denied", is mapped to a skipped check whose
                    // reason names the permission the refusal names (D1, PermissionReason.ReasonFor).
                    new PermissionCite("Data/CheckExecutionService.cs", "case 300:   // <permission> permission was denied on object X (VIEW SERVER STATE, VIEW DATABASE STATE, ...)"),
                    new PermissionCite("Data/Services/PermissionReason.cs", "public const string ServerState = \"VIEW SERVER STATE permission required\";"),
                    new PermissionCite("Data/CheckExecutionService.cs", "internal static bool TryMapExpectedConditionSkip("),
                    // Guard G4 in the alerts that read other sessions, enforced by AlertServerStateGuardCensusTests.
                    new PermissionCite("Tests/SQLTriage.Tests/AlertServerStateGuardCensusTests.cs", "internal const string G4Text ="),
                    new PermissionCite("Config/alert-definitions.json", "IF HAS_PERMS_BY_NAME(NULL, NULL, N'VIEW SERVER STATE') = 0 THROW 50005"),
                    // Guard G5 in the event-session alert (lane gemini-tables-build batch 3), also enforced by AlertServerStateGuardCensusTests.
                    new PermissionCite("Tests/SQLTriage.Tests/AlertServerStateGuardCensusTests.cs", "internal const string G5Text ="),
                    new PermissionCite("Config/alert-definitions.json", "IF HAS_PERMS_BY_NAME(NULL, NULL, N'VIEW SERVER STATE') = 0 THROW 50008"),
                    // Test Connection names what VIEW SERVER PERFORMANCE STATE alone does not cover (critic B3-D3 Q1).
                    new PermissionCite("Data/Services/PermissionReportText.cs", "public const string PerformanceStateWithoutServerState ="),
                    // The three error-log alerts: a login without VIEW SERVER STATE is refused the error-log read with 27219 and
                    // the handler fails closed (ErrorLogScanWrapperLiveTests C, through the app's own SqlClient). Measured again
                    // 2026-10-16 (lane bundle-alerts-small D-12, meta evidence/bundle-alerts-small-2026-10-16/d12/, NEW2022 16.0
                    // and AG2 17.0): a VIEW SERVER PERFORMANCE STATE-only login is refused (27219), a VIEW ANY ERROR LOG-only
                    // login is admitted.
                    new PermissionCite("Tests/SQLTriage.Tests/ErrorLogScanWrapperLiveTests.cs", "C_login_without_view_server_state_is_refused_with_27219_never_a_false_zero"),
                    new PermissionCite("Data/Services/AlertEvaluationService.cs", "rethrows, so a refused login (Msg 27219) gets an exception, the handler fails closed"),
                    // Own impact (Part G, RA-4): without the permission the sampler's batch skips its DMV sets and the hour is
                    // stored "not measured: needs VIEW SERVER STATE" (OwnImpactMath.StandingReason).
                    new PermissionCite("Data/Services/OwnImpactMath.cs", "internal const string ReasonNeedsPermission = \"needs VIEW SERVER STATE\";"),
                },
                [MonitoringLoginPermissions.ViewAnyDatabase] = new[]
                {
                    // Guard G1 in the 13 alert bodies, enforced by AlertDatabaseVisibilityGuardCensusTests.
                    new PermissionCite("Config/alert-definitions.json", "IF HAS_PERMS_BY_NAME(NULL, NULL, N'VIEW ANY DATABASE') = 0 THROW 50002"),
                    new PermissionCite("Tests/SQLTriage.Tests/AlertDatabaseVisibilityGuardCensusTests.cs", "internal const string G1Text ="),
                    // Code Hotspots: without it DB_NAME is NULL for every id but master and tempdb (measured 2026-10-12 on
                    // NEW2022 as sqlt_novad, lane code-hotspots-unknown-database); the row then shows its id and this reason.
                    new PermissionCite("Data/Services/DatabaseLabel.cs", ": this login cannot see its name (needs VIEW ANY DATABASE)"),
                    // Live timeline chips (step 4b, P7: error 300 on NEW2022 and OLD2017 for a CONNECT-SQL-only login): the tick
                    // batch's transaction times, memory signals and tempdb read, each in its own TRY/CATCH; the chip strip says
                    // "could not check ... (needs VIEW SERVER STATE)" (C3, C2-M1).
                    new PermissionCite("Data/Services/LiveSessionSampler.cs", "FROM sys.dm_tran_session_transactions AS st JOIN sys.dm_tran_active_transactions AS at"),
                    new PermissionCite("Data/Services/LiveSessionSampler.cs", "FROM sys.dm_os_sys_memory AS m CROSS JOIN sys.dm_os_process_memory AS p"),
                    new PermissionCite("Data/Services/LiveSessionSampler.cs", "FROM tempdb.sys.dm_db_file_space_usage;"),
                },
                [MonitoringLoginPermissions.ViewAnyDefinition] = new[]
                {
                    // sys.master_files returns rows only for a login that can see the files' definitions.
                    new PermissionCite("Config/alert-definitions.json", "FROM sys.master_files AS mf)"),
                    new PermissionCite("Data/Services/DiskIoService.cs", "INNER JOIN sys.master_files AS mf ON mf.database_id = d.database_id AND mf.file_id = d.file_id"),
                    // K9 (stage A2 wave 1): the disk readers compose the shared folder-representatives text, which reads sys.master_files.
                    new PermissionCite("Data/Services/VolumeStatsSql.cs", "END AS is_online FROM sys.master_files AS mf)"),
                    // drives from sys.master_files; without it the read returns vol_status 4 and the tiles show one interval
                    // for all database files.
                    new PermissionCite("Data/Services/LiveSessionSampler.cs", "FROM sys.master_files AS m JOIN sys.databases AS b ON b.database_id = m.database_id"),
                    new PermissionCite("Data/Services/Portal/CapacityCollector.cs", "WITH \" + VolumeStatsSql.FolderRepresentativesCte"),
                    // database_unavailable's union: a user database with files but no visible row.
                    new PermissionCite("Config/alert-definitions.json", "UNION SELECT mf.database_id FROM sys.master_files AS mf"),
                    // Measured 2026-09-26 (lane min-privilege-sheet-followup) on .\OLD2017 and .\NEW2022, one test login per
                    // permission: without VIEW ANY DEFINITION, sys.linked_logins returned no rows and no error.
                    new PermissionCite("Data/Services/AccessSurface/AccessSurfaceCollector.cs", "FROM sys.linked_logins ll"),
                    // Same measurement: audit checks such as SQLT-GAPFIL-00230 and SQLT-CUSTOM-ORPHANED-AUDIT-SPEC returned
                    // "Coverage unknown" without it, and sysadmin's result with it. Those checks ship in the check bundle,
                    // not in this repository, so the cite is the setup doc's measured note that says so.
                    new PermissionCite("docs/min-privilege-sql-login.md", "a test login without it got \"Coverage unknown\" instead of a result"),
                },
                [MonitoringLoginPermissions.AlterTrace] = new[]
                {
                    // Guard in the three autogrow alert bodies (data_file_autogrow, log_file_autogrow, tempdb_autogrow), which
                    // read the default trace with fn_trace_gettable; enforced by DefaultTraceUnreadableIsUnknownTests.
                    new PermissionCite("Config/alert-definitions.json", "IF HAS_PERMS_BY_NAME(NULL, NULL, N'ALTER TRACE') = 0 THROW 50006, N'SQLTriage cannot read file growth on this server: the monitoring login lacks ALTER TRACE, which reading the default trace needs.', 1;"),
                    new PermissionCite("Config/alert-definitions.json", "fn_trace_gettable("),
                },
                [MonitoringLoginPermissions.UserInEachDatabase] = new[]
                {
                    // Guard G2 and the HAS_DBACCESS filter in the six per-database alert bodies.
                    new PermissionCite("Config/alert-definitions.json", "AND HAS_DBACCESS(name) = 1) THROW 50003"),
                    new PermissionCite("Tests/SQLTriage.Tests/AlertDatabaseVisibilityGuardCensusTests.cs", "internal const string G2Text ="),
                },
            };
    }
}
