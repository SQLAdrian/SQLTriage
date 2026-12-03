/* In the name of God, the Merciful, the Compassionate */

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text.Json;
using System.Threading;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging.Abstractions;
using SQLTriage.Data;
using SQLTriage.Data.Models;
using SQLTriage.Data.Services;
using Xunit;

namespace SQLTriage.Tests
{
    /// <summary>
    /// LIVE HARNESS (lane hotspots-cache-db-size; stage-1 probe promoted 2026-10-21). A measurement, not a guard: it writes
    /// JSON lines to %SQLT_HSP_OUT%\probe.jsonl and SKIPS when SQLT_HSP_OUT is unset (LiveFactAttribute;
    /// census LiveHarnessArmingIlCensusTests). The guards are CodeHotspotsCacheSizeTests.
    ///
    /// <para><b>INVOCATION.</b> Set SQLT_HSP_OUT to an output folder. Part A (no SQL): synthetic writes through the test
    /// seam into a FRESH file and into a big auto_vacuum=NONE file (replaced at construction, INV-B5); every write prints
    /// page_count, freelist_count, auto_vacuum and the INV-B3 reserve; then a stale server is age-pruned. Knobs:
    /// SQLT_HSP_SYN_ROWS (rows per snapshot, default 2000), SQLT_HSP_SYN_SNAPS (writes, default 40). Part B (only when
    /// SQLT_HSP_SERVERS is set, ';'-separated, Windows authentication): the REAL capture path, SQLT_HSP_CAPTURES captures
    /// (default 3) SQLT_HSP_INTERVAL_SEC apart (default 20), the same numbers per capture. "bytes_logical" is
    /// page_count x page_size (what the file shrinks to at the next checkpoint); "db_bytes" and "wal_bytes" are the file
    /// lengths on disk at that moment, with NO checkpoint forced, as a user would see them.</para>
    /// </summary>
    public class CodeHotspotsCacheSizeLiveProbe
    {
        private static string Cs(string dbPath) => $"Data Source={dbPath};Mode=ReadWriteCreate;Cache=Shared";

        private static void Emit(string outDir, object o) =>
            File.AppendAllText(Path.Combine(outDir, "probe.jsonl"), JsonSerializer.Serialize(o) + Environment.NewLine);

        private static object State(string dbPath)
        {
            using var c = SqliteCipherHelper.OpenEncrypted(Cs(dbPath));
            long L(string sql) { using var cmd = c.CreateCommand(); cmd.CommandText = sql; var v = cmd.ExecuteScalar(); return v is null or DBNull ? -1 : Convert.ToInt64(v); }
            // An old-format file read BEFORE the constructor has no snapshots table yet (gate F8: the reserve query threw
            // "no such table" on every armed run), so the table-dependent numbers are read only when the table exists.
            var hasTable = L("SELECT COUNT(*) FROM sqlite_master WHERE type = 'table' AND name = 'snapshots';") > 0;
            var pageCount = L("PRAGMA page_count;");
            var freelist = L("PRAGMA freelist_count;");
            long? reserve = hasTable ? CodeHotspotsCacheService.ReadFreePageState(c).Reserve : null;
            var pageSize = L("PRAGMA page_size;");
            long F(string p) => File.Exists(p) ? new FileInfo(p).Length : 0;
            return new
            {
                page_count = pageCount,
                freelist_count = freelist,
                reserve,
                page_size = pageSize,
                auto_vacuum = L("PRAGMA auto_vacuum;"),
                bytes_logical = pageCount * pageSize,
                db_bytes = F(dbPath),
                wal_bytes = F(dbPath + "-wal"),
                rows = hasTable ? L("SELECT COUNT(*) FROM snapshots;") : -1,
                snapshots = hasTable ? L("SELECT COUNT(*) FROM (SELECT DISTINCT server, captured_at FROM snapshots);") : -1,
            };
        }

        private static List<CodeHotspotsCacheService.TestSnapshotRow> Synthetic(int n, int salt) =>
            Enumerable.Range(0, n).Select(i => new CodeHotspotsCacheService.TestSnapshotRow(
                SqlHandleHex: "0x0200000" + (i * 7919 + salt).ToString("X8") + new string('A', 78),
                StatementStartOffset: i % 50 * 100, StatementEndOffset: i % 50 * 100 + 400,
                DbId: 5 + i % 20, DbName: "db" + (i % 20), ObjectId: i % 3 == 0 ? (int?)null : 1000 + i % 500,
                SchemaQualified: i % 3 == 0 ? null : "dbo.proc_" + (i % 500),
                SnippetFirst200: ("SELECT col_" + i + " FROM dbo.t WHERE id = @p AND x = " + i + " ").PadRight(200, 'z')[..200],
                ExecutionCount: 1000 + i, TotalWorkerTimeUs: 50000 + i, TotalLogicalReads: 900 + i, TotalLogicalWrites: i % 7))
            .ToList();

        private static void Prune(CodeHotspotsCacheService svc) =>
            typeof(CodeHotspotsCacheService).GetMethod("PruneOld", BindingFlags.NonPublic | BindingFlags.Instance)!
                .Invoke(svc, null);

