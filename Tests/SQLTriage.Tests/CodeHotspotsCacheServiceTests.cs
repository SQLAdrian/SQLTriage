/* In the name of God, the Merciful, the Compassionate */

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using SQLTriage.Data;
using SQLTriage.Data.Services;
using Xunit;

namespace SQLTriage.Tests
{
    /// <summary>
    /// D3 big build — unit tests for the C# delta math in
    /// <see cref="CodeHotspotsCacheService"/>. Each test uses a unique temp DB
    /// file (test-seam constructor) so they don't pollute each other or the
    /// production cache. Live DMV capture is NOT exercised here — that path is
    /// verified via DevBridge /hotspots/capture (see project memory).
    ///
    /// Locked decision (Adrian 2026-05-26): first-seen rows are SKIPPED until
    /// the next cycle. A key in S2 but not S1 is treated as plan-compiled
    /// between snapshots and waits one cycle before contributing to the delta.
    /// </summary>
    public class CodeHotspotsCacheServiceTests : IDisposable
    {
        private readonly string _dbPath;
        private readonly CodeHotspotsCacheService _svc;

        public CodeHotspotsCacheServiceTests()
        {
            _dbPath = Path.Combine(Path.GetTempPath(), $"hotspots-cache-tests-{Guid.NewGuid():N}.db");
            _svc = new CodeHotspotsCacheService(
                NullLogger<CodeHotspotsCacheService>.Instance,
                _dbPath);
        }

        public void Dispose()
        {
            _svc.Dispose();
            // SQLite WAL files cling for a moment after dispose; ignore if locked
            foreach (var p in new[] { _dbPath, _dbPath + "-wal", _dbPath + "-shm" })
            {
                try { if (File.Exists(p)) File.Delete(p); } catch { }
            }
        }

        // ── Rule 1: HasDelta is false with <2 snapshots, true with ≥2 ─────
        [Fact]
        public void HasDelta_IsFalse_WithSingleSnapshot_TrueWithTwo()
        {
            const string server = "SRV1";
            _svc.HasDelta(server).Should().BeFalse("no snapshots yet");

            _svc.InsertTestRow(server, capturedAt: 1000, sqlHandleHex: "AA", startOffset: 0,
                dbId: 5, dbName: "appdb", objectId: 100, schemaQualified: "dbo.Proc1", snippet: "SELECT 1",
                execCount: 10, workerUs: 1000, reads: 5, writes: 0);
            _svc.HasDelta(server).Should().BeFalse("only one snapshot in retention window");

            _svc.InsertTestRow(server, capturedAt: 2000, sqlHandleHex: "AA", startOffset: 0,
                dbId: 5, dbName: "appdb", objectId: 100, schemaQualified: "dbo.Proc1", snippet: "SELECT 1",
                execCount: 20, workerUs: 2500, reads: 12, writes: 0);
            _svc.HasDelta(server).Should().BeTrue("two distinct capture times now exist");
        }

        // ── Rule 2: a key present in BOTH snapshots produces a delta ──────
        [Fact]
        public void ComputeDeltaDatabases_KeyInBothSnapshots_EmitsDelta()
        {
            const string server = "SRV2";
            _svc.InsertTestRow(server, 1000, "BB", 0, 5, "appdb", 100, "dbo.Proc1", "SELECT 2",
                execCount: 10, workerUs: 1_000_000, reads: 50, writes: 5);  // 1000 ms CPU
            _svc.InsertTestRow(server, 2000, "BB", 0, 5, "appdb", 100, "dbo.Proc1", "SELECT 2",
                execCount: 30, workerUs: 4_000_000, reads: 200, writes: 25); // 4000 ms CPU

            var rows = _svc.ComputeDeltaDatabases(server);
            rows.Should().HaveCount(1);
            var r = rows[0];
            r.Key.Should().Be("5", "the database grain keys by id, never by name");
            r.DisplayName.Should().Be("appdb");
            r.DeltaExecs.Should().Be(20);
            r.DeltaTotalCpuMs.Should().Be(3000);              // (4_000_000 - 1_000_000) / 1000
            r.DeltaAvgCpuMs.Should().Be(150);                 // 3000 / 20
            r.DeltaReads.Should().Be(150);
            r.DeltaWrites.Should().Be(20);
        }

