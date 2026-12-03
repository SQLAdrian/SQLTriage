/* In the name of God, the Merciful, the Compassionate */

// Lane live-session-sampler (step 2a of the Live Sessions timeline, 2026-11-20; meta
// evidence/live-sessions-timeline-2026-11-19/BRIEF-step2a-live-session-sampler.md, sections 4 and 5). The pure half of the
// sampler: what one tick's result sets become (Compose), the rate rule (Rates), the band rule (SessionWaitBands.Of), the
// ring rule (AppendToRing) and the cost and application readings. No I/O, no clock, no DI: every shape row it decides
// (R, M, A, W, G, C) is pinned by LiveSampleMathTests on result sets captured from NEW2022 and OLD2017.
//
// INVARIANTS (brief section 2) held here:
//  S6  a rate is what one REQUEST (session_id, login_time, request_id, start_time) consumed between two samples, over the
//      samples' server seconds; anything else is a FLOOR ("at least"); nothing is negative; a total since connect is never a rate.
//  S7  no reading is a difference of per-application counter sums: applications carry counts and per-session floors only.
//  S8  Compose builds new records and arrays and never touches the previous sample's.

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using SQLTriage.Data.Models;

namespace SQLTriage.Data.Services
{
    /// <summary>One set-3 row as the server sent it (one row per REQUEST; a session with no request has one row).</summary>
    internal sealed record LiveRawRow(
        int SessionId, DateTime LoginTime, string SessionStatus, string? ProgramName, string? HostName, string? LoginName,
        string? DatabaseName, int OpenTransactionCount, long SessionCpuMs, long SessionLogicalReads, DateTime? LastRequestStartTime,
        int? RequestId, string? RequestStatus, string? Command, string? WaitType, int WaitTimeMs, int BlockingSessionId,
        long RequestCpuMs, long RequestLogicalReads, DateTime? StartTime, byte[]? QueryHash,
        byte[]? SqlHandle = null, int StatementStartOffset = 0, int StatementEndOffset = -1, byte[]? MostRecentSqlHandle = null,
        int? DatabaseId = null, DateTime? LastRequestEndTime = null, float? PercentComplete = null, DateTime? TranBeginTime = null);

    /// <summary>One set-2 row: an application's session and sleeping counts (S7: nothing summed but counts).</summary>
    internal sealed record LiveRawApp(string? ProgramName, int Sessions, int Sleeping);

    /// <summary>
    /// One tick batch's five result sets, as read (LiveSessionSampler.MapBatchAsync): the clock (with ms_ticks, is_linux,
    /// ring_status and conn_status since step 2b), the applications, the sessions, the ring records (step 2b, 4.5; empty
    /// unless the batch was asked to read them) and the own cost. Step 4a: eight sets; the tile reads (set 1's statuses, sets 5
    /// to 7) are <see cref="TileRead"/>, which LiveTileMath reads; Compose does not.
    /// </summary>
    internal sealed record LiveBatch(DateTime ServerUtc, DateTime ServerLocal, int? CpuCount, long? ProcessCpuMs,
        IReadOnlyList<LiveRawApp> Apps, IReadOnlyList<LiveRawRow> Rows, LiveOwnCost? OwnCost,
        long? MsTicks = null, bool IsLinux = false, LiveReadStatus RingStatus = LiveReadStatus.NotAsked,
        LiveReadStatus ConnectionsStatus = LiveReadStatus.NotAsked, IReadOnlyList<(long Timestamp, string? Record)>? RingRecords = null,
        LiveTileBatch? TileRead = null, LiveChkReading? Chk = null);

    /// <summary>Step 2b, 4.4: one handle's text as the text batch returned it (null: no row, or the plan left the cache, row T4).</summary>
    internal sealed record LiveHandleText(byte[] Handle, string? Text);

    /// <summary>Step 2b, 4.4: one text batch: each asked handle's text, and the batch's own cost (null when its row was missing, T15).</summary>
    internal sealed record LiveTextBatch(IReadOnlyList<LiveHandleText> Texts, LiveOwnCost? Cost);

    /// <summary>A session's counters as the rate rule reads them: its login time, its session counters and each request.</summary>
    public sealed record LiveRateInput(DateTime LoginTime, long SessionCpuMs, long SessionLogicalReads,
        IReadOnlyList<(int RequestId, DateTime StartTime, long CpuMs, long LogicalReads)> Requests);

    /// <summary>
    /// The rate rule's answer. <see cref="HasValue"/> false: nothing may be shown (rows R2, R5, first sight).
    /// <see cref="IsFloor"/>: "at least" (rows R3, R4). <see cref="CpuMs"/> and <see cref="LogicalReads"/> are the amounts
    /// behind the rates, never negative.
    /// </summary>
    public readonly record struct LiveRate(bool HasValue, double CpuMsPerSecond, double ReadsPerSecond, bool IsFloor, long CpuMs, long LogicalReads)
    {
        public static readonly LiveRate None = new(false, 0, 0, false, 0, 0);
    }

    public static class LiveSampleMath
    {
        /// <summary>A sample keeps at most this many session rows (row G1); band counts cover every working session.</summary>
        public const int MaxRowsPerSample = 200;

        /// <summary>The ring keeps samples whose server clock is within this of the newest (row G2).</summary>
        public static readonly TimeSpan RingSpan = TimeSpan.FromMinutes(15);

        /// <summary>
        /// The ring's byte cap per server (builder stop ruling B1, rows G4 to G6): after a sample joins, the oldest samples
        /// leave while <see cref="EstimateBytes"/> is over it; the newest is never dropped. A ring at the brief's limits
        /// (450 samples of 200 new rows) measured 46.6 MB with statement handles (builder2), so the cap, not the 15 minutes,
        /// bounds a busy server's ring.
        /// </summary>
        public const long RingByteCap = 20L * 1024 * 1024;

        /// <summary>
        /// The estimate's bytes per kept session row and per sample. Both come from the measuring test
        /// (LiveSampleRingBytesTests.G4_a_worst_case_ring_stays_under_the_byte_cap_and_reports_its_span), which pins the
        /// estimate within 25% of the bytes it measures; a change to the records that moves them reds it. Measured
        /// 2026-11-20 (lane live-session-sampler builder3, run lc-run1): 288.1 bytes a row (every row a new session and
        /// request) and 1,121.6 bytes a sample with no rows (16 applications). RE-MEASURED 2026-11-21 (lane
        /// statement key, a new record and a new copy of its handle's bytes): 408.1 bytes a row; a sample with no rows
        /// 2,001.5 bytes, of which 15 ring records (<see cref="EstimatedBytesPerMachineCpu"/> each) are the step 2b part.
        /// Rows that persist share their identities and keys and cost less (G5), so the estimate is high for them.
        /// RE-MEASURED 2026-11-28 (lane live-timeline-chips-4b, small-build stop ruling SR5; the queued lane-check of
        /// bf08d3c4, its G4 CALIBRATION line; set 3's three new row fields): 450 samples with no rows measured 927,616 bytes
        /// = 2,061.4 a sample, so a row is 455.9 bytes, rounded UP to 456.
        /// </summary>
        public const int EstimatedBytesPerRow = 456;

        /// <inheritdoc cref="EstimatedBytesPerRow"/>
        public const int EstimatedBytesPerSample = 1_122;

