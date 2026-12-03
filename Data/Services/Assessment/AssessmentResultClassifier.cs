/* In the name of God, the Merciful, the Compassionate */

using System;
using System.Collections.Generic;
using Microsoft.SqlServer.Management.Assessment;

namespace SQLTriage.Data.Services.Assessment
{
    /// <summary>The four things an Assessment result can say about a rule. There is deliberately no member named
    /// for the old boolean (RawPassedGuardTests scans for that spelling). Info is appended last so the existing
    /// ordinals are unchanged.</summary>
    internal enum AssessmentOutcome
    {
        /// <summary>The probe completed and the rule was evaluated and passed (an engine success).</summary>
        Pass,
        /// <summary>The probe completed and the rule fired at Low, Medium, High or an unknown level: a finding.</summary>
        Fail,
        /// <summary>The probe failed, could not read, threw, was cancelled, or the rule was never evaluated.</summary>
        NotRun,
        /// <summary>The rule fired at Information: a note from Microsoft, listed but never scored (not a pass, not a
        /// finding, out of every pass-rate denominator). Ruling 2026-10-27-0744-* item 3 (hub reading).</summary>
        Info,
    }

    /// <summary>The bucket ONE ROW falls in, read from its stored Status by
    /// <see cref="AssessmentResultClassifier.BucketOf"/>. Every count, rate, glyph, filter, PDF state and export
    /// decision over Assessment rows reads this, never the Status string itself.</summary>
    internal enum AssessmentBucket
    {
        Pass,
        Finding,
        Info,
        NotRun,
    }

    // BM:AssessmentResultClassifier.Class — THE Pass / Fail / NotRun decision for Microsoft Assessment results
    /// <summary>
    /// INVARIANT I1 (lane bundle-assessment-probe-honesty, 2026-10-26): <b>no Assessment result is "Passed" unless its
    /// probe completed and the rule was evaluated.</b> A result whose probe failed, could not read, threw, was cancelled
    /// or was never evaluated is a NOT-RUN row built by <see cref="NotRunRow"/>: Status =
    /// <see cref="ComplianceScoreService.UnassessedStatus"/>, Severity = "Information" (so it can never match a
    /// <c>Severity == "Error"</c> test), and a Message saying what did not run and why. Not-run rows are counted ONLY
    /// through <see cref="ComplianceScoreService.IsUnassessed"/>, never in passed and never in failed/findings; every
    /// count is derived from rows by <see cref="AssessmentSummary.FromResults"/>.
    ///
    /// <para>Every path that scores an engine result calls <see cref="Classify"/> (through
    /// <c>SqlAssessmentService.ScoreEngineResults</c>), and every path that records a rule it could not run calls
    /// <see cref="NotRunRow"/>. Pinned by <c>AssessmentResultClassifierTests</c> (unit, fakes plus a real
    /// <c>CheckError</c>) and <c>AssessmentProbeErrorLiveTests</c> (armed: the REAL engine's <c>ProbeError</c>s from a
    /// read-only probe, scored through the same seam).</para>
    ///
    /// <para>Why it exists: until this lane the engine path read a <c>Kind</c> or <c>Severity</c> property by
    /// reflection. The engine's <c>ProbeError</c> has neither, so the reflection returned null, the null became
    /// "Information", and "Information" scored as a PASS. Proved live 2026-10-26 (critic of this lane, real engine
    /// 1.1.13 on NEW2022): three probes refused by a read-only login all showed as Passed.</para>
    /// </summary>
    [ReadsAssessmentStatus("THE classifier: BucketOf and Restore")]
    internal static class AssessmentResultClassifier
    {
        /// <summary>The severity every not-run row carries. Not "Error": four report sites admit a row on
        /// <c>Status == "Failed" || Severity == "Error"</c>, and a rule that never ran is not a finding.</summary>
        internal const string NotRunSeverity = "Information";

        /// <summary>The Status token of an informational row (an engine result at Information). Written to the row, the
        /// VA CSV (WORDING W9, APPROVED, decision 2026-10-27-1740 answer 1) and the Audit Evidence HTML Status column (W11,
        /// decision 2026-10-28-0215 overrule section).</summary>
        internal const string InfoStatus = "Info";

        /// <summary>The VA results-table status glyph of an informational row: neither a tick nor a cross (WORDING W1).</summary>
        internal const string InfoGlyph = "info";

