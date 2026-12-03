/* In the name of God, the Merciful, the Compassionate */
using SQLTriage.Data.Models;

namespace SQLTriage.Data.Services.QueryContext;

/// <summary>
/// THE ONE QUERY STORE RUNTIME-STATS READER (lane top-queries-s2-query-store-trend, I5). Given a server, a window and a set
/// of (database id, query_hash) pairs, it returns per database a NAMED state (<see cref="QueryStoreDbState"/>, I6) and,
/// for a database it read, per query_hash the Query Store intervals summed across plans, query ids and execution types,
/// with the plans each interval saw. The Query drill-down page reads its trend here; <c>queue/qs-evidence-reader.md</c> is
/// meant to read here too. Every other Query Store reader in the app is a twin owned by
/// <c>queue/query-store-readers-converge.md</c>.
///
/// <para>INVARIANT (I7, bounded cost): ONE connection per read, ONE pre-check in master for every database, and ONE
/// command per database carrying ALL of that database's hashes (never one per row). Guard:
/// QueryStoreTrendBatchingTests (mutation m4). The SQL and its session-safety preamble live in
/// <see cref="QueryStoreRuntimeStatsExecutor"/> (SessionSafetyCensusTests and NoPantsGateIlCensusTests list its
/// ReadAsync). The pure part is <see cref="QueryStoreTrendMap"/>: it plans which databases to read and maps what came
/// back, so the states and the batching are tested without SQL.</para>
/// </summary>
public sealed class QueryStoreRuntimeStatsReader
{
    private readonly IQueryStoreRuntimeStatsExecutor _executor;

    public QueryStoreRuntimeStatsReader() : this(new QueryStoreRuntimeStatsExecutor()) { }

    internal QueryStoreRuntimeStatsReader(IQueryStoreRuntimeStatsExecutor executor) => _executor = executor;

    /// <summary>Reads the trend of every (database id, query_hash) pair in <paramref name="queries"/> over
    /// <paramref name="window"/>. Never throws for a SQL failure: a failed read is the <c>ReadFailed</c> state of every
    /// database it would have read. Cancellation propagates.</summary>
    public async Task<QueryStoreTrendResult> ReadAsync(ServerConnection conn, string server, QueryStoreTrendWindow window,
        IEnumerable<(int DbId, string QueryHash)> queries, CancellationToken ct = default)
    {
        var plan = QueryStoreTrendMap.Plan(window, queries);
        QsRawRead raw;
        try
        {
            raw = plan.Commands.Count == 0 ? QsRawRead.Empty : await _executor.ReadAsync(conn, server, plan, ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception cex) when (CancellationClassifier.IsCancelled(cex, ct)) { CancellationClassifier.LogCoincident(null, cex); throw; }
        catch (Exception ex)
        {
            return QueryStoreTrendMap.AllFailed(plan, ex);
        }
        return QueryStoreTrendMap.Map(plan, raw);
    }
}

/// <summary>The seam between the pure plan/map and the SQL (brief O6 and critic C3). The real implementation opens its
/// OWN connection from <see cref="ServerConnection.GetConnectionString(string, string)"/>, so no connection ever crosses
/// this interface (an argument crossing a dispatch edge is invisible to the session-safety census).</summary>
internal interface IQueryStoreRuntimeStatsExecutor
{
    Task<QsRawRead> ReadAsync(ServerConnection conn, string server, QsReadPlan plan, CancellationToken ct);
}

/// <summary>One requested pair, its hash parsed.</summary>
internal sealed record QsAsk(int DbId, string QueryHash, byte[]? Hash);

/// <summary>One per-database command: a database and at most <see cref="QueryContextSql.ListTop"/> distinct hashes.</summary>
internal sealed record QsDbCommand(int DbId, IReadOnlyList<byte[]> Hashes, IReadOnlyList<string> HashTexts);

/// <summary>What to read: the window, the databases that need no read (state decided from the id alone) and the
/// per-database commands.</summary>
internal sealed class QsReadPlan
{
    public required QueryStoreTrendWindow Window { get; init; }
    public required IReadOnlyList<QsAsk> Asked { get; init; }
    public required IReadOnlyDictionary<int, QueryStoreDbState> DecidedById { get; init; }
    public required IReadOnlyList<QsDbCommand> Commands { get; init; }
    public IReadOnlyList<int> PrecheckDbIds => Commands.Select(c => c.DbId).Distinct().ToList();
}

/// <summary>One sys.databases row from the pre-check in master.</summary>
internal sealed record QsPrecheckRow(int DbId, string Name, string StateDesc, int? HasAccess);

/// <summary>The sys.database_query_store_options row, read inside the database.</summary>
internal sealed record QsOptionsRow(bool HasRow, int? ActualState, string? ActualStateDesc, long? ReadonlyReason,
    string? CaptureMode, int? IntervalMinutes);

/// <summary>Result set 1: one row per (query_hash, interval), already summed in SQL; microseconds.</summary>
internal sealed record QsIntervalRow(string QueryHash, DateTimeOffset Start, DateTimeOffset End, long Executions,
    double DurationUs, double CpuUs, double LogicalReads);

/// <summary>Result set 2: one row per (query_hash, plan_id), with its first and last interval start.</summary>
internal sealed record QsPlanRow(string QueryHash, long PlanId, DateTimeOffset FirstStart, DateTimeOffset LastStart);

/// <summary>What one per-database command returned, or its SQL error.</summary>
internal sealed class QsRawDatabase
{
    public required int DbId { get; init; }
    public bool DbFound { get; set; } = true;
    public QsOptionsRow? Options { get; set; }
    public List<QsIntervalRow> Intervals { get; } = new();
    public List<QsPlanRow> Plans { get; } = new();
    public bool Truncated { get; set; }
    public int? ErrorNumber { get; set; }
    public string? ErrorMessage { get; set; }
}

/// <summary>What the executor returns: the server's major version, the pre-check rows and one entry per command it ran.</summary>
internal sealed class QsRawRead
{
    public static readonly QsRawRead Empty = new() { MajorVersion = QueryStoreTrendMap.MinMajorVersion };
    public int MajorVersion { get; init; }
    public IReadOnlyList<QsPrecheckRow> Precheck { get; init; } = Array.Empty<QsPrecheckRow>();
    public IReadOnlyList<QsRawDatabase> Databases { get; init; } = Array.Empty<QsRawDatabase>();
}

/// <summary>
/// The pure part of <see cref="QueryStoreRuntimeStatsReader"/>: the plan (which databases, which hashes, which states
/// need no read), the per-database state mapping (I6) and the series the page draws. No SQL here.
/// </summary>
internal static class QueryStoreTrendMap
{
    /// <summary>SQL Server 2016: the first version with Query Store.</summary>
    public const int MinMajorVersion = 13;

