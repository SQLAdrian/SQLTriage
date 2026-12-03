/* In the name of God, the Merciful, the Compassionate */

using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reflection;
using SQLTriage.Components.Shared;
using SQLTriage.Data.Models;
using SQLTriage.Data.Services;
using SQLTriage.Data.Services.QueryContext;
using Xunit;

namespace SQLTriage.Tests;

/// <summary>
/// Lane live-sessions-timeline-lanes (step 2b, small build; meta
/// evidence/live-sessions-timeline-2026-11-19/BRIEF-step2b-live-timeline-lanes.md, section 5 rows L1 to L10, critic
/// rulings F6, S13, X7, X11). <see cref="LiveLaneGeometry"/> is the lanes' pure geometry. Rings are made by the PRODUCT's
/// composer (<see cref="LiveSampleMath.Compose"/> and <see cref="LiveSampleMath.AppendToRing"/>) from the real NEW2022
/// tick capture (<see cref="LiveSampleFixtures"/>), its clock moved per sample; a row that needs a shape the capture did
/// not hold edits ONE field to a value the producer sends (each says which).
///
/// <para>Declared mutations, each RED here: <see cref="LiveLaneGeometry.Joined"/> always true (L4); a null
/// SqlServerCpuPercent drawn as 0 (L6); the number writer on the current culture (the de-DE test); a double property on
/// a returned record (the reflection census); two bands sharing a class (X11).</para>
/// </summary>
public sealed class LiveLaneGeometryTests
{
    private const string Server = "MSI\\NEW2022";

    /// <summary>
    /// A ring of <paramref name="spacingsSeconds"/>.Length + 1 samples from the real NEW2022 capture: sample k's server
    /// clock is the capture's plus the running sum of the spacings, its process CPU rises <paramref name="cpuMsPerSample"/>
    /// a sample, at <paramref name="ticks"/>[k] (default 2 s). Composed and appended by the product.
    /// </summary>
    private static LiveSample[] Ring(double[] spacingsSeconds, int cpuMsPerSample = 4000, int[]? ticks = null)
    {
        var c = LiveSampleFixtures.Load("new2022", 1);
        var t0 = (DateTime)c.Sets[0].Rows[0]["utc_now"];
        var cpu0 = Convert.ToInt64(c.Sets[0].Rows[0]["process_cpu_ms"], CultureInfo.InvariantCulture);
        LiveSample[] ring = Array.Empty<LiveSample>();
        var at = t0;
        for (int k = 0; k <= spacingsSeconds.Length; k++)
        {
            if (k > 0) at = at.AddSeconds(spacingsSeconds[k - 1]);
            var sets = LiveSampleFixtures.Copy(c);
            sets[0].Rows[0]["utc_now"] = at;
            sets[0].Rows[0]["local_now"] = at.AddHours(13);
            sets[0].Rows[0]["process_cpu_ms"] = cpu0 + (long)k * cpuMsPerSample;
            // Step 2b: a tick that did not read the ring (NULL @ring_after: ring_status 0, set 4 empty), the producer's shape
            // on all but one tick a minute; the whole-machine rows (L10) add their records by name.
            LiveSampleFixtures.NotDue(sets);   // review 3 ruling C3-M1: the one not-due fake (step 4a's reads skipped too)
            var tick = ticks?[k] ?? 2;
            var sample = LiveSampleMath.Compose(Server, LiveSampleFixtures.Batch(sets), ring.Length == 0 ? null : ring[^1], tick, DateTime.UtcNow);
            ring = LiveSampleMath.AppendToRing(ring, sample);
        }
        return ring;
    }

    private static LiveSample[] Even(int samples, double spacing) => Ring(Enumerable.Repeat(spacing, samples - 1).ToArray());

    private static double[] Xs(string points) =>
        points.Split(' ').Where((_, i) => i % 2 == 0).Select(v => double.Parse(v, CultureInfo.InvariantCulture)).ToArray();

    private static double[] Ys(string points) =>
        points.Split(' ').Where((_, i) => i % 2 == 1).Select(v => double.Parse(v, CultureInfo.InvariantCulture)).ToArray();

    private static double D(string v) => double.Parse(v, CultureInfo.InvariantCulture);

    [Fact]
    public void The_real_capture_composes_working_sessions_and_a_cpu_reading()
    {
        // Positive control for the fixtures below: the producer's ring has working sessions, cores and, from the second
        // sample on, a CPU percent (the first sample has no previous, so none: row L6's "first sample").
        var ring = Even(3, 2);
        Assert.Equal(3, ring.Length);
        Assert.True(ring[0].BandCounts.Working > 0);
        Assert.Equal(22, ring[0].CpuCount);
        Assert.Null(ring[0].SqlServerCpuPercent);
        Assert.NotNull(ring[1].SqlServerCpuPercent);
    }

    [Fact]
    public void L1_an_empty_ring_is_not_kept_across_the_window_and_draws_no_point()
    {
        var g = LiveLaneGeometry.Build(Array.Empty<LiveSample>());
        Assert.False(g.HasData);
        foreach (var lane in new[] { g.Work, g.Cpu })
        {
            var box = Assert.Single(lane.NotKept);
            Assert.Equal("0", box.X);
            Assert.Equal(LiveLaneGeometry.PlotWidth.ToString(CultureInfo.InvariantCulture), box.Width);
            Assert.Equal("live-lane-notkept", box.Class);
            Assert.Empty(lane.NotRead);
            Assert.Empty(lane.Areas);
            Assert.Empty(lane.Lines);
            Assert.Empty(lane.Points);
        }
        Assert.Null(g.Work.CoreLine);
        Assert.Empty(g.Ticks);
    }

