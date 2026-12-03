/* In the name of God, the Merciful, the Compassionate */

// INVARIANT B, M1 (lane bundle-circuit-breaker-truth, 2026-11-14): a breaker counts an outcome against a server only when
// the server did not answer AND the caller did not ABANDON the load (ServerAnswerClassifier.Classify / CountsAgainstServer;
// the abandonment is read from SQLTriage.Data.CallerAbandonment). A page load abandoned mid-query used to open the
// per-server Polly breaker for 30 s: SqlClient raises the cancellation as a SqlException (number 0, class 11, PROVED from a
// log: "[CircuitBreaker] OPENED ... SqlException number(s)=[0,0] class=11", meta queue/cancelled-page-load-trips-server-
// breaker.md; re-measured live by ServerAnswerClassifierLiveTests), and the breaker handled every SqlException.
//
// FIX ROUND 1, ruling F1: only an ABANDONED load is not evidence (a new user load, CancelCurrentLoad, the component's
// disposal: PeriodicRefreshGate marks the token before it cancels). A load cancelled by its caller's own DEADLINE (the
// dashboard's 30 s timer ceiling, CreateTimerLoadSource) is a server that did not answer in time and COUNTS, as before the
// lane; so does a cancel nobody marked (fail-safe). So every "cancelled" fixture here is a REAL PeriodicRefreshGate token
// (see Caller), never a bare CancellationTokenSource, except row A13d, which is exactly that bare cancel.
//
// Rows (the brief's shape table): A1-A3, A5, A7, A11, A13a-A13d on a REAL new ResilienceService().GetServerPipeline(...)
// pipeline; A6's premise on a pipeline of the same shape with a short timeout (Polly's own behaviour, pinned so an upgrade
// turns it red); A8/A9, A12, A13a-A13d (cache) on a REAL CachingQueryExecutor over a REAL QueryExecutor whose connection
// factory raises the shape; A13e on the registry (through reflection, so this file still compiles on the base); F2 (fix
// round 2) pins the Polly breaker's known limit (an abandoned load is a SUCCESS in its window, not ignored). A4 (command
// timeout -2, counted after the retry's three attempts) is not run here: the retry's back-off is 1+2+4 s per call;
// ServerAnswerClassifierTests pins -2 as a no-answer and the predicate is shared. Every case but A13e uses only APIs the base
// already had, so the same file is the RED-on-base witness.

using System;
using System.Collections.Generic;
using System.Data;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Polly;
using Polly.CircuitBreaker;
using Polly.Retry;
using Polly.Timeout;
using SQLTriage.Data;
using SQLTriage.Data.Caching;
using SQLTriage.Data.Models;
using SQLTriage.Data.Services;
using Xunit;
using Xunit.Abstractions;

namespace SQLTriage.Tests
{
    public sealed class CancelledLoadBreakerTests
    {
        private readonly ITestOutputHelper _out;
        public CancelledLoadBreakerTests(ITestOutputHelper output) => _out = output;

        /// <summary>The cancel-shaped exception the 10-29 log shows: two entries, number 0, class 11.</summary>
        private static SqlException CancelShaped() => ServerAnswerClassifierTests.MakeSqlException((0, 11), (0, 11));

        // ── The callers: the token a REAL producer hands the query, and what happens to it INSIDE the work ──────────

        internal const string NotCancelled = "not cancelled";
        internal const string UserLoadSuperseded = "A1: user load (BeginUserLoad), superseded by a new user load";
        internal const string TimerLoadUserReload = "A13a: timer load (CreateTimerLoadSource 30 s), a user load starts (BeginUserLoad)";
        internal const string TimerLoadCancelCurrent = "A13b: timer load, CancelCurrentLoad";
        internal const string TimerLoadGateDisposed = "A13b: timer load, the gate disposed";
        internal const string UserLoadCancelCurrent = "A13b: user load, CancelCurrentLoad";
        internal const string UserLoadGateDisposed = "A13c: user load, the gate disposed (DynamicDashboard.Dispose -> PeriodicRefreshGate.Dispose: the /querystore incident)";
        internal const string TimerLoadDeadline = "A11/A12: timer load past its OWN deadline (CreateTimerLoadSource's CancelAfter)";
        internal const string BareCancel = "A13d: a bare CancellationTokenSource.Cancel nobody marked";