        /// <summary>The ring's estimated bytes: rows held times <see cref="EstimatedBytesPerRow"/> plus samples held times <see cref="EstimatedBytesPerSample"/>.</summary>
        public static long EstimateBytes(IReadOnlyList<LiveSample> ring)
        {
            if (ring == null) throw new ArgumentNullException(nameof(ring));
            long bytes = 0;
            foreach (var s in ring) bytes += EstimateBytes(s);
            return bytes;
        }

        private static long EstimateBytes(LiveSample s) =>
            (long)s.Rows.Count * EstimatedBytesPerRow + EstimatedBytesPerSample + (long)(s.MachineCpu?.Count ?? 0) * EstimatedBytesPerMachineCpu
            + EstimateTileBytes(s.Tiles) + (s.Chk == null ? 0 : EstimatedBytesPerChk);

        /// <summary>
        /// the record and its two lists, plus each drive interval and each AG row with its list slot. Strings are shared (the
        /// sampler interns them), so they are not counted. Measured by
        /// LiveSampleRingBytesTests.T4a_the_tile_estimate_is_within_25_percent_of_the_heap_it_takes.
        /// </summary>
        public const int EstimatedBytesPerTiles = 136;
        /// <inheritdoc cref="EstimatedBytesPerTiles"/>
        public const int EstimatedBytesPerDrive = 184;
        /// <inheritdoc cref="EstimatedBytesPerTiles"/>
        public const int EstimatedBytesPerReplica = 192;

        /// <summary>The bytes of one <see cref="LiveTiles"/> (0 for none), by the three measured constants above.</summary>
        public static long EstimateTileBytes(LiveTiles? tiles) =>
            tiles == null ? 0 : EstimatedBytesPerTiles + (long)tiles.Drives.Count * EstimatedBytesPerDrive + (long)tiles.Replicas.Count * EstimatedBytesPerReplica;

        /// <summary>
        /// DateTime, an int and an int? (about 48 bytes) plus its list slot. At most 15 a sample, once a minute.
        /// </summary>
        public const int EstimatedBytesPerMachineCpu = 56;

        /// <summary>
        /// set only on the tick that read it, once a minute): a record of two byte enums, two int?, two bools and a double?.
        /// Computed from that layout (16 header + 40 fields); pinned within 25% of the heap it takes by
        /// LiveSampleRingBytesTests.T4b_the_chk_estimate_is_within_25_percent_of_the_heap_it_takes.
        /// </summary>
        public const int EstimatedBytesPerChk = 56;

        /// <summary>Step 2b, 4.4 (U2): the most statement keys ONE text batch fetches; the rest wait for the next tick (row T3).</summary>
        public const int TextBatchMaxKeys = 50;

        /// <summary>Step 2b, 4.4: a statement's text is cut to this many characters before it is stored (row T10).</summary>
        public const int TextMaxChars = 4_000;

        /// <summary>Step 2b, 4.4: the text cache's byte cap per server (row T9); least recently seen keys leave first.</summary>
        public const long TextCacheByteCap = 4L * 1024 * 1024;

        /// <summary>
        /// Step 2b, 4.4: a cached text's estimated bytes are 2 x its length plus this per entry (the key, its handle, the
        /// entry and the dictionary slot). From the measuring test LiveSampleRingBytesTests.T9_the_text_cache_estimate_is_within_25_percent_at_its_cap:
        /// 192.7 bytes an entry beyond 2 x its length, at the cap with 44-byte handles (2026-11-21, builder-rest2 ht-2/t.trx).
        /// </summary>
        public const int TextCacheEntryOverhead = 193;

        /// <summary>
        /// Step 2b, 4.4 (rows T6, T10; the old page's rule, Data/SessionDataService.cs:99-103, moved to C#): the statement a
        /// key names, cut from its batch's whole text. Offsets are bytes of nvarchar text. End -1: to the end. End at or
        /// Start beyond the text: "". Then cut to <see cref="TextMaxChars"/>. Order: full text, the offset cut, the truncation.
        /// </summary>
        public static string CutStatement(string text, int startOffset, int endOffset)
        {
            if (text == null) throw new ArgumentNullException(nameof(text));
            string cut;
            int start = Math.Max(0, startOffset) / 2;
            if (endOffset >= 0 && endOffset < startOffset) cut = text;
            else if (start >= text.Length) cut = "";
            else if (endOffset == -1 || endOffset < 0) cut = text.Substring(start);
            else cut = text.Substring(start, Math.Min(text.Length - start, (endOffset - startOffset) / 2 + 1));
            return cut.Length > TextMaxChars ? cut.Substring(0, TextMaxChars) : cut;
        }

        /// <summary>Step 2b, 4.5: the ring is read at most this often, by the newest Data sample's server clock (rows C1, C2).</summary>
        public static readonly TimeSpan RingReadEvery = TimeSpan.FromSeconds(60);

        /// <summary>
        /// never read (<paramref name="lastReadServerUtc"/> null) or the newest Data sample's server clock is at least
        /// <see cref="RingReadEvery"/> past the last read; then <paramref name="stored"/> (-1 until a read returned a record:
        /// the last 15 minutes). The server resets a stored value above its ms_ticks to the last 15 minutes (row C4).
        /// </summary>
        public static long? RingAfterFor(DateTime? newestServerUtc, DateTime? lastReadServerUtc, long stored)
        {
            if (lastReadServerUtc is not { } last || newestServerUtc is not { } newest) return stored;
            return newest - last >= RingReadEvery ? stored : null;
        }

        /// <summary>The ring's span: server seconds from its oldest to its newest sample (0 with fewer than two). The page shows it as the row "History" with the value "N min" (render ruling R5).</summary>
        public static double SpanSeconds(IReadOnlyList<LiveSample> ring)
        {
            if (ring == null) throw new ArgumentNullException(nameof(ring));
            if (ring.Count < 2 || ring[0].ServerUtc is not { } first || ring[^1].ServerUtc is not { } last) return 0;
            return Math.Max(0, (last - first).TotalSeconds);
        }

        /// <summary>The name an application with a NULL or empty program_name is shown under (row A2).</summary>
        public const string NoName = "(no name)";

        /// <summary>Our own application name (ServerConnection.GetConnectionString sets it).</summary>
        public const string OwnApplicationName = "SQLTriage";

        private static readonly LiveSessionRow[] NoRows = Array.Empty<LiveSessionRow>();

        /// <summary>Row A2: the name an application row is shown and grouped under.</summary>
        public static string AppName(string? programName) => string.IsNullOrWhiteSpace(programName) ? NoName : programName;

        /// <summary>Row A3: "all of SQLTriage" = names equal to SQLTriage or starting SQLTriage-.</summary>
        public static bool IsSqlTriageApp(string? name) =>
            name != null && (string.Equals(name, OwnApplicationName, StringComparison.Ordinal)
                             || name.StartsWith(OwnApplicationName + "-", StringComparison.Ordinal));

        /// <summary>Row R5: rates and floors are shown only when the samples are 0.5 s to 10 ticks apart.</summary>
        public static bool RatesAllowed(double seconds, int tickSeconds) => seconds >= 0.5 && seconds <= 10.0 * tickSeconds;

