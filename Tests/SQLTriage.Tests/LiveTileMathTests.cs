/* In the name of God, the Merciful, the Compassionate */

using System;
using System.Collections.Generic;
using System.Data;
using System.Linq;
using System.Threading;
using SQLTriage.Data.Models;
using SQLTriage.Data.Services;
using Xunit;

namespace SQLTriage.Tests;

/// <summary>
/// Lane live-timeline-tiles (step 4a, the small build: the data path below the page; meta
/// evidence/live-sessions-timeline-2026-11-19/BRIEF-step4a-live-timeline-tiles.md, critic rulings 1 to 3 and the small-build
/// stop rulings SR1 to SR6). Every row of the shape table that the slice owns, through the PRODUCT's mapper
/// (LiveSessionSampler.MapBatchAsync over the 2026-11-25 captures, LiveSampleFixtures) and LiveTileMath. A row that needs a
/// shape the captures do not hold edits ONE value of a real captured row (a value the producer sends), as the house does.
/// Hand-made shapes are labelled "hand_made" in the test name (A10). Rows D13 (replaced by SR1), D19 (a stated limit) and
/// the text and colour rows (the page, not this slice) have no test here.
/// </summary>
public sealed class LiveTileMathTests
{
    private static readonly TimeSpan Ten = TimeSpan.FromSeconds(10);

    private static LiveBatch B(string server, int n) => LiveSampleFixtures.Batch(server, n);

    private static (LiveTileState S, LiveTiles? T) Step(LiveTileState s, LiveBatch b, int tick = 2, TimeSpan? every = null) =>
        LiveTileMath.Next(s, b.TileRead, b.ServerUtc, b.MsTicks, tick, every ?? Ten, every ?? Ten);

    private static LiveBatch Edit(LiveBatch b, Func<LiveTileBatch, LiveTileBatch> edit, long? msTicks = null) =>
        b with { TileRead = edit(b.TileRead!), MsTicks = msTicks ?? b.MsTicks };

    private static LiveFileCounters[] EditFile(IReadOnlyList<LiveFileCounters> files, (int Db, int File) key, Func<LiveFileCounters, LiveFileCounters> f) =>
        files.Select(x => x.DatabaseId == key.Db && x.FileId == key.File ? f(x) : x).ToArray();

    /// <summary>The same read again, <paramref name="seconds"/> later on ms_ticks, every counter unchanged (no IO: D9's base).</summary>
    private static LiveBatch Later(LiveBatch b, double seconds) =>
        b with { MsTicks = b.MsTicks + (long)(seconds * 1000), ServerUtc = b.ServerUtc.AddSeconds(seconds),
                 TileRead = b.TileRead! with { VolStatus = LiveTileReadStatus.NotAsked, Volumes = Array.Empty<LiveVolRow>() } };

    private static long Sum(LiveTiles t, Func<LiveDriveInterval, long> f) => t.Drives.Sum(f);

    /// <summary>The smallest folder of a capture's volume map that holds files the io read returned (NEW2022: one database's folder).</summary>
    private static string SmallFolder(LiveBatch b) =>
        b.TileRead!.Volumes.Where(v => b.TileRead.Files.Any(f => f.DatabaseId == v.DatabaseId && f.FileId == v.FileId))
            .GroupBy(v => v.DirKey, StringComparer.Ordinal).OrderBy(g => g.Count()).ThenBy(g => g.Key, StringComparer.Ordinal).First().Key;

    /// <summary>The oracle for D2: the summed deltas of the files in both reads with no counter lower, read straight off the two captures.</summary>
    private static (long Reads, long Writes, long BytesRead, long BytesWritten) Oracle(LiveTileBatch a, LiveTileBatch b, LiveTileState mapped)
    {
        var before = a.Files.ToDictionary(f => (f.DatabaseId, f.FileId));
        long r = 0, w = 0, br = 0, bw = 0;
        foreach (var f in b.Files)
        {
            if (!before.TryGetValue((f.DatabaseId, f.FileId), out var o)) continue;
            if (!mapped.Files.TryGetValue((f.DatabaseId, f.FileId), out var home) || !mapped.Dirs.TryGetValue(home.DirKey, out var dir) || !dir.Ok) continue;
            if (f.Reads < o.Reads || f.Writes < o.Writes || f.BytesRead < o.BytesRead || f.BytesWritten < o.BytesWritten || f.FileHandle != o.FileHandle) continue;
            r += f.Reads - o.Reads; w += f.Writes - o.Writes; br += f.BytesRead - o.BytesRead; bw += f.BytesWritten - o.BytesWritten;
        }
        return (r, w, br, bw);
    }

    // ── D1, D4 (PR-D1): a first sight or a new file makes no interval ──

    [Fact]
    public void PR_D1_D1_D4_a_first_read_sets_baselines_only_and_a_new_file_contributes_nothing()
    {
        var b1 = B("new2022", 1);
        var (s1, t1) = Step(LiveTileState.Empty, b1);
        Assert.NotNull(t1);
        Assert.Equal(LiveTileInterval.FirstRead, t1!.Interval);
        Assert.Empty(t1.Drives);
        Assert.True(s1.HasBaseline);
        Assert.Equal(b1.TileRead!.Files.Count, s1.Baselines.Count);

        var b2 = B("new2022", 2);
        var (_, plain) = Step(s1, b2);
        // D4: a real, mapped file first seen in the second read (taken out of the first) contributes nothing; its baseline is set.
        var k = b1.TileRead!.Files.First(f => s1.Files.ContainsKey((f.DatabaseId, f.FileId)) && f.Reads > 0 && f.BytesWritten > 0);
        var key = (k.DatabaseId, k.FileId);
        var (s1New, _) = Step(LiveTileState.Empty, Edit(b1, t => t with { Files = t.Files.Where(f => (f.DatabaseId, f.FileId) != key).ToArray() }));
        Assert.False(s1New.Baselines.ContainsKey(key));
        var (s2, withNew) = Step(s1New, b2);
        var now = b2.TileRead!.Files.Single(f => (f.DatabaseId, f.FileId) == key);
        Assert.Equal(LiveTileInterval.Interval, withNew!.Interval);
        Assert.Equal(Sum(plain!, d => d.Reads) - (now.Reads - k.Reads), Sum(withNew, d => d.Reads));
        Assert.Equal(Sum(plain!, d => d.BytesWritten) - (now.BytesWritten - k.BytesWritten), Sum(withNew, d => d.BytesWritten));
        Assert.Equal(Sum(plain!, d => d.FilesCounted) - 1, Sum(withNew, d => d.FilesCounted));
        Assert.Equal(now, s2.Baselines[key]);
    }

    // ── Fix 3 row R5 (PR-R5): a read whose files ALL lack a baseline restarts; one new file beside counted files does not ──

