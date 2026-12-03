/* In the name of God, the Merciful, the Compassionate */

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using SQLTriage.Data;
using SQLTriage.Data.Models;
using SQLTriage.Data.Services;
using SQLTriage.Data.Services.QueryContext;

namespace SQLTriage.Components.Shared
{
    /// <summary>
    /// Every word, number, date and time the session card shows (lane live-sessions-timeline-bubbles, step 3, 4.3 and 4.4;
    /// meta evidence/live-sessions-timeline-2026-11-19/BRIEF-step3-live-timeline-bubbles.md with critic rulings F4, F5, F8,
    /// F12, S2, S3, S11, S15, C3-H2, C3-L2, C3-L3, C3-M3, C3-M6). Pure: no service, no clock, no I/O. LiveSessionCard.razor
    /// renders only the strings this returns (S15).
    ///
    /// <para>INVARIANTS. (1) Invariant culture everywhere: every public method returns the same strings under de-DE as under
    /// InvariantCulture (LiveLaneGeometryTests' de-DE enumeration, BB17 as the small-build gate restated it). (2) ONE writer
    /// per reading: <see cref="Rate"/> and <see cref="Wait"/> are the only writers of a row's rate and wait (the page's
    /// session table, the bubble titles and this card, C3-M3); <see cref="Statement"/> is the one statement writer (C3-L2);
    /// every cost goes through <see cref="LiveSampleMath.CostMsText"/> (C3-M6). (3) No new Query Store wording (C3-H2, as
    /// amended by gate round 1 rulings R2 and R5): <see cref="TrendState"/> returns <see cref="QueryContextText"/>'s
    /// sentences, and the card adds only <see cref="NoStatementToLookUp"/>, <see cref="NoStatementWhenOpened"/>,
    /// <see cref="SevenDaysServerTime"/> and <see cref="PlanLineLegend"/>; LiveCardTests proves it by reflection over
    /// QueryContextText's public constants.</para>
    /// </summary>
    public static class LiveCardText
    {
        /// <summary>C3-H2: the Query Store wording the card adds for rows Q3r, Q15r: no database id or no query hash.</summary>
        public const string NoStatementToLookUp = "not read: no statement to look up";
        /// <summary>Gate round 1 ruling R2 (row Q7r-b): the card opened on a session with no statement, which runs one now.</summary>
        public const string NoStatementWhenOpened = "not read: the session ran no statement when the card opened";
        /// <summary>Gate round 1 ruling R5: the trend heading's window words (the hour titles are in the server's time, O5).</summary>
        public const string SevenDaysServerTime = "last 7 days, server time";
        /// <summary>Gate round 1 ruling R5: the legend of the trend's plan-change lines.</summary>
        public const string PlanLineLegend = "a line marks an hour in which a new plan first ran";
        /// <summary>Gate round 1 ruling R8 (row P7r-empty): an idle holder whose last batch has no cached plan.</summary>
        public const string NoCachedPlanForLastBatch = "no cached plan for its last batch";

        /// <summary>Rows S2 and H1: the session has no row in that sample.</summary>
        public const string NotWorking = "not working in this sample";
        /// <summary>Row H1: a break between samples (the lanes' "not read").</summary>
        public const string Gap = "gap: not read";
        /// <summary>The ring holds no sample yet.</summary>
        public const string NotInRing = "no samples in memory yet";
        /// <summary>Row P8r: a button for a session absent from the shown sample.</summary>
        public const string NotInSample = "not in this sample";
        /// <summary>Row P9r: Full query for a row with no statement key.</summary>
        public const string NoStatementHandle = "no statement handle";
        /// <summary>Row P9r: no request and no last batch, or neither part found anything to read.</summary>
        public const string NoPlanAvailable = "no plan available";
        /// <summary>Row P4r: a part of the card batch was refused (status 2).</summary>
        public const string NotAvailablePermission = "not available (permission)";
        /// <summary>Row P5r: the statement handle is no longer in the server's cache.</summary>
        public const string NoLongerCached = "no longer cached on the server";
        /// <summary>Row P3r: neither the running request nor the cache held a plan for the statement.</summary>
        public const string NoPlanCachedNow = "no plan cached for this statement now";
        /// <summary>Row P7r (F8): an idle holder's plans.</summary>
        public const string IdlePlansLabel = "plans of the last batch's statements, from cache: not necessarily what ran";
        /// <summary>Row P1r: the running request's statement plan.</summary>
        public const string LivePlanLabel = "the running statement's plan, read now";
        /// <summary>4.3 Pinned: the card reads the pinned sample, the buttons read the server now.</summary>
        public const string PinnedNote = "Pinned: the card shows the pinned sample. Full query and Plan read the server now: the request may have finished since.";
        /// <summary>F4: the button that reads Query Store once for a statement that changed while the card was open.</summary>
        public const string LookUpThisStatement = "Look up this statement";
        /// <summary>F12: the shared reader measures no server CPU of its own.</summary>
        public const string ReadCpuNotMeasured = "server CPU of this read not measured";
        /// <summary>4.3: no sample is on show.</summary>
        public const string NoSampleYet = "no sample yet";

        private static readonly CultureInfo Inv = CultureInfo.InvariantCulture;

        /// <summary>Row S3: the session has no row and the sample dropped rows (it may have been one of them).</summary>
        public static string NotKept(int dropped) => "not kept: this sample dropped " + dropped.ToString("N0", Inv) + " rows";