        /// <summary>
        /// Gate round 1 ruling G1 (rows W1b to W1e, A6 to A8). A request HELD A CORE in a sample when all three hold: the
        /// same request (request_id, start_time) is in the previous sample; the interval is one row R5 accepts; its
        /// cpu_time rose by at least this share of the interval's milliseconds. Then a 'runnable' request is OnCpu, not
        /// WaitingForCpu (<see cref="SessionWaitBands.Of"/>), and counts in its application's RunningRequests. Why: a reader
        /// whose own request runs on the same SQL Server scheduler as a busy request reads it 'runnable', never 'running'
        /// (PROVED by the gate on NEW2022, 2026-11-21: 0 of 102 reads; readers on another scheduler 252 of 258), so the
        /// status cannot separate "on CPU" from "queued"; the counter can. A request that got under half a core in the
        /// interval was mostly queued, which is what WaitingForCpu means. 'running' stays OnCpu whatever its rise.
        /// Tests: LiveSampleMathTests.W1b_a_runnable_request_that_held_a_core_since_the_previous_sample_is_on_CPU,
        /// W1c_a_runnable_request_whose_CPU_rose_under_half_the_interval_is_waiting_for_CPU,
        /// W1d_a_runnable_request_with_no_previous_sample_or_started_before_it_or_over_an_interval_R5_rejects_is_waiting_for_CPU,
        /// W1e_a_runnable_request_that_held_a_core_and_names_a_blocker_is_blocked,
        /// A6_A7_an_application_counts_a_runnable_request_as_on_CPU_only_when_it_held_a_core and
        /// A8_a_MARS_session_counts_each_request_on_its_own_rise.
        /// Gate round 2 ruling N1 (rows W1f to W1i, A9, A10): a request NOT in the previous sample whose start_time is later
        /// than the previous sample's server-local time lived its whole life inside the interval; it held a core when its
        /// life is at least <see cref="MinLifeForBandMs"/> and its cpu_time is at least this share of its LIFE (this
        /// sample's server-local time less start_time), not of the interval: a 1.3 s request at the 5 s tick was on CPU
        /// for its whole life.
        /// </summary>
        public const double OnCpuShareOfInterval = 0.5;

        /// <summary>
        /// Gate round 2 ruling N1: a request first seen with its whole life inside the interval is judged by its own life
        /// only when that life is at least this many ms. start_time is a datetime (3.33 ms steps), so a life can read 0 or
        /// negative, and a few ms of CPU on a few ms of life says nothing. Tests:
        /// LiveSampleMathTests.W1f_a_runnable_request_whose_whole_life_is_inside_the_interval_and_used_half_of_it_is_on_CPU,
        /// W1g_a_runnable_request_whose_whole_life_is_inside_the_interval_and_used_under_half_of_it_is_waiting_for_CPU,
        /// W1h_a_runnable_request_whose_whole_life_is_under_50_ms_is_waiting_for_CPU,
        /// W1i_a_runnable_request_that_held_a_core_over_its_whole_life_and_names_a_blocker_is_blocked and
        /// A9_A10_an_application_counts_a_first_seen_runnable_request_only_when_it_held_a_core_over_its_whole_life.
        /// </summary>
        public const int MinLifeForBandMs = 50;

        /// <summary>
        /// The rate rule (S6; rows R1 to R5). Same session (id and login_time, else nothing: R2). For each current request
        /// seen in both samples (request_id and start_time), the rise of its counters is EXACT (R1). Everything else makes
        /// the answer a FLOOR: a current request not seen before adds its own counters only when it started after the
        /// previous sample (R4); when any session counter went down, every one adds its new value (R3); one that rose adds its rise
        /// less the last counters of the requests that ended, so what an earlier interval counted is counted once (R4).
        /// A session the previous sample did not list (<paramref name="previous"/> null while a previous sample exists:
        /// <paramref name="previousServerLocal"/> set) has no session counters to compare, so only R4's first half
        /// applies: its requests that started after the previous sample are a floor of their own counters; with none,
        /// nothing is shown. Divided by the samples' server seconds. Never negative.
        /// What the counters count (gate round 1 ruling G2, which withdrew second stop ruling B11's "credited 4 to 6%
        /// short"): PROVED on NEW2022 with sys.dm_os_threads, a session is credited the CPU its worker thread used (10,844 =
        /// 10,844 ms; 18,094 against 18,078 ms). The request counter r.cpu_time runs ahead of it: 4 to 5% on a quiet host,
        /// 26 to 30% while the host ran a build. A rate from r.cpu_time is SQL Server's own count of the request's CPU, not
        /// the CPU the host gave it.
        /// Step 2b ruling O4 (brief 4.7): R4's tail stays "at least". No exact source exists: the session counter is the
        /// thread's CPU, r.cpu_time runs ahead of it, and query statistics sum a statement over every execution, not per
        /// request, so nothing gives the tail of a request that ended between two samples.
        /// </summary>
        public static LiveRate Rates(LiveRateInput? previous, LiveRateInput current, double? seconds,
            DateTime? previousServerLocal, int tickSeconds)
        {
            if (current == null) throw new ArgumentNullException(nameof(current));
            if (seconds is not { } s || !RatesAllowed(s, tickSeconds)) return LiveRate.None;
            if (previous == null)
            {
                // R4 for a session first listed now: what began after the previous sample happened in this interval.
                if (previousServerLocal is not { } since) return LiveRate.None;
                long newCpu = 0, newReads = 0;
                bool any = false;
                foreach (var c in current.Requests)
                {
                    if (c.StartTime <= since) continue;
                    any = true;
                    newCpu += Math.Max(0, c.CpuMs);
                    newReads += Math.Max(0, c.LogicalReads);
                }
                return any ? new LiveRate(true, newCpu / s, newReads / s, true, newCpu, newReads) : LiveRate.None;
            }
            if (previous.LoginTime != current.LoginTime) return LiveRate.None;

            long cpu = 0, reads = 0;
            bool floor = false;
            var matched = new HashSet<(int, DateTime)>();
            foreach (var c in current.Requests)
            {
                var hit = false;
                foreach (var p in previous.Requests)
                {
                    if (p.RequestId != c.RequestId || p.StartTime != c.StartTime) continue;
                    hit = true;
                    matched.Add((p.RequestId, p.StartTime));
                    long dc = c.CpuMs - p.CpuMs, dr = c.LogicalReads - p.LogicalReads;
                    if (dc < 0 || dr < 0) floor = true;
                    cpu += Math.Max(0, dc);
                    reads += Math.Max(0, dr);
                    break;
                }
                if (hit) continue;
                floor = true;
                if (previousServerLocal is { } pl && c.StartTime > pl)
                {
                    cpu += Math.Max(0, c.CpuMs);
                    reads += Math.Max(0, c.LogicalReads);
                }
            }

            long endedCpu = 0, endedReads = 0;
            foreach (var p in previous.Requests)
            {
                if (matched.Contains((p.RequestId, p.StartTime))) continue;
                floor = true;
                endedCpu += Math.Max(0, p.CpuMs);
                endedReads += Math.Max(0, p.LogicalReads);
            }

            // R3 (builder stop ruling B2): a pooled reset zeroes a session's counters TOGETHER, so when ANY session counter
            // went down, EVERY counter of that session takes its new value as a floor. Else R4: a rise less what the
            // requests that ended had already shown, so it is counted once.
            long sc = current.SessionCpuMs - previous.SessionCpuMs, sr = current.SessionLogicalReads - previous.SessionLogicalReads;
            if (sc < 0 || sr < 0) { floor = true; cpu += Math.Max(0, current.SessionCpuMs); reads += Math.Max(0, current.SessionLogicalReads); }
            else
            {
                if (sc > 0) { floor = true; cpu += Math.Max(0, sc - endedCpu); }
                if (sr > 0) { floor = true; reads += Math.Max(0, sr - endedReads); }
            }

            return new LiveRate(true, cpu / s, reads / s, floor, cpu, reads);
        }

