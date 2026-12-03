/* In the name of God, the Merciful, the Compassionate */

using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using Polly.CircuitBreaker;
using SQLTriage.Data;
using SQLTriage.Data.Caching;
using SQLTriage.Data.Services;
using Xunit;
using Xunit.Abstractions;

namespace SQLTriage.Tests
{
    /// <summary>
    /// STRUCTURAL census of every breaker FEED site (lane bundle-circuit-breaker-truth, 2026-11-14; rulings C3, C6, C11).
    /// INVARIANT B, stated once for both breakers (ServerAnswerClassifier.Classify): a breaker counts an outcome against a
    /// server only when the server did not answer AND the caller did not cancel. Every place that can feed a breaker must
    /// therefore say how a caller's own cancellation is kept out of it, and this class makes it say so.
    ///
    /// <para><b>What it reads.</b> The compiled IL of the product assembly (LoopbackTrustIl.CallsTo: every
    /// call/callvirt/newobj, resolved, attributed to the method a developer wrote), never characters. A feed site is:
    /// <list type="bullet">
    /// <item>every <c>newobj</c> of a Polly <c>CircuitBreakerStrategyOptions</c> (a breaker's options; its ShouldHandle is the
    /// decision);</item>
    /// <item>every call whose declaring type is <see cref="ServerCircuitBreakerService"/> and whose name is
    /// <c>RecordFailure</c> (either overload);</item>
    /// <item>every call to <see cref="AlertEvaluationService.ServerReachabilityProbe.MarkFailed"/> (the probe's cause reaches the
    /// breaker through ApplyBreakerOutcome);</item>
    /// <item>every call to <see cref="CacheStateTracker.RecordFailure"/> (the dashboard's offline flag, ruling C11).</item>
    /// </list>
    /// Sites are keyed (feed, <c>Type::Method</c>) with the NUMBER of call sites in that method, and compared BOTH WAYS with
    /// <see cref="Table"/> (ruling F5): a new feed site is red until it is added with its guard, a second feed call inside a
    /// method already in the table is red until its row's count is raised (and its guard re-read), and a row or a call the IL
    /// no longer has is red until it is removed.</para>
    ///
    /// <para><b>The guard kinds.</b> <c>predicate</c>: the site passes a callerCancelled read from the caller's token
    /// (CallerAbandonment.WasAbandoned: abandoned, not a deadline) to ServerAnswerClassifier. <c>catch-filter</c>: the enclosing or an earlier sibling catch filters on the caller's token (line
    /// named). <c>delegates</c>: it only forwards to an enumerated site. <c>uncancellable</c>: the site's SQL is never handed a
    /// caller token (line named). <c>orchestrator-cancels</c>: a caller cancel becomes a cancelled task, never a result.
    /// The guard is the table's claim; the BEHAVIOUR is pinned by CancelledLoadBreakerTests and
    /// InstanceUnreachableBreakerBypassTests, and the census checks the SET and the per-method call counts.</para>
    ///
    /// <para><b>It pins numbers about the product</b> (each method's feed-call count, ruling F5), so it refuses a build
    /// configuration those counts were not frozen in (ProductAssemblyBuildConfiguration; ProductCountGuardCensusTests).</para>
    /// </summary>
    public sealed class BreakerFeedCensusTests
    {
        private readonly ITestOutputHelper _out;
        public BreakerFeedCensusTests(ITestOutputHelper output) => _out = output;

        internal const string PollyOptions = "Polly CircuitBreakerStrategyOptions";
        internal const string AlertBreaker = "ServerCircuitBreakerService.RecordFailure";
        internal const string ProbeFailed = "ServerReachabilityProbe.MarkFailed";
        internal const string CacheOffline = "CacheStateTracker.RecordFailure";

        private static bool IsFeed(MethodBase m, string feed) => feed switch
        {
            PollyOptions => m is ConstructorInfo && m.DeclaringType is { } t && t.Namespace == typeof(CircuitBreakerStrategyOptions).Namespace
                            && t.Name.StartsWith(nameof(CircuitBreakerStrategyOptions), StringComparison.Ordinal),
            AlertBreaker => m.DeclaringType == typeof(ServerCircuitBreakerService) && m.Name == nameof(ServerCircuitBreakerService.RecordFailure),
            ProbeFailed => m.DeclaringType == typeof(AlertEvaluationService.ServerReachabilityProbe)
                           && m.Name == nameof(AlertEvaluationService.ServerReachabilityProbe.MarkFailed),
            CacheOffline => m.DeclaringType == typeof(CacheStateTracker) && m.Name == nameof(CacheStateTracker.RecordFailure),
            _ => throw new ArgumentOutOfRangeException(nameof(feed)),
        };