        /// <summary>
        /// C3-M3: THE writer of a row's rate (CPU ms or reads a second): "no rate yet" when none may be shown (R2, R5, first
        /// sight), "at least " for a floor (R3, R4); one decimal under 10, whole numbers with a group comma above.
        /// </summary>
        public static string Rate(float? value, bool floor, string unit)
        {
            if (value is not { } v || float.IsNaN(v)) return LiveBubbleLayout.NoRateYet;
            var n = v < 10 ? v.ToString("0.#", Inv) : Math.Round(v).ToString("N0", Inv);
            return (floor ? "at least " : "") + n + (unit ?? "");
        }

        /// <summary>C3-M3: THE writer of a row's wait: "" when there is none, else the wait type and its time.</summary>
        public static string Wait(string? waitType, long waitMs) =>
            waitType == null ? "" : waitType + " " + waitMs.ToString("N0", Inv) + " ms";

        /// <summary>C3-L3: a duration in ms, s or min (QueryContextText.FormatMs's steps, invariant; FormatMs is not used on the card).</summary>
        public static string Duration(double ms)
        {
            if (double.IsNaN(ms) || ms < 0) ms = 0;
            return ms >= 60_000 ? (ms / 60_000).ToString("N1", Inv) + " min"
                : ms >= 1_000 ? (ms / 1_000).ToString("N1", Inv) + " s"
                : ms.ToString("N0", Inv) + " ms";
        }

        /// <summary>A clock time as HH:mm:ss (24-hour, invariant); "" for none.</summary>
        public static string ClockTime(DateTime? t) => t is { } v ? v.ToString("HH':'mm':'ss", Inv) : "";

        /// <summary>
        /// C3-L2: THE statement writer (the session table's cell and its title, and the card): "last batch: " for a session with
        /// no request; the cached text, or "text not read yet"; "last batch: not available (permission)" when the connections
        /// read was refused (row T17); "" when the row has no statement key.
        /// </summary>
        public static string Statement(LiveSessionRow row, LiveSample sample, string? text)
        {
            if (row == null) throw new ArgumentNullException(nameof(row));
            if (sample == null) throw new ArgumentNullException(nameof(sample));
            if (row.Statement is not { } key)
                return row.Request == null && sample.ConnectionsStatus == LiveReadStatus.Failed ? "last batch: " + NotAvailablePermission : "";
            return (key.IsMostRecentBatch ? "last batch: " : "") + (text ?? "text not read yet");
        }

        /// <summary>Rows H1, H2: the history strip's one line.</summary>
        public static string HistorySummary(int working, int samples, float? peakCpuMsPerSecond) =>
            "Last 15 minutes, from memory: working in " + working.ToString("N0", Inv) + " of " + samples.ToString("N0", Inv)
            + " samples" + (peakCpuMsPerSecond is { } p ? ", CPU up to " + Rate(p, false, " ms a second") : "");

        /// <summary>
        /// C3-H2 (F5, S3): the card's Query Store state, as sentences: <see cref="NoStatementToLookUp"/> when nothing was asked
        /// (null database: Q3r, Q15r); else <see cref="QueryContextText.QsStateSentence"/> for a state that is not read
        /// (Q2r, Q4r, Q5r, Q8r to Q11r, Q13r) and for ReadOnly (Q12r, drawn); <see cref="QueryContextText.QsNoHistorySentence"/>
        /// for no history; <see cref="QueryContextText.TrendTruncated"/> when the reader hit its cap (Q14r). Every sentence
        /// is QueryContextText's or the one card constant.
        /// </summary>
        public static IReadOnlyList<string> TrendState(QueryStoreDatabaseTrend? db, QueryStoreQueryTrend? q)
        {
            if (db == null) return new[] { NoStatementToLookUp };
            if (!db.IsRead) return new[] { QueryContextText.QsStateSentence(db) };
            var notes = new List<string>();
            if (db.State == QueryStoreDbState.ReadOnly) notes.Add(QueryContextText.QsStateSentence(db));
            if (q == null || q.NoHistory) notes.Add(QueryContextText.QsNoHistorySentence(db.CaptureMode));
            else if (db.Truncated) notes.Add(QueryContextText.TrendTruncated);
            return notes;
        }

