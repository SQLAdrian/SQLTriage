/* In the name of God, the Merciful, the Compassionate */

using SQLTriage.Data.Models;
using SQLTriage.Data.Services;

namespace SQLTriage.Tests;

/// <summary>
/// Lane alert-cadence-tiers (2026-10-15), A5 and A8, read from the product IL with the house decoder
/// (<see cref="U3IlGraph"/>): STRUCTURE, not characters, and sets only, never a count. Split out of
/// AlertReminderCadenceTests so that class, which counts the HTTP requests the engine makes, never reads the assembly
/// (ProductCountGuardCensusTests is type-granular; this class carries its [PinsNoProductNumber] mark).
/// </summary>
// Walks the product IL through U3IlGraph (lane alert-cadence-tiers, 2026-10-15, A5 and A8): the callers of
// HistoryResolve, CloseEpisode, DispatchResolved and AlertCadence.LabelForDispatch, each asserted EQUAL to a named
// set, and the unresolved-token list empty; the engine-driving tests that count requests live in
// AlertReminderCadenceTests, which reads no IL. Deliberately NOT under Gated\.
[PinsNoProductNumber("pins no number: asserts the caller sets of HistoryResolve, CloseEpisode, DispatchResolved and "
    + "AlertCadence.LabelForDispatch equal named methods and that no token is unresolved. Nothing counted in the "
    + "assembly, nothing frozen, nothing to invalidate.")]
public sealed class AlertEpisodeCloseCensusTests
{
    private const string Aes = "SQLTriage.Data.Services.AlertEvaluationService";

    // ── A5 census: who may close an episode (IL, structure) ─────────────────────────────────────────────────

    /// <summary>
    /// The history row of an episode is resolved from exactly three methods: <c>CloseEpisode</c> (the one that may send a
    /// resolved note), <c>PruneUnmonitoredAlertKeys</c> (nothing measured it: no note) and the startup repair
    /// <c>ResolveStrandedCumulativeAlertsAsync</c> (no state in this process: no note); and CloseEpisode is called from
    /// exactly the three closes that may tell a channel. Read from the product IL with the house decoder (U3IlGraph), so
    /// a new close that resolves a row without the shared method goes red here.
    /// </summary>
    [Fact]
    public void HistoryResolve_is_called_only_from_the_three_named_closes()
    {
        var g = U3IlGraph.Product();
        Assert.True(g.Unresolved.Count == 0, "Unresolved IL tokens: " + string.Join("; ", g.Unresolved.Take(10)));
        var aes = typeof(AlertEvaluationService);
        SortedSet<string> CallersOf(string name) => new(g.CallersOf(c => c.DeclaringType == aes && c.Name == name)
            .Select(x => U3IlGraph.Name(x.Owner)), StringComparer.Ordinal);

        Assert.Equal(new[] { Aes + ".CloseEpisode", Aes + ".PruneUnmonitoredAlertKeys", Aes + ".ResolveStrandedCumulativeAlertsAsync" },
            CallersOf("HistoryResolve"));
        Assert.Equal(new[] { Aes + ".ApplyObservedValueAsync", Aes + ".EvaluateSpecialAlertAsync", Aes + ".ResolveCleared" },
            CallersOf("CloseEpisode"));
        Assert.Equal(new[] { Aes + ".CloseEpisode" }, CallersOf("DispatchResolved"));
    }

    [Fact]
    public void TheLabel_isAppliedOnlyByTheDispatcher_andAnOpeningIsReturnedUnchanged()
    {
        var g = U3IlGraph.Product();
        var callers = new SortedSet<string>(g.CallersOf(c => c.DeclaringType == typeof(AlertCadence) && c.Name == nameof(AlertCadence.LabelForDispatch))
            .Select(x => U3IlGraph.Name(x.Owner)), StringComparer.Ordinal);
        Assert.Equal(new[] { "SQLTriage.Data.Services.NotificationChannelService.DispatchAsync" }, callers);

        var opened = new AlertNotification { AlertName = "n", Message = "m" };
        Assert.Same(opened, AlertCadence.LabelForDispatch(opened));
        Assert.Equal("n", opened.AlertName);
        Assert.Equal("m", opened.Message);
    }
}