        /// <summary>The line every surface prints where the pass rate used to be when the run has no Pass row (R1,
        /// Adrian 2026-10-27 09:54 "Hide rate when no passes"; WORDING W15, APPROVED, decision 2026-10-27-1740 answer 2).</summary>
        internal const string NoPassRateLine = "No pass rate: Microsoft reports only the rules that fired.";

        /// <summary>The verdict and the display fields the engine result itself carries.</summary>
        internal readonly record struct Classified(
            AssessmentOutcome Outcome, string Severity, string RawSeverity, string Message, string HelpLink);

        /// <summary>
        /// THE classifier. Order matters: an <see cref="IAssessmentError"/> is tested FIRST, because an error has no
        /// severity and must never fall through to a severity mapping; an <see cref="IAssessmentWarning"/> (the
        /// engine describing its own process, not the target) is NotRun too; an <see cref="IAssessmentSuccess"/> is a
        /// rule evaluated and passed. An <see cref="IAssessmentNote"/> is a rule that FIRED, scored from the TYPED
        /// <see cref="IAssessmentNote.Severity"/> (INVARIANT L1, lane assessment-low-info-recommendations-score-passed,
        /// (listed, never scored); Low, Medium, High and any unknown level = Fail (a finding). Before that lane
        /// Information and Low scored Pass, so a fired XpCmdShellOn (xp_cmdshell on, Low) counted as a pass. This is
        /// the ONLY engine-result-severity to outcome decision. Anything else is NotRun: an unrecognised result type
        /// asserted nothing we can read.
        /// </summary>
        internal static Classified Classify(IAssessmentResult r)
        {
            if (r is null)
                return new Classified(AssessmentOutcome.NotRun, NotRunSeverity, "", "the engine returned a null result", "");

            if (r is IAssessmentError)
                // ProbeError.Message already carries the inner SqlException's text (proved live by the critic), so
                // the engine's own message is the reason, alone.
                return new Classified(AssessmentOutcome.NotRun, NotRunSeverity, "", r.Message ?? "", "");

            if (r is IAssessmentWarning)
                // The engine's own definition: "an assessment result describing not the target state but the process of
                // assessment" (its RequirementsWarning is one). Nothing about the target was evaluated: NotRun, with the
                // engine's message. Tested BEFORE the note arm so a type that is both can never score.
                return new Classified(AssessmentOutcome.NotRun, NotRunSeverity, "", r.Message ?? "", "");

            if (r is IAssessmentSuccess)
                // "Represents successfully passed check": the rule was evaluated and passed. Produced only when the
                // engine's EngineConfig.ShouldReportSuccess is on (BELIEVED off on the product's path: the critic's live
                // run returned nothing for rules that did not fire).
                // RawSeverity "" so an old CSV's (Status Passed, RawSeverity Information) row is unambiguously a
                // pre-lane informational note at import (Restore), never a success.
                return new Classified(AssessmentOutcome.Pass, "Pass", "", r.Message ?? "", "");

            if (r is IAssessmentNote n)
            {
                var raw = n.Severity.ToString();
                var outcome = n.Severity switch
                {
                    SeverityLevel.Information => AssessmentOutcome.Info,
                    SeverityLevel.Low => AssessmentOutcome.Fail,
                    SeverityLevel.Medium or SeverityLevel.High => AssessmentOutcome.Fail,
                    // Not one of the four documented levels: the rule fired at a level we cannot rank. Scored as a
                    // finding, never as a pass.
                    _ => AssessmentOutcome.Fail,
                };
                return new Classified(outcome, MapNoteSeverity(raw), raw, r.Message ?? "", n.HelpLink ?? "");
            }

            return new Classified(AssessmentOutcome.NotRun, NotRunSeverity, "",
                $"unrecognised engine result type {r.GetType().FullName}", "");
        }

        /// <summary>The display severity of a fired Low recommendation (WORDING W20, APPROVED: Adrian via widget,
        /// lane"). Before that ruling a Low finding read "Information", the same word as an informational row.</summary>
        internal const string LowSeverity = "Low";

