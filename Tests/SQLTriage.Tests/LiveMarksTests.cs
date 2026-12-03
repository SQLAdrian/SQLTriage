/* In the name of God, the Merciful, the Compassionate */

using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging.Abstractions;
using SQLTriage.Components.Shared;
using SQLTriage.Data.Models;
using SQLTriage.Data.Services;
using Xunit;

namespace SQLTriage.Tests;

/// <summary>
/// Lane live-sessions-timeline-lanes (step 2b), section 4.3 of meta
/// evidence/live-sessions-timeline-2026-11-19/BRIEF-step2b-live-timeline-lanes.md with critic rulings F5, F11, S11, S12 and
/// rest builder stop ruling Y2: the blocking marks (rows M1 to M7) on <see cref="LiveMarks"/>, and
/// BlockingHistoryService.GetEventsWithStatusAsync telling "none" from "not read" against a real local store.
/// </summary>
public sealed class LiveMarksTests
{
    private static readonly DateTime Now = new(2026, 11, 21, 7, 0, 0, DateTimeKind.Utc);
    private static readonly DateTime WindowStart = Now - TimeSpan.FromMinutes(15);

    private static BlockingEvent Ev(int blocker, int blocked, DateTime capturedUtc, int seconds) => new()
    {
        ServerName = "MSI\\NEW2022", CapturedUtc = capturedUtc, BlockerSpid = blocker, BlockedSpid = blocked,
        DurationSeconds = seconds, WaitType = "LCK_M_S",
    };

    private static LiveSample Newest(DateTime serverUtc, TimeSpan appAhead) => new()
    {
        Kind = LiveSampleKind.Data, Server = "MSI\\NEW2022", TickSeconds = 2, ServerUtc = serverUtc, MadeUtc = serverUtc + appAhead,
        ServerLocal = serverUtc.AddHours(13),
    };

    [Fact]
    public void M1_no_saved_event_gives_no_mark()
    {
        Assert.Empty(LiveMarks.Incidents(Array.Empty<BlockingEvent>(), TimeSpan.Zero, WindowStart));
        var ring = new[] { Newest(Now, TimeSpan.Zero) };
        Assert.Empty(LiveLaneGeometry.Build(ring, null, Array.Empty<LiveMarkIncident>()).Marks);
    }

    [Fact]
    public void M4_one_incident_saved_at_every_poll_is_one_mark_at_its_start_showing_the_longest_row()
    {
        var start = Now.AddMinutes(-5);
        var rows = new[] { Ev(60, 61, start.AddSeconds(5), 5), Ev(60, 61, start.AddSeconds(10), 10), Ev(60, 61, start.AddSeconds(15), 15) };
        var m = Assert.Single(LiveMarks.Incidents(rows, TimeSpan.Zero, WindowStart));
        Assert.Equal(start, m.StartServerUtc);
        Assert.Equal(15, m.Detail.DurationSeconds);
        // A second incident of the same pair (a start 60 s later) is its own mark.
        var two = LiveMarks.Incidents(rows.Append(Ev(60, 61, start.AddSeconds(70), 5)), TimeSpan.Zero, WindowStart);
        Assert.Equal(2, two.Count);
    }

    [Fact]
    public void M5_marks_are_placed_on_the_server_clock()
    {
        var appAhead = TimeSpan.FromSeconds(30);
        var newest = Newest(Now, appAhead);
        Assert.Equal(appAhead, LiveMarks.Offset(newest));
        var m = Assert.Single(LiveMarks.Incidents(new[] { Ev(60, 61, Now.AddMinutes(-2) + appAhead, 10) }, LiveMarks.Offset(newest), WindowStart));
        Assert.Equal(Now.AddMinutes(-2).AddSeconds(-10), m.StartServerUtc);
        Assert.Equal(Now - TimeSpan.FromMinutes(15) + appAhead - TimeSpan.FromHours(1), LiveMarks.ReadFromUtc(newest));
    }

    [Fact]
    public void M7_a_CapturedUtc_of_kind_Local_lands_at_the_same_instant_as_kind_Utc()
    {
        var utc = Now.AddMinutes(-3);
        var local = utc.ToLocalTime();
        Assert.Equal(DateTimeKind.Local, local.Kind);
        var a = LiveMarks.Incidents(new[] { Ev(1, 2, utc, 5) }, TimeSpan.Zero, WindowStart).Single();
        var b = LiveMarks.Incidents(new[] { Ev(1, 2, local, 5) }, TimeSpan.Zero, WindowStart).Single();
        Assert.Equal(a.StartServerUtc, b.StartServerUtc);
        Assert.Equal(DateTimeKind.Utc, b.StartServerUtc.Kind);
    }