        /// <summary>One fresh caller: <see cref="Token"/> is what the query runs under; <see cref="Inside"/> runs INSIDE the
        /// work, before the exception is raised (it may abandon the load, or wait for the deadline).</summary>
        private sealed class Caller : IDisposable
        {
            internal CancellationToken Token { get; init; }
            internal Action Inside { get; init; } = () => { };
            internal Action Cleanup { get; init; } = () => { };
            public void Dispose() => Cleanup();
        }

        private static Caller MakeCaller(string kind)
        {
            switch (kind)
            {
                case NotCancelled:
                case BareCancel:
                {
                    var cts = new CancellationTokenSource();
                    return new Caller { Token = cts.Token, Inside = kind == BareCancel ? cts.Cancel : () => { }, Cleanup = cts.Dispose };
                }
                case UserLoadSuperseded:
                case UserLoadCancelCurrent:
                case UserLoadGateDisposed:
                {
                    var gate = new PeriodicRefreshGate();
                    var token = gate.BeginUserLoad();
                    Action inside = kind switch
                    {
                        UserLoadSuperseded => () => gate.BeginUserLoad(),
                        UserLoadCancelCurrent => gate.CancelCurrentLoad,
                        _ => gate.Dispose,
                    };
                    return new Caller { Token = token, Inside = inside, Cleanup = gate.Dispose };
                }
                case TimerLoadUserReload:
                case TimerLoadCancelCurrent:
                case TimerLoadGateDisposed:
                case TimerLoadDeadline:
                {
                    var gate = new PeriodicRefreshGate();
                    var deadline = kind == TimerLoadDeadline ? TimeSpan.FromMilliseconds(250) : TimeSpan.FromSeconds(30);
                    var timer = gate.CreateTimerLoadSource(deadline);
                    var token = timer.Token;
                    Action inside = kind switch
                    {
                        TimerLoadUserReload => () => gate.BeginUserLoad(),
                        TimerLoadCancelCurrent => gate.CancelCurrentLoad,
                        TimerLoadGateDisposed => gate.Dispose,
                        _ => () => token.WaitHandle.WaitOne(TimeSpan.FromSeconds(5)),   // the query outlives its deadline
                    };
                    return new Caller { Token = token, Inside = inside, Cleanup = () => { timer.Dispose(); gate.Dispose(); } };
                }
                default: throw new ArgumentOutOfRangeException(nameof(kind), kind, null);
            }
        }

        /// <summary>One call through <paramref name="pipeline"/> under a fresh <paramref name="kind"/> caller: inside the
        /// callback the caller's <c>Inside</c> runs, then <paramref name="shape"/> is thrown (null: the call completes).
        /// Returns (the callback ran, the exception ExecuteAsync raised, whether the caller's token was cancelled at the throw).</summary>
        private static async Task<(bool Ran, Exception? Raised, bool CancelledAtThrow)> CallAsync(
            ResiliencePipeline pipeline, string kind, Func<Exception>? shape)
        {
            using var caller = MakeCaller(kind);
            var ran = false;
            var cancelledAtThrow = false;
            try
            {
                await pipeline.ExecuteAsync<int>(async ct =>
                {
                    await Task.Yield();
                    ran = true;
                    caller.Inside();
                    cancelledAtThrow = caller.Token.IsCancellationRequested;
                    if (shape != null) throw shape();
                    return 1;
                }, caller.Token);
                return (ran, null, cancelledAtThrow);
            }
            catch (Exception ex) { return (ran, ex, cancelledAtThrow); }
        }