    [Fact]
    public void L2_one_sample_is_a_point_at_the_right_edge_on_each_lane_and_no_segment()
    {
        // The one sample with a CPU reading: a ring cleared by a clock that went back (G3) keeps a sample composed with
        // a previous one. Edited field: none; the second sample of a real pair, alone.
        var lone = new[] { Even(2, 2)[1] };
        var g = LiveLaneGeometry.Build(lone);
        foreach (var lane in new[] { g.Work, g.Cpu })
        {
            var p = Assert.Single(lane.Points);
            Assert.Equal(LiveLaneGeometry.PlotWidth.ToString(CultureInfo.InvariantCulture), p.Cx);
            Assert.Empty(lane.Lines);
            Assert.Empty(lane.Areas);
            Assert.Empty(lane.NotRead);
        }
        var first = LiveLaneGeometry.Build(new[] { Even(1, 2)[0] });
        Assert.Single(first.Work.Points);
        Assert.Empty(first.Cpu.Points);
        Assert.Empty(first.Cpu.Lines);
    }

    [Fact]
    public void L3_fifteen_minutes_at_every_tick_is_one_polygon_per_band_one_line_per_cpu_line_x_increasing()
    {
        var ring = Even(451, 2);     // 450 spacings of 2 s = 15 min
        var g = LiveLaneGeometry.Build(ring);
        Assert.Equal(LiveLaneGeometry.LaneBands.Count, g.Work.Areas.Count);
        Assert.Equal(LiveLaneGeometry.LaneBands.Select(LiveLaneGeometry.BandClass), g.Work.Areas.Select(a => a.Class));
        var total = Assert.Single(g.Work.Lines);
        var sql = Assert.Single(g.Cpu.Lines);
        Assert.Single(g.Cpu.Areas);
        Assert.Empty(g.Work.NotRead);
        Assert.Empty(g.Work.NotKept);
        foreach (var xs in new[] { Xs(total.Points), Xs(sql.Points) })
            for (int i = 1; i < xs.Length; i++) Assert.True(xs[i] > xs[i - 1], $"x not increasing at {i}");
        Assert.Equal(451, Xs(total.Points).Length);
        Assert.Equal(450, Xs(sql.Points).Length);                    // the first sample has no CPU reading
        Assert.Equal(0.0, Xs(total.Points)[0]);
        Assert.Equal((double)LiveLaneGeometry.PlotWidth, Xs(total.Points)[^1]);
        // Time axis: one tick per whole minute of the server's own clock, "HH:mm".
        Assert.InRange(g.Ticks.Count, 15, 16);
        Assert.All(g.Ticks, t => Assert.Matches("^[0-9]{2}:[0-9]{2}$", t.Label));
    }

    [Fact]
    public void L4_samples_three_ticks_apart_are_joined_and_one_millisecond_more_breaks_with_a_not_read_gap()
    {
        var joined = LiveLaneGeometry.Build(Ring(new[] { 6.0, 2.0 }));
        Assert.Empty(joined.Work.NotRead);
        Assert.Single(joined.Work.Lines);
        Assert.Single(joined.Cpu.Lines);

        var broken = LiveLaneGeometry.Build(Ring(new[] { 6.001, 2.0 }));
        var gap = Assert.Single(broken.Work.NotRead);
        Assert.Equal("live-lane-notread", gap.Class);
        Assert.Single(broken.Cpu.NotRead);
        Assert.Single(broken.Work.Points);                         // sample 0 alone before the break
        Assert.Single(broken.Work.Lines);                          // samples 1 and 2 after it
        Assert.True(D(gap.Width) > 0);
        Assert.True(LiveLaneGeometry.Joined(Ring(new[] { 6.0 })[0], Ring(new[] { 6.0 })[1]));
        Assert.False(LiveLaneGeometry.Joined(Ring(new[] { 6.001 })[0], Ring(new[] { 6.001 })[1]));
    }

    [Fact]
    public void L5_the_break_rule_uses_the_larger_tick_of_the_pair()
    {
        // The dial moved 2 -> 10 s: samples 10 s apart, the later at tick 10, are joined (3 x 10 = 30 s); 31 s are not.
        var r10 = Ring(new[] { 10.0 }, ticks: new[] { 2, 10 });
        Assert.True(LiveLaneGeometry.Joined(r10[0], r10[1]));
        var r30 = Ring(new[] { 30.0 }, ticks: new[] { 2, 10 });
        Assert.True(LiveLaneGeometry.Joined(r30[0], r30[1]));
        var r31 = Ring(new[] { 30.001 }, ticks: new[] { 2, 10 });
        Assert.False(LiveLaneGeometry.Joined(r31[0], r31[1]));
        Assert.Empty(LiveLaneGeometry.Build(r10).Work.NotRead);
    }

    [Fact]
    public void L6_a_null_sql_cpu_breaks_lane_2_at_that_sample_and_leaves_lane_1_whole()
    {
        // Edited field: SqlServerCpuPercent null on sample 3 (the producer sends null when the process counter went down, row R6).
        var ring = Even(6, 2);
        ring[3] = ring[3] with { SqlServerCpuPercent = null };
        var g = LiveLaneGeometry.Build(ring);
        Assert.Single(g.Work.Lines);
        Assert.Equal(LiveLaneGeometry.LaneBands.Count, g.Work.Areas.Count);
        Assert.Empty(g.Work.NotRead);
        Assert.Equal(2, g.Cpu.Lines.Count);
        Assert.Equal(2, g.Cpu.Areas.Count);
        var x3 = Xs(g.Work.Lines[0].Points)[3];
        Assert.DoesNotContain(g.Cpu.Lines.SelectMany(l => Xs(l.Points)), x => x == x3);
        Assert.Empty(g.Cpu.Points);
    }

