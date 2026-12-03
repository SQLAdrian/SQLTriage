/* In the name of God, the Merciful, the Compassionate */

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Data;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Logging;
using SQLTriage.Data;
using SQLTriage.Data.Models;

namespace SQLTriage.Data.Services;

/// <summary>
/// Live DMV queries powering the /disk-io page (F2). Per-server inventory of
/// physical files, drive volumes, and IO stats. Cumulative since-startup
/// counters from <c>sys.dm_io_virtual_file_stats</c> are misleading —
/// <see cref="GetSnapshotAsync"/> samples twice with a short gap and returns
/// the DELTA so the page reflects current pressure rather than month-old
/// totals.
///
/// Design memory: `project_disk_io_page`. Mirrors the CodeHotspots service
/// shape — pure DMV reads, no caching here (the sampler service handles
/// background sampling separately).
/// </summary>
public sealed class DiskIoService
{
    private readonly ILogger<DiskIoService>? _log;

    public DiskIoService(ILogger<DiskIoService>? log = null)
    {
        _log = log;
    }

    public sealed class FileRow
    {
        public int DatabaseId { get; set; }
        public int FileId { get; set; }
        public string DatabaseName { get; set; } = "";
        public string LogicalName { get; set; } = "";
        public string PhysicalPath { get; set; } = "";
        public string TypeDesc { get; set; } = "";          // ROWS / LOG / FILESTREAM
        public string DriveLetter { get; set; } = "";       // "C:", "D:", "F:" — or "" if not Windows-style
        public long SizeBytes { get; set; }                  // total file size
        public long DeltaReads { get; set; }                 // num_of_reads delta over the sample window
        public long DeltaWrites { get; set; }
        public long DeltaReadBytes { get; set; }
        public long DeltaWriteBytes { get; set; }
        public double AvgReadStallMs { get; set; }           // (delta io_stall_read_ms) / max(1, deltaReads)
        public double AvgWriteStallMs { get; set; }
        public double SampleWindowSeconds { get; set; }
        public double Iops => SampleWindowSeconds > 0 ? (DeltaReads + DeltaWrites) / SampleWindowSeconds : 0;
        public double MbPerSec => SampleWindowSeconds > 0
            ? (DeltaReadBytes + DeltaWriteBytes) / SampleWindowSeconds / 1024.0 / 1024.0
            : 0;
    }

    public sealed class DriveRow
    {
        public string DriveLetter { get; set; } = "";        // "C:"
        public string VolumeMountPoint { get; set; } = "";
        public long TotalBytes { get; set; }
        public long AvailableBytes { get; set; }
        public double PctUsed => TotalBytes > 0 ? (TotalBytes - AvailableBytes) * 100.0 / TotalBytes : 0;
    }

    public sealed class Snapshot
    {
        public DateTime SampledAt { get; set; }
        public double WindowSeconds { get; set; }
        public List<DriveRow> Drives { get; set; } = new();
        public List<FileRow> Files { get; set; } = new();
        /// <summary>How many files the inventory left out because they, or their database, are not ONLINE (gate A3,
        /// finding F4; data and log files only). The page shows <see cref="VolumeStatsSql.NotOnlineFilesNote"/> when it is above 0.</summary>
        public int NotOnlineFiles { get; set; }
    }

    /// <summary>
    /// Returns one current snapshot. Samples <c>dm_io_virtual_file_stats</c>
    /// twice with <paramref name="windowSeconds"/> between samples and emits
    /// per-file deltas. Drives + file inventory come from a single query
    /// joined to <c>sys.master_files</c> and
    /// <c>sys.dm_os_volume_stats</c>.
    /// </summary>
    public async Task<Snapshot> GetSnapshotAsync(
        ServerConnection conn, string server, double windowSeconds = 3.0, CancellationToken ct = default)
    {
        if (windowSeconds < 1) windowSeconds = 1;
        if (windowSeconds > 30) windowSeconds = 30;

        var sample1 = await SampleVfsAsync(conn, server, ct);
        await Task.Delay(TimeSpan.FromSeconds(windowSeconds), ct);
        var sample2 = await SampleVfsAsync(conn, server, ct);

        // Inventory query (drives + master_files) — cheap, run once after the wait
        var (notOnlineFiles, drives, inventory) = await GetInventoryAsync(conn, server, ct);

        // Stitch deltas onto the inventory rows through the shared LiveTileMath.Deltas helper
        ApplyVfsDeltas(inventory, sample1, sample2, windowSeconds);

        return new Snapshot
        {
            SampledAt = DateTime.UtcNow,
            WindowSeconds = windowSeconds,
            Drives = drives,
            Files = inventory,
            NotOnlineFiles = notOnlineFiles
        };
    }

