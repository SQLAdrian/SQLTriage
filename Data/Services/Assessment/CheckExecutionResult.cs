/* In the name of God, the Merciful, the Compassionate */

using System.Collections.Generic;

namespace SQLTriage.Data.Services.Assessment
{
    // BM:CheckExecutionResult.Class — result returned by each assessment check executor
    /// <summary>
    /// Result returned by <see cref="SqlCheckExecutor"/> (the free-tier built-in checks; the PowerShell, WMI and
    /// Registry executors were deleted in lane bundle-assessment-probe-honesty: no shipped probe reached them and they
    /// probed this box, not the target). Carries the outcome and the list of individual assessment results.
    /// </summary>
    internal class CheckExecutionResult
    {
        public string CheckId { get; set; } = "";
        /// <summary>Starts NotRun. The executor sets <see cref="AssessmentOutcome.Pass"/> ONLY after its reader
        /// completed with zero rows (invariant I1; AssessmentResultClassifierTests).</summary>
        public AssessmentOutcome Outcome { get; set; } = AssessmentOutcome.NotRun;
        public List<AssessmentResult> Results { get; } = new();
    }
}
