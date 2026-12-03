/* In the name of God, the Merciful, the Compassionate */

// INVARIANT B (lane alert-correctness, 2026-09-19): "the server refused me" / "the server answered
// with an error" is not "the server did not answer". Only a genuine no-answer counts toward opening
// the circuit breaker or marks a server Unreachable. ServerAnswerClassifier is the ONE place that
// decides; ServerCircuitBreakerService.RecordFailure(serverName, cause) and
// AlertEvaluationService.ServerReachabilityProbe.MarkFailed(cause) both ask it. Since lane bundle-circuit-breaker-truth
// (2026-11-14) the rule also says a caller's own cancellation is never evidence (ServerAnswerClassifier.Classify), for both
// breakers; the feed sites are enumerated by BreakerFeedCensusTests.
//
// The exceptions here are REAL Microsoft.Data.SqlClient.SqlException instances built through
// SqlClient's own internal factory, SqlException.CreateException(SqlErrorCollection, string), the
// same path the driver uses, with the numbers and severities MEASURED on this box on 2026-09-19
// against .\NEW2022 and .\OLD2017. The live twin of this class, ServerAnswerClassifierLiveTests,
// takes the same exceptions from the two local servers and re-measures them on every armed run.

using System;
using System.Collections.Generic;
using System.Reflection;
using System.Threading.Tasks;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Logging.Abstractions;
using SQLTriage.Data.Services;
using Xunit;

namespace SQLTriage.Tests
{
    public class ServerAnswerClassifierTests
    {
        /// <summary>Builds a real SqlException carrying every (number, severity) given, in order.</summary>
        internal static SqlException MakeSqlException(params (int Number, byte Severity)[] errors)
        {
            var asm = typeof(SqlException).Assembly;
            var collectionType = asm.GetType("Microsoft.Data.SqlClient.SqlErrorCollection")
                ?? throw new InvalidOperationException("SqlErrorCollection not found: SqlClient internal shape changed.");
            var errorType = asm.GetType("Microsoft.Data.SqlClient.SqlError")
                ?? throw new InvalidOperationException("SqlError not found: SqlClient internal shape changed.");
            var collection = Activator.CreateInstance(collectionType, nonPublic: true)
                ?? throw new InvalidOperationException("Could not construct SqlErrorCollection.");
            var add = collectionType.GetMethod("Add", BindingFlags.NonPublic | BindingFlags.Instance)
                ?? throw new InvalidOperationException("SqlErrorCollection.Add not found.");
            var ctor = errorType.GetConstructor(
                BindingFlags.NonPublic | BindingFlags.Instance, null,
                new[] { typeof(int), typeof(byte), typeof(byte), typeof(string), typeof(string), typeof(string), typeof(int), typeof(Exception) },
                null)
                ?? throw new InvalidOperationException("SqlError(int,byte,byte,string,string,string,int,Exception) not found.");

            foreach (var (number, severity) in errors)
            {
                // (infoNumber, errorState, errorClass, server, message, procedure, lineNumber, exception)
                var error = ctor.Invoke(new object?[] { number, (byte)1, severity, "ac-l1-test", $"error {number}", "", 1, null });
                add.Invoke(collection, new[] { error });
            }

            var create = typeof(SqlException).GetMethod("CreateException",
                BindingFlags.NonPublic | BindingFlags.Static, null, new[] { collectionType, typeof(string) }, null)
                ?? throw new InvalidOperationException("SqlException.CreateException(SqlErrorCollection,string) not found.");
            return (SqlException)create.Invoke(null, new[] { collection, (object)"" })!;
        }

        private static ServerCircuitBreakerService NewBreaker()
            => new(NullLogger<ServerCircuitBreakerService>.Instance, audit: null);

        // ── The rule, entry by entry ────────────────────────────────────────────

        public static IEnumerable<object[]> Answered() => new[]
        {
            new object[] { "VIEW SERVER STATE denial: 300 then 297 in ONE exception (measured)", new[] { 300, 14, 297, 16 } },
            new object[] { "object permission 229 (measured)", new[] { 229, 14 } },
            new object[] { "297 alone, index_fragmentation (measured)", new[] { 297, 16 } },
            new object[] { "dm_hadr denial: 262 then 297 (measured)", new[] { 262, 14, 297, 16 } },
            new object[] { "THROW 50001 (measured)", new[] { 50001, 16 } },
            new object[] { "the first user-defined number", new[] { 50000, 16 } },
            new object[] { "two refusals in one batch", new[] { 229, 14, 229, 14 } },
        };

