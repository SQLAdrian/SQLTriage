/* In the name of God, the Merciful, the Compassionate */

using System.Collections.Generic;

namespace SQLTriage.Data;

/// <summary>
/// INV-3: a check name links to <see cref="RouteConstants.CheckTrend"/> if and only if this
/// install has history for that check ID in the window the trend page shows (90 days), decided
/// by this one shared function that all three pages call; guarded by <c>CheckTrendLinksTests</c>.
/// </summary>
public static class CheckTrendLinks
{
    public static string? For(string? checkId, IReadOnlySet<string> idsWithHistory)
    {
        if (string.IsNullOrWhiteSpace(checkId) || idsWithHistory is null)
            return null;

        return idsWithHistory.Contains(checkId) ? RouteConstants.CheckTrend(checkId) : null;
    }
}