        // ── Rule 3: skip-first-seen (key only in S2 → dropped) ────────────
        [Fact]
        public void ComputeDeltaDatabases_FirstSeenKey_IsSkipped()
        {
            const string server = "SRV3";
            _svc.InsertTestRow(server, 1000, "CC", 0, 5, "appdb", 100, "dbo.Existed", "x",
                execCount: 10, workerUs: 500_000, reads: 10, writes: 0); // baseline
            _svc.InsertTestRow(server, 2000, "CC", 0, 5, "appdb", 100, "dbo.Existed", "x",
                execCount: 15, workerUs: 750_000, reads: 15, writes: 0); // S2 same key — should appear
            _svc.InsertTestRow(server, 2000, "NEW", 0, 5, "appdb", 200, "dbo.JustCompiled", "y",
                execCount: 100, workerUs: 9_000_000, reads: 500, writes: 0); // S2 only — should NOT appear

            var rows = _svc.ComputeDeltaDatabases(server);
            // Both statements collapse to the same dbName=appdb at the DB grain;
            // the JustCompiled one is skipped so the delta reflects ONLY the Existed change.
            rows.Should().HaveCount(1);
            var r = rows[0];
            r.DeltaExecs.Should().Be(5, "only the key present in both snapshots contributes");
            r.DeltaReads.Should().Be(5);
        }

        // ── Rule 4: counter-reset (negative delta) is dropped, not negated ─
        [Fact]
        public void ComputeDeltaDatabases_NegativeDelta_IsDropped()
        {
            const string server = "SRV4";
            _svc.InsertTestRow(server, 1000, "DD", 0, 5, "appdb", 100, "dbo.Recompiled", "z",
                execCount: 1000, workerUs: 10_000_000, reads: 5000, writes: 100);
            // Plan recompile under same handle (rare but real) — counters reset.
            _svc.InsertTestRow(server, 2000, "DD", 0, 5, "appdb", 100, "dbo.Recompiled", "z",
                execCount: 5, workerUs: 5_000, reads: 2, writes: 0);

            var rows = _svc.ComputeDeltaDatabases(server);
            rows.Should().BeEmpty("the only key has a negative delta on every counter and is dropped");
        }

        // ── Rule 5: object grain is filtered to one database AND aggregates ─
        [Fact]
        public void ComputeDeltaObjects_AggregatesByObject_FilteredByDb()
        {
            const string server = "SRV5";
            // Two objects in appdb, one in otherdb — same key in both snapshots
            _svc.InsertTestRow(server, 1000, "EE", 0, 5, "appdb", 100, "sales.ProcA", "a",
                execCount: 10, workerUs: 1_000_000, reads: 10, writes: 0);
            _svc.InsertTestRow(server, 1000, "FF", 0, 5, "appdb", 200, "sales.ProcB", "b",
                execCount: 5, workerUs: 500_000, reads: 5, writes: 0);
            _svc.InsertTestRow(server, 1000, "GG", 0, 6, "otherdb", 300, "x.Y", "c",
                execCount: 99, workerUs: 9_000_000, reads: 99, writes: 0);

            _svc.InsertTestRow(server, 2000, "EE", 0, 5, "appdb", 100, "sales.ProcA", "a",
                execCount: 30, workerUs: 4_000_000, reads: 50, writes: 0);
            _svc.InsertTestRow(server, 2000, "FF", 0, 5, "appdb", 200, "sales.ProcB", "b",
                execCount: 15, workerUs: 1_500_000, reads: 15, writes: 0);
            _svc.InsertTestRow(server, 2000, "GG", 0, 6, "otherdb", 300, "x.Y", "c",
                execCount: 199, workerUs: 19_000_000, reads: 199, writes: 0);

            var rows = _svc.ComputeDeltaObjects(server, 5);
            rows.Should().HaveCount(2, "otherdb is filtered out");
            rows.Select(r => r.DisplayName).Should().BeEquivalentTo(new[] { "sales.ProcA", "sales.ProcB" });
            var procA = rows.Single(r => r.DisplayName == "sales.ProcA");
            procA.DeltaExecs.Should().Be(20);
            procA.DeltaTotalCpuMs.Should().Be(3000);
            // Ordered DESC by CPU
            rows[0].DisplayName.Should().Be("sales.ProcA");
        }