        /// <summary>
        /// 4.3: the card's who, now, statement and buttons for <paramref name="key"/> in <paramref name="shown"/> (the pinned
        /// sample or the live one). Who comes from the shown row, else the newest ring row of that session. Rows S1 to S4, P8r,
        /// P9r.
        /// </summary>
        public static LiveCardShape Build(LiveSample? shown, IReadOnlyList<LiveSample> ring, LiveSessionKey key, string? statementText, bool pinned)
        {
            if (ring == null) throw new ArgumentNullException(nameof(ring));
            if (key == null) throw new ArgumentNullException(nameof(key));
            static bool Is(LiveSessionRow r, LiveSessionKey k) => r.Session.SessionId == k.SessionId && r.Session.LoginTime == k.LoginTime;
            var row = shown?.Rows.FirstOrDefault(r => Is(r, key));
            var known = row ?? ring.Reverse().SelectMany(s => s.Rows).FirstOrDefault(r => Is(r, key));

            var who = new List<LiveCardRow>
            {
                new("Session", key.SessionId.ToString(Inv)),
                new("Login", known?.Session.LoginName ?? ""),
                new("Host", known?.Session.HostName ?? ""),
                new("Program", known?.Session.ProgramName ?? ""),
                new("Database", known?.DatabaseName ?? ""),
                new("Logged in", key.LoginTime.ToString("yyyy'-'MM'-'dd' 'HH':'mm':'ss", Inv)),
            };

            var now = new List<LiveCardRow>();
            string note;
            if (shown == null) note = NoSampleYet;
            else if (row == null) note = shown.RowsDropped > 0 ? NotKept(shown.RowsDropped) : NotWorking;
            else
            {
                note = "";
                now.Add(new("State", SessionWaitBands.Label(row)));
                now.Add(new("Wait", Wait(row.WaitType, row.WaitTimeMs)));
                now.Add(new("Blocked by", row.Blocker is { } b ? "session " + b.ToString(Inv) : "none"));
                now.Add(new("Blocks", row.ChainCount > 0 ? BlockingChainCount.Sessions(row.ChainCount, row.DirectCount) : "none"));
                now.Add(new("CPU a second", Rate(row.CpuMsPerSecond, row.RateIsFloor, " ms")));
                now.Add(new("Reads a second", Rate(row.ReadsPerSecond, row.RateIsFloor, "")));
                now.Add(new("Request running for", row.Request is { } rq && shown.ServerLocal is { } sl
                    ? Duration(Math.Max(0, (sl - rq.StartTime).TotalMilliseconds)) : "no request"));
                now.Add(new("Open transactions", row.OpenTransactionCount.ToString("N0", Inv)));
                if (row.Request is { } r2 && r2.QueryHash != null) now.Add(new("Query hash", r2.QueryHashText));
            }

            var statement = row != null && shown != null ? Statement(row, shown, statementText) : "";
            var textAsk = row == null ? null : LiveCardAsk.For(row, LiveCardPart.FullText);
            var planAsk = row == null ? null : LiveCardAsk.For(row, LiveCardPart.Plan);
            return new LiveCardShape(
                "Session " + key.SessionId.ToString(Inv) + (known != null ? " (" + known.Session.ProgramName + ")" : ""),
                who, now, note, statement,
                textAsk != null, row == null ? NotInSample : textAsk == null ? NoStatementHandle : "",
                planAsk != null, row == null ? NotInSample : planAsk == null ? NoPlanAvailable : "",
                pinned ? PinnedNote : "", row != null);
        }

        /// <summary>Rows P4r, P5r, C1: the Full query result: its status words, the text (whole, B4: memory only) and its cost.</summary>
        public static LiveCardReadShape TextResult(LiveCardResult? result)
        {
            if (result == null) return new LiveCardReadShape("", "", "");
            var cost = ReadNow(result);
            return result.Live switch
            {
                LiveReadStatus.Failed => new LiveCardReadShape(NotAvailablePermission, "", cost),
                LiveReadStatus.NotAsked => new LiveCardReadShape(NoStatementHandle, "", cost),
                _ => result.Text == null ? new LiveCardReadShape(NoLongerCached, "", cost) : new LiveCardReadShape("", result.Text, cost),
            };
        }

        /// <summary>
        /// Rows P1r to P4r, P7r, P9r, C1 (S2): the Plan result: one line per plan (a single plan opens directly in the
        /// viewer), its label, the status words when none was found, and the read's cost. Gate round 1: P2r-b (R1: the
        /// cached plan's label never says the request has ended; it may still run at a later statement); P9r (R8: no
        /// statement handle, so the cached part was not asked: <see cref="NoPlanAvailable"/>); P7r-empty (R8).
        /// </summary>
        public static LiveCardPlansShape PlanResult(LiveCardResult? result, bool idleHolder)
        {
            if (result == null) return new LiveCardPlansShape("", "", Array.Empty<LiveCardPlanLine>(), "");
            var cost = ReadNow(result);
            var plans = result.Plans ?? Array.Empty<LiveCardPlan>();
            if (plans.Count == 0)
            {
                var status = result.Live == LiveReadStatus.Failed || result.Cached == LiveReadStatus.Failed ? NotAvailablePermission
                    : result.Cached == LiveReadStatus.NotAsked ? NoPlanAvailable
                    : idleHolder ? NoCachedPlanForLastBatch
                    : NoPlanCachedNow;
                return new LiveCardPlansShape(status, "", Array.Empty<LiveCardPlanLine>(), cost);
            }
            string label;
            if (plans.Any(p => p.Part == 1)) label = LivePlanLabel;
            else if (plans.Any(p => p.Part == 3)) label = TopQueryPlanLabel;
            else if (idleHolder) label = IdlePlansLabel;
            else label = "cached plan for this statement, last run " + ClockTime(plans[0].LastRun)
                         + ": it may not be the plan that ran";
            var lines = plans.Select((p, i) => new LiveCardPlanLine(i,
                "statement at offset " + p.StartOffset.ToString(Inv) + (p.LastRun is { } lr ? ", last run " + ClockTime(lr) : ""))).ToList();
            // T3-R8 (K14): an idle holder's list that reached the read's TOP may not be the whole batch, and says so.
            var atCap = idleHolder && plans.Count(p => p.Part == 2) >= LiveSessionSampler.CardPlanStatementCap;
            return new LiveCardPlansShape("", label, lines, cost) { CapNote = atCap ? IdlePlansCapNote : "" };
        }