    /// <summary>Errors that mean the login cannot read the database or its Query Store (C1): 229 permission denied,
    /// 262 VIEW DATABASE (PERFORMANCE) STATE denied, 297 and 300 permission, 916 no user in the database.</summary>
    public static readonly IReadOnlySet<int> NoPermissionErrors = new HashSet<int> { 229, 262, 297, 300, 916 };

    /// <summary>Errors that mean the database cannot be opened right now: 922 being recovered, 942 offline,
    /// 945 files inaccessible, 952 in transition.</summary>
    public static readonly IReadOnlySet<int> OfflineErrors = new HashSet<int> { 922, 942, 945, 952 };

    /// <summary>The most points the chart is given (TimeSeriesChart decimates above its MaxDataPoints of 1000).</summary>
    public const int ChartMaxPoints = 1000;

    /// <summary>The state decided from the database id alone, or null when the database must be asked (C6: master and
    /// tempdb BY ID, because sys.databases.is_query_store_on reads 1 for tempdb on SQL Server 2022).</summary>
    public static QueryStoreDbState? StateById(int dbId) =>
        dbId <= 0 || dbId == 32767 ? QueryStoreDbState.DatabaseUnknown
        : dbId is 1 or 2 ? QueryStoreDbState.Unsupported
        : null;

    /// <summary>The state decided by the pre-check row in master, or null when the database is read.</summary>
    public static QueryStoreDbState? PrecheckState(QsPrecheckRow? row) =>
        row is null ? QueryStoreDbState.DatabaseUnknown
        : !string.Equals(row.StateDesc, "ONLINE", StringComparison.OrdinalIgnoreCase) ? QueryStoreDbState.DatabaseOffline
        : row.HasAccess != 1 ? QueryStoreDbState.NoPermission
        : null;