        /// <summary>Feeds six <paramref name="kind"/> outcomes, then asserts whether a seventh call with a healthy callback still executes.</summary>
        private async Task AssertSeventhCall(string row, string kind, Func<Exception> shape, bool circuitStaysClosed)
        {
            var pipeline = new ResilienceService().GetServerPipeline("cbt-" + Guid.NewGuid().ToString("N"));
            for (var i = 0; i < 6; i++)
            {
                var (callRan, raised, cancelled) = await CallAsync(pipeline, kind, shape);
                _out.WriteLine($"{row} [{kind}] call {i + 1}: ran={callRan} {raised?.GetType().Name ?? "completed"}; caller token cancelled at the throw={cancelled}");
                // A call the opened circuit refused never ran, so it has no throw to check (a counted kind opens at call 5).
                Assert.True(!callRan || cancelled == (kind != NotCancelled), $"CONTROL FAILED: {kind}: the caller's token was cancelled={cancelled} when the exception was raised.");
            }
            var (ran, last, _) = await CallAsync(pipeline, NotCancelled, null);
            _out.WriteLine($"{row} call 7 (healthy): ran={ran} raised={last?.GetType().Name ?? "nothing"}");
            if (circuitStaysClosed)
                Assert.True(ran && last == null,
                    $"{row} [{kind}]: six outcomes that are not evidence about the server opened the per-server breaker, so the next "
                    + $"page load was refused ({last?.GetType().Name}). INVARIANT B: ResilienceService.GetServerPipeline's ShouldHandle "
                    + "must ask ServerAnswerClassifier.CountsAgainstServer with callerCancelled = CallerAbandonment.WasAbandoned(the caller's token), "
                    + "and PeriodicRefreshGate must mark the tokens of a load it abandons BEFORE it cancels them.");
            else
                Assert.True(!ran && last is BrokenCircuitException,
                    $"{row} [{kind}]: a server that did not answer (in time) must still open the breaker after MinimumThroughput 5 at "
                    + $"ratio 0.5; call 7 ran={ran}, raised {last?.GetType().Name}. A load past its caller's own DEADLINE, or a cancel "
                    + "nobody marked, is NOT an abandonment (ruling F1).");
        }

        // ── A1: the caller abandons the load INSIDE the work and SqlClient raises the cancellation as a SqlException (C8) ──

        [Fact]
        public Task A1_a_page_load_cancelled_mid_query_never_counts_toward_the_server_breaker()
            => AssertSeventhCall("A1", UserLoadSuperseded, CancelShaped, circuitStaysClosed: true);

        // ── A2: the caller abandons and the work raises an OperationCanceledException ──

        [Fact]
        public Task A2_a_cancellation_raised_as_OperationCanceledException_never_counts()
            => AssertSeventhCall("A2", UserLoadSuperseded, () => new OperationCanceledException(), circuitStaysClosed: true);

        // ── A3: a real no-answer, caller not cancelled, still opens it ──

        public static IEnumerable<object[]> NoAnswers() => new[]
        {
            new object[] { "unresolvable name 11001, severity 20", new[] { 11001, 20 } },
            new object[] { "dead port 258, severity 20", new[] { 258, 20 } },
            new object[] { "dead port 1225, severity 20", new[] { 1225, 20 } },
            new object[] { "login failure 18456", new[] { 18456, 14 } },
        };

        [Theory]
        [MemberData(nameof(NoAnswers))]
        public Task A3_a_server_that_did_not_answer_still_opens_the_breaker(string why, int[] entry)
            => AssertSeventhCall("A3 " + why, NotCancelled, () => ServerAnswerClassifierTests.MakeSqlException(((int)entry[0], (byte)entry[1])), circuitStaysClosed: false);

        // ── A5: an answer the server gave (ruling R1) ──

        public static IEnumerable<object[]> Answers() => new[]
        {
            new object[] { "VIEW SERVER STATE denial 300 + 297", new[] { 300, 14, 297, 16 } },
            new object[] { "object permission 229", new[] { 229, 14 } },
            new object[] { "THROW 50001", new[] { 50001, 16 } },
        };

        [Theory]
        [MemberData(nameof(Answers))]
        public Task A5_a_refusal_or_a_THROW_is_an_answer_and_never_counts(string why, int[] flat)
        {
            var pairs = Enumerable.Range(0, flat.Length / 2).Select(i => (flat[2 * i], (byte)flat[2 * i + 1])).ToArray();
            return AssertSeventhCall("A5 " + why, NotCancelled, () => ServerAnswerClassifierTests.MakeSqlException(pairs), circuitStaysClosed: true);
        }

        // ── A7: a non-SQL exception keeps not counting ──

        [Fact]
        public Task A7_a_non_sql_exception_never_counts()
            => AssertSeventhCall("A7", NotCancelled, () => new InvalidOperationException("ours"), circuitStaysClosed: true);