        public static IEnumerable<object[]> DidNotAnswer() => new[]
        {
            new object[] { "COMMAND TIMEOUT -2, severity 11 (measured): a hung server must stay backed off", new[] { -2, 11 } },
            new object[] { "unresolvable name 11001, severity 20 (measured)", new[] { 11001, 20 } },
            new object[] { "dead port 258, severity 20 (measured, connect timeout 5)", new[] { 258, 20 } },
            new object[] { "dead port 1225, severity 20 (measured, connect timeout 15)", new[] { 1225, 20 } },
            new object[] { "login refused 18456 (ruled: stays a failure)", new[] { 18456, 14 } },
            new object[] { "database unavailable at login 4060 then 18456", new[] { 4060, 11, 18456, 14 } },
            new object[] { "a refusal mixed with a login failure: EVERY entry must be answered", new[] { 300, 14, 297, 16, 18456, 14 } },
            new object[] { "one below the user-defined range", new[] { 49999, 16 } },
            new object[] { "a user-defined error raised at a fatal severity", new[] { 50001, 20 } },
            new object[] { "a permission number at a fatal severity", new[] { 229, 20 } },
            new object[] { "an informational line with the refusal (not proved to occur; kept strict)", new[] { 0, 0, 229, 14 } },
        };

        private static (int, byte)[] Pairs(int[] flat)
        {
            var list = new List<(int, byte)>();
            for (var i = 0; i < flat.Length; i += 2) list.Add((flat[i], (byte)flat[i + 1]));
            return list.ToArray();
        }

        [Theory]
        [MemberData(nameof(Answered))]
        public void A_server_that_refused_or_answered_with_an_error_answered(string why, int[] flat)
        {
            var ex = MakeSqlException(Pairs(flat));
            Assert.True(ServerAnswerClassifier.ServerAnswered(ex), why);
        }

        [Theory]
        [MemberData(nameof(DidNotAnswer))]
        public void Anything_else_did_not_answer(string why, int[] flat)
        {
            var ex = MakeSqlException(Pairs(flat));
            Assert.False(ServerAnswerClassifier.ServerAnswered(ex), why);
        }

        [Fact]
        public void The_first_entry_alone_never_decides()
        {
            // .Number reads the FIRST entry. A rule keyed on it would call this exception answered.
            var ex = MakeSqlException((300, 14), (18456, 14));
            Assert.Equal(300, ex.Number);
            Assert.False(ServerAnswerClassifier.ServerAnswered(ex));
        }

        [Fact]
        public void A_non_sql_cause_is_not_proof_the_server_answered()
        {
            Assert.False(ServerAnswerClassifier.ServerAnswered(null));
            Assert.False(ServerAnswerClassifier.ServerAnswered(new TimeoutException("slot")));
            Assert.False(ServerAnswerClassifier.ServerAnswered(new OperationCanceledException("CancelAfter on a hung login")));
            Assert.False(ServerAnswerClassifier.ServerAnswered(new InvalidOperationException("ours")));
            // A SqlException wrapped by someone else is not unwrapped: the answered set is not widened on a guess.
            Assert.False(ServerAnswerClassifier.ServerAnswered(new InvalidOperationException("wrapped", MakeSqlException((229, 14)))));
        }

        // ── The breaker asks the classifier ─────────────────────────────────────

        [Fact]
        public void The_breaker_never_opens_on_refusals_from_a_healthy_server()
        {
            var breaker = NewBreaker();
            const string server = "healthy-but-refusing";

            for (var i = 0; i < 12; i++)
            {
                breaker.RecordFailure(server, MakeSqlException((300, 14), (297, 16)));
                Assert.True(breaker.ShouldAttempt(server), $"refusal {i + 1}: a server that answered was backed off");
            }
        }

        [Fact]
        public void The_breaker_still_opens_on_three_command_timeouts_and_on_three_dead_transports()
        {
            var timeouts = NewBreaker();
            for (var i = 0; i < 3; i++) timeouts.RecordFailure("hung", MakeSqlException((-2, 11)));
            Assert.False(timeouts.ShouldAttempt("hung"), "a hung server must still be backed off");

            var dead = NewBreaker();
            for (var i = 0; i < 3; i++) dead.RecordFailure("dead", MakeSqlException((11001, 20)));
            Assert.False(dead.ShouldAttempt("dead"), "a server that is really down must still be backed off");

            var nonSql = NewBreaker();
            for (var i = 0; i < 3; i++) nonSql.RecordFailure("cancelled", new OperationCanceledException("a hung login under CancelAfter"));
            Assert.False(nonSql.ShouldAttempt("cancelled"), "a non-SQL cause reaching the breaker keeps today's meaning: a failure");
        }