        /// <summary>
        /// Ruling T3-R8 (K14, F8): the card's words when an idle holder's plan list holds
        /// <see cref="LiveSessionSampler.CardPlanStatementCap"/> rows, the most the read returns. The number here is that
        /// cap (A2Tail3SiteTests holds the two together).
        /// </summary>
        public const string IdlePlansCapNote = "first 20 statements shown; the batch may hold more";

        /// <summary>B3, C1: "read now at hh:mm:ss server time: N ms CPU" ("not measured" when the own-cost row was missing).</summary>
        private static string ReadNow(LiveCardResult r) =>
            "read now" + (r.ServerNow is { } t ? " at " + ClockTime(t) + " server time" : "") + ": "
            + LiveSampleMath.CostMsText(r.Cost?.CpuMs) + " CPU";

        /// <summary>
        /// 4.3 and 4.5 (rows Q1r to Q16r; F4, F12, F13, C3-H2): the Query Store part of the card. <paramref name="reading"/>:
        /// QueryContextText.TrendLoading. No result: <see cref="NoStatementToLookUp"/>. A database read with history: two
        /// strips (runs per hour and mean duration per hour over the 168 hours) and a mark at each plan change. The read's
        /// elapsed time is shown; its server CPU is "not measured" (F12). <paramref name="earlierHash"/>: the selected
        /// session's statement changed since the read (F4), or it has none now (row Q7r-c): the heading names the earlier
        /// statement. <paramref name="showLookUp"/> (gate round 2 ruling N2, rows Q7r-c and Q7r-d): the page's one bool for the
        /// look-up button, true only when a press would read (the predicate StartTrendRead reads by); the button is never
        /// derived from <paramref name="earlierHash"/>. <paramref name="lookUpAfterNoStatement"/> (gate round 1 ruling R2, row
        /// Q7r-b): no read was made because the session ran no statement when the card opened, and its shown row now has a
        /// query hash and a database id: <see cref="NoStatementWhenOpened"/> and the look-up button. Ruling R5: the heading
        /// carries <see cref="SevenDaysServerTime"/> and the hour titles are in the server's time, each UTC hour plus
        /// <paramref name="serverOffset"/> (the newest sample's ServerLocal less ServerUtc; UTC, so labelled, when unknown).
        /// Ruling R7 (row Q8r): no read-cost line when the reader decided the database without a command.
        /// </summary>
        public static LiveCardTrendShape Trend(QueryStoreTrendResult? result, int dbId, string queryHash, double? elapsedMs, bool reading, string? earlierHash,
            bool lookUpAfterNoStatement, TimeSpan? serverOffset, bool showLookUp)
        {
            const int stripH = 30, gapH = 10, w = 1000;
            var heading = QueryContextText.SectionTrend + (earlierHash != null ? " for the earlier statement " + earlierHash : "") + ", " + SevenDaysServerTime;
            var viewBox = "0 0 " + w.ToString(Inv) + " " + (2 * stripH + gapH).ToString(Inv);
            var none = Array.Empty<LiveTrendBar>();
            if (reading)
                return new LiveCardTrendShape(heading, new[] { QueryContextText.TrendLoading }, false, viewBox, none, none,
                    Array.Empty<LiveTrendMark>(), "", "", "", "", showLookUp);
            if (result == null)
                return lookUpAfterNoStatement
                    ? new LiveCardTrendShape(heading, new[] { NoStatementWhenOpened }, false, viewBox, none, none,
                        Array.Empty<LiveTrendMark>(), "", "", "", "", true)
                    : new LiveCardTrendShape(heading, TrendState(null, null), false, viewBox, none, none,
                        Array.Empty<LiveTrendMark>(), "", "", "", "", showLookUp);
            var (db, q) = result.For(dbId, queryHash ?? "");
            var notes = TrendState(db, q);
            var commanded = QueryStoreTrendMap.Plan(result.Window, new[] { (dbId, queryHash ?? "") }).Commands.Count > 0;
            var cost = elapsedMs is { } e && commanded ? "read in " + LiveSampleMath.CostMsText(e) + "; " + ReadCpuNotMeasured : "";
            var fromUtc = result.Window.FromUtc.UtcDateTime;
            string HourText(int h) => serverOffset is { } o
                ? (fromUtc.AddHours(h) + o).ToString("yyyy'-'MM'-'dd' 'HH':'mm", Inv) + " server time"
                : fromUtc.AddHours(h).ToString("yyyy'-'MM'-'dd' 'HH':'mm", Inv) + " UTC";
            if (db == null || !db.IsRead || q == null || q.NoHistory)
                return new LiveCardTrendShape(heading, notes, false, viewBox, none, none, Array.Empty<LiveTrendMark>(), "", "", "", cost, showLookUp);

            var window = result.Window;
            var runs = QueryStoreTrendMap.HourlyExecutions(window, q);
            var durations = QueryStoreTrendMap.HourlyMeanDurationMs(window, q);
            double bw = (double)w / QueryStoreTrendWindow.HourCount;
            long maxRuns = runs.Max(x => x ?? 0);
            double maxDur = durations.Max(x => x ?? 0);
            var runBars = new List<LiveTrendBar>();
            var durBars = new List<LiveTrendBar>();
            for (int h = 0; h < QueryStoreTrendWindow.HourCount; h++)
            {
                var hourTitle = HourText(h) + ": ";
                if (runs[h] is { } r && maxRuns > 0)
                {
                    var hh = Math.Max(1, stripH * (double)r / maxRuns);
                    runBars.Add(new LiveTrendBar(CssSvgNum.F(h * bw), CssSvgNum.F(stripH - hh), CssSvgNum.F(Math.Max(MinBarWidth, bw - 0.5)), CssSvgNum.F(hh), hourTitle + r.ToString("N0", Inv) + " runs"));
                }
                if (durations[h] is { } d && maxDur > 0)
                {
                    var hh = Math.Max(1, stripH * d / maxDur);
                    durBars.Add(new LiveTrendBar(CssSvgNum.F(h * bw), CssSvgNum.F(2 * stripH + gapH - hh), CssSvgNum.F(Math.Max(MinBarWidth, bw - 0.5)), CssSvgNum.F(hh), hourTitle + Duration(d) + " mean"));
                }
            }
            var marks = QueryStoreTrendMap.PlanChangeHours(window, q)
                .Select(h => new LiveTrendMark(CssSvgNum.F(h * bw + bw / 2), "a new plan first ran in the hour from " + HourText(h))).ToList();
            return new LiveCardTrendShape(heading, notes, true, viewBox, runBars, durBars, marks,
                "Runs per hour, peak " + maxRuns.ToString("N0", Inv),
                "Mean duration per hour, peak " + Duration(maxDur),
                PlanLineLegend, cost, showLookUp);
        }