    [Fact]
    public void L7_no_cpu_count_means_no_core_line_and_a_scale_from_the_stacks_at_least_4()
    {
        // Edited field: CpuCount null (the producer sends null when sys_info is refused or the column is missing, 2a X1).
        // Render ruling V5 amended L7: the scale is the stacks', at least 4, on the scale steps.
        var ring = Even(3, 2).Select(s => s with { CpuCount = null }).ToArray();
        var g = LiveLaneGeometry.Build(ring);
        Assert.Null(g.Work.CoreLine);
        Assert.Equal(LiveLaneGeometry.ScaleTop(ring.Max(s => s.BandCounts.Working)).ToString(CultureInfo.InvariantCulture), g.Work.YMaxLabel);
        Assert.Equal("", g.CoreNote);

        var zero = Even(3, 2).Select(s => s with { CpuCount = null, BandCounts = LiveBandCounts.Zero }).ToArray();
        Assert.Equal("4", LiveLaneGeometry.Build(zero).Work.YMaxLabel);
    }

    [Fact]
    public void L13_L14_V5_the_core_line_shows_only_when_work_reaches_it()
    {
        // L13: 22 cores (the capture's host), stacks at most 4: the scale is 4, no core line, the corner names the cores.
        var quiet = Even(3, 2).Select(s => s with { CpuCount = 22, BandCounts = new LiveBandCounts(0, 3, 1, 0, 0, 0, 0) }).ToArray();
        var g = LiveLaneGeometry.Build(quiet);
        Assert.Equal("4", g.Work.YMaxLabel);
        Assert.Null(g.Work.CoreLine);
        Assert.Equal("cores: 22 (above the scale)", g.CoreNote);
        // L14: 8 cores, a stack of 11: the scale is 12 and the core line sits at 8.
        var busy = Even(3, 2).Select(s => s with { CpuCount = 8, BandCounts = new LiveBandCounts(2, 6, 3, 0, 0, 0, 0) }).ToArray();
        var h = LiveLaneGeometry.Build(busy);
        Assert.Equal("12", h.Work.YMaxLabel);
        var core = h.Work.CoreLine!;
        Assert.Equal("live-lane-cores", core.Class);
        Assert.Equal(core.Y1, core.Y2);
        Assert.Equal(LiveLaneGeometry.LaneHeight - LiveLaneGeometry.LaneHeight * 8.0 / 12, D(core.Y1), 2);
        Assert.Equal("", h.CoreNote);
        Assert.Equal(new[] { 4, 4, 8, 12, 25, 100, 200 }, new[] { 0, 4, 5, 11, 21, 81, 101 }.Select(LiveLaneGeometry.ScaleTop));
    }

    [Fact]
    public void L11_the_newest_samples_cpu_count_decides_the_core_line()
    {
        // Gate round 1 ruling R5 (row L11). Edited field: CpuCount 4 on the older samples and 22 on the newest (a host
        // resized); stacks of 5 (scale 8).
        var bands = new LiveBandCounts(0, 3, 2, 0, 0, 0, 0);
        var ring = Even(3, 2).Select((s, i) => s with { CpuCount = i == 2 ? 22 : 4, BandCounts = bands }).ToArray();
        var g = LiveLaneGeometry.Build(ring);
        Assert.Null(g.Work.CoreLine);
        Assert.Equal("cores: 22 (above the scale)", g.CoreNote);
        // The newest sample's CpuCount null (its sys_info read refused): no core line, whatever the older samples read.
        var refused = ring.Select((s, i) => i == 2 ? s with { CpuCount = null } : s).ToArray();
        var h = LiveLaneGeometry.Build(refused);
        Assert.Null(h.Work.CoreLine);
        Assert.Equal("", h.CoreNote);
        // Positive control: 4 cores on every sample draws the line at 4.
        Assert.NotNull(LiveLaneGeometry.Build(ring.Select(s => s with { CpuCount = 4 }).ToArray()).Work.CoreLine);
    }

    [Fact]
    public void L12_a_run_of_one_sample_between_two_breaks_is_one_point_at_its_stack_total_and_no_polygon()
    {
        // Gate round 1 ruling R5 (row L12): samples at 0, 2 | 62 | 122, 124 s (a 60 s spacing breaks at the 2 s tick).
        var ring = Ring(new[] { 2.0, 60.0, 60.0, 2.0 });
        var g = LiveLaneGeometry.Build(ring);
        var p = Assert.Single(g.Work.Points);
        Assert.Equal(2 * LiveLaneGeometry.LaneBands.Count, g.Work.Areas.Count);   // the two runs of two only
        Assert.Equal(2, g.Work.NotRead.Count);
        Assert.Equal(2, g.Work.Lines.Count);
        Assert.InRange(D(p.Cx), 931.1, 931.12);                                   // 62 s, of a window ending at 124 s
        var yMax = D(g.Work.YMaxLabel);
        Assert.Equal(LiveLaneGeometry.LaneHeight - LiveLaneGeometry.LaneHeight * ring[2].BandCounts.Working / yMax, D(p.Cy), 2);
    }

    [Fact]
    public void L8_all_bands_read_as_zero_is_drawn_flat_at_0_not_as_a_break()
    {
        // Edited field: BandCounts zero (a quiet server: the producer counts no working session).
        var ring = Even(4, 2).Select(s => s with { BandCounts = LiveBandCounts.Zero }).ToArray();
        var g = LiveLaneGeometry.Build(ring);
        Assert.Empty(g.Work.NotRead);
        var total = Assert.Single(g.Work.Lines);
        Assert.All(Ys(total.Points), y => Assert.Equal((double)LiveLaneGeometry.LaneHeight, y));
        Assert.Equal(LiveLaneGeometry.LaneBands.Count, g.Work.Areas.Count);
    }

