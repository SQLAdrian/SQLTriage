/* In the name of God, the Merciful, the Compassionate */

using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using Microsoft.Extensions.Logging;
using SQLTriage.Data.Models;

namespace SQLTriage.Data.Services
{
    // ─────────────────────────────────────────────────────────────────────────────────────────────
    // Lane framework-m5-pass-needs-proof-of-read (2026-10-15).
    //
    // THE INVARIANT: no check reports PASS / clean unless it carries proof that its read EXECUTED.
    // Every other outcome is one of a small, CLOSED set of named "cannot see" states, shown to the
    // user with the reason. Not-applicable (wrong engine edition, a corpus SKIP verdict) is a
    // statement about the SERVER and stays a SKIP; an ERROR stays an ERROR.
    //
    // HOW IT IS HELD: CheckOutcome below is the ONLY code in the app that writes CheckResult.Passed,
    // CheckResult.Verdict or CheckResult.CannotSee, and a clean outcome takes a ReadProof, which only
    // ReadProof's own factories can build, each from evidence that a read completed.
    // Census: SQLTriage.Tests.CheckOutcomeWriteCensusTests (Roslyn, semantic model) goes red on any
    // write to those three properties, or any ReadProof creation, outside this mechanism.
    // ─────────────────────────────────────────────────────────────────────────────────────────────

    /// <summary>
    /// The closed set of "cannot see" states for a check result. Code identifiers; the words a client
    /// reads come from <see cref="CannotSeeText"/> only. Serialized as a STRING (never a number).
    /// </summary>
    public enum CannotSeeState
    {
        /// <summary>The login lacks a permission the read needs (SQL 229, 230, 262, 297, 300, 916; host probe needs elevation).</summary>
        NotPermitted,
        /// <summary>The target could not be opened from this connection (the AG not-readable family, in-batch 18456, a host that could not be probed).</summary>
        NotReachable,
        /// <summary>The read ran but returned nothing to judge: no verdict row, a NULL/blank verdict, a NULL scalar, no plan read.</summary>
        NothingReturned,
        /// <summary>The read ran but covered only part of its stated scope (the corpus WARN verdict; plan-probe gaps).</summary>
        PartialCoverage,
        /// <summary>This build or licence did not run the check (unknown plan-probe key, host-probe lane absent or denied).</summary>
        NotRun,
    }

    /// <summary>
    /// Evidence that a check's read EXECUTED. The constructor is private: the only way to get one is a
    /// factory below, each of which returns null when its evidence says the read did not complete, so a
    /// caller holding a null has to say which cannot-see state it is instead. Census:
    /// CheckOutcomeWriteCensusTests (no <c>new ReadProof</c> outside this type, and the factories are
    /// called only from the readers in CheckExecutionService).
    /// </summary>
    public sealed class ReadProof
    {
        /// <summary>What was read, in words (diagnostics only).</summary>
        public string What { get; }

        private ReadProof(string what) => What = what;

        /// <summary>A verdict-contract read: proof only when a row came back.</summary>
        public static ReadProof? FromRow(bool rowRead) => rowRead ? new ReadProof("a result row") : null;

        /// <summary>A numeric read: proof only for a non-NULL scalar.</summary>
        public static ReadProof? FromScalar(object? scalar) =>
            scalar is null || scalar is DBNull ? null : new ReadProof("a non-NULL value");

        /// <summary>A row-count read: proof only when the reader was drained to its end (every result set,
        /// no exception), because zero rows IS the measurement only if the batch actually finished.</summary>
        public static ReadProof? FromDrainedReader(int rowCount, bool drained) =>
            drained ? new ReadProof($"{rowCount} row(s), reader drained") : null;

        /// <summary>A plan-probe read: proof only when at least one plan was actually read.</summary>
        public static ReadProof? FromPlans(int plansRead) =>
            plansRead > 0 ? new ReadProof($"{plansRead} cached plan(s) read") : null;