        // ── Rule 6: HasDelta on an unknown server is safe and false ────────
        [Fact]
        public void HasDelta_UnknownServer_ReturnsFalse()
        {
            _svc.HasDelta("never-captured-server").Should().BeFalse();
            _svc.ComputeDeltaDatabases("never-captured-server").Should().BeEmpty();
        }

        // ── Lane code-hotspots-unknown-database (2026-10-12): I1 and I2 in the delta view ──
        private void Pair(string server, string handle, int? dbId, string? dbName, int? objectId, string? schemaQ,
            bool vad, long execs1, long us1, long execs2, long us2)
        {
            _svc.InsertTestRow(server, 1000, handle, 0, dbId, dbName, objectId, schemaQ, "SELECT " + handle,
                execCount: execs1, workerUs: us1, reads: 1, writes: 0, canViewAnyDatabase: vad);
            _svc.InsertTestRow(server, 2000, handle, 0, dbId, dbName, objectId, schemaQ, "SELECT " + handle,
                execCount: execs2, workerUs: us2, reads: 2, writes: 0, canViewAnyDatabase: vad);
        }

        [Fact]
        public void An_unnamed_database_shows_its_id_and_reason_and_drills_by_id_to_objects_and_ad_hoc_statements()
        {
            const string server = "SRV-NOVAD";
            Pair(server, "P1", 7, null, 501, null, vad: false, 1, 1_000_000, 3, 5_000_000);   // a proc the login cannot name
            Pair(server, "A1", 7, null, null, null, vad: false, 1, 1_000_000, 2, 3_000_000);   // ad-hoc under plan-context db 7
            Pair(server, "N1", 9, "named", 600, "dbo.P", vad: false, 1, 1_000_000, 2, 2_000_000);

            var dbs = _svc.ComputeDeltaDatabases(server);
            var seven = dbs.Single(d => d.DbId == 7);
            seven.Key.Should().Be("7");
            seven.DisplayName.Should().Be("database id 7: this login cannot see its name (needs VIEW ANY DATABASE)");
            seven.Reason.Should().Be(seven.DisplayName);
            seven.DeltaTotalCpuMs.Should().Be(6000, "no CPU is dropped: the proc's 4000 ms and the ad-hoc 2000 ms");
            dbs.Single(d => d.DbId == 9).Reason.Should().BeNull();
            dbs.Should().NotContain(d => d.DisplayName == "(unknown)");

            var objs = _svc.ComputeDeltaObjects(server, 7);
            objs.Select(o => o.DisplayName).Should().BeEquivalentTo(new[] { "object id 501", "Ad-hoc and prepared statements" });
            objs.Single(o => o.ObjectId == null).Key.Should().Be(CodeHotspotsService.AdHocKey);
            objs.Sum(o => o.DeltaTotalCpuMs).Should().Be(seven.DeltaTotalCpuMs, "the object grain totals the database row");

            var adhoc = _svc.ComputeDeltaStatements(server, 7, null);
            adhoc.Should().ContainSingle().Which.DeltaTotalCpuMs.Should().Be(2000);
            var proc = _svc.ComputeDeltaStatements(server, 7, 501);
            proc.Should().ContainSingle().Which.DeltaTotalCpuMs.Should().Be(4000);
        }

        [Fact]
        public void A_database_gone_since_capture_says_so_and_two_unnamed_databases_stay_apart()
        {
            const string server = "SRV-DROPPED";
            Pair(server, "D1", 11, null, 1, null, vad: true, 1, 1_000_000, 2, 2_000_000);
            Pair(server, "D2", 12, null, 1, null, vad: true, 1, 1_000_000, 2, 3_000_000);
            Pair(server, "S1", 4, null, null, null, vad: false, 1, 1_000_000, 2, 1_500_000);   // msdb, no VAD

            var dbs = _svc.ComputeDeltaDatabases(server);
            dbs.Should().HaveCount(3, "two unnamed databases must not collapse into one row");
            dbs.Single(d => d.DbId == 11).DisplayName.Should().Be("database id 11: no longer on the server (dropped or detached since capture)");
            dbs.Select(d => d.Key).Should().OnlyHaveUniqueItems();
            dbs.Single(d => d.DbId == 4).DisplayName.Should().Be("msdb", "a fixed system id is named even without VIEW ANY DATABASE");
            _svc.ComputeDeltaObjects(server, 12).Should().ContainSingle().Which.DeltaTotalCpuMs.Should().Be(2000);
        }

