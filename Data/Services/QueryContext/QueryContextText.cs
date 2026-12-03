/* In the name of God, the Merciful, the Compassionate */
namespace SQLTriage.Data.Services.QueryContext;

/// <summary>
/// EVERY client-visible string of the Top queries page and its query-context join, in one place (lane
/// query-centric-drilldown, brief R1). The page renders these constants and formats; it writes no prose of its own.
/// The list goes to the product owner before the lane lands, so a new sentence is added HERE or nowhere.
/// </summary>
public static class QueryContextText
{
    // ── Page ────────────────────────────────────────────────────────────────────────────────────────────────
    public const string PageTitle = "Query drill-down";
    public const string BrowserTitle = "SQLTriage - Query drill-down";
    public const string PageDescription =
        "The 25 statements that cost this server the most since their plans were cached, grouped by query hash. "
        + "Each one is joined to the missing indexes its own plan asked for, its plan warnings, the tables it touches, "
        + "and the blocking and deadlocks it took part in.";
    public const string ServerLabel = "Server";
    public const string SortLabel = "Rank by";
    public const string SortCpu = "Total CPU";
    public const string SortDuration = "Total duration";
    public const string SortReads = "Logical reads";
    public const string SortExecutions = "Executions";
    public const string Refresh = "Read again";
    public const string Loading = "Reading the plan cache...";
    public const string PickServer = "Pick a server to read its plan cache.";
    public const string ServerPlaceholder = "Pick a server";
    public const string CountsFormat = "{0} participant, {1} same table";
    public const string MissingCountFormat = "{0}, top {1:N0}%";
    public const string ExecutionsFormat = "{0:N0} executions";
    public const string ServerNotFound = "That server is not in the enabled connections.";
    public const string ReadFailedPrefix = "The read failed: ";
    public const string NoRows = "The plan cache holds no statements outside the left-out set on this server.";
    public const string BackToList = "All top queries";
    public const string TableFilterPrefix = "Queries that touch ";
    public const string TableFilterNone =
        "None of the top 25 queries touches this table in its cached plan. A query outside the top 25 can still touch it.";
    public const string ClearFilter = "Show all";
    public const string QueryNotFound =
        "This query is no longer in the plan cache, or it is SQLTriage's own monitoring query, which this page leaves out.";

    // ── List columns ────────────────────────────────────────────────────────────────────────────────────────
    public const string ColQuery = "Query";
    public const string ColDatabase = "Database";
    public const string ColExecutions = "Executions";
    public const string ColCpu = "Total CPU";
    public const string ColDuration = "Total duration";
    public const string ColReads = "Logical reads";
    public const string ColBlocking = "Blocking and deadlocks";
    public const string ColMissing = "Missing indexes";
    public const string ColWarnings = "Plan warnings";
    public const string Open = "Open";

    // ── One-query view ──────────────────────────────────────────────────────────────────────────────────────
    public const string SectionCost = "Cost since the plan was cached";
    public const string SectionText = "Statement";
    public const string SectionMissing = "Missing indexes this query asked for";
    public const string SectionWarnings = "Plan warnings";
    public const string SectionTables = "Tables this query touches";
    public const string SectionLocking = "Blocking and deadlocks";
    public const string StatementsInGroup = "Statements with this query hash";
    public const string AvgCpu = "Average CPU per execution";
    public const string QueryHashLabel = "Query hash";
    public const string Impact = "Estimated improvement";
    public const string SourceLabel = "Source";
    public const string SourcePlan = "from this query's plan";
    public const string SourceQueryHash = "from the missing-index statistics for this query hash (SQL Server 2019 and later)";
    public const string ByHashNotSupported =
        "This server is older than SQL Server 2019, so the per-query missing-index statistics do not exist; the list above comes from the plan only.";
    public const string NoScriptPrefix = "No index script is offered for this suggestion. ";
    public const string NoMissingIndexes = "This query's plan asked for no index.";
    public const string NoWarnings = "This query's plan carries no warning.";
    public const string NoTables = "The plan names no table.";
    public const string TablesLinkHint = "Each table opens the queries that touch it.";
    public const string WarningStatement = "Statement";
    public const string WarningConversion = "Implicit conversion";
    public const string WarningNonSargable = "Function over a column";
    public const string ConversionFormat = "Column {0} is converted to {1}, which can stop an index seek.";
    public const string NonSargableFormat = "Column {0} is wrapped in {1} inside a scan's predicate.";

    // ── Plan states (I6) ────────────────────────────────────────────────────────────────────────────────────
    public const string PlanNotInCache =
        "No plan is in cache for this statement any more, so its missing indexes, warnings and tables cannot be read.";
    public const string PlanTooLarge =
        "This statement's plan is larger than the 2 MB SQLTriage reads, so its missing indexes, warnings and tables are not shown.";
    public const string PlanUnreadable = "This statement's plan could not be read as a showplan document.";

