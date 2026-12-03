/* In the name of God, the Merciful, the Compassionate */

#nullable enable

using System.Threading;
using System.Threading.Tasks;

namespace SQLTriage.Data.Services;

/// <summary>
/// The scheduled task engine's hook for the change verification loop (lane change-plan-3-verification-loop, brief I7, R7).
/// Declared in ALWAYS-COMPILED code so <see cref="ScheduledTaskEngine"/> names no gated type: the implementation lives in
/// the Compile-Removed ChangeVerification folder and is registered only inside <c>#if !SQLT_NO_REPORT_CHANGE_PLAN</c>, so a
/// community engine receives null and calls nothing (CommunityAssemblyGatedNeedleCensusTests).
/// </summary>
public interface IChangeVerificationTick
{
    /// <summary>Runs every due check once. Called on each engine tick, after the gate, started and not awaited; the
    /// implementation guards its own single flight and never throws for a failed capture.</summary>
    Task RunDueAsync(CancellationToken ct);
}
