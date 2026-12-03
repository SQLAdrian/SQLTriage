/* In the name of God, the Merciful, the Compassionate */

using System;
using System.Collections.Generic;
using System.Linq;

namespace SQLTriage.Data.Services
{
    /// <summary>
    /// One row of the "N alerts cannot be evaluated" panel (Components/Shared/EvalFailurePanel.razor): every
    /// <see cref="AlertEvalFailure"/> that shares a server and a cause. Lane
    /// eval-failure-panel-groups-by-server-and-cause (2026-11-16): the panel showed 73 rows for one server in
    /// circuit-breaker back-off, one per alert.
    /// </summary>
    /// <param name="Key">Unique per group: the server name upper-cased, a unit separator, then "B" for back-off or
    /// "C" and the cause's identity. The panel keys its rows by it.</param>
    /// <param name="ServerName">The server name of the group's first member in <paramref name="Members"/> order.</param>
    /// <param name="IsBackOff">True when the members are being skipped by the circuit breaker.</param>
    /// <param name="Cause">What the row shows as its cause. Never empty. The members' own text when they all carry the
    /// same text; the house sentence with <see cref="EvalFailureGroups.ReferencePerAlertWords"/> in the reference's
    /// place when they differ only by that reference.</param>
    /// <param name="LastError">Back-off groups only: the last error most members carry, worded as
    /// <paramref name="Cause"/> is. Null when no member carries one.</param>
    /// <param name="OtherLastErrorCount">Back-off groups only: distinct last errors beyond the one shown (two house
    /// sentences that differ only by their reference are one error).</param>
    /// <param name="FailingSinceUtc">The earliest stamped FirstFailureUtc in the group; default when none is stamped.</param>
    /// <param name="Members">Every record of the group, ordered by FirstFailureUtc, then AlertId (ordinal).</param>
    internal sealed record EvalFailureGroup(
        string Key,
        string ServerName,
        bool IsBackOff,
        string Cause,
        string? LastError,
        int OtherLastErrorCount,
        DateTime FailingSinceUtc,
        IReadOnlyList<AlertEvalFailure> Members);

    /// <summary>
    /// Groups the engine's evaluation-failure snapshot by server and cause. Pure: no I/O, no state, no DI.
    ///
    /// <para>INVARIANT: every row the panel shows names its cause, rows that share a server and a cause are ONE row
    /// with a count, and no record is dropped or counted twice. Pinned by <c>EvalFailurePanelGroupingTests</c> (this
    /// class, one case per input shape) and <c>EvalFailurePanelGroupedRenderTests</c> (the rendered panel).</para>
    ///
    /// <para>The back-off shape is read with the test its producer uses (AlertEvaluationService, the breaker-skip arm
    /// that builds the reason): the summary starts with <see cref="AlertEvaluationService.BreakerBackOffReason"/>,
    /// ordinal, and an earlier error follows the separator. The sentence itself is never copied here.</para>
    ///
    /// <para>ONE CAUSE, MANY REFERENCES (gate round 1, G1): for an exception with no fix hint and no product THROW
    /// sentence, AlertEvaluationService.DescribeEvaluationFailure writes the type name and the house sentence
    /// (<see cref="SafeErrorText.HouseSentenceFormat"/>) with a NEW reference on every call, so alerts failing for one
    /// cause never share a text. Causes and last errors are therefore COMPARED by <see cref="IdentityOf"/>, which
    /// leaves the reference out; the house sentence is recognised only by <see cref="SafeErrorText.IsHouseSentence"/>.
    /// Each member line still shows its own text, because its reference is the operator's pointer into the log.
    /// Pinned by <c>EvalFailurePanelGroupingTests</c> (S17-S20) and
    /// <c>EvalFailurePanelGroupedRenderTests.House_sentence_failures_on_one_server_are_one_row</c>.</para>
    /// </summary>
    internal static class EvalFailureGroups
    {
        /// <summary>What a row shows in the reference's place when its members' house sentences differ only by reference.</summary>
        internal const string ReferencePerAlertWords = "(one per alert, listed below)";

        // Leads the identity of a house sentence. Every other identity is a TRIMMED text, and U+001F is white space to
        // Trim, so no real text can equal a house identity (a look-alike with an empty reference included).
        private const string HouseIdentityMark = "\u001f";

        private static readonly string HouseSentenceWithoutReference = string.Format(SafeErrorText.HouseSentenceFormat, string.Empty);

        /// <summary>The cause shown for a record whose reason is null, empty or whitespace (an older or hand-edited store file).</summary>
        internal const string NoReasonRecorded = "No reason was recorded.";

        /// <summary>What the breaker-skip arm puts between its own sentence and the error the pair already carried.</summary>
        internal const string LastErrorSeparator = " Last error: ";

        /// <summary>One group per (server, cause). The breaker is per server, so a server has at most ONE back-off group.</summary>
        internal static IReadOnlyList<EvalFailureGroup> Group(IEnumerable<AlertEvalFailure> failures)
        {
            if (failures == null) return Array.Empty<EvalFailureGroup>();

            var groups = failures.GroupBy(KeyOf, StringComparer.Ordinal).Select(g => Build(g.Key, g)).ToList();

            // Deterministic for any input order: the snapshot comes from a ConcurrentDictionary, whose order is arbitrary.
            return groups.OrderBy(g => g.FailingSinceUtc).ThenBy(g => g.ServerName, StringComparer.OrdinalIgnoreCase).ThenBy(g => g.Cause, StringComparer.Ordinal).ThenBy(g => g.Key, StringComparer.Ordinal).ToList();
        }

