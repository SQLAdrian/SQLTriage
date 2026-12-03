/* In the name of God, the Merciful, the Compassionate */
/*
 * THE ONE LIST of the permissions SQLTriage's monitoring login needs (lane sweep2-class1-1, 2026-09-24,
 * invariant I-3). The Test Connection permission report (PermissionReportText, fed by
 * MonitoringPermissionProbe) and the About page FAQ are both driven from it; the Markdown setup doc
 * docs/min-privilege-sql-login.md is checked against it by MinPrivilegeDocCensusTests, which is a text
 * check of Markdown and says so in its own comment (a TRIPWIRE, not the guarantee).
 *
 * Each entry's WithoutIt sentence says what fails without that permission. The CITES of the code each sentence
 * describes (a file and a string that must occur in it) live in the TEST project, keyed by permission name:
 * Tests/SQLTriage.Tests/MonitoringLoginPermissionCites.cs. MonitoringLoginPermissionsTests fails when a cited
 * file or string is gone (Every_cite_names_a_file_and_a_string_that_exist), and when a permission here has no
 * cite or a cite names a permission that is not here (The_cite_table_covers_exactly_the_list), so a sentence
 * cannot outlive the code it describes unnoticed. They moved out of this file on 2026-09-29 (lane
 * community-leak-accesssurface-cite): every string literal here compiles into the COMMUNITY assembly, and one
 * cite named a gated file, which the community publish verifier refused. Keep file paths out of this file;
 * CommunityAssemblyGatedNeedleCensusTests fails a community test run on the next such string.
 *
 * DELIBERATELY NOT ON THE LIST:
 *   - CONNECT SQL: a login that has an open connection holds it by definition (critic L3), so a check of
 *     it can never fail and a line about it would be noise.
 *   - db_backupoperator: it can TAKE backups and does not give the read of msdb.dbo.backupset that backup
 *     history uses; public's SELECT there does (critic H7, PROVED on .\OLD2017).
 *   - VIEW DATABASE STATE: the setup doc granted it "for DBCC CHECKDB recency", and no code in this product
 *     could be cited as needing it for that. VIEW SERVER STATE covers it in every database:
 *     sys.fn_builtin_permissions gives VIEW SERVER STATE as its server-level covering permission (read
 *     2026-09-24 on .\OLD2017 and .\NEW2022). Reported by lane sweep2-class1-1, not given invented prose;
 *     the setup doc now says it is not needed.
 *   - VIEW SERVER PERFORMANCE STATE and VIEW SERVER SECURITY STATE (SQL Server 2022 and later) are PROBED
 *     but are not entries: they are the finer halves of VIEW SERVER STATE. PermissionReportText does not
 *     report VIEW SERVER STATE missing when VIEW SERVER PERFORMANCE STATE is held (critic M5). It does say
 *     what that finer permission does not cover (lane gemini-tables-build batch 3, critic B3-D9): guard G4
 *     (THROW 50005, AlertServerStateGuardCensusTests) tests VIEW SERVER STATE itself, so the three alerts that
 *     watch other sessions read Unknown, and PermissionReportText.PerformanceStateWithoutServerState says so.
 *
 * THE OPTIONAL LIST (lane min-priv-optional-grants, stage 2, 2026-09-28, invariants S2-INV-1 and S2-INV-4):
 * Optional holds the grants SQLTriage CAN use and does not need, as ruled by Adrian on 2026-09-28 from the
 * stage 1 measurement on SQL Server 2025 (meta evidence/min-priv-optional-grants-2026-09-27/stage1/
 * STAGE1-TABLE-2026-09-28.md). They are NEVER added to All: a missing optional grant is information, never a
 * failure, and PermissionReportText.Missing() stays exhaustive over All alone. Every row's objects are read
 * by MonitoringPermissionProbe.Sql, one HAS_PERMS_BY_NAME per object; OptionalMonitoringGrantsTests parses
 * that SQL and fails when a row's object has no call or a call has no row (the structural census), and
 * MinPrivilegeDocCensusTests checks the setup doc's optional T-SQL fence against this list (a TRIPWIRE).
 */
using System;
using System.Collections.Generic;

namespace SQLTriage.Data.Services;

/// <summary>Where a monitoring permission is granted.</summary>
public enum MonitoringPermissionScope
{
    /// <summary>Granted once on the server. The Test Connection probe checks it.</summary>
    Server,
    /// <summary>Granted in each database. The probe counts the databases the login cannot enter.</summary>
    PerDatabase,
}

