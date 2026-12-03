/* In the name of God, the Merciful, the Compassionate */

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Data.SqlClient;

namespace SQLTriage.Data.Services
{
    /// <summary>
    /// ONE place an alert query is run against a monitored server (lane alerts-blind-under-load, 2026-10-14).
    ///
    /// <para><b>THE INVARIANT.</b> An alert that cannot evaluate because the server is busy must never go silent and
    /// never read as a generic failure. So every alert SQL execution in <see cref="AlertEvaluationService"/> and
    /// <see cref="AlertBaselineService"/> goes through <see cref="ExecuteScalarAsync"/>, and nothing else in those two
    /// types creates a SQL command or sets a command timeout. On a COMMAND TIMEOUT (<see cref="IsCommandTimeout"/>) the
    /// policy retries ONCE, on the same open connection, with a longer budget (<see cref="ExtendedSeconds"/>) when the
    /// alert's frequency and the cycle's retry allowance leave room; otherwise, or when the retry times out too, it
    /// throws <see cref="AlertQueryUnderLoadException"/>, whose message is the ONE wording of the state
    /// (<see cref="DescribeUnderLoad"/>). The deadlock alert reads a cheap source instead (the perf counter, see
    /// <see cref="DeadlockCounterWindow"/>), so it rarely needs any of this.</para>
    ///
    /// <para><b>The batch (lane bundle-alert-round-trips, member B, 2026-10-26).</b> A second executor,
    /// <see cref="ExecuteBatchAsync"/>, runs the members of one shared-DMV group (<see cref="AlertBatchGroups"/>) that are due
    /// on the same server in the same cycle as ONE round trip, under the Standard site's BASE budget and with NO retry. Each
    /// member runs in its own <c>sp_executesql</c> scope inside TRY/CATCH, after a marker row, so it yields exactly what
    /// <see cref="ExecuteScalarAsync"/> would alone, or nothing: a member whose scope raised an error, and every member of a
    /// batch that faulted as a whole, is answered "run alone" and goes through <see cref="ExecuteScalarAsync"/> with its own
    /// budget and retry, so it fails (or succeeds) exactly as it would have without the batch. The policy above therefore
    /// holds for every alert query: either the batch answered it within the base budget, or the single path ran it.</para>
    ///
    /// <para><b>Guards.</b> <c>AlertQueryBudgetCensusTests</c> reads the IL of every type whose outermost owner is the
    /// evaluator or the seeder and refuses a direct command or timeout there, and maps every shipped definition to a
    /// declared <see cref="AlertQuerySite"/>. <c>AlertQueryBudgetTests</c> drives the policy through its one seam,
    /// <see cref="ExecuteOverrideForTests"/>. <c>SessionSafetyCensusTests</c> counts this type's command site and
    /// requires it to carry <see cref="SqlSessionSafety.DefaultPrefix"/>, which the executor loads itself: callers pass
    /// BARE SQL.</para>
    /// </summary>
    internal static class AlertQueryBudget
    {
        /// <summary>The window an alert's retry must fit in: a retry and its base attempt together stay under 90% of the
        /// alert's frequency, so a retried query cannot make the alert miss its own next turn.</summary>
        internal const double FrequencyShare = 0.9;

        /// <summary>The longest retry, as a multiple of the base budget.</summary>
        internal const int RetryMultiple = 3;

        /// <summary>
        /// The site an alert's <c>queryMode</c> runs at. Null for a mode no handler serves: the definitions census
        /// fails on that, so an alert can never fall through to an undeclared budget. A null or empty mode, or
        /// exactly <c>standard</c>, is the standard path (the evaluator's own routing predicate,
        /// <see cref="AlertEvaluationService.IsRoutedToBuiltInHandler"/>).
        /// </summary>
        internal static AlertQuerySite? SiteForQueryMode(string? queryMode) => queryMode switch
        {
            null or "" or "standard" => AlertQuerySite.Standard,
            "registry_check" => AlertQuerySite.RegistryCheck,
            "connectivity_check" => AlertQuerySite.Connectivity,
            "host_connectivity_check" => AlertQuerySite.Connectivity,
            "response_time_probe" => AlertQuerySite.ResponseTime,
            "error_log_scan" => AlertQuerySite.ErrorLogScan,
            "io_error_check" => AlertQuerySite.IoErrorCheck,
            "deadlock_count" => AlertQuerySite.DeadlockCount,
            _ => null
        };

