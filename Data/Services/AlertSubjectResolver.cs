/* In the name of God, the Merciful, the Compassionate */
#nullable enable
using System;
using System.Collections.Generic;
using System.Data;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Logging;
using SQLTriage.Data.Findings;
using SQLTriage.Data.Models;
using SQLTriage.Data.Services.FixText;
using SQLTriage.Data.Services.PlanProbe;

namespace SQLTriage.Data.Services
{
    /// <summary>How a subject's rows become the items of its sentence: the row's label alone, or the label and its
    /// measure (<see cref="AlertSubject.ItemText"/>).</summary>
    internal enum AlertSubjectListing { Label, LabelAndMeasure }

    /// <summary>
    /// The objects a fired alert is about, as ROWS, and what to do about them (one clause).
    ///
    /// <para><b>INVARIANT (lane framework-m1-stage-a1-alert-rows, 2026-10-16): a subject is built from rows, never from a
    /// sentence.</b> Each row is a <see cref="FindingObject"/> (identity, kind, measure, reason: the corpus contract's
    /// <c>offenders</c> row). This class has ONE constructor, and it refuses no rows, more rows than
    /// <see cref="OffenderContract.MaxOffenders"/>, a <see cref="Total"/> below the row count and a null head.
    /// <see cref="Sentence"/> is COMPUTED from the rows by the one composer, <see cref="AlertSubjectResolver.WorstList(string, IReadOnlyList{string}, string?, int)"/>;
    /// no resolver hands over a pre-composed string. Guards: AlertSubjectRowsTests (the constructor, the item text, and
    /// byte identity with every sentence the resolvers printed before rows), AlertSubjectKindContractCensusTests (every
    /// row kind is a contract kind).</para>
    /// </summary>
    internal sealed class AlertSubject
    {
        /// <summary>The contract word for a percentage; the sentence prints it as "%" with no space.</summary>
        internal const string PercentUnit = "percent";

        internal AlertSubject(IReadOnlyList<FindingObject> objects, int total, string head, string? tail, string? advice,
            AlertSubjectListing listing = AlertSubjectListing.Label)
        {
            if (objects is null || objects.Count == 0) throw new ArgumentException("an alert subject needs at least one object row", nameof(objects));
            if (objects.Count > OffenderContract.MaxOffenders)
                throw new ArgumentException($"an alert subject carries at most {OffenderContract.MaxOffenders} rows; Total counts the rest", nameof(objects));
            if (objects.Any(o => o is null)) throw new ArgumentException("an alert subject row is null", nameof(objects));
            if (total < objects.Count) throw new ArgumentException("Total is below the number of rows", nameof(total));
            Head = head ?? throw new ArgumentNullException(nameof(head));
            Objects = Array.AsReadOnly(objects.ToArray());
            Total = total;
            Tail = tail;
            Advice = advice;
            Listing = listing;
            Sentence = AlertSubjectResolver.WorstList(Head, Objects.Select(o => ItemText(o, listing)).ToList(), Tail, Total);
        }

        /// <summary>The rows, worst first, at most <see cref="OffenderContract.MaxOffenders"/>.</summary>
        public IReadOnlyList<FindingObject> Objects { get; }
        /// <summary>How many objects the resolver found; at least <see cref="Objects"/>.Count.</summary>
        public int Total { get; }
        public string Head { get; }
        public string? Tail { get; }
        public string? Advice { get; }
        public AlertSubjectListing Listing { get; }
        /// <summary>Head + the worst items + "; +N more" (N counted from <see cref="Total"/>) + Tail. Computed once.</summary>
        public string Sentence { get; }

        /// <summary>The same rows with the entry's advice attached (through the one constructor).</summary>
        internal AlertSubject WithAdvice(string? advice) => new(Objects, Total, Head, Tail, advice, Listing);

        /// <summary>A row's item in the sentence: its label, or its label, a space, its measure and its unit
        /// ("percent" prints as "%" with no space; any other unit after one space).</summary>
        internal static string ItemText(FindingObject o, AlertSubjectListing listing) => listing == AlertSubjectListing.Label
            ? o.Label
            : o.Label + " " + o.Measure + (o.Unit is null ? "" : o.Unit == PercentUnit ? "%" : " " + o.Unit);
    }

    /// <summary>
    /// Names what a FIRED alert is about (lane findings-name-the-object, 2026-10-14; the invariant and the census are on
    /// <see cref="AlertSubjectCatalogue"/>). One resolver per <see cref="AlertSubjectResolverKey"/>.
    ///
    /// <para><b>When it runs.</b> Only on a firing cycle (first fire and each re-fire), never on a healthy evaluation:
    /// <c>AlertEvaluationService.ResolveSubjectAsync</c> is called inside the breaching arm of both firing paths.</para>
    ///
    /// <para><b>Its own connection, one deadline.</b> No connection is open when the message is composed (both firing
    /// paths have returned their rental in a <c>finally</c> by then), so each resolver rents its OWN connection through
    /// the evaluator's own helper (passed in as <see cref="Rent"/> / <see cref="Return"/>) and returns it in a
    /// <c>finally</c>. ONE <see cref="CancellationTokenSource"/> of <see cref="Deadline"/> covers rent, open and execute,
    /// and <see cref="RunFailOpenAsync"/> stops waiting at the deadline whether a driver stalls ASYNCHRONOUSLY and ignores
    /// the token or BLOCKS SYNCHRONOUSLY before its first await: the work is started off the calling thread
    /// (<c>Task.Run</c>), so a synchronous block holds a pool thread, never the alert cycle (gate F2, 2026-10-14, found a
    /// 6 s synchronous block returning at 6005 ms before this; lane bundle-alerts-small closed it). Guards:
    /// AlertSubjectFailOpenTests.RunFailOpen_returnsNullAtTheDeadline_onASynchronousBlock and its firing-path twin
    /// AlertSubjectFailOpenTests.FiringPath_firesAtTheDeadline_whenTheSeamBlocksSynchronously.</para>
    ///
    /// <para><b>Fail-open.</b> Any error, timeout or cancellation yields NO subject, and the alert fires exactly as it
    /// did before this class existed. A resolver can never turn a measured alert into an evaluation failure, nor delay
    /// its firing past the deadline (agreed with lane alerts-blind-under-load). Guard: AlertSubjectFailOpenTests.</para>
    ///
    /// <para><b>Read-only, no personal data.</b> Every command starts with <see cref="SqlSessionSafety.DefaultPrefix"/>
    /// (SessionSafetyCensusTests), is classified <c>Read</c> in NoPantsGateIlCensusTests, and parses with ScriptDom
    /// to statements that hold no DML or DDL (AlertSubjectResolverSqlTests). No resolver prints a login, host name or
    /// client application (brief R8: object names ride under the existing trust-class ruling; logins do not).</para>
    /// </summary>
    internal sealed class AlertSubjectResolver
    {
        /// <summary>The whole budget of one resolution: rent + open + execute + read.</summary>
        internal static readonly TimeSpan Deadline = TimeSpan.FromSeconds(3);

        /// <summary>The longest subject sentence the composer prints.</summary>
        internal const int MaxSentenceChars = 280;

        /// <summary>How many objects a sentence names before "+N more".</summary>
        internal const int WorstShown = 3;

        internal delegate Task<(IDbConnection Conn, bool Pooled)> Rent(string connStr, CancellationToken ct);
        internal delegate void Return(IDbConnection conn, string connStr, bool pooled);

        private readonly Rent _rent;
        private readonly Return _return;
        private readonly ILogger _logger;

        internal AlertSubjectResolver(Rent rent, Return @return, ILogger logger)
        {
            _rent = rent;
            _return = @return;
            _logger = logger;
        }

        /// <summary>True for every key this class implements. The census asserts it for every key in the enum, and
        /// <see cref="ResolveCoreAsync"/> switches on the same set.</summary>
        internal static bool Implements(AlertSubjectResolverKey key) => key is
            AlertSubjectResolverKey.Deadlock or AlertSubjectResolverKey.Blocking or AlertSubjectResolverKey.VlfCount
            or AlertSubjectResolverKey.WorstDatabase or AlertSubjectResolverKey.PlanConvert
            or AlertSubjectResolverKey.JobHistoryLimiter;

        /// <summary>Names the subject of a fired alert, or null. Never throws; never waits past <see cref="Deadline"/>,
        /// whether the work stalls asynchronously or blocks synchronously (see the class remarks and
        /// AlertSubjectFailOpenTests.RunFailOpen_returnsNullAtTheDeadline_onASynchronousBlock).</summary>
        internal async Task<AlertSubject?> ResolveAsync(AlertDefinition alert, ServerConnection connection, string serverName)
        {
            var entry = AlertSubjectCatalogue.EntryFor(alert.Id);
            if (entry is null || !Implements(entry.Resolver)) return null;
            var clock = System.Diagnostics.Stopwatch.StartNew();
            var subject = await RunFailOpenAsync(alert.Id, _logger, ct => ResolveCoreAsync(entry, alert, connection, serverName, ct)).ConfigureAwait(false);
            // The instrument the under-load gate reads (lane framework-m1-stage-a1, brief r3 I7): one Debug line per
            // resolved subject, with its time, because the composed message is never written to the service log.
            // Its reader is the gate's claims file (evidence/framework-m1-stage-a1-2026-10-16/gate/claims-r2.json).
            // Server name through LogAnon like every log site; with anonymisation on, the object names are withheld too.
            if (subject != null)
                _logger.LogDebug("Alert {AlertId} on {Server}: subject resolved in {Ms} ms: {Sentence}",
                    alert.Id, LogAnon.S(serverName), clock.ElapsedMilliseconds,
                    LogAnon.Enabled ? "(object names withheld: log anonymisation is on)" : subject.Sentence);
            return subject;
        }