        /// <summary>The rate rule's view of one published row (the shown request and the session's other requests).</summary>
        public static LiveRateInput InputOf(LiveSessionRow row)
        {
            if (row == null) throw new ArgumentNullException(nameof(row));
            var list = new List<(int, DateTime, long, long)>();
            if (row.Request != null) list.Add((row.Request.RequestId, row.Request.StartTime, row.RequestCpuMs, row.RequestLogicalReads));
            if (row.OtherRequests != null)
                foreach (var o in row.OtherRequests) list.Add((o.Request.RequestId, o.Request.StartTime, o.CpuMs, o.LogicalReads));
            return new LiveRateInput(row.Session.LoginTime, row.SessionCpuMs, row.SessionLogicalReads, list);
        }

        /// <summary>
        /// SQL Server's share of the whole machine between two samples (premise P2, PROVED on NEW2022 against the scheduler
        /// ring: 4 minutes, every one within 1 point): the rise of process kernel + user ms over (elapsed ms x cpu_count).
        /// Null on a first sample, a missing reading, no elapsed time, or a counter that went down (row R6: SQL Server
        /// restarted).
        /// </summary>
        public static double? SqlServerCpuPercent(DateTime? previousUtc, long? previousProcessCpuMs, DateTime utc, long? processCpuMs, int? cpuCount)
        {
            if (previousUtc is not { } pu || previousProcessCpuMs is not { } pp || processCpuMs is not { } p || cpuCount is not { } n || n <= 0) return null;
            var elapsedMs = (utc - pu).TotalMilliseconds;
            if (elapsedMs <= 0) return null;
            var rise = p - pp;
            if (rise < 0) return null;
            return rise / (elapsedMs * n) * 100.0;
        }

        /// <summary>
        /// figure goes through: the tick batch's own CPU plus, in a tick that ran one, the text batch's (absent counts 0).
        /// Null when the tick batch's own-cost row was missing (rows C1, B6). Census:
        /// LiveTimelineBudgetTests.X2_no_public_method_but_PageCostMs_reads_a_samples_own_cost (IL, by method body).
        /// </summary>
        public static double? PageCostMs(LiveSample s)
        {
            if (s == null) throw new ArgumentNullException(nameof(s));
            if (s.OwnCost is not { } own) return null;
            return own.CpuMs + (s.TextCost?.CpuMs ?? 0);
        }

        /// <summary>
        /// Step 3 (critic rulings S12, C3-M6): THE one cost text: "not measured" for a missing reading (row C1), "under 1 ms"
        /// for a measured value under 1 ms (S5: never 0), else whole milliseconds, invariant culture ("1,234 ms"). Callers:
        /// <see cref="PageCostText"/>, <see cref="MeanOwnCostText"/>, the card's Full query and Plan costs and the Query Store
        /// read's elapsed time (LiveCardText). Test: LiveSampleMathTests.C2_the_page_never_prints_a_measured_cost_or_its_share_as_0
        /// (invariant and de-DE).
        /// </summary>
        public static string CostMsText(double? ms) =>
            ms is not { } v || double.IsNaN(v) ? "not measured"
            : v < 1 ? "under 1 ms"
            : Math.Round(v).ToString("N0", CultureInfo.InvariantCulture) + " ms";

        /// <summary>Rows C1 and C2 (on <see cref="PageCostMs"/> since step 2b, X2; through <see cref="CostMsText"/> since step 3): "not measured" for a missing own-cost row, "under 1 ms" for a measured 0, never 0.</summary>
        public static string PageCostText(LiveSample? sample) => CostMsText(sample == null ? null : PageCostMs(sample));

        /// <summary>The share of ONE core a cost of <paramref name="cpuMs"/> per batch is at a tick: cpu / (tick x 1000).</summary>
        public static double CoreShare(double cpuMs, int tickSeconds) => tickSeconds <= 0 ? 0 : cpuMs / (tickSeconds * 1000.0);

        /// <summary>
        /// The page's "this page, last batch" share (gate round 2 finding N3; on <see cref="PageCostMs"/> since step 2b, X2):
        /// the sample's page cost as a share of one core at the sample's own TickSeconds, the tick the batches really ran
        /// (never the page's dial: G3). A missing or measured 0 ms cost shows no share; a share that rounds to 0.00 reads
        /// "under 0.01%" (S5: never 0; G4). Test: LiveSampleMathTests.C2_the_page_never_prints_a_measured_cost_or_its_share_as_0.
        /// </summary>
        public static string PageShareText(LiveSample? sample)
        {
            if (sample == null || PageCostMs(sample) is not { } c || c <= 0) return "";
            var tickSeconds = sample.TickSeconds;
            var share = CoreShare(c, tickSeconds) * 100;
            return share < 0.005 ? ", under 0.01% of one core at " + I(tickSeconds) + " s" : ", " + P2(share) + "% of one core at " + I(tickSeconds) + " s";
        }

        private static string I(int v) => v.ToString(CultureInfo.InvariantCulture);
        private static string P2(double v) => v.ToString("N2", CultureInfo.InvariantCulture);

        /// <summary>
        /// The page's "this page, mean" cell (moved from Pages/SessionsTimeline.razor, gate round 2 finding N3): the mean of
        /// <paramref name="costs"/> (each measured sample's page cost at the newest data sample's tick: <see cref="PageCostsAtTick"/>,
        /// render ruling R2) and its share at <paramref name="tickSeconds"/>, that same tick (G3); never 0 (G4); one batch
        /// reads "over 1 batch" (render ruling R3). Test: LiveSampleMathTests.C2_the_page_never_prints_a_measured_cost_or_its_share_as_0.
        /// </summary>
        public static string MeanOwnCostText(IReadOnlyCollection<double> costs, int tickSeconds)
        {
            if (costs == null) throw new ArgumentNullException(nameof(costs));
            if (costs.Count == 0) return "not measured";
            var mean = costs.Average();
            var batches = costs.Count == 1 ? "1 batch" : I(costs.Count) + " batches";
            if (mean < 1) return CostMsText(mean) + " CPU a batch over " + batches;
            var share = CoreShare(mean, tickSeconds) * 100;
            var head = CostMsText(mean) + " CPU a batch over " + batches + ", ";   // step 3 (C3-M6): the one cost text, invariant
            return share < 0.005 ? head + "under 0.01% of one core at " + I(tickSeconds) + " s" : head + P2(share) + "% of one core at " + I(tickSeconds) + " s";
        }

