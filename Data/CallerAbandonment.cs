/* In the name of God, the Merciful, the Compassionate */

using System;
using System.Collections.Concurrent;
using System.Threading;

namespace SQLTriage.Data
{
    /// <summary>
    /// Records which cancelled tokens were cancelled because their caller ABANDONED the load (a new user load, a
    /// navigation, the component's disposal), so a breaker can tell that from a load whose own DEADLINE elapsed.
    ///
    /// <para><b>INVARIANT B, the cancellation half (lane bundle-circuit-breaker-truth, fix round 1, ruling F1).</b> An
    /// abandoned load is not evidence about the server: it must not count as a FAILURE of the per-server Polly breaker,
    /// and it must not set the dashboard's offline flag. KNOWN LIMIT (ruling F2): Polly v8 records an outcome its
    /// ShouldHandle declines as a SUCCESS in its sampling window, so abandoned loads LOWER that breaker's failure ratio
    /// (pinned by CancelledLoadBreakerTests.F2_known_limit_abandoned_loads_count_as_successes_in_the_Polly_window). A load cancelled by the caller's own deadline (<c>CancelAfter</c>, the 30 s
    /// ceiling of <see cref="PeriodicRefreshGate.CreateTimerLoadSource"/>) IS evidence: the server did not answer in
    /// time, and it counts as it did before the lane. A cancelled token nobody marked counts too (fail-safe: a producer
    /// that does not mark keeps the behaviour from before the lane). The producer marks BEFORE it cancels, so the mark
    /// is in place when the cancellation's exception reaches a consumer. Producer: <see cref="PeriodicRefreshGate"/>.
    /// Consumers: <c>ResilienceService.GetServerPipeline</c> (ShouldHandle) and <c>CachingQueryExecutor.CountsAsOffline</c>.
    /// Rows A11-A13e: CancelledLoadBreakerTests; feed sites: BreakerFeedCensusTests.</para>
    ///
    /// <para>Tokens compare by their source, so a mark on a token matches every copy of it. Each mark prunes
    /// entries older than <see cref="Retention"/>, so the registry stays bounded (row A13e).</para>
    /// </summary>
    public static class CallerAbandonment
    {
        /// <summary>How long a mark is kept: far longer than any load waits for its exception to surface.</summary>
        internal static readonly TimeSpan Retention = TimeSpan.FromMinutes(5);

        private static readonly ConcurrentDictionary<CancellationToken, long> Marks = new();

        /// <summary>Records that <paramref name="token"/>'s caller abandoned its load. Call it BEFORE cancelling.
        /// A token that can never be cancelled is ignored.</summary>
        public static void Mark(CancellationToken token) => Mark(token, DateTime.UtcNow.Ticks);

        /// <summary><see cref="Mark(CancellationToken)"/> at a given clock (UTC ticks), so the pruning can be tested.</summary>
        internal static void Mark(CancellationToken token, long nowTicks)
        {
            if (!token.CanBeCanceled) return;
            Marks[token] = nowTicks;
            var cutoff = nowTicks - Retention.Ticks;
            foreach (var entry in Marks)
                if (entry.Value < cutoff) Marks.TryRemove(entry.Key, out _);
        }

        /// <summary>True only when <paramref name="token"/> is cancelled AND its caller marked it abandoned. A deadline,
        /// or a cancel nobody marked, is false: it counts.</summary>
        public static bool WasAbandoned(CancellationToken token)
            => token.IsCancellationRequested && Marks.ContainsKey(token);

        /// <summary>How many marks are held (row A13e).</summary>
        internal static int Count => Marks.Count;
    }
}
