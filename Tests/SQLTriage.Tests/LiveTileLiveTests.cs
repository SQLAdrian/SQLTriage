/* In the name of God, the Merciful, the Compassionate */

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Data.SqlClient;
using SQLTriage.Data;
using SQLTriage.Data.Models;
using SQLTriage.Data.Services;
using Xunit;

namespace SQLTriage.Tests;

/// <summary>
///
/// <para>INVOCATION: armed by <c>SQLTRIAGE_LIVE_SAMPLER</c> (= a scratch folder the log goes to), set only by a run that holds
/// its own claim on MSI\NEW2022 (meta tools/lanes/sql-instance.sh). Unarmed it SKIPS (<see cref="LiveFactAttribute"/>).</para>
///
/// <para>What it does: the PRODUCT's tick batch (SqlSessionSafety.DefaultPrefix + TickBatchSql, bound by BindTickParameters,
/// mapped by MapBatchAsync) is read four times; LiveTileMath turns the reads into intervals. Between reads: a scratch
/// database is written, taken OFFLINE and ONLINE (that interval counts its files restarted, D3), then read cold in a burst.
/// After each product read the harness reads sys.dm_io_virtual_file_stats(NULL, NULL) itself on the same connection, and the
/// burst interval's bytes read, reads and ms per read on the drive must match the harness's own deltas within 5% (every
/// file on this box is on C:\, the scout's premise, re-checked here: one drive). What it leaves behind: nothing (the scratch
/// database is dropped in finally). The default instance `.` is not touched.</para>
/// </summary>
public sealed class LiveTileLiveTests
{
    private const string Var = "SQLTRIAGE_LIVE_SAMPLER";
    private const string New2022 = @"lpc:MSI\NEW2022";

    private static string Cs(string db = "master") => new SqlConnectionStringBuilder
    {
        DataSource = New2022, IntegratedSecurity = true, TrustServerCertificate = true, InitialCatalog = db,
        ConnectTimeout = 15, ApplicationName = "LssTiles4a", Pooling = false,
    }.ConnectionString;

    private static async Task Exec(SqlConnection c, string sql)
    {
        await using var cmd = c.CreateCommand();
        cmd.CommandText = sql;
        cmd.CommandTimeout = 120;
        await cmd.ExecuteNonQueryAsync();
    }

    private sealed record Vfs(long Reads, long BytesRead, long StallReadMs);

    /// <summary>The harness's own read: every file of an ONLINE database below the internal ids, summed (the loop's set, SR1).</summary>
    private static async Task<Dictionary<(int, int), Vfs>> HarnessAsync(SqlConnection c)
    {
        await using var cmd = c.CreateCommand();
        cmd.CommandText = "SELECT v.database_id, v.file_id, v.num_of_reads, v.num_of_bytes_read, v.io_stall_read_ms FROM sys.dm_io_virtual_file_stats(NULL, NULL) AS v JOIN sys.databases AS b ON b.database_id = v.database_id WHERE b.state = 0 AND v.database_id < 32761;";
        var map = new Dictionary<(int, int), Vfs>();
        await using var r = await cmd.ExecuteReaderAsync();
        while (await r.ReadAsync())
            map[(Convert.ToInt32(r.GetValue(0), CultureInfo.InvariantCulture), Convert.ToInt32(r.GetValue(1), CultureInfo.InvariantCulture))] =
                new Vfs(Convert.ToInt64(r.GetValue(2), CultureInfo.InvariantCulture), Convert.ToInt64(r.GetValue(3), CultureInfo.InvariantCulture), Convert.ToInt64(r.GetValue(4), CultureInfo.InvariantCulture));
        return map;
    }

    private static async Task<LiveBatch> TickAsync(SqlConnection c, bool vol)
    {
        await using var cmd = c.CreateCommand();
        cmd.CommandText = SqlSessionSafety.DefaultPrefix + LiveSessionSampler.TickBatchSql;
        cmd.CommandTimeout = 30;
        LiveSessionSampler.BindTickParameters(cmd.Parameters, new LiveBatchAsk(null, true, vol, 0, LiveTileMath.VolCallsMax));
        await using var r = await cmd.ExecuteReaderAsync();
        return await LiveSessionSampler.MapBatchAsync(r, null, CancellationToken.None);
    }

