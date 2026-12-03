/* In the name of God, the Merciful, the Compassionate */

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Logging.Abstractions;
using SQLTriage.Components.Shared;
using SQLTriage.Data.Models;
using SQLTriage.Data.Services;
using Xunit;
using LiveTiles = SQLTriage.Data.Models.LiveTiles;   // the record, not the component of the same name (Components/Shared/LiveTiles.razor)

namespace SQLTriage.Tests;

/// <summary>
/// Step 4a (lane live-timeline-tiles, the rest: meta evidence/live-sessions-timeline-2026-11-19/BRIEF-step4a-live-timeline-tiles.md
/// sections 4.3 and 4.4 with its critic and small-build rulings). The tiles' samples come from the REAL captures through the
/// product's mapper and LiveTileMath (LiveSampleFixtures); a row that needs a value the captures do not hold edits ONE value of
/// a real result (named "edited" in the test), as LiveTileMathTests does.
/// </summary>
internal static class LiveTileSamples
{
    internal static readonly DateTime T0 = new(2026, 11, 25, 0, 0, 0, DateTimeKind.Utc);

    /// <summary>NEW2022 -1 then -2 through LiveTileMath: a real interval with one drive.</summary>
    internal static LiveTiles Drives()
    {
        var b1 = LiveSampleFixtures.Batch("new2022", 1);
        var b2 = LiveSampleFixtures.Batch("new2022", 2);
        var ten = TimeSpan.FromSeconds(10);
        var (s1, _) = LiveTileMath.Next(LiveTileState.Empty, b1.TileRead, b1.ServerUtc, b1.MsTicks, 2, ten, ten);
        return LiveTileMath.Next(s1, b2.TileRead, b2.ServerUtc, b2.MsTicks, 2, ten, ten).Tiles!;
    }

    /// <summary>The `.` capture's first read: the AG rows with their flags (AgTestAGD/MSI primary; AgTestDAG seen from its secondary).</summary>
    internal static LiveTiles Ag()
    {
        var b = LiveSampleFixtures.Batch("dot", 1);
        var ten = TimeSpan.FromSeconds(10);
        return LiveTileMath.Next(LiveTileState.Empty, b.TileRead, b.ServerUtc, b.MsTicks, 2, ten, ten).Tiles!;
    }

    /// <summary>
    /// Fix 2, rest gate row SR-o: the sqlt_plain shape (PROVED live on NEW2022, gate q/run3.log and fsx/live-shape.log read 2):
    /// VIEW ANY DATABASE without VIEW SERVER STATE, so every per-database file-stats call fails: io Read, no file,
    /// dbs_skipped 18, vol_status 4. NEW2022 -1 then -2 through LiveTileMath, edited to that shape (the second read is the Interval).
    /// </summary>
    internal static LiveTiles AllSkipped() => AllSkippedRun().Tiles;

    /// <summary>AllSkipped with the tile state it leaves (no baseline kept), for fix 3 row R5: the read after it.</summary>
    internal static (LiveTileState State, LiveTiles Tiles) AllSkippedRun()
    {
        static LiveTileBatch Plain(LiveTileBatch x) => x with { VolStatus = LiveTileReadStatus.NotPermitted, VolError = null,
            Volumes = Array.Empty<LiveVolRow>(), Files = Array.Empty<LiveFileCounters>(), DbsSkipped = 18 };
        var b1 = LiveSampleFixtures.Batch("new2022", 1);
        var b2 = LiveSampleFixtures.Batch("new2022", 2);
        var ten = TimeSpan.FromSeconds(10);
        var (s1, _) = LiveTileMath.Next(LiveTileState.Empty, Plain(b1.TileRead!), b1.ServerUtc, b1.MsTicks, 2, ten, ten);
        var (s2, k2) = LiveTileMath.Next(s1, Plain(b2.TileRead!), b2.ServerUtc, b2.MsTicks, 2, ten, ten);
        return (s2, k2!);
    }