        /// <summary>Card render ruling D1 (row Q17r): no trend bar is narrower than this, in the strip's user units.</summary>
        private const double MinBarWidth = 3;

        // ── The busiest-statements panel (lane live-sessions-timeline-bubbles, step 3; brief sections "Top queries" to
        //    "Busiest statements: Adrian's cost ruling"; critic rulings T10, T13, T15, T16, T20, Y-TQ1, Z-TQ1). Every word and
        //    number LiveTopQueries.razor shows comes from here, invariant culture (row TQ-13). ──

        /// <summary>T20: the panel's label (not "Top queries": that is Query drill-down's).</summary>
        public const string TopQueriesHeading = "Busiest statements: last 1 min / 5 min";
        /// <summary>The panel before any press: what a press does (TQ1: nothing is read until then).</summary>
        public const string TopQueriesIntro = "Nothing is read until you press: a press reads the plan cache now and once more when the window ends.";
        /// <summary>Row TQ-12.</summary>
        public const string TopQueriesNoneRan = "no statement ran in this window";
        /// <summary>TQ5, row TQ-8: a column the server does not have, never 0.</summary>
        public const string NotOnThisVersion = "not available on this version";
        /// <summary>Z-TQ1 point 5 and gate ruling Q1 (rows TQ-4, TQ-5, TQ-5b, TQ-5c, TQ-6, TQ-17, TQ-22, TQ-23): the row shows no numbers.</summary>
        public const string TopQueriesNotMeasured = "plans left the cache or recompiled during the window: not measured";
        /// <summary>Y-TQ1 point 3: a plan of this statement was compiled inside the window.</summary>
        public const string TopQueriesCompiledInWindow = "includes a plan compiled during the window";
        /// <summary>
        /// Row TQ-3 (defensive; T15 as Y-TQ1 leaves it: the aggregated read has no last_* columns): compiled before the window,
        /// absent from the first read, so only its runs are counted, as "at least".
        /// </summary>
        public const string TopQueriesAtLeast = "compiled before the window and first seen at its end: only its runs are counted";
        /// <summary>A read failed for a reason other than permission (its exception type is logged, nothing else).</summary>
        public const string TopQueriesReadFailed = "the read failed";
        /// <summary>The probe found no DOP or memory grant columns (SQL Server before 2016 SP-level builds): neither stats const runs.</summary>
        public const string TopQueriesVersionUnsupported = "not available on this version of SQL Server: it has no DOP or memory grant columns in its plan cache statistics";
        /// <summary>T11: the group key, said beside the numbers.</summary>
        public const string TopQueriesGroupNote = "One row per query hash: statements that differ only in their literal values share a row. Query drill-down groups by query hash and database.";
        /// <summary>T11 as Y-TQ1 restates TQ-16: the read leaves out a NULL or zero query hash.</summary>
        public const string TopQueriesNoHashNote = "Statements with no query hash are not counted.";
        /// <summary>
        /// Row TQ-17 (T13), as PROVED by builder-tq3 and the gate on NEW2022 and OLD2017 (the capture and the live acceptance):
        /// an OPTION (RECOMPILE) statement keeps at most one row, whose creation time moves to its last run, so its row reads
        /// "not measured", or, first seen in read B, a single run (gate ruling Q9: the procedure statement that ran 122 times
        /// showed Measured, 1 run).
        /// </summary>
        public const string TopQueriesRecompileNote = "Statements compiled on every run show their last run only: their row reads 'not measured' or a single run.";
        /// <summary>
        /// Build ruling 5 (gate ruling Q2): shown always, because the setting is not read. With it on, a plan's first run
        /// leaves only a stub, which sys.dm_exec_query_stats does not list (the gate's NEW2022 run: 9 runs counted of 10).
        /// </summary>
        public const string TopQueriesAdHocNote = "With 'optimize for ad hoc workloads' on, a statement's first run in the window is not counted.";
        /// <summary>Row TQ-18 (T13).</summary>
        public const string TopQueriesRunningNote = "A statement still running at the end of the window is not counted.";
        /// <summary>T4: a busiest-statements row's plan (card plan mode 3).</summary>
        public const string TopQueryPlanLabel = "the statement's cached plan, read now";