        /// <summary>
        /// Render ruling R2 (rows T1 to T4; on <see cref="PageCostMs"/> since step 2b, X2): the costs the page's mean covers.
        /// The page cost of the Data samples whose <see cref="LiveSample.TickSeconds"/> equals the newest Data sample's,
        /// oldest first. A Gap or Paused sample never counts (T2); with no Data sample the list is empty and the page reads
        /// "not measured" (T3); a Data sample with no own-cost row (row C1) is left out (T4). Test:
        /// LiveSampleMathTests.T1_T4_the_mean_covers_only_the_batches_taken_at_the_newest_data_samples_tick.
        /// </summary>
        public static IReadOnlyList<double> PageCostsAtTick(IEnumerable<LiveSample> ring)
        {
            if (ring == null) throw new ArgumentNullException(nameof(ring));
            var data = ring.Where(s => s.Kind == LiveSampleKind.Data).ToList();
            if (data.Count == 0) return Array.Empty<double>();
            var tick = data[^1].TickSeconds;
            var costs = new List<double>();
            foreach (var s in data)
                if (s.TickSeconds == tick && PageCostMs(s) is { } c) costs.Add(c);
            return costs;
        }

        /// <summary>Step 2b, 4.6 (U5, Adrian's 1%): the page's cost budget as a share of ONE core.</summary>
        public const double BudgetShareOfCore = 0.01;

        /// <summary>4.6: a stretched tick returns one step only when the mean's share at the faster tick is under this (the hysteresis, row B3).</summary>
        public const double ReturnShareOfCore = 0.005;

        /// <summary>4.6: the mean covers the newest this many costed samples of the trailing run at the tick in force.</summary>
        public const int BudgetWindow = 10;

        public const int BudgetMinSamples = 5;

        public static readonly TimeSpan BudgetMinDwell = TimeSpan.FromSeconds(120);

        /// <summary>What <see cref="StretchDecision"/> returns: the tick to use next, why (null when nothing to say) and the mean it judged (null when none).</summary>
        public readonly record struct LiveStretch(int Tick, string? Reason, double? MeanMs);

        /// <summary>
        /// Step 2b, 4.6 (U5; critic rulings F3, S3, S4, X2; rows B1 to B14). THE RUN is the trailing run of Data samples at
        /// the ring's end whose TickSeconds equals <paramref name="inForce"/>, stopping at the first Data sample with another
        /// tick; a sample with no own cost is skipped and does not end it. The mean is over the newest <see cref="BudgetWindow"/>
        /// samples of the run that have a page cost (<see cref="PageCostMs"/>). SLOW DOWN: a full window and a mean share at
        /// <paramref name="inForce"/> above <see cref="BudgetShareOfCore"/>: the next slower tick of LiveSessionSampler.Ticks; at
        /// the slowest, stay with the reason "over budget at the slowest tick". RETURN: <paramref name="inForce"/> slower than
        /// <paramref name="requestedTick"/>, at least <see cref="BudgetMinSamples"/> costed samples, the run spanning at least
        /// <see cref="BudgetMinDwell"/> by ServerUtc (from the OLDEST sample of the uncapped run), and the mean's share at the
        /// next FASTER tick (never faster than requested) under <see cref="ReturnShareOfCore"/>: that tick. Else unchanged. The
        /// reason prints the mean judged here; no second mean exists (X2).
        /// </summary>
        public static LiveStretch StretchDecision(IReadOnlyList<LiveSample> ring, int requestedTick, int inForce)
        {
            if (ring == null) throw new ArgumentNullException(nameof(ring));
            var run = new List<LiveSample>();
            for (int i = ring.Count - 1; i >= 0; i--)
            {
                var s = ring[i];
                if (s.Kind != LiveSampleKind.Data) continue;
                if (s.TickSeconds != inForce) break;
                run.Add(s);   // newest first
            }
            var costs = new List<double>();
            foreach (var s in run)
            {
                if (costs.Count == BudgetWindow) break;
                if (PageCostMs(s) is { } c) costs.Add(c);
            }
            if (costs.Count == 0) return new LiveStretch(inForce, null, null);
            var mean = costs.Average();
            var ticks = LiveSessionSampler.Ticks;
            var at = IndexOfTick(ticks, inForce);
            if (costs.Count >= BudgetWindow && CoreShare(mean, inForce) > BudgetShareOfCore)
            {
                var pct = (CoreShare(mean, inForce) * 100).ToString("0.0", CultureInfo.InvariantCulture);
                if (at < 0 || at == ticks.Count - 1)
                    return new LiveStretch(inForce, $"Over budget at the slowest tick: this page cost {pct}% of one core at {inForce} s (budget 1%)", mean);
                var slower = ticks[at + 1];
                return new LiveStretch(slower, $"Slowed to {slower} s: this page cost {pct}% of one core at {inForce} s (budget 1%)", mean);
            }
            if (inForce > requestedTick && at > 0 && costs.Count >= BudgetMinSamples
                && run[0].ServerUtc is { } newest && run[^1].ServerUtc is { } oldest && newest - oldest >= BudgetMinDwell)
            {
                var faster = Math.Max(ticks[at - 1], requestedTick);
                if (CoreShare(mean, faster) < ReturnShareOfCore)
                {
                    // One step at a time: while the new tick is still slower than requested, the reason stays, with this mean.
                    var pct = (CoreShare(mean, inForce) * 100).ToString("0.0", CultureInfo.InvariantCulture);
                    return new LiveStretch(faster, faster > requestedTick ? $"Slowed to {faster} s: this page cost {pct}% of one core at {inForce} s (budget 1%)" : null, mean);
                }
            }
            return new LiveStretch(inForce, null, mean);
        }

        private static int IndexOfTick(IReadOnlyList<int> ticks, int tick)
        {
            for (int i = 0; i < ticks.Count; i++) if (ticks[i] == tick) return i;
            return -1;
        }

        /// <summary>
        /// "On CPU in N of M samples" over the ring: M = data samples, N = those in which any application the filter accepts
        /// had a request on CPU (<see cref="LiveAppRow.RunningRequests"/>: status running, or runnable and held a core, ruling
        /// G1). Sampled, and labelled so (Adrian's answer, 2026-11-20).
        /// </summary>
        public static (int OnCpu, int Samples) OnCpuSamples(IEnumerable<LiveSample> ring, Func<string, bool> application)
        {
            if (ring == null) throw new ArgumentNullException(nameof(ring));
            if (application == null) throw new ArgumentNullException(nameof(application));
            int n = 0, m = 0;
            foreach (var s in ring)
            {
                if (s.Kind != LiveSampleKind.Data) continue;
                m++;
                foreach (var a in s.Applications)
                    if (a.RunningRequests > 0 && application(a.Name)) { n++; break; }
            }
            return (n, m);
        }

        /// <summary>
        /// Rows G2 to G6: the ring after <paramref name="sample"/> joins it. A data sample whose server clock is earlier
        /// than the ring's newest clears the ring first (G3); then every sample more than <see cref="RingSpan"/> older than
        /// the newest leaves (G2); then the oldest leave while the estimate is over <paramref name="capBytes"/> (default
        /// <see cref="RingByteCap"/>), never the newest (G4, G6). Only data samples enter. A new array every time: what a
        /// reader holds never changes (S8).
        /// </summary>
        public static LiveSample[] AppendToRing(IReadOnlyList<LiveSample> ring, LiveSample sample, long capBytes = RingByteCap)
        {
            if (ring == null) throw new ArgumentNullException(nameof(ring));
            if (sample == null) throw new ArgumentNullException(nameof(sample));
            if (sample.Kind != LiveSampleKind.Data || sample.ServerUtc is not { } newest)
                return ring.ToArray();
            var keep = new List<LiveSample>(ring.Count + 1);
            if (ring.Count > 0 && ring[^1].ServerUtc is { } last && newest < last)
            {
                // G3: the server's clock went back; nothing before it can be compared with it.
            }
            else
            {
                foreach (var s in ring)
                    if (s.ServerUtc is { } t && newest - t <= RingSpan) keep.Add(s);
            }
            keep.Add(sample);
            long estimate = 0;
            foreach (var s in keep) estimate += EstimateBytes(s);
            int drop = 0;
            while (keep.Count - drop > 1 && estimate > capBytes) { estimate -= EstimateBytes(keep[drop]); drop++; }
            return drop == 0 ? keep.ToArray() : keep.GetRange(drop, keep.Count - drop).ToArray();
        }