    /// <summary>
    /// Fix 2, rest gate row D3b (the gate's fsx/shapes.log R1): three io reads of NEW2022 (-1, -2, then -2's files again 12 s
    /// later on ms_ticks) with sqlserver_start_time moved before the third: SQL Server restarted inside the gap rule (edited:
    /// the start ticks, and every counter lowered as a restart leaves them). The third interval counts no file and skips
    /// every one. <paramref name="allFiles"/>: the same under vol_status 4, the one all-files interval (D16b, D18).
    /// </summary>
    internal static LiveTiles[] NothingCounted(bool allFiles = false)
    {
        LiveTileBatch Vol(LiveTileBatch x) => allFiles
            ? x with { VolStatus = LiveTileReadStatus.NotPermitted, VolError = null, Volumes = Array.Empty<LiveVolRow>() } : x;
        var b1 = LiveSampleFixtures.Batch("new2022", 1);
        var b2 = LiveSampleFixtures.Batch("new2022", 2);
        var r2 = b2.TileRead!;
        var r3 = r2 with
        {
            VolStatus = LiveTileReadStatus.NotAsked, VolError = null, Volumes = Array.Empty<LiveVolRow>(), StartTicks = r2.StartTicks + 1,
            Files = r2.Files.Select(f => f with { Reads = f.Reads / 1000, Writes = f.Writes / 1000, BytesRead = f.BytesRead / 1000,
                BytesWritten = f.BytesWritten / 1000, StallReadMs = f.StallReadMs / 1000, StallWriteMs = f.StallWriteMs / 1000 }).ToArray(),
        };
        var ten = TimeSpan.FromSeconds(10);
        var (s1, k1) = LiveTileMath.Next(LiveTileState.Empty, Vol(b1.TileRead!), b1.ServerUtc, b1.MsTicks, 2, ten, ten);
        var (s2, k2) = LiveTileMath.Next(s1, Vol(r2), b2.ServerUtc, b2.MsTicks, 2, ten, ten);
        var (_, k3) = LiveTileMath.Next(s2, Vol(r3), b2.ServerUtc.AddSeconds(12), b2.MsTicks + 12_000, 2, ten, ten);
        return new[] { k1!, k2!, k3! };
    }

    private static readonly LiveSample Basis = LiveSampleMath.Compose("MSI\\NEW2022", LiveSampleFixtures.Batch("new2022", 2), null, 2, DateTime.UtcNow);

    /// <summary>A Data sample at <paramref name="seconds"/> past T0 (server local 13 h ahead), carrying <paramref name="tiles"/> or none.</summary>
    internal static LiveSample At(double seconds, LiveTiles? tiles, int tick = 2) =>
        Basis with { ServerUtc = T0.AddSeconds(seconds), ServerLocal = T0.AddSeconds(seconds).AddHours(13), TickSeconds = tick, Tiles = tiles };

    /// <summary>A ring at the 2 s dial over <paramref name="seconds"/>, Tiles every 12 s (the 10 s cadence plus a tick).</summary>
    internal static LiveSample[] Ring(LiveTiles tiles, int seconds = 120) =>
        Enumerable.Range(0, seconds / 2 + 1).Select(i => At(2 * i, (2 * i) % 12 == 0 ? tiles : null)).ToArray();

    internal static LiveTileAlert Alert(string id, double? warning, double? critical, string op = "greater_than", bool enabled = true) =>
        new(id, id, enabled, warning, critical, op);

    /// <summary>The shipped defaults of the five alerts (Config/alert-definitions.json), as LiveTileRules.From reads them.</summary>
    internal static LiveTileRules Defaults() => new(true, false, Alert("disk_latency_read", 30, 50), Alert("disk_latency_write", 30, 50),
        Alert("disk_space_low", 5120, 2048, "less_than"), Alert("ag_sync_behind", 100, 500), Alert("ag_redo_queue", 100, 500));

    internal static string RepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir != null && !File.Exists(Path.Combine(dir.FullName, "SQLTriage.csproj"))) dir = dir.Parent;
        return dir?.FullName ?? throw new InvalidOperationException("repo root not found");
    }
}

public sealed class LiveTileLayoutTests
{
    private static LiveDriveInterval OneDrive(LiveTiles t) => Assert.Single(t.Drives);

    private static LiveTileStrip Strip(LiveTiles tiles, LiveTileRules? rules = null) =>
        LiveTileLayout.Build(new[] { LiveTileSamples.At(0, tiles) }, LiveTileSamples.T0, rules ?? LiveTileSamples.Defaults());

