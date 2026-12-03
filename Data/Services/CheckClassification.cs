/* In the name of God, the Merciful, the Compassionate */

using System;
using SQLTriage.Data.Models;

namespace SQLTriage.Data.Services
{
    /// <summary>
    /// Single source of truth for classifying a <see cref="CheckResult"/> into governance's
    /// mutually-exclusive buckets: Skip, Info, scorable-Pass, scorable-Fail. Promoted out of
    /// <see cref="GovernanceService"/> (2026-07-16) so every surface that tallies or lists
    /// results — governance, /cio, /dba, QuickCheck (audit), DailySummaryBuilder,
    /// GovernanceHistoryService — shares ONE definition instead of re-deriving it.
    ///
    /// The re-derivations had drifted: several consumers computed "Passed" straight off
    /// <see cref="CheckResult.Passed"/> without excluding INFO/SKIP first (CheckExecutionService
    /// sets Passed=true for both, so they read as counted passes), and the one place that DID
    /// filter (<see cref="GovernanceService"/>'s original IsInfo) only checked
    /// <see cref="CheckResult.Severity"/>=="INFO" — missing a verdict-contract check (e.g.
    /// SQLT-CUSTOM-MAXDOP) whose own Severity is Medium/High but whose SQL body returns an INFO
    /// verdict for a computed recommendation. That combination rode the Passed=true tier straight
    /// into every raw-Passed tally and rendered as a plain green "Pass" instead of the
    /// informational note it actually was — the defect this file closes.
    ///
    /// <see cref="GovernanceService"/> keeps its own public static IsSkip/IsInfo/IsScorable/
    /// CountsAsPass as thin forwards to these (several surfaces already reference them, some via
    /// <c>@using static SQLTriage.Data.Services.GovernanceService</c>) — the logic itself lives
    /// here, once.
    /// </summary>
    public static class CheckClassification
    {
        /// <summary>
        /// The Message-prefix SKIP convention on its own ("SKIP — not applicable on EngineEdition
        /// 5"), separate from the other two signals so a consumer that must tell an honest skip from
        /// an execution fault can key on this one alone — <c>DailySummaryBuilder.IsError</c> is the
        /// caller that needs exactly that, because the host-probe skip path carries a diagnostic
        /// ErrorMessage beside its SKIP prefix (CheckExecutionService).
        ///
        /// <para>LEADING WHITESPACE IS TRIMMED (2026-08-27, reports lane fix round). The four copies
        /// of this ladder were consolidated onto <see cref="IsSkip"/> in this lane, and the copy that
        /// <c>ScheduledReportService</c> deleted did <c>Message.TrimStart()</c> first while this one
        /// did not — so a message written "  SKIP — ..." stopped being a skip and fell through to
        /// <c>r.Passed</c> (true for every skip), exporting as a green PASS in an unattended
        /// client-facing PDF. Measured on the current corpus: zero check sources emit a
        /// whitespace-led SKIP, so this closes a latent arm rather than changing a count today.
        /// <see cref="string.TrimStart()"/> returns the same instance when there is nothing to trim,
        /// so the hot path allocates nothing.</para>
        /// </summary>
        public static bool IsMessagePrefixSkip(CheckResult r) => IsMessagePrefixSkip(r.Message);

        private static bool IsMessagePrefixSkip(string? message) =>
            (message ?? "").TrimStart().StartsWith("SKIP", StringComparison.OrdinalIgnoreCase);

        /// <summary>
        /// SKIP result: not applicable to this server, excluded from scoring. Honors all three
        /// signals a check can carry: the Message-prefix convention ("SKIP — ..."), an execution
        /// ErrorMessage (permission-denied etc.), AND a verdict-contract check's raw
        /// <see cref="CheckResult.Verdict"/>=="SKIP" (2026-07-16 gate-B1 fix — previously missing,
        /// so 53 of 55 Verdict-SKIP corpus results, incl. 4 Critical/24 High severity, escaped into
        /// scored Passed and rendered a green PASS badge, e.g. SQLT-CORE-00580 "No AGs configured.").
        /// </summary>
        public static bool IsSkip(CheckResult r) => IsSkip(r.Message, r.ErrorMessage, r.Verdict);

