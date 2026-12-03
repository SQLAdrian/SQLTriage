/* In the name of God, the Merciful, the Compassionate */

using System;
using System.IO;
using System.Linq;
using SQLTriage.Components.Shared;
using SQLTriage.Data.Services;
using Xunit;

namespace SQLTriage.Tests;

public sealed class LiveTimeAxisTests
{
    [Fact]
    public void C3_H4_no_live_drawing_maps_time_outside_the_one_axis()
    {
        // TRIPWIRE over characters (the sources' text), not a parse: the guarantee is that every caller calls LiveTimeAxis;
        // this only catches a copy of the map written again with the ring's span.
        var dir = Path.Combine(LiveTileSamples.RepoRoot(), "Components", "Shared");
        var files = Directory.GetFiles(dir, "Live*.cs").Where(f => Path.GetFileName(f) != "LiveTimeAxis.cs").ToList();
        Assert.True(files.Count >= 6, "the Live*.cs files were found");
        foreach (var f in files)
        {
            var text = File.ReadAllText(f);
            Assert.False(text.Contains("RingSpan.TotalMilliseconds", StringComparison.Ordinal), Path.GetFileName(f) + " maps time itself");
            Assert.False(text.Contains("RingSpan.Ticks", StringComparison.Ordinal), Path.GetFileName(f) + " maps time itself");
        }
        var page = File.ReadAllText(Path.Combine(LiveTileSamples.RepoRoot(), "Pages", "SessionsTimeline.razor"));
        Assert.DoesNotContain("- LiveSampleMath.RingSpan", page, StringComparison.Ordinal);
        foreach (var caller in new[] { "LiveLaneGeometry.cs", "LiveSessionHistory.cs", "LiveCursor.cs", "LiveTileLayout.cs" })
            Assert.Contains("LiveTimeAxis.", File.ReadAllText(Path.Combine(dir, caller)), StringComparison.Ordinal);
        Assert.Contains("LiveTimeAxis.Start(", page, StringComparison.Ordinal);
    }

    [Fact]
    public void the_inverse_maps_an_x_back_to_its_time()
    {
        var newest = new DateTime(2026, 11, 25, 1, 0, 0, DateTimeKind.Utc);
        var start = LiveTimeAxis.Start(newest);
        Assert.Equal(newest - LiveSampleMath.RingSpan, start);
        Assert.Equal(0, LiveTimeAxis.X(start, start, 1000));
        Assert.Equal(1000, LiveTimeAxis.X(newest, start, 1000));
        var t = start.AddSeconds(450);
        Assert.Equal(t, LiveTimeAxis.At(LiveTimeAxis.X(t, start, 1000) / 1000, newest));
        Assert.Equal(500, LiveTimeAxis.Width(TimeSpan.FromSeconds(450), 1000), 9);
    }
}
