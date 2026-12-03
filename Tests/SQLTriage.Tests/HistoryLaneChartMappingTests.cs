/* In the name of God, the Merciful, the Compassionate */

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using ApexCharts;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging.Abstractions;
using SQLTriage.Components.Shared;
using SQLTriage.Data.Services;
using Xunit;

namespace SQLTriage.Tests;

/// <summary>
/// Lane resource-history-capture, shape rows G1, G2, G4 and G5 (brief section 5; acceptance 6): the CPU lane's point
/// mapping (<see cref="HistoryLaneChart.GetCpuLane"/>) over a FIXTURE STORE, the rows written through the collector's own
/// write and read back through <c>TryGetCpuHistory</c>, as Performance Trends does. An hour (or day) with no row is a null
/// point, so the line and both areas break there (R2); two adjacent hours give no null. G3 (a failed read is the page's
/// could-not-read note) is CpuHistoryStoreTests.G3_a_failed_read_is_could_not_read plus the page's <c>historyNote ??=</c>.
/// The render itself is proved from a lane-copy run, not here.
/// </summary>
public sealed class HistoryLaneChartMappingTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "hlc-" + Guid.NewGuid().ToString("N"));
    private readonly HistoricalPerformanceService _store;

    public HistoryLaneChartMappingTests()
    {
        Directory.CreateDirectory(_dir);
        _store = new HistoricalPerformanceService(NullLogger<HistoricalPerformanceService>.Instance, dbPath: Path.Combine(_dir, "governance-history.db"));
    }

    public void Dispose()
    {
        _store.Dispose();
        SqliteConnection.ClearAllPools();
        try { Directory.Delete(_dir, recursive: true); } catch { /* best effort */ }
    }

    private static readonly DateTime To = new(2026, 11, 19, 12, 30, 0, DateTimeKind.Utc);

    private void Hour(string server, DateTime hourStart, int sql, int? idle, int minutes = 3) =>
        _store.WriteCpuSamples(server, Enumerable.Range(0, minutes).Select(k => new CpuSample(hourStart.AddMinutes(k * 10), sql, idle, 0)).ToList());

    private HistoryLaneChart.CpuLane Lane(string server, int days)
    {
        var from = To.AddDays(-days);
        var read = _store.TryGetCpuHistory(server, from, To);
        Assert.False(read.CouldNotRead);
        return HistoryLaneChart.GetCpuLane(read.Value, from, To, HistoricalPerformanceService.IsCpuHourly(from, To));
    }

    private static HistoryLaneChart.LaneSeries Series(HistoryLaneChart.CpuLane lane, string name) => lane.Series.Single(s => s.Name == name);

    /// <summary>G2 (the gap test of acceptance 7): an hour in the range with no row is a NULL point in every series; two
    /// adjacent hours with rows give no null between them.</summary>
    [Fact]
    public void G2_an_hour_with_no_row_is_a_null_point_and_adjacent_hours_are_not()
    {
        var h9 = new DateTime(2026, 11, 19, 9, 0, 0, DateTimeKind.Utc);
        Hour("SRV", h9, 10, 80);
        Hour("SRV", h9.AddHours(1), 20, 70);   // 10:00, adjacent
        Hour("SRV", h9.AddHours(3), 30, 60);   // 12:00; 11:00 has no row
        var lane = Lane("SRV", 7);
        Assert.True(lane.HasData);
        Assert.True(lane.WholeMachineReported);
        Assert.Equal(new[] { "Whole machine", "SQL Server", "Busiest minute" }, lane.Series.Select(s => s.Name));
        foreach (var s in lane.Series)
        {
            var at = s.Points.ToDictionary(p => p.Time, p => p.Y);
            Assert.Equal(lane.Buckets, s.Points.Count);   // one point per bucket: nothing skipped
            Assert.NotNull(at[h9]);
            Assert.NotNull(at[h9.AddHours(1)]);
            Assert.Null(at[h9.AddHours(2)]);              // the gap
            Assert.NotNull(at[h9.AddHours(3)]);
            Assert.Null(at[h9.AddHours(-1)]);             // before the first row: no zero, no carried value
        }
        var sql = Series(lane, "SQL Server").Points.ToDictionary(p => p.Time, p => p.Y);
        Assert.Equal(10m, sql[h9]);
        Assert.Equal(20m, sql[h9.AddHours(1)]);
        var whole = Series(lane, "Whole machine").Points.ToDictionary(p => p.Time, p => p.Y);
        Assert.Equal(20m, whole[h9]);
        Assert.Equal(40m, whole[h9.AddHours(3)]);
    }

    /// <summary>G1: 7 days give hourly buckets (169), 30, 90 and 365 days give daily buckets; a missing day is a null point.</summary>
    [Fact]
    public void G1_seven_days_map_hourly_and_longer_ranges_map_daily()
    {
        var d1 = new DateTime(2026, 11, 16, 9, 0, 0, DateTimeKind.Utc);
        Hour("SRV", d1, 10, 80);
        Hour("SRV", d1.AddDays(1), 10, 80);
        Hour("SRV", d1.AddDays(3), 10, 80);   // the 18th has no row
        Assert.Equal(7 * 24 + 1, Lane("SRV", 7).Buckets);
        foreach (var days in new[] { 30, 90, 365 })
        {
            var lane = Lane("SRV", days);
            Assert.Equal(days + 1, lane.Buckets);
            var pts = Series(lane, "SQL Server").Points.ToDictionary(p => p.Time, p => p.Y);
            Assert.NotNull(pts[d1.Date]);
            Assert.NotNull(pts[d1.Date.AddDays(1)]);
            Assert.Null(pts[d1.Date.AddDays(2)]);
            Assert.NotNull(pts[d1.Date.AddDays(3)]);
            Assert.All(lane.Series, s => Assert.Equal(DateTimeKind.Utc, s.Points[0].Time.Kind));
        }
    }

    /// <summary>G4: no rows for the server in the range: "No CPU history yet" and no chart (the page reads HasData).</summary>
    [Fact]
    public void G4_no_rows_give_no_series()
    {
        Hour("OTHER", new DateTime(2026, 11, 19, 9, 0, 0, DateTimeKind.Utc), 10, 80);
        var lane = Lane("SRV", 7);
        Assert.False(lane.HasData);
        Assert.Empty(lane.Series);
    }

    /// <summary>G5 (C11): rows with NULL busy figures give the "SQL Server" area and its busiest-minute line only, and the
    /// page shows its one line of text (WholeMachineReported false).</summary>
    [Fact]
    public void G5_a_server_with_no_idle_figure_gives_sql_server_only()
    {
        var h9 = new DateTime(2026, 11, 19, 9, 0, 0, DateTimeKind.Utc);
        _store.WriteCpuSamples("LNX", new[] { new CpuSample(h9, 7, null, 0), new CpuSample(h9.AddMinutes(1), 15, null, 0) });
        var lane = Lane("LNX", 7);
        Assert.True(lane.HasData);
        Assert.False(lane.WholeMachineReported);
        Assert.Equal(new[] { "SQL Server", "Busiest minute" }, lane.Series.Select(s => s.Name));
        Assert.Equal(15m, Series(lane, "Busiest minute").Points.Single(p => p.Time == h9).Y);   // SqlMax
        Assert.Equal(11m, Series(lane, "SQL Server").Points.Single(p => p.Time == h9).Y);
    }

    /// <summary>The series are drawn in order (the whole machine behind SQL Server), with the two named colours, SQL Server
    /// opaque.</summary>
    [Fact]
    public void The_whole_machine_is_drawn_first_and_sql_server_is_opaque()
    {
        Hour("SRV", new DateTime(2026, 11, 19, 9, 0, 0, DateTimeKind.Utc), 10, 80);
        var lane = Lane("SRV", 7);
        Assert.Equal(HistoryLaneChart.LaneKind.Area, lane.Series[0].Kind);
        Assert.Equal(HistoryLaneChart.WholeMachineColor, lane.Series[0].Color);
        Assert.Equal(HistoryLaneChart.LaneKind.Area, lane.Series[1].Kind);
        Assert.Equal(HistoryLaneChart.SqlServerColor, lane.Series[1].Color);
        Assert.Equal(1.0, lane.Series[1].Opacity);
        Assert.Equal(HistoryLaneChart.LaneKind.Line, lane.Series[2].Kind);
        Assert.Equal("#6250d6", HistoryLaneChart.WholeMachineColor);
        Assert.Equal("#2a78d6", HistoryLaneChart.SqlServerColor);
    }

    /// <summary>R8 (gate round 1, G2): the lane's own options over the shared theme's (which sends Curve.Smooth): straight
    /// segments, NOT stacked, the y axis from 0 to the given top, one colour per series in draw order. Mutant g11 (stacked
    /// and smooth) turns this red.</summary>
    [Fact]
    public void The_lane_options_are_straight_not_stacked_and_top_at_y_max()
    {
        var opts = new ApexChartOptions<HistoryLaneChart.LanePoint>
        {
            Chart = new Chart { Stacked = true },
            Stroke = new Stroke { Width = 2, Curve = Curve.Smooth },   // as ChartThemeService.GetLineOptions sends it
            Yaxis = new List<YAxis> { new YAxis() },
        };
        var none = Array.Empty<HistoryLaneChart.LanePoint>();
        var series = new[]
        {
            new HistoryLaneChart.LaneSeries("Whole machine", HistoryLaneChart.LaneKind.Area, HistoryLaneChart.WholeMachineColor, 0.45, none),
            new HistoryLaneChart.LaneSeries("SQL Server", HistoryLaneChart.LaneKind.Area, HistoryLaneChart.SqlServerColor, 1.0, none),
        };
        HistoryLaneChart.ApplyLaneOptions(opts, series, 100m);
        Assert.False(opts.Chart.Stacked);
        List<Curve> curve = opts.Stroke.Curve;
        Assert.Equal(new List<Curve> { Curve.Straight }, curve);
        Assert.Equal(100m, opts.Yaxis[0].Max);
        Assert.Equal(new List<string> { HistoryLaneChart.WholeMachineColor, HistoryLaneChart.SqlServerColor }, opts.Colors);
    }

    // ── Lane live-timeline-drive-capture-4c (step 4c): the drive lane, over rows written through WriteDriveSample ──

    private const string DriveC = @"C:\";

    /// <summary>One drive read at <paramref name="at"/> on the server's clock: one file on C: with these cumulative counters.</summary>
    private void DriveRead(string server, DateTime at, long reads, long stallRead, long writes, long stallWrite) =>
        Assert.False(_store.WriteDriveSample(server,
            new DriveBatch(at, null, "run", SQLTriage.Data.Models.LiveTileReadStatus.Read, null, SQLTriage.Data.Models.LiveTileReadStatus.Read, null, 0, 1,
                new[] { new SQLTriage.Data.Models.LiveFileCounters(5, 1, reads, writes, reads * 8192, writes * 8192, stallRead, stallWrite, 7000) },
                new[] { new LiveVolRow(5, 1, "ROWS", @"C:\DATA", true, "vol", DriveC, null, 500L * 1024 * 1024 * 1024, 200L * 1024 * 1024 * 1024) }),
            0, 10_800).Failed);

    private HistoryLaneChart.DriveLane DriveLaneOf(string server, int days)
    {
        var from = To.AddDays(-days);
        var read = _store.TryGetDriveHistory(server, DriveC, from, To);
        Assert.False(read.CouldNotRead);
        return HistoryLaneChart.GetDriveLane(read.Value, from, To, HistoricalPerformanceService.IsCpuHourly(from, To));
    }

    /// <summary>S22 and I7: an hour with writes and NO reads has no "ms per read" point (a gap, never 0) and still has its
    /// "ms per write" point; an hour with no row is a gap in both; ms per read is the stall over the reads.</summary>
    [Fact]
    public void S22_an_hour_with_no_reads_is_a_gap_in_ms_per_read_and_never_zero()
    {
        var h = new DateTime(2026, 11, 19, 6, 0, 0, DateTimeKind.Utc);
        DriveRead("SRV", h.AddMinutes(5), 0, 0, 0, 0);            // the baseline: no row
        DriveRead("SRV", h.AddMinutes(35), 40, 100, 10, 30);      // 06:00: 40 reads at 2.5 ms, 10 writes at 3 ms
        DriveRead("SRV", h.AddMinutes(95), 40, 100, 14, 50);      // 07:00: no reads, 4 writes at 5 ms
        DriveRead("SRV", h.AddMinutes(215), 44, 180, 14, 50);     // 09:00: 4 reads at 20 ms, no writes; 08:00 has no row

        var lane = DriveLaneOf("SRV", 3);
        Assert.True(lane.HasData);
        Assert.Equal(new[] { "ms per read", "ms per write" }, lane.Series.Select(s => s.Name));
        Assert.All(lane.Series, s => Assert.Equal(HistoryLaneChart.LaneKind.Line, s.Kind));
        decimal? At(string series, int hour) => lane.Series.Single(s => s.Name == series).Points.Single(p => p.Time == h.AddHours(hour - 6)).Y;
        Assert.Equal(2.5m, At("ms per read", 6));
        Assert.Equal(3m, At("ms per write", 6));
        Assert.Null(At("ms per read", 7));                        // S22: no reads is no value, not 0
        Assert.Equal(5m, At("ms per write", 7));
        Assert.Null(At("ms per read", 8));                        // no row: a gap in both
        Assert.Null(At("ms per write", 8));
        Assert.Equal(20m, At("ms per read", 9));
        Assert.Null(At("ms per write", 9));
        Assert.DoesNotContain(lane.Series.SelectMany(s => s.Points), p => p.Y == 0m);
        Assert.Equal("Free: 200.0 GB of 500.0 GB, at 2026-11-19 09:35 UTC", HistoryLaneChart.GetDriveFreeText(lane));
        Assert.Equal(0, lane.FilesUnplaced);
    }

    /// <summary>S21 and acceptance 5a: one read an hour for 30 days (721 reads through WriteDriveSample), one hour with no
    /// reads at all: 3 days give hourly points, 30 days daily points, and the quiet hour is a gap in the hourly read line.</summary>
    [Fact]
    public void S21_three_days_are_hourly_points_and_thirty_days_daily_points()
    {
        var start = To.AddDays(-30);
        var quiet = new DateTime(2026, 11, 18, 3, 0, 0, DateTimeKind.Utc);
        long reads = 0, writes = 0;
        for (var k = 0; k <= 720; k++)
        {
            var at = start.AddHours(k);
            if (at.AddHours(-1) != quiet.AddMinutes(30) && k > 0) reads += 100;   // the read at 04:30 covers 03:30 to 04:30: nothing read
            if (k > 0) writes += 50;
            DriveRead("SRV", at, reads, reads * 4, writes, writes * 2);
        }

        var hourly = DriveLaneOf("SRV", 3);
        var readLine = hourly.Series.Single(s => s.Name == "ms per read");
        Assert.Equal(HistoryLaneChart.GetBuckets(To.AddDays(-3), To, true).Count, readLine.Points.Count);
        Assert.Null(readLine.Points.Single(p => p.Time == quiet.AddHours(1)).Y);                                  // the quiet hour's bucket
        Assert.Equal(2m, hourly.Series.Single(s => s.Name == "ms per write").Points.Single(p => p.Time == quiet.AddHours(1)).Y);
        Assert.Equal(readLine.Points.Count - 1, readLine.Points.Count(p => p.Y == 4m));

        var daily = DriveLaneOf("SRV", 30);
        var days = daily.Series.Single(s => s.Name == "ms per read").Points;
        Assert.Equal(31, days.Count);
        Assert.All(days, p => Assert.Equal(4m, p.Y));                                                             // a day's sums: the quiet hour is inside them
        Assert.All(days, p => Assert.Equal(TimeSpan.Zero, p.Time.TimeOfDay));
    }

    /// <summary>S21 and C2-6: a server with no drive row says why when the newest read could not be made; no cadence in the text.</summary>
    [Fact]
    public void S21_no_drive_rows_says_which_of_three_things_is_true()
    {
        var lane = DriveLaneOf("NOBODY", 3);
        Assert.False(lane.HasData);
        Assert.Empty(lane.Series);
        Assert.Null(HistoryLaneChart.GetDriveFreeText(lane));
        Assert.Equal("No drive history yet for SRV", HistoryLaneChart.GetDriveEmptyText(new DriveVolumes(Array.Empty<string>(), null, null, 0), "SRV"));
        Assert.Equal("No drive history yet for SRV", HistoryLaneChart.GetDriveEmptyText(new DriveVolumes(Array.Empty<string>(), 1, 1, 0), "SRV"));
        Assert.Equal("Drive history needs VIEW ANY DEFINITION on SRV.", HistoryLaneChart.GetDriveEmptyText(new DriveVolumes(Array.Empty<string>(), 1, 4, 0), "SRV"));
        Assert.Equal("Drive history could not be read on SRV.", HistoryLaneChart.GetDriveEmptyText(new DriveVolumes(Array.Empty<string>(), 2, 1, 0), "SRV"));
    }
}