        [Fact]
        public void A_refusal_between_failures_resets_the_count_because_the_server_answered()
        {
            var breaker = NewBreaker();
            const string server = "flapping";

            breaker.RecordFailure(server, MakeSqlException((11001, 20)));
            breaker.RecordFailure(server, MakeSqlException((11001, 20)));
            breaker.RecordFailure(server, MakeSqlException((229, 14)));   // answered: RecordSuccess
            breaker.RecordFailure(server, MakeSqlException((11001, 20)));
            breaker.RecordFailure(server, MakeSqlException((11001, 20)));
            Assert.True(breaker.ShouldAttempt(server), "only two consecutive no-answers since the server last answered");

            breaker.RecordFailure(server, MakeSqlException((11001, 20)));
            Assert.False(breaker.ShouldAttempt(server));
        }

        // ── The reachability probe asks the classifier ──────────────────────────

        [Fact]
        public void The_probe_maps_a_refusal_to_Reached_and_a_no_answer_to_Unreachable_and_keeps_the_cause()
        {
            var refused = new AlertEvaluationService.ServerReachabilityProbe();
            var refusal = MakeSqlException((300, 14), (297, 16));
            refused.MarkFailed(refusal);
            Assert.Equal(AlertEvaluationService.ServerReachability.Reached, refused.Reachability);
            Assert.Same(refusal, refused.Cause);

            var hung = new AlertEvaluationService.ServerReachabilityProbe();
            var timeout = MakeSqlException((-2, 11));
            hung.MarkFailed(timeout);
            Assert.Equal(AlertEvaluationService.ServerReachability.Unreachable, hung.Reachability);
            Assert.Same(timeout, hung.Cause);

            var reached = new AlertEvaluationService.ServerReachabilityProbe();
            reached.MarkReached();
            Assert.Equal(AlertEvaluationService.ServerReachability.Reached, reached.Reachability);
            Assert.Null(reached.Cause);
        }

        // ── INV-R11b (ledger row 11, lane service-first-U2): the connection phase ──────────────

        /// <summary>With the connection OPEN, an error the server raised running our statement is an answer;
        /// before the open, the one-argument rule applies unchanged. A command timeout and severity 20+ are
        /// never answers. The refusal rule is untouched in both phases.</summary>
        [Fact]
        public void A_statement_error_on_an_open_connection_is_an_answer_and_only_there()
        {
            var conversion = MakeSqlException((245, 16));
            Assert.True(ServerAnswerClassifier.ServerAnswered(conversion, connectionWasOpen: true),
                "245 (conversion) raised on an open connection: the server is up and ran our statement");
            Assert.False(ServerAnswerClassifier.ServerAnswered(conversion, connectionWasOpen: false),
                "the same error before the open is unexplained, so the one-argument rule (not answered) applies");
            Assert.False(ServerAnswerClassifier.ServerAnswered(conversion),
                "the one-argument rule is unchanged: 245 is not a refusal or a THROW");

            Assert.False(ServerAnswerClassifier.ServerAnswered(MakeSqlException((-2, 11)), connectionWasOpen: true),
                "a command timeout on an open connection is a hung server: still a breaker failure");
            Assert.False(ServerAnswerClassifier.ServerAnswered(MakeSqlException((0, 20)), connectionWasOpen: true),
                "severity 20 on an open connection: the connection is gone");
            Assert.False(ServerAnswerClassifier.ServerAnswered(MakeSqlException((245, 16), (0, 20)), connectionWasOpen: true),
                "every entry must be an answer: one fatal entry makes the whole exception a no-answer");
            Assert.False(ServerAnswerClassifier.ServerAnswered(MakeSqlException((18456, 14)), connectionWasOpen: false),
                "a login failure happens before the open and stays a breaker failure");
            Assert.False(ServerAnswerClassifier.ServerAnswered(new TimeoutException("not SQL"), connectionWasOpen: true),
                "a non-SQL exception is never classified as an answer here");

            foreach (var refusal in new[] { MakeSqlException((300, 14), (297, 16)), MakeSqlException((50001, 16)) })
            {
                Assert.True(ServerAnswerClassifier.ServerAnswered(refusal, connectionWasOpen: false));
                Assert.True(ServerAnswerClassifier.ServerAnswered(refusal, connectionWasOpen: true));
            }

            // The probe: MarkFailed classifies with the phase it has seen.
            var before = new AlertEvaluationService.ServerReachabilityProbe();
            before.MarkFailed(conversion);
            Assert.Equal(AlertEvaluationService.ServerReachability.Unreachable, before.Reachability);
            var after = new AlertEvaluationService.ServerReachabilityProbe();
            after.MarkConnectionOpened();
            after.MarkFailed(conversion);
            Assert.Equal(AlertEvaluationService.ServerReachability.Reached, after.Reachability);
        }