        /// <summary>
        /// One tick's result sets as a published sample (brief section 4, "The sample"). <paramref name="previous"/> is the
        /// ring's newest data sample, or null. Rows are folded per session (M1), banded (SessionWaitBands.Of), given rates
        /// or floors (Rates), blocking counts (BlockingChainCount.Beneath and Direct over this sample's edges), and capped
        /// at <see cref="MaxRowsPerSample"/> (G1). <paramref name="intern"/> shares strings across the ring.
        /// </summary>
        internal static LiveSample Compose(string server, LiveBatch batch, LiveSample? previous, int tickSeconds,
            DateTime madeUtc, Func<string?, string?>? intern = null, int? requestedTickSeconds = null,
            Func<LiveStatementKey, LiveStatementKey>? internKey = null)
        {
            if (batch == null) throw new ArgumentNullException(nameof(batch));
            intern ??= static x => x;
            internKey ??= static k => k;
            double? seconds = previous?.ServerUtc is { } pu ? (batch.ServerUtc - pu).TotalSeconds : null;

            var prevRows = new Dictionary<int, LiveSessionRow>();
            if (previous != null)
                foreach (var r in previous.Rows) prevRows[r.Session.SessionId] = r;

            var edges = new List<(int Blocked, int Blocker)>();
            foreach (var r in batch.Rows)
                if (r.RequestId != null && r.BlockingSessionId > 0 && r.BlockingSessionId != r.SessionId)
                    edges.Add((r.SessionId, r.BlockingSessionId));
            var blockers = new HashSet<int>(edges.Select(e => e.Blocker));
            var blocked = new HashSet<int>(edges.Select(e => e.Blocked));

            var running = new Dictionary<string, int>(StringComparer.Ordinal);
            var cpuAtLeast = new Dictionary<string, long>(StringComparer.Ordinal);
            var kept = new List<LiveSessionRow>();
            int[] bands = new int[7];
            int idleWaiters = 0;

            foreach (var g in batch.Rows.GroupBy(r => r.SessionId))
            {
                var first = g.First();
                var sid = first.SessionId;
                var requests = g.Where(r => r.RequestId != null).ToList();
                // M1: a blocked request first, else the longest running (earliest start), then the lowest request id.
                var shown = requests.FirstOrDefault(r => r.BlockingSessionId > 0 && r.BlockingSessionId != sid)
                            ?? requests.OrderBy(r => r.StartTime ?? DateTime.MaxValue).ThenBy(r => r.RequestId).FirstOrDefault();

                prevRows.TryGetValue(sid, out var listedBefore);
                // R2: a new login_time on the same id is another session; Rates sees the listed row and gives nothing.
                var prevRow = listedBefore != null && listedBefore.Session.LoginTime == first.LoginTime ? listedBefore : null;

                var identity = prevRow?.Session
                               ?? new LiveSessionIdentity(sid, first.LoginTime, intern(AppName(first.ProgramName))!, intern(first.HostName), intern(first.LoginName));

                var prevRequests = new Dictionary<(int, DateTime), (LiveRequestIdentity Id, long Cpu)>();
                if (prevRow?.Request != null) prevRequests[(prevRow.Request.RequestId, prevRow.Request.StartTime)] = (prevRow.Request, prevRow.RequestCpuMs);
                if (prevRow?.OtherRequests != null)
                    foreach (var o in prevRow.OtherRequests) prevRequests[(o.Request.RequestId, o.Request.StartTime)] = (o.Request, o.CpuMs);

                LiveRequestIdentity IdOf(LiveRawRow r)
                {
                    var key = (r.RequestId!.Value, r.StartTime ?? DateTime.MinValue);
                    if (prevRequests.TryGetValue(key, out var p)) return p.Id;
                    return new LiveRequestIdentity(key.Item1, key.Item2, intern(r.Command), HashOf(r.QueryHash));
                }

                var current = new LiveRateInput(first.LoginTime, first.SessionCpuMs, first.SessionLogicalReads,
                    requests.Select(r => (r.RequestId!.Value, r.StartTime ?? DateTime.MinValue, r.RequestCpuMs, r.RequestLogicalReads)).ToList());
                var rate = Rates(listedBefore == null ? null : InputOf(listedBefore), current, seconds, previous?.ServerLocal, tickSeconds);

                // Ruling G1: this request HELD A CORE: the same request in the previous sample, an interval R5 accepts,
                // and a CPU rise of at least OnCpuShareOfInterval of the interval's milliseconds. Each request on its own rise.
                bool HeldSincePrevious(LiveRawRow r) =>
                    seconds is { } sec && RatesAllowed(sec, tickSeconds)
                    && prevRequests.TryGetValue((r.RequestId!.Value, r.StartTime ?? DateTime.MinValue), out var p)
                    && r.RequestCpuMs - p.Cpu >= OnCpuShareOfInterval * sec * 1000.0;
                // Ruling N1 (rows W1f to W1h): a request not in the previous sample that started after it lived its whole
                // life inside an interval R5 accepts; its LIFE is this sample's server-local time less start_time. It held a
                // core when that life is at least MinLifeForBandMs and its cpu_time is at least OnCpuShareOfInterval of it.
                bool HeldItsWholeLife(LiveRawRow r) =>
                    seconds is { } span && RatesAllowed(span, tickSeconds)
                    && previous?.ServerLocal is { } since && r.StartTime is { } start && start > since
                    && !prevRequests.ContainsKey((r.RequestId!.Value, start))
                    && (batch.ServerLocal - start).TotalMilliseconds >= MinLifeForBandMs
                    && r.RequestCpuMs >= OnCpuShareOfInterval * (batch.ServerLocal - start).TotalMilliseconds;
                bool HeldACore(LiveRawRow r) => HeldSincePrevious(r) || HeldItsWholeLife(r);

                bool cpuRose = shown != null
                               && prevRequests.TryGetValue((shown.RequestId!.Value, shown.StartTime ?? DateTime.MinValue), out var ps)
                               && shown.RequestCpuMs > ps.Cpu;
                var band = SessionWaitBands.Of(sid, shown != null, shown?.RequestStatus, shown?.WaitType, shown?.BlockingSessionId ?? 0, cpuRose,
                    shown != null && HeldACore(shown));

                var app = identity.ProgramName;
                running[app] = (running.TryGetValue(app, out var rn) ? rn : 0)
                               + requests.Count(r => string.Equals(r.RequestStatus, "running", StringComparison.OrdinalIgnoreCase)
                                                     || (string.Equals(r.RequestStatus, "runnable", StringComparison.OrdinalIgnoreCase) && HeldACore(r)));
                if (rate.HasValue) cpuAtLeast[app] = (cpuAtLeast.TryGetValue(app, out var ca) ? ca : 0) + rate.CpuMs;

                bool isBlocker = blockers.Contains(sid);
                var others = requests.Where(r => !ReferenceEquals(r, shown))
                    .Select(r => new LiveRequestCounters(IdOf(r), intern(r.RequestStatus), intern(r.WaitType), r.BlockingSessionId, r.RequestCpuMs, r.RequestLogicalReads))
                    .ToArray();

                var row = new LiveSessionRow
                {
                    Session = identity,
                    SessionStatus = intern(first.SessionStatus) ?? "",
                    DatabaseName = intern(first.DatabaseName),
                    DatabaseId = (shown ?? first).DatabaseId,
                    OpenTransactionCount = first.OpenTransactionCount,
                    SessionCpuMs = first.SessionCpuMs,
                    SessionLogicalReads = first.SessionLogicalReads,
                    LastRequestStartTime = first.LastRequestStartTime,
                    LastRequestEndTime = first.LastRequestEndTime,
                    TranBeginTime = first.TranBeginTime,
                    PercentComplete = shown?.PercentComplete,
                    Request = shown == null ? null : IdOf(shown),
                    RequestStatus = intern(shown?.RequestStatus),
                    WaitType = intern(shown?.WaitType),
                    WaitTimeMs = shown?.WaitTimeMs ?? 0,
                    BlockingSessionId = shown?.BlockingSessionId ?? 0,
                    RequestCpuMs = shown?.RequestCpuMs ?? 0,
                    RequestLogicalReads = shown?.RequestLogicalReads ?? 0,
                    OtherRequests = others.Length == 0 ? null : others,
                    RequestCount = requests.Count,
                    Band = band,
                    HoldsLocksOnly = shown == null && first.OpenTransactionCount == 0 && isBlocker,
                    IsHeadBlocker = isBlocker && !blocked.Contains(sid),
                    ChainCount = isBlocker ? BlockingChainCount.Beneath(sid, edges).Count : 0,
                    DirectCount = isBlocker ? BlockingChainCount.Direct(sid, edges) : 0,
                    Statement = StatementKeyOf(shown, g, internKey),
                    CpuMsPerSecond = rate.HasValue ? (float)rate.CpuMsPerSecond : null,
                    ReadsPerSecond = rate.HasValue ? (float)rate.ReadsPerSecond : null,
                    RateIsFloor = rate.HasValue && rate.IsFloor,
                };

                if (band == LiveBand.IdleWait)
                {
                    // W5: not working; counted as an idle waiter; kept as a row only when it blocks or holds a transaction.
                    idleWaiters++;
                    if (isBlocker || first.OpenTransactionCount > 0) kept.Add(row);
                    continue;
                }
                bands[(int)band]++;
                kept.Add(row);
            }

            // G1: blockers and blocked first, then idle in a transaction, then by CPU; the band counts above cover all.
            var ordered = kept
                .OrderBy(r => r.Band == LiveBand.Blocked || r.ChainCount > 0 ? 0 : r.Band == LiveBand.IdleInTransaction ? 1 : 2)
                .ThenByDescending(r => r.CpuMsPerSecond ?? 0f)
                .ThenByDescending(r => r.RequestCpuMs)
                .ThenBy(r => r.Session.SessionId)
                .ToList();
            int dropped = Math.Max(0, ordered.Count - MaxRowsPerSample);
            var rows = dropped == 0 ? ordered.ToArray() : ordered.Take(MaxRowsPerSample).ToArray();

            var apps = new Dictionary<string, (int Sessions, int Sleeping)>(StringComparer.Ordinal);
            foreach (var a in batch.Apps)
            {
                var name = AppName(a.ProgramName);
                var had = apps.TryGetValue(name, out var v) ? v : (0, 0);
                apps[name] = (had.Item1 + a.Sessions, had.Item2 + a.Sleeping);
            }
            var appRows = apps.OrderBy(kv => kv.Key, StringComparer.Ordinal)
                .Select(kv => new LiveAppRow(intern(kv.Key)!, kv.Value.Sessions, kv.Value.Sleeping,
                    running.TryGetValue(kv.Key, out var rr) ? rr : 0, cpuAtLeast.TryGetValue(kv.Key, out var cc) ? cc : 0))
                .ToArray();

            return new LiveSample
            {
                Kind = LiveSampleKind.Data,
                Server = server,
                TickSeconds = tickSeconds,
                MadeUtc = madeUtc,
                ServerUtc = batch.ServerUtc,
                ServerLocal = batch.ServerLocal,
                SecondsSincePrevious = seconds,
                Rows = rows.Length == 0 ? NoRows : rows,
                BandCounts = new LiveBandCounts(bands[(int)LiveBand.Blocked], bands[(int)LiveBand.OnCpu], bands[(int)LiveBand.WaitingForCpu],
                    bands[(int)LiveBand.LogWrite], bands[(int)LiveBand.Disk], bands[(int)LiveBand.Other], bands[(int)LiveBand.IdleInTransaction]),
                IdleWaiters = idleWaiters,
                Sleepers = appRows.Sum(a => a.Sleeping),
                UserSessions = appRows.Sum(a => a.Sessions),
                Applications = appRows,
                CpuCount = batch.CpuCount,
                ProcessCpuMs = batch.ProcessCpuMs,
                SqlServerCpuPercent = SqlServerCpuPercent(previous?.ServerUtc, previous?.ProcessCpuMs, batch.ServerUtc, batch.ProcessCpuMs, batch.CpuCount),
                OwnCost = batch.OwnCost,
                RowsDropped = dropped,
                MachineCpu = MachineCpuOf(batch),
                RingStatus = batch.RingStatus,
                ConnectionsStatus = batch.ConnectionsStatus,
                IsLinux = batch.IsLinux,
                RequestedTickSeconds = requestedTickSeconds ?? tickSeconds,
                Chk = batch.Chk,
            };
        }