    /// <summary>sys.database_query_store_options.actual_state, read inside the database (C6).</summary>
    public static QueryStoreDbState StateFromActual(int? actualState) => actualState switch
    {
        0 => QueryStoreDbState.Off,
        2 => QueryStoreDbState.ReadWrite,
        3 => QueryStoreDbState.Error,
        4 => QueryStoreDbState.ReadWrite,  // READ_CAPTURE_SECONDARY (2022+) still captures: read, no read-only note (gate F3)
        _ => QueryStoreDbState.ReadOnly,   // 1 READ_ONLY, any later state: read and named
    };

    /// <summary>The state of a SQL error on a per-database command.</summary>
    public static QueryStoreDbState StateFromError(int number) =>
        NoPermissionErrors.Contains(number) ? QueryStoreDbState.NoPermission
        : OfflineErrors.Contains(number) ? QueryStoreDbState.DatabaseOffline
        : QueryStoreDbState.ReadFailed;

    /// <summary>The read plan: every pair whose state the id decides reads nothing; the rest are grouped into ONE command
    /// per database (chunked at <see cref="QueryContextSql.ListTop"/> hashes, the list's own size).</summary>
    public static QsReadPlan Plan(QueryStoreTrendWindow window, IEnumerable<(int DbId, string QueryHash)> queries)
    {
        var asked = queries
            .Select(q => QueryContextLinks.ParseHash(q.QueryHash) is { Length: 8 } b
                ? new QsAsk(q.DbId, QueryContextLinks.HashText(b), b)
                : new QsAsk(q.DbId, q.QueryHash ?? "", null))
            .ToList();
        var decided = new Dictionary<int, QueryStoreDbState>();
        foreach (var id in asked.Select(a => a.DbId).Distinct())
            if (StateById(id) is QueryStoreDbState s) decided[id] = s;

        var commands = asked
            .Where(r => r.Hash is not null && !decided.ContainsKey(r.DbId))
            .GroupBy(r => r.DbId)
            .SelectMany(g => g.DistinctBy(r => r.QueryHash, StringComparer.OrdinalIgnoreCase).Chunk(QueryContextSql.ListTop))
            .Select(c => new QsDbCommand(c[0].DbId, c.Select(r => r.Hash!).ToList(), c.Select(r => r.QueryHash).ToList()))
            .ToList();

        return new QsReadPlan { Window = window, Asked = asked, DecidedById = decided, Commands = commands };
    }

    /// <summary>Every database the plan would read, in the ReadFailed state with <paramref name="ex"/>'s message (a
    /// connection that could not open, or any failure outside one database's command).</summary>
    public static QueryStoreTrendResult AllFailed(QsReadPlan plan, Exception ex)
    {
        var dbs = Decided(plan).ToList();
        foreach (var id in plan.PrecheckDbIds)
            dbs.Add(new QueryStoreDatabaseTrend
            {
                DbId = id, State = QueryStoreDbState.ReadFailed, Error = SafeErrorText.ForSharedStore(ex, null),
                ErrorNumber = (ex as Microsoft.Data.SqlClient.SqlException)?.Number,
            });
        return new QueryStoreTrendResult { Window = plan.Window, Databases = dbs };
    }

    private static IEnumerable<QueryStoreDatabaseTrend> Decided(QsReadPlan plan) =>
        plan.DecidedById.Select(kv => new QueryStoreDatabaseTrend { DbId = kv.Key, State = kv.Value });

    /// <summary>Maps what the executor returned to one named state per database and, for a database read, one trend per
    /// asked hash (no intervals = NoHistory).</summary>
    public static QueryStoreTrendResult Map(QsReadPlan plan, QsRawRead raw)
    {
        var dbs = Decided(plan).ToList();
        foreach (var id in plan.PrecheckDbIds)
        {
            if (raw.MajorVersion < MinMajorVersion)
            {
                dbs.Add(new QueryStoreDatabaseTrend { DbId = id, State = QueryStoreDbState.Unsupported, ServerTooOld = true });
                continue;
            }
            var pre = raw.Precheck.FirstOrDefault(p => p.DbId == id);
            if (PrecheckState(pre) is QueryStoreDbState preState)
            {
                dbs.Add(new QueryStoreDatabaseTrend { DbId = id, Database = pre?.Name, State = preState, StateDesc = pre?.StateDesc });
                continue;
            }
            dbs.Add(MapDatabase(plan, id, pre!.Name, raw.Databases.Where(d => d.DbId == id).ToList()));
        }
        return new QueryStoreTrendResult { Window = plan.Window, Databases = dbs };
    }