    internal static void ApplyVfsDeltas(
        IReadOnlyList<FileRow> inventory,
        IReadOnlyList<LiveFileCounters> sample1,
        IReadOnlyList<LiveFileCounters> sample2,
        double windowSeconds)
    {
        var baselines = new Dictionary<(int, int), LiveFileCounters>(sample1.Count);
        foreach (var row in sample1)
            baselines[(row.DatabaseId, row.FileId)] = row;

        var deltaResult = LiveTileMath.Deltas(baselines, sample2, restartAll: false);
        var byFile = new Dictionary<(int, int), LiveFileDelta>(deltaResult.Deltas.Count);
        foreach (var d in deltaResult.Deltas)
            byFile[(d.DatabaseId, d.FileId)] = d;

        foreach (var inv in inventory)
        {
            if (!byFile.TryGetValue((inv.DatabaseId, inv.FileId), out var d))
                continue;
            inv.DeltaReads = d.Reads;
            inv.DeltaWrites = d.Writes;
            inv.DeltaReadBytes = d.BytesRead;
            inv.DeltaWriteBytes = d.BytesWritten;
            // Not gated at 20 I/Os like the latency ALERTS (INV-D2): this is a one-off display sample an operator starts,
            // it records no baseline sample and fires nothing. A zero here reads as "no I/O in the window".
            inv.AvgReadStallMs = d.Reads > 0 ? (double)d.StallReadMs / d.Reads : 0;
            inv.AvgWriteStallMs = d.Writes > 0 ? (double)d.StallWriteMs / d.Writes : 0;
            inv.SampleWindowSeconds = windowSeconds;
        }
    }

    private static async Task<List<LiveFileCounters>> SampleVfsAsync(
        ServerConnection conn, string server, CancellationToken ct)
    {
        const string sql = @"
SELECT
    vfs.database_id, vfs.file_id,
    vfs.num_of_reads, vfs.num_of_writes,
    vfs.num_of_bytes_read, vfs.num_of_bytes_written,
    vfs.io_stall_read_ms, vfs.io_stall_write_ms
FROM sys.dm_io_virtual_file_stats(NULL, NULL) vfs;";

        var rows = new List<LiveFileCounters>();
        await using var c = new SqlConnection(conn.GetConnectionString(server, "master"));
        await c.OpenAsync(ct);
        // Step 4a, 4.5 (lane live-timeline-tiles): the session prefix like every read (SessionSafetyCensusTests' debt entry deleted).
        await using var cmd = new SqlCommand(SqlSessionSafety.DefaultPrefix + sql, c) { CommandTimeout = 15 };
        await using var rdr = await cmd.ExecuteReaderAsync(ct);
        while (await rdr.ReadAsync(ct))
        {
            // dm_io_virtual_file_stats returns database_id + file_id as smallint, so GetInt32 throws: every id and counter
            // goes through the ONE integer reader (V8, SqlIntReader; the live sampler's mapper uses it too).
            rows.Add(new LiveFileCounters(
                SqlIntReader.Int32At(rdr, 0),
                SqlIntReader.Int32At(rdr, 1),
                SqlIntReader.Int64At(rdr, 2),
                SqlIntReader.Int64At(rdr, 3),
                SqlIntReader.Int64At(rdr, 4),
                SqlIntReader.Int64At(rdr, 5),
                SqlIntReader.Int64At(rdr, 6),
                SqlIntReader.Int64At(rdr, 7),
                null
            ));
        }
        return rows;
    }

    /// <summary>The ordinal of <see cref="VolumeStatsSql.NotOnlineFilesColumn"/> in the inventory statement (its last column).</summary>
    internal const int NotOnlineFilesOrdinal = 11;

    /// <summary>Gate A3, finding F4: the count of files the inventory left out because they are not ONLINE. It rides
    /// every row; a row without the column, or with NULL in it, reads as 0. Tests: A3FixSqlTests.</summary>
    internal static int NotOnlineFilesOf(IDataRecord row) =>
        row.FieldCount > NotOnlineFilesOrdinal && !row.IsDBNull(NotOnlineFilesOrdinal)
            ? Convert.ToInt32(row.GetValue(NotOnlineFilesOrdinal), System.Globalization.CultureInfo.InvariantCulture)
            : 0;