        [Fact]
        public void An_old_shape_table_is_rebuilt_on_init()
        {
            var path = Path.Combine(Path.GetTempPath(), $"hotspots-cache-old-{Guid.NewGuid():N}.db");
            var cs = $"Data Source={path};Mode=ReadWriteCreate;Cache=Shared";
            try
            {
                using (var conn = SQLTriage.Data.SqliteCipherHelper.OpenEncrypted(cs))
                using (var cmd = conn.CreateCommand())
                {
                    // The table as builds before 2026-10-12 left it on a client's disk: no vad_at_capture, user_version 0.
                    cmd.CommandText = @"CREATE TABLE snapshots (server TEXT NOT NULL, captured_at INTEGER NOT NULL,
                        sql_handle_hex TEXT NOT NULL, statement_start_offset INTEGER NOT NULL, statement_end_offset INTEGER NOT NULL,
                        db_id INTEGER, db_name TEXT, object_id INTEGER, object_kind TEXT, schema_qualified TEXT, snippet_first200 TEXT,
                        execution_count INTEGER NOT NULL, total_worker_time_us INTEGER NOT NULL, total_logical_reads INTEGER NOT NULL,
                        total_logical_writes INTEGER NOT NULL,
                        PRIMARY KEY (server, captured_at, sql_handle_hex, statement_start_offset)) WITHOUT ROWID;
                        INSERT INTO snapshots VALUES ('OLD', 1, 'H', 0, 10, 5, 'appdb', 1, NULL, 'dbo.P', 'x', 1, 1, 1, 1);";
                    cmd.ExecuteNonQuery();
                }

                using var svc = new CodeHotspotsCacheService(NullLogger<CodeHotspotsCacheService>.Instance, path);

                using (var conn = SQLTriage.Data.SqliteCipherHelper.OpenEncrypted(cs))
                {
                    using var ver = conn.CreateCommand();
                    ver.CommandText = "PRAGMA user_version;";
                    Convert.ToInt64(ver.ExecuteScalar()).Should().Be(CodeHotspotsCacheService.SchemaVersion);
                    using var cols = conn.CreateCommand();
                    cols.CommandText = "SELECT name FROM pragma_table_info('snapshots');";
                    var names = new System.Collections.Generic.List<string>();
                    using (var r = cols.ExecuteReader()) while (r.Read()) names.Add(r.GetString(0));
                    names.Should().Contain("vad_at_capture");
                    using var count = conn.CreateCommand();
                    count.CommandText = "SELECT COUNT(*) FROM snapshots;";
                    Convert.ToInt64(count.ExecuteScalar()).Should().Be(0, "old rows count under the old rule and are dropped with the table");
                }

                svc.InsertTestRow("NEW", 1000, "H", 0, 5, "appdb", 1, "dbo.P", "x", 1, 1, 1, 1, canViewAnyDatabase: false);
                svc.InsertTestRow("NEW", 2000, "H", 0, 5, "appdb", 1, "dbo.P", "x", 2, 2000, 1, 1, canViewAnyDatabase: false);
                svc.ComputeDeltaDatabases("NEW").Should().ContainSingle().Which.DisplayName.Should().Be("appdb");
            }
            finally
            {
                Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
                foreach (var f in new[] { path, path + "-wal", path + "-shm" })
                    try { if (File.Exists(f)) File.Delete(f); } catch { }
            }
        }