    [Fact]
    public void L9_a_ring_shorter_than_15_minutes_leaves_its_left_part_not_kept()
    {
        var ring = Even(151, 2);     // 5 minutes
        var g = LiveLaneGeometry.Build(ring);
        foreach (var lane in new[] { g.Work, g.Cpu })
        {
            var box = Assert.Single(lane.NotKept);
            Assert.Equal("0", box.X);
            Assert.InRange(D(box.Width), 666.6, 666.7);                // 10 of 15 minutes
        }
        Assert.InRange(Xs(g.Work.Lines[0].Points)[0], 666.6, 666.7);
    }

    [Fact]
    public void L10_the_whole_machine_line_none_yet_one_point_fifteen_points_and_Linux()
    {
        // None yet: no machine record in the ring (V4's words).
        var none = Even(5, 2).Select(s => s with { MachineCpu = null, RingStatus = LiveReadStatus.NotAsked }).ToArray();
        var g = LiveLaneGeometry.Build(none);
        Assert.Equal(LiveLaneGeometry.MachineCpuNoReadingYet, g.MachineCpuLegend);
        Assert.All(g.Cpu.Lines, l => Assert.Equal("live-cpu-sql", l.Class));
        Assert.Equal(LiveLaneGeometry.MachineCpuNoReadingYet, LiveLaneGeometry.Build(Array.Empty<LiveSample>()).MachineCpuLegend);
        var newest = none[^1].ServerUtc!.Value;
        // One record: one point.
        var one = none.Select((s, i) => i == 4 ? s with { RingStatus = LiveReadStatus.Read, MachineCpu = new[] { new LiveMachineCpu(newest.AddSeconds(-1), 10, 70) } } : s).ToArray();
        var g1 = LiveLaneGeometry.Build(one);
        Assert.Single(g1.Cpu.Points, p => p.Class == "live-cpu-machine-point");
        Assert.Equal(LiveLaneGeometry.MachineCpuRead, g1.MachineCpuLegend);
        // The first read's 15 records: one line of 15 points at 100 less idle.
        var fifteen = Enumerable.Range(0, 15).Select(k => new LiveMachineCpu(newest.AddMinutes(-14 + k), 5, 60)).ToArray();
        var g15 = LiveLaneGeometry.Build(none.Select((s, i) => i == 4 ? s with { RingStatus = LiveReadStatus.Read, MachineCpu = fifteen } : s).ToArray());
        var line = Assert.Single(g15.Cpu.Lines, l => l.Class == "live-cpu-machine");
        Assert.Equal(15, Xs(line.Points).Count(x => x >= 0));
        Assert.All(Ys(line.Points), y => Assert.Equal(LiveLaneGeometry.LaneHeight - LiveLaneGeometry.LaneHeight * 40 / 100.0, y, 2));
        // Linux (idle not read) and a refused read: no line, "not available".
        var linux = none.Select((s, i) => i == 4 ? s with { IsLinux = true, RingStatus = LiveReadStatus.Read, MachineCpu = fifteen.Select(m => m with { IdlePercent = null }).ToArray() } : s).ToArray();
        var gl = LiveLaneGeometry.Build(linux);
        Assert.DoesNotContain(gl.Cpu.Lines, l => l.Class == "live-cpu-machine");
        Assert.Equal(LiveLaneGeometry.MachineCpuNotAvailable, gl.MachineCpuLegend);
        var refused = none.Select((s, i) => i == 4 ? s with { RingStatus = LiveReadStatus.Failed } : s).ToArray();
        Assert.Equal(LiveLaneGeometry.MachineCpuNotAvailable, LiveLaneGeometry.Build(refused).MachineCpuLegend);
    }

    [Fact]
    public void V2_every_axis_label_carries_its_fraction_of_the_width()
    {
        var g = LiveLaneGeometry.Build(Even(451, 2));
        Assert.NotEmpty(g.Ticks);
        Assert.All(g.Ticks, t => Assert.Equal(D(t.X) / LiveLaneGeometry.PlotWidth, D(t.Frac), 2));
        Assert.All(g.Ticks, t => Assert.InRange(D(t.Frac), 0, 1));
    }

    [Fact]
    public void X11_every_band_has_one_class_and_lane_1_leaves_out_idle_wait()
    {
        var bands = Enum.GetValues<LiveBand>();
        var classes = bands.Select(LiveLaneGeometry.BandClass).ToList();
        Assert.All(classes, c => Assert.StartsWith("live-band live-band-", c, StringComparison.Ordinal));
        Assert.Equal(bands.Length, classes.Distinct(StringComparer.Ordinal).Count());
        Assert.DoesNotContain(LiveBand.IdleWait, LiveLaneGeometry.LaneBands);
        Assert.Equal(bands.Length - 1, LiveLaneGeometry.LaneBands.Count);
        Assert.Equal("Idle in transaction or holding locks", LiveLaneGeometry.BandLabel(LiveBand.IdleInTransaction));   // K-WORD
        // TRIPWIRE (characters over the page source), not the guarantee: the table's band cell takes the same class.
        var page = File.ReadAllText(Path.Combine(RepoRoot(), "Pages", "SessionsTimeline.razor"));
        Assert.Contains("class=\"@LiveLaneGeometry.BandClass(r.Band)\"", page, StringComparison.Ordinal);
    }

    // ── Adrian's lane-axis request (step 3 brief, rows Y1 to Y7) ──

    private static LiveLanesShape LanesWith(int working, int? cores = null) =>
        LiveLaneGeometry.Build(Even(3, 2).Select(s => s with { CpuCount = cores, BandCounts = new LiveBandCounts(working, 0, 0, 0, 0, 0, 0) }).ToArray());

