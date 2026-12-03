/* In the name of God, the Merciful, the Compassionate */

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using Microsoft.Extensions.Logging;
using SQLTriage.Data;

namespace SQLTriage.Data.Services
{
    /// <summary>
    /// Singleton circuit breaker for per-server polling suppression.
    /// Prevents dead servers from generating thousands of errors per hour by
    /// applying exponential back-off after consecutive failures:
    ///   3 failures  → skip for 60 s
    ///   6 failures  → skip for 5 min
    ///  10 failures  → skip for 30 min (cap)
    /// Emits <see cref="AuditEventType.ServerCircuitOpened"/> and
    /// <see cref="AuditEventType.ServerCircuitClosed"/> once per state transition.
    /// </summary>
    public class ServerCircuitBreakerService
    {
        private readonly ILogger<ServerCircuitBreakerService> _logger;
        private readonly AuditLogService? _audit;

        // State is a struct; access is guarded by per-key locks stored in _locks.
        private readonly ConcurrentDictionary<string, ServerState> _states
            = new(StringComparer.OrdinalIgnoreCase);

        private readonly ConcurrentDictionary<string, object> _locks
            = new(StringComparer.OrdinalIgnoreCase);

        // Back-off schedule: (minConsecutiveFailures, retryDelay)
        private static readonly (int Threshold, TimeSpan Delay)[] BackOffSchedule =
        {
            (10, TimeSpan.FromMinutes(30)),
            ( 6, TimeSpan.FromMinutes(5)),
            ( 3, TimeSpan.FromSeconds(60)),
        };

        public ServerCircuitBreakerService(
            ILogger<ServerCircuitBreakerService> logger,
            AuditLogService? audit = null)
        {
            _logger = logger;
            _audit = audit;
        }

        /// <summary>
        /// Returns true if polling should proceed for the given server.
        /// Returns false (and logs at most once) when in back-off.
        /// </summary>
        public bool ShouldAttempt(string serverName)
        {
            var state = _states.GetOrAdd(serverName, _ => new ServerState());
            lock (GetLock(serverName))
            {
                if (state.ConsecutiveFailures == 0) return true;
                if (DateTime.UtcNow >= state.NextRetryAt) return true;

                // Still in back-off — no log spam; callers just get false.
                return false;
            }
        }

        /// <summary>
        /// Records a successful connection; resets the failure counter and
        /// emits <see cref="AuditEventType.ServerCircuitClosed"/> if the circuit was open.
        /// </summary>
        public void RecordSuccess(string serverName) => Close(serverName, holdCommandTimeoutBackOff: false);

        /// <summary>
        /// The one close: resets the failure counter, the back-off and the -2 flag, and emits
        /// <see cref="AuditEventType.ServerCircuitClosed"/> if the circuit was open. With
        /// <paramref name="holdCommandTimeoutBackOff"/> (<see cref="RecordReachabilityAnswer"/>, ruling R6) it does nothing
        /// when the last counted failure was a command timeout. The decision and the reset are ONE step under the lock
        /// (ruling F7), so a -2 failure counted between them cannot be wiped out; the log and the audit stay outside it.
        /// </summary>
        private void Close(string serverName, bool holdCommandTimeoutBackOff)
        {
            var state = _states.GetOrAdd(serverName, _ => new ServerState());
            bool wasOpen;
            lock (GetLock(serverName))
            {
                if (holdCommandTimeoutBackOff && state.LastCountedFailureWasCommandTimeout) return;
                wasOpen = state.ConsecutiveFailures >= BackOffSchedule[^1].Threshold;
                state.ConsecutiveFailures = 0;
                state.NextRetryAt = DateTime.MinValue;
                state.LastCountedFailureWasCommandTimeout = false;
            }

            if (wasOpen)
            {
                _logger.LogInformation(
                    "[CircuitBreaker] Server {Server} circuit CLOSED — polling resumed", serverName);
                _audit?.Enqueue(AuditEventType.ServerCircuitClosed, AuditSeverity.Info,
                    $"Server circuit closed for '{serverName}'; polling resumed.",
                    new Dictionary<string, string> { ["Server"] = serverName });
            }
        }

        /// <summary>
        /// Records a failed attempt against <paramref name="serverName"/>, with the exception that
        /// ended it. Applies back-off and emits <see cref="AuditEventType.ServerCircuitOpened"/> on
        /// the transition tick.
        ///
        /// <para><b>INVARIANT B (2026-09-19; stated for both breakers 2026-11-14).</b> Only a genuine no-answer
        /// counts, and a caller's own cancellation is never evidence. The cause is REQUIRED so that every caller
        /// hands it over and the compiler lists every caller; the decision is
        /// <see cref="ServerAnswerClassifier.Classify"/>'s, never the caller's.
        /// A cause that proves the server answered (a permission refusal, a user-defined
        /// <c>THROW</c>) is recorded as what it is, a success: the server is up and answering, and
        /// this breaker exists to back off from servers that do not answer. A caller that can prove
        /// a failure is its OWN (a query-orchestrator slot it could not get, its own delta code) must
        /// not call this method at all: our fault is not evidence about the server (invariant
        /// B-prime). No caller of this breaker can observe its own cancellation as a cause (each feed site's
        /// guard is named in BreakerFeedCensusTests). Census: ServerAnswerClassifierTests, BreakerFeedCensusTests.</para>
        /// </summary>
        public void RecordFailure(string serverName, Exception cause)
            => RecordFailure(serverName, cause, connectionWasOpen: false);

