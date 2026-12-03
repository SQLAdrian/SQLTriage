/* In the name of God, the Merciful, the Compassionate */
/*
 * The Test Connection permission report's text (lane sweep2-class1-1, 2026-09-24). PURE: a probe result
 * in, lines out. It never changes the connection test's own success or failure text; the caller shows
 * these lines beside it. Every permission it names comes from MonitoringLoginPermissions, and the sentence
 * after each name is that entry's WithoutIt sentence, so the report and the About page FAQ cannot drift.
 */
using System;
using System.Collections.Generic;
using System.Linq;

namespace SQLTriage.Data.Services;

public static class PermissionReportText
{
    /// <summary>SERVERPROPERTY('EngineEdition') for Azure SQL Database, where this report checks nothing.</summary>
    public const int AzureSqlDatabaseEngineEdition = 5;

    /// <summary>The line for a login that holds VIEW SERVER PERFORMANCE STATE but neither VIEW SERVER STATE nor VIEW ANY
    /// ERROR LOG (lane bundle-alerts-small M5, text approved by Adrian 2026-10-19). Measured 2026-10-16 (D-12, SQL Server 2022
    /// and 2025): such a login is refused sys.sp_readerrorlog with 27219, and a VIEW ANY ERROR LOG-only login is admitted.
    /// Shown by <see cref="Lines"/> when <see cref="ErrorLogUnreadable"/> is true; PermissionReportTextTests pins both.</summary>
    public const string PerformanceStateWithoutErrorLog =
        "This login can read performance state but not the error log. The three error-log alerts (Error Log Entry (Sev >= 17), Error Log Fatal Entry and Login Failure Detected) will read Unknown. Grant VIEW SERVER STATE, or on SQL Server 2022 and later VIEW ANY ERROR LOG.";

    /// <summary>True when the login reads performance state but not the error log: VIEW SERVER STATE is 0, VIEW SERVER
    /// PERFORMANCE STATE is 1 and VIEW ANY ERROR LOG is not 1 (NULL, on SQL Server 2017 where it does not exist, is not
    /// held). <see cref="Missing"/> is unchanged: VIEW SERVER PERFORMANCE STATE still satisfies VIEW SERVER STATE for the
    /// state-view checks.</summary>
    public static bool ErrorLogUnreadable(MonitoringPermissionProbeResult r) =>
        r.ViewServerState == 0 && r.ViewServerPerformanceState == 1 && r.ViewAnyErrorLog != 1;

    /// <summary>The line for a login that holds VIEW SERVER PERFORMANCE STATE but not VIEW SERVER STATE, whatever VIEW ANY
    /// ERROR LOG reads (lane gemini-tables-build batch 3, critic B3-D3 Q1, ruled 2026-11-05 under Adrian's 2026-11-04 22:46
    /// answers). Guard G4 tests VIEW SERVER STATE itself, so such a login reads Unknown on the three alerts that watch other
    /// sessions. Shown by <see cref="Lines"/> when <see cref="SessionsUnseen"/> is true, after the error-log line when both
    /// apply; PermissionReportTextTests pins both.</summary>
    public const string PerformanceStateWithoutServerState =
        "This login can read performance state but not other sessions. The three alerts that watch other sessions (Long-Running Query, Blocking Process and Blocked Session Count) will read Unknown. Grant VIEW SERVER STATE.";

    /// <summary>True when VIEW SERVER STATE is 0 and VIEW SERVER PERFORMANCE STATE is 1 (SQL Server 2022 and later).
    /// <see cref="Missing"/> is unchanged.</summary>
    public static bool SessionsUnseen(MonitoringPermissionProbeResult r) =>
        r.ViewServerState == 0 && r.ViewServerPerformanceState == 1;