    // ── PR-V2 (D15, A8) and PR-V2-all (C3-M2): every (read, status) cell has its own text ──

    [Fact]
    public void PR_V2_a_failed_read_says_could_not_read_never_no_drives()
    {
        var t = LiveTileSamples.Drives();
        var failed = Strip(t with { IoStatus = LiveTileReadStatus.Failed, IoError = 1222, Interval = LiveTileInterval.NotRead, Drives = Array.Empty<LiveDriveInterval>(),
            AgStatus = LiveTileReadStatus.Failed, AgError = 229 });
        Assert.Contains("Could not read drives (error 1222).", failed.Notes);
        Assert.Contains("Could not read availability groups (error 229, permission).", failed.Notes);
        Assert.DoesNotContain(LiveTileLayout.DrivesZeroRows, failed.Notes);
        Assert.Empty(failed.Drives);
        // The read worked and no drive holds a file: the zero-rows text, a different state (edited: no drives, a real Read).
        var zero = Strip(t with { Drives = Array.Empty<LiveDriveInterval>(), FilesUnmapped = 0, FilesNoVolume = 0 });
        Assert.Contains(LiveTileLayout.DrivesZeroRows, zero.Notes);
    }

    private static IEnumerable<object[]> Cells() =>
        from read in Enum.GetValues<LiveTileRead>()
        from status in Enum.GetValues<LiveTileReadStatus>()
        from zero in status == LiveTileReadStatus.Read ? new[] { false, true } : new[] { false }
        select new object[] { read, status, zero };

    [Fact]
    public void PR_V2_all_every_read_and_status_has_its_own_text_and_only_ag_off_and_ag_zero_rows_draw_nothing()
    {
        var texts = Cells().Select(c => (Read: (LiveTileRead)c[0], Status: (LiveTileReadStatus)c[1], Zero: (bool)c[2],
            Text: LiveTileLayout.StatusText((LiveTileRead)c[0], (LiveTileReadStatus)c[1], (bool)c[2], 1222))).ToList();
        Assert.Equal(3 * 6, texts.Count);                                                  // 3 reads x (5 statuses + Read with zero rows)
        foreach (var x in texts)
        {
            bool nothing = x.Status == LiveTileReadStatus.Read && !x.Zero
                || x.Read == LiveTileRead.Ag && (x.Status == LiveTileReadStatus.Off || x.Status == LiveTileReadStatus.Read);
            Assert.True(nothing == (x.Text.Length == 0), $"{x.Read} {x.Status} zero={x.Zero}: '{x.Text}'");
        }
        var shown = texts.Where(x => x.Text.Length > 0).Select(x => x.Text).ToList();
        Assert.Equal(shown.Count, shown.Distinct(StringComparer.Ordinal).Count());          // two cells never share a text
    }

    // ── PR-V3 (D9) and PR-A6: an absence is stated, never drawn as 0 ──

    [Fact]
    public void PR_V3_no_reads_shows_no_reads_never_0_ms()
    {
        var t = LiveTileSamples.Drives();
        var d = OneDrive(t) with { Reads = 0, StallReadMs = 0, Writes = 0, StallWriteMs = 0 };   // edited: an interval with no IO (D9)
        var tile = Assert.Single(Strip(t with { Drives = new[] { d } }).Drives);
        Assert.Equal("no reads", tile.ReadLatency);
        Assert.Equal("0 writes", tile.WriteLatency);                                       // fix 1: "no writes" is a footprint phrase (FootprintClaimCensusTests)
        var busy = Assert.Single(Strip(t with { Drives = new[] { d with { Reads = 4, StallReadMs = 10 } } }).Drives);
        Assert.Equal("2.5 ms per read", busy.ReadLatency);
    }

    [Fact]
    public void PR_A6_a_null_lag_shows_not_reported_never_0()
    {
        var t = LiveTileSamples.Ag();
        var strip = Strip(t);
        var primary = strip.Replicas.Single(r => r.Title == "AgTestAGD / MSI");
        Assert.Equal("seconds behind not reported", primary.Lag);                         // the real `.` row: no secondary, lag NULL
        var lagged = t.Replicas.Select(r => r.AgName == "AgTestAGD" ? r with { LagSeconds = 0 } : r).ToArray();   // edited: a reported 0
        Assert.Equal("0 s behind", Strip(t with { Replicas = lagged }).Replicas.Single(r => r.Title == "AgTestAGD / MSI").Lag);
    }