        /// <summary>THE display severity of an engine level (INVARIANT L5, fix round 1): High "Error", Medium "Warning",
        /// Low <see cref="LowSeverity"/>, Information "Information" (an informational row, WORDING W12, no longer
        /// "Pass"). Every VA path that writes a level as a display severity calls this: <see cref="Classify"/>,
        /// <see cref="Restore"/>, the missing-index rows and the ruleset definitions (SqlAssessmentService). Mutant m12
        /// maps Low back to "Information" and must go red.</summary>
        internal static string MapNoteSeverity(string level) => level switch
        {
            "High" => "Error",
            "Medium" => "Warning",
            "Low" => LowSeverity,
            "Information" => "Information",
            _ => "Warning",
        };

        /// <summary>How the VA page shows one display severity: the severity filter value (always the row's own word, since
        /// the page filters on an exact Severity match), the severity card's label
        /// and CSS class, the results-table badge's CSS class, and the rank the cards sort by.</summary>
        internal readonly record struct SeverityDisplay(string Filter, string CardLabel, string CardCss, string BadgeCss, int Rank);

        /// <summary>
        /// ranks, counts or filters a row's severity knows <see cref="LowSeverity"/> as its own severity, through this one
        /// mapping. The rank IS <see cref="AssessmentPdf.SevRank"/>, so the VA cards, the remediation sections and the
        /// Findings PDF's High / Low Priority split cannot disagree (Low ranks 4: Low Priority, with Medium). Labels are
        /// Adrian's: W21 card "Low", W22 filter "Low" (APPROVED, decision 1740); the other labels are the pre-lane ones.
        /// CSS: only EXISTING classes (orchestrator's ruling, decision 1740 overrule section): the Low badge uses
        /// <c>.severity-badge.severity-low</c> (app.css), the Low card the blue <c>.summary-card.info</c> the pre-lane
        /// "Information / Low" card used. Callers: the VA page's SeverityCards, its results-table badge and its
        /// severity filter options.
        /// </summary>
        internal static SeverityDisplay SeverityDisplayOf(string? severity)
        {
            var s = severity ?? "";
            var rank = AssessmentPdf.SevRank(s);
            return s.Trim().ToLowerInvariant() switch
            {
                "error" => new SeverityDisplay(s, "Critical / High", "critical", "error", rank),
                "warning" => new SeverityDisplay(s, "Warning / Medium", "warning", "warning", rank),
                "low" => new SeverityDisplay(s, "Low", "info", "severity-low", rank),
                // A FINDING at "Information" is not an engine result any more (an engine Information row is Info, never
                // a finding): it is a built-in fallback check that declares "Information". Its card keeps the word it
                // carries, as the pre-lane default arm printed it, in the pre-lane blue.
                "information" => new SeverityDisplay(s, "Information", "info", "information", rank),
                _ => new SeverityDisplay(s, s, s.ToLowerInvariant(), s.ToLowerInvariant(), rank),
            };
        }

        /// <summary>The remediation script's three sections.</summary>
        internal enum SeverityBand { High, Medium, Low, Other }

        /// <summary>The remediation-script section of a display severity, from <see cref="AssessmentPdf.SevRank"/>: High
        /// (critical, high, error), Medium (warning, medium), Low (low, information), Other (not listed, as before).</summary>
        internal static SeverityBand BandOf(string? severity) => AssessmentPdf.SevRank(severity) switch
        {
            <= 1 => SeverityBand.High,
            2 or 3 => SeverityBand.Medium,
            4 or 5 => SeverityBand.Low,
            _ => SeverityBand.Other,
        };

        /// <summary>The row Status token for an outcome. NotRun is the existing Unassessed token, so every surface that
        /// already excludes Unassessed (ComplianceScoreService, the report bundles, the PDF status column) excludes it.</summary>
        internal static string StatusFor(AssessmentOutcome o) => o switch
        {
            AssessmentOutcome.Pass => "Passed",
            AssessmentOutcome.Fail => "Failed",
            AssessmentOutcome.Info => InfoStatus,
            _ => ComplianceScoreService.UnassessedStatus,
        };