        [Fact]
        public void ApplyBreakerOutcome_hands_the_carried_cause_to_the_breaker()
        {
            var breaker = NewBreaker();

            for (var i = 0; i < 6; i++)
            {
                var probe = new AlertEvaluationService.ServerReachabilityProbe();
                probe.MarkFailed(MakeSqlException((229, 14)));
                AlertEvaluationService.ApplyBreakerOutcome(breaker, "refusing", probe);
            }
            Assert.True(breaker.ShouldAttempt("refusing"));

            for (var i = 0; i < 3; i++)
            {
                var probe = new AlertEvaluationService.ServerReachabilityProbe();
                probe.MarkFailed(MakeSqlException((1225, 20)));
                AlertEvaluationService.ApplyBreakerOutcome(breaker, "dead", probe);
            }
            Assert.False(breaker.ShouldAttempt("dead"));
        }

        // ── INVARIANT B for both breakers (lane bundle-circuit-breaker-truth, 2026-11-14): Classify / CountsAgainstServer ──

        public static IEnumerable<object[]> EvidenceRows() => new[]
        {
            // why, (number, severity) pairs flattened, connectionWasOpen, callerCancelled, expected
            new object[] { "cancel-shaped 0/11 x2, caller cancelled (the 10-29 log)", new[] { 0, 11, 0, 11 }, false, true, ServerEvidence.NotEvidence },
            new object[] { "cancel-shaped 0/11 x2, caller NOT cancelled (a hung server's own timeout)", new[] { 0, 11, 0, 11 }, false, false, ServerEvidence.NoAnswer },
            new object[] { "a refusal, caller cancelled: cancellation wins", new[] { 300, 14, 297, 16 }, false, true, ServerEvidence.NotEvidence },
            new object[] { "a dead transport, caller cancelled: cancellation wins", new[] { 11001, 20 }, false, true, ServerEvidence.NotEvidence },
            new object[] { "a refusal, not cancelled", new[] { 300, 14, 297, 16 }, false, false, ServerEvidence.Answered },
            new object[] { "THROW 50001, not cancelled", new[] { 50001, 16 }, false, false, ServerEvidence.Answered },
            new object[] { "a statement error on an OPEN connection (INV-R11b)", new[] { 245, 16 }, true, false, ServerEvidence.Answered },
            new object[] { "the same statement error before the open", new[] { 245, 16 }, false, false, ServerEvidence.NoAnswer },
            new object[] { "command timeout -2, open connection", new[] { -2, 11 }, true, false, ServerEvidence.NoAnswer },
            new object[] { "login 18456", new[] { 18456, 14 }, false, false, ServerEvidence.NoAnswer },
            new object[] { "dead port 1225/20", new[] { 1225, 20 }, false, false, ServerEvidence.NoAnswer },
        };

        [Theory]
        [MemberData(nameof(EvidenceRows))]
        public void Classify_says_what_a_failure_proves_and_only_a_no_answer_counts(string why, int[] flat, bool open, bool cancelled, ServerEvidence expected)
        {
            var ex = MakeSqlException(Pairs(flat));
            Assert.True(expected == ServerAnswerClassifier.Classify(ex, open, cancelled), why);
            Assert.True((expected == ServerEvidence.NoAnswer) == ServerAnswerClassifier.CountsAgainstServer(ex, open, cancelled), why);
            if (!cancelled)
                Assert.True((expected == ServerEvidence.Answered) == ServerAnswerClassifier.ServerAnswered(ex, open),
                    why + ": with no cancellation Classify must agree with ServerAnswered (the B1 regression rows)");
        }

