/* In the name of God, the Merciful, the Compassionate */
using System.Globalization;

namespace SQLTriage.Data.Services;

/// <summary>
/// THE ONE RULE that turns a database id and a possibly-NULL name into display text (lane
/// code-hotspots-unknown-database, 2026-10-12, invariant I1).
///
/// <para>INVARIANT: no reader shows a bare "(unknown)" for a database. A row without a name carries its id AND the
/// reason, decided here and only here: a name SQL Server returned wins; else a fixed system id is named
/// (1 master, 2 tempdb, 3 model, 4 msdb, 32767 the resource database), because without VIEW ANY DATABASE even
/// msdb reads NULL (measured on NEW2022 as sqlt_novad); else the login could not see the name (no VIEW ANY
/// DATABASE at read time); else no database with that id exists now (dropped or detached since capture). A row with
/// no id at all says "database not recorded". Guards: DatabaseLabelTests (the mapping), UnknownDatabaseLabelIlCensusTests
/// (no product method loads the bare literal outside a reviewed allow-list) and CodeHotspotsSharedRuleTests (both
/// Code Hotspots readers use this rule and the one SQL source in <see cref="CodeHotspotsSql"/>).</para>
/// </summary>
public static class DatabaseLabel
{
    /// <summary>Label for a row whose source recorded no database id at all.</summary>
    public const string NotRecorded = "database not recorded";

    /// <summary>The server-side test that decides the "cannot see" reason. Readers select it in the same query that
    /// read the names, so the reason describes the login at the moment the names were read.</summary>
    public const string ViewAnyDatabaseSql = "HAS_PERMS_BY_NAME(NULL, NULL, N'VIEW ANY DATABASE')";

    /// <summary>Fixed names of the system database ids, or null for any other id.</summary>
    public static string? SystemName(int databaseId) => databaseId switch
    {
        1 => "master",
        2 => "tempdb",
        3 => "model",
        4 => "msdb",
        32767 => "the resource database",
        _ => null,
    };

    /// <summary>Display text for a database row. <paramref name="databaseId"/> null or negative means the source did
    /// not record one. <paramref name="canViewAnyDatabase"/> is the login's VIEW ANY DATABASE at read time.</summary>
    public static string For(int? databaseId, string? name, bool canViewAnyDatabase)
    {
        if (!string.IsNullOrWhiteSpace(name)) return name;
        return Reason(databaseId, name, canViewAnyDatabase) ?? SystemName(databaseId!.Value)!;
    }

    /// <summary>The reason a row has no name, or null when it has one (a returned name or a fixed system name).</summary>
    public static string? Reason(int? databaseId, string? name, bool canViewAnyDatabase)
    {
        if (!string.IsNullOrWhiteSpace(name)) return null;
        if (databaseId is null || databaseId.Value < 0) return NotRecorded;
        if (SystemName(databaseId.Value) is not null) return null;
        var id = databaseId.Value.ToString(CultureInfo.InvariantCulture);
        return canViewAnyDatabase
            ? "database id " + id + ": no longer on the server (dropped or detached since capture)"
            : "database id " + id + ": this login cannot see its name (needs VIEW ANY DATABASE)";
    }
}