        /// <summary>
        /// THE TIMEOUT TEST (brief R1, critic C2/C14). A command timeout is a <see cref="SqlException"/> carrying an
        /// error numbered <see cref="ServerAnswerClassifier.CommandTimeoutNumber"/> (-2) raised by the command's
        /// Execute call. The executor is handed a connection that is ALREADY OPEN, so the only -2 that can reach this
        /// test was raised running our statement; the same number thrown at the rent or the open is a transport
        /// failure (a half-open server gives a connect timeout of -2/11) and never reaches the policy. A cancelled
        /// cycle is never a timeout, whatever the driver reports.
        /// </summary>
        internal static bool IsCommandTimeout(Exception ex, CancellationToken cycleToken)
        {
            if (cycleToken.IsCancellationRequested || ex is not SqlException sql) return false;
            foreach (SqlError e in sql.Errors)
                if (e.Number == ServerAnswerClassifier.CommandTimeoutNumber) return true;
            return false;
        }

        /// <summary>
        /// The retry budget (brief R2): <c>min(3 x base, floor(0.9 x frequency) - base)</c>, or null when that is not
        /// longer than the base, in which case there is no retry. Worked table: meta
        /// <c>C:\temp\lanes\alerts-blind-under-load\critic\p2-budget-table.tsv</c> (15 s base, 60 s alert: 39 s).
        /// </summary>
        internal static int? ExtendedSeconds(int baseSeconds, int frequencySeconds)
        {
            if (baseSeconds <= 0 || frequencySeconds <= 0) return null;
            var extended = Math.Min(RetryMultiple * baseSeconds, (int)Math.Floor(FrequencyShare * frequencySeconds) - baseSeconds);
            return extended > baseSeconds ? extended : null;
        }

        /// <summary>
        /// THE ONE WORDING of the under-load state (brief R7). It names the budgets tried and no server: the record
        /// carries the server, and the log line carries it through <see cref="LogAnon.S"/>. The durable record, the
        /// audit entry, the operator panel and the Warning line all carry this text
        /// (<see cref="AlertEvaluationService.DescribeEvaluationFailure"/> returns it for
        /// <see cref="AlertQueryUnderLoadException"/>).
        /// </summary>
        internal static string DescribeUnderLoad(int baseSeconds, int? extendedSeconds) =>
            "Cannot evaluate under load: the server did not answer this alert's query within " + baseSeconds + " s"
            + (extendedSeconds is int e ? ", nor within " + e + " s on retry" : "")
            + ". It reads Unknown, not Ok, until it measures again.";

        /// <summary>
        /// THE ONE SEAM (brief acceptance 3, critic C4). Null in production. When a test sets it, it stands in for the
        /// command's Execute call ALONE, inside the retry loop, on every attempt: it receives what that attempt would
        /// run (the site, the PREFIXED text and the timeout) and yields the scalar, or throws what the driver would.
        /// The policy around it (the timeout test, the retry rule, the allowance, the wording) runs for real.
        ///
        /// <para>Backed by an <see cref="AsyncLocal{T}"/> so tests that run in parallel cannot see each other's seam:
        /// it flows into the work a test awaits (an inline orchestrator, a handler, the seeder) and nowhere else.</para>
        /// </summary>
        internal static Func<AlertQueryAttempt, Task<object?>>? ExecuteOverrideForTests
        {
            get => SeamForTests.Value;
            set => SeamForTests.Value = value;
        }

        private static readonly AsyncLocal<Func<AlertQueryAttempt, Task<object?>>?> SeamForTests = new();

