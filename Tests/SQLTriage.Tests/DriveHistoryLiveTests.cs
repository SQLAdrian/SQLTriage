/* In the name of God, the Merciful, the Compassionate */

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging.Abstractions;
using SQLTriage.Data;
using SQLTriage.Data.Models;
using SQLTriage.Data.Services;
using Xunit;
using Xunit.Abstractions;

namespace SQLTriage.Tests;

/// <summary>
/// MSI\NEW2022, in <see cref="ResourceHistoryLiveTests"/>' pattern.
///
/// <para>INVOCATION: armed by <c>SQLTRIAGE_DRIVE_HISTORY_LIVE</c> = a scratch folder (the log and the scratch store go
/// there), set only by a run that holds its own claim on the instance (meta tools/lanes/sql-instance.sh). Unarmed it SKIPS
/// (<see cref="LiveFactAttribute"/>; census LiveHarnessArmingIlCensusTests). The instance is reached over shared memory with
/// Windows auth, database master; nothing is written to it and nothing is created on it.</para>
///
/// <para>TWO drive reads 60 s apart through the collector's own <c>CollectDriveAsync</c> (the real batch, the real store
/// write): the first writes baselines and the folder-to-volume map and NO raw row (row S1); the second writes exactly one
/// raw row per volume that holds a mapped file, each covering about 60 s on the server's ms_ticks (rows S2, S9), and the
/// hourly and daily rows equal the raw rows' sums.</para>
/// </summary>
public sealed class DriveHistoryLiveTests : IDisposable
{
    private const string Var = "SQLTRIAGE_DRIVE_HISTORY_LIVE";
    private readonly ITestOutputHelper _out;
    private readonly List<IDisposable> _owned = new();
    private string _logPath = "";

    public DriveHistoryLiveTests(ITestOutputHelper output) => _out = output;

    public void Dispose()
    {
        foreach (var o in _owned) { try { o.Dispose(); } catch { /* best effort */ } }
        SqliteConnection.ClearAllPools();
    }

    private void L(string s)
    {
        _out.WriteLine(s);
        if (_logPath.Length > 0) File.AppendAllText(_logPath, s + Environment.NewLine);
    }

    private static List<string> Rows(string db, string sql, string server)
    {
        using var c = SqliteCipherHelper.OpenEncrypted($"Data Source={db};Mode=ReadWriteCreate;Cache=Shared");
        using var cmd = c.CreateCommand();
        cmd.CommandText = sql;
        cmd.Parameters.AddWithValue("@s", server);
        var rows = new List<string>();
        using var r = cmd.ExecuteReader();
        while (r.Read())
            rows.Add(string.Join("|", Enumerable.Range(0, r.FieldCount).Select(k => r.IsDBNull(k) ? "NULL" : Convert.ToString(r.GetValue(k), CultureInfo.InvariantCulture))));
        return rows;
    }