    [Fact]
    public void A4_A5_A9_the_dot_capture_draws_the_primary_and_the_distributed_ag_seen_from_its_secondary()
    {
        var strip = Strip(LiveTileSamples.Ag());
        Assert.Equal(new[] { "AgTestAGD / MSI", "AgTestDAG / AgTestAGD" }, strip.Replicas.Select(r => r.Title).OrderBy(x => x, StringComparer.Ordinal));
        var dag = strip.Replicas.Single(r => r.Title == "AgTestDAG / AgTestAGD");
        Assert.Equal("distributed AG", dag.Kind);
        Assert.Equal(LiveTileLayout.SeenFromSecondary, dag.Note);
        Assert.Equal("send queue " + LiveTileLayout.NotReported, dag.SendQueue);           // A4: a state row, no database row
        Assert.All(strip.Replicas, r => Assert.Equal("live-tile live-tile-ok", r.TileClass));   // A11: local replicas never coloured
        Assert.Contains(LiveTileLayout.NotePrimaryOnly, strip.Footnotes);
    }

    // ── PR-T1 (D5, H8, C2-M4, C3-H3): colours read the effective thresholds through the one comparator ──

    [Fact]
    public void PR_T1_the_drive_colour_reads_the_effective_threshold_of_the_alert_store()
    {
        var src = Path.Combine(LiveTileSamples.RepoRoot(), "Config", "alert-definitions.json");
        var dir = Path.Combine(Path.GetTempPath(), "sqlt-tiles-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            var file = Path.Combine(dir, "alert-definitions.json");
            File.Copy(src, file);
            var store = new AlertDefinitionService(NullLogger<AlertDefinitionService>.Instance, file);
            var before = File.ReadAllBytes(file);
            var rules = LiveTileRules.From(store.GetAlert, store.IsStoreDamaged, false);
            Assert.Equal(before, File.ReadAllBytes(file));                                  // reading the rules writes nothing
            Assert.True(rules.Loaded);
            Assert.Equal(30.0, rules.LatencyRead!.Warning!.Value);
            var t = LiveTileSamples.Drives();
            var d = OneDrive(t);
            string Class(double worst, LiveTileRules r) => Assert.Single(Strip(t with { Drives = new[] { d with { WorstReadMs = worst } } }, r).Drives).TileClass;
            Assert.Equal("live-tile live-tile-ok", Class(29, rules));
            Assert.Equal("live-tile live-tile-ok", Class(30, rules));                       // C3-H3: strict, as the evaluator (equal is not over)
            Assert.Equal("live-tile live-tile-warning", Class(31, rules));
            Assert.Equal("live-tile live-tile-critical", Class(51, rules));
            // The user's own threshold (the store's edit path): warning 0 turns a 1 ms worst file amber.
            store.GetAlert("disk_latency_read")!.Thresholds.Warning = 0;
            var edited = LiveTileRules.From(store.GetAlert, store.IsStoreDamaged, false);
            Assert.Equal("live-tile live-tile-warning", Class(1, edited));
            Assert.Equal("live-tile live-tile-ok", Class(1, rules));
        }
        finally { Directory.Delete(dir, true); }
    }