        [Fact]
        public void A_non_sql_cause_is_a_no_answer_unless_the_caller_cancelled()
        {
            Assert.Equal(ServerEvidence.NoAnswer, ServerAnswerClassifier.Classify(new OperationCanceledException("CancelAfter on a hung login"), false, false));
            Assert.Equal(ServerEvidence.NoAnswer, ServerAnswerClassifier.Classify(null, false, false));
            Assert.Equal(ServerEvidence.NotEvidence, ServerAnswerClassifier.Classify(new OperationCanceledException("ours"), false, true));
            Assert.False(ServerAnswerClassifier.CountsAgainstServer(new InvalidOperationException("ours"), false, callerCancelled: true));
        }

        /// <summary>The breaker's half of the NotEvidence row: RecordFailure classifies with callerCancelled: false (no caller
        /// of this breaker can observe its own cancellation, ruling C1), so an answered cause records a success and every other
        /// cause counts, exactly as before the lane (B1). It has no NotEvidence branch (gate F3: one could never run); a bare
        /// OperationCanceledException (a CancelAfter deadline on a hung login) counts too, the fail-safe that pins the delete.</summary>
        [Fact]
        public void RecordFailure_keeps_its_truth_table_answered_is_a_success_and_a_no_answer_counts()
        {
            var breaker = NewBreaker();
            for (var i = 0; i < 2; i++) breaker.RecordFailure("s", MakeSqlException((0, 11), (0, 11)));
            breaker.RecordFailure("s", MakeSqlException((245, 16)), connectionWasOpen: true);   // answered: resets
            for (var i = 0; i < 2; i++) breaker.RecordFailure("s", MakeSqlException((0, 11), (0, 11)));
            Assert.True(breaker.ShouldAttempt("s"), "an answer between failures resets the count");
            breaker.RecordFailure("s", MakeSqlException((0, 11), (0, 11)));
            Assert.False(breaker.ShouldAttempt("s"), "three cancel-shaped failures with NO caller cancellation are a hung server");

            var deadline = NewBreaker();
            for (var i = 0; i < 3; i++) deadline.RecordFailure("s", new OperationCanceledException("CancelAfter on a hung login"));
            Assert.False(deadline.ShouldAttempt("s"), "F3: three bare cancellations with no caller cancellation count; RecordFailure never drops a non-answer");
        }

        /// <summary>D5, ruling R6, without a server: RecordReachabilityAnswer closes a breaker whose last counted failure was a
        /// no-answer, and leaves one whose last counted failure was a command timeout (-2): the flag follows the LAST counted
        /// failure, through a success too (ruling F4: RecordSuccess also clears it, but the next counted failure overwrites it,
        /// so that clear has no effect a test can see). The live rows are InstanceUnreachableBreakerBypassTests C1-C9.</summary>
        [Fact]
        public void RecordReachabilityAnswer_closes_after_no_answers_and_holds_a_busy_servers_command_timeout_back_off()
        {
            var dead = NewBreaker();
            for (var i = 0; i < 10; i++) dead.RecordFailure("s", MakeSqlException((1225, 20)));
            dead.RecordReachabilityAnswer("s");
            Assert.True(dead.ShouldAttempt("s"), "a server that came back answered SELECT 1: the breaker closes at any tier");

            var busy = NewBreaker();
            for (var i = 0; i < 3; i++) busy.RecordFailure("s", MakeSqlException((-2, 11)), connectionWasOpen: true);
            busy.RecordReachabilityAnswer("s");
            Assert.False(busy.ShouldAttempt("s"), "R6: a busy server's -2 back-off holds against a trivial SELECT 1");

            busy.RecordFailure("s", MakeSqlException((11001, 20)));
            busy.RecordReachabilityAnswer("s");
            Assert.True(busy.ShouldAttempt("s"), "the flag follows the LAST counted failure");

            var cleared = NewBreaker();
            for (var i = 0; i < 3; i++) cleared.RecordFailure("s", MakeSqlException((-2, 11)), connectionWasOpen: true);
            cleared.RecordSuccess("s");
            for (var i = 0; i < 3; i++) cleared.RecordFailure("s", new InvalidOperationException("no answer"));
            cleared.RecordReachabilityAnswer("s");
            Assert.True(cleared.ShouldAttempt("s"),
                "the flag follows the last counted failure: after a success, three no-answers (not -2) let the completed SELECT 1 close it");

            var fresh = NewBreaker();
            fresh.RecordReachabilityAnswer("never-failed");
            Assert.True(fresh.ShouldAttempt("never-failed"));
        }
    }
}