    [LiveFact(Var)]
    public async Task New2022_two_reads_60_s_apart_the_first_writes_baselines_and_the_second_one_row_per_volume()
    {
        const string server = @"lpc:MSI\NEW2022";
        var folder = LiveFactAttribute.RequireArmed(Var);
        Assert.False(folder.StartsWith(@"C:\SQLTriage-Service", StringComparison.OrdinalIgnoreCase), "refused: the live install's folder");
        Directory.CreateDirectory(folder);
        _logPath = Path.Combine(folder, "drive-history-live-NEW2022.txt");
        var db = Path.Combine(folder, $"governance-history-NEW2022-{DateTime.UtcNow:yyyyMMddHHmmss}.db");
        L($"=== {server} {DateTime.UtcNow:o} store {db}");

        var store = new HistoricalPerformanceService(NullLogger<HistoricalPerformanceService>.Instance, dbPath: db);
        _owned.Add(store);
        var manager = new ServerConnectionManager(NullLogger<ServerConnectionManager>.Instance, seats: null,
            connectionsFilePath: Path.Combine(folder, $"sc-{Guid.NewGuid():N}.json"));
        var svc = new ResourceHistoryCollectorService(NullLogger<ResourceHistoryCollectorService>.Instance, manager, store);
        _owned.Add(svc);
        var conn = new ServerConnection { ServerNames = server, UseWindowsAuthentication = true, TrustServerCertificate = true, ConnectionTimeout = 10 };

        // ── Read 1: baselines and the map, no raw row (S1) ──
        var first = await svc.CollectDriveAsync(conn, server, store.ReadDriveServerState(server).VolSkip, CancellationToken.None);
        var baselines = Rows(db, "SELECT database_id, file_id, folder_key FROM drive_file_baseline WHERE server_name = @s ORDER BY 1, 2", server);
        var map = Rows(db, "SELECT folder_key, ok, volume, total_bytes, available_bytes, mapped_utc FROM drive_folder_volume WHERE server_name = @s ORDER BY 1", server);
        // run_id last: SqlServerRun ids hold a '|' themselves, so the row is split by position from the front only up to it.
        var state1 = Rows(db, "SELECT base_server_utc, base_ms_ticks, vol_skip, io_status, vol_status, unplaced_last, run_id FROM drive_server_state WHERE server_name = @s", server);
        L($"read 1: failure {first.Failure ?? "none"}, store failed {first.StoreFailed}, raw rows {first.Rows}, server clock {first.ServerUtc:o}");
        L($"read 1: {baselines.Count} file baselines, {map.Count} folders in the map, state {string.Join(" ; ", state1)}");
        foreach (var m in map) L("  map " + m);
        Assert.Null(first.Failure);
        Assert.False(first.StoreFailed);
        Assert.Equal(0, first.Rows);
        Assert.Empty(Rows(db, "SELECT sampled_utc FROM drive_io_history WHERE server_name = @s", server));
        Assert.True(baselines.Count >= 8, $"only {baselines.Count} file baselines: the four system databases alone have 8 or more files");
        Assert.NotEmpty(map);
        var s1 = state1.Single().Split('|');
        Assert.Equal("1", s1[3]);   // io_status: read
        Assert.Equal("1", s1[4]);   // vol_status: read
        Assert.NotEqual("NULL", s1[6]);   // the run id (its first part)

        // The volumes that hold at least one file with a baseline and a mapped folder: what read 2 must write a row for.
        var expected = Rows(db, "SELECT DISTINCT m.volume FROM drive_file_baseline AS b JOIN drive_folder_volume AS m ON m.server_name = b.server_name "
            + "AND m.folder_key = b.folder_key WHERE b.server_name = @s AND m.ok = 1 AND m.volume IS NOT NULL ORDER BY 1", server);
        L($"read 1: volumes with a placed file: {string.Join(", ", expected)}");
        Assert.NotEmpty(expected);

        // ── Read 2, 60 s later: one raw row per volume (S2, S9) ──
        await Task.Delay(TimeSpan.FromSeconds(60));
        var second = await svc.CollectDriveAsync(conn, server, store.ReadDriveServerState(server).VolSkip, CancellationToken.None);
        var raw = Rows(db, "SELECT sampled_utc, volume, reads, writes, read_bytes, write_bytes, stall_read_ms, stall_write_ms, covered_seconds, "
            + "total_bytes, available_bytes, free_utc, files_counted, files_unplaced, files_skipped FROM drive_io_history WHERE server_name = @s ORDER BY 2", server);
        L($"read 2 (60 s later): failure {second.Failure ?? "none"}, store failed {second.StoreFailed}, raw rows {second.Rows}, unplaced {second.Unplaced}, restarted {second.Restarted}");
        foreach (var r in raw) L("  raw " + r);
        Assert.Null(second.Failure);
        Assert.False(second.StoreFailed);
        Assert.False(second.Restarted);
        Assert.Equal(expected.Count, second.Rows);
        Assert.Equal(expected, raw.Select(r => r.Split('|')[1]).ToList());
        foreach (var r in raw.Select(r => r.Split('|')))
        {
            var covered = double.Parse(r[8], CultureInfo.InvariantCulture);
            Assert.InRange(covered, 55.0, 75.0);                       // the server's ms_ticks between the two reads
            Assert.True(long.Parse(r[12], CultureInfo.InvariantCulture) >= 1, "a row with no counted file");
            for (var k = 2; k <= 7; k++) Assert.True(long.Parse(r[k], CultureInfo.InvariantCulture) >= 0, $"a negative counter in column {k}");
            Assert.NotEqual("NULL", r[9]);
            Assert.NotEqual("NULL", r[10]);
        }

        const string sums = "SUM(reads), SUM(writes), SUM(read_bytes), SUM(write_bytes), SUM(stall_read_ms), SUM(stall_write_ms)";
        var rawSums = Rows(db, $"SELECT volume, {sums} FROM drive_io_history WHERE server_name = @s GROUP BY volume ORDER BY 1", server);
        var hourly = Rows(db, $"SELECT volume, {sums} FROM drive_io_hourly WHERE server_name = @s GROUP BY volume ORDER BY 1", server);
        var daily = Rows(db, $"SELECT volume, {sums} FROM drive_io_daily WHERE server_name = @s GROUP BY volume ORDER BY 1", server);
        foreach (var h in hourly) L("  hourly " + h);
        Assert.Equal(rawSums, hourly);
        Assert.Equal(rawSums, daily);
        L($"=== {server} PASS");
    }
}
