/* In the name of God, the Merciful, the Compassionate */

// ── L1 stage B (lane service-first-U2, 2026-09-29): INV-B7, every alert that learns has a floor ─────
//
// The product floor table (AdaptiveFloors) is product-owned and never in the operator's file. Its key set
// must EQUAL the set of shipped alerts with canBaseline true, both ways, read from the EMBEDDED catalogue
// (the bytes that install): an alert that learns with no floor row would fail closed silently, and a floor
// row for an alert that does not learn is a stale decision. No count is pinned: the failure names the id.
//
// And the fail-closed half, engine-side: an operator who sets canBaseline true on an alert the table does
// not list gets NO adaptive fire from it (INV-B7), whatever its stats say.

using System;
using System.Linq;
using System.Text.Json.Nodes;
using SQLTriage.Data;
using SQLTriage.Data.Services;
using Xunit;

namespace SQLTriage.Tests;

public sealed class AdaptiveFloorsCensusTests : IDisposable
{
    private readonly AdaptiveTestHarness _h = new();
    public void Dispose() => _h.Dispose();

    [Fact]
    public void KeySetEqualsShippedCanBaselineSet()
    {
        var json = AlertDefinitionMigrator.ReadShippedDefaults();
        Assert.False(string.IsNullOrEmpty(json), "HARNESS: the embedded shipped catalogue did not load");
        var learning = JsonNode.Parse(json!)!["alerts"]!.AsArray().Select(n => n!.AsObject())
            .Where(o => o["canBaseline"]?.GetValue<bool>() == true)
            .Select(o => o["id"]!.GetValue<string>())
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        Assert.True(learning.Count > 0, "HARNESS: no shipped alert learns, so the comparison is vacuous");

        var tabled = AdaptiveFloors.Table.Keys.ToHashSet(StringComparer.OrdinalIgnoreCase);
        var noFloor = learning.Except(tabled, StringComparer.OrdinalIgnoreCase).OrderBy(x => x, StringComparer.Ordinal).ToList();
        var stale = tabled.Except(learning, StringComparer.OrdinalIgnoreCase).OrderBy(x => x, StringComparer.Ordinal).ToList();
        Assert.True(noFloor.Count == 0,
            "These shipped alerts learn (canBaseline true) but have no AdaptiveFloors row, so they would fail closed "
            + "without anyone deciding it (INV-B7). Add a row with its ruled floor and source, or ship canBaseline false: "
            + string.Join(", ", noFloor));
        Assert.True(stale.Count == 0,
            "These AdaptiveFloors rows name alerts that do not ship canBaseline true, so the table records a decision "
            + "nothing reads. Remove the row, or say why the alert should learn: " + string.Join(", ", stale));
    }

    [Fact]
    public void OperatorCanBaselineOnAnUntabledAlert_firesNothingAdaptive()
    {
        using var baseline = _h.NewBaseline(out var definitions);

        // connection_count: shipped canBaseline false (ruling 1, 2026-09-18 04:21), and no floor row.
        var untabled = definitions.GetAlert("connection_count")!;
        Assert.Null(AdaptiveFloors.For(untabled.Id));
        untabled.CanBaseline = true;   // what an operator can do in their own file
        AdaptiveTestHarness.SeedStats(baseline, untabled.Id, AdaptiveTestHarness.Server,
            AdaptiveTestHarness.UpperFenceRow(untabled.Id, 10));
        Assert.Null(baseline.EvaluateAdaptive(untabled, AdaptiveTestHarness.Server, 50, DateTime.UtcNow));

        // CONTROL: the same stats on a tabled alert (cpu_sql_usage, floor 60, fixed 80) fire past the floor.
        var tabled = definitions.GetAlert("cpu_sql_usage")!;
        AdaptiveTestHarness.SeedStats(baseline, tabled.Id, AdaptiveTestHarness.Server,
            AdaptiveTestHarness.UpperFenceRow(tabled.Id, 10));
        Assert.NotNull(baseline.EvaluateAdaptive(tabled, AdaptiveTestHarness.Server, 70, DateTime.UtcNow));
    }
}
