/* In the name of God, the Merciful, the Compassionate */
namespace SQLTriage.Data.Services.QueryContext;

/// <summary>
/// The Query Store state of one database, as <see cref="QueryStoreRuntimeStatsReader"/> names it (lane
/// top-queries-s2-query-store-trend, I6: a named state, never an empty chart). Only <see cref="ReadWrite"/> and
/// <see cref="ReadOnly"/> are read; every other state reads nothing and the page says why in one sentence
/// (<see cref="QueryContextText"/>). Guard: QueryStoreTrendStateTests.
/// </summary>
public enum QueryStoreDbState
{
    /// <summary>actual_state READ_WRITE: read.</summary>
    ReadWrite,
    /// <summary>actual_state READ_ONLY, or any state other than OFF, READ_WRITE and ERROR (e.g. READ_CAPTURE_SECONDARY):
    /// read, and the state is named.</summary>
    ReadOnly,
    /// <summary>actual_state OFF: NOT read, even if the store still holds old history (ruling O1).</summary>
    Off,
    /// <summary>actual_state ERROR: not read.</summary>
    Error,
    /// <summary>The server is older than SQL Server 2016, the database is master or tempdb (by id), or the database
    /// returns no row from sys.database_query_store_options.</summary>
    Unsupported,
    /// <summary>The login has no access to the database (HAS_DBACCESS 0), or SQL error 229, 262, 297, 300 or 916.</summary>
    NoPermission,
    /// <summary>sys.databases.state_desc is not ONLINE, or SQL error 922, 942, 945 or 952.</summary>
    DatabaseOffline,
    /// <summary>Database id -1, 0 or 32767 (the resource database), or an id the server no longer knows.</summary>
    DatabaseUnknown,
    /// <summary>Any other SQL error or a timeout; the message is kept.</summary>
    ReadFailed,
}

/// <summary>The window a trend covers: the last <see cref="QueryContextService.HistoryDays"/> days, ending now, starting on
/// an hour boundary so the hourly glyph grid has exactly <see cref="HourCount"/> buckets.</summary>
public sealed record QueryStoreTrendWindow(DateTimeOffset FromUtc, DateTimeOffset ToUtc)
{
    public const int HourCount = QueryContextService.HistoryDays * 24;

    /// <summary>The window that ends at <paramref name="nowUtc"/>: from the start of the hour after
    /// (now - 7 days) to now, so the last bucket is the current, partial hour.</summary>
    public static QueryStoreTrendWindow EndingAt(DateTimeOffset nowUtc)
    {
        var now = nowUtc.ToUniversalTime();
        var hour = new DateTimeOffset(now.Year, now.Month, now.Day, now.Hour, 0, 0, TimeSpan.Zero);
        return new QueryStoreTrendWindow(hour.AddHours(1).AddDays(-QueryContextService.HistoryDays), now);
    }
}

/// <summary>One Query Store interval for one query_hash, summed across its plans, query ids and execution types
/// (in SQL, C4). Times are UTC; durations and CPU are milliseconds (Query Store stores microseconds).</summary>
public sealed record QueryStoreInterval(
    DateTimeOffset StartUtc, DateTimeOffset EndUtc, long Executions, double TotalDurationMs, double TotalCpuMs,
    double LogicalReads, IReadOnlyList<long> PlanIds, IReadOnlyList<long> NewPlanIds)
{
    /// <summary>Execution-weighted average duration (ms).</summary>
    public double AvgDurationMs => Executions > 0 ? TotalDurationMs / Executions : 0;
}

/// <summary>A plan Query Store holds for a query_hash in the window: the first and last interval it ran in.</summary>
public sealed record QueryStorePlanSpan(long PlanId, DateTimeOffset FirstStartUtc, DateTimeOffset LastStartUtc);

/// <summary>The trend of one query_hash in one database. No intervals = the per-query <c>NoHistory</c> state.</summary>
public sealed class QueryStoreQueryTrend
{
    public required string QueryHash { get; init; }
    /// <summary>The intervals Query Store returned, oldest first. None are invented.</summary>
    public IReadOnlyList<QueryStoreInterval> Intervals { get; init; } = Array.Empty<QueryStoreInterval>();
    public IReadOnlyList<QueryStorePlanSpan> Plans { get; init; } = Array.Empty<QueryStorePlanSpan>();
    public bool NoHistory => Intervals.Count == 0;
}

/// <summary>The Query Store outcome for one database: its named state and, when read, each requested hash's trend.</summary>
public sealed class QueryStoreDatabaseTrend
{
    public required int DbId { get; init; }
    public string? Database { get; init; }
    public required QueryStoreDbState State { get; init; }
    /// <summary>True when <see cref="QueryStoreDbState.Unsupported"/> comes from the server's version, not the database.</summary>
    public bool ServerTooOld { get; init; }
    /// <summary>actual_state_desc for ReadOnly; sys.databases.state_desc for DatabaseOffline.</summary>
    public string? StateDesc { get; init; }
    public long? ReadonlyReason { get; init; }
    /// <summary>query_capture_mode_desc (ALL, AUTO, CUSTOM, NONE), read with the state (C13).</summary>
    public string? CaptureMode { get; init; }
    public int? IntervalMinutes { get; init; }
    /// <summary>The SQL error message for ReadFailed (and the number for any SQL error).</summary>
    public string? Error { get; init; }
    public int? ErrorNumber { get; init; }
    /// <summary>A result set reached its TOP cap: the oldest intervals or plans are not in the result (I7).</summary>
    public bool Truncated { get; init; }
    public IReadOnlyDictionary<string, QueryStoreQueryTrend> Queries { get; init; } =
        new Dictionary<string, QueryStoreQueryTrend>(StringComparer.OrdinalIgnoreCase);

    public bool IsRead => State is QueryStoreDbState.ReadWrite or QueryStoreDbState.ReadOnly;
}

/// <summary>What one <see cref="QueryStoreRuntimeStatsReader.ReadAsync"/> returns.</summary>
public sealed class QueryStoreTrendResult
{
    public required QueryStoreTrendWindow Window { get; init; }
    public IReadOnlyList<QueryStoreDatabaseTrend> Databases { get; init; } = Array.Empty<QueryStoreDatabaseTrend>();

    /// <summary>The database outcome for <paramref name="dbId"/> and, when it was read, the trend for
    /// <paramref name="queryHash"/> (an empty trend = NoHistory). Null database = the pair was not asked for.</summary>
    public (QueryStoreDatabaseTrend? Database, QueryStoreQueryTrend? Query) For(int dbId, string queryHash)
    {
        var db = Databases.FirstOrDefault(d => d.DbId == dbId);
        if (db is null || !db.IsRead) return (db, null);
        return (db, db.Queries.TryGetValue(queryHash, out var q) ? q : new QueryStoreQueryTrend { QueryHash = queryHash });
    }
}
