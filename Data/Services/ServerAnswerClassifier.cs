/* In the name of God, the Merciful, the Compassionate */

using System;
using Microsoft.Data.SqlClient;

namespace SQLTriage.Data.Services
{
    /// <summary>
    /// THE ONE place that decides whether a failure means "the server did not answer".
    ///
    /// <para><b>INVARIANT B (lane alert-correctness, 2026-09-19).</b> "The server refused me" and
    /// "the server answered with an error" are not "the server did not answer". Only a genuine
    /// no-answer counts toward opening <see cref="ServerCircuitBreakerService"/>, or marks a server
    /// Unreachable. Every breaker failure carries its cause
    /// (<see cref="ServerCircuitBreakerService.RecordFailure(string, Exception)"/>), and the breaker
    /// asks THIS class about it. Nothing classifies for itself.</para>
    ///
    /// <para><b>THE RULE.</b> The server answered when the cause is a <see cref="SqlException"/> and
    /// EVERY entry in its <see cref="SqlException.Errors"/> is below severity 20 AND is either a
    /// permission refusal (229, 262, 297, 300) or a user-defined error (number 50000 or above, the range
    /// <c>THROW</c> requires). Everything else did not answer, which is the behaviour before this
    /// class existed. Measured on this box 2026-09-19 with SqlClient 6.17.26253.4 against
    /// <c>.\NEW2022</c> and <c>.\OLD2017</c> under <c>EXECUTE AS LOGIN = 'sqlt_plain'</c>:</para>
    /// <list type="bullet">
    /// <item>A VIEW SERVER STATE denial is ONE exception carrying 300 (severity 14) and then 297
    /// (severity 16), so <c>.Number</c> reads 300. That is why every entry is read, never
    /// <c>.Number</c> alone.</item>
    /// <item>229 (severity 14) for an object permission; 297 alone (severity 16) for the
    /// <c>index_fragmentation</c> query; <c>THROW 50001</c> arrives as 50001, severity 16.</item>
    /// <item>262 (severity 14) then 297 (severity 16) for the <c>sys.dm_hadr_*</c> views (measured
    /// 2026-09-24 on <c>.\OLD2017</c> and <c>.\NEW2022</c> as <c>sqlt_plain</c>, on instances that are not
    /// HADR-enabled; lane vss-blind-alerts). Without 262 here, a login without VIEW SERVER STATE on an
    /// HADR-enabled server would make the ag_* alerts' refusals count as breaker failures.</item>
    /// <item>A COMMAND TIMEOUT is number -2, severity 11. It is not in the answered set, so a hung
    /// server stays a breaker failure and is still backed off.</item>
    /// <item>No answer at all is severity 20: 11001 for an unresolvable name, 258 or 1225 for a dead
    /// port depending on the connect timeout. The rule keys on "not in the answered set" and on
    /// severity 20 or above, never on one transport number.</item>
    /// </list>
    ///
    /// <para><b>WHY REFUSED MEANS REACHED.</b> The breaker exists to back off from servers that do
    /// not answer. A login without VIEW SERVER STATE is refused by most standard alert queries (42 of
    /// 65 on NEW2022 on 2026-09-18). Before this class every refusal was a breaker failure, so three
    /// in a row suppressed polling of a healthy server. A refusal is still an evaluation failure: the
    /// alert reads Unknown, and that is the caller's job, not this class's.</para>
    ///
    /// <para><b>NOT DECIDED HERE: whose fault a NON-SQL exception is.</b> That depends on where it was
    /// thrown, which only the call site knows. A slot the query orchestrator could not grant is ours
    /// (<see cref="SQLTriage.Data.Scheduling.QueryResult.FailedBeforeWorkStarted"/>), while a
    /// <c>CancelAfter</c> on a login turns a HUNG server into an <see cref="OperationCanceledException"/>
    /// that is a genuine no-answer (ConnectionHealthService). So a non-SQL cause reaching the breaker
    /// is a failure here, and a caller that can prove the exception is its own does not call the
    /// breaker at all (invariant B-prime).</para>
    ///
    /// <para><b>THE RULE ON AN OPEN CONNECTION (INV-R11b, ledger row 11, lane service-first-U2).</b> The
    /// two-argument overload adds one case for the alert evaluator's standard path: once the connection
    /// has OPENED, an error the server raised while running our statement (a conversion error, a divide by
    /// zero, a missing object) is an answer, because the server is up and ran it. A command timeout (-2)
    /// and severity 20 or above still count as no answer. Before the connection opened, the one-argument
    /// rule applies unchanged, so a login failure (18456) is still a breaker failure.</para>
    ///
    /// <para>Census: ServerAnswerClassifierTests (the rule, with SqlExceptions built through
    /// SqlClient's own factory) and ServerAnswerClassifierLiveTests (the same rule against
    /// exceptions the two local servers really raise). The breaker's callers are enumerated by the
    /// compiler: <c>RecordFailure</c> has no overload without a cause. Every breaker FEED site (the Polly
    /// breaker's options, every <c>RecordFailure</c> and <c>MarkFailed</c> call, every
    /// <c>CacheStateTracker.RecordFailure</c> call) is enumerated from the product IL by BreakerFeedCensusTests,
    /// with the guard that keeps a caller's own cancellation out of it.</para>
    /// </summary>
    public static class ServerAnswerClassifier
    {
        private static readonly int[] RefusalNumbers = { 229, 262, 297, 300 };