        /// <summary>
        /// True when a member line must show the member's own reason: it says something the row does not. In a
        /// back-off group that is a last error other than the row's, or text that is not a last error at all; a member
        /// that carries only the back-off sentence, or the row's own last error, shows nothing extra. In any other
        /// group it is a house sentence whose reference the row does not show (the row shows
        /// <see cref="ReferencePerAlertWords"/> in its place); a member whose text IS the row's cause shows nothing extra.
        /// </summary>
        internal static bool ShowsOwnSummary(EvalFailureGroup group, AlertEvalFailure member)
        {
            var summary = member.ErrorSummary;
            if (summary == null) return false;
            if (!group.IsBackOff) return !string.Equals(CauseKeyOf(summary), group.Cause, StringComparison.Ordinal);
            if (string.Equals(summary, AlertEvaluationService.BreakerBackOffReason, StringComparison.Ordinal)) return false;

            var own = LastErrorOf(summary);
            if (own == null) return !ContinuesWithSeparator(summary);
            return !string.Equals(own, group.LastError, StringComparison.Ordinal);
        }

        internal static bool IsBackOffSummary(string? summary) =>
            summary != null && summary.StartsWith(AlertEvaluationService.BreakerBackOffReason, StringComparison.Ordinal);

        /// <summary>The earlier error a back-off reason carries, trimmed; null when it carries none.</summary>
        internal static string? LastErrorOf(string? summary)
        {
            if (!ContinuesWithSeparator(summary)) return null;
            var text = summary!.Substring(AlertEvaluationService.BreakerBackOffReason.Length + LastErrorSeparator.Length).Trim();
            return text.Length == 0 ? null : text;
        }

        private static bool ContinuesWithSeparator(string? summary) =>
            IsBackOffSummary(summary)
            && string.CompareOrdinal(summary, AlertEvaluationService.BreakerBackOffReason.Length, LastErrorSeparator, 0, LastErrorSeparator.Length) == 0;

        private static string CauseKeyOf(string? summary) =>
            string.IsNullOrWhiteSpace(summary) ? NoReasonRecorded : summary.Trim();

        /// <summary>
        /// What a cause or last-error text is COMPARED by, never what is shown. A house sentence, with or without the
        /// "XxxException: " prefix DescribeEvaluationFailure writes, is its prefix and the sentence without its
        /// reference; any other text is itself. <paramref name="text"/> is already trimmed.
        /// </summary>
        private static string IdentityOf(string text)
        {
            var typed = SafeErrorText.TypedPrefixLength(text);
            return SafeErrorText.IsHouseSentence(text.Substring(typed))
                ? HouseIdentityMark + text.Substring(0, typed) + HouseSentenceWithoutReference
                : text;
        }

        /// <summary>
        /// What the row shows for texts that share one identity: the text itself when they are all the same text.
        /// Texts that share an identity and still differ are house sentences that differ by reference, so the row
        /// shows their prefix and the house sentence with <see cref="ReferencePerAlertWords"/> in the reference's place.
        /// </summary>
        private static string ShownFor(IEnumerable<string> textsOfOneIdentity)
        {
            var distinct = textsOfOneIdentity.Distinct(StringComparer.Ordinal).ToList();
            if (distinct.Count == 1) return distinct[0];
            return distinct[0].Substring(0, SafeErrorText.TypedPrefixLength(distinct[0]))
                + string.Format(SafeErrorText.HouseSentenceFormat, ReferencePerAlertWords);
        }

        private static string KeyOf(AlertEvalFailure f)
        {
            var backOff = IsBackOffSummary(f.ErrorSummary);
            return (f.ServerName ?? string.Empty).ToUpperInvariant() + "\u001f" + (backOff ? "B" : "C" + IdentityOf(CauseKeyOf(f.ErrorSummary)));
        }

        private static EvalFailureGroup Build(string key, IEnumerable<AlertEvalFailure> records)
        {
            var members = records
                .OrderBy(m => m.FirstFailureUtc)
                .ThenBy(m => m.AlertId, StringComparer.Ordinal)
                .ThenBy(m => m.ServerName, StringComparer.Ordinal)
                .ToList();

            var first = members[0];
            var backOff = IsBackOffSummary(first.ErrorSummary);

            string? lastError = null;
            var otherLastErrors = 0;
            if (backOff)
            {
                // The last error most members carry; a tie goes to the one whose earliest carrier failed first, then ordinal text.
                // Compared by identity, so house sentences that differ only by reference are ONE last error.
                var candidates = members
                    .Select(m => (Text: LastErrorOf(m.ErrorSummary), m.FirstFailureUtc))
                    .Where(c => c.Text != null)
                    .GroupBy(c => IdentityOf(c.Text!), StringComparer.Ordinal)
                    .Select(g => (Text: ShownFor(g.Select(c => c.Text!)), Count: g.Count(), Earliest: g.Min(c => c.FirstFailureUtc)))
                    .OrderByDescending(c => c.Count).ThenBy(c => c.Earliest).ThenBy(c => c.Text, StringComparer.Ordinal)
                    .ToList();
                if (candidates.Count > 0)
                {
                    lastError = candidates[0].Text;
                    otherLastErrors = candidates.Count - 1;
                }
            }

            var stamped = members.Where(m => m.FirstFailureUtc != default).Select(m => m.FirstFailureUtc).ToList();
            var since = stamped.Count > 0 ? stamped.Min() : default;

            return new EvalFailureGroup(
                key,
                first.ServerName ?? string.Empty,
                backOff,
                backOff ? AlertEvaluationService.BreakerBackOffReason : ShownFor(members.Select(m => CauseKeyOf(m.ErrorSummary))),
                lastError,
                otherLastErrors,
                since,
                members);
        }
    }
}