        /// <summary>
        /// THE EXECUTOR every alert site calls. <paramref name="openConnection"/> must already be OPEN (the caller
        /// rented it and, on the standard path, marked it opened); <paramref name="bareSql"/> is the alert's SQL WITHOUT
        /// the session-safety preamble, which this method loads itself. <paramref name="retry"/> null means "no retry"
        /// (the baseline seeder, brief R9). The cycle token does not cancel the command (see the comment at the Execute
        /// call); a -2 that arrives once it is cancelled is never a timeout and starts no retry.
        /// Returns the first column of the first row of the first result set (ExecuteScalar), and how long the attempt
        /// that answered took. Throws <see cref="AlertQueryUnderLoadException"/> when the policy gives up on a timeout,
        /// and anything else the driver throws unchanged.
        /// </summary>
        internal static async Task<AlertQueryAnswer> ExecuteScalarAsync(
            SqlConnection openConnection,
            string bareSql,
            AlertQuerySite site,
            AlertQueryRetry? retry,
            CancellationToken cycleToken)
        {
            var text = SqlSessionSafety.DefaultPrefix + bareSql;
            var budget = site.BaseSeconds;
            int? extended = null;

            for (var attempt = 1; ; attempt++)
            {
                var clock = Stopwatch.StartNew();
                try
                {
                    object? scalar;
                    var seam = ExecuteOverrideForTests;
                    if (seam != null)
                    {
                        scalar = await seam(new AlertQueryAttempt(site, text, budget, attempt));
                    }
                    else
                    {
                        // The cycle token is deliberately NOT handed to the driver: before this policy no alert command
                        // was cancellable, and a shutdown that cancelled every in-flight alert query would write a
                        // durable failure record per alert that outlives the restart. The token decides only whether a
                        // -2 is a timeout and whether a retry may start.
                        using var cmd = new SqlCommand(text, openConnection) { CommandTimeout = budget };
                        scalar = await cmd.ExecuteScalarAsync();
                    }
                    clock.Stop();
                    return new AlertQueryAnswer(scalar, attempt, clock.Elapsed);
                }
                catch (SqlException ex) when (IsCommandTimeout(ex, cycleToken))
                {
                    if (attempt == 1 && retry is AlertQueryRetry r
                        && ExtendedSeconds(site.BaseSeconds, r.FrequencySeconds) is int next
                        && r.AllowsRetryAt(DateTime.UtcNow))
                    {
                        extended = next;
                        budget = next;
                        continue;
                    }
                    throw new AlertQueryUnderLoadException(site, site.BaseSeconds, extended, ex);
                }
            }
        }

        // ── The batch (lane bundle-alert-round-trips, member B) ─────────────────────────────────────────────────────

        /// <summary>The first column of every marker row the batch emits. A member's own first column is never this name:
        /// <c>AlertBatchGroupsCensusTests</c> refuses a mapped query that contains it.</summary>
        internal const string BatchMarkerColumn = "__sqlt_batch_marker";

        /// <summary>
        /// THE BATCH TEXT for <paramref name="count"/> members, without the session-safety prefix (the executor loads it,
        /// once). Member i is, in order: a one-row marker <c>(N'm', @a{i})</c>; then <c>EXEC sys.sp_executesql @q{i}</c> inside
        /// <c>BEGIN TRY</c>, so temp tables, SET options and a <c>RETURN</c> of the member's query die with its own scope;
        /// and a CATCH that rolls back a transaction the member left open or doomed and emits an ERROR marker
        /// <c>(N'e', @a{i}, ERROR_NUMBER())</c>, so one member's compile or run error never reaches another. The query
        /// text and the id travel as parameters (<c>@q{i}</c> nvarchar(max), <c>@a{i}</c> nvarchar(128)), never concatenated.
        /// </summary>
        internal static string BuildBatchSql(int count)
        {
            var sb = new StringBuilder();
            for (var i = 0; i < count; i++)
            {
                sb.Append("SELECT N'm' AS [").Append(BatchMarkerColumn).Append("], @a").Append(i).Append(" AS [alert_id];\n");
                sb.Append("BEGIN TRY EXEC sys.sp_executesql @q").Append(i).Append("; END TRY\n");
                sb.Append("BEGIN CATCH IF XACT_STATE() <> 0 ROLLBACK TRANSACTION; SELECT N'e' AS [").Append(BatchMarkerColumn)
                  .Append("], @a").Append(i).Append(" AS [alert_id], ERROR_NUMBER() AS [error_number]; END CATCH;\n");
            }
            return sb.ToString();
        }

