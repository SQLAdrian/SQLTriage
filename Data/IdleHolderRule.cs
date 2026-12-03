/* In the name of God, the Merciful, the Compassionate */

using System;

namespace SQLTriage.Data
{
    /// <summary>
    /// Lane live-timeline-chips-4b (step 4b of the Live Sessions timeline; meta
    /// IDLE chip (Components/Shared/LiveChipMath.cs) and the old Live Sessions page's triage strip (Pages/Sessions.razor,
    /// TriageHighlights, inside its Where before .Take(5)). The whole predicate lives here, never a second copy: no request
    /// AND the session's status is 'sleeping' AND it holds an open transaction AND it has been idle at least
    /// <see cref="MinSeconds"/>. An unknown idle age is not 30 s (false). Before this rule the old page showed an idle holder
    /// at "0 s", so an application that runs a transaction statement by statement flickered on and off (the design item's
    /// flicker). Head blockers are NOT decided here: both pages keep showing them at any age.
    /// Tests: IdleHolderRuleTests (the predicate); LiveChipMathTests (the timeline's rows I1 to I10); tripwire
    /// IdleHolderRuleTests.C9_both_pages_call_the_one_rule (characters, not a parse).
    /// </summary>
    public static class IdleHolderRule
    {
        /// <summary>
        /// Ruling R3: an idle holder is shown only after 30 s idle, the same figure as PainNow's BlockingWarningSeconds
        /// </summary>
        public const int MinSeconds = 30;

        /// <summary>
        /// True when a session is an idle holder worth a chip: <paramref name="hasRequest"/> false, <paramref name="sessionStatus"/>
        /// 'sleeping' (ordinal, ignore case), <paramref name="openTransactionCount"/> above 0 and <paramref name="idleSeconds"/>
        /// at least <see cref="MinSeconds"/> (null is false).
        /// </summary>
        public static bool Shows(bool hasRequest, string? sessionStatus, int openTransactionCount, int? idleSeconds) =>
            !hasRequest
            && string.Equals(sessionStatus, "sleeping", StringComparison.OrdinalIgnoreCase)
            && openTransactionCount > 0
            && idleSeconds is { } idle && idle >= MinSeconds;
    }
}