    [Fact]
    public void Y1_to_Y4_each_lane_has_a_y_axis_of_top_half_and_0_and_grid_lines_at_the_half_and_the_top()
    {
        // Y1: a stack of 16 (scale 16). Mutation: the half label from the wrong scale (RED).
        var g = LanesWith(16);
        Assert.Equal("16", g.Work.YMaxLabel);
        Assert.Equal(new LiveLaneYAxis("16", "8", "0", LiveLaneGeometry.WorkUnit), g.Work.YAxis);
        Assert.Equal("sessions", LiveLaneGeometry.WorkUnit);
        Assert.Equal(new[] { LiveLaneGeometry.LaneHeight - LiveLaneGeometry.LaneHeight * 8 / 16.0, 0.0 },
            g.Work.Grid.Select(l => D(l.Y1)).ToArray());
        Assert.All(g.Work.Grid, l => { Assert.Equal(l.Y1, l.Y2); Assert.Equal("0", l.X1); Assert.Equal("1000", l.X2); Assert.Equal(LiveLaneGeometry.GridClass, l.Class); });
        // Y2: a stack of 21 (scale 25): the half has one decimal. Mutation: the decimal rule dropped (RED).
        Assert.Equal(new LiveLaneYAxis("25", "12.5", "0", "sessions"), LanesWith(21).Work.YAxis);
        Assert.Equal("6", LanesWith(11).Work.YAxis.Half);   // a whole half has no decimals (scale 12)
        // Y3: an empty ring, the scale minimum 4.
        var empty = LiveLaneGeometry.Build(Array.Empty<LiveSample>());
        Assert.Equal(new LiveLaneYAxis("4", "2", "0", "sessions"), empty.Work.YAxis);
        Assert.Equal(2, empty.Work.Grid.Count);
        foreach (var shape in new[] { g, empty })
        {
            Assert.Equal(new LiveLaneYAxis("100%", "50%", "0%", ""), shape.Cpu.YAxis);
            Assert.Equal(new[] { LiveLaneGeometry.LaneHeight / 2.0, 0.0 }, shape.Cpu.Grid.Select(l => D(l.Y1)).ToArray());
        }
    }

    [Fact]
    public void Y5_Y6_the_core_line_has_a_right_edge_label_at_its_fraction_only_when_drawn()
    {
        // Y5: 8 cores, a stack of 11 (scale 12): "8 cores" at 8/12 of the height.
        var inside = LanesWith(11, cores: 8);
        Assert.NotNull(inside.Work.CoreLine);
        Assert.Equal("8 cores", inside.CoreLabel);
        Assert.Equal(8.0 / 12, D(inside.CoreFrac), 4);
        // The fraction is the core line's own height in the lane.
        Assert.Equal(1 - D(inside.Work.CoreLine!.Y1) / LiveLaneGeometry.LaneHeight, D(inside.CoreFrac), 2);
        // Y6: 22 cores above a scale of 4: no label (the title says "above the scale"); no core count: no label.
        var above = LanesWith(3, cores: 22);
        Assert.Null(above.Work.CoreLine);
        Assert.Equal("", above.CoreLabel);
        Assert.Equal("cores: 22 (above the scale)", above.CoreNote);
        Assert.Equal("", LanesWith(3).CoreLabel);
        Assert.Equal("", LiveLaneGeometry.Build(Array.Empty<LiveSample>()).CoreLabel);
        // TRIPWIRE (characters over the sources), not the guarantee: the label carries its fraction and the page places it.
        var lanes = File.ReadAllText(Path.Combine(RepoRoot(), "Components", "Shared", "LiveLanes.razor"));
        Assert.Contains("data-frac=\"@_shape.CoreFrac\"", lanes, StringComparison.Ordinal);
        Assert.Contains("@_shape.Work.YAxis.Half", lanes, StringComparison.Ordinal);
        Assert.Contains("@_shape.Cpu.YAxis.Half", lanes, StringComparison.Ordinal);
        var page = File.ReadAllText(Path.Combine(RepoRoot(), "Pages", "SessionsTimeline.razor"));
        Assert.Contains("\"layoutYAxis\"", page, StringComparison.Ordinal);
        var script = File.ReadAllText(Path.Combine(RepoRoot(), "wwwroot", "scripts", "liveLanes.js"));
        Assert.Contains("export function layoutYAxis(", script, StringComparison.Ordinal);
    }

    // ── X7: culture, the whole set ──

    private static readonly Type[] Leaves = { typeof(string), typeof(int), typeof(bool) };

    /// <summary>
    /// The pure layout types whose public static methods the X7 walk and the de-DE enumeration cover (step 3, critic
    /// rulings S5 and C3-M2: <see cref="LiveBubbleLayout"/>, <see cref="LiveSessionHistory"/> and <see cref="LiveCardText"/>
    /// join <see cref="LiveLaneGeometry"/>; the de-DE enumeration also takes <see cref="LiveSampleMath.CostMsText"/>).
    /// </summary>
    private static readonly Type[] LayoutTypes = { typeof(LiveLaneGeometry), typeof(LiveBubbleLayout), typeof(LiveSessionHistory), typeof(LiveCardText), typeof(LiveTileLayout), typeof(LiveChipLayout) };

    /// <summary>
    /// STRUCTURE (reflection): every type reached from the public methods' return types, through lists and the
    /// public instance properties of this assembly's records, ends in string, int, bool or an enum. Returns the types
    /// visited and the offenders.
    /// </summary>
    private static (HashSet<Type> Visited, List<string> Offenders) WalkReturnTypes()
    {
        var visited = new HashSet<Type>();
        var offenders = new List<string>();
        void Walk(Type t, string path)
        {
            if (Leaves.Contains(t) || t.IsEnum) return;
            if (!visited.Add(t)) return;
            if (t.IsArray) { Walk(t.GetElementType()!, path + "[]"); return; }
            var list = t.IsGenericType && typeof(IEnumerable).IsAssignableFrom(t) ? t.GetGenericArguments() : null;
            if (list is { Length: 1 }) { Walk(list[0], path + "<>"); return; }
            if (t.Assembly == typeof(LiveLaneGeometry).Assembly && t.Namespace == typeof(LiveLaneGeometry).Namespace && t.IsClass)
            {
                foreach (var p in t.GetProperties(BindingFlags.Public | BindingFlags.Instance))
                    Walk(p.PropertyType, path + "." + p.Name);
                return;
            }
            offenders.Add($"{path}: {t.FullName}");
        }
        foreach (var root in LayoutTypes)
            foreach (var m in root.GetMethods(BindingFlags.Public | BindingFlags.Static | BindingFlags.DeclaredOnly))
                Walk(m.ReturnType, root.Name + "." + m.Name);
        return (visited, offenders);
    }

