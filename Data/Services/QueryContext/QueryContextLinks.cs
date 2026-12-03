/* In the name of God, the Merciful, the Compassionate */
using System.Globalization;

namespace SQLTriage.Data.Services.QueryContext;

/// <summary>
/// THE ONE BUILDER of links into the Top queries page (lane query-centric-drilldown, I4 and R7).
///
/// <para>INVARIANT (I4): every component method that renders a deadlock resource's object name
/// (<see cref="DeadlockReportResource.ObjectName"/> or <see cref="DeadlockReportResource.QualifiedObjectName"/>) also
/// calls <see cref="ForTable"/>, so each surface that names a deadlocked table offers one link to the queries that touch
/// it. Guard: QueryContextReverseLinkCensusTests (an IL census over the product's component types, enumerated from
/// structure). Stored blocking rows name no table, so they carry no link (the "table not resolved" state).</para>
/// </summary>
public static class QueryContextLinks
{
    /// <summary>The one-table view: the queries that touch <paramref name="qualifiedTable"/> on <paramref name="server"/>.
    /// Null (no link) when the server is unknown or "ALL", or the table is not named (a resource with no
    /// <c>objectname</c>).</summary>
    public static string? ForTable(string? server, string? qualifiedTable)
    {
        if (!KnownServer(server) || string.IsNullOrWhiteSpace(qualifiedTable)) return null;
        return RouteConstants.TopQueries + "?server=" + Uri.EscapeDataString(server!) + "&table=" + Uri.EscapeDataString(qualifiedTable);
    }

    /// <summary>The one-query view for a query_hash ("0x...") in database id <paramref name="dbId"/>; null when any
    /// key is missing (the delta view and mock data carry no hash).</summary>
    public static string? ForQuery(string? server, string? queryHash, int? dbId)
    {
        if (!KnownServer(server) || ParseHash(queryHash) is null || dbId is null) return null;
        return RouteConstants.TopQueries + "?server=" + Uri.EscapeDataString(server!) + "&hash=" + queryHash
               + "&db=" + dbId.Value.ToString(CultureInfo.InvariantCulture);
    }

    /// <summary>The list view for <paramref name="server"/>, or the bare route when no server is known.</summary>
    public static string ForServer(string? server) =>
        KnownServer(server) ? RouteConstants.TopQueries + "?server=" + Uri.EscapeDataString(server!) : RouteConstants.TopQueries;

    private static bool KnownServer(string? server) =>
        !string.IsNullOrWhiteSpace(server) && !string.Equals(server, "ALL", StringComparison.OrdinalIgnoreCase);

    /// <summary>"0x" + upper-case hex, the spelling CONVERT(varchar, x, 1) and a deadlock frame's sqlhandle use.</summary>
    public static string HashText(byte[] bytes) => "0x" + Convert.ToHexString(bytes);

    /// <summary>The bytes of a "0x..." hash, or null when it is not one (never throws on user input from a URL).</summary>
    public static byte[]? ParseHash(string? text)
    {
        if (string.IsNullOrWhiteSpace(text) || !text.StartsWith("0x", StringComparison.OrdinalIgnoreCase)) return null;
        var hex = text[2..];
        if (hex.Length == 0 || hex.Length % 2 != 0 || hex.Length > 128) return null;
        try { return Convert.FromHexString(hex); }
        catch (FormatException) { return null; }
    }
}