        // ── A11 (fix round 1, ruling F1): a timer load past its OWN deadline is a server that did not answer in time ──

        [Fact]
        public Task A11_a_timer_load_past_its_own_deadline_counts_toward_the_server_breaker()
            => AssertSeventhCall("A11", TimerLoadDeadline, CancelShaped, circuitStaysClosed: false);

        // ── A13a-A13c: every way PeriodicRefreshGate abandons a load ──

        public static IEnumerable<object[]> Abandons() => new[]
        {
            new object[] { TimerLoadUserReload }, new object[] { TimerLoadCancelCurrent }, new object[] { TimerLoadGateDisposed },
            new object[] { UserLoadCancelCurrent }, new object[] { UserLoadGateDisposed },
        };

        [Theory]
        [MemberData(nameof(Abandons))]
        public Task A13_a_load_its_caller_abandoned_never_counts_toward_the_server_breaker(string kind)
            => AssertSeventhCall("A13", kind, CancelShaped, circuitStaysClosed: true);

        // ── A13d: a cancel nobody marked counts, as before the lane (fail-safe) ──

        [Fact]
        public Task A13d_a_cancel_nobody_marked_counts_toward_the_server_breaker()
            => AssertSeventhCall("A13d", BareCancel, CancelShaped, circuitStaysClosed: false);

        // ── F2 (fix round 2): the documented KNOWN LIMIT of the Polly breaker, pinned so the prose cannot drift ──

        /// <summary>
        /// Ruling F2: Polly v8 records an outcome its ShouldHandle declines as a SUCCESS in its sampling window, so an
        /// abandoned load is not ignored by the per-server breaker: it LOWERS the failure ratio. Six abandoned loads and
        /// then five real no-answers (11001, severity 20) in one window are 5 failures in 11 (under the 0.5 ratio), so the
        /// twelfth call still RUNS; the same five no-answers alone open it (A3). Only the alert/health breaker
        /// (ServerCircuitBreakerService) truly ignores an outcome that is not evidence. If an abandoned load were counted as
        /// a failure (or Polly ever stopped counting declined outcomes as successes), the circuit would open and this goes red.
        /// </summary>
        [Fact]
        public async Task F2_known_limit_abandoned_loads_count_as_successes_in_the_Polly_window()
        {
            var pipeline = new ResilienceService().GetServerPipeline("cbt-f2-" + Guid.NewGuid().ToString("N"));
            var refused = 0;
            for (var i = 0; i < 6; i++)
            {
                var (callRan, raised, _) = await CallAsync(pipeline, UserLoadSuperseded, CancelShaped);
                if (!callRan) refused++;
                _out.WriteLine($"F2 abandoned call {i + 1}: ran={callRan} {raised?.GetType().Name ?? "completed"}");
            }
            for (var i = 0; i < 5; i++)
            {
                var (callRan, raised, _) = await CallAsync(pipeline, NotCancelled, () => ServerAnswerClassifierTests.MakeSqlException((11001, 20)));
                if (!callRan) refused++;
                _out.WriteLine($"F2 no-answer call {i + 1}: ran={callRan} {raised?.GetType().Name ?? "completed"}");
            }
            var (ran, last, _) = await CallAsync(pipeline, NotCancelled, null);
            _out.WriteLine($"F2 call 12 (healthy): ran={ran} raised={last?.GetType().Name ?? "nothing"}; refused before it={refused}");
            Assert.True(refused == 0 && ran && last == null,
                $"F2: six abandoned loads then five no-answers opened the per-server breaker (refused {refused} of 11, call 12 ran={ran}, "
                + $"raised {last?.GetType().Name}). The documented KNOWN LIMIT (ResilienceService.GetServerPipeline, "
                + "ServerAnswerClassifier.Classify, CallerAbandonment) says Polly records an abandoned load as a SUCCESS in its window; "
                + "if that changed, rewrite those comments (ruling F2).");
        }

        // ── A13e: the registry stays bounded ──