        [LiveFact("SQLT_HSP_OUT")]
        public void Probe_cache_file_size_per_write_and_per_capture()
        {
            var outDir = LiveFactAttribute.RequireArmed("SQLT_HSP_OUT");
            Directory.CreateDirectory(outDir);
            var log = NullLogger<CodeHotspotsCacheService>.Instance;
            int perSnap = int.TryParse(Environment.GetEnvironmentVariable("SQLT_HSP_SYN_ROWS"), out var r) ? r : 2000;
            int snaps = int.TryParse(Environment.GetEnvironmentVariable("SQLT_HSP_SYN_SNAPS"), out var s) ? s : 40;
            var servers = (Environment.GetEnvironmentVariable("SQLT_HSP_SERVERS") ?? "")
                .Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            int captures = int.TryParse(Environment.GetEnvironmentVariable("SQLT_HSP_CAPTURES"), out var c) ? c : 3;
            int intervalSec = int.TryParse(Environment.GetEnvironmentVariable("SQLT_HSP_INTERVAL_SEC"), out var iv) ? iv : 20;
            string NewPath(string tag) => Path.Combine(outDir, $"hsp-{tag}-{Guid.NewGuid():N}.db");

            // Part A: synthetic writes, two servers alternating, recent timestamps; then a stale server and the age prune.
            foreach (var shape in new[] { "fresh", "none-big" })
            {
                var path = NewPath(shape);
                if (shape == "none-big")
                {
                    using (var conn = SqliteCipherHelper.OpenEncrypted(Cs(path)))
                    using (var cmd = conn.CreateCommand())
                    {
                        // Really NONE: a fresh file is born INCREMENTAL since lane bundle-history-stores-honest (D1; critic C3 twin).
                        cmd.CommandText = "PRAGMA auto_vacuum=NONE; VACUUM; PRAGMA journal_mode=WAL; CREATE TABLE junk (b BLOB); "
                            + "WITH RECURSIVE n(i) AS (SELECT 1 UNION ALL SELECT i + 1 FROM n WHERE i < 2000) INSERT INTO junk SELECT randomblob(4000) FROM n;";
                        cmd.ExecuteNonQuery();
                    }
                    Emit(outDir, new { part = "A", shape, step = "before-ctor", state_auto_vacuum_none_file = State(path) });
                }
                var ctorSw = Stopwatch.StartNew();
                using (var svc = new CodeHotspotsCacheService(log, path))
                {
                    Emit(outDir, new { part = "A", shape, step = "after-ctor", ctor_ms = ctorSw.ElapsedMilliseconds, state = State(path) });
                    var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                    for (int k = 0; k < snaps; k++)
                    {
                        var server = k % 2 == 0 ? "SRV1" : "SRV2";
                        var sw = Stopwatch.StartNew();
                        svc.InsertTestSnapshot(server, now + k, Synthetic(perSnap, k));
                        Emit(outDir, new { part = "A", shape, step = "write", write = k + 1, server, rows_per_snapshot = perSnap, write_ms = sw.ElapsedMilliseconds, state = State(path) });
                    }
                    var stale = DateTimeOffset.UtcNow.AddHours(-30).ToUnixTimeMilliseconds();
                    svc.InsertTestSnapshot("STALE", stale, Synthetic(perSnap, 1));
                    svc.InsertTestSnapshot("STALE", stale + 1, Synthetic(perSnap, 2));
                    Emit(outDir, new { part = "A", shape, step = "stale-written", state = State(path) });
                    Prune(svc);
                    Emit(outDir, new { part = "A", shape, step = "after-age-prune", state = State(path) });
                }
                SqliteConnection.ClearAllPools();
            }

            // Part B: real captures through CaptureSnapshotAsync, one file per server.
            var files = servers.ToDictionary(x => x, x => NewPath("srv-" + x.Replace('\\', '_')));
            // The I5 spacing guard is OFF for this probe (lane bundle-hotspots-collector, gate F3): its captures are
            // intervalSec apart (default 20 s), under the default 150 s spacing, so captures 2 and 3 would be skipped and
            // Part B would measure one snapshot while saying three.
            var svcs = servers.ToDictionary(x => x, x => new CodeHotspotsCacheService(log, files[x]) { MinCaptureSpacing = TimeSpan.Zero });
            try
            {
                for (int k = 0; k < captures; k++)
                {
                    if (k > 0) Thread.Sleep(TimeSpan.FromSeconds(intervalSec));
                    foreach (var server in servers)
                    {
                        var conn = new ServerConnection { ServerNames = server, UseWindowsAuthentication = true, TrustServerCertificate = true };
                        var sw = Stopwatch.StartNew();
                        int rows; string? err = null;
                        try { rows = svcs[server].CaptureSnapshotAsync(conn, server).GetAwaiter().GetResult(); }
                        catch (Exception ex) { rows = -1; err = ex.GetType().Name + ": " + ex.Message; }
                        Emit(outDir, new { part = "B", server, capture = k + 1, utc = DateTime.UtcNow.ToString("o"), rows_kept = rows, capture_ms = sw.ElapsedMilliseconds, error = err, state = State(files[server]) });
                    }
                }
            }
            finally { foreach (var v in svcs.Values) v.Dispose(); }
        }
    }
}