        // ── Lane hotspots-own-queries (2026-10-13): the delta view leaves monitoring out and says so ──
        private void MonitoringPair(string server, string handle, int dbId, string dbName, int? objectId, string? schemaQ,
            bool monitoring, long us1, long us2)
        {
            _svc.InsertTestRow(server, 1000, handle, 0, dbId, dbName, objectId, schemaQ, "SELECT " + handle,
                execCount: 1, workerUs: us1, reads: 1, writes: 0, isMonitoring: monitoring);
            _svc.InsertTestRow(server, 2000, handle, 0, dbId, dbName, objectId, schemaQ, "SELECT " + handle,
                execCount: 2, workerUs: us2, reads: 2, writes: 0, isMonitoring: monitoring);
        }

        [Fact]
        public void The_delta_leaves_monitoring_out_at_every_grain_and_counts_it()
        {
            const string server = "SRV-MON";
            MonitoringPair(server, "C1", 1, "master", null, null, monitoring: false, 1_000_000, 2_000_000);   // client ad-hoc in master: counts
            MonitoringPair(server, "M1", 1, "master", null, null, monitoring: true, 1_000_000, 5_000_000);    // flagged ad-hoc in master
            MonitoringPair(server, "M2", 9, "monitordb", 77, "dbo.Collect", monitoring: true, 1_000_000, 3_000_000);   // a whole flagged database
            MonitoringPair(server, "C2", 5, "appdb", 100, "dbo.P", monitoring: false, 1_000_000, 1_500_000);
            MonitoringPair(server, "M3", 5, "appdb", 100, "dbo.P", monitoring: true, 1_000_000, 1_250_000);   // flagged statement inside a client object

            var dbs = _svc.ComputeDeltaDatabases(server);
            dbs.Select(d => d.DbId).Should().BeEquivalentTo(new int?[] { 1, 5 }, "a database whose every moved statement is monitoring drops out of the ranking");
            dbs.Single(d => d.DbId == 1).DeltaTotalCpuMs.Should().Be(1000, "master keeps only its client statement");
            dbs.Single(d => d.DbId == 5).DeltaTotalCpuMs.Should().Be(500);

            _svc.ComputeDeltaObjects(server, 1).Should().ContainSingle().Which.DeltaTotalCpuMs.Should().Be(1000);
            _svc.ComputeDeltaObjects(server, 9).Should().BeEmpty();
            _svc.ComputeDeltaObjects(server, 5).Should().ContainSingle().Which.DeltaTotalCpuMs.Should().Be(500);
            _svc.ComputeDeltaStatements(server, 5, 100).Should().ContainSingle().Which.DisplayName.Should().Be("SELECT C2");
            _svc.ComputeDeltaStatements(server, 1, null).Should().ContainSingle().Which.DisplayName.Should().Be("SELECT C1");

            var left = _svc.ComputeDeltaLeftOut(server);
            left.Statements.Should().Be(3);
            left.CpuMs.Should().Be(4000 + 2000 + 250);
            left.Databases.Select(d => (d.DbId, d.Name, d.Statements, d.CpuMs)).Should().Equal(
                (1, "master", 1, 4000.0), (9, "monitordb", 1, 2000.0), (5, "appdb", 1, 250.0));

            _svc.ComputeDeltaLeftOut("never-captured-server").Statements.Should().Be(0);
        }