    [Fact]
    public void X7_every_returned_type_holds_only_string_int_bool_or_enum_properties()
    {
        var (visited, offenders) = WalkReturnTypes();
        // Positive control: the walk reached the records the razor draws.
        foreach (var t in new[] { typeof(LiveLanesShape), typeof(LiveLane), typeof(LiveLaneBox), typeof(LiveLanePolygon),
                                  typeof(LiveLanePolyline), typeof(LiveLanePoint), typeof(LiveLaneLine), typeof(LiveLaneTick),
                                  typeof(LiveBubblesShape), typeof(LiveBubble), typeof(LiveBubbleLine), typeof(LiveBubbleText), typeof(LiveBubbleChip),
                                  typeof(LiveSessionHistoryShape), typeof(LiveHistoryCell), typeof(LiveCardShape), typeof(LiveCardRow),
                                  typeof(LiveCardReadShape), typeof(LiveCardPlansShape), typeof(LiveCardPlanLine), typeof(LiveCardTrendShape),
                                  typeof(LiveLaneYAxis), typeof(LiveTopQueriesShape), typeof(LiveTopSortButton), typeof(LiveTopQueryLine),
                                  typeof(LiveTrendBar), typeof(LiveTrendMark),
                                  typeof(LiveTileStrip), typeof(LiveDriveTile), typeof(LiveAgTile), typeof(LiveTileSpark), typeof(LiveTileLine),
                                  typeof(LiveChipStrip), typeof(LiveChipView) })
            Assert.Contains(t, visited);
        Assert.Empty(offenders);
    }

    /// <summary>Every string value reachable from <paramref name="o"/> through records and lists.</summary>
    private static IEnumerable<string> Strings(object? o)
    {
        switch (o)
        {
            case null: yield break;
            case string s: yield return s; yield break;
            case IEnumerable e:
                foreach (var x in e) foreach (var s in Strings(x)) yield return s;
                yield break;
        }
        var t = o.GetType();
        if (t.Namespace != typeof(LiveLaneGeometry).Namespace) yield break;
        foreach (var p in t.GetProperties(BindingFlags.Public | BindingFlags.Instance))
            foreach (var s in Strings(p.GetValue(o))) yield return s;
    }

    [Fact]
    public void X7_under_de_DE_every_returned_string_equals_the_invariant_one()
    {
        // Step 3: BB17 / X7 as the small-build gate restated it (G2): every case runs twice, under InvariantCulture and under
        // de-DE, and the two string lists must be equal (a word may hold a comma, "Idle, holding locks"; an invariant N0 may
        // hold a group comma, CostMsText at 1,000 ms or more). This lane changed 2b's X7 assertion: it was "no comma".
        Assert.Equal("1,5", (1.5).ToString(CultureInfo.GetCultureInfo("de-DE")));   // positive control: the culture writes a comma
        var (invariant, called) = Run(CultureInfo.InvariantCulture);
        var (german, _) = Run(CultureInfo.GetCultureInfo("de-DE"));
        foreach (var t in LayoutTypes)
            foreach (var m in t.GetMethods(BindingFlags.Public | BindingFlags.Static | BindingFlags.DeclaredOnly))
                Assert.True(called.Contains(t.Name + "." + m.Name), "de-DE: no case for " + t.Name + "." + m.Name);
        Assert.Contains(nameof(LiveSampleMath) + "." + nameof(LiveSampleMath.CostMsText), called);
        Assert.Contains(invariant, s => s.Contains('.', StringComparison.Ordinal));      // positive control: fractions were written
        Assert.Contains(invariant, s => s.Contains("1,234", StringComparison.Ordinal));  // and a group comma (invariant N0)
        Assert.Equal(invariant, german);
    }