    /// <summary>
    /// The report lines for one server. <paramref name="error"/> set: the probe failed, and one line
    /// says the permissions could not be checked. Otherwise one line per missing permission, or one line
    /// saying nothing SQLTriage checks is missing, then one informational line per optional grant
    /// (<see cref="MonitoringLoginPermissions.Optional"/>) that is not held. The sysadmin and Azure SQL
    /// Database answers stay single lines.
    /// </summary>
    public static IReadOnlyList<string> Lines(string serverName, MonitoringPermissionProbeResult? result, Exception? error = null)
    {
        var who = string.IsNullOrWhiteSpace(serverName) ? "This server" : serverName;
        if (result == null)
            return new[] { $"{who}: SQLTriage could not check the monitoring login's permissions{(error == null ? "" : $" ({SafeErrorText.ForSharedStore(error, null).Trim()})")}. The connection test result above is unchanged." };

        if (result.EngineEdition == AzureSqlDatabaseEngineEdition)
            return new[] { $"{who}: permissions are not checked on Azure SQL Database." };

        if (result.IsSysadmin)
            return new[] { $"{who}: the login is sysadmin, so no monitoring permission is missing." };

        var lines = new List<string>();
        foreach (var name in Missing(result))
            lines.Add($"{who}: the login lacks {name}. {WithoutIt(name)}{AlsoAllows(name)}");

        if (result.OnlineUserDatabasesVisible > 0 && result.OnlineUserDatabasesNotEnterable > 0)
        {
            var n = result.OnlineUserDatabasesNotEnterable;
            var m = result.OnlineUserDatabasesVisible;
            var what = n >= m
                ? $"cannot enter any of the {m} online user database{(m == 1 ? "" : "s")}"
                : $"cannot enter {n} of the {m} online user databases";
            lines.Add($"{who}: the login {what}. {WithoutIt(MonitoringLoginPermissions.UserInEachDatabase)}");
        }

        if (ErrorLogUnreadable(result))
            lines.Add($"{who}: {PerformanceStateWithoutErrorLog}");

        if (SessionsUnseen(result))
            lines.Add($"{who}: {PerformanceStateWithoutServerState}");

        if (lines.Count == 0)
            lines.Add($"{who}: no monitoring permission SQLTriage checks is missing.");

        // The optional grants (lane min-priv-optional-grants, S2-INV-4, critic C6): APPENDED after the required verdict
        // above, which they never change. One informational line per optional row NOT held; a held row adds nothing.
        // Pinned by OptionalMonitoringGrantsTests.Every_required_held_and_no_optional_held_is_still_a_pass. "cannot FULLY assess"
        // (fix round 1, verifier V-F3): a row is all-or-nothing, and a login can hold part of it (SQLAgentOperatorRole, or
        // db_datareader without the EXECUTE), so the line never says the whole configuration goes unread.
        foreach (var grant in MonitoringLoginPermissions.Optional)
            if (!IsHeld(grant, result))
                lines.Add($"{who}: optional, not held: {grant.Name}. Without it, SQLTriage cannot fully assess {grant.NotAssessed}.");
        return lines;
    }

    /// <summary>
    /// An optional row is held only when EVERY object on its own list reads exactly 1 (S2-INV-3). NULL, 0 or an
    /// absent bit is NOT held: the opposite of <see cref="Missing"/>'s rule for the required list (critic C4).
    /// </summary>
    public static bool IsHeld(OptionalMonitoringGrant grant, MonitoringPermissionProbeResult r)
    {
        foreach (var o in grant.Objects)
        {
            int? bit = null;
            if (r.OptionalObjectBits != null && r.OptionalObjectBits.TryGetValue(o.Column, out var read))
                bit = read;
            if (bit != 1) return false;
        }
        return true;
    }

    /// <summary>The server-level permissions the probe found missing, in list order. A NULL reading (the
    /// permission does not exist on this version) is never missing. VIEW SERVER STATE is not missing when
    /// VIEW SERVER PERFORMANCE STATE (SQL Server 2022 and later) is held.</summary>
    public static IReadOnlyList<string> Missing(MonitoringPermissionProbeResult r)
    {
        var missing = new List<string>();
        foreach (var p in MonitoringLoginPermissions.All.Where(p => p.Scope == MonitoringPermissionScope.Server))
        {
            var held = p.Name switch
            {
                MonitoringLoginPermissions.ViewServerState => r.ViewServerState != 0 || r.ViewServerPerformanceState == 1,
                MonitoringLoginPermissions.ViewAnyDatabase => r.ViewAnyDatabase != 0,
                MonitoringLoginPermissions.ViewAnyDefinition => r.ViewAnyDefinition != 0,
                MonitoringLoginPermissions.AlterTrace => r.AlterTrace != 0,
                _ => throw new InvalidOperationException(
                    $"MonitoringLoginPermissions lists the server-level permission '{p.Name}', which the probe does not read. Add it to MonitoringPermissionProbe.Sql and here."),
            };
            if (!held) missing.Add(p.Name);
        }
        return missing;
    }

    private static string WithoutIt(string name) =>
        MonitoringLoginPermissions.All.Single(p => p.Name == name).WithoutIt;

    /// <summary>" " + the entry's AlsoAllows, or empty when it has none (only ALTER TRACE has one).</summary>
    private static string AlsoAllows(string name) =>
        MonitoringLoginPermissions.All.Single(p => p.Name == name).AlsoAllows is { Length: > 0 } also ? " " + also : "";
}
