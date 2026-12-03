/* In the name of God, the Merciful, the Compassionate */

using SQLTriage.Data.Services;

namespace SQLTriage.Components.Shared
{
    /// <summary>
    /// What one sample in a <see cref="Sparkline"/> dot chart actually says. Three states, not two
    /// (A1, 2026-07-20).
    ///
    /// <para>The dot chart used to be <c>List&lt;bool&gt;</c> built straight off
    /// <c>CheckHistoryPoint.Passed</c>. WARN rides Passed=true (ruling #4), so a run that could not
    /// assess the target plotted a GREEN dot — on the page a DBA opens precisely to say "it has been
    /// green for thirty runs". The bool type itself was the defect: a two-state carrier cannot
    /// represent a non-assertion, so every consumer of it was forced to lie. The enum replaces the
    /// bool outright rather than sitting beside it, so the two-state path cannot be reintroduced.</para>
    /// </summary>
    public enum SparkState
    {
        /// <summary>A scorable PASS — the check asserted the control is correct.</summary>
        Pass,

        /// <summary>A scorable FAIL — the check asserted the control is wrong.</summary>
        Fail,

        /// <summary>
        /// Not assessed: the run asserted nothing about the control. It was skipped, informational,
        /// or could not fully assess the target (WARN); SKIP and INFO joined WARN here in sweep2-wp2d
        /// (C22). Neither a pass nor a failure: it is the absence of a verdict, and it is drawn as such.
        /// </summary>
        Unassessed,
    }

    /// <summary>
    /// The single classified mapping from a history point to a <see cref="SparkState"/>.
    ///
    /// <para>This is the ONE place the trend page's dot chart is allowed to read
    /// <c>CheckHistoryPoint.Passed</c>, and it reads it only after the unassessed arm has already
    /// claimed the point. Kept out of <c>CheckTrend.razor</c> so it can be exercised directly —
    /// a mapping that lives inside a Blazor lifecycle method is a mapping no test reaches, which
    /// is how the raw read survived four independent reviews.</para>
    /// </summary>
    public static class SparkStates
    {
        /// <summary>
        /// Classifies one history point. The unassessed arm MUST precede the Passed arm: SKIP, INFO
        /// and WARN all carry Passed=true, so testing Passed first returns
        /// <see cref="SparkState.Pass"/> and the third state becomes unreachable.
        ///
        /// <para>The arm is <see cref="CheckClassification.IsScorableHistory"/>, the same call every
        /// figure on <c>Pages/CheckTrend.razor</c> makes (sweep2-wp2d, C22), so a dot and the pass
        /// rate beside it cannot disagree. A null verdict is unassessed only when the row's severity
        /// is Info or its message starts "SKIP"; any other null-verdict row, including those written
        /// before <c>check_results.verdict</c> existed, keeps the pass/fail reading.</para>
        /// </summary>
        public static SparkState For(CheckHistoryPoint p) =>
            !CheckClassification.IsScorableHistory(p.Verdict, p.Severity, p.Message, p.ErrorMessage) ? SparkState.Unassessed
            : p.Passed ? SparkState.Pass
            : SparkState.Fail;
    }
}
