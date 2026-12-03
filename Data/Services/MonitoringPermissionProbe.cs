/* In the name of God, the Merciful, the Compassionate */
/*
 * The Test Connection permission probe (lane sweep2-class1-1, 2026-09-24, invariant I-4). ONE batch on the
 * connection the test ALREADY opened: never a second connection, so the Entra MFA path never raises a
 * second browser popup. The command text starts with SqlSessionSafety.DefaultPrefix, like every other read
 * this app issues (SessionSafetyCensusTests).
 *
 * It is NON-BLOCKING by construction: TryProbeAsync never throws (except for cancellation), so a probe
 * that fails can never turn a successful connection test into a failed one. The caller shows
 * PermissionReportText's lines beside the unchanged success or failure text.
 */
using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Data.SqlClient;

namespace SQLTriage.Data.Services;

/// <summary>What the probe read. A <c>null</c> permission means HAS_PERMS_BY_NAME returned NULL: the
/// permission does not exist on that SQL Server version, and it is never reported missing.</summary>
/// <param name="OptionalObjectBits">The optional grants' object bits, keyed by <see cref="OptionalGrantObject.Column"/>
/// (lane min-priv-optional-grants). ⚠ THE OPPOSITE RULE to the required permissions above: an optional object bit
/// is held ONLY when it reads exactly 1. NULL, 0, or a missing key is NOT held (critic C4), because a NULL here
/// means the object or the read could not be confirmed, and "held" must mean the read works (S2-INV-3).
/// Pinned by OptionalMonitoringGrantsTests.A_null_or_missing_optional_bit_is_not_held. Defaults to null (nothing read)
/// so positional constructions written before this member still compile (critic C5b).</param>
/// <param name="AlterTrace">HAS_PERMS_BY_NAME for ALTER TRACE (lane min-priv-login-adds-alter-trace, 2026-10-15). The
/// REQUIRED rule, like the bits above: NULL is never reported missing. Last and defaulted to null for the same reason as
/// OptionalObjectBits; read by column NAME (alter_trace), never by ordinal.</param>
public sealed record MonitoringPermissionProbeResult(
    bool IsSysadmin,
    int EngineEdition,
    int ProductMajorVersion,
    int? ViewServerState,
    int? ViewServerPerformanceState,
    int? ViewServerSecurityState,
    int? ViewAnyDatabase,
    int? ViewAnyDefinition,
    int OnlineUserDatabasesVisible,
    int OnlineUserDatabasesNotEnterable,
    IReadOnlyDictionary<string, int?>? OptionalObjectBits = null,
    int? AlterTrace = null,
    int? ViewAnyErrorLog = null);

