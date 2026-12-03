/* In the name of God, the Merciful, the Compassionate */
using System.Globalization;

namespace SQLTriage.Data.Services.QueryContext;

/// <summary>
/// Pure display helpers for the Query drill-down page (lane drilldown-text-defects, INV-2..INV-4).
/// Every returned prose string comes from <see cref="QueryContextText"/>; no new wording is created here.
/// </summary>
public static class QueryContextRender
{
    public static string? MatchNote(MatchedBy m) => m switch
    {
        MatchedBy.Handle => QueryContextText.MatchedByHandle,
        MatchedBy.Text => QueryContextText.MatchedByText,
        MatchedBy.QueryHash => QueryContextText.MatchedByHash,
        MatchedBy.Table => null,
        _ => null,
    };

    public static string LocalTime(string stored) =>
        DateTime.TryParse(stored, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var t)
            ? LocalTime(t)
            : stored;

    public static string LocalTime(DateTime t)
    {
        // The stored blocking rows are UTC; treat DateTimeKind.Unspecified as UTC so both paths format the same local instant.
        var normalized = t.Kind == DateTimeKind.Unspecified ? DateTime.SpecifyKind(t, DateTimeKind.Utc) : t;
        return normalized.ToLocalTime().ToString("g", CultureInfo.CurrentCulture);
    }

    /// <summary><paramref name="historyCut"/> (K14, ruling T3-R11): a stored-history read reached its cap, so "none
    /// involved this query" is said of the rows read only.</summary>
    public static string? LockingEmptyNote(HistoryState h, int deadlocks, int blocking, int blockingNow, bool historyCut = false)
    {
        _ = blockingNow;
        return h switch
        {
            HistoryState.CouldNotRead => QueryContextText.HistoryCouldNotRead,   // W7-07: a failed read is never "not captured"
            HistoryState.NothingStored => QueryContextText.HistoryNotCaptured,
            HistoryState.Stored when deadlocks == 0 && blocking == 0 =>
                historyCut ? QueryContextText.HistoryNoneForQueryInRowsRead : QueryContextText.HistoryNoneForQuery,
            _ => null,
        };
    }

    /// <summary>
    /// K14 (ruling T3-R11, lane antigravity-waves-1-7-land; census CappedHistoryReadCensusTests): the one line that
    /// names each stored-history read that reached its cap, in the shared words (<c>CappedRows.NoteOf</c>), or null
    /// when neither did. Guard: A2Tail3SiteTests.
    /// </summary>
    public static string? HistoryCapNote(TopQueriesResult result) =>
        !result.HistoryCut ? null
        : string.Join(" ", new[]
          {
              result.BlockingCapNote is null ? null : QueryContextText.HistoryCapBlockingPrefix + result.BlockingCapNote,
              result.DeadlockCapNote is null ? null : QueryContextText.HistoryCapDeadlockPrefix + result.DeadlockCapNote,
          }.Where(n => n is not null));

    /// <summary>
    /// The list's "N participant, M same table" cell. K14 (ruling T3-R11): a count a cut read feeds is a floor, so it
    /// reads "at least N". Participants count stored blocking and deadlocks, so either cut read makes them a floor;
    /// same-table matches come from deadlocks only. With neither read cut the cell reads exactly as it always did.
    /// </summary>
    public static string Counts(QueryJoin q, TopQueriesResult result)
    {
        object participants = result.HistoryCut ? AtLeast(q.ParticipantCount) : q.ParticipantCount;
        object sameTable = result.DeadlockCapNote is not null ? AtLeast(q.SameTableCount) : q.SameTableCount;
        return string.Format(CultureInfo.CurrentCulture, QueryContextText.CountsFormat, participants, sameTable);
    }

    private static string AtLeast(int n) => string.Format(CultureInfo.CurrentCulture, QueryContextText.AtLeastFormat, n);
}