    private static QueryStoreDatabaseTrend MapDatabase(QsReadPlan plan, int id, string name, IReadOnlyList<QsRawDatabase> parts)
    {
        var failed = parts.FirstOrDefault(p => p.ErrorNumber is not null || p.ErrorMessage is not null);
        if (failed is not null)
            return new QueryStoreDatabaseTrend
            {
                DbId = id, Database = name, State = failed.ErrorNumber is int n ? StateFromError(n) : QueryStoreDbState.ReadFailed,
                Error = failed.ErrorMessage, ErrorNumber = failed.ErrorNumber,
            };
        if (parts.Count == 0 || parts.Any(p => !p.DbFound))
            return new QueryStoreDatabaseTrend { DbId = id, Database = name, State = QueryStoreDbState.DatabaseUnknown };
        var options = parts[0].Options;
        if (options is null || !options.HasRow)
            return new QueryStoreDatabaseTrend { DbId = id, Database = name, State = QueryStoreDbState.Unsupported };

        var state = StateFromActual(options.ActualState);
        var trend = new QueryStoreDatabaseTrend
        {
            DbId = id, Database = name, State = state, StateDesc = options.ActualStateDesc, ReadonlyReason = options.ReadonlyReason,
            CaptureMode = options.CaptureMode, IntervalMinutes = options.IntervalMinutes,
            Truncated = parts.Any(p => p.Truncated),
            Queries = state is QueryStoreDbState.ReadWrite or QueryStoreDbState.ReadOnly
                ? BuildQueries(plan, id, parts)
                : new Dictionary<string, QueryStoreQueryTrend>(StringComparer.OrdinalIgnoreCase),
        };
        return trend;
    }

    private static Dictionary<string, QueryStoreQueryTrend> BuildQueries(QsReadPlan plan, int id, IReadOnlyList<QsRawDatabase> parts)
    {
        var result = new Dictionary<string, QueryStoreQueryTrend>(StringComparer.OrdinalIgnoreCase);
        var intervals = parts.SelectMany(p => p.Intervals).ToList();
        var planRows = parts.SelectMany(p => p.Plans).ToList();
        foreach (var hash in plan.Commands.Where(c => c.DbId == id).SelectMany(c => c.HashTexts))
        {
            var spans = planRows.Where(p => string.Equals(p.QueryHash, hash, StringComparison.OrdinalIgnoreCase))
                .Select(p => new QueryStorePlanSpan(p.PlanId, p.FirstStart, p.LastStart))
                .OrderBy(p => p.FirstStartUtc).ThenBy(p => p.PlanId).ToList();
            var rows = intervals.Where(r => string.Equals(r.QueryHash, hash, StringComparison.OrdinalIgnoreCase))
                .OrderBy(r => r.Start)
                .Select(r => new QueryStoreInterval(
                    r.Start.ToUniversalTime(), r.End.ToUniversalTime(), r.Executions, r.DurationUs / 1000.0, r.CpuUs / 1000.0, r.LogicalReads,
                    spans.Where(p => p.FirstStartUtc <= r.Start && r.Start <= p.LastStartUtc).Select(p => p.PlanId).ToList(),
                    spans.Where(p => p.FirstStartUtc == r.Start).Select(p => p.PlanId).ToList()))
                .ToList();
            result[hash] = new QueryStoreQueryTrend { QueryHash = hash, Intervals = rows, Plans = spans };
        }
        return result;
    }

    /// <summary>The glyph (C4): a FIXED grid of <see cref="QueryStoreTrendWindow.HourCount"/> hourly buckets across the
    /// window. Each bucket is the total CPU (ms) of the intervals that START in it; NULL when Query Store has no interval
    /// with executions there (a gap, never an invented zero).</summary>
    public static List<double?> HourlyCpuMs(QueryStoreTrendWindow window, QueryStoreQueryTrend trend)
    {
        var buckets = new double?[QueryStoreTrendWindow.HourCount];
        foreach (var i in trend.Intervals)
        {
            if (i.Executions <= 0) continue;
            var idx = (int)Math.Floor((i.StartUtc - window.FromUtc).TotalHours);
            if (idx < 0 || idx >= buckets.Length) continue;
            buckets[idx] = (buckets[idx] ?? 0) + i.TotalCpuMs;
        }
        return buckets.ToList();
    }