    [Fact]
    public void T1_T2_T3_an_alert_off_a_null_threshold_or_thresholds_not_loaded_colour_nothing_and_say_so()
    {
        var t = LiveTileSamples.Drives();
        var d = OneDrive(t) with { WorstReadMs = 99 };
        var tiles = t with { Drives = new[] { d } };
        var off = LiveTileSamples.Defaults() with { LatencyRead = LiveTileSamples.Alert("disk_latency_read", 30, 50, enabled: false) };
        var s1 = Strip(tiles, off);
        Assert.Equal("live-tile live-tile-ok", Assert.Single(s1.Drives).TileClass);        // T1
        Assert.Contains("disk_latency_read is off: its measure is not coloured.", s1.Notes);
        var noWarning = LiveTileSamples.Defaults() with { LatencyRead = LiveTileSamples.Alert("disk_latency_read", null, 500) };
        Assert.Equal("live-tile live-tile-ok", Assert.Single(Strip(tiles, noWarning).Drives).TileClass);   // T2: no amber
        var noCritical = LiveTileSamples.Defaults() with { LatencyRead = LiveTileSamples.Alert("disk_latency_read", 30, null) };
        Assert.Equal("live-tile live-tile-warning", Assert.Single(Strip(tiles, noCritical).Drives).TileClass);   // T2: no red
        var damaged = LiveTileRules.From(_ => throw new InvalidOperationException("a damaged store is not read"), true, false);
        var s3 = Strip(tiles, damaged);                                                    // T3
        Assert.Equal("live-tile live-tile-ok", Assert.Single(s3.Drives).TileClass);
        Assert.Contains(LiveTileLayout.ThresholdsNotLoaded, s3.Notes);
        var missing = LiveTileRules.From(id => id == "disk_latency_read" ? null : new AlertDefinition { Id = id, Name = id, Thresholds = new AlertThresholds { Warning = 1, Critical = 2 } }, false, false);
        Assert.False(missing.Loaded);
        Assert.Null(missing.LatencyRead);
        Assert.Contains(LiveTileLayout.ThresholdsNotLoaded, Strip(tiles, missing).Notes);
        var learned = LiveTileRules.From(id => new AlertDefinition { Id = id, Name = id }, false, true);
        Assert.Contains(LiveTileLayout.NoteLearned, Strip(tiles, learned).Footnotes);    // C2-M4
        Assert.DoesNotContain(LiveTileLayout.NoteLearned, Strip(tiles).Footnotes);
    }

    [Fact]
    public void C3_H3_the_free_space_colour_follows_the_alerts_operator()
    {
        var t = LiveTileSamples.Drives();
        var d = OneDrive(t);
        var tiles = t with { Drives = new[] { d with { TotalBytes = 100L * 1024 * 1048576, AvailableBytes = 10_000L * 1048576 } } };   // edited: 10,000 MB free
        Assert.Equal("live-tile-free-ok", Assert.Single(Strip(tiles).Drives).FreeClass);  // less_than 5,120: not low
        var flipped = LiveTileSamples.Defaults() with { SpaceLow = LiveTileSamples.Alert("disk_space_low", 5120, 2048, "greater_than") };
        Assert.Equal("live-tile-free-critical", Assert.Single(Strip(tiles, flipped).Drives).FreeClass);
        var low = t with { Drives = new[] { d with { TotalBytes = 100L * 1024 * 1048576, AvailableBytes = 3000L * 1048576 } } };
        Assert.Equal("live-tile-free-warning", Assert.Single(Strip(low).Drives).FreeClass);
        Assert.Equal("3", Assert.Single(Strip(low).Drives).FreeWidth);
    }

    [Fact]
    public void D22_no_file_over_the_minimum_gives_no_colour_and_no_worst_text()
    {
        var t = LiveTileSamples.Drives();
        var d = OneDrive(t) with { Reads = 10, StallReadMs = 900, WorstReadMs = null, WorstWriteMs = null };   // edited: 90 ms a read, no file over the minimum
        var tile = Assert.Single(Strip(t with { Drives = new[] { d } }).Drives);
        Assert.Equal("live-tile live-tile-ok", tile.TileClass);
        Assert.Equal("", tile.Worst);
        Assert.Equal("90.0 ms per read", tile.ReadLatency);
        var worst = Assert.Single(Strip(t with { Drives = new[] { d with { WorstReadMs = 45 } } }).Drives);
        Assert.Equal("worst file 45.0 ms per read", worst.Worst);                         // C2-M5 (b): the file's figure beside the total
    }

    [Fact]
    public void A11_only_a_remote_replica_seen_from_the_primary_is_coloured_and_lag_never_is()
    {
        var t = LiveTileSamples.Ag();
        var big = t.Replicas.Select(r => r with { MaxDbRedoKb = 600 * 1024, MaxDbSendRedoKb = 600 * 1024, LagSeconds = 99999 }).ToArray();   // edited: huge queues
        Assert.All(Strip(t with { Replicas = big }).Replicas, r => Assert.Equal("live-tile live-tile-ok", r.TileClass));   // local rows: never
        var remote = big.Select(r => r.AgName == "AgTestAGD" ? r with { IsLocal = false, MayColour = true } : r).ToArray();   // edited: a remote replica seen from the primary
        var tile = Strip(t with { Replicas = remote }).Replicas.Single(r => r.Title == "AgTestAGD / MSI");
        Assert.Equal("live-tile live-tile-critical", tile.TileClass);
        var lagOnly = big.Select(r => r.AgName == "AgTestAGD" ? r with { IsLocal = false, MayColour = true, MaxDbRedoKb = 0, MaxDbSendRedoKb = 0 } : r).ToArray();
        Assert.Equal("live-tile live-tile-ok", Strip(t with { Replicas = lagOnly }).Replicas.Single(r => r.Title == "AgTestAGD / MSI").TileClass);
    }