        /// <summary>
        /// Z-TQ1 point 2 (row TQ-20) with build ruling 4 (gate ruling Q2): the question before read A on a big cache (more
        /// than LiveTopQueriesMath.BigCacheEntries entries), or when the count was not read (null, status 0): a press scans the
        /// plan cache three times (read A, read B, the details batch), so the estimate is LiveTopQueriesMath.EstimateReadMs
        /// times LiveTopQueriesMath.ReadsPerPress. A refused count (status 2) never asks (row TQ-25).
        /// </summary>
        public static string TopQueriesConfirm(long? entries) => entries is { } n
            ? "This server holds " + n.ToString("N0", Inv) + " cached plans. This press reads the plan cache three times: about "
              + Duration(LiveTopQueriesMath.EstimateReadMs(n) * LiveTopQueriesMath.ReadsPerPress) + " of server CPU in all. Read anyway?"
            : "The plan cache size could not be read. This press reads the plan cache three times: up to about "
              + Duration(LiveTopQueriesMath.EstimateReadMs(LiveTopQueriesMath.BelievedEntryLimit) * LiveTopQueriesMath.ReadsPerPress) + " of server CPU in all. Read anyway?";

        /// <summary>Gate ruling Q10: "1 statement", "2 statements" (a count note's subject, invariant culture).</summary>
        private static string Statements(int n, string kind = "statement") => n.ToString("N0", Inv) + " " + kind + (n == 1 ? "" : "s");

        /// <summary>
        /// The panel's words for the page's state <paramref name="view"/> (null: idle) with the rows ordered by
        /// <paramref name="sort"/> (LiveTopQueriesMath.Order, at most LiveTopQueriesMath.ShownMax): the status (the countdown
        /// "reading again at hh:mm:ss server time", the window's real length), the confirm question, one line per row (every
        /// number per run or a window total, labelled; a column the server lacks "not available on this version"; a NotMeasured
        /// row no number), the notes that say what was left out and why, and every read's cost (TQ3).
        /// </summary>
        public static LiveTopQueriesShape TopQueries(LiveTopQueriesView? view, LiveTopSort sort)
        {
            var sorts = Enum.GetValues<LiveTopSort>().Select(s => new LiveTopSortButton(s, SortLabel(s), s == sort)).ToList();
            var columns = new[]
            {
                "Statement", "Database", "Runs", "CPU", "CPU a run", "Duration a run", "Reads a run", "Writes a run", "DOP a run",
                "Largest DOP since compiled", "Memory grant a run", "Used grant a run", "Largest used grant since compiled", "Spills", "Plans", "Note",
            };
            var none = Array.Empty<LiveTopQueryLine>();
            var noText = Array.Empty<string>();
            if (view == null)
                return new LiveTopQueriesShape(TopQueriesHeading, TopQueriesIntro, false, false, "", sorts, columns, none, noText, noText, "");
            var costs = TopQueriesCosts(view);
            switch (view.Phase)
            {
                case LiveTopPhase.Probing:
                    return new LiveTopQueriesShape(TopQueriesHeading, "reading the plan cache size", true, false, "", sorts, columns, none, noText, costs, "");
                case LiveTopPhase.Confirm:
                    return new LiveTopQueriesShape(TopQueriesHeading, "", false, true, TopQueriesConfirm(view.Probe?.PlanEntries), sorts, columns, none, noText, costs, "");
                case LiveTopPhase.ReadingA:
                    return new LiveTopQueriesShape(TopQueriesHeading, "reading the plan cache now", true, false, "", sorts, columns, none, noText, costs, "");
                case LiveTopPhase.Waiting:
                    return new LiveTopQueriesShape(TopQueriesHeading,
                        "reading again at " + ClockTime(view.A?.ServerLocal.AddSeconds(view.WindowSeconds)) + " server time", true, false, "",
                        sorts, columns, none, noText, costs, "");
                case LiveTopPhase.ReadingB:
                    return new LiveTopQueriesShape(TopQueriesHeading, "reading the plan cache again", true, false, "", sorts, columns, none, noText, costs, "");
                case LiveTopPhase.Failed:
                    return new LiveTopQueriesShape(TopQueriesHeading, view.Failure == LiveTopFailure.Permission ? NotAvailablePermission : TopQueriesReadFailed,
                        false, false, "", sorts, columns, none, noText, costs, "");
                case LiveTopPhase.NotOnThisVersion:
                    return new LiveTopQueriesShape(TopQueriesHeading, TopQueriesVersionUnsupported, false, false, "", sorts, columns, none, noText, costs, "");
            }
            if (view.Result is not { } r)
                return new LiveTopQueriesShape(TopQueriesHeading, "", false, false, "", sorts, columns, none, noText, costs, "");
            var window = "over " + r.WindowSeconds.ToString("0.0", Inv) + " s, from " + ClockTime(r.FromLocal) + " to " + ClockTime(r.ToLocal) + " server time";
            var status = r.MeasuredCount == 0 && r.NotMeasuredCount == 0 ? window + ": " + TopQueriesNoneRan : window;
            var index = new Dictionary<LiveTopRow, int>(ReferenceEqualityComparer.Instance);
            for (int i = 0; i < r.Rows.Count; i++) index[r.Rows[i]] = i;
            var lines = LiveTopQueriesMath.Order(r.Rows, sort).Take(LiveTopQueriesMath.ShownMax)
                .Select(row => TopQueryLine(row, index[row], r, view)).ToList();
            var notes = new List<string>();
            if (r.NotMeasuredCount > 0)
                notes.Add(Statements(r.NotMeasuredCount) + " had a plan leave the cache or recompile during the window: not measured");
            if (r.LeftCache > 0)
                notes.Add(Statements(r.LeftCache) + " left the cache or recompiled during the window: " + (r.LeftCache == 1 ? "its" : "their") + " runs in it are not counted");
            if (r.DetailsRead && r.MonitoringCount > 0)
                notes.Add(Statements(r.MonitoringCount, "monitoring statement") + " left out of the top " + LiveTopQueriesMath.DetailMax.ToString(Inv)
                          + ", " + LiveSampleMath.CostMsText(r.MonitoringCpuMs) + " CPU. " + MonitoringStatementRule.Headline + ": " + MonitoringStatementRule.Definition);
            if (!r.DetailsRead && r.Rows.Count > 0)
                notes.Add("The details batch did not answer: no statement text, no plan, and monitoring statements are not left out.");
            if (r.MeasuredCount > LiveTopQueriesMath.DetailMax)
                notes.Add("Details were read for the " + LiveTopQueriesMath.DetailMax.ToString(Inv) + " statements with the most CPU; "
                          + (r.MeasuredCount - LiveTopQueriesMath.DetailMax).ToString("N0", Inv) + " more ran in the window.");
            notes.Add(TopQueriesGroupNote);
            notes.Add(TopQueriesNoHashNote);
            notes.Add(TopQueriesRecompileNote);
            notes.Add(TopQueriesRunningNote);
            notes.Add(TopQueriesAdHocNote);
            var planStatus = "";
            if (view.Plan is { } plan)
            {
                var p = PlanResult(plan, false);
                planStatus = "Plan, " + p.Cost + "; " + (p.Status.Length > 0 ? p.Status : p.Label);
            }
            return new LiveTopQueriesShape(TopQueriesHeading, status, false, false, "", sorts, columns, lines, notes, costs, planStatus);
        }