        /// <summary>A host probe: proof only when the probe returned a compliant/not-compliant answer.</summary>
        public static ReadProof? FromHostProbe(bool probeAnswered) =>
            probeAnswered ? new ReadProof("the host probe ran") : null;
    }

    /// <summary>
    /// THE ONE WRITER of a check result's outcome (<see cref="CheckResult.Passed"/>,
    /// <see cref="CheckResult.Verdict"/>, <see cref="CheckResult.CannotSee"/>). Every path in
    /// CheckExecutionService calls exactly one of these. Census: CheckOutcomeWriteCensusTests.
    ///
    /// <para>Storage of a cannot-see result (field plan O3b): <c>Passed = true</c> (the legacy "not a
    /// failure" tier), <c>Verdict</c> = a LEGACY token (<c>"WARN"</c> for PartialCoverage, <c>"SKIP"</c>
    /// for the rest), <c>ErrorMessage = null</c>, the state and reason in the two new properties, and a
    /// Message that keeps the <c>"SKIP — "</c> prefix for the SKIP-token states, so an OLD build reading
    /// the same data classifies it exactly as it classified the ancestor shape.</para>
    /// </summary>
    public static class CheckOutcome
    {
        /// <summary>A clean result. Needs a <see cref="ReadProof"/>: there is no other way to write Passed=true with a PASS.</summary>
        public static void Clean(CheckResult r, ReadProof proof, string message, string? verdict = null)
        {
            ArgumentNullException.ThrowIfNull(proof);
            r.Passed = true;
            r.Verdict = verdict;
            r.CannotSee = null;
            r.CannotSeeReason = null;
            r.Message = message;
        }

        /// <summary>A finding (the read ran and the control is not as expected), or a verdict token the app does not know (fails closed).</summary>
        public static void Fail(CheckResult r, string message, string? verdict = null)
        {
            r.Passed = false;
            r.Verdict = verdict;
            r.CannotSee = null;
            r.CannotSeeReason = null;
            r.Message = message;
        }

        /// <summary>The read ran and returned a non-assertion the corpus declared: INFO, or a SKIP verdict
        /// (not applicable on this server). Rides the legacy "not a failure" tier; never scorable.
        /// <paramref name="verdict"/> is null for a numeric Info-severity check (classified by severity).</summary>
        public static void NotAFinding(CheckResult r, ReadProof proof, string? verdict, string message)
        {
            ArgumentNullException.ThrowIfNull(proof);
            r.Passed = true;
            r.Verdict = verdict;
            r.CannotSee = null;
            r.CannotSeeReason = null;
            r.Message = message;
        }

        /// <summary>Not applicable on this server (the EngineEdition gate): a statement about the server,
        /// made without running the check's read, so it is a SKIP and NOT a cannot-see state.</summary>
        public static void NotApplicable(CheckResult r, string reason)
        {
            r.Passed = true;
            r.Verdict = null;
            r.CannotSee = null;
            r.CannotSeeReason = null;
            r.ActualValue = 0;
            r.Message = "SKIP — " + reason; // voice-lint:allow the "SKIP — " prefix is the back-compat token old builds classify on (O3b)
        }

        /// <summary>The check could not see what it needed. Not a failure, not scorable, never clean.</summary>
        public static void CannotSee(CheckResult r, CannotSeeState state, string reason, string? message = null)
        {
            r.Passed = true;
            r.Verdict = state == CannotSeeState.PartialCoverage ? "WARN" : "SKIP";
            r.ErrorMessage = null;
            r.CannotSee = state;
            r.CannotSeeReason = reason;
            var text = message ?? reason;
            r.Message = state == CannotSeeState.PartialCoverage || text.TrimStart().StartsWith("SKIP", StringComparison.OrdinalIgnoreCase)
                ? text
                : "SKIP — " + text; // voice-lint:allow the "SKIP — " prefix is the back-compat token old builds classify on (O3b)
        }

        /// <summary>What <see cref="Error(CheckResult, Exception, ILogger?, string)"/> puts before the safe text in Message.</summary>
        public const string ErrorPrefix = "Error: ";