    [Fact]
    public void M2_marks_at_the_edge_and_at_the_same_second_are_drawn_inside_and_apart()
    {
        var ring = Enumerable.Range(0, 450).Select(i => Newest(Now.AddSeconds(-2 * (449 - i)), TimeSpan.Zero)).ToArray();
        var windowStart = ring[^1].ServerUtc!.Value - TimeSpan.FromMinutes(15);
        var events = new[]
        {
            Ev(10, 11, windowStart.AddSeconds(20), 60),   // began before the window, ended inside it: clamped to the left edge
            Ev(20, 21, Now.AddMinutes(-4), 6),
            Ev(30, 31, Now.AddMinutes(-4), 6),            // the same second as the one above
            Ev(40, 41, windowStart.AddMinutes(-30), 5),   // ended before the window: no mark
        };
        var incidents = LiveMarks.Incidents(events, TimeSpan.Zero, windowStart);
        Assert.Equal(3, incidents.Count);
        var marks = LiveLaneGeometry.Build(ring, null, incidents).Marks;
        Assert.Equal(3, marks.Count);
        var xs = marks.Select(m => double.Parse(m.X, System.Globalization.CultureInfo.InvariantCulture)).ToList();
        Assert.All(xs, x => Assert.InRange(x, 0, LiveLaneGeometry.PlotWidth - LiveMarks.MarkWidth));
        Assert.Equal(0, xs[0]);
        Assert.True(Math.Abs(xs[2] - xs[1]) >= LiveMarks.MarkWidth);   // both clickable
        Assert.Equal(new[] { 0, 1, 2 }, marks.Select(m => m.Index).OrderBy(i => i));
        Assert.Equal(2000, LiveMarks.MaxRows);                         // M6's cap
    }

    private static double[] MarkXs(LiveLanesShape g) =>
        g.Marks.Select(m => double.Parse(m.X, System.Globalization.CultureInfo.InvariantCulture)).ToArray();

    [Fact]
    public void M2b_three_marks_at_the_right_edge_stay_inside_and_apart()
    {
        // Gate round 1 ruling R2: one head blocker, three sessions blocked at the same second, 6 s before the newest sample.
        var ring = Enumerable.Range(0, 450).Select(i => Newest(Now.AddSeconds(-2 * (449 - i)), TimeSpan.Zero)).ToArray();
        var windowStart = ring[^1].ServerUtc!.Value - TimeSpan.FromMinutes(15);
        var incidents = LiveMarks.Incidents(new[] { 2, 3, 4 }.Select(b => Ev(1, b, Now, 6)), TimeSpan.Zero, windowStart);
        Assert.Equal(3, incidents.Count);
        var xs = MarkXs(LiveLaneGeometry.Build(ring, null, incidents));
        Assert.Equal(3, xs.Length);
        Assert.All(xs, x => Assert.InRange(x, 0, LiveLaneGeometry.PlotWidth - LiveMarks.MarkWidth));
        for (int k = 1; k < xs.Length; k++) Assert.True(xs[k] - xs[k - 1] >= LiveMarks.MarkWidth - 0.01, $"marks {k - 1} and {k}: {xs[k - 1]} {xs[k]}");
        Assert.Equal(LiveLaneGeometry.PlotWidth - LiveMarks.MarkWidth, xs[^1]);
    }

    [Fact]
    public void M2c_more_marks_than_fit_stay_inside_and_in_order()
    {
        // Gate round 1 ruling R2: 200 marks x 6 units > 1000: all inside, in start order; overlap allowed.
        var ring = Enumerable.Range(0, 450).Select(i => Newest(Now.AddSeconds(-2 * (449 - i)), TimeSpan.Zero)).ToArray();
        var incidents = Enumerable.Range(0, 200).Select(k => new LiveMarkIncident(Now.AddSeconds(-k), Ev(1, 100 + k, Now.AddSeconds(-k), 1))).ToList();
        Assert.True(incidents.Count * LiveMarks.MarkWidth > LiveLaneGeometry.PlotWidth);
        var g = LiveLaneGeometry.Build(ring, null, incidents);
        var xs = MarkXs(g);
        Assert.Equal(200, xs.Length);
        Assert.All(xs, x => Assert.InRange(x, 0, LiveLaneGeometry.PlotWidth - LiveMarks.MarkWidth));
        for (int k = 1; k < xs.Length; k++) Assert.True(xs[k] >= xs[k - 1], $"mark {k} left of mark {k - 1}");
        Assert.Equal(Enumerable.Range(0, 200).Reverse(), g.Marks.Select(m => m.Index));   // drawn oldest start first
    }

    [Fact]
    public async Task M3_Y2_the_store_read_says_when_it_failed_and_returns_Utc_times()
    {
        var dir = Path.Combine(Path.GetTempPath(), "lss-marks-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            var svc = new BlockingHistoryService(NullLogger<BlockingHistoryService>.Instance, 30, Path.Combine(dir, "b.db"));
            var at = Now.AddMinutes(-1);
            await svc.RecordBlockingEventAsync(Ev(60, 61, at, 7));
            var (events, failed) = await svc.GetEventsWithStatusAsync("MSI\\NEW2022", at.AddMinutes(-1), at.AddMinutes(1), 10);
            Assert.False(failed);
            var e = Assert.Single(events);
            Assert.Equal(DateTimeKind.Utc, e.CapturedUtc.Kind);                // MapRow preserves DateTimeKind.Utc
            Assert.Equal(at, e.CapturedUtc);
            Assert.Equal(at, LiveMarks.AsUtc(e.CapturedUtc));                  // and the marks code's defensive normalisation
            Assert.Single((await svc.GetEventsAsync("MSI\\NEW2022", at.AddMinutes(-1), at.AddMinutes(1), 10)).Value);   // HistoryRead: Value holds the rows
            var broken = new BlockingHistoryService(NullLogger<BlockingHistoryService>.Instance, 30, Path.Combine(dir, "missing", "x.db"));
            var (none, brokenFailed) = await broken.GetEventsWithStatusAsync("MSI\\NEW2022", at.AddMinutes(-1), at.AddMinutes(1), 10);
            Assert.True(brokenFailed);                                          // M3: "blocking history not read", never "none"
            Assert.Empty(none);
        }
        finally
        {
            try { Directory.Delete(dir, true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }
    }
}