        /// <summary>Permission refusals the server sends when it answered and said no. PROVED live.</summary>
        public static System.Collections.Generic.IReadOnlyList<int> PermissionRefusalNumbers => RefusalNumbers;

        /// <summary>The first user-defined error number. <c>THROW</c> requires 50000 or above.</summary>
        public const int FirstUserDefinedErrorNumber = 50000;

        /// <summary>Severity 20 and above is a fatal error: the connection is gone.</summary>
        public const byte FirstFatalSeverity = 20;

        /// <summary>True when <paramref name="cause"/> proves the server answered. See the class
        /// summary for the rule and the measurements behind it.</summary>
        public static bool ServerAnswered(Exception? cause)
        {
            if (cause is not SqlException sql) return false;
            if (sql.Errors.Count == 0) return false;

            foreach (SqlError error in sql.Errors)
            {
                if (!IsAnsweredError(error.Number, error.Class)) return false;
            }
            return true;
        }

        /// <summary>A command timeout: SqlClient reports it as number -2, severity 11.</summary>
        public const int CommandTimeoutNumber = -2;

        /// <summary>INV-R11b (ledger row 11). With connectionWasOpen, an error the server raised while running our
        /// statement is an answer (a conversion error, a divide by zero, a missing object), unless it is a command
        /// timeout or severity 20+. Before the connection opened, the one-argument rule applies unchanged.</summary>
        public static bool ServerAnswered(Exception? cause, bool connectionWasOpen)
        {
            if (ServerAnswered(cause)) return true;
            if (!connectionWasOpen || cause is not SqlException sql || sql.Errors.Count == 0) return false;
            foreach (SqlError e in sql.Errors)
                if (e.Class >= FirstFatalSeverity || e.Number == CommandTimeoutNumber) return false;
            return true;
        }

        /// <summary>True when <paramref name="cause"/> carries an error of severity 20 or above: the connection is gone.
        /// The open-connection reachability decisions (SqlTopologyProbe.ApplyProbeOutcome) read it to tell a broken
        /// connection from a command timeout, which both fail <see cref="ServerAnswered(Exception?, bool)"/>.</summary>
        public static bool ConnectionLost(Exception? cause)
        {
            if (cause is not SqlException sql) return false;
            foreach (SqlError e in sql.Errors)
                if (e.Class >= FirstFatalSeverity) return true;
            return false;
        }