    [Fact]
    public void R5_the_read_after_every_database_skipped_has_no_baseline_so_it_restarts_never_zero_rows()
    {
        var (skipped, k2) = LiveTileSamples.AllSkippedRun();                              // SR-o: every database's call failed
        Assert.Equal(LiveTileInterval.Interval, k2.Interval);
        Assert.Empty(skipped.Baselines);
        var b1 = B("new2022", 1);
        var b2 = B("new2022", 2);
        // The next read works (e.g. VIEW SERVER STATE granted while the page is open): -1's files 12 s on, then -2's 12 s later.
        var read3 = b1 with { ServerUtc = b2.ServerUtc.AddSeconds(12), MsTicks = b2.MsTicks + 12_000 };
        var (s3, k3) = Step(skipped, read3);
        Assert.Equal(LiveTileInterval.Restarted, k3!.Interval);
        Assert.Empty(k3.Drives);
        Assert.Equal((0, 0), (k3.FilesUnmapped, k3.FilesNoVolume));
        Assert.Equal(b1.TileRead!.Files.Count, s3.Baselines.Count);                       // the state moves on as an Interval read's
        Assert.Equal(read3.MsTicks, s3.BaseMsTicks);
        Assert.Equal((DateTime?)read3.ServerUtc, s3.BaseServerUtc);
        var notes = SQLTriage.Components.Shared.LiveTileLayout.Build(new[] { LiveTileSamples.At(0, k3) }, LiveTileSamples.T0, LiveTileSamples.Defaults()).Notes;
        Assert.Contains(SQLTriage.Components.Shared.LiveTileLayout.DrivesRestarted, notes);
        Assert.DoesNotContain(SQLTriage.Components.Shared.LiveTileLayout.DrivesZeroRows, notes);
        var read4 = b2 with { ServerUtc = b2.ServerUtc.AddSeconds(24), MsTicks = b2.MsTicks + 24_000 };
        var (_, k4) = Step(s3, read4);
        Assert.Equal(LiveTileInterval.Interval, k4!.Interval);
        Assert.True(k4.Drives.Sum(x => x.FilesCounted) > 0, "the read after the restart counts files");
    }

    [Fact]
    public void R5_a_new_file_beside_counted_files_stays_an_interval_and_its_drive_is_counted()
    {
        var b1 = B("new2022", 1);
        var b2 = B("new2022", 2);
        var (full, _) = Step(LiveTileState.Empty, b1);
        string? VolOf(LiveFileCounters f) =>
            full.Files.TryGetValue((f.DatabaseId, f.FileId), out var h) && full.Dirs.TryGetValue(h.DirKey, out var v) && v.Ok ? v.VolumeId : null;
        var inBoth = b1.TileRead!.Files.Where(f => VolOf(f) != null && b2.TileRead!.Files.Any(g => g.DatabaseId == f.DatabaseId && g.FileId == f.FileId)).ToArray();
        var k = inBoth.First(f => inBoth.Count(g => VolOf(g) == VolOf(f)) > 1);           // a file whose drive holds other counted files
        var key = (k.DatabaseId, k.FileId);
        var vol = VolOf(k);
        var (_, plain) = Step(full, b2);
        var (s1New, _) = Step(LiveTileState.Empty, Edit(b1, x => x with { Files = x.Files.Where(f => (f.DatabaseId, f.FileId) != key).ToArray() }));
        var (s2, withNew) = Step(s1New, b2);
        Assert.Equal(LiveTileInterval.Interval, withNew!.Interval);                        // D1 unchanged: not R5's restart
        var before = Assert.Single(plain!.Drives, d => d.VolumeKey == vol);
        var drive = Assert.Single(withNew.Drives, d => d.VolumeKey == vol);
        Assert.True(drive.FilesCounted > 0, "the drive still counts its other files");
        Assert.Equal(before.FilesCounted - 1, drive.FilesCounted);
        Assert.Equal(b2.TileRead!.Files.Single(f => (f.DatabaseId, f.FileId) == key), s2.Baselines[key]);
    }

    // ── D2, D8, D11: the real interval between captures 1 and 2 ──

    [Fact]
    public void D2_D8_D11_the_real_interval_sums_each_files_delta_into_its_volume()
    {
        var c1 = LiveSampleFixtures.Load("new2022", 1);
        Assert.Equal(typeof(short), c1.Sets[4].Columns["database_id"]!.DataType);         // D11: smallint as sent
        Assert.Equal(typeof(int), c1.Sets[6].Columns["database_id"]!.DataType);          // sys.master_files: int
        var b1 = B("new2022", 1);
        var b2 = B("new2022", 2);
        var (s1, _) = Step(LiveTileState.Empty, b1);
        var (_, t) = Step(s1, b2);
        Assert.Equal(LiveTileInterval.Interval, t!.Interval);
        var volumes = b1.TileRead!.Volumes.Where(v => v.Mapped == true).Select(v => v.VolumeId).Distinct().Count();
        Assert.Equal(volumes, t.Drives.Count);                                             // D8: one interval per volume
        Assert.True(b1.TileRead.Volumes.Select(v => v.DirKey).Distinct().Count() > t.Drives.Count, "several folders on one volume");
        var o = Oracle(b1.TileRead, b2.TileRead!, s1);
        Assert.Equal(o.Reads, Sum(t, d => d.Reads));
        Assert.Equal(o.Writes, Sum(t, d => d.Writes));
        Assert.Equal(o.BytesRead, Sum(t, d => d.BytesRead));
        Assert.Equal(o.BytesWritten, Sum(t, d => d.BytesWritten));
        Assert.All(t.Drives, d => Assert.Equal((b2.MsTicks!.Value - b1.MsTicks!.Value) / 1000.0, d.Seconds, 6));   // M3: ms_ticks
        Assert.All(t.Drives, d => Assert.Equal(d.VolumeKey, b1.TileRead.Volumes.First(v => v.VolumeId == d.VolumeKey).VolumeId));
        var roles = t.Drives.Aggregate(LiveDriveRoles.None, (r, d) => r | d.Roles);
        Assert.True(roles.HasFlag(LiveDriveRoles.Data) && roles.HasFlag(LiveDriveRoles.Logs) && roles.HasFlag(LiveDriveRoles.Tempdb), roles.ToString());
        Assert.Equal(b2.TileRead!.Files.Count, t.Drives.Sum(d => d.FilesCounted + d.FilesSkipped) + t.FilesUnmapped + t.FilesNoVolume);
    }

    // ── D3 (PR-D3): a reset never sums into an interval, by each of its three triggers ──

    public static IEnumerable<object[]> ResetTriggers() => new[] { new object[] { "counter lower" }, new object[] { "file_handle changed" } };

    [Theory]
    [MemberData(nameof(ResetTriggers))]
    public void PR_D3_a_reset_file_contributes_nothing_its_baseline_restarts_and_it_is_counted_skipped(string trigger)
    {
        var b1 = B("new2022", 1);
        var b2 = B("new2022", 2);
        var (s1, _) = Step(LiveTileState.Empty, b1);
        var (_, plain) = Step(s1, b2);
        var victim = b1.TileRead!.Files.First(f => f.Writes > 0 && s1.Files.ContainsKey((f.DatabaseId, f.FileId)));
        var key = (victim.DatabaseId, victim.FileId);
        var now = b2.TileRead!.Files.Single(f => (f.DatabaseId, f.FileId) == key);
        var edited = trigger == "counter lower"
            ? now with { Writes = victim.Writes - 1 }                                   // a counter lower (offline/online, P6)
            : now with { FileHandle = (victim.FileHandle ?? 0) + 1 };                   // a reopen whose counters passed the old totals (H6)
        var (s2, t) = Step(s1, Edit(b2, x => x with { Files = EditFile(x.Files, key, _ => edited) }));
        long Delta(Func<LiveFileCounters, long> f) => f(now) - f(victim);
        Assert.Equal(Sum(plain!, d => d.Reads) - Delta(f => f.Reads), Sum(t!, d => d.Reads));
        Assert.Equal(Sum(plain!, d => d.BytesWritten) - Delta(f => f.BytesWritten), Sum(t!, d => d.BytesWritten));
        Assert.Equal(1, Sum(t!, d => d.FilesSkipped));
        Assert.Equal(Sum(plain!, d => d.FilesCounted) - 1, Sum(t!, d => d.FilesCounted));
        Assert.Equal(edited, s2.Baselines[key]);                                         // the baseline restarts
        Assert.All(t!.Drives, d => Assert.True(d.Reads >= 0 && d.Writes >= 0 && d.BytesRead >= 0 && d.BytesWritten >= 0 && d.StallReadMs >= 0 && d.StallWriteMs >= 0));
    }