        /// <summary>The integrity block's ErrorMessage (<see cref="Corrupted(CheckResult)"/>).</summary>
        public const string IntegrityErrorText = "INTEGRITY: SQL checksum mismatch — query blocked (not executed)."; // voice-lint:allow existing integrity text moved unchanged into CheckOutcome.Corrupted (framework-m5)

        /// <summary>The integrity block's Message (<see cref="Corrupted(CheckResult)"/>).</summary>
        public const string IntegrityMessageText = "Corrupted — SQL altered after load; blocked for safety."; // voice-lint:allow existing integrity text moved unchanged into CheckOutcome.Corrupted (framework-m5)

        /// <summary>
        /// INV-RA (lane handled-exception-text-in-results-and-api, 2026-10-27). Every constant sentence the string
        /// overload of <see cref="Error(CheckResult, string, string)"/> is fed in the product (each call site passes
        /// literals only; ResultTextTests reads the IL of every caller and goes red otherwise). Part of the closed set
        /// <see cref="SafeErrorText.ForPersisted"/> passes unchanged.
        /// </summary>
        internal static IEnumerable<string> ConstantSentences => new[]
        {
            IntegrityErrorText, IntegrityMessageText,
            PlanProbe.PlanCacheReader.TimeoutSentence, ErrorPrefix + PlanProbe.PlanCacheReader.TimeoutSentence,
        };

        /// <summary>
        /// The read THREW: an ERROR whose text is persisted (run files, governance history), exported (portal pack, CLI
        /// CSV) and served by /api/v1/checks/results, so it is the user-independent
        /// <see cref="SafeErrorText.ForResult(Exception, ILogger?, FixContext, string?, string)"/> text in BOTH fields
        /// (Message = <see cref="ErrorPrefix"/> + the same text). The whole exception goes to the log once, under the
        /// reference, naming the check id (<see cref="SafeErrorText.CheckPhrase"/>). INV-RA; guard ResultTextTests.
        /// </summary>
        public static void Error(CheckResult r, Exception ex, ILogger? log, [CallerMemberName] string member = "")
            => Error(r, ex, log, FixContext.CheckRun, member);

        /// <summary>As the overload above, for a caller that knows where the failure happened (FixHints, number -2: a command
        /// timeout on an open connection says it timed out).</summary>
        public static void Error(CheckResult r, Exception ex, ILogger? log, FixContext ctx, [CallerMemberName] string member = "")
        {
            var safe = SafeErrorText.ForResult(ex, log, ctx, null, SafeErrorText.CheckPhrase(r.CheckId) + " " + member);
            // Build round 2: the composed text is written by the shared writer, NOT through the string overload, so every
            // product call of the string overload stays two literals (ResultTextTests reads that from the IL).
            WriteError(r, safe, ErrorPrefix + safe);
        }

        /// <summary>
        /// The read failed in a way that is neither a refusal nor an absence: an ERROR. CONSTANT text only: every product
        /// caller passes literals (ResultTextTests proves it from the IL); text from an exception goes through
        /// <see cref="Error(CheckResult, Exception, ILogger?, string)"/>.
        /// </summary>
        public static void Error(CheckResult r, string errorMessage, string message) => WriteError(r, errorMessage, message);

        /// <summary>The one writer of an ERROR outcome, behind both overloads of <see cref="Error(CheckResult, string, string)"/>.</summary>
        private static void WriteError(CheckResult r, string errorMessage, string message)
        {
            r.Passed = false;
            r.CannotSee = null;
            r.CannotSeeReason = null;
            r.ErrorMessage = errorMessage;
            r.Message = message;
        }

        /// <summary>The check's SQL failed its integrity checksum and was blocked, not executed.</summary>
        public static void Corrupted(CheckResult r)
        {
            r.IsCorrupted = true;
            Error(r, IntegrityErrorText, IntegrityMessageText);
        }
    }
}