    // ── PS1 to PS6 (C3-H2): one resolver for every page state ──

    [Fact]
    public void PR_PS_every_page_state_reads_the_newest_tiles_at_or_before_the_time_on_show()
    {
        var t = LiveTileSamples.Drives();
        var ring = LiveTileSamples.Ring(t);                                                // Tiles at 0, 12, ..., 120 s
        var live = LiveTileLayout.Build(ring, LiveTileSamples.T0.AddSeconds(118), LiveTileSamples.Defaults());   // PS2/PS3: newest Data at 118 s
        Assert.Equal("As of 13:01:48 server time", live.AsOf);                             // the Tiles of 108 s, not the sample on show
        Assert.Single(live.Drives);
        var pinned = LiveTileLayout.Build(ring, LiveTileSamples.T0.AddSeconds(30), LiveTileSamples.Defaults());   // PS4, row P
        Assert.Equal("As of 13:00:24 server time", pinned.AsOf);
        var cleared = LiveTileLayout.Build(Array.Empty<LiveSample>(), LiveTileSamples.T0, LiveTileSamples.Defaults());   // PS5
        Assert.Equal(LiveTileLayout.DrivesNotReadYet, cleared.Notes[0]);
        Assert.Empty(cleared.Drives);
        var none = LiveTileLayout.Build(ring.Select(s => s with { Tiles = null }).ToArray(), LiveTileSamples.T0.AddSeconds(60), LiveTileSamples.Defaults());
        Assert.Equal(LiveTileLayout.DrivesNotReadYet, none.Notes[0]);
        var old = LiveTileLayout.Build(ring.Take(2).Append(LiveTileSamples.At(200, null)).ToArray(), LiveTileSamples.T0.AddSeconds(200), LiveTileSamples.Defaults());   // PS6
        Assert.Equal("As of 13:00:00 server time (200 s old)", old.AsOf);
    }

    // ── D21, SR2/SB4, D16b, D18, D1/D10: the strip's other texts ──

    [Fact]
    public void D21_SR2_D16b_D18_the_strip_states_what_it_could_not_show()
    {
        var t = LiveTileSamples.Drives();
        var turn = Strip(t with { FoldersMapped = 8, FoldersTotal = 20, IoEverySeconds = 32 });
        Assert.Contains("Drives mapped in turn: 8 of 20 folders.", turn.Notes);
        Assert.Contains("Drives read every 34 s.", turn.Notes);                            // SB4: the cadence plus a tick
        Assert.DoesNotContain(Strip(t).Notes, n => n.StartsWith("Drives read every", StringComparison.Ordinal));
        var all = OneDrive(t) with { VolumeKey = "", MountPoint = null, VolumeName = null, AllFiles = true, TotalBytes = null, AvailableBytes = null };
        var d16b = Strip(t with { VolStatus = LiveTileReadStatus.Failed, VolError = 1222, Drives = new[] { all } });
        Assert.Contains("All database files are shown as one.", d16b.Notes);
        var d16bTile = Assert.Single(d16b.Drives);
        Assert.Equal("All database files", d16bTile.Title);
        Assert.False(d16bTile.FreeRead);
        Assert.Contains(LiveTileLayout.DriveMapNotPermitted, Strip(t with { VolStatus = LiveTileReadStatus.NotPermitted, Drives = new[] { all } }).Notes);   // D18
        Assert.Contains(LiveTileLayout.DrivesRestarted, Strip(t with { Interval = LiveTileInterval.Restarted, Drives = Array.Empty<LiveDriveInterval>() }).Notes);
        Assert.Contains(LiveTileLayout.DrivesNotReadYet, Strip(t with { Interval = LiveTileInterval.FirstRead, Drives = Array.Empty<LiveDriveInterval>() }).Notes);
        Assert.Contains("Could not read drives.", Strip(LiveTileSamples.AllSkipped()).Notes);   // SR-o (fix 2)
        var nothing = Assert.Single(Strip(LiveTileSamples.NothingCounted(true)[2]).Drives);    // D3b on the one all-files interval (fix 2)
        Assert.Equal(new[] { LiveTileLayout.ReadRateNotCounted, LiveTileLayout.WriteRateNotCounted, LiveTileLayout.ReadLatencyNotCounted, LiveTileLayout.WriteLatencyNotCounted },
            new[] { nothing.ReadRate, nothing.WriteRate, nothing.ReadLatency, nothing.WriteLatency });
    }