    // ── Blocking and deadlocks ──────────────────────────────────────────────────────────────────────────────
    public const string WindowLabel = "Stored history, last 7 days, plus blocking now.";
    public const string Participant = "participant";
    public const string SameTable = "same table";
    public const string BlockingNow = "blocking now";
    public const string MatchedByHandle = "matched by statement handle";
    public const string MatchedByText = "text match";
    public const string MatchedByHash = "matched by query hash";
    public const string DeadlockLabel = "Deadlock";
    public const string BlockingLabel = "Blocking";
    public const string RoleBlocker = "blocker";
    public const string RoleBlocked = "blocked";
    public const string RoleVictim = "victim";
    public const string OnObjectPrefix = "on ";
    public const string WaitingOnSessionFormat = "Waiting on session {0} ({1}, {2:N0} ms).";
    public const string BlockingSessionFormat = "Blocking session {0}.";
    public const string HistoryNotCaptured =
        "No blocking or deadlock is stored for this server in the last 7 days. SQLTriage stores them only while it watches the server "
        + "(in the free edition, turn on Watch my servers and pop up alerts in Settings), so this can also mean nothing was captured.";
    /// <summary>K7b, W7-07: the stored blocking and deadlock history could not be read (not "nothing stored").</summary>
    public const string HistoryCouldNotRead =
        "Blocking history could not be read just now, so stored blocking and deadlocks are not shown for this server. "
        + "The application log has the reason.";
    public const string HistoryNoneForQuery =
        "Blocking or deadlocks were stored for this server in the last 7 days; none involved this query or the tables it touches.";
    /// <summary>K14 (ruling T3-R11): the same sentence when a stored-history read reached its cap, so older rows were
    /// not read and "none" is true of the rows read only.</summary>
    public const string HistoryNoneForQueryInRowsRead =
        "Blocking or deadlocks were stored for this server in the last 7 days; none of the rows read involved this query or the tables it touches.";
    /// <summary>K14 (ruling T3-R11): the names put before the shared cap sentence (CappedRows.NoteOf) of each
    /// stored-history read that was cut, and the form of a count that is then a floor.</summary>
    public const string HistoryCapBlockingPrefix = "Blocking events: ";
    public const string HistoryCapDeadlockPrefix = "Deadlocks: ";
    public const string AtLeastFormat = "at least {0}";
    public const string TableNotResolved =
        "Stored blocking rows name no table, so blocking is matched by statement text only (table not resolved).";
    public const string CurrentBlockingUnread = "Blocking now could not be read: ";

    // ── Left out (shared monitoring rule) ───────────────────────────────────────────────────────────────────
    public const string LeftOutFormat = "{0} statements, {1} of CPU.";

    // ── Reverse links ───────────────────────────────────────────────────────────────────────────────────────
    public const string TableLinkTitle = "Top queries that touch this table";
    public const string HotspotLinkText = "Open in Query drill-down";
    public const string HotspotLinkTitle = "Missing indexes, plan warnings, tables, blocking and deadlocks for this statement";