        // BM:AssessmentResultClassifier.BucketOf — THE row bucket
        /// <summary>
        /// INVARIANT L2 (lane assessment-low-info-recommendations-score-passed, 2026-10-27): <b>every place that turns an
        /// <see cref="AssessmentResult"/> into pass / finding / informational / not-run calls this one function</b>: the
        /// summary counts (<see cref="AssessmentSummary.FromResults"/>), the VA page's cards, glyph, CSS, filters and
        /// treemap, the findings-PDF state, the remediation script. No other member of the product reads
        /// <c>AssessmentResult.Status</c> unless it carries a [ReadsAssessmentStatus] mark with its reason; the guard is
        /// <c>AssessmentResultStatusReadCensusTests</c> (IL over the built product, so razor markup is seen too).
        /// INVARIANT L3: an informational row is never a finding and never a pass on any surface.
        /// NotRun is <see cref="ComplianceScoreService.IsUnassessed"/> (I1); Status "Passed" = Pass; Status
        /// <see cref="InfoStatus"/> = Info; anything else (Failed, a legacy imported "Error") = Finding.
        /// </summary>
        internal static AssessmentBucket BucketOf(AssessmentResult r)
        {
            if (ComplianceScoreService.IsUnassessed(r)) return AssessmentBucket.NotRun;
            if (string.Equals(r.Status, "Passed", StringComparison.OrdinalIgnoreCase)) return AssessmentBucket.Pass;
            if (string.Equals(r.Status, InfoStatus, StringComparison.OrdinalIgnoreCase)) return AssessmentBucket.Info;
            return AssessmentBucket.Finding;
        }

        /// <summary>True when the row is a finding (the bucket every "failed" list, card and fix badge shows).</summary>
        internal static bool IsFinding(AssessmentResult r) => BucketOf(r) == AssessmentBucket.Finding;

        /// <summary>The canonical Status token of a bucket: the value the VA status filter carries.</summary>
        internal static string StatusTokenOf(AssessmentBucket b) => b switch
        {
            AssessmentBucket.Pass => StatusFor(AssessmentOutcome.Pass),
            AssessmentBucket.Finding => StatusFor(AssessmentOutcome.Fail),
            AssessmentBucket.Info => StatusFor(AssessmentOutcome.Info),
            _ => StatusFor(AssessmentOutcome.NotRun),
        };

        /// <summary>Does a row pass the VA page's status filter (values: the tokens of <see cref="StatusTokenOf"/>).</summary>
        internal static bool MatchesStatusFilter(AssessmentResult r, string filter) =>
            string.Equals(StatusTokenOf(BucketOf(r)), filter, StringComparison.OrdinalIgnoreCase);

        /// <summary>The CSS class token the VA results table puts on a row and its status badge: passed, failed, info
        /// (the existing .status-badge.info style: a note, not a pass) or unassessed.</summary>
        internal static string StatusCss(AssessmentResult r) => StatusTokenOf(BucketOf(r)).ToLowerInvariant();

        /// <summary>
        /// today's scoring. Status Passed + RawSeverity Low becomes a finding (and any Low finding's display Severity "Information" becomes
        /// "Low", L5, fix round 1); Status Passed + RawSeverity Information
        /// becomes informational, and its display Severity "Pass" becomes "Information". Every other row is returned
        /// unchanged (a fallback pass and a new success carry RawSeverity ""). The file on disk is untouched. Called by
        /// the VA page's ParseCsvFile, the one CSV import (the single and the multi-file import both go through it).
        /// </summary>
        internal static AssessmentResult Restore(AssessmentResult r)
        {
            var isLow = string.Equals(r.RawSeverity, "Low", StringComparison.OrdinalIgnoreCase);
            if (BucketOf(r) == AssessmentBucket.Pass)
            {
                if (isLow)
                    r.Status = StatusFor(AssessmentOutcome.Fail);
                else if (string.Equals(r.RawSeverity, "Information", StringComparison.OrdinalIgnoreCase))
                {
                    r.Status = StatusFor(AssessmentOutcome.Info);
                    if (string.Equals(r.Severity, "Pass", StringComparison.OrdinalIgnoreCase))
                        r.Severity = MapNoteSeverity("Information");
                }
            }
            // L5 (fix round 1): a Low FINDING read back from any older file (a pre-lane engine Low just re-bucketed above,
            // or a missing-index row, which was always Failed with RawSeverity Low) carried display Severity
            // "Information"; today it reads Low. Only that exact pair is rewritten.
            if (isLow && BucketOf(r) == AssessmentBucket.Finding
                && string.Equals(r.Severity, "Information", StringComparison.OrdinalIgnoreCase))
                r.Severity = MapNoteSeverity("Low");
            return r;
        }