    [Fact]
    public void PR_D3_a_new_sqlserver_start_time_resets_every_file_and_a_null_on_either_side_is_not_a_reset()
    {
        var b1 = B("new2022", 1);
        var b2 = B("new2022", 2);
        var (s1, _) = Step(LiveTileState.Empty, b1);
        var (_, moved) = Step(s1, Edit(b2, x => x with { StartTicks = x.StartTicks + 1 }));
        Assert.Equal(0, Sum(moved!, d => d.Reads + d.Writes + d.BytesRead + d.BytesWritten));
        Assert.Equal(0, Sum(moved!, d => d.FilesCounted));
        Assert.True(Sum(moved!, d => d.FilesSkipped) > 0);
        var (_, nulled) = Step(s1, Edit(b2, x => x with { StartTicks = null }));   // C2-M1: the CPU read's CATCH nulls it
        var (_, plain) = Step(s1, b2);
        Assert.Equal(Sum(plain!, d => d.FilesCounted), Sum(nulled!, d => d.FilesCounted));
    }

    [Fact]
    public void M10_the_one_delta_function_new_reset_gone_and_restart_all()
    {
        var a = new LiveFileCounters(5, 1, 10, 10, 100, 100, 5, 5, 7);
        var gone = new LiveFileCounters(5, 2, 1, 1, 1, 1, 1, 1, 8);
        var baselines = new Dictionary<(int, int), LiveFileCounters> { [(5, 1)] = a, [(5, 2)] = gone };
        var grown = a with { Reads = 15, BytesRead = 150, StallReadMs = 9 };
        var fresh = new LiveFileCounters(6, 1, 1, 1, 1, 1, 1, 1, 9);
        var r = LiveTileMath.Deltas(baselines, new[] { grown, fresh }, false);
        Assert.Equal(new[] { new LiveFileDelta(5, 1, 5, 0, 50, 0, 4, 0) }, r.Deltas);
        Assert.Equal(new[] { fresh }, r.New);
        Assert.Empty(r.Reset);
        Assert.False(r.Baselines.ContainsKey((5, 2)));                                    // D5: gone, dropped
        Assert.Equal(grown, r.Baselines[(5, 1)]);
        var all = LiveTileMath.Deltas(baselines, new[] { grown }, true);
        Assert.Empty(all.Deltas);
        Assert.Equal(new[] { grown }, all.Reset);
        Assert.True(LiveTileMath.IsReset(a, a with { FileHandle = 99 }));
        Assert.False(LiveTileMath.IsReset(a, a with { FileHandle = null }));             // an unknown handle is not a reset
        Assert.True(LiveTileMath.IsReset(a, a with { StallWriteMs = 4 }));
    }

    // ── D5, SR-f: a database gone between the loop's list and its call ──

    [Fact]
    public void SR_f_D5_a_database_whose_files_are_gone_drops_its_baselines_and_a_failed_call_is_counted()
    {
        var b1 = B("new2022", 1);
        var (s1, _) = Step(LiveTileState.Empty, b1);
        var db = b1.TileRead!.Files.Select(f => f.DatabaseId).First(d => d > 4);
        var b2 = Edit(B("new2022", 2), x => x with { Files = x.Files.Where(f => f.DatabaseId != db).ToArray(), DbsSkipped = 1 });
        var (s2, t) = Step(s1, b2);
        Assert.Equal(LiveTileInterval.Interval, t!.Interval);
        Assert.DoesNotContain(s2.Baselines.Keys, k => k.Item1 == db);
        Assert.Equal(1, t.DbsSkipped);
    }

    // ── D6, D7, M6 (PR-D6, SR-g): an unmapped file forces at most one volume read; a NULL volume forces none ──

    [Fact]
    public void PR_D6_SR_g_an_unmapped_file_contributes_nothing_and_forces_the_next_volume_read_once()
    {
        var stray = new LiveFileCounters(1, 77, 10, 10, 100, 100, 1, 1, 4242);
        var b1 = Edit(B("new2022", 1), x => x with { Files = x.Files.Append(stray).ToArray() });
        var (s1, _) = Step(LiveTileState.Empty, b1);
        Assert.True(s1.ForceVol);                                                         // seen on the first read already
        var b2 = Edit(B("new2022", 2), x => x with { Files = x.Files.Append(stray with { Reads = 20 }).ToArray() });
        var (s2, t) = Step(s1 with { ForceVol = false }, b2);
        Assert.Equal(1, t!.FilesUnmapped);
        Assert.True(s2.ForceVol);
        Assert.True(LiveTileMath.VolDue(b2.ServerUtc, b2.ServerUtc, s2.ForceVol));          // forced inside the minute
        Assert.False(LiveTileMath.VolDue(b2.ServerUtc, b2.ServerUtc, false));
        // A volume read (here capture 1's map again) clears the force; it is set again only by the next io read.
        var (s3, _) = Step(s2, Edit(Later(B("new2022", 1), 1), x => x with { VolStatus = LiveTileReadStatus.Read, Volumes = B("new2022", 1).TileRead!.Volumes, IoStatus = LiveTileReadStatus.NotAsked, Files = Array.Empty<LiveFileCounters>() }));
        Assert.False(s3.ForceVol);
    }

    [Fact]
    public void M6_after_a_failed_or_refused_volume_read_an_unmapped_file_forces_nothing()
    {
        var stray = new LiveFileCounters(1, 77, 10, 10, 100, 100, 1, 1, 4242);
        var (s1, _) = Step(LiveTileState.Empty, B("new2022", 1));
        foreach (var status in new[] { LiveTileReadStatus.Failed, LiveTileReadStatus.NotPermitted })
        {
            var b2 = Edit(B("new2022", 2), x => x with { Files = x.Files.Append(stray).ToArray(), VolStatus = status, VolError = status == LiveTileReadStatus.Failed ? 1222 : null });
            var (s2, t) = Step(s1, b2);
            Assert.False(s2.ForceVol, status.ToString());
            Assert.Equal(status, t!.VolStatus);
        }
    }

    [Fact]
    public void PR_D6_D7_a_folder_whose_volume_call_failed_is_skipped_counted_and_forces_nothing()
    {
        var b1 = B("new2022", 1);
        var dir = SmallFolder(b1);
        var failed = Edit(b1, x => x with { Volumes = x.Volumes.Select(v => v.DirKey == dir ? v with { Mapped = false, VolumeId = null, MountPoint = null, VolumeName = null, TotalBytes = null, AvailableBytes = null } : v).ToArray() });
        var (s1, _) = Step(LiveTileState.Empty, failed);
        Assert.False(s1.ForceVol);
        var (s2, t) = Step(s1, B("new2022", 2));
        var inDir = B("new2022", 2).TileRead!.Files.Count(f => s1.Files.TryGetValue((f.DatabaseId, f.FileId), out var h) && h.DirKey == dir);
        Assert.True(inDir > 0);
        Assert.Equal(inDir, t!.FilesNoVolume);
        Assert.False(s2.ForceVol);
        Assert.Equal(B("new2022", 2).TileRead!.Files.Count - inDir, t.Drives.Sum(d => d.FilesCounted + d.FilesSkipped));
    }

    // ── D9, D22: a real zero, and the alerts' minimum for the worst file ──

