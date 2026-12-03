/* In the name of God, the Merciful, the Compassionate */

using SQLTriage.Data.Models;

namespace SQLTriage.Data.Services
{
    /// <summary>
    /// THE ONE PLACE the words for a "cannot see" result live (lane framework-m5, ruling O7). Every label
    /// surface (the results badge, the CSV, the findings PDF, the finding translator) renders from here,
    /// never from <see cref="CheckResult.Message"/>. The text below is the orchestrator's PROPOSED wording,
    /// put to Adrian as one question; his answer is an edit to this file only.
    /// </summary>
    public static class CannotSeeText
    {
        /// <summary>The results-grid badge for any cannot-see state.</summary>
        public static string Badge => "cannot see";

        /// <summary>The findings-PDF state label for any cannot-see state.</summary>
        public static string PdfLabel => "Cannot see";

        /// <summary>The results-grid badge for an ERROR (it read "skipped" before this lane; a client-visible change in Adrian's O7 question).</summary>
        public static string ErrorBadge => "error";

        /// <summary>The full sentence a client reads for a cannot-see state, with its reason.</summary>
        public static string Describe(CannotSeeState state, string? detail) => state switch
        {
            CannotSeeState.NotPermitted =>
                $"Cannot see - the login lacks a permission this check needs ({Detail(detail, "a required permission")}). This is not a clean result.",
            CannotSeeState.NotReachable =>
                $"Cannot see - {Detail(detail, "the target")} could not be opened. This is not a clean result.",
            CannotSeeState.NothingReturned =>
                "Cannot see - the check ran but returned nothing to judge. This is not a clean result.",
            CannotSeeState.PartialCoverage =>
                $"{PartialCoveragePrefix}{Detail(WithoutPartialCoveragePrefix(detail), "the check could not read all of its scope.")} This is not a clean result.",
            CannotSeeState.NotRun =>
                "Cannot see - this SQLTriage build or licence did not run this check. This is not a clean result.",
            _ => "Cannot see - this is not a clean result.",
        };

        /// <summary>An Extended Events ring buffer whose XML view is truncated (lane bundle-xe-ring-buffer-panels, ruling O on
        /// the brief: the approved PartialCoverage wording). Decided by <see cref="XeRingCoverage"/>.</summary>
        public static string RingBufferFullNewestHidden =>
            "Coverage unknown - the system_health ring buffer is full, so its newest events are not visible. This is not a clean result.";

        /// <summary>An Extended Events ring buffer that wrapped and overwrote its oldest events (NEW, lane
        /// bundle-xe-ring-buffer-panels). Decided by <see cref="XeRingCoverage"/>.</summary>
        public static string RingBufferWrappedOldestLost =>
            "Coverage unknown - the system_health ring buffer wrapped, so its oldest events were overwritten. This is not a clean result.";

        /// <summary><see cref="Describe(CannotSeeState, string?)"/> for a result, or null when it is not a cannot-see result.</summary>
        public static string? Describe(CheckResult r) =>
            r.CannotSee is { } s ? Describe(s, r.CannotSeeReason) : null;

        private static string Detail(string? detail, string fallback) =>
            string.IsNullOrWhiteSpace(detail) ? fallback : detail.Trim();

        /// <summary>The words a PartialCoverage sentence starts with.</summary>
        private const string PartialCoveragePrefix = "Coverage unknown - ";

        /// <summary>
        /// Lane bundle-change-plan-residuals (row 3b): most corpus WARN reasons already begin "Coverage unknown - " (289 of
        /// 302 rows on OLD2017, 2026-10-28), so the sentence read "Coverage unknown - Coverage unknown - ...". The detail
        /// loses that leading prefix ONCE (ordinal, after trimming leading white space, so a detail that is only the prefix
        /// falls back to the state's own words); nothing else in it changes. Pinned by
        /// CheckOutcomeTests.A_partial_coverage_reason_that_starts_with_the_prefix_does_not_print_it_twice.
        /// </summary>
        private static string? WithoutPartialCoveragePrefix(string? detail)
        {
            var t = detail?.TrimStart();
            return t is not null && t.StartsWith(PartialCoveragePrefix, System.StringComparison.Ordinal)
                ? t.Substring(PartialCoveragePrefix.Length)
                : detail;
        }
    }
}
