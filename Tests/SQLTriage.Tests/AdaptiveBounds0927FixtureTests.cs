/* In the name of God, the Merciful, the Compassionate */

// ── L1 stage A (lane service-first-U2, 2026-09-29): the 09-27 noise stops at source ───────────────
//
// Fixtures/alert-fires-2026-09-27-groups.txt holds the ADAPTIVE fire groups of the 2026-09-27 service log
// (build 4164): alerts that learn, whose whole min..max range was on the safe side of the fixed warning, so
// every fire in the group was a learned or trend fire. Each group is probed at its min and its max through
// the real AdaptiveBounds.Decide with the SHIPPED definition and the product floor table, against a stats
// row that would fire at any value past the floor (so only the floor and the fixed warning can decide).
//
// A group entirely at or inside its floor must be suppressed at both ends. A group that straddles its
// floor can still fire at its far end, and then as Warning. The named straddle is
// Disk Write Latency|.\NEW2022|Critical (13 fires, 4.50 to 14.00 ms) against the 10 ms floor.

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using SQLTriage.Data;
using SQLTriage.Data.Models;
using SQLTriage.Data.Services;
using Xunit;
using Xunit.Abstractions;

namespace SQLTriage.Tests;

public sealed class AdaptiveBounds0927FixtureTests
{
    private readonly ITestOutputHelper _out;
    public AdaptiveBounds0927FixtureTests(ITestOutputHelper output) => _out = output;

    private static readonly Regex Line = new(
        @"^\s*(?<n>\d+)\s+(?<name>.+?)\|(?<inst>.+?)\|(?<sev>\w+)\s+min=(?<min>[\d.]+) max=(?<max>[\d.]+)\s*$",
        RegexOptions.CultureInvariant);

    [Fact]
    public void GroupsAtOrBelowFloorAreSuppressed()
    {
        var defs = ShippedByName();
        var path = Path.Combine(AppContext.BaseDirectory, "Fixtures", "alert-fires-2026-09-27-groups.txt");
        var groups = File.ReadAllLines(path).Where(l => !l.StartsWith("#", StringComparison.Ordinal))
            .Select(l => Line.Match(l)).Where(m => m.Success).ToList();
        Assert.True(groups.Count > 0, "HARNESS: the fixture holds no group");

        var failures = new List<string>();
        var straddlers = new List<string>();
        foreach (var m in groups)
        {
            var name = m.Groups["name"].Value;
            var key = $"{name}|{m.Groups["inst"].Value}|{m.Groups["sev"].Value}";
            Assert.True(defs.TryGetValue(name, out var alert), $"HARNESS: no shipped alert named {name}");
            var floor = AdaptiveFloors.For(alert!.Id);
            var lessThan = alert.Operator == "less_than";
            var row = AnyValueFires(alert, lessThan);
            foreach (var probe in new[] { "min", "max" })
            {
                var value = double.Parse(m.Groups[probe].Value, CultureInfo.InvariantCulture);
                var fired = AdaptiveBounds.Decide(alert, value, row, floor, DateTime.UtcNow, false);
                var pastFloor = floor?.Value is double f && (lessThan ? value < f : value > f);
                if (fired != null && !pastFloor)
                    failures.Add($"{key} {probe}={value}: fired {fired.Kind} at or inside the floor {floor?.Value?.ToString() ?? "OFF"}");
                if (fired == null && pastFloor)
                    failures.Add($"{key} {probe}={value}: past the floor {floor!.Value} and short of the fixed warning, yet suppressed");
                if (fired != null) straddlers.Add($"{key} {probe}={value} fires {fired.Kind} (floor {floor!.Value})");
            }
        }
        foreach (var s in straddlers) _out.WriteLine("STILL FIRES: " + s);

        Assert.True(failures.Count == 0, string.Join(Environment.NewLine, failures));
        // The named straddle: 4.50 is suppressed, 14.00 still fires, and only as a learned (Warning-kind) basis.
        Assert.Contains(@"Disk Write Latency|.\NEW2022|Critical max=14 fires LearnedBaseline (floor 10)", straddlers);
        Assert.DoesNotContain(straddlers, s => s.StartsWith(@"Disk Write Latency|.\NEW2022|Critical min=", StringComparison.Ordinal));
    }

    /// <summary>A row whose learned fence sits at the far side of zero from the fixed warning, so the fence
    /// in force is the floor itself: any value past the floor and short of the fixed warning fires.</summary>
    private static BaselineStats AnyValueFires(AlertDefinition alert, bool lessThan) => new()
    {
        AlertId = alert.Id, SampleCount = 40, P50 = 1, Iqr = 1, SpanHours = 192, LastComputed = DateTime.UtcNow,
        ThresholdWarn = 0, ThresholdCrit = 1,                       // upper pair: fence 0
        ThresholdWarnLower = 1e12, ThresholdCritLower = 1e11,       // lower pair: fence 1e12
    };

    private static Dictionary<string, AlertDefinition> ShippedByName()
    {
        var json = AlertDefinitionMigrator.ReadShippedDefaults();
        Assert.False(string.IsNullOrEmpty(json), "HARNESS: the embedded shipped catalogue did not load");
        var file = System.Text.Json.JsonSerializer.Deserialize<AlertDefinitionsFile>(
            json!, new System.Text.Json.JsonSerializerOptions { PropertyNameCaseInsensitive = true });
        return file!.Alerts.ToDictionary(a => a.Name, StringComparer.Ordinal);
    }
}