        private static bool IsSkip(string? message, string? errorMessage, string? verdict) =>
            IsMessagePrefixSkip(message) ||
            errorMessage != null ||
            string.Equals(verdict, "SKIP", StringComparison.OrdinalIgnoreCase);

        /// <summary>
        /// A SKIP the CHECK declared (its Message prefix or its SKIP verdict token), without the ErrorMessage arm of
        /// <see cref="IsSkip"/>, plus every cannot-see state that rides the SKIP token (lane framework-m5). The one
        /// definition <c>DailySummaryBuilder</c> buckets with: there a genuine error must stay countable as an error,
        /// so a non-null ErrorMessage alone must not make a row a skip (its own doc comment says why).
        /// </summary>
        public static bool IsDeclaredSkip(CheckResult r) =>
            IsMessagePrefixSkip(r.Message) ||
            string.Equals(r.Verdict, "SKIP", StringComparison.OrdinalIgnoreCase) ||
            (r.CannotSee is { } s && s != CannotSeeState.PartialCoverage);

        /// <summary>
        /// INFO result: informational, not a pass/fail verdict, excluded from scoring. Honors
        /// BOTH signals a check can carry: the declared <see cref="CheckResult.Severity"/>=="INFO"
        /// (numeric-contract checks — see CheckExecutionService's Severity.Equals("Info") path)
        /// AND a verdict-contract check's raw <see cref="CheckResult.Verdict"/>=="INFO" (2026-07-16
        /// fix — previously only Severity was checked, missing Verdict-INFO checks whose own
        /// declared Severity is something else entirely).
        /// </summary>
        public static bool IsInfo(CheckResult r) => IsInfo(r.Severity, r.Verdict);