    // ── Query Store trend (lane top-queries-s2-query-store-trend, I6 and O7) ─────────────────────────────────────
    public const string ColTrend = "CPU trend, 7 days";
    public const string TrendLoading = "Reading Query Store...";
    public const string SectionTrend = "Query Store trend";
    public const string TrendWindowLabel = "Query Store history, last 7 days, in local time.";
    public const string TrendChartHourly = "Total CPU per hour";
    public const string TrendChartInterval = "Total CPU per Query Store interval";
    public const string TrendSparkAria = "Total CPU per hour over the last 7 days, from Query Store";
    public const string TrendColStart = "Interval start";
    public const string TrendColAvgDuration = "Average duration";
    public const string TrendColPlans = "Plan ids";
    public const string NewPlanMark = "*";
    public const string TrendPlanNote =
        "A plan id is listed for every interval from the first to the last one in which Query Store recorded it. "
        + "A plan id marked * first appears in that interval.";
    public const string TrendTruncated =
        "Query Store holds more intervals for these queries than SQLTriage reads at once, so the oldest are not shown.";
    public const string TrendTableCapFormat = "The table shows the {0:N0} most recent of {1:N0} intervals.";
    public const string QsUnsupportedServer = "This server is older than SQL Server 2016, so it has no Query Store.";
    public const string QsUnsupportedDatabase = "Query Store does not run in this database.";
    public const string QsOff = "Query Store is off in this database, so there is no trend. SQLTriage does not read any history it may still hold.";
    public const string QsReadOnlyFormat = "Query Store is read-only in this database ({0}), so it records nothing new. The trend shows what it holds.";
    public const string QsReadOnlyReasonFormat = "{0}, reason code {1}";
    public const string QsError = "Query Store is in the ERROR state in this database, so SQLTriage does not read it.";
    public const string QsNoPermission =
        "SQLTriage's login cannot read Query Store in this database. It needs access to the database and VIEW DATABASE STATE "
        + "(VIEW DATABASE PERFORMANCE STATE on SQL Server 2022).";
    public const string QsDatabaseOfflineFormat = "The database is not online ({0}), so its Query Store cannot be read.";
    public const string QsDatabaseUnknown =
        "The database this query ran in is not known (it may have been dropped, or the plan cache does not name it), so there is no Query Store to read.";
    public const string QsReadFailedPrefix = "The Query Store read failed: ";
    public const string QsNoHistory = "Query Store holds no history for this query in the last 7 days.";
    public const string QsCaptureAuto = " Its capture mode is AUTO, which keeps only the queries it judges significant.";
    public const string QsCaptureCustom = " Its capture mode is CUSTOM, which keeps only the queries over its thresholds.";
    public const string QsCaptureNone = " Its capture mode is NONE, so it records no new queries.";
    public const string QsShortUnsupported = "No Query Store";
    public const string QsShortOff = "Query Store off";
    public const string QsShortReadOnly = "read-only";
    public const string QsShortError = "Query Store error";
    public const string QsShortNoPermission = "No permission";
    public const string QsShortOffline = "Database not online";
    public const string QsShortUnknown = "Database unknown";
    public const string QsShortReadFailed = "Read failed";
    public const string QsShortNoHistory = "No history";

    /// <summary>The one sentence that says why a database shows no trend, or why the trend is read-only (I6).</summary>
    public static string QsStateSentence(QueryStoreDatabaseTrend db) => db.State switch
    {
        QueryStoreDbState.Unsupported => db.ServerTooOld ? QsUnsupportedServer : QsUnsupportedDatabase,
        QueryStoreDbState.Off => QsOff,
        QueryStoreDbState.ReadOnly => string.Format(System.Globalization.CultureInfo.CurrentCulture, QsReadOnlyFormat,
            db.ReadonlyReason is long r && r != 0
                ? string.Format(System.Globalization.CultureInfo.InvariantCulture, QsReadOnlyReasonFormat, db.StateDesc, r)
                : db.StateDesc),
        QueryStoreDbState.Error => QsError,
        QueryStoreDbState.NoPermission => QsNoPermission,
        QueryStoreDbState.DatabaseOffline => string.Format(System.Globalization.CultureInfo.CurrentCulture, QsDatabaseOfflineFormat, db.StateDesc),
        QueryStoreDbState.DatabaseUnknown => QsDatabaseUnknown,
        QueryStoreDbState.ReadFailed => QsReadFailedPrefix + db.Error,
        _ => "",
    };

    /// <summary>The short label the list's trend cell shows for a database state (the sentence is its tooltip).</summary>
    public static string QsStateShort(QueryStoreDbState state) => state switch
    {
        QueryStoreDbState.Unsupported => QsShortUnsupported,
        QueryStoreDbState.Off => QsShortOff,
        QueryStoreDbState.ReadOnly => QsShortReadOnly,
        QueryStoreDbState.Error => QsShortError,
        QueryStoreDbState.NoPermission => QsShortNoPermission,
        QueryStoreDbState.DatabaseOffline => QsShortOffline,
        QueryStoreDbState.DatabaseUnknown => QsShortUnknown,
        QueryStoreDbState.ReadFailed => QsShortReadFailed,
        _ => "",
    };

    /// <summary>The NoHistory sentence (C13): it never claims the query did not run, and names a capture mode that keeps
    /// only some queries.</summary>
    public static string QsNoHistorySentence(string? captureMode) => QsNoHistory + (captureMode?.ToUpperInvariant() switch
    {
        "AUTO" => QsCaptureAuto,
        "CUSTOM" => QsCaptureCustom,
        "NONE" => QsCaptureNone,
        _ => "",
    });

    // ── Units ──────────────────────────────────────────────────────────────────────────────────────────────
    public const string NotRead = "-";
    public const string SecondsSuffix = " s";

    /// <summary>A duration in milliseconds as the page shows it: ms, s or min.</summary>
    public static string FormatMs(double ms) =>
        ms >= 60_000 ? (ms / 60_000).ToString("N1") + " min"
        : ms >= 1_000 ? (ms / 1_000).ToString("N1") + SecondsSuffix
        : ms.ToString("N0") + " ms";

    // ── Navigation ──────────────────────────────────────────────────────────────────────────────────────────
    public const string NavLabel = "Query drill-down";
    public const string PaletteHint = "Costly queries joined to indexes and locks";
}