        internal static readonly string[] Feeds = { PollyOptions, AlertBreaker, ProbeFailed, CacheOffline };

        /// <summary>Every feed site, with its guard and its number of call sites in that method. Lines are at the lane's tip
        /// (information); the key AND the call count are what is compared (ruling F5).</summary>
        internal static readonly (string Feed, string Key, int Calls, string Guard, string Line, string Why)[] Table =
        {
            (PollyOptions, "ResilienceService::GetServerPipeline", 1, "predicate", "Data/ResilienceService.cs:82",
                "ShouldHandle asks ServerAnswerClassifier.CountsAgainstServer with callerCancelled = CallerAbandonment.WasAbandoned("
                + "args.Context.CancellationToken), the caller's token: an abandoned load is not counted, a deadline is "
                + "(CancelledLoadBreakerTests A1, A6 premise, A11, A13a-A13d)"),
            (AlertBreaker, "AlertEvaluationService::ApplyBreakerOutcome", 1, "delegates", "Data/Services/AlertEvaluationService.cs:1977",
                "forwards the probe's cause; the probe is fed only by the MarkFailed sites below"),
            (AlertBreaker, "AlertEvaluationService::ApplyOrchestratorFailure", 1, "orchestrator-cancels", "Data/Scheduling/QueryOrchestrator.cs:438",
                "a caller cancel is TrySetCanceled on the request's task (also :165, :503), never a QueryResult, so result.Exception "
                + "is never the caller's cancellation (ruling C1)"),
            (AlertBreaker, "ConnectionHealthService::CheckServerAsync", 1, "catch-filter", "Data/Services/ConnectionHealthService.cs:309",
                "catch (OperationCanceledException) when (outerCt.IsCancellationRequested) rethrows ahead of the broad catch; the "
                + "CancelAfter(6 s) OCE that does reach it is a hung server (row B8)"),
            (AlertBreaker, "WaitStatsService::LoopAsync", 1, "catch-filter", "Data/Services/WaitStatsService.cs:144",
                "catch (Exception) when (ct.IsCancellationRequested) returns ahead of the SqlException catch"),
            (AlertBreaker, "ServerCircuitBreakerService::RecordFailure", 1, "delegates", "Data/Services/ServerCircuitBreakerService.cs:113",
                "the two-argument overload forwards to the three-argument one"),
            (ProbeFailed, "AlertEvaluationService::EvaluateAlertOnServerAsync", 2, "uncancellable",
                "Data/Services/AlertQueryBudget.cs:161-166; Data/Services/AlertEvaluationService.cs:3525",
                "both sites (the under-load -2 and the SqlException catch): the cycle token is never handed to the driver or the "
                + "rent, so no exception here is the caller's cancellation (ruling C1)"),
            (CacheOffline, "CachingQueryExecutor::ExecuteQueryInternalAsync", 1, "predicate", "Data/Caching/CachingQueryExecutor.cs:379",
                "CountsAsOffline(ex, cancellationToken): Classify(..., callerCancelled: CallerAbandonment.WasAbandoned(the method's "
                + "token)) != NotEvidence (A8/A9, A12, A13a-A13d)"),
            (CacheOffline, "CachingQueryExecutor::DeltaFetchTimeSeriesAsync", 1, "predicate", "Data/Caching/CachingQueryExecutor.cs:545",
                "CountsAsOffline(ex, cancellationToken)"),
            (CacheOffline, "CachingQueryExecutor::FullFetchTimeSeriesAsync", 1, "predicate", "Data/Caching/CachingQueryExecutor.cs:635",
                "CountsAsOffline(ex, cancellationToken)"),
            (CacheOffline, "CachingQueryExecutor::FetchWithFallbackBarGaugeAsync", 1, "predicate", "Data/Caching/CachingQueryExecutor.cs:705",
                "CountsAsOffline(ex, cancellationToken)"),
            (CacheOffline, "CachingQueryExecutor::FetchWithFallbackCheckStatusAsync", 1, "predicate", "Data/Caching/CachingQueryExecutor.cs:764",
                "CountsAsOffline(ex, cancellationToken)"),
        };