        /// <summary>
        /// Step 2b, 4.4 (rows T7, T8, T12, T13, T17, T18): the shown request's sql_handle and offsets; for a session with no
        /// request, its most_recent_sql_handle (offsets 0 and -1, "last batch"); else none. A request whose handle is NULL
        /// or all zero bytes gets no key (T12): it never falls back to the last batch.
        /// </summary>
        private static LiveStatementKey? StatementKeyOf(LiveRawRow? shown, IEnumerable<LiveRawRow> sessionRows, Func<LiveStatementKey, LiveStatementKey> internKey)
        {
            if (shown != null)
                return LiveStatementKey.IsUsable(shown.SqlHandle)
                    ? internKey(new LiveStatementKey(shown.SqlHandle!, shown.StatementStartOffset, shown.StatementEndOffset, false))
                    : null;
            var handle = sessionRows.Select(r => r.MostRecentSqlHandle).FirstOrDefault(LiveStatementKey.IsUsable);
            return handle == null ? null : internKey(new LiveStatementKey(handle, 0, -1, true));
        }

        /// <summary>
        /// Step 2b, 4.5 (rows L10, C5, C6, C7): the ring records this batch read, as points on the server's UTC clock (step 1's
        /// conversion and parse, CpuRingRecord.Shred: idle dropped on Linux). Null when the batch did not read the ring or
        /// sent no ms_ticks; empty when it read no new record.
        /// </summary>
        private static IReadOnlyList<LiveMachineCpu>? MachineCpuOf(LiveBatch batch)
        {
            if (batch.RingStatus != LiveReadStatus.Read || batch.MsTicks is not { } ms || batch.RingRecords == null) return null;
            if (batch.RingRecords.Count == 0) return Array.Empty<LiveMachineCpu>();
            var shred = CpuRingRecord.Shred(batch.ServerUtc, ms, batch.IsLinux, batch.RingRecords);
            return shred.Samples.Select(c => new LiveMachineCpu(c.SampleUtc, c.SqlPct, c.IdlePct)).ToArray();
        }