    [LiveFact(Var)]
    public async Task Acceptance4_the_drive_tile_matches_the_harnesss_own_file_stats_within_5_percent()
    {
        var folder = LiveFactAttribute.RequireArmed(Var);
        Assert.False(folder.StartsWith(@"C:\SQLTriage-Service", StringComparison.OrdinalIgnoreCase), "refused: the live install's folder");
        Directory.CreateDirectory(folder);
        var log = Path.Combine(folder, "acceptance4-tiles.log");
        void L(string s) => File.AppendAllText(log, DateTime.Now.ToString("HH:mm:ss.fff", CultureInfo.InvariantCulture) + " " + s + Environment.NewLine);
        var db = "LssTiles4a_" + Guid.NewGuid().ToString("N")[..8];
        await using var setup = new SqlConnection(Cs());
        await setup.OpenAsync();
        await using var reader = new SqlConnection(Cs());
        await reader.OpenAsync();
        var ten = TimeSpan.FromSeconds(10);
        var state = LiveTileState.Empty;
        (LiveTileState, LiveTiles?) Step(LiveBatch b) => LiveTileMath.Next(state, b.TileRead, b.ServerUtc, b.MsTicks, 2, ten, ten);
        try
        {
            await Exec(setup, $"CREATE DATABASE [{db}];");
            await Exec(setup, $"ALTER DATABASE [{db}] SET RECOVERY SIMPLE; USE [{db}]; CREATE TABLE dbo.t (id int IDENTITY PRIMARY KEY, pad char(4000) NOT NULL DEFAULT 'x'); "
                + "INSERT dbo.t (pad) SELECT TOP (5000) 'x' FROM sys.all_columns AS a CROSS JOIN sys.all_columns AS b; CHECKPOINT; USE master;");
            var b0 = await TickAsync(reader, true);
            (state, _) = Step(b0);
            var drives = b0.TileRead!.Volumes.Where(v => v.Mapped == true).Select(v => v.VolumeId).Distinct().ToList();
            L($"read 0: io {b0.TileRead.IoStatus} files {b0.TileRead.Files.Count} vol {b0.TileRead.VolStatus} drives {drives.Count}");
            Assert.Single(drives);                                                          // the premise: one drive on this box

            await Exec(setup, $"ALTER DATABASE [{db}] SET OFFLINE WITH ROLLBACK IMMEDIATE; ALTER DATABASE [{db}] SET ONLINE;");
            var b1 = await TickAsync(reader, true);                                          // the restart interval (D3); the map learns the new files
            LiveTiles? t1;
            (state, t1) = Step(b1);
            L($"read 1 (after OFFLINE/ONLINE): interval {t1!.Interval} skipped {t1.Drives.Sum(d => d.FilesSkipped)} unmapped {t1.FilesUnmapped}");
            Assert.True(t1.Drives.Sum(d => d.FilesSkipped) >= 1, "the reopened database's files restarted their counters (D3)");

            var b2 = await TickAsync(reader, false);
            var h2 = await HarnessAsync(reader);
            (state, _) = Step(b2);
            await Exec(setup, $"USE [{db}]; SELECT COUNT_BIG(*) FROM dbo.t WITH (INDEX(1)) WHERE pad <> 'y'; USE master;");   // the cold burst (~20 MB)
            var b3 = await TickAsync(reader, false);
            var h3 = await HarnessAsync(reader);
            LiveTiles? t3;
            (state, t3) = Step(b3);
            Assert.Equal(LiveTileInterval.Interval, t3!.Interval);
            var drive = Assert.Single(t3.Drives);
            long reads = 0, bytes = 0, stall = 0;
            foreach (var (k, v) in h3)
                if (h2.TryGetValue(k, out var o) && v.Reads >= o.Reads) { reads += v.Reads - o.Reads; bytes += v.BytesRead - o.BytesRead; stall += v.StallReadMs - o.StallReadMs; }
            L($"burst interval {drive.Seconds:0.000} s: tile reads {drive.Reads} bytes {drive.BytesRead} stall {drive.StallReadMs}; harness reads {reads} bytes {bytes} stall {stall}");
            Assert.True(bytes > 4L * 1024 * 1024, $"the burst read cold pages ({bytes} bytes)");
            static bool Near(double a, double b) => Math.Abs(a - b) <= 0.05 * Math.Max(Math.Abs(a), Math.Abs(b));
            Assert.True(Near(drive.BytesRead, bytes), $"bytes read: tile {drive.BytesRead}, harness {bytes}");
            Assert.True(Near(drive.Reads, reads), $"reads: tile {drive.Reads}, harness {reads}");
            double tileMs = drive.Reads > 0 ? (double)drive.StallReadMs / drive.Reads : 0, harnessMs = reads > 0 ? (double)stall / reads : 0;
            Assert.True(Near(tileMs, harnessMs) || Math.Abs(tileMs - harnessMs) < 0.05, $"ms per read: tile {tileMs:0.000}, harness {harnessMs:0.000}");
        }
        finally
        {
            try { await Exec(setup, $"IF DB_ID(N'{db}') IS NOT NULL BEGIN ALTER DATABASE [{db}] SET SINGLE_USER WITH ROLLBACK IMMEDIATE; DROP DATABASE [{db}]; END"); }
            catch (Exception ex) { L("cleanup failed: " + ex.GetType().Name); }
            L($"cleanup: database {db} dropped");
        }
    }
}