        private static readonly HashSet<string> GuardKinds = new(StringComparer.Ordinal)
            { "predicate", "catch-filter", "delegates", "uncancellable", "orchestrator-cancels" };

        [Fact]
        public void Every_breaker_feed_site_in_the_product_is_in_the_table_with_its_guard_and_every_row_is_in_the_product()
        {
            ProductAssemblyBuildConfiguration.RequireTheBuildConfigurationTheseNumbersWereFrozenIn(
                typeof(ServerCircuitBreakerService).Assembly, _out,
                "the per-method breaker feed-call counts in BreakerFeedCensusTests.Table (bundle-circuit-breaker-truth 2026-11-14, Release)");
            var found = new Dictionary<(string Feed, string Key), int>();
            foreach (var feed in Feeds)
            {
                var sites = LoopbackTrustIl.CallsTo(m => IsFeed(m, feed));
                var perKey = sites.GroupBy(s => s.Key, StringComparer.Ordinal).OrderBy(g => g.Key, StringComparer.Ordinal).ToList();
                _out.WriteLine($"{feed}: {sites.Count} call site(s) in {perKey.Count} method(s): "
                    + string.Join(", ", perKey.Select(g => $"{g.Key} x{g.Count()}")));
                foreach (var g in perKey) found[(feed, g.Key)] = g.Count();
            }
            _out.WriteLine($"total: {found.Count} (feed, method) sites, {found.Values.Sum()} call sites");

            Assert.All(Table, r => Assert.True(GuardKinds.Contains(r.Guard), $"{r.Feed} {r.Key}: unknown guard kind '{r.Guard}'"));
            var named = Table.Select(r => (r.Feed, r.Key)).ToHashSet();
            Assert.True(named.Count == Table.Length, "BreakerFeedCensusTests.Table names a (feed, method) twice");

            var unnamed = found.Keys.Except(named).OrderBy(x => x.Feed).ThenBy(x => x.Key).ToList();
            Assert.True(unnamed.Count == 0,
                "INVARIANT B: these methods feed a breaker and are not in BreakerFeedCensusTests.Table. A caller's own cancellation "
                + "must never count against a server: pass callerCancelled from the caller's token to ServerAnswerClassifier.Classify "
                + "(or filter the catch on it), then add the row with its guard: "
                + string.Join("; ", unnamed.Select(x => x.Feed + " in " + x.Key)));

            var stale = named.Except(found.Keys).OrderBy(x => x.Feed).ThenBy(x => x.Key).ToList();
            Assert.True(stale.Count == 0, "BreakerFeedCensusTests.Table names a feed site the IL no longer has (remove it): "
                + string.Join("; ", stale.Select(x => x.Feed + " in " + x.Key)));

            // Ruling F5: the number of feed calls per method, both ways. A NEW unguarded feed call inside a method that is
            // already in the table is otherwise invisible to a (feed, method) key.
            var miscounted = Table.Where(r => found.TryGetValue((r.Feed, r.Key), out var n) && n != r.Calls)
                .Select(r => $"{r.Feed} in {r.Key}: the table says {r.Calls}, the IL has {found[(r.Feed, r.Key)]}").ToList();
            Assert.True(miscounted.Count == 0,
                "INVARIANT B: a method's number of breaker feed calls changed. Re-read each call's guard against a caller's own "
                + "abandonment, then set the row's count: " + string.Join("; ", miscounted));
        }

        [Fact]
        public void The_walk_sees_every_feed_kind_when_it_exists()
        {
            var testAsm = typeof(BreakerFeedCensusTests).Assembly;
            foreach (var feed in Feeds)
                Assert.Contains(LoopbackTrustIl.CallsTo(testAsm, m => IsFeed(m, feed)),
                    s => s.Key == nameof(BreakerFeedCensusSpecimen) + "::" + nameof(BreakerFeedCensusSpecimen.Feeds));
        }
    }

    /// <summary>Positive specimens for BreakerFeedCensusTests: compiled, never called.</summary>
    internal static class BreakerFeedCensusSpecimen
    {
        internal static object Feeds(ServerCircuitBreakerService b, AlertEvaluationService.ServerReachabilityProbe p, CacheStateTracker t, Exception ex)
        {
            b.RecordFailure("specimen", ex);
            p.MarkFailed(ex);
            t.RecordFailure();
            return new CircuitBreakerStrategyOptions();
        }
    }
}