        /// <summary>
        /// THE BATCH EXECUTOR. <paramref name="openConnection"/> must already be OPEN (the caller rented it);
        /// <paramref name="members"/> carry BARE SQL. One command, the Standard site's BASE budget as its timeout, NO retry
        /// (brief B-3): a batch that times out, loses its connection or faults in any other way as a whole is answered with
        /// <see cref="AlertBatchAnswer.Fault"/> set and EVERY member "run alone" (critic C6: the server buffers small result
        /// sets, so a timed-out batch has, in practice, read nothing). It never throws: the members' single runs are where
        /// a failure is recorded, with the driver's own exception.
        ///
        /// <para>The seam: when <see cref="ExecuteOverrideForTests"/> is set it sees the batch as ONE
        /// <see cref="AlertQueryAttempt"/> (attempt 1, the whole prefixed text, the member ids in
        /// <see cref="AlertQueryAttempt.BatchMembers"/>) and must yield an <c>IReadOnlyList&lt;AlertBatchResultSet&gt;</c>
        /// standing for the result sets the server would send; anything else, or a throw, is a whole-batch fault
        /// (critic C16).</para>
        /// </summary>
        internal static async Task<AlertBatchAnswer> ExecuteBatchAsync(
            SqlConnection openConnection,
            IReadOnlyList<AlertBatchMember> members,
            CancellationToken cycleToken)
        {
            var ids = new List<string>(members.Count);
            foreach (var m in members) ids.Add(m.AlertId);
            var text = SqlSessionSafety.DefaultPrefix + BuildBatchSql(members.Count);
            var site = AlertQuerySite.Standard;
            var budget = site.BaseSeconds;
            var clock = Stopwatch.StartNew();
            try
            {
                IReadOnlyList<AlertBatchResultSet> sets;
                var seam = ExecuteOverrideForTests;
                if (seam != null)
                {
                    var reply = await seam(new AlertQueryAttempt(site, text, budget, 1, ids));
                    sets = reply as IReadOnlyList<AlertBatchResultSet>
                        ?? throw new InvalidOperationException("the test seam answered a batch with something that is not a list of result sets");
                }
                else
                {
                    // As in ExecuteScalarAsync, the cycle token is NOT handed to the driver (see the comment there).
                    using var cmd = new SqlCommand(text, openConnection) { CommandTimeout = budget };
                    for (var i = 0; i < members.Count; i++)
                    {
                        cmd.Parameters.Add(new SqlParameter("@a" + i, System.Data.SqlDbType.NVarChar, 128) { Value = members[i].AlertId });
                        cmd.Parameters.Add(new SqlParameter("@q" + i, System.Data.SqlDbType.NVarChar, -1) { Value = members[i].BareSql });
                    }
                    var read = new List<AlertBatchResultSet>();
                    using (var reader = await cmd.ExecuteReaderAsync())
                    {
                        do
                        {
                            if (reader.FieldCount == 0) continue;
                            object?[]? row = null;
                            if (await reader.ReadAsync())
                            {
                                var values = new object[reader.FieldCount];
                                reader.GetValues(values);
                                row = values;
                            }
                            read.Add(new AlertBatchResultSet(reader.GetName(0), row));
                        }
                        while (await reader.NextResultAsync());
                    }
                    sets = read;
                }
                clock.Stop();
                return AlertBatchAnswer.Read(sets, ids, clock.Elapsed);
            }
            catch (Exception ex)
            {
                clock.Stop();
                return AlertBatchAnswer.Faulted(ids, ex, clock.Elapsed);
            }
        }
    }

    /// <summary>
    /// One place an alert query runs, and its BASE budget in seconds (the brief's section-3 values, unchanged here).
    /// Every <c>queryMode</c> in <c>Config/alert-definitions.json</c> maps to one through
    /// <see cref="AlertQueryBudget.SiteForQueryMode"/>.
    /// </summary>
    internal sealed class AlertQuerySite
    {
        public string Name { get; }
        public int BaseSeconds { get; }

        internal AlertQuerySite(string name, int baseSeconds)
        {
            Name = name;
            BaseSeconds = baseSeconds;
        }

        public static readonly AlertQuerySite RegistryCheck = new("registry_check", 10);
        public static readonly AlertQuerySite Connectivity = new("connectivity_check", 5);
        public static readonly AlertQuerySite ResponseTime = new("response_time_probe", 15);
        public static readonly AlertQuerySite ErrorLogScan = new("error_log_scan", 15);
        public static readonly AlertQuerySite IoErrorCheck = new("io_error_check", 10);
        public static readonly AlertQuerySite DeadlockCount = new("deadlock_count", 30);
        public static readonly AlertQuerySite Standard = new("standard", 15);
        public static readonly AlertQuerySite BaselineSeed = new("baseline_seed", 15);