        /// <summary>
        /// The Microsoft Assessment Findings PDF's stat chips, from the summary (moved out of the VA page's
        /// ExportVaQuestPdf so the render proof builds the same chips): TOTAL CHECKS, PASSED (only when the summary has
        /// a pass rate, R1), FINDINGS, INFORMATIONAL (when any, WORDING W6, APPROVED, decision 2026-10-27-1740 answer 1), NOT RUN (when any, I3),
        /// SERVERS ASSESSED (servers that produced results).
        /// </summary>
        internal static List<StatChip> VaStatChips(AssessmentSummary sum, int serversAssessed, bool cb)
        {
            var chips = new List<StatChip>
            {
                new() { Label = "TOTAL CHECKS", Value = sum.TotalChecks.ToString(), Color = "#2563eb" },
            };
            if (sum.HasPassRate)
                chips.Add(new() { Label = "PASSED", Value = sum.PassedChecks.ToString(), Color = AssessmentPdf.Pass(cb) });
            chips.Add(new() { Label = "FINDINGS", Value = sum.FailedChecks.ToString(), Color = AssessmentPdf.Fail(cb) });
            if (sum.InformationalChecks > 0)
                chips.Add(new() { Label = "INFORMATIONAL", Value = sum.InformationalChecks.ToString(), Color = AssessmentPdf.Info });
            if (sum.NotRunChecks > 0)
                chips.Add(new() { Label = "NOT RUN", Value = sum.NotRunChecks.ToString(), Color = AssessmentPdf.Warn(cb) });
            chips.Add(new() { Label = "SERVERS ASSESSED", Value = serversAssessed.ToString(), Color = "#222222" });
            return chips;
        }

        /// <summary>The PDF line naming the informational rows; empty when there are none. The plural is WORDING W8, APPROVED,
        /// decision 2026-10-27-1740 answer 1; the one-row singular is decision 2026-10-28-0215 answer 2.</summary>
        internal static string InformationalNote(int informational) =>
            informational == 1 ? "1 informational note from Microsoft is listed but not scored."
            : informational > 1 ? $"{informational} informational notes from Microsoft are listed but not scored."
            : "";

        /// <summary>THE not-run row. Every path that records a rule, a database or an audit it could not run builds its
        /// row here, so the Status / Severity pair cannot drift between the engine, the per-database, the missing-index
        /// and the fallback paths.</summary>
        internal static AssessmentResult NotRunRow(
            string checkId, string displayName, string message, string targetName, string targetType,
            string category = "", string description = "", string helpLink = "")
            => new()
            {
                CheckId = checkId,
                DisplayId = checkId,
                DisplayName = displayName,
                Message = message,
                Severity = NotRunSeverity,
                RawSeverity = "",
                TargetName = targetName,
                TargetType = targetType,
                Category = category,
                Description = description,
                HelpLink = helpLink,
                Status = ComplianceScoreService.UnassessedStatus,
            };

        /// <summary>The row-status glyph the VA results table shows. A not-run row is neither a tick nor a cross (I3).</summary>
        internal static string StatusGlyph(AssessmentResult r) => BucketOf(r) switch
        {
            AssessmentBucket.NotRun => "not run",
            AssessmentBucket.Pass => "✓",
            AssessmentBucket.Info => InfoGlyph,
            _ => "✗",
        };

        /// <summary>The findings-PDF state for one VA row (the Findings report and the Executive Briefing both call it).
        /// A not-run row is a cannot-see row (label "Cannot see", ranked under the findings, out of the pass rate and out
        /// of the open findings), never a Finding: before this lane anything whose Status did not contain "pass" printed
        /// as a Finding, so an engine error would have been a client-facing finding.</summary>
        /// An informational row is FindingState.Info (label "Info"), already out of the open findings and out of the
        /// pass rate (AssessmentPdf.IsOpen / IsRated): without this arm an "Info" row would print as a Finding.
        internal static (FindingState State, CannotSeeState? CannotSee) FindingStateFor(AssessmentResult r) => BucketOf(r) switch
        {
            AssessmentBucket.NotRun => (FindingState.Warn, CannotSeeState.NotRun),
            AssessmentBucket.Pass => (FindingState.Pass, (CannotSeeState?)null),
            AssessmentBucket.Info => (FindingState.Info, (CannotSeeState?)null),
            _ => (FindingState.Fail, (CannotSeeState?)null),
        };
    }
}
