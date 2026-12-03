/* In the name of God, the Merciful, the Compassionate */

using System.Reflection;
using SQLTriage.Data;
using SQLTriage.Data.Models;
using SQLTriage.Data.Services;

namespace SQLTriage.Tests;

/// <summary>
/// T22 (lane service-first-U3, INV-Q4, L0 F1). Which rule SENT a notification is this cycle's firing basis, never the
/// history row's <c>basis_kind</c> (which every breach cycle overwrites). The breakthrough decision reads the in-memory
/// state the fire path set from THIS cycle's basis before NotifyFiringCycle ran, and the <c>Alert sent:</c> line names
/// that tier and basis. A temp history database, quiet cause alerts on.
/// </summary>
public sealed class BreakthroughReadsThisCyclesBasisTests
{
    private static void SetRowBasis(U3EngineHarness h, string alertId, string basis)
    {
        using var conn = SqliteCipherHelper.OpenEncrypted(h.HistoryConnectionString);
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "UPDATE alert_history SET basis_kind = @b WHERE alert_id = @a";
        cmd.Parameters.AddWithValue("@b", basis);
        cmd.Parameters.AddWithValue("@a", alertId);
        Assert.True(cmd.ExecuteNonQuery() > 0, "no history row to set: the harness wrote nothing");
    }

    /// <summary>(1) The row says LearnedBaseline from an earlier cycle; this cycle crossed the fixed Critical: sent now,
    /// with exactly one Alert sent: line naming THIS cycle's tier and basis.</summary>
    [Fact]
    public async Task TheRowSaysLearned_thisCycleCrossedTheFixedCritical_itIsSentNow()
    {
        using var h = new U3EngineHarness(new AlertGlobalDefaults { QuietCauseAlerts = true }, U3EngineHarness.WebhookOnly());
        var cause = U3EngineHarness.Standard("cpu_sql_usage");

        await h.CycleAsync(cause, 15);                                      // Warning, withheld
        SetRowBasis(h, cause.Id, nameof(AlertBasisKind.LearnedBaseline));   // an earlier cycle's basis on the row
        await h.CycleAsync(cause, 25);                                      // this cycle: fixed Critical

        Assert.Equal(1, h.WebhookPosts);
        var sent = Assert.Single(h.LinesStarting("Alert sent:"));
        Assert.Contains("tier: Critical", sent);
        Assert.Contains("basis: FixedThreshold", sent);
    }

    /// <summary>(2) The reverse: the row says FixedThreshold, this cycle's basis is not fixed: withheld. INV-B3 means the
    /// engine never produces a learned Critical, so this row drives the one decision point directly.</summary>
    [Fact]
    public async Task TheRowSaysFixed_thisCycleIsLearned_itIsWithheld()
    {
        using var h = new U3EngineHarness(new AlertGlobalDefaults { QuietCauseAlerts = true }, U3EngineHarness.WebhookOnly());
        var cause = U3EngineHarness.Standard("cpu_sql_usage");
        await h.CycleAsync(cause, 15);                                      // row: FixedThreshold, state withheld
        var state = Assert.Single(h.Engine.ActiveAlerts);
        state.BasisKind = nameof(AlertBasisKind.LearnedBaseline);
        state.ThresholdTier = "Critical";
        h.ExpireCooldown(cause.Id);

        var notify = typeof(AlertEvaluationService).GetMethod("NotifyFiringCycle", BindingFlags.Instance | BindingFlags.NonPublic)!;
        notify.Invoke(h.Engine, new object[] { cause, state, AlertEvaluationService.StateKey(cause.Id, U3EngineHarness.Server), false });
        await h.Engine.LastFiringDispatch;

        Assert.Equal(0, h.WebhookPosts);
        Assert.True(state.NotifyWithheld);
    }

    /// <summary>(3) On both fire paths the state carries THIS cycle's basis and tier when NotifyFiringCycle runs: the
    /// Alert sent: line (written inside it) names them.</summary>
    [Fact]
    public async Task BothFirePaths_setTheStatesBasisAndTierBeforeTheDecision()
    {
        using var h = new U3EngineHarness(new AlertGlobalDefaults(), U3EngineHarness.WebhookOnly());
        await h.CycleAsync(U3EngineHarness.Standard("instance_unreachable"), 25);     // standard path, Critical
        await h.SpecialCycleAsync(U3EngineHarness.Special("u3_special_probe"));       // special path, Warning 0

        var sent = h.LinesStarting("Alert sent:");
        Assert.Equal(2, sent.Count);
        Assert.Contains(sent, l => l.Contains("U3 subject instance_unreachable", StringComparison.Ordinal)
                                   && l.Contains("tier: Critical") && l.Contains("basis: FixedThreshold"));
        Assert.Contains(sent, l => l.Contains("U3 special u3_special_probe", StringComparison.Ordinal)
                                   && l.Contains("tier: Warning") && l.Contains("basis: FixedThreshold"));
    }
}