        public static IReadOnlyList<AlertQuerySite> All { get; } = new[]
        {
            RegistryCheck, Connectivity, ResponseTime, ErrorLogScan, IoErrorCheck, DeadlockCount, Standard, BaselineSeed
        };

        public override string ToString() => Name + " (" + BaseSeconds + " s)";
    }

    /// <summary>
    /// Whether, and how far, one evaluation may retry. <see cref="FrequencySeconds"/> is the alert's EFFECTIVE
    /// frequency. <see cref="Allowance"/> is the per-cycle retry allowance (brief R2, critic C7): no retry STARTS once
    /// the cycle has run longer than it, so retries cannot push a cycle past the engine's stall line.
    /// </summary>
    internal readonly record struct AlertQueryRetry(int FrequencySeconds, DateTime CycleStartedUtc, TimeSpan Allowance)
    {
        internal bool AllowsRetryAt(DateTime nowUtc) => nowUtc - CycleStartedUtc <= Allowance;
    }

    /// <summary>What one executor call yields: the scalar, which attempt produced it, and how long THAT attempt took
    /// (a timed-out first attempt is not in it: a probe that failed is not a latency).</summary>
    internal readonly record struct AlertQueryAnswer(object? Scalar, int Attempts, TimeSpan LastAttemptElapsed);

    /// <summary>What the seam receives for one attempt: the site, the text as it would run (prefix included), the
    /// command timeout in seconds, and the attempt number (1, or 2 for the retry).</summary>
    internal readonly record struct AlertQueryAttempt(AlertQuerySite Site, string Sql, int TimeoutSeconds, int Attempt,
        IReadOnlyList<string>? BatchMembers = null);

    /// <summary>One member of a batch: its alert id and its BARE query text (no session-safety prefix).</summary>
    internal readonly record struct AlertBatchMember(string AlertId, string BareSql);

    /// <summary>One result set the batch returned, as far as the reader needs it: the name of its first column, and its
    /// first row (null when it had no row). Nothing past the first row is read, exactly as <c>ExecuteScalar</c> reads.</summary>
    internal sealed record AlertBatchResultSet(string FirstColumnName, object?[]? FirstRow);

    /// <summary>
    /// What one batch yields, per member: its scalar, or "run alone". <see cref="Elapsed"/> is the WHOLE batch's time and
    /// is SHARED by every member (brief B-6, critic C12): <see cref="AnswerFor"/> hands it out as attempt 1, because no
    /// product code reads <see cref="AlertQueryAnswer.LastAttemptElapsed"/> today; a reader that ever shows per-alert
    /// latency must say a batched figure is the batch's, not the alert's own.
    /// </summary>
    internal sealed class AlertBatchAnswer
    {
        private readonly Dictionary<string, (bool Answered, object? Scalar, string? Why)> _byId;

        private AlertBatchAnswer(Dictionary<string, (bool Answered, object? Scalar, string? Why)> byId, TimeSpan elapsed, Exception? fault)
        {
            _byId = byId;
            Elapsed = elapsed;
            Fault = fault;
        }

        /// <summary>How long the one batch command took, shared by every member.</summary>
        public TimeSpan Elapsed { get; }

        /// <summary>Non-null when the batch faulted as a whole (timeout, connection loss, severity 20+, a malformed seam
        /// reply): then every member is "run alone".</summary>
        public Exception? Fault { get; }

        /// <summary>True with the member's scalar (exactly what <c>ExecuteScalar</c> returns alone: the first column of the
        /// first row of its first result set, DBNull for a NULL, null for no row or no result set); false when the member
        /// must run alone, with <see cref="WhyAlone"/> saying why.</summary>
        public bool TryGetScalar(string alertId, out object? scalar)
        {
            if (_byId.TryGetValue(alertId, out var o) && o.Answered) { scalar = o.Scalar; return true; }
            scalar = null;
            return false;
        }

        /// <summary>The member's answer as the single executor would shape it: attempt 1 and the batch's SHARED elapsed.
        /// Null when it must run alone.</summary>
        public AlertQueryAnswer? AnswerFor(string alertId)
            => TryGetScalar(alertId, out var s) ? new AlertQueryAnswer(s, 1, Elapsed) : null;

        /// <summary>Why a member runs alone, or null when the batch answered it.</summary>
        public string? WhyAlone(string alertId)
            => _byId.TryGetValue(alertId, out var o) ? (o.Answered ? null : o.Why) : "not a member of this batch";