    // ── Fix 2 (rest gate rulings SR-o and D3b): a read that counted nothing says so, never "no drive" or 0 ──

    [Fact]
    public void SR_o_every_database_call_failed_says_could_not_read_drives_never_no_drive_holds_a_file()
    {
        var t = LiveTileSamples.AllSkipped();                                              // the producer's shape (gate fsx/live-shape.log, read 2)
        Assert.Equal(LiveTileInterval.Interval, t.Interval);
        Assert.Equal(LiveTileReadStatus.Read, t.IoStatus);
        Assert.Equal(LiveTileReadStatus.NotPermitted, t.VolStatus);
        Assert.Empty(t.Drives);
        Assert.Equal((0, 0, 18), (t.FilesUnmapped, t.FilesNoVolume, t.DbsSkipped));
        Assert.Equal("Could not read drives.", LiveTileLayout.StatusText(LiveTileRead.Drives, LiveTileReadStatus.Failed, false, null));
        var strip = Strip(t);
        Assert.Contains("Could not read drives.", strip.Notes);
        Assert.DoesNotContain(LiveTileLayout.DrivesZeroRows, strip.Notes);
        Assert.Contains("18 databases could not be read.", strip.Notes);
        Assert.Contains(LiveTileLayout.DriveMapNotPermitted, strip.Notes);
        // No database skipped and no file: the read worked and no drive holds a file, a different state (edited: dbs_skipped 0).
        var zero = Strip(t with { DbsSkipped = 0 });
        Assert.Contains(LiveTileLayout.DrivesZeroRows, zero.Notes);
        Assert.DoesNotContain("Could not read drives.", zero.Notes);
    }

    [Fact]
    public void D3b_a_drive_interval_that_counted_no_file_says_not_counted_and_gives_the_sparkline_no_point()
    {
        foreach (var allFiles in new[] { false, true })
        {
            var k = LiveTileSamples.NothingCounted(allFiles);
            Assert.Equal(new[] { LiveTileInterval.FirstRead, LiveTileInterval.Interval, LiveTileInterval.Interval }, k.Select(x => x.Interval));
            Assert.True(OneDrive(k[1]).FilesCounted > 0, "the second read counts files");
            var d = OneDrive(k[2]);
            Assert.Equal(allFiles, d.AllFiles);
            Assert.Equal(0, d.FilesCounted);
            Assert.True(d.FilesSkipped > 0, "every file restarted");
            Assert.True(d.Seconds > 0);
            var ring = new[] { LiveTileSamples.At(0, k[0]), LiveTileSamples.At(12, k[1]), LiveTileSamples.At(24, k[2]) };
            var tile = Assert.Single(LiveTileLayout.Build(ring, LiveTileSamples.T0.AddSeconds(24), LiveTileSamples.Defaults()).Drives);
            Assert.Equal(LiveTileLayout.ReadRateNotCounted, tile.ReadRate);                   // never "0.0 MB/s read"
            Assert.Equal(LiveTileLayout.WriteRateNotCounted, tile.WriteRate);
            Assert.Equal(LiveTileLayout.ReadLatencyNotCounted, tile.ReadLatency);             // never "no reads"
            Assert.Equal(LiveTileLayout.WriteLatencyNotCounted, tile.WriteLatency);           // never "0 writes"
            Assert.StartsWith("0 files; ", tile.Counted, StringComparison.Ordinal);            // the counted line stays as it is
            Assert.Contains("restarted (not counted)", tile.Counted, StringComparison.Ordinal);
            Assert.Equal("live-tile live-tile-ok", tile.TileClass);                            // nothing counted: no worst file, no colour
            Assert.Equal("", tile.Worst);
            // The sparkline: the third read gives no point, so the line breaks there; only the 12 s read is drawn (one point,
            // drawn as a dot) and the sample on show has no cursor dot.
            Assert.Empty(tile.Spark.Dots);
            var a = Assert.Single(tile.Spark.Lines, l => l.Class == "live-tile-spark-a");
            var p = a.Points.Split(' ');
            Assert.Equal(4, p.Length);
            Assert.Equal((p[0], p[1]), (p[2], p[3]));
        }
    }