    [Fact]
    public void D9_an_interval_with_no_io_is_a_real_zero_with_no_worst_file()
    {
        var b1 = B("new2022", 1);
        var (s1, _) = Step(LiveTileState.Empty, b1);
        var (_, t) = Step(s1, Later(b1, 10));
        Assert.Equal(LiveTileInterval.Interval, t!.Interval);
        Assert.NotEmpty(t.Drives);
        Assert.All(t.Drives, d => { Assert.Equal(0, d.Reads); Assert.Equal(0, d.Writes); Assert.Null(d.WorstReadMs); Assert.Null(d.WorstWriteMs); Assert.True(d.FilesCounted > 0); });
    }

    [Fact]
    public void D22_the_worst_file_needs_ceil_4_x_seconds_operations_as_the_alerts_do()
    {
        var b1 = B("new2022", 1);
        var (s1, _) = Step(LiveTileState.Empty, b1);
        var f = b1.TileRead!.Files.First(x => s1.Files.ContainsKey((x.DatabaseId, x.FileId)) && x.DatabaseId != 2);
        var key = (f.DatabaseId, f.FileId);
        LiveTiles Run(long reads, long stall) => Step(s1, Edit(Later(b1, 10), x => x with { Files = EditFile(x.Files, key, c => c with { Reads = c.Reads + reads, StallReadMs = c.StallReadMs + stall }) })).T!;
        Assert.All(Run(39, 3900).Drives, d => Assert.Null(d.WorstReadMs));               // 39 < ceil(4 x 10): D22, no colour input
        var hit = Run(40, 400).Drives.Single(d => d.WorstReadMs != null);
        Assert.Equal(10.0, hit.WorstReadMs!.Value, 6);
        Assert.Equal(40, hit.Reads);
        Assert.Equal(400, hit.StallReadMs);                                               // the shown figures stay totals
    }

    // ── D10, D17 (PR-D10): a long gap or a clock step gives no interval and restarts every baseline ──

    [Fact]
    public void PR_D10_D17_a_gap_over_three_periods_or_a_clock_step_restarts_every_baseline()
    {
        var b1 = B("new2022", 1);
        var (s1, _) = Step(LiveTileState.Empty, b1);
        var gap = Later(b1, 31);
        var (sg, tg) = Step(s1, gap);                                                     // over max(3 x 10 s, 3 x 2 s)
        Assert.Equal(LiveTileInterval.Restarted, tg!.Interval);
        Assert.Empty(tg.Drives);
        Assert.Equal(gap.MsTicks, sg.BaseMsTicks);
        var (_, slow) = Step(s1, gap, tick: 30);                                          // max(30, 90): an interval
        Assert.Equal(LiveTileInterval.Interval, slow!.Interval);
        Assert.Equal(LiveTileInterval.Interval, Step(s1, gap, every: TimeSpan.FromSeconds(52)).T!.Interval);   // SR2: the cadence in force
        Assert.Equal(LiveTileInterval.Restarted, Step(s1, b1 with { MsTicks = b1.MsTicks - 1 }).T!.Interval);     // D17: ms_ticks lower
        Assert.Equal(LiveTileInterval.Restarted, Step(s1, b1).T!.Interval);                                       // 0 s: no interval
        var (sAfter, _) = Step(s1, gap);
        Assert.Equal(LiveTileInterval.Interval, Step(sAfter, Later(gap, 10)).T!.Interval);                       // then intervals again
        var noTicks = Step(s1 with { BaseMsTicks = null }, Later(b1, 10) with { MsTicks = null }).T!;           // M3: ms_ticks NULL, the server clock
        Assert.Equal(10.0, noTicks.Drives.First().Seconds, 6);
    }

    // ── D12: a volume mounted on a folder keeps its own key and label ──