    private static async Task<(int notOnlineFiles, List<DriveRow> drives, List<FileRow> files)> GetInventoryAsync(
        ServerConnection conn, string server, CancellationToken ct)
    {
        // K9 (W4-01, W4-17): dm_os_volume_stats runs once per folder, from an ONLINE representative, with
        // VolumeStatsSql's own folder key (VolumeStatsPerFolderCensusTests, PhysicalNameSplitCensusTests). A file that is
        // not ONLINE, or whose database is not ONLINE, is left out by the status filter (d.is_online = 1,
        // VolumeStatsSql.OnlineFilter), whether or not a volume row exists for it (an EMERGENCY database has one: gate A3,
        // finding F6). Those files are COUNTED: the last column carries the count on every row and the page says it
        // (finding F4, A3FixSqlTests). An online file whose folder has no volume row is kept with NULL volume columns.
        // LEFT HASH JOIN vols (gate A3, finding F2; ruling A3-2-R2): the hint forces ONE build of vols. A plain LEFT JOIN
        // let SQL Server 2022 run vols again for every file row (about 7 s at 350 files). Same form as its twin,
        // DiskHeadroomReader.Sql. Pin: A2SitesD1Tests.K9_source_text_the_disk_io_inventory_composes_the_shared_folder_representatives.
        // INVARIANT (re-gate A3R-MUT-2): EVERY SQL text that joins per-file rows to vols carries the HASH hint, not
        // only these two. Guard: VolsHashJoinCensusTests.Every_text_that_joins_vols_carries_the_hash_hint (a tripwire
        // on the characters "JOIN vols" over every product SQL text; this statement is one of its two liveness controls).
        const string sql = @"
;WITH " + VolumeStatsSql.FolderRepresentativesCte + @"
SELECT
    mf.database_id, mf.file_id, DB_NAME(mf.database_id) AS db_name,
    mf.name AS logical_name, mf.physical_name, mf.type_desc, CAST(mf.size AS BIGINT) * 8 * 1024 AS size_bytes,
    vol.volume_mount_point, vol.total_bytes, vol.available_bytes,
    " + DatabaseLabel.ViewAnyDatabaseSql + @" AS vad,
    " + VolumeStatsSql.NotOnlineFilesCountExpr + @" AS " + VolumeStatsSql.NotOnlineFilesColumn + @"
FROM dirs AS d
INNER JOIN sys.master_files AS mf ON mf.database_id = d.database_id AND mf.file_id = d.file_id
LEFT HASH JOIN vols AS vol ON vol.dir_key = d.dir_key
WHERE mf.type IN (0, 1) AND d.is_online = 1  -- ROWS, LOG (skip FILESTREAM/FULLTEXT for v1)
ORDER BY DB_NAME(mf.database_id), mf.type_desc, mf.name;";

        var files = new List<FileRow>();
        var drives = new Dictionary<string, DriveRow>(StringComparer.OrdinalIgnoreCase);
        var notOnlineFiles = 0;

        await using var c = new SqlConnection(conn.GetConnectionString(server, "master"));
        await c.OpenAsync(ct);
        // Step 4a, 4.5: the session prefix like every read (SessionSafetyCensusTests' debt entry deleted).
        await using var cmd = new SqlCommand(SqlSessionSafety.DefaultPrefix + sql, c) { CommandTimeout = 15 };
        await using var rdr = await cmd.ExecuteReaderAsync(ct);
        while (await rdr.ReadAsync(ct))
        {
            var physical = rdr.IsDBNull(4) ? "" : rdr.GetString(4);
            var driveLetter = ExtractDriveLetter(physical);
            var mount = rdr.IsDBNull(7) ? "" : rdr.GetString(7);
            var totalBytes = rdr.IsDBNull(8) ? 0 : Convert.ToInt64(rdr.GetValue(8));
            var availBytes = rdr.IsDBNull(9) ? 0 : Convert.ToInt64(rdr.GetValue(9));
            notOnlineFiles = NotOnlineFilesOf(rdr);

            files.Add(new FileRow
            {
                // one integer reader all the same (V8, SqlIntReader), whatever width the server sends.
                DatabaseId = SqlIntReader.Int32At(rdr, 0),
                FileId = SqlIntReader.Int32At(rdr, 1),
                // ONE label rule (DatabaseLabel; guards DatabaseLabelTests, UnknownDatabaseLabelIlCensusTests).
                DatabaseName = DatabaseLabel.For(Convert.ToInt32(rdr.GetValue(0)), rdr.IsDBNull(2) ? null : rdr.GetString(2),
                    !rdr.IsDBNull(10) && Convert.ToInt32(rdr.GetValue(10)) == 1),
                LogicalName = rdr.IsDBNull(3) ? "" : rdr.GetString(3),
                PhysicalPath = physical,
                TypeDesc = rdr.IsDBNull(5) ? "" : rdr.GetString(5),
                DriveLetter = driveLetter,
                SizeBytes = rdr.IsDBNull(6) ? 0 : Convert.ToInt64(rdr.GetValue(6))
            });

            // Cache the drive once per distinct mount point
            var driveKey = string.IsNullOrEmpty(driveLetter) ? (mount ?? "?") : driveLetter;
            if (!string.IsNullOrEmpty(driveKey) && !drives.ContainsKey(driveKey))
            {
                drives[driveKey] = new DriveRow
                {
                    DriveLetter = driveLetter,
                    VolumeMountPoint = mount ?? "",
                    TotalBytes = totalBytes,
                    AvailableBytes = availBytes
                };
            }
        }

        return (notOnlineFiles, drives.Values.OrderBy(d => d.DriveLetter).ToList(), files);
    }

    /// <summary>Best-effort drive-letter extraction. "C:\Data\foo.mdf" → "C:".
    /// Returns empty string for UNC paths, mount-only paths, or anything we can't parse.</summary>
    private static string ExtractDriveLetter(string physicalPath)
    {
        if (string.IsNullOrEmpty(physicalPath) || physicalPath.Length < 2) return "";
        if (physicalPath[1] == ':' && char.IsLetter(physicalPath[0]))
            return char.ToUpperInvariant(physicalPath[0]) + ":";
        return "";
    }
}