        /// <summary>
        /// Row A13e: 10,000 marks across ten minutes of simulated clock (a day in the past, so no real mark is touched) leave
        /// at most the last <c>Retention</c> (five minutes) of them, and one real mark prunes the rest. Through reflection on
        /// the internal clock seam, so this file still compiles against the base (where the type is absent and this row is n/a).
        /// </summary>
        [Fact]
        public void A13e_the_abandonment_registry_stays_bounded()
        {
            var type = typeof(ResilienceService).Assembly.GetType("SQLTriage.Data.CallerAbandonment");
            Assert.True(type != null, "SQLTriage.Data.CallerAbandonment is absent (row A13e is n/a before fix round 1)");
            var markAt = type!.GetMethod("Mark", BindingFlags.Static | BindingFlags.NonPublic, null, new[] { typeof(CancellationToken), typeof(long) }, null)!;
            var mark = type.GetMethod("Mark", BindingFlags.Static | BindingFlags.Public, null, new[] { typeof(CancellationToken) }, null)!;
            var wasAbandoned = type.GetMethod("WasAbandoned", BindingFlags.Static | BindingFlags.Public)!;
            var retention = (TimeSpan)type.GetField("Retention", BindingFlags.Static | BindingFlags.NonPublic)!.GetValue(null)!;

            const int marks = 10_000;
            var step = TimeSpan.FromMinutes(10).Ticks / marks;
            var start = DateTime.UtcNow.AddDays(-1).Ticks;
            var sources = Enumerable.Range(0, marks).Select(_ => new CancellationTokenSource()).ToList();
            try
            {
                foreach (var s in sources) s.Cancel();
                for (var i = 0; i < marks; i++) markAt.Invoke(null, new object[] { sources[i].Token, start + i * step });

                bool Held(int i) => (bool)wasAbandoned.Invoke(null, new object[] { sources[i].Token })!;
                var held = Enumerable.Range(0, marks).Count(Held);
                var bound = (int)(retention.Ticks / step) + 1;
                _out.WriteLine($"A13e: {marks} marks over 10 simulated minutes; held after: {held} (bound {bound}); oldest held={Held(0)}, newest held={Held(marks - 1)}");
                Assert.True(Held(marks - 1), "CONTROL FAILED: the newest mark is not held");
                Assert.False(Held(0), "a mark ten simulated minutes old was never pruned: the registry grows without bound");
                Assert.True(held <= bound, $"{held} marks held, more than the {bound} a {retention} retention allows");

                using var now = new CancellationTokenSource();
                mark.Invoke(null, new object[] { now.Token });
                Assert.Equal(0, Enumerable.Range(0, marks).Count(Held));
            }
            finally { foreach (var s in sources) s.Dispose(); }
        }

        // ── A6's premise: which token, and which outcome, the breaker sees when the INNER timeout fires ──

        /// <summary>
        /// Polly 8's premise for D2, measured rather than read: a pipeline of GetServerPipeline's shape (breaker, retry,
        /// timeout), with a 200 ms timeout instead of 30 s. When the timeout fires and the caller did NOT cancel, the breaker's
        /// ShouldHandle sees the CALLER's token (restored by the timeout strategy, not cancelled), so a cancel-shaped
        /// SqlException raised by the timeout's own token is counted (a hung server), and an OperationCanceledException
        /// arrives as TimeoutRejectedException (never counted, as before). A Polly upgrade that changes either turns this red.
        /// </summary>
        [Fact]
        public async Task A6_premise_the_breaker_sees_the_callers_token_after_the_inner_timeout_fires()
        {
            foreach (var raiseAs in new[] { "OperationCanceledException", "SqlException" })
            {
                var seen = new List<(Type? Outcome, bool SameToken, bool Cancelled)>();
                using var caller = new CancellationTokenSource();
                var pipeline = new ResiliencePipelineBuilder()
                    .AddCircuitBreaker(new CircuitBreakerStrategyOptions
                    {
                        FailureRatio = 0.5, SamplingDuration = TimeSpan.FromSeconds(60), MinimumThroughput = 5, BreakDuration = TimeSpan.FromSeconds(30),
                        ShouldHandle = args =>
                        {
                            seen.Add((args.Outcome.Exception?.GetType(), args.Context.CancellationToken == caller.Token,
                                      args.Context.CancellationToken.IsCancellationRequested));
                            return ValueTask.FromResult(false);
                        },
                    })
                    .AddRetry(new RetryStrategyOptions { MaxRetryAttempts = 3, Delay = TimeSpan.FromMilliseconds(1), ShouldHandle = _ => ValueTask.FromResult(false) })
                    .AddTimeout(TimeSpan.FromMilliseconds(200))
                    .Build();

                Exception? raised = null;
                try
                {
                    await pipeline.ExecuteAsync<int>(async ct =>
                    {
                        try { await Task.Delay(TimeSpan.FromSeconds(10), ct); }
                        catch (OperationCanceledException) when (raiseAs == "SqlException") { throw CancelShaped(); }
                        return 1;
                    }, caller.Token);
                }
                catch (Exception ex) { raised = ex; }

                var s = Assert.Single(seen);
                _out.WriteLine($"inner timeout raised as {raiseAs}: breaker saw {s.Outcome?.Name}, caller's token={s.SameToken}, cancelled={s.Cancelled}; ExecuteAsync raised {raised?.GetType().Name}");
                Assert.True(s.SameToken, "Polly no longer restores the caller's token before the breaker reads it: D2's callerCancelled would read the timeout's token.");
                Assert.False(s.Cancelled, "the caller did not cancel, yet the breaker saw a cancelled token");
                Assert.Equal(raiseAs == "SqlException" ? typeof(SqlException) : typeof(TimeoutRejectedException), s.Outcome);
            }
        }