        /// <summary>
        /// <b>INVARIANT B, for BOTH breakers</b> (the Polly per-server pipeline in <c>ResilienceService.GetServerPipeline</c>
        /// and <see cref="ServerCircuitBreakerService"/>; lane bundle-circuit-breaker-truth, 2026-11-14): a breaker counts an
        /// outcome against a server only when the server did not answer AND the caller did not abandon the load. A
        /// caller's abandonment (a new load, a navigation, the component's disposal: <c>SQLTriage.Data.CallerAbandonment</c>)
        /// is not evidence about the server, and neither is an answer the server gave (a refusal, a <c>THROW</c>, a
        /// statement error on an open connection). A load cancelled by the caller's own DEADLINE is NOT an abandonment: the
        /// server did not answer in time, and the caller passes <paramref name="callerCancelled"/> false for it (fix round 1,
        /// ruling F1). A completed answer from the server closes the alert/health breaker at once, from any feed, including
        /// the connectivity check's <c>SELECT 1</c> (<see cref="ServerCircuitBreakerService.RecordReachabilityAnswer"/>),
        /// except a busy server's -2 back-off (ruling R6, <see cref="ServerCircuitBreakerService.RecordReachabilityAnswer"/>).
        /// The decision is THIS method's (and <see cref="CountsAgainstServer"/>'s), never a call site's.
        /// <list type="bullet">
        /// <item><see cref="ServerEvidence.NotEvidence"/> when <paramref name="callerCancelled"/> (the caller abandoned the
        /// load): whatever the exception says, it was raised because WE stopped waiting (an abandoned page load arrives as
        /// SqlException 0, class 11).</item>
        /// <item><see cref="ServerEvidence.Answered"/> when <see cref="ServerAnswered(Exception?, bool)"/>.</item>
        /// <item><see cref="ServerEvidence.NoAnswer"/> otherwise.</item>
        /// </list>
        /// <para><b>Known limit (ruling F2).</b> "Not counted" differs by breaker. The alert/health breaker truly ignores
        /// <see cref="ServerEvidence.NotEvidence"/>. The Polly per-server breaker cannot: Polly v8 records an outcome its
        /// ShouldHandle declines as a SUCCESS in its sampling window, so <see cref="ServerEvidence.Answered"/> and
        /// <see cref="ServerEvidence.NotEvidence"/> outcomes lower that breaker's failure ratio (pinned by
        /// CancelledLoadBreakerTests.F2_known_limit_abandoned_loads_count_as_successes_in_the_Polly_window).</para>
        /// Census: BreakerFeedCensusTests (every feed site, from the product IL, with its guard);
        /// rows: ServerAnswerClassifierTests, CancelledLoadBreakerTests, InstanceUnreachableBreakerBypassTests.
        /// </summary>
        public static ServerEvidence Classify(Exception? cause, bool connectionWasOpen, bool callerCancelled)
        {
            if (callerCancelled) return ServerEvidence.NotEvidence;
            return ServerAnswered(cause, connectionWasOpen) ? ServerEvidence.Answered : ServerEvidence.NoAnswer;
        }

        /// <summary>True only for <see cref="ServerEvidence.NoAnswer"/>: the one outcome a breaker may count. INVARIANT B
        /// (see <see cref="Classify"/>); census BreakerFeedCensusTests.</summary>
        public static bool CountsAgainstServer(Exception? cause, bool connectionWasOpen, bool callerCancelled)
            => Classify(cause, connectionWasOpen, callerCancelled) == ServerEvidence.NoAnswer;

        /// <summary>The per-entry rule, exposed so the rule itself can be tested entry by entry.</summary>
        internal static bool IsAnsweredError(int number, byte severity)
        {
            if (severity >= FirstFatalSeverity) return false;
            if (number >= FirstUserDefinedErrorNumber) return true;
            return Array.IndexOf(RefusalNumbers, number) >= 0;
        }
    }

    /// <summary>What one failure says about the server (<see cref="ServerAnswerClassifier.Classify"/>, INVARIANT B).</summary>
    public enum ServerEvidence
    {
        /// <summary>The server answered (a refusal, a <c>THROW</c>, a statement error on an open connection).</summary>
        Answered,
        /// <summary>The server did not answer: the only outcome a breaker counts.</summary>
        NoAnswer,
        /// <summary>The caller abandoned the load: nothing was learned about the server. The alert/health breaker ignores
        /// it; the Polly breaker records it as a success in its sampling window (known limit, ruling F2).</summary>
        NotEvidence,
    }
}