        /// <summary>
        /// <see cref="RecordFailure(string, Exception)"/> for a caller that knows whether its connection had OPENED
        /// when <paramref name="cause"/> was thrown. With <paramref name="connectionWasOpen"/> true, a statement error
        /// the server raised while running our query is an answer too (INV-R11b,
        /// <see cref="ServerAnswerClassifier.ServerAnswered(Exception?, bool)"/>); a command timeout and severity 20+
        /// still count, so a hung server is still backed off. Defect class refused-query-marks-server-offline (meta):
        /// a caller that opens a connection and then runs a statement passes the flag, set straight after the open.
        /// Census: RefusedQueryReachabilityCensusTests lists every caller of the one-argument form.
        /// </summary>
        public void RecordFailure(string serverName, Exception cause, bool connectionWasOpen)
        {
            // No caller of this breaker can observe its own cancellation (ruling C1), so NotEvidence cannot arise; any non-answer counts (fail-safe).
            if (ServerAnswerClassifier.Classify(cause, connectionWasOpen, callerCancelled: false) == ServerEvidence.Answered)
            {
                RecordSuccess(serverName);
                return;
            }

            var state = _states.GetOrAdd(serverName, _ => new ServerState());
            bool justOpened = false;
            TimeSpan backOffDelay = TimeSpan.Zero;

            lock (GetLock(serverName))
            {
                state.ConsecutiveFailures++;
                state.LastCountedFailureWasCommandTimeout = IsCommandTimeout(cause);
                var prevNextRetry = state.NextRetryAt;

                // Determine applicable back-off tier.
                TimeSpan newDelay = TimeSpan.Zero;
                foreach (var (threshold, delay) in BackOffSchedule)
                {
                    if (state.ConsecutiveFailures >= threshold)
                    {
                        newDelay = delay;
                        break;
                    }
                }

                if (newDelay > TimeSpan.Zero)
                {
                    state.NextRetryAt = DateTime.UtcNow.Add(newDelay);
                    backOffDelay = newDelay;
                    // "Just opened" = first tick that puts us into back-off
                    justOpened = prevNextRetry == DateTime.MinValue || prevNextRetry < DateTime.UtcNow;
                }
            }

            if (justOpened && backOffDelay > TimeSpan.Zero)
            {
                var nextRetry = state.NextRetryAt;
                _logger.LogInformation(
                    "[CircuitBreaker] Server {Server} circuit OPENED after {N} failures. " +
                    "Next retry at {NextRetry} (back-off {Delay})",
                    serverName, state.ConsecutiveFailures,
                    TimeText.Utc(nextRetry, "HH:mm:ss"), backOffDelay);

                _audit?.Enqueue(AuditEventType.ServerCircuitOpened, AuditSeverity.Warning,
                    $"Server circuit opened for '{serverName}' after {state.ConsecutiveFailures} consecutive failures.",
                    new Dictionary<string, string>
                    {
                        ["Server"] = serverName,
                        ["ConsecutiveFailures"] = state.ConsecutiveFailures.ToString(),
                        ["BackOffSeconds"] = ((int)backOffDelay.TotalSeconds).ToString(),
                        ["NextRetryAt"] = nextRetry.ToString("o")
                    });
            }
        }

        /// <summary>
        /// The connectivity check's <c>SELECT 1</c> COMPLETED against <paramref name="serverName"/>: the server answered
        /// (INVARIANT B, M2 of lane bundle-circuit-breaker-truth). It closes the breaker in that same call, so every other
        /// alert for the server is attempted no later than the next cycle, at any tier (60 s, 5 min, 30 min); it is
        /// <see cref="RecordSuccess"/>.
        ///
        /// <para><b>EXCEPT after a command timeout (ruling R6).</b> When the last COUNTED failure was a command timeout
        /// (-2, <see cref="ServerAnswerClassifier.CommandTimeoutNumber"/>), the breaker is backing off a BUSY server on
        /// purpose (R8 of lane alerts-blind-under-load; live guard AlertQueryBudgetTests), and a busy server still answers a
        /// trivial <c>SELECT 1</c>. Closing on it every cycle would put the full alert load back on a server that is
        /// already too busy to answer it, so this method then does nothing and the back-off holds. A dead server that
        /// comes back is what this method is for, and its failures are not -2. Rows C1-C9:
        /// InstanceUnreachableBreakerBypassTests.</para>
        /// </summary>
        public void RecordReachabilityAnswer(string serverName) => Close(serverName, holdCommandTimeoutBackOff: true);

        /// <summary>True when any entry of a SqlException cause is a command timeout (-2).</summary>
        private static bool IsCommandTimeout(Exception cause)
        {
            if (cause is not Microsoft.Data.SqlClient.SqlException sql) return false;
            foreach (Microsoft.Data.SqlClient.SqlError e in sql.Errors)
                if (e.Number == ServerAnswerClassifier.CommandTimeoutNumber) return true;
            return false;
        }

        private object GetLock(string serverName)
            => _locks.GetOrAdd(serverName, _ => new object());

        private sealed class ServerState
        {
            public int ConsecutiveFailures { get; set; }
            public DateTime NextRetryAt { get; set; } = DateTime.MinValue;

            /// <summary>Set on every COUNTED failure: true when its cause carried a command timeout (-2), else false.
            /// Cleared by RecordSuccess. Read by RecordReachabilityAnswer (ruling R6).</summary>
            public bool LastCountedFailureWasCommandTimeout { get; set; }
        }
    }
}