        // ── A8/A9 (ruling C11), A12, A13a-A13d: the dashboard cache's offline flag, the twin of M1 ──

        /// <summary>A connection factory whose CreateConnection runs <c>inside</c> (which may abandon the load) and throws
        /// what it returns: it stands in for the open or the read, inside QueryExecutor's work, on the real pipeline.</summary>
        private sealed class ThrowingFactory : IDbConnectionFactory
        {
            private readonly Func<Exception> _inside;
            internal ThrowingFactory(Func<Exception> inside) => _inside = inside;
            public IDbConnection CreateConnection() => throw _inside();
            public string DataSourceType => "SqlServer";
            public Task<IDbConnection> CreateConnectionAsync() => throw _inside();
        }

        public static IEnumerable<object[]> CachePaths() => new[]
        {
            new object[] { "DataTable" }, new object[] { "TimeSeriesFull" }, new object[] { "TimeSeriesDelta" },
            new object[] { "BarGauge" }, new object[] { "CheckStatus" },
        };

        /// <summary>Runs one query on <paramref name="path"/> through a real CachingQueryExecutor under a fresh
        /// <paramref name="kind"/> caller whose inner query runs the caller's <c>Inside</c> and raises <paramref name="shape"/>;
        /// returns the tracker's offline flag after.</summary>
        private async Task<bool> OfflineAfterAsync(string path, string kind, Func<Exception> shape)
        {
            using var memory = new MemoryCache(new MemoryCacheOptions());
            var hot = new CacheHotTier(memory, NullLogger<CacheHotTier>.Instance);
            var configService = new DashboardConfigService(NullLogger<DashboardConfigService>.Instance);
            var connections = new ServerConnectionManager(NullLogger<ServerConnectionManager>.Instance);
            var configuration = new ConfigurationBuilder().AddInMemoryCollection().Build();
            Caller? caller = null;   // made just before the query, so a 250 ms deadline cannot elapse during the set-up
            var cancelledAtThrow = false;
            Exception Raise()
            {
                caller!.Inside();
                cancelledAtThrow = caller!.Token.IsCancellationRequested;
                return shape();
            }
            var inner = new QueryExecutor(new ThrowingFactory(Raise), configService, configuration, connections, new ResilienceService());
            var tracker = new CacheStateTracker();
            var executor = new CachingQueryExecutor(inner, new liveQueriesCacheStore(), hot, tracker, configService, configuration,
                NullLogger<CachingQueryExecutor>.Instance);

            var filter = new DashboardFilter { Instances = new[] { "__cbt_" + Guid.NewGuid().ToString("N") + "__" } };
            var instanceKey = CachingQueryExecutor.BuildInstanceKey(filter);
            string PanelOf(string type)
            {
                var types = (Dictionary<string, string>)typeof(DashboardConfigService)
                    .GetField("_panelTypeCache", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(configService)!;
                var id = types.Where(kv => kv.Value == type && !configService.RetainsHistory(kv.Key)).Select(kv => kv.Key).OrderBy(k => k).FirstOrDefault();
                Assert.True(id != null, $"CONTROL FAILED: the shipped dashboard config has no {type} panel");
                return id!;
            }

            using var made = MakeCaller(kind);
            caller = made;
            Exception? raised = null;
            try
            {
                switch (path)
                {
                    case "DataTable":
                        await executor.ExecuteQueryAsync("cbt.datatable", filter, null, made.Token);
                        break;
                    case "TimeSeriesFull":
                        await executor.ExecuteQueryAsync(PanelOf("TimeSeries"), filter, _ => new TimeSeriesPoint(), null, made.Token);
                        break;
                    case "TimeSeriesDelta":
                        var ts = PanelOf("TimeSeries");
                        await hot.SetLastFetchTimeAsync(ts, instanceKey, DateTime.UtcNow.AddMinutes(-5));
                        await executor.ExecuteQueryAsync(ts, filter, _ => new TimeSeriesPoint(), null, made.Token);
                        break;
                    case "BarGauge":
                        await executor.ExecuteQueryAsync(PanelOf("BarGauge"), filter, _ => new StatValue(), null, made.Token);
                        break;
                    case "CheckStatus":
                        await executor.ExecuteQueryAsync(PanelOf("CheckStatus"), filter, _ => new CheckStatus(), null, made.Token);
                        break;
                    default: throw new ArgumentOutOfRangeException(nameof(path));
                }
            }
            catch (Exception ex) { raised = ex; }
            _out.WriteLine($"{path} [{kind}]: raised {raised?.GetType().Name ?? "nothing"}; token cancelled at the throw={cancelledAtThrow}; offline={tracker.IsOffline}");
            Assert.True(cancelledAtThrow == (kind != NotCancelled), $"CONTROL FAILED: {kind}: the caller's token was cancelled={cancelledAtThrow} at the throw.");
            return tracker.IsOffline;
        }

        [Theory]
        [MemberData(nameof(CachePaths))]
        public async Task A8_a_page_load_cancelled_mid_query_does_not_mark_SQL_Server_offline(string path)
        {
            var offline = await OfflineAfterAsync(path, UserLoadSuperseded, CancelShaped);
            Assert.False(offline,
                $"{path}: a page load the user abandoned set the stale-data banner's offline flag. INVARIANT B (ruling C11): "
                + "CachingQueryExecutor must skip CacheStateTracker.RecordFailure when the caller abandoned the load "
                + "(CountsAsOffline: CallerAbandonment.WasAbandoned of the method's token).");
        }

        [Theory]
        [MemberData(nameof(CachePaths))]
        public async Task A9_a_server_that_did_not_answer_still_marks_SQL_Server_offline(string path)
        {
            var offline = await OfflineAfterAsync(path, NotCancelled, () => ServerAnswerClassifierTests.MakeSqlException((11001, 20)));
            Assert.True(offline, $"{path}: a real no-answer (11001, severity 20) must still set the offline flag.");
        }

        [Theory]
        [MemberData(nameof(CachePaths))]
        public async Task A12_a_timer_load_past_its_own_deadline_marks_SQL_Server_offline(string path)
        {
            var offline = await OfflineAfterAsync(path, TimerLoadDeadline, CancelShaped);
            Assert.True(offline,
                $"{path}: a load past its caller's own 30 s deadline is a server that did not answer in time; it must set the "
                + "offline flag (ruling F1). Only an ABANDONED load (CallerAbandonment) is not evidence.");
        }

        [Theory]
        [MemberData(nameof(Abandons))]
        public async Task A13_a_load_its_caller_abandoned_does_not_mark_SQL_Server_offline(string kind)
        {
            var offline = await OfflineAfterAsync("DataTable", kind, CancelShaped);
            Assert.False(offline, $"[{kind}]: an abandoned load set the offline flag (INVARIANT B, ruling F1).");
        }

        [Theory]
        [MemberData(nameof(CachePaths))]
        public async Task A13d_a_cancel_nobody_marked_marks_SQL_Server_offline(string path)
        {
            var offline = await OfflineAfterAsync(path, BareCancel, CancelShaped);
            Assert.True(offline, $"{path}: a cancel nobody marked must count as before the lane (fail-safe, ruling F1).");
        }
    }
}