        /// <summary>How many members the batch answered.</summary>
        public int AnsweredCount
        {
            get { var n = 0; foreach (var o in _byId.Values) if (o.Answered) n++; return n; }
        }

        internal static AlertBatchAnswer Faulted(IReadOnlyList<string> ids, Exception fault, TimeSpan elapsed)
        {
            var map = new Dictionary<string, (bool Answered, object? Scalar, string? Why)>(StringComparer.OrdinalIgnoreCase);
            foreach (var id in ids) map[id] = (false, null, "the batch faulted as a whole: " + fault.GetType().Name);
            return new AlertBatchAnswer(map, elapsed, fault);
        }

        /// <summary>
        /// THE READER (brief B-4, critic C4). Each member's scalar is the first column of the first row of the first
        /// NON-marker result set after its marker (null when that set has no row or there is none), and later sets before
        /// the next marker are skipped: what <c>ExecuteScalar</c> returns alone. An ERROR marker for a member OVERRIDES any
        /// value already read for it (alone, <c>ExecuteScalar</c> THROWS on an error after its first set or row: PROVED,
        /// critic E1), so that member runs alone and fails with the real <see cref="SqlException"/>; a NULL never stands in
        /// for a throw. A member with no marker at all (the batch never reached it), or a marker seen twice, runs alone.
        /// Guard: <c>AlertBatchReaderTests</c>.
        /// </summary>
        internal static AlertBatchAnswer Read(IReadOnlyList<AlertBatchResultSet> sets, IReadOnlyList<string> ids, TimeSpan elapsed)
        {
            var map = new Dictionary<string, (bool Answered, object? Scalar, string? Why)>(StringComparer.OrdinalIgnoreCase);
            var expected = new HashSet<string>(ids, StringComparer.OrdinalIgnoreCase);
            var seenMarker = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var errored = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase);
            string? current = null;
            var haveSet = false;
            object? value = null;

            foreach (var set in sets)
            {
                var isMarker = string.Equals(set.FirstColumnName, AlertQueryBudget.BatchMarkerColumn, StringComparison.Ordinal)
                               && set.FirstRow is { Length: >= 2 };
                if (isMarker)
                {
                    var kind = set.FirstRow![0] as string;
                    var id = set.FirstRow[1] as string;
                    if (id == null || !expected.Contains(id)) continue;
                    if (kind == "m")
                    {
                        if (current != null && !map.ContainsKey(current)) map[current] = (true, value, null);
                        current = null;
                        if (!seenMarker.Add(id)) { map[id] = (false, null, "its marker appeared twice"); continue; }
                        current = id;
                        haveSet = false;
                        value = null;
                    }
                    else if (kind == "e")
                    {
                        errored[id] = set.FirstRow.Length >= 3 ? set.FirstRow[2] : null;
                    }
                    continue;
                }
                if (current == null || haveSet) continue;
                haveSet = true;
                value = set.FirstRow is { Length: > 0 } row ? row[0] : null;
            }
            if (current != null && !map.ContainsKey(current)) map[current] = (true, value, null);