    private (List<string> All, HashSet<string> Called) Run(CultureInfo c)
    {
        var culture = CultureInfo.CurrentCulture;
        var ui = CultureInfo.CurrentUICulture;
        CultureInfo.CurrentCulture = c;
        CultureInfo.CurrentUICulture = c;
        try
        {
            var ring = Even(451, 2);
            ring[100] = ring[100] with { SqlServerCpuPercent = null };                    // a line break too (row L6)
            // layout types, so a method with no case fails ("de-DE: no case for <name>"), never passes unseen.
            var all = new List<string>();
            var called = new HashSet<string>(StringComparer.Ordinal);
            void Case(Type t, string method, params object?[] outputs)
            {
                called.Add(t.Name + "." + method);
                foreach (var o in outputs) all.AddRange(Strings(o));
            }
            Case(typeof(LiveLaneGeometry), nameof(LiveLaneGeometry.Build), LiveLaneGeometry.Build(ring), LiveLaneGeometry.Build(Ring(new[] { 6.001, 2.0 })),
                LiveLaneGeometry.Build(Even(151, 2)), LiveLaneGeometry.Build(Array.Empty<LiveSample>()));
            // Row Y7: the y axis's labels with a half that is not whole (top 25: "12.5") and a core label inside the scale.
            Case(typeof(LiveLaneGeometry), nameof(LiveLaneGeometry.Build),
                LiveLaneGeometry.Build(Even(3, 2).Select(s => s with { BandCounts = new LiveBandCounts(21, 0, 0, 0, 0, 0, 0) }).ToArray()),
                LiveLaneGeometry.Build(Even(3, 2).Select(s => s with { CpuCount = 8, BandCounts = new LiveBandCounts(2, 6, 3, 0, 0, 0, 0) }).ToArray()));
            Case(typeof(LiveLaneGeometry), "get_" + nameof(LiveLaneGeometry.ScaleSteps), LiveLaneGeometry.ScaleSteps);
            Case(typeof(LiveLaneGeometry), nameof(LiveLaneGeometry.ScaleTop), LiveLaneGeometry.ScaleTop(21));
            Case(typeof(LiveLaneGeometry), "get_" + nameof(LiveLaneGeometry.LaneBands), LiveLaneGeometry.LaneBands);
            Case(typeof(LiveLaneGeometry), nameof(LiveLaneGeometry.BandClass), Enum.GetValues<LiveBand>().Select(LiveLaneGeometry.BandClass).ToList());
            Case(typeof(LiveLaneGeometry), nameof(LiveLaneGeometry.BandLabel), Enum.GetValues<LiveBand>().Select(LiveLaneGeometry.BandLabel).ToList());
            Case(typeof(LiveLaneGeometry), nameof(LiveLaneGeometry.Joined), LiveLaneGeometry.Joined(ring[0], ring[1]));
            Case(typeof(LiveBubbleLayout), nameof(LiveBubbleLayout.Build),
                LiveBubbleSamples.Samples.Values.Select(make => LiveBubbleLayout.Build(make())).Append(LiveBubbleLayout.Build(null)).ToList());

            // Step 3: the card's history and text (every public method), and the one cost text.
            var key = LiveCardSamples.BurnerKey;
            var second = LiveBubbleSamples.Second();
            var cardRing = LiveCardSamples.Ring(40, i => i % 3 == 0, breakAt: 20, dropped: i => i == 7 ? 1234 : 0);
            Case(typeof(LiveSessionHistory), nameof(LiveSessionHistory.Of), LiveSessionHistory.Of(cardRing, key, null), LiveSessionHistory.Of(Array.Empty<LiveSample>(), key, null));
            Case(typeof(LiveCardText), nameof(LiveCardText.NotKept), LiveCardText.NotKept(1234));
            Case(typeof(LiveCardText), nameof(LiveCardText.Rate), LiveCardText.Rate(1234.5f, false, " ms"), LiveCardText.Rate(1.25f, true, ""), LiveCardText.Rate(null, false, ""));
            Case(typeof(LiveCardText), nameof(LiveCardText.Wait), LiveCardText.Wait("LCK_M_S", 12345), LiveCardText.Wait(null, 0));
            Case(typeof(LiveCardText), nameof(LiveCardText.Duration), LiveCardText.Duration(500.4), LiveCardText.Duration(1500.5), LiveCardText.Duration(90_000));
            Case(typeof(LiveCardText), nameof(LiveCardText.ClockTime), LiveCardText.ClockTime(new DateTime(2026, 11, 22, 13, 4, 5)), LiveCardText.ClockTime(null));
            Case(typeof(LiveCardText), nameof(LiveCardText.Statement),
                LiveCardText.Statement(LiveBubbleSamples.Row(second, LiveBubbleSamples.Burner), second, "SELECT 1.5"),
                LiveCardText.Statement(LiveBubbleSamples.Row(second, LiveBubbleSamples.Head), second, null));
            Case(typeof(LiveCardText), nameof(LiveCardText.HistorySummary), LiveCardText.HistorySummary(3, 1234, 1234.5f), LiveCardText.HistorySummary(0, 0, null));
            var states = Enum.GetValues<QueryStoreDbState>().Select(s => LiveCardSamples.Result(s)).Append(LiveCardSamples.Result(QueryStoreDbState.ReadWrite, false))
                .Append(LiveCardSamples.Result(QueryStoreDbState.ReadWrite, true, true)).ToList();
            Case(typeof(LiveCardText), nameof(LiveCardText.TrendState),
                states.Select(r => { var (db, q) = r.For(5, LiveCardSamples.Hash); return LiveCardText.TrendState(db, q); }).Append(LiveCardText.TrendState(null, null)).ToList());
            Case(typeof(LiveCardText), nameof(LiveCardText.Build),
                LiveCardText.Build(second, new[] { second }, key, "SELECT 1.5", true), LiveCardText.Build(second with { Rows = Array.Empty<LiveSessionRow>(), RowsDropped = 1234 }, new[] { second }, key, null, false),
                LiveCardText.Build(null, Array.Empty<LiveSample>(), key, null, false));
            var cards = new[] { "text-running", "text-ended", "text-permission" }.Select(n => LiveCardSamples.Card(n, LiveCardPart.FullText)).ToList();
            var plans = new[] { "plan-running", "plan-ended", "plan-none", "plan-idle", "plan-permission" }.Select(n => LiveCardSamples.Card(n, LiveCardPart.Plan)).ToList();
            Case(typeof(LiveCardText), nameof(LiveCardText.TextResult), cards.Select(LiveCardText.TextResult).Append(LiveCardText.TextResult(null)).ToList());
            Case(typeof(LiveCardText), nameof(LiveCardText.PlanResult), plans.Select(p => LiveCardText.PlanResult(p, p.Live == LiveReadStatus.NotAsked)).Append(LiveCardText.PlanResult(null, false)).ToList());
            Case(typeof(LiveCardText), nameof(LiveCardText.Trend),
                states.Select(r => LiveCardText.Trend(r, 5, LiveCardSamples.Hash, 1234.5, false, null, false, TimeSpan.FromHours(13), false)).ToList(),
                LiveCardText.Trend(states[0], 5, LiveCardSamples.Hash, 1.5, false, LiveCardSamples.Hash, false, null, false), LiveCardText.Trend(null, 0, "", null, true, null, false, null, false),
                LiveCardText.Trend(null, 0, "", null, false, null, false, null, false), LiveCardText.Trend(null, 0, "", null, false, null, true, TimeSpan.FromHours(13), false));
            Case(typeof(LiveSampleMath), nameof(LiveSampleMath.CostMsText), LiveSampleMath.CostMsText(1234.4), LiveSampleMath.CostMsText(null), LiveSampleMath.CostMsText(0.2));
            // The busiest statements (row TQ-13): every phase and both captures, under every sort key; the question at three sizes.
            Case(typeof(LiveCardText), nameof(LiveCardText.TopQueriesConfirm), LiveCardText.TopQueriesConfirm(160_000), LiveCardText.TopQueriesConfirm(50_001),
                LiveCardText.TopQueriesConfirm(1_234_567), LiveCardText.TopQueriesConfirm(null));
            Case(typeof(LiveCardText), nameof(LiveCardText.TopQueries),
                Enum.GetValues<LiveTopSort>().SelectMany(sort => LiveTopQueriesSamples.Views().Select(v => LiveCardText.TopQueries(v, sort))).ToList());
            // Step 4a: the tile strip (every public method of LiveTileLayout), live, pinned, failed and AG shapes.
            var tiles = LiveTileSamples.Drives();
            var tileRing = LiveTileSamples.Ring(tiles with { Drives = tiles.Drives.Select(d => d with { WorstReadMs = 1234.5, Reads = 1234, StallReadMs = 1234 * 45 }).ToArray(), IoEverySeconds = 32 });
            Case(typeof(LiveTileLayout), nameof(LiveTileLayout.Build), LiveTileLayout.Build(tileRing, LiveTileSamples.T0.AddSeconds(60), LiveTileSamples.Defaults()),
                LiveTileLayout.Build(new[] { LiveTileSamples.At(0, LiveTileSamples.Ag()) }, LiveTileSamples.T0, LiveTileRules.None),
                LiveTileLayout.Build(Array.Empty<LiveSample>(), null, LiveTileSamples.Defaults()),
                LiveTileLayout.Build(new[] { LiveTileSamples.At(0, LiveTileSamples.AllSkipped()) }, LiveTileSamples.T0, LiveTileSamples.Defaults()),   // fix 2, SR-o
                LiveTileLayout.Build(LiveTileSamples.NothingCounted().Select((k, i) => LiveTileSamples.At(12 * i, k)).ToArray(), LiveTileSamples.T0.AddSeconds(24), LiveTileSamples.Defaults()));   // fix 2, D3b
            Case(typeof(LiveTileLayout), nameof(LiveTileLayout.StatusText),
                Enum.GetValues<LiveTileRead>().SelectMany(r => Enum.GetValues<LiveTileReadStatus>().Select(s => LiveTileLayout.StatusText(r, s, true, 1234))).ToList());
            Case(typeof(LiveTileLayout), nameof(LiveTileLayout.Level), LiveTileLayout.Level(1234.5, LiveTileSamples.Alert("disk_latency_read", 30, 50)));
            Case(typeof(LiveTileLayout), nameof(LiveTileLayout.LevelClass), Enum.GetValues<LiveTileLevel>().Select(LiveTileLayout.LevelClass).ToList());
            // Step 4b (critic rulings C2-H2, C3-H4): the chip strip (every public method of LiveChipLayout): every kind at once
            // with an idle age of 12,600 s (FormatAge's fraction branch) and an AG replica 1,234 MB behind (a group comma), the
            // connect-only login's muted line, and nothing.
            var (busy, busyRing, chipRules, chipTiles) = LiveChipSamples.Busy();
            var connectOnly = LiveChipSamples.Captured("new2022-connectonly", 1).Sample;
            Case(typeof(LiveChipLayout), nameof(LiveChipLayout.Build), LiveChipLayout.Build(busy, busyRing, busy.ServerUtc, chipRules, chipTiles),
                LiveChipLayout.Build(connectOnly, new[] { connectOnly }, connectOnly.ServerUtc, LiveChipSamples.Shipped(), LiveTileRules.None),
                LiveChipLayout.Build(null, Array.Empty<LiveSample>(), null, LiveChipRules.None, LiveTileRules.None));
            Case(typeof(LiveChipLayout), nameof(LiveChipLayout.LevelClass), Enum.GetValues<LiveTileLevel>().Select(LiveChipLayout.LevelClass).ToList());
            return (all, called);
        }
        finally
        {
            CultureInfo.CurrentCulture = culture;
            CultureInfo.CurrentUICulture = ui;
        }
    }

    [Fact]
    public void U6_the_lanes_component_draws_classes_only_and_injects_nothing()
    {
        // TRIPWIRE (characters over the component source), not the guarantee: RbacComponentGateCensusTests and
        // UiDebtRatchetTests are the structural guards for injection and inline style. Step 3 (critic ruling F15): the
        // bubbles' component is read too.
        var svgFiles = new[] { "LiveLanes.razor", "LiveBubbles.razor", "LiveSessionCard.razor", "LiveTiles.razor" };
        foreach (var file in svgFiles.Append("LiveChips.razor"))
        {
            var razor = File.ReadAllText(Path.Combine(RepoRoot(), "Components", "Shared", file));
            foreach (var banned in new[] { "@inject", "style=", "fill=", "stroke=", "<style", ".ToString(", "ApexChart" })
                Assert.False(razor.Contains(banned, StringComparison.Ordinal), file + " holds " + banned);
            if (svgFiles.Contains(file)) Assert.Contains("<svg", razor, StringComparison.Ordinal);
        }
    }

    private static string RepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir != null && !File.Exists(Path.Combine(dir.FullName, "SQLTriage.csproj"))) dir = dir.Parent;
        return dir?.FullName ?? throw new InvalidOperationException("repo root not found");
    }
}