        [Fact]
        public void A_version_2_table_is_rebuilt_on_init_and_takes_the_flag()
        {
            var path = Path.Combine(Path.GetTempPath(), $"hotspots-cache-v2-{Guid.NewGuid():N}.db");
            var cs = $"Data Source={path};Mode=ReadWriteCreate;Cache=Shared";
            try
            {
                using (var conn = SQLTriage.Data.SqliteCipherHelper.OpenEncrypted(cs))
                using (var cmd = conn.CreateCommand())
                {
                    // The table exactly as version 2 (2026-10-12) left it on a client's disk: vad_at_capture, no
                    // is_monitoring, user_version 2. The version-0 test above cannot see a missing bump: this one can.
                    cmd.CommandText = @"CREATE TABLE snapshots (server TEXT NOT NULL, captured_at INTEGER NOT NULL,
                        sql_handle_hex TEXT NOT NULL, statement_start_offset INTEGER NOT NULL, statement_end_offset INTEGER NOT NULL,
                        db_id INTEGER, db_name TEXT, object_id INTEGER, object_kind TEXT, schema_qualified TEXT, snippet_first200 TEXT,
                        execution_count INTEGER NOT NULL, total_worker_time_us INTEGER NOT NULL, total_logical_reads INTEGER NOT NULL,
                        total_logical_writes INTEGER NOT NULL, vad_at_capture INTEGER,
                        PRIMARY KEY (server, captured_at, sql_handle_hex, statement_start_offset)) WITHOUT ROWID;
                        INSERT INTO snapshots VALUES ('OLD', 1, 'H', 0, 10, 5, 'appdb', 1, NULL, 'dbo.P', 'x', 1, 1, 1, 1, 1);
                        PRAGMA user_version = 2;";
                    cmd.ExecuteNonQuery();
                }

                using var svc = new CodeHotspotsCacheService(NullLogger<CodeHotspotsCacheService>.Instance, path);

                using (var conn = SQLTriage.Data.SqliteCipherHelper.OpenEncrypted(cs))
                {
                    using var ver = conn.CreateCommand();
                    ver.CommandText = "PRAGMA user_version;";
                    Convert.ToInt64(ver.ExecuteScalar()).Should().Be(CodeHotspotsCacheService.SchemaVersion, "the table ends at the current schema version");
                    using var cols = conn.CreateCommand();
                    cols.CommandText = "SELECT name FROM pragma_table_info('snapshots');";
                    var names = new System.Collections.Generic.List<string>();
                    using (var r = cols.ExecuteReader()) while (r.Read()) names.Add(r.GetString(0));
                    names.Should().Contain("is_monitoring");
                    using var count = conn.CreateCommand();
                    count.CommandText = "SELECT COUNT(*) FROM snapshots;";
                    Convert.ToInt64(count.ExecuteScalar()).Should().Be(0, "version-2 rows carry no flag and are dropped with the table");
                }

                // A capture with the flag lands (without the bump this INSERT fails, and in production
                // CaptureAllAsync would swallow it as a warning: the delta view silently empty for ever).
                svc.InsertTestRow("NEW", 1000, "H", 0, 5, "appdb", 1, "dbo.P", "x", 1, 1, 1, 1, isMonitoring: true);
                svc.InsertTestRow("NEW", 2000, "H", 0, 5, "appdb", 1, "dbo.P", "x", 2, 2001, 1, 1, isMonitoring: true);
                svc.ComputeDeltaDatabases("NEW").Should().BeEmpty();
                svc.ComputeDeltaLeftOut("NEW").Statements.Should().Be(1);
            }
            finally
            {
                Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
                foreach (var f in new[] { path, path + "-wal", path + "-shm" })
                    try { if (File.Exists(f)) File.Delete(f); } catch { }
            }
        }

        // ── Lane bundle-hotspots-collector (2026-10-26): I1 (the headless host runs the capture) and I5 (spacing) ──

        private static CodeHotspotsCacheService.TestSnapshotRow Row(long execs, long workerUs)
            => new("AA", 0, 100, 5, "appdb", 100, "dbo.Proc1", "SELECT 1", execs, workerUs, 0, 0);

        private static void DeleteDb(string path)
        {
            foreach (var f in new[] { path, path + "-wal", path + "-shm" })
                try { if (File.Exists(f)) File.Delete(f); } catch { }
        }

        /// <summary>I1, behaviour: the headless host's start method (WindowsServiceHost.InitializeBackgroundServices, used by
        /// --service and --server) starts the capture loop and hands back a stop for it. Before this lane only App.xaml.cs
        /// called Start(), so a service install never captured. The instance is community-gated with no definitions
        /// service, so its first tick closes at the gate and reaches no server.</summary>
        [Fact]
        public void The_headless_start_path_starts_the_capture_loop()
        {
            var dir = Path.Combine(Path.GetTempPath(), "hotspots-host-start-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(dir);
            try
            {
                var connections = new ServerConnectionManager(NullLogger<ServerConnectionManager>.Instance,
                    connectionsFilePath: Path.Combine(dir, "server-connections.json"));
                using var cache = new CodeHotspotsCacheService(NullLogger<CodeHotspotsCacheService>.Instance,
                    Path.Combine(dir, "code-hotspots-cache.db"), connections) { CommunityBuildForTests = true };
                var services = new ServiceCollection();
                services.AddLogging();
                services.AddSingleton(connections);
                services.AddSingleton(cache);
                using var sp = services.BuildServiceProvider();

                cache.LoopStarted.Should().BeFalse("control: nothing has started it yet");
                var stops = WindowsServiceHost.InitializeBackgroundServices(sp);

                cache.LoopStarted.Should().BeTrue("the headless host must start the CodeHotspots capture loop (I1)");
                stops.Select(s => s.Name).Should().Contain(nameof(CodeHotspotsCacheService), "the host must be able to stop what it started");
                foreach (var s in stops) s.Stop();
            }
            finally
            {
                try { Directory.Delete(dir, true); } catch { }
            }
        }

        /// <summary>I1, behaviour (INV-DS2): the desktop's copy stands down at its gate while a verified host lease carries
        /// a fresh live tick for THIS type, and runs when the lease lapses or when the host never stamped it.</summary>
        [Fact]
        public void The_desktop_tick_stands_down_while_the_host_stamp_is_fresh()
        {
            const string me = "SQLTriage.Data.Services.CodeHotspotsCacheService";
            HostLeaseStatus Verified(bool stampMe) => new(LeaseVerdict.Verified, new HostEngineLease
            {
                Pid = 1, HostKind = HostEngineLease.KindService, ExePath = "x", Build = 1, HostRuns = HostRole.TwinSet.ToArray(),
                LiveTicks = HostRole.TwinSet.Where(n => stampMe || n != me)
                    .ToDictionary(n => n, _ => new TwinLiveTick { LastLiveTickUtc = DateTime.UtcNow, TickSeconds = 300 }, StringComparer.Ordinal),
            }, "test: verified");

            _svc.CommunityBuildForTests = false;
            try
            {
                HostRole.StatusForTests.Value = new HostLeaseStatus(LeaseVerdict.NotHeld, null, "test: no host");
                _svc.MayRunNow.Should().BeTrue("control: with no verified host the desktop captures");

                HostRole.StatusForTests.Value = Verified(stampMe: true);
                _svc.MayRunNow.Should().BeFalse("a verified host whose CodeHotspots tick is fresh runs the capture; the desktop stands down");

                HostRole.StatusForTests.Value = Verified(stampMe: false);
                _svc.MayRunNow.Should().BeTrue("a host that never stamped this twin is not running it, so the desktop runs it (S2-1)");

                HostRole.StatusForTests.Value = new HostLeaseStatus(LeaseVerdict.NotHeld, null, "test: the service stopped");
                _svc.MayRunNow.Should().BeTrue("the desktop resumes when the lease lapses");
            }
            finally
            {
                HostRole.StatusForTests.Value = null;
            }
        }

        /// <summary>I5 (review F6): two processes of one install (desktop and service) share the cache file, each with its
        /// own in-process lock; modelled here as two service instances on one file. A capture ten seconds after the other
        /// process captured is skipped and logged with the age; a capture a full interval later is kept, so HasDelta holds
        /// after two real captures; and a capture ten seconds after THAT is skipped, so the delta still covers the first
        /// pair's interval, not ten seconds. The kept line keeps its "kept N" prefix and carries the per-phase times.</summary>
        [Fact]
        public void A_capture_ten_seconds_after_another_process_captured_is_skipped_and_the_delta_keeps_the_first_pair()
        {
            const string server = "SPACING";
            var path = Path.Combine(Path.GetTempPath(), $"hotspots-spacing-{Guid.NewGuid():N}.db");
            var logA = new U3CapturingLogger<CodeHotspotsCacheService>();
            var logB = new U3CapturingLogger<CodeHotspotsCacheService>();
            try
            {
                using var service = new CodeHotspotsCacheService(logA, path);
                using var desktop = new CodeHotspotsCacheService(logB, path);
                service.MinCaptureSpacing.Should().Be(TimeSpan.FromHours(6), "the default is half the 12-hour capture interval");

                var t0 = DateTimeOffset.UtcNow.AddHours(-13).ToUnixTimeMilliseconds();
                service.InsertTestCapture(server, t0, new[] { Row(10, 1_000_000) }).Should().Be(1);

                desktop.InsertTestCapture(server, t0 + 10_000, new[] { Row(11, 1_100_000) })
                    .Should().Be(0, "a capture ten seconds after the other process's is skipped");
                service.HasDelta(server).Should().BeFalse("the skipped capture wrote nothing, so there is still one snapshot");
                logB.All().Should().Contain(l => l.Contains("CodeHotspots snapshot for SPACING: skipped", StringComparison.Ordinal)
                    && l.Contains("10.0s before this capture", StringComparison.Ordinal), "the skip is logged with the gap");

                service.InsertTestCapture(server, t0 + 43_200_000, new[] { Row(30, 4_000_000) }).Should().Be(1, "a full interval (12 h) later is kept");
                service.HasDelta(server).Should().BeTrue("two real captures make a delta");

                desktop.InsertTestCapture(server, t0 + 43_210_000, new[] { Row(31, 4_100_000) })
                    .Should().Be(0, "ten seconds after the second capture is skipped too");

                var delta = service.ComputeDeltaDatabases(server);
                delta.Should().ContainSingle();
                delta[0].DeltaExecs.Should().Be(20, "the delta is still the first pair's: 30 - 10, over twelve hours");
                delta[0].DeltaTotalCpuMs.Should().Be(3000);

                var kept = logA.All().Where(l => Regex.IsMatch(l, "CodeHotspots snapshot for .*: kept [1-9]")).ToList();
                kept.Should().HaveCount(2, "the gate's under-load claim matches a write by this prefix");
                kept.Should().OnlyContain(l => Regex.IsMatch(l, @"; phases sql n/a ms, merge \d+ ms, write \d+ ms$"),
                    "every kept line carries the per-phase elapsed times (sql is n/a for a test seam)");
            }
            finally
            {
                DeleteDb(path);
            }
        }

        /// <summary>I5, fix round 1 (gate F1): a capture's clock is stamped before its SQL read, so two processes can finish
        /// in reverse order. Stored t0; B (clock t0+12 h 1 s) writes first and is kept; A (clock t0+12 h, the longer read)
        /// writes second, one second OLDER than the newest snapshot: it is skipped, so the delta keeps (t0, t0+12 h 1 s) and
        /// never a one-second pair.</summary>
        [Fact]
        public void An_older_capture_landing_after_a_newer_one_within_the_spacing_is_skipped()
        {
            const string server = "REVERSE";
            var path = Path.Combine(Path.GetTempPath(), $"hotspots-reverse-{Guid.NewGuid():N}.db");
            var logA = new U3CapturingLogger<CodeHotspotsCacheService>();
            try
            {
                using var a = new CodeHotspotsCacheService(logA, path);
                using var b = new CodeHotspotsCacheService(NullLogger<CodeHotspotsCacheService>.Instance, path);
                var t0 = DateTimeOffset.UtcNow.AddHours(-13).ToUnixTimeMilliseconds();
                a.InsertTestCapture(server, t0, new[] { Row(10, 1_000_000) }).Should().Be(1);

                b.InsertTestCapture(server, t0 + 43_201_000, new[] { Row(31, 4_100_000) }).Should().Be(1, "the newer clock writes first");
                a.InsertTestCapture(server, t0 + 43_200_000, new[] { Row(30, 4_000_000) })
                    .Should().Be(0, "an older clock one second from the newest snapshot is inside the spacing");
                logA.All().Should().Contain(l => l.Contains("CodeHotspots snapshot for REVERSE: skipped", StringComparison.Ordinal)
                    && l.Contains("1.0s after this capture", StringComparison.Ordinal), "the skip states the gap and its side, no blame");

                var delta = a.ComputeDeltaDatabases(server);
                delta.Should().ContainSingle();
                delta[0].DeltaExecs.Should().Be(21, "the delta is t0 to t0+12 h 1 s (31 - 10), not a one-second pair (31 - 30)");
                delta[0].DeltaTotalCpuMs.Should().Be(3100);
            }
            finally
            {
                DeleteDb(path);
            }
        }
    }
}