            foreach (var id in ids)
            {
                if (errored.TryGetValue(id, out var number))
                    map[id] = (false, null, (number == null ? "its query raised an error with no number inside the batch" : "its query raised error " + number + " inside the batch"));
                else if (!map.ContainsKey(id))
                    map[id] = (false, null, "the batch never reached its marker");
            }
            return new AlertBatchAnswer(map, elapsed, null);
        }
    }


    /// <summary>
    /// The policy gave up on a command timeout: the alert cannot be evaluated because the server is busy. Its message
    /// is <see cref="AlertQueryBudget.DescribeUnderLoad"/>; the timeout the driver raised is
    /// <see cref="LastTimeout"/> (also the inner exception), so a caller that feeds the breaker can still hand it the
    /// driver's own exception.
    /// </summary>
    internal sealed class AlertQueryUnderLoadException : Exception
    {
        public AlertQuerySite Site { get; }
        public int BaseSeconds { get; }
        public int? ExtendedSeconds { get; }
        public SqlException LastTimeout { get; }

        internal AlertQueryUnderLoadException(AlertQuerySite site, int baseSeconds, int? extendedSeconds, SqlException lastTimeout)
            : base(AlertQueryBudget.DescribeUnderLoad(baseSeconds, extendedSeconds), lastTimeout)
        {
            Site = site;
            BaseSeconds = baseSeconds;
            ExtendedSeconds = extendedSeconds;
            LastTimeout = lastTimeout;
        }
    }

    /// <summary>
    /// The deadlock alert's measurement (brief R3, critic C1): deadlocks over the alert's window, from the
    /// <c>Number of Deadlocks/sec</c> <c>_Total</c> counter, which is a running total since the instance started. The
    /// handler samples it every time the alert is checked and this keeps a short history PER SERVER. The system_health
    /// ring buffer the alert read before is PROVED blind on both local instances (its XML view is truncated and drops
    /// the NEWEST events: 0 of 7 deadlocks seen), so it no longer feeds the value.
    ///
    /// <para><b>The window (lane bundle-alert-windows, 2026-10-26, review F4).</b> It is the caller's
    /// <c>window</c>, AlertEvaluationService.EventWindowSeconds: the alert's period plus
    /// AlertCadence.LookbackToleranceSeconds. It was a fixed 5 minutes plus 30 s; at the 15-minute performance tier that
    /// pruned every earlier sample and the alert read NOT-YET-MEASURABLE for ever. With samples one period apart the
    /// baseline is the previous sample, so the value is the counter's rise since the previous check: nothing counted
    /// twice, nothing missed. After every engine start the alert reads NOT-YET-MEASURABLE for one period (15 minutes
    /// as shipped; it was 5). Guards, by real name: EventWindowLookbackCensusTests.The_handlers_read_their_window_only_through_EventWindowSeconds
    /// (the handler passes EventWindowSeconds(alert), read from its syntax tree) and
    /// EventWindowLookbackCensusTests.Every_event_alert_reads_a_window_of_its_period_plus_the_tolerance (the window this class keeps).</para>
    ///
    /// <para><b>The rules.</b> The baseline is the OLDEST earlier sample no older than the window; the value is the
    /// current reading minus it, so a short history gives a PARTIAL window.
    /// No usable earlier sample (the first cycle after a start, or a gap longer than the window) is NOT-YET-MEASURABLE,
    /// never 0. A reading below the previous one is a counter reset, handled as the standard path handles one
    /// (<see cref="AlertEvaluationService.ObserveValue"/>): no measurement this cycle, never a negative delta, and the
    /// history restarts from the new reading.</para>
    ///
    /// <para>In memory only: a restart starts the history again, which is what the not-yet-measurable state is for.
    /// Keyed by server name; at most one sample per cycle older than the window survives a prune.</para>
    /// </summary>
    internal sealed class DeadlockCounterWindow
    {
        internal const string ResetReason =
            "counter reset - the counter is lower than the previous sample, which a SQL Server restart usually explains";

        internal const string NoHistoryReason =
            "first counter sample since the previous check was due - a deadlock count needs two";

        private readonly Dictionary<string, List<(DateTime Utc, double Raw)>> _byServer = new(StringComparer.OrdinalIgnoreCase);
        private readonly object _gate = new();

        /// <summary>What one sample yields: a count (and how many seconds it covers), or the reason there is none.</summary>
        internal readonly record struct Reading(double? Count, double CoveredSeconds, string? NotMeasuredReason);

        internal Reading Observe(string serverName, double raw, DateTime nowUtc, TimeSpan window)
        {
            if (window <= TimeSpan.Zero) throw new ArgumentOutOfRangeException(nameof(window), window, "a deadlock window must be positive");
            lock (_gate)
            {
                if (!_byServer.TryGetValue(serverName, out var history))
                    _byServer[serverName] = history = new List<(DateTime, double)>();

                if (history.Count > 0 && raw < history[^1].Raw)
                {
                    history.Clear();
                    history.Add((nowUtc, raw));
                    return new Reading(null, 0, ResetReason);
                }

                var oldestUsable = nowUtc - window;
                history.RemoveAll(s => s.Utc < oldestUsable || s.Utc > nowUtc);
                if (history.Count == 0)
                {
                    history.Add((nowUtc, raw));
                    return new Reading(null, 0, NoHistoryReason);
                }

                var baseline = history[0];
                history.Add((nowUtc, raw));
                return new Reading(raw - baseline.Raw, (nowUtc - baseline.Utc).TotalSeconds, null);
            }
        }
    }
}