/// <summary>One permission the monitoring login needs. The code its sentence describes is cited in the test
/// project (MonitoringLoginPermissionCites), not here; see the header.</summary>
/// <param name="Name">The permission as it is granted, e.g. <c>VIEW SERVER STATE</c>.</param>
/// <param name="Scope">Server-level (probed with HAS_PERMS_BY_NAME) or per-database.</param>
/// <param name="WithoutIt">One plain sentence: what SQLTriage cannot do without it.</param>
/// <param name="AlsoAllows">What else the grant lets the login do, or null when it lets the login do nothing more than
/// SQLTriage needs. Test Connection (PermissionReportText) and the About FAQ render it after WithoutIt (lane
/// min-priv-login-adds-alter-trace, 2026-10-15: set only for ALTER TRACE). Last and defaulted, so positional
/// constructions written before it still compile.</param>
public sealed record MonitoringLoginPermission(
    string Name,
    MonitoringPermissionScope Scope,
    string WithoutIt,
    string? AlsoAllows = null);

/// <summary>One object an optional grant covers, and the permission granted on it.</summary>
/// <param name="Object">The three-part name, e.g. <c>msdb.dbo.sysjobs</c>.</param>
/// <param name="Permission"><c>SELECT</c> or <c>EXECUTE</c>.</param>
/// <param name="BitMeasuredAgainstRead">True when the stage 1 harness probed this object with the same
/// HAS_PERMS_BY_NAME form and the bit agreed with the actual read on all 18 runs. False: same form, not
/// measured against a read (critic C1: sysjobschedules, sysnotifications, sysproxylogin,
/// sysmail_profileaccount).</param>
public sealed record OptionalGrantObject(string Object, string Permission, bool BitMeasuredAgainstRead)
{
    /// <summary>The probe column that reads this object's bit, e.g. <c>opt_sysjobs_select</c>.</summary>
    public string Column => "opt_" + Object.Substring(Object.LastIndexOf('.') + 1) + "_" + Permission.ToLowerInvariant();
}

/// <summary>One grant SQLTriage can use and does not need (lane min-priv-optional-grants).</summary>
/// <param name="Name">What the grant gives, e.g. read access to SQL Agent settings in msdb.</param>
/// <param name="NotAssessed">A noun phrase: "Without it, SQLTriage cannot fully assess {NotAssessed}." (FULLY: a login
/// can hold part of a row, and the row still reads not held.)</param>
/// <param name="Objects">Every object the grant covers. The row is held only when EVERY object's bit is 1.</param>
/// <param name="AlsoAllows">One plain sentence or two: what else the grant lets the login do.</param>
/// <param name="Measured">Where and when the grant's effect was measured.</param>
public sealed record OptionalMonitoringGrant(
    string Name,
    string NotAssessed,
    IReadOnlyList<OptionalGrantObject> Objects,
    string AlsoAllows,
    string Measured);

public static class MonitoringLoginPermissions
{
    public const string ViewServerState = "VIEW SERVER STATE";
    public const string ViewAnyDatabase = "VIEW ANY DATABASE";
    public const string ViewAnyDefinition = "VIEW ANY DEFINITION";
    /// <summary>Read by the three autogrow alerts' default-trace read (THROW 50006 without it). Added to the recommended
    /// column (MonitoringLoginPermissionsTests.The_probe_reads_every_server_level_permission_on_the_list, a T-SQL parse-tree
    /// census) and an arm in PermissionReportText.Missing() (MonitoringLoginPermissionsTests.The_report_handles_every_server_level_entry).</summary>
    public const string AlterTrace = "ALTER TRACE";
    public const string UserInEachDatabase = "A user in each database SQLTriage should read";

    public static IReadOnlyList<MonitoringLoginPermission> All { get; } = new[]
    {
        new MonitoringLoginPermission(
            ViewServerState, MonitoringPermissionScope.Server,
            "Checks and alerts that read the server's state views cannot run. SQL Server refuses most of them, and the audit marks each such check as skipped. The alerts that watch other sessions read Unknown, because SQL Server would show the login only its own session. SQLTriage also cannot measure its own share of the server's CPU, and says so for that server. The three error-log alerts (Error Log Entry (Sev >= 17), Error Log Fatal Entry and Login Failure Detected) also read Unknown, because SQL Server will not let the login read the error log. On SQL Server 2022 and later, VIEW ANY ERROR LOG is enough for those three."),
        new MonitoringLoginPermission(
            ViewAnyDatabase, MonitoringPermissionScope.Server,
            "Thirteen alerts that read the list of databases read Unknown, because the login cannot see every database. Code Hotspots shows each database the login cannot see, and its objects, by number instead of by name."),
        new MonitoringLoginPermission(
            ViewAnyDefinition, MonitoringPermissionScope.Server,
            "Disk space readings see fewer database files, or none, so a full volume can be missed. On a SQL Server version that hides an offline database from the login, the offline-database alert cannot see it. Linked server logins come back as none, with no error. Some audit checks show \"Coverage unknown\" instead of a result. The Live Timeline shows all database files as one drive tile, with no free space, instead of one tile per drive."),
        new MonitoringLoginPermission(
            AlterTrace, MonitoringPermissionScope.Server,
            "The three file-growth alerts (Data File Auto-Growth, Log File Auto-Growth and TempDB Auto-Growth) read Unknown, because reading the default trace needs ALTER TRACE.",
            "It also lets the login create, start and stop its own traces, which can record query text. SQLTriage's checks and alerts never start or stop a trace: they read the default trace SQL Server keeps and the list of traces already running."),
        new MonitoringLoginPermission(
            UserInEachDatabase, MonitoringPermissionScope.PerDatabase,
            "Six per-database alerts read only the databases the login can enter. If it can enter none, they read Unknown."),
    };