    [Fact]
    public void D10_the_sparkline_breaks_after_three_io_periods_and_the_dot_sits_on_the_sample_on_show()
    {
        var t = LiveTileSamples.Drives();
        var ring = LiveTileSamples.Ring(t, 48).Concat(new[] { LiveTileSamples.At(120, t), LiveTileSamples.At(132, t) }).ToArray();   // 48 s to 120 s: a gap over 3 x 12 s
        var strip = LiveTileLayout.Build(ring, LiveTileSamples.T0.AddSeconds(132), LiveTileSamples.Defaults());
        var spark = Assert.Single(strip.Drives).Spark;
        Assert.Equal(2, spark.Lines.Count(l => l.Class == "live-tile-spark-a"));          // two runs: 0..48 s and 120..132 s
        Assert.Equal(2, spark.Dots.Count);
        var x = LiveTimeAxis.X(LiveTileSamples.T0.AddSeconds(132), LiveTimeAxis.Start(LiveTileSamples.T0.AddSeconds(132)), LiveTileLayout.SparkWidth);
        Assert.StartsWith(x.ToString("0.##", System.Globalization.CultureInfo.InvariantCulture) + " ", spark.Dots[0].Points, StringComparison.Ordinal);
    }

    // ── C3-M4: the alerts on the io, volume and HADR DMVs are ENUMERATED from the shipped file and each is classed ──

    [Fact]
    public void C3_M4_every_alert_on_these_dmvs_is_used_or_reasoned()
    {
        // STRUCTURE (the shipped JSON, parsed): every alert whose query reads dm_io_virtual_file_stats, dm_os_volume_stats or
        // d8e91212; ag_failover and ag_replica_unhealthy read dm_hadr_* too).
        var used = LiveTileRules.AlertIds.ToHashSet(StringComparer.Ordinal);
        var reasoned = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["io_stall_time"] = "combined read and write stall; the tile shows them apart",
            ["database_space_full"] = "file fullness, not drive free space",
            ["log_space_full"] = "file fullness, not drive free space",
            ["filegroup_space"] = "file fullness, not drive free space",
            ["ag_estimated_data_loss"] = "age of last_hardened_time, not secondary_lag_seconds: the lag stays uncoloured (footnote)",
            ["ag_query_slowdown_primary"] = "not shown on a tile",
            ["ag_failover"] = "a role change event, not a queue the tile draws",
            ["ag_replica_unhealthy"] = "health state: the tile shows synchronization health as words, uncoloured",
        };
        using var doc = JsonDocument.Parse(File.ReadAllText(Path.Combine(LiveTileSamples.RepoRoot(), "Config", "alert-definitions.json")));
        var onDmvs = doc.RootElement.GetProperty("alerts").EnumerateArray()
            .Where(a => a.TryGetProperty("query", out var q) && q.ValueKind == JsonValueKind.String
                        && Regex.IsMatch(q.GetString()!, "dm_io_virtual_file_stats|dm_os_volume_stats|dm_hadr_"))
            .Select(a => a.GetProperty("id").GetString()!).ToList();
        Assert.Equal(13, onDmvs.Count);
        foreach (var id in onDmvs) Assert.True(used.Contains(id) ^ reasoned.ContainsKey(id), id + " is not classed (used or reasoned)");
        Assert.All(used, id => Assert.Contains(id, onDmvs));
        Assert.All(reasoned.Keys, id => Assert.Contains(id, onDmvs));
        Assert.Contains(LiveTileLayout.NoteLag, Strip(LiveTileSamples.Ag()).Footnotes);
    }
}