    [Fact]
    public void D12_a_volume_mounted_on_a_folder_is_its_own_drive_with_key_and_label_as_sent()
    {
        var b1 = B("new2022", 1);
        var dir = SmallFolder(b1);
        var mounted = Edit(b1, x => x with { Volumes = x.Volumes.Select(v => v.DirKey == dir ? v with { VolumeId = @"\\?\Volume{00000000-4a4a-0000-0000-000000000001}\", MountPoint = @"C:\Mounts\Tempdb\", VolumeName = "Tempdb" } : v).ToArray() });
        var (s1, _) = Step(LiveTileState.Empty, mounted);
        var (_, t) = Step(s1, Later(b1, 10));
        var m = t!.Drives.Single(d => d.MountPoint == @"C:\Mounts\Tempdb\");
        Assert.Equal(@"\\?\Volume{00000000-4a4a-0000-0000-000000000001}\", m.VolumeKey);
        Assert.Equal("Tempdb", m.VolumeName);
        var expected = b1.TileRead.Volumes.Where(v => v.DirKey == dir && b1.TileRead.Files.Any(f => f.DatabaseId == v.DatabaseId && f.FileId == v.FileId))
            .Aggregate(LiveDriveRoles.None, (r, v) => r | LiveTileMath.RoleOf(v.DatabaseId, v.FileType));
        Assert.Equal(expected, m.Roles);
        Assert.Equal(2, t.Drives.Count);
    }

    // ── D14, D20, V6, H3, SR1, SR3 (PR-V6): the batch text (TRIPWIRE over characters, not a parse of T-SQL) ──

    // Step 4c (lane live-timeline-drive-capture-4c, invariant I3, design ruling C1-21): the same tripwire over EVERY batch
    // built from DriveReadSql's fragments (the live tick batch and the drive history batch). Still characters, not a parse.
    [Theory]
    [InlineData("tick")]
    [InlineData("drive")]
    public void PR_V6_the_volume_call_runs_only_inside_its_capped_loop_with_no_APPLY_and_no_all_files_stats_read(string batch)
    {
        var text = batch == "tick" ? LiveSessionSampler.TickBatchSql : DriveReadSql.DriveBatchSql;
        Assert.Contains(DriveReadSql.IoReadSql, text, StringComparison.Ordinal);    // both splice THE fragments, whole
        Assert.Contains(DriveReadSql.VolReadSql, text, StringComparison.Ordinal);
        var lines = text.Split('\n');
        var vol = lines.Where(l => l.Contains("dm_os_volume_stats", StringComparison.Ordinal)).ToList();
        Assert.Single(vol);                                                               // one line: the volume block's literal
        Assert.Equal(1, Count(text, "dm_os_volume_stats("));                              // V6: one call site, per folder
        Assert.Contains("FROM sys.dm_os_volume_stats(@d, @g) AS vs", vol[0], StringComparison.Ordinal);
        Assert.Contains("WHILE @i < @c AND @i < @m BEGIN", vol[0], StringComparison.Ordinal);   // D21: at most @vol_max calls
        Assert.Contains("PARTITION BY y.k", vol[0], StringComparison.Ordinal);            // one representative per folder
        Assert.Contains("AS x WHERE x.rn = 1; ", vol[0], StringComparison.Ordinal);       // V6: never one call per file
        Assert.DoesNotContain("dm_io_virtual_file_stats", vol[0], StringComparison.Ordinal);   // SR3: no vfs of its own
        Assert.Contains("FROM sys.master_files AS m JOIN sys.databases AS b ON b.database_id = m.database_id WHERE b.state = 0", vol[0], StringComparison.Ordinal);
        Assert.Contains(@"REPLACE(m.physical_name, N''/'', N''\'')", vol[0], StringComparison.Ordinal);   // D14: cut at the last / too
        Assert.Contains("m.type_desc = N''FILESTREAM''", vol[0], StringComparison.Ordinal);               // D20: its own key
        Assert.Contains("@s = @vol_skip, @m = @vol_max", text, StringComparison.Ordinal);
        Assert.DoesNotContain("APPLY", text, StringComparison.OrdinalIgnoreCase);                         // S4, H3
        // SR1: the loop per ONLINE database; SB3 (SR-i): ONE (NULL, NULL) read only on the branch of a login without VIEW ANY
        // DATABASE, the line right after "IF @io_mode = 2", with the internal databases left out.
        Assert.Equal(2, Count(text, "dm_io_virtual_file_stats("));
        Assert.Equal(1, Count(text, "dm_io_virtual_file_stats(NULL, NULL)"));
        int whole = Array.FindIndex(lines, l => l.Contains("dm_io_virtual_file_stats(NULL, NULL)", StringComparison.Ordinal));
        Assert.Equal("IF @io_mode = 2", lines[whole - 1].Trim());
        Assert.Contains("FROM sys.dm_io_virtual_file_stats(NULL, NULL) AS v WHERE v.database_id < 32761;", lines[whole], StringComparison.Ordinal);
        var io = lines.Single(l => l.Contains("dm_io_virtual_file_stats(@d, NULL)", StringComparison.Ordinal));
        Assert.Contains("FROM sys.dm_io_virtual_file_stats(@d, NULL) AS v", io, StringComparison.Ordinal);
        Assert.Contains("FROM sys.databases AS b WHERE b.state = 0 AND b.database_id > @d", io, StringComparison.Ordinal);
        Assert.Contains("BEGIN CATCH SET @k += 1; END CATCH", io, StringComparison.Ordinal);              // SR-f: counted, the read goes on
    }

    /// <summary>Step 4c (design ruling C2-7): THE span rule, lifted out of Next for the drive history's write. Rows:
    /// ms_ticks first (M3); the server clock only when a side has no ms_ticks; null (restart) when ms_ticks went back, the
    /// span is zero or less, there is no base at all, or the span is over the limit (D10). D10 and D17 above still drive
    /// it through Next.</summary>
    [Fact]
    public void SpanSeconds_rows()
    {
        var t0 = new DateTime(2026, 12, 1, 10, 0, 0, DateTimeKind.Utc);
        Assert.Equal(300.0, LiveTileMath.SpanSeconds(1_300_000, 1_000_000, t0.AddSeconds(999), t0, 900));   // ms_ticks, not the clock
        Assert.Equal(900.0, LiveTileMath.SpanSeconds(1_900_000, 1_000_000, t0, t0, 900));                   // the limit itself is inside
        Assert.Null(LiveTileMath.SpanSeconds(1_900_001, 1_000_000, t0, t0, 900));                           // over it: restart (S16b)
        Assert.Null(LiveTileMath.SpanSeconds(999_999, 1_000_000, t0.AddSeconds(300), t0, 900));             // ms_ticks went back (S17)
        Assert.Null(LiveTileMath.SpanSeconds(1_000_000, 1_000_000, t0.AddSeconds(300), t0, 900));           // no time passed
        Assert.Equal(240.0, LiveTileMath.SpanSeconds(null, 1_000_000, t0.AddSeconds(240), t0, 900));        // no ms_ticks: the server clock
        Assert.Equal(240.0, LiveTileMath.SpanSeconds(1_000_000, null, t0.AddSeconds(240), t0, 900));
        Assert.Null(LiveTileMath.SpanSeconds(null, null, t0.AddSeconds(-5), t0, 900));                      // the clock went back
        Assert.Null(LiveTileMath.SpanSeconds(null, null, t0, null, 900));                                   // no base at all
    }

    private static int Count(string text, string what)
    {
        int n = 0, at = 0;
        while ((at = text.IndexOf(what, at, StringComparison.Ordinal)) >= 0) { n++; at += what.Length; }
        return n;
    }

    // ── D15, D16, D16b, D18 (PR-D18): failed and refused reads ──

    [Fact]
    public void D15_a_failed_io_read_gives_no_interval_and_keeps_the_baselines()
    {
        var (s1, _) = Step(LiveTileState.Empty, B("new2022", 1));
        var (s2, t) = Step(s1, Edit(B("new2022", 2), x => x with { IoStatus = LiveTileReadStatus.Failed, IoError = 297, Files = Array.Empty<LiveFileCounters>() }));
        Assert.Equal(LiveTileInterval.NotRead, t!.Interval);
        Assert.Equal(LiveTileReadStatus.Failed, t.IoStatus);
        Assert.Equal(297, t.IoError);
        Assert.Empty(t.Drives);
        Assert.Same(s1.Baselines, s2.Baselines);
        Assert.Equal(LiveTileInterval.Interval, Step(s2, B("new2022", 2)).T!.Interval);  // the next good read spans both
    }

    [Fact]
    public void D16_a_failed_volume_read_keeps_the_map_from_the_last_good_read()
    {
        var (s1, _) = Step(LiveTileState.Empty, B("new2022", 1));
        var (s2, t) = Step(s1, Edit(B("new2022", 2), x => x with { VolStatus = LiveTileReadStatus.Failed, VolError = 1222 }));
        Assert.Same(s1.Files, s2.Files);
        Assert.Same(s1.Dirs, s2.Dirs);
        Assert.Equal(LiveTileReadStatus.Failed, t!.VolStatus);
        Assert.Equal(1222, t.VolError);
        Assert.NotEmpty(t.Drives);
        Assert.DoesNotContain(t.Drives, d => d.AllFiles);
    }

    [Fact]
    public void D16b_a_first_volume_read_that_failed_puts_every_file_in_one_all_files_interval()
    {
        var b1 = Edit(B("new2022", 1), x => x with { VolStatus = LiveTileReadStatus.Failed, VolError = 1222, Volumes = Array.Empty<LiveVolRow>() });
        var (s1, _) = Step(LiveTileState.Empty, b1);
        var (s2, t) = Step(s1, B("new2022", 2));
        var all = Assert.Single(t!.Drives);
        Assert.True(all.AllFiles);
        Assert.Equal("", all.VolumeKey);
        Assert.Null(all.TotalBytes);
        Assert.False(s2.ForceVol);
    }

    [Fact]
    public void PR_D18_no_view_any_definition_gives_one_all_files_interval_and_no_forced_read_real_capture()
    {
        var b = B("new2022-novad", 1);                                                    // sqlt_novad: vol_status 4 (real)
        Assert.Equal(LiveTileReadStatus.NotPermitted, b.TileRead!.VolStatus);
        Assert.Empty(b.TileRead.Volumes);
        Assert.Equal(LiveTileReadStatus.Read, b.TileRead.IoStatus);
        Assert.NotEmpty(b.TileRead.Files);
        var (s1, t1) = Step(LiveTileState.Empty, b);
        Assert.Equal(LiveTileReadStatus.NotPermitted, t1!.VolStatus);
        var next = Edit(Later(b, 10) with { TileRead = b.TileRead }, x => x with { Files = x.Files.Select(f => f with { Reads = f.Reads + 3, BytesRead = f.BytesRead + 8192 }).ToArray() }, b.MsTicks + 10_000);
        var (s2, t) = Step(s1, next);
        var all = Assert.Single(t!.Drives);                                               // D18 wins over D6
        Assert.True(all.AllFiles);
        Assert.Equal(b.TileRead.Files.Count, all.FilesCounted);
        Assert.Equal(3L * b.TileRead.Files.Count, all.Reads);
        Assert.Equal(0, t.FilesUnmapped);
        Assert.False(s2.ForceVol);
    }

    // ── D21 (PR-D21, SR-h): the call cap, folders mapped in turn, the map merged by folder ──

    [Fact]
    public void PR_D21_SR_h_folders_left_by_the_cap_wait_their_turn_force_nothing_and_the_map_merges_by_folder()
    {
        var b1 = B("new2022", 1);
        var dirs = b1.TileRead!.Volumes.Select(v => v.DirKey).Distinct(StringComparer.Ordinal).OrderBy(k => k, StringComparer.Ordinal).ToArray();
        Assert.True(dirs.Length >= 2, "the capture has several folders");
        var waiting = SmallFolder(b1);
        LiveVolRow NotCalled(LiveVolRow v) => v with { Mapped = null, VolumeId = null, MountPoint = null, VolumeName = null, TotalBytes = null, AvailableBytes = null };
        var capped = Edit(b1, x => x with { Volumes = x.Volumes.Select(v => v.DirKey == waiting ? NotCalled(v) : v).ToArray() });
        var (s1, t1) = Step(LiveTileState.Empty, capped);
        Assert.Equal(dirs.Length, t1!.FoldersTotal);
        Assert.Equal(dirs.Length - 1, t1.FoldersMapped);                                  // "drives mapped in turn: N of M folders"
        Assert.False(s1.ForceVol);                                                        // a capped folder forces no read
        Assert.Equal(LiveTileMath.VolCallsMax % dirs.Length, s1.VolSkip);                 // @vol_skip advances by the cap and wraps
        var (_, t2) = Step(s1, B("new2022", 2));
        var inWaiting = B("new2022", 2).TileRead!.Files.Count(f => s1.Files.TryGetValue((f.DatabaseId, f.FileId), out var h) && h.DirKey == waiting);
        Assert.True(inWaiting > 0);
        Assert.Equal(inWaiting, t2!.FilesUnmapped);
        // The next volume read maps the waiting folder and does not call another: the other keeps its last mapping (C2-H4).
        var other = dirs.First(d => d != waiting && !d.StartsWith('#'));
        var turn = Edit(Later(b1, 1), x => x with { VolStatus = LiveTileReadStatus.Read, IoStatus = LiveTileReadStatus.NotAsked, Files = Array.Empty<LiveFileCounters>(),
            Volumes = b1.TileRead.Volumes.Select(v => v.DirKey == other ? NotCalled(v) : v).ToArray() });
        var (s3, _) = Step(s1, turn);
        Assert.Equal(dirs.Length, s3.Dirs.Count);
        Assert.Same(s1.Dirs[other], s3.Dirs[other]);
        // A folder whose files are gone leaves the map.
        var gone = Edit(Later(b1, 2), x => x with { VolStatus = LiveTileReadStatus.Read, IoStatus = LiveTileReadStatus.NotAsked, Files = Array.Empty<LiveFileCounters>(),
            Volumes = b1.TileRead.Volumes.Where(v => v.DirKey != other).ToArray() });
        Assert.False(Step(s3, gone).S.Dirs.ContainsKey(other));
    }

    // ── SR2 (PR-SR2, rows SR-a to SR-e): the io cadence holds its own cost ──

    [Fact]
    public void PR_SR2_SR_a_to_SR_e_the_io_cadence_is_clamp_of_10_s_x_m_over_5_ms()
    {
        var plain = new double[] { 9, 9, 9, 9 };
        Assert.Equal(TimeSpan.FromSeconds(10), LiveTileMath.IoReadEveryFor(12, plain));     // SR-a: m = 3
        Assert.Equal(TimeSpan.FromSeconds(10), LiveTileMath.IoReadEveryFor(14, plain));     // SR-a: m = 5
        Assert.Equal(TimeSpan.FromSeconds(10), LiveTileMath.IoReadEveryFor(5, plain));      // m < 0: 10 s
        Assert.Equal(TimeSpan.FromSeconds(52), LiveTileMath.IoReadEveryFor(35, plain));     // SR-b: m = 26
        Assert.Equal(TimeSpan.FromSeconds(60), LiveTileMath.IoReadEveryFor(39, plain));     // SR-c: m = 30
        Assert.Equal(TimeSpan.FromSeconds(60), LiveTileMath.IoReadEveryFor(500, plain));    // SR-c: m >= 30
        Assert.Equal(TimeSpan.FromSeconds(52), LiveTileMath.IoReadEveryFor(26, Array.Empty<double>()));   // SR-d: the whole cost
        Assert.Equal(TimeSpan.FromSeconds(10), LiveTileMath.IoReadEveryFor(4, Array.Empty<double>()));
        Assert.Equal(TimeSpan.FromSeconds(60), LiveTileMath.IoReadEveryFor(null, plain));   // SR-e: no own cost
        var eleven = new double[] { 1000 }.Concat(Enumerable.Repeat(9.0, 10)).ToArray();   // only the newest 10 count
        Assert.Equal(TimeSpan.FromSeconds(52), LiveTileMath.IoReadEveryFor(35, eleven));
        var t = new DateTime(2026, 11, 25, 0, 0, 0, DateTimeKind.Utc);
        Assert.True(LiveTileMath.IoDue(t, null, Ten));                                     // the first batch
        Assert.True(LiveTileMath.IoDue(null, t, Ten));
        Assert.False(LiveTileMath.IoDue(t.AddSeconds(9.9), t, Ten));
        Assert.True(LiveTileMath.IoDue(t.AddSeconds(10), t, Ten));
        Assert.False(LiveTileMath.IoDue(t.AddSeconds(51), t, TimeSpan.FromSeconds(52)));
        Assert.True(LiveTileMath.VolDue(t, null, false));
        Assert.False(LiveTileMath.VolDue(t.AddSeconds(59), t, false));
        Assert.True(LiveTileMath.VolDue(t.AddSeconds(60), t, false));
    }

    [Fact]
    public void SR2_the_strip_carries_the_cadence_in_force_after_the_read()
    {
        var b1 = B("new2022", 1);
        var t = LiveTileMath.Next(LiveTileState.Empty, b1.TileRead, b1.ServerUtc, b1.MsTicks, 2, Ten, TimeSpan.FromSeconds(52)).Tiles!;
        Assert.Equal(52, t.IoEverySeconds);
    }

    // ── A1, A2, A9, A10 (PR-A9, PR-A10): the AG rows and their flags, as data ──

    [Fact]
    public void PR_A9_A3_A4_the_dot_capture_gives_the_primary_tile_and_the_distributed_ag_seen_from_its_secondary()
    {
        var b = B("dot", 1);
        Assert.Equal(LiveTileReadStatus.Read, b.TileRead!.AgStatus);
        var t = Step(LiveTileState.Empty, b).T!;
        Assert.Equal(3, t.Replicas.Count);
        // Fix 1: a queue or a link state is the capture's weather (the builder-rest capture's primary sends 60 KB and the
        // distributed AG's link reads CONNECTED; the small build's read 0 and DISCONNECTED), so those are read from the
        // fixture's own AG set (set 6) as captured: the test checks the mapping, not one capture.
        var agSet = LiveSampleFixtures.Load("dot", 1).Sets[5].Rows.Cast<DataRow>().ToList();
        DataRow Captured(string ag, string replica) => agSet.Single(x => (string)x["ag_name"] == ag && (string)x["replica_server_name"] == replica);
        var primary = t.Replicas.Single(r => r.AgName == "AgTestAGD" && r.ReplicaName == "MSI");
        Assert.False(primary.IsDistributed);
        Assert.True(primary.IsLocal);
        Assert.Equal("PRIMARY", primary.Role);
        Assert.Equal("CONNECTED", primary.ConnectedState);
        Assert.Equal(1, primary.Databases);
        Assert.Equal((long?)(long)Captured("AgTestAGD", "MSI")["send_queue_kb"], primary.SendQueueKb);
        Assert.Null(primary.LagSeconds);                                                  // A6: NULL as sent, never 0
        Assert.True(primary.Drawn);
        Assert.False(primary.SeenFromSecondary);
        Assert.False(primary.MayColour);                                                  // A11: the local replica is never coloured
        var member = t.Replicas.Single(r => r.AgName == "AgTestDAG" && r.ReplicaName == "AgTestAGD");
        Assert.True(member.IsDistributed);
        Assert.Equal("SECONDARY", member.Role);
        Assert.Equal((string)Captured("AgTestDAG", "AgTestAGD")["connected_state_desc"], member.ConnectedState);
        Assert.Null(member.Databases);                                                    // A4: state row, no database row
        Assert.Null(member.SendQueueKb);
        Assert.True(member.Drawn);
        Assert.True(member.SeenFromSecondary);
        Assert.False(member.MayColour);
        var far = t.Replicas.Single(r => r.AgName == "AgTestDAG" && r.ReplicaName == "AgTestAG1");
        Assert.Null(far.IsLocal);                                                         // no state row
        Assert.False(far.Drawn);                                                          // A5: from a secondary, only the local replica
        Assert.True(far.SeenFromSecondary);
    }

    [Fact]
    public void A11_a_remote_replica_seen_from_the_primary_may_be_coloured()
    {
        var local = B("dot", 1).TileRead!.Ag.Single(r => r.AgName == "AgTestAGD");
        var remote = local with { ReplicaName = "OTHER", IsLocal = false, Role = "SECONDARY" };
        var flagged = LiveTileMath.Replicas(new[] { local, remote });
        Assert.True(flagged.Single(r => r.ReplicaName == "OTHER").MayColour);
        Assert.True(flagged.All(r => r.Drawn));
        Assert.False(flagged.Single(r => r.ReplicaName == "MSI").MayColour);
    }

    [Fact]
    public void A1_A2_hadr_off_and_zero_rows_carry_no_replicas_and_their_own_statuses()
    {
        var off = Step(LiveTileState.Empty, B("new2022", 1)).T!;                         // real: HADR off
        Assert.Equal(LiveTileReadStatus.Off, off.AgStatus);
        Assert.Empty(off.Replicas);
        var zero = Step(LiveTileState.Empty, Edit(B("dot", 1), x => x with { Ag = Array.Empty<LiveAgReplica>() })).T!;
        Assert.Equal(LiveTileReadStatus.Read, zero.AgStatus);
        Assert.Empty(zero.Replicas);
    }

    [Fact]
    public void PR_A10_hand_made_an_invisible_ag_catalog_maps_to_not_permitted_never_to_zero_rows()
    {
        // HAND-MADE (design ruling C2-M3): no instance here shows HADR on to a login without the permission trio, so this is
        // the `.` capture with ag_status set to 4 and set 6 emptied, the shape the AG block returns on that branch.
        var sets = LiveSampleFixtures.Copy(LiveSampleFixtures.Load("dot", 1));
        sets[0].Rows[0]["ag_status"] = 4;
        sets[5].Rows.Clear();
        var b = LiveSampleFixtures.Batch(sets);
        Assert.Equal(LiveTileReadStatus.NotPermitted, b.TileRead!.AgStatus);
        Assert.Equal(LiveTileReadStatus.NotPermitted, Step(LiveTileState.Empty, b).T!.AgStatus);
    }

    [Theory]
    [InlineData(0, LiveTileReadStatus.NotAsked)]
    [InlineData(1, LiveTileReadStatus.Read)]
    [InlineData(2, LiveTileReadStatus.Failed)]
    [InlineData(3, LiveTileReadStatus.Off)]
    [InlineData(4, LiveTileReadStatus.NotPermitted)]
    [InlineData(7, LiveTileReadStatus.Failed)]
    [InlineData(null, LiveTileReadStatus.NotAsked)]
    public void C3_M3_one_status_mapper_for_the_three_tile_reads(int? value, LiveTileReadStatus expected)
    {
        var t = new DataTable();
        t.Columns.Add("s", typeof(int));
        t.Rows.Add(value.HasValue ? value.Value : DBNull.Value);
        using var r = new DataTableReader(t);
        Assert.True(r.Read());
        Assert.Equal(expected, LiveSessionSampler.TileStatusOf(r, 0));
    }

    // ── The not-due shapes (C3-M1) and the mapper over every capture ──

    [Theory]
    [InlineData("new2022")]
    [InlineData("old2017")]
    public void C3_M1_capture_3_is_the_real_not_due_shape_and_NotDue_of_capture_1_matches_it(string server)
    {
        var three = LiveSampleFixtures.Load(server, 3).Sets;
        var b = LiveSampleFixtures.Batch(three);
        Assert.Equal(LiveTileReadStatus.NotAsked, b.TileRead!.IoStatus);
        Assert.Equal(LiveTileReadStatus.NotAsked, b.TileRead.AgStatus);
        Assert.Equal(LiveTileReadStatus.NotAsked, b.TileRead.VolStatus);
        Assert.Null(Step(LiveTileState.Empty, b).T);                                      // no io read: no Tiles
        var faked = LiveSampleFixtures.NotDue(LiveSampleFixtures.Copy(LiveSampleFixtures.Load(server, 1)));
        for (int i = 3; i <= 7; i++)   // step 4b: set 8, the chk reads, too
        {
            Assert.Equal(three[i].Rows.Count, faked[i].Rows.Count);
            Assert.Equal(three[i].Columns.Cast<DataColumn>().Select(c => c.ColumnName), faked[i].Columns.Cast<DataColumn>().Select(c => c.ColumnName));
        }
        foreach (var c in new[] { "ring_status", "io_status", "io_error", "ag_status", "ag_error", "vol_status", "vol_error", "dbs_skipped", "io_mode" })
            Assert.Equal(three[0].Rows[0][c], faked[0].Rows[0][c]);
    }

    // ── Small-build builder ruling SB3 (rows SR-i, SR-j, SR-k): a login without VIEW ANY DATABASE ──

    [Fact]
    public void SR_i_SR_j_the_io_form_follows_view_any_database_and_set_1_says_which()
    {
        // TRIPWIRE over the batch text (characters, not a T-SQL parse); the real shapes are the captures below.
        var lines = LiveSessionSampler.TickBatchSql.Split('\n').Select(l => l.Trim()).ToList();
        int ioIf = lines.IndexOf("IF @io_read IS NOT NULL");
        Assert.Equal("SET @io_mode = CASE WHEN HAS_PERMS_BY_NAME(NULL, NULL, N'VIEW ANY DATABASE') = 0 THEN 2 ELSE 1 END;", lines[ioIf + 2]);
        Assert.Equal("io_mode", LiveSessionSampler.ClockColumns[^1]);
        // SR-j: every sysadmin capture that read io used the loop; SR-i: the not-due captures say 0.
        foreach (var (server, n, mode) in new[] { ("new2022", 1, 1), ("new2022", 2, 1), ("new2022", 3, 0), ("old2017", 1, 1), ("old2017", 3, 0), ("dot", 1, 1) })
            Assert.Equal(mode, B(server, n).TileRead!.IoMode);
    }

    [Fact]
    public void SR_k_the_novad_capture_reads_every_databases_files_into_the_one_all_files_interval()
    {
        // REAL capture as sqlt_novad (no VIEW ANY DEFINITION, VIEW ANY DATABASE denied): the whole-server read (io_mode 2)
        // returns every database's files, not only master and tempdb (11 files from the loop before SB3), and D18's one
        // "all database files" interval counts every one of them.
        var b = B("new2022-novad", 1);
        var t = b.TileRead!;
        Assert.Equal(2, t.IoMode);
        Assert.Equal(LiveTileReadStatus.NotPermitted, t.VolStatus);
        Assert.True(t.Files.Select(f => f.DatabaseId).Distinct().Count() > 2, "the whole-server read reaches past master and tempdb");
        Assert.DoesNotContain(t.Files, f => f.DatabaseId >= 32761);                       // SR1: the internal databases left out
        var (s1, _) = Step(LiveTileState.Empty, b);
        var (_, t2) = Step(s1, Later(b, 10));
        var all = Assert.Single(t2!.Drives);
        Assert.True(all.AllFiles);
        Assert.Equal(t.Files.Count, all.FilesCounted);
    }

    // ── Small-stage gate ruling GR8: the blind table's rows (behaviours in the code at d3e87b1b; one test each) ──

    [Fact]
    public void G10_with_ms_ticks_null_the_interval_falls_back_to_the_server_clock()
    {
        var b = B("new2022", 1);
        var (s1, _) = Step(LiveTileState.Empty, b with { MsTicks = null });
        var later = Later(b, 12) with { MsTicks = null };
        var (_, t) = Step(s1, later);
        Assert.Equal(LiveTileInterval.Interval, t!.Interval);
        Assert.NotEmpty(t.Drives);
        Assert.All(t.Drives, d => Assert.Equal(12.0, d.Seconds, 3));
    }

    [Fact]
    public void G12_a_batch_that_did_not_ask_for_io_gives_no_tiles()
    {
        var (s1, _) = Step(LiveTileState.Empty, B("new2022", 1));
        var (s2, t) = Step(s1, B("new2022", 3));
        Assert.Null(t);
        Assert.Same(s1.Baselines, s2.Baselines);
    }

    [Fact]
    public void G26_G28_the_folder_key_text_gives_filestream_and_url_their_own_key_and_a_bare_name_its_whole_self()
    {
        // TRIPWIRE over the volume block's folder-key expression (characters). The expression was run on NEW2022 over
        // literal rows on 2026-11-25 (builder-rest notes, q/dirkey.log): FILESTREAM 5:65537 -> "#5:65537", an http URL ->
        // "#7:1", "nosep.mdf" -> "nosep.mdf", "/var/opt/mssql/data/a.mdf" -> "/var/opt/mssql/data".
        var vol = LiveSessionSampler.TickBatchSql.Split('\n').Single(l => l.Contains("dm_os_volume_stats", StringComparison.Ordinal));
        Assert.Contains("CASE WHEN m.type_desc = N''FILESTREAM'' OR m.physical_name LIKE N''http%'' THEN N''#'' + CONVERT(nvarchar(11), m.database_id) + N'':'' + CONVERT(nvarchar(11), m.file_id)", vol, StringComparison.Ordinal);
        Assert.Contains(@"ELSE LEFT(m.physical_name, LEN(m.physical_name) - CHARINDEX(N''\'', REVERSE(REPLACE(m.physical_name, N''/'', N''\'')))) END", vol, StringComparison.Ordinal);
    }

    [Fact]
    public void G34_a_volume_read_in_a_batch_with_no_io_read_updates_the_map_and_its_status_rides_the_next_tiles()
    {
        var b1 = B("new2022", 1);
        var noIo = Edit(B("new2022", 3), t => t with { VolStatus = LiveTileReadStatus.Failed, VolError = 1222 });
        var (s1, _) = Step(LiveTileState.Empty, b1);
        var (s2, none) = Step(s1, noIo);
        Assert.Null(none);                                                                // no io read: no Tiles
        Assert.Equal(LiveTileReadStatus.Failed, s2.VolStatus);
        Assert.Equal(1222, s2.VolError);
        var (_, t) = Step(s2, B("new2022", 2));
        Assert.Equal(LiveTileReadStatus.Failed, t!.VolStatus);                            // carried to the next io read's Tiles
        Assert.Equal(1222, t.VolError);
    }

    [Fact]
    public void G37_the_ag_set_is_read_only_with_the_io_read()
    {
        var text = LiveSessionSampler.TickBatchSql;
        int io = text.IndexOf("IF @io_read IS NOT NULL", StringComparison.Ordinal);
        int ag = text.IndexOf("INSERT @ag EXEC", StringComparison.Ordinal);
        int vol = text.IndexOf("IF @vol_read IS NOT NULL", StringComparison.Ordinal);
        Assert.True(io >= 0 && io < ag && ag < vol, "the AG read sits inside the io read's block");
        var notDue = B("new2022", 3).TileRead!;
        Assert.Empty(notDue.Ag);
        Assert.Equal(LiveTileReadStatus.NotAsked, notDue.AgStatus);
        Assert.Equal(3, B("dot", 1).TileRead!.Ag.Count);                                  // read with the io read (the `.` capture)
    }

    [Fact]
    public void G38_two_folders_on_one_volume_are_one_drive_merged_by_volume_id()
    {
        var b1 = B("new2022", 1);
        var folders = b1.TileRead!.Volumes.Where(v => v.Mapped == true).GroupBy(v => v.DirKey).Select(g => g.First()).ToList();
        Assert.True(folders.Count >= 2, "the NEW2022 capture holds two or more folders");
        Assert.Single(folders.Select(f => f.VolumeId).Distinct());
        var (s1, _) = Step(LiveTileState.Empty, b1);
        var (_, t) = Step(s1, B("new2022", 2));
        var drive = Assert.Single(t!.Drives);
        Assert.Equal(folders[0].VolumeId, drive.VolumeKey);
    }

    // ── C3-H2 (row P, PS): one resolver for every page state ──

    [Fact]
    public void P_PS_the_resolver_gives_the_newest_tiles_at_or_before_the_time_on_show_with_its_age()
    {
        var b1 = B("new2022", 1);
        var tiles = Step(LiveTileState.Empty, b1).T!;
        var basis = LiveSampleMath.Compose("x", B("new2022", 2), null, 2, DateTime.UtcNow);
        var t0 = new DateTime(2026, 11, 25, 0, 0, 0, DateTimeKind.Utc);
        var ring = new[]
        {
            basis with { ServerUtc = t0, Tiles = tiles },
            basis with { ServerUtc = t0.AddSeconds(2) },
            basis with { ServerUtc = t0.AddSeconds(12), Tiles = tiles with { IoEverySeconds = 11 } },
            basis with { ServerUtc = t0.AddSeconds(14) },
        };
        var live = LiveTileMath.At(ring, t0.AddSeconds(14));                              // PS2: live, 4 ticks in 5 carry no Tiles
        Assert.Same(ring[2], live.Sample);
        Assert.Equal(TimeSpan.FromSeconds(2), live.Age);
        var pinned = LiveTileMath.At(ring, t0.AddSeconds(5));                             // PS4, row P: pinned in the past
        Assert.Same(ring[0], pinned.Sample);
        Assert.Equal(TimeSpan.FromSeconds(5), pinned.Age);
        Assert.Null(LiveTileMath.At(ring, t0.AddSeconds(-1)).Sample);                     // PS5: none at or before
        Assert.Null(LiveTileMath.At(Array.Empty<LiveSample>(), t0).Sample);              // PS5: the ring was cleared
        Assert.Null(LiveTileMath.At(ring, null).Sample);                                  // PS1: nothing on show
    }
}