    public const string OptionalSqlAgentRead = "Read access to SQL Agent settings in msdb";
    public const string OptionalDatabaseMailRead = "Read access to Database Mail settings in msdb";

    /// <summary>The optional grants' version sentence (About renders it). Pinned by
    /// OptionalMonitoringGrantsTests.The_optional_list_is_the_ruled_list_and_well_formed; the page's optional-grants intro
    /// must state it verbatim, checked by the tripwire
    /// MinPrivilegeDocCensusTests.The_optional_grants_intro_states_each_optional_grants_measured_sentence. Change both together.</summary>
    private const string MeasuredOn2017And2022And2025 =
        "Measured on SQL Server 2025 (17.0.1135.8) on 2026-09-28, and on SQL Server 2017 (14.0.2130.4) and SQL Server 2022 (16.0.4275.2) on 2026-09-29.";

    /// <summary>
    /// The optional grants, as ruled 2026-09-28 (see the header). NOT part of <see cref="All"/>, by design:
    /// OptionalMonitoringGrantsTests.No_optional_row_is_on_the_required_list fails if one is added there.
    /// </summary>
    public static IReadOnlyList<OptionalMonitoringGrant> Optional { get; } = new[]
    {
        new OptionalMonitoringGrant(
            OptionalSqlAgentRead,
            "the SQL Agent configuration (jobs, job history, job steps, schedules, Agent alerts, operators and maintenance plans)",
            new[]
            {
                new OptionalGrantObject("msdb.dbo.sysalerts", "SELECT", true),
                new OptionalGrantObject("msdb.dbo.sysjobactivity", "SELECT", true),
                new OptionalGrantObject("msdb.dbo.sysjobhistory", "SELECT", true),
                new OptionalGrantObject("msdb.dbo.sysjobs", "SELECT", true),
                new OptionalGrantObject("msdb.dbo.sysjobschedules", "SELECT", false),
                new OptionalGrantObject("msdb.dbo.sysjobsteps", "SELECT", true),
                new OptionalGrantObject("msdb.dbo.sysmaintplan_plans", "SELECT", true),
                new OptionalGrantObject("msdb.dbo.sysnotifications", "SELECT", false),
                new OptionalGrantObject("msdb.dbo.sysoperators", "SELECT", true),
                new OptionalGrantObject("msdb.dbo.sysproxylogin", "SELECT", false),
                new OptionalGrantObject("msdb.dbo.sysschedules", "SELECT", true),
                new OptionalGrantObject("msdb.dbo.sysssispackages", "SELECT", true),
                new OptionalGrantObject("msdb.dbo.agent_datetime", "EXECUTE", true),
            },
            "It reads job-step command text (msdb.dbo.sysjobsteps), which can contain whatever an administrator typed into a job step, including passwords. It adds no write permission: it added none of the 11 write permissions checked, including msdb's sp_start_job.",
            MeasuredOn2017And2022And2025),
        new OptionalMonitoringGrant(
            OptionalDatabaseMailRead,
            "the Database Mail configuration (mail profiles and accounts)",
            new[]
            {
                new OptionalGrantObject("msdb.dbo.sysmail_account", "SELECT", true),
                new OptionalGrantObject("msdb.dbo.sysmail_profile", "SELECT", true),
                new OptionalGrantObject("msdb.dbo.sysmail_profileaccount", "SELECT", false),
            },
            "It reads mail profile and account settings. It adds no write permission: it added none of the 11 write permissions checked, including msdb's sp_send_dbmail, so it cannot send mail.",
            MeasuredOn2017And2022And2025),
    };
}