public static class MonitoringPermissionProbe
{
    /// <summary>The probe's SQL, without the session-safety prefix. One row.</summary>
    public const string Sql =
        "SELECT ISNULL(IS_SRVROLEMEMBER('sysadmin'), 0) AS is_sysadmin, "
        + "CONVERT(int, SERVERPROPERTY('EngineEdition')) AS engine_edition, "
        + "CONVERT(int, SERVERPROPERTY('ProductMajorVersion')) AS product_major_version, "
        + "HAS_PERMS_BY_NAME(NULL, NULL, N'VIEW SERVER STATE') AS view_server_state, "
        + "HAS_PERMS_BY_NAME(NULL, NULL, N'VIEW SERVER PERFORMANCE STATE') AS view_server_performance_state, "
        + "HAS_PERMS_BY_NAME(NULL, NULL, N'VIEW SERVER SECURITY STATE') AS view_server_security_state, "
        + "HAS_PERMS_BY_NAME(NULL, NULL, N'VIEW ANY DATABASE') AS view_any_database, "
        + "HAS_PERMS_BY_NAME(NULL, NULL, N'VIEW ANY DEFINITION') AS view_any_definition, "
        + "(SELECT COUNT(*) FROM sys.databases WHERE database_id > 4 AND state = 0) AS online_user_databases, "
        + "(SELECT COUNT(*) FROM sys.databases WHERE database_id > 4 AND state = 0 AND HAS_DBACCESS(name) = 0) AS online_user_databases_not_enterable, "
        // ALTER TRACE (lane min-priv-login-adds-alter-trace): AFTER the ordinal-read columns 0-9, so their ordinals do not move;
        // ProbeAsync reads it by name.
        + "HAS_PERMS_BY_NAME(NULL, NULL, N'ALTER TRACE') AS alter_trace, "
        // VIEW ANY ERROR LOG (lane bundle-alerts-small M5): read by name, like alter_trace. It exists on SQL Server 2022 and
        // later only; on 2017 HAS_PERMS_BY_NAME gives NULL or 0, and PermissionReportText treats both as not held.
        + "HAS_PERMS_BY_NAME(NULL, NULL, N'VIEW ANY ERROR LOG') AS view_any_error_log, "
        // The optional grants (lane min-priv-optional-grants, critic C1 and C8): ONE HAS_PERMS_BY_NAME per object on
        // MonitoringLoginPermissions.Optional, aliased OptionalGrantObject.Column, each guarded so it is never
        // evaluated on Azure SQL Database (engine edition 5; behaviour there is UNTESTED). The set is held to the list
        // by OptionalMonitoringGrantsTests.The_probe_reads_every_optional_object_and_nothing_else (a parse-tree census).
        + "CASE WHEN CONVERT(int, SERVERPROPERTY('EngineEdition')) = 5 THEN NULL ELSE HAS_PERMS_BY_NAME(N'msdb.dbo.sysalerts', N'OBJECT', N'SELECT') END AS opt_sysalerts_select, "
        + "CASE WHEN CONVERT(int, SERVERPROPERTY('EngineEdition')) = 5 THEN NULL ELSE HAS_PERMS_BY_NAME(N'msdb.dbo.sysjobactivity', N'OBJECT', N'SELECT') END AS opt_sysjobactivity_select, "
        + "CASE WHEN CONVERT(int, SERVERPROPERTY('EngineEdition')) = 5 THEN NULL ELSE HAS_PERMS_BY_NAME(N'msdb.dbo.sysjobhistory', N'OBJECT', N'SELECT') END AS opt_sysjobhistory_select, "
        + "CASE WHEN CONVERT(int, SERVERPROPERTY('EngineEdition')) = 5 THEN NULL ELSE HAS_PERMS_BY_NAME(N'msdb.dbo.sysjobs', N'OBJECT', N'SELECT') END AS opt_sysjobs_select, "
        + "CASE WHEN CONVERT(int, SERVERPROPERTY('EngineEdition')) = 5 THEN NULL ELSE HAS_PERMS_BY_NAME(N'msdb.dbo.sysjobschedules', N'OBJECT', N'SELECT') END AS opt_sysjobschedules_select, "
        + "CASE WHEN CONVERT(int, SERVERPROPERTY('EngineEdition')) = 5 THEN NULL ELSE HAS_PERMS_BY_NAME(N'msdb.dbo.sysjobsteps', N'OBJECT', N'SELECT') END AS opt_sysjobsteps_select, "
        + "CASE WHEN CONVERT(int, SERVERPROPERTY('EngineEdition')) = 5 THEN NULL ELSE HAS_PERMS_BY_NAME(N'msdb.dbo.sysmaintplan_plans', N'OBJECT', N'SELECT') END AS opt_sysmaintplan_plans_select, "
        + "CASE WHEN CONVERT(int, SERVERPROPERTY('EngineEdition')) = 5 THEN NULL ELSE HAS_PERMS_BY_NAME(N'msdb.dbo.sysnotifications', N'OBJECT', N'SELECT') END AS opt_sysnotifications_select, "
        + "CASE WHEN CONVERT(int, SERVERPROPERTY('EngineEdition')) = 5 THEN NULL ELSE HAS_PERMS_BY_NAME(N'msdb.dbo.sysoperators', N'OBJECT', N'SELECT') END AS opt_sysoperators_select, "
        + "CASE WHEN CONVERT(int, SERVERPROPERTY('EngineEdition')) = 5 THEN NULL ELSE HAS_PERMS_BY_NAME(N'msdb.dbo.sysproxylogin', N'OBJECT', N'SELECT') END AS opt_sysproxylogin_select, "
        + "CASE WHEN CONVERT(int, SERVERPROPERTY('EngineEdition')) = 5 THEN NULL ELSE HAS_PERMS_BY_NAME(N'msdb.dbo.sysschedules', N'OBJECT', N'SELECT') END AS opt_sysschedules_select, "
        + "CASE WHEN CONVERT(int, SERVERPROPERTY('EngineEdition')) = 5 THEN NULL ELSE HAS_PERMS_BY_NAME(N'msdb.dbo.sysssispackages', N'OBJECT', N'SELECT') END AS opt_sysssispackages_select, "
        + "CASE WHEN CONVERT(int, SERVERPROPERTY('EngineEdition')) = 5 THEN NULL ELSE HAS_PERMS_BY_NAME(N'msdb.dbo.agent_datetime', N'OBJECT', N'EXECUTE') END AS opt_agent_datetime_execute, "
        + "CASE WHEN CONVERT(int, SERVERPROPERTY('EngineEdition')) = 5 THEN NULL ELSE HAS_PERMS_BY_NAME(N'msdb.dbo.sysmail_account', N'OBJECT', N'SELECT') END AS opt_sysmail_account_select, "
        + "CASE WHEN CONVERT(int, SERVERPROPERTY('EngineEdition')) = 5 THEN NULL ELSE HAS_PERMS_BY_NAME(N'msdb.dbo.sysmail_profile', N'OBJECT', N'SELECT') END AS opt_sysmail_profile_select, "
        + "CASE WHEN CONVERT(int, SERVERPROPERTY('EngineEdition')) = 5 THEN NULL ELSE HAS_PERMS_BY_NAME(N'msdb.dbo.sysmail_profileaccount', N'OBJECT', N'SELECT') END AS opt_sysmail_profileaccount_select;";