        /// <summary>
        /// THE fail-open wrapper, shared by the real resolver and the test seam
        /// (<c>AlertEvaluationService.SubjectResolverOverrideForTests</c>): a throw, a cancellation, or no answer
        /// within the deadline all give null. A task abandoned at the deadline keeps its own <c>finally</c> (the
        /// connection still goes back), and its later fault is observed here so it is never unobserved.
        /// </summary>
        internal static async Task<AlertSubject?> RunFailOpenAsync(string alertId, ILogger logger,
            Func<CancellationToken, Task<AlertSubject?>> work, TimeSpan? deadline = null)
        {
            var limit = deadline ?? Deadline;
            using var cts = new CancellationTokenSource(limit);
            var token = cts.Token;
            Task<AlertSubject?> task;
            // Off the calling thread: a work item that blocks synchronously before its first await must not hold the
            // alert cycle past the deadline (invariant: AlertSubjectFailOpenTests.RunFailOpen_returnsNullAtTheDeadline_onASynchronousBlock).
            try { task = Task.Run(() => work(token), CancellationToken.None); }
            catch (Exception ex)
            {
                logger.LogDebug(ex, "Alert {AlertId}: the subject resolver failed; the alert fires without naming its object", alertId);
                return null;
            }

            using var stopWaiting = new CancellationTokenSource();
            var timer = Task.Delay(limit, stopWaiting.Token);
            var first = await Task.WhenAny(task, timer).ConfigureAwait(false);
            stopWaiting.Cancel();
            if (first != task)
            {
                cts.Cancel();
                _ = task.ContinueWith(t => _ = t.Exception, CancellationToken.None,
                    TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
                logger.LogDebug("Alert {AlertId}: the subject resolver gave no answer within {Seconds} s; the alert fires without naming its object",
                    alertId, limit.TotalSeconds);
                return null;
            }
            try { return await task.ConfigureAwait(false); }
            catch (Exception ex)
            {
                logger.LogDebug(ex, "Alert {AlertId}: the subject resolver failed; the alert fires without naming its object", alertId);
                return null;
            }
        }

        /// <summary>The subject with its advice. The advice is the entry's constant, or for an entry that maps to a fix
        /// class (vlf_count) the fix composer's Summary for the named object.</summary>
        private async Task<AlertSubject?> ResolveCoreAsync(AlertSubjectEntry entry, AlertDefinition alert,
            ServerConnection connection, string serverName, CancellationToken ct)
        {
            switch (entry.Resolver)
            {
                case AlertSubjectResolverKey.Deadlock: return (await ResolveDeadlockAsync(connection, serverName, ct))?.WithAdvice(entry.Advice);
                case AlertSubjectResolverKey.Blocking: return (await ResolveBlockingAsync(connection, serverName, ct))?.WithAdvice(entry.Advice);
                case AlertSubjectResolverKey.VlfCount: return await ResolveVlfAsync(alert, connection, serverName, ct);
                case AlertSubjectResolverKey.WorstDatabase: return (await ResolveWorstDatabaseAsync(alert, connection, serverName, ct))?.WithAdvice(entry.Advice);
                case AlertSubjectResolverKey.PlanConvert: return (await ResolvePlanConvertAsync(connection, serverName, ct))?.WithAdvice(entry.Advice);
                case AlertSubjectResolverKey.JobHistoryLimiter: return (await ResolveJobHistoryLimiterAsync(connection, serverName, ct))?.WithAdvice(entry.Advice);
                default: return null;
            }
        }

        // ── Deadlock ────────────────────────────────────────────────────────────────────────────────────────────

        /// <summary>
        /// The newest deadlock in the system_health EVENT FILE from the last 10 minutes. NEVER the ring buffer: lane
        /// alerts-blind-under-load PROVED its XML is truncated and drops the newest events (7 of 7 fresh deadlocks on
        /// NEW2022 absent from it, all 7 in the event file), and a runaway ring-buffer read took more than 326 s of CPU.
        /// Source: <c>BlockingForensicsService.DeadlockXelFileSql</c>, bounded to TOP (1) inside 10 minutes. SQL 2017+
        /// filters on the file's own <c>timestamp_utc</c> column (we believe before any XML is built); older versions filter on the
        /// event's timestamp. Also returns DB_NAME of the first resource's <c>@dbid</c>, for a report with no objectname.
        ///
        /// <para>⚠ The predicate is written <c>DATEADD(MINUTE, 10, f.timestamp_utc) &gt; SYSUTCDATETIME()</c> ON
        /// PURPOSE, never <c>f.timestamp_utc &gt; DATEADD(...)</c>. PROVED 2026-10-14 on NEW2022 (SQL 2022): the plain
        /// comparison returned NO rows, even with a 14-hour window, for a deadlock event 21 seconds old that the same
        /// comparison inside a CASE marked in-window; the expression form returned it (lane evidence
        /// <c>builder-dev/live/probe_ts.sql</c>, <c>probe_ts2.sql</c>). The cause (we believe a predicate pushed into the
        /// function) is UNTESTED. SQL 2017: PROVED by the lane gate on OLD2017 (14.0) under the workload simulator, 2026-10-14
        /// 04:52-05:02 NZDT: this form returned 3 rows where the plain comparison returned 0 (lane evidence gate/p1/).</para>
        /// </summary>
        internal const string DeadlockSql2017 = @"
SELECT TOP (1)
    x.xed.value('(event/@timestamp)[1]', 'datetime2') AS event_time,
    CAST(x.xed.query('(event/data[@name=""xml_report""]/value/deadlock)[1]') AS NVARCHAR(MAX)) AS deadlock_xml,
    DB_NAME(x.xed.value('(event/data[@name=""xml_report""]/value/deadlock/resource-list/*/@dbid)[1]', 'int')) AS resource_db
FROM sys.fn_xe_file_target_read_file(N'system_health*.xel', NULL, NULL, NULL) AS f
CROSS APPLY (SELECT CAST(f.event_data AS XML)) AS x(xed)
WHERE f.object_name = N'xml_deadlock_report'
  AND DATEADD(MINUTE, 10, f.timestamp_utc) > SYSUTCDATETIME()
ORDER BY event_time DESC;";

        /// <summary>The same for SQL Server 2016 and earlier, where the event file has no <c>timestamp_utc</c> column.</summary>
        internal const string DeadlockSqlPre2017 = @"
SELECT TOP (1) e.event_time, e.deadlock_xml, e.resource_db
FROM (
    SELECT
        x.xed.value('(event/@timestamp)[1]', 'datetime2') AS event_time,
        CAST(x.xed.query('(event/data[@name=""xml_report""]/value/deadlock)[1]') AS NVARCHAR(MAX)) AS deadlock_xml,
        DB_NAME(x.xed.value('(event/data[@name=""xml_report""]/value/deadlock/resource-list/*/@dbid)[1]', 'int')) AS resource_db
    FROM sys.fn_xe_file_target_read_file(N'system_health*.xel', NULL, NULL, NULL) AS f
    CROSS APPLY (SELECT CAST(f.event_data AS XML)) AS x(xed)
    WHERE f.object_name = N'xml_deadlock_report'
) AS e
WHERE e.event_time > DATEADD(MINUTE, -10, SYSUTCDATETIME())
ORDER BY e.event_time DESC;";

        /// <summary>Which deadlock SQL a server gets, from <c>SqlConnection.ServerVersion</c> ("14.00.3456" and up = 2017+).</summary>
        internal static string DeadlockSqlFor(string? serverVersion)
        {
            var major = 0;
            if (!string.IsNullOrEmpty(serverVersion))
                int.TryParse(serverVersion!.Split('.')[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out major);
            return major >= 14 ? DeadlockSql2017 : DeadlockSqlPre2017;
        }

        private async Task<AlertSubject?> ResolveDeadlockAsync(ServerConnection connection, string serverName, CancellationToken ct)
        {
            var connStr = connection.GetConnectionString(serverName, "master");
            string? xml = null, resourceDb = null;
            DateTime? eventTime = null;
            var (conn, pooled) = await _rent(connStr, ct);
            try
            {
                var sql = (SqlConnection)conn;
                using var cmd = new SqlCommand(SqlSessionSafety.DefaultPrefix + DeadlockSqlFor(sql.ServerVersion), sql) { CommandTimeout = 3 };
                using var rdr = await cmd.ExecuteReaderAsync(ct);
                if (await rdr.ReadAsync(ct))
                {
                    eventTime = rdr.IsDBNull(0) ? null : rdr.GetDateTime(0);
                    xml = rdr.IsDBNull(1) ? null : rdr.GetString(1);
                    resourceDb = rdr.IsDBNull(2) ? null : rdr.GetString(2);
                }
            }
            finally { _return(conn, connStr, pooled); }
            return xml == null ? null : DeadlockSubject(DeadlockReportParser.Parse(xml), resourceDb, eventTime);
        }

        /// <summary>The deadlock sentence, composed from <see cref="DeadlockSubject"/>'s rows (kept for its callers).</summary>
        internal static string? DeadlockSentence(DeadlockReport report, string? resourceDbName, DateTime? eventTimeUtc = null)
            => DeadlockSubject(report, resourceDbName, eventTimeUtc)?.Sentence;

        /// <summary>
        /// "Last recorded deadlock (15:53:46 UTC) on sqlt_load_shop.dbo.DeadlockPair: SPID 91 (victim) vs SPID 88". "Last
        /// RECORDED", never "latest": the event file lags (2.5-16.2 s measured by the lane gate, 2026-10-14), so the newest
        /// readable deadlock is not always the newest one (gate F1). The time is the event's own UTC timestamp. The objects are the
        /// resources' <c>@objectname</c> (db.schema.object, so the database is its first part). With no objectname
        /// the database is <c>currentdbname</c> when the report has it, else <paramref name="resourceDbName"/>
        /// (DB_NAME of the resource's dbid, selected by the resolver's own SQL), else nothing. A process's
        /// <c>currentdb</c> is NEVER printed: on SQL 2017 it is a database ID.
        ///
        /// <para><b>Rows</b> (stage A1): the distinct resource objects (kind <c>table</c>; db/schema/object split only
        /// when the name has exactly three non-blank parts, else the whole text is the object, so the label is the
        /// printed text); else the database (kind <c>database</c>); else the FIRST SPID printed (kind <c>session</c>),
        /// with the words before it in the head and the rest of the sessions in the tail. A blank SPID is never printed
        /// or made a row (critic C12); a report with no non-blank SPID has no subject.</para>
        /// </summary>
        internal static AlertSubject? DeadlockSubject(DeadlockReport report, string? resourceDbName, DateTime? eventTimeUtc = null)
        {
            if (report.Processes.Count == 0) return null;
            var lead = eventTimeUtc is { } t
                ? "Last recorded deadlock (" + t.ToString("HH:mm:ss", CultureInfo.InvariantCulture) + " UTC)"
                : "Last recorded deadlock";
            var victims = report.Processes.Where(p => p.IsVictim).Select(p => p.Spid).Where(s => !string.IsNullOrWhiteSpace(s)).Distinct().ToList();
            var others = report.Processes.Where(p => !p.IsVictim).Select(p => p.Spid).Where(s => !string.IsNullOrWhiteSpace(s)).Distinct().ToList();
            if (victims.Count == 0 && others.Count == 0) return null;

            // The sessions text, built in three pieces so the first SPID can be a row: word + first + rest.
            string word, first, rest;
            if (victims.Count == 0)
            {
                word = "SPIDs ";
                first = others[0];
                rest = string.Concat(others.Skip(1).Select(s => ", " + s));
            }
            else
            {
                word = victims.Count == 1 ? "SPID " : "SPIDs ";
                first = victims[0];
                rest = string.Concat(victims.Skip(1).Select(s => ", " + s)) + " (victim)";
                if (others.Count > 0)
                    rest += " vs " + (others.Count == 1 ? "SPID " + others[0] : "SPIDs " + string.Join(", ", others));
            }
            var sessions = word + first + rest;

            var objects = report.Resources.Select(r => r.QualifiedObjectName).Where(n => !string.IsNullOrWhiteSpace(n))
                .Select(n => n!).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            if (objects.Count > 0)
                return new AlertSubject(objects.Take(OffenderContract.MaxOffenders).Select(DeadlockObjectRow).ToList(), objects.Count,
                    lead + " on ", ": " + sessions, null);

            var db = report.Processes.Select(p => p.DatabaseName).FirstOrDefault(n => !string.IsNullOrWhiteSpace(n))
                     ?? (string.IsNullOrWhiteSpace(resourceDbName) ? null : resourceDbName);
            if (db != null)
                return new AlertSubject(new[] { new FindingObject(db, "", "", AlertSubjectCatalogue.ContractKind(AlertSubjectKind.Database), "", null, "the deadlock's database") },
                    1, lead + " in database ", ": " + sessions, null);

            return new AlertSubject(new[] { new FindingObject("", "", first, AlertSubjectCatalogue.ContractKind(AlertSubjectKind.Session), "", null,
                    victims.Count > 0 ? "victim" : "in the deadlock") },
                1, lead + ": " + word, rest, null);
        }

        /// <summary>A deadlock resource as a row whose <see cref="FindingObject.Label"/> is exactly the printed name.</summary>
        private static FindingObject DeadlockObjectRow(string qualifiedName)
        {
            var parts = qualifiedName.Split('.');
            return parts.Length == 3 && parts.All(p => !string.IsNullOrWhiteSpace(p))
                ? new FindingObject(parts[0], parts[1], parts[2], "table", "", null, "deadlock resource")
                : new FindingObject("", "", qualifiedName, "table", "", null, "deadlock resource");
        }

        // ── Blocking ────────────────────────────────────────────────────────────────────────────────────────────

        /// <summary>
        /// The edges the two blocking alerts count (<c>dm_exec_requests</c>, <c>blocking_session_id &gt; 0</c>), then
        /// the database of every blocker from <c>dm_exec_sessions</c>: a head blocker MAY have no request row (one idle in an
        /// open transaction). The simulator's P04 head is in a WAITFOR inside its transaction, so it has one (gate F4). No login, host or program is selected (brief R8).
        /// </summary>
        internal const string BlockingSql = @"
SELECT r.session_id AS blocked_spid, r.blocking_session_id AS blocker_spid,
       CAST(r.wait_time AS BIGINT) AS wait_ms, r.wait_resource
FROM sys.dm_exec_requests AS r
WHERE r.blocking_session_id > 0;
SELECT s.session_id, DB_NAME(s.database_id) AS database_name
FROM sys.dm_exec_sessions AS s
WHERE s.session_id IN (SELECT r.blocking_session_id FROM sys.dm_exec_requests AS r WHERE r.blocking_session_id > 0);";

        /// <summary>
        /// The object a lock wait is on, read in THAT database. <c>@hobt</c> set: <c>KEY</c> waits name a hobt_id,
        /// resolved through <c>sys.partitions</c> by dynamic SQL under <c>QUOTENAME(DB_NAME(@dbid))</c> (read-only).
        /// <c>@hobt</c> NULL: an <c>OBJECT</c> wait, named by OBJECT_SCHEMA_NAME/OBJECT_NAME(@objid, @dbid). A
        /// database this login cannot enter returns NULL.
        /// </summary>
        internal const string WaitObjectSql = @"
DECLARE @db SYSNAME = DB_NAME(@dbid);
IF @db IS NULL OR HAS_DBACCESS(@db) = 0
    SELECT CAST(NULL AS NVARCHAR(400)) AS object_name;
ELSE IF @hobt IS NULL
    SELECT @db + N'.' + OBJECT_SCHEMA_NAME(@objid, @dbid) + N'.' + OBJECT_NAME(@objid, @dbid) AS object_name;
ELSE
BEGIN
    DECLARE @s NVARCHAR(MAX) = N'SELECT TOP (1) @db + N''.'' + OBJECT_SCHEMA_NAME(p.object_id, @dbid) + N''.'' + OBJECT_NAME(p.object_id, @dbid) AS object_name FROM '
        + QUOTENAME(@db) + N'.sys.partitions AS p WHERE p.hobt_id = @hobt;';
    EXEC sys.sp_executesql @s, N'@db SYSNAME, @dbid INT, @hobt BIGINT', @db = @db, @dbid = @dbid, @hobt = @hobt;
END";

        /// <summary>One blocked request.</summary>
        internal sealed record BlockingEdge(int Blocked, int Blocker, long WaitMs, string? WaitResource);

        /// <summary>The worst head blocker of a set of edges, or null.</summary>
        internal sealed record BlockingHead(int Spid, int Total, int Direct, long LongestWaitMs, string? WaitResource, int OtherHeads);

        /// <summary>
        /// Head = a blocker that is not itself blocked (the <c>PainNowAnalyzer.Blocking</c> definition). The worst head
        /// has the most sessions beneath it (<see cref="BlockingChainCount.Beneath"/>), then the longest wait, then the
        /// lowest SPID. Its wait resource is the one its longest-waiting DIRECT victim waits on: the lock the head holds.
        /// </summary>
        internal static BlockingHead? WorstHead(IReadOnlyList<BlockingEdge> edges)
        {
            if (edges.Count == 0) return null;
            var pairs = edges.Select(e => (Blocked: e.Blocked, Blocker: e.Blocker)).ToList();
            var blocked = new HashSet<int>(edges.Select(e => e.Blocked));
            var heads = edges.Select(e => e.Blocker).Where(s => !blocked.Contains(s)).Distinct().ToList();
            if (heads.Count == 0) return null; // a pure cycle has no head; nothing to name

            var ranked = heads.Select(h =>
            {
                var beneath = BlockingChainCount.Beneath(h, pairs);
                var longest = edges.Where(e => beneath.Contains(e.Blocked)).Select(e => e.WaitMs).DefaultIfEmpty(0).Max();
                return (Head: h, Beneath: beneath, Longest: longest);
            })
            .OrderByDescending(x => x.Beneath.Count).ThenByDescending(x => x.Longest).ThenBy(x => x.Head).ToList();

            var worst = ranked[0];
            var direct = BlockingChainCount.Direct(worst.Head, pairs);
            var resource = edges.Where(e => e.Blocker == worst.Head).OrderByDescending(e => e.WaitMs).First().WaitResource;
            return new BlockingHead(worst.Head, worst.Beneath.Count, direct, worst.Longest, resource, heads.Count - 1);
        }

        /// <summary>
        /// "Head blocker SPID 86 (sqlt_load_shop) blocks 7 sessions (1 directly), longest 90 s, on
        /// sqlt_load_shop.dbo.HotRow". The count phrase is <see cref="BlockingChainCount.Sessions"/> (INV-1 of that class).
        /// The object is the resolved name, else the raw wait resource, else omitted.
        /// </summary>
        internal static string BlockingSentence(BlockingHead head, string? headDatabase, string? objectName)
            => BlockingSubject(head, headDatabase, objectName).Sentence;

        /// <summary>The head blocker as one row (kind <c>session</c>, Object = the SPID, measure = the sessions beneath
        /// it). Its database stays in the tail text, not in the row (ruling R2: in the row it would change the label and
        /// so the sentence).</summary>
        internal static AlertSubject BlockingSubject(BlockingHead head, string? headDatabase, string? objectName)
        {
            var sb = new StringBuilder();
            if (!string.IsNullOrWhiteSpace(headDatabase)) sb.Append(" (").Append(headDatabase).Append(')');
            sb.Append(" blocks ").Append(BlockingChainCount.Sessions(head.Total, head.Direct));
            sb.Append(", longest ").Append((head.LongestWaitMs / 1000).ToString("N0", CultureInfo.InvariantCulture)).Append(" s");
            var on = !string.IsNullOrWhiteSpace(objectName) ? objectName!.Trim()
                   : !string.IsNullOrWhiteSpace(head.WaitResource) ? head.WaitResource!.Trim() : null;
            if (on != null) sb.Append(", on ").Append(on);
            if (head.OtherHeads > 0)
                sb.Append("; ").Append(head.OtherHeads.ToString(CultureInfo.InvariantCulture))
                  .Append(head.OtherHeads == 1 ? " other head blocker" : " other head blockers");
            var row = new FindingObject("", "", head.Spid.ToString(CultureInfo.InvariantCulture),
                AlertSubjectCatalogue.ContractKind(AlertSubjectKind.Session), head.Total.ToString(CultureInfo.InvariantCulture), "sessions", "head blocker");
            return new AlertSubject(new[] { row }, 1, "Head blocker SPID ", sb.ToString(), null);
        }

        /// <summary>A parsed lock wait resource: KEY carries a hobt_id, OBJECT (or TAB) an object id. PAGE, RID and
        /// everything else return null and the raw text is printed.</summary>
        internal static (int DbId, long? Hobt, int? ObjectId)? ParseWaitResource(string? waitResource)
        {
            if (string.IsNullOrWhiteSpace(waitResource)) return null;
            var w = waitResource!.Trim();
            var colon = w.IndexOf(':');
            if (colon <= 0) return null;
            var type = w.Substring(0, colon).Trim().ToUpperInvariant();
            var rest = w.Substring(colon + 1).Trim();
            var space = rest.IndexOf(' ');
            if (space > 0) rest = rest.Substring(0, space);
            var parts = rest.Split(':');
            if (parts.Length < 2 || !int.TryParse(parts[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out var db)) return null;
            if (type == "KEY" && long.TryParse(parts[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out var hobt))
                return (db, hobt, null);
            if ((type == "OBJECT" || type == "TAB") && int.TryParse(parts[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out var obj))
                return (db, null, obj);
            return null;
        }

        private async Task<AlertSubject?> ResolveBlockingAsync(ServerConnection connection, string serverName, CancellationToken ct)
        {
            var connStr = connection.GetConnectionString(serverName, "master");
            var edges = new List<BlockingEdge>();
            var dbBySpid = new Dictionary<int, string?>();
            string? objectName = null;
            BlockingHead? head;
            var (conn, pooled) = await _rent(connStr, ct);
            try
            {
                var sql = (SqlConnection)conn;
                using (var cmd = new SqlCommand(SqlSessionSafety.DefaultPrefix + BlockingSql, sql) { CommandTimeout = 3 })
                using (var rdr = await cmd.ExecuteReaderAsync(ct))
                {
                    while (await rdr.ReadAsync(ct))
                        edges.Add(new BlockingEdge(Convert.ToInt32(rdr.GetValue(0), CultureInfo.InvariantCulture),
                            Convert.ToInt32(rdr.GetValue(1), CultureInfo.InvariantCulture),
                            rdr.IsDBNull(2) ? 0 : rdr.GetInt64(2), rdr.IsDBNull(3) ? null : rdr.GetString(3)));
                    if (await rdr.NextResultAsync(ct))
                        while (await rdr.ReadAsync(ct))
                            dbBySpid[Convert.ToInt32(rdr.GetValue(0), CultureInfo.InvariantCulture)] = rdr.IsDBNull(1) ? null : rdr.GetString(1);
                }

                head = WorstHead(edges);
                if (head == null) return null;

                var parsed = ParseWaitResource(head.WaitResource);
                if (parsed is { } p)
                {
                    try
                    {
                        using var cmd = new SqlCommand(SqlSessionSafety.DefaultPrefix + WaitObjectSql, sql) { CommandTimeout = 3 };
                        cmd.Parameters.Add(new SqlParameter("@dbid", SqlDbType.Int) { Value = p.DbId });
                        cmd.Parameters.Add(new SqlParameter("@hobt", SqlDbType.BigInt) { Value = (object?)p.Hobt ?? DBNull.Value });
                        cmd.Parameters.Add(new SqlParameter("@objid", SqlDbType.Int) { Value = (object?)p.ObjectId ?? DBNull.Value });
                        var o = await cmd.ExecuteScalarAsync(ct);
                        objectName = o is string s && !string.IsNullOrWhiteSpace(s) ? s : null;
                    }
                    catch (SqlException ex)
                    {
                        // The object name is a nicety: a database we cannot read still leaves the head, the count and
                        // the raw wait resource worth printing.
                        _logger.LogDebug(ex, "Blocking subject: the wait resource {Resource} could not be named", head.WaitResource);
                    }
                }
            }
            finally { _return(conn, connStr, pooled); }
            dbBySpid.TryGetValue(head.Spid, out var headDb);
            return BlockingSubject(head, headDb, objectName);
        }

        // ── VLF count ───────────────────────────────────────────────────────────────────────────────────────────

        /// <summary>VLFs per database, with EXACTLY the vlf_count alert query's database filter
        /// (<c>d.state = 0 AND HAS_DBACCESS(d.name) = 1</c>), worst first.</summary>
        internal const string VlfSql = @"
SELECT d.name AS database_name, x.vlfs
FROM (SELECT d.database_id, COUNT(*) AS vlfs
      FROM sys.databases AS d
      CROSS APPLY sys.dm_db_log_info(d.database_id) AS li
      WHERE d.state = 0 AND HAS_DBACCESS(d.name) = 1
      GROUP BY d.database_id) AS x
INNER JOIN sys.databases AS d ON d.database_id = x.database_id
ORDER BY x.vlfs DESC, d.name;";

        private async Task<AlertSubject?> ResolveVlfAsync(AlertDefinition alert, ServerConnection connection, string serverName, CancellationToken ct)
        {
            var connStr = connection.GetConnectionString(serverName, "master");
            var rows = new List<(string Db, long Vlfs)>();
            var (conn, pooled) = await _rent(connStr, ct);
            try
            {
                using var cmd = new SqlCommand(SqlSessionSafety.DefaultPrefix + VlfSql, (SqlConnection)conn) { CommandTimeout = 3 };
                using var rdr = await cmd.ExecuteReaderAsync(ct);
                while (await rdr.ReadAsync(ct))
                    rows.Add((rdr.GetString(0), Convert.ToInt64(rdr.GetValue(1), CultureInfo.InvariantCulture)));
            }
            finally { _return(conn, connStr, pooled); }
            return VlfSubject(rows, alert.Thresholds?.Warning)?.WithAdvice(VlfAdvice(rows));
        }

        /// <summary>The vlf_count advice: the fix composer's one-sentence Summary for the worst database's log (alerts get
        /// the Summary only, never a statement or a cost: F12). Null when no database was read.</summary>
        internal static string? VlfAdvice(IReadOnlyList<(string Db, long Vlfs)> rows)
        {
            if (rows.Count == 0) return null;
            var worst = rows.OrderByDescending(r => r.Vlfs).ThenBy(r => r.Db, StringComparer.OrdinalIgnoreCase).First();
            return SQLTriage.Data.Services.FixText.ObjectFixComposer.Summarize(
                new SQLTriage.Data.Services.FixText.LogGrowthSubject(worst.Db, null, null, null, worst.Vlfs, null, null, null, null));
        }

        /// <summary>
        /// "Most VLFs: sqlt_load_logs 1560 VLFs, ...; +N more". Lists the databases at or above the warning threshold,
        /// worst first; when none is (a learned or trend fire below it), the single worst database.
        /// </summary>
        internal static string? VlfSentence(IReadOnlyList<(string Db, long Vlfs)> rows, double? warning)
            => VlfSubject(rows, warning)?.Sentence;

        /// <summary>The VLF rows: kind <c>database</c>, measure = the VLF count, unit "VLFs"; the databases at or above
        /// the warning threshold, worst first, else the single worst. At most <see cref="OffenderContract.MaxOffenders"/>
        /// rows; <see cref="AlertSubject.Total"/> counts them all.</summary>
        internal static AlertSubject? VlfSubject(IReadOnlyList<(string Db, long Vlfs)> rows, double? warning)
        {
            if (rows.Count == 0) return null;
            var ordered = rows.OrderByDescending(r => r.Vlfs).ThenBy(r => r.Db, StringComparer.OrdinalIgnoreCase).ToList();
            var over = warning.HasValue ? ordered.Where(r => r.Vlfs >= warning.Value).ToList() : ordered;
            var reason = warning.HasValue ? "VLF count at or above the alert's threshold" : "most VLFs";
            if (over.Count == 0) { over = ordered.Take(1).ToList(); reason = "most VLFs"; }
            var kind = AlertSubjectCatalogue.ContractKind(AlertSubjectKind.Database);
            return new AlertSubject(over.Take(OffenderContract.MaxOffenders)
                    .Select(r => new FindingObject(r.Db, "", "", kind, r.Vlfs.ToString(CultureInfo.InvariantCulture), "VLFs", reason)).ToList(),
                over.Count, "Most VLFs: ", null, null, AlertSubjectListing.LabelAndMeasure);
        }

        // ── Plan convert (implicit_column_conversions) ─────────────────────────────────────────────────────────────

        /// <summary>The statement cut from its batch as <c>st.stmt</c>, the one column
        /// <see cref="MonitoringStatementRule.IsMonitoring"/> reads (the same cut as PlanCacheReader's rows).</summary>
        private const string PlanConvertStatementCut = @"
             CROSS APPLY sys.dm_exec_sql_text(qs.sql_handle) AS t
             CROSS APPLY (SELECT SUBSTRING(t.text, (qs.statement_start_offset/2)+1,
                              ((CASE qs.statement_end_offset WHEN -1 THEN DATALENGTH(t.text) ELSE qs.statement_end_offset END
                                - qs.statement_start_offset)/2) + 1) AS stmt) AS st";

        /// <summary>
        /// The implicit_column_conversions alert's OWN sample (Config/alert-definitions.json: the TOP (50) plans by summed
        /// worker time), kept to the plans that carry <c>PlanAffectingConvert[@ConvertIssue="Seek Plan"]</c>, read with
        /// XQuery <c>exist()</c> in the showplan namespace (never a search of the plan TEXT), hottest first, TOP (3). A plan
        /// is left out when ANY of its statements is a monitoring statement (<see cref="MonitoringStatementRule.IsMonitoring"/>,
        /// at the grain this set reads, as PlanCacheReader's whole-plan set does). Per plan: its hottest statement's
        /// database, module and first characters (fallback when the plan carries no statement text), and the plan XML when it is at most
        /// PlanCacheReader.MaxPlanBytes (2097152, pinned by AlertSubjectPlanConvertTests), for <see cref="PlanXmlParser"/>.
        /// The converting statement's text comes from the <c>StmtSimple</c> parent of the <c>QueryPlan</c> that holds the
        /// warning, with <c>s.snippet</c> as fallback when the plan carries no statement text.
        /// </summary>
        internal const string PlanConvertSql = @"
WITH XMLNAMESPACES ('http://schemas.microsoft.com/sqlserver/2004/07/showplan' AS p)
SELECT TOP (3) w.cpu, s.database_name, s.object_name, s.snippet,
       CASE WHEN DATALENGTH(qp.query_plan) <= 2097152 THEN qp.query_plan END AS query_plan
FROM (SELECT TOP (50) qs.plan_handle, SUM(qs.total_worker_time) AS cpu
      FROM sys.dm_exec_query_stats qs GROUP BY qs.plan_handle ORDER BY cpu DESC) AS w
CROSS APPLY sys.dm_exec_query_plan(w.plan_handle) AS qp
OUTER APPLY (SELECT TOP (1) DB_NAME(t.dbid) AS database_name,
                    CASE WHEN t.objectid IS NOT NULL THEN OBJECT_SCHEMA_NAME(t.objectid, t.dbid) + N'.' + OBJECT_NAME(t.objectid, t.dbid) END AS object_name,
                    SUBSTRING(st.stmt, 1, 200) AS snippet
             FROM sys.dm_exec_query_stats qs" + PlanConvertStatementCut + @"
             WHERE qs.plan_handle = w.plan_handle
             ORDER BY qs.total_worker_time DESC) AS s
WHERE qp.query_plan.exist('//p:PlanAffectingConvert[@ConvertIssue=""Seek Plan""]') = 1
  AND NOT EXISTS (SELECT 1
             FROM sys.dm_exec_query_stats qs" + PlanConvertStatementCut + @"
             WHERE qs.plan_handle = w.plan_handle AND " + MonitoringStatementRule.IsMonitoring + @" = 1)
ORDER BY w.cpu DESC;";

        /// <summary>One plan <see cref="PlanConvertSql"/> returned: its CPU, its hottest statement and the plan XML (null
        /// when over the size cap).</summary>
        internal sealed record PlanConvertRow(long Cpu, string? Database, string? ObjectName, string? Snippet, string? PlanXml);

        private async Task<AlertSubject?> ResolvePlanConvertAsync(ServerConnection connection, string serverName, CancellationToken ct)
        {
            var connStr = connection.GetConnectionString(serverName, "master");
            var rows = new List<PlanConvertRow>();
            var (conn, pooled) = await _rent(connStr, ct);
            try
            {
                using var cmd = new SqlCommand(SqlSessionSafety.DefaultPrefix + PlanConvertSql, (SqlConnection)conn) { CommandTimeout = 3 };
                using var rdr = await cmd.ExecuteReaderAsync(ct);
                while (await rdr.ReadAsync(ct))
                    rows.Add(new PlanConvertRow(
                        Convert.ToInt64(rdr.GetValue(0), CultureInfo.InvariantCulture),
                        rdr.IsDBNull(1) ? null : rdr.GetString(1),
                        rdr.IsDBNull(2) ? null : rdr.GetString(2),
                        rdr.IsDBNull(3) ? null : rdr.GetString(3),
                        rdr.IsDBNull(4) ? null : Convert.ToString(rdr.GetValue(4), CultureInfo.InvariantCulture)));
            }
            finally { _return(conn, connStr, pooled); }
            return PlanConvertSubject(rows);
        }

        /// <summary>
        /// The plan-convert rows: one per converted column (kind <c>query-plan</c>), read from each plan by the SHARED
        /// <see cref="PlanXmlParser.Parse"/> (never a second parser), hottest plan first, columns de-duplicated; the tail
        /// names the converting statement (the hottest plan's database, module or "ad hoc", and the converting
        /// statement's first characters or the plan row's snippet fallback, as <see cref="PlanProbeEvaluator.Snippet"/> cuts them). A plan that is over the size cap or does not parse is
        /// skipped. Null when no plan yields a column.
        /// </summary>
        internal static AlertSubject? PlanConvertSubject(IReadOnlyList<PlanConvertRow> rows)
        {
            var columns = new List<(ImplicitConversionFinding Conv, PlanConvertRow Plan)>();
            foreach (var row in rows.OrderByDescending(r => r.Cpu))
            {
                if (string.IsNullOrWhiteSpace(row.PlanXml)) continue;
                PlanFindings findings;
                try { findings = PlanXmlParser.Parse(row.PlanXml); }
                catch (PlanParseException) { continue; }
                foreach (var conv in findings.Conversions)
                    if (!columns.Any(c => string.Equals(c.Conv.Column, conv.Column, StringComparison.OrdinalIgnoreCase)))
                        columns.Add((conv, row));
            }
            if (columns.Count == 0) return null;

            var kind = AlertSubjectCatalogue.ContractKind(AlertSubjectKind.QueryPlan);
            var objects = columns.Take(OffenderContract.MaxOffenders).Select(c => new FindingObject(
                c.Conv.Database ?? "", c.Conv.Schema ?? "",
                c.Conv.Table != null && c.Conv.ColumnName != null ? c.Conv.Table + "." + c.Conv.ColumnName : c.Conv.Column,
                kind, "", null, "implicit conversion to " + c.Conv.TargetType + " costs an index seek")).ToList();
            var top = columns[0].Plan;
            var where = top.ObjectName != null
                ? (top.Database is null ? top.ObjectName : top.Database + "." + top.ObjectName)
                : (top.Database is null ? "ad hoc" : top.Database + " ad hoc");
            var snippet = !string.IsNullOrWhiteSpace(columns[0].Conv.StatementText) ? columns[0].Conv.StatementText : top.Snippet;
            var query = string.IsNullOrWhiteSpace(snippet) ? where : where + " \"" + PlanProbeEvaluator.Snippet(snippet!) + "\"";
            return new AlertSubject(objects, columns.Count, "Implicit conversion costs an index seek on column ", " (statement: " + query + ")", null);
        }

        // ── Job history limiter (agent_job_history_limiter_long) ────────────────────────────────────────────

        /// <summary>
        /// K4 (W3-04, W3-06): the alert's own shape (Config/alert-definitions.json, agent_job_history_limiter_long). The
        /// waiters are read ONCE, from one derived table grouped by blocking_session_id and joined, never by a subquery
        /// run per limiter row (JobHistoryLimiterAlertParityTests, CorrelatedExecRequestsEliminationTests).
        /// <para>Two result sets. FIRST: one row, <c>can_see</c> = HAS_PERMS_BY_NAME(NULL, NULL, 'VIEW SERVER STATE') (1 on Azure SQL Database, where the alert's own guard does not ask either).
        /// Without VIEW SERVER STATE the second statement raises Msg 300 on SQL Server 2017 and 2022 (PROVED, lane
        /// antigravity-waves-1-7-land gate A3, finding F7), after the first set has returned <c>can_see</c> = 0. The
        /// reader asks first: on 0 it takes its could-not-read path (<see cref="JobHistoryLimiterReadable"/>) and never
        /// reads the second set, so "could not read" is never shown as "no limiter". That the Msg 300 does not surface
        /// when the reader is then closed is BELIEVED (read, not run). SECOND: the
        /// longest-running limiter request, with <c>limiter_count</c> = how many limiter requests there are (so two
        /// limiters read "1 of 2", never as one).</para>
        /// </summary>
        internal const string JobHistoryLimiterSql = @"
SELECT CASE WHEN CONVERT(int, SERVERPROPERTY('EngineEdition')) = 5 THEN 1 ELSE HAS_PERMS_BY_NAME(NULL, NULL, N'VIEW SERVER STATE') END AS can_see;
SELECT TOP (1)
    r.session_id,
    CAST(r.total_elapsed_time / 1000.0 AS float) AS elapsed_seconds,
    ISNULL(w.waiter_count, 0) AS waiter_count,
    ISNULL(CAST(w.longest_wait_ms / 1000.0 AS float), 0.0) AS longest_wait_seconds,
    CAST(DB_NAME(r.database_id) AS nvarchar(128)) AS database_name,
    CAST(r.wait_type AS nvarchar(60)) AS wait_type,
    COUNT(*) OVER () AS limiter_count
FROM sys.dm_exec_requests r
CROSS APPLY sys.dm_exec_sql_text(r.sql_handle) st
LEFT JOIN (
    SELECT w2.blocking_session_id, COUNT(*) AS waiter_count, MAX(CAST(w2.wait_time AS bigint)) AS longest_wait_ms
    FROM sys.dm_exec_requests w2
    WHERE w2.blocking_session_id > 0
    GROUP BY w2.blocking_session_id
) w ON w.blocking_session_id = r.session_id
WHERE st.dbid = DB_ID(N'msdb')
  AND st.objectid = OBJECT_ID(N'msdb.dbo.sp_jobhistory_row_limiter')
  AND r.session_id <> @@SPID
ORDER BY r.total_elapsed_time DESC;";

        internal sealed record JobHistoryLimiterRow(
            int SessionId,
            double ElapsedSeconds,
            int WaiterCount,
            double LongestWaitSeconds,
            string? DatabaseName,
            string? WaitType,
            int LimiterCount = 1);

        private async Task<AlertSubject?> ResolveJobHistoryLimiterAsync(ServerConnection connection, string serverName, CancellationToken ct)
        {
            var connStr = connection.GetConnectionString(serverName, "master");
            JobHistoryLimiterRow? row = null;
            var (conn, pooled) = await _rent(connStr, ct);
            try
            {
                using var cmd = new SqlCommand(SqlSessionSafety.DefaultPrefix + JobHistoryLimiterSql, (SqlConnection)conn) { CommandTimeout = 3 };
                using var rdr = await cmd.ExecuteReaderAsync(ct);
                // First set: can this login see other sessions' requests at all? (K4 shape row "not visible".)
                var canSee = await rdr.ReadAsync(ct) && !rdr.IsDBNull(0) && Convert.ToInt32(rdr.GetValue(0), CultureInfo.InvariantCulture) == 1;
                if (!JobHistoryLimiterReadable(canSee))
                {
                    // Could not read, which is not "no limiter": the alert fires without naming its session, and the log says why.
                    _logger.LogDebug("Job history limiter subject on {Server}: could not read sys.dm_exec_requests for other sessions (the login lacks VIEW SERVER STATE); no session is named", LogAnon.S(serverName));
                    return null;
                }
                if (await rdr.NextResultAsync(ct) && await rdr.ReadAsync(ct))
                {
                    row = new JobHistoryLimiterRow(
                        SqlIntReader.Int32At(rdr, 0),
                        rdr.IsDBNull(1) ? 0.0 : Convert.ToDouble(rdr.GetValue(1), CultureInfo.InvariantCulture),
                        rdr.IsDBNull(2) ? 0 : SqlIntReader.Int32At(rdr, 2),
                        rdr.IsDBNull(3) ? 0.0 : Convert.ToDouble(rdr.GetValue(3), CultureInfo.InvariantCulture),
                        rdr.IsDBNull(4) ? null : rdr.GetString(4),
                        rdr.IsDBNull(5) ? null : rdr.GetString(5),
                        rdr.IsDBNull(6) ? 1 : SqlIntReader.Int32At(rdr, 6));
                }
            }
            finally { _return(conn, connStr, pooled); }
            return JobHistoryLimiterSubject(row);
        }

        /// <summary>K4 shape row "not visible": the limiter read answers only when the login can see other sessions'
        /// requests. False means "could not read"; the caller names no session and never reports "none".</summary>
        internal static bool JobHistoryLimiterReadable(bool hasViewServerState) => hasViewServerState;

        internal static string? JobHistoryLimiterSentence(JobHistoryLimiterRow? row)
            => JobHistoryLimiterSubject(row)?.Sentence;

        internal static AlertSubject? JobHistoryLimiterSubject(JobHistoryLimiterRow? row)
        {
            if (row == null || row.SessionId <= 0) return null;
            var elapsed = Math.Max(0.0, row.ElapsedSeconds);
            var spid = row.SessionId.ToString(CultureInfo.InvariantCulture);
            var sb = new StringBuilder();
            // W3-06: with more than one limiter request the longest is named and the count is said ("1 of 2").
            if (row.LimiterCount > 1)
                sb.Append(" (1 of ").Append(row.LimiterCount.ToString(CultureInfo.InvariantCulture)).Append(", the longest running)");
            sb.Append(" running ").Append(elapsed.ToString("0", CultureInfo.InvariantCulture)).Append('s');
            if (row.WaiterCount > 0)
            {
                sb.Append(" (blocking ")
                  .Append(row.WaiterCount.ToString(CultureInfo.InvariantCulture))
                  .Append(row.WaiterCount == 1 ? " session" : " sessions");
                if (row.LongestWaitSeconds > 0)
                    sb.Append(", max wait ").Append(row.LongestWaitSeconds.ToString("0", CultureInfo.InvariantCulture)).Append('s');
                sb.Append(')');
            }
            if (!string.IsNullOrWhiteSpace(row.DatabaseName))
                sb.Append(" on ").Append(row.DatabaseName!.Trim());
            if (!string.IsNullOrWhiteSpace(row.WaitType))
                sb.Append(" [").Append(row.WaitType!.Trim()).Append(']');

            var rowObj = new FindingObject(
                "",
                "",
                spid,
                AlertSubjectCatalogue.ContractKind(AlertSubjectKind.Session),
                elapsed.ToString("0", CultureInfo.InvariantCulture),
                "s",
                "active msdb.dbo.sp_jobhistory_row_limiter session");
            return new AlertSubject(new[] { rowObj }, 1, "Job history limiter SPID ", sb.ToString(), null);
        }

        // ── Worst database (log_space_full, database_space_full, backup_full/diff/log_overdue) ─────────────────

        /// <summary>The two shapes of alert query a worst-database resolver mirrors. The census keys its theories on this
        /// field, never on an id list (WorstDatabaseResolverSqlCensusTests).</summary>
        internal enum WorstDatabaseShape
        {
            /// <summary>The space alerts: a per-database cursor filling a table variable through sp_executesql, then one
            /// MAX over every file (the resolver groups that same MAX per database or per file).</summary>
            SpaceLoop,
            /// <summary>The backup alerts: one SELECT already grouped per database (the resolver projects the database
            /// name and the backup count beside the alert's own value).</summary>
            Flat,
        }

        /// <summary>
        /// One worst-database alert's resolver SQL and how its rows read. I6 (lane framework-m1-stage-a1-alert-rows): the SQL
        /// is the ALERT'S OWN query (Config/alert-definitions.json) with the database (and for a data file, the file's
        /// logical name) projected beside the alert's own value expression. For <see cref="WorstDatabaseShape.SpaceLoop"/>:
        /// same per-database loop, same dynamic FROM/WHERE, the same once-per-folder volume read (K9, Form F:
        /// <see cref="VolumeStatsSql.CursorFolderVolumesCte"/> over the <c>pn</c> column, joined back with the shared
        /// <see cref="VolumeStatsSql.CursorFolderVolumesJoin"/>, a LEFT HASH JOIN, as the alert body holds it: gate A3
        /// finding F1, ruling A3-2-R1b; VolumeStatsPerFolderCensusTests, A3FixSqlTests.F1_every_text_that_joins_filevols_holds_the_shared_hashed_join),
        /// same <c>f.ft</c> filter, grouped per database
        /// (log) or per file (data), worst first. For <see cref="WorstDatabaseShape.Flat"/> (I3, lane
        /// backup-overdue-alerts-measure-oldest-backup): same FROM, joins, ON terms, WHERE and GROUP BY, the alert's own
        /// <c>value</c>, plus <c>d.name AS database_name</c> and <c>COUNT(b.backup_finish_date) AS n</c> (n = 0 is a
        /// database with no backup on record, which reads "never"), ordered <c>value DESC, d.name</c>. The shipped THROW
        /// preamble is left out: the alert has already measured. Census: WorstDatabaseResolverSqlCensusTests (ScriptDom
        /// over both texts; TheResolverMeasuresWhatTheAlertMeasures for SpaceLoop, TheBackupResolverIsTheAlertsOwnQuery
        /// for Flat), so a change to the alert's query that is not made here too turns it red.
        /// <para>How the rows read: <c>Unit</c> is the row's unit word ("percent", "hours", "minutes"); <c>MeasureFormat</c>
        /// its measure format, invariant culture ("0.0" space, "0" backup); <c>HasCount</c> says the SQL projects <c>n</c>
        /// right after <c>value</c>; <c>NeverReason</c> is the reason of a row whose <c>n</c> is 0 (its measure reads
        /// "never", no unit).</para>
        /// </summary>
        internal sealed record WorstDatabaseSpec(string AlertId, string Sql, bool PerFile, string Head,
            WorstDatabaseShape Shape, string Unit, string MeasureFormat, bool HasCount, string? NeverReason);

        /// <summary>One reading: one database (log space, backups) or one data file, and the alert's own value for it
        /// (<c>Percent</c> keeps its name for the space alerts; for a backup alert it holds hours or minutes).
        /// <c>Count</c> is the backup alerts' <c>n</c>, null for space.</summary>
        internal sealed record SpaceReading(string Database, string? File, double Percent, int? Count = null);

        internal const string LogSpaceWorstSql = @"
SET NOCOUNT ON;
DECLARE @f TABLE(dbid INT, fileid INT, dsid INT, used BIGINT, sz BIGINT, mx INT, gr INT, ft TINYINT, pn NVARCHAR(260));
DECLARE @d SYSNAME, @s NVARCHAR(MAX);
DECLARE c CURSOR LOCAL FAST_FORWARD FOR SELECT name FROM sys.databases WHERE state = 0 AND HAS_DBACCESS(name) = 1;
OPEN c;
FETCH NEXT FROM c INTO @d;
WHILE @@FETCH_STATUS = 0
BEGIN
    SET @s = N'USE ' + QUOTENAME(@d) + N'; SELECT DB_ID(), file_id, data_space_id, CAST(FILEPROPERTY(name, ''SpaceUsed'') AS BIGINT), CAST(size AS BIGINT), max_size, growth, type, physical_name FROM sys.database_files WHERE type IN (0,1) AND FILEPROPERTY(name, ''SpaceUsed'') IS NOT NULL;';
    BEGIN TRY INSERT INTO @f EXEC sys.sp_executesql @s; END TRY BEGIN CATCH END CATCH;
    FETCH NEXT FROM c INTO @d;
END
CLOSE c;
DEALLOCATE c;
WITH " + VolumeStatsSql.CursorFolderVolumesCte + @"
SELECT DB_NAME(f.dbid) AS database_name,
       MAX(CAST(f.used AS FLOAT) * 100.0 / NULLIF(CASE WHEN f.gr = 0 THEN CAST(f.sz AS FLOAT) WHEN f.mx = -1 THEN CAST(f.sz AS FLOAT) + ISNULL(v.available_bytes, 0) / 8192.0 WHEN CAST(f.mx AS FLOAT) < CAST(f.sz AS FLOAT) + ISNULL(v.available_bytes, 0) / 8192.0 THEN CAST(f.mx AS FLOAT) ELSE CAST(f.sz AS FLOAT) + ISNULL(v.available_bytes, 0) / 8192.0 END, 0)) AS value
" + VolumeStatsSql.CursorFolderVolumesJoin + @"
WHERE f.ft = 1
GROUP BY f.dbid
ORDER BY value DESC, database_name;";

        internal const string DataSpaceWorstSql = @"
SET NOCOUNT ON;
DECLARE @f TABLE(dbid INT, fileid INT, dsid INT, used BIGINT, sz BIGINT, mx INT, gr INT, ft TINYINT, pn NVARCHAR(260), name SYSNAME);
DECLARE @d SYSNAME, @s NVARCHAR(MAX);
DECLARE c CURSOR LOCAL FAST_FORWARD FOR SELECT name FROM sys.databases WHERE state = 0 AND HAS_DBACCESS(name) = 1;
OPEN c;
FETCH NEXT FROM c INTO @d;
WHILE @@FETCH_STATUS = 0
BEGIN
    SET @s = N'USE ' + QUOTENAME(@d) + N'; SELECT DB_ID(), file_id, data_space_id, CAST(FILEPROPERTY(name, ''SpaceUsed'') AS BIGINT), CAST(size AS BIGINT), max_size, growth, type, physical_name, name FROM sys.database_files WHERE type IN (0,1) AND FILEPROPERTY(name, ''SpaceUsed'') IS NOT NULL;';
    BEGIN TRY INSERT INTO @f EXEC sys.sp_executesql @s; END TRY BEGIN CATCH END CATCH;
    FETCH NEXT FROM c INTO @d;
END
CLOSE c;
DEALLOCATE c;
WITH " + VolumeStatsSql.CursorFolderVolumesCte + @"
SELECT DB_NAME(f.dbid) AS database_name, MAX(f.name) AS file_name,
       MAX(CAST(f.used AS FLOAT) * 100.0 / NULLIF(CASE WHEN f.gr = 0 THEN CAST(f.sz AS FLOAT) WHEN f.mx = -1 THEN CAST(f.sz AS FLOAT) + ISNULL(v.available_bytes, 0) / 8192.0 WHEN CAST(f.mx AS FLOAT) < CAST(f.sz AS FLOAT) + ISNULL(v.available_bytes, 0) / 8192.0 THEN CAST(f.mx AS FLOAT) ELSE CAST(f.sz AS FLOAT) + ISNULL(v.available_bytes, 0) / 8192.0 END, 0)) AS value
" + VolumeStatsSql.CursorFolderVolumesJoin + @"
WHERE f.ft = 0
GROUP BY f.dbid, f.fileid
ORDER BY value DESC, database_name, file_name;";

        // The three backup alerts' own queries (I3), each with the per-database value of I1: the time since the NEWEST
        // qualifying backup, never MAX(DATEDIFF(...)) (the age of the OLDEST retained row). Census of I1:
        // OverdueAlertAgesNewestEventCensusTests, which reads the shipped alert queries; these are held to them by
        // WorstDatabaseResolverSqlCensusTests.TheBackupResolverIsTheAlertsOwnQuery.
        internal const string BackupFullWorstSql = @"
SET NOCOUNT ON;
SELECT d.name AS database_name, ISNULL(DATEDIFF(HOUR, MAX(b.backup_finish_date), GETDATE()), 9999) AS value, COUNT(b.backup_finish_date) AS n
FROM sys.databases d LEFT JOIN msdb.dbo.backupset b ON d.name = b.database_name AND b.type = 'D'
WHERE d.database_id > 4 AND d.state = 0
GROUP BY d.name
ORDER BY value DESC, d.name;";

        internal const string BackupDiffWorstSql = @"
SET NOCOUNT ON;
SELECT d.name AS database_name, ISNULL(DATEDIFF(HOUR, MAX(b.backup_finish_date), GETDATE()), 9999) AS value, COUNT(b.backup_finish_date) AS n
FROM sys.databases d LEFT JOIN msdb.dbo.backupset b ON d.name = b.database_name AND b.type IN ('I', 'D')
WHERE d.database_id > 4 AND d.state = 0 AND d.recovery_model_desc <> 'SIMPLE'
GROUP BY d.name
ORDER BY value DESC, d.name;";

        internal const string BackupLogWorstSql = @"
SET NOCOUNT ON;
SELECT d.name AS database_name, ISNULL(DATEDIFF(MINUTE, MAX(b.backup_finish_date), GETDATE()), 99999) AS value, COUNT(b.backup_finish_date) AS n
FROM sys.databases d LEFT JOIN msdb.dbo.backupset b ON d.name = b.database_name AND b.type = 'L'
WHERE d.database_id > 4 AND d.state = 0 AND d.recovery_model_desc <> 'SIMPLE'
GROUP BY d.name
ORDER BY value DESC, d.name;";

        /// <summary>The worst-database resolvers, keyed by alert id. Consumers: <see cref="ResolveWorstDatabaseAsync"/>,
        /// WorstDatabaseResolverSqlCensusTests, WorstSpaceRowsTests, WorstDatabaseRowsTests, AlertSubjectSpaceLiveTests and
        /// BackupOverdueLiveTests.</summary>
        internal static readonly IReadOnlyDictionary<string, WorstDatabaseSpec> WorstDatabaseSpecs =
            new Dictionary<string, WorstDatabaseSpec>(StringComparer.OrdinalIgnoreCase)
            {
                ["log_space_full"] = new("log_space_full", LogSpaceWorstSql, PerFile: false, Head: "Worst databases: ",
                    WorstDatabaseShape.SpaceLoop, AlertSubject.PercentUnit, "0.0", HasCount: false, NeverReason: null),
                ["database_space_full"] = new("database_space_full", DataSpaceWorstSql, PerFile: true, Head: "Fullest data files: ",
                    WorstDatabaseShape.SpaceLoop, AlertSubject.PercentUnit, "0.0", HasCount: false, NeverReason: null),
                ["backup_full_overdue"] = new("backup_full_overdue", BackupFullWorstSql, PerFile: false, Head: "Worst databases: ",
                    WorstDatabaseShape.Flat, "hours", "0", HasCount: true, NeverReason: "no backup on record"),
                ["backup_diff_overdue"] = new("backup_diff_overdue", BackupDiffWorstSql, PerFile: false, Head: "Worst databases: ",
                    WorstDatabaseShape.Flat, "hours", "0", HasCount: true, NeverReason: "no backup on record"),
                ["backup_log_overdue"] = new("backup_log_overdue", BackupLogWorstSql, PerFile: false, Head: "Worst databases: ",
                    WorstDatabaseShape.Flat, "minutes", "0", HasCount: true, NeverReason: "no log backup on record"),
            };

        /// <summary>Reads one worst-database alert's per-database (or per-file) readings with the resolver's own SQL. NULL
        /// readings (a file with no ceiling) are skipped, as the alert's MAX skips them. With <see cref="WorstDatabaseSpec.HasCount"/>
        /// the column after <c>value</c> is <c>n</c>.</summary>
        internal async Task<IReadOnlyList<SpaceReading>> ReadSpaceAsync(WorstDatabaseSpec spec, ServerConnection connection, string serverName, CancellationToken ct)
        {
            var connStr = connection.GetConnectionString(serverName, "master");
            var readings = new List<SpaceReading>();
            var (conn, pooled) = await _rent(connStr, ct);
            try
            {
                using var cmd = new SqlCommand(SqlSessionSafety.DefaultPrefix + spec.Sql, (SqlConnection)conn) { CommandTimeout = 3 };
                using var rdr = await cmd.ExecuteReaderAsync(ct);
                var valueOrdinal = spec.PerFile ? 2 : 1;
                var countOrdinal = valueOrdinal + 1;
                while (await rdr.ReadAsync(ct))
                {
                    if (rdr.IsDBNull(0) || rdr.IsDBNull(valueOrdinal)) continue;
                    int? count = spec.HasCount && !rdr.IsDBNull(countOrdinal)
                        ? Convert.ToInt32(rdr.GetValue(countOrdinal), CultureInfo.InvariantCulture) : null;
                    readings.Add(new SpaceReading(rdr.GetString(0), spec.PerFile && !rdr.IsDBNull(1) ? rdr.GetString(1) : null,
                        Convert.ToDouble(rdr.GetValue(valueOrdinal), CultureInfo.InvariantCulture), count));
                }
            }
            finally { _return(conn, connStr, pooled); }
            return readings;
        }

        private async Task<AlertSubject?> ResolveWorstDatabaseAsync(AlertDefinition alert, ServerConnection connection, string serverName, CancellationToken ct)
        {
            if (!WorstDatabaseSpecs.TryGetValue(alert.Id, out var spec)) return null;
            var readings = await ReadSpaceAsync(spec, connection, serverName, ct);
            return WorstSpaceSubject(spec, readings, alert.Thresholds?.Warning);
        }

        /// <summary>
        /// THE ONE ROW BUILDER of all five worst-database resolvers. Every row the alert would name, UNCAPPED, worst first
        /// (ties by label, ordinal ignore case): the readings whose value is above the alert's warning threshold (every
        /// one of these alerts' operator is <c>greater_than</c>), else the single worst. Kind <c>database</c> (log space,
        /// backups) or <c>file</c> (data: Database = the database, Object = the logical file name); measure in the spec's
        /// <see cref="WorstDatabaseSpec.MeasureFormat"/>, invariant culture; the spec's <see cref="WorstDatabaseSpec.Unit"/>.
        /// A backup reading whose <see cref="SpaceReading.Count"/> is 0 has no backup on record: its measure is "never",
        /// no unit, and its reason the spec's <see cref="WorstDatabaseSpec.NeverReason"/> (guard: WorstDatabaseRowsTests).
        /// Space output is byte-identical to the pre-lane builder (WorstSpaceRowsTests, AlertSubjectRowsTests).
        /// </summary>
        internal static IReadOnlyList<FindingObject> WorstSpaceRows(WorstDatabaseSpec spec, IReadOnlyList<SpaceReading> readings, double? warning)
        {
            var valid = readings.Where(r => !string.IsNullOrWhiteSpace(r.Database) && !double.IsNaN(r.Percent)
                                            && (!spec.PerFile || !string.IsNullOrWhiteSpace(r.File))).ToList();
            if (valid.Count == 0) return Array.Empty<FindingObject>();
            string Label(SpaceReading r) => spec.PerFile ? r.Database + "." + r.File : r.Database;
            var ordered = valid.OrderByDescending(r => r.Percent).ThenBy(Label, StringComparer.OrdinalIgnoreCase).ToList();
            var over = warning.HasValue ? ordered.Where(r => r.Percent > warning.Value).ToList() : ordered;
            var reason = warning.HasValue ? "above the alert's warning threshold" : "worst reading";
            if (over.Count == 0) { over = ordered.Take(1).ToList(); reason = "worst reading"; }
            var kind = AlertSubjectCatalogue.ContractKind(spec.PerFile ? AlertSubjectKind.File : AlertSubjectKind.Database);
            return over.Select(r => r.Count == 0 && spec.NeverReason is { } never
                ? new FindingObject(r.Database, "", spec.PerFile ? r.File! : "", kind, "never", null, never)
                : new FindingObject(r.Database, "", spec.PerFile ? r.File! : "", kind,
                    r.Percent.ToString(spec.MeasureFormat, CultureInfo.InvariantCulture), spec.Unit, reason)).ToList();
        }

        /// <summary>The worst-database alert's subject: the first <see cref="OffenderContract.MaxOffenders"/> of
        /// <see cref="WorstSpaceRows"/>, Total = all of them, or null when nothing was read.</summary>
        internal static AlertSubject? WorstSpaceSubject(WorstDatabaseSpec spec, IReadOnlyList<SpaceReading> readings, double? warning)
        {
            var rows = WorstSpaceRows(spec, readings, warning);
            return rows.Count == 0 ? null
                : new AlertSubject(rows.Take(OffenderContract.MaxOffenders).ToList(), rows.Count, spec.Head, null, null, AlertSubjectListing.LabelAndMeasure);
        }

        // ── Text ────────────────────────────────────────────────────────────────────────────────────────────────

        /// <summary>The three-argument form: the count of "+N more" is the item count.</summary>
        internal static string WorstList(string head, IReadOnlyList<string> items, string? tail) => WorstList(head, items, tail, items.Count);

        /// <summary>
        /// THE ONE COMPOSER of a subject sentence (<see cref="AlertSubject.Sentence"/> calls it and nothing else makes
        /// one): head + the worst <see cref="WorstShown"/> items (", "-separated) + "; +N more" + tail, never longer than
        /// <see cref="MaxSentenceChars"/>: items are dropped whole (never cut mid-name) and counted in "+N more" until
        /// the sentence fits. N counts from <paramref name="total"/>, the number of objects found, which can exceed the
        /// items passed (a subject carries at most <see cref="OffenderContract.MaxOffenders"/> rows). The tail (the
        /// sessions of a deadlock) is kept whole.
        /// </summary>
        internal static string WorstList(string head, IReadOnlyList<string> items, string? tail, int total)
        {
            tail ??= "";
            for (var shown = Math.Min(WorstShown, items.Count); shown >= 1; shown--)
            {
                var more = total - shown;
                var text = head + string.Join(", ", items.Take(shown))
                         + (more > 0 ? "; +" + more.ToString(CultureInfo.InvariantCulture) + " more" : "") + tail;
                if (text.Length <= MaxSentenceChars) return text;
            }
            return Cap(head + items[0] + (total > 1 ? "; +" + (total - 1).ToString(CultureInfo.InvariantCulture) + " more" : "") + tail);
        }

        /// <summary>The last-resort cap: a sentence over <see cref="MaxSentenceChars"/> is cut and ends "...".</summary>
        internal static string Cap(string sentence)
        {
            var s = sentence.Trim();
            return s.Length <= MaxSentenceChars ? s : s.Substring(0, MaxSentenceChars - 3).TrimEnd() + "...";
        }
    }
}