        private static string SortLabel(LiveTopSort s) => s switch
        {
            LiveTopSort.Duration => "Duration",
            LiveTopSort.Reads => "Reads",
            LiveTopSort.Executions => "Runs",
            LiveTopSort.Grant => "Memory grant",
            _ => "CPU",
        };

        /// <summary>TQ3: every read's own cost, for the reads that ran.</summary>
        private static IReadOnlyList<string> TopQueriesCosts(LiveTopQueriesView v)
        {
            var list = new List<string>();
            if (v.Probe is { } p)
                list.Add("Plan cache size" + (p.PlanEntries is { } n ? " (" + n.ToString("N0", Inv) + " cached plans)" : " (not read)") + ": "
                         + LiveSampleMath.CostMsText(v.ProbeCost?.CpuMs) + " CPU");
            if (v.A != null || v.Phase is LiveTopPhase.ReadingB or LiveTopPhase.Done)
                list.Add("First read: " + LiveSampleMath.CostMsText(v.ACost?.CpuMs) + " CPU");
            if (v.Phase == LiveTopPhase.Done)
                list.Add("Second read: " + LiveSampleMath.CostMsText(v.BCost?.CpuMs) + " CPU");
            if (v.Phase == LiveTopPhase.Done && (v.DetailCost != null || v.Result is { DetailsRead: true }))
                list.Add("Details: " + LiveSampleMath.CostMsText(v.DetailCost?.CpuMs) + " CPU");
            return list;
        }

        private static LiveTopQueryLine TopQueryLine(LiveTopRow row, int index, LiveTopQueriesResult r, LiveTopQueriesView view)
        {
            var text = row.Detail?.Text;
            var hash = "query hash 0x" + row.QueryHash.ToString("X16", Inv);
            var statement = string.IsNullOrEmpty(text) ? hash : text.Length <= 200 ? text : text.Substring(0, 200);
            var title = string.IsNullOrEmpty(text) ? hash : text;
            var db = row.Detail?.DatabaseName ?? "";
            var busy = view.PlanBusy && view.PlanIndex == index;
            bool canPlan = row.Detail?.PlanHandle != null;
            if (row.Kind == LiveTopKind.NotMeasured)
                return new LiveTopQueryLine(index, statement, title, new[] { db, "", "", "", "", "", "", "", "", "", "", "", "", "", TopQueriesNotMeasured }, canPlan, busy);
            if (row.Kind == LiveTopKind.AtLeast)
                return new LiveTopQueryLine(index, statement, title, new[] { db, "at least " + row.Executions.ToString("N0", Inv), "", "", "", "", "", "", "", "", "", "", "", "", TopQueriesAtLeast }, canPlan, busy);
            double runs = Math.Max(1, row.Executions);
            var cells = new[]
            {
                db,
                row.Executions.ToString("N0", Inv),
                LiveSampleMath.CostMsText(row.CpuMs),
                Ms(row.CpuMs / runs),
                Ms(row.DurationMs / runs),
                Num(row.LogicalReads / runs),
                Num(row.LogicalWrites / runs),
                r.HasDop && row.DopPerRun is { } dop ? Num(dop) : NotOnThisVersion,
                r.HasDop && row.MaxDop is { } maxDop ? maxDop.ToString("N0", Inv) : NotOnThisVersion,
                r.HasGrant && row.GrantKbPerRun is { } g ? Kb(g) : NotOnThisVersion,
                r.HasGrant && row.UsedGrantKbPerRun is { } u ? Kb(u) : NotOnThisVersion,
                r.HasGrant && row.MaxUsedGrantKb is { } mu ? Kb(mu) : NotOnThisVersion,
                r.HasSpills && row.Spills is { } sp ? sp.ToString("N0", Inv) : NotOnThisVersion,
                row.Plans.ToString("N0", Inv),
                row.CompiledInWindow ? TopQueriesCompiledInWindow : "",
            };
            return new LiveTopQueryLine(index, statement, title, cells, canPlan, busy);
        }