        private static bool IsInfo(string? severity, string? verdict) =>
            string.Equals(severity, "INFO", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(verdict, "INFO", StringComparison.OrdinalIgnoreCase);

        /// <summary>
        /// WARN result (ruling #4, 2026-07-20): the check RAN but could not fully assess the
        /// target — e.g. an under-privileged caller could not read some databases, so the
        /// work-list the check builds is incomplete. The corpus emits this from inside its
        /// <c>## Query</c> blocks by downgrading a would-be PASS
        /// (<c>WHEN (@errs &gt; 0 OR @tf_unknown = 1 OR @worklist_ok = 0) AND @__result = 'PASS'
        /// THEN 'WARN'</c>).
        ///
        /// It is NOT a server-configuration failure and must never be presented to a client as
        /// one. It is also NOT a pass: the check made no assertion about the control. Like SKIP
        /// and INFO it is therefore excluded from <see cref="IsScorable"/> — out of the score's
        /// numerator AND its denominator — so a degraded run scores honestly over what it could
        /// actually see instead of being dragged down by what it could not.
        ///
        /// Keyed on <see cref="CheckResult.Verdict"/> only. Unlike <see cref="IsSkip"/> there is
        /// no Message-prefix or ErrorMessage arm: WARN is a verdict-contract signal exclusively,
        /// and a check that genuinely errored carries ErrorMessage and is a SKIP/Error already.
        /// </summary>
        public static bool IsWarn(CheckResult r) => IsWarnVerdict(r.Verdict);

        /// <summary>
        /// <see cref="IsWarn"/> for shapes that carry a verdict string but are not a
        /// <see cref="CheckResult"/> — chiefly <c>CheckHistoryPoint</c>, the rehydrated-from-SQLite
        /// row the per-check trend computes its pass-rate from. Added with the persisted
        /// <c>check_results.verdict</c> column (ruling #4, 2026-07-20) so the trend and the live
        /// grid cannot drift apart on what counts as a WARN — one definition, two shapes.
        ///
        /// A null verdict is NOT a WARN: rows written before that column existed carry null, and
        /// the honest reading of "we never recorded the tier" is "unknown", which stays in the
        /// pre-existing Passed-based bucket rather than being retro-labelled either way.
        ///
        /// <para>The per-check trend no longer classifies with this alone: since sweep2-wp2d (C22) it
        /// calls <see cref="IsScorableHistory"/>, which also excludes SKIP and INFO.</para>
        /// </summary>
        public static bool IsWarnVerdict(string? verdict) =>
            string.Equals(verdict, "WARN", StringComparison.OrdinalIgnoreCase);

        /// <summary>
        /// <see cref="IsScorable"/> for a PERSISTED history row, which carries a verdict, a severity
        /// and a message but is not a <see cref="CheckResult"/>: chiefly <c>CheckHistoryPoint</c>,
        /// the row the per-check trend (<c>Pages/CheckTrend.razor</c>) and its dot chart
        /// (<c>SparkStates.For</c>) classify (sweep2-wp2d, C22). It CALLS <see cref="IsScorable"/>
        /// over a CheckResult built from exactly those three fields, so it cannot drift from it.
        ///
        /// <para>A null verdict is still classified: an Info-severity numeric check and a
        /// permission or AG-readability skip whose Message starts "SKIP" both persist verdict NULL,
        /// and both are unscorable here exactly as they are in the grid.</para>
        ///
        /// <para><see cref="CheckResult.ErrorMessage"/> is persisted since lane small-followups-0924
        /// (<c>check_results.error_message</c>, SMALL-D8 = A) and passed in as
        /// <paramref name="errorMessage"/>, so a run that ERRORED is unscorable here, in the rehydrated
        /// audit grid (<c>GovernanceHistoryService.LoadLastKnownResults</c>) and in the live grid alike.
        /// NULL IS NOT AN ERROR: null means the run did not error, or the row was written before the
        /// column existed (forward-only; an old run's error was never stored, so it still reads as it
        /// did). A non-null value, "" included, is an error, exactly as <see cref="IsSkip"/> reads it.
        /// The parameter has no default on purpose: every caller must say what it has. Pinned by
        /// <c>CheckTrendScorableParityTests</c> and <c>CheckResultErrorRoundTripTests</c>.</para>
        /// </summary>
        public static bool IsScorableHistory(string? verdict, string? severity, string? message, string? errorMessage) =>
            // framework-m5: computed over the same field-level predicates IsScorable uses, instead of building a
            // throwaway CheckResult — that initializer wrote CheckResult.Verdict outside CheckOutcome, which
            // CheckOutcomeWriteCensusTests forbids. Same three predicates, so the two still cannot drift.
            !(IsSkip(message, errorMessage, verdict) || IsInfo(severity, verdict) || IsWarnVerdict(verdict));

        /// <summary>
        /// True for a result that participates in the governance Passed/Failed math (i.e. NOT
        /// SKIP, INFO or WARN). Any surface showing Passed/Failed counts or top-findings/critical
        /// lists must filter to this subset first, or a SKIP/INFO/WARN result inflates a pass
        /// count or shows up as a "finding" it never was.
        /// </summary>
        public static bool IsScorable(CheckResult r) => !(IsSkip(r) || IsInfo(r) || IsWarn(r));

        /// <summary>
        /// The status badge a result renders as — THE ONE DEFINITION, called by
        /// <c>Pages/Checks.razor</c>. Pinned by <c>CheckBadgeClassificationTests</c>, which also
        /// asserts that the component still delegates here rather than carrying its own copy.
        ///
        /// <para><b>⚠ THE ORDER OF THESE ARMS IS THE WHOLE POINT, and getting it wrong shipped a
        /// defect twice.</b> Three tiers ride <c>Passed == true</c> while asserting NOTHING about the
        /// server — WARN, SKIP and INFO — so every one of them must be answered BEFORE the
        /// <c>r.Passed</c> arm is reached. Until 2026-09-15 this expression lived inline in the
        /// component and answered only WARN; a SKIP result rendered a green "✓ pass" to a client.
        /// PROVED by this class's own test before the fix: <c>BadgeLabel</c> returned "✓ pass" for
        /// <c>Verdict="SKIP", Passed=true</c>, and for INFO by verdict, INFO by severity, and a result
        /// carrying an ErrorMessage.</para>
        ///
        /// <para><b>The history matters because it explains the shape of the bug.</b> The 2026-07-16
        /// gate-B1 fix repaired <see cref="IsSkip"/> after 53 of 55 Verdict-SKIP corpus results — 4
        /// Critical, 24 High among them — rendered green PASS badges. It never reached this expression,
        /// because this expression does not call <see cref="IsSkip"/>. Then ruling #4 (2026-07-20)
        /// added the WARN arm, and its comment and its raw-Passed allowlist rows both justified
        /// themselves purely in terms of WARN. Each fix was correct about the case in front of it and
        /// silent about the tiers beside it. <b>If you add a fourth non-scorable tier to this class,
        /// this method is one of the places that will not notice.</b> Prefer
        /// <see cref="IsScorable"/> here if you can express the render that way.</para>
        ///
        /// <para><b>framework-m5 (2026-10-15).</b> Two arms added, both ABOVE the tiers that ride Passed=true: an ERROR
        /// (non-empty ErrorMessage) now reads <see cref="CannotSeeText.ErrorBadge"/> instead of "skipped" (a client-visible
        /// change, in Adrian's O7 question), and a cannot-see result reads <see cref="CannotSeeText.Badge"/>. Every word
        /// comes from <see cref="CannotSeeText"/>; the ladder is <see cref="FindingStateOf"/>'s order (Error first).</para>
        /// </summary>
        public static string BadgeLabel(CheckResult r) =>
            r.IsCorrupted ? "corrupted"
            : !string.IsNullOrEmpty(r.ErrorMessage) ? CannotSeeText.ErrorBadge
            : r.CannotSee != null ? CannotSeeText.Badge
            : IsWarn(r) ? "⚠ partial"
            : IsSkip(r) ? "skipped"
            : IsInfo(r) ? "info"
            : r.Passed ? "✓ pass"
            : "✗ fail";

        /// <summary>
        /// The colour for <see cref="BadgeLabel"/>, in the same order and from the same definition, so
        /// the words and the colour cannot disagree — a green cell with honest words is still read as a
        /// pass. SKIP and INFO are muted rather than coloured: they are not a verdict in either
        /// direction, and giving them red would be as wrong as giving them green.
        /// </summary>
        public static string BadgeColorVar(CheckResult r) =>
            r.IsCorrupted ? "var(--purple)"
            : !string.IsNullOrEmpty(r.ErrorMessage) ? "var(--red)"
            : r.CannotSee != null ? "var(--orange)"
            : IsWarn(r) ? "var(--orange)"
            : IsSkip(r) || IsInfo(r) ? "var(--text-muted)"
            : r.Passed ? "var(--green)"
            : "var(--red)";

        /// <summary>
        /// F6: a client-accepted finding (accepted-by-design on this instance) rides the Passed
        /// tier so it stops dragging the score — but it stays a distinct, counted category, never
        /// a silent pass.
        /// </summary>
        public static bool CountsAsPass(CheckResult r) => r.Passed || r.IsAccepted;

        /// <summary>
        /// THE ONE CheckResult -> <see cref="FindingState"/> classifier (lane framework-m5, O4). It replaces four
        /// hand-copied ladders (Cli/CsvResultWriter CliResultState.Of, ScheduledReportService.ToFindingRow, and the
        /// two in Pages/QuickCheck.razor), which were the same order: Error (corrupted or any ErrorMessage) first,
        /// then Skip, Warn, Info, then Pass, Accepted (a not-passed finding the client accepted), Fail.
        /// A cannot-see result needs no new member: it carries the legacy token (SKIP, or WARN for PartialCoverage)
        /// and lands on Skipped / Warn; the label surfaces read <see cref="CheckResult.CannotSee"/> beside the state.
        /// </summary>
        public static FindingState FindingStateOf(CheckResult r) =>
              (r.IsCorrupted || !string.IsNullOrEmpty(r.ErrorMessage)) ? FindingState.Error
            : IsSkip(r)                      ? FindingState.Skipped
            : IsWarn(r)                      ? FindingState.Warn
            : IsInfo(r)                      ? FindingState.Info
            : r.Passed                       ? FindingState.Pass
            : r.IsAccepted                   ? FindingState.Accepted
                                             : FindingState.Fail;

        /// <summary>The detail text a findings row shows for a result: the cannot-see sentence when it is one
        /// (from <see cref="CannotSeeText"/>), else the error, else the message, else the description.</summary>
        public static string FindingDetail(CheckResult r) =>
              CannotSeeText.Describe(r) is { } cannotSee ? cannotSee
            : !string.IsNullOrEmpty(r.ErrorMessage) ? r.ErrorMessage!
            : !string.IsNullOrEmpty(r.Message) ? r.Message
            : (r.Description ?? "");
    }
}