    /// <summary>Lane live-sessions-timeline-bubbles (step 3, 4.5): <see cref="HourlyCpuMs"/>'s sibling for the card's runs
    /// strip: per hourly bucket the executions of the intervals that START in it; NULL where none ran (a gap, never 0).
    /// Test: QueryStoreTrendSeriesTests.</summary>
    public static List<long?> HourlyExecutions(QueryStoreTrendWindow window, QueryStoreQueryTrend trend)
    {
        var buckets = new long?[QueryStoreTrendWindow.HourCount];
        foreach (var i in trend.Intervals)
        {
            if (i.Executions <= 0) continue;
            var idx = (int)Math.Floor((i.StartUtc - window.FromUtc).TotalHours);
            if (idx < 0 || idx >= buckets.Length) continue;
            buckets[idx] = (buckets[idx] ?? 0) + i.Executions;
        }
        return buckets.ToList();
    }

    /// <summary>Step 3, 4.5: <see cref="HourlyCpuMs"/>'s sibling for the card's duration strip: per hourly bucket the
    /// execution-weighted mean duration (ms) of the intervals that START in it; NULL where none ran. Test:
    /// QueryStoreTrendSeriesTests.</summary>
    public static List<double?> HourlyMeanDurationMs(QueryStoreTrendWindow window, QueryStoreQueryTrend trend)
    {
        var total = new double[QueryStoreTrendWindow.HourCount];
        var runs = new long[QueryStoreTrendWindow.HourCount];
        foreach (var i in trend.Intervals)
        {
            if (i.Executions <= 0) continue;
            var idx = (int)Math.Floor((i.StartUtc - window.FromUtc).TotalHours);
            if (idx < 0 || idx >= total.Length) continue;
            total[idx] += i.TotalDurationMs;
            runs[idx] += i.Executions;
        }
        return Enumerable.Range(0, total.Length).Select(h => runs[h] > 0 ? total[h] / runs[h] : (double?)null).ToList();
    }

    /// <summary>
    /// NewPlanIds, EXCEPT the first interval that has executions (a plan already in use when the window opens is not a
    /// change). Distinct bucket indexes, oldest first. Test: QueryStoreTrendSeriesTests.
    /// </summary>
    public static List<int> PlanChangeHours(QueryStoreTrendWindow window, QueryStoreQueryTrend trend)
    {
        var hours = new SortedSet<int>();
        bool first = true;
        foreach (var i in trend.Intervals.OrderBy(x => x.StartUtc))
        {
            if (i.Executions <= 0) continue;
            if (first) { first = false; continue; }
            if (i.NewPlanIds.Count == 0) continue;
            var idx = (int)Math.Floor((i.StartUtc - window.FromUtc).TotalHours);
            if (idx >= 0 && idx < QueryStoreTrendWindow.HourCount) hours.Add(idx);
        }
        return hours.ToList();
    }

    /// <summary>True when the chart shows hourly buckets: the store's interval is shorter than an hour (or unknown), or
    /// the intervals as returned would exceed what the chart draws without decimating.</summary>
    public static bool ChartIsHourly(QueryStoreDatabaseTrend db, QueryStoreQueryTrend trend) =>
        db.IntervalMinutes is not int m || m < 60 || trend.Intervals.Count > ChartMaxPoints;

    /// <summary>The chart's points (C4): the hourly buckets that hold executions, or the intervals as returned.</summary>
    public static List<TimeSeriesPoint> ChartPoints(QueryStoreTrendWindow window, QueryStoreDatabaseTrend db,
        QueryStoreQueryTrend trend, string series)
    {
        if (!ChartIsHourly(db, trend))
            return trend.Intervals.Where(i => i.Executions > 0)
                .Select(i => new TimeSeriesPoint { Time = i.StartUtc.UtcDateTime, Series = series, Value = i.TotalCpuMs })
                .ToList();
        var hourly = HourlyCpuMs(window, trend);
        var points = new List<TimeSeriesPoint>();
        for (int h = 0; h < hourly.Count; h++)
            if (hourly[h] is double v)
                points.Add(new TimeSeriesPoint { Time = window.FromUtc.AddHours(h).UtcDateTime, Series = series, Value = v });
        return points;
    }
}