        /// <summary>T10: a time in ms (the counters are microseconds, shown as µs / 1000): two decimals under 10, whole above.</summary>
        private static string Ms(double ms) => (ms < 10 ? ms.ToString("0.##", Inv) : Math.Round(ms).ToString("N0", Inv)) + " ms";

        private static string Num(double v) => v < 10 ? v.ToString("0.#", Inv) : Math.Round(v).ToString("N0", Inv);

        private static string Kb(double kb) => Math.Round(kb).ToString("N0", Inv) + " KB";

        // Every coordinate and number leaves this class through CssSvgNum.F: invariant culture, at most two
        // decimals, never "-0" (K2, lane antigravity-waves-1-7-land; the private copy was folded into it).
        // Guard: CssSvgNumTests.The_live_shape_builders_have_no_formatter_of_their_own.
    }

    /// <summary>One label and value of the card's tables.</summary>
    public sealed record LiveCardRow(string Label, string Value);

    /// <summary>
    /// The card's who, now and statement (<see cref="LiveCardText.Build"/>). <see cref="NowNote"/> is set when the session has
    /// no row in the shown sample (S2, S3). Each button carries whether it may be pressed and, when not, why (P8r, P9r).
    /// </summary>
    public sealed record LiveCardShape(string Title, IReadOnlyList<LiveCardRow> Who, IReadOnlyList<LiveCardRow> Now, string NowNote,
        string Statement, bool CanFullQuery, string FullQueryNote, bool CanPlan, string PlanNote, string PinnedNote, bool InSample);

    /// <summary>The Full query result's words: a status ("" when the text was read), the text, and the read's cost.</summary>
    public sealed record LiveCardReadShape(string Status, string Text, string Cost);

    /// <summary>The Plan result's words: a status when none was found, the plans' label, one line per plan, and the read's cost.</summary>
    public sealed record LiveCardPlansShape(string Status, string Label, IReadOnlyList<LiveCardPlanLine> Lines, string Cost)
    {
        /// <summary>T3-R8: <see cref="LiveCardText.IdlePlansCapNote"/> when an idle holder's list reached the read's cap,
        /// else "" (draws nothing).</summary>
        public string CapNote { get; init; } = "";
    }

    /// <summary>One plan's line; <see cref="Index"/> is its place in the result's Plans (the page opens that plan in the viewer).</summary>
    public sealed record LiveCardPlanLine(int Index, string Text);

    /// <summary>The Query Store part of the card: heading, sentences, and when drawn the two strips, plan marks and labels.</summary>
    public sealed record LiveCardTrendShape(string Heading, IReadOnlyList<string> Notes, bool HasStrips, string ViewBox,
        IReadOnlyList<LiveTrendBar> Runs, IReadOnlyList<LiveTrendBar> Durations, IReadOnlyList<LiveTrendMark> Marks,
        string RunsLabel, string DurationLabel, string PlanNote, string ReadCost, bool ShowLookUp);

    /// <summary>One hourly bar of a trend strip, in user units, with its title.</summary>
    public sealed record LiveTrendBar(string X, string Y, string Width, string Height, string Title);

    /// <summary>A plan-change mark (a vertical line across both strips) at <see cref="X"/>.</summary>
    public sealed record LiveTrendMark(string X, string Title);

    /// <summary>
    /// The busiest-statements panel's words (<see cref="LiveCardText.TopQueries"/>): its heading and status, whether a read
    /// is under way (Cancel shows), the confirm question (Z-TQ1), the sort buttons, the columns, the rows, the notes and the
    /// reads' costs, and the last plan press's status.
    /// </summary>
    public sealed record LiveTopQueriesShape(string Heading, string Status, bool Busy, bool ShowConfirm, string ConfirmText,
        IReadOnlyList<LiveTopSortButton> Sorts, IReadOnlyList<string> Columns, IReadOnlyList<LiveTopQueryLine> Rows,
        IReadOnlyList<string> Notes, IReadOnlyList<string> Costs, string PlanStatus);

    /// <summary>One sort button: its key, its label, and whether it is the order shown.</summary>
    public sealed record LiveTopSortButton(LiveTopSort Key, string Label, bool Active);

    /// <summary>
    /// One row of the panel: <see cref="Index"/> is its place in the page's result (the page reads that row's plan), the
    /// statement's first 200 characters and its whole text (up to 4,000) as the title, the cells in the columns' order, and
    /// whether its Plan button may be pressed.
    /// </summary>
    public sealed record LiveTopQueryLine(int Index, string Statement, string StatementTitle, IReadOnlyList<string> Cells, bool CanPlan, bool PlanBusy);
}