        /// <summary>A gap sample (S9): the reason and optional error-code classifier from the fixed list, no reading or exception text.</summary>
        internal static LiveSample Gap(string server, int tickSeconds, DateTime madeUtc, LiveGapReason reason,
            int? gapErrorNumber = null, bool gapServerStateDenied = false) => new()
        {
            Kind = LiveSampleKind.Gap, Server = server, TickSeconds = tickSeconds, MadeUtc = madeUtc, GapReason = reason,
            GapErrorNumber = gapErrorNumber, GapServerStateDenied = gapServerStateDenied,
        };

        /// <summary>The one sample published when nobody is watching any more (S1).</summary>
        internal static LiveSample Paused(string server, int tickSeconds, DateTime madeUtc) => new()
        {
            Kind = LiveSampleKind.Paused, Server = server, TickSeconds = tickSeconds, MadeUtc = madeUtc,
        };

        /// <summary>
        /// Row B2: the fixed reason for a failed batch, from the SqlException number (null when not a SqlException).
        /// -2 is SqlClient's timeout; 18456, 18452, 18470, 18486 to 18488 and 4060 are login failures; 229, 262, 297, 300
        /// and 916 are permission refusals.
        /// </summary>
        public static LiveGapReason GapReasonOf(int? sqlErrorNumber, bool timedOut, bool cancelled)
        {
            if (cancelled) return LiveGapReason.Cancelled;
            if (timedOut || sqlErrorNumber == -2) return LiveGapReason.Timeout;
            return sqlErrorNumber switch
            {
                18456 or 18452 or 18470 or 18486 or 18487 or 18488 or 4060 => LiveGapReason.Login,
                229 or 262 or 297 or 300 or 916 => LiveGapReason.Permission,
                _ => LiveGapReason.Other,
            };
        }

        private static ulong? HashOf(byte[]? bytes)
        {
            if (bytes == null || bytes.Length == 0) return null;
            ulong v = 0;
            foreach (var b in bytes.Length > 8 ? bytes[..8] : bytes) v = (v << 8) | b;
            return v;
        }
    }

    /// <summary>
    /// The band a session is drawn in (brief section 4, "Bands"; rows W1 to W8), on <see cref="WaitCategoryClassifier"/>.
    /// Pure. Pinned by LiveSampleMathTests.
    /// </summary>
    public static class SessionWaitBands
    {
        /// <summary>
        /// The waits a parallel request's coordinator shows while its workers run (row W6). CXPACKET and CXCONSUMER are
        /// the brief's; CXSYNC_PORT and CXSYNC_CONSUMER are added because the producer sends them: a MAXDOP 4 request's
        /// coordinator on NEW2022 (SQL Server 2022) waited CXSYNC_PORT while its CPU rose about 4,000 ms a second
        /// (captured 2026-11-20, Tests/SQLTriage.Tests/Fixtures/LiveSampler/tick-new2022-1.json); OLD2017 showed CXPACKET.
        /// </summary>
        public static readonly IReadOnlySet<string> ParallelCoordinatorWaits =
            new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "CXPACKET", "CXCONSUMER", "CXSYNC_PORT", "CXSYNC_CONSUMER" };

        /// <summary>Log writes: WRITELOG, LOGBUFFER and LOGMGR*, less the classifier's idle LOGMGR_QUEUE (checked first).</summary>
        public static bool IsLogWrite(string? waitType) =>
            !string.IsNullOrEmpty(waitType)
            && (string.Equals(waitType, "WRITELOG", StringComparison.OrdinalIgnoreCase)
                || string.Equals(waitType, "LOGBUFFER", StringComparison.OrdinalIgnoreCase)
                || waitType.StartsWith("LOGMGR", StringComparison.OrdinalIgnoreCase));

        /// <summary>
        /// Blocked (blocking_session_id above 0 and not its own id) wins over every band. A session with no request is
        /// IdleInTransaction (open transaction, or named as a blocker: "Idle, holding locks"). Then: running is OnCpu;
        /// runnable is OnCpu when <paramref name="heldACore"/> (the request held a core since the previous sample, gate round
        /// 1 ruling G1: <see cref="LiveSampleMath.OnCpuShareOfInterval"/>; or, first seen with its whole life inside the
        /// interval, held one over that life: round 2 ruling N1, <see cref="LiveSampleMath.MinLifeForBandMs"/>), else
        /// WaitingForCpu (W1b to W1i); a parallel
        /// coordinator's wait is OnCpu when its CPU rose this tick, else Other (W6);
        /// the classifier's IdleBenign is IdleWait (W5); WRITELOG, LOGBUFFER, LOGMGR* are LogWrite; the classifier's Io less
        /// those is Disk; the rest is Other.
        /// </summary>
        public static LiveBand Of(int sessionId, bool hasRequest, string? requestStatus, string? waitType, int blockingSessionId, bool cpuRoseThisTick, bool heldACore)
        {
            if (!hasRequest) return LiveBand.IdleInTransaction;
            if (blockingSessionId > 0 && blockingSessionId != sessionId) return LiveBand.Blocked;
            if (string.Equals(requestStatus, "running", StringComparison.OrdinalIgnoreCase)) return LiveBand.OnCpu;
            if (string.Equals(requestStatus, "runnable", StringComparison.OrdinalIgnoreCase)) return heldACore ? LiveBand.OnCpu : LiveBand.WaitingForCpu;
            if (string.IsNullOrEmpty(waitType)) return LiveBand.Other;
            if (ParallelCoordinatorWaits.Contains(waitType)) return cpuRoseThisTick ? LiveBand.OnCpu : LiveBand.Other;
            if (WaitCategoryClassifier.IsIdleBenign(waitType)) return LiveBand.IdleWait;
            if (IsLogWrite(waitType)) return LiveBand.LogWrite;
            if (WaitCategoryClassifier.Classify(waitType) == WaitCategory.Io) return LiveBand.Disk;
            return LiveBand.Other;
        }

        /// <summary>The words a reader sees for a band.</summary>
        public static string Label(LiveSessionRow row)
        {
            if (row == null) throw new ArgumentNullException(nameof(row));
            if (row.HoldsLocksOnly) return "Idle, holding locks";
            return row.Band switch
            {
                LiveBand.Blocked => "Blocked",
                LiveBand.OnCpu => "On CPU",
                LiveBand.WaitingForCpu => "Waiting for CPU",
                LiveBand.LogWrite => "Log write",
                LiveBand.Disk => "Disk",
                LiveBand.IdleInTransaction => "Idle in transaction",
                LiveBand.IdleWait => "Idle wait",
                _ => "Other",
            };
        }
    }
}