    /// <summary>Reads the permissions on an OPEN connection. Throws what SqlClient throws.</summary>
    public static async Task<MonitoringPermissionProbeResult> ProbeAsync(SqlConnection openConnection, CancellationToken cancellationToken = default)
    {
        using var cmd = new SqlCommand(SqlSessionSafety.DefaultPrefix + Sql, openConnection) { CommandTimeout = 15 };
        using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken))
            throw new InvalidOperationException("The permission probe returned no row.");

        static int? Nullable(SqlDataReader r, int i) => r.IsDBNull(i) ? null : Convert.ToInt32(r.GetValue(i));

        // Read by column NAME from the optional list itself, never by a hand-written ordinal per bit (critic C1).
        var optionalBits = new Dictionary<string, int?>(StringComparer.Ordinal);
        foreach (var grant in MonitoringLoginPermissions.Optional)
            foreach (var o in grant.Objects)
                optionalBits[o.Column] = Nullable(reader, reader.GetOrdinal(o.Column));

        return new MonitoringPermissionProbeResult(
            IsSysadmin: Convert.ToInt32(reader.GetValue(0)) == 1,
            EngineEdition: Nullable(reader, 1) ?? 0,
            ProductMajorVersion: Nullable(reader, 2) ?? 0,
            ViewServerState: Nullable(reader, 3),
            ViewServerPerformanceState: Nullable(reader, 4),
            ViewServerSecurityState: Nullable(reader, 5),
            ViewAnyDatabase: Nullable(reader, 6),
            ViewAnyDefinition: Nullable(reader, 7),
            OnlineUserDatabasesVisible: Nullable(reader, 8) ?? 0,
            OnlineUserDatabasesNotEnterable: Nullable(reader, 9) ?? 0,
            OptionalObjectBits: optionalBits,
            AlterTrace: Nullable(reader, reader.GetOrdinal("alter_trace")),
            ViewAnyErrorLog: Nullable(reader, reader.GetOrdinal("view_any_error_log")));
    }

    /// <summary>
    /// The non-blocking form the Test Connection button uses: the result, or the exception that stopped
    /// it. Never throws, except <see cref="OperationCanceledException"/> for a cancelled token.
    /// </summary>
    public static async Task<(MonitoringPermissionProbeResult? Result, Exception? Error)> TryProbeAsync(
        SqlConnection openConnection, CancellationToken cancellationToken = default)
    {
        try
        {
            return (await ProbeAsync(openConnection, cancellationToken), null);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception cex) when (CancellationClassifier.IsCancelled(cex, cancellationToken)) { CancellationClassifier.LogCoincident(null, cex); throw; }
        catch (Exception ex)
        {
            return (null, ex);
        }
    }
}
